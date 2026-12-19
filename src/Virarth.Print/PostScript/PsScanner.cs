using System.Globalization;
using System.Text;

namespace Virarth.Print.PostScript;

/// <summary>Reads PostScript tokens from a stream. Procedures (<c>{...}</c>) come back whole, as executable arrays.</summary>
public static class PsScanner
{
    public static bool IsWhite(int c) => c is 0 or 9 or 10 or 12 or 13 or 32 or 4;
    public static bool IsDelim(int c) => c is '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';

    /// <summary>The next token, or null at the end. <paramref name="lookup"/> resolves <c>//name</c>.</summary>
    public static PsObj? Next(PsStream s, Func<string, PsObj?> lookup)
    {
        while (true)
        {
            var c = s.Read();
            if (c < 0) return null;
            if (IsWhite(c)) continue;
            if (c == '%') { SkipLine(s); continue; }
            switch (c)
            {
                case '(': return LitString(s);
                case '<':
                    if (s.Peek() == '<') { s.Read(); return PsName.Of("<<", true); }
                    if (s.Peek() == '~') { s.Read(); return A85String(s); }
                    return HexString(s);
                case '>':
                    if (s.Peek() == '>') { s.Read(); return PsName.Of(">>", true); }
                    throw new PsError("syntaxerror");
                case '[': return PsName.Of("[", true);
                case ']': return PsName.Of("]", true);
                case '{': return Proc(s, lookup);
                case '}': throw new PsError("syntaxerror", "}");
                case ')': throw new PsError("syntaxerror", ")");
                case '/':
                    if (s.Peek() == '/')
                    {
                        s.Read();
                        var n = Word(s, -1);
                        return lookup(n) ?? throw new PsError("undefined", n);
                    }
                    return PsName.Of(Word(s, -1));
            }
            if (c >= 128 && c <= 159) continue;      // binary tokens: not used by the drivers we read
            var w = Word(s, c);
            return Number(w) ?? PsName.Of(w, true);
        }
    }

    static void SkipLine(PsStream s)
    {
        while (true)
        {
            var c = s.Read();
            if (c < 0 || c == '\n' || c == '\r' || c == '\f') return;
        }
    }

    static string Word(PsStream s, int first)
    {
        var sb = new StringBuilder();
        if (first >= 0) sb.Append((char)first);
        while (true)
        {
            var c = s.Peek();
            if (c < 0 || IsWhite(c) || IsDelim(c)) break;
            sb.Append((char)s.Read());
        }
        return sb.ToString();
    }

    public static PsObj? Number(string w)
    {
        if (w.Length == 0) return null;
        var c0 = w[0];
        if (!(char.IsAsciiDigit(c0) || c0 is '+' or '-' or '.')) return null;
        var hash = w.IndexOf('#');
        if (hash > 0)
        {
            if (!int.TryParse(w.AsSpan(0, hash), out var radix) || radix < 2 || radix > 36) return null;
            long v = 0;
            foreach (var ch in w.AsSpan(hash + 1))
            {
                var d = char.IsAsciiDigit(ch) ? ch - '0' : char.IsAsciiLetter(ch) ? char.ToLowerInvariant(ch) - 'a' + 10 : 99;
                if (d >= radix) return null;
                v = v * radix + d;
            }
            return PsInt.Of(unchecked((int)(uint)v));
        }
        var isInt = true;
        for (var i = 0; i < w.Length; i++)
        {
            var ch = w[i];
            if (char.IsAsciiDigit(ch)) continue;
            if ((ch == '+' || ch == '-') && i == 0) continue;
            isInt = false;
            break;
        }
        if (isInt)
        {
            if (w is "+" or "-") return null;
            if (int.TryParse(w, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var iv)) return PsInt.Of(iv);
            if (double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var big)) return new PsReal(big);
            return null;
        }
        // Reals: digits, one point, an optional exponent; nothing else.
        var seenDigit = false;
        for (var i = 0; i < w.Length; i++)
        {
            var ch = w[i];
            if (char.IsAsciiDigit(ch)) { seenDigit = true; continue; }
            if (ch is '.' or '+' or '-' or 'e' or 'E') continue;
            return null;
        }
        if (!seenDigit) return null;
        return double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var rv) ? new PsReal(rv) : null;
    }

    static PsString LitString(PsStream s)
    {
        var b = new List<byte>();
        var depth = 1;
        while (true)
        {
            var c = s.Read();
            if (c < 0) break;
            if (c == '(') depth++;
            else if (c == ')') { if (--depth == 0) break; }
            else if (c == '\\')
            {
                c = s.Read();
                switch (c)
                {
                    case 'n': b.Add(10); continue;
                    case 'r': b.Add(13); continue;
                    case 't': b.Add(9); continue;
                    case 'b': b.Add(8); continue;
                    case 'f': b.Add(12); continue;
                    case '\r': if (s.Peek() == '\n') s.Read(); continue;
                    case '\n': continue;
                    case < 0: continue;
                }
                if (c >= '0' && c <= '7')
                {
                    var v = c - '0';
                    for (var k = 0; k < 2 && s.Peek() >= '0' && s.Peek() <= '7'; k++) v = v * 8 + (s.Read() - '0');
                    b.Add((byte)v);
                    continue;
                }
            }
            else if (c == '\r')
            {
                if (s.Peek() == '\n') s.Read();
                c = '\n';
            }
            b.Add((byte)c);
        }
        return new PsString(b.ToArray());
    }

    static PsString HexString(PsStream s)
    {
        var b = new List<byte>();
        int hi = -1;
        while (true)
        {
            var c = s.Read();
            if (c < 0 || c == '>') break;
            var v = AsciiHexStream.Hex(c);
            if (v < 0) continue;
            if (hi < 0) hi = v; else { b.Add((byte)(hi << 4 | v)); hi = -1; }
        }
        if (hi >= 0) b.Add((byte)(hi << 4));
        return new PsString(b.ToArray());
    }

    static PsString A85String(PsStream s)
    {
        var f = new Ascii85Stream(s);
        var b = new List<byte>();
        while (true)
        {
            var c = f.Read();
            if (c < 0) break;
            b.Add((byte)c);
        }
        return new PsString(b.ToArray());
    }

    static PsArray Proc(PsStream s, Func<string, PsObj?> lookup)
    {
        var items = new List<PsObj>();
        while (true)
        {
            var c = s.Peek();
            if (c < 0) break;
            if (IsWhite(c)) { s.Read(); continue; }
            if (c == '%') { s.Read(); SkipLine(s); continue; }
            if (c == '}') { s.Read(); break; }
            var t = Next(s, lookup);
            if (t is null) break;
            items.Add(t);
        }
        return new PsArray(items.ToArray(), true);
    }
}
