using System.Globalization;
using System.Text;

namespace Virarth.Print.PostScript;

/// <summary>PostScript Level 2 interpreter for Windows printer drivers (Pscript, AdobePS); uncaught errors are noted and skipped.
/// Not done: save/restore of VM contents (graphics state only), binary tokens, Level 3.</summary>
public sealed partial class PsInterp
{
    public readonly List<PsObj> Ops = new(500);
    readonly List<PsDict> _dicts = new();
    public readonly PsDict SystemDict = new(600), UserDict = new(200), GlobalDict = new(50), ErrorDict = new(40), DollarError = new(10),
        StatusDict = new(60), FontDirectory = new(50);
    readonly Dictionary<string, PsDict> _resources = new();
    public readonly List<string> Log = new();
    readonly Random _rand = new(1);
    int _saveLevel;
    long _steps;
    public long MaxSteps = 2_000_000_000;
    PsStream? _currentFile;

    public PsInterp(IPsDevice device)
    {
        Device = device;
        DefineLanguage();
        DefineGraphics();
        DefineFonts();
        _dicts.Add(SystemDict);
        _dicts.Add(GlobalDict);
        _dicts.Add(UserDict);
        SystemDict.Put("systemdict", SystemDict);
        SystemDict.Put("userdict", UserDict);
        SystemDict.Put("globaldict", GlobalDict);
        SystemDict.Put("errordict", ErrorDict);
        SystemDict.Put("$error", DollarError);
        SystemDict.Put("statusdict", StatusDict);
        SystemDict.Put("FontDirectory", FontDirectory);
        SystemDict.Put("GlobalFontDirectory", FontDirectory);
        SystemDict.Put("true", PsBool.True);
        SystemDict.Put("false", PsBool.False);
        SystemDict.Put("null", PsNull.Value);
        SystemDict.Put("mark", PsMark.Value);   // also an operator below
        SystemDict.Put("StandardEncoding", Encodings.Standard());
        SystemDict.Put("ISOLatin1Encoding", Encodings.IsoLatin1());
        SystemDict.Put("=string", new PsString(new byte[128]));
        foreach (var e in new[] { "dictfull", "dictstackoverflow", "dictstackunderflow", "execstackoverflow", "interrupt", "invalidaccess",
            "invalidexit", "invalidfileaccess", "invalidfont", "invalidrestore", "ioerror", "limitcheck", "nocurrentpoint", "rangecheck",
            "stackoverflow", "stackunderflow", "syntaxerror", "timeout", "typecheck", "undefined", "undefinedfilename", "undefinedresult",
            "unmatchedmark", "unregistered", "VMerror", "configurationerror", "undefinedresource" })
            ErrorDict.Put(e, new PsOperator(e, ps => throw new PsError(e)));
        ErrorDict.Put("handleerror", new PsOperator("handleerror", _ => { }));
        DollarError.Put("newerror", PsBool.False);
        foreach (var cat in new[] { "Font", "CIDFont", "CMap", "Encoding", "ProcSet", "Category", "Form", "Pattern", "ColorSpace",
            "Halftone", "FontType", "ColorRendering", "IdiomSet", "Generic", "Filter", "ColorSpaceFamily", "Emulator", "IODevice",
            "ColorRenderingType", "FMapType", "CIDFontType", "HalftoneType", "ImageType", "PatternType", "ShadingType", "FunctionType" })
            _resources[cat] = new PsDict();
        _resources["Encoding"].Put("StandardEncoding", SystemDict.Get("StandardEncoding")!);
        _resources["Encoding"].Put("ISOLatin1Encoding", SystemDict.Get("ISOLatin1Encoding")!);
        foreach (var t in new[] { 0, 1, 3, 42 }) _resources["FontType"].Put(PsInt.Of(t), PsInt.Of(t));
        foreach (var t in new[] { 1, 2, 3, 4, 5, 6, 9 }) _resources["FMapType"].Put(PsInt.Of(t), PsInt.Of(t));
        foreach (var f in new[] { "ASCIIHexDecode", "ASCII85Decode", "RunLengthDecode", "LZWDecode", "FlateDecode", "SubFileDecode" })
            _resources["Filter"].Put(f, PsName.Of(f));
        _resources["ProcSet"].Put("CIDInit", MakeCidInit());
        InitGraphics();
    }

    public readonly IPsDevice Device;


    public void Push(PsObj o)
    {
        if (Ops.Count > 100_000) throw new PsError("stackoverflow");
        Ops.Add(o);
    }
    public void Push(int v) => Push(PsInt.Of(v));
    public void Push(double v) => Push(new PsReal(v));
    public void Push(bool v) => Push(PsBool.Of(v));

    public PsObj Pop()
    {
        if (Ops.Count == 0) throw new PsError("stackunderflow");
        var o = Ops[^1];
        Ops.RemoveAt(Ops.Count - 1);
        return o;
    }

    public PsObj Top(int i = 0) => Ops.Count > i ? Ops[Ops.Count - 1 - i] : throw new PsError("stackunderflow");

    public T Pop<T>() where T : PsObj => Pop() is T t ? t : throw new PsError("typecheck");
    public int PopInt() => Pop() switch { PsInt i => i.V, PsReal r when r.V == Math.Floor(r.V) => (int)r.V, _ => throw new PsError("typecheck") };
    public double PopNum() => Pop() switch { PsInt i => i.V, PsReal r => r.V, _ => throw new PsError("typecheck") };
    public bool PopBool() => Pop<PsBool>().V;
    public static double Num(PsObj o) => o switch { PsInt i => i.V, PsReal r => r.V, _ => throw new PsError("typecheck") };
    public static bool IsNum(PsObj o) => o is PsInt or PsReal;

    public PsDict CurrentDict => _dicts[^1];

    public PsObj? Lookup(string name)
    {
        for (var i = _dicts.Count - 1; i >= 0; i--)
            if (_dicts[i].D.TryGetValue(name, out var v)) return v;
        return null;
    }

    PsObj? LookupKey(object key)
    {
        for (var i = _dicts.Count - 1; i >= 0; i--)
            if (_dicts[i].D.TryGetValue(key, out var v)) return v;
        return null;
    }

