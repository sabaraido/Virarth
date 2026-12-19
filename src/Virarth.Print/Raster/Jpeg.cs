namespace Virarth.Print.Raster;

/// <summary>Baseline JPEG decoder (Huffman, 8-bit, 1/3/4 components); progressive/arithmetic return null.</summary>
public static class Jpeg
{
    public sealed record Image(int Width, int Height, int Comps, byte[] Data);

    sealed class Comp
    {
        public int Id, H, V, Tq, Td, Ta, Pred;
        public int BlocksW, BlocksH;
        public byte[] Pixels = [];
    }

    sealed class Huff
    {
        public readonly int[] MaxCode = new int[18], ValPtr = new int[17], MinCode = new int[17];
        public byte[] Vals = [];
    }

    static readonly int[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    static readonly double[,] Cos = MakeCos();

    static double[,] MakeCos()
    {
        var c = new double[8, 8];
        for (var x = 0; x < 8; x++)
            for (var u = 0; u < 8; u++)
                c[x, u] = (u == 0 ? Math.Sqrt(0.5) : 1) * Math.Cos((2 * x + 1) * u * Math.PI / 16) / 2;
        return c;
    }

    public static Image? Decode(byte[] d)
    {
        try { return DecodeCore(d); }
        catch (IndexOutOfRangeException) { return null; }
    }

    static Image? DecodeCore(byte[] d)
    {
        var q = new int[4][];
        var dc = new Huff?[4];
        var ac = new Huff?[4];
        var comps = new List<Comp>();
        int width = 0, height = 0, restart = 0, adobe = -1;
        var jfif = false;
        var p = 0;
        if (d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8) return null;
        p = 2;
        while (p < d.Length)
        {
            if (d[p] != 0xFF) { p++; continue; }
            var m = d[p + 1];
            p += 2;
            if (m is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7) or 0xFF) { if (m == 0xFF) p--; continue; }
            if (m == 0xD9) break;
            var len = (d[p] << 8) | d[p + 1];
            var seg = p + 2;
            var end = p + len;
            switch (m)
            {
                case 0xE0:
                    jfif = len >= 7 && d[seg] == 'J' && d[seg + 1] == 'F' && d[seg + 2] == 'I' && d[seg + 3] == 'F';
                    break;
                case 0xEE:
                    if (len >= 12 && d[seg] == 'A' && d[seg + 1] == 'd' && d[seg + 2] == 'o' && d[seg + 3] == 'b' && d[seg + 4] == 'e')
                        adobe = d[seg + 11];
                    break;
                case 0xDB:
                    for (var i = seg; i < end;)
                    {
                        var pq = d[i] >> 4; var tq = d[i] & 15; i++;
                        var t = new int[64];
                        for (var k = 0; k < 64; k++) { t[ZigZag[k]] = pq == 0 ? d[i] : (d[i] << 8) | d[i + 1]; i += pq == 0 ? 1 : 2; }
                        q[tq & 3] = t;
                    }
                    break;
                case 0xC4:
                    for (var i = seg; i < end;)
                    {
                        var tc = d[i] >> 4; var th = d[i] & 3; i++;
                        var counts = new int[17];
                        var total = 0;
                        for (var k = 1; k <= 16; k++) { counts[k] = d[i++]; total += counts[k]; }
                        var h = new Huff { Vals = d.AsSpan(i, total).ToArray() };
                        i += total;
                        int code = 0, ptr = 0;
                        for (var k = 1; k <= 16; k++)
                        {
                            h.ValPtr[k] = ptr; h.MinCode[k] = code;
                            code += counts[k]; ptr += counts[k];
                            h.MaxCode[k] = counts[k] > 0 ? code - 1 : -1;
                            code <<= 1;
                        }
                        h.MaxCode[17] = int.MaxValue;
                        if (tc == 0) dc[th] = h; else ac[th] = h;
                    }
                    break;
                case 0xDD:
                    restart = (d[seg] << 8) | d[seg + 1];
                    break;
                case 0xC0 or 0xC1:
                    if (d[seg] != 8) return null;
                    height = (d[seg + 1] << 8) | d[seg + 2];
                    width = (d[seg + 3] << 8) | d[seg + 4];
                    var n = d[seg + 5];
                    for (var i = 0; i < n; i++)
                        comps.Add(new Comp { Id = d[seg + 6 + i * 3], H = d[seg + 7 + i * 3] >> 4, V = d[seg + 7 + i * 3] & 15, Tq = d[seg + 8 + i * 3] & 3 });
                    break;
                case >= 0xC2 and <= 0xCF when m is not (0xC4 or 0xC8 or 0xCC):
                    return null;
                case 0xDA:
                {
                    if (width == 0 || height == 0 || comps.Count == 0) return null;
                    var ns = d[seg];
                    var scan = new List<Comp>();
                    for (var i = 0; i < ns; i++)
                    {
                        var c = comps.Find(x => x.Id == d[seg + 1 + i * 2]);
                        if (c is null) return null;
                        c.Td = d[seg + 2 + i * 2] >> 4; c.Ta = d[seg + 2 + i * 2] & 15;
                        scan.Add(c);
                    }
                    p = end;
                    p = DecodeScan(d, p, comps, scan, width, height, q, dc, ac, restart);
                    continue;
                }
            }
            p = end;
        }
        if (width == 0 || comps.Count == 0 || comps[0].Pixels.Length == 0) return null;

        int hmax = comps.Max(c => c.H), vmax = comps.Max(c => c.V);
        var nc = comps.Count;
        var outp = new byte[width * height * nc];
        for (var ci = 0; ci < nc; ci++)
        {
            var c = comps[ci];
            var cw = c.BlocksW * 8;
            for (var y = 0; y < height; y++)
            {
                var sy = y * c.V / vmax;
                for (var x = 0; x < width; x++)
                    outp[(y * width + x) * nc + ci] = c.Pixels[sy * cw + x * c.H / hmax];
            }
        }
        // YCbCr to RGB (3 components unless Adobe says not), YCCK to CMYK (Adobe transform 2).
        var transform = adobe >= 0 ? adobe : nc == 3 ? 1 : 0;
        if (jfif && nc == 3) transform = 1;
        if (transform != 0 && nc >= 3)
            for (var i = 0; i < outp.Length; i += nc)
            {
                double yy = outp[i], cb = outp[i + 1] - 128, cr = outp[i + 2] - 128;
                outp[i] = Clamp(yy + 1.402 * cr);
                outp[i + 1] = Clamp(yy - 0.344136 * cb - 0.714136 * cr);
                outp[i + 2] = Clamp(yy + 1.772 * cb);
            }
        return new Image(width, height, nc, outp);
    }

