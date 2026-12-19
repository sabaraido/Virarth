using Virarth.Print.Fonts;

namespace Virarth.Print.PostScript;

public sealed partial class PsInterp
{
    /// <summary>A font's C# side; copies (scalefont, re-encoding) share it and its glyph cache.</summary>
    abstract class FontKind
    {
        public readonly Dictionary<object, (int form, double wx, double wy)> Cache = new();
    }
    sealed class Type3Kind : FontKind;
    sealed class CompositeKind : FontKind;
    sealed class OutlineKind(Func<PsDict, PsObj, (PathData path, double wx)?> glyph, bool vertical = false) : FontKind
    {
        public readonly Func<PsDict, PsObj, (PathData path, double wx)?> Glyph = glyph;
        /// <summary>Vertical ("-V"): the glyph function returns placed paths and the advance is down.</summary>
        public readonly bool Vertical = vertical;
    }

    sealed class GlyphCtx
    {
        public double Wx, Wy;
        public double X0, Y0, X1 = 1, Y1 = 1;
        public bool HasBox;
    }
    readonly Stack<GlyphCtx> _glyphCtx = new();
    int _fontIds;

    void DefineFonts()
    {
        Def("definefont", ps =>
        {
            var f = ps.Pop<PsDict>(); var key = ps.Pop();
            ps.PrepareFont(f);
            ps.FontDirectory.Put(key, f);
            ps._resources["Font"].Put(key, f);
            ps.Push(f);
        });
        Def("undefinefont", ps =>
        {
            var key = ps.Pop();
            ps.FontDirectory.D.Remove(PsDict.Key(key));
            ps._resources["Font"].D.Remove(PsDict.Key(key));
        });
        Def("findfont", ps => ps.Push(ps.FindFont(ps.Pop())));
        Def("scalefont", ps =>
        {
            var s = ps.PopNum(); var f = ps.Pop<PsDict>();
            ps.Push(MakeFont(f, Matrix.Scale(s, s)));
        });
        Def("makefont", ps => { var m = ps.PopMatrix(); var f = ps.Pop<PsDict>(); ps.Push(MakeFont(f, m)); });
        Def("setfont", ps => ps.G.Font = ps.Pop<PsDict>());
        Def("currentfont", ps => ps.Push(ps.G.Font ?? ps.FindFont(PsName.Of("Courier"))));
        Def("rootfont", ps => ps.Push(ps.G.Font ?? ps.FindFont(PsName.Of("Courier"))));
        Def("selectfont", ps =>
        {
            var size = ps.Pop(); var key = ps.Pop();
            var f = ps.FindFont(key);
            ps.G.Font = size is PsArray m ? MakeFont(f, Matrix.From(m)) : MakeFont(f, Matrix.Scale(Num(size), Num(size)));
        });
        Def("composefont", ps =>
        {
            var fonts = ps.Pop<PsArray>(); var cmap = ps.Pop(); var key = ps.Pop();
            var f = new PsDict(10);
            f.Put("FontType", PsInt.Of(0));
            f.Put("FMapType", PsInt.Of(9));
            f.Put("FontMatrix", Matrix.Identity.ToArray());
            f.Put("FontName", key);
            var cm = cmap is PsDict cd ? cd : ps._resources["CMap"].Get(cmap) as PsDict ?? ps.HostCMap(cmap.ToString()!);
            if (cm is not null) f.Put("CMap", cm);
            var dep = fonts.All().Select(o => o is PsDict d ? d
                : (PsObj?)ps._resources["CIDFont"].Get(o) ?? ps.HostCidFont(o.ToString()!) ?? ps.FindFont(o)).ToArray();
            // Japanese CMap over a Japanese CIDFont: drawn with the host font by the CMap's coding.
            var cmapName = cm?.Get("CMapName")?.ToString() ?? (cmap is PsDict ? null : cmap.ToString());
            var jcmap = cmapName is null ? null : JapaneseFonts.CMap(cmapName);
            var wmode = cm?.Get("WMode") is PsInt wm && wm.V == 1 || jcmap is { vertical: true };
            if (jcmap is { } jc && dep.Length > 0 && dep[0] is PsDict sent && !sent.Has("VirarthHostCID") && sent.Has("CIDFontType")
                && AdobeJapan1.Known(sent))
            {
                // Japanese CMap over a sent Adobe-Japan1 CIDFont: CMap coding -> CID via Adobe's table, the font's own glyphs.
                f.Put("VirarthCoding", PsInt.Of((int)jc.coding));
            }
            else if (jcmap is not null && dep.Length > 0 && dep[0] is PsDict cid
                && (cid.Has("VirarthHostCID") || cid.Has("CIDFontType")))
            {
                var face = (cid.Get("CIDFontName") ?? cid.Get("FontName"))?.ToString() ?? "";
                // A downloaded CIDFont named after its TrueType (MSTT31...) or anything not Japanese: Gothic.
                if (!JapaneseFonts.IsFace(face)) face = face.Contains("Min", StringComparison.OrdinalIgnoreCase) ? "Ryumin-Light" : "GothicBBB-Medium";
                var hf = ps.HostFont(face + "-" + cmapName);
                hf.Put("FontName", key);
                ps.FontDirectory.Put(key, hf);
                ps._resources["Font"].Put(key, hf);
                ps.Push(hf);
                return;
            }
            // Printer CIDFont under a CID-giving CMap (Identity-H...): glyphs by CID via Adobe's CID -> Unicode table.
            // A sent CIDFont written down the page: its glyphs turned and placed for vertical writing.
            for (var i = 0; i < dep.Length; i++)
                if (dep[i] is PsDict hc && hc.Has("VirarthHostCID"))
                {
                    var copy = new PsDict(hc.D.Count + 1);
                    foreach (var kv in hc.D) copy.D[kv.Key] = kv.Value;
                    copy.FontData = ps.HostKind(hc.Get("CIDFontName")!.ToString() + "-H", cids: true, vertical: wmode);
                    dep[i] = copy;
                }
                else if (wmode && dep[i] is PsDict sc && sc.Has("CIDFontType") && ps.VerticalOf(sc) is { } vk)
                {
                    var copy = new PsDict(sc.D.Count + 1);
                    foreach (var kv in sc.D) copy.D[kv.Key] = kv.Value;
                    copy.FontData = vk;
                    dep[i] = copy;
                }
            f.Put("FDepVector", new PsArray(dep));
            f.Put("Encoding", new PsArray(Enumerable.Range(0, dep.Length).Select(i => (PsObj)PsInt.Of(i)).ToArray()));
            ps.PrepareFont(f);
            ps.FontDirectory.Put(key, f);
            ps._resources["Font"].Put(key, f);
            ps.Push(f);
        });

        Def("show", ps => ps.Show(ps.Pop<PsString>(), null));
        Def("ashow", ps =>
        {
            var s = ps.Pop<PsString>(); var (ax, ay) = ps.PopPoint();
            ps.Show(s, (_, _) => (ax, ay));
        });
        Def("widthshow", ps =>
        {
            var s = ps.Pop<PsString>(); var ch = ps.PopInt(); var (cx, cy) = ps.PopPoint();
            ps.Show(s, (code, _) => code == ch ? (cx, cy) : (0, 0));
        });
        Def("awidthshow", ps =>
        {
            var s = ps.Pop<PsString>(); var (ax, ay) = ps.PopPoint(); var ch = ps.PopInt(); var (cx, cy) = ps.PopPoint();
            ps.Show(s, (code, _) => code == ch ? (cx + ax, cy + ay) : (ax, ay));
        });
        Def("xshow", ps => ps.XyShow(1));
        Def("yshow", ps => ps.XyShow(2));
        Def("xyshow", ps => ps.XyShow(3));
        Def("kshow", ps =>
        {
            var s = ps.Pop<PsString>(); var proc = ps.Pop();
            for (var i = 0; i < s.Len; i++)
            {
                ps.Show(s.Sub(i, 1), null);
                if (i + 1 < s.Len) { ps.Push(s[i]); ps.Push(s[i + 1]); ps.ExecObject(proc); }
            }
        });
        Def("cshow", ps =>
        {
            var s = ps.Pop<PsString>(); var proc = ps.Pop();
            var font = ps.G.Font ?? throw new PsError("invalidfont");
            foreach (var g in ps.Decode(font, s))
            {
                var w = ps.GlyphWidth(g.font, g.fm, g.sel, g.code);
                ps.Push(g.code); ps.Push(w.x); ps.Push(w.y);
                var saved = ps.G.Font;
                ps.G.Font = g.font;
                try { ps.ExecObject(proc); } finally { ps.G.Font = saved; }
            }
        });
        Def("glyphshow", ps =>
        {
            var name = ps.Pop();
            var font = ps.G.Font ?? throw new PsError("invalidfont");
            var fm = font.Get("FontMatrix") is PsArray a ? Matrix.From(a) : Matrix.Identity;
            ps.ShowGlyphs([(font, fm, name, 0, 1)], null, null);
        });
        Def("stringwidth", ps =>
        {
            var s = ps.Pop<PsString>();
            var font = ps.G.Font ?? throw new PsError("invalidfont");
            double x = 0, y = 0;
            foreach (var g in ps.Decode(font, s))
            {
                var w = ps.GlyphWidth(g.font, g.fm, g.sel, g.code);
                x += w.x; y += w.y;
            }
            ps.Push(x); ps.Push(y);
        });
        Def("charpath", ps =>
        {
            ps.PopBool(); var s = ps.Pop<PsString>();
            var font = ps.G.Font ?? throw new PsError("invalidfont");
            foreach (var g in ps.Decode(font, s))
            {
                var c = ps.CurPoint();
                var gm = ps.GlyphMatrix(g.fm, c);
                if (ps.KindOf(g.font) is OutlineKind ok && ok.Glyph(g.font, g.sel) is { } gl)
                {
                    foreach (var seg in gl.path.Transform(gm).Segs) ps.G.Path.Segs.Add(seg);
                }
                var w = ps.GlyphWidth(g.font, g.fm, g.sel, g.code);
                var d = ps.G.Ctm.ApplyD(w.x, w.y);
                ps.G.Cur = (c.x + d.x, c.y + d.y);
                ps.G.Path.Move(c.x + d.x, c.y + d.y);
            }
        });
        Def("setcachedevice", ps =>
        {
            var y1 = ps.PopNum(); var x1 = ps.PopNum(); var y0 = ps.PopNum(); var x0 = ps.PopNum(); var wy = ps.PopNum(); var wx = ps.PopNum();
            if (ps._glyphCtx.TryPeek(out var g)) { g.Wx = wx; g.Wy = wy; g.X0 = x0; g.Y0 = y0; g.X1 = x1; g.Y1 = y1; g.HasBox = true; }
        });
        Def("setcachedevice2", ps =>
        {
            for (var i = 0; i < 4; i++) ps.Pop();
            var y1 = ps.PopNum(); var x1 = ps.PopNum(); var y0 = ps.PopNum(); var x0 = ps.PopNum(); var wy = ps.PopNum(); var wx = ps.PopNum();
            if (ps._glyphCtx.TryPeek(out var g)) { g.Wx = wx; g.Wy = wy; g.X0 = x0; g.Y0 = y0; g.X1 = x1; g.Y1 = y1; g.HasBox = true; }
        });
        Def("setcharwidth", ps =>
        {
            var wy = ps.PopNum(); var wx = ps.PopNum();
            if (ps._glyphCtx.TryPeek(out var g)) { g.Wx = wx; g.Wy = wy; }
        });
        Def("addglyph", ps => { for (var i = 0; i < 4; i++) ps.Pop(); });
        Def("removeall", ps => ps.Pop());
        Def("removeglyphs", ps => { ps.Pop(); ps.Pop(); ps.Pop(); });
    }

