namespace Virarth.Print.PostScript;

public sealed partial class PsInterp
{
    public GState G = new();
    readonly List<GState> _gstack = new();
    readonly PsDict _pageDevice = new(20);
    double _pageW = 595, _pageH = 842;
    /// <summary>Set while a glyph procedure runs for <c>stringwidth</c>: nothing is drawn.</summary>

    void InitGraphics()
    {
        _pageDevice.Put("PageSize", new PsArray([new PsReal(_pageW), new PsReal(_pageH)]));
        _pageDevice.Put("HWResolution", new PsArray([PsInt.Of(600), PsInt.Of(600)]));
        _pageDevice.Put("ImagingBBox", PsNull.Value);
        _pageDevice.Put("Orientation", PsInt.Of(0));
        _pageDevice.Put("Duplex", PsBool.False);
        _pageDevice.Put("NumCopies", PsNull.Value);
        _pageDevice.Put("ProcessColorModel", PsName.Of("DeviceCMYK"));
        _pageDevice.Put("PageCount", PsInt.Of(0));
        _pageDevice.Put("InputAttributes", new PsDict());
        _pageDevice.Put("OutputAttributes", new PsDict());
        _pageDevice.Put("Policies", new PsDict());
        _pageDevice.Put("Install", new PsArray([], true));
        _pageDevice.Put("BeginPage", new PsArray([new PsOperator("pop", ps => ps.Pop())], true));
        _pageDevice.Put("EndPage", new PsArray([new PsOperator("pop", ps => ps.Pop()), new PsOperator("pop", ps => ps.Pop()), PsBool.True], true));
        Device.PageSize(_pageW, _pageH);
        G = new GState();
    }

    public void GSave(bool save = false)
    {
        if (_gstack.Count > 1000) throw new PsError("limitcheck");
        var g = G.Clone();
        _gstack.Add(G);
        G = g;
        if (save) _gstack[^1].SaveMark = true;
    }

    public void GRestore()
    {
        if (_gstack.Count == 0) return;
        if (_gstack[^1].SaveMark) { G = _gstack[^1].Clone(); G.SaveMark = false; return; }
        G = _gstack[^1];
        _gstack.RemoveAt(_gstack.Count - 1);
    }

    void RestoreTo(PsSave s)
    {
        // Back to the graphics state that 'save' kept (the s.Level'th save mark from the bottom).
        var marks = 0;
        for (var i = 0; i < _gstack.Count; i++)
        {
            if (!_gstack[i].SaveMark) continue;
            if (++marks == s.Level)
            {
                G = _gstack[i];
                G.SaveMark = false;
                _gstack.RemoveRange(i, _gstack.Count - i);
                return;
            }
        }
    }

    (double x, double y) CurPoint() => G.Cur ?? throw new PsError("nocurrentpoint");

    (double x, double y) PopPoint() { var y = PopNum(); var x = PopNum(); return (x, y); }

    Matrix PopMatrix() => Matrix.From(Pop<PsArray>());

    /// <summary>Operators that take an optional matrix operand last: true when it is there (and popped).</summary>
    bool PopOptMatrix(out Matrix m)
    {
        if (Top() is PsArray { Len: 6 } a && !a.Exec) { Pop(); m = Matrix.From(a); return true; }
        m = default;
        return false;
    }

