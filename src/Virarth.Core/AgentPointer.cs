using System.IO.Pipes;
using System.Text;

namespace Virarth;

/// <summary>
/// The display's end of the pointer pipe (AgentBridge.PointerPipeName): moves the guest's pointer through the
/// agent, for Windows NT 4.0, which has no absolute mouse of its own. Connects (and reconnects) by itself while
/// it lives; Available says whether the agent takes the pointer right now. Moves are coalesced so a fast mouse
/// doesn't fill COM1, button changes and wheel notches never are.
/// </summary>
public sealed class AgentPointer : IDisposable
{
    readonly string _vm;
    readonly object _lock = new();
    readonly List<(int X, int Y, int Buttons, int Wheel)> _queue = [];
    NamedPipeClientStream? _pipe;
    volatile bool _disposed;

    /// <summary>Raised on a pool thread when Available changes.</summary>
    public event Action<bool>? AvailableChanged;
    public bool Available { get; private set; }

    public AgentPointer(string vmName)
    {
        _vm = vmName;
        new Thread(ReadLoop) { IsBackground = true, Name = "agent pointer reader" }.Start();
        new Thread(WriteLoop) { IsBackground = true, Name = "agent pointer writer" }.Start();
    }

    /// <summary>x and y 0..65535 across the guest's screen; buttons 1 left, 2 right, 4 middle; wheel in notches, up positive.</summary>
    public void Send(int x, int y, int buttons, int wheel = 0)
    {
        if (!Available) return;
        lock (_lock)
        {
            // A move that only follows another move replaces it: the agent needs where the pointer is, not its path.
            if (wheel == 0 && _queue.Count > 0 && _queue[^1] is { Wheel: 0 } last && last.Buttons == buttons)
                _queue[^1] = (x, y, buttons, 0);
            else
                _queue.Add((x, y, buttons, wheel));
            Monitor.Pulse(_lock);
        }
    }

    void SetAvailable(bool on)
    {
        if (Available == on) return;
        Available = on;
        if (!on) lock (_lock) _queue.Clear();
        AvailableChanged?.Invoke(on);
    }

    void ReadLoop()
    {
        while (!_disposed)
        {
            // Asynchronous (overlapped): ReadLoop's pending read must not hold up WriteLoop's writes, which a
            // synchronous handle does (Windows runs one I/O at a time on it).
            var pipe = new NamedPipeClientStream(".", AgentBridge.PointerPipeName(_vm), PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                pipe.Connect(2000);
                lock (_lock) _pipe = pipe;
                using var reader = new StreamReader(pipe, Encoding.ASCII, leaveOpen: true);
                while (!_disposed && reader.ReadLine() is { } line)
                    if (line.StartsWith("ptr ")) SetAvailable(line == "ptr 1");
            }
            catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException) { }
            finally
            {
                lock (_lock) _pipe = null;
                pipe.Dispose();
                SetAvailable(false);
            }
            if (!_disposed) Thread.Sleep(2000);   // no 'virarthctl start' serving it (yet), or an older one
        }
    }

    void WriteLoop()
    {
        var buf = new StringBuilder();
        while (!_disposed)
        {
            NamedPipeClientStream? pipe;
            lock (_lock)
            {
                while (_queue.Count == 0 && !_disposed) Monitor.Wait(_lock, 1000);
                if (_disposed) return;
                buf.Clear();
                foreach (var (x, y, b, w) in _queue)
                    buf.Append("m ").Append(x).Append(' ').Append(y).Append(' ').Append(b)
                       .Append(w != 0 ? $" {w}\n" : "\n");
                _queue.Clear();
                pipe = _pipe;
            }
            try
            {
                if (pipe is null) continue;
                var bytes = Encoding.ASCII.GetBytes(buf.ToString());
                pipe.Write(bytes, 0, bytes.Length);
                pipe.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            // About 100 moves a second at most: each is ~20 bytes through a 115200-baud serial port (~11 KB/s).
            Thread.Sleep(10);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_lock)
        {
            _pipe?.Dispose();
            Monitor.PulseAll(_lock);
        }
    }
}