    static PsDict MakeFont(PsDict f, Matrix m)
    {
        var c = new PsDict(f.D.Count + 1);
        foreach (var kv in f.D) c.D[kv.Key] = kv.Value;
        c.FontData = f.FontData;
        var fm = f.Get("FontMatrix") is PsArray a ? Matrix.From(a) : Matrix.Identity;
        c.Put("FontMatrix", fm.Then(m).ToArray());
        if (f.Get("OrigFont") is null) c.Put("OrigFont", f);
        c.Put("ScaleMatrix", m.ToArray());
        return c;
    }

    PsDict FindFont(PsObj key)
    {
        var k = PsDict.Key(key);
        if (FontDirectory.D.TryGetValue(k, out var f) && f is PsDict fd) return fd;
        if (_resources["Font"].D.TryGetValue(k, out f) && f is PsDict fr) return fr;
        var name = key.ToString() ?? "Courier";
        var sub = HostFont(name);
        FontDirectory.Put(key, sub);
        return sub;
    }

    /// <summary>A printer Japanese CIDFont (Ryumin-Light, ...) for composefont; null for non-Japanese names.</summary>
    internal PsDict? HostCidFont(string name)
    {
        if (!JapaneseFonts.IsFace(name)) return null;
        var f = new PsDict(8);
        f.Put("CIDFontName", PsName.Of(name));
        f.Put("FontName", PsName.Of(name));
        f.Put("CIDFontType", PsInt.Of(0));
        f.Put("FontType", PsInt.Of(9));
        f.Put("FontMatrix", new PsArray([new PsReal(0.001), PsInt.Of(0), PsInt.Of(0), new PsReal(0.001), PsInt.Of(0), PsInt.Of(0)]));
        var si = new PsDict(3);
        si.Put("Registry", PsString.Of("Adobe"));
        si.Put("Ordering", PsString.Of("Japan1"));
        si.Put("Supplement", PsInt.Of(2));
        f.Put("CIDSystemInfo", si);
        f.Put("VirarthHostCID", PsBool.True);
        f.FontData = HostKind(name + "-H");
        f.Put("FID", new PsFontId());
        return f;
    }

