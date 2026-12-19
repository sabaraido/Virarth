using System.Text;
using Virarth.Print.Fonts;
using Virarth.Print.Pdf;
using Virarth.Print.PostScript;

namespace Virarth.Print.EscP;

/// <summary>ESC/P + J84 kanji with the ESC/P2 parts drivers use; bit images on a 360 dpi CMYK bitmap,
/// characters drawn with host fonts at the printer's pitch.</summary>
public sealed class EscPRenderer
{
    const int Dpi = 360;
    const double Pt = 72.0 / Dpi;                    // points per dot
    const int MaxW = 15 * Dpi;                       // the widest carriage
    const int A4W = (int)(8.27 * Dpi), A4H = (int)(11.69 * Dpi);

    readonly IPsDevice _dev;
    readonly HostText _text;
    // The printer's faces: Mincho (its standard) and Gothic, for kanji and for ANK (ESC k / FS k pick).
    readonly TrueTypeFont? _jp = HostFonts.Japanese(), _mincho = HostFonts.JapaneseMincho(), _mono = HostFonts.Mono();
    bool _ankSans, _kanjiGothic;
    readonly Encoding _sjis;

    // The page: A4 unless the job sets its length; as wide as A4, or as far as anything was printed.
    int _pageLen = A4H;
    byte[] _bits = [];                               // a byte a dot: bit 0 K, 1 C, 2 M, 3 Y
    int _bitsH;
    int _inkTop = int.MaxValue, _inkBottom = -1, _inkRight = -1;
    bool _color, _textOnPage;

    // Head position in dots from the top left of the paper, and the settings.
    int _x, _y, _left, _right = MaxW;
    int _lineSpacing = Dpi / 6;
    int _ink = 1;                                    // ESC r as plane bits
    int _extra;                                      // ESC SP, in dots
    bool _proportional, _condensed, _elite, _fifteen, _bold, _italic, _doubleWidth, _doubleWidthLine, _doubleHeight, _underline;
    bool _kanji, _kanjiDouble, _kanjiUnderline;
    int _kanjiLeft = 0, _kanjiRight = 12;            // FS S, in dots (360 dpi)
    int _unit = Dpi / 360;                           // ESC ( U: dots per unit
    int[] _tabs = Enumerable.Range(1, 32).Select(i => i * 8).ToArray(); // in columns
    byte[] _job = [];
    int _p;

    public EscPRenderer(IPsDevice dev)
    {
        _dev = dev;
        _text = new HostText(dev);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _sjis = Encoding.GetEncoding(932);
    }

    int Pitch => _proportional ? Dpi / 10 : _fifteen ? Dpi / 15 : _condensed ? (_elite ? Dpi * 10 / 200 : Dpi * 10 / 171) : _elite ? Dpi / 12 : Dpi / 10;
    int CharWidth => (Pitch + _extra) * (_doubleWidth || _doubleWidthLine ? 2 : 1);

    public void Run(byte[] job)
    {
        _job = job;
        _p = 0;
        while (_p < job.Length)
        {
            var b = job[_p++];
            switch (b)
            {
                case 0x1B: Esc(); break;
                case 0x1C: Fs(); break;
                case 0x0D: _x = _left; break;
                case 0x0A: LineFeed(_lineSpacing); _x = _left; break;
                case 0x0B: LineFeed(_lineSpacing); _x = _left; break;
                case 0x0C: NewPage(); break;
                case 0x08: _x = Math.Max(_left, _x - CharWidth); break;
                case 0x09:
                {
                    var col = (_x - _left) / Math.Max(1, Pitch);
                    var next = _tabs.FirstOrDefault(t => t > col, -1);
                    if (next > 0) _x = _left + next * Pitch;
                    break;
                }
                case 0x0E: _doubleWidthLine = true; break;
                case 0x14: _doubleWidthLine = false; break;
                case 0x0F: _condensed = true; break;
                case 0x12: _condensed = false; break;
                case 0x18: case 0x7F: case 0x00: case 0x07: case 0x11: case 0x13: break;
                default:
                    if (b < 0x20) break;
                    if (_kanji && b >= 0x21 && b <= 0x7E && _p < job.Length) { Kanji(b, job[_p++]); break; }
                    Ank(b);
                    break;
            }
        }
        if (_inkBottom >= 0 || _textOnPage) EndPage();
    }

