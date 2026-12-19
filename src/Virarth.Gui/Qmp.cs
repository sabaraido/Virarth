using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Virarth.Gui;

/// <summary>QMP connection to a running VM. Input is fire-and-forget; only queries carry an id.</summary>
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

    public async Task<bool?> IsAbsoluteAsync()
    {
        if (await QueryAsync("mice", "query-mice") is not JsonArray mice) return null;
        return mice.Any(m => m?["current"]?.GetValue<bool>() == true && m["absolute"]?.GetValue<bool>() == true);
    }

    /// <summary>QMP has no resolution query, so this reads a screendump's PPM header.</summary>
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

    /// <summary>query-blockstats per drive id (e.g. ide0-hd0): reads and writes, for the access lamps.</summary>
    public async Task<Dictionary<string, (long Read, long Write)>?> BlockOpsAsync()
    {
        if (await QueryAsync("blockstats", "query-blockstats") is not JsonArray stats) return null;
        var ops = new Dictionary<string, (long, long)>();
        foreach (var s in stats)
            if (s?["device"]?.GetValue<string>() is { Length: > 0 } dev && s["stats"] is { } st)
                ops[dev] = (st["rd_operations"]?.GetValue<long>() ?? 0, st["wr_operations"]?.GetValue<long>() ?? 0);
        return ops;
    }

    /// <summary>Drive ids (ide1-cd0, floppy0, ...) that have a medium in.</summary>
    public async Task<HashSet<string>?> MediaAsync()
    {
        if (await QueryAsync("media", "query-block") is not JsonArray blocks) return null;
        return [.. blocks.Where(b => b?["inserted"] is not null).Select(b => b!["device"]?.GetValue<string>() ?? "")];
    }

    /// <summary>Bytes each adapter received and sent and whether its cable is in, in order (Virarth's QEMU adds them to
    /// "info network").</summary>
    public async Task<List<(long Rx, long Tx, bool Link)>?> NicBytesAsync()
    {
        if (await QueryAsync("nicstats", "human-monitor-command", "{\"command-line\":\"info network\"}") is not { } r) return null;
        var list = new List<(long, long, bool)>();
        foreach (var line in r.GetValue<string>().Split('\n'))
        {
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || !line.Contains("type=nic")) continue;
            list.Add((Field(line, "virarth-rx="), Field(line, "virarth-tx="), !line.Contains("virarth-link=0")));
        }
        return list;

        static long Field(string line, string key)
        {
            var i = line.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return 0;
            i += key.Length;
            var j = i;
            while (j < line.Length && char.IsAsciiDigit(line[j])) j++;
            return long.TryParse(line.AsSpan(i, j - i), out var v) ? v : 0;
        }
    }

    /// <summary>Adapter names in order (pcnet.0, ...) from "info network"; -nic netdevs have made-up names.</summary>
    public async Task<List<string>?> NicNamesAsync()
    {
        if (await QueryAsync("nics", "human-monitor-command", "{\"command-line\":\"info network\"}") is not { } r) return null;
        return [.. r.GetValue<string>().Split('\n')
            .Where(l => l.Length > 0 && !char.IsWhiteSpace(l[0]) && l.Contains("type=nic"))
            .Select(l => l[..l.IndexOf(':')])];
    }

    public async Task<bool> SetLinkAsync(string nic, bool up) =>
        await QueryAsync("link-" + nic, "set_link", "{\"name\":" + JsonSerializer.Serialize(nic) + ",\"up\":" + Bool(up) + "}") is not null;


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

    /// <summary>Game controller to the guest's game port (id joy0); a VM without one answers with an ignored error.</summary>
    public void GameportInput(bool on) =>
        Send("{\"execute\":\"qom-set\",\"arguments\":{\"path\":\"/machine/peripheral/joy0\",\"property\":\"input\",\"value\":" + Bool(on) + "}}");

    public void Dispose() => _tcp.Dispose();
}
