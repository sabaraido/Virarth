using System.Runtime.CompilerServices;
using Virarth.Print.PostScript;

namespace Virarth.Print.Raster;

/// <summary>Pages as RGB pictures at <see cref="Dpi"/>: anti-aliased fills (4 sample rows a pixel), strokes as fills,
/// clip as a coverage mask, uncolored glyphs cached as masks per size and quarter-pixel position.</summary>
public sealed class RasterDevice : IPsDevice
{
    public readonly int Dpi;
    readonly double _s;
    double _wPt = 595.28, _hPt = 841.89;
    int _w, _h;
    byte[]? _rgb;
    bool _dirty;
    readonly List<byte[]> _pngs = new();

    public RasterDevice(int dpi = 300) { Dpi = dpi; _s = dpi / 72.0; }

    public IReadOnlyList<byte[]> Pages => _pngs;
    public bool PageDirty => _dirty;
    public bool Capturing => _rec.Count > 0;

    public void PageSize(double w, double h)
    {
        if (_rgb is not null && !_dirty) _rgb = null;
        _wPt = w; _hPt = h;
    }

    Matrix ToPx => new(_s, 0, 0, -_s, 0, _hPt * _s);

    byte[] Page()
    {
        if (_rgb is null)
        {
            _w = Math.Max(1, (int)Math.Round(_wPt * _s));
            _h = Math.Max(1, (int)Math.Round(_hPt * _s));
            _rgb = new byte[_w * _h * 3];
            Array.Fill(_rgb, (byte)255);
        }
        return _rgb;
    }

    public void ShowPage()
    {
        var rgb = Page();
        _pngs.Add(Png.Encode(rgb, _w, _h, Dpi));
        _rgb = null;
        _dirty = false;
    }

    public void Finish()
    {
        if (_dirty || _pngs.Count == 0) ShowPage();
    }


    /// <summary>Coverage (0-255) over a pixel rectangle; <see cref="A"/> null is full coverage of the rectangle.</summary>
    sealed class Mask(int x0, int y0, int w, int h, byte[]? a)
    {
        public readonly int X0 = x0, Y0 = y0, W = w, H = h;
        public readonly byte[]? A = a;
        public int At(int x, int y) => x < X0 || y < Y0 || x >= X0 + W || y >= Y0 + H ? 0 : A is null ? 255 : A[(y - Y0) * W + x - X0];
        public static readonly Mask None = new(0, 0, 0, 0, null);
    }

    struct Edge { public double X0, Y0, X1, Y1; public int Dir; }

    static void AddCurve(List<Edge> edges, double x0, double y0, Seg s)
    {
        var dd = Math.Max(Math.Abs(x0 - 2 * s.X1 + s.X2) + Math.Abs(y0 - 2 * s.Y1 + s.Y2),
                          Math.Abs(s.X1 - 2 * s.X2 + s.X3) + Math.Abs(s.Y1 - 2 * s.Y2 + s.Y3));
        var n = (int)Math.Clamp(Math.Ceiling(Math.Sqrt(dd * 0.75 / 0.2)), 1, 200);
        double px = x0, py = y0;
        for (var i = 1; i <= n; i++)
        {
            var t = (double)i / n; var u = 1 - t;
            var x = u * u * u * x0 + 3 * u * u * t * s.X1 + 3 * u * t * t * s.X2 + t * t * t * s.X3;
            var y = u * u * u * y0 + 3 * u * u * t * s.Y1 + 3 * u * t * t * s.Y2 + t * t * t * s.Y3;
            AddLine(edges, px, py, x, y);
            px = x; py = y;
        }
    }

    static void AddLine(List<Edge> edges, double x0, double y0, double x1, double y1)
    {
        if (y0 == y1 || double.IsNaN(x0 + y0 + x1 + y1)) return;
        edges.Add(y0 < y1 ? new Edge { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Dir = 1 } : new Edge { X0 = x1, Y0 = y1, X1 = x0, Y1 = y0, Dir = -1 });
    }