    static byte Clamp(double v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v + 0.5);

    sealed class Bits(byte[] d, int p)
    {
        public int P = p;
        int _buf, _n;

        public int Bit()
        {
            if (_n == 0)
            {
                if (P >= d.Length) return 0;
                var b = d[P++];
                if (b == 0xFF)
                {
                    var b2 = P < d.Length ? d[P] : 0;
                    if (b2 == 0) P++;
                    else { P--; b = 0; }   // a marker: feed zeros
                }
                _buf = b; _n = 8;
            }
            _n--;
            return (_buf >> _n) & 1;
        }

        public int Get(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | Bit(); return v; }

        public void Reset()
        {
            _n = 0;
            while (P + 1 < d.Length && !(d[P] == 0xFF && d[P + 1] is >= 0xD0 and <= 0xD7)) P++;
            if (P + 1 < d.Length) P += 2;
        }

        public int Decode(Huff h)
        {
            var code = 0;
            for (var k = 1; k <= 16; k++)
            {
                code = (code << 1) | Bit();
                if (h.MaxCode[k] >= 0 && code <= h.MaxCode[k]) return h.Vals[h.ValPtr[k] + code - h.MinCode[k]];
            }
            return 0;
        }

        public static int Extend(int v, int t) => t == 0 ? 0 : v < (1 << (t - 1)) ? v - (1 << t) + 1 : v;
    }

