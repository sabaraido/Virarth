using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Virarth.Gui;

/// <summary>A VM's tab: its summary while stopped, its screen (QEMU's adopted window) while running.</summary>
public partial class VmPage : UserControl
{
    public VmItem Vm { get; }
    readonly MainWindow _main;

    public VmPage(VmItem vm, MainWindow main)
    {
        InitializeComponent();
        Vm = vm;
        _main = main;
        DataContext = vm;
        vm.PropertyChanged += Vm_PropertyChanged;
        ConsoleView.ModeChanged += (_, _) => PointerModeChanged?.Invoke(this, EventArgs.Empty);
        ConsoleView.GeometryChanged += (_, _) => OnGeometryChanged();
        // The room changed (the window was fitted or resized): the bars may no longer be needed.
        ScreenArea.SizeChanged += (_, _) => UpdateScrollBars();
        Loaded += (_, _) => Sync();
    }

    public bool ShowingConsole => ConsoleView.Visibility == Visibility.Visible;
    public PointerMode PointerMode => ShowingConsole ? ConsoleView.Mode : PointerMode.None;
    public event EventHandler? PointerModeChanged;

    /// <summary>The guest's resolution changed: the window may want to fit it.</summary>
    public event EventHandler? GuestSizeChanged;

    public (int W, int H) GuestSize => ConsoleView.GuestSize;

    /// <summary>The room for the screen in device pixels, including what the scroll bars take while shown.</summary>
    /// Taken from the grid that holds the screen and both bars, whose size doesn't depend on the bars: adding
    /// the bars to the screen's own (Win32) size counted them twice right after they appeared (the screen's
    /// window hadn't shrunk yet), so the window was fitted a bar's width too small and the bars stayed.
    public (int W, int H) AreaSize
    {
        get
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return ((int)Math.Round(ScreenArea.ActualWidth * dpi.DpiScaleX), (int)Math.Round(ScreenArea.ActualHeight * dpi.DpiScaleY));
        }
    }

    void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e) => Sync();

    /// <summary>Shows the screen once QEMU's window exists, the summary otherwise.</summary>
    public void Sync()
    {
        var wasConsole = ShowingConsole;
        var console = Vm.Running && ConsoleView.Adopt(Vm.Name);
        if (!Vm.Running) ConsoleView.Release();
        ConsoleView.Visibility = console ? Visibility.Visible : Visibility.Hidden;
        Summary.Visibility = console ? Visibility.Collapsed : Visibility.Visible;
        if (console && !wasConsole && IsVisible) ConsoleView.FocusConsole();
        UpdateScrollBars();
        // The first geometry arrives while adopting, before the screen is shown; report it once it is.
        if (console && !wasConsole) { _lastGuest = default; OnGeometryChanged(); }
    }

    // ---- screen (always 1:1) ----

    (int, int) _lastGuest;

    void OnGeometryChanged()
    {
        UpdateScrollBars();
        if (ConsoleView.GuestSize != _lastGuest)
        {
            _lastGuest = ConsoleView.GuestSize;
            GuestSizeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    void UpdateScrollBars()
    {
        var (gw, gh) = ConsoleView.GuestSize;
        // Decided on the whole room, not what is left beside scroll bars already shown: otherwise, once the
        // window has grown to fit, the bars' own width keeps them there.
        var (fw, fh) = AreaSize;
        var dpi = VisualTreeHelper.GetDpi(this);
        int bw = (int)Math.Round(SystemParameters.VerticalScrollBarWidth * dpi.DpiScaleX);
        int bh = (int)Math.Round(SystemParameters.HorizontalScrollBarHeight * dpi.DpiScaleY);
        var shown = ShowingConsole && gw > 0;
        bool needH = shown && gw > fw, needV = shown && gh > fh;
        if (needH && !needV) needV = shown && gh > fh - bh;
        if (needV && !needH) needH = shown && gw > fw - bw;
        int aw = fw - (needV ? bw : 0), ah = fh - (needH ? bh : 0);
        Set(HScroll, needH, gw - aw, aw, ConsoleView.ScrollX);
        Set(VScroll, needV, gh - ah, ah, ConsoleView.ScrollY);

        static void Set(System.Windows.Controls.Primitives.ScrollBar bar, bool show, int max, int viewport, int value)
        {
            bar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;
            bar.Maximum = max;
            bar.ViewportSize = viewport;
            bar.LargeChange = viewport * 0.9;
            bar.SmallChange = 32;
            bar.Value = Math.Min(value, max);
        }
    }

    void Scroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        ConsoleView.SetScroll((int)HScroll.Value, (int)VScroll.Value);

    /// <summary>Puts the keyboard on the VM (when its tab is brought to the front).</summary>
    public void FocusConsole()
    {
        if (ShowingConsole) ConsoleView.FocusConsole();
    }

    public void SendCtrlAltDel() => ConsoleView.SendCtrlAltDel();

    /// <summary>Hands the VM's window back to the desktop (the GUI is closing, or the tab is).</summary>
    public void ReleaseConsole() => ConsoleView.Release();

    public void Relayout() => ConsoleView.Relayout();

    /// <summary>The window QEMU should create its screen in (0 if WPF hasn't made it yet).</summary>
    public IntPtr ConsoleContainer => ConsoleView.ContainerHandle;

    void PowerOn_Click(object sender, RoutedEventArgs e) => _main.StartVm(Vm);
    void PowerOnCd_Click(object sender, RoutedEventArgs e) => _main.StartVm(Vm, "cd");
    void PowerOnFloppy_Click(object sender, RoutedEventArgs e) => _main.StartVm(Vm, "floppy");
    void Settings_Click(object sender, RoutedEventArgs e) => _main.EditSettings(Vm);
    void InstallTools_Click(object sender, RoutedEventArgs e) => _main.InstallTools(Vm);
    void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(VmStore.VmDir(Vm.Name)) { UseShellExecute = true });
}