    PsDict? Where(object key)
    {
        for (var i = _dicts.Count - 1; i >= 0; i--)
            if (_dicts[i].D.ContainsKey(key)) return _dicts[i];
        return null;
    }

    void Def(string name, Action<PsInterp> fn) => SystemDict.Put(name, new PsOperator(name, fn));


    public void Run(byte[] job)
    {
        var start = 0;
        // Skip anything before the PostScript (PJL, a Ctrl-D, UEL).
        var ps = IndexOf(job, "%!"u8);
        if (ps > 0) start = ps;
        // ... and after it: Ctrl-D and PJL's UEL (ESC %-12345X).
        var end = job.AsSpan(start).IndexOf("\x1b%-12345X"u8) is var uel and >= 0 ? start + uel : job.Length;
        while (end > start && job[end - 1] is 4 or (byte)'\r' or (byte)'\n' or (byte)' ') end--;
        RunStream(new BytesStream(end == job.Length ? job : job[..end], start), top: true);
    }

    static int IndexOf(byte[] b, ReadOnlySpan<byte> pat) => b.AsSpan().IndexOf(pat);

    public void RunStream(PsStream s, bool top = false)
    {
        var saved = _currentFile;
        _currentFile = s;
        try
        {
            while (!s.Closed)
            {
                PsObj? t;
                try { t = PsScanner.Next(s, Lookup); }
                catch (PsError e) when (top) { Note(e); continue; }
                if (t is null) break;
                if (top)
                {
                    try { ExecToken(t); }
                    catch (PsError e) { Note(e); }
                    catch (PsStop) { }
                    catch (PsExit) { }
                    catch (PsQuit) { return; }
                }
                else ExecToken(t);
            }
        }
        finally { _currentFile = saved; }
    }

    void Note(PsError e)
    {
        if (Log.Count < 200) Log.Add($"error: {e.Name}" + (e.Command is null ? "" : $" ({e.Command})"));
    }

    /// <summary>An object met in a procedure or the token stream: procedures are pushed, everything else executed.</summary>
    void ExecToken(PsObj o)
    {
        if (o is PsArray { Exec: true }) { Push(o); return; }
        if (!o.Exec) { Push(o); return; }
        ExecObject(o);
    }

    public void ExecObject(PsObj o)
    {
        if (++_steps > MaxSteps) throw new PsQuit();
        switch (o)
        {
            case PsName { Exec: true } n:
            {
                var v = Lookup(n.N) ?? throw new PsError("undefined", n.N);
                if (v is PsOperator op0) { Call(op0); return; }
                if (v is PsArray { Exec: true } p0) { ExecProc(p0); return; }
                if (v.Exec) { ExecObject(v); return; }
                Push(v);
                return;
            }
            case PsOperator op: Call(op); return;
            case PsArray { Exec: true } p: ExecProc(p); return;
            case PsString { Exec: true } s: RunStream(new BytesStream(s.ToBytes())); return;
            case PsFile { Exec: true } f: RunStream(f.S); return;
            default: Push(o); return;
        }
    }

    void Call(PsOperator op)
    {
        try { op.Fn(this); }
        catch (PsError e) { e.Command ??= op.Name; throw; }
    }

    int _nest;

    public void ExecProc(PsArray p)
    {
        // Procedures run as C# calls: a job recursing without end stops here, not with a stack overflow.
        if (++_nest > 3000) { _nest--; throw new PsError("execstackoverflow"); }
        try { ExecProcBody(p); } finally { _nest--; }
    }

    void ExecProcBody(PsArray p)
    {
        var items = p.Items;
        var end = p.Off + p.Len;
        for (var i = p.Off; i < end; i++)
        {
            var o = items[i];
            if (o is PsName { Exec: true } n)
            {
                if (++_steps > MaxSteps) throw new PsQuit();
                var v = Lookup(n.N) ?? throw new PsError("undefined", n.N);
                if (v is PsOperator op0) Call(op0);
                else if (v is PsArray { Exec: true } p0) ExecProc(p0);
                else if (v.Exec) ExecObject(v);
                else Push(v);
            }
            else if (o is PsOperator op) Call(op);
            else ExecToken(o);
        }
    }


