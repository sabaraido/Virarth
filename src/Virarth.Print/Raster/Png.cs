using System.IO.Compression;

namespace Virarth.Print.Raster;

/// <summary>PNG writer: gray or RGB, 8 bits, per-row min-sum filter, pHYs resolution.</summary>
public static class Png
{
    public static byte[] Encode(byte[] rgb, int width, int height, int dpi)
    {
        var gray = true;
        for (var i = 0; i < rgb.Length && gray; i += 3) gray = rgb[i] == rgb[i + 1] && rgb[i] == rgb[i + 2];
        var bpp = gray ? 1 : 3;
        var stride = width * bpp;
        var raw = new byte[height * (stride + 1)];
        // The rows as they are (gray: one byte a pixel), then each row filtered on its own (rows are independent).
        var img = gray ? new byte[stride * height] : rgb;
        if (gray) for (var k = 0; k < img.Length; k++) img[k] = rgb[k * 3];
        Parallel.For(0, height, () => new byte[4 * stride], (y, _, t) =>
        {
            var cur = img.AsSpan(y * stride, stride);
            var prev = y > 0 ? img.AsSpan((y - 1) * stride, stride) : new byte[stride];
            var none = t.AsSpan(0, stride); var sub = t.AsSpan(stride, stride); var up = t.AsSpan(2 * stride, stride); var pa = t.AsSpan(3 * stride, stride);
            long sn = 0, ss = 0, su = 0, sp = 0;
            for (var i = 0; i < stride; i++)
            {
                int x = cur[i], a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                byte v0 = (byte)x, v1 = (byte)(x - a), v2 = (byte)(x - b), v4 = (byte)(x - Paeth(a, b, c));
                none[i] = v0; sub[i] = v1; up[i] = v2; pa[i] = v4;
                sn += v0 < 128 ? v0 : 256 - v0; ss += v1 < 128 ? v1 : 256 - v1;
                su += v2 < 128 ? v2 : 256 - v2; sp += v4 < 128 ? v4 : 256 - v4;
            }
            int type = 0, k0 = 0;
            if (ss < sn) { type = 1; k0 = 1; sn = ss; }
            if (su < sn) { type = 2; k0 = 2; sn = su; }
            if (sp < sn) { type = 4; k0 = 3; }
            var o = y * (stride + 1);
            raw[o] = (byte)type;
            t.AsSpan(k0 * stride, stride).CopyTo(raw.AsSpan(o + 1, stride));
            return t;
        }, _ => { });

        using var ms = new MemoryStream();
        ms.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        Be(ihdr, 0, (uint)width); Be(ihdr, 4, (uint)height);
        ihdr[8] = 8; ihdr[9] = (byte)(gray ? 0 : 2);
        Chunk(ms, "IHDR", ihdr);
        var ppm = (uint)Math.Round(dpi / 0.0254);
        var phys = new byte[9];
        Be(phys, 0, ppm); Be(phys, 4, ppm); phys[8] = 1;
        Chunk(ms, "pHYs", phys);
        using (var z = new MemoryStream())
        {
            using (var zs = new ZLibStream(z, CompressionLevel.Optimal, true)) zs.Write(raw);
            Chunk(ms, "IDAT", z.ToArray());
        }
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    static void Be(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

    static void Chunk(Stream s, string type, byte[] data)
    {
        var head = new byte[8];
        Be(head, 0, (uint)data.Length);
        for (var i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
        s.Write(head);
        s.Write(data);
        var crc = Crc(Crc(0xFFFFFFFF, head.AsSpan(4)), data) ^ 0xFFFFFFFF;
        var c = new byte[4];
        Be(c, 0, crc);
        s.Write(c);
    }

    static readonly uint[] Table = MakeTable();

    static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
