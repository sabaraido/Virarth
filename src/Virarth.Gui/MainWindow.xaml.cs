using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Virarth.Gui;

/// <summary>An entry in the tab strip: the Home page or one VM's page.</summary>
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
    public string Icon => Vm is null ? "🏠" : Vm.Running ? "🟢" : "⚪";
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
            // Opened by 'virarthctl start' from a hidden or minimized console, Windows passes that show state on.
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            await PollStates();
            // VMs that kept running while the GUI was closed get their tab (and screen) back.
            foreach (var vm in _vms.Where(v => v.Running)) OpenTab(vm, select: false);
        };
        // While minimized or maximized the window isn't fitted to the screen; catch up when it is restored.
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal && CurrentPage is { } page)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => FitWindowTo(page));
        };
        InputBindings.Add(new KeyBinding(new Command(() => New_Click(this, new())), Key.N, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new Command(() => Import_Click(this, new())), Key.O, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new Command(() => { if (CurrentVm is { Stopped: true }) Settings_Click(this, new()); }),
            Key.D, ModifierKeys.Control));
    }

    /// <summary>The VM the toolbar and the VM menu act on: the open tab's, else the one picked in the library.</summary>
    VmItem? CurrentVm => (TabStrip.SelectedItem as TabEntry)?.Vm ?? Library.SelectedItem as VmItem;

    VmItem Need() => CurrentVm ?? throw new VirarthException("仮想マシンを選んでください。");

    // ---- VM list and states ----

    /// <summary>Re-reads every vm.json, updating the existing items so open tabs stay attached.</summary>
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

    // Each query waits on the VM's control pipe, so ask off the UI thread.
    async Task PollStates()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var names = _vms.Select(v => v.Name).ToList();
            var (states, configs) = await Task.Run(() => (names.ToDictionary(n => n, VmOps.State), ConfigsStamp()));
            // A vm.json changed behind our back (the CLI, e.g. virarthctl cpu): show what it says now.
            if (configs != _configsStamp) { _configsStamp = configs; Reload(); }
            foreach (var vm in _vms)
            {
                if (!states.TryGetValue(vm.Name, out var s)) continue;
                // Started elsewhere ('virarthctl start' by hand): show it here too.
                var started = !vm.Running && s.Running && _polledOnce;
                vm.State = s;
                vm.RefreshMissing();
                if (started && _tabs.All(t => t.Vm != vm)) OpenTab(vm);
            }
            _polledOnce = true;
            // Retry adopting screens that weren't there yet (QEMU opens its window a moment after starting).
            foreach (var page in Pages.Children.OfType<VmPage>()) page.Sync();
            CloseWhatStopped();
            UpdateCommands();
        }
        finally { _polling = false; }
    }

    DateTime _configsStamp;
    bool _polledOnce;   // the first poll only learns what's running; Loaded opens those tabs

    static DateTime ConfigsStamp()
    {
        var dir = Path.Combine(VmStore.Home, "vms");
        return Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "vm.json", SearchOption.AllDirectories).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max()
            : default;
    }

    void UpdateCommands()
    {
        var vm = CurrentVm;
        bool any = vm is not null, stopped = vm?.Stopped == true, running = vm?.Running == true;
        TbPowerOn.IsEnabled = MiPowerOn.IsEnabled = MiPowerOnCd.IsEnabled = MiPowerOnFloppy.IsEnabled = stopped;
        TbShutdown.IsEnabled = MiShutdown.IsEnabled = vm?.AgentConnected == true;
        TbKill.IsEnabled = MiKill.IsEnabled = running;
        // qemu-img can't work on a disk QEMU has open.
        TbSnapshot.IsEnabled = TbSnapshots.IsEnabled = MiSnapshot.IsEnabled = MiSnapshots.IsEnabled = stopped;
        TbSettings.IsEnabled = MiSettings.IsEnabled = stopped;
        TbTools.IsEnabled = MiTools.IsEnabled = any;
        TbCd.IsEnabled = TbFloppy.IsEnabled = MiCd.IsEnabled = MiEject.IsEnabled = MiFloppy.IsEnabled = MiEjectFloppy.IsEnabled = any;
        MiShare.IsEnabled = MiUnshare.IsEnabled = any;

        var page = (TabStrip.SelectedItem as TabEntry)?.Page as VmPage;
        TbCtrlAltDel.IsEnabled = MiCtrlAltDel.IsEnabled = page?.ShowingConsole == true;
        StatusText.Text = vm is null ? $"{_vms.Count} 台の仮想マシン" : $"{vm.Name}: {vm.StateText}" + (page?.PointerMode switch
        {
            PointerMode.Absolute => " — マウス統合が有効です。キーボードは画面をクリックすると VM に送られます。",
            PointerMode.Released => " — 画面をクリックするとマウスとキーボードが VM に送られます（Virarth Tools を入れるとクリック不要になります）。",
            PointerMode.Captured => " — マウスは VM の中です。Ctrl+Alt で放します。",
            PointerMode.None when page?.ShowingConsole == true => " — VM に接続しています…",
            _ => "",
        });
        if (_closeWindowWhenStopped)
            StatusText.Text = "仮想マシンが止まったら Virarth を閉じます…（止まらないときは、もう一度閉じるとパワーオフできます）";
    }

    void VmMenu_SubmenuOpened(object sender, RoutedEventArgs e) => UpdateCommands();

    // ---- library and tabs ----

    void Library_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (Library.SelectedItem is VmItem vm) OpenTab(vm);
        UpdateCommands();
    }

    void Library_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Library.SelectedItem is VmItem vm) OpenTab(vm);
    }

    // ---- library's right-click menu (acts on the item clicked, which needn't be the selected one) ----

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
        if (Clicked(sender) is { Stopped: true } vm) EditSettings(vm);
    }

    /// <summary>Saves the VM's settings to a file that "新しい仮想マシン" → "設定ファイルから読み込む" takes (no disk).</summary>
    void LibExport_Click(object sender, RoutedEventArgs e)
    {
        if (Clicked(sender) is not { } vm) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "設定を書き出す", FileName = vm.Name + ".json", Filter = "Virarth の仮想マシン設定 (*.json)|*.json",
        };
        if (dlg.ShowDialog(this) != true) return;
        try { VmOps.ExportConfig(vm.Name, dlg.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VirarthException)
        {
            MessageBox.Show(this, ex.Message, "設定を書き出す", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Deletes a stopped VM: its whole folder (disk, settings, snapshots, logs) goes to the Recycle Bin.</summary>
    void LibDelete_Click(object sender, RoutedEventArgs e)
    {
        if (Clicked(sender) is not { } vm) return;
        if (!vm.Stopped || VmOps.State(vm.Name).Running)
        {
            MessageBox.Show(this, $"「{vm.Name}」は動いています。止めてから削除してください。", "Virarth",
                MessageBoxButton.OK, MessageBoxImage.Information);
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
        StatusText.Text = Directory.Exists(dir) ? $"{vm.Name}: 削除しませんでした。" : $"{vm.Name} をごみ箱に移しました。";
    }

    void OpenTab(VmItem vm, bool select = true)
    {
        var tab = _tabs.FirstOrDefault(t => t.Vm == vm);
        if (tab is null)
        {
            var page = new VmPage(vm, this) { Visibility = Visibility.Hidden };
            page.PointerModeChanged += (_, _) => UpdateCommands();
            // The window follows the guest's resolution (when that tab is in front).
            page.GuestSizeChanged += (_, _) =>
            {
                if (CurrentPage == page) FitWindowTo(page);
            };
            Pages.Children.Add(page);
            tab = new TabEntry(page, vm);
            _tabs.Add(tab);
        }
        // Deferred: selecting from inside the library's SelectedItemChanged (or right after adding the
        // tab) doesn't stick.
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
                if (CurrentPage == page) FitWindowTo(page);   // the screen already showing when the tab comes up
            });
        }
        UpdateCommands();
    }

    void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TabEntry { Vm: not null } tab) return;
        // A VM with a screen lives in its tab, like in VMware: closing the tab stops it.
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

    // ---- closing: VMs with a screen stop with the GUI ----
    // Their QEMU window can't go back to the desktop: a QEMU SDL window of its own freezes when the guest
    // agent switches the mouse mode. Headless VMs ('virarthctl start --display none') have none and keep running.

    readonly HashSet<VmItem> _closeWhenStopped = [];
    bool _closeWindowWhenStopped;

    bool HasScreen(VmItem vm) =>
        vm.Starting || (vm.Running && (Native.FindQemuWindow(vm.Name) != IntPtr.Zero
                                       || Pages.Children.OfType<VmPage>().Any(p => p.Vm == vm && p.ShowingConsole)));

    /// <summary>Asks how to stop the VMs and starts doing it; false if the user cancelled.</summary>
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

    /// <summary>After each poll: closes the tabs (or the window) whose VMs were being stopped for that.</summary>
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
                // Closed again while waiting: offer to stop now.
                if (MessageBox.Show(this, "仮想マシンが止まるのを待っています。今すぐパワーオフして閉じますか？",
                        "Virarth", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
                    foreach (var vm in running) VmOps.Kill(vm.Name);
            }
            else _closeWindowWhenStopped = StopVms(running, "Virarth を閉じる");
            return;
        }
        // Headless VMs keep running; nothing of theirs is adopted, but let go of anything that is.
        foreach (var page in Pages.Children.OfType<VmPage>()) page.ReleaseConsole();
    }

    // ---- power ----

    /// <param name="boot">"disk", or "cd" / "floppy" to boot from install media.</param>
    public async void StartVm(VmItem vm, string boot = "disk")
    {
        OpenTab(vm);
        if (!CanStart(vm, boot)) return;
        vm.Starting = true;
        UpdateCommands();
        // QEMU creates its window straight inside the tab, so it never shows on the desktop first. A tab opened
        // just now gets its container window once WPF has loaded it.
        var page = _tabs.FirstOrDefault(t => t.Vm == vm)?.Page as VmPage;
        if (page is not null && page.ConsoleContainer == IntPtr.Zero)
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        Process process;
        try { process = VmRunner.Start(vm.Name, boot, page?.ConsoleContainer ?? IntPtr.Zero); }
        catch (VirarthException ex)
        {
            vm.Starting = false;
            UpdateCommands();
            MessageBox.Show(this, ex.Message, "Virarth", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // If virarthctl exits before the VM shows up, the log says why (QEMU missing, disk locked, ...).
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

    /// <summary>
    /// Checks the files the start needs before anything runs. A missing disk, or the CD / floppy to boot from,
    /// stops it (it would only reach the BIOS's "no bootable device", and the VM then counted as running);
    /// a missing CD or floppy otherwise is asked about (the drive starts empty).
    /// </summary>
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
        if (empty.Count == 0) return true;
        var list = string.Join("\n", empty.Select(m => $"{(m.Kind == "cd" ? "CD" : "フロッピー")}：{m.Path}"));
        return MessageBox.Show(this, $"次のファイルが見当たりません。\n\n{list}\n\nそのドライブを空にして起動しますか？",
                   "Virarth", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK;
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
            MessageBox.Show(this, "Virarth Tools が応答しませんでした。" + (vm.Config.Preset == "win31"
                    ? "\n\nMS-DOS では、プロンプト（C:\\>）で待っているときか、Windows 3.1 が動いているときに終了できます。" +
                      "ほかのソフトを動かしている間は、そのソフトを終わらせてからにしてください。"
                    : ""),
                "Virarth", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void Kill_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        if (MessageBox.Show(this,
                $"「{vm.Name}」をパワーオフしますか？\n電源コードを抜くのと同じで、保存していない内容は失われ、次の起動で ScanDisk が走ります。",
                "Virarth", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
            VmOps.Kill(vm.Name);
    }

    // ---- configuration ----

    void New_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new CreateWindow { Owner = this };
        if (dlg.ShowDialog() != true) return;
        Reload();
        var vm = _vms.First(v => v.Name == dlg.Created!.Name);
        OpenTab(vm);
        if (dlg.OpenSettings)
        {
            EditSettings(vm);   // the usual settings window; it saves and reloads the library
            vm = _vms.First(v => v.Name == dlg.Created!.Name);
        }
        if (dlg.StartNow) StartVm(vm, dlg.Boot);
    }

    /// <summary>
    /// Adds a VM from a settings file: a vm.json in a VM folder (from another PC, a backup...) or one written by
    /// "設定を書き出す". The disk beside it is copied in, so Windows comes along installed; with no disk beside it,
    /// an empty one is made. Nothing is asked: the VM keeps the file's settings and, when it is free, its name.
    /// </summary>
    async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "仮想マシンを読み込む", Filter = "Virarth の仮想マシン設定 (vm.json, *.json)|*.json|すべてのファイル|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        VmConfig settings;
        try { settings = VmOps.ReadConfig(dlg.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VirarthException)
        {
            MessageBox.Show(this, ex is VirarthException
                    ? "Virarth の仮想マシン設定ファイルではありません。仮想マシンのフォルダにある vm.json か、「設定を書き出す」で作ったファイルを選んでください。"
                    : ex.Message, "仮想マシンを読み込む", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Already one of ours: just show it.
        var own = _vms.FirstOrDefault(v => string.Equals(Path.GetFullPath(dlg.FileName),
            Path.Combine(VmStore.VmDir(v.Name), "vm.json"), StringComparison.OrdinalIgnoreCase));
        if (own is not null) { OpenTab(own); return; }

        var baseName = settings.Name.Trim() is { Length: > 0 } n && n.Length <= 36 && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !n.EndsWith('.')
            ? n : settings.Preset;
        var name = baseName;
        for (var i = 2; VmStore.Exists(name); i++) name = $"{baseName}-{i}";
        var disk = VmOps.DiskBeside(dlg.FileName);
        var size = Presets.Find(settings.Preset)!.DiskSize;

        Cursor = Cursors.Wait;
        IsEnabled = false;
        try { await Task.Run(() => VmOps.Import(settings, name, disk, size)); }   // copying the disk can take a while
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VirarthException)
        {
            MessageBox.Show(this, ex.Message, "仮想マシンを読み込めませんでした", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally { Cursor = null; IsEnabled = true; }
        Reload();
        OpenTab(_vms.First(v => v.Name == name));
        if (disk is null)
            MessageBox.Show(this, $"設定を「{name}」として読み込みました。ハードディスクはなかったので、空のディスクを作りました。",
                "仮想マシンを読み込む", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    public void EditSettings(VmItem vm)
    {
        var dlg = new SettingsWindow(VmStore.Load(vm.Name)) { Owner = this };
        var cd = dlg.Vm.Cd;
        var floppy = dlg.Vm.Floppy;
        var share = dlg.Vm.Share;
        if (dlg.ShowDialog() != true) return;
        if (vm.Running && dlg.Vm.Share != share)
        {
            dlg.Vm.Share = share;
            MessageBox.Show(this, "共有フォルダは、VM を止めてから変えてください（ほかの設定は保存しました）。",
                "共有フォルダ", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        VmStore.Save(dlg.Vm);
        // The CD and the floppy are the settings a running VM takes at once.
        if (dlg.Vm.Cd != cd) VmOps.SetCd(vm.Name, dlg.Vm.Cd);
        if (dlg.Vm.Floppy != floppy) VmOps.SetFloppy(vm.Name, dlg.Vm.Floppy);
        var restart = false;
        foreach (var (option, on) in dlg.ToolsChanges) restart |= VmOps.SetToolsOption(vm.Name, option, on);
        if (restart)
            MessageBox.Show(this, "マウス統合は、ゲストの Windows を再起動すると切れます。", "Virarth Tools",
                MessageBoxButton.OK, MessageBoxImage.Information);
        Reload();
    }

    void Settings_Click(object sender, RoutedEventArgs e) => EditSettings(Need());

    void TakeSnapshot_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        var tag = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        Cursor = Cursors.Wait;
        try { VmOps.SaveSnapshot(vm.Name, tag); }
        finally { Cursor = null; }
        StatusText.Text = $"{vm.Name}: スナップショット「{tag}」を撮りました。";
    }

    void Snapshots_Click(object sender, RoutedEventArgs e) =>
        new SnapshotsWindow(Need().Name) { Owner = this }.ShowDialog();

    void Tools_Click(object sender, RoutedEventArgs e) => InstallTools(Need());

    /// <summary>Puts the Tools CD (or the Windows 3.1 floppy) in and says what to do next.</summary>
    public void InstallTools(VmItem vm)
    {
        var r = VmOps.InsertTools(vm.Name);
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
        else text = (r.Now ? "CD を入れました。" : "起動したら、") + "ゲストで CD ドライブを開いてインストールしてください。";
        MessageBox.Show(this, text, "Virarth Tools", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void InsertCd_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        var dlg = new OpenFileDialog
        {
            Filter = "CD イメージ (*.iso)|*.iso|すべてのファイル|*.*", Title = "CD に入れる ISO",
            InitialDirectory = Path.GetDirectoryName(vm.Config.Cd) ?? "",
        };
        if (dlg.ShowDialog(this) != true) return;
        if (VmOps.SetCd(vm.Name, dlg.FileName)) StatusText.Text = $"{vm.Name}: CD を入れ替えました。";
        Reload();
    }

    void EjectCd_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        if (VmOps.SetCd(vm.Name, null)) StatusText.Text = $"{vm.Name}: CD を取り出しました。";
        Reload();
    }

    void InsertFloppy_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        var dlg = new OpenFileDialog
        {
            Filter = "フロッピー イメージ (*.img;*.ima;*.vfd;*.flp)|*.img;*.ima;*.vfd;*.flp|すべてのファイル|*.*",
            Title = "フロッピーに入れるイメージ",
            // Install disks come as a set in one folder: the next one is a click away.
            InitialDirectory = Path.GetDirectoryName(vm.Config.Floppy) ?? "",
            FileName = Path.GetFileName(vm.Config.Floppy) ?? "",
        };
        if (dlg.ShowDialog(this) != true) return;
        if (VmOps.SetFloppy(vm.Name, dlg.FileName)) StatusText.Text = $"{vm.Name}: フロッピーを {Path.GetFileName(dlg.FileName)} に入れ替えました。";
        Reload();
    }

    void EjectFloppy_Click(object sender, RoutedEventArgs e)
    {
        var vm = Need();
        if (VmOps.SetFloppy(vm.Name, null)) StatusText.Text = $"{vm.Name}: フロッピーを取り出しました。";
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
        MessageBox.Show(this,
            "次に起動したときから、ゲストからネットワークドライブとして読み書きできます。"
            + "Virarth Tools が入っていれば、空いている最後のドライブ文字（Z: など）に自動でつながります。",
            "共有フォルダ", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // The shared folder is served for the life of the VM, so like VMware it only changes while stopped.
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

    // ---- misc ----

    void OpenHome_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(VmStore.Home);
        Process.Start(new ProcessStartInfo(VmStore.Home) { UseShellExecute = true });
    }

    void Exit_Click(object sender, RoutedEventArgs e) => Close();

    // ---- screen (View menu) ----

    VmPage? CurrentPage => (TabStrip.SelectedItem as TabEntry)?.Page as VmPage;

    void ViewMenu_SubmenuOpened(object sender, RoutedEventArgs e) =>
        MiFitWindow.IsEnabled = CurrentPage?.ShowingConsole == true && WindowState == WindowState.Normal;

    void FitWindow_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentPage is { } page) FitWindowTo(page);
    }

    /// <summary>
    /// The screen is always shown 1:1. In a normal window, size the window so the tab shows the guest screen
    /// exactly, as VMware's "fit window" does. A maximized window stays as it is and the screen scrolls instead.
    /// </summary>
    void FitWindowTo(VmPage page)
    {
        if (WindowState != WindowState.Normal || !page.ShowingConsole) return;
        var (gw, gh) = page.GuestSize;
        var (aw, ah) = page.AreaSize;
        if (gw <= 0 || aw <= 0) return;
        var dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        var work = SystemParameters.WorkArea;
        Width = Math.Min(work.Width, ActualWidth + (gw - aw) / dpi);
        Height = Math.Min(work.Height, ActualHeight + (gh - ah) / dpi);
        // Keep it on screen after growing.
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