    void DefineLanguage()
    {
        Def("pop", ps => ps.Pop());
        Def("exch", ps => { var a = ps.Pop(); var b = ps.Pop(); ps.Push(a); ps.Push(b); });
        Def("dup", ps => ps.Push(ps.Top()));
        Def("copy", ps =>
        {
            var top = ps.Pop();
            if (top is PsInt n)
            {
                if (n.V < 0 || n.V > ps.Ops.Count) throw new PsError("rangecheck");
                var start = ps.Ops.Count - n.V;
                for (var i = 0; i < n.V; i++) ps.Push(ps.Ops[start + i]);
                return;
            }
            var src = ps.Pop();
            switch (src, top)
            {
                case (PsArray a, PsArray b):
                    if (b.Len < a.Len) throw new PsError("rangecheck");
                    Array.Copy(a.Items, a.Off, b.Items, b.Off, a.Len);
                    ps.Push(b.Sub(0, a.Len)); break;
                case (PsString a, PsString b):
                    if (b.Len < a.Len) throw new PsError("rangecheck");
                    Array.Copy(a.Buf, a.Off, b.Buf, b.Off, a.Len);
                    ps.Push(b.Sub(0, a.Len)); break;
                case (PsDict a, PsDict b):
                    foreach (var kv in a.D) b.D[kv.Key] = kv.Value;
                    if (a.FontData is not null && b.FontData is null) b.FontData = a.FontData;
                    ps.Push(b); break;
                case (PsGStateObj a, PsGStateObj b): b.G = a.G.Clone(); ps.Push(b); break;
                default: throw new PsError("typecheck");
            }
        });
        Def("index", ps => { var n = ps.PopInt(); ps.Push(ps.Top(n)); });
        Def("roll", ps =>
        {
            var j = ps.PopInt(); var n = ps.PopInt();
            if (n < 0 || n > ps.Ops.Count) throw new PsError("rangecheck");
            if (n == 0) return;
            j %= n; if (j < 0) j += n;
            if (j == 0) return;
            var start = ps.Ops.Count - n;
            var tmp = ps.Ops.GetRange(start, n);
            for (var i = 0; i < n; i++) ps.Ops[start + (i + j) % n] = tmp[i];
        });
        Def("clear", ps => ps.Ops.Clear());
        Def("count", ps => ps.Push(ps.Ops.Count));
        Def("mark", ps => ps.Push(PsMark.Value));
        Def("[", ps => ps.Push(PsMark.Value));
        Def("<<", ps => ps.Push(PsMark.Value));
        Def("cleartomark", ps => { var i = ps.MarkIndex(); ps.Ops.RemoveRange(i, ps.Ops.Count - i); });
        Def("counttomark", ps => ps.Push(ps.Ops.Count - ps.MarkIndex() - 1));
        Def("]", ps =>
        {
            var i = ps.MarkIndex();
            var items = ps.Ops.GetRange(i + 1, ps.Ops.Count - i - 1).ToArray();
            ps.Ops.RemoveRange(i, ps.Ops.Count - i);
            ps.Push(new PsArray(items));
        });
        Def(">>", ps =>
        {
            var i = ps.MarkIndex();
            var n = ps.Ops.Count - i - 1;
            if (n % 2 != 0) throw new PsError("rangecheck");
            var d = new PsDict(n / 2);
            for (var k = i + 1; k < ps.Ops.Count; k += 2) d.Put(ps.Ops[k], ps.Ops[k + 1]);
            ps.Ops.RemoveRange(i, ps.Ops.Count - i);
            ps.Push(d);
        });

        Def("add", ps => ps.Arith((a, b) => a + b, (a, b) => a + b));
        Def("sub", ps => ps.Arith((a, b) => a - b, (a, b) => a - b));
        Def("mul", ps => ps.Arith((a, b) => a * b, (a, b) => a * b));
        Def("div", ps => { var b = ps.PopNum(); var a = ps.PopNum(); if (b == 0) throw new PsError("undefinedresult"); ps.Push(a / b); });
        Def("idiv", ps => { var b = ps.PopInt(); var a = ps.PopInt(); if (b == 0) throw new PsError("undefinedresult"); ps.Push(a / b); });
        Def("mod", ps => { var b = ps.PopInt(); var a = ps.PopInt(); if (b == 0) throw new PsError("undefinedresult"); ps.Push(a % b); });
        Def("abs", ps => { var a = ps.Pop(); ps.Push(a is PsInt i && i.V != int.MinValue ? PsInt.Of(Math.Abs(i.V)) : new PsReal(Math.Abs(Num(a)))); });
        Def("neg", ps => { var a = ps.Pop(); ps.Push(a is PsInt i && i.V != int.MinValue ? PsInt.Of(-i.V) : new PsReal(-Num(a))); });
        Def("ceiling", ps => ps.Round(Math.Ceiling));
        Def("floor", ps => ps.Round(Math.Floor));
        Def("round", ps => ps.Round(v => Math.Floor(v + 0.5)));
        Def("truncate", ps => ps.Round(Math.Truncate));
        Def("sqrt", ps => { var a = ps.PopNum(); if (a < 0) throw new PsError("rangecheck"); ps.Push(Math.Sqrt(a)); });
        Def("atan", ps =>
        {
            var den = ps.PopNum(); var num = ps.PopNum();
            if (num == 0 && den == 0) throw new PsError("undefinedresult");
            var a = Math.Atan2(num, den) * 180 / Math.PI;
            ps.Push(a < 0 ? a + 360 : a);
        });
        Def("cos", ps => ps.Push(Math.Cos(ps.PopNum() * Math.PI / 180)));
        Def("sin", ps => ps.Push(Math.Sin(ps.PopNum() * Math.PI / 180)));
        Def("exp", ps => { var e = ps.PopNum(); var b = ps.PopNum(); ps.Push(Math.Pow(b, e)); });
        Def("ln", ps => ps.Push(Math.Log(ps.PopNum())));
        Def("log", ps => ps.Push(Math.Log10(ps.PopNum())));
        Def("rand", ps => ps.Push(ps._rand.Next()));
        Def("srand", ps => ps.PopInt());
        Def("rrand", ps => ps.Push(0));
        Def("cvi", ps =>
        {
            var a = ps.Pop();
            if (a is PsString s) a = PsScanner.Number(s.Text.Trim()) ?? throw new PsError("typecheck");
            var v = Num(a);
            if (double.IsNaN(v) || Math.Abs(v) > int.MaxValue) throw new PsError("rangecheck");
            ps.Push((int)Math.Truncate(v));
        });
        Def("cvr", ps =>
        {
            var a = ps.Pop();
            if (a is PsString s) a = PsScanner.Number(s.Text.Trim()) ?? throw new PsError("typecheck");
            ps.Push(Num(a));
        });

        Def("eq", ps => { var b = ps.Pop(); var a = ps.Pop(); ps.Push(Eq(a, b)); });
        Def("ne", ps => { var b = ps.Pop(); var a = ps.Pop(); ps.Push(!Eq(a, b)); });
        Def("gt", ps => ps.Compare(c => c > 0));
        Def("ge", ps => ps.Compare(c => c >= 0));
        Def("lt", ps => ps.Compare(c => c < 0));
        Def("le", ps => ps.Compare(c => c <= 0));
        Def("and", ps => ps.Logic((a, b) => a & b, (a, b) => a & b));
        Def("or", ps => ps.Logic((a, b) => a | b, (a, b) => a | b));
        Def("xor", ps => ps.Logic((a, b) => a ^ b, (a, b) => a ^ b));
        Def("not", ps => { var a = ps.Pop(); ps.Push(a is PsBool b ? PsBool.Of(!b.V) : PsInt.Of(~((PsInt)a).V)); });
        Def("bitshift", ps => { var s = ps.PopInt(); var v = ps.PopInt(); ps.Push(s >= 0 ? v << s : (int)((uint)v >> -s)); });

        Def("exec", ps => ps.ExecObject(ps.Pop()));
        Def("if", ps => { var p = ps.Pop(); if (ps.PopBool()) ps.ExecObject(p); });
        Def("ifelse", ps => { var f = ps.Pop(); var t = ps.Pop(); ps.ExecObject(ps.PopBool() ? t : f); });
        Def("for", ps =>
        {
            var p = ps.Pop(); var lim = ps.Pop(); var inc = ps.Pop(); var init = ps.Pop();
            try
            {
                if (init is PsInt i0 && inc is PsInt di && lim is PsInt li)
                {
                    if (di.V == 0) return;
                    for (long i = i0.V; di.V > 0 ? i <= li.V : i >= li.V; i += di.V) { ps.Push((int)i); ps.ExecObject(p); }
                }
                else
                {
                    double v = Num(init), d = Num(inc), l = Num(lim);
                    if (d == 0) return;
                    for (; d > 0 ? v <= l + 1e-9 : v >= l - 1e-9; v += d) { ps.Push(v); ps.ExecObject(p); }
                }
            }
            catch (PsExit) { }
        });
        Def("repeat", ps =>
        {
            var p = ps.Pop(); var n = ps.PopInt();
            if (n < 0) throw new PsError("rangecheck");
            try { for (var i = 0; i < n; i++) ps.ExecObject(p); } catch (PsExit) { }
        });
        Def("loop", ps =>
        {
            var p = ps.Pop();
            try { while (true) ps.ExecObject(p); } catch (PsExit) { }
        });
        Def("exit", _ => throw new PsExit());
        Def("stop", _ => throw new PsStop());
        Def("stopped", ps =>
        {
            var p = ps.Pop();
            var depth = ps._dicts.Count;
            var gdepth = ps._gstack.Count;
            try { ps.ExecObject(p); ps.Push(false); }
            catch (PsStop) { ps.Push(true); }
            catch (PsError e)
            {
                ps.DollarError.Put("newerror", PsBool.True);
                ps.DollarError.Put("errorname", PsName.Of(e.Name));
                ps.DollarError.Put("command", PsName.Of(e.Command ?? "--"));
                // Leave the dictionary stack as at the error, as a printer does; the driver's cleanup ends its 'begin's.
                ps.Push(true);
            }
            _ = depth; _ = gdepth;
        });
        Def("countexecstack", ps => ps.Push(1));
        Def("execstack", ps => ps.Push(ps.Pop<PsArray>().Sub(0, 0)));
        Def("quit", _ => throw new PsQuit());
        Def("start", _ => { });

        Def("type", ps => ps.Push(PsName.Of(ps.Pop().TypeName, true)));
        Def("cvlit", ps => ps.Push(ps.Pop().AsLit()));
        Def("cvx", ps => ps.Push(ps.Pop().AsExec()));
        Def("xcheck", ps => ps.Push(ps.Pop().Exec));
        Def("executeonly", _ => { });
        Def("noaccess", _ => { });
        Def("readonly", _ => { });
        Def("rcheck", ps => { ps.Pop(); ps.Push(true); });
        Def("wcheck", ps => { ps.Pop(); ps.Push(true); });
        Def("cvn", ps => { var s = ps.Pop<PsString>(); ps.Push(PsName.Of(s.Text, s.Exec)); });
        Def("cvs", ps =>
        {
            var buf = ps.Pop<PsString>(); var o = ps.Pop();
            var text = o switch
            {
                PsString s => s.Text,
                PsName n => n.N,
                PsInt or PsReal or PsBool => o.ToString()!,
                PsOperator op => op.Name,
                _ => "--nostringval--",
            };
            var b = Encoding.Latin1.GetBytes(text);
            if (b.Length > buf.Len) throw new PsError("rangecheck");
            b.CopyTo(buf.Buf, buf.Off);
            ps.Push(buf.Sub(0, b.Length));
        });
        Def("cvrs", ps =>
        {
            var buf = ps.Pop<PsString>(); var radix = ps.PopInt(); var n = ps.Pop();
            string text;
            if (radix == 10) text = n.ToString()!;
            else
            {
                var v = (uint)(n is PsInt i ? i.V : (int)Num(n));
                text = v == 0 ? "0" : "";
                while (v > 0) { var d = (int)(v % (uint)radix); text = (char)(d < 10 ? '0' + d : 'A' + d - 10) + text; v /= (uint)radix; }
            }
            var b = Encoding.Latin1.GetBytes(text);
            if (b.Length > buf.Len) throw new PsError("rangecheck");
            b.CopyTo(buf.Buf, buf.Off);
            ps.Push(buf.Sub(0, b.Length));
        });

        Def("array", ps => { var n = ps.PopInt(); if (n < 0) throw new PsError("rangecheck"); var a = new PsObj[n]; Array.Fill(a, PsNull.Value); ps.Push(new PsArray(a)); });
        Def("packedarray", ps =>
        {
            var n = ps.PopInt();
            var items = new PsObj[n];
            for (var i = n - 1; i >= 0; i--) items[i] = ps.Pop();
            ps.Push(new PsArray(items));
        });
        Def("setpacking", ps => ps.Pop());
        Def("currentpacking", ps => ps.Push(false));
        Def("string", ps => { var n = ps.PopInt(); if (n < 0) throw new PsError("rangecheck"); ps.Push(new PsString(new byte[n])); });
        Def("dict", ps => ps.Push(new PsDict(ps.PopInt())));
        Def("length", ps => ps.Push(ps.Pop() switch
        {
            PsArray a => a.Len,
            PsString s => s.Len,
            PsDict d => d.D.Count,
            PsName n => n.N.Length,
            _ => throw new PsError("typecheck"),
        }));
        Def("maxlength", ps => { var d = ps.Pop<PsDict>(); ps.Push(Math.Max(d.MaxLength, d.D.Count)); });
        Def("get", ps =>
        {
            var k = ps.Pop(); var c = ps.Pop();
            switch (c)
            {
                case PsArray a: { var i = ToInt(k); if (i < 0 || i >= a.Len) throw new PsError("rangecheck"); ps.Push(a[i]); break; }
                case PsString s: { var i = ToInt(k); if (i < 0 || i >= s.Len) throw new PsError("rangecheck"); ps.Push(s[i]); break; }
                case PsDict d: ps.Push(d.Get(k) ?? throw new PsError("undefined", k.ToString())); break;
                default: throw new PsError("typecheck");
            }
        });
        Def("put", ps =>
        {
            var v = ps.Pop(); var k = ps.Pop(); var c = ps.Pop();
            switch (c)
            {
                case PsArray a: { var i = ToInt(k); if (i < 0 || i >= a.Len) throw new PsError("rangecheck"); a[i] = v; break; }
                case PsString s: { var i = ToInt(k); if (i < 0 || i >= s.Len) throw new PsError("rangecheck"); s[i] = (byte)ToInt(v); break; }
                case PsDict d: d.Put(k, v); break;
                default: throw new PsError("typecheck");
            }
        });
        Def("getinterval", ps =>
        {
            var n = ps.PopInt(); var i = ps.PopInt(); var c = ps.Pop();
            switch (c)
            {
                case PsArray a: if (i < 0 || n < 0 || i + n > a.Len) throw new PsError("rangecheck"); ps.Push(a.Sub(i, n)); break;
                case PsString s: if (i < 0 || n < 0 || i + n > s.Len) throw new PsError("rangecheck"); ps.Push(s.Sub(i, n)); break;
                default: throw new PsError("typecheck");
            }
        });
        Def("putinterval", ps =>
        {
            var src = ps.Pop(); var i = ps.PopInt(); var dst = ps.Pop();
            switch (dst, src)
            {
                case (PsArray d, PsArray s): if (i < 0 || i + s.Len > d.Len) throw new PsError("rangecheck"); Array.Copy(s.Items, s.Off, d.Items, d.Off + i, s.Len); break;
                case (PsString d, PsString s): if (i < 0 || i + s.Len > d.Len) throw new PsError("rangecheck"); Array.Copy(s.Buf, s.Off, d.Buf, d.Off + i, s.Len); break;
                default: throw new PsError("typecheck");
            }
        });
        Def("aload", ps => { var a = ps.Pop<PsArray>(); foreach (var o in a.All()) ps.Push(o); ps.Push(a); });
        Def("astore", ps =>
        {
            var a = ps.Pop<PsArray>();
            for (var i = a.Len - 1; i >= 0; i--) a[i] = ps.Pop();
            ps.Push(a);
        });
        Def("forall", ps =>
        {
            var p = ps.Pop(); var c = ps.Pop();
            try
            {
                switch (c)
                {
                    case PsArray a: for (var i = 0; i < a.Len; i++) { ps.Push(a[i]); ps.ExecObject(p); } break;
                    case PsString s: for (var i = 0; i < s.Len; i++) { ps.Push(s[i]); ps.ExecObject(p); } break;
                    case PsDict d:
                        foreach (var kv in d.D.ToArray()) { ps.Push(PsDict.KeyObj(kv.Key)); ps.Push(kv.Value); ps.ExecObject(p); }
                        break;
                    default: throw new PsError("typecheck");
                }
            }
            catch (PsExit) { }
        });
        Def("anchorsearch", ps =>
        {
            var seek = ps.Pop<PsString>(); var s = ps.Pop<PsString>();
            if (s.Len >= seek.Len && s.Span[..seek.Len].SequenceEqual(seek.Span))
            { ps.Push(s.Sub(seek.Len, s.Len - seek.Len)); ps.Push(s.Sub(0, seek.Len)); ps.Push(true); }
            else { ps.Push(s); ps.Push(false); }
        });
        Def("search", ps =>
        {
            var seek = ps.Pop<PsString>(); var s = ps.Pop<PsString>();
            var i = s.Span.IndexOf(seek.Span);
            if (i >= 0)
            {
                ps.Push(s.Sub(i + seek.Len, s.Len - i - seek.Len)); ps.Push(s.Sub(i, seek.Len)); ps.Push(s.Sub(0, i)); ps.Push(true);
            }
            else { ps.Push(s); ps.Push(false); }
        });
        Def("token", ps =>
        {
            var src = ps.Pop();
            if (src is PsString s)
            {
                var st = new BytesStream(s.Buf, s.Off, s.Off + s.Len);
                var t = PsScanner.Next(st, ps.Lookup);
                if (t is null) { ps.Push(false); return; }
                var used = st.Position - s.Off;
                if (st.Peek() >= 0 && PsScanner.IsWhite(st.Peek())) used++;
                used = Math.Min(used, s.Len);
                ps.Push(s.Sub(used, s.Len - used)); ps.Push(t); ps.Push(true);
            }
            else if (src is PsFile f)
            {
                var t = PsScanner.Next(f.S, ps.Lookup);
                if (t is null) ps.Push(false); else { ps.Push(t); ps.Push(true); }
            }
            else throw new PsError("typecheck");
        });

        Def("begin", ps => { if (ps._dicts.Count > 200) throw new PsError("dictstackoverflow"); ps._dicts.Add(ps.Pop<PsDict>()); });
        Def("end", ps => { if (ps._dicts.Count <= 3) throw new PsError("dictstackunderflow"); ps._dicts.RemoveAt(ps._dicts.Count - 1); });
        Def("def", ps => { var v = ps.Pop(); var k = ps.Pop(); ps.CurrentDict.Put(k, v); });
        Def("load", ps => { var k = ps.Pop(); ps.Push(ps.LookupKey(PsDict.Key(k)) ?? throw new PsError("undefined", k.ToString())); });
        Def("store", ps =>
        {
            var v = ps.Pop(); var k = PsDict.Key(ps.Pop());
            (ps.Where(k) ?? ps.CurrentDict).D[k] = v;
        });
        Def("known", ps => { var k = ps.Pop(); var d = ps.Pop<PsDict>(); ps.Push(d.D.ContainsKey(PsDict.Key(k))); });
        Def("undef", ps => { var k = ps.Pop(); var d = ps.Pop<PsDict>(); d.D.Remove(PsDict.Key(k)); });
        Def("where", ps =>
        {
            var d = ps.Where(PsDict.Key(ps.Pop()));
            if (d is null) ps.Push(false); else { ps.Push(d); ps.Push(true); }
        });
        Def("currentdict", ps => ps.Push(ps.CurrentDict));
        Def("countdictstack", ps => ps.Push(ps._dicts.Count));
        Def("dictstack", ps =>
        {
            var a = ps.Pop<PsArray>();
            for (var i = 0; i < ps._dicts.Count && i < a.Len; i++) a[i] = ps._dicts[i];
            ps.Push(a.Sub(0, Math.Min(a.Len, ps._dicts.Count)));
        });
        Def("cleardictstack", ps => ps._dicts.RemoveRange(3, ps._dicts.Count - 3));

        Def("currentfile", ps => ps.Push(new PsFile(ps._currentFile ?? new NullStream())));
        Def("file", ps =>
        {
            ps.Pop(); var name = ps.Pop<PsString>().Text;
            if (name is "%stdin") { ps.Push(new PsFile(ps._currentFile ?? new NullStream())); return; }
            ps.Push(new PsFile(new NullStream()));
        });
        Def("closefile", ps => ps.Pop<PsFile>().S.Close());
        Def("read", ps =>
        {
            var f = ps.Pop<PsFile>();
            var b = f.S.Read();
            if (b < 0) ps.Push(false); else { ps.Push(b); ps.Push(true); }
        });
        Def("readhexstring", ps =>
        {
            var s = ps.Pop<PsString>(); var f = ps.Pop<PsFile>();
            var n = 0; int hi = -1;
            while (n < s.Len)
            {
                var c = f.S.Read();
                if (c < 0) break;
                var v = AsciiHexStream.Hex(c);
                if (v < 0) continue;
                if (hi < 0) hi = v; else { s[n++] = (byte)(hi << 4 | v); hi = -1; }
            }
            ps.Push(s.Sub(0, n)); ps.Push(n == s.Len);
        });
        Def("readstring", ps =>
        {
            var s = ps.Pop<PsString>(); var f = ps.Pop<PsFile>();
            var n = f.S.ReadInto(s.Buf, s.Off, s.Len);
            ps.Push(s.Sub(0, n)); ps.Push(n == s.Len);
        });
        Def("readline", ps =>
        {
            var s = ps.Pop<PsString>(); var f = ps.Pop<PsFile>();
            var n = 0; var got = false;
            while (true)
            {
                var c = f.S.Read();
                if (c < 0) break;
                got = true;
                if (c == '\n') break;
                if (c == '\r') { if (f.S.Peek() == '\n') f.S.Read(); break; }
                if (n >= s.Len) throw new PsError("rangecheck");
                s[n++] = (byte)c;
            }
            ps.Push(s.Sub(0, n)); ps.Push(got);
        });
        Def("bytesavailable", ps => { ps.Pop(); ps.Push(-1); });
        Def("flush", _ => { });
        Def("flushfile", ps => ps.Pop());
        Def("resetfile", ps => ps.Pop());
        Def("status", ps => { var o = ps.Pop(); if (o is PsFile f) ps.Push(!f.S.Closed); else ps.Push(false); });
        Def("write", ps => { ps.Pop(); ps.Pop(); });
        Def("writestring", ps => { ps.Pop(); ps.Pop(); });
        Def("writehexstring", ps => { ps.Pop(); ps.Pop(); });
        Def("print", ps => ps.Pop());
        Def("=", ps => ps.Pop());
        Def("==", ps => ps.Pop());
        Def("=print", ps => ps.Pop());
        Def("stack", _ => { });
        Def("pstack", _ => { });
        Def("echo", ps => ps.Pop());
        Def("eexec", ps =>
        {
            var src = ps.Pop();
            PsStream s = src switch { PsFile f => f.S, PsString str => new BytesStream(str.ToBytes()), _ => throw new PsError("typecheck") };
            ps._dicts.Add(ps.SystemDict);
            var depth = ps._dicts.Count;
            try { ps.RunStream(new EexecStream(s)); }
            finally
            {
                if (ps._dicts.Count >= depth) ps._dicts.RemoveRange(depth - 1, ps._dicts.Count - depth + 1);
            }
        });
        Def("filter", ps => ps.Push(new PsFile(ps.MakeFilter())));
        Def("run", ps => ps.Pop());
        Def("deletefile", ps => ps.Pop());
        Def("renamefile", ps => { ps.Pop(); ps.Pop(); });
        Def("filenameforall", ps => { ps.Pop(); ps.Pop(); ps.Pop(); });
        Def("setfileposition", ps => { ps.Pop(); ps.Pop(); });
        Def("fileposition", ps => { ps.Pop(); ps.Push(0); });

        // save/restore bring back only the graphics state
        Def("save", ps => { ps.GSave(true); ps.Push(new PsSave(++ps._saveLevel)); });
        Def("restore", ps =>
        {
            var s = ps.Pop<PsSave>();
            ps.RestoreTo(s);
            ps._saveLevel = Math.Max(0, s.Level - 1);
        });
        Def("vmstatus", ps => { ps.Push(ps._saveLevel); ps.Push(100000); ps.Push(8000000); });
        Def("setglobal", ps => ps.Pop());
        Def("currentglobal", ps => ps.Push(false));
        Def("gcheck", ps => { ps.Pop(); ps.Push(false); });
        Def("vmreclaim", ps => ps.Pop());
        Def("setvmthreshold", ps => ps.Pop());

        Def("bind", ps => { if (ps.Top() is PsArray a) ps.Bind(a, 0); });
        Def("null", ps => ps.Push(PsNull.Value));
        Def("usertime", ps => ps.Push((int)(ps._steps / 1000)));
        Def("realtime", ps => ps.Push((int)(ps._steps / 1000)));
        Def("languagelevel", ps => ps.Push(2));
        Def("product", ps => ps.Push(PsString.Of("Virarth PostScript")));
        // Below 2016: Pscript then uses Type 3 bitmap fonts instead of FontType 32.
        Def("version", ps => ps.Push(PsString.Of("2014.108")));
        Def("revision", ps => ps.Push(1));
        Def("serialnumber", ps => ps.Push(1));
        Def("setuserparams", ps => ps.Pop());
        Def("setsystemparams", ps => ps.Pop());
        Def("setdevparams", ps => { ps.Pop(); ps.Pop(); });
        Def("currentuserparams", ps => { var d = new PsDict(); d.Put("MaxFontItem", PsInt.Of(100000)); d.Put("MaxOpStack", PsInt.Of(100000)); ps.Push(d); });
        Def("currentsystemparams", ps => ps.Push(new PsDict()));
        Def("currentdevparams", ps => { ps.Pop(); ps.Push(new PsDict()); });
        Def("setobjectformat", ps => ps.Pop());
        Def("currentobjectformat", ps => ps.Push(0));
        Def("cachestatus", ps => { for (var i = 0; i < 7; i++) ps.Push(0); });
        Def("setcachelimit", ps => ps.Pop());
        Def("setcacheparams", ps => { var i = ps.MarkIndex(); ps.Ops.RemoveRange(i, ps.Ops.Count - i); });
        Def("currentcacheparams", ps => { ps.Push(PsMark.Value); ps.Push(0); ps.Push(0); });
        Def("prompt", _ => { });
        Def("executive", _ => { });
        Def("instroke", ps => { ps.Pop(); ps.Pop(); ps.Push(false); });
        Def("infill", ps => { ps.Pop(); ps.Pop(); ps.Push(false); });
        Def("ineofill", ps => { ps.Pop(); ps.Pop(); ps.Push(false); });

        Def("findresource", ps =>
        {
            var cat = ps.Pop().ToString()!; var key = ps.Pop();
            if (cat == "Font") { ps.Push(key); ps.ExecObject(ps.SystemDict.Get("findfont")!); return; }
            if (!ps._resources.TryGetValue(cat, out var d)) throw new PsError("undefined", cat);
            var v = d.Get(key);
            if (v is null && cat == "Category" && ps._resources.TryGetValue(key.ToString()!, out var c2)) v = c2;
            // Printer-resident Japanese CIDFonts and CMaps: stand-ins composefont maps to MS Mincho / MS Gothic.
            if (v is null && cat == "CIDFont") v = ps.HostCidFont(key.ToString()!);
            if (v is null && cat == "CMap") v = ps.HostCMap(key.ToString()!);
            ps.Push(v ?? throw new PsError("undefinedresource", key.ToString()));
        });
        Def("defineresource", ps =>
        {
            var cat = ps.Pop().ToString()!; var inst = ps.Pop(); var key = ps.Pop();
            if (!ps._resources.TryGetValue(cat, out var d)) ps._resources[cat] = d = new PsDict();
            if (cat is "Font" or "CIDFont" && inst is PsDict fd)
            {
                ps.PrepareFont(fd);
                if (cat == "Font") ps.FontDirectory.Put(key, fd);
            }
            d.Put(key, inst);
            ps.Push(inst);
        });
        Def("undefineresource", ps =>
        {
            var cat = ps.Pop().ToString()!; var key = ps.Pop();
            if (ps._resources.TryGetValue(cat, out var d)) d.D.Remove(PsDict.Key(key));
            if (cat == "Font") ps.FontDirectory.D.Remove(PsDict.Key(key));
        });
        Def("resourcestatus", ps =>
        {
            var cat = ps.Pop().ToString()!; var key = ps.Pop();
            var known = cat == "Font" ? ps.FontDirectory.D.ContainsKey(PsDict.Key(key)) || ps._resources["Font"].D.ContainsKey(PsDict.Key(key))
                : ps._resources.TryGetValue(cat, out var d) && d.D.ContainsKey(PsDict.Key(key));
            if (known) { ps.Push(1); ps.Push(0); ps.Push(true); } else ps.Push(false);
        });
        Def("resourceforall", ps => { ps.Pop(); ps.Pop(); ps.Pop(); ps.Pop(); });
        Def("findencoding", ps =>
        {
            var k = ps.Pop();
            ps.Push(ps._resources["Encoding"].Get(k) ?? ps.SystemDict.Get("StandardEncoding")!);
        });
    }

