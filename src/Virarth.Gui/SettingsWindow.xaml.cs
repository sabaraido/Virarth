using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Virarth.Gui;

public sealed record DeviceRow(string Icon, string Name, string Summary, FrameworkElement Panel, string Kind = "", int Index = 0);

public partial class SettingsWindow : Window
{
    public VmConfig Vm { get; }
    bool _loading = true;

    // Device state until OK (VmConfig is only written in Save_Click).
    /// <summary>Path null = new disk of NewGb made at OK.</summary>
    sealed class DiskSlot
    {
        public string? Path;
        public int NewGb;
    }
    readonly List<DiskSlot> _disks = [];
    readonly Dictionary<string, string> _diskSizes = new(StringComparer.OrdinalIgnoreCase);
    int _nets;
    bool _printer;
    int _cds, _floppies;
    readonly (bool In, string Image)[] _cdImg = new (bool, string)[2];
    readonly (bool In, string Image)[] _fd = new (bool, string)[2];
    readonly bool[] _cdOn = [true, true], _fdOn = [true, true];
    readonly bool _running;
    int _diskIndex, _cdIndex, _fdIndex;
    int IdeSlots => _cds >= 2 ? 2 : 3;

    public SettingsWindow(VmConfig vm, bool running = false)
    {
        InitializeComponent();
        Vm = vm;
        _running = running;
        if (running)
        {
            RunningNote.Visibility = Visibility.Visible;
            AddDeviceButton.IsEnabled = false;
        }
        for (var i = 0; i < 2; i++)
        {
            _cdOn[i] = vm.ConnectsAtStart("cd" + i);
            _fdOn[i] = vm.ConnectsAtStart("fd" + i);
        }
        NetConnectBox.IsChecked = vm.ConnectsAtStart("net");
        Title = $"仮想マシン設定 — {vm.Name}";

        RamBox.Text = vm.RamMb.ToString();
        RamSlider.Value = Math.Clamp(vm.RamMb, 16, 2048);
        PresetBox.ItemsSource = GuiText.OsItems;
        PresetBox.SelectedValue = vm.Preset;
        foreach (var c in CpuModels.All)
            CpuBox.Items.Add(new ComboBoxItem { Tag = c.Id, Content = c.Features == "—" ? c.Name : $"{c.Name}（{c.Features}）" });
        if (CpuModels.Find(vm.Cpu) is null) CpuBox.Items.Add(new ComboBoxItem { Tag = vm.Cpu, Content = vm.Cpu });
        CpuBox.SelectedValue = CpuModels.Find(vm.Cpu)?.Id ?? vm.Cpu;
        CoresBox.SelectedValue = vm.Cores is 2 or 4 ? vm.Cores.ToString() : "1";
        (vm.PeriodSpeed ? CpuSpeedPeriod : CpuSpeedNormal).IsChecked = true;
        (vm.Accel == "whpx" ? AccelWhpx : AccelTcg).IsChecked = true;
        ApplyPreset();
        if (SpeedBox.Items.Cast<ComboBoxItem>().All(i => (string)i.Tag != vm.Speed))
            SpeedBox.Items.Add(new ComboBoxItem { Tag = vm.Speed, Content = VmItem.SpeedText(vm.Speed) });
        SpeedBox.SelectedValue = vm.Speed;
        _cds = !vm.CdDrive ? 0 : vm.CdDrive2 ? 2 : 1;
        _cdImg[0] = (vm.Cd is not null, vm.Cd ?? "");
        _cdImg[1] = (vm.Cd2 is not null, vm.Cd2 ?? "");
        ShowCd(0);
        _floppies = Math.Clamp(vm.FloppyDrives, 0, 2);
        _fd[0] = (vm.Floppy is not null, vm.Floppy ?? "");
        _fd[1] = (vm.FloppyB is not null, vm.FloppyB ?? "");
        ShowFloppy(0);
        _nets = vm.NicCount;
        _printer = vm.Printer;
        foreach (var d in VmStore.Disks(vm)) _disks.Add(new DiskSlot { Path = d });
        PrinterFolderText.Text = PrinterSpool.Folder(vm.Name);
        (PrinterModels.Normalize(vm.PrinterModel) switch { PrinterModels.Dot => PrinterDot, PrinterModels.Text => PrinterText, _ => PrinterPs }).IsChecked = true;
        (vm.PrintOutput switch { "png" => OutPng, "both" => OutBoth, "none" => OutNone, _ => OutPdf }).IsChecked = true;
        SoundBox.IsChecked = vm.Sound;
        (vm.UsesAc97 ? SoundAc97 : SoundSb16).IsChecked = true;
        SoundSb16.IsEnabled = vm.Sound;
        SoundAc97.IsEnabled = vm.Sound && Presets.AllowsAc97(vm.Preset);
        SoundHint.Text = !Presets.AllowsAc97(vm.Preset)
            ? "Windows 3.1 は Sound Blaster 16 だけです（AC97 は PCI の機器です）。DOS のゲーム用の AdLib も一緒につながります。"
            : "AC97 のドライバは Windows に付いていません（Windows XP からは付属）。Windows 95・98・Me・NT 4.0・2000 では、Realtek などのドライバを自分で入れてください。変えると、ゲストからは別のサウンドカードに見えます。";
        (vm.UsbTablet && Presets.AllowsUsbTablet(vm.Preset) ? MouseTablet : MousePs2).IsChecked = true;
        MouseIntegrationBox.IsChecked = vm.MouseIntegration;
        UpdateMouseHint();
        (vm.GameController switch { "pad" => GamePad, "stick" => GameStick, "sidewinder" => GameSideWinder, "3dpro" => Game3dPro, _ => GameOff }).IsChecked = true;
        (vm.Vga == "std" ? VgaStd : VgaCirrus).IsChecked = true;
        Use3dfxBox.IsChecked = vm.Passthrough3d;
        ShareBox.IsChecked = vm.Share is not null;
        ShareFolderBox.Text = vm.Share ?? "";

        NameText.Text = vm.Name;
        FolderText.Text = VmStore.VmDir(vm.Name);
        NicText.Text = GuiText.NicName(Presets.Find(vm.Preset) is { } preset && vm.Nic == "" ? preset.Nic : vm.Nic);

        _loading = false;
        UpdateRamNote();
        RefreshDevices();
        DeviceList.SelectedIndex = 0;
        Loaded += async (_, _) => await LoadToolsOptions();
        Loaded += async (_, _) => await LoadDiskSizes();
    }

