namespace Virarth.Gui;

public static class GuiText
{
    public const string ReleaseName = AgentBridge.ReleaseName;

    public static string OsName(string preset) => preset switch
    {
        "win31" => "Windows 3.1",
        "win95" => "Windows 95",
        "win98" => "Windows 98 SE",
        "winme" => "Windows Me",
        "nt4" => "Windows NT 4.0",
        "win2000" => "Windows 2000",
        "winxp" => "Windows XP",
        _ => Presets.Find(preset)?.Name ?? preset,
    };

    public sealed record OsItem(string Id, string Name);

    public static OsItem[] OsItems => Presets.All
        .Select(p => new OsItem(p.Id, OsName(p.Id) + (p.Id switch { "winme" => "（β 1.0 では非推奨）", "winxp" => "（試験的）", _ => "" })))
        .ToArray();

    public static (int Limit, string Why) RamLimit(string preset) => preset switch
    {
        "win31" => (64, "MS-DOS の HIMEM.SYS が扱えるのは 64MB までです。"),
        "win95" => (480, "Windows 95 は 480MB より多いと落ちます。"),
        "win98" or "winme" => (512, "Windows 98・Me は 512MB より多いと起動しません。"),
        _ => (int.MaxValue, ""),
    };

    public static (string Text, bool Warn) RamHint(string preset, int mb)
    {
        var (limit, why) = RamLimit(preset);
        if (mb > limit) return ($"⚠ {why}", true);
        var rec = Presets.Find(preset)?.RamMb;
        return ((rec is { } r ? $"おすすめは {r} MB です。" : "") + (limit < int.MaxValue ? $"{limit} MB を超えないでください。" : ""), false);
    }

    public static string Mb(int mb) => mb >= 1024 && mb % 1024 == 0 ? $"{mb / 1024} GB" : $"{mb} MB";

    /// <summary>First ideSlots disks on IDE (VmConfig.IdeDiskSlots), the rest on SCSI.</summary>
    public static string DiskBus(int index, int ideSlots = 3) => index >= ideSlots ? $"SCSI ID {index - ideSlots}" : index switch
    {
        0 => "IDE プライマリ マスター",
        1 => "IDE プライマリ スレーブ",
        _ => "IDE セカンダリ スレーブ",
    };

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

    public static string? StandbyBlocker(VmConfig vm) =>
        vm.RunsOnWhpx ? "WHPX で動く仮想マシンはスタンバイできません（QEMU が WHPX の CPU の状態を保存できないため）。設定の「動かし方」をエミュレーションにすると使えます。"
        : vm.Passthrough3d ? "3D パススルーを使う仮想マシンはスタンバイできません（3D の状態はホストの OpenGL の中にあって、保存できないため）。"
        : null;

    /// <summary>WHPX isn't supported for DOS / 3.1 / 9x.</summary>
    public static bool WhpxSupported(string preset) => VmOps.WhpxNotRecommended(preset) is null;

    public static string GameControllerName(string kind) => kind switch
    {
        "pad" => "ゲームパッド（ゲームポート）",
        "stick" => "ジョイスティック（ゲームポート）",
        "sidewinder" => "Microsoft SideWinder GamePad（ゲームポート）",
        "3dpro" => "Microsoft SideWinder 3D Pro（ゲームポート）",
        _ => "なし",
    };
}
