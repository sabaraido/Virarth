using System.Text;

namespace Virarth.Print.Fonts;

/// <summary>PostScript printer Japanese fonts used by name with a CMap; stand-ins MS Mincho / MS Gothic (IPA on Linux).</summary>
public static class JapaneseFonts
{
    public enum Coding { ShiftJis, Jis, Euc, Utf16, Utf8 }

    public sealed record Info(string Face, Coding Coding, bool Vertical, bool Mincho);

    // Longest first: "-90ms-RKSJ-H" before "-RKSJ-H" before "-H".
    static readonly (string suffix, Coding coding)[] CMaps =
    [
        ("-UniJIS-UCS2-HW-H", Coding.Utf16), ("-UniJIS-UCS2-HW-V", Coding.Utf16),
        ("-UniJIS-UTF16-H", Coding.Utf16), ("-UniJIS-UTF16-V", Coding.Utf16),
        ("-UniJIS-UCS2-H", Coding.Utf16), ("-UniJIS-UCS2-V", Coding.Utf16),
        ("-UniJIS-UTF8-H", Coding.Utf8), ("-UniJIS-UTF8-V", Coding.Utf8),
        ("-90msp-RKSJ-H", Coding.ShiftJis), ("-90msp-RKSJ-V", Coding.ShiftJis),
        ("-90ms-RKSJ-H", Coding.ShiftJis), ("-90ms-RKSJ-V", Coding.ShiftJis),
        ("-83pv-RKSJ-H", Coding.ShiftJis), ("-90pv-RKSJ-H", Coding.ShiftJis),
        ("-Add-RKSJ-H", Coding.ShiftJis), ("-Add-RKSJ-V", Coding.ShiftJis),
        ("-Ext-RKSJ-H", Coding.ShiftJis), ("-Ext-RKSJ-V", Coding.ShiftJis),
        ("-RKSJ-H", Coding.ShiftJis), ("-RKSJ-V", Coding.ShiftJis),
        ("-EUC-H", Coding.Euc), ("-EUC-V", Coding.Euc),
        ("-78-H", Coding.Jis), ("-78-V", Coding.Jis), ("-Add-H", Coding.Jis), ("-Add-V", Coding.Jis),
        ("-Ext-H", Coding.Jis), ("-Ext-V", Coding.Jis), ("-NWP-H", Coding.Jis), ("-NWP-V", Coding.Jis),
        ("-H", Coding.Jis), ("-V", Coding.Jis),
    ];

    static readonly string[] Faces =
    [
        "ryumin", "gothicbbb", "heisei", "midashi", "jun101", "jun34", "jun501", "futogo", "futomin", "shingo", "shinsei",
        "kozmin", "kozgo", "kozuka", "hiragino", "hirakaku", "hiramin", "hiramaru", "ms-mincho", "ms-gothic", "ms-pmincho",
        "ms-pgothic", "msmincho", "msgothic", "mspmincho", "mspgothic", "ipamincho", "ipagothic", "ipaexmincho", "ipaexgothic",
        "yumincho", "yugothic", "maru", "mincho", "gothic", "kaisho", "gyosho", "kyokasho",
    ];

    public static Info? Of(string name)
    {
        var n = name.ToLowerInvariant();
        string face = name;
        var coding = Coding.ShiftJis;
        var vertical = false;
        var hasCMap = false;
        foreach (var (suffix, c) in CMaps)
            if (n.EndsWith(suffix.ToLowerInvariant()))
            {
                face = name[..^suffix.Length];
                coding = c;
                vertical = suffix.EndsWith("-V");
                hasCMap = true;
                break;
            }
        var f = face.ToLowerInvariant();
        var japanese = Faces.Any(f.StartsWith) || face.Any(ch => ch > 0x7F);
        if (!japanese) return null;
        var mincho = f.Contains("min") || f.Contains("ryumin") || f.Contains("kaisho") || f.Contains("gyosho") || f.Contains("kyokasho");
        return new Info(face, hasCMap ? coding : Coding.ShiftJis, vertical, mincho);
    }

    public static (Coding coding, bool vertical)? CMap(string name)
    {
        foreach (var (suffix, c) in CMaps)
            if (string.Equals(suffix[1..], name, StringComparison.OrdinalIgnoreCase)) return (c, suffix.EndsWith("-V"));
        return null;
    }

    public static bool IsFace(string name) => Of(name + "-H") is not null;

    public static TrueTypeFont? Mincho() => HostFonts.JapaneseMincho();
    public static TrueTypeFont? Gothic() => HostFonts.Japanese();

    static readonly Encoding Sjis = CodePages(932);