    byte Next() => _p < _job.Length ? _job[_p++] : (byte)0;
    int Word() { var lo = Next(); return lo | Next() << 8; }

    void Skip(int n) => _p = Math.Min(_job.Length, _p + n);

    void Esc()
    {
        var c = (char)Next();
        switch (c)
        {
            case '@': Reset(); break;
            case '(': EscParen(); break;
            case '*': { var m = Next(); var n = Word(); BitImage(m, n); break; }
            case 'K': BitImage(0, Word()); break;
            case 'L': BitImage(1, Word()); break;
            case 'Y': BitImage(2, Word()); break;
            case 'Z': BitImage(3, Word()); break;
            case '^': { var m = Next(); var n = Word(); Skip(n * 2); _ = m; break; }
            case '.': Raster(); break;
            case 'J': LineFeed(Next() * Dpi / 180); break;
            case 'j': LineFeed(-Next() * Dpi / 180); break;
            case '0': _lineSpacing = Dpi / 8; break;
            case '1': _lineSpacing = Dpi * 7 / 72; break;
            case '2': _lineSpacing = Dpi / 6; break;
            case '3': _lineSpacing = Next() * Dpi / 180; break;
            case '+': _lineSpacing = Next() * Dpi / 360; break;
            case 'A': _lineSpacing = Next() * Dpi / 60; break;
            case '$': _x = _left + Word() * Dpi / 60; break;
            case '\\': { var n = (short)Word(); _x = Math.Max(0, _x + n * Dpi / 180); break; }
            case 'C':
            {
                var n = Next();
                if (n == 0) _pageLen = Next() * Dpi;
                else _pageLen = n * _lineSpacing;
                break;
            }
            case 'l': _left = Next() * Pitch; _x = Math.Max(_x, _left); break;
            case 'Q': _right = Next() * Pitch; break;
            case 'N': Next(); break;
            case 'E': _bold = true; break;
            case 'F': _bold = false; break;
            case 'G': _bold = true; break;
            case 'H': _bold = false; break;
            case '4': _italic = true; break;
            case '5': _italic = false; break;
            case '-': _underline = (Next() & 1) == 1; break;
            case 'W': _doubleWidth = (Next() & 1) == 1; break;
            case 'w': _doubleHeight = (Next() & 1) == 1; break;
            case 'M': _elite = true; _fifteen = false; break;
            case 'P': _elite = _fifteen = false; break;
            case 'g': _fifteen = true; break;
            case 'p': _proportional = (Next() & 1) == 1; break;
            case ' ': _extra = Next() * Dpi / 180; break;
            case 'c': Word(); break;
            case '!':
            {
                var n = Next();
                _elite = (n & 1) != 0; _proportional = (n & 2) != 0; _condensed = (n & 4) != 0; _bold = (n & 0x18) != 0;
                _doubleWidth = (n & 0x20) != 0; _italic = (n & 0x40) != 0; _underline = (n & 0x80) != 0;
                break;
            }
            case 'r':
            {
                // 0 black, 1 magenta, 2 cyan, 3 violet, 4 yellow, 5 red, 6 green.
                _ink = Next() switch { 1 => 4, 2 => 2, 3 => 6, 4 => 8, 5 => 12, 6 => 10, _ => 1 };
                break;
            }
            case 'D':
            {
                var t = new List<int>();
                for (var i = 0; i < 32; i++) { var v = Next(); if (v == 0) break; t.Add(v); }
                _tabs = [.. t];
                break;
            }
            case 'B': for (var i = 0; i < 16 && Next() != 0; i++) { } break;
            case 'b': Next(); for (var i = 0; i < 16 && Next() != 0; i++) { } break;
            case 'e': case 'f': Next(); Next(); break;
            case '&':
            {
                // Download characters: ESC & 0 n m, then for each code a0 a1 a2 (space left, columns, space right) and
                // a1 columns of 3 bytes (24 dots, the top one in bit 7 of the first).
                Next(); int n = Next(), m = Next();
                for (var i = n; i <= m && _p < _job.Length; i++)
                {
                    int a0 = Next(), a1 = Next(), a2 = Next();
                    var data = new byte[a1 * 3];
                    for (var k = 0; k < data.Length; k++) data[k] = Next();
                    _download[i] = new UserChar(a0, a1, a2, data);
                }
                break;
            }
            case ':': Next(); Next(); Next(); break;
            case 'k': _ankSans = Next() == 1; break;
            case '%': _useDownload = (Next() & 1) == 1; break;
            case 'x': case 't': case 'R': case 'U': case 's': case 'S': case 'a': case 'i':
            case 'I': case 'm': case '/':
                Next(); break;
            case (char)0x19: Next(); break;          // ESC EM
            default: break;
        }
    }