    void DefineGraphics()
    {
        Def("gsave", ps => ps.GSave());
        Def("grestore", ps => ps.GRestore());
        Def("grestoreall", ps =>
        {
            while (ps._gstack.Count > 0 && !ps._gstack[^1].SaveMark) ps.GRestore();
            if (ps._gstack.Count > 0) ps.GRestore();
        });
        Def("initgraphics", ps =>
        {
            var g = new GState { Font = ps.G.Font };
            ps.G = g;
        });
        Def("gstate", ps => ps.Push(new PsGStateObj(ps.G.Clone())));
        Def("currentgstate", ps => { var o = ps.Pop<PsGStateObj>(); o.G = ps.G.Clone(); ps.Push(o); });
        Def("setgstate", ps => ps.G = ps.Pop<PsGStateObj>().G.Clone());
        Def("setlinewidth", ps => ps.G.LineWidth = Math.Abs(ps.PopNum()));
        Def("currentlinewidth", ps => ps.Push(ps.G.LineWidth));
        Def("setlinecap", ps => ps.G.LineCap = Math.Clamp(ps.PopInt(), 0, 2));
        Def("currentlinecap", ps => ps.Push(ps.G.LineCap));
        Def("setlinejoin", ps => ps.G.LineJoin = Math.Clamp(ps.PopInt(), 0, 2));
        Def("currentlinejoin", ps => ps.Push(ps.G.LineJoin));
        Def("setmiterlimit", ps => ps.G.MiterLimit = Math.Max(1, ps.PopNum()));
        Def("currentmiterlimit", ps => ps.Push(ps.G.MiterLimit));
        Def("setdash", ps =>
        {
            var off = ps.PopNum(); var a = ps.Pop<PsArray>();
            ps.G.Dash = a.All().Select(Num).ToArray();
            ps.G.DashOffset = off;
        });
        Def("currentdash", ps => { ps.Push(new PsArray(ps.G.Dash.Select(d => (PsObj)new PsReal(d)).ToArray())); ps.Push(ps.G.DashOffset); });
        Def("setflat", ps => ps.G.Flat = ps.PopNum());
        Def("currentflat", ps => ps.Push(ps.G.Flat));
        Def("setstrokeadjust", ps => ps.G.StrokeAdjust = ps.PopBool());
        Def("currentstrokeadjust", ps => ps.Push(ps.G.StrokeAdjust));
        Def("setsmoothness", ps => ps.Pop());
        Def("currentsmoothness", ps => ps.Push(0.02));
        Def("setoverprint", ps => ps.Pop());
        Def("currentoverprint", ps => ps.Push(false));
        Def("settransfer", ps => ps.G.Transfer = ps.Pop());
        Def("currenttransfer", ps => ps.Push(ps.G.Transfer));
        Def("setcolortransfer", ps => { ps.Pop(); ps.Pop(); ps.Pop(); ps.G.Transfer = ps.Pop(); });
        Def("currentcolortransfer", ps => { for (var i = 0; i < 4; i++) ps.Push(ps.G.Transfer); });
        Def("setblackgeneration", ps => ps.Pop());
        Def("currentblackgeneration", ps => ps.Push(new PsArray([], true)));
        Def("setundercolorremoval", ps => ps.Pop());
        Def("currentundercolorremoval", ps => ps.Push(new PsArray([], true)));
        Def("setscreen", ps => { ps.Pop(); ps.Pop(); ps.Pop(); });
        Def("currentscreen", ps => { ps.Push(60); ps.Push(45); ps.Push(new PsArray([new PsOperator("pop", p => p.Pop())], true)); });
        Def("setcolorscreen", ps => { for (var i = 0; i < 12; i++) ps.Pop(); });
        Def("currentcolorscreen", ps => { for (var i = 0; i < 4; i++) { ps.Push(60); ps.Push(45); ps.Push(new PsArray([new PsOperator("pop", p => p.Pop())], true)); } });
        Def("sethalftone", ps => ps.Pop());
        Def("currenthalftone", ps => { var d = new PsDict(); d.Put("HalftoneType", PsInt.Of(1)); ps.Push(d); });
        Def("setcolorrendering", ps => ps.Pop());
        Def("currentcolorrendering", ps => ps.Push(new PsDict()));

        Def("matrix", ps => ps.Push(Matrix.Identity.ToArray()));
        Def("initmatrix", ps => ps.G.Ctm = Matrix.Identity);
        Def("identmatrix", ps => { var a = ps.Pop<PsArray>(); Matrix.Identity.Store(a); ps.Push(a); });
        Def("defaultmatrix", ps => { var a = ps.Pop<PsArray>(); Matrix.Identity.Store(a); ps.Push(a); });
        Def("currentmatrix", ps => { var a = ps.Pop<PsArray>(); ps.G.Ctm.Store(a); ps.Push(a); });
        Def("setmatrix", ps => ps.G.Ctm = ps.PopMatrix());
        Def("translate", ps =>
        {
            if (ps.PopOptMatrix(out var m)) { var (x, y) = ps.PopPoint(); ps.PushMatrix(Matrix.Translate(x, y)); _ = m; return; }
            var (tx, ty) = ps.PopPoint();
            ps.G.Ctm = Matrix.Translate(tx, ty).Then(ps.G.Ctm);
        });
        Def("scale", ps =>
        {
            if (ps.PopOptMatrix(out _)) { var (x, y) = ps.PopPoint(); ps.PushMatrix(Matrix.Scale(x, y)); return; }
            var (sx, sy) = ps.PopPoint();
            ps.G.Ctm = Matrix.Scale(sx, sy).Then(ps.G.Ctm);
        });
        Def("rotate", ps =>
        {
            if (ps.PopOptMatrix(out _)) { ps.PushMatrix(Matrix.Rotate(ps.PopNum())); return; }
            ps.G.Ctm = Matrix.Rotate(ps.PopNum()).Then(ps.G.Ctm);
        });
        Def("concat", ps => ps.G.Ctm = ps.PopMatrix().Then(ps.G.Ctm));
        Def("concatmatrix", ps =>
        {
            var dst = ps.Pop<PsArray>(); var m2 = ps.PopMatrix(); var m1 = ps.PopMatrix();
            m1.Then(m2).Store(dst);
            ps.Push(dst);
        });
        Def("invertmatrix", ps =>
        {
            var dst = ps.Pop<PsArray>(); var m = ps.PopMatrix();
            (m.Inverse() ?? throw new PsError("undefinedresult")).Store(dst);
            ps.Push(dst);
        });
        Def("transform", ps =>
        {
            var m = ps.PopOptMatrix(out var mm) ? mm : ps.G.Ctm;
            var (x, y) = ps.PopPoint(); var r = m.Apply(x, y); ps.Push(r.x); ps.Push(r.y);
        });
        Def("dtransform", ps =>
        {
            var m = ps.PopOptMatrix(out var mm) ? mm : ps.G.Ctm;
            var (x, y) = ps.PopPoint(); var r = m.ApplyD(x, y); ps.Push(r.x); ps.Push(r.y);
        });
        Def("itransform", ps =>
        {
            var m = (ps.PopOptMatrix(out var mm) ? mm : ps.G.Ctm).Inverse() ?? throw new PsError("undefinedresult");
            var (x, y) = ps.PopPoint(); var r = m.Apply(x, y); ps.Push(r.x); ps.Push(r.y);
        });
        Def("idtransform", ps =>
        {
            var m = (ps.PopOptMatrix(out var mm) ? mm : ps.G.Ctm).Inverse() ?? throw new PsError("undefinedresult");
            var (x, y) = ps.PopPoint(); var r = m.ApplyD(x, y); ps.Push(r.x); ps.Push(r.y);
        });

        Def("newpath", ps => { ps.G.Path = new PathData(); ps.G.Cur = null; });
        Def("currentpoint", ps =>
        {
            var c = ps.CurPoint();
            var inv = ps.G.Ctm.Inverse() ?? throw new PsError("undefinedresult");
            var r = inv.Apply(c.x, c.y); ps.Push(r.x); ps.Push(r.y);
        });
        Def("moveto", ps => { var (x, y) = ps.PopPoint(); ps.MoveDev(ps.G.Ctm.Apply(x, y)); });
        Def("rmoveto", ps => { var (x, y) = ps.PopPoint(); var c = ps.CurPoint(); var d = ps.G.Ctm.ApplyD(x, y); ps.MoveDev((c.x + d.x, c.y + d.y)); });
        Def("lineto", ps => { var (x, y) = ps.PopPoint(); ps.LineDev(ps.G.Ctm.Apply(x, y)); });
        Def("rlineto", ps => { var (x, y) = ps.PopPoint(); var c = ps.CurPoint(); var d = ps.G.Ctm.ApplyD(x, y); ps.LineDev((c.x + d.x, c.y + d.y)); });
        Def("curveto", ps =>
        {
            var p3 = ps.PopPoint(); var p2 = ps.PopPoint(); var p1 = ps.PopPoint();
            ps.CurveUser(p1, p2, p3);
        });
        Def("rcurveto", ps =>
        {
            var p3 = ps.PopPoint(); var p2 = ps.PopPoint(); var p1 = ps.PopPoint();
            var c = ps.CurPoint();
            var inv = ps.G.Ctm.Inverse() ?? throw new PsError("undefinedresult");
            var u = inv.Apply(c.x, c.y);
            ps.CurveUser((u.x + p1.x, u.y + p1.y), (u.x + p2.x, u.y + p2.y), (u.x + p3.x, u.y + p3.y));
        });
        Def("closepath", ps =>
        {
            if (ps.G.Cur is null) return;
            ps.G.Path.Close();
            ps.G.Cur = ps.G.SubStart;
        });
        Def("arc", ps => { var a2 = ps.PopNum(); var a1 = ps.PopNum(); var r = ps.PopNum(); var (x, y) = ps.PopPoint(); ps.Arc(x, y, r, a1, a2, false); });
        Def("arcn", ps => { var a2 = ps.PopNum(); var a1 = ps.PopNum(); var r = ps.PopNum(); var (x, y) = ps.PopPoint(); ps.Arc(x, y, r, a1, a2, true); });
        Def("arct", ps => { var r = ps.PopNum(); var p2 = ps.PopPoint(); var p1 = ps.PopPoint(); ps.ArcTo(p1, p2, r); });
        Def("arcto", ps =>
        {
            var r = ps.PopNum(); var p2 = ps.PopPoint(); var p1 = ps.PopPoint();
            var t = ps.ArcTo(p1, p2, r);
            ps.Push(t.x1); ps.Push(t.y1); ps.Push(t.x2); ps.Push(t.y2);
        });
        Def("flattenpath", ps => ps.G.Path = ps.G.Path.Flatten());
        Def("reversepath", _ => { });
        Def("strokepath", _ => { });       // kept as is: a later fill paints the outline's area
        Def("clippath", ps =>
        {
            var p = new PathData();
            p.Move(0, 0); p.Line(ps._pageW, 0); p.Line(ps._pageW, ps._pageH); p.Line(0, ps._pageH); p.Close();
            ps.G.Path = p; ps.G.Cur = (0, 0); ps.G.SubStart = (0, 0);
        });
        Def("pathbbox", ps =>
        {
            var b = ps.G.Path.Bounds() ?? (ps.G.Cur is { } c ? (c.x, c.y, c.x, c.y) : throw new PsError("nocurrentpoint"));
            var inv = ps.G.Ctm.Inverse() ?? throw new PsError("undefinedresult");
            var pts = new[] { inv.Apply(b.x0, b.y0), inv.Apply(b.x1, b.y0), inv.Apply(b.x0, b.y1), inv.Apply(b.x1, b.y1) };
            ps.Push(pts.Min(p => p.x)); ps.Push(pts.Min(p => p.y)); ps.Push(pts.Max(p => p.x)); ps.Push(pts.Max(p => p.y));
        });
        Def("pathforall", ps =>
        {
            var close = ps.Pop(); var curve = ps.Pop(); var line = ps.Pop(); var move = ps.Pop();
            var inv = ps.G.Ctm.Inverse() ?? throw new PsError("undefinedresult");
            try
            {
                foreach (var s in ps.G.Path.Segs.ToArray())
                {
                    switch (s.Op)
                    {
                        case SegOp.Move: ps.PushPt(inv.Apply(s.X1, s.Y1)); ps.ExecObject(move); break;
                        case SegOp.Line: ps.PushPt(inv.Apply(s.X1, s.Y1)); ps.ExecObject(line); break;
                        case SegOp.Curve:
                            ps.PushPt(inv.Apply(s.X1, s.Y1)); ps.PushPt(inv.Apply(s.X2, s.Y2)); ps.PushPt(inv.Apply(s.X3, s.Y3));
                            ps.ExecObject(curve); break;
                        case SegOp.Close: ps.ExecObject(close); break;
                    }
                }
            }
            catch (PsExit) { }
        });
        Def("initclip", ps => ps.G.Clip = null);
        Def("clip", ps => ps.ClipPath(false));
        Def("eoclip", ps => ps.ClipPath(true));
        Def("rectclip", ps =>
        {
            ps.G.Path = new PathData(); ps.G.Cur = null;
            ps.RectPath();
            ps.ClipPath(false);
            ps.G.Path = new PathData(); ps.G.Cur = null;
        });
        Def("ucache", _ => { });
        Def("setbbox", ps => { ps.Pop(); ps.Pop(); ps.Pop(); ps.Pop(); });
        Def("upath", ps => { ps.Pop(); ps.Push(new PsArray([], true)); });
        Def("uappend", ps => ps.ExecObject(ps.Pop()));
        Def("ufill", ps => { var u = ps.Pop(); ps.GSave(); ps.G.Path = new PathData(); ps.ExecObject(u); ps.Paint(false); ps.GRestore(); });
        Def("ueofill", ps => { var u = ps.Pop(); ps.GSave(); ps.G.Path = new PathData(); ps.ExecObject(u); ps.Paint(true); ps.GRestore(); });
        Def("ustroke", ps =>
        {
            Matrix? m = ps.PopOptMatrix(out var mm) ? mm : null;
            var u = ps.Pop(); ps.GSave(); ps.G.Path = new PathData(); ps.ExecObject(u);
            if (m is { } mx) ps.G.Ctm = mx.Then(ps.G.Ctm);
            ps.StrokeNow(); ps.GRestore();
        });

        Def("erasepage", _ => { });
        Def("fill", ps => { ps.Paint(false); ps.G.Path = new PathData(); ps.G.Cur = null; });
        Def("eofill", ps => { ps.Paint(true); ps.G.Path = new PathData(); ps.G.Cur = null; });
        Def("stroke", ps => { ps.StrokeNow(); ps.G.Path = new PathData(); ps.G.Cur = null; });
        Def("rectfill", ps =>
        {
            ps.GSave(); ps.G.Path = new PathData(); ps.G.Cur = null;
            ps.RectPath(); ps.Paint(false);
            ps.GRestore();
        });
        Def("rectstroke", ps =>
        {
            Matrix? m = ps.PopOptMatrix(out var mm) ? mm : null;
            ps.GSave(); ps.G.Path = new PathData(); ps.G.Cur = null;
            ps.RectPath();
            if (m is { } mx) ps.G.Ctm = mx.Then(ps.G.Ctm);
            ps.StrokeNow();
            ps.GRestore();
        });
        Def("shfill", ps => ps.Pop());
        Def("image", ps => ps.ImageOp(0));
        Def("colorimage", ps => ps.ImageOp(1));
        Def("imagemask", ps => ps.ImageOp(2));

        Def("setgray", ps => ps.SetColor([PsName.Of("DeviceGray")], [new PsReal(ps.PopNum())]));
        Def("currentgray", ps => { var c = ps.G.Color; ps.Push(c.N switch { 1 => c.C0, 3 => 0.3 * c.C0 + 0.59 * c.C1 + 0.11 * c.C2, _ => 1 - Math.Min(1, 0.3 * c.C0 + 0.59 * c.C1 + 0.11 * c.C2 + c.C3) }); });
        Def("setrgbcolor", ps => { var b = ps.Pop(); var g = ps.Pop(); var r = ps.Pop(); ps.SetColor([PsName.Of("DeviceRGB")], [r, g, b]); });
        Def("currentrgbcolor", ps => { var c = ToRgb(ps.G.Color); ps.Push(c.r); ps.Push(c.g); ps.Push(c.b); });
        Def("sethsbcolor", ps =>
        {
            var v = ps.PopNum(); var s = ps.PopNum(); var h = ps.PopNum();
            var (r, g, b) = Hsb(h, s, v);
            ps.SetColor([PsName.Of("DeviceRGB")], [new PsReal(r), new PsReal(g), new PsReal(b)]);
        });
        Def("currenthsbcolor", ps => { var c = ToRgb(ps.G.Color); ps.Push(0); ps.Push(0); ps.Push(Math.Max(c.r, Math.Max(c.g, c.b))); });
        Def("setcmykcolor", ps => { var k = ps.Pop(); var y = ps.Pop(); var m = ps.Pop(); var c = ps.Pop(); ps.SetColor([PsName.Of("DeviceCMYK")], [c, m, y, k]); });
        Def("currentcmykcolor", ps =>
        {
            var c = ps.G.Color;
            if (c.N == 4) { ps.Push(c.C0); ps.Push(c.C1); ps.Push(c.C2); ps.Push(c.C3); return; }
            var (r, g, b) = ToRgb(c);
            var k = 1 - Math.Max(r, Math.Max(g, b));
            ps.Push(1 - r - k); ps.Push(1 - g - k); ps.Push(1 - b - k); ps.Push(k);
        });
        Def("setcolorspace", ps =>
        {
            var cs = ps.Pop();
            var arr = cs is PsArray a ? a.All().ToArray() : [cs];
            var n = ps.SpaceComps(arr);
            var init = new PsObj[n];
            var fam = arr[0].ToString();
            for (var i = 0; i < n; i++) init[i] = PsInt.Of(fam == "DeviceCMYK" && i == 3 ? 1 : fam is "Separation" or "DeviceN" ? 1 : 0);
            if (fam == "DeviceCMYK") { init = [PsInt.Of(0), PsInt.Of(0), PsInt.Of(0), PsInt.Of(1)]; }
            if (fam == "Pattern") init = [PsNull.Value];
            ps.SetColor(arr, init);
        });
        Def("currentcolorspace", ps => ps.Push(new PsArray(ps.G.ColorSpace.ToArray())));
        Def("setcolor", ps =>
        {
            var fam = ps.G.ColorSpace[0].ToString();
            if (fam == "Pattern")
            {
                var pat = ps.Pop();
                ps.G.Pattern = pat;
                // Patterns are not drawn: a light gray stands in (Pscript uses them for hatched brushes).
                ps.G.Color = new PsColor(1, 0.75);
                if (ps.G.ColorSpace.Length > 1 && pat is PsDict pd && pd.Get("PaintType") is PsInt { V: 2 })
                {
                    var under = ps.G.ColorSpace[1] is PsArray ua ? ua.All().ToArray() : [ps.G.ColorSpace[1]];
                    var k = ps.SpaceComps(under);
                    var comps = new PsObj[k];
                    for (var i = k - 1; i >= 0; i--) comps[i] = ps.Pop();
                    ps.G.Color = ps.Resolve(under, comps);
                }
                return;
            }
            var n = ps.SpaceComps(ps.G.ColorSpace);
            var c = new PsObj[n];
            for (var i = n - 1; i >= 0; i--) c[i] = ps.Pop();
            ps.SetColor(ps.G.ColorSpace, c);
        });
        Def("currentcolor", ps => { foreach (var c in ps.G.ColorComps) ps.Push(c); });
        Def("setpattern", ps =>
        {
            var pat = ps.Pop();
            ps.G.ColorSpace = [PsName.Of("Pattern")];
            ps.G.Pattern = pat;
            ps.G.Color = new PsColor(1, 0.75);
        });
        Def("makepattern", ps => { ps.Pop(); var d = ps.Pop<PsDict>(); var c = new PsDict(d.D.Count + 1); foreach (var kv in d.D) c.D[kv.Key] = kv.Value; ps.Push(c); });
        Def("execform", ps =>
        {
            var f = ps.Pop<PsDict>();
            ps.GSave();
            if (f.Get("Matrix") is PsArray m) ps.G.Ctm = Matrix.From(m).Then(ps.G.Ctm);
            ps.Push(f);
            ps.ExecObject(f.Get("PaintProc") ?? new PsArray([], true));
            ps.GRestore();
        });

        Def("showpage", ps => ps.ShowPage());
        Def("copypage", _ => { });
        Def("nulldevice", _ => { });
        Def("setpagedevice", ps =>
        {
            var d = ps.Pop<PsDict>();
            foreach (var kv in d.D) ps._pageDevice.D[kv.Key] = kv.Value;
            if (d.Get("PageSize") is PsArray { Len: 2 } sz)
            {
                ps._pageW = Num(sz[0]); ps._pageH = Num(sz[1]);
                if (ps._pageW < 1 || ps._pageH < 1) { ps._pageW = 595; ps._pageH = 842; }
                if (!ps.Device.PageDirty) ps.Device.PageSize(ps._pageW, ps._pageH);
            }
            var font = ps.G.Font;
            ps.G = new GState { Font = font };
        });
        Def("currentpagedevice", ps => ps.Push(ps._pageDevice));
        Def("setpageparams", ps => { ps.Pop(); ps.Pop(); ps.Pop(); ps.Pop(); });
        Def("setdevice", ps => ps.Pop());
        Def("letter", ps => ps.SetPage(612, 792));
        Def("legal", ps => ps.SetPage(612, 1008));
        Def("a4", ps => ps.SetPage(595, 842));
        Def("b5", ps => ps.SetPage(516, 729));
        Def("a3", ps => ps.SetPage(842, 1191));
        Def("note", _ => { });

        void S(string n, Action<PsInterp> f) => StatusDict.Put(n, new PsOperator(n, f));
        S("product", ps => ps.Push(PsString.Of("Virarth PostScript")));
        S("setjobtimeout", ps => ps.Pop());
        S("jobtimeout", ps => ps.Push(0));
        S("setmanualfeed", ps => ps.Pop());
        S("manualfeed", ps => ps.Push(false));
        S("setduplexmode", ps => ps.Pop());
        S("duplexmode", ps => ps.Push(false));
        S("settumble", ps => ps.Pop());
        S("setresolution", ps => ps.Pop());
        S("resolution", ps => ps.Push(600));
        S("setpapertray", ps => ps.Pop());
        S("papertray", ps => ps.Push(1));
        S("setsccbatch", ps => { ps.Pop(); ps.Pop(); });
        S("setdefaulttimeouts", ps => { ps.Pop(); ps.Pop(); ps.Pop(); });
        S("waittimeout", ps => ps.Push(0));
        S("printername", ps => { var s = ps.Pop<PsString>(); ps.Push(s.Sub(0, 0)); });
        S("pagecount", ps => ps.Push(0));
        S("letter", ps => ps.SetPage(612, 792));
        S("a4", ps => ps.SetPage(595, 842));
        S("lettertray", _ => { });
        S("a4tray", _ => { });
        S("legaltray", _ => { });
        StatusDict.Put("processcolors", new PsOperator("processcolors", ps => ps.Push(4)));
        StatusDict.Put("deviceinfo", new PsOperator("deviceinfo", ps => ps.Push(new PsDict())));
    }

