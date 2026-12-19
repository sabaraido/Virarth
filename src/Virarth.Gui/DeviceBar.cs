using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Virarth.Gui;

public sealed class DeviceBar : StackPanel
{
    static readonly Brush LampRead = Frozen(0x2E, 0xB8, 0x4B);
    static readonly Brush LampWrite = Frozen(0x1E, 0x6F, 0xE0);
    static readonly Brush IconBrush = Frozen(0x3A, 0x46, 0x54);
    static readonly Brush CableOut = Frozen(0xC4, 0x2B, 0x1C);

    static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly Dictionary<string, Ellipse> _lamps = [];
    readonly Dictionary<string, (long In, long Out)> _seen = [];
    readonly AudioMeter _audio = new();
    VmItem? _vm;
    VmPage? _page;
    string _shown = "";
    bool _polling;
    int _tick;
    // What QEMU reports (null until asked): drives with a medium in, adapters with the cable out.
    HashSet<string>? _media;
    HashSet<int> _cableOut = [];

    public event Action? MediaChanged;

    public event Action<string>? Status;

    public DeviceBar()
    {
        Orientation = Orientation.Horizontal;
        _timer.Tick += async (_, _) => await PollLamps();
    }

    public void Show(VmItem? vm, VmPage? page)
    {
        if (page?.ShowingConsole != true || vm?.Running != true) { vm = null; page = null; }
        if (vm?.Name != _vm?.Name) { _media = null; _cableOut = []; _tick = 0; }
        _vm = vm;
        _page = page;
        var devices = vm?.Devices.Where(d => d.Slot is not null).ToList() ?? [];
        var key = vm is null ? "" : vm.Name + "|" + string.Join("|", devices.Select(d => d.Slot + d.Name + d.Value))
                                    + "|" + string.Join(",", _cableOut) + "|" + (_media is null ? "?" : string.Join(",", _media.Order()));
        if (key != _shown)
        {
            _shown = key;
            Children.Clear();
            _lamps.Clear();
            _seen.Clear();
            foreach (var d in devices) Children.Add(Make(vm!, d));
        }
        Visibility = Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (vm is not null) _timer.Start(); else _timer.Stop();
    }

    static (string? Image, string Drive) Medium(VmItem vm, string slot) => slot switch
    {
        "cd0" => (vm.Config.Cd, "ide1-cd0"), "cd1" => (vm.Config.Cd2, "ide1-cd1"),
        "fd0" => (vm.Config.Floppy, "floppy0"), "fd1" => (vm.Config.FloppyB, "floppy1"),
        _ => (null, ""),
    };

    bool Inserted(VmItem vm, string slot)
    {
        var (image, drive) = Medium(vm, slot);
        return _media?.Contains(drive) ?? image is not null;
    }

    FrameworkElement Make(VmItem vm, Device d)
    {
        var nic = d.Slot!.StartsWith("nic") ? int.Parse(d.Slot[3..]) : -1;
        var off = nic >= 0 && _cableOut.Contains(nic);
        var media = d.Slot is "cd0" or "cd1" or "fd0" or "fd1";
        var empty = media && !Inserted(vm, d.Slot);
        var grid = new Grid { Width = 22, Height = 20 };
        grid.Children.Add(new Icon { Kind = d.Icon, Width = 16, Height = 16, Brush = IconBrush, Opacity = off || empty ? 0.4 : 1 });
        if (off)
            grid.Children.Add(new Icon
            {
                Kind = "Close", Width = 10, Height = 10, Brush = CableOut,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            });
        if (LampKey(d) is { } key)
        {
            var lamp = new Ellipse
            {
                Width = 6, Height = 6, Fill = LampRead, Visibility = Visibility.Hidden,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Stroke = Brushes.White, StrokeThickness = 1,
            };
            grid.Children.Add(lamp);
            _lamps[key] = lamp;
        }
        var value = media && empty && Medium(vm, d.Slot).Image is { } chosen ? $"{Path.GetFileName(chosen)}（切断中）" : d.Value;
        var button = new Button
        {
            Content = grid, Padding = new Thickness(2, 0, 2, 0), Margin = new Thickness(1, 0, 1, 0), Focusable = false,
            Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
            ToolTip = $"{d.Name}\n{value}" + (off ? "\nケーブルが抜かれています" : ""),
        };
        var menu = Menu(vm, d, nic, off);
        if (menu is not null)
        {
            button.ContextMenu = menu;
            button.Click += (_, _) => { menu.PlacementTarget = button; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top; menu.IsOpen = true; };
        }
        return button;
    }

