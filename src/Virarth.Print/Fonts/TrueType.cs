using Virarth.Print.PostScript;

namespace Virarth.Print.Fonts;

/// <summary>A file, or a Type 42 font's sfnts strings (which the driver may still be filling in).</summary>
public interface IBytes
{
    int Length { get; }
    byte this[int i] { get; }
}

public sealed class ArrayBytes(byte[] b) : IBytes
{
    public int Length => b.Length;
    public byte this[int i] => (uint)i < (uint)b.Length ? b[i] : (byte)0;
}

/// <summary>A Type 42 font's sfnts, read in place. An odd-length string has a padding byte at its end.</summary>
public sealed class SfntsBytes : IBytes
{
    readonly PsString[] _parts;
    readonly int[] _start;
    public SfntsBytes(PsArray sfnts)
    {
        _parts = sfnts.All().OfType<PsString>().ToArray();
        _start = new int[_parts.Length + 1];
        for (var i = 0; i < _parts.Length; i++) _start[i + 1] = _start[i] + (_parts[i].Len & ~1);
    }
    public int Length => _start[^1];
    public byte this[int i]
    {
        get
        {
            if (i < 0 || i >= Length) return 0;
            var k = Array.BinarySearch(_start, i);
            if (k < 0) k = ~k - 1;
            while (k + 1 < _start.Length && _start[k + 1] <= i) k++;
            return _parts[k][i - _start[k]];
        }
    }
}

/// <summary>Reads glyf, hmtx and the Unicode cmap; glyph space in em units, as Type 42 uses.</summary>
public sealed class TrueTypeFont
{
    readonly IBytes _b;
    readonly Dictionary<string, (int off, int len)> _tables = new();
    public readonly int UnitsPerEm = 1000;
    readonly bool _longLoca;
    readonly int _numHMetrics;
    readonly Dictionary<int, int> _cmap = new();
    readonly Dictionary<int, (PathData path, double adv)> _cache = new();
    public readonly bool Symbol;

    public TrueTypeFont(IBytes b, int fontIndex = 0)
    {
        _b = b;
        var dir = 0;
        if (Tag(0) == "ttcf")
        {
            var n = U32(8);
            dir = (int)U32(12 + 4 * Math.Min(fontIndex, (int)n - 1));
        }
        var numTables = U16(dir + 4);
        for (var i = 0; i < numTables; i++)
        {
            var r = dir + 12 + 16 * i;
            _tables[Tag(r)] = ((int)U32(r + 8), (int)U32(r + 12));
        }
        if (_tables.TryGetValue("head", out var head))
        {
            UnitsPerEm = U16(head.off + 18);
            if (UnitsPerEm == 0) UnitsPerEm = 1000;
            _longLoca = S16(head.off + 50) != 0;
        }
        if (_tables.TryGetValue("hhea", out var hhea)) _numHMetrics = U16(hhea.off + 34);
        Symbol = ReadCmap();
    }

    public bool Has(string table) => _tables.ContainsKey(table);

    string Tag(int o) => new([(char)_b[o], (char)_b[o + 1], (char)_b[o + 2], (char)_b[o + 3]]);
    int U16(int o) => _b[o] << 8 | _b[o + 1];
    short S16(int o) => (short)U16(o);
    uint U32(int o) => (uint)(_b[o] << 24 | _b[o + 1] << 16 | _b[o + 2] << 8 | _b[o + 3]);

