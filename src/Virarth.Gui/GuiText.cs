namespace Virarth.Gui;

/// <summary>Words the GUI shows the same way on every screen: OS names, memory limits, the release name.</summary>
public static class GuiText
{
    /// <summary>The release name users see (user, 2026-12-05).</summary>
    public const string ReleaseName = "Virarth Beta 1.0 Happy Sync";

    /// <summary>The Windows' name in Japanese GUI text (Preset.Name is English, for the CLI).</summary>
    public static string OsName(string preset) => preset switch
    {
        "win31" => "Windows 3.1",
        "win95" => "Windows 95",
        "win98" => "Windows 98 SE",
        "winme" => "Windows Me",
        "nt4" => "Windows NT 4.0",
        "win2000" => "Windows 2000",
        _ => Presets.Find(preset)?.Name ?? preset,
    };

    /// <summary>An item for an OS list: the Japanese name plus a short note where needed.</summary>
    public sealed record OsItem(string Id, string Name);

    public static OsItem[] OsItems => Presets.All
        .Select(p => new OsItem(p.Id, OsName(p.Id) + (p.Id == "winme" ? "（β 1.0 では非推奨）" : "")))
        .ToArray();

    /// <summary>The most memory this Windows starts with, and why; MaxValue when there is no limit below 2048 MB.</summary>
    public static (int Limit, string Why) RamLimit(string preset) => preset switch
    {
        "win31" => (64, "MS-DOS の HIMEM.SYS が扱えるのは 64MB までです。"),
        "win95" => (480, "Windows 95 は 480MB より多いと落ちます。"),
        "win98" or "winme" => (512, "Windows 98・Me は 512MB より多いと起動しません。"),
        _ => (int.MaxValue, ""),
    };

    /// <summary>The hint under a memory slider: the recommendation, or a warning past the limit.</summary>
    public static (string Text, bool Warn) RamHint(string preset, int mb)
    {
        var (limit, why) = RamLimit(preset);
        if (mb > limit) return ($"⚠ {why}", true);
        var rec = Presets.Find(preset)?.RamMb;
        return ((rec is { } r ? $"おすすめは {r} MB です。" : "") + (limit < int.MaxValue ? $"{limit} MB を超えないでください。" : ""), false);
    }

    /// <summary>"512 MB" / "2 GB".</summary>
    public static string Mb(int mb) => mb >= 1024 && mb % 1024 == 0 ? $"{mb / 1024} GB" : $"{mb} MB";

    /// <summary>The network adapter's name for people (the -nic model is QEMU's).</summary>
    public static string NicName(string nic) => nic switch
    {
        "ne2k_isa" => "NE2000 互換（ISA）",
        "ne2k_pci" => "NE2000 互換（PCI）",
        "pcnet" => "AMD PCnet-PCI II",
        "rtl8139" => "Realtek RTL8139",
        "e1000" => "Intel PRO/1000",
        "" => "なし",
        _ => nic,
    };

    /// <summary>Whether WHPX is supported for this Windows (it isn't for DOS / 3.1 / 9x, user 2026-12-05).</summary>
    public static bool WhpxSupported(string preset) => VmOps.WhpxNotRecommended(preset) is null;
}
