using System.Globalization;
using System.IO.Compression;
using System.Text;
using Virarth.Print.PostScript;

namespace Virarth.Print.Pdf;

/// <summary>PDF device: everything is in page space; one resource dictionary shared by all pages and forms.</summary>
public sealed class PdfDevice : IPsDevice
{
    sealed class Content
    {
        public readonly StringBuilder S = new();
        public ClipNode? Clip;
        public bool InBlock;
        public string? Fill, StrokeCol;
        public int Precision;
    }

    sealed class Page
    {
        public double W, H;
        public byte[] Data = [];
    }

    readonly List<byte[]?> _objs = [null];      // object 0 is the free head
    readonly List<Page> _pages = new();
    readonly List<(string name, int obj)> _xobjects = new();
    readonly Stack<(Content c, int id)> _captures = new();
    Content _page = new() { Precision = 3 };
    double _w = 595, _h = 842;
    int _nextForm, _nextImage;
    readonly int _resourcesObj;

    public PdfDevice() => _resourcesObj = Reserve();

    public bool PageDirty => _page.S.Length > 0;
    public bool Capturing => _captures.Count > 0;
    Content Cur => _captures.Count > 0 ? _captures.Peek().c : _page;
    public int PageCount => _pages.Count;

    public void PageSize(double w, double h) { _w = w; _h = h; }

    int Reserve() { _objs.Add(null); return _objs.Count - 1; }

    int AddObj(string s) { _objs.Add(Encoding.Latin1.GetBytes(s)); return _objs.Count - 1; }

    int AddStream(string dict, byte[] data, bool compress)
    {
        if (compress) data = Deflate(data);
        var head = Encoding.Latin1.GetBytes("<<" + dict + (compress ? "/Filter/FlateDecode" : "") + "/Length " + data.Length + ">>\nstream\n");
        var tail = "\nendstream"u8.ToArray();
        _objs.Add([.. head, .. data, .. tail]);
        return _objs.Count - 1;
    }