    /// <summary>A Japanese CMap the job takes from the printer (90ms-RKSJ-H, ...): its name and writing mode.</summary>
    internal PsDict? HostCMap(string name)
    {
        if (name is "Identity-H" or "Identity-V")
        {
            // Two bytes, which are the CID.
            var id = new PsDict(6);
            id.Put("CMapName", PsName.Of(name));
            id.Put("CMapType", PsInt.Of(1));
            id.Put("WMode", PsInt.Of(name.EndsWith('V') ? 1 : 0));
            id.Put("CodeMap", new PsCMapData([(0, 0xFFFF, 0, 2)]));
            return id;
        }
        if (JapaneseFonts.CMap(name) is not { } c) return null;
        var d = new PsDict(6);
        d.Put("CMapName", PsName.Of(name));
        d.Put("CMapType", PsInt.Of(1));
        d.Put("WMode", PsInt.Of(c.vertical ? 1 : 0));
        return d;
    }

    /// <summary>A font the job uses without sending it: drawn with the host's stand-in.</summary>
    internal PsDict HostFont(string name)
    {
        var f = new PsDict(12);
        f.Put("FontName", PsName.Of(name));
        f.Put("FontType", PsInt.Of(1));
        f.Put("FontMatrix", new PsArray([new PsReal(0.001), PsInt.Of(0), PsInt.Of(0), new PsReal(0.001), PsInt.Of(0), PsInt.Of(0)]));
        f.Put("FontBBox", new PsArray([PsInt.Of(-200), PsInt.Of(-250), PsInt.Of(1200), PsInt.Of(950)]));
        f.Put("Encoding", name.StartsWith("Symbol") ? SymbolEncoding() : SystemDict.Get("StandardEncoding")!);
        f.Put("PaintType", PsInt.Of(0));
        var cs = new PsDict(300);
        foreach (var n in Encodings.KnownNames) cs.Put(n, PsInt.Of(0));
        cs.Put(".notdef", PsInt.Of(0));
        f.Put("CharStrings", cs);
        var info = new PsDict(4);
        info.Put("FullName", PsString.Of(name));
        f.Put("FontInfo", info);
        f.Put("FID", new PsFontId());
        // Marks the stand-in, so copies of this dict (re-encoding) get the same glyphs.
        f.Put("VirarthHostFont", PsName.Of(name));
        // A Japanese printer font: its strings are Shift-JIS, JIS, EUC or Unicode (by its CMap), not one byte a glyph.
        if (JapaneseFonts.Of(name) is { } jp)
        {
            f.Put("VirarthCoding", PsInt.Of((int)jp.Coding));
            f.Put("WMode", PsInt.Of(jp.Vertical ? 1 : 0));
        }
        f.FontData = HostKind(name);
        return f;
    }

