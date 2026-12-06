using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Virarth.Gui;

/// <summary>
/// A connection to a running VM's QMP monitor (port published by 'virarthctl start'). The GUI sends the
/// VM's mouse and keyboard through it instead of letting QEMU's window take input (see ConsoleHost).
/// Input events are fire-and-forget; replies are read and dropped on a background thread, except those of
/// the queries below, which carry an id.
/// </summary>
public sealed class QmpClient : IDisposable
{
    readonly TcpClient _tcp;
    readonly StreamWriter _writer;
    readonly object _lock = new();
    readonly Dictionary<string, TaskCompletionSource<JsonNode?>> _pending = [];

    public bool Connected => _tcp.Connected;

    QmpClient(TcpClient tcp)
    {
        _tcp = tcp;
        var stream = tcp.GetStream();
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
        var reader = new StreamReader(stream, Encoding.UTF8);
        reader.ReadLine();                                   // greeting
        _writer.WriteLine("""{"execute":"qmp_capabilities"}""");
        reader.ReadLine();                                   // {"return": {}}
        new Thread(() => ReadLoop(reader)) { IsBackground = true, Name = "qmp" }.Start();
    }

    /// <summary>Connects to the VM's QMP monitor, or returns null if it isn't running (yet).</summary>
    public static QmpClient? TryConnect(string vmName)
    {
        try
        {
            if (!int.TryParse(File.ReadAllText(VmStore.QmpPortPath(vmName)), out var port)) return null;
            var tcp = new TcpClient();
            if (!tcp.ConnectAsync("127.0.0.1", port).Wait(1000)) { tcp.Dispose(); return null; }
            return new QmpClient(tcp);
        }
        catch (Exception e) when (e is IOException or SocketException or AggregateException) { return null; }
    }

    void ReadLoop(StreamReader reader)
    {
        try
        {
            while (reader.ReadLine() is { } line)
            {
                // Every input event gets an empty reply too; only the queries carry an id.
                var node = JsonNode.Parse(line);
                if (node?["id"]?.GetValue<string>() is not { } id) continue;
                TaskCompletionSource<JsonNode?>? tcs;
                lock (_pending) _pending.Remove(id, out tcs);
                tcs?.TrySetResult(node["error"] is null ? node["return"] : null);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or ObjectDisposedException) { }
        lock (_pending)
        {
            foreach (var tcs in _pending.Values) tcs.TrySetResult(null);
            _pending.Clear();
        }
    }

    /// <summary>Runs one query (one of each id at a time); null on an error, a timeout or a lost connection.</summary>
    async Task<JsonNode?> QueryAsync(string id, string execute, string? arguments = null)
    {
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) { if (!_pending.TryAdd(id, tcs)) return null; }
        Send("{\"execute\":\"" + execute + "\"" + (arguments is null ? "" : ",\"arguments\":" + arguments) + ",\"id\":\"" + id + "\"}");
        var done = await Task.WhenAny(tcs.Task, Task.Delay(1000));
        lock (_pending) { if (_pending.TryGetValue(id, out var t) && t == tcs) _pending.Remove(id); }
        return done == tcs.Task ? tcs.Task.Result : null;
    }

    void Send(string json)
    {
        lock (_lock)
        {
            try { _writer.WriteLine(json); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }

    /// <summary>Is the guest's pointer absolute (vmmouse enabled by Virarth Tools)?</summary>
    public async Task<bool?> IsAbsoluteAsync()
    {
        if (await QueryAsync("mice", "query-mice") is not JsonArray mice) return null;
        return mice.Any(m => m?["current"]?.GetValue<bool>() == true && m["absolute"]?.GetValue<bool>() == true);
    }

    /// <summary>
    /// The guest's screen resolution. QMP has no query for it, so this takes a screendump (a PPM file, a
    /// couple of MB) and reads the size from its header.
    /// </summary>
    public async Task<(int W, int H)?> ScreenSizeAsync(string file)
    {
        if (await QueryAsync("screen", "screendump", "{\"filename\":" + JsonSerializer.Serialize(file) + "}") is null)
            return null;
        try
        {
            // "P6\n<width> <height>\n255\n" then the pixels
            var header = new byte[32];
            int read;
            using (var f = File.OpenRead(file)) read = f.Read(header, 0, header.Length);
            var parts = Encoding.ASCII.GetString(header, 0, read).Split((char[])['\n', ' '], 4);
            return parts is ["P6", var w, var h, ..] && int.TryParse(w, out var iw) && int.TryParse(h, out var ih)
                ? (iw, ih) : null;
        }
        catch (IOException) { return null; }
    }

    // ---- input (QMP input-send-event) ----

    /// <summary>Absolute pointer position, x and y in 0..1 of the guest screen.</summary>
    public void MoveAbsolute(double x, double y) => Events(
        Abs("x", (int)(Math.Clamp(x, 0, 1) * 0x7fff)), Abs("y", (int)(Math.Clamp(y, 0, 1) * 0x7fff)));

    public void MoveRelative(int dx, int dy) => Events(Rel("x", dx), Rel("y", dy));

    /// <param name="button">left, right, middle, wheel-up, wheel-down</param>
    public void Button(string button, bool down) =>
        Events("{\"type\":\"btn\",\"data\":{\"down\":" + Bool(down) + ",\"button\":\"" + button + "\"}}");

    /// <summary>A key by QEMU key number: the PC (set 1) scancode, plus 0x80 for E0-prefixed keys.</summary>
    public void Key(int qnum, bool down) =>
        Events("{\"type\":\"key\",\"data\":{\"down\":" + Bool(down) + ",\"key\":{\"type\":\"number\",\"data\":" + qnum + "}}}");

    public void SendKeys(params string[] qcodes) =>
        Send("{\"execute\":\"send-key\",\"arguments\":{\"keys\":["
             + string.Join(",", qcodes.Select(k => "{\"type\":\"qcode\",\"data\":\"" + k + "\"}")) + "]}}");

    static string Abs(string axis, int v) => "{\"type\":\"abs\",\"data\":{\"axis\":\"" + axis + "\",\"value\":" + v + "}}";
    static string Rel(string axis, int v) => "{\"type\":\"rel\",\"data\":{\"axis\":\"" + axis + "\",\"value\":" + v + "}}";
    static string Bool(bool b) => b ? "true" : "false";

    void Events(params string[] events) =>
        Send("{\"execute\":\"input-send-event\",\"arguments\":{\"events\":[" + string.Join(",", events) + "]}}");

    public void Dispose() => _tcp.Dispose();
}