    static int ToInt(PsObj o) => o switch { PsInt i => i.V, PsReal r when r.V == Math.Floor(r.V) => (int)r.V, _ => throw new PsError("typecheck") };

    int MarkIndex()
    {
        for (var i = Ops.Count - 1; i >= 0; i--) if (Ops[i] is PsMark) return i;
        throw new PsError("unmatchedmark");
    }

    void Arith(Func<long, long, long> fi, Func<double, double, double> fd)
    {
        var b = Pop(); var a = Pop();
        if (a is PsInt ia && b is PsInt ib)
        {
            var r = fi(ia.V, ib.V);
            if (r >= int.MinValue && r <= int.MaxValue) { Push((int)r); return; }
            Push((double)r);
            return;
        }
        Push(fd(Num(a), Num(b)));
    }

    void Round(Func<double, double> f)
    {
        var a = Pop();
        if (a is PsInt) Push(a); else Push(f(Num(a)));
    }

    void Compare(Func<int, bool> f)
    {
        var b = Pop(); var a = Pop();
        int c;
        if (IsNum(a) && IsNum(b)) c = Num(a).CompareTo(Num(b));
        else if (a is PsString sa && b is PsString sb) c = sa.Span.SequenceCompareTo(sb.Span);
        else throw new PsError("typecheck");
        Push(f(c));
    }

