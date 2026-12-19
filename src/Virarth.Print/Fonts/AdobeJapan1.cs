using System.IO.Compression;

namespace Virarth.Print.Fonts;

/// <summary>Adobe-Japan1 CID to Unicode, from Adobe's Adobe-Japan1-UCS2 CMap (BSD-3-Clause,
/// Data/Adobe-Japan1-Unicode.LICENSE.txt), built by Data/make-aj1-unicode.py.</summary>
public static class AdobeJapan1
{
    static readonly Lazy<int[]> Table = new(Load);

    static int[] Load()
    {
        using var s = typeof(AdobeJapan1).Assembly.GetManifestResourceStream("Virarth.Print.Data.Adobe-Japan1-Unicode.bin");
        if (s is null) return [];
        using var z = new ZLibStream(s, CompressionMode.Decompress);
        using var m = new MemoryStream();
        z.CopyTo(m);
        var b = m.ToArray();
        var t = new int[b.Length / 4];
        Buffer.BlockCopy(b, 0, t, 0, t.Length * 4);
        return t;
    }

    static readonly Lazy<Dictionary<int, int>> Inverse = new(() =>
    {
        // The lowest CID of each character is the horizontal form.
        var t = Table.Value;
        var d = new Dictionary<int, int>(t.Length);
        for (var c = 1; c < t.Length; c++)
            if (t[c] != 0) d.TryAdd(t[c], c);
        return d;
    });

    public static int Cid(int unicode) => unicode > 0 && Inverse.Value.TryGetValue(unicode, out var c) ? c : 0;

    public static bool Known(PostScript.PsDict cidFont)
    {
        if (cidFont.Get("CIDSystemInfo") is not PostScript.PsDict si) return true;
        var ordering = si.Get("Ordering")?.ToString() ?? "";
        return ordering.Length == 0 || ordering.Contains("Japan1");
    }

    public static int Unicode(int cid)
    {
        var t = Table.Value;
        return cid > 0 && cid < t.Length && t[cid] != 0 ? t[cid] : -1;
    }
}