    void SetPage(double w, double h)
    {
        _pageW = w; _pageH = h;
        if (!Device.PageDirty) Device.PageSize(w, h);
    }

    void PushMatrix(Matrix m)
    {
        // The optional-matrix forms store into that matrix, so a fresh one is pushed.
        Push(m.ToArray());
    }

    void PushPt((double x, double y) p) { Push(p.x); Push(p.y); }

    public void ShowPage()
    {
        if (_pageDevice.Get("EndPage") is PsArray) { }
        Device.ShowPage();
        Device.PageSize(_pageW, _pageH);
        var font = G.Font;
        G = new GState { Font = font };
        _gstack.RemoveAll(g => !g.SaveMark);
    }

    void MoveDev((double x, double y) p)
    {
        G.Path.Move(p.x, p.y);
        G.Cur = p; G.SubStart = p;
    }

    void LineDev((double x, double y) p)
    {
        CurPoint();
        G.Path.Line(p.x, p.y);
        G.Cur = p;
    }

    void CurveUser((double x, double y) p1, (double x, double y) p2, (double x, double y) p3)
    {
        CurPoint();
        var a = G.Ctm.Apply(p1.x, p1.y); var b = G.Ctm.Apply(p2.x, p2.y); var c = G.Ctm.Apply(p3.x, p3.y);
        G.Path.Curve(a.x, a.y, b.x, b.y, c.x, c.y);
        G.Cur = c;
    }

