using System.IO.Compression;

namespace Virarth.Print.PostScript;

/// <summary>A byte stream the interpreter reads: the job itself, a string, or a decoding filter over another stream.</summary>
public abstract class PsStream
{
    int _back = -1;
    public bool Closed;

    protected abstract int ReadRaw();

    public int Read()
    {
        if (_back >= 0) { var b = _back; _back = -1; return b; }
        return Closed ? -1 : ReadRaw();
    }

    public int Peek()
    {
        if (_back < 0) _back = Closed ? -1 : ReadRaw();
        return _back;
    }

    public void Unread(int b) => _back = b;

    public virtual void Close() => Closed = true;

    public int ReadInto(byte[] buf, int off, int n)
    {
        var i = 0;
        for (; i < n; i++)
        {
            var b = Read();
            if (b < 0) break;
            buf[off + i] = (byte)b;
        }
        return i;
    }
}

public sealed class BytesStream(byte[] data, int start = 0, int end = -1) : PsStream
{
    readonly byte[] _d = data;
    int _p = start;
    readonly int _end = end < 0 ? data.Length : end;
    public int Position => _p;
    protected override int ReadRaw() => _p < _end ? _d[_p++] : -1;
}

/// <summary>An image or filter source that is a procedure: called again whenever its last string is used up.</summary>
public sealed class ProcStream(PsInterp ps, PsObj proc) : PsStream
{
    PsString? _cur;
    int _i;
    protected override int ReadRaw()
    {
        while (_cur is null || _i >= _cur.Len)
        {
            ps.ExecObject(proc);
            if (ps.Pop() is not PsString s || s.Len == 0) return -1;
            _cur = s; _i = 0;
        }
        return _cur[_i++];
    }
}

public sealed class AsciiHexStream(PsStream src) : PsStream
{
    protected override int ReadRaw()
    {
        int hi = -1;
        while (true)
        {
            var c = src.Read();
            if (c < 0 || c == '>') { if (c == '>') Closed = true; return hi < 0 ? -1 : hi << 4; }
            var v = Hex(c);
            if (v < 0) continue;
            if (hi < 0) hi = v; else return hi << 4 | v;
        }
    }
    public static int Hex(int c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
}

public sealed class Ascii85Stream(PsStream src) : PsStream
{
    readonly byte[] _out = new byte[4];
    int _n, _i;
    bool _end;
    protected override int ReadRaw()
    {
        if (_i < _n) return _out[_i++];
        if (_end) return -1;
        Span<int> g = stackalloc int[5];
        var k = 0;
        while (k < 5)
        {
            var c = src.Read();
            if (c < 0 || c == '~') { if (c == '~' && src.Peek() == '>') src.Read(); _end = true; break; }
            if (c == 'z' && k == 0) { _out[0] = _out[1] = _out[2] = _out[3] = 0; _n = 4; _i = 1; return 0; }
            if (c < '!' || c > 'u') continue;
            g[k++] = c - '!';
        }
        if (k == 0) return -1;
        var m = k;
        for (; k < 5; k++) g[k] = 84;
        uint v = 0;
        for (var j = 0; j < 5; j++) v = unchecked(v * 85 + (uint)g[j]);
        _out[0] = (byte)(v >> 24); _out[1] = (byte)(v >> 16); _out[2] = (byte)(v >> 8); _out[3] = (byte)v;
        _n = m - 1; _i = 0;
        if (_n <= 0) return -1;
        return _out[_i++];
    }
}

public sealed class RunLengthStream(PsStream src) : PsStream
{
    int _lit, _rep, _repByte;
    protected override int ReadRaw()
    {
        if (_lit > 0) { _lit--; return src.Read(); }
        if (_rep > 0) { _rep--; return _repByte; }
        var n = src.Read();
        if (n < 0 || n == 128) return -1;
        if (n < 128) { _lit = n; return src.Read(); }
        _rep = 256 - n; _repByte = src.Read();
        return _repByte;
    }
}

public sealed class LzwStream(PsStream src, bool early = true) : PsStream
{
    readonly List<byte[]> _table = new();
    int _bits = 9, _buf, _nbuf;
    byte[]? _prev, _cur;
    int _ci;
    bool _end;

    void Reset()
    {
        _table.Clear();
        for (var i = 0; i < 256; i++) _table.Add([(byte)i]);
        _table.Add([]); _table.Add([]);
        _bits = 9; _prev = null;
    }

    int Code()
    {
        while (_nbuf < _bits)
        {
            var b = src.Read();
            if (b < 0) return -1;
            _buf = _buf << 8 | b; _nbuf += 8;
        }
        var c = _buf >> (_nbuf - _bits) & ((1 << _bits) - 1);
        _nbuf -= _bits;
        return c;
    }

