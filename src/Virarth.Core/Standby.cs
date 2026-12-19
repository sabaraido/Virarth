using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Virarth;

/// <summary>Standby: QEMU migrates the VM's state to standby.state through a local socket (file: migration fails on
/// Windows) and quits; the next start feeds it to -incoming. standby.json records what it fits.</summary>
public static class Standby
{
    public static string StatePath(string name) => Path.Combine(VmStore.VmDir(name), "standby.state");
    static string InfoPath(string name) => Path.Combine(VmStore.VmDir(name), "standby.json");
    static string TempPath(string name) => StatePath(name) + ".tmp";
    /// <summary>The screen as it was when saved (PPM), shown while the VM is in standby.</summary>
    public static string ScreenPath(string name) => Path.Combine(VmStore.VmDir(name), "standby-screen.ppm");

    /// <summary>What a saved state was saved with.</summary>
    /// <param name="Machine">The QEMU command line without what doesn't reach the guest's hardware (Signature).</param>
    public sealed record Info(DateTime SavedAt, string Machine, string Boot, long DiskSize, DateTime DiskWritten);

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static bool Exists(string name) => File.Exists(StatePath(name)) && File.Exists(InfoPath(name));

    public static Info? Load(string name)
    {
        try { return JsonSerializer.Deserialize<Info>(File.ReadAllText(InfoPath(name))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Throws the saved state away (the VM then boots Windows from the start).</summary>
    public static void Discard(string name)
    {
        File.Delete(StatePath(name));
        File.Delete(InfoPath(name));
        File.Delete(TempPath(name));
        File.Delete(ScreenPath(name));
    }

    /// <summary>Why standby is blocked, or null: qemu-3dfx's Glide/OpenGL state lives in the host and isn't saved.</summary>
    public static string? Blocker(VmConfig vm) =>
        vm.Passthrough3d ? "3D pass-through (qemu-3dfx) keeps its state in the host's OpenGL, which can't be saved. Turn it off (set --3d off) for standby."
        : null;

    /// <summary>The QEMU command line minus this run's ports, display and media (the drives stay).</summary>
    public static string Signature(VmConfig vm, Qemu.StartOptions o) =>
        Qemu.SystemExe(vm) + " " + Qemu.Quote(Qemu.BuildArgs(vm, o with
        {
            Cd = null, Cd2 = null, Floppy = null, FloppyB = null, Display = null,
            AgentPort = o.AgentPort is null ? null : 0, RpcPort = o.RpcPort is null ? null : 0,
        }));

    /// <summary>Why the saved state can't be resumed with this start, or null: it is thrown away then.</summary>
    public static string? Problem(VmConfig vm, Info info, string signature)
    {
        if (Blocker(vm) is { } blocked) return blocked;
        if (info.Machine != signature) return "the VM's hardware settings changed since it went into standby";
        var disk = new FileInfo(VmStore.MainDisk(vm) ?? VmStore.DiskPath(vm.Name));
        if (!disk.Exists || disk.Length != info.DiskSize || disk.LastWriteTimeUtc != info.DiskWritten)
            return "the VM's disk changed since it went into standby";
        return null;
    }

    /// <summary>Saves the state to standby.state.tmp by QMP migration. On success QEMU should quit and Commit follow;
    /// on failure the guest runs on and the error is returned.</summary>
    public static string? Save(VmConfig vm, int qmpPort, Action<string>? log = null)
    {
        if (Blocker(vm) is { } blocked) return blocked;
        var name = vm.Name;
        var temp = TempPath(name);
        // The state is about the size of the guest's RAM (less: pages of zeros take nothing).
        try
        {
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(temp))!).AvailableFreeSpace;
            if (free < (vm.RamMb + 256L) * 1024 * 1024)
                return $"Not enough free space for the VM's state (about {vm.RamMb} MB) on {Path.GetPathRoot(temp)}.";
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        long received = 0;
        Exception? writeError = null;
        var receiver = Task.Run(() =>
        {
            try
            {
                using var client = listener.AcceptTcpClient();
                using var stream = client.GetStream();
                using var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                var buf = new byte[1 << 20];
                try
                {
                    int n;
                    while ((n = stream.Read(buf)) > 0)
                    {
                        file.Write(buf, 0, n);
                        Interlocked.Add(ref received, n);
                    }
                }
                // QEMU keeps the socket until it quits and then resets it: by then everything was read.
                catch (IOException e) when (e.InnerException is SocketException) { }
                file.Flush(true);
            }
            catch (Exception e) { writeError = e; }
        });
        _receiver = receiver;

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // Stopped first, with the maximum downtime (2000 s): on WHPX every page counts as dirty after each pass,
        // so with the default the migration never finished.
        var error = QmpCommand.Execute(qmpPort, "stop");
        if (error is null) QmpCommand.Execute(qmpPort, "screendump", new JsonObject { ["filename"] = ScreenPath(name) + ".tmp" });
        error ??= QmpCommand.Execute(qmpPort, "migrate-set-parameters", new JsonObject { ["downtime-limit"] = 2000000 })
                    ?? QmpCommand.Execute(qmpPort, "migrate", new JsonObject { ["uri"] = $"tcp:127.0.0.1:{port}" });
        var started = Environment.TickCount64;
        long total = 0;
        while (error is null)
        {
            var (status, statusError) = QmpCommand.Call(qmpPort, "query-migrate");
            if (statusError is not null) { error = statusError; break; }
            var s = status?["status"]?.GetValue<string>();
            if (s == "completed")
            {
                // "transferred" counts every byte of the stream: wait for the last of it.
                total = status?["ram"]?["transferred"]?.GetValue<long>() ?? 0;
                break;
            }
            if (s is "failed" or "cancelled")
            {
                error = status?["error-desc"]?.GetValue<string>() ?? $"QEMU's migration {s}";
                break;
            }
            if (Environment.TickCount64 - started > 300_000) { error = "saving took longer than 5 minutes"; break; }
            Thread.Sleep(100);
        }
        while (error is null && Interlocked.Read(ref received) < total)
        {
            if (writeError is not null) { error = $"could not write {temp}: {writeError.Message}"; break; }
            if (Environment.TickCount64 - started > 300_000) { error = "the VM's state did not arrive"; break; }
            Thread.Sleep(20);
        }
        listener.Stop();
        if (error is null)
        {
            log?.Invoke($"virarth: state saved ({received / (1024 * 1024)} MB in {(Environment.TickCount64 - started) / 1000.0:0.0} s)");
            return null;
        }
        // The guest goes on (cont takes the disk back if the migration had let go of it).
        QmpCommand.Execute(qmpPort, "migrate_cancel");
        QmpCommand.Execute(qmpPort, "cont");
        receiver.Wait(5000);
        try { File.Delete(temp); File.Delete(ScreenPath(name) + ".tmp"); } catch (IOException) { }
        return error;
    }

    static Task? _receiver;

    /// <summary>After QEMU quit following Save: the state becomes the VM's, with what it was saved with.</summary>
    public static void Commit(string name, string signature, string boot)
    {
        _receiver?.Wait(30_000);
        var disk = new FileInfo(VmStore.MainDisk(VmStore.Load(name)) ?? VmStore.DiskPath(name));
        var info = new Info(DateTime.Now, signature, boot, disk.Length, disk.LastWriteTimeUtc);
        File.WriteAllText(InfoPath(name), JsonSerializer.Serialize(info, Json));
        File.Move(TempPath(name), StatePath(name), true);
        try
        {
            if (File.Exists(ScreenPath(name) + ".tmp")) File.Move(ScreenPath(name) + ".tmp", ScreenPath(name), true);
            else File.Delete(ScreenPath(name));
        }
        catch (IOException) { }
    }

    /// <summary>The -incoming option that has QEMU wait for the saved state on a local port.</summary>
    public static string[] IncomingArgs(int port) => ["-incoming", $"tcp:127.0.0.1:{port}"];

    /// <summary>Feeds standby.state to QEMU's -incoming and lets the guest go on; null once it runs, else the error.</summary>
    public static string? Feed(string name, int port, int qmpPort, System.Diagnostics.Process qemu)
    {
        var started = Environment.TickCount64;
        TcpClient? client = null;
        while (client is null)
        {
            if (qemu.HasExited) return "QEMU exited before it took the saved state";
            try { client = new TcpClient("127.0.0.1", port); }
            catch (SocketException)
            {
                if (Environment.TickCount64 - started > 60_000) return "QEMU did not wait for the saved state";
                Thread.Sleep(100);
            }
        }
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                using var file = new FileStream(StatePath(name), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                file.CopyTo(stream, 1 << 20);
            }
            catch (IOException e) when (qemu.HasExited || e.InnerException is SocketException)
            {
                // QEMU stopped reading: it said why on its own output.
            }
            while (true)
            {
                if (qemu.HasExited) return $"QEMU could not load the saved state (exit code {qemu.ExitCode})";
                var (status, error) = QmpCommand.Call(qmpPort, "query-status");
                var s = status?["status"]?.GetValue<string>();
                if (error is null && s is not null && s != "inmigrate")
                {
                    if (s == "running") return null;
                    var cont = QmpCommand.Execute(qmpPort, "cont");
                    return cont is null ? null : $"the guest did not go on: {cont}";
                }
                if (Environment.TickCount64 - started > 300_000) return "loading the saved state took longer than 5 minutes";
                Thread.Sleep(50);
            }
        }
    }
}
