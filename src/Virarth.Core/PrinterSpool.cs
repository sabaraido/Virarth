namespace Virarth;

/// <summary>Cuts QEMU's LPT1 spool file into print jobs after a few idle seconds (.ps, .txt or .prn).</summary>
public sealed class PrinterSpool(string vmName)
{
    public static string Folder(string name) => Path.Combine(VmStore.VmDir(name), "printer");
    public static string SpoolPath(string name) => Path.Combine(Folder(name), "lpt1.spool");

    static readonly TimeSpan Idle = TimeSpan.FromSeconds(4);

    readonly CancellationTokenSource _stop = new();
    Thread? _thread;
    long _offset;

    public Action<string>? Printed { get; init; }

    /// <summary>Bytes of the job so far, after each chunk; the first call starts a job.</summary>
    public Action<long>? Receiving { get; init; }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "printer spool" };
        _thread.Start();
    }

    /// <summary>After QEMU has quit: what is left becomes the last job.</summary>
    public void Stop()
    {
        _stop.Cancel();
        _thread?.Join(5000);
    }

    void Run()
    {
        var job = new MemoryStream();
        var lastData = DateTime.MinValue;
        while (true)
        {
            var stopping = _stop.IsCancellationRequested;
            try
            {
                using var f = new FileStream(SpoolPath(vmName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (f.Length < _offset) _offset = 0;        // QEMU started again and emptied it
                if (f.Length > _offset)
                {
                    f.Position = _offset;
                    f.CopyTo(job);
                    _offset = f.Position;
                    lastData = DateTime.Now;
                    Receiving?.Invoke(job.Length);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (job.Length > 0 && (stopping || DateTime.Now - lastData >= Idle))
            {
                Save(job.ToArray());
                job.SetLength(0);
            }
            if (stopping) return;
            _stop.Token.WaitHandle.WaitOne(500);
        }
    }

    void Save(byte[] data)
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var path = Path.Combine(Folder(vmName), $"{stamp}{Kind(data)}");
            for (var i = 2; File.Exists(path); i++) path = Path.Combine(Folder(vmName), $"{stamp}-{i}{Kind(data)}");
            File.WriteAllBytes(path, data);
            Printed?.Invoke(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static string Kind(ReadOnlySpan<byte> data)
    {
        // PostScript, also after a PJL header ("\x1b%-12345X@PJL ... ENTER LANGUAGE = POSTSCRIPT") or a ^D.
        var head = data[..Math.Min(data.Length, 4096)];
        if (head.IndexOf("%!"u8) is var ps and >= 0 && (ps == 0 || head[..ps].IndexOf((byte)0x1b) >= 0 || head[..ps].TrimStart((byte)4).Length == 0))
            return ".ps";
        // Plain text: printable characters (Shift-JIS included), line ends, tabs and form feeds only.
        foreach (var b in data)
            if (b < 0x20 && b is not ((byte)'\r' or (byte)'\n' or (byte)'\t' or 0x0c)) return ".prn";
        return ".txt";
    }
}
