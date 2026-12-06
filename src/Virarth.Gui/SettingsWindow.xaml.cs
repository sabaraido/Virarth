using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Virarth.Gui;

/// <summary>One row of the device list on the left of the settings dialog.</summary>
public sealed record DeviceRow(string Icon, string Name, string Summary, FrameworkElement Panel);

/// <summary>VMware-style settings: devices on the left, the selected device's settings on the right.</summary>
public partial class SettingsWindow : Window
{
    public VmConfig Vm { get; }
    bool _loading = true;

    public SettingsWindow(VmConfig vm)
    {
        InitializeComponent();
        Vm = vm;
        Title = $"仮想マシン設定 — {vm.Name}";

        RamBox.Text = vm.RamMb.ToString();
        RamSlider.Value = Math.Clamp(vm.RamMb, 16, 2048);
        PresetBox.ItemsSource = GuiText.OsItems;
        PresetBox.SelectedValue = vm.Preset;
        foreach (var c in CpuModels.All)
            CpuBox.Items.Add(new ComboBoxItem { Tag = c.Id, Content = c.Features == "—" ? c.Name : $"{c.Name}（{c.Features}）" });
        if (CpuModels.Find(vm.Cpu) is null) CpuBox.Items.Add(new ComboBoxItem { Tag = vm.Cpu, Content = vm.Cpu });
        CpuBox.SelectedValue = CpuModels.Find(vm.Cpu)?.Id ?? vm.Cpu;
        (vm.PeriodSpeed ? CpuSpeedPeriod : CpuSpeedNormal).IsChecked = true;
        (vm.Accel == "whpx" ? AccelWhpx : AccelTcg).IsChecked = true;
        ApplyPreset();
        if (SpeedBox.Items.Cast<ComboBoxItem>().All(i => (string)i.Tag != vm.Speed))
            SpeedBox.Items.Add(new ComboBoxItem { Tag = vm.Speed, Content = VmItem.SpeedText(vm.Speed) });
        SpeedBox.SelectedValue = vm.Speed;
        (vm.Cd is null ? CdEmpty : CdIso).IsChecked = true;
        IsoBox.Text = vm.Cd ?? "";
        (vm.Floppy is null ? FloppyEmpty : FloppyImage).IsChecked = true;
        FloppyBox.Text = vm.Floppy ?? "";
        SoundBox.IsChecked = vm.Sound;
        (vm.Vga == "std" ? VgaStd : VgaCirrus).IsChecked = true;
        Use3dfxBox.IsChecked = vm.Passthrough3d;
        ShareBox.IsChecked = vm.Share is not null;
        ShareFolderBox.Text = vm.Share ?? "";

        NameText.Text = vm.Name;
        FolderText.Text = VmStore.VmDir(vm.Name);
        DiskPathText.Text = VmStore.DiskPath(vm.Name);
        DiskPathText.ToolTip = DiskPathText.Text;
        DiskFormatText.Text = VmStore.DiskFormat(vm.Name) == "qcow2" ? "QEMU ディスク（.qcow2）" : "Virarth ディスク（.vrd）";
        NicText.Text = GuiText.NicName(vm.Nic);

        _loading = false;
        UpdateRamNote();
        RefreshDevices();
        DeviceList.SelectedIndex = 0;
        Loaded += async (_, _) => await LoadToolsOptions();
        Loaded += async (_, _) => await LoadDiskSize();
    }



    string _diskSize = "";

    async Task LoadDiskSize()
    {
        var name = Vm.Name;
        var bytes = await Task.Run(() => VmOps.DiskVirtualSize(name));
        _diskSize = bytes is { } b ? (b >= 1L << 30 ? $"{b / (double)(1L << 30):0.#} GB" : $"{b >> 20} MB") : "";
        DiskSizeText.Text = _diskSize.Length > 0 ? _diskSize : "わかりません";
        RefreshDevices();
    }

    // ---- Virarth Tools (options kept in the guest, changed through its agent) ----

    Dictionary<string, bool>? _toolsOptions;

    /// <summary>Options to change in the guest after OK, in VmOps.ToolsOptions' names.</summary>
    public List<(string Option, bool On)> ToolsChanges { get; } = [];

    CheckBox[] ToolsBoxes => [ToolsMouse, ToolsClip, ToolsTime, ToolsIdle];   // in VmOps.ToolsOptions' order