    static int DecodeScan(byte[] d, int p, List<Comp> all, List<Comp> scan, int width, int height, int[][] q, Huff?[] dc, Huff?[] ac, int restart)
    {
        int hmax = all.Max(c => c.H), vmax = all.Max(c => c.V);
        int mcuW = 8 * hmax, mcuH = 8 * vmax;
        int mcusX = (width + mcuW - 1) / mcuW, mcusY = (height + mcuH - 1) / mcuH;
        foreach (var c in all)
        {
            c.BlocksW = mcusX * c.H; c.BlocksH = mcusY * c.V;
            if (c.Pixels.Length == 0) c.Pixels = new byte[c.BlocksW * 8 * c.BlocksH * 8];
            c.Pred = 0;
        }
        var bits = new Bits(d, p);
        var block = new int[64];
        var single = scan.Count == 1;
        int total = single ? ((width * scan[0].H / hmax + 7) / 8) * ((height * scan[0].V / vmax + 7) / 8) : mcusX * mcusY;
        var cols = single ? (width * scan[0].H / hmax + 7) / 8 : mcusX;
        for (var mcu = 0; mcu < total; mcu++)
        {
            if (restart > 0 && mcu > 0 && mcu % restart == 0)
            {
                bits.Reset();
                foreach (var c in scan) c.Pred = 0;
            }
            if (single)
            {
                var c = scan[0];
                DecodeBlock(bits, c, block, q, dc, ac);
                Store(c, block, q, mcu % cols, mcu / cols);
            }
            else
            {
                int mx = mcu % mcusX, my = mcu / mcusX;
                foreach (var c in scan)
                    for (var v = 0; v < c.V; v++)
                        for (var h = 0; h < c.H; h++)
                        {
                            DecodeBlock(bits, c, block, q, dc, ac);
                            Store(c, block, q, mx * c.H + h, my * c.V + v);
                        }
            }
        }
        var i = bits.P;
        while (i + 1 < d.Length && !(d[i] == 0xFF && d[i + 1] != 0 && d[i + 1] is not (>= 0xD0 and <= 0xD7))) i++;
        return i;
    }

    static void DecodeBlock(Bits bits, Comp c, int[] block, int[][] q, Huff?[] dc, Huff?[] ac)
    {
        Array.Clear(block);
        var hd = dc[c.Td & 3]!; var ha = ac[c.Ta & 3]!;
        var t = bits.Decode(hd);
        c.Pred += Bits.Extend(bits.Get(t), t);
        block[0] = c.Pred;
        for (var k = 1; k < 64;)
        {
            var rs = bits.Decode(ha);
            int r = rs >> 4, s = rs & 15;
            if (s == 0)
            {
                if (r != 15) break;
                k += 16;
                continue;
            }
            k += r;
            if (k > 63) break;
            block[ZigZag[k]] = Bits.Extend(bits.Get(s), s);
            k++;
        }
    }

    static void Store(Comp c, int[] block, int[][] q, int bx, int by)
    {
        if (bx >= c.BlocksW || by >= c.BlocksH) return;
        var qt = q[c.Tq] ?? Enumerable.Repeat(1, 64).ToArray();
        Span<double> f = stackalloc double[64];
        Span<double> tmp = stackalloc double[64];
        for (var i = 0; i < 64; i++) f[i] = block[i] * qt[i];
        // Rows, then columns.
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                double s = 0;
                for (var u = 0; u < 8; u++) s += Cos[x, u] * f[y * 8 + u];
                tmp[y * 8 + x] = s;
            }
        var stride = c.BlocksW * 8;
        for (var x = 0; x < 8; x++)
            for (var y = 0; y < 8; y++)
            {
                double s = 0;
                for (var v = 0; v < 8; v++) s += Cos[y, v] * tmp[v * 8 + x];
                c.Pixels[(by * 8 + y) * stride + bx * 8 + x] = Clamp(s + 128);
            }
    }
}