    void Reset()
    {
        _lineSpacing = Dpi / 6;
        _ink = 1;
        _extra = 0;
        _proportional = _condensed = _elite = _fifteen = _bold = _italic = _doubleWidth = _doubleWidthLine = _doubleHeight = _underline = false;
        _kanji = _kanjiDouble = _kanjiUnderline = false;
        _ankSans = _kanjiGothic = false;
        _left = 0; _right = MaxW;
        _x = 0;
        _unit = 1;
        _tabs = Enumerable.Range(1, 32).Select(i => i * 8).ToArray();
    }

    /// <summary>ESC ( X nL nH data: the ESC/P2 commands with a length, and remote mode (ESC ( R ... "REMOTE1").</summary>
    void EscParen()
    {
        var c = (char)Next();
        var n = Word();
        var start = _p;
        int Arg(int i) => start + i < _job.Length ? _job[start + i] : 0;
        switch (c)
        {
            case 'R':
                Skip(n);
                Remote();
                return;
            case 'U':
                // Unit: 3600 / m of an inch (ESC/P2), or m/3600 in the 5 byte form.
                if (n >= 1 && Arg(0) > 0) _unit = Math.Max(1, Dpi * Arg(0) / 3600);
                break;
            case 'C':
                _pageLen = (n >= 4 ? Arg(0) | Arg(1) << 8 | Arg(2) << 16 | Arg(3) << 24 : Arg(0) | Arg(1) << 8) * _unit;
                break;
            case 'c':
            {
                // Page format: top and bottom margins; the page keeps its length.
                break;
            }
            case 'V':
            {
                var v = n >= 4 ? Arg(0) | Arg(1) << 8 | Arg(2) << 16 | Arg(3) << 24 : Arg(0) | Arg(1) << 8;
                _y = v * _unit;
                break;
            }
            case 'v':
            {
                var v = n >= 4 ? Arg(0) | Arg(1) << 8 | Arg(2) << 16 | Arg(3) << 24 : (short)(Arg(0) | Arg(1) << 8);
                LineFeed(v * _unit);
                break;
            }
            case '$':
                _x = (Arg(0) | Arg(1) << 8 | Arg(2) << 16 | Arg(3) << 24) * _unit;
                break;
            case '\\':
                if (n >= 4) _x = Math.Max(0, _x + (short)(Arg(2) | Arg(3) << 8) * Dpi / Math.Max(1, Arg(0) | Arg(1) << 8));
                break;
            case '-':
                _underline = Arg(2) != 0;
                break;
            case 'r':
                if (n >= 2) _ink = Arg(1) switch { 1 => 4, 2 => 2, 4 => 8, _ => 1 };
                break;
        }
        _p = Math.Min(_job.Length, start + n);
    }

    /// <summary>Remote mode: two letters + nL nH per command, until ESC 00 00 00; prints nothing.</summary>
    void Remote()
    {
        while (_p + 4 <= _job.Length)
        {
            if (_job[_p] == 0x1B && _job[_p + 1] == 0 && _job[_p + 2] == 0 && _job[_p + 3] == 0) { _p += 4; return; }
            _p += 2;
            var n = Word();
            Skip(n);
        }
        _p = _job.Length;
    }