    readonly Dictionary<string, FontKind> _hostKinds = new();

    /// <param name="cids">Stand-in CIDFont under a CMap giving Adobe-Japan1 CIDs: glyphs by CID via Adobe's table.</param>
    /// <param name="vertical">For a CIDFont, the writing mode its CMap sets.</param>
    FontKind HostKind(string name, bool cids = false, bool vertical = false)
    {
        var cacheKey = name + (cids ? "|cid" : "") + (vertical ? "|v" : "");
        if (_hostKinds.TryGetValue(cacheKey, out var kind)) return kind;
        var tt = HostFonts.ForPsName(name);
        var symbol = name.StartsWith("Symbol");
        if (JapaneseFonts.Of(name) is { } jp0)
        {
            var jp = cids ? jp0 with { Vertical = vertical } : jp0;
            return _hostKinds[cacheKey] = new OutlineKind((font, sel) =>
            {
                if (tt is null || sel is not PsInt u0) return null;
                var u = cids ? PsInt.Of(AdobeJapan1.Unicode(u0.V)) : u0;
                // A character the font lacks shows nothing (the printer's own fonts have them all).
                var gid = u.V > 0 ? tt.GlyphOf(u.V) : 0;
                if (gid <= 0) return (new PathData(), u.V is > 0 and < 0x80 or >= 0xFF61 and <= 0xFF9F ? 500 : 1000);
                var (path, adv) = tt.Glyph(gid);
                var p = path.Transform(Matrix.Scale(1000, 1000));
                var w = adv * 1000;
                return jp.Vertical ? (VerticalPlace(p, w, u.V, 1000), w) : (p, w);
            }, jp.Vertical);
        }
        return _hostKinds[cacheKey] = new OutlineKind((font, sel) =>
        {
            if (tt is null) return null;
            int gid;
            if (sel is PsName n)
            {
                var u = Encodings.Unicode(n.N);
                if (u < 0 && symbol && n.N.StartsWith("g") && int.TryParse(n.N.AsSpan(1), out var code)) u = code;
                // .notdef and names without a character draw nothing, as in a printer's own fonts (not the TrueType box).
                gid = u < 0 ? -1 : tt.GlyphOf(u);
                if (gid <= 0) return (new PathData(), tt.Advance(tt.GlyphOf(' ')) * 1000);
            }
            else if (sel is PsInt i) gid = tt.GlyphOf(i.V);
            else gid = 0;
            var g = tt.Glyph(gid);
            // Glyph space here is 1/1000 em (FontMatrix 0.001), as for a Type 1 font.
            return (g.path.Transform(Matrix.Scale(1000, 1000)), g.adv * 1000);
        });
    }