    async Task LoadDiskSizes()
    {
        foreach (var path in _disks.Select(d => d.Path).OfType<string>().ToList())
            await LoadDiskSize(path);
    }

    async Task LoadDiskSize(string path)
    {
        if (_diskSizes.ContainsKey(path)) return;
        var bytes = await Task.Run(() => VmOps.DiskVirtualSizeOf(path));
        _diskSizes[path] = bytes is { } b ? (b >= 1L << 30 ? $"{b / (double)(1L << 30):0.#} GB" : $"{b >> 20} MB") : "";
        RefreshDevices();
    }

    string DiskSizeOf(DiskSlot d) => d.Path is null ? $"{d.NewGb} GB" : _diskSizes.GetValueOrDefault(d.Path, "");


    Dictionary<string, bool>? _toolsOptions;

    public List<(string Option, bool On)> ToolsChanges { get; } = [];

    CheckBox[] ToolsBoxes => [ToolsMouse, ToolsClip, ToolsTime, ToolsIdle];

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
        ToolsIdle.IsEnabled = preset is not ("nt4" or "win2000" or "winxp");     // VIRHLT.VXD is Windows 9x only
        // Mouse: 9x via vmmouse, NT 4.0 via the agent; 2000/XP have a USB tablet.
        ToolsMouse.IsEnabled = preset is not ("win2000" or "winxp");
        ToolsD3D.Text = _toolsOptions.GetValueOrDefault("d3d")
            ? "DirectX 8・9 と OpenGL：システム全体で有効（ファイルをコピーしなくても、ホストの GPU で描く）。やめるときは、ゲストで Tools の CD を開いてチェックを外す。"
            : "DirectX 8・9 と OpenGL：ゲームのフォルダにコピーしたときだけ（3D パススルーの VM なら、ゲストで Tools の CD を開いてシステム全体で有効にできる）。";
        var hello = VmOps.State(name).Agent;
        var release = hello is not null ? AgentBridge.ReleaseOf(hello) : AgentBridge.ToolsRelease;
        ToolsStatus.Text = hello is null || !AgentBridge.Outdated(hello)
            ? $"Virarth Tools {release} がつながっています。"
            : $"Virarth Tools {release} がつながっています（新しいものがあります：「仮想マシン」→「Virarth Tools をインストール」で入れ直す）。";
        ToolsPanel.IsEnabled = true;
    }


    void RefreshDevices()
    {
        var selected = DeviceList.SelectedItem as DeviceRow;
        var rows = new List<DeviceRow>
        {
            new("Memory", "メモリ", int.TryParse(RamBox.Text, out var ram) ? GuiText.Mb(ram) : RamBox.Text, MemoryPanel),
            new("Cpu", "CPU", CpuModels.Describe(SelectedCpu) + (SelectedCores > 1 ? $"（{SelectedCores} コア）" : ""), CpuPanel),
            new("Speed", "速さ", (CpuSpeedPeriod.IsChecked == true ? "当時並" : "ノーマル")
                + (AccelWhpx.IsChecked == true && CpuSpeedPeriod.IsChecked != true ? "・仮想化" : "・エミュレーション"), SpeedPanel),
        };
        for (var i = 0; i < _disks.Count; i++)
            rows.Add(new("Disk", _disks.Count > 1 ? $"ハードディスク {i + 1}" : "ハードディスク",
                (DiskSizeOf(_disks[i]) is { Length: > 0 } size ? size + "・" : "") + (i < IdeSlots ? "IDE" : "SCSI"), DiskPanel, "disk", i));
        for (var i = 0; i < _cds; i++)
            rows.Add(new("Cd", _cds > 1 ? $"CD/DVD {i + 1}" : "CD/DVD",
                _cdImg[i].In && _cdImg[i].Image.Trim().Length > 0 ? Path.GetFileName(_cdImg[i].Image.Trim()) : "空", CdPanel, "cd", i));
        for (var i = 0; i < _floppies; i++)
            rows.Add(new("Floppy", i == 0 ? "フロッピー（A:）" : "フロッピー（B:）",
                _fd[i].In && _fd[i].Image.Trim().Length > 0 ? Path.GetFileName(_fd[i].Image.Trim()) : "空", FloppyPanel, "floppy", i));
        for (var i = 0; i < _nets; i++)
            rows.Add(new("Network", _nets > 1 ? $"ネットワーク {i + 1}" : "ネットワーク", NicText.Text + "・NAT", NetPanel, "net", i));
        if (SoundBox.IsChecked == true) rows.Add(new("Sound", "サウンド", SoundAc97.IsChecked == true ? "AC97" : "Sound Blaster 16", SoundPanel, "sound"));
        rows.Add(new("Mouse", "マウス", (MouseTablet.IsChecked == true ? "USB タブレット" : "PS/2")
            + (MouseIntegrationBox.IsChecked == true ? "・統合あり" : "・統合なし"), MousePanel));
        if (GameOff.IsChecked != true)
            rows.Add(new("Game", "ゲームコントローラー", GamePad.IsChecked == true ? "ゲームパッド" : GameStick.IsChecked == true ? "ジョイスティック"
                : GameSideWinder.IsChecked == true ? "SideWinder" : "SideWinder 3D Pro", GamePanel, "game"));
        rows.Add(new("Monitor", "モニタ", (VgaStd.IsChecked == true ? "標準 VGA" : "Cirrus Logic") + (Use3dfxBox.IsChecked == true ? " + 3D" : ""), DisplayPanel));
        if (ShareBox.IsChecked == true)
            rows.Add(new("Share", "共有フォルダ", Path.GetFileName(ShareFolderBox.Text.Trim().TrimEnd('\\')) is { Length: > 0 } dir ? dir : ShareFolderBox.Text.Trim(),
                SharePanel, "share"));
        if (_printer) rows.Add(new("Printer", "プリンタ", PrinterDot.IsChecked == true ? "ドット（LPT1）" : PrinterText.IsChecked == true ? "テキストのみ（LPT1）" : "カラー PostScript（LPT1）", PrinterPanel, "printer"));
        _refreshing = true;
        DeviceList.ItemsSource = rows;
        DeviceList.SelectedItem = rows.FirstOrDefault(r => selected is not null && r.Panel == selected.Panel && r.Index == selected.Index)
                                  ?? rows.FirstOrDefault(r => selected is not null && r.Panel == selected.Panel) ?? rows[0];
        _refreshing = false;
        ShowSelected();
        CpuNote.Text = CpuProblem() ?? (SelectedCpu != Vm.Cpu
            ? "CPU を変えると、次の起動で Windows が新しいハードウェアを探し直すことがあります（たいていはそのまま起動します）。"
            : "");
    }

    bool _refreshing;

    string SelectedCpu => CpuBox.SelectedValue as string ?? Vm.Cpu;
    int SelectedCores => int.TryParse(CoresBox.SelectedValue as string, out var n) ? n : Vm.Cores;

    string Preset => PresetBox.SelectedValue as string ?? Vm.Preset;

    void PresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplyPreset();
        Accel_Changed(sender, e);
    }

    void ApplyPreset()
    {
        var min = CpuModels.MinGeneration(Preset);
        foreach (ComboBoxItem item in CpuBox.Items)
            if (CpuModels.Find((string)item.Tag) is { } c) item.IsEnabled = c.Generation >= min;   // shown, but can't be picked
        if (CpuModels.Find(SelectedCpu) is { } cpu && cpu.Generation < min && Presets.Find(Preset) is { } p)
            CpuBox.SelectedValue = p.Cpu;
        var period = Presets.AllowsPeriod(Preset);
        CpuSpeedPeriod.IsEnabled = period;
        UpdateMouseHint();
        if (!period && CpuSpeedPeriod.IsChecked == true) CpuSpeedNormal.IsChecked = true;
        CpuSpeedPeriod.Content = period ? $"当時並 — {Presets.PeriodText(Preset)}" : "当時並 — Windows XP にはありません";
        CpuSpeedNote.Text = period ? Presets.PeriodNote(Preset)
            : "XP 後期の PC（Core 2 Duo）の速さは、エミュレーションでは出せません。";

        // WHPX: recommended for NT, unsupported for DOS / 3.1 / 9x.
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

    string? CpuProblem()
    {
        if (CpuModels.Find(SelectedCpu) is not { } cpu) return null;   // hand-edited vm.json
        if (cpu.Generation < CpuModels.MinGeneration(Preset))
            return $"{GuiText.OsName(Preset)} には Pentium 以上が必要です。";
        if (AccelWhpx.IsChecked == true && CpuSpeedPeriod.IsChecked != true && CpuModels.HostVendor() is { } host && host != cpu.Vendor)
            return $"仮想化（WHPX）ではホストの CPU（{host}）がそのまま動くので、同じメーカーの CPU を選ぶか、「速さ」でエミュレーションにしてください。";
        return null;
    }

    void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshing) ShowSelected();
    }

    void ShowSelected()
    {
        if (DeviceList.SelectedItem is not DeviceRow row) return;
        foreach (var panel in new FrameworkElement[] { MemoryPanel, CpuPanel, SpeedPanel, DiskPanel, CdPanel, FloppyPanel, NetPanel, SoundPanel, MousePanel, GamePanel, DisplayPanel, SharePanel, PrinterPanel })
            panel.Visibility = panel == row.Panel ? Visibility.Visible : Visibility.Collapsed;
        RemoveDeviceButton.IsEnabled = row.Kind.Length > 0 && !_running;
        if (row.Kind == "disk") ShowDisk(row.Index);
        if (row.Kind == "floppy" && row.Index != _fdIndex) ShowFloppy(row.Index);
        if (row.Kind == "cd" && row.Index != _cdIndex) ShowCd(row.Index);
    }

    void ShowDisk(int i)
    {
        _diskIndex = i;
        var d = _disks[i];
        DiskTitle.Text = _disks.Count > 1 ? $"ハードディスク {i + 1}" : "ハードディスク";
        DiskLead.Text = i == 0 ? "Windows が起動するディスクです。" : "データ用のディスクです。";
        DiskSizeText.Text = DiskSizeOf(d) is { Length: > 0 } size ? size : d.Path is null ? "" : "調べています…";
        DiskFormatText.Text = d.Path is null ? "Virarth ディスク（.vrd、OK で作ります）" : VmStore.FormatOf(d.Path) switch
        {
            "qcow2" => "QEMU ディスク（.qcow2）",
            "raw" => "ディスク イメージ（そのままの形）",
            _ => "Virarth ディスク（.vrd）",
        };
        DiskBusText.Text = GuiText.DiskBus(i, IdeSlots);
        DiskPathText.Text = d.Path ?? "（OK を押すと、VM のフォルダに作ります）";
        DiskPathText.ToolTip = DiskPathText.Text;
    }

    void ShowCd(int i)
    {
        var was = _loading;
        _loading = true;
        _cdIndex = i;
        CdTitle.Text = _cds > 1 ? $"CD/DVD {i + 1}" : "CD/DVD";
        (_cdImg[i].In ? CdIso : CdEmpty).IsChecked = true;
        IsoBox.Text = _cdImg[i].Image;
        CdConnectBox.IsChecked = _cdOn[i];
        _loading = was;
    }

    void ShowFloppy(int i)
    {
        var was = _loading;
        _loading = true;
        _fdIndex = i;
        FloppyTitle.Text = i == 0 ? "フロッピー（A:）" : "フロッピー（B:）";
        (_fd[i].In ? FloppyImage : FloppyEmpty).IsChecked = true;
        FloppyBox.Text = _fd[i].Image;
        FloppyConnectBox.IsChecked = _fdOn[i];
        _loading = was;
    }

    void Field_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading && (sender == FloppyEmpty || sender == FloppyImage || sender == FloppyBox))
            _fd[_fdIndex] = (FloppyImage.IsChecked == true, FloppyBox.Text);
        if (!_loading && (sender == CdEmpty || sender == CdIso || sender == IsoBox))
            _cdImg[_cdIndex] = (CdIso.IsChecked == true, IsoBox.Text);
        if (!_loading && sender == CdConnectBox) _cdOn[_cdIndex] = CdConnectBox.IsChecked == true;
        if (!_loading && sender == FloppyConnectBox) _fdOn[_fdIndex] = FloppyConnectBox.IsChecked == true;
        if (sender == SoundBox)
        {
            SoundSb16.IsEnabled = SoundBox.IsChecked == true;
            SoundAc97.IsEnabled = SoundBox.IsChecked == true && Presets.AllowsAc97(Vm.Preset);
        }
        if (!_loading) RefreshDevices();
    }

    void UpdateMouseHint()
    {
        var allowed = Presets.AllowsUsbTablet(Preset);
        MouseTablet.IsEnabled = allowed;
        if (!allowed && MouseTablet.IsChecked == true) MousePs2.IsChecked = true;
        MouseTabletHint.Text = !allowed
            ? "MS-DOS・Windows 3.1・Windows NT 4.0 には USB のドライバがないので、PS/2 だけです。"
            : !Presets.RecommendsUsbTablet(Preset)
                ? "Windows 95・98・Me では非推奨です。PS/2 のままでも、マウス統合はオン・オフできます（Virarth Tools の vmmouse）。"
                : "Windows 2000・XP は USB タブレットがおすすめです。";
    }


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

    void UpdateRamNote()
    {
        if (!int.TryParse(RamBox.Text, out var mb)) { RamNote.Text = "数字（MB）で入れてください。"; return; }
        var (text, warn) = mb is < 16 or > 2048 ? ("16〜2048 MB の間にしてください。", true) : GuiText.RamHint(Preset, mb);
        RamNote.Text = text;
        RamNote.Foreground = (System.Windows.Media.Brush)FindResource(warn ? "WarnBrush" : "Muted");
    }

    void Accel_Changed(object sender, RoutedEventArgs e)
    {
        // The clock setting only matters on TCG at normal speed.
        SpeedBox.IsEnabled = AccelWhpx.IsChecked != true && CpuSpeedPeriod.IsChecked != true;
        // WHPX is unsupported for DOS/3.1/9x and TCG not recommended for NT 4.0/2000 (warning only).
        var onWhpx = AccelWhpx.IsChecked == true && CpuSpeedPeriod.IsChecked != true;
        var whpxWhy = onWhpx ? VmOps.WhpxNotRecommended(Preset) : null;
        var why = whpxWhy ?? (onWhpx ? null : VmOps.TcgNotRecommended(Preset));
        AccelWarning.Visibility = why is null ? Visibility.Collapsed : Visibility.Visible;
        AccelWarning.Text = why is null ? "" : "⚠ " + why;
        AccelWhpxHint.Visibility = whpxWhy is null ? Visibility.Visible : Visibility.Collapsed;
        if (!_loading) RefreshDevices();
    }

    void Use3dfxBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading) RefreshDevices();
    }

    void BrowseIso_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "CD イメージ (*.iso;*.cue;*.bin)|*.iso;*.cue;*.bin|すべてのファイル|*.*", Title = "CD に入れる ISO", InitialDirectory = Vm.ImageFolder(true) };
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
            InitialDirectory = Vm.ImageFolder(false),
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


    void AddDevice_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = AddDeviceButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        void Item(string header, bool enabled, Action add, string? why = null)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, ToolTip = enabled ? null : why };
            ToolTipService.SetShowOnDisabled(item, true);
            item.Click += (_, _) => add();
            menu.Items.Add(item);
        }
        var disksFull = _disks.Count >= VmConfig.MaxDisks;
        Item("ハードディスク（新しく作る）…", !disksFull, AddNewDisk, $"ハードディスクは {VmConfig.MaxDisks} 台までです。");
        Item("ハードディスク（あるファイルを使う）…", !disksFull, AddDiskFile, $"ハードディスクは {VmConfig.MaxDisks} 台までです。");
        Item("CD/DVD ドライブ", _cds < 2, () =>
        {
            if (_cds == 1 && _disks.Count >= 3 && MessageBox.Show(this,
                    "2 台目の CD/DVD ドライブは IDE のセカンダリ スレーブにつながります。そこにある 3 台目のハードディスクは SCSI に移り、SCSI のドライバを入れるまで Windows から見えなくなります（2000・XP は自動。95・98・Me は新しいハードウェアとして入る。NT 4.0 は CD から手で入れる）。追加しますか？",
                    "CD/DVD ドライブ", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            _cds++;
            _cdImg[_cds - 1] = (false, "");
            Select("cd", _cds - 1);
        }, "CD/DVD ドライブは 2 台までです。");
        Item("フロッピー ドライブ", _floppies < 2, () => { _floppies++; _fd[_floppies - 1] = (false, ""); Select("floppy", _floppies - 1); },
             "フロッピー ドライブは 2 台（A: と B:）までです。");
        Item("ネットワーク アダプター", _nets < VmConfig.MaxNetworkAdapters, () => { _nets++; Select("net", _nets - 1); },
             $"ネットワーク アダプターは {VmConfig.MaxNetworkAdapters} 枚までです。");
        Item("サウンドカード", SoundBox.IsChecked != true, () => { SoundBox.IsChecked = true; Select("sound"); }, "サウンドカードは 1 枚までです。");
        Item("ゲームコントローラー", GameOff.IsChecked == true, () => { GamePad.IsChecked = true; Select("game"); }, "ゲームコントローラーは 1 台までです。");
        Item("共有フォルダ…", ShareBox.IsChecked != true, () =>
        {
            var dlg = new OpenFolderDialog { Title = "ゲストと共有するフォルダ" };
            if (dlg.ShowDialog(this) != true) return;
            ShareFolderBox.Text = dlg.FolderName;
            ShareBox.IsChecked = true;
            Select("share");
        }, "共有フォルダは 1 つまでです。");
        Item("プリンタ", !_printer, () => { _printer = true; Select("printer"); }, "プリンタは 1 台までです。");
        menu.IsOpen = true;
    }

    void Select(string kind, int index = 0)
    {
        RefreshDevices();
        if (DeviceList.ItemsSource is IEnumerable<DeviceRow> rows && rows.FirstOrDefault(r => r.Kind == kind && r.Index == index) is { } row)
            DeviceList.SelectedItem = row;
    }

    void AddNewDisk()
    {
        var size = AskDiskSize();
        if (size is null) return;
        _disks.Add(new DiskSlot { NewGb = size.Value });
        Select("disk", _disks.Count - 1);
    }

    void AddDiskFile()
    {
        if (PickDiskFile() is not { } path) return;
        _disks.Add(new DiskSlot { Path = path });
        Select("disk", _disks.Count - 1);
        _ = LoadDiskSize(path);
    }

    void ChangeDiskFile_Click(object sender, RoutedEventArgs e)
    {
        if (_diskIndex >= _disks.Count || PickDiskFile() is not { } path) return;
        _disks[_diskIndex] = new DiskSlot { Path = path };
        RefreshDevices();
        _ = LoadDiskSize(path);
    }

    string? PickDiskFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "ハードディスクにするファイル",
            Filter = "ディスク (*.vrd;*.qcow2;*.img;*.ima)|*.vrd;*.qcow2;*.img;*.ima|すべてのファイル|*.*",
            InitialDirectory = VmStore.VmDir(Vm.Name),
        };
        if (dlg.ShowDialog(this) != true) return null;
        var path = Path.GetFullPath(dlg.FileName);
        if (_disks.Any(d => d.Path is { } p && string.Equals(Path.GetFullPath(p), path, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "そのファイルは、この VM のハードディスクにもうなっています。", "ハードディスク", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        return path;
    }

    int? AskDiskSize()
    {
        var box = new TextBox { Text = "8", Width = 80, Padding = new Thickness(2), Margin = new Thickness(0, 0, 6, 0) };
        var ok = new Button { Content = "作る", IsDefault = true, Padding = new Thickness(14, 3, 14, 3), Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, Padding = new Thickness(14, 3, 14, 3) };
        var w = new Window
        {
            Title = "新しいハードディスク", Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Children =
                {
                    new TextBlock { Text = "容量（GB、1〜2048）。使った分だけホストのディスクを使います。", Margin = new Thickness(0, 0, 0, 8) },
                    new StackPanel { Orientation = Orientation.Horizontal, Children = { box, new TextBlock { Text = "GB", VerticalAlignment = VerticalAlignment.Center } } },
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Children = { ok, cancel } },
                },
            },
        };
        int? result = null;
        ok.Click += (_, _) =>
        {
            if (int.TryParse(box.Text.Trim(), out var gb) && gb is >= 1 and <= 2048) { result = gb; w.DialogResult = true; }
            else MessageBox.Show(w, "1〜2048 の数字で入れてください。", "新しいハードディスク", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        w.ShowDialog();
        return result;
    }

    void RemoveDevice_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceRow row) return;
        switch (row.Kind)
        {
            case "disk":
                if (row.Index == 0 && _disks.Count > 1 && MessageBox.Show(this,
                        "1 台目のディスクは Windows が起動するディスクです。削除すると、2 台目が 1 台目になります。削除しますか？（ファイルは消えません）",
                        "ハードディスク", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                _disks.RemoveAt(row.Index);
                break;
            case "cd":
                if (row.Index == 0) (_cdImg[0], _cdOn[0]) = (_cdImg[1], _cdOn[1]);
                (_cdImg[_cds - 1], _cdOn[_cds - 1]) = ((false, ""), true);
                _cds--;
                ShowCd(0);
                break;
            case "floppy":
                if (row.Index == 0) (_fd[0], _fdOn[0]) = (_fd[1], _fdOn[1]);
                (_fd[_floppies - 1], _fdOn[_floppies - 1]) = ((false, ""), true);
                _floppies--;
                ShowFloppy(0);
                break;
            case "net": _nets--; break;
            case "sound": SoundBox.IsChecked = false; break;
            case "game": GameOff.IsChecked = true; break;
            case "share": ShareBox.IsChecked = false; break;
            case "printer": _printer = false; break;
            default: return;
        }
        RefreshDevices();
    }

    void OpenPrinterFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = PrinterSpool.Folder(Vm.Name);
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(RamBox.Text, out var ram)) throw new VirarthException("メモリは数字（MB）で入力してください。");
        var cds = new string?[2];
        for (var i = 0; i < _cds; i++)
        {
            var image = _cdImg[i].Image.Trim();
            if (_cdImg[i].In && !File.Exists(image)) throw new VirarthException($"CD のイメージが見つかりません: {image}");
            cds[i] = _cdImg[i].In ? Path.GetFullPath(image) : null;
        }
        var floppies = new string?[2];
        for (var i = 0; i < _floppies; i++)
        {
            var image = _fd[i].Image.Trim();
            if (_fd[i].In && !File.Exists(image)) throw new VirarthException($"フロッピーのイメージが見つかりません: {image}");
            floppies[i] = _fd[i].In ? Path.GetFullPath(image) : null;
        }
        foreach (var d in _disks)
            if (d.Path is { } p && !File.Exists(p)) throw new VirarthException($"ハードディスクのファイルが見つかりません: {p}");
        var share = ShareFolderBox.Text.Trim();
        if (ShareBox.IsChecked == true && !Directory.Exists(share)) throw new VirarthException($"フォルダが見つかりません: {share}");

        if (CpuProblem() is { } cpuProblem) throw new VirarthException(cpuProblem);

        Vm.RamMb = VmOps.CheckRam(ram);
        Vm.Cpu = SelectedCpu;   // before the preset: it replaces a CPU too old for the new Windows
        VmOps.ChangePreset(Vm, Preset);
        Vm.Accel = AccelWhpx.IsChecked == true ? "whpx" : "tcg";
        Vm.Speed = VmOps.CheckSpeed((string)SpeedBox.SelectedValue);
        Vm.CpuSpeed = CpuSpeedPeriod.IsChecked == true && Presets.AllowsPeriod(Vm.Preset) ? "period" : "normal";
        Vm.Cores = VmOps.CheckCores(SelectedCores);
        var disks = new List<string>();
        foreach (var d in _disks) disks.Add(d.Path ?? VmOps.CreateExtraDisk(Vm.Name, d.NewGb));
        Vm.Disks = disks.Count == 1 && string.Equals(Path.GetFullPath(disks[0]), Path.GetFullPath(VmStore.DiskPath(Vm.Name)), StringComparison.OrdinalIgnoreCase)
            ? null : disks.Select(d => VmStore.DiskEntry(Vm.Name, d)).ToList();
        Vm.CdDrive = _cds > 0;
        Vm.CdDrive2 = _cds > 1;
        Vm.Cd = cds[0];
        Vm.Cd2 = cds[1];
        Vm.FloppyDrives = _floppies;
        Vm.Floppy = floppies[0];
        Vm.FloppyB = floppies[1];
        for (var i = 0; i < 2; i++)
        {
            Vm.SetConnectsAtStart("cd" + i, i >= _cds || _cdOn[i]);
            Vm.SetConnectsAtStart("fd" + i, i >= _floppies || _fdOn[i]);
        }
        Vm.SetConnectsAtStart("net", _nets == 0 || NetConnectBox.IsChecked == true);
        foreach (var c in cds) if (c is not null) Vm.RecentCds = VmConfig.AddRecent(Vm.RecentCds, c);
        foreach (var f in floppies) if (f is not null) Vm.RecentFloppies = VmConfig.AddRecent(Vm.RecentFloppies, f);
        Vm.Network = _nets > 0;
        Vm.NetworkAdapters = _nets > 1 ? _nets : null;
        Vm.Printer = _printer;
        Vm.PrinterModel = PrinterDot.IsChecked == true ? PrinterModels.Dot : PrinterText.IsChecked == true ? PrinterModels.Text : null;
        Vm.PrintOutput = OutPng.IsChecked == true ? "png" : OutBoth.IsChecked == true ? "both" : OutNone.IsChecked == true ? "none" : null;
        Vm.Sound = SoundBox.IsChecked == true;
        Vm.SoundCard = SoundAc97.IsChecked == true && Presets.AllowsAc97(Vm.Preset) ? "ac97" : "sb16";
        Vm.UsbTablet = MouseTablet.IsChecked == true && Presets.AllowsUsbTablet(Vm.Preset);
        Vm.MouseIntegration = MouseIntegrationBox.IsChecked == true;
        Vm.GameController = GamePad.IsChecked == true ? "pad" : GameStick.IsChecked == true ? "stick"
            : GameSideWinder.IsChecked == true ? "sidewinder" : Game3dPro.IsChecked == true ? "3dpro" : "off";
        ToolsMouse.IsChecked = Vm.MouseIntegration;
        Vm.Vga = VgaStd.IsChecked == true ? "std" : "cirrus";
        Vm.Passthrough3d = Use3dfxBox.IsChecked == true;
        Vm.Share = ShareBox.IsChecked == true && share.Length > 0 ? Path.GetFullPath(share) : null;
        if (_toolsOptions is not null)
            for (var i = 0; i < ToolsBoxes.Length; i++)
                if (ToolsBoxes[i].IsEnabled && ToolsBoxes[i].IsChecked != _toolsOptions.GetValueOrDefault(VmOps.ToolsOptions[i], true))
                    ToolsChanges.Add((VmOps.ToolsOptions[i], ToolsBoxes[i].IsChecked == true));
        DialogResult = true;
    }
}