    bool ReadCmap()
    {
        if (!_tables.TryGetValue("cmap", out var t)) return false;
        var n = U16(t.off + 2);
        int best = -1, bestRank = -1;
        var symbol = false;
        for (var i = 0; i < n; i++)
        {
            var r = t.off + 4 + 8 * i;
            int pid = U16(r), eid = U16(r + 2);
            var off = t.off + (int)U32(r + 4);
            var fmt = U16(off);
            var rank = (pid, eid, fmt) switch
            {
                (3, 10, 12) => 5,
                (0, _, 12) => 4,
                (3, 1, 4) => 3,
                (0, _, 4) => 2,
                (3, 0, 4) => 1,
                _ => -1,
            };
            if (rank > bestRank) { bestRank = rank; best = off; symbol = pid == 3 && eid == 0; }
        }
        if (best < 0) return false;
        var f = U16(best);
        if (f == 4)
        {
            var segX2 = U16(best + 6);
            var ends = best + 14; var starts = ends + segX2 + 2; var deltas = starts + segX2; var ranges = deltas + segX2;
            for (var s = 0; s < segX2 / 2; s++)
            {
                int end = U16(ends + 2 * s), start = U16(starts + 2 * s), delta = S16(deltas + 2 * s), ro = U16(ranges + 2 * s);
                if (start == 0xFFFF) continue;
                for (var c = start; c <= end; c++)
                {
                    int g;
                    if (ro == 0) g = (c + delta) & 0xFFFF;
                    else
                    {
                        var p = ranges + 2 * s + ro + 2 * (c - start);
                        g = U16(p);
                        if (g != 0) g = (g + delta) & 0xFFFF;
                    }
                    if (g != 0) _cmap.TryAdd(c, g);
                }
            }
        }
        else if (f == 12)
        {
            var groups = (int)U32(best + 12);
            for (var i = 0; i < groups; i++)
            {
                var r = best + 16 + 12 * i;
                uint s = U32(r), e = U32(r + 4), g = U32(r + 8);
                for (var c = s; c <= e && c - s < 70000; c++) _cmap.TryAdd((int)c, (int)(g + c - s));
            }
        }
        return symbol;
    }

    /// <summary>Symbol fonts map their codes at F000h.</summary>
    public int GlyphOf(int unicode)
    {
        if (_cmap.TryGetValue(unicode, out var g)) return g;
        if (Symbol && _cmap.TryGetValue(0xF000 + (unicode & 0xFF), out g)) return g;
        return 0;
    }

    public double Advance(int gid)
    {
        if (!_tables.TryGetValue("hmtx", out var t) || _numHMetrics == 0) return 0.5;
        var i = Math.Min(gid, _numHMetrics - 1);
        return U16(t.off + 4 * i) / (double)UnitsPerEm;
    }

    (int off, int len) GlyphRange(int gid)
    {
        if (!_tables.TryGetValue("loca", out var loca) || !_tables.TryGetValue("glyf", out var glyf)) return (0, 0);
        int a, b;
        if (_longLoca) { a = (int)U32(loca.off + 4 * gid); b = (int)U32(loca.off + 4 * gid + 4); }
        else { a = U16(loca.off + 2 * gid) * 2; b = U16(loca.off + 2 * gid + 2) * 2; }
        if (b <= a) return (0, 0);
        return (glyf.off + a, b - a);
    }

    public (PathData path, double adv) Glyph(int gid, bool cache = true)
    {
        if (cache && _cache.TryGetValue(gid, out var c)) return c;
        var p = new PathData();
        try { AddGlyph(p, gid, Matrix.Scale(1.0 / UnitsPerEm, 1.0 / UnitsPerEm), 0); }
        catch (IndexOutOfRangeException) { }
        var r = (p, Advance(gid));
        // An empty glyph may not have been sent yet (Type 42 fonts grow): not kept.
        if (cache && !p.Empty) _cache[gid] = r;
        return r;
    }

    void AddGlyph(PathData p, int gid, Matrix m, int depth)
    {
        if (depth > 8) return;
        var (o, len) = GlyphRange(gid);
        if (len == 0) return;
        int contours = S16(o);
        if (contours >= 0) Simple(p, o, contours, m);
        else Composite(p, o, m, depth);
    }