    /// <summary>A glyph placed for vertical writing (origin top centre): full-width upright, half-width and dashes turned.</summary>
    static PathData VerticalPlace(PathData p, double w, int unicode, double em)
    {
        if (w < 0.75 * em || JapaneseFonts.TurnsVertical(unicode))
            return p.Transform(Matrix.Rotate(-90).Then(Matrix.Translate(-0.38 * em, 0)));
        var upright = Matrix.Translate(-w / 2, -0.88 * em);
        if (JapaneseFonts.MovesVertical(unicode) is var (dx, dy)) upright = upright.Then(Matrix.Translate(dx * w, dy * w));
        return p.Transform(upright);
    }

    /// <summary>A sent CIDFont written down the page (WMode 1), placed as <see cref="VerticalPlace"/> does.</summary>
    FontKind? VerticalOf(PsDict cidFont)
    {
        if (KindOf(cidFont) is not OutlineKind inner) return null;
        var em = cidFont.Get("FontMatrix") is PsArray a && Math.Abs(Matrix.From(a).A) > 1e-12 ? 1 / Math.Abs(Matrix.From(a).A) : 1000;
        return new OutlineKind((font, sel) =>
        {
            if (inner.Glyph(cidFont, sel) is not { } g) return null;
            var u = sel is PsInt cid ? AdobeJapan1.Unicode(cid.V) : -1;
            return (VerticalPlace(g.path, g.wx, u, em), g.wx);
        }, vertical: true);
    }

    static PsArray SymbolEncoding()
    {
        // Symbol's own codes, kept as names "gNN" that the stand-in maps back to the code (symbol.ttf uses F0xx).
        var a = new PsObj[256];
        for (var i = 0; i < 256; i++) a[i] = i < 32 ? PsName.Of(".notdef") : PsName.Of("g" + i);
        return new PsArray(a);
    }

    /// <summary>Gives a font its FID and its C# side (glyph sources) when it is defined.</summary>
    public void PrepareFont(PsDict f)
    {
        if (!f.Has("FID")) f.Put("FID", new PsFontId());
        if (f.FontData is FontKind) return;
        if (f.Get("VirarthHostFont") is PsName host) { f.FontData = HostKind(host.N); return; }
        var type = f.Get("FontType") is PsInt t ? t.V : f.Get("CIDFontType") is PsInt ct ? 100 + ct.V : 1;
        f.FontData = type switch
        {
            3 => new Type3Kind(),
            0 => new CompositeKind(),
            42 or 102 => Type42(f),
            1 or 100 => Type1Font(f),
            _ => new Type3Kind(),
        };
        _ = _fontIds++;
    }

    FontKind Type42(PsDict f)
    {
        TrueTypeFont? tt = null;
        return new OutlineKind((font, sel) =>
        {
            if (tt is null)
            {
                if (font.Get("sfnts") is not PsArray sfnts) return null;
                try { tt = new TrueTypeFont(new SfntsBytes(sfnts)); } catch (IndexOutOfRangeException) { return null; }
            }
            int gid;
            if (sel is PsInt cid)
            {
                // CIDFontType 2: CIDMap is an offset (integer), a string of glyph indices, or absent (CID = GID).
                gid = cid.V;
                var map = font.Get("CIDMap");
                var gdb = font.Get("GDBytes") is PsInt gb ? gb.V : 2;
                if (map is PsInt off) gid = cid.V + off.V;
                else if (map is PsString ms && (cid.V + 1) * gdb <= ms.Len)
                {
                    gid = 0;
                    for (var k = 0; k < gdb; k++) gid = gid << 8 | ms[cid.V * gdb + k];
                }
                else if (map is PsArray ma)
                {
                    var all = ma.All().OfType<PsString>().SelectMany(s => s.ToBytes()).ToArray();
                    if ((cid.V + 1) * gdb <= all.Length) { gid = 0; for (var k = 0; k < gdb; k++) gid = gid << 8 | all[cid.V * gdb + k]; }
                }
            }
            else
            {
                var cs = font.Get("CharStrings") as PsDict;
                var v = sel is PsName n ? cs?.Get(n.N) : null;
                if (v is null) v = cs?.Get(".notdef");
                gid = v is PsInt g ? g.V : 0;
            }
            var (path, adv) = tt.Glyph(gid);
            return (path, adv);
        });
    }

    FontKind Type1Font(PsDict f)
    {
        return new OutlineKind((font, sel) =>
        {
            var priv = font.Get("Private") as PsDict;
            var lenIV = priv?.Get("lenIV") is PsInt li ? li.V : 4;
            var subrs = priv?.Get("Subrs") as PsArray;
            var cs = font.Get("CharStrings") as PsDict;
            byte[]? Get(string name) => cs?.Get(name) is PsString s ? Type1.Decrypt(s.Span, lenIV) : null;
            var name = sel is PsName n ? n.N : ".notdef";
            var data = Get(name) ?? Get(".notdef");
            if (data is null) return null;
            var std = (PsArray)SystemDict.Get("StandardEncoding")!;
            var (path, wx) = Type1.Run(data,
                i => subrs is not null && i >= 0 && i < subrs.Len && subrs[i] is PsString ss ? Type1.Decrypt(ss.Span, lenIV) : null,
                code => code >= 0 && code < 256 ? Get(std[code].ToString()!) : null);
            return (path, wx);
        });
    }