    ContextMenu? Menu(VmItem vm, Device d, int nic, bool off)
    {
        var m = new ContextMenu();
        MenuItem Item(string header, string? icon, Action run, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            if (icon is not null) mi.Icon = new Icon { Kind = icon, Width = 16, Height = 16 };
            mi.Click += (_, _) => run();
            m.Items.Add(mi);
            return mi;
        }
        void MediaItems(string slot, int drive, bool cd)
        {
            var (image, _) = Medium(vm, slot);
            var inserted = Inserted(vm, slot);
            if (image is not null && !inserted)
                Item($"接続する（{Path.GetFileName(image)}）", "Connect", () => Connect(vm, slot, true, $"{d.Name} に {Path.GetFileName(image)} をつなぎました。"));
            if (inserted)
                Item("切断する", "Disconnect", () => Connect(vm, slot, false, $"{d.Name} を切断しました（イメージは選んだまま）。"));
            Item(cd ? "ディスク イメージを選ぶ..." : "イメージを選ぶ...", "FolderOpen", () => Pick(vm, drive, cd));
            var recent = (cd ? vm.Config.RecentCds : vm.Config.RecentFloppies)?
                .Where(r => !string.Equals(r, image, StringComparison.OrdinalIgnoreCase) && File.Exists(r)).Take(5).ToList() ?? [];
            if (recent.Count > 0)
            {
                m.Items.Add(new Separator());
                foreach (var r in recent)
                    Item(Path.GetFileName(r).Replace("_", "__"), null, () => Insert(vm, drive, cd, r));
                m.Items.Add(new Separator());
            }
            Item("取り出す", "Eject", () => Change(vm, () => cd ? VmOps.SetCd(vm.Name, null, drive) : VmOps.SetFloppy(vm.Name, null, drive),
                $"{d.Name} を取り出しました。"), image is not null);
        }
        switch (d.Slot)
        {
            case "cd0" or "cd1":
                MediaItems(d.Slot, d.Slot == "cd1" ? 1 : 0, true);
                break;
            case "fd0" or "fd1":
                MediaItems(d.Slot, d.Slot == "fd1" ? 1 : 0, false);
                break;
            case not null when nic >= 0:
                Item(off ? "ケーブルをつなぐ" : "ケーブルを抜く", off ? "Connect" : "Disconnect", () => _ = SetCable(vm, nic, off));
                break;
            case "printer":
                Item("印刷したものを開く", "FolderOpen", () => OpenFolder(PrinterSpool.Folder(vm.Name)));
                break;
            case "share":
                if (vm.Config.Share is not { } share) return null;
                Item("共有フォルダを開く", "FolderOpen", () => OpenFolder(share));
                break;
            default:
                return null;
        }
        return m;
    }