    void Simple(PathData p, int o, int contours, Matrix m)
    {
        var endPts = new int[contours];
        for (var i = 0; i < contours; i++) endPts[i] = U16(o + 10 + 2 * i);
        var n = contours == 0 ? 0 : endPts[^1] + 1;
        var q = o + 10 + 2 * contours;
        q += 2 + U16(q);                    // instructions
        var flags = new byte[n];
        for (var i = 0; i < n;)
        {
            var f = _b[q++];
            flags[i++] = f;
            if ((f & 8) != 0) { var r = _b[q++]; while (r-- > 0 && i < n) flags[i++] = f; }
        }
        var xs = new int[n]; var ys = new int[n];
        int v = 0;
        for (var i = 0; i < n; i++)
        {
            var f = flags[i];
            if ((f & 2) != 0) { var d = _b[q++]; v += (f & 16) != 0 ? d : -d; }
            else if ((f & 16) == 0) { v += S16(q); q += 2; }
            xs[i] = v;
        }
        v = 0;
        for (var i = 0; i < n; i++)
        {
            var f = flags[i];
            if ((f & 4) != 0) { var d = _b[q++]; v += (f & 32) != 0 ? d : -d; }
            else if ((f & 32) == 0) { v += S16(q); q += 2; }
            ys[i] = v;
        }
        var start = 0;
        foreach (var end in endPts)
        {
            Contour(p, xs, ys, flags, start, end, m);
            start = end + 1;
        }
    }

    static void Contour(PathData p, int[] xs, int[] ys, byte[] flags, int s, int e, Matrix m)
    {
        var count = e - s + 1;
        if (count <= 0) return;
        (double x, double y) P(int i) => m.Apply(xs[s + i % count], ys[s + i % count]);
        bool On(int i) => (flags[s + i % count] & 1) != 0;
        // Start on an on-curve point (or the midpoint of two off-curve ones).
        int first = -1;
        for (var i = 0; i < count; i++) if (On(i)) { first = i; break; }
        (double x, double y) start;
        if (first < 0)
        {
            var a = P(0); var b = P(1);
            start = ((a.x + b.x) / 2, (a.y + b.y) / 2);
            first = 0;
        }
        else start = P(first);
        p.Move(start.x, start.y);
        var cur = start;
        (double x, double y)? ctrl = null;
        for (var k = 1; k <= count; k++)
        {
            var i = first + k;
            var pt = P(i);
            if (On(i))
            {
                if (ctrl is { } c) Quad(p, cur, c, pt); else p.Line(pt.x, pt.y);
                ctrl = null;
                cur = pt;
            }
            else
            {
                if (ctrl is { } c)
                {
                    var mid = ((c.x + pt.x) / 2, (c.y + pt.y) / 2);
                    Quad(p, cur, c, mid);
                    cur = mid;
                }
                ctrl = pt;
            }
        }
        if (ctrl is { } last) Quad(p, cur, last, start);
        p.Close();
    }

    static void Quad(PathData p, (double x, double y) a, (double x, double y) c, (double x, double y) b) =>
        p.Curve(a.x + 2.0 / 3 * (c.x - a.x), a.y + 2.0 / 3 * (c.y - a.y), b.x + 2.0 / 3 * (c.x - b.x), b.y + 2.0 / 3 * (c.y - b.y), b.x, b.y);

    void Composite(PathData p, int o, Matrix m, int depth)
    {
        var q = o + 10;
        while (true)
        {
            int flags = U16(q), gid = U16(q + 2);
            q += 4;
            double dx, dy;
            if ((flags & 1) != 0) { dx = S16(q); dy = S16(q + 2); q += 4; }
            else { dx = (sbyte)_b[q]; dy = (sbyte)_b[q + 1]; q += 2; }
            double a = 1, b = 0, c = 0, d = 1;
            if ((flags & 8) != 0) { a = d = F2Dot14(q); q += 2; }
            else if ((flags & 0x40) != 0) { a = F2Dot14(q); d = F2Dot14(q + 2); q += 4; }
            else if ((flags & 0x80) != 0) { a = F2Dot14(q); b = F2Dot14(q + 2); c = F2Dot14(q + 4); d = F2Dot14(q + 6); q += 8; }
            if ((flags & 2) == 0) dx = dy = 0;     // point matching: not supported
            AddGlyph(p, gid, new Matrix(a, b, c, d, dx, dy).Then(m), depth + 1);
            if ((flags & 0x20) == 0) break;
        }
    }

    double F2Dot14(int o) => S16(o) / 16384.0;
}
