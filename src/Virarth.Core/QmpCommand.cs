using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Virarth;

/// <summary>One-off QMP commands; QMP takes one client per monitor, so each opens its own connection.</summary>
public static class QmpCommand
{
    /// <summary>Runs a command; returns null on success, else QMP's error message.</summary>
    public static string? Execute(int port, string command, JsonObject? arguments = null) =>
        Call(port, command, arguments).Error;

    /// <summary>Runs a command; returns what it returned, or QMP's error message.</summary>
    public static (JsonNode? Return, string? Error) Call(int port, string command, JsonObject? arguments = null)
    {
        var request = new JsonObject { ["execute"] = command };
        if (arguments is not null) request["arguments"] = arguments;
        try
        {
            using var tcp = new TcpClient();
            if (!tcp.ConnectAsync("127.0.0.1", port).Wait(2000)) return (null, "QEMU's monitor did not answer");
            var stream = tcp.GetStream();
            stream.ReadTimeout = 10000;
            var reader = new StreamReader(stream, Encoding.UTF8);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            reader.ReadLine();                                       // greeting
            writer.WriteLine("""{"execute":"qmp_capabilities"}""");
            reader.ReadLine();
            writer.WriteLine(request.ToJsonString());
            while (reader.ReadLine() is { } line)
            {
                var reply = JsonNode.Parse(line);
                if (reply?["event"] is not null) continue;
                return reply?["error"] is { } error
                    ? (null, error["desc"]?.GetValue<string>() ?? "QEMU refused the command")
                    : (reply?["return"], null);
            }
            return (null, "QEMU closed the monitor");
        }
        catch (Exception e) when (e is IOException or SocketException or AggregateException)
        {
            return (null, e.Message);
        }
    }

    // The CD drives are the secondary master and slave (index=2, 3), which QEMU names ide1-cd0 and ide1-cd1.
    public static string CdDrive(int drive) => drive == 1 ? "ide1-cd1" : "ide1-cd0";

    // Drives A: and B: (if=floppy, index=0, 1).
    public static string FloppyDrive(int drive) => drive == 1 ? "floppy1" : "floppy0";

    /// <summary>iso null empties the drive.</summary>
    public static string? ChangeCd(int port, string? iso, int drive = 0)
    {
        var file = iso is null ? null : CdImages.ForQemu(iso);
        return Change(port, CdDrive(drive), file, file is null ? "raw" : CdImages.Format(file));
    }

    /// <summary>image null empties the drive; a 1.23MB image goes in as its 1.44MB copy (FloppyImages).</summary>
    public static string? ChangeFloppy(int port, string? image, int drive = 0) =>
        Change(port, FloppyDrive(drive), image is null ? null : FloppyImages.ForQemu(image), "raw");

    static string? Change(int port, string drive, string? file, string format) => file is null
        ? Execute(port, "eject", new JsonObject { ["device"] = drive, ["force"] = true })
        : Execute(port, "blockdev-change-medium",
            new JsonObject { ["device"] = drive, ["filename"] = file, ["format"] = format });
}
