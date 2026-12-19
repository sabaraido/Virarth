using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Virarth.Gui;

public enum PointerMode
{
    None,
    Absolute,
    Released,
    Captured,
}

/// <summary>Hosts QEMU's window (another process) in the GUI; input goes over QMP. Release() hands it back.</summary>
public sealed class ConsoleHost : HwndHost
{
    public int ScrollX { get; private set; }
    public int ScrollY { get; private set; }

    public void SetScroll(int x, int y)
    {
        ScrollX = x;
        ScrollY = y;
        Layout();
    }

    public (int W, int H) GuestSize => (_nativeW, _nativeH);

    public (int W, int H) DisplaySize => (_setW, _setH);

    bool _stretch, _stretchChanged;

    // Full screen: largest whole-number scale that fits (SDL scales nearest-pixel).
    public bool Stretch
    {
        get => _stretch;
        set
        {
            if (_stretch == value) return;
            _stretch = value;
            _stretchChanged = true;
            Layout();
        }
    }

    public (int W, int H) AreaSize
    {
        get
        {
            if (_container == IntPtr.Zero) return (0, 0);
            Native.GetClientRect(_container, out var c);
            return (c.Right, c.Bottom);
        }
    }

    public event EventHandler? GeometryChanged;

    const int WM_SETFOCUS = 0x0007, WM_KILLFOCUS = 0x0008, WM_SETCURSOR = 0x0020, WM_MOUSEMOVE = 0x0200,
        WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205,
        WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208, WM_MOUSEWHEEL = 0x020A, WM_CAPTURECHANGED = 0x0215,
        WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105,
        WM_GETDLGCODE = 0x0087, DLGC_WANTALLKEYS = 0x0004, WM_VIRARTH_RESIZE = 0x8000 + 0x56;  // WM_APP + 56h

    IntPtr _container, _qemu;
    long _qemuStyle;
    string? _vmName;
    QmpClient? _qmp;

    public QmpClient? Qmp => _qmp is { Connected: true } q ? q : null;
    int _nativeW, _nativeH, _setW, _setH;
    (int, int) _lastArea;
    bool _absolute, _captured, _guestChanged;
    bool _integration = true;

    public bool MouseIntegration => _integration;
    readonly HashSet<int> _keysDown = [];
    readonly DispatcherTimer _layout = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly DispatcherTimer _mice = new() { Interval = TimeSpan.FromSeconds(1) };

    public event EventHandler? ModeChanged;

    /// <summary>Ctrl+Alt+Enter (full screen); the Enter never reaches the VM.</summary>
    public event EventHandler? FullScreenKey;

    public ConsoleHost()
    {
        _layout.Tick += (_, _) => Layout();
        _mice.Tick += async (_, _) => await PollMouseMode();
    }

    public bool HasConsole => _qemu != IntPtr.Zero && Native.IsWindow(_qemu);

    public int QemuProcessId => HasConsole ? Native.ProcessOf(_qemu) : 0;

    public IntPtr ContainerHandle => _container;

    public PointerMode Mode =>
        _qmp is null ? PointerMode.None : Abs ? PointerMode.Absolute : _captured ? PointerMode.Captured : PointerMode.Released;

    // Absolute pointer via QMP, or through the agent (NT 4.0).
    AgentPointer? _agentPtr;
    bool _agentPtrOn;
    int _ptrX, _ptrY, _ptrButtons;
    bool Abs => _absolute || _agentPtrOn;
    // Ctrl+Alt with mouse integration: mouse and keyboard stay with the host until the screen is clicked.
    bool _absReleased;
    bool ViaAgent => !_absolute && _agentPtrOn && !_captured;

