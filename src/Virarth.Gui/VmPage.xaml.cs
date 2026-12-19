using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Virarth.Gui;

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
        ConsoleView.FullScreenKey += (_, _) => FullScreenKey?.Invoke(this, EventArgs.Empty);
        ScreenArea.SizeChanged += (_, _) => UpdateScrollBars();
        Loaded += (_, _) => Sync();
    }

    public bool ShowingConsole => ConsoleView.Visibility == Visibility.Visible;
    public PointerMode PointerMode => ShowingConsole ? ConsoleView.Mode : PointerMode.None;
    public bool MouseIntegration => ConsoleView.MouseIntegration;
    public QmpClient? Qmp => ConsoleView.Qmp;
    public int QemuProcessId => ConsoleView.QemuProcessId;
    public event EventHandler? PointerModeChanged;

    public event EventHandler? FullScreenKey;

    public event EventHandler? GuestSizeChanged;

    public (int W, int H) GuestSize => ConsoleView.GuestSize;

    /// <summary>Room for the screen incl. scroll bars, from the grid (adding bars to the Win32 size counted them twice).</summary>
    public (int W, int H) AreaSize
    {
        get
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            return ((int)Math.Round(ScreenArea.ActualWidth * dpi.DpiScaleX), (int)Math.Round(ScreenArea.ActualHeight * dpi.DpiScaleY));
        }
    }

    void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e) => Sync();

    public void Sync()
    {
        var wasConsole = ShowingConsole;
        var console = Vm.Running && ConsoleView.Adopt(Vm.Name);
        if (!Vm.Running) ConsoleView.Release();
        ConsoleView.Visibility = console ? Visibility.Visible : Visibility.Hidden;
        Summary.Visibility = console ? Visibility.Collapsed : Visibility.Visible;
        if (console && !wasConsole && IsVisible) ConsoleView.FocusConsole();
        UpdateScrollBars();
        // The first geometry arrives before the screen is shown; report it once it is.
        if (console && !wasConsole) { _lastGuest = default; OnGeometryChanged(); }
    }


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
        var (gw, gh) = ConsoleView.DisplaySize;
        // Decide on the whole room, or the bars' own width keeps them shown after fitting.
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

    public void FocusConsole()
    {
        if (ShowingConsole) ConsoleView.FocusConsole();
    }

    public void SendCtrlAltDel() => ConsoleView.SendCtrlAltDel();

    public void ReleaseConsole() => ConsoleView.Release();

    public void Relayout() => ConsoleView.Relayout();

    public bool Stretch
    {
        get => ConsoleView.Stretch;
        set => ConsoleView.Stretch = value;
    }

    public IntPtr ConsoleContainer => ConsoleView.ContainerHandle;

    void PowerOn_Click(object sender, RoutedEventArgs e) => _main.StartVm(Vm);
    void PowerOnCd_Click(object sender, RoutedEventArgs e) => _main.StartVm(Vm, "cd");
    void PowerOnFloppy_Click(object sender, RoutedEventArgs e) => _main.StartVm(Vm, "floppy");
    void Settings_Click(object sender, RoutedEventArgs e) => _main.EditSettings(Vm);
    void InstallTools_Click(object sender, RoutedEventArgs e) => _main.InstallTools(Vm);
    void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(VmStore.VmDir(Vm.Name)) { UseShellExecute = true });
}