    protected override int ReadRaw()
    {
        if (_cur is not null && _ci < _cur.Length) return _cur[_ci++];
        if (_end) return -1;
        if (_table.Count == 0) Reset();
        while (true)
        {
            var c = Code();
            if (c < 0 || c == 257) { _end = true; return -1; }
            if (c == 256) { Reset(); continue; }
            byte[] e;
            if (c < _table.Count) e = _table[c];
            else if (_prev is not null) e = [.. _prev, _prev[0]];
            else { _end = true; return -1; }
            if (_prev is not null && _table.Count < 4096) _table.Add([.. _prev, e[0]]);
            _prev = e;
            var n = _table.Count + (early ? 1 : 0);
            _bits = n > 2048 ? 12 : n > 1024 ? 11 : n > 512 ? 10 : 9;
            _cur = e; _ci = 0;
            if (e.Length > 0) return _cur[_ci++];
        }
    }
}

public sealed class FlateStream : PsStream
{
    readonly ZLibStream _z;
    public FlateStream(PsStream src) => _z = new ZLibStream(new Adapter(src), CompressionMode.Decompress);
    protected override int ReadRaw() { try { return _z.ReadByte(); } catch (InvalidDataException) { return -1; } }

    sealed class Adapter(PsStream s) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => s.ReadInto(buffer, offset, count);
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}

/// <summary>SubFileDecode: up to EODCount occurrences of EODString, or EODCount bytes when the string is empty.</summary>
public sealed class SubFileStream(PsStream src, int count, byte[] eod) : PsStream
{
    readonly Queue<int> _q = new();
    readonly int _count = count;
    int _left = count, _found;
    bool _end;
    protected override int ReadRaw()
    {
        if (_q.Count > 0) return _q.Dequeue();
        if (_end) return -1;
        if (eod.Length == 0)
        {
            if (_count > 0 && _left-- <= 0) { _end = true; return -1; }
            return src.Read();
        }
        // Match the EOD string; on a full match (and the count used up) stop before it.
        var matched = new List<int>();
        while (true)
        {
            var b = src.Read();
            if (b < 0) { _end = true; foreach (var m in matched) _q.Enqueue(m); return _q.Count > 0 ? _q.Dequeue() : -1; }
            if (b == eod[matched.Count])
            {
                matched.Add(b);
                if (matched.Count == eod.Length)
                {
                    if (_found++ >= _count && _count >= 0) { _end = true; return -1; }
                    foreach (var m in matched) _q.Enqueue(m);
                    return _q.Dequeue();
                }
                continue;
            }
            if (matched.Count == 0) return b;
            foreach (var m in matched) _q.Enqueue(m);
            _q.Enqueue(b);
            return _q.Dequeue();
        }
    }
}

/// <summary>The eexec decryption (r = 55665), hex or binary, skipping the 4 random bytes.</summary>
public sealed class EexecStream : PsStream
{
    readonly PsStream _src;
    ushort _r = 55665;
    readonly bool _hex;
    public EexecStream(PsStream src)
    {
        _src = src;
        // Whitespace before the encrypted part is not part of it.
        while (_src.Peek() is ' ' or '\t' or '\r' or '\n') _src.Read();
        var first = new int[4];
        for (var i = 0; i < 4; i++) first[i] = _src.Read();
        _hex = first.All(c => AsciiHexStream.Hex(c) >= 0);
        // Put the 4 back by decoding them here: they are the random prefix (hex: 2 bytes so far).
        if (_hex)
        {
            Dec((byte)(AsciiHexStream.Hex(first[0]) << 4 | AsciiHexStream.Hex(first[1])));
            Dec((byte)(AsciiHexStream.Hex(first[2]) << 4 | AsciiHexStream.Hex(first[3])));
            Dec(RawByte()); Dec(RawByte());
        }
        else foreach (var c in first) Dec((byte)c);
    }

    byte RawByte()
    {
        if (!_hex) { var b = _src.Read(); return (byte)(b < 0 ? 0 : b); }
        int hi = -1;
        while (true)
        {
            var c = _src.Read();
            if (c < 0) return 0;
            var v = AsciiHexStream.Hex(c);
            if (v < 0) continue;
            if (hi < 0) hi = v; else return (byte)(hi << 4 | v);
        }
    }

    byte Dec(byte c)
    {
        var p = (byte)(c ^ (_r >> 8));
        _r = (ushort)((c + _r) * 52845 + 22719);
        return p;
    }

    protected override int ReadRaw()
    {
        if (_src.Peek() < 0) return -1;
        return Dec(RawByte());
    }
}

/// <summary>A writable string target (for <c>(...)</c> output filters and <c>%stdout</c>): kept, never read.</summary>
public sealed class NullStream : PsStream
{
    protected override int ReadRaw() => -1;
}