    static Encoding CodePages(int cp)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(cp);
    }

    public static IEnumerable<(int unicode, int code, int bytes)> Decode(Coding coding, byte[] s)
    {
        var i = 0;
        while (i < s.Length)
        {
            int b = s[i];
            switch (coding)
            {
                case Coding.ShiftJis:
                    if (b < 0x80 || b is >= 0xA0 and <= 0xDF || i + 1 >= s.Length)
                    {
                        yield return (Uni(Sjis, [(byte)b]), b, 1);
                        i++;
                    }
                    else
                    {
                        yield return (Uni(Sjis, [(byte)b, s[i + 1]]), b << 8 | s[i + 1], 2);
                        i += 2;
                    }
                    break;
                case Coding.Jis:
                {
                    if (i + 1 >= s.Length) { yield return (-1, b, 1); i++; break; }
                    int hi = b & 0x7F, lo = s[i + 1] & 0x7F;
                    yield return (Uni(Sjis, JisToSjis(hi, lo)), hi << 8 | lo, 2);
                    i += 2;
                    break;
                }
                case Coding.Euc:
                    if (b < 0x80 || i + 1 >= s.Length) { yield return (b, b, 1); i++; }
                    else if (b == 0x8E) { yield return (0xFF61 + s[i + 1] - 0xA1, b << 8 | s[i + 1], 2); i += 2; }
                    else if (b == 0x8F && i + 2 < s.Length) { yield return (-1, b, 3); i += 3; }
                    else { yield return (Uni(Sjis, JisToSjis(b & 0x7F, s[i + 1] & 0x7F)), b << 8 | s[i + 1], 2); i += 2; }
                    break;
                case Coding.Utf16:
                {
                    if (i + 1 >= s.Length) { i++; break; }
                    var u = b << 8 | s[i + 1];
                    if (u is >= 0xD800 and < 0xDC00 && i + 3 < s.Length)
                    {
                        var lo = s[i + 2] << 8 | s[i + 3];
                        yield return (0x10000 + (u - 0xD800 << 10) + (lo - 0xDC00), u, 4);
                        i += 4;
                    }
                    else { yield return (u, u, 2); i += 2; }
                    break;
                }
                default:
                {
                    var len = b < 0x80 ? 1 : b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
                    len = Math.Min(len, s.Length - i);
                    var str = Encoding.UTF8.GetString(s, i, len);
                    yield return (str.Length > 0 ? char.ConvertToUtf32(str, 0) : -1, b, len);
                    i += len;
                    break;
                }
            }
        }
    }

    static int Uni(Encoding e, byte[] b)
    {
        var s = e.GetString(b);
        if (s.Length == 0 || s[0] == '�' || s[0] == '?' && b.Length > 1) return -1;
        return char.IsSurrogatePair(s, 0) ? char.ConvertToUtf32(s, 0) : s[0];
    }

    /// <summary>In vertical writing: characters that turn a quarter (long vowel mark, dashes, brackets, ...).</summary>
    public static bool TurnsVertical(int u) => u is 0x30FC or 0x2015 or 0x2010 or 0x2014 or 0xFF0D or 0x301C or 0xFF5E or 0x2026 or 0x2025
        or 0xFF08 or 0xFF09 or 0x300C or 0x300D or 0x300E or 0x300F or 0x3010 or 0x3011 or 0x3014 or 0x3015 or 0xFF3B or 0xFF3D
        or 0xFF5B or 0xFF5D or 0x3008 or 0x3009 or 0x300A or 0x300B or 0xFF1C or 0xFF1E or 0xFF1D or 0xFF1A or 0xFF1B or 0x2192 or 0x2190;

    /// <summary>Vertical writing offsets (em): comma/period to the top right, small kana up and right.</summary>
    public static (double dx, double dy)? MovesVertical(int u) => u switch
    {
        0x3001 or 0x3002 or 0xFF0C or 0xFF0E => (0.6, 0.6),
        0x3041 or 0x3043 or 0x3045 or 0x3047 or 0x3049 or 0x3063 or 0x3083 or 0x3085 or 0x3087 or 0x308E
            or 0x30A1 or 0x30A3 or 0x30A5 or 0x30A7 or 0x30A9 or 0x30C3 or 0x30E3 or 0x30E5 or 0x30E7 or 0x30EE or 0x30F5 or 0x30F6
            => (0.12, 0.12),
        _ => null,
    };

    /// <summary>A JIS X 0208 row/cell pair (0x21-0x7E each) as Shift-JIS bytes.</summary>
    public static byte[] JisToSjis(int hi, int lo)
    {
        if (hi is < 0x21 or > 0x7E || lo is < 0x21 or > 0x7E) return [(byte)'?'];
        var s1 = (hi + 1) / 2 + (hi <= 0x5E ? 0x70 : 0xB0);
        var s2 = lo + (hi % 2 == 1 ? (lo >= 0x60 ? 0x20 : 0x1F) : 0x7E);
        return [(byte)s1, (byte)s2];
    }
}
