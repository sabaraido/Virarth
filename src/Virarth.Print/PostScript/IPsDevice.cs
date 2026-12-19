namespace Virarth.Print.PostScript;

public sealed class StrokeStyle
{
    public double Width, Miter;
    public int Cap, Join;
    public double[] Dash = [];
    public double DashOffset;
}

public enum ImageSpace { Gray, Rgb, Cmyk, Indexed }

/// <summary>Image samples as the job gave them (rows top to bottom, each row padded to a byte).</summary>
public sealed class ImageData
{
    public int Width, Height, Bpc = 8;
    public ImageSpace Space = ImageSpace.Gray;
    public ImageSpace IndexedBase = ImageSpace.Rgb;
    public int Hival;
    public byte[] Lookup = [];
    public double[]? Decode;
    public bool IsMask;
    public bool MaskPaintsOnes;
    /// <summary>ImageType 4: sample ranges (min max per component) not painted.</summary>
    public int[]? MaskColor;
    public byte[] Samples = [];
    /// <summary>When the samples are a JPEG (DCTDecode), passed through.</summary>
    public byte[]? Jpeg;
    public int Comps => Space switch { ImageSpace.Rgb => 3, ImageSpace.Cmyk => 4, _ => 1 };
}

/// <summary>Where the interpreter draws. Coordinates are device space: points, origin at the bottom left, as in PDF.</summary>
public interface IPsDevice
{
    void PageSize(double w, double h);
    /// <summary><paramref name="color"/> null: inside an uncolored glyph, the color comes from where it is drawn.</summary>
    void Fill(PathData path, bool evenOdd, PsColor? color, ClipNode? clip);
    /// <summary>The path is in user space; <paramref name="ctm"/> takes it to the device (line widths are in user space).</summary>
    void Stroke(PathData userPath, Matrix ctm, StrokeStyle style, PsColor? color, ClipNode? clip);
    /// <summary><paramref name="unitToDevice"/> maps the image's unit square (first row at the top) to the device.</summary>
    void Image(ImageData img, Matrix unitToDevice, PsColor? maskColor, ClipNode? clip);

    /// <summary>Glyph cache: what is drawn until <see cref="EndCapture"/> becomes a reusable form, in glyph space.</summary>
    int BeginCapture();
    void EndCapture(double x0, double y0, double x1, double y1);
    bool Capturing { get; }
    void DrawCapture(int id, Matrix glyphToDevice, PsColor? color, ClipNode? clip);

    void ShowPage();
    bool PageDirty { get; }
}