    void StartAgentPointer(string vmName)
    {
        _agentPtr?.Dispose();
        var ptr = _agentPtr = new AgentPointer(vmName);
        ptr.AvailableChanged += on => Dispatcher.BeginInvoke(() =>
        {
            if (_agentPtr != ptr || _agentPtrOn == on) return;
            _agentPtrOn = on;
            _ptrButtons = 0;
            if (on) EndCapture();
            ModeChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    void StopAgentPointer()
    {
        _agentPtr?.Dispose();
        _agentPtr = null;
        _agentPtrOn = false;
    }

    void PointerTo(double fx, double fy)
    {
        if (!ViaAgent) { _qmp!.MoveAbsolute(fx, fy); return; }
        _ptrX = (int)Math.Round(Math.Clamp(fx, 0, 1) * 65535);
        _ptrY = (int)Math.Round(Math.Clamp(fy, 0, 1) * 65535);
        _agentPtr?.Send(_ptrX, _ptrY, _ptrButtons);
    }

    void PointerButton(string button, bool down)
    {
        if (!ViaAgent) { _qmp!.Button(button, down); return; }
        var bit = button switch { "left" => 1, "right" => 2, _ => 4 };
        _ptrButtons = down ? _ptrButtons | bit : _ptrButtons & ~bit;
        _agentPtr?.Send(_ptrX, _ptrY, _ptrButtons);
    }

    void PointerWheel(bool up)
    {
        if (!ViaAgent)
        {
            var wheel = up ? "wheel-up" : "wheel-down";
            _qmp!.Button(wheel, true);
            _qmp.Button(wheel, false);
            return;
        }
        _agentPtr?.Send(_ptrX, _ptrY, _ptrButtons, up ? 1 : -1);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        // SS_BLACKRECT | SS_NOTIFY static as the parent of QEMU's window.
        const long SS_BLACKRECT = 0x04, SS_NOTIFY = 0x100;
        _container = Native.CreateWindowEx(0, "static", null,
            Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_CLIPCHILDREN | SS_BLACKRECT | SS_NOTIFY,
            0, 0, 100, 100, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        // Keys go to the VM as scancodes; the host's IME must not turn them into text first.
        Native.ImmAssociateContextEx(_container, IntPtr.Zero, 0);
        return new HandleRef(this, _container);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        Release();
        Native.DestroyWindow(hwnd.Handle);
    }

    public bool Adopt(string vmName)
    {
        if (HasConsole) return true;
        if (_container == IntPtr.Zero) return false;
        // Started from this GUI, QEMU's window is already our child; otherwise it is top-level.
        var qemu = Native.FindQemuWindow(vmName, _container);
        if (qemu == IntPtr.Zero) qemu = Native.FindQemuWindow(vmName);
        if (qemu == IntPtr.Zero) return false;

        _qemu = qemu;
        _vmName = vmName;
        try { _integration = VmStore.Load(vmName).MouseIntegration; }
        catch (Exception) { _integration = true; }   // no vm.json
        // Count QEMU's outer size as set by us, so the first layout doesn't take it for a new resolution.
        Native.GetClientRect(qemu, out var client);
        Native.GetWindowRect(qemu, out var outer);
        (_nativeW, _nativeH) = (client.Right, client.Bottom);
        (_setW, _setH) = (outer.Right - outer.Left, outer.Bottom - outer.Top);
        _qemuStyle = Native.GetWindowLong(qemu, Native.GWL_STYLE);
        // A window created as our child has no top-level style: give it SDL's.
        if ((_qemuStyle & Native.WS_CHILD) != 0)
            _qemuStyle = (_qemuStyle & ~Native.WS_CHILD) | Native.WS_CAPTION | Native.WS_THICKFRAME | Native.WS_SYSMENU
                         | Native.WS_MINIMIZEBOX | Native.WS_MAXIMIZEBOX;
        var style = _qemuStyle & ~(Native.WS_POPUP | Native.WS_CAPTION | Native.WS_THICKFRAME | Native.WS_SYSMENU
                                   | Native.WS_MINIMIZEBOX | Native.WS_MAXIMIZEBOX);
        Native.SetWindowLong(qemu, Native.GWL_STYLE, style | Native.WS_CHILD | Native.WS_VISIBLE);
        Native.SetParent(qemu, _container);
        // Take input over only if this QEMU has a QMP port.
        if (File.Exists(VmStore.QmpPortPath(vmName))) Native.EnableWindow(qemu, false);
        Layout(frameChanged: true);
        _layout.Start();
        _mice.Start();
        _ = PollMouseMode();
        if (_integration) StartAgentPointer(vmName);
        return true;
    }

    public void Release()
    {
        _layout.Stop();
        _mice.Stop();
        RemoveKeyboardHook();
        EndCapture();
        ReleaseKeys();
        _qmp?.GameportInput(true);
        _qmp?.Dispose();
        _qmp = null;
        _absolute = false;
        StopAgentPointer();
        if (!HasConsole) { _qemu = IntPtr.Zero; return; }
        Native.GetWindowRect(_qemu, out var r);
        Native.EnableWindow(_qemu, true);
        Native.SetParent(_qemu, IntPtr.Zero);
        Native.SetWindowLong(_qemu, Native.GWL_STYLE, _qemuStyle);
        // QEMU sizes the client area; the frame comes on top.
        var size = new Native.RECT { Right = _nativeW, Bottom = _nativeH };
        Native.AdjustWindowRectExForDpi(ref size, (uint)_qemuStyle, false,
            (uint)Native.GetWindowLong(_qemu, Native.GWL_EXSTYLE), Native.GetDpiForWindow(_qemu));
        Native.SetWindowPos(_qemu, IntPtr.Zero, r.Left, r.Top, size.Right - size.Left, size.Bottom - size.Top,
            (_nativeW > 0 ? 0 : Native.SWP_NOSIZE) | Native.SWP_NOZORDER | Native.SWP_FRAMECHANGED | Native.SWP_SHOWWINDOW);
        _qemu = IntPtr.Zero;
        ModeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void FocusConsole()
    {
        if (_container != IntPtr.Zero) Native.SetFocus(_container);
    }

    public void SendCtrlAltDel() => _qmp?.SendKeys("ctrl", "alt", "delete");


    public void Relayout() => Layout();

    bool _inLayout;

    void Layout(bool frameChanged = false)
    {
        if (!HasConsole) { Release(); return; }
        // Moving QEMU's window can re-enter here via WM_VIRARTH_RESIZE; leave that pass to the next.
        if (_inLayout) return;
        _inLayout = true;
        try { LayoutCore(frameChanged); } finally { _inLayout = false; }
    }

    void LayoutCore(bool frameChanged)
    {
        Native.GetClientRect(_container, out var c);
        Native.GetWindowRect(_qemu, out var q);
        int w = q.Right - q.Left, h = q.Bottom - q.Top;
        // A size we didn't set is the new resolution; not while stretched (a half-way size would be enlarged again).
        var changed = _guestChanged;
        // SDL thinks it already has this size; a one-pixel-smaller size first forces a real resize.
        var nudge = _guestChanged || frameChanged || _stretchChanged;
        if (_stretchChanged) changed = true;
        _guestChanged = _stretchChanged = false;
        if (!_stretch && (w, h) != (_setW, _setH) && (w, h) != (_setW - 1, _setH - 1)) { changed |= (w, h) != (_nativeW, _nativeH); _nativeW = w; _nativeH = h; }
        if (_nativeW <= 0 || _nativeH <= 0 || c.Right <= 0 || c.Bottom <= 0) return;
        if ((c.Right, c.Bottom) != _lastArea) { _lastArea = (c.Right, c.Bottom); changed = true; }

        _setW = _nativeW;
        _setH = _nativeH;
        if (_stretch)
        {
            var scale = Math.Min((double)c.Right / _nativeW, (double)c.Bottom / _nativeH);
            if (scale >= 1) scale = Math.Floor(scale);
            _setW = Math.Max(1, (int)Math.Round(_nativeW * scale));
            _setH = Math.Max(1, (int)Math.Round(_nativeH * scale));
        }
        ScrollX = Math.Clamp(ScrollX, 0, Math.Max(0, _setW - c.Right));
        ScrollY = Math.Clamp(ScrollY, 0, Math.Max(0, _setH - c.Bottom));
        int x = _setW <= c.Right ? (c.Right - _setW) / 2 : -ScrollX;
        int y = _setH <= c.Bottom ? (c.Bottom - _setH) / 2 : -ScrollY;
        if (nudge)
            Native.SetWindowPos(_qemu, IntPtr.Zero, x, y, _setW - 1, _setH - 1, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        Native.SetWindowPos(_qemu, IntPtr.Zero, x, y, _setW, _setH,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | (frameChanged ? Native.SWP_FRAMECHANGED : 0));
        if (changed) GeometryChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Layout();
    }


    async Task PollMouseMode()
    {
        if (_vmName is null) return;
        if (_qmp is null || !_qmp.Connected)
        {
            var name = _vmName;
            _qmp?.Dispose();
            _qmp = await Task.Run(() => QmpClient.TryConnect(name));
            if (_qmp is null) return;
            if (Native.GetFocus() == _container) InstallKeyboardHook();
            _qmp.GameportInput(Native.GetFocus() == _container);
        }
        await PollGuestSize();
        // Without integration a USB tablet is bypassed: click to capture, relative to PS/2.
        if (_qmp is null || await _qmp.IsAbsoluteAsync() is not { } guestAbsolute) return;
        var absolute = guestAbsolute && _integration;
        if (absolute == _absolute) return;
        _absolute = absolute;
        if (absolute) EndCapture();
        ModeChanged?.Invoke(this, EventArgs.Empty);
    }

    // SDL's resize doesn't reach a child window, so the resolution is also polled over QMP.
    async Task PollGuestSize()
    {
        if (_qmp is null || _vmName is null) return;
        var file = Path.Combine(Path.GetTempPath(), $"virarth-{_vmName}-screen.ppm");
        if (await _qmp.ScreenSizeAsync(file) is not { } size || !HasConsole || size == (_nativeW, _nativeH)) return;
        (_nativeW, _nativeH) = size;
        _guestChanged = true;
        Layout();
    }

    void BeginCapture()
    {
        if (_captured || _qemu == IntPtr.Zero) return;
        _captured = true;
        Native.SetCapture(_container);
        // WM_SETCURSOR isn't sent while we hold the capture, so hide the host cursor here.
        Native.SetCursor(IntPtr.Zero);
        Native.ShowCursor(false);
        Native.GetWindowRect(_qemu, out var r);
        Native.ClipCursor(ref r);
        CenterCursor();
        ModeChanged?.Invoke(this, EventArgs.Empty);
    }

    void EndCapture()
    {
        if (!_captured) return;
        _captured = false;
        Native.ShowCursor(true);
        Native.UnclipCursor(IntPtr.Zero);
        Native.ReleaseCapture();
        ModeChanged?.Invoke(this, EventArgs.Empty);
    }

    (int X, int Y) CenterCursor()
    {
        Native.GetWindowRect(_qemu, out var r);
        var center = ((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
        Native.SetCursorPos(center.Item1, center.Item2);
        return center;
    }


    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // virarth-sdl-parent.patch posts the new resolution on a mode switch.
        if (msg == WM_VIRARTH_RESIZE && _qemu != IntPtr.Zero)
        {
            int w = (int)wParam.ToInt64(), h = (int)lParam.ToInt64();
            if (w > 0 && h > 0 && (w, h) != (_nativeW, _nativeH))
            {
                (_nativeW, _nativeH) = (w, h);
                _guestChanged = true;
                Layout();
            }
            handled = true;
            return IntPtr.Zero;
        }
        if (_qemu == IntPtr.Zero || _qmp is null) return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
        switch (msg)
        {
            case WM_GETDLGCODE:
                handled = true;
                return DLGC_WANTALLKEYS;
            case WM_SETCURSOR:
                Native.SetCursor(_captured || (Abs && !_absReleased && CursorOverScreen())
                    ? IntPtr.Zero : Native.LoadCursor(IntPtr.Zero, Native.IDC_ARROW));
                handled = true;
                return 1;
            case WM_MOUSEMOVE:
                OnMouseMove((short)(lParam.ToInt64() & 0xffff), (short)((lParam.ToInt64() >> 16) & 0xffff));
                handled = true;
                return IntPtr.Zero;
            case WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN:
                Native.SetFocus(_container);
                if (_absReleased) { _absReleased = false; handled = true; return IntPtr.Zero; }
                if (!Abs && !_captured) { BeginCapture(); handled = true; return IntPtr.Zero; }
                if (Abs && !CursorOverScreen()) { handled = true; return IntPtr.Zero; }
                OnMouseMove((short)(lParam.ToInt64() & 0xffff), (short)((lParam.ToInt64() >> 16) & 0xffff));
                PointerButton(msg == WM_LBUTTONDOWN ? "left" : msg == WM_RBUTTONDOWN ? "right" : "middle", true);
                handled = true;
                return IntPtr.Zero;
            case WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP:
                if ((Abs && !_absReleased) || _captured)
                    PointerButton(msg == WM_LBUTTONUP ? "left" : msg == WM_RBUTTONUP ? "right" : "middle", false);
                handled = true;
                return IntPtr.Zero;
            case WM_MOUSEWHEEL:
                if ((Abs && !_absReleased) || _captured) PointerWheel(((short)((wParam.ToInt64() >> 16) & 0xffff)) > 0);
                handled = true;
                return IntPtr.Zero;
            case WM_SETFOCUS:
                InstallKeyboardHook();
                _qmp?.GameportInput(true);
                break;
            case WM_KILLFOCUS:
                RemoveKeyboardHook();
                _qmp?.GameportInput(false);
                EndCapture();
                ReleaseKeys();
                break;
            case WM_CAPTURECHANGED when _captured && lParam != _container:
                EndCapture();
                break;
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    bool CursorOverScreen()
    {
        Native.GetCursorPos(out var p);
        Native.GetWindowRect(_qemu, out var q);
        return p.X >= q.Left && p.X < q.Right && p.Y >= q.Top && p.Y < q.Bottom;
    }

    int _lastX = -1, _lastY = -1;

    void OnMouseMove(int x, int y)
    {
        Native.GetWindowRect(_qemu, out var q);
        var origin = new Native.POINT();
        Native.ClientToScreen(_container, ref origin);
        if (_captured)
        {
            var p = new Native.POINT { X = x, Y = y };
            Native.ClientToScreen(_container, ref p);
            var (cx, cy) = ((q.Left + q.Right) / 2, (q.Top + q.Bottom) / 2);
            int dx = p.X - cx, dy = p.Y - cy;
            if (dx == 0 && dy == 0) return;            // re-centring
            var scale = _nativeW > 0 && _setW > 0 ? (double)_nativeW / _setW : 1;
            _qmp!.MoveRelative((int)Math.Round(dx * scale), (int)Math.Round(dy * scale));
            CenterCursor();
        }
        else if (Abs && !_absReleased)
        {
            if (x == _lastX && y == _lastY) return;
            _lastX = x; _lastY = y;
            int qx = q.Left - origin.X, qy = q.Top - origin.Y, qw = q.Right - q.Left, qh = q.Bottom - q.Top;
            if (qw <= 1 || qh <= 1) return;
            if (x < qx || x >= qx + qw || y < qy || y >= qy + qh) return;
            PointerTo((double)(x - qx) / (qw - 1), (double)(y - qy) / (qh - 1));
        }
    }

    // Taking every key here keeps WPF's shortcuts out of the VM's typing.
    protected override bool TranslateAcceleratorCore(ref MSG msg, ModifierKeys modifiers)
    {
        if (_qmp is null || _qemu == IntPtr.Zero) return false;
        var down = msg.message is WM_KEYDOWN or WM_SYSKEYDOWN;
        if (!down && msg.message is not (WM_KEYUP or WM_SYSKEYUP)) return false;

        var lp = msg.lParam.ToInt64();
        int scan = (int)((lp >> 16) & 0xff);
        var extended = ((lp >> 24) & 1) != 0;
        // Windows reports NumLock as E0 45 and Pause as plain 45; the PC scancodes are the other way round.
        if (scan == 0x45) extended = !extended;
        if (scan == 0) return true;
        var qnum = scan | (extended ? 0x80 : 0);

        if (msg.wParam.ToInt64() == 0x0D /* VK_RETURN */ && !_keysDown.Contains(qnum))
        {
            if (down && IsDown(0x11 /* VK_CONTROL */) && IsDown(0x12 /* VK_MENU */))
            {
                FullScreenKey?.Invoke(this, EventArgs.Empty);
                return true;
            }
            if (!down) return true;   // Enter of Ctrl+Alt+Enter going up
        }

        if (down && IsDown(0x11 /* VK_CONTROL */) && IsDown(0x12 /* VK_MENU */))
        {
            if (_captured) EndCapture();
            else if (Abs && scan is 0x1d or 0x38)
            {
                _qmp.Key(qnum, down);
                ReleaseKeys();
                _absReleased = true;
                Native.SetCursor(Native.LoadCursor(IntPtr.Zero, Native.IDC_ARROW));
                if (Window.GetWindow(this) is { } w) Native.SetFocus(new System.Windows.Interop.WindowInteropHelper(w).Handle);
                ModeChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
        }

        if (down) _keysDown.Add(qnum); else _keysDown.Remove(qnum);
        _qmp.Key(qnum, down);
        return true;
    }

    static bool IsDown(int vk) => (Native.GetKeyState(vk) & 0x8000) != 0;

    // Win/Apps/Ctrl+Esc go to the VM via a low-level hook while it has the keyboard; Ctrl+Alt+Del can't be taken.

    IntPtr _hook;
    Native.LowLevelKeyboardProc? _hookProc;   // kept referenced while installed

    void InstallKeyboardHook()
    {
        if (_hook != IntPtr.Zero || _qmp is null) return;
        _hookProc = KeyboardHook;
        _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _hookProc, Native.GetModuleHandle(null), 0);
    }

    void RemoveKeyboardHook()
    {
        if (_hook == IntPtr.Zero) return;
        Native.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    IntPtr KeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && _qmp is not null && Native.GetFocus() == _container)
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            const uint VK_ESCAPE = 0x1B, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_APPS = 0x5D;
            if (k.vkCode is VK_LWIN or VK_RWIN or VK_APPS || (k.vkCode == VK_ESCAPE && IsDown(0x11 /* VK_CONTROL */)))
            {
                var down = (k.flags & 0x80) == 0;                      // LLKHF_UP
                var qnum = (int)(k.scanCode & 0xff) | ((k.flags & 0x01) != 0 ? 0x80 : 0);   // LLKHF_EXTENDED
                if (down) _keysDown.Add(qnum); else _keysDown.Remove(qnum);
                _qmp.Key(qnum, down);
                return 1;
            }
        }
        return Native.CallNextHookEx(_hook, code, wParam, lParam);
    }

    // Keys still held when focus leaves would stay down in the guest.
    void ReleaseKeys()
    {
        if (_qmp is not null)
            foreach (var k in _keysDown) _qmp.Key(k, false);
        _keysDown.Clear();
    }
}
