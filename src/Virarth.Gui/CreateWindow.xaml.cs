using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace Virarth.Gui;

/// <summary>
/// The new-VM wizard: the OS (cards), the install media (pick or drop an ISO / floppy image), name and hardware
/// (sliders with each OS's limits), then a summary. Creates the VM with VmOps.Create; MainWindow starts it.
/// </summary>
public partial class CreateWindow : Window
{
    public VmConfig? Created { get; private set; }
    public bool StartNow { get; private set; }
    /// <summary>Open the usual VM settings right after creating (before starting, when both are asked for).</summary>
    public bool OpenSettings { get; private set; }
    /// <summary>Where the first boot starts: "floppy" when an install floppy was given, else "cd".</summary>
    public string Boot { get; private set; } = "disk";

    /// <summary>An OS card: the preset plus what the card says about it.</summary>
    public sealed record OsCard(Preset Preset, string Family, string Year, string Title, string Tagline);

    public sealed record StepItem(int Number, string Title, string State);

    static readonly OsCard[] Cards =
    [
        new(Presets.Find("win31")!, "MS-DOS", "1992", GuiText.OsName("win31"), "MS-DOS と一緒に。フロッピーから入れます"),
        new(Presets.Find("win95")!, "Windows 9x", "1995", GuiText.OsName("win95"), "OSR2 がおすすめ"),
        new(Presets.Find("win98")!, "Windows 9x", "1999", GuiText.OsName("win98"), "9x の定番。ゲームにも"),
        new(Presets.Find("winme")!, "Windows 9x", "2000", GuiText.OsName("winme"), "⚠ β 1.0 では非推奨（2.0 で対応予定）"),
        new(Presets.Find("nt4")!, "Windows NT", "1996", GuiText.OsName("nt4"), "NT 系のはじまり"),
        new(Presets.Find("win2000")!, "Windows NT", "2000", GuiText.OsName("win2000"), "安定の NT 系。USB マウスで快適"),
    ];

    static readonly string[] StepTitles = ["OS", "インストールに使うもの", "名前とハードウェア", "確認"];
    static readonly int[] RamSteps = [16, 32, 64, 128, 256, 384, 512, 768, 1024, 2048];
    static readonly string[] DiskSteps = ["500M", "1G", "2G", "4G", "8G", "16G", "32G", "64G", "128G"];

    int _page;
    string? _iso, _floppy;
    bool _nameEdited;

    public CreateWindow()
    {
        InitializeComponent();
        OsList.ItemsSource = Cards;
        OsList.SelectedItem = Cards.First(c => c.Preset.Id == "win98");
        RamSlider.Maximum = RamSteps.Length - 1;
        DiskSlider.Maximum = DiskSteps.Length - 1;
        ShowPage(0);
    }

    Preset Preset => ((OsCard)OsList.SelectedItem).Preset;
    int Ram => RamSteps[(int)RamSlider.Value];
    string Disk => DiskSteps[(int)DiskSlider.Value];

    // ---- pages ----

    void ShowPage(int page)
    {
        _page = page;
        FrameworkElement[] pages = [PageOs, PageMedia, PageHardware, PageSummary];
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = i == page ? Visibility.Visible : Visibility.Collapsed;
        StepList.ItemsSource = StepTitles.Select((t, i) => new StepItem(i + 1, t, i < page ? "Done" : i == page ? "Current" : "Next")).ToList();
        BackButton.Visibility = page == 0 ? Visibility.Hidden : Visibility.Visible;
        NextButton.Content = page == pages.Length - 1 ? "作成" : "次へ";
        if (page == 1) UpdateMedia();
        if (page == 2) { UpdateName(); NameBox.Focus(); NameBox.SelectAll(); }
        if (page == 3) UpdateSummary();
    }