    static List<Edge> Edges(PathData px)
    {
        var edges = new List<Edge>();
        double cx = 0, cy = 0, sx = 0, sy = 0;
        var open = false;
        foreach (var s in px.Segs)
        {
            switch (s.Op)
            {
                case SegOp.Move:
                    if (open) AddLine(edges, cx, cy, sx, sy);
                    cx = sx = s.X1; cy = sy = s.Y1; open = true;
                    break;
                case SegOp.Line: AddLine(edges, cx, cy, s.X1, s.Y1); cx = s.X1; cy = s.Y1; break;
                case SegOp.Curve: AddCurve(edges, cx, cy, s); cx = s.X3; cy = s.Y3; break;
                case SegOp.Close: AddLine(edges, cx, cy, sx, sy); cx = sx; cy = sy; break;
            }
        }
        if (open) AddLine(edges, cx, cy, sx, sy);
        return edges;
    }

    const int Sub = 4;

    /// <summary>The coverage of a path given in pixels, within the rectangle (bx0, by0)-(bx1, by1).</summary>
    static Mask? Coverage(PathData px, bool evenOdd, int bx0, int by0, int bx1, int by1)
    {
        var edges = Edges(px);
        if (edges.Count == 0) return null;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var e in edges)
        {
            minX = Math.Min(minX, Math.Min(e.X0, e.X1)); maxX = Math.Max(maxX, Math.Max(e.X0, e.X1));
            minY = Math.Min(minY, e.Y0); maxY = Math.Max(maxY, e.Y1);
        }
        int x0 = Math.Max(bx0, (int)Math.Floor(minX)), x1 = Math.Min(bx1, (int)Math.Ceiling(maxX));
        int y0 = Math.Max(by0, (int)Math.Floor(minY)), y1 = Math.Min(by1, (int)Math.Ceiling(maxY));
        if (x1 <= x0 || y1 <= y0) return null;
        int w = x1 - x0, h = y1 - y0;
        var a = new byte[w * h];
        var acc = new float[w + 1];
        edges.Sort((p, q) => p.Y0.CompareTo(q.Y0));
        var active = new List<Edge>();
        var next = 0;
        var xs = new List<(double x, int dir)>();
        const float wt = 1f / Sub;
        for (var y = y0; y < y1; y++)
        {
            for (var k = 0; k < Sub; k++)
            {
                var sy = y + (k + 0.5) / Sub;
                while (next < edges.Count && edges[next].Y0 <= sy) active.Add(edges[next++]);
                active.RemoveAll(e => e.Y1 <= sy);
                xs.Clear();
                foreach (var e in active)
                    if (e.Y0 <= sy) xs.Add((e.X0 + (sy - e.Y0) * (e.X1 - e.X0) / (e.Y1 - e.Y0), e.Dir));
                if (xs.Count < 2) continue;
                xs.Sort((p, q) => p.x.CompareTo(q.x));
                var wind = 0;
                double start = 0;
                foreach (var (x, dir) in xs)
                {
                    var was = evenOdd ? (wind & 1) != 0 : wind != 0;
                    wind += dir;
                    var now = evenOdd ? (wind & 1) != 0 : wind != 0;
                    if (!was && now) start = x;
                    else if (was && !now) Span(acc, w, start - x0, x - x0, wt);
                }
            }
            var row = (y - y0) * w;
            for (var i = 0; i < w; i++)
            {
                var v = acc[i] * 255 + 0.5f;
                a[row + i] = (byte)(v > 255 ? 255 : v);
                acc[i] = 0;
            }
        }
        return new Mask(x0, y0, w, h, a);
    }

    static void Span(float[] acc, int w, double xa, double xb, float wt)
    {
        if (xa < 0) xa = 0;
        if (xb > w) xb = w;
        if (xb <= xa) return;
        int ia = (int)xa, ib = (int)xb;
        if (ia == ib) { acc[ia] += (float)(xb - xa) * wt; return; }
        acc[ia] += (float)(ia + 1 - xa) * wt;
        for (var i = ia + 1; i < ib; i++) acc[i] += wt;
        if (ib < w) acc[ib] += (float)(xb - ib) * wt;
    }


    readonly ConditionalWeakTable<ClipNode, Mask> _clips = new();

    Mask? Clip(ClipNode? node)
    {
        if (node is null) return null;
        if (_clips.TryGetValue(node, out var m)) return m;
        Page();
        var parent = Clip(node.Parent);
        var px = node.Path.Transform(ToPx);
        Mask mine = Rect(px) is var (rx0, ry0, rx1, ry1)
            ? new Mask(rx0, ry0, Math.Max(0, rx1 - rx0), Math.Max(0, ry1 - ry0), null)
            : Coverage(px, node.EvenOdd, 0, 0, _w, _h) ?? Mask.None;
        m = parent is null ? mine : Intersect(parent, mine);
        _clips.AddOrUpdate(node, m);
        return m;
    }

    (int, int, int, int)? Rect(PathData px)
    {
        var pts = new List<(double x, double y)>();
        foreach (var s in px.Segs)
        {
            if (s.Op == SegOp.Curve) return null;
            if (s.Op == SegOp.Move && pts.Count > 0) return null;
            if (s.Op != SegOp.Close) pts.Add((s.X1, s.Y1));
        }
        if (pts.Count == 5 && Math.Abs(pts[4].x - pts[0].x) < 1e-6 && Math.Abs(pts[4].y - pts[0].y) < 1e-6) pts.RemoveAt(4);
        if (pts.Count != 4) return null;
        for (var i = 0; i < 4; i++)
        {
            var (ax, ay) = pts[i]; var (bx, by) = pts[(i + 1) % 4];
            if (Math.Abs(ax - bx) > 1e-6 && Math.Abs(ay - by) > 1e-6) return null;
        }
        double x0 = pts.Min(p => p.x), x1 = pts.Max(p => p.x), y0 = pts.Min(p => p.y), y1 = pts.Max(p => p.y);
        return (Math.Clamp((int)Math.Round(x0), 0, _w), Math.Clamp((int)Math.Round(y0), 0, _h),
                Math.Clamp((int)Math.Round(x1), 0, _w), Math.Clamp((int)Math.Round(y1), 0, _h));
    }

    static Mask Intersect(Mask p, Mask q)
    {
        int x0 = Math.Max(p.X0, q.X0), y0 = Math.Max(p.Y0, q.Y0);
        int x1 = Math.Min(p.X0 + p.W, q.X0 + q.W), y1 = Math.Min(p.Y0 + p.H, q.Y0 + q.H);
        if (x1 <= x0 || y1 <= y0) return Mask.None;
        if (p.A is null && q.A is null) return new Mask(x0, y0, x1 - x0, y1 - y0, null);
        var a = new byte[(x1 - x0) * (y1 - y0)];
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
                a[(y - y0) * (x1 - x0) + x - x0] = (byte)(p.At(x, y) * q.At(x, y) / 255);
        return new Mask(x0, y0, x1 - x0, y1 - y0, a);
    }


    static (byte r, byte g, byte b) Rgb(PsColor? c)
    {
        var k = c ?? PsColor.Black;
        static byte B(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 0, 255);
        return k.N switch
        {
            3 => (B(k.C0), B(k.C1), B(k.C2)),
            4 => (B(1 - Math.Min(1, k.C0 + k.C3)), B(1 - Math.Min(1, k.C1 + k.C3)), B(1 - Math.Min(1, k.C2 + k.C3))),
            _ => (B(k.C0), B(k.C0), B(k.C0)),
        };
    }

    void Paint(Mask m, int dx, int dy, (byte r, byte g, byte b) c, Mask? clip)
    {
        var rgb = Page();
        int x0 = Math.Max(0, m.X0 + dx), y0 = Math.Max(0, m.Y0 + dy);
        int x1 = Math.Min(_w, m.X0 + dx + m.W), y1 = Math.Min(_h, m.Y0 + dy + m.H);
        if (clip is not null)
        {
            x0 = Math.Max(x0, clip.X0); y0 = Math.Max(y0, clip.Y0);
            x1 = Math.Min(x1, clip.X0 + clip.W); y1 = Math.Min(y1, clip.Y0 + clip.H);
        }
        if (x1 <= x0 || y1 <= y0) return;
        _dirty = true;
        for (var y = y0; y < y1; y++)
        {
            var mrow = (y - dy - m.Y0) * m.W - dx - m.X0;
            for (var x = x0; x < x1; x++)
            {
                int a = m.A is null ? 255 : m.A[mrow + x];
                if (clip?.A is { } ca) a = a * ca[(y - clip.Y0) * clip.W + x - clip.X0] / 255;
                if (a == 0) continue;
                var o = (y * _w + x) * 3;
                if (a == 255) { rgb[o] = c.r; rgb[o + 1] = c.g; rgb[o + 2] = c.b; continue; }
                rgb[o] = (byte)(rgb[o] + (c.r - rgb[o]) * a / 255);
                rgb[o + 1] = (byte)(rgb[o + 1] + (c.g - rgb[o + 1]) * a / 255);
                rgb[o + 2] = (byte)(rgb[o + 2] + (c.b - rgb[o + 2]) * a / 255);
            }
        }
    }

    public void Fill(PathData path, bool evenOdd, PsColor? color, ClipNode? clip)
    {
        if (Capturing) { _rec.Peek().Add(new FillOp(new PathData(path), evenOdd, color)); return; }
        Page();
        if (Coverage(path.Transform(ToPx), evenOdd, 0, 0, _w, _h) is { } m) Paint(m, 0, 0, Rgb(color), Clip(clip));
    }

    public void Stroke(PathData userPath, Matrix ctm, StrokeStyle style, PsColor? color, ClipNode? clip)
    {
        if (Capturing) { _rec.Peek().Add(new StrokeOp(new PathData(userPath), ctm, style, color)); return; }
        Page();
        var m = ctm.Then(ToPx);
        if (Coverage(Stroker.Outline(userPath, m, style), false, 0, 0, _w, _h) is { } cov) Paint(cov, 0, 0, Rgb(color), Clip(clip));
    }

    public void Image(ImageData img, Matrix unitToDevice, PsColor? maskColor, ClipNode? clip)
    {
        if (Capturing) { _rec.Peek().Add(new ImageOp(img, unitToDevice, maskColor)); return; }
        Page();
        DrawImage(img, unitToDevice.Then(ToPx), maskColor, Clip(clip));
    }

    (int x0, int y0, int x1, int y1)? ImageBox(Matrix u)
    {
        double[] xs = [u.E, u.A + u.E, u.C + u.E, u.A + u.C + u.E], ys = [u.F, u.B + u.F, u.D + u.F, u.B + u.D + u.F];
        int x0 = Math.Max(0, (int)Math.Floor(xs.Min())), x1 = Math.Min(_w, (int)Math.Ceiling(xs.Max()));
        int y0 = Math.Max(0, (int)Math.Floor(ys.Min())), y1 = Math.Min(_h, (int)Math.Ceiling(ys.Max()));
        return x1 > x0 && y1 > y0 ? (x0, y0, x1, y1) : null;
    }

    /// <summary>For each pixel of the image's area: the sample it shows (column, row), or false outside it.</summary>
    static IEnumerable<(int x, int y, int col, int row)> Samples(int iw, int ih, Matrix u, (int x0, int y0, int x1, int y1) box)
    {
        if (u.Inverse() is not { } inv) yield break;
        for (var y = box.y0; y < box.y1; y++)
            for (var x = box.x0; x < box.x1; x++)
            {
                var (uu, vv) = inv.Apply(x + 0.5, y + 0.5);
                if (uu < 0 || uu >= 1 || vv < 0 || vv >= 1) continue;
                var col = (int)(uu * iw);
                var row = (int)((1 - vv) * ih);
                if (row >= ih) row = ih - 1;
                yield return (x, y, col, row);
            }
    }

    static bool MaskBit(ImageData img, int col, int row)
    {
        var rowBytes = (img.Width + 7) / 8;
        var i = row * rowBytes + (col >> 3);
        var bit = i < img.Samples.Length && (img.Samples[i] >> (7 - (col & 7)) & 1) != 0;
        return bit == img.MaskPaintsOnes;
    }

    Mask? MaskCoverage(ImageData img, Matrix u, int bx0, int by0, int bx1, int by1)
    {
        if (ImageBox(u) is not { } b0) return null;
        var b = (Math.Max(b0.x0, bx0), Math.Max(b0.y0, by0), Math.Min(b0.x1, bx1), Math.Min(b0.y1, by1));
        if (b.Item3 <= b.Item1 || b.Item4 <= b.Item2) return null;
        int w = b.Item3 - b.Item1, h = b.Item4 - b.Item2;
        var a = new byte[w * h];
        foreach (var (x, y, col, row) in Samples(img.Width, img.Height, u, b))
            if (MaskBit(img, col, row)) a[(y - b.Item2) * w + x - b.Item1] = 255;
        return new Mask(b.Item1, b.Item2, w, h, a);
    }

    void DrawImage(ImageData img, Matrix u, PsColor? maskColor, Mask? clip)
    {
        if (img.IsMask)
        {
            if (MaskCoverage(img, u, 0, 0, _w, _h) is { } m) Paint(m, 0, 0, Rgb(maskColor), clip);
            return;
        }
        if (ImageBox(u) is not { } box) return;
        var src = ImageSampler.For(img);
        if (src is null) return;
        var rgb = Page();
        _dirty = true;
        if (u.Inverse() is not { } inv) return;
        int iw = src.Width, ih = src.Height;
        for (var y = box.y0; y < box.y1; y++)
        {
            var (u0, v0) = inv.Apply(box.x0 + 0.5, y + 0.5);
            for (var x = box.x0; x < box.x1; x++, u0 += inv.A, v0 += inv.B)
            {
                if (u0 < 0 || u0 >= 1 || v0 < 0 || v0 >= 1) continue;
                var ca = clip is null ? 255 : clip.At(x, y);
                if (ca == 0) continue;
                var row = (int)((1 - v0) * ih);
                if (src.Pixel((int)(u0 * iw), row >= ih ? ih - 1 : row) is not { } px) continue;
                var (r, g, bl) = px;
                var o = (y * _w + x) * 3;
                if (ca == 255) { rgb[o] = r; rgb[o + 1] = g; rgb[o + 2] = bl; continue; }
                rgb[o] = (byte)(rgb[o] + (r - rgb[o]) * ca / 255);
                rgb[o + 1] = (byte)(rgb[o + 1] + (g - rgb[o + 1]) * ca / 255);
                rgb[o + 2] = (byte)(rgb[o + 2] + (bl - rgb[o + 2]) * ca / 255);
            }
        }
    }


    abstract record Op;
    sealed record FillOp(PathData Path, bool EvenOdd, PsColor? Color) : Op;
    sealed record StrokeOp(PathData Path, Matrix Ctm, StrokeStyle Style, PsColor? Color) : Op;
    sealed record ImageOp(ImageData Img, Matrix Unit, PsColor? Color) : Op;
    sealed record CaptureOp(int Id, Matrix M, PsColor? Color) : Op;

    readonly Stack<List<Op>> _rec = new();
    readonly Stack<int> _recIds = new();
    readonly Dictionary<int, List<Op>> _glyphs = new();
    readonly Dictionary<(int, long, long, long, long, int, int), Mask?> _glyphMasks = new();
    int _nextGlyph;

    public int BeginCapture()
    {
        _rec.Push(new List<Op>());
        _recIds.Push(++_nextGlyph);
        return _nextGlyph;
    }

    public void EndCapture(double x0, double y0, double x1, double y1)
    {
        var ops = _rec.Pop();
        var id = _recIds.Pop();
        if (ops.Count > 0) _glyphs[id] = ops;
    }

    bool Uncolored(List<Op> ops) => ops.All(o => o switch
    {
        FillOp f => f.Color is null,
        StrokeOp s => s.Color is null,
        ImageOp i => i.Img.IsMask && i.Color is null,
        CaptureOp c => c.Color is null && _glyphs.TryGetValue(c.Id, out var g) && Uncolored(g),
        _ => false,
    });

    public void DrawCapture(int id, Matrix m, PsColor? color, ClipNode? clip)
    {
        if (Capturing) { _rec.Peek().Add(new CaptureOp(id, m, color)); return; }
        if (!_glyphs.TryGetValue(id, out var ops)) return;
        Page();
        var px = m.Then(ToPx);
        if (Uncolored(ops))
        {
            // Drawn at a whole pixel plus a quarter-pixel step, from a mask kept for that size and step.
            int ix = (int)Math.Floor(px.E), iy = (int)Math.Floor(px.F);
            int fx = (int)((px.E - ix) * 4), fy = (int)((px.F - iy) * 4);
            static long Q(double v) => (long)Math.Round(v * 1e4);
            var key = (id, Q(px.A), Q(px.B), Q(px.C), Q(px.D), fx, fy);
            if (!_glyphMasks.TryGetValue(key, out var gm))
            {
                if (_glyphMasks.Count > 20000) _glyphMasks.Clear();
                gm = GlyphMask(ops, px with { E = fx / 4.0, F = fy / 4.0 });
                _glyphMasks[key] = gm;
            }
            if (gm is not null) Paint(gm, ix, iy, Rgb(color), Clip(clip));
            return;
        }
        foreach (var op in ops)
            switch (op)
            {
                case FillOp f: Fill(f.Path.Transform(m), f.EvenOdd, f.Color ?? color, clip); break;
                case StrokeOp s: Stroke(s.Path, s.Ctm.Then(m), s.Style, s.Color ?? color, clip); break;
                case ImageOp i: Image(i.Img, i.Unit.Then(m), i.Color ?? color, clip); break;
                case CaptureOp c: DrawCapture(c.Id, c.M.Then(m), c.Color ?? color, clip); break;
            }
    }

    /// <summary>The coverage of an uncolored glyph's drawing, with <paramref name="px"/> taking glyph space to pixels.</summary>
    Mask? GlyphMask(List<Op> ops, Matrix px)
    {
        const int big = 1 << 20;
        var parts = new List<Mask>();
        foreach (var op in ops)
        {
            var m = op switch
            {
                FillOp f => Coverage(f.Path.Transform(px), f.EvenOdd, -big, -big, big, big),
                StrokeOp s => Coverage(Stroker.Outline(s.Path, s.Ctm.Then(px), s.Style), false, -big, -big, big, big),
                ImageOp i => MaskCoverageAnywhere(i.Img, i.Unit.Then(px)),
                CaptureOp c => _glyphs.TryGetValue(c.Id, out var g) ? GlyphMask(g, c.M.Then(px)) : null,
                _ => null,
            };
            if (m is not null && m.W > 0 && m.H > 0) parts.Add(m);
        }
        if (parts.Count == 0) return null;
        if (parts.Count == 1) return parts[0];
        int x0 = parts.Min(p => p.X0), y0 = parts.Min(p => p.Y0), x1 = parts.Max(p => p.X0 + p.W), y1 = parts.Max(p => p.Y0 + p.H);
        int w = x1 - x0, h = y1 - y0;
        var a = new byte[w * h];
        foreach (var p in parts)
            for (var y = 0; y < p.H; y++)
                for (var x = 0; x < p.W; x++)
                {
                    var o = (y + p.Y0 - y0) * w + x + p.X0 - x0;
                    var v = p.A is null ? 255 : p.A[y * p.W + x];
                    a[o] = (byte)Math.Min(255, a[o] + v * (255 - a[o]) / 255);
                }
        return new Mask(x0, y0, w, h, a);
    }

    Mask? MaskCoverageAnywhere(ImageData img, Matrix u)
    {
        if (!img.IsMask) return null;
        double[] xs = [u.E, u.A + u.E, u.C + u.E, u.A + u.C + u.E], ys = [u.F, u.B + u.F, u.D + u.F, u.B + u.D + u.F];
        int x0 = (int)Math.Floor(xs.Min()), x1 = (int)Math.Ceiling(xs.Max()), y0 = (int)Math.Floor(ys.Min()), y1 = (int)Math.Ceiling(ys.Max());
        if (x1 <= x0 || y1 <= y0 || (long)(x1 - x0) * (y1 - y0) > 64L << 20) return null;
        int w = x1 - x0, h = y1 - y0;
        var a = new byte[w * h];
        foreach (var (x, y, col, row) in Samples(img.Width, img.Height, u, (x0, y0, x1, y1)))
            if (MaskBit(img, col, row)) a[(y - y0) * w + x - x0] = 255;
        return new Mask(x0, y0, w, h, a);
    }
}
