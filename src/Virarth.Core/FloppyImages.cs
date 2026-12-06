using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Virarth;

/// <summary>
/// Floppy images QEMU's floppy controller can't read as they are. Japanese software often came on 1.23MB
/// "2HD" disks (77 cylinders, 2 heads, 8 sectors of 1024 bytes: PC-98 and 3-mode DOS/V drives), but QEMU's
/// controller only does 512-byte sectors: the guest sees garbage (a broken label, a 340KB disk, a mangled FAT)
/// and programs such as File Manager may crash on it. Such an image is repacked, file by file, into a 1.44MB
/// FAT12 image in Virarth's floppy-cache folder, and QEMU gets that copy. The source image is never written;
/// the guest's writes go to the copy (kept while the source is unchanged).
/// </summary>
public static class FloppyImages
{
    const int SrcSectorSize = 1024, SrcSectors = 1232;

    // The 1.44MB layout (as FORMAT A: /F:1440 writes it).
    const int Sector = 512, TotalSectors = 2880, SectorsPerFat = 9, RootEntries = 224;
    const int FatStart = Sector, RootStart = (1 + 2 * SectorsPerFat) * Sector, DataStart = RootStart + RootEntries * 32;
    const int Clusters = (TotalSectors * Sector - DataStart) / Sector;

