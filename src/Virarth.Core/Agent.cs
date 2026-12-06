using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Forms;

namespace Virarth;

/// <summary>
/// Host side of the guest agent (agent\virarthagent.c). Runs inside 'virarthctl start' for as long as QEMU runs:
/// talks to the agent over COM1 (a local TCP socket), keeps the clipboards in sync, sets the guest clock,
/// and serves 'virarthctl shutdown' over a named pipe.
/// </summary>
/// <param name="qmpPort">QMP monitor kept for this process (CD changes); see QmpCommand.</param>
/// <param name="share">The shared folder's server: the agent is told to map it to a drive letter.</param>
/// <param name="dos">MS-DOS' side (VIRSF): shuts the VM down when no Windows agent is connected.</param>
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
    string? _lastClip;                       // last text synced in either direction
    string? _pendingHostClip;                // guest text waiting to be put on the host clipboard
    string[]? _awaited;                      // prefixes of the agent's answer that Ask waits for
    string? _answer;
    long? _shutdownAskedAt;                  // when 'virarthctl shutdown' asked (Environment.TickCount64)
    const int RxStep = 2048;                 // a CLIP line to the Windows 3.1 agent goes in pieces this long
    readonly ManualResetEventSlim _rx = new(false);   // the Windows 3.1 agent took the last piece ("RX")

    public static string PipeName(string vm) => $"virarth-{vm.ToLowerInvariant()}";

    /// <summary>
    /// The Virarth Tools release users see. The agent's own number in HELLO (11, 15, 16, ...) stays internal: the
    /// host uses it to know what an agent can do (OptionsAgent). Every agent up to the first beta is "B 1.0"
    /// (decided with the user, so nobody wonders what "Tools 12" was).
    /// </summary>
    public const string ToolsRelease = "B 1.0";

    /// <summary>What to show for an agent's HELLO ("virarth-agent 16 4.0.1381 932 res mouse"), without its
    /// internal number: "Virarth Tools B 1.0 (Windows 4.0.1381)".</summary>
    public static string DescribeAgent(string hello)
    {
        if (hello == DosAgent) return $"Virarth Tools {ToolsRelease} (MS-DOS)";
        var parts = hello.Split(' ');
        var win = parts.Length > 2 ? parts[2] : null;
        return $"Virarth Tools {ToolsRelease}" + (win is null ? "" : $" (Windows {win})");
    }

    /// <summary>
    /// The pointer pipe, for a display (the GUI) that moves the guest's pointer through the agent: Windows NT 4.0
    /// has no absolute mouse of its own (no vmmouse driver, no USB). This side writes "ptr 1" while the agent takes
    /// the pointer and "ptr 0" while it doesn't (logon screen, locked, no agent); the display writes
    /// "m &lt;x&gt; &lt;y&gt; &lt;buttons&gt; [&lt;wheel&gt;]" with x and y 0..65535 across the guest's screen.
    /// </summary>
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
                // Asynchronous (overlapped): one thread reads while others write ("ptr 0" from SetPointer). On a
                // synchronous handle Windows runs one I/O at a time, so that write waited behind the pending read
                // for good, and 'virarthctl start' never ended after QEMU exited.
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

    bool _rebootIsPowerOff;

    /// <summary>
    /// While a shutdown Virarth asked for is under way, a guest reset powers the VM off (QMP set-action). The agent
    /// asks Windows to shut down and power off; Windows NT 4.0's HAL has no power-off and resets instead, so the VM
    /// came straight back up after "it is now safe to turn off your computer". Undone when the agent says HELLO
    /// again or two minutes later while Windows is still up (the shutdown was cancelled), so the guest's own
    /// restarts stay restarts.
    /// </summary>
    void RebootIsPowerOff(bool on)
    {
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
        new Thread(ControlLoop) { IsBackground = true }.Start();
        new Thread(PointerLoop) { IsBackground = true }.Start();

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

    /// <summary>Sends a command and waits for the agent's line that starts with one of the prefixes;
    /// null when none comes in time. One at a time: only the control pipe's thread asks.</summary>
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
                RebootIsPowerOff(false);    // Windows came back: a shutdown asked for earlier didn't happen
                // The guest's Windows is installed (with the Tools): the next boots can drop Setup-only options.
                try
                {
                    var vm = VmStore.Load(vmName);
                    // "fastcpu": Windows 95's fast-CPU bugs are patched on disk, the next start may run at full speed
                    // (Presets.SpeedCap). Follows every HELLO: the agent patches again if Windows put a file back.
                    var fastCpu = parts.Contains("fastcpu");
                    if (!vm.Installed || vm.FastCpuFixed != fastCpu)
                    {
                        vm.Installed = true;
                        vm.FastCpuFixed = fastCpu;
                        VmStore.Save(vm);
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
                    // Empty text would only wipe what the host had (older agents sent it).
                    if (text.Length == 0 || text == _lastClip) break;
                    _lastClip = _pendingHostClip = text;
                }
                break;
            }
            case "RX":
                _rx.Set();
                break;
            case "PTR":
                SetPointer(arg == "1");
                break;
            case "BYE":
            {
                // The Windows 3.1 agent: Windows is ending (every program agreed) and goes back to DOS, which has
                // no way to power off. If 'virarthctl shutdown' asked for this, turn the VM off once DOS is back at
                // its prompt; if the user left Windows themselves, the VM keeps running in DOS.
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
                    // Taken off the queue only once it is on the host clipboard: when another program has the
                    // clipboard open, SetText throws and this tries again next tick (the guest's copy was lost).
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

    // Serves one-line requests from other virarthctl processes (CLI or GUI): "shutdown", "status", "kill",
    // "cd <ISO path>", "eject", "floppy <image path>",
    // "eject-floppy", and for the Tools options
    // "options" (answers "opts mouse=1 clip=1 ...") and "set <option> <0|1>" (answers "ok [restart]").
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
                if ((request?.StartsWith("cd ") == true || request == "eject") && qmpPort is { } qmp)
                {
                    var iso = request == "eject" ? null : request[3..];
                    var error = QmpCommand.ChangeCd(qmp, iso);
                    Console.WriteLine(error is null ? $"virarth: CD {(iso is null ? "ejected" : $"changed to {iso}")}" : $"virarth: CD change failed: {error}");
                    writer.WriteLine(error is null ? "ok" : $"error {error}");
                    continue;
                }
                if ((request?.StartsWith("floppy ") == true || request == "eject-floppy") && qmpPort is { } fdQmp)
                {
                    var image = request == "eject-floppy" ? null : request[7..];
                    var error = QmpCommand.ChangeFloppy(fdQmp, image);
                    Console.WriteLine(error is null ? $"virarth: floppy {(image is null ? "ejected" : $"changed to {image}")}" : $"virarth: floppy change failed: {error}");
                    writer.WriteLine(error is null ? "ok" : $"error {error}");
                    continue;
                }
                if (request == "options" || request?.StartsWith("set ") == true)
                {
                    writer.WriteLine(ToolsOptionRequest(request, hello));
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
                    // MS-DOS without Windows: VIRSF asks once a second from DOS' prompt, then writes DOS' buffers
                    // and says BYE (DosShareServer powers off).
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
                        // Like pulling the plug for the guest, but QEMU quits by itself first. A killed QEMU loses
                        // nothing on a VRD disk, but on a qcow2 disk (VMs made before VRD) it loses the metadata it
                        // hasn't written out yet, and with it writes the guest already made.
                        var quitError = qmpPort is { } quitQmp ? QmpCommand.Execute(quitQmp, "quit") : "no QMP monitor";
                        if (!qemu.WaitForExit(qmpPort is null ? 0 : 30000))
                        {
                            // Logged, since this is the one way Virarth itself can lose the guest's writes.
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
