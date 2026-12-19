using System.Text;
using Virarth.Print.Pdf;
using Virarth.Print.PostScript;

namespace Virarth.Print;

/// <summary>Turns a print job (.ps, .prn, .txt) into a PDF, PNG pictures of its pages, or both.</summary>
public static class PrintToPdf
{
    public enum Kind { PostScript, EscP, Text }

    [Flags]
    public enum Output { None = 0, Pdf = 1, Png = 2 }

    public const int PngDpi = 300;

    /// <summary>Job type from its bytes.</summary>
    public static Kind Detect(byte[] job)
    {
        var head = Encoding.Latin1.GetString(job, 0, Math.Min(job.Length, 4096));
        if (head.Contains("%!")) return Kind.PostScript;
        if (job.AsSpan(0, Math.Min(job.Length, 65536)).IndexOfAny((byte)0x1B, (byte)0x1C) >= 0) return Kind.EscP;
        return Kind.Text;
    }

    public sealed record Result(byte[]? Pdf, int Pages, IReadOnlyList<string> Notes, IReadOnlyList<byte[]> Pngs);

    public static Result Convert(byte[] job, string title, Kind? kind = null, Output output = Output.Pdf)
    {
        // Big stack: PostScript procedures nest as C# calls.
        Result? result = null;
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { result = Run(job, title, kind, output); }
            catch (Exception e) { error = e; }
        }, 256 * 1024 * 1024) { IsBackground = true, Name = "print to pdf" };
        t.Start();
        t.Join();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return result!;
    }

    static Result Run(byte[] job, string title, Kind? kind, Output output)
    {
        var k = kind ?? Detect(job);
        var pdfDev = (output & Output.Pdf) != 0 ? new PdfDevice() : null;
        var pngDev = (output & Output.Png) != 0 ? new Raster.RasterDevice(PngDpi) : null;
        IPsDevice dev = pdfDev is not null && pngDev is not null ? new BothDevice(pdfDev, pngDev)
            : (IPsDevice?)pdfDev ?? pngDev ?? throw new ArgumentException("nothing to make", nameof(output));
        var notes = new List<string>();
        switch (k)
        {
            case Kind.PostScript:
            {
                var ps = new PsInterp(dev);
                ps.Run(job);
                notes.AddRange(ps.Log);
                break;
            }
            case Kind.EscP:
                new EscP.EscPRenderer(dev).Run(job);
                break;
            default:
                new Text.TextRenderer(dev).Run(job);
                break;
        }
        var pdf = pdfDev?.Finish(title);
        pngDev?.Finish();
        return new Result(pdf, pdfDev?.PageCount ?? pngDev!.Pages.Count, notes, pngDev?.Pages ?? []);
    }

    /// <summary>Writes name.pdf and name[-n].png next to the file; returns their paths.</summary>
    public static (string? pdf, IReadOnlyList<string> pngs, Result result) ConvertFile(string path, Output output = Output.Pdf)
    {
        var job = File.ReadAllBytes(path);
        var kind = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ps" => Kind.PostScript,
            ".prn" => Kind.EscP,
            ".txt" => Kind.Text,
            _ => (Kind?)null,
        };
        var r = Convert(job, Path.GetFileNameWithoutExtension(path), kind, output);
        string? pdfPath = null;
        if (r.Pdf is not null)
        {
            pdfPath = Path.ChangeExtension(path, ".pdf");
            File.WriteAllBytes(pdfPath, r.Pdf);
        }
        var pngs = new List<string>();
        for (var i = 0; i < r.Pngs.Count; i++)
        {
            var p = r.Pngs.Count == 1 ? Path.ChangeExtension(path, ".png")
                : Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path) + "-" + (i + 1) + ".png");
            File.WriteAllBytes(p, r.Pngs[i]);
            pngs.Add(p);
        }
        return (pdfPath, pngs, r);
    }
}