    async Task LoadToolsOptions()
    {
        var name = Vm.Name;
        if (Vm.Preset == "win31")
        {
            ToolsStatus.Text = "Windows 3.1 の Virarth Tools（DOS 用のフロッピー）には、ここで変えられる設定はありません。マウス統合は、DOS で C:\\VIRARTH\\VBMOUSE INTEG OFF で切れます。";
            return;
        }
        try
        {
            _toolsOptions = await Task.Run(() => VmOps.GetToolsOptions(name));
        }
        catch (VirarthException e)
        {
            ToolsStatus.Text = e.Message;
            return;
        }
        if (_toolsOptions is null)
        {
            ToolsStatus.Text = "VM が動いていないか、Virarth Tools がまだつながっていません。";
            return;
        }
        for (var i = 0; i < ToolsBoxes.Length; i++)
            ToolsBoxes[i].IsChecked = _toolsOptions.GetValueOrDefault(VmOps.ToolsOptions[i], true);
        var preset = Presets.Find(Vm.Preset)?.Id;
        ToolsIdle.IsEnabled = preset is not ("nt4" or "win2000");     // VIRHLT.VXD is Windows 9x only
        // Mouse: 9x through vmmouse, NT 4.0 through the agent (internal agent 16); Windows 2000 has a USB tablet.
        ToolsMouse.IsEnabled = preset != "win2000";
        ToolsD3D.Text = _toolsOptions.GetValueOrDefault("d3d")
            ? "DirectX 8・9 と OpenGL：システム全体で有効（ファイルをコピーしなくても、ホストの GPU で描く）。やめるときは、ゲストで Tools の CD を開いてチェックを外す。"
            : "DirectX 8・9 と OpenGL：ゲームのフォルダにコピーしたときだけ（3D パススルーの VM なら、ゲストで Tools の CD を開いてシステム全体で有効にできる）。";
        ToolsStatus.Text = $"Virarth Tools {AgentBridge.ToolsRelease} がつながっています。";
        ToolsPanel.IsEnabled = true;
    }

    // ---- device list ----

    void RefreshDevices()
    {
        var selected = DeviceList.SelectedIndex;
        var iso = IsoBox.Text.Trim();
        var floppy = FloppyBox.Text.Trim();
        DeviceList.ItemsSource = new[]
        {
            new DeviceRow("🧠", "メモリ", int.TryParse(RamBox.Text, out var ram) ? GuiText.Mb(ram) : RamBox.Text, MemoryPanel),
            new DeviceRow("🔲", "CPU", CpuModels.Describe(SelectedCpu), CpuPanel),
            new DeviceRow("⏱", "速さ", (CpuSpeedPeriod.IsChecked == true ? "当時並" : "ノーマル")
                + (AccelWhpx.IsChecked == true && CpuSpeedPeriod.IsChecked != true ? "・仮想化" : "・エミュレーション"), SpeedPanel),
            new DeviceRow("🗄", "ハードディスク", (_diskSize.Length > 0 ? _diskSize + "・" : "") + "IDE", DiskPanel),
            new DeviceRow("💿", "CD/DVD", CdIso.IsChecked == true && iso.Length > 0 ? Path.GetFileName(iso) : "空", CdPanel),
            new DeviceRow("💾", "フロッピー", FloppyImage.IsChecked == true && floppy.Length > 0 ? Path.GetFileName(floppy) : "空", FloppyPanel),
            new DeviceRow("🌐", "ネットワーク", NicText.Text + "・NAT", NetPanel),
            new DeviceRow("🔊", "サウンド", SoundBox.IsChecked == true ? "Sound Blaster 16" : "なし", SoundPanel),
            new DeviceRow("🖥", "ディスプレイ", (VgaStd.IsChecked == true ? "標準 VGA" : "Cirrus Logic") + (Use3dfxBox.IsChecked == true ? " + 3D" : ""), DisplayPanel),
            new DeviceRow("📁", "共有フォルダ", ShareBox.IsChecked == true && ShareFolderBox.Text.Trim().Length > 0
                ? (Path.GetFileName(ShareFolderBox.Text.Trim().TrimEnd('\\')) is { Length: > 0 } dir ? dir : ShareFolderBox.Text.Trim()) : "なし", SharePanel),
        };
        DeviceList.SelectedIndex = Math.Max(0, selected);
        CpuNote.Text = CpuProblem() ?? (SelectedCpu != Vm.Cpu
            ? "CPU を変えると、次の起動で Windows が新しいハードウェアを探し直すことがあります（たいていはそのまま起動します）。"
            : "");
    }

