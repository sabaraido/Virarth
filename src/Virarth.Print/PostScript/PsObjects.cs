using System.Globalization;
using System.Text;

namespace Virarth.Print.PostScript;

/// <summary>A PostScript object. Composite objects (strings, arrays, dictionaries) share their storage between
/// copies; the executable flag belongs to the object, so <c>cvx</c> makes a new object over the same storage.</summary>
public abstract class PsObj
{
    public virtual bool Exec => false;
    public abstract string TypeName { get; }
    public virtual PsObj AsExec() => this;
    public virtual PsObj AsLit() => this;
    public override string ToString() => "--" + TypeName + "--";
}

public sealed class PsInt(int v) : PsObj
{
    public readonly int V = v;
    public override string TypeName => "integertype";
    static readonly PsInt[] Small = Enumerable.Range(-128, 1280).Select(i => new PsInt(i)).ToArray();
    public static PsInt Of(int v) => v >= -128 && v < 1152 ? Small[v + 128] : new PsInt(v);
    public override string ToString() => V.ToString(CultureInfo.InvariantCulture);
}

public sealed class PsReal(double v) : PsObj
{
    public readonly double V = v;
    public override string TypeName => "realtype";
    public override string ToString()
    {
        var s = ((float)V).ToString("R", CultureInfo.InvariantCulture);
        return s.Contains('.') || s.Contains('E') || s.Contains("Infinity") || s.Contains("NaN") ? s : s + ".0";
    }
}

public sealed class PsBool : PsObj
{
    public readonly bool V;
    PsBool(bool v) { V = v; }
    public static readonly PsBool True = new(true), False = new(false);
    public static PsBool Of(bool v) => v ? True : False;
    public override string TypeName => "booleantype";
    public override string ToString() => V ? "true" : "false";
}

public sealed class PsNull : PsObj
{
    public static readonly PsNull Value = new();
    public override string TypeName => "nulltype";
    public override string ToString() => "null";
}

public sealed class PsMark : PsObj
{
    public static readonly PsMark Value = new();
    public override string TypeName => "marktype";
}

public sealed class PsName : PsObj
{
    public readonly string N;
    readonly bool _exec;
    PsName(string n, bool exec) { N = n; _exec = exec; }
    static readonly Dictionary<string, PsName> Lit = new(), Ex = new();
    public static PsName Of(string n, bool exec = false)
    {
        var d = exec ? Ex : Lit;
        lock (d)
        {
            if (!d.TryGetValue(n, out var p)) d[n] = p = new PsName(n, exec);
            return p;
        }
    }
    public override bool Exec => _exec;
    public override string TypeName => "nametype";
    public override PsObj AsExec() => _exec ? this : Of(N, true);
    public override PsObj AsLit() => _exec ? Of(N, false) : this;
    public override string ToString() => N;
}

public sealed class PsString : PsObj
{
    public readonly byte[] Buf;
    public readonly int Off, Len;
    readonly bool _exec;
    public PsString(byte[] buf, int off, int len, bool exec = false) { Buf = buf; Off = off; Len = len; _exec = exec; }
    public PsString(byte[] b) : this(b, 0, b.Length) { }
    public static PsString Of(string s) => new(Encoding.Latin1.GetBytes(s));
    public override bool Exec => _exec;
    public override string TypeName => "stringtype";
    public override PsObj AsExec() => _exec ? this : new PsString(Buf, Off, Len, true);
    public override PsObj AsLit() => _exec ? new PsString(Buf, Off, Len, false) : this;
    public byte this[int i] { get => Buf[Off + i]; set => Buf[Off + i] = value; }
    public byte[] ToBytes() => Buf.AsSpan(Off, Len).ToArray();
    public ReadOnlySpan<byte> Span => Buf.AsSpan(Off, Len);
    public string Text => Encoding.Latin1.GetString(Buf, Off, Len);
    public PsString Sub(int i, int n) => new(Buf, Off + i, n, _exec);
    public override string ToString() => Text;
}