    void Arc(double cx, double cy, double r, double a1, double a2, bool neg)
    {
        if (neg) { while (a2 > a1) a2 -= 360; }
        else { while (a2 < a1) a2 += 360; }
        var start = (cx + r * Math.Cos(a1 * Math.PI / 180), cy + r * Math.Sin(a1 * Math.PI / 180));
        var dev = G.Ctm.Apply(start.Item1, start.Item2);
        if (G.Cur is null) MoveDev(dev); else LineDev(dev);
        var total = a2 - a1;
        var n = Math.Max(1, (int)Math.Ceiling(Math.Abs(total) / 90 - 1e-9));
        var step = total / n;
        for (var i = 0; i < n; i++)
        {
            var t1 = (a1 + i * step) * Math.PI / 180; var t2 = (a1 + (i + 1) * step) * Math.PI / 180;
            var k = 4.0 / 3 * Math.Tan((t2 - t1) / 4);
            var p1 = (cx + r * (Math.Cos(t1) - k * Math.Sin(t1)), cy + r * (Math.Sin(t1) + k * Math.Cos(t1)));
            var p2 = (cx + r * (Math.Cos(t2) + k * Math.Sin(t2)), cy + r * (Math.Sin(t2) - k * Math.Cos(t2)));
            var p3 = (cx + r * Math.Cos(t2), cy + r * Math.Sin(t2));
            CurveUser(p1, p2, p3);
        }
    }