    FontKind KindOf(PsDict f)
    {
        if (f.FontData is not FontKind) PrepareFont(f);
        return (FontKind)f.FontData!;
    }

    /// <summary>One glyph of a string: its descendant font, full matrix, selector (name or CID), character code.</summary>
    IEnumerable<(PsDict font, Matrix fm, PsObj sel, int code, int bytes)> Decode(PsDict font, PsString s)
    {
        var fm = font.Get("FontMatrix") is PsArray a ? Matrix.From(a) : Matrix.Identity;
        if (KindOf(font) is not CompositeKind) return DecodeBase(font, fm, s, 0, s.Len);
        return DecodeComposite(font, fm, s);
    }

    IEnumerable<(PsDict, Matrix, PsObj, int, int)> DecodeBase(PsDict font, Matrix fm, PsString s, int from, int to)
    {
        if (font.Get("VirarthCoding") is PsInt coding)
        {
            // A stand-in for a Japanese printer font: characters of one to four bytes, selected by Unicode value.
            var bytes = s.ToBytes()[from..to];
            foreach (var (u, code, n) in JapaneseFonts.Decode((JapaneseFonts.Coding)coding.V, bytes))
                yield return (font, fm, PsInt.Of(u), code, n);
            yield break;
        }
        var enc = font.Get("Encoding") as PsArray;
        for (var i = from; i < to; i++)
        {
            int code = s[i];
            PsObj sel = enc is not null && code < enc.Len ? enc[code] : PsInt.Of(code);
            yield return (font, fm, sel, code, 1);
        }
    }

    IEnumerable<(PsDict, Matrix, PsObj, int, int)> DecodeComposite(PsDict font, Matrix fm, PsString s)
    {
        var fmap = font.Get("FMapType") is PsInt t ? t.V : 2;
        var enc = font.Get("Encoding") as PsArray;
        var dep = font.Get("FDepVector") as PsArray;
        if (dep is null || dep.Len == 0) yield break;
        (PsDict f, Matrix m) Desc(int fontNum)
        {
            var idx = enc is not null && fontNum >= 0 && fontNum < enc.Len && IsNum(enc[fontNum]) ? (int)Num(enc[fontNum]) : fontNum;
            if (idx < 0 || idx >= dep.Len || dep[idx] is not PsDict d) d = (PsDict)dep[0];
            var dm = d.Get("FontMatrix") is PsArray da ? Matrix.From(da) : Matrix.Identity;
            return (d, dm.Then(fm));
        }
        if (fmap == 9 && font.Get("VirarthCoding") is PsInt coding)
        {
            var (cf0, cm0) = Desc(0);
            foreach (var (u, code, n) in JapaneseFonts.Decode((JapaneseFonts.Coding)coding.V, s.ToBytes()))
                yield return (cf0, cm0, PsInt.Of(AdobeJapan1.Cid(u)), code, n);
            yield break;
        }
        if (fmap == 9)
        {
            var cmap = font.Get("CMap") as PsDict;
            var ranges = (cmap?.Get("CodeMap") as PsCMapData)?.Ranges ?? [];
            var (cf, cm) = Desc(0);
            var i = 0;
            while (i < s.Len)
            {
                var matched = false;
                for (var len = 1; len <= 4 && i + len <= s.Len && !matched; len++)
                {
                    var code = 0;
                    for (var k = 0; k < len; k++) code = code << 8 | s[i + k];
                    foreach (var (lo, hi, cid, rl) in ranges)
                    {
                        if (rl != len || code < lo || code > hi) continue;
                        yield return (cf, cm, PsInt.Of(cid + code - lo), code, len);
                        i += len; matched = true;
                        break;
                    }
                }
                if (!matched)
                {
                    // No CMap entry: identity, two bytes when there are two.
                    var len = ranges.Length > 0 ? ranges[0].len : 2;
                    len = Math.Min(len, s.Len - i);
                    var code = 0;
                    for (var k = 0; k < len; k++) code = code << 8 | s[i + k];
                    yield return (cf, cm, PsInt.Of(code), code, len);
                    i += Math.Max(len, 1);
                }
            }
            yield break;
        }
        var cur = 0;
        for (var i = 0; i < s.Len;)
        {
            int fontNum, code, used;
            switch (fmap)
            {
                case 2: fontNum = s[i]; code = i + 1 < s.Len ? s[i + 1] : 0; used = 2; break;
                case 4: fontNum = s[i] >> 7; code = s[i] & 0x7F; used = 1; break;
                case 5: fontNum = i + 1 < s.Len ? s[i] << 1 | s[i + 1] >> 7 : s[i]; code = i + 1 < s.Len ? s[i + 1] & 0x7F : 0; used = 2; break;
                case 3:
                {
                    var esc = font.Get("EscChar") is PsInt e ? e.V : 255;
                    if (s[i] == esc && i + 1 < s.Len) { cur = s[i + 1]; i += 2; continue; }
                    fontNum = cur; code = s[i]; used = 1; break;
                }
                case 6:
                {
                    // SubsVector: ranges of codes, one descendant each.
                    var sv = font.Get("SubsVector") as PsString;
                    var w = sv is null ? 1 : sv[0] + 1;
                    code = 0;
                    for (var k = 0; k < w && i + k < s.Len; k++) code = code << 8 | s[i + k];
                    used = w;
                    fontNum = 0;
                    var rest = code;
                    if (sv is not null)
                        for (var k = 1; k + w - 1 < sv.Len + 1 && k < sv.Len; k += w)
                        {
                            var size = 0;
                            for (var q = 0; q < w && k + q < sv.Len; q++) size = size << 8 | sv[k + q];
                            if (size == 0) size = 1 << (8 * w);
                            if (rest < size) break;
                            rest -= size; fontNum++;
                        }
                    code = rest;
                    break;
                }
                default: fontNum = 0; code = s[i]; used = 1; break;
            }
            var (df, dm) = Desc(fontNum);
            var denc = df.Get("Encoding") as PsArray;
            PsObj sel = denc is not null && code < denc.Len ? denc[code] : PsInt.Of(code);
            if (KindOf(df) is CompositeKind) { i += used; continue; }
            yield return (df, dm, sel, code, used);
            i += used;
        }
    }