    string SelectedCpu => CpuBox.SelectedValue as string ?? Vm.Cpu;

    /// <summary>The Windows chosen in the options tab (saved with VmOps.ChangePreset).</summary>
    string Preset => PresetBox.SelectedValue as string ?? Vm.Preset;

    void PresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplyPreset();
        Accel_Changed(sender, e);
    }

    /// <summary>What in the dialog depends on the Windows: the CPUs it installs on, the period speed.</summary>
    void ApplyPreset()
    {
        var min = CpuModels.MinGeneration(Preset);
        foreach (ComboBoxItem item in CpuBox.Items)
            if (CpuModels.Find((string)item.Tag) is { } c) item.IsEnabled = c.Generation >= min;   // shown, but can't be picked
        if (CpuModels.Find(SelectedCpu) is { } cpu && cpu.Generation < min && Presets.Find(Preset) is { } p)
            CpuBox.SelectedValue = p.Cpu;
        CpuSpeedPeriod.Content = $"当時並 — {Presets.PeriodText(Preset)}";
        CpuSpeedNote.Text = Presets.PeriodNote(Preset);

        // WHPX: recommended for NT, unsupported for DOS / 3.1 / 9x (user, 2026-12-05).
        var available = VmOps.WhpxAvailable();
        if (GuiText.WhpxSupported(Preset))
        {
            AccelWhpx.Content = "仮想化（WHPX）— ホストの CPU で直接動かす（速い。おすすめ）";
            AccelWhpxHint.Text = available
                ? "CPU の型番だけはゲストに合わせて見せますが、メーカーはホストの CPU と同じになります。"
                : "この PC では使えません。Windows の機能「Windows ハイパーバイザー プラットフォーム」をオンにすると選べます。";
        }
        else
        {
            AccelWhpx.Content = "仮想化（WHPX）— サポート外";
            AccelWhpxHint.Text = $"{GuiText.OsName(Preset)} では、不具合があっても直しません。エミュレーションで使ってください。";
        }
        AccelWhpx.IsEnabled = available || AccelWhpx.IsChecked == true;
        UpdateRamNote();
    }

    /// <summary>Why the chosen CPU can't be used with this VM, or null.</summary>
    string? CpuProblem()
    {
        if (CpuModels.Find(SelectedCpu) is not { } cpu) return null;   // hand-edited vm.json: left as it is
        if (cpu.Generation < CpuModels.MinGeneration(Preset))
            return $"{GuiText.OsName(Preset)} には Pentium 以上が必要です。";
        if (AccelWhpx.IsChecked == true && CpuSpeedPeriod.IsChecked != true && CpuModels.HostVendor() is { } host && host != cpu.Vendor)
            return $"仮想化（WHPX）ではホストの CPU（{host}）がそのまま動くので、同じメーカーの CPU を選ぶか、「速さ」でエミュレーションにしてください。";
        return null;
    }

    void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceRow row) return;
        foreach (var panel in new FrameworkElement[] { MemoryPanel, CpuPanel, SpeedPanel, DiskPanel, CdPanel, FloppyPanel, NetPanel, SoundPanel, DisplayPanel, SharePanel })
            panel.Visibility = panel == row.Panel ? Visibility.Visible : Visibility.Collapsed;
    }

    void Field_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) RefreshDevices();
    }

    // ---- per-device controls ----

    bool _ramSync;

    void RamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _ramSync) return;
        _ramSync = true;
        RamBox.Text = ((int)RamSlider.Value).ToString();
        _ramSync = false;
    }

    void RamBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        if (!_ramSync && int.TryParse(RamBox.Text, out var mb))
        {
            _ramSync = true;
            RamSlider.Value = Math.Clamp(mb, 16, 2048);
            _ramSync = false;
        }
        UpdateRamNote();
        RefreshDevices();
    }

    /// <summary>The same memory rules as the new-VM wizard (GuiText.RamHint).</summary>
    void UpdateRamNote()
    {
        if (!int.TryParse(RamBox.Text, out var mb)) { RamNote.Text = "数字（MB）で入れてください。"; return; }
        var (text, warn) = mb is < 16 or > 2048 ? ("16〜2048 MB の間にしてください。", true) : GuiText.RamHint(Preset, mb);
        RamNote.Text = text;
        RamNote.Foreground = (System.Windows.Media.Brush)FindResource(warn ? "WarnBrush" : "Muted");
    }

    void Accel_Changed(object sender, RoutedEventArgs e)
    {
        // The clock setting only matters on TCG at normal speed (period speed sets its own).
        SpeedBox.IsEnabled = AccelWhpx.IsChecked != true && CpuSpeedPeriod.IsChecked != true;
        // WHPX still starts these guests, but they are not supported on it (user, 2026-12-05) (shown here only, not at start).
        var why = AccelWhpx.IsChecked == true && CpuSpeedPeriod.IsChecked != true ? VmOps.WhpxNotRecommended(Preset) : null;
        AccelWarning.Visibility = why is null ? Visibility.Collapsed : Visibility.Visible;
        AccelWarning.Text = why is null ? "" : "⚠ " + why;
        AccelWhpxHint.Visibility = why is null ? Visibility.Visible : Visibility.Collapsed;   // the warning says it in full
        if (!_loading) RefreshDevices();
    }

    void Use3dfxBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) RefreshDevices();
    }

    void BrowseIso_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "CD イメージ (*.iso)|*.iso|すべてのファイル|*.*", Title = "CD に入れる ISO" };
        if (dlg.ShowDialog(this) != true) return;
        IsoBox.Text = dlg.FileName;
        CdIso.IsChecked = true;
    }

    void BrowseFloppy_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "フロッピー イメージ (*.img;*.ima;*.vfd;*.flp)|*.img;*.ima;*.vfd;*.flp|すべてのファイル|*.*",
            Title = "フロッピーに入れるイメージ",
        };
        if (dlg.ShowDialog(this) != true) return;
        FloppyBox.Text = dlg.FileName;
        FloppyImage.IsChecked = true;
    }

    void BrowseShare_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "ゲストと共有するフォルダ" };
        if (dlg.ShowDialog(this) != true) return;
        ShareFolderBox.Text = dlg.FolderName;
        ShareBox.IsChecked = true;
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(RamBox.Text, out var ram)) throw new VirarthException("メモリは数字（MB）で入力してください。");
        var iso = IsoBox.Text.Trim();
        if (CdIso.IsChecked == true && !File.Exists(iso)) throw new VirarthException($"ISO が見つかりません: {iso}");
        var floppy = FloppyBox.Text.Trim();
        if (FloppyImage.IsChecked == true && !File.Exists(floppy)) throw new VirarthException($"イメージが見つかりません: {floppy}");
        var share = ShareFolderBox.Text.Trim();
        if (ShareBox.IsChecked == true && !Directory.Exists(share)) throw new VirarthException($"フォルダが見つかりません: {share}");

        if (CpuProblem() is { } cpuProblem) throw new VirarthException(cpuProblem);

        Vm.RamMb = VmOps.CheckRam(ram);
        Vm.Cpu = SelectedCpu;   // before the preset: it only replaces a CPU too old for the new Windows
        VmOps.ChangePreset(Vm, Preset);
        Vm.Accel = AccelWhpx.IsChecked == true ? "whpx" : "tcg";
        Vm.Speed = VmOps.CheckSpeed((string)SpeedBox.SelectedValue);
        Vm.CpuSpeed = CpuSpeedPeriod.IsChecked == true ? "period" : "normal";
        Vm.Cd = CdIso.IsChecked == true ? Path.GetFullPath(iso) : null;
        Vm.Floppy = FloppyImage.IsChecked == true ? Path.GetFullPath(floppy) : null;
        Vm.Sound = SoundBox.IsChecked == true;
        Vm.Vga = VgaStd.IsChecked == true ? "std" : "cirrus";
        Vm.Passthrough3d = Use3dfxBox.IsChecked == true;
        Vm.Share = ShareBox.IsChecked == true ? Path.GetFullPath(share) : null;
        if (_toolsOptions is not null)
            for (var i = 0; i < ToolsBoxes.Length; i++)
                if (ToolsBoxes[i].IsEnabled && ToolsBoxes[i].IsChecked != _toolsOptions.GetValueOrDefault(VmOps.ToolsOptions[i], true))
                    ToolsChanges.Add((VmOps.ToolsOptions[i], ToolsBoxes[i].IsChecked == true));
        DialogResult = true;
    }
}