    (double x1, double y1, double x2, double y2) ArcTo((double x, double y) p1, (double x, double y) p2, double r)
    {
        var inv = G.Ctm.Inverse() ?? throw new PsError("undefinedresult");
        var c = CurPoint();
        var p0 = inv.Apply(c.x, c.y);
        double ax = p0.x - p1.x, ay = p0.y - p1.y, bx = p2.x - p1.x, by = p2.y - p1.y;
        double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
        if (la == 0 || lb == 0) { LineDev(G.Ctm.Apply(p1.x, p1.y)); return (p1.x, p1.y, p1.x, p1.y); }
        ax /= la; ay /= la; bx /= lb; by /= lb;
        var cos = ax * bx + ay * by;
        var angle = Math.Acos(Math.Clamp(cos, -1, 1));
        if (Math.Abs(Math.Sin(angle)) < 1e-9) { LineDev(G.Ctm.Apply(p1.x, p1.y)); return (p1.x, p1.y, p1.x, p1.y); }
        var d = r / Math.Tan(angle / 2);
        var t1 = (p1.x + ax * d, p1.y + ay * d);
        var t2 = (p1.x + bx * d, p1.y + by * d);
        LineDev(G.Ctm.Apply(t1.Item1, t1.Item2));
        var k = 4.0 / 3 * Math.Tan((Math.PI - angle) / 4);
        // Control points along the tangents toward the corner, at k * r.
        var cp1 = (t1.Item1 - ax * k * r, t1.Item2 - ay * k * r);
        var cp2 = (t2.Item1 - bx * k * r, t2.Item2 - by * k * r);
        CurveUser(cp1, cp2, t2);
        return (t1.Item1, t1.Item2, t2.Item1, t2.Item2);
    }