    void Pick(VmItem vm, int drive, bool cd)
    {
        var dlg = new OpenFileDialog
        {
            Filter = cd ? "CD イメージ (*.iso;*.cue;*.bin)|*.iso;*.cue;*.bin|すべてのファイル|*.*"
                        : "フロッピー イメージ (*.img;*.ima;*.vfd;*.flp)|*.img;*.ima;*.vfd;*.flp|すべてのファイル|*.*",
            Title = cd ? "CD に入れるイメージ" : "フロッピーに入れるイメージ",
            InitialDirectory = vm.Config.ImageFolder(cd),
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        Insert(vm, drive, cd, dlg.FileName);
    }

    void Insert(VmItem vm, int drive, bool cd, string image) =>
        Change(vm, () => cd ? VmOps.SetCd(vm.Name, image, drive) : VmOps.SetFloppy(vm.Name, image, drive),
            cd ? $"CD/DVD {drive + 1} に {Path.GetFileName(image)} を入れました。"
               : $"{(drive == 1 ? "B:" : "A:")} に {Path.GetFileName(image)} を入れました。");

    void Connect(VmItem vm, string slot, bool connect, string done) =>
        Change(vm, () => VmOps.ConnectMedia(vm.Name, slot, connect), done);

    // Goes through the control pipe (up to 15 s): off the UI thread.
    async void Change(VmItem vm, Func<bool> change, string done)
    {
        try
        {
            var now = await Task.Run(change);
            Status?.Invoke($"{vm.Name}: {(now ? done : "次に起動したときに使います。")}");
        }
        catch (VirarthException e)
        {
            MessageBox.Show(Window.GetWindow(this), e.Message, "Virarth", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _tick = 0;
        MediaChanged?.Invoke();
    }

    async Task SetCable(VmItem vm, int nic, bool plugIn)
    {
        if (_page?.Qmp is not { } qmp || await qmp.NicNamesAsync() is not { } names || nic >= names.Count
            || !await qmp.SetLinkAsync(names[nic], plugIn))
        {
            Status?.Invoke($"{vm.Name}: ケーブルを{(plugIn ? "つなげ" : "抜け")}ませんでした。");
            return;
        }
        if (plugIn) _cableOut.Remove(nic); else _cableOut.Add(nic);
        var n = vm.Config.NicCount > 1 ? $" {nic + 1}" : "";
        Status?.Invoke($"{vm.Name}: ネットワーク{n}のケーブルを{(plugIn ? "つなぎました" : "抜きました")}。");
        Show(_vm, _page);
    }

    static void OpenFolder(string dir)
    {
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    // Block devices by QEMU drive id; nic0.., share and sound by slot.
    static string? LampKey(Device d) => d.Block ?? (d.Slot is "share" or "sound" || d.Slot?.StartsWith("nic") == true ? d.Slot : null);

    // Green: read / received; blue: written / sent (blue wins when both happened). Sound: blue while playing.
    async Task PollLamps()
    {
        if (_polling || _page?.Qmp is not { } qmp || _vm is null) return;
        _polling = true;
        try
        {
            var vm = _vm;
            var changed = false;
            if (_tick++ % 4 == 0 && await qmp.MediaAsync() is { } media)
            {
                changed |= _media is null || !_media.SetEquals(media);
                _media = media;
            }
            var counts = new Dictionary<string, (long In, long Out)>();
            if (await qmp.BlockOpsAsync() is { } ops)
                foreach (var (dev, rw) in ops) counts[dev] = rw;
            if (vm.Config.NicCount > 0 && await qmp.NicBytesAsync() is { } nics)
            {
                var down = new HashSet<int>();
                for (var i = 0; i < nics.Count; i++)
                {
                    counts["nic" + i] = (nics[i].Rx, nics[i].Tx);
                    if (!nics[i].Link) down.Add(i);
                }
                changed |= !down.SetEquals(_cableOut);
                _cableOut = down;
            }
            if (_lamps.ContainsKey("share") && ActivityStats.Read(vm.Name) is { } share)
                counts["share"] = (share[ActivityStats.ShareRx], share[ActivityStats.ShareTx]);
            if (changed && _vm == vm) Show(_vm, _page);
            foreach (var (key, lamp) in _lamps)
            {
                Brush? fill = null;
                if (key == "sound")
                {
                    if (_audio.Playing(_page?.QemuProcessId ?? 0)) fill = LampWrite;
                }
                else if (counts.TryGetValue(key, out var now))
                {
                    if (_seen.TryGetValue(key, out var before))
                        fill = now.Out != before.Out ? LampWrite : now.In != before.In ? LampRead : null;
                    _seen[key] = now;
                }
                if (fill is not null) lamp.Fill = fill;
                lamp.Visibility = fill is null ? Visibility.Hidden : Visibility.Visible;
            }
        }
        finally { _polling = false; }
    }
}
