using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace Virarth.Gui;

public sealed record Device(string Icon, string Name, string Value);

/// <summary>One VM in the list: its saved config plus what it is doing right now.</summary>
public sealed class VmItem(VmConfig config) : INotifyPropertyChanged
{
    VmConfig _config = config;
    VmState _state = VmState.Stopped;
    bool _starting;

    public event PropertyChangedEventHandler? PropertyChanged;

    public VmConfig Config
    {
        get => _config;
        set { _config = value; _missing = null; Changed(""); }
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

    /// <summary>Between clicking Start and the VM answering on its control pipe.</summary>
    public bool Starting
    {
        get => _starting;
        set { _starting = value; Changed(""); }
    }

    public string Name => Config.Name;
    public string PresetName => GuiText.OsName(Config.Preset);
    /// <summary>Virarth Tools' agent has never connected: the VM's page suggests installing them.</summary>
    public bool ToolsMissing => !Config.Installed && State.Agent is null;
    public bool Running => State.Running;
    public bool Stopped => !State.Running && !Starting;
    public bool AgentConnected => State.Agent is not null;

    public string StateText =>
        Starting ? "起動中…" :
        !State.Running ? "停止" :
        State.Agent is null ? "実行中（Virarth Tools 未接続）" : "実行中";

    public Brush StateBrush =>
        Starting ? Brushes.Orange : !State.Running ? Brushes.Gray : State.Agent is null ? Brushes.Orange : Brushes.LimeGreen;

    public string AgentText => State.Agent is { } a ? $"接続中 — {AgentBridge.DescribeAgent(a)}" : State.Running ? "未接続" : "—";

    public string Hardware =>
        $"{Config.Cpu} / {Config.RamMb}MB / VGA {Config.Vga} / {(Config.Sound ? "SB16" : "音なし")} / NIC {Config.Nic}";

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

    /// <summary>The files the settings name that aren't there, for the warning on the VM's page (null: none).
    /// Checked again at every poll (RefreshMissing), since files go away without vm.json changing.</summary>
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

    public string ScreenText =>
        Starting ? "起動中…" :
        Running ? "実行中\n（画面を表示できるようになるまでお待ちください）" : "電源オフ";

    /// <summary>The hardware list on the VM's summary page, as VMware shows it.</summary>
    public IReadOnlyList<Device> Devices =>
    [
        new("🧠", "メモリ", $"{Config.RamMb} MB"),
        new("🔲", "CPU", $"{CpuModels.Describe(Config.Cpu)}（{(Config.RunsOnWhpx ? "仮想化" : "エミュレーション")}）"
                              + (Config.PeriodSpeed ? $"、当時並の速さ {Presets.PeriodText(Config.Preset)}" : "")),
        new("💽", "ハードディスク (IDE)", DiskSize()),
        new("💿", "CD/DVD (IDE)", CdText),
        new("💾", "フロッピー (A:)", FloppyText),
        new("🌐", "ネットワーク", $"{GuiText.NicName(Config.Nic)}（NAT）"),
        new("🔊", "サウンド", !Config.Sound ? "なし" : Config.Preset == "win31" ? "Sound Blaster 16 + AdLib" : "Sound Blaster 16"),
        new("🖥", "ディスプレイ", Config.Vga == "cirrus" ? "Cirrus Logic GD5446" : "標準 VGA"),
        new("🖱", "マウス", Config.UsbTablet ? "USB タブレット（絶対座標）" : "PS/2"),
        new("📁", "共有フォルダ", Config.Share is null ? "なし" : $"{Config.Share}（ネットワークドライブ）"),
        new("✨", "3D パススルー", Config.Passthrough3d ? "qemu-3dfx（Glide / OpenGL / Direct3D、試験的）" : "なし"),
    ];

    string DiskSize()
    {
        try { return $"{new FileInfo(VmStore.DiskPath(Config.Name)).Length / (1024.0 * 1024 * 1024):0.0} GB 使用"; }
        catch (IOException) { return "—"; }
    }

    // What UI Automation (screen readers) reports for the item in the library tree.
    public override string ToString() => Name;

    void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