    void RectPath()
    {
        var o = Pop();
        if (o is PsArray a)
        {
            for (var i = 0; i + 3 < a.Len; i += 4) Rect(Num(a[i]), Num(a[i + 1]), Num(a[i + 2]), Num(a[i + 3]));
            return;
        }
        if (o is PsString) return;   // encoded number strings: not used by the drivers
        var h = Num(o); var w = PopNum(); var (x, y) = PopPoint();
        Rect(x, y, w, h);
    }

    void Rect(double x, double y, double w, double h)
    {
        MoveDev(G.Ctm.Apply(x, y));
        LineDev(G.Ctm.Apply(x + w, y));
        LineDev(G.Ctm.Apply(x + w, y + h));
        LineDev(G.Ctm.Apply(x, y + h));
        G.Path.Close();
        G.Cur = G.SubStart;
    }

    void ClipPath(bool evenOdd)
    {
        if (G.Path.Empty) { G.Clip = new ClipNode(G.Clip, new PathData(), evenOdd); return; }
        G.Clip = new ClipNode(G.Clip, new PathData(G.Path), evenOdd);
    }

    void Paint(bool evenOdd)
    {
        if (G.Path.Empty) return;
        Device.Fill(new PathData(G.Path), evenOdd, PaintColor(), G.Clip);
    }

    PsColor? PaintColor() => _uncolored > 0 ? null : G.Color;
    int _uncolored;

    void StrokeNow()
    {
        if (G.Path.Empty) return;
        var inv = G.Ctm.Inverse();
        var st = new StrokeStyle { Width = G.LineWidth, Cap = G.LineCap, Join = G.LineJoin, Miter = G.MiterLimit, Dash = G.Dash, DashOffset = G.DashOffset };
        if (inv is null)
        {
            // A degenerate CTM (one axis squashed): stroke in device space with a hairline.
            st.Width = 0;
            Device.Stroke(new PathData(G.Path), Matrix.Identity, st, PaintColor(), G.Clip);
            return;
        }
        Device.Stroke(G.Path.Transform(inv.Value), G.Ctm, st, PaintColor(), G.Clip);
    }


    void SetColor(PsObj[] space, PsObj[] comps)
    {
        G.ColorSpace = space;
        G.ColorComps = comps;
        G.Pattern = null;
        G.Color = Resolve(space, comps);
    }

    int SpaceComps(PsObj[] space)
    {
        var fam = space[0].ToString();
        return fam switch
        {
            "DeviceGray" or "CalGray" or "CIEBasedA" or "Indexed" or "Separation" or "Pattern" => 1,
            "DeviceRGB" or "CalRGB" or "CIEBasedABC" or "CIEBasedDEF" or "Lab" => 3,
            "DeviceCMYK" or "CIEBasedDEFG" => 4,
            "DeviceN" => space.Length > 1 && space[1] is PsArray names ? names.Len : 1,
            "ICCBased" => space.Length > 1 && space[1] is PsDict d && d.Get("N") is PsInt n ? n.V : 3,
            _ => 1,
        };
    }

