namespace Virarth.Print.Fonts;

/// <summary>Host stand-ins for printer-resident fonts (Arial/Times New Roman/Courier New, Liberation on Linux)
/// and the Japanese font for text and ESC/P jobs.</summary>
public static class HostFonts
{
    static readonly Dictionary<string, TrueTypeFont?> Loaded = new();

    static IEnumerable<string> Dirs()
    {
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (win.Length > 0) yield return win;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length > 0) yield return Path.Combine(local, "Microsoft", "Windows", "Fonts");
        yield return "/System/Library/Fonts/Supplemental";
        yield return "/System/Library/Fonts";
        yield return "/Library/Fonts";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0) yield return Path.Combine(home, "Library", "Fonts");
        yield return "/usr/share/fonts/truetype/liberation";
        yield return "/usr/share/fonts/truetype/liberation2";
        yield return "/usr/share/fonts/liberation";
        yield return "/usr/share/fonts/truetype/fonts-japanese-gothic";
        yield return "/usr/share/fonts/opentype/ipafont-gothic";
        yield return "/usr/share/fonts/opentype/ipafont-mincho";
        yield return "/usr/share/fonts/truetype/fonts-japanese-mincho";
        yield return "/usr/share/fonts/truetype";
    }

    static TrueTypeFont? Load(params string[] files)
    {
        foreach (var f in files)
        {
            lock (Loaded)
            {
                if (Loaded.TryGetValue(f, out var t)) { if (t is not null) return t; continue; }
                TrueTypeFont? font = null;
                foreach (var d in Dirs())
                {
                    var p = Path.Combine(d, f);
                    if (!File.Exists(p)) continue;
                    try
                    {
                        var tt = new TrueTypeFont(new ArrayBytes(File.ReadAllBytes(p)));
                        if (tt.Has("glyf")) { font = tt; break; }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or IndexOutOfRangeException) { }
                }
                Loaded[f] = font;
                if (font is not null) return font;
            }
        }
        return null;
    }

    public static TrueTypeFont? ForPsName(string name)
    {
        if (JapaneseFonts.Of(name) is { } jp) return jp.Mincho ? JapaneseMincho() : Japanese();
        var n = name.ToLowerInvariant();
        var bold = n.Contains("bold") || n.Contains("black") || n.Contains("heavy") || n.Contains("demi");
        var italic = n.Contains("italic") || n.Contains("oblique");
        var style = (bold ? 2 : 0) + (italic ? 1 : 0);
        if (n.StartsWith("symbol")) return Load("symbol.ttf", "Symbol.ttf", "Symbol.ttc") ?? Sans(style);
        if (n.StartsWith("courier") || n.Contains("mono") || n.StartsWith("letter")) return Mono(style);
        if (n.StartsWith("times") || n.Contains("roman") || n.Contains("century") || n.Contains("schlbk") || n.StartsWith("bookman")
            || n.StartsWith("palatino") || n.Contains("garamond") || n.Contains("serif") && !n.Contains("sans") 
            || n.Contains("zapfchancery"))
            return Serif(style);
        return Sans(style);
    }

    static TrueTypeFont? Sans(int s) => s switch
    {
        3 => Load("arialbi.ttf", "Arial Bold Italic.ttf", "LiberationSans-BoldItalic.ttf"),
        2 => Load("arialbd.ttf", "Arial Bold.ttf", "LiberationSans-Bold.ttf"),
        1 => Load("ariali.ttf", "Arial Italic.ttf", "LiberationSans-Italic.ttf"),
        _ => null,
    } ?? Load("arial.ttf", "Arial.ttf", "LiberationSans-Regular.ttf", "DejaVuSans.ttf");

    static TrueTypeFont? Serif(int s) => s switch
    {
        3 => Load("timesbi.ttf", "Times New Roman Bold Italic.ttf", "LiberationSerif-BoldItalic.ttf"),
        2 => Load("timesbd.ttf", "Times New Roman Bold.ttf", "LiberationSerif-Bold.ttf"),
        1 => Load("timesi.ttf", "Times New Roman Italic.ttf", "LiberationSerif-Italic.ttf"),
        _ => null,
    } ?? Load("times.ttf", "Times New Roman.ttf", "LiberationSerif-Regular.ttf") ?? Sans(s);

    public static TrueTypeFont? Mono(int s = 0) => s switch
    {
        3 => Load("courbi.ttf", "Courier New Bold Italic.ttf", "LiberationMono-BoldItalic.ttf"),
        2 => Load("courbd.ttf", "Courier New Bold.ttf", "LiberationMono-Bold.ttf"),
        1 => Load("couri.ttf", "Courier New Italic.ttf", "LiberationMono-Italic.ttf"),
        _ => null,
    } ?? Load("cour.ttf", "Courier New.ttf", "LiberationMono-Regular.ttf", "DejaVuSansMono.ttf") ?? Sans(s);

    public static TrueTypeFont? Japanese() =>
        Load("msgothic.ttc", "ipag.ttf", "ipagp.ttf", "IPAGothic.ttf", "fonts-japanese-gothic.ttf", "YuGothR.ttc", "meiryo.ttc")
        ?? Mono();

    public static TrueTypeFont? JapaneseMincho() =>
        Load("msmincho.ttc", "ipam.ttf", "ipamp.ttf", "IPAMincho.ttf", "ipaexm.ttf", "fonts-japanese-mincho.ttf", "yumin.ttf")
        ?? Japanese();
}
