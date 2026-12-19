using System.Text;
using Virarth.Print.Fonts;
using Virarth.Print.Pdf;
using Virarth.Print.PostScript;

namespace Virarth.Print.Text;

/// <summary>Plain text job: Shift-JIS (or UTF-8/16 with BOM), A4, 80x66 like a line printer, FF = new page.</summary>
public sealed class TextRenderer(IPsDevice dev)
{
    const double PageW = 595.28, PageH = 841.89;
    const double Pitch = 6.6;           // one column (half width), so 80 columns take 528 points
    const double Leading = 12;          // 6 lines an inch
    const int LinesPerPage = 66;
    const double Left = (PageW - 80 * Pitch) / 2, Top = (PageH - LinesPerPage * Leading) / 2;
    const double Size = Pitch * 2;      // MS Gothic's half-width characters are half an em

    readonly HostText _text = new(dev);
    readonly TrueTypeFont? _jp = HostFonts.Japanese(), _mono = HostFonts.Mono();

    public void Run(byte[] job)
    {
        dev.PageSize(PageW, PageH);
        var (text, wide) = Decode(job);
        int line = 0, col = 0;
        foreach (var r in text.EnumerateRunes())
        {
            var c = r.Value;
            switch (c)
            {
                case '\r': col = 0; continue;
                case '\n':
                    col = 0;
                    if (++line >= LinesPerPage) { dev.ShowPage(); line = 0; }
                    continue;
                case '\f':
                    dev.ShowPage();
                    line = col = 0;
                    continue;
                case '\t': col = (col / 8 + 1) * 8; continue;
                case '\b': if (col > 0) col--; continue;
                case 0xFEFF: continue;
            }
            if (c < 0x20 || c == 0x7F) continue;
            var w = wide(r);
            var g = HostText.Find(c, _jp, _mono);
            if (g is { } f)
            {
                var x = Left + col * Pitch;
                var y = PageH - Top - line * Leading - Leading * 0.8;
                var adv = f.font.Advance(f.gid) * Size;
                var xs = adv > 0 ? Math.Min(1, w * Pitch / adv) : 1;
                _text.Draw(f.font, f.gid, x, y, Size, PsColor.Black, xs);
            }
            col += w;
        }
        if (dev.PageDirty) dev.ShowPage();
    }

    /// <summary>Columns per character: Shift-JIS byte count, else East Asian width.</summary>
    static (string text, Func<Rune, int> width) Decode(byte[] job)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        if (job.Length >= 3 && job[0] == 0xEF && job[1] == 0xBB && job[2] == 0xBF)
            return (Encoding.UTF8.GetString(job, 3, job.Length - 3), Wide);
        if (job.Length >= 2 && job[0] == 0xFF && job[1] == 0xFE)
            return (Encoding.Unicode.GetString(job, 2, job.Length - 2), Wide);
        if (job.Length >= 2 && job[0] == 0xFE && job[1] == 0xFF)
            return (Encoding.BigEndianUnicode.GetString(job, 2, job.Length - 2), Wide);
        var sjis = Encoding.GetEncoding(932);
        return (sjis.GetString(job), r => Math.Max(1, sjis.GetByteCount(r.ToString())));
    }

    static int Wide(Rune r)
    {
        var c = r.Value;
        if (c >= 0xFF61 && c <= 0xFF9F) return 1;   // half-width katakana
        return c >= 0x1100 && (c <= 0x115F || c >= 0x2E80 && c <= 0xA4CF || c >= 0xAC00 && c <= 0xD7A3 ||
            c >= 0xF900 && c <= 0xFAFF || c >= 0xFE30 && c <= 0xFE4F || c >= 0xFF00 && c <= 0xFF60 ||
            c >= 0xFFE0 && c <= 0xFFE6 || c >= 0x20000) ? 2 : 1;
    }
}
