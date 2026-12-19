using Virarth.Print.Pdf;
using Virarth.Print.PostScript;

namespace Virarth.Print.Fonts;

/// <summary>Draws characters with host TrueType fonts, cached per glyph.</summary>
public sealed class HostText(IPsDevice dev)
{
    readonly Dictionary<(TrueTypeFont, int), int> _forms = new();

    public static (TrueTypeFont font, int gid)? Find(int unicode, params TrueTypeFont?[] fonts)
    {
        foreach (var f in fonts)
        {
            if (f is null) continue;
            var g = f.GlyphOf(unicode);
            if (g > 0) return (f, g);
        }
        return null;
    }

    /// <summary>Baseline-left at (x, y) in points; xScale stretches, slant leans (synthetic italic).</summary>
    public void Draw(TrueTypeFont font, int gid, double x, double y, double size, PsColor color,
        double xScale = 1, double yScale = 1, double slant = 0, bool bold = false)
    {
        if (!_forms.TryGetValue((font, gid), out var id))
        {
            var (path, _) = font.Glyph(gid);
            if (path.Empty) { _forms[(font, gid)] = 0; return; }
            var p = path.Transform(Matrix.Scale(1000, 1000));
            id = dev.BeginCapture();
            dev.Fill(p, false, null, null);
            var b = p.Bounds() ?? (0, 0, 0, 0);
            dev.EndCapture(b.x0, b.y0, b.x1, b.y1);
            _forms[(font, gid)] = id;
        }
        if (id == 0) return;
        var s = size / 1000;
        var m = new Matrix(s * xScale, 0, s * yScale * slant, s * yScale, x, y);
        dev.DrawCapture(id, m, color, null);
        // Bold as printers do it: the glyph again a little to the right.
        if (bold) dev.DrawCapture(id, m with { E = x + size * 0.04 * xScale }, color, null);
    }

    public static double Advance(TrueTypeFont font, int gid) => font.Advance(gid);
}