    void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_page > 0) ShowPage(_page - 1);
    }

    void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_page == 2 && NameProblem() is { } problem)
        {
            NameWarn.Text = problem;
            NameWarn.Visibility = Visibility.Visible;
            NameBox.Focus();
            return;
        }
        if (_page < 3) ShowPage(_page + 1);
        else Create();
    }

    // ---- 1. OS ----

    void OsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OsList.SelectedItem is not OsCard card) return;
        var p = card.Preset;
        var accelNote = p.Accel != "whpx" ? null
            : VmOps.WhpxAvailable() ? "仮想化（WHPX。ホストの CPU で直接動かす）で、速く動きます。設定の「速さ」で、あとからエミュレーションにもできます。"
            : "Windows の機能「Windows ハイパーバイザー プラットフォーム」がオフなので、エミュレーションで動きます。オンにすれば、設定の「速さ」で仮想化（WHPX）を選べます。";
        OsNotes.Text = string.Join("\n", p.GuiNotes.Append(accelNote).OfType<string>().Select(n => "・" + n));

        // The OS's recommended hardware (the user can change it on page 3).
        RamSlider.Value = Nearest(RamSteps, p.RamMb);
        DiskSlider.Value = Math.Max(0, Array.IndexOf(DiskSteps, p.DiskSize));
        CpuBox.Items.Clear();
        foreach (var c in CpuModels.All)
            CpuBox.Items.Add(new ComboBoxItem
            {
                Tag = c.Id,
                Content = (c.Features == "—" ? c.Name : $"{c.Name}（{c.Features}）") + (c.Id == p.Cpu ? " — おすすめ" : ""),
                IsEnabled = c.Generation >= CpuModels.MinGeneration(p.Id),   // too old for this Windows
            });
        CpuBox.SelectedValue = p.Cpu;
        AccelHint.Text = accelNote ?? "エミュレーション（CPU も含めてまるごと再現）で動きます。古いソフトに合わせた当時並の速さにもできます（設定の「速さ」）。";
        if (!_nameEdited) NameBox.Text = FreeName(p.Id);
    }

    void OsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (OsList.SelectedItem is not null) ShowPage(1);
    }

    static int Nearest(int[] steps, int value) =>
        Array.IndexOf(steps, steps.MinBy(s => Math.Abs(s - value)));

    // Suggest a free name like win98, win98-2, ...
    static string FreeName(string id)
    {
        var name = id;
        for (var i = 2; VmStore.Exists(name); i++) name = $"{id}-{i}";
        return name;
    }

    bool OnWhpx => Preset.Accel == "whpx" && VmOps.WhpxAvailable();

    // ---- 2. install media ----

    void UpdateMedia()
    {
        MediaLead.Text = Preset.Id switch
        {
            "win31" => "MS-DOS と Windows 3.1 はフロッピーから入れます。MS-DOS の 1 枚目のイメージを選んでください。残りのディスクは、動かしながら「フロッピーにイメージを入れる」で入れ替えます。",
            "win95" => "Windows 95 の CD を選んでください。CD から起動できないものが多いので、そのときは起動ディスク（フロッピー）のイメージも選んでください。",
            _ => $"{((OsCard)OsList.SelectedItem).Title} の CD のイメージを選んでください。CD からそのまま起動して、インストールが始まります。",
        };
        CdText.Text = _iso ?? "入っていません";
        FloppyText.Text = _floppy ?? "入っていません";
        CdClear.Visibility = _iso is null ? Visibility.Collapsed : Visibility.Visible;
        FloppyClear.Visibility = _floppy is null ? Visibility.Collapsed : Visibility.Visible;
        BootText.Text = BootFrom() switch
        {
            "floppy" => "💾 フロッピーから起動します" + (_iso is not null ? "（CD も入れておきます）。" : "。"),
            "cd" => "💿 CD から起動して、インストールを始めます。",
            _ => "何も入れていません。空の仮想マシンだけを作ります（あとから CD やフロッピーを入れて起動できます）。",
        };
    }

    string BootFrom() => _floppy is not null ? "floppy" : _iso is not null ? "cd" : "disk";

    void BrowseIso_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "CD イメージ (*.iso)|*.iso|すべてのファイル|*.*", Title = "インストール CD" };
        if (dlg.ShowDialog(this) == true) { _iso = dlg.FileName; UpdateMedia(); }
    }

    void BrowseFloppy_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "フロッピー イメージ (*.img;*.ima;*.vfd;*.flp)|*.img;*.ima;*.vfd;*.flp|すべてのファイル|*.*",
            Title = "起動フロッピー",
        };
        if (dlg.ShowDialog(this) == true) { _floppy = dlg.FileName; UpdateMedia(); }
    }

    void CdClear_Click(object sender, RoutedEventArgs e) { _iso = null; UpdateMedia(); }
    void FloppyClear_Click(object sender, RoutedEventArgs e) { _floppy = null; UpdateMedia(); }

    static string? DroppedFile(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files && File.Exists(files[0]) ? files[0] : null;

    void Zone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedFile(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        if (sender is Border b && e.Effects != DragDropEffects.None) b.BorderBrush = (Brush)FindResource("Accent");
        e.Handled = true;
    }

    void Zone_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border b) b.BorderBrush = (Brush)FindResource("Line");
    }

    void CdZone_Drop(object sender, DragEventArgs e)
    {
        Zone_DragLeave(sender, e);
        if (DroppedFile(e) is { } f) { _iso = f; UpdateMedia(); }
    }

    void FloppyZone_Drop(object sender, DragEventArgs e)
    {
        Zone_DragLeave(sender, e);
        if (DroppedFile(e) is { } f) { _floppy = f; UpdateMedia(); }
    }

    // ---- 3. name and hardware ----

    void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (NameBox.IsKeyboardFocused) _nameEdited = true;
        NameWarn.Visibility = Visibility.Collapsed;
    }

    void UpdateName()
    {
        if (!_nameEdited) NameBox.Text = FreeName(Preset.Id);
    }

    string? NameProblem()
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0) return "名前を入れてください。";
        if (name.Length > 40 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.'))
            return "この名前は使えません（フォルダの名前になるので、\\ / : * ? \" < > | は使えません。40 文字まで）。";
        if (VmStore.Exists(name)) return $"「{name}」という仮想マシンはもうあります。別の名前にしてください。";
        return null;
    }

    void RamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (RamValue is null || OsList.SelectedItem is null) return;
        RamValue.Text = GuiText.Mb(Ram);
        var (hint, warn) = GuiText.RamHint(Preset.Id, Ram);
        RamHint.Text = hint;
        RamHint.Foreground = (Brush)FindResource(warn ? "WarnBrush" : "Muted");
    }

    void DiskSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DiskValue is null || OsList.SelectedItem is null) return;
        DiskValue.Text = Disk.Replace("M", " MB").Replace("G", " GB");
        var gb = Disk.EndsWith('M') ? 0.5 : double.Parse(Disk.TrimEnd('G'));
        var warn = Preset.Id switch
        {
            "win31" when gb > 2 => "MS-DOS 6.x のパーティションは 2GB までです（500MB ならそのまま扱えます）。",
            "win95" when gb > 2 => "最初の Windows 95（OSR2 でないもの）は 2GB までです。OSR2 なら大丈夫です。",
            "nt4" when gb > 4 => "サービスパックなしのセットアップでは、起動するパーティションを先頭 4GB 以内に作ってください（ディスク自体は大きくても大丈夫です）。",
            _ => null,
        };
        DiskHint.Text = warn is not null ? $"⚠ {warn}" : "使った分だけホストのディスクを使います（最初から全部は取りません）。";
        DiskHint.Foreground = warn is not null ? (Brush)FindResource("WarnBrush") : (Brush)FindResource("Muted");
    }

    // ---- 4. summary ----

    void UpdateSummary()
    {
        var card = (OsCard)OsList.SelectedItem;
        var name = NameBox.Text.Trim();
        var cpu = CpuModels.All.FirstOrDefault(c => c.Id == CpuBox.SelectedValue as string);
        SummaryList.ItemsSource = new List<KeyValuePair<string, string>>
        {
            new("OS", card.Title),
            new("名前", name),
            new("メモリ", RamValue.Text),
            new("ハードディスク", DiskValue.Text),
            new("CPU", cpu?.Name ?? "—"),
            new("動かし方", OnWhpx ? "仮想化（WHPX。ホストの CPU で直接動かす）" : "エミュレーション（CPU も含めてまるごと再現）"),
            new("CD", _iso is null ? "なし" : Path.GetFileName(_iso)),
            new("フロッピー", _floppy is null ? "なし" : Path.GetFileName(_floppy)),
            new("保存先", VmStore.VmDir(name)),
        };
        var boot = BootFrom();
        var canStart = boot != "disk";
        StartBox.IsEnabled = canStart;
        StartBox.IsChecked = canStart;
        StartText.Text = boot switch
        {
            "floppy" => "作成したら、すぐフロッピーから起動してインストールを始める",
            "cd" => "作成したら、すぐ CD から起動してインストールを始める",
            _ => "（CD もフロッピーも入っていないので、作成するだけです）",
        };
    }

    async void Create()
    {
        var name = NameBox.Text.Trim();
        var iso = _iso is null ? null : Path.GetFullPath(_iso);
        var floppy = _floppy is null ? null : Path.GetFullPath(_floppy);
        Cursor = Cursors.Wait;
        IsEnabled = false;
        try
        {
            var (preset, ram, disk, cpu) = (Preset, Ram, Disk, CpuBox.SelectedValue as string);
            var vm = await Task.Run(() => VmOps.Create(name, preset, ram, disk, cpu: cpu));   // off the UI thread
            vm.Cd = iso;
            vm.Floppy = floppy;
            VmStore.Save(vm);
            Created = vm;
            Boot = BootFrom();
            StartNow = StartBox.IsChecked == true && Boot != "disk";
            OpenSettings = SettingsBox.IsChecked == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VirarthException)
        {
            MessageBox.Show(this, ex.Message, "仮想マシンを作れませんでした", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally
        {
            Cursor = null;
            IsEnabled = true;
            NextButton.Content = "作成";
        }
        DialogResult = true;
    }
}