    void Logic(Func<bool, bool, bool> fb, Func<int, int, int> fi)
    {
        var b = Pop(); var a = Pop();
        if (a is PsBool ba && b is PsBool bb) Push(fb(ba.V, bb.V));
        else if (a is PsInt ia && b is PsInt ib) Push(fi(ia.V, ib.V));
        else throw new PsError("typecheck");
    }

    public static bool Eq(PsObj a, PsObj b)
    {
        if (IsNum(a) && IsNum(b)) return Num(a) == Num(b);
        if ((a is PsString || a is PsName) && (b is PsString || b is PsName))
            return (a is PsString sa ? sa.Text : ((PsName)a).N) == (b is PsString sb ? sb.Text : ((PsName)b).N);
        return (a, b) switch
        {
            (PsBool x, PsBool y) => x.V == y.V,
            (PsArray x, PsArray y) => x.Items == y.Items && x.Off == y.Off && x.Len == y.Len,
            (PsDict x, PsDict y) => x.D == y.D,
            (PsNull, PsNull) => true,
            (PsMark, PsMark) => true,
            (PsOperator x, PsOperator y) => x.Fn == y.Fn,
            (PsFile x, PsFile y) => x.S == y.S,
            _ => ReferenceEquals(a, b),
        };
    }

    void Bind(PsArray a, int depth)
    {
        if (depth > 50) return;
        for (var i = 0; i < a.Len; i++)
        {
            var o = a[i];
            if (o is PsName { Exec: true } n)
            {
                if (Lookup(n.N) is PsOperator op) a[i] = op;
            }
            else if (o is PsArray { Exec: true } sub) Bind(sub, depth + 1);
        }
    }

