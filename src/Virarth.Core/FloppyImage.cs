using System.Text;

namespace Virarth;

/// <summary>
/// Writes a 1.44MB FAT12 floppy image with files in its root folder (8.3 names), as DOS FORMAT would lay it out.
/// The boot sector only says that this isn't a boot disk.
/// </summary>
public static class FloppyImage
{
    const int SectorSize = 512, Sectors = 2880, FatSectors = 9, RootEntries = 224;
    const int RootSector = 1 + 2 * FatSectors;                      // after the boot sector and two FATs
    const int DataSector = RootSector + RootEntries * 32 / SectorSize;
    const int Clusters = Sectors - DataSector;                       // one sector per cluster

    // Prints a message, waits for a key and asks the BIOS for the next boot device (int 19h). Loaded at 0:7C00,
    // it starts at offset 3Eh, right after the extended BPB; the message follows at 60h.
    static readonly byte[] BootCode =
    [
        0xFA, 0x31, 0xC0, 0x8E, 0xD8, 0x8E, 0xD0, 0xBC, 0x00, 0x7C, 0xFB,   // cli; ds = ss = 0; sp = 7C00h; sti
        0xBE, 0x60, 0x7C,                                                   // mov si, 7C60h
        0xAC, 0x08, 0xC0, 0x74, 0x09,                                       // next: lodsb; or al, al; jz done
        0xB4, 0x0E, 0xBB, 0x07, 0x00, 0xCD, 0x10, 0xEB, 0xF2,               // teletype output; jmp next
        0x31, 0xC0, 0xCD, 0x16, 0xCD, 0x19,                                 // done: wait for a key; int 19h
    ];

    /// <param name="label">Volume label, up to 11 characters.</param>
    /// <param name="files">8.3 names (upper case) and their contents.</param>
    public static void Write(string path, string label, IEnumerable<(string Name, byte[] Data)> files)
    {
        var img = new byte[Sectors * SectorSize];
        WriteBootSector(img, label);

        var fat = new ushort[Clusters + 2];
        fat[0] = 0xFF0;                                             // media descriptor F0h
        fat[1] = 0xFFF;
        var root = RootSector * SectorSize;
        var entry = 0;
        var stamp = DosTime(DateTime.Now);
        WriteEntry(img, root + entry++ * 32, Name83(label, volume: true), 0x08, stamp, 0, 0);

        var next = 2;
        foreach (var (name, data) in files)
        {
            if (entry == RootEntries) throw new VirarthException("Too many files for the floppy's root folder.");
            var count = (data.Length + SectorSize - 1) / SectorSize;
            if (next + count > Clusters + 2) throw new VirarthException("The files don't fit on a 1.44MB floppy.");
            var first = count == 0 ? 0 : next;
            for (var i = 0; i < count; i++)
            {
                fat[next + i] = (ushort)(i == count - 1 ? 0xFFF : next + i + 1);
                var offset = (DataSector + next + i - 2) * SectorSize;
                Array.Copy(data, i * SectorSize, img, offset, Math.Min(SectorSize, data.Length - i * SectorSize));
            }
            next += count;
            WriteEntry(img, root + entry++ * 32, Name83(name, volume: false), 0x20, stamp, first, data.Length);
        }

        // FAT12: two 12-bit entries in every three bytes. Both copies are the same.
        for (var copy = 0; copy < 2; copy++)
        {
            var at = (1 + copy * FatSectors) * SectorSize;
            for (var n = 0; n < fat.Length; n += 2)
            {
                int a = fat[n], b = n + 1 < fat.Length ? fat[n + 1] : 0;
                var o = at + n / 2 * 3;
                img[o] = (byte)a;
                img[o + 1] = (byte)((a >> 8) | (b << 4));
                img[o + 2] = (byte)(b >> 4);
            }
        }
        File.WriteAllBytes(path, img);
    }

    static void WriteBootSector(byte[] img, string label)
    {
        byte[] head = [0xEB, 0x3C, 0x90];                          // jmp 3Eh; nop
        head.CopyTo(img, 0);
        Encoding.ASCII.GetBytes("VIRARTH ").CopyTo(img, 3);
        void U16(int o, int v) { img[o] = (byte)v; img[o + 1] = (byte)(v >> 8); }
        U16(0x0B, SectorSize);
        img[0x0D] = 1;                                              // sectors per cluster
        U16(0x0E, 1);                                               // reserved sectors
        img[0x10] = 2;                                              // FATs
        U16(0x11, RootEntries);
        U16(0x13, Sectors);
        img[0x15] = 0xF0;                                           // media: 3.5" 1.44MB
        U16(0x16, FatSectors);
        U16(0x18, 18);                                              // sectors per track
        U16(0x1A, 2);                                               // heads
        img[0x24] = 0;                                              // BIOS drive A:
        img[0x26] = 0x29;                                           // extended BPB follows
        BitConverter.GetBytes((uint)Environment.TickCount).CopyTo(img, 0x27);   // volume serial number
        Name83(label, volume: true).CopyTo(img, 0x2B);
        Encoding.ASCII.GetBytes("FAT12   ").CopyTo(img, 0x36);
        BootCode.CopyTo(img, 0x3E);
        Encoding.ASCII.GetBytes("\r\nThis is the Virarth Tools disk, not a boot disk.\r\n"
                                + "Boot from the hard disk, then run A:\\INSTALL. Press a key...\r\n\0").CopyTo(img, 0x60);
        img[510] = 0x55;
        img[511] = 0xAA;
    }

    static void WriteEntry(byte[] img, int o, byte[] name, byte attributes, (ushort Time, ushort Date) stamp, int cluster, int size)
    {
        name.CopyTo(img, o);
        img[o + 11] = attributes;
        BitConverter.GetBytes(stamp.Time).CopyTo(img, o + 22);
        BitConverter.GetBytes(stamp.Date).CopyTo(img, o + 24);
        BitConverter.GetBytes((ushort)cluster).CopyTo(img, o + 26);
        BitConverter.GetBytes(size).CopyTo(img, o + 28);
    }

    /// <summary>"VBMOUSE.EXE" -> "VBMOUSE EXE" (11 bytes, space padded); a volume label is taken as is.</summary>
    static byte[] Name83(string name, bool volume)
    {
        name = name.ToUpperInvariant();
        string baseName = name, ext = "";
        if (!volume && name.LastIndexOf('.') is var dot and > 0)
            (baseName, ext) = (name[..dot], name[(dot + 1)..]);
        if (volume ? name.Length > 11 : baseName.Length > 8 || ext.Length > 3)
            throw new VirarthException($"'{name}' isn't an 8.3 name.");
        return Encoding.ASCII.GetBytes(volume ? name.PadRight(11) : baseName.PadRight(8) + ext.PadRight(3));
    }

    static (ushort Time, ushort Date) DosTime(DateTime t) =>
        ((ushort)(t.Hour << 11 | t.Minute << 5 | t.Second / 2), (ushort)((t.Year - 1980) << 9 | t.Month << 5 | t.Day));
}