    Matrix GlyphMatrix(Matrix fm, (double x, double y) at)
    {
        var lin = G.Ctm with { E = 0, F = 0 };
        return fm.Then(lin).Then(Matrix.Translate(at.x, at.y));
    }

    (double x, double y) GlyphWidth(PsDict font, Matrix fm, PsObj sel, int code)
    {
        var (_, wx, wy) = GlyphForm(font, sel, code);
        return fm.ApplyD(wx, wy);
    }

    static object SelKey(PsObj sel, int code) => sel switch { PsName n => n.N, PsInt i => i.V, _ => code };

    /// <summary>The glyph as a cached form, drawn once in glyph space; and its width in glyph space.</summary>
    (int form, double wx, double wy) GlyphForm(PsDict font, PsObj sel, int code)
    {
        var kind = KindOf(font);
        var key = kind is Type3Kind && sel is not PsName ? (object)code : SelKey(sel, code);
        if (kind.Cache.TryGetValue(key, out var c)) return c;
        (int, double, double) r;
        if (kind is OutlineKind ok)
        {
            var g = ok.Glyph(font, sel);
            var wx = g?.wx ?? 0;
            // Metrics in the font override the program's width.
            if (font.Get("Metrics") is PsDict md && sel is PsName mn && md.Get(mn.N) is { } mv)
                wx = mv is PsArray { Len: >= 2 } ma ? Num(ma[1]) : IsNum(mv) ? Num(mv) : wx;
            var form = -1;
            if (g is { } gg && !gg.path.Empty)
            {
                form = Device.BeginCapture();
                Device.Fill(gg.path, false, null, null);
                var b = gg.path.Bounds() ?? (0, 0, 1, 1);
                Device.EndCapture(b.x0, b.y0, b.x1, b.y1);
            }
            r = ok.Vertical ? (form, 0, -wx) : (form, wx, 0);
        }
        else r = RunBuildChar(font, sel, code);
        // Type 42 glyphs not sent yet come back empty: try again next time.
        if (!(kind is OutlineKind && r.Item1 < 0)) kind.Cache[key] = r;
        return r;
    }