    static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, true)) z.Write(data);
        return ms.ToArray();
    }

    static string N(double v, int prec)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
        var r = Math.Round(v, prec);
        if (r == 0) return "0";
        return r.ToString("0." + new string('#', prec), CultureInfo.InvariantCulture);
    }

    static void PathOps(StringBuilder s, PathData p, int prec)
    {
        foreach (var g in p.Segs)
        {
            switch (g.Op)
            {
                case SegOp.Move: s.Append(N(g.X1, prec)).Append(' ').Append(N(g.Y1, prec)).Append(" m\n"); break;
                case SegOp.Line: s.Append(N(g.X1, prec)).Append(' ').Append(N(g.Y1, prec)).Append(" l\n"); break;
                case SegOp.Curve:
                    s.Append(N(g.X1, prec)).Append(' ').Append(N(g.Y1, prec)).Append(' ').Append(N(g.X2, prec)).Append(' ')
                     .Append(N(g.Y2, prec)).Append(' ').Append(N(g.X3, prec)).Append(' ').Append(N(g.Y3, prec)).Append(" c\n");
                    break;
                case SegOp.Close: s.Append("h\n"); break;
            }
        }
    }

    static string ColorOp(PsColor c, bool stroke) => c.N switch
    {
        1 => N(c.C0, 4) + (stroke ? " G" : " g"),
        3 => N(c.C0, 4) + " " + N(c.C1, 4) + " " + N(c.C2, 4) + (stroke ? " RG" : " rg"),
        _ => N(c.C0, 4) + " " + N(c.C1, 4) + " " + N(c.C2, 4) + " " + N(c.C3, 4) + (stroke ? " K" : " k"),
    };

    /// <summary>Paints happen inside a q…Q block that has the clip; a different clip closes it and opens another.</summary>
    void EnsureClip(Content c, ClipNode? clip)
    {
        if (ReferenceEquals(clip, c.Clip) && (c.InBlock || clip is null)) return;
        if (c.InBlock) { c.S.Append("Q\n"); c.InBlock = false; c.Fill = c.StrokeCol = null; }
        c.Clip = clip;
        if (clip is null) return;
        c.S.Append("q\n");
        c.InBlock = true;
        var chain = new List<ClipNode>();
        for (var n = clip; n is not null; n = n.Parent) chain.Add(n);
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var n = chain[i];
            if (n.Path.Empty) c.S.Append("0 0 m h\n");
            else PathOps(c.S, n.Path, c.Precision);
            c.S.Append(n.EvenOdd ? "W* n\n" : "W n\n");
        }
    }

    void SetFill(Content c, PsColor? color)
    {
        if (color is not { } col) return;
        var op = ColorOp(col, false);
        if (op == c.Fill) return;
        c.S.Append(op).Append('\n');
        c.Fill = op;
    }

    void SetStroke(Content c, PsColor? color)
    {
        if (color is not { } col) return;
        var op = ColorOp(col, true);
        if (op == c.StrokeCol) return;
        c.S.Append(op).Append('\n');
        c.StrokeCol = op;
    }

    public void Fill(PathData path, bool evenOdd, PsColor? color, ClipNode? clip)
    {
        var c = Cur;
        EnsureClip(c, clip);
        SetFill(c, color);
        PathOps(c.S, path, c.Precision);
        c.S.Append(evenOdd ? "f*\n" : "f\n");
    }

    public void Stroke(PathData userPath, Matrix ctm, StrokeStyle st, PsColor? color, ClipNode? clip)
    {
        var c = Cur;
        EnsureClip(c, clip);
        SetStroke(c, color);
        var s = c.S;
        s.Append("q\n").Append(Mat(ctm)).Append(" cm\n");
        s.Append(N(st.Width, 4)).Append(" w ").Append(st.Cap).Append(" J ").Append(st.Join).Append(" j ")
         .Append(N(st.Miter, 3)).Append(" M\n");
        if (st.Dash.Length > 0 && st.Dash.Any(d => d > 0))
            s.Append('[').Append(string.Join(' ', st.Dash.Select(d => N(Math.Abs(d), 4)))).Append("] ").Append(N(st.DashOffset, 4)).Append(" d\n");
        PathOps(s, userPath, 5);
        s.Append("S\nQ\n");
    }

    static string Mat(Matrix m) => $"{N(m.A, 6)} {N(m.B, 6)} {N(m.C, 6)} {N(m.D, 6)} {N(m.E, 4)} {N(m.F, 4)}";

    public void Image(ImageData img, Matrix unit, PsColor? maskColor, ClipNode? clip)
    {
        if (Capturing && img.IsMask)
        {
            // Inside a glyph: an inline image (the glyph becomes a Type 3 font character).
            var cc = Cur;
            var bytes = MaskBytes(img);
            cc.S.Append("q\n").Append(Mat(unit)).Append(" cm\nBI /IM true /W ").Append(img.Width).Append(" /H ").Append(img.Height)
              .Append(" /BPC 1 /F /AHx ID\n").Append(Convert.ToHexString(bytes)).Append(">\nEI\nQ\n");
            return;
        }
        var name = "Im" + ++_nextImage;
        var obj = WriteImage(img);
        _xobjects.Add((name, obj));
        var c = Cur;
        EnsureClip(c, clip);
        if (img.IsMask) SetFill(c, maskColor);
        c.S.Append("q\n").Append(Mat(unit)).Append(" cm\n/").Append(name).Append(" Do\nQ\n");
    }

    int WriteImage(ImageData img)
    {
        var d = new StringBuilder($"/Type/XObject/Subtype/Image/Width {img.Width}/Height {img.Height}");
        if (img.Jpeg is not null)
        {
            d.Append("/BitsPerComponent 8/ColorSpace/").Append(img.Comps switch { 3 => "DeviceRGB", 4 => "DeviceCMYK", _ => "DeviceGray" });
            if (img.Comps == 4) d.Append("/Decode[1 0 1 0 1 0 1 0]");
            d.Append("/Filter/DCTDecode");
            var head = Encoding.Latin1.GetBytes("<<" + d + "/Length " + img.Jpeg.Length + ">>\nstream\n");
            _objs.Add([.. head, .. img.Jpeg, .. "\nendstream"u8.ToArray()]);
            return _objs.Count - 1;
        }
        if (img.IsMask)
        {
            // Inverted here rather than with /Decode[1 0], which some viewers get wrong.
            d.Append("/ImageMask true/BitsPerComponent 1");
        }
        else
        {
            d.Append("/BitsPerComponent ").Append(img.Bpc);
            d.Append("/ColorSpace");
            switch (img.Space)
            {
                case ImageSpace.Rgb: d.Append("/DeviceRGB"); break;
                case ImageSpace.Cmyk: d.Append("/DeviceCMYK"); break;
                case ImageSpace.Indexed:
                    d.Append("[/Indexed/").Append(img.IndexedBase switch { ImageSpace.Gray => "DeviceGray", ImageSpace.Cmyk => "DeviceCMYK", _ => "DeviceRGB" })
                     .Append(' ').Append(img.Hival).Append('<').Append(Convert.ToHexString(img.Lookup)).Append(">]");
                    break;
                default: d.Append("/DeviceGray"); break;
            }
            if (img.Decode is { } dec) d.Append("/Decode[").Append(string.Join(' ', dec.Select(v => N(v, 4)))).Append(']');
            if (img.MaskColor is { Length: > 0 } mc) d.Append("/Mask[").Append(string.Join(' ', mc)).Append(']');
        }
        return AddStream(d.ToString(), img.IsMask ? MaskBytes(img) : Samples(img), true);
    }

    static byte[] Samples(ImageData img)
    {
        var need = (img.Width * img.Comps * img.Bpc + 7) / 8 * img.Height;
        var data = img.Samples.Length >= need ? img.Samples : [.. img.Samples, .. new byte[need - img.Samples.Length]];
        return data.Length > need ? data.AsSpan(0, need).ToArray() : data;
    }

    /// <summary>A mask's bits with 0 = paint (PDF's default), inverted here rather than with /Decode[1 0].</summary>
    static byte[] MaskBytes(ImageData img)
    {
        var need = (img.Width + 7) / 8 * img.Height;
        var data = new byte[need];
        Array.Copy(img.Samples, data, Math.Min(need, img.Samples.Length));
        if (img.MaskPaintsOnes) for (var i = 0; i < data.Length; i++) data[i] = (byte)~data[i];
        return data;
    }

    public int BeginCapture()
    {
        var id = ++_nextForm;
        _captures.Push((new Content { Precision = 5 }, id));
        return id;
    }

    public void EndCapture(double x0, double y0, double x1, double y1)
    {
        var (c, id) = _captures.Pop();
        if (c.InBlock) c.S.Append("Q\n");
        if (c.S.Length == 0) return;
        if (x1 <= x0 || y1 <= y0) (x0, y0, x1, y1) = (-1e4, -1e4, 1e4, 1e4);
        _glyphs[id] = new Glyph { Content = c.S.ToString(), X0 = x0, Y0 = y0, X1 = x1, Y1 = y1 };
    }

    /// <summary>Cached glyphs become Type 3 font characters (form XObjects confused Windows' PDF renderer).</summary>
    public void DrawCapture(int id, Matrix m, PsColor? color, ClipNode? clip)
    {
        if (!_glyphs.TryGetValue(id, out var g)) return;
        if (g.Font < 0)
        {
            if (_t3.Count == 0 || _t3[^1].Count >= 256) _t3.Add(new List<Glyph>());
            g.Font = _t3.Count - 1;
            g.Code = _t3[^1].Count;
            _t3[^1].Add(g);
        }
        var c = Cur;
        EnsureClip(c, clip);
        SetFill(c, color);
        c.S.Append("BT\n/T").Append(g.Font).Append(" 1 Tf\n").Append(Mat(m)).Append(" Tm\n<").Append(g.Code.ToString("X2")).Append("> Tj\nET\n");
    }

    sealed class Glyph
    {
        public string Content = "";
        public double X0, Y0, X1, Y1;
        public int Font = -1, Code;
    }

    readonly Dictionary<int, Glyph> _glyphs = new();
    readonly List<List<Glyph>> _t3 = new();

    void WriteType3Fonts(List<(string name, int obj)> fonts)
    {
        for (var f = 0; f < _t3.Count; f++)
        {
            var glyphs = _t3[f];
            var procs = new StringBuilder();
            for (var i = 0; i < glyphs.Count; i++)
            {
                var g = glyphs[i];
                var head = $"0 0 {N(g.X0, 4)} {N(g.Y0, 4)} {N(g.X1, 4)} {N(g.Y1, 4)} d1\n";
                var obj = AddStream("", Encoding.Latin1.GetBytes(head + g.Content), true);
                procs.Append("/g").Append(i).Append(' ').Append(obj).Append(" 0 R");
            }
            double bx0 = glyphs.Min(g => g.X0), by0 = glyphs.Min(g => g.Y0), bx1 = glyphs.Max(g => g.X1), by1 = glyphs.Max(g => g.Y1);
            var diffs = string.Concat(Enumerable.Range(0, glyphs.Count).Select(i => "/g" + i));
            var widths = string.Join(' ', Enumerable.Repeat("0", glyphs.Count));
            var font = AddObj($"<</Type/Font/Subtype/Type3/FontBBox[{N(bx0, 4)} {N(by0, 4)} {N(bx1, 4)} {N(by1, 4)}]/FontMatrix[1 0 0 1 0 0]" +
                $"/CharProcs<<{procs}>>/Encoding<</Type/Encoding/Differences[0{diffs}]>>/FirstChar 0/LastChar {glyphs.Count - 1}" +
                $"/Widths[{widths}]/Resources {_resourcesObj} 0 R>>");
            fonts.Add(("T" + f, font));
        }
    }

    public void ShowPage()
    {
        var c = _page;
        if (c.InBlock) c.S.Append("Q\n");
        _pages.Add(new Page { W = _w, H = _h, Data = Encoding.Latin1.GetBytes(c.S.ToString()) });
        _page = new Content { Precision = 3 };
    }

    /// <summary>The finished PDF. A page left without showpage is kept; an empty job gives one blank page.</summary>
    public byte[] Finish(string title)
    {
        if (PageDirty || _pages.Count == 0) ShowPage();
        var fonts = new List<(string name, int obj)>();
        WriteType3Fonts(fonts);
        _objs[_resourcesObj] = Encoding.Latin1.GetBytes("<</ProcSet[/PDF/Text/ImageB/ImageC/ImageI]/XObject<<" +
            string.Concat(_xobjects.Select(x => $"/{x.name} {x.obj} 0 R")) + ">>/Font<<" +
            string.Concat(fonts.Select(x => $"/{x.name} {x.obj} 0 R")) + ">>>>");
        var pagesObj = Reserve();
        var kids = new List<int>();
        foreach (var p in _pages)
        {
            var content = AddStream("", p.Data, true);
            kids.Add(AddObj($"<</Type/Page/Parent {pagesObj} 0 R/MediaBox[0 0 {N(p.W, 2)} {N(p.H, 2)}]/Resources {_resourcesObj} 0 R/Contents {content} 0 R>>"));
        }
        _objs[pagesObj] = Encoding.Latin1.GetBytes($"<</Type/Pages/Kids[{string.Join(' ', kids.Select(k => k + " 0 R"))}]/Count {kids.Count}>>");
        var catalog = AddObj($"<</Type/Catalog/Pages {pagesObj} 0 R>>");
        var info = AddObj($"<</Title({Escape(title)})/Producer(Virarth)/CreationDate(D:{DateTime.Now:yyyyMMddHHmmss})>>");

        using var ms = new MemoryStream();
        void W(string s) => ms.Write(Encoding.Latin1.GetBytes(s));
        W("%PDF-1.4\n");
        ms.Write([(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
        var offsets = new long[_objs.Count];
        for (var i = 1; i < _objs.Count; i++)
        {
            offsets[i] = ms.Position;
            W($"{i} 0 obj\n");
            ms.Write(_objs[i] ?? "null"u8.ToArray());
            W("\nendobj\n");
        }
        var xref = ms.Position;
        W($"xref\n0 {_objs.Count}\n0000000000 65535 f \n");
        for (var i = 1; i < _objs.Count; i++) W($"{offsets[i]:D10} 00000 n \n");
        W($"trailer\n<</Size {_objs.Count}/Root {catalog} 0 R/Info {info} 0 R>>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }

    static string Escape(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (ch is '(' or ')' or '\\') sb.Append('\\').Append(ch);
            else if (ch < 32 || ch > 126) sb.Append('?');
            else sb.Append(ch);
        }
        return sb.ToString();
    }
}