    PsStream MakeFilter()
    {
        var name = Pop().ToString()!;
        PsDict? parms = null;
        // SubFileDecode takes count and string; other filters may have a parameter dictionary.
        if (name == "SubFileDecode")
        {
            var eod = Pop() is PsString es ? es.ToBytes() : [];
            var count = PopInt();
            if (Top() is PsDict) Pop();
            return new SubFileStream(Source(Pop()), count, eod);
        }
        if (Top() is PsDict pd && !(Ops.Count >= 2 && Top(1) is PsFile or PsString or PsArray)) { parms = pd; Pop(); }
        else if (Top() is PsDict pd2 && Ops.Count >= 2) { parms = pd2; Pop(); }
        var src = Source(Pop());
        return name switch
        {
            "ASCIIHexDecode" => new AsciiHexStream(src),
            "ASCII85Decode" => new Ascii85Stream(src),
            "RunLengthDecode" => new RunLengthStream(src),
            "LZWDecode" => new LzwStream(src, (parms?.Get("EarlyChange") as PsInt)?.V != 0),
            "FlateDecode" => new FlateStream(src),
            "DCTDecode" => new DctStream(src),
            _ when name.EndsWith("Encode") => new NullStream(),
            _ => src,
        };
    }

    public PsStream Source(PsObj o) => o switch
    {
        PsFile f => f.S,
        PsString s => new BytesStream(s.ToBytes()),
        PsArray { Exec: true } p => new ProcStream(this, p),
        _ => throw new PsError("typecheck"),
    };

