using Virarth.Print.PostScript;

namespace Virarth.Print;

/// <summary>Draws on two devices at once, so the job is read only once.</summary>
sealed class BothDevice(IPsDevice a, IPsDevice b) : IPsDevice
{
    readonly Dictionary<int, int> _ids = new();

    public void PageSize(double w, double h) { a.PageSize(w, h); b.PageSize(w, h); }
    public void Fill(PathData path, bool evenOdd, PsColor? color, ClipNode? clip) { a.Fill(path, evenOdd, color, clip); b.Fill(path, evenOdd, color, clip); }
    public void Stroke(PathData userPath, Matrix ctm, StrokeStyle style, PsColor? color, ClipNode? clip)
    { a.Stroke(userPath, ctm, style, color, clip); b.Stroke(userPath, ctm, style, color, clip); }
    public void Image(ImageData img, Matrix unitToDevice, PsColor? maskColor, ClipNode? clip)
    { a.Image(img, unitToDevice, maskColor, clip); b.Image(img, unitToDevice, maskColor, clip); }

    public int BeginCapture()
    {
        var id = a.BeginCapture();
        _ids[id] = b.BeginCapture();
        return id;
    }

    public void EndCapture(double x0, double y0, double x1, double y1) { a.EndCapture(x0, y0, x1, y1); b.EndCapture(x0, y0, x1, y1); }
    public bool Capturing => a.Capturing;

    public void DrawCapture(int id, Matrix glyphToDevice, PsColor? color, ClipNode? clip)
    {
        a.DrawCapture(id, glyphToDevice, color, clip);
        if (_ids.TryGetValue(id, out var id2)) b.DrawCapture(id2, glyphToDevice, color, clip);
    }

    public void ShowPage() { a.ShowPage(); b.ShowPage(); }
    public bool PageDirty => a.PageDirty || b.PageDirty;
}