    /// <summary>The image to give QEMU for <paramref name="path"/>: the path itself, or a 1.44MB repacked copy
    /// of a 1.23MB image. If repacking fails the original is used (as before).</summary>
    public static string ForQemu(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var info = new FileInfo(full);
            if (!info.Exists || info.Length != SrcSectorSize * SrcSectors) return path;
            var src = File.ReadAllBytes(full);
            if (BinaryPrimitives.ReadUInt16LittleEndian(src.AsSpan(11)) != SrcSectorSize) return path;

            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{full.ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..12].ToLowerInvariant();
            var dir = Path.Combine(VmStore.Home, "floppy-cache");
            Prune(dir);
            var copy = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(full)}-1440-{key}.img");
            if (File.Exists(copy))
            {
                // Used now: kept another KeepFor (a VM that has it open may refuse; it is in use then anyway).
                try { File.SetLastWriteTimeUtc(copy, DateTime.UtcNow); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return copy;
            }

            var image = Repack(src);
            Directory.CreateDirectory(dir);
            var tmp = copy + ".tmp";
            File.WriteAllBytes(tmp, image);
            File.Move(tmp, copy, overwrite: true);
            Console.WriteLine($"virarth: {Path.GetFileName(full)} is a 1.23MB (1024-byte sector) floppy; using a 1.44MB copy: {copy}");
            return copy;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.WriteLine($"virarth: could not repack the floppy {path}: {e.Message}");
            return path;
        }
    }

    /// <summary>How long a copy is kept after it was last put in a drive (or written by a guest).</summary>
    static readonly TimeSpan KeepFor = TimeSpan.FromDays(3);

    /// <summary>Deletes the copies not used for <see cref="KeepFor"/>. One a running VM still has open can't be
    /// deleted and stays; what a guest wrote to a deleted copy is gone (the source image never had it).</summary>
    static void Prune(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.img"))
        {
            if (DateTime.UtcNow - f.LastWriteTimeUtc < KeepFor) continue;
            try { f.Delete(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Copies every file and directory (with names, attributes, dates and the volume label) of a
    /// FAT12 image with 1024-byte sectors into a new 1.44MB image.</summary>
    public static byte[] Repack(byte[] src)
    {
        var s = new Source(src);
        var dst = new byte[TotalSectors * Sector];
        var next = 2;   // next free cluster

        void SetFat(int cluster, int value)
        {
            var off = FatStart + cluster * 3 / 2;
            var v = BinaryPrimitives.ReadUInt16LittleEndian(dst.AsSpan(off));
            v = (cluster & 1) != 0 ? (ushort)((v & 0x000F) | (value << 4)) : (ushort)((v & 0xF000) | (value & 0xFFF));
            BinaryPrimitives.WriteUInt16LittleEndian(dst.AsSpan(off), v);
        }

        // Puts data in a fresh chain of clusters; returns its first cluster (0 for no data).
        int Allocate(int bytes)
        {
            var n = (bytes + Sector - 1) / Sector;
            if (n == 0) return 0;
            if (next + n - 2 > Clusters) throw new InvalidDataException("the files don't fit on a 1.44MB disk");
            var first = next;
            for (var i = 0; i < n; i++) SetFat(first + i, i == n - 1 ? 0xFFF : first + i + 1);
            next += n;
            return first;
        }

        void Write(int first, ReadOnlySpan<byte> data)
        {
            if (first != 0) data.CopyTo(dst.AsSpan(DataStart + (first - 2) * Sector));
        }

        // Rewrites a directory's entries for the new image, copying what they point to.
        byte[] CopyDir(ReadOnlySpan<byte> entries, int self, int parent, int depth)
        {
            if (depth > 32) throw new InvalidDataException("directories nest too deep");
            var output = entries.ToArray();
            for (var o = 0; o + 32 <= output.Length; o += 32)
            {
                var e = output.AsSpan(o, 32);
                if (e[0] == 0) { output.AsSpan(o).Clear(); break; }
                var attr = e[11];
                var cluster = BinaryPrimitives.ReadUInt16LittleEndian(e[26..]);
                SetCluster(e, 0);
                if (e[0] == 0xE5 || attr == 0x0F || (attr & 0x08) != 0) continue;  // deleted, long name, label
                if (e[0] == '.' && e[1] == ' ') { SetCluster(e, self); continue; }
                if (e[0] == '.' && e[1] == '.' && e[2] == ' ') { SetCluster(e, parent); continue; }
                if ((attr & 0x10) != 0)
                {
                    var data = s.ReadChain(cluster, int.MaxValue);
                    var first = Allocate(data.Length);
                    Write(first, CopyDir(data, first, self, depth + 1));
                    SetCluster(e, first);
                }
                else
                {
                    var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(e[28..]), int.MaxValue);
                    var data = s.ReadChain(cluster, size);
                    if (data.Length < size) BinaryPrimitives.WriteUInt32LittleEndian(e[28..], (uint)data.Length);
                    var first = Allocate(data.Length);
                    Write(first, data);
                    SetCluster(e, first);
                }
            }
            return output;
        }

        var root = s.Root;
        var used = 0;
        while (used < root.Length / 32 && root[used * 32] != 0) used++;
        if (used > RootEntries) throw new InvalidDataException($"{used} root directory entries (1.44MB disks hold {RootEntries})");
        CopyDir(root.AsSpan(0, used * 32), 0, 0, 0).CopyTo(dst.AsSpan(RootStart));

        // Both FATs: media byte F0h, then the chains.
        dst[FatStart] = 0xF0; dst[FatStart + 1] = 0xFF; dst[FatStart + 2] = 0xFF;
        dst.AsSpan(FatStart, SectorsPerFat * Sector).CopyTo(dst.AsSpan(FatStart + SectorsPerFat * Sector));

        WriteBootSector(dst, src, s.Label);
        return dst;
    }

    static void SetCluster(Span<byte> entry, int cluster)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(entry[26..], (ushort)cluster);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[20..], 0);   // high word (FAT32 only)
    }

    static void WriteBootSector(byte[] dst, byte[] src, byte[]? label)
    {
        var b = dst.AsSpan(0, Sector);
        b[0] = 0xEB; b[1] = 0x3C; b[2] = 0x90;                   // jmp 3Eh
        src.AsSpan(3, 8).CopyTo(b[3..]);                         // the OEM name, as it was
        BinaryPrimitives.WriteUInt16LittleEndian(b[11..], Sector);
        b[13] = 1;                                               // sectors per cluster
        BinaryPrimitives.WriteUInt16LittleEndian(b[14..], 1);    // reserved sectors
        b[16] = 2;                                               // FATs
        BinaryPrimitives.WriteUInt16LittleEndian(b[17..], RootEntries);
        BinaryPrimitives.WriteUInt16LittleEndian(b[19..], TotalSectors);
        b[21] = 0xF0;
        BinaryPrimitives.WriteUInt16LittleEndian(b[22..], SectorsPerFat);
        BinaryPrimitives.WriteUInt16LittleEndian(b[24..], 18);   // sectors per track
        BinaryPrimitives.WriteUInt16LittleEndian(b[26..], 2);    // heads
        b[38] = 0x29;                                            // extended BPB: serial, label, "FAT12"
        var serial = src[38] == 0x29 ? BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(39))
            : BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(src.AsSpan(0, 4096)));
        BinaryPrimitives.WriteUInt32LittleEndian(b[39..], serial);
        (label ?? "NO NAME    "u8.ToArray()).AsSpan(0, 11).CopyTo(b[43..]);
        "FAT12   "u8.CopyTo(b[54..]);

        // Not a system disk (the original wasn't bootable on a PC either): print a note, wait for a key, reboot.
        byte[] code =
        [
            0xFC,                   // cld
            0x31, 0xC0,             // xor ax,ax
            0x8E, 0xD8,             // mov ds,ax
            0xBE, 0x5A, 0x7C,       // mov si,7C5Ah (the message)
            0xAC,                   // next: lodsb
            0x08, 0xC0,             // or al,al
            0x74, 0x09,             // jz key
            0xB4, 0x0E,             // mov ah,0Eh
            0xBB, 0x07, 0x00,       // mov bx,7
            0xCD, 0x10,             // int 10h
            0xEB, 0xF2,             // jmp next
            0x30, 0xE4,             // key: xor ah,ah
            0xCD, 0x16,             // int 16h
            0xCD, 0x19,             // int 19h
        ];
        code.CopyTo(b[0x3E..]);
        "Non-System disk\r\nPress any key to restart\r\n\0"u8.CopyTo(b[0x5A..]);
        b[510] = 0x55; b[511] = 0xAA;
    }

    /// <summary>The 1.23MB image, read through its own BPB.</summary>
    sealed class Source
    {
        readonly byte[] _img;
        readonly int _fat, _data, _clusterBytes, _clusters;
        public readonly byte[] Root;
        public readonly byte[]? Label;

        public Source(byte[] img)
        {
            _img = img;
            var bps = BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(11));
            int spc = img[13], reserved = BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(14)), fats = img[16];
            int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(17));
            int total = BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(19));
            int spf = BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(22));
            if (bps != SrcSectorSize || spc == 0 || reserved == 0 || fats is 0 or > 2 || rootEntries == 0 || spf == 0
                || total == 0 || (long)total * bps > img.Length)
                throw new InvalidDataException("not a FAT12 floppy image");
            _fat = reserved * bps;
            var root = _fat + fats * spf * bps;
            _data = root + (rootEntries * 32 + bps - 1) / bps * bps;
            _clusterBytes = spc * bps;
            _clusters = (total * bps - _data) / _clusterBytes;
            if (_data >= total * bps || _clusters >= 4085) throw new InvalidDataException("not a FAT12 floppy image");
            Root = img.AsSpan(root, rootEntries * 32).ToArray();
            for (var o = 0; o < Root.Length && Root[o] != 0; o += 32)
                if (Root[o] != 0xE5 && Root[o + 11] != 0x0F && (Root[o + 11] & 0x08) != 0)
                {
                    Label = Root.AsSpan(o, 11).ToArray();
                    break;
                }
        }

        int Next(int cluster)
        {
            var v = BinaryPrimitives.ReadUInt16LittleEndian(_img.AsSpan(_fat + cluster * 3 / 2));
            return (cluster & 1) != 0 ? v >> 4 : v & 0xFFF;
        }

        /// <summary>Up to <paramref name="max"/> bytes of the chain starting at <paramref name="first"/>; stops
        /// early at a broken chain.</summary>
        public byte[] ReadChain(int first, int max)
        {
            var output = new MemoryStream();
            var seen = new HashSet<int>();
            for (var c = first; c >= 2 && c < _clusters + 2 && output.Length < max && seen.Add(c); c = Next(c))
                output.Write(_img, _data + (c - 2) * _clusterBytes, (int)Math.Min(_clusterBytes, max - output.Length));
            return output.ToArray();
        }
    }
}
