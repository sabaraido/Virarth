using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Virarth.Gui;

/// <summary>Reads the binary PPM (P6) files QEMU's screendump writes.</summary>
static class Ppm
{
    public static BitmapSource? Load(string path)
    {
        try
        {
            var data = File.ReadAllBytes(path);
            var pos = 0;
            string Token()
            {
                while (pos < data.Length)
                {
                    if (data[pos] == '#') while (pos < data.Length && data[pos] != '\n') pos++;
                    else if (char.IsWhiteSpace((char)data[pos])) pos++;
                    else break;
                }
                var start = pos;
                while (pos < data.Length && !char.IsWhiteSpace((char)data[pos])) pos++;
                return System.Text.Encoding.ASCII.GetString(data, start, pos - start);
            }
            if (Token() != "P6" || !int.TryParse(Token(), out var w) || !int.TryParse(Token(), out var h) || Token() != "255") return null;
            pos++;
            if (w <= 0 || h <= 0 || data.Length - pos < w * h * 3) return null;
            var image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Rgb24, null, data[pos..(pos + w * h * 3)], w * 3);
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