    void Fs()
    {
        var c = (char)Next();
        switch (c)
        {
            case '&': _kanji = true; break;
            case '.': _kanji = false; break;
            case '!':
            {
                var n = Next();
                _kanjiDouble = (n & 4) != 0;
                _kanjiUnderline = (n & 0x80) != 0;
                break;
            }
            case 'S': _kanjiLeft = Next() * Dpi / 180; _kanjiRight = Next() * Dpi / 180; break;
            case 'T': Next(); Next(); break;
            case '-': _kanjiUnderline = (Next() & 1) == 1; break;
            case 'W': _kanjiDouble = (Next() & 1) == 1; break;
            case '2':
            {
                // Gaiji: FS 2 c1 c2 and a 24 x 24 dot kanji, 24 columns of 3 bytes, for JIS code c1 c2.
                int c1 = Next(), c2 = Next();
                var data = new byte[72];
                for (var k = 0; k < 72; k++) data[k] = Next();
                _gaiji[(c1 & 0x7F) << 8 | c2 & 0x7F] = data;
                break;
            }
            case 'k': _kanjiGothic = Next() == 1; break;
            case 'r': case 'x': case 'C': case 'U': case 'V': Next(); break;
            default: break;
        }
    }

    void LineFeed(int dots)
    {
        _y += dots;
        if (_y < 0) _y = 0;
        if (_y >= _pageLen) NewPage();
    }

    void NewPage()
    {
        EndPage();
        _x = _left;
        _y = 0;
    }

    void EndPage()
    {
        var w = Math.Max(A4W, _inkRight + 1);
        _dev.PageSize(w * Pt, _pageLen * Pt);
        if (_inkBottom >= _inkTop) FlushBitmap(w);
        _dev.ShowPage();
        Array.Clear(_bits);
        _inkTop = int.MaxValue; _inkBottom = -1; _inkRight = -1;
        _color = _textOnPage = false;
    }


    void Dot(int x, int y, int w, int h)
    {
        if (x < 0 || y < 0 || x >= MaxW) return;
        var y1 = y + h;
        if (y1 > _bitsH)
        {
            var nh = Math.Max(y1, Math.Max(_pageLen, _bitsH * 2));
            var nb = new byte[(long)nh * MaxW];
            _bits.CopyTo(nb, 0);
            _bits = nb; _bitsH = nh;
        }
        var x1 = Math.Min(MaxW, x + w);
        var ink = (byte)_ink;
        for (var yy = y; yy < y1; yy++)
        {
            var row = (long)yy * MaxW;
            for (var xx = x; xx < x1; xx++) _bits[row + xx] |= ink;
        }
        if (y < _inkTop) _inkTop = y;
        if (y1 - 1 > _inkBottom) _inkBottom = y1 - 1;
        if (x1 - 1 > _inkRight) _inkRight = x1 - 1;
        if (_ink != 1) _color = true;
    }

    /// <summary>ESC * m n: n columns of 8 or 24 dots (one or three bytes, the top dot in bit 7 of the first).</summary>
    void BitImage(int m, int n)
    {
        var (hdpi, pins) = m switch
        {
            0 => (60, 8), 1 => (120, 8), 2 => (120, 8), 3 => (240, 8), 4 => (80, 8), 6 => (90, 8),
            32 => (60, 24), 33 => (120, 24), 38 => (90, 24), 39 => (180, 24), 40 => (360, 24), 71 => (360, 48), 72 => (360, 48), 73 => (360, 48),
            _ => (60, 8),
        };
        var bytes = pins / 8;
        // 8 dot modes on a 24 pin printer print every third pin: dots 1/60" apart; 24 dot modes 1/180".
        var vstep = pins == 8 ? Dpi / 60 : pins == 48 ? Dpi / 360 : Dpi / 180;
        var hstep = Dpi / (double)hdpi;
        var dw = Math.Max(1, (int)Math.Ceiling(hstep));
        for (var col = 0; col < n && _p < _job.Length; col++)
        {
            var x = _x + (int)(col * hstep);
            for (var b = 0; b < bytes; b++)
            {
                var v = Next();
                if (v == 0) continue;
                for (var bit = 0; bit < 8; bit++)
                    if ((v & 0x80 >> bit) != 0) Dot(x, _y + (b * 8 + bit) * vstep, dw, vstep);
            }
        }
        _x += (int)Math.Round(n * hstep);
    }

