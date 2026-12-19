namespace Virarth;

/// <summary>LPT1 printer models and their IEEE 1284 device IDs. Each ID matches an LPTENUM ID in the printer INFs of
/// Windows 98 SE / 2000 / XP, so Windows installs the driver from its own CD.</summary>
public static class PrinterModels
{
    public const string PostScript = "postscript";
    public const string Dot = "dot";
    public const string Text = "text";

    /// <summary>The value of VmConfig.PrinterModel that is in effect (null and unknown names are PostScript).</summary>
    public static string Normalize(string? model) => model is Dot or Text ? model : PostScript;

    public static string Name(string? model) => Normalize(model) switch
    {
        Dot => "EPSON VP-600",
        Text => "Generic / Text Only",
        _ => "Apple Color LW 12/660 PS",
    };

    /// <summary>The IEEE 1284 device ID, without its two length bytes.</summary>
    public static string DeviceId(string? model) => Normalize(model) switch
    {
        // ESC/P J84 dot matrix: LPTENUM\EPSONVP-60026F4
        Dot => "MFG:EPSON;CMD:ESC/P J84;MDL:VP-600;CLS:PRINTER;DES:EPSON VP-600;",
        // Windows' own text-only driver: GenericGeneric_/_Tex8040 (2000/XP), Generic_/_Text_Only (98 SE)
        Text => "MFG:Generic;CMD:TEXT;MDL:Generic_/_Text_Only;CLS:PRINTER;CID:Generic_/_Text_Only;DES:Generic / Text Only;",
        // a color PostScript laser printer: LPTENUM\Apple_ComputerApple_7B68
        _ => "MFG:Apple Computer;CMD:POSTSCRIPT;MDL:Apple Color LW 12/660 PS;CLS:PRINTER;DES:Apple Color LaserWriter 12/660 PS;",
    };

    /// <summary>The checksum Windows puts after MFG + MDL in a parallel port Plug and Play ID (a CRC-16 whose
    /// table differs from the usual one in its last entry, 4600h).</summary>
    public static ushort Checksum(string mfgMdl)
    {
        ReadOnlySpan<ushort> lo = [0x0000, 0xC0C1, 0xC181, 0x0140, 0xC301, 0x03C0, 0x0280, 0xC241,
                                   0xC601, 0x06C0, 0x0780, 0xC741, 0x0500, 0xC5C1, 0xC481, 0x0440];
        ReadOnlySpan<ushort> hi = [0x0000, 0xCC01, 0xD801, 0x1400, 0xF001, 0x3C00, 0x2800, 0xE401,
                                   0xA001, 0x6C00, 0x7800, 0xB401, 0x5000, 0x9C01, 0x8801, 0x4600];
        ushort c = 0;
        foreach (var ch in mfgMdl)
        {
            var a = (byte)(c ^ (byte)ch);
            c = (ushort)(hi[a >> 4] ^ lo[a & 15] ^ (c >> 8));
        }
        return c;
    }
}
