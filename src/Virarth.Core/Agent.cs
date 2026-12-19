using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Forms;

namespace Virarth;

/// <summary>Host side of the guest agent over COM1: clipboard, clock, shutdown, standby and the control pipe.</summary>
public sealed class AgentBridge(string vmName, int port, Process qemu, int? qmpPort = null,
                                SmbServer? share = null, DosShareServer? dos = null)
{
    /// <summary>What 'status' reports while only MS-DOS' VIRSF listens (no Windows agent).</summary>
    public const string DosAgent = "virsf-dos";

    const int MaxClipBytes = 64 * 1024;

    readonly object _lock = new();
    StreamWriter? _writer;
    string? _hello;
    Encoding _guestEncoding = Encoding.Latin1;
    string? _lastClip;
    string? _pendingHostClip;
    string[]? _awaited;                      // prefixes of the agent's answer that Ask waits for
    string? _answer;
    long? _shutdownAskedAt;                  // when 'virarthctl shutdown' asked (Environment.TickCount64)
    const int RxStep = 2048;                 // a CLIP line to the Windows 3.1 agent goes in pieces this long
    readonly ManualResetEventSlim _rx = new(false);   // the Windows 3.1 agent took the last piece ("RX")

    public static string PipeName(string vm) => $"virarth-{vm.ToLowerInvariant()}";

    /// <summary>Tools release shown to users; the agent's HELLO number stays internal (OptionsAgent). Agents up to 22 are "B 1.0".</summary>
    public const string ToolsRelease = "B 2.0";

    /// <summary>The Windows agent on this host's Tools CD (agent\virarthagent.c AGENT_VERSION).</summary>
    public const int LatestAgent = 26;

    /// <summary>A Windows 9x / NT agent older than the one on this host's Tools CD.</summary>
    public static bool Outdated(string hello) =>
        hello.Split(' ') is [var kind, var ver, ..] && (kind == "kobox-agent"
            || kind == "virarth-agent" && !hello.Split(' ').Contains("win16") && int.TryParse(ver, out var n) && n < LatestAgent);

    /// <summary>The MS-DOS / Windows 3.1 Tools carry no version, so they count as the current release.</summary>
    public static string ReleaseOf(string hello)
    {
        var parts = hello.Split(' ');
        if (parts.Length > 1 && parts[0] == "virarth-agent" && !parts.Contains("win16")
            && int.TryParse(parts[1], out var n) && n < 23)
            return "B 1.0";
        if (parts[0] == "kobox-agent") return "B 1.0";
        return ToolsRelease;
    }

    /// <summary>What to show for an agent's HELLO ("virarth-agent 23 5.1.2600 932 res"), without its internal
    /// number: "Virarth Tools B 2.0 (Windows 5.1.2600)".</summary>
    public static string DescribeAgent(string hello)
    {
        if (hello == DosAgent) return $"Virarth Tools {ToolsRelease} (MS-DOS)";
        var parts = hello.Split(' ');
        var win = parts.Length > 2 ? parts[2] : null;
        return $"Virarth Tools {ReleaseOf(hello)}" + (win is null ? "" : $" (Windows {win})");
    }

    public const string ReleaseName = "Virarth Beta 2.0 Critical Soaring";

    /// <summary>Pipe for moving the NT 4.0 pointer through the agent: this side writes "ptr 1"/"ptr 0", the display
    /// writes "m &lt;x&gt; &lt;y&gt; &lt;buttons&gt; [&lt;wheel&gt;]" with x and y 0..65535.</summary>
    public static string PointerPipeName(string vm) => PipeName(vm) + "-ptr";

    bool _ptr;                               // the agent said PTR 1 since its last HELLO
    StreamWriter? _ptrWriter;                // the display connected to the pointer pipe

    void SetPointer(bool on)
    {
        StreamWriter? w;
        lock (_lock)
        {
            if (_ptr == on) return;
            _ptr = on;
            w = _ptrWriter;
        }
        Console.WriteLine($"agent: pointer {(on ? "through the agent" : "not through the agent")}");
        try { w?.WriteLine(on ? "ptr 1" : "ptr 0"); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    void PointerLoop()
    {
        while (!qemu.HasExited)
        {
            try
            {
                // Overlapped: on a synchronous handle a write waits behind the pending read for good,
                // and 'virarthctl start' never ended after QEMU exited.
                using var pipe = new NamedPipeServerStream(PointerPipeName(vmName), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                pipe.WaitForConnection();
                using var reader = new StreamReader(pipe, Encoding.ASCII, leaveOpen: true);
                var writer = new StreamWriter(pipe, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
                bool on;
                lock (_lock) { _ptrWriter = writer; on = _ptr; }
                try
                {
                    writer.WriteLine(on ? "ptr 1" : "ptr 0");
                    while (reader.ReadLine() is { } line)
                    {
                        if (!line.StartsWith("m ")) continue;
                        lock (_lock) on = _ptr;
                        if (on) Send("MOUSE " + line[2..]);
                    }
                }
                finally
                {
                    lock (_lock) _ptrWriter = null;
                    writer.Dispose();
                }
            }
            catch (IOException) { }
        }
    }

    /// <summary>Restart QEMU on the std VGA when the guest powers off (agent's "stdvga").</summary>
    public bool RestartForDisplay { get; private set; }

    /// <summary>Saves for standby and quits QEMU: null when done, else why not.</summary>
    public Func<string?>? StandbyRequested { get; set; }

    /// <summary>Why standby is impossible now, or null; the agent asks before Windows stands by ("STANDBY?").</summary>
    public Func<string?>? StandbyBlocked { get; set; }

    bool _rebootIsPowerOff;

    /// <summary>During a shutdown Virarth asked for, a guest reset powers the VM off (NT 4.0's HAL resets instead of
    /// powering off). Undone on HELLO or after two minutes.</summary>
    void RebootIsPowerOff(bool on)
    {
        if (!on && RestartForDisplay) return;    // any restart now is the one onto the std VGA
        if (qmpPort is not { } q || _rebootIsPowerOff == on) return;
        _rebootIsPowerOff = on;
        var error = QmpCommand.Execute(q, "set-action", new JsonObject { ["reboot"] = on ? "shutdown" : "reset" });
        if (error is not null) Console.WriteLine($"virarth: set-action reboot failed: {error}");
        if (on)
            new Thread(() =>
            {
                Thread.Sleep(120_000);
                bool up;
                lock (_lock) up = _hello is not null;
                if (up && !qemu.HasExited) RebootIsPowerOff(false);
            }) { IsBackground = true }.Start();
    }

    public void Run()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var clip = new Thread(ClipboardLoop) { IsBackground = true };
        clip.SetApartmentState(ApartmentState.STA);
        clip.Start();
        (_control = new Thread(ControlLoop) { IsBackground = true }).Start();
        (_pointer = new Thread(PointerLoop) { IsBackground = true }).Start();

        while (!qemu.HasExited)
        {
            try
            {
                using var tcp = new TcpClient();
                tcp.Connect("127.0.0.1", port);
                using var stream = tcp.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                lock (_lock) _writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\n", AutoFlush = true };
                Send("HELLO?");   // in case the agent started before we connected

                while (reader.ReadLine() is { } line) Handle(line);
            }
            catch (Exception e) when (e is SocketException or IOException) { }
            finally
            {
                lock (_lock) { _writer = null; _hello = null; }
                SetPointer(false);
            }
            if (!qemu.HasExited) Thread.Sleep(500);
        }
    }

    /// <summary>After a resume: asks for HELLO again (TIME, share). The empty line ends a HELLO? cut off by the state load.</summary>
    public void Resumed()
    {
        Send("");
        // Windows 9x's agent waits inside its own suspend for this.
        Send("STANDBY resumed");
        Send("HELLO?");
    }

    void Send(string line)
    {
        // The Windows 3.1 agent reads COM1 from a timer, and its COM driver drops whatever doesn't fit in its
        // input queue: a CLIP line goes in pieces of RxStep characters, each one after the agent's "RX".
        bool win16;
        lock (_lock) win16 = _hello?.EndsWith(" win16") == true;
        if (win16 && line.StartsWith("CLIP ") && line.Length > 5 + RxStep)
        {
            for (var i = 5; i < line.Length; i += RxStep)
            {
                lock (_lock)
                {
                    _rx.Reset();
                    try { _writer?.Write(i == 5 ? line.AsSpan(0, Math.Min(5 + RxStep, line.Length)) : line.AsSpan(i, Math.Min(RxStep, line.Length - i))); }
                    catch (IOException) { _writer = null; return; }
                }
                if (i + RxStep < line.Length && !_rx.Wait(5000))
                {
                    Console.Error.WriteLine("agent: no RX from the Windows 3.1 agent; clipboard not sent");
                    line = "";          // ends the line: the agent sees a short CLIP and drops it
                    break;
                }
            }
            line = "";
        }
        lock (_lock)
        {
            try { _writer?.WriteLine(line); }
            catch (IOException) { _writer = null; }
        }
    }

    /// <summary>Sends a command and waits for a line starting with one of the prefixes; null on timeout.</summary>
    string? Ask(string line, int timeoutMs, params string[] prefixes)
    {
        lock (_lock) { _awaited = prefixes; _answer = null; }
        Send(line);
        lock (_lock)
        {
            var until = Environment.TickCount64 + timeoutMs;
            while (_answer is null && until - Environment.TickCount64 is > 0 and var left) Monitor.Wait(_lock, (int)left);
            _awaited = null;
            return _answer;
        }
    }

    void Handle(string line)
    {
        lock (_lock)
        {
            if (_awaited?.Any(line.StartsWith) == true)
            {
                _answer = line;
                Monitor.PulseAll(_lock);
            }
        }
        // NT 4.0 probes COM1 for a serial mouse at boot: HELLO may come after that.
        if (line.IndexOf("HELLO virarth-agent ", StringComparison.Ordinal) is var h and > 0) line = line[h..];
        var (cmd, arg) = line.IndexOf(' ') is var i and >= 0 ? (line[..i], line[(i + 1)..]) : (line, "");
        switch (cmd)
        {
            case "HELLO":
            {
                // HELLO virarth-agent <ver> <winver> <codepage>
                var parts = arg.Split(' ');
                if (parts.Length >= 4 && int.TryParse(parts[3], out var cp))
                    try { _guestEncoding = Encoding.GetEncoding(cp); } catch (ArgumentException) { }
                lock (_lock) _hello = arg;
                SetPointer(false);          // agent 16 on NT follows its HELLO with PTR
                Console.WriteLine($"agent: connected ({arg}), clipboard sync on");
                // Windows came back: a shutdown asked for earlier didn't happen. Not the NT service's HELLO: NT 4.0
                // logs the user off on its way down, and the service takes over before the restart.
                if (!arg.EndsWith(" logon")) RebootIsPowerOff(false);
                try
                {
                    var vm = VmStore.Load(vmName);
                    // "fastcpu": Windows 95's fast-CPU bugs are patched on disk (Presets.SpeedCap). Trusted only from agent 19,
                    // which also patches SYSTEM\VMM32\IOS.VXD.
                    var fastCpu = parts.Contains("fastcpu") && parts.Length > 1 && int.TryParse(parts[1], out var agentVersion) && agentVersion >= 19;
                    // "stdvga": the Tools set up a std VGA driver; QEMU starts again with it after the power-off (RestartForDisplay).
                    var stdVga = parts.Contains("stdvga") && Presets.HasStdVgaDriver(vm.Preset) && vm.Vga != "std";
                    if (!vm.Installed || vm.FastCpuFixed != fastCpu || stdVga)
                    {
                        vm.Installed = true;
                        vm.FastCpuFixed = fastCpu;
                        if (stdVga) vm.Vga = "std";
                        VmStore.Save(vm);
                    }
                    if (stdVga)
                    {
                        RestartForDisplay = true;
                        // NT 4.0's HAL can't power off and resets instead: that reboot ends QEMU too, for the restart.
                        RebootIsPowerOff(true);
                        Console.WriteLine("agent: the display driver is set up: VGA std from the next start");
                        Send("VGA std");
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or VirarthException) { }
                Send(DateTime.Now.ToString("'TIME' yyyy MM dd HH mm ss"));
                // The Windows 3.1 agent (VIRAGT16.EXE) has no network client: its shared folder is VIRSF.EXE under DOS.
                if (share is not null && !parts.Contains("win16"))
                {
                    share.SetGuestCodePage(_guestEncoding.CodePage);
                    var old = parts[0] == "kobox-agent";   // agents 9 and before
                    Send($"SHARE {(old ? share.OldUncPath : share.UncPath)} {SmbServer.HostAddress}");
                }
                break;
            }
            case "CLIP":
            {
                var text = _guestEncoding.GetString(Convert.FromBase64String(arg));
                lock (_lock)
                {
                    // Empty text would only wipe the host's clipboard.
                    if (text.Length == 0 || text == _lastClip) break;
                    _lastClip = _pendingHostClip = text;
                }
                break;
            }
            case "RX":
                _rx.Set();
                break;
            // Windows 9x "Stand by" / "Suspend" through APM: STANDBY? asks first, then the agent waits while the VM is saved.
            case "STANDBY?":
            {
                var why = StandbyRequested is null ? "standby is not possible here." : StandbyBlocked?.Invoke();
                if (why is not null) Console.WriteLine($"agent: Windows asked to stand by; not possible: {why}");
                Send(why is null ? "STANDBY ok" : $"STANDBY no {why}");
                break;
            }
            case "STANDBY" when arg == "go":
                Console.WriteLine($"virarth: {DateTime.Now:HH:mm:ss} Windows is standing by");
                new Thread(() =>
                {
                    var error = StandbyRequested is { } standby ? standby() : "standby is not possible here.";
                    if (error is not null) Send($"STANDBY failed {error}");
                }) { IsBackground = true }.Start();
                break;
            case "PTR":
                SetPointer(arg == "1");
                break;
            case "BYE":
            {
                // The Windows 3.1 agent: Windows goes back to DOS, which can't power off; if 'virarthctl shutdown' asked,
                // power off once DOS is back at its prompt.
                lock (_lock) _hello = null;
                if (_shutdownAskedAt is { } asked && Environment.TickCount64 - asked < 120_000)
                {
                    Console.WriteLine("agent: Windows has ended; powering off in 3 s");
                    new Thread(() =>
                    {
                        Thread.Sleep(3000);
                        var error = qmpPort is { } q ? QmpCommand.Execute(q, "quit") : "no QMP monitor";
                        if (error is not null) Console.WriteLine($"virarth: power off failed: {error}");
                    }) { IsBackground = true }.Start();
                }
                else Console.WriteLine("agent: Windows has ended");
                break;
            }
            case "OK":
                Console.WriteLine($"agent: {line}");
                break;
            case "ERR":
                Console.Error.WriteLine($"agent: {line}");
                // Windows 2000 / XP reached the host's own file sharing on port 445 (agent 23 turns that off at boot).
                if (arg == "SHARE 64")
                    Console.Error.WriteLine("agent: the shared folder needs Virarth Tools B 2.0 (install it again) and one restart of Windows");
                break;
        }
    }

    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();

    void ClipboardLoop()
    {
        var seq = GetClipboardSequenceNumber();
        while (true)
        {
            Thread.Sleep(300);
            try
            {
                string? toHost;
                lock (_lock) toHost = _pendingHostClip;
                if (toHost is not null)
                {
                    // Dequeued only once set: SetText throws while another program has the clipboard open.
                    Clipboard.SetText(toHost);
                    lock (_lock) if (ReferenceEquals(_pendingHostClip, toHost)) _pendingHostClip = null;
                    seq = GetClipboardSequenceNumber();
                    continue;
                }

                var now = GetClipboardSequenceNumber();
                if (now == seq) continue;
                if (!Clipboard.ContainsText()) { seq = now; continue; }

                var text = Clipboard.GetText();
                seq = now;      // only after reading it, so a busy clipboard is read again next tick
                byte[] bytes;
                lock (_lock)
                {
                    if (_hello is null || text == _lastClip) continue;
                    bytes = _guestEncoding.GetBytes(text);
                    if (bytes.Length > MaxClipBytes) continue;
                    _lastClip = text;
                }
                Send("CLIP " + Convert.ToBase64String(bytes));
            }
            catch (ExternalException) { }    // clipboard busy; try again next tick
        }
    }

    // Control pipe: shutdown, status, kill, standby, cd/cd2 <path>, eject/eject2, floppy/floppyb <path>,
    // eject-floppy/eject-floppyb, options, set <option> <0|1>.
    void ControlLoop()
    {
        while (!qemu.HasExited)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName(vmName), PipeDirection.InOut, 1);
                pipe.WaitForConnection();
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                string? hello;
                lock (_lock) hello = _hello;

                var request = reader.ReadLine();
                // "cd2 <ISO>" / "eject2": the second CD drive.
                if ((request?.StartsWith("cd ") == true || request?.StartsWith("cd2 ") == true || request is "eject" or "eject2") && qmpPort is { } qmp)
                {
                    var drive = request is "eject2" || request.StartsWith("cd2 ") ? 1 : 0;
                    var iso = request.StartsWith("eject") ? null : request[(request.IndexOf(' ') + 1)..];
                    var error = QmpCommand.ChangeCd(qmp, iso, drive);
                    Console.WriteLine(error is null ? $"virarth: CD {drive + 1} {(iso is null ? "ejected" : $"changed to {iso}")}" : $"virarth: CD change failed: {error}");
                    writer.WriteLine(error is null ? "ok" : $"error {error}");
                    continue;
                }
                // "floppyb <image>" / "eject-floppyb": drive B:.
                if ((request?.StartsWith("floppy ") == true || request?.StartsWith("floppyb ") == true || request is "eject-floppy" or "eject-floppyb")
                    && qmpPort is { } fdQmp)
                {
                    var drive = request is "eject-floppyb" || request.StartsWith("floppyb ") ? 1 : 0;
                    var image = request.StartsWith("eject") ? null : request[(request.IndexOf(' ') + 1)..];
                    var error = QmpCommand.ChangeFloppy(fdQmp, image, drive);
                    Console.WriteLine(error is null ? $"virarth: floppy {(drive == 1 ? "B:" : "A:")} {(image is null ? "ejected" : $"changed to {image}")}" : $"virarth: floppy change failed: {error}");
                    writer.WriteLine(error is null ? "ok" : $"error {error}");
                    continue;
                }
                // "res fit <w> <h>": the guest switches to its largest mode that fits (the GUI's full screen).
                if (request?.StartsWith("res fit ") == true)
                {
                    if (hello is null || !hello.Split(' ').Contains("res")) { writer.WriteLine("no-agent"); continue; }
                    var answer = Ask("RES FIT " + request[8..], 8000, "OK RES", "ERR RES");
                    Console.WriteLine($"agent: {answer ?? "no answer to RES"}");
                    writer.WriteLine(answer is not null && answer.StartsWith("OK") ? "ok " + answer[6..].Trim() : "error " + (answer ?? "no answer"));
                    continue;
                }
                if (request == "options" || request?.StartsWith("set ") == true)
                {
                    writer.WriteLine(ToolsOptionRequest(request, hello));
                    continue;
                }
                if (request == "standby")
                {
                    // Answered once the state is saved (or not): a second or so per hundred MB of guest memory in use.
                    var error = StandbyRequested is { } standby ? standby() : "standby is not possible here";
                    writer.WriteLine(error is null ? "ok" : $"error {error}");
                    continue;
                }
                switch (request)
                {
                    case "shutdown" when hello is not null:
                        Console.WriteLine("virarth: guest shutdown requested");
                        _shutdownAskedAt = Environment.TickCount64;
                        RebootIsPowerOff(true);
                        Send("SHUTDOWN");
                        writer.WriteLine("ok");
                        break;
                    case "status" when hello is not null:
                        writer.WriteLine($"agent {hello}");
                        break;
                    // MS-DOS without Windows: VIRSF polls once a second, flushes and says BYE (DosShareServer powers off).
                    case "shutdown" when dos?.DosListening == true:
                        Console.WriteLine("virarth: guest shutdown requested (MS-DOS)");
                        dos.RequestShutdown();
                        writer.WriteLine("ok");
                        break;
                    case "status" when dos?.DosListening == true:
                        writer.WriteLine($"agent {DosAgent}");
                        break;
                    case "kill":
                        Console.WriteLine("virarth: power off requested (kill)");
                        writer.WriteLine("ok");
                        // QEMU quits by itself first: a killed QEMU can lose unwritten qcow2 metadata.
                        var quitError = qmpPort is { } quitQmp ? QmpCommand.Execute(quitQmp, "quit") : "no QMP monitor";
                        if (!qemu.WaitForExit(qmpPort is null ? 0 : 30000))
                        {
                            Console.WriteLine($"virarth: QEMU did not quit ({quitError ?? "no exit in 30 s"}); killing it, unsaved disk writes may be lost");
                            try { qemu.Kill(); } catch (InvalidOperationException) { }   // already gone
                        }
                        break;
                    default:
                        writer.WriteLine("no-agent");
                        break;
                }
            }
            catch (IOException) { }
        }
    }

    /// <summary>After QEMU exited: ends the pipe threads so a restarted QEMU's bridge gets the pipes. Returns once
    /// they ended, since they read qemu.HasExited.</summary>
    public void Release()
    {
        foreach (var (name, thread) in new[] { (PipeName(vmName), _control), (PointerPipeName(vmName), _pointer) })
        {
            if (thread is null) continue;
            for (var i = 0; i < 10 && thread.IsAlive; i++)
            {
                try
                {
                    using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
                    client.Connect(500);
                }
                catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { }
                thread.Join(500);
            }
        }
    }

    Thread? _control, _pointer;

    /// <summary>The first agent that keeps options (OPTS and SET).</summary>
    public const int OptionsAgent = 11;

    string ToolsOptionRequest(string request, string? hello)
    {
        if (hello is null) return "no-agent";
        // HELLO virarth-agent <ver> ...
        if (hello.Split(' ') is not [_, var ver, ..] || !int.TryParse(ver, out var v) || v < OptionsAgent) return "old-agent";
        if (request == "options")
            return Ask("OPTS", 3000, "OPTS ") is { } opts ? "opts " + opts[5..] : "error no answer";
        var answer = Ask("SET " + request[4..], 3000, "OK SET", "ERR SET");
        Console.WriteLine($"agent: {answer ?? "no answer to SET"}");
        return answer switch
        {
            null => "error no answer",
            _ when answer.StartsWith("ERR") => "error " + answer,
            _ => answer.EndsWith(" restart") ? "ok restart" : "ok",
        };
    }

    /// <summary>Sends a control request to the 'virarthctl start' process running this VM.</summary>
    public static string Request(string vmName, string command) =>
        TryRequest(vmName, command, 2000)
        ?? throw new VirarthException($"VM '{vmName}' is not running (start it with: virarthctl start {vmName})");

    /// <summary>Like Request, but returns null when no 'virarthctl start' process answers within timeoutMs.</summary>
    public static string? TryRequest(string vmName, string command, int timeoutMs)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName(vmName), PipeDirection.InOut);
        try { pipe.Connect(timeoutMs); }
        catch (TimeoutException) { return null; }
        // leaveOpen: the pipe owns the handle; disposing the reader first would close it under the writer.
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, leaveOpen: true);
        try
        {
            writer.WriteLine(command);
            return reader.ReadLine() ?? "";
        }
        catch (IOException) { return null; }   // the VM exited while we were asking
    }
}