    /// <summary>ESC . c v h m nL nH: ESC/P2 raster graphics, m rows of nL+nH*256 dots, plain or run length coded.</summary>
    void Raster()
    {
        int c = Next(), v = Next(), h = Next(), m = Next(), w = Word();
        var vstep = Math.Max(1, Dpi * v / 3600);
        var hstep = Math.Max(1, Dpi * h / 3600);
        var rowBytes = (w + 7) / 8;
        var data = new byte[rowBytes * m];
        if (c == 1)
        {
            var o = 0;
            while (o < data.Length && _p < _job.Length)
            {
                var k = (sbyte)Next();
                if (k >= 0) { for (var i = 0; i <= k && o < data.Length; i++) data[o++] = Next(); }
                else { var val = Next(); for (var i = 0; i < 1 - k && o < data.Length; i++) data[o++] = val; }
            }
        }
        else for (var i = 0; i < data.Length; i++) data[i] = Next();
        for (var r = 0; r < m; r++)
            for (var i = 0; i < w; i++)
                if ((data[r * rowBytes + i / 8] & 0x80 >> (i & 7)) != 0) Dot(_x + i * hstep, _y + r * vstep, hstep, vstep);
        _x += w * hstep;
    }

    void FlushBitmap(int w)
    {
        int top = _inkTop, h = _inkBottom - _inkTop + 1;
        var img = new ImageData { Width = w, Height = h };
        if (!_color)
        {
            // Black only: a 1 bit mask painted black.
            var rb = (w + 7) / 8;
            var s = new byte[rb * h];
            for (var y = 0; y < h; y++)
            {
                var row = (long)(top + y) * MaxW;
                for (var x = 0; x < w; x++)
                    if (_bits[row + x] != 0) s[y * rb + (x >> 3)] |= (byte)(0x80 >> (x & 7));
            }
            img.IsMask = true;
            img.MaskPaintsOnes = true;
            img.Bpc = 1;
            img.Samples = s;
            _dev.Image(img, Unit(w, top, h), PsColor.Black, null);
            return;
        }
        // Colors: an indexed image of the 16 mixes of C, M, Y, K (inks over each other darken, as on paper).
        var lut = new byte[16 * 3];
        for (var i = 0; i < 16; i++)
        {
            var k = (i & 1) != 0;
            lut[i * 3] = (byte)(k || (i & 2) != 0 ? 0 : 255);
            lut[i * 3 + 1] = (byte)(k || (i & 4) != 0 ? 0 : 255);
            lut[i * 3 + 2] = (byte)(k || (i & 8) != 0 ? 0 : 255);
        }
        var samples = new byte[w * h];
        for (var y = 0; y < h; y++) Array.Copy(_bits, (long)(top + y) * MaxW, samples, (long)y * w, w);
        img.Space = ImageSpace.Indexed;
        img.IndexedBase = ImageSpace.Rgb;
        img.Hival = 15;
        img.Lookup = lut;
        img.Bpc = 8;
        img.Samples = samples;
        _dev.Image(img, Unit(w, top, h), null, null);
    }

    Matrix Unit(int w, int top, int h) => new(w * Pt, 0, 0, h * Pt, 0, (_pageLen - top - h) * Pt);


    static readonly PsColor[] Inks = new PsColor[16];

    static EscPRenderer()
    {
        for (var i = 0; i < 16; i++)
        {
            var k = (i & 1) != 0;
            Inks[i] = new PsColor(3, k || (i & 2) != 0 ? 0 : 1, k || (i & 4) != 0 ? 0 : 1, k || (i & 8) != 0 ? 0 : 1);
        }
    }

    // Characters the job sent (ESC &, used after ESC % 1) and its gaiji (FS 2), drawn dot by dot.
    sealed record UserChar(int Left, int Columns, int Right, byte[] Data)
    {
        // Letter quality characters are 360 dpi across (36 columns at 10 cpi), draft ones 120 dpi (12 columns).
        public int ColumnDots => Left + Columns + Right > 15 ? 1 : 3;
    }
    readonly Dictionary<int, UserChar> _download = new();
    readonly Dictionary<int, byte[]> _gaiji = new();
    bool _useDownload;