public sealed class PsArray : PsObj
{
    public readonly PsObj[] Items;
    public readonly int Off, Len;
    readonly bool _exec;
    public PsArray(PsObj[] items, int off, int len, bool exec = false) { Items = items; Off = off; Len = len; _exec = exec; }
    public PsArray(PsObj[] items, bool exec = false) : this(items, 0, items.Length, exec) { }
    public override bool Exec => _exec;
    public override string TypeName => "arraytype";
    public override PsObj AsExec() => _exec ? this : new PsArray(Items, Off, Len, true);
    public override PsObj AsLit() => _exec ? new PsArray(Items, Off, Len, false) : this;
    public PsObj this[int i] { get => Items[Off + i]; set => Items[Off + i] = value; }
    public PsArray Sub(int i, int n) => new(Items, Off + i, n, _exec);
    public IEnumerable<PsObj> All() { for (var i = 0; i < Len; i++) yield return Items[Off + i]; }
}

public sealed class PsDict : PsObj
{
    public readonly Dictionary<object, PsObj> D;
    public int MaxLength;
    /// <summary>For fonts: what the font program became on the C# side (glyph cache key, parsed outlines).</summary>
    public object? FontData;
    public PsDict(int cap = 8) { D = new Dictionary<object, PsObj>(Math.Max(cap, 4)); MaxLength = cap; }
    public override string TypeName => "dicttype";

    public static object Key(PsObj k) => k switch
    {
        PsName n => n.N,
        PsString s => s.Text,
        PsInt i => i.V,
        PsReal r when r.V == Math.Floor(r.V) && Math.Abs(r.V) < int.MaxValue => (int)r.V,
        PsReal r => r.V,
        PsBool b => b.V,
        PsArray a => a.Items,
        PsDict d => d.D,
        _ => k,
    };

    public static PsObj KeyObj(object k) => k switch
    {
        string s => PsName.Of(s),
        int i => PsInt.Of(i),
        double d => new PsReal(d),
        bool b => PsBool.Of(b),
        PsObj o => o,
        _ => PsNull.Value,
    };

    public PsObj? Get(string k) => D.TryGetValue(k, out var v) ? v : null;
    public PsObj? Get(PsObj k) => D.TryGetValue(Key(k), out var v) ? v : null;
    public void Put(string k, PsObj v) => D[k] = v;
    public void Put(PsObj k, PsObj v) => D[Key(k)] = v;
    public bool Has(string k) => D.ContainsKey(k);
}

public sealed class PsOperator(string name, Action<PsInterp> fn) : PsObj
{
    public readonly string Name = name;
    public readonly Action<PsInterp> Fn = fn;
    public override bool Exec => true;
    public override string TypeName => "operatortype";
    public override string ToString() => "--" + Name + "--";
}

public sealed class PsFile(PsStream s, bool exec = false) : PsObj
{
    public readonly PsStream S = s;
    readonly bool _exec = exec;
    public override bool Exec => _exec;
    public override string TypeName => "filetype";
    public override PsObj AsExec() => _exec ? this : new PsFile(S, true);
    public override PsObj AsLit() => _exec ? new PsFile(S, false) : this;
}

public sealed class PsSave(int level) : PsObj
{
    public readonly int Level = level;
    public override string TypeName => "savetype";
}

public sealed class PsFontId : PsObj
{
    public override string TypeName => "fonttype";
}

public sealed class PsGStateObj(GState gs) : PsObj
{
    public GState G = gs;
    public override string TypeName => "gstatetype";
}

/// <summary>A PostScript error (undefined, typecheck, ...): <c>stopped</c> catches it.</summary>
public sealed class PsError(string name, string? command = null) : Exception(name + (command is null ? "" : " in " + command))
{
    public readonly string Name = name;
    public string? Command = command;
}

sealed class PsStop : Exception;
sealed class PsExit : Exception;
sealed class PsQuit : Exception;