    (int form, double wx, double wy) RunBuildChar(PsDict font, PsObj sel, int code)
    {
        var buildGlyph = font.Get("BuildGlyph");
        var buildChar = font.Get("BuildChar");
        if (buildGlyph is null && buildChar is null) return (-1, 0, 0);
        var ctx = new GlyphCtx();
        _glyphCtx.Push(ctx);
        var saved = G;
        G = new GState { Font = font, Ctm = Matrix.Identity };
        _uncolored++;
        var form = Device.BeginCapture();
        var depth = Ops.Count;
        var dictDepth = _dicts.Count;
        var gdepth = _gstack.Count;
        try
        {
            Push(font);
            if (buildGlyph is not null)
            {
                Push(sel is PsName ? sel : ((font.Get("Encoding") as PsArray) is { } enc && code < enc.Len ? enc[code] : PsName.Of(".notdef")));
                ExecObject(buildGlyph);
            }
            else
            {
                Push(code);
                ExecObject(buildChar!);
            }
        }
        catch (PsError e) { Note(e); }
        catch (PsExit) { }
        catch (PsStop) { }
        finally
        {
            Device.EndCapture(ctx.HasBox ? ctx.X0 : -1e4, ctx.HasBox ? ctx.Y0 : -1e4, ctx.HasBox ? ctx.X1 : 1e4, ctx.HasBox ? ctx.Y1 : 1e4);
            _uncolored--;
            G = saved;
            if (_gstack.Count > gdepth) _gstack.RemoveRange(gdepth, _gstack.Count - gdepth);
            if (_dicts.Count > dictDepth) _dicts.RemoveRange(dictDepth, _dicts.Count - dictDepth);
            if (Ops.Count > depth) Ops.RemoveRange(depth, Ops.Count - depth);
            _glyphCtx.Pop();
        }
        return (form, ctx.Wx, ctx.Wy);
    }

    void Show(PsString s, Func<int, int, (double x, double y)>? extra)
    {
        var font = G.Font ?? FindFont(PsName.Of("Courier"));
        ShowGlyphs(Decode(font, s), extra, null);
    }

    /// <param name="extra">Added (user space) after each glyph, from its code and index.</param>
    /// <param name="advances">xshow/yshow/xyshow: the (user space) advance of each glyph instead of its width.</param>
    void ShowGlyphs(IEnumerable<(PsDict font, Matrix fm, PsObj sel, int code, int bytes)> glyphs,
        Func<int, int, (double x, double y)>? extra, Func<int, (double x, double y)>? advances)
    {
        var cur = CurPoint();
        var idx = 0;
        foreach (var g in glyphs)
        {
            var (form, wx, wy) = GlyphForm(g.font, g.sel, g.code);
            if (form >= 0)
            {
                var paint = g.font.Get("PaintType") is PsInt { V: 2 or 1 } && KindOf(g.font) is OutlineKind;
                var m = GlyphMatrix(g.fm, cur);
                if (paint && g.font.Get("PaintType") is PsInt { V: 2 })
                {
                    // Outline fonts that stroke (PaintType 2): drawn filled; good enough.
                }
                Device.DrawCapture(form, m, _uncolored > 0 ? null : G.Color, G.Clip);
            }
            (double x, double y) adv;
            if (advances is not null) adv = advances(idx);
            else
            {
                var w = g.fm.ApplyD(wx, wy);
                adv = w;
                if (extra is not null) { var e = extra(g.code, idx); adv = (adv.x + e.x, adv.y + e.y); }
            }
            var d = G.Ctm.ApplyD(adv.x, adv.y);
            cur = (cur.x + d.x, cur.y + d.y);
            idx++;
        }
        G.Cur = cur;
        G.Path.Move(cur.x, cur.y);
        G.SubStart = cur;
    }

    void XyShow(int mode)
    {
        var nums = NumArray(Pop());
        var s = Pop<PsString>();
        var font = G.Font ?? throw new PsError("invalidfont");
        var k = 0;
        ShowGlyphs(Decode(font, s), null, _ =>
        {
            double dx = 0, dy = 0;
            if (mode == 1) dx = k < nums.Length ? nums[k++] : 0;
            else if (mode == 2) dy = k < nums.Length ? nums[k++] : 0;
            else { dx = k < nums.Length ? nums[k++] : 0; dy = k < nums.Length ? nums[k++] : 0; }
            return (dx, dy);
        });
    }

    /// <summary>A number array: an array, or an encoded number string (Level 2 binary encoding).</summary>
    static double[] NumArray(PsObj o)
    {
        if (o is PsArray a) return a.All().Select(Num).ToArray();
        if (o is not PsString s || s.Len < 4 || s[0] != 149) throw new PsError("typecheck");
        int r = s[1];
        var le = r >= 128;
        var rep = r & 127;
        int U16(int i) => le ? s[i] | s[i + 1] << 8 : s[i] << 8 | s[i + 1];
        int I32(int i) => le ? s[i] | s[i + 1] << 8 | s[i + 2] << 16 | s[i + 3] << 24 : s[i] << 24 | s[i + 1] << 16 | s[i + 2] << 8 | s[i + 3];
        var n = U16(2);
        var o2 = new List<double>(n);
        var p = 4;
        for (var i = 0; i < n; i++)
        {
            if (rep <= 31) { if (p + 4 > s.Len) break; o2.Add(I32(p) / Math.Pow(2, rep)); p += 4; }
            else if (rep <= 47) { if (p + 2 > s.Len) break; o2.Add((short)U16(p) / Math.Pow(2, rep - 32)); p += 2; }
            else { if (p + 4 > s.Len) break; o2.Add(BitConverter.Int32BitsToSingle(I32(p))); p += 4; }
        }
        return o2.ToArray();
    }
}
