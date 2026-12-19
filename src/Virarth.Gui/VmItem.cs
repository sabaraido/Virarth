using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows;

namespace Virarth.Gui;

/// <summary>Slot: what the device bar can do with it (cd0, fd0, disk, nic0.., null: not on the bar); Block: QEMU drive.</summary>
public sealed record Device(string Icon, string Name, string Value, string? Slot = null, string? Block = null);

public sealed class VmItem(VmConfig config) : INotifyPropertyChanged
{
    VmConfig _config = config;
    VmState _state = VmState.Stopped;
    bool _starting;

    public event PropertyChangedEventHandler? PropertyChanged;

    public VmConfig Config
    {
        get => _config;
        set { _config = value; _missing = null; _standby = null; Changed(""); }
    }

    public VmState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            if (value.Running) _starting = false;
            Changed("");
        }
    }

    public bool Starting
    {
        get => _starting;
        set { _starting = value; Changed(""); }
    }

    bool _suspending;

    /// <summary>Being saved for standby (control pipe busy: polls are skipped).</summary>
    public bool Suspending
    {
        get => _suspending;
        set { _suspending = value; Changed(""); }
    }

    bool? _standby;

    public bool InStandby => _standby ??= Virarth.Standby.Exists(Config.Name);

    public void RefreshStandby()
    {
        var now = Virarth.Standby.Exists(Config.Name);
        if (now == _standby) return;
        _standby = now;
        Changed("");
    }

    public string? StandbyBlocker => GuiText.StandbyBlocker(Config);

    public string Name => Config.Name;
    public string PresetName => GuiText.OsName(Config.Preset);
    public bool ToolsMissing => !Config.Installed && State.Agent is null;
    public bool Running => State.Running;
    public bool Stopped => !State.Running && !Starting;
    public bool AgentConnected => State.Agent is not null;

    public string StateText =>
        Suspending ? "スタンバイにしています…" :
        Starting ? (InStandby ? "再開中…" : "起動中…") :
        !State.Running ? (InStandby ? "スタンバイ中" : "停止") :
        State.Agent is null ? "実行中（Virarth Tools 未接続）"
        : AgentBridge.Outdated(State.Agent) ? "実行中（Virarth Tools が古い：入れ直してください）" : "実行中";

    public Brush StateBrush =>
        Suspending || Starting ? Brushes.Orange : !State.Running ? (InStandby ? Brushes.SteelBlue : Brushes.Gray)
        : State.Agent is null ? Brushes.Orange : Brushes.LimeGreen;

    public string PowerOnText => InStandby ? "この仮想マシンを再開（スタンバイの続きから）" : "この仮想マシンをパワーオン";

    public string AgentText => State.Agent is { } a ? $"接続中 — {AgentBridge.DescribeAgent(a)}" : State.Running ? "未接続" : "—";

    public string Hardware =>
        $"{Config.Cpu} / {Config.RamMb}MB / VGA {Config.Vga} / {(!Config.Sound ? "音なし" : Config.UsesAc97 ? "AC97" : "SB16")} / NIC {Config.Nic}";

    public string AccelText => Config.PeriodSpeed
        ? $"当時並の速さ（{Presets.PeriodText(Config.Preset)}、TCG）"
          + (Presets.NeedsFastCpuFix(Config) ? $"。Virarth Tools が Windows 95 を直すまでは約 {Presets.UnfixedWin95Ips / 1_000_000} MIPS" : "")
        : Config.Accel == "whpx"
            ? "WHPX（ホストの CPU で直接実行。CPU の型番だけ固定）"
            : $"TCG（CPU もエミュレート）、速度 "
              + (Config.Speed == "off" && Presets.NeedsFastCpuFix(Config)
                  ? $"制限なし（ただし Virarth Tools が Windows 95 を直すまでは約 {Presets.UnfixedWin95Ips / 1_000_000} MIPS）"
                  : SpeedText(Config.Speed));

    public static string SpeedText(string speed) => speed switch
    {
        "auto" => "auto（命令の数で時計を進める）",
        "off" => "制限なし",
        _ when int.TryParse(speed, out var shift) => $"約 {1000 >> shift} MIPS に固定",
        _ => speed,
    };

    string? _missing;

    /// <summary>Missing files the settings name (null: none); rechecked every poll.</summary>
    public string? MissingText => _missing ??= DescribeMissing() ?? "";
    public bool HasMissing => MissingText is { Length: > 0 };

    string? DescribeMissing()
    {
        var missing = VmOps.MissingFiles(Config);
        if (missing.Count == 0) return null;
        return "次のファイルが見当たりません。\n" + string.Join("\n", missing.Select(m => m.Kind switch
        {
            "disk" => $"ハードディスク：{m.Path}（このままでは起動できません）",
            "cd" => $"CD：{m.Path}（空のドライブで起動します）",
            "floppy" => $"フロッピー：{m.Path}（空のドライブで起動します）",
            _ => $"共有フォルダ：{m.Path}（このままでは起動できません）",
        }));
    }

    public void RefreshMissing()
    {
        var now = DescribeMissing() ?? "";
        if (now == _missing) return;
        _missing = now;
        Changed(nameof(MissingText));
        Changed(nameof(HasMissing));
    }

    public string CdText => Config.Cd is null ? "（空）" : Path.GetFileName(Config.Cd);
    public string FloppyText => Config.Floppy is null ? "（空）" : Path.GetFileName(Config.Floppy);
    public string ShareText => Config.Share ?? "（なし）";
    public string Folder => VmStore.VmDir(Config.Name);

    (DateTime When, ImageSource? Image) _screen;

    /// <summary>The screen saved with the standby state, while the VM is in standby or resuming.</summary>
    public ImageSource? StandbyScreen
    {
        get
        {
            if (!InStandby || Running || Suspending) return null;
            var path = Virarth.Standby.ScreenPath(Config.Name);
            var when = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
            if (when != _screen.When) _screen = (when, when == default ? null : Ppm.Load(path));
            return _screen.Image;
        }
    }

    public VerticalAlignment ScreenTextPlace => StandbyScreen is null ? VerticalAlignment.Center : VerticalAlignment.Bottom;

    public string ScreenText =>
        Suspending ? "スタンバイにしています…" :
        Starting ? (InStandby ? "再開中…" : "起動中…") :
        Running ? "実行中\n（画面を表示できるようになるまでお待ちください）" :
        InStandby ? $"スタンバイ中（{Virarth.Standby.Load(Config.Name)?.SavedAt:M/d HH:mm} に保存）\nパワーオンすると、続きから再開します" : "電源オフ";

    public IReadOnlyList<Device> Devices
    {
        get
        {
            var list = new List<Device>
            {
                new("Memory", "メモリ", $"{Config.RamMb} MB"),
                new("Cpu", "CPU", $"{CpuModels.Describe(Config.Cpu)}{(Config.Cores > 1 ? $" ×{Config.Cores} コア" : "")}（{(Config.RunsOnWhpx ? "仮想化" : "エミュレーション")}）"
                                      + (Config.PeriodSpeed ? $"、当時並の速さ {Presets.PeriodText(Config.Preset)}" : "")),
            };
            var disks = VmStore.Disks(Config);
            for (var i = 0; i < disks.Count; i++)
                list.Add(new("Disk", disks.Count > 1 ? $"ハードディスク {i + 1} ({GuiText.DiskBus(i, Config.IdeDiskSlots)})"
                    : $"ハードディスク ({GuiText.DiskBus(i, Config.IdeDiskSlots)})", DiskSize(disks[i]), "disk", DiskBlock(i)));
            if (Config.CdDrive) list.Add(new("Cd", Config.CdDrive2 ? "CD/DVD 1 (IDE)" : "CD/DVD (IDE)", CdText, "cd0", "ide1-cd0"));
            if (Config.CdDrive && Config.CdDrive2) list.Add(new("Cd", "CD/DVD 2 (IDE)", Config.Cd2 is null ? "（空）" : Path.GetFileName(Config.Cd2), "cd1", "ide1-cd1"));
            if (Config.FloppyDrives > 0) list.Add(new("Floppy", "フロッピー (A:)", FloppyText, "fd0", "floppy0"));
            if (Config.FloppyDrives > 1) list.Add(new("Floppy", "フロッピー (B:)", Config.FloppyB is null ? "（空）" : Path.GetFileName(Config.FloppyB), "fd1", "floppy1"));
            for (var i = 0; i < Config.NicCount; i++)
                list.Add(new("Network", Config.NicCount > 1 ? $"ネットワーク {i + 1}" : "ネットワーク", $"{GuiText.NicName(Config.Nic)}（NAT）", $"nic{i}"));
            if (Config.SoundName is { } snd) list.Add(new("Sound", "サウンド", Config.Preset == "win31" ? "Sound Blaster 16 + AdLib" : snd, "sound"));
            list.Add(new("Monitor", "モニタ", (Config.Vga == "cirrus" ? "Cirrus Logic GD5446" : "標準 VGA")
                                        + (Config.Passthrough3d ? "、3D パススルー（試験的）" : "")));
            list.Add(new("Mouse", "マウス", (Config.UsbTablet && Presets.AllowsUsbTablet(Config.Preset) ? "USB タブレット" : "PS/2")
                                         + (Config.MouseIntegration ? "（マウス統合あり）" : "（マウス統合なし）")));
            if (Config.GameController != "off") list.Add(new("Game", "ゲームコントローラー", GuiText.GameControllerName(Config.GameController)));
            if (Config.Share is not null) list.Add(new("Share", "共有フォルダ", $"{Config.Share}（ネットワークドライブ）", "share"));
            if (Config.Printer) list.Add(new("Printer", "プリンタ", $"{PrinterModels.Name(Config.PrinterModel)}（LPT1、印刷したものはファイルになる）", "printer"));
            return list;
        }
    }

    /// <summary>QEMU drive id of the i-th disk (Qemu.AddDisks: IDE first, then SCSI).</summary>
    string DiskBlock(int i)
    {
        (int Bus, int Unit)[] ide = [(0, 0), (0, 1), (1, 1)];
        return i < Config.IdeDiskSlots ? $"ide{ide[i].Bus}-hd{ide[i].Unit}" : $"scsi0-hd{i - Config.IdeDiskSlots}";
    }

    static string DiskSize(string path)
    {
        try { return $"{new FileInfo(path).Length / (1024.0 * 1024 * 1024):0.0} GB 使用"; }
        catch (IOException) { return "—"; }
    }

    public override string ToString() => Name;

    void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
