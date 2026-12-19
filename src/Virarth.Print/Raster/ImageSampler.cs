using Virarth.Print.PostScript;

namespace Virarth.Print.Raster;

/// <summary>A job's image decoded once to RGB (Gray/RGB/CMYK/Indexed, Decode, ImageType 4 masks, JPEG).</summary>
sealed class ImageSampler
{
    public int Width, Height;
    byte[] _rgb = [];
    bool[]? _hidden;

    public (byte, byte, byte)? Pixel(int col, int row)
    {
        if (col < 0 || row < 0 || col >= Width || row >= Height) return null;
        var i = row * Width + col;
        if (_hidden is not null && _hidden[i]) return null;
        return (_rgb[i * 3], _rgb[i * 3 + 1], _rgb[i * 3 + 2]);
    }

    static byte B(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 0, 255);

    static (byte, byte, byte) FromCmyk(double c, double m, double y, double k) =>
        (B(1 - Math.Min(1, c + k)), B(1 - Math.Min(1, m + k)), B(1 - Math.Min(1, y + k)));

    public static ImageSampler? For(ImageData img)
    {
        if (img.Jpeg is not null)
        {
            if (Jpeg.Decode(img.Jpeg) is not { } j) return Placeholder(img);
            var s = new ImageSampler { Width = j.Width, Height = j.Height, _rgb = new byte[j.Width * j.Height * 3] };
            for (var i = 0; i < j.Width * j.Height; i++)
            {
                var o = i * j.Comps;
                var c = j.Comps switch
                {
                    3 => (j.Data[o], j.Data[o + 1], j.Data[o + 2]),
                    // Adobe's CMYK JPEGs are stored inverted (PDF's /Decode [1 0 ...]).
                    4 => FromCmyk(1 - j.Data[o] / 255.0, 1 - j.Data[o + 1] / 255.0, 1 - j.Data[o + 2] / 255.0, 1 - j.Data[o + 3] / 255.0),
                    _ => (j.Data[o], j.Data[o], j.Data[o]),
                };
                (s._rgb[i * 3], s._rgb[i * 3 + 1], s._rgb[i * 3 + 2]) = c;
            }
            return s;
        }
        if (img.Width <= 0 || img.Height <= 0 || (long)img.Width * img.Height > 200L << 20) return null;
        var comps = img.Comps;
        var bpc = img.Bpc;
        var max = (1 << bpc) - 1;
        var rowBytes = (img.Width * comps * bpc + 7) / 8;
        var data = img.Samples;
        var res = new ImageSampler { Width = img.Width, Height = img.Height, _rgb = new byte[img.Width * img.Height * 3] };
        if (img.MaskColor is { Length: > 0 }) res._hidden = new bool[img.Width * img.Height];
        var dec = img.Decode;
        var hival = img.Hival;
        var baseComps = img.IndexedBase switch { ImageSpace.Gray => 1, ImageSpace.Cmyk => 4, _ => 3 };
        Span<int> raw = stackalloc int[4];
        Span<double> v = stackalloc double[4];
        for (var row = 0; row < img.Height; row++)
        {
            var bitPos = (long)row * rowBytes * 8;
            for (var col = 0; col < img.Width; col++)
            {
                for (var c = 0; c < comps; c++)
                {
                    int s;
                    if (bpc == 8) { var i = (int)(bitPos >> 3); s = i < data.Length ? data[i] : 0; }
                    else if (bpc == 16) { var i = (int)(bitPos >> 3); s = i + 1 < data.Length ? data[i] << 8 | data[i + 1] : 0; }
                    else
                    {
                        s = 0;
                        for (var b = 0; b < bpc; b++)
                        {
                            var p = bitPos + b;
                            var i = (int)(p >> 3);
                            s = (s << 1) | (i < data.Length ? (data[i] >> (7 - (int)(p & 7))) & 1 : 0);
                        }
                    }
                    bitPos += bpc;
                    raw[c] = s;
                    double d0, d1;
                    if (dec is { } d && d.Length >= 2 * (c + 1)) { d0 = d[2 * c]; d1 = d[2 * c + 1]; }
                    else if (img.Space == ImageSpace.Indexed) { d0 = 0; d1 = max; }
                    else { d0 = 0; d1 = 1; }
                    v[c] = d0 + s * (d1 - d0) / max;
                }
                var o = row * img.Width + col;
                if (res._hidden is not null)
                {
                    var hide = true;
                    for (var c = 0; c < comps && hide; c++)
                        hide = 2 * c + 1 < img.MaskColor!.Length && raw[c] >= img.MaskColor[2 * c] && raw[c] <= img.MaskColor[2 * c + 1];
                    res._hidden[o] = hide;
                }
                (byte, byte, byte) px;
                switch (img.Space)
                {
                    case ImageSpace.Rgb: px = (B(v[0]), B(v[1]), B(v[2])); break;
                    case ImageSpace.Cmyk: px = FromCmyk(v[0], v[1], v[2], v[3]); break;
                    case ImageSpace.Indexed:
                    {
                        var idx = Math.Clamp((int)Math.Round(v[0]), 0, hival);
                        double L(int k) => idx * baseComps + k < img.Lookup.Length ? img.Lookup[idx * baseComps + k] / 255.0 : 0;
                        px = baseComps switch
                        {
                            1 => (B(L(0)), B(L(0)), B(L(0))),
                            4 => FromCmyk(L(0), L(1), L(2), L(3)),
                            _ => (B(L(0)), B(L(1)), B(L(2))),
                        };
                        break;
                    }
                    default: px = (B(v[0]), B(v[0]), B(v[0])); break;
                }
                (res._rgb[o * 3], res._rgb[o * 3 + 1], res._rgb[o * 3 + 2]) = px;
            }
        }
        return res;
    }

    /// <summary>A JPEG this decoder cannot read (progressive): a light gray box where it goes.</summary>
    static ImageSampler Placeholder(ImageData img)
    {
        _ = img;
        return new ImageSampler { Width = 1, Height = 1, _rgb = [208, 208, 208] };
    }
}
