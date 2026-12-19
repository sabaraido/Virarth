using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Virarth.Gui;

public sealed class TabEntry : INotifyPropertyChanged
{
    public TabEntry(FrameworkElement page, VmItem? vm)
    {
        Page = page;
        Vm = vm;
        if (vm is not null) vm.PropertyChanged += (_, _) => PropertyChanged?.Invoke(this, new(""));
    }

    public FrameworkElement Page { get; }
    public VmItem? Vm { get; }
    public string Icon => Vm is null ? "Home" : Vm.Running ? "Play" : Vm.InStandby ? "Standby" : "Power";
    public Brush? IconBrush => Vm is null ? null : Vm.Running ? Brushes.ForestGreen : Vm.InStandby ? Brushes.SteelBlue : Brushes.Gray;
    public string Title => Vm?.Name ?? "ホーム";
    public Visibility CloseVisibility => Vm is null ? Visibility.Collapsed : Visibility.Visible;
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow : Window
{
    readonly ObservableCollection<VmItem> _vms = [];
    readonly ObservableCollection<TabEntry> _tabs = [];
    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };
    bool _polling;

    public MainWindow()
    {
        InitializeComponent();
        Devices.MediaChanged += Reload;
        Devices.Status += text => Note(text);
        HomeRelease.Text = GuiText.ReleaseName;
        LibraryRoot.ItemsSource = _vms;
        TabStrip.ItemsSource = _tabs;
        _tabs.Add(new TabEntry(HomePage, null));
        TabStrip.SelectedIndex = 0;
        Reload();
        _poll.Tick += async (_, _) => await PollStates();
        _poll.Start();
        Loaded += async (_, _) =>
        {
            // Started from a hidden/minimized console, Windows passes that show state on.
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            await PollStates();
            foreach (var vm in _vms.Where(v => v.Running)) OpenTab(vm, select: false);
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal && CurrentPage is { } page)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => FitWindowTo(page));
        };
        InputBindings.Add(new KeyBinding(new Command(() => New_Click(this, new())), Key.N, ModifierKeys.Control));
        // Inside the VM's screen ConsoleHost catches this one (FullScreenKey).
        InputBindings.Add(new KeyBinding(new Command(ToggleFullScreen), Key.Enter, ModifierKeys.Control | ModifierKeys.Alt));
        _fsTimer.Tick += (_, _) => UpdateFullScreenBar();
        InputBindings.Add(new KeyBinding(new Command(() => Import_Click(this, new())), Key.O, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new Command(() => { if (CurrentVm is { Suspending: false }) Settings_Click(this, new()); }),
            Key.D, ModifierKeys.Control));
    }

    VmItem? CurrentVm => (TabStrip.SelectedItem as TabEntry)?.Vm ?? Library.SelectedItem as VmItem;

    VmItem Need() => CurrentVm ?? throw new VirarthException("仮想マシンを選んでください。");


    void Reload()
    {
        var configs = VmStore.List().ToList();
        foreach (var gone in _vms.Where(v => configs.All(c => c.Name != v.Name)).ToList()) _vms.Remove(gone);
        foreach (var config in configs)
        {
            if (_vms.FirstOrDefault(v => v.Name == config.Name) is { } item) item.Config = config;
            else _vms.Add(new VmItem(config));
        }
        UpdateCommands();
    }

    readonly HashSet<string> _toldOutdated = [];

    async Task PollStates()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var names = _vms.Select(v => v.Name).ToList();
            var (states, configs) = await Task.Run(() => (names.ToDictionary(n => n, VmOps.State), ConfigsStamp()));
            if (configs != _configsStamp) { _configsStamp = configs; Reload(); }
            foreach (var vm in _vms)
            {
                vm.RefreshStandby();
                // Saving for standby keeps the control pipe busy.
                if (vm.Suspending || !states.TryGetValue(vm.Name, out var s)) continue;
                var started = !vm.Running && s.Running && _polledOnce;
                vm.State = s;
                if (s.Agent is { } hello && AgentBridge.Outdated(hello) && _toldOutdated.Add(vm.Name))
                    Note($"{vm.Name}: ゲストの Virarth Tools が古いです。「Virarth Tools をインストール」で新しいものに入れ替えてください。");
                vm.RefreshMissing();
                if (started && _tabs.All(t => t.Vm != vm)) OpenTab(vm);
            }
            _polledOnce = true;
            // QEMU opens its window a moment after starting.
            foreach (var page in Pages.Children.OfType<VmPage>()) page.Sync();
            CloseWhatStopped();
            UpdateCommands();
        }
        finally { _polling = false; }
    }

    DateTime _configsStamp;
    bool _polledOnce;

    static DateTime ConfigsStamp()
    {
        var dir = Path.Combine(VmStore.Home, "vms");
        return Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*" + Vrx.Extension, SearchOption.AllDirectories).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max()
            : default;
    }

    DateTime _noteUntil;

    void Note(string text)
    {
        StatusText.Text = text;
        _noteUntil = DateTime.UtcNow.AddSeconds(6);
    }

    void UpdateCommands()
    {
        var vm = CurrentVm;
        bool any = vm is not null, stopped = vm?.Stopped == true, running = vm?.Running == true;
        TbPowerOn.IsEnabled = MiPowerOn.IsEnabled = MiPowerOnCd.IsEnabled = MiPowerOnFloppy.IsEnabled = stopped;
        TbShutdown.IsEnabled = MiShutdown.IsEnabled = vm?.AgentConnected == true;
        TbKill.IsEnabled = MiKill.IsEnabled = running && vm?.Suspending != true;
        var noStandby = vm?.StandbyBlocker;
        TbStandby.IsEnabled = MiStandby.IsEnabled = running && vm?.Suspending != true && noStandby is null;
        TbStandby.ToolTip = noStandby ?? "スタンバイ（いまの状態を保存して止め、次のパワーオンで続きから再開する）";
        MiStandby.Header = noStandby is null ? "スタンバイ(_B)" : "スタンバイ(_B)（3D パススルーでは使えません）";
        MiStandby.ToolTip = noStandby;
        MiDiscardStandby.IsEnabled = stopped && vm?.InStandby == true;
        // qemu-img can't open a disk QEMU has open; a standby disk must stay as saved.
        TbSnapshot.IsEnabled = TbSnapshots.IsEnabled = MiSnapshot.IsEnabled = MiSnapshots.IsEnabled = stopped && vm?.InStandby != true;
        TbSettings.IsEnabled = MiSettings.IsEnabled = vm is not null && vm.Suspending != true;
        TbTools.IsEnabled = MiTools.IsEnabled = any;
        MiCd.IsEnabled = MiEject.IsEnabled = MiFloppy.IsEnabled = MiEjectFloppy.IsEnabled = any;
        MiShare.IsEnabled = MiUnshare.IsEnabled = any;

        var page = (TabStrip.SelectedItem as TabEntry)?.Page as VmPage;
        TbCtrlAltDel.IsEnabled = MiCtrlAltDel.IsEnabled = page?.ShowingConsole == true;
        TbFullScreen.IsEnabled = MiFullScreen.IsEnabled = page?.ShowingConsole == true;
        Devices.Show(vm, page);
        if (_fullScreen && page?.ShowingConsole != true) Dispatcher.BeginInvoke(ExitFullScreen);
        if (DateTime.UtcNow < _noteUntil) { }   // a note stays a few seconds
        else StatusText.Text = vm is null ? $"{_vms.Count} 台の仮想マシン" : $"{vm.Name}: {vm.StateText}" + (page?.PointerMode switch
        {
            PointerMode.Absolute => " — マウス統合が有効です。キーボードは画面をクリックすると VM に送られます。",
            PointerMode.Released or PointerMode.Captured when page?.MouseIntegration == false =>
                " — マウス統合がオフです（設定でオンにできます）。" + (page.PointerMode == PointerMode.Captured
                    ? "マウスは VM の中です。Ctrl+Alt で放します。" : "画面をクリックするとマウスとキーボードが VM に送られます。"),
            PointerMode.Released => " — マウス統合がゲスト OS で有効ではありません。画面をクリックするとマウスとキーボードが VM に送られます。",
            PointerMode.Captured => " — マウス統合がゲスト OS で有効ではありません。マウスは VM の中です。Ctrl+Alt で放します。",
            PointerMode.None when page?.ShowingConsole == true => " — VM に接続しています…",
            _ => "",
        });
        if (_closeWindowWhenStopped)
            StatusText.Text = "仮想マシンが止まったら Virarth を閉じます…（止まらないときは、もう一度閉じるとパワーオフできます）";
    }

    void VmMenu_SubmenuOpened(object sender, RoutedEventArgs e) => UpdateCommands();


    void Library_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (Library.SelectedItem is VmItem vm) OpenTab(vm);
        UpdateCommands();
    }

    void Library_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Library.SelectedItem is VmItem vm) OpenTab(vm);
    }


    static VmItem? Clicked(object sender) => (sender as FrameworkElement)?.DataContext as VmItem;

    void LibOpen_Click(object sender, RoutedEventArgs e)
    {
        if (Clicked(sender) is { } vm) OpenTab(vm);
    }

    void LibPowerOn_Click(object sender, RoutedEventArgs e)
    {
        if (Clicked(sender) is { Stopped: true } vm) StartVm(vm);
    }

    void LibSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Clicked(sender) is { Suspending: false } vm) EditSettings(vm);
    }

    void LibExport_Click(object sender, RoutedEventArgs e)
    {
        if (Clicked(sender) is not { } vm) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "設定を書き出す", FileName = vm.Name + Vrx.Extension, Filter = "Virarth の仮想マシン設定 (*.vrx)|*.vrx",
        };
        if (dlg.ShowDialog(this) != true) return;
        try { VmOps.ExportConfig(vm.Name, dlg.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VirarthException)
        {
            MessageBox.Show(this, ex.Message, "設定を書き出す", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void LibDelete_Click(object sender, RoutedEventArgs e)
    {
        if (Clicked(sender) is not { } vm) return;
        if (!vm.Stopped || VmOps.State(vm.Name).Running)
        {
            Note($"{vm.Name}: 動いているので削除できません。止めてから削除してください。");
            return;
        }
        var dir = VmStore.VmDir(vm.Name);
        if (MessageBox.Show(this,
                $"仮想マシン「{vm.Name}」を削除しますか？\n\n"
                + $"フォルダごと（ハードディスク・設定・スナップショット）ごみ箱に移します。\n{dir}\n\n"
                + "ごみ箱から元に戻せます。ただし大きすぎてごみ箱に入らないときは、Windows がそのまま削除してよいか聞いてきます。\n"
                + "CD やフロッピーのイメージ、共有フォルダは、VM のフォルダの外にあれば消えません。",
                "仮想マシンを削除", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        if (_tabs.FirstOrDefault(t => t.Vm == vm) is { } tab) RemoveTab(tab);
        Cursor = Cursors.Wait;
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(dir,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        catch (OperationCanceledException) { }      // the user said no in Windows' own dialog
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"「{vm.Name}」を削除できませんでした。\n\n{ex.Message}", "Virarth",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { Cursor = null; }
        Reload();
        Note(Directory.Exists(dir) ? $"{vm.Name}: 削除しませんでした。" : $"{vm.Name} をごみ箱に移しました。");
    }

    void OpenTab(VmItem vm, bool select = true)
    {
        var tab = _tabs.FirstOrDefault(t => t.Vm == vm);
        if (tab is null)
        {
            var page = new VmPage(vm, this) { Visibility = Visibility.Hidden };
            page.PointerModeChanged += (_, _) => UpdateCommands();
            page.FullScreenKey += (_, _) => { if (CurrentPage == page) ToggleFullScreen(); };
            page.GuestSizeChanged += (_, _) =>
            {
                if (CurrentPage == page) FitWindowTo(page);
                RestoreWhenGameEnds(page);
            };
            Pages.Children.Add(page);
            tab = new TabEntry(page, vm);
            _tabs.Add(tab);
        }
        // Deferred: selecting inside SelectedItemChanged doesn't stick.
        if (select) Dispatcher.BeginInvoke(DispatcherPriority.Background, () => TabStrip.SelectedItem = tab);
    }

    void TabStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TabStrip.SelectedItem is not TabEntry current) { TabStrip.SelectedIndex = 0; return; }
        foreach (var tab in _tabs)
            tab.Page.Visibility = tab == current ? Visibility.Visible : Visibility.Hidden;
        if (current.Page is VmPage page)
        {
            page.Sync();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                page.FocusConsole();
                if (CurrentPage == page) FitWindowTo(page);
            });
        }
        UpdateCommands();
    }

    void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TabEntry { Vm: not null } tab) return;
        if (HasScreen(tab.Vm))
        {
            if (StopVms([tab.Vm], "このタブを閉じる")) _closeWhenStopped.Add(tab.Vm);
            return;
        }
        RemoveTab(tab);
    }

    void RemoveTab(TabEntry tab)
    {
        if (tab.Page is VmPage page)
        {
            page.ReleaseConsole();
            Pages.Children.Remove(page);
        }
        var wasSelected = TabStrip.SelectedItem == tab;
        _tabs.Remove(tab);
        if (wasSelected) TabStrip.SelectedIndex = _tabs.Count - 1;
    }

    // A detached QEMU SDL window freezes when the agent switches mouse mode, so VMs with a screen stop with the GUI.

    readonly HashSet<VmItem> _closeWhenStopped = [];
    bool _closeWindowWhenStopped;

    bool HasScreen(VmItem vm) =>
        vm.Starting || (vm.Running && (Native.FindQemuWindow(vm.Name) != IntPtr.Zero
                                       || Pages.Children.OfType<VmPage>().Any(p => p.Vm == vm && p.ShowingConsole)));

    bool StopVms(IReadOnlyList<VmItem> vms, string what)
    {
        var names = string.Join("、", vms.Select(v => v.Name));
        var noAgent = vms.Where(v => !v.AgentConnected).Select(v => v.Name).ToList();
        var msg = $"{what}と、動いている仮想マシン（{names}）も止めます。\n\n"
                  + "はい：ゲストをシャットダウンしてから閉じる\n"
                  + "いいえ：パワーオフ（強制終了）して閉じる\n"
                  + "キャンセル：閉じない";
        if (noAgent.Count > 0)
            msg += $"\n\n{string.Join("、", noAgent)} は Virarth Tools がつながっていないので、「はい」のときはゲストの中で Windows を終了してください。止まったら閉じます。"
                   + "\n（OS が起動していないときなど、止められないときは「いいえ」でパワーオフしてください。）";
        switch (MessageBox.Show(this, msg, "Virarth", MessageBoxButton.YesNoCancel, MessageBoxImage.Question))
        {
            case MessageBoxResult.Yes:
                foreach (var vm in vms.Where(v => v.AgentConnected)) VmOps.Shutdown(vm.Name);
                return true;
            case MessageBoxResult.No:
                foreach (var vm in vms) VmOps.Kill(vm.Name);
                return true;
            default:
                return false;
        }
    }

    void CloseWhatStopped()
    {
        foreach (var tab in _tabs.Where(t => t.Vm is { Running: false, Starting: false } && _closeWhenStopped.Contains(t.Vm)).ToList())
        {
            _closeWhenStopped.Remove(tab.Vm!);
            RemoveTab(tab);
        }
        if (_closeWindowWhenStopped && !_vms.Any(HasScreen)) Close();
    }

    void Window_Closing(object sender, CancelEventArgs e)
    {
        var running = _vms.Where(HasScreen).ToList();
        if (running.Count > 0)
        {
            e.Cancel = true;
            if (_closeWindowWhenStopped)
            {
                if (MessageBox.Show(this, "仮想マシンが止まるのを待っています。今すぐパワーオフして閉じますか？",
                        "Virarth", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
                    foreach (var vm in running) VmOps.Kill(vm.Name);
            }
            else _closeWindowWhenStopped = StopVms(running, "Virarth を閉じる");
            return;
        }
        foreach (var page in Pages.Children.OfType<VmPage>()) page.ReleaseConsole();
    }


    /// <param name="boot">"disk", or "cd" / "floppy" to boot from install media.</param>
    public async void StartVm(VmItem vm, string boot = "disk")
    {
        OpenTab(vm);
        // Standby resumes; booting another way throws the saved state away.
        var noResume = false;
        if (vm.InStandby && Standby.Load(vm.Name) is { } saved && saved.Boot != boot)
        {
            if (MessageBox.Show(this,
                    $"「{vm.Name}」はスタンバイ中です。{(boot == "cd" ? "CD" : boot == "floppy" ? "フロッピー" : "ハードディスク")}から起動すると、保存した状態を捨てて Windows を最初から起動します。"
                    + "保存していない作業は失われ、電源を切ったのと同じ扱いになります（ScanDisk が走ることがあります）。\n\n捨てて起動しますか？\n"
                    + "（続きから再開するには「パワーオン」を使ってください）",
                    "Virarth", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;
            noResume = true;
        }
        if (!CanStart(vm, boot)) return;
        vm.Starting = true;
        UpdateCommands();
        var page = _tabs.FirstOrDefault(t => t.Vm == vm)?.Page as VmPage;
        if (page is not null && page.ConsoleContainer == IntPtr.Zero)
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        Process process;
        try { process = VmRunner.Start(vm.Name, boot, page?.ConsoleContainer ?? IntPtr.Zero, noResume); }
        catch (VirarthException ex)
        {
            vm.Starting = false;
            UpdateCommands();
            MessageBox.Show(this, ex.Message, "Virarth", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 60 && !process.HasExited; i++)
            {
                if (VmOps.State(vm.Name).Running) break;
                await Task.Delay(500);
            }
            await Dispatcher.InvokeAsync(async () =>
            {
                vm.Starting = false;
                if (process.HasExited && process.ExitCode != 0)
                    MessageBox.Show(this, $"「{vm.Name}」を起動できませんでした。\n\n{VmRunner.LogTail(vm.Name)}",
                        "Virarth", MessageBoxButton.OK, MessageBoxImage.Warning);
                await PollStates();
            });
        });
    }

    /// <summary>A missing disk or boot media stops the start; a missing CD/floppy otherwise just starts empty.</summary>
    bool CanStart(VmItem vm, string boot)
    {
        var config = VmStore.Load(vm.Name);
        var missing = VmOps.MissingFiles(config);
        string? stop = null;
        if (missing.FirstOrDefault(m => m.Kind == "disk") is { } disk)
            stop = $"仮想マシンのハードディスクが見当たりません。\n{disk.Path}";
        else if (boot == "cd" && config.Cd is null)
            stop = "CD に ISO が入っていないので、CD から起動できません。\n「CD に ISO を入れる」で入れてから起動してください。";
        else if (boot == "cd" && missing.Any(m => m.Kind == "cd"))
            stop = $"起動する CD のイメージが見当たりません。\n{config.Cd}\n\n「CD に ISO を入れる」で入れ直してください。";
        else if (boot == "floppy" && config.Floppy is null)
            stop = "フロッピーにイメージが入っていないので、フロッピーから起動できません。";
        else if (boot == "floppy" && missing.Any(m => m.Kind == "floppy"))
            stop = $"起動するフロッピーのイメージが見当たりません。\n{config.Floppy}\n\n「フロッピーにイメージを入れる」で入れ直してください。";
        else if (missing.FirstOrDefault(m => m.Kind == "share") is { } share)
            stop = $"共有フォルダが見当たりません。\n{share.Path}\n\n「共有フォルダを設定」で選び直すか、「共有をやめる」にしてください。";
        if (stop is not null)
        {
            MessageBox.Show(this, $"「{vm.Name}」を起動できません。\n\n{stop}", "Virarth", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        var empty = missing.Where(m => m.Kind is "cd" or "floppy").ToList();
        if (empty.Count > 0)
            Note($"{vm.Name}: 見当たらないので空のドライブで起動します：" + string.Join("、", empty.Select(m => Path.GetFileName(m.Path))));
        return true;
    }

    void CtrlAltDel_Click(object sender, RoutedEventArgs e)
    {
        if ((TabStrip.SelectedItem as TabEntry)?.Page is VmPage page)
        {
            page.SendCtrlAltDel();
            page.FocusConsole();
        }
    }

    void PowerOn_Click(object sender, RoutedEventArgs e) => StartVm(Need());
    void PowerOnCd_Click(object sender, RoutedEventArgs e) => StartVm(Need(), "cd");
    void PowerOnFloppy_Click(object sender, RoutedEventArgs e) => StartVm(Need(), "floppy");

    void Shutdown_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        if (!VmOps.Shutdown(vm.Name))
            Note($"{vm.Name}: Virarth Tools が応答しないので、シャットダウンできませんでした。" + (vm.Config.Preset == "win31"
                ? "DOS のソフトを終わらせて、プロンプト（C:\\>）か Windows 3.1 に戻ってからにしてください。"
                : "ゲストの中で Windows を終了してください。"));
    }

    async void Standby_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        if (!vm.Running || vm.Suspending) return;
        if (vm.StandbyBlocker is { } blocked)
        {
            Note($"{vm.Name}: スタンバイにできません。{blocked}");
            return;
        }
        vm.Suspending = true;
        UpdateCommands();
        string? error = null;
        try { await Task.Run(() => VmOps.Standby(vm.Name)); }
        catch (VirarthException ex) { error = ex.Message; }
        finally { vm.Suspending = false; }
        await PollStates();
        if (error is not null)
            MessageBox.Show(this, $"「{vm.Name}」をスタンバイにできませんでした。仮想マシンはそのまま動いています。\n\n{error}",
                "スタンバイ", MessageBoxButton.OK, MessageBoxImage.Warning);
        else Note($"{vm.Name}: スタンバイにしました。パワーオンすると続きから再開します。");
    }

    void DiscardStandby_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        if (!vm.Stopped || !vm.InStandby) return;
        if (MessageBox.Show(this,
                $"「{vm.Name}」のスタンバイの状態を捨てますか？\n\n次のパワーオンでは、Windows が最初から起動します。保存していない作業は失われ、"
                + "電源を切ったのと同じ扱いになります（ScanDisk が走ることがあります）。元には戻せません。",
                "スタンバイの状態を破棄", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        Standby.Discard(vm.Name);
        vm.RefreshStandby();
        UpdateCommands();
        Note($"{vm.Name}: スタンバイの状態を捨てました。");
    }

    void Kill_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        if (GuiPrefs.ConfirmPowerOff)
        {
            var (ok, dontAsk) = ConfirmDialog.Show(this,
                $"「{vm.Name}」をパワーオフしますか？\n電源コードを抜くのと同じで、保存していない内容は失われ、次の起動で ScanDisk が走ります。", "パワーオフ");
            if (!ok) return;
            if (dontAsk) GuiPrefs.ConfirmPowerOff = false;
        }
        VmOps.Kill(vm.Name);
    }


    void New_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new CreateWindow { Owner = this };
        if (dlg.ShowDialog() != true) return;
        Reload();
        var vm = _vms.First(v => v.Name == dlg.Created!.Name);
        OpenTab(vm);
        if (dlg.OpenSettings)
        {
            EditSettings(vm);
            vm = _vms.First(v => v.Name == dlg.Created!.Name);
        }
        if (dlg.StartNow) StartVm(vm, dlg.Boot);
    }

    void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "仮想マシンを読み込む", Filter = "Virarth の仮想マシン設定 (*.vrx;*.json)|*.vrx;*.json|すべてのファイル|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        OpenConfigFile(dlg.FileName);
    }

    /// <summary>A .vrx opened (double-click, import): the VM it belongs to, else a new VM from it with a copy of the disk
    /// beside it (or an empty one).</summary>
    public async void OpenConfigFile(string path)
    {
        path = Path.GetFullPath(path);
        var own = _vms.FirstOrDefault(v => new[] { VmStore.ConfigPath(v.Name), Path.Combine(VmStore.VmDir(v.Name), "vm.json") }
            .Any(p => string.Equals(path, p, StringComparison.OrdinalIgnoreCase)));
        if (own is not null) { OpenTab(own); return; }
        VmConfig settings;
        try { settings = VmOps.ReadConfig(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VirarthException)
        {
            MessageBox.Show(this, ex is VirarthException
                    ? "Virarth の仮想マシン設定ファイルではありません。仮想マシンのフォルダにある .vrx か、「設定を書き出す」で作ったファイルを選んでください。"
                    : ex.Message, "仮想マシンを読み込む", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var baseName = settings.Name.Trim() is { Length: > 0 } n && n.Length <= 36 && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !n.EndsWith('.')
            ? n : settings.Preset;
        var name = baseName;
        for (var i = 2; VmStore.Exists(name); i++) name = $"{baseName}-{i}";
        var disk = VmOps.DiskBeside(path);
        var size = Presets.Find(settings.Preset)!.DiskSize;

        Cursor = Cursors.Wait;
        IsEnabled = false;
        try { await Task.Run(() => VmOps.Import(settings, name, disk, size)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VirarthException)
        {
            MessageBox.Show(this, ex.Message, "仮想マシンを読み込めませんでした", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally { Cursor = null; IsEnabled = true; }
        Reload();
        OpenTab(_vms.First(v => v.Name == name));
        // GUI policy: dialogs only for data loss or instability.
        Note(disk is null ? $"設定を「{name}」として読み込みました（ハードディスクはなかったので、空のディスクを作りました）。"
                                       : $"「{name}」を読み込みました。");
    }

    public void EditSettings(VmItem vm)
    {
        var before = VmStore.Load(vm.Name);
        var dlg = new SettingsWindow(VmStore.Load(vm.Name), vm.Running) { Owner = this };
        var cd = dlg.Vm.Cd;
        var floppy = dlg.Vm.Floppy;
        var share = dlg.Vm.Share;
        if (dlg.ShowDialog() != true) return;
        // In standby a hardware change discards the saved state (CD/floppy images don't count).
        if (vm.InStandby && Standby.Load(vm.Name) is { } saved)
        {
            var o = new Qemu.StartOptions(null, null, saved.Boot, null, AgentPort: 1, RpcPort: 1);
            if (Standby.Signature(before, o) != Standby.Signature(dlg.Vm, o) && MessageBox.Show(this,
                    $"「{vm.Name}」はスタンバイ中です。この変更をすると、保存した状態は次のパワーオンで捨てられ、Windows が最初から起動します。"
                    + "保存していない作業は失われ、電源を切ったのと同じ扱いになります（ScanDisk が走ることがあります）。\n\n変更を保存しますか？",
                    "Virarth", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;
        }
        var shareKept = vm.Running && dlg.Vm.Share != share;
        if (shareKept) dlg.Vm.Share = share;
        VmStore.Save(dlg.Vm);
        if (dlg.Vm.Cd != cd) VmOps.SetCd(vm.Name, dlg.Vm.Cd);
        if (dlg.Vm.Floppy != floppy) VmOps.SetFloppy(vm.Name, dlg.Vm.Floppy);
        var restart = false;
        foreach (var (option, on) in dlg.ToolsChanges) restart |= VmOps.SetToolsOption(vm.Name, option, on);
        Reload();
        if (shareKept) Note($"{vm.Name}: 共有フォルダは VM を止めてから変えてください（ほかの設定は保存しました）。");
        else if (restart) Note($"{vm.Name}: マウス統合は、ゲストの Windows を再起動すると切れます。");
    }

    void Settings_Click(object sender, RoutedEventArgs e) => EditSettings(Need());

    void TakeSnapshot_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        var tag = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        Cursor = Cursors.Wait;
        try { VmOps.SaveSnapshot(vm.Name, tag); }
        finally { Cursor = null; }
        Note($"{vm.Name}: スナップショット「{tag}」を撮りました。");
    }

    void Snapshots_Click(object sender, RoutedEventArgs e) =>
        new SnapshotsWindow(Need().Name) { Owner = this }.ShowDialog();

    void Tools_Click(object sender, RoutedEventArgs e) => InstallTools(Need());

    bool _toolsBusy;

    public async void InstallTools(VmItem vm)
    {
        if (_toolsBusy) return;
        _toolsBusy = true;
        ToolsResult r;
        try
        {
            Note($"{vm.Name}: Virarth Tools を用意しています…");
            r = await Task.Run(() => VmOps.InsertTools(vm.Name));
        }
        catch (VirarthException ex)
        {
            MessageBox.Show(this, ex.Message, "Virarth Tools", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally { _toolsBusy = false; }
        Reload();
        string text;
        if (r.Floppy)
        {
            text = r.VgaChanged
                ? "Windows 3.1 の画面ドライバのために、VM の画面（VGA）を std に変えました。"
                  + (r.Now ? "QEMU は起動するときにしか画面を変えないので、まず VM の電源を切って、もう一度起動してください。\n\n" : "\n\n")
                : "";
            text += (r.Now ? "Tools のフロッピーを入れました。" : "Tools のフロッピーを入れました。起動したら、")
                    + "DOS のプロンプトで（Windows を終了してから）A:\\INSTALL を実行し、再起動してください。";
            text += "\n\n音には Windows 3.1 に付いているドライバを使います。Windows の CD が入っていればそこから取り、"
                    + "なければ INSTALL が「Windows のディスク 4 を A: に入れて」のように聞いてきます。"
                    + "そのときは「フロッピーにイメージを入れる」でそのディスクに入れ替えて、Enter を押してください。";
        }
        else
        {
            Note($"{vm.Name}: Tools の CD を入れました。" + (r.Now ? "インストーラーが開かなければ、ゲストで CD ドライブを開いてください。" : "起動したら、ゲストで CD ドライブを開いてください。"));
            return;
        }
        MessageBox.Show(this, text, "Virarth Tools", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void InsertCd_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        var dlg = new OpenFileDialog
        {
            Filter = "CD イメージ (*.iso;*.cue;*.bin)|*.iso;*.cue;*.bin|すべてのファイル|*.*", Title = "CD に入れる ISO",
            InitialDirectory = vm.Config.ImageFolder(true),
        };
        if (dlg.ShowDialog(this) != true) return;
        if (VmOps.SetCd(vm.Name, dlg.FileName)) Note($"{vm.Name}: CD を入れ替えました。");
        Reload();
    }

    void EjectCd_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        if (VmOps.SetCd(vm.Name, null)) Note($"{vm.Name}: CD を取り出しました。");
        Reload();
    }

    void InsertFloppy_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        var dlg = new OpenFileDialog
        {
            Filter = "フロッピー イメージ (*.img;*.ima;*.vfd;*.flp)|*.img;*.ima;*.vfd;*.flp|すべてのファイル|*.*",
            Title = "フロッピーに入れるイメージ",
            InitialDirectory = vm.Config.ImageFolder(false),
            FileName = Path.GetFileName(vm.Config.Floppy) ?? "",
        };
        if (dlg.ShowDialog(this) != true) return;
        if (VmOps.SetFloppy(vm.Name, dlg.FileName)) Note($"{vm.Name}: フロッピーを {Path.GetFileName(dlg.FileName)} に入れ替えました。");
        Reload();
    }

    void EjectFloppy_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        if (VmOps.SetFloppy(vm.Name, null)) Note($"{vm.Name}: フロッピーを取り出しました。");
        Reload();
    }

    void Share_Click(object sender, RoutedEventArgs e)
    {
        var vm = NeedStopped();
        var dlg = new OpenFolderDialog { Title = "ゲストと共有するフォルダ" };
        if (dlg.ShowDialog(this) != true) return;
        var config = VmStore.Load(vm.Name);
        config.Share = dlg.FolderName;
        VmStore.Save(config);
        Reload();
        Note($"{vm.Name}: 次に起動したときから、ゲストのネットワークドライブ（Virarth Tools があれば Z: など）になります。");
    }

    // The share is served for the VM's life, so it only changes while stopped.
    VmItem NeedStopped()
    {
        var vm = Need();
        if (vm.Running) throw new VirarthException("共有フォルダは、VM を止めてから変えてください。");
        return vm;
    }

    void Unshare_Click(object sender, RoutedEventArgs e)
    {
        var config = VmStore.Load(NeedStopped().Name);
        config.Share = null;
        VmStore.Save(config);
        Reload();
    }


    void OpenHome_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(VmStore.Home);
        Process.Start(new ProcessStartInfo(VmStore.Home) { UseShellExecute = true });
    }

    void Exit_Click(object sender, RoutedEventArgs e) => Close();


    VmPage? CurrentPage => (TabStrip.SelectedItem as TabEntry)?.Page as VmPage;

    void ViewMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        MiFitWindow.IsEnabled = CurrentPage?.ShowingConsole == true && WindowState == WindowState.Normal && !_fullScreen;
        MiFullScreen.IsEnabled = CurrentPage?.ShowingConsole == true;
        MiFullScreen.IsChecked = _fullScreen;
        MiFullScreenScale.IsChecked = GuiPrefs.FullScreenScale;
        MiConfirmPowerOff.IsChecked = GuiPrefs.ConfirmPowerOff;
        MiFullScreenRes.IsChecked = GuiPrefs.FullScreenResolution;
    }

    void FullScreenRes_Click(object sender, RoutedEventArgs e) => GuiPrefs.FullScreenResolution = MiFullScreenRes.IsChecked;

    void ConfirmPowerOff_Click(object sender, RoutedEventArgs e) => GuiPrefs.ConfirmPowerOff = MiConfirmPowerOff.IsChecked;

    void FullScreenScale_Click(object sender, RoutedEventArgs e) => SetFullScreenScale(MiFullScreenScale.IsChecked);

    void FullScreenScaleButton_Click(object sender, RoutedEventArgs e) => SetFullScreenScale(FullScreenScaleButton.IsChecked == true);

    void SetFullScreenScale(bool on)
    {
        GuiPrefs.FullScreenScale = on;
        FullScreenScaleButton.IsChecked = on;
        if (!_fullScreen) return;
        foreach (var p in Pages.Children.OfType<VmPage>()) p.Stretch = on;
        CurrentPage?.FocusConsole();
    }


    bool _fullScreen;
    WindowState _fsState;
    Rect _fsBounds;
    GridLength _fsLibraryWidth;
    double _fsLibraryMin;
    Thickness _fsPagesMargin;
    System.Windows.Media.Brush? _fsBackground;
    DateTime _fsBarUntil;
    readonly DispatcherTimer _fsTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };

    void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    void FullScreenCad_Click(object sender, RoutedEventArgs e)
    {
        CurrentPage?.SendCtrlAltDel();
        CurrentPage?.FocusConsole();
    }

    void ToggleFullScreen()
    {
        if (_fullScreen) ExitFullScreen(); else EnterFullScreen();
    }

    void EnterFullScreen()
    {
        if (_fullScreen || CurrentPage is not { ShowingConsole: true } page) return;
        _fullScreen = true;
        _fsState = WindowState;
        _fsBounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        foreach (var e in new UIElement[] { MainMenu, MainToolBar, StatusBar, LibraryPane, LibrarySplitter, TabStrip })
            e.Visibility = Visibility.Collapsed;
        _fsLibraryWidth = LibraryColumn.Width;
        _fsLibraryMin = LibraryColumn.MinWidth;
        LibraryColumn.MinWidth = 0;
        LibraryColumn.Width = SplitterColumn.Width = new GridLength(0);
        _fsPagesMargin = Pages.Margin;
        Pages.Margin = new Thickness(0);
        _fsBackground = Background;
        Background = System.Windows.Media.Brushes.Black;
        // Maximizing a frameless window covers the taskbar too; go Normal first or it keeps the old work area.
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        FullScreenTitle.Text = page.Vm.Name;
        _fsBarUntil = DateTime.Now.AddSeconds(3);
        _fsTimer.Start();
        page.Stretch = GuiPrefs.FullScreenScale;
        FullScreenScaleButton.IsChecked = GuiPrefs.FullScreenScale;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            page.Relayout();
            page.FocusConsole();
            FitGuestToMonitor(page);
        });
    }

    // Full screen asks the agent for the largest fitting mode; the old one comes back only while the guest still
    // has that mode (a full-screen game breaks when the resolution changes under it).
    VmPage? _fsResPage, _restorePage;
    (int W, int H) _fsGuestBefore, _fsFitted, _restoreTo;

    void FitGuestToMonitor(VmPage page)
    {
        _fsResPage = null;
        if (_restorePage == page) { _fsGuestBefore = _restoreTo; _restorePage = null; }
        else _fsGuestBefore = default;
        if (!_fullScreen || !GuiPrefs.FullScreenResolution || page.Vm.State.Agent is not { } hello || !hello.Split(' ').Contains("res")) return;
        var (aw, ah) = page.AreaSize;
        var before = _fsGuestBefore.W > 0 ? _fsGuestBefore : page.GuestSize;
        if (aw <= 0 || ah <= 0 || before.W <= 0 || (before.W, before.H) == (aw, ah)) return;
        _fsResPage = page;
        _fsGuestBefore = before;
        _fsFitted = default;
        var name = page.Vm.Name;
        Task.Run(() =>
        {
            var reply = AgentBridge.TryRequest(name, $"res fit {aw} {ah}", 10000);
            Dispatcher.BeginInvoke(() =>
            {
                if (_fsResPage != page) return;
                if (ParseRes(reply) is { } fitted) _fsFitted = fitted;
                else _fsResPage = null;      // refused or no answer
            });
        });
    }

    static (int W, int H)? ParseRes(string? reply)
    {
        if (reply is null || !reply.StartsWith("ok ")) return null;
        var p = reply[3..].Trim().Split('x');
        return p.Length == 2 && int.TryParse(p[0], out var w) && int.TryParse(p[1], out var h) && w > 0 && h > 0 ? (w, h) : null;
    }

    void RestoreGuestResolution()
    {
        if (_fsResPage is not { } page) return;
        _fsResPage = null;
        if (!page.Vm.Running) return;
        if (_fsFitted.W > 0 && page.GuestSize != _fsFitted)
        {
            _restorePage = page;
            _restoreTo = _fsGuestBefore;
            return;
        }
        SendRes(page, _fsGuestBefore);
    }

    void RestoreWhenGameEnds(VmPage page)
    {
        if (_restorePage != page || _fullScreen) return;
        if (!page.Vm.Running) { _restorePage = null; return; }
        if (page.GuestSize != _fsFitted) return;
        _restorePage = null;
        SendRes(page, _restoreTo);
    }

    static void SendRes(VmPage page, (int W, int H) size)
    {
        var name = page.Vm.Name;
        Task.Run(() => AgentBridge.TryRequest(name, $"res fit {size.W} {size.H}", 10000));
    }

    void ExitFullScreen()
    {
        if (!_fullScreen) return;
        _fullScreen = false;
        _fsTimer.Stop();
        FullScreenBar.IsOpen = false;
        foreach (var p in Pages.Children.OfType<VmPage>()) p.Stretch = false;
        RestoreGuestResolution();
        foreach (var e in new UIElement[] { MainMenu, MainToolBar, StatusBar, LibraryPane, LibrarySplitter, TabStrip })
            e.Visibility = Visibility.Visible;
        LibraryColumn.Width = _fsLibraryWidth;
        LibraryColumn.MinWidth = _fsLibraryMin;
        SplitterColumn.Width = new GridLength(5);
        Pages.Margin = _fsPagesMargin;
        Background = _fsBackground;
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        Left = _fsBounds.Left; Top = _fsBounds.Top; Width = _fsBounds.Width; Height = _fsBounds.Height;
        if (_fsState == WindowState.Maximized) WindowState = WindowState.Maximized;
        UpdateCommands();
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (CurrentPage is not { } page) return;
            page.Relayout();
            page.FocusConsole();
            FitWindowTo(page);
        });
    }

    void UpdateFullScreenBar()
    {
        if (!_fullScreen) return;
        var show = false;
        if (IsActive && CurrentPage?.PointerMode != PointerMode.Captured && PresentationSource.FromVisual(this) is { } src)
        {
            Native.GetCursorPos(out var p);
            var top = PointToScreen(new Point(0, 0));
            var dpi = src.CompositionTarget!.TransformToDevice.M22;
            var barHeight = FullScreenBar.IsOpen && FullScreenBar.Child is FrameworkElement c ? c.ActualHeight * dpi : 0;
            var y = p.Y - top.Y;
            show = DateTime.Now < _fsBarUntil || y <= 1 || (FullScreenBar.IsOpen && y < barHeight + 12 * dpi);
        }
        if (show != FullScreenBar.IsOpen) FullScreenBar.IsOpen = show;
        if (show && FullScreenBar.Child is FrameworkElement child)
        {
            FullScreenBar.PlacementTarget = this;
            FullScreenBar.HorizontalOffset = Math.Max(0, (ActualWidth - child.ActualWidth) / 2);
            FullScreenBar.VerticalOffset = 0;
        }
    }

    void FitWindow_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentPage is { } page) FitWindowTo(page);
    }

    void FitWindowTo(VmPage page)
    {
        if (WindowState != WindowState.Normal || !page.ShowingConsole || _fullScreen) return;
        var (gw, gh) = page.GuestSize;
        var (aw, ah) = page.AreaSize;
        if (gw <= 0 || aw <= 0) return;
        var dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        var work = SystemParameters.WorkArea;
        Width = Math.Min(work.Width, ActualWidth + (gw - aw) / dpi);
        Height = Math.Min(work.Height, ActualHeight + (gh - ah) / dpi);
        Left = Math.Max(work.Left, Math.Min(Left, work.Right - Width));
        Top = Math.Max(work.Top, Math.Min(Top, work.Bottom - Height));
    }

    void About_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this,
            $"{GuiText.ReleaseName}\n（バージョン {Assembly.GetExecutingAssembly().GetName().Version}）\n\nなつかしい Windows（3.1・95・98・NT 4.0・2000）を、当時の PC と同じハードウェアで動かす QEMU ランチャーです。\n\nGPL-2.0-or-later",
            "バージョン情報", MessageBoxButton.OK, MessageBoxImage.Information);

    sealed class Command(Action run) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => run();
    }
}