    public PsColor Resolve(PsObj[] space, PsObj[] comps)
    {
        double C(int i) => i < comps.Length && IsNum(comps[i]) ? Num(comps[i]) : 0;
        var fam = space[0].ToString();
        switch (fam)
        {
            case "DeviceGray": case "CalGray": case "CIEBasedA": return new PsColor(1, Clamp(C(0)));
            case "DeviceRGB": case "CalRGB": case "CIEBasedABC": case "CIEBasedDEF": return new PsColor(3, Clamp(C(0)), Clamp(C(1)), Clamp(C(2)));
            case "DeviceCMYK": case "CIEBasedDEFG": return new PsColor(4, Clamp(C(0)), Clamp(C(1)), Clamp(C(2)), Clamp(C(3)));
            case "ICCBased":
            {
                var n = SpaceComps(space);
                return n == 1 ? new PsColor(1, Clamp(C(0))) : n == 4 ? new PsColor(4, Clamp(C(0)), Clamp(C(1)), Clamp(C(2)), Clamp(C(3))) : new PsColor(3, Clamp(C(0)), Clamp(C(1)), Clamp(C(2)));
            }
            case "Indexed" when space.Length >= 4:
            {
                var bas = space[1] is PsArray ba ? ba.All().ToArray() : [space[1]];
                var nb = SpaceComps(bas);
                var idx = (int)Math.Clamp(Math.Round(C(0)), 0, Num(space[2]));
                var vals = new PsObj[nb];
                if (space[3] is PsString lut)
                    for (var i = 0; i < nb; i++) vals[i] = new PsReal(idx * nb + i < lut.Len ? lut[idx * nb + i] / 255.0 : 0);
                else
                {
                    Push(idx);
                    ExecObject(space[3]);
                    for (var i = nb - 1; i >= 0; i--) vals[i] = Pop();
                }
                return Resolve(bas, vals);
            }
            case "Separation" or "DeviceN" when space.Length >= 4:
            {
                if (space[1] is PsName { N: "All" }) return new PsColor(1, 1 - Clamp(C(0)));
                if (space[1] is PsName { N: "None" }) return new PsColor(1, 1);
                var alt = space[2] is PsArray aa ? aa.All().ToArray() : [space[2]];
                var na = SpaceComps(alt);
                var before = Ops.Count;
                try
                {
                    foreach (var c in comps) Push(c);
                    ExecObject(space[3]);
                    var vals = new PsObj[na];
                    for (var i = na - 1; i >= 0; i--) vals[i] = Pop();
                    return Resolve(alt, vals);
                }
                catch (PsError)
                {
                    if (Ops.Count > before) Ops.RemoveRange(before, Ops.Count - before);
                    return new PsColor(1, 1 - Clamp(C(0)));
                }
            }
            default: return new PsColor(1, Clamp(C(0)));
        }
    }

    static double Clamp(double v) => double.IsNaN(v) ? 0 : Math.Clamp(v, 0, 1);

    static (double r, double g, double b) ToRgb(PsColor c) => c.N switch
    {
        1 => (c.C0, c.C0, c.C0),
        3 => (c.C0, c.C1, c.C2),
        _ => (1 - Math.Min(1, c.C0 + c.C3), 1 - Math.Min(1, c.C1 + c.C3), 1 - Math.Min(1, c.C2 + c.C3)),
    };

    static (double, double, double) Hsb(double h, double s, double v)
    {
        h = (h - Math.Floor(h)) * 6;
        var i = (int)h; var f = h - i;
        double p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        return i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
    }


    /// <param name="kind">0 image, 1 colorimage, 2 imagemask.</param>
    void ImageOp(int kind)
    {
        var img = new ImageData();
        Matrix imgMatrix;
        PsStream[] sources;
        var multi = false;
        if (kind != 1 && Top() is PsDict d)
        {
            Pop();
            img.Width = (int)Num(d.Get("Width") ?? throw new PsError("typecheck"));
            img.Height = (int)Num(d.Get("Height") ?? throw new PsError("typecheck"));
            img.Bpc = d.Get("BitsPerComponent") is { } bpc ? (int)Num(bpc) : 1;
            imgMatrix = d.Get("ImageMatrix") is PsArray im ? Matrix.From(im) : Matrix.Identity;
            multi = d.Get("MultipleDataSources") is PsBool { V: true };
            var ds = d.Get("DataSource") ?? throw new PsError("typecheck");
            sources = multi && ds is PsArray dsa && !dsa.Exec ? dsa.All().Select(Source).ToArray() : [Source(ds)];
            if (d.Get("Decode") is PsArray dec) img.Decode = dec.All().Select(Num).ToArray();
            if (kind == 2)
            {
                img.IsMask = true;
                img.Bpc = 1;
                img.MaskPaintsOnes = img.Decode is { Length: 2 } && img.Decode[0] > img.Decode[1];
            }
            else
            {
                SetImageSpace(img, G.ColorSpace);
                // ImageType 4: samples of this color (or in these ranges) are not painted.
                if (d.Get("MaskColor") is PsArray mc)
                {
                    var v = mc.All().Select(o => (int)Num(o)).ToArray();
                    img.MaskColor = v.Length == img.Comps ? v.SelectMany(x => new[] { x, x }).ToArray() : v;
                }
            }
        }
        else if (kind == 2)
        {
            var src = Pop(); imgMatrix = PopMatrix(); var polarity = PopBool();
            img.Height = PopInt(); img.Width = PopInt();
            img.IsMask = true; img.Bpc = 1; img.MaskPaintsOnes = polarity;
            sources = [Source(src)];
        }
        else if (kind == 1)
        {
            var ncomp = PopInt(); multi = PopBool();
            var srcs = new PsObj[multi ? ncomp : 1];
            for (var i = srcs.Length - 1; i >= 0; i--) srcs[i] = Pop();
            imgMatrix = PopMatrix(); img.Bpc = PopInt(); img.Height = PopInt(); img.Width = PopInt();
            img.Space = ncomp == 4 ? ImageSpace.Cmyk : ncomp == 3 ? ImageSpace.Rgb : ImageSpace.Gray;
            sources = srcs.Select(Source).ToArray();
        }
        else
        {
            var src = Pop(); imgMatrix = PopMatrix(); img.Bpc = PopInt(); img.Height = PopInt(); img.Width = PopInt();
            img.Space = ImageSpace.Gray;
            sources = [Source(src)];
        }
        if (img.Width <= 0 || img.Height <= 0) return;
        if (img.Bpc is not (1 or 2 or 4 or 8 or 12 or 16)) throw new PsError("rangecheck");

        // Read the samples: one source has them interleaved; several give one component each, row by row.
        var comps = img.IsMask ? 1 : img.Comps;
        if (sources.Length == 1 && sources[0] is DctStream dct)
        {
            img.Jpeg = dct.ReadAll();
        }
        else if (sources.Length == 1 || !multi)
        {
            var rowBytes = (img.Width * comps * img.Bpc + 7) / 8;
            var total = rowBytes * img.Height;
            var buf = new byte[total];
            var got = sources[0].ReadInto(buf, 0, total);
            img.Samples = buf;
            _ = got;
        }
        else
        {
            var planeRow = (img.Width * img.Bpc + 7) / 8;
            var planes = new byte[sources.Length][];
            for (var c = 0; c < sources.Length; c++) planes[c] = new byte[planeRow * img.Height];
            for (var row = 0; row < img.Height; row++)
                for (var c = 0; c < sources.Length; c++)
                    sources[c].ReadInto(planes[c], row * planeRow, planeRow);
            img.Samples = Interleave(planes, img.Width, img.Height, img.Bpc);
        }
        if (img.Bpc == 16) { img.Samples = Down16(img.Samples); img.Bpc = 8; }
        if (img.Bpc == 12) { img.Samples = Down12(img.Samples, img.Width * comps, img.Height); img.Bpc = 8; }

        var inv = imgMatrix.Inverse();
        if (inv is null) return;
        var unit = new Matrix(img.Width, 0, 0, -img.Height, 0, img.Height).Then(inv.Value).Then(G.Ctm);
        Device.Image(img, unit, img.IsMask ? (_uncolored > 0 ? null : G.Color) : null, G.Clip);
    }