    PsDict MakeCidInit()
    {
        var d = new PsDict(20);
        void D(string n, Action<PsInterp> f) => d.Put(n, new PsOperator(n, f));
        D("begincmap", _ => { });
        D("endcmap", ps =>
        {
            ps.CurrentDict.Put("CodeMap", new PsCMapData(ps._cmap.ToArray()));
            ps._cmap.Clear();
        });
        D("usecmap", ps => ps.Pop());
        D("begincodespacerange", ps => ps.Pop());
        D("endcodespacerange", ps => { var i = ps.MarkIndexOrBase(); ps.Ops.RemoveRange(i, ps.Ops.Count - i); });
        D("begincidrange", ps => { ps.Pop(); ps.Push(PsMark.Value); });
        D("endcidrange", ps =>
        {
            var i = ps.MarkIndex();
            for (var k = i + 1; k + 2 < ps.Ops.Count + 1 && k + 2 <= ps.Ops.Count - 1; k += 3)
                if (ps.Ops[k] is PsString lo && ps.Ops[k + 1] is PsString hi && IsNum(ps.Ops[k + 2]))
                    ps._cmap.Add((Code(lo), Code(hi), (int)Num(ps.Ops[k + 2]), lo.Len));
            ps.Ops.RemoveRange(i, ps.Ops.Count - i);
        });
        D("begincidchar", ps => { ps.Pop(); ps.Push(PsMark.Value); });
        D("endcidchar", ps =>
        {
            var i = ps.MarkIndex();
            for (var k = i + 1; k + 1 <= ps.Ops.Count - 1; k += 2)
                if (ps.Ops[k] is PsString c && IsNum(ps.Ops[k + 1]))
                    ps._cmap.Add((Code(c), Code(c), (int)Num(ps.Ops[k + 1]), c.Len));
            ps.Ops.RemoveRange(i, ps.Ops.Count - i);
        });
        D("beginnotdefrange", ps => { ps.Pop(); ps.Push(PsMark.Value); });
        D("endnotdefrange", ps => { var i = ps.MarkIndex(); ps.Ops.RemoveRange(i, ps.Ops.Count - i); });
        D("beginbfrange", ps => { ps.Pop(); ps.Push(PsMark.Value); });
        D("endbfrange", ps => { var i = ps.MarkIndex(); ps.Ops.RemoveRange(i, ps.Ops.Count - i); });
        D("beginbfchar", ps => { ps.Pop(); ps.Push(PsMark.Value); });
        D("endbfchar", ps => { var i = ps.MarkIndex(); ps.Ops.RemoveRange(i, ps.Ops.Count - i); });
        D("beginrearrangedfont", ps => { ps.Pop(); ps.Pop(); });
        D("endrearrangedfont", _ => { });
        D("StartData", ps => { ps.Pop(); ps.Pop(); });
        return d;
    }

    readonly List<(int lo, int hi, int cid, int len)> _cmap = new();

    int MarkIndexOrBase()
    {
        // begincodespacerange leaves its count; the pairs follow. Remove the pairs back to the count.
        var i = Ops.Count;
        while (i > 0 && Ops[i - 1] is PsString) i--;
        return i;
    }

    static int Code(PsString s)
    {
        var v = 0;
        for (var i = 0; i < s.Len; i++) v = v << 8 | s[i];
        return v;
    }
}

/// <summary>A CMap's code → CID ranges (from <c>begincidrange</c>).</summary>
public sealed class PsCMapData((int lo, int hi, int cid, int len)[] ranges) : PsObj
{
    public readonly (int lo, int hi, int cid, int len)[] Ranges = ranges;
    public override string TypeName => "dicttype";
}