    /// <summary>Columns of 24 dots (3 bytes each) at the head's position, <paramref name="colDots"/> dots apart.</summary>
    void DrawColumns(byte[] data, int columns, int x, double colDots, bool tall)
    {
        var dotW = Math.Max(2, (int)Math.Ceiling(colDots));
        var dotH = tall ? 4 : 2;
        for (var c = 0; c < columns; c++)
            for (var b = 0; b < 3; b++)
            {
                var v = data[c * 3 + b];
                if (v == 0) continue;
                for (var bit = 0; bit < 8; bit++)
                    if ((v & 0x80 >> bit) != 0) Dot(x + (int)(c * colDots), _y + (b * 8 + bit) * dotH, dotW, dotH);
            }
    }

    void Ank(byte b)
    {
        if (_useDownload && _download.TryGetValue(b, out var uc))
        {
            var wide = _doubleWidth || _doubleWidthLine ? 2 : 1;
            var cw = _proportional ? (uc.Left + uc.Columns + uc.Right) * uc.ColumnDots * wide + _extra : CharWidth;
            if (_x + cw > _right + 1 && _x > _left) { _x = _left; LineFeed(_lineSpacing); }
            DrawColumns(uc.Data, uc.Columns, _x + uc.Left * uc.ColumnDots * wide, uc.ColumnDots * wide, _doubleHeight);
            if (_underline) Underline(_x, cw);
            _x += cw;
            _textOnPage = true;
            return;
        }
        var s = _sjis.GetString([b]);
        var w = CharWidth;
        if (_x + w > _right + 1 && _x > _left) { _x = _left; LineFeed(_lineSpacing); }
        if (b != 0x20) DrawChar(char.ConvertToUtf32(s, 0), _x, w, false);
        if (_underline) Underline(_x, w);
        _x += w;
        _textOnPage = true;
    }

    void Kanji(byte hi, byte lo)
    {
        // JIS to Shift-JIS.
        int s1 = (hi + 1) / 2 + (hi <= 0x5E ? 0x70 : 0xB0), s2 = lo + (hi % 2 == 1 ? (lo >= 0x60 ? 0x20 : 0x1F) : 0x7E);
        var str = _sjis.GetString([(byte)s1, (byte)s2]);
        var body = Dpi / 7.5 * (_kanjiDouble ? 2 : 1);
        var w = (int)(_kanjiLeft + body + _kanjiRight);
        if (_x + w > _right + 1 && _x > _left) { _x = _left; LineFeed(_lineSpacing); }
        if (_gaiji.TryGetValue(hi << 8 | lo, out var g))
            DrawColumns(g, 24, _x + _kanjiLeft, body / 24, false);   // 24 dots across the 1/7.5" body
        else if (str.Length > 0 && str != "　") DrawChar(char.ConvertToUtf32(str, 0), _x + _kanjiLeft, (int)body, true);
        if (_kanjiUnderline || _underline) Underline(_x, w);
        _x += w;
        _textOnPage = true;
    }

    void DrawChar(int u, int x, int w, bool kanji)
    {
        var g = kanji ? HostText.Find(u, _kanjiGothic ? _jp : _mincho, _jp, _mono)
            : HostText.Find(u, _ankSans ? _jp : _mincho, _jp, _mono);
        if (g is not { } f) return;
        // The head's 24 dots are 1/7.5"; the body is about 10.5 points, the baseline 20 dots (1/9") down.
        var size = 10.5 * (_doubleHeight ? 2 : 1);
        var adv = f.font.Advance(f.gid) * size;
        var xs = adv > 0 ? Math.Min(2.2, w * Pt * (kanji ? 1 : 0.92) / adv) : 1;
        var y = _y + Dpi / 9 * (_doubleHeight ? 2 : 1);
        _text.Draw(f.font, f.gid, x * Pt, (_pageLen - y) * Pt, size, Inks[_ink], xs, 1, _italic ? 0.2 : 0, _bold);
    }

    void Underline(int x, int w)
    {
        var y = (_pageLen - _y - Dpi / 9 - 6) * Pt;
        var p = new PathData();
        p.Move(x * Pt, y); p.Line((x + w) * Pt, y); p.Line((x + w) * Pt, y - 0.7); p.Line(x * Pt, y - 0.7); p.Close();
        _dev.Fill(p, false, Inks[_ink], null);
    }
}