    void SetImageSpace(ImageData img, PsObj[] space)
    {
        var fam = space[0].ToString();
        switch (fam)
        {
            case "DeviceRGB" or "CalRGB" or "CIEBasedABC" or "CIEBasedDEF": img.Space = ImageSpace.Rgb; break;
            case "DeviceCMYK" or "CIEBasedDEFG": img.Space = ImageSpace.Cmyk; break;
            case "ICCBased": img.Space = SpaceComps(space) switch { 1 => ImageSpace.Gray, 4 => ImageSpace.Cmyk, _ => ImageSpace.Rgb }; break;
            case "Indexed" when space.Length >= 4:
            {
                img.Space = ImageSpace.Indexed;
                img.Hival = (int)Num(space[2]);
                var bas = space[1] is PsArray ba ? ba.All().ToArray() : [space[1]];
                var nb = SpaceComps(bas);
                img.IndexedBase = nb == 1 ? ImageSpace.Gray : nb == 4 ? ImageSpace.Cmyk : ImageSpace.Rgb;
                var lut = new byte[(img.Hival + 1) * nb];
                if (space[3] is PsString s) Array.Copy(s.Buf, s.Off, lut, 0, Math.Min(s.Len, lut.Length));
                else
                    for (var i = 0; i <= img.Hival; i++)
                    {
                        Push(i); ExecObject(space[3]);
                        for (var k = nb - 1; k >= 0; k--) lut[i * nb + k] = (byte)Math.Round(Clamp(PopNum()) * 255);
                    }
                img.Lookup = lut;
                break;
            }
            case "Separation" or "DeviceN":
                // One component of ink: shown as gray (1 = full ink = black).
                img.Space = ImageSpace.Gray;
                img.Decode = [1, 0];
                break;
            default: img.Space = ImageSpace.Gray; break;
        }
    }

    static byte[] Interleave(byte[][] planes, int w, int h, int bpc)
    {
        var n = planes.Length;
        var planeRow = (w * bpc + 7) / 8;
        var outRow = (w * n * bpc + 7) / 8;
        var o = new byte[outRow * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                for (var c = 0; c < n; c++)
                    PutBits(o, y * outRow * 8 + (x * n + c) * bpc, bpc, GetBits(planes[c], y * planeRow * 8 + x * bpc, bpc));
        return o;
    }

    static int GetBits(byte[] b, int bit, int n)
    {
        var v = 0;
        for (var i = 0; i < n; i++, bit++) v = v << 1 | (bit / 8 < b.Length ? b[bit / 8] >> (7 - bit % 8) & 1 : 0);
        return v;
    }

    static void PutBits(byte[] b, int bit, int n, int v)
    {
        for (var i = n - 1; i >= 0; i--, bit++)
            if ((v >> i & 1) != 0) b[bit / 8] |= (byte)(1 << (7 - bit % 8));
    }

    static byte[] Down16(byte[] s) { var o = new byte[s.Length / 2]; for (var i = 0; i < o.Length; i++) o[i] = s[2 * i]; return o; }

    static byte[] Down12(byte[] s, int samplesPerRow, int h)
    {
        var rowIn = (samplesPerRow * 12 + 7) / 8;
        var o = new byte[samplesPerRow * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < samplesPerRow; x++)
                o[y * samplesPerRow + x] = (byte)(GetBits(s, y * rowIn * 8 + x * 12, 12) >> 4);
        return o;
    }
}

/// <summary>DCTDecode: the JPEG is not decoded, it goes into the PDF as it is.</summary>
public sealed class DctStream(PsStream src) : PsStream
{
    public byte[] ReadAll()
    {
        // Over an ASCII filter read to its end ('>' or '~>'); from the file, up to the JPEG end marker.
        var toEod = src is AsciiHexStream or Ascii85Stream;
        var b = new List<byte>();
        var prev = -1;
        while (true)
        {
            var c = src.Read();
            if (c < 0) break;
            b.Add((byte)c);
            if (!toEod && prev == 0xFF && c == 0xD9) break;
            prev = c;
        }
        return b.ToArray();
    }
    protected override int ReadRaw() => src.Read();
}
