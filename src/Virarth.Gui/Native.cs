using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Virarth.Gui;

/// <summary>The Win32 calls needed to adopt QEMU's window into a tab.</summary>
static partial class Native
{
    public const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    public const long WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_POPUP = 0x80000000,
        WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000, WS_SYSMENU = 0x00080000,
        WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000, WS_CLIPCHILDREN = 0x02000000;
    public const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_FRAMECHANGED = 0x0020,
        SWP_NOSIZE = 0x0001, SWP_SHOWWINDOW = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern long GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern long SetWindowLong(IntPtr h, int i, long v);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool AdjustWindowRectExForDpi(ref RECT r, uint style, bool menu, uint exStyle, uint dpi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowEx(int exStyle, string cls, string? name, long style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr h);

    // Input for ConsoleHost
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] public static extern bool EnableWindow(IntPtr h, bool enable);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetFocus();

    // Low-level keyboard hook (keys Windows would otherwise act on itself, like the Windows key)
    public const int WH_KEYBOARD_LL = 13;
    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }
    public delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int id, LowLevelKeyboardProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] public static extern bool ClipCursor(ref RECT r);
    [DllImport("user32.dll", EntryPoint = "ClipCursor")] public static extern bool UnclipCursor(IntPtr none);
    [DllImport("user32.dll")] public static extern IntPtr SetCapture(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ReleaseCapture();
    [DllImport("user32.dll")] public static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] public static extern int ShowCursor(bool show);
    [DllImport("user32.dll")] public static extern IntPtr LoadCursor(IntPtr inst, IntPtr id);
    [DllImport("user32.dll")] public static extern short GetKeyState(int vk);
    [DllImport("imm32.dll")] public static extern bool ImmAssociateContextEx(IntPtr h, IntPtr imc, uint flags);
    public static readonly IntPtr IDC_ARROW = 32512;

    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr lParam);

    /// <summary>
    /// The window of the QEMU running this VM. QEMU titles it "QEMU (Virarth - name)" (GTK) or
    /// "QEMU (Virarth - name-0)" (SDL), with " - Press ... to exit grab" added while the mouse is grabbed.
    /// With <paramref name="parent"/>, only its child windows are searched: Virarth's QEMU creates its window
    /// inside the tab's container when the GUI starts it (VIRARTH_PARENT_HWND); otherwise it is a top-level window.
    /// </summary>
    public static IntPtr FindQemuWindow(string vmName, IntPtr parent = default)
    {
        var found = IntPtr.Zero;
        var sb = new StringBuilder(256);
        EnumWindowsProc check = (h, _) =>
        {
            // A child inside a hidden tab isn't "visible" yet, so its own WS_VISIBLE bit is what counts there
            // (QEMU's hidden windows for its text consoles are children too, and never get that bit).
            if (parent == IntPtr.Zero ? !IsWindowVisible(h) : (GetWindowLong(h, GWL_STYLE) & WS_VISIBLE) == 0) return true;
            sb.Clear();
            GetWindowText(h, sb, sb.Capacity);
            var title = sb.ToString();
            var prefix = $"QEMU (Virarth - {vmName}";
            if (!title.StartsWith(prefix) || title.Length <= prefix.Length || title[prefix.Length] is not (')' or '-'))
                return true;
            GetWindowThreadProcessId(h, out var pid);
            try
            {
                if (!Process.GetProcessById((int)pid).ProcessName.StartsWith("qemu-system")) return true;
            }
            catch (ArgumentException) { return true; }
            found = h;
            return false;
        };
        if (parent == IntPtr.Zero) EnumWindows(check, IntPtr.Zero);
        else EnumChildWindows(parent, check, IntPtr.Zero);
        GC.KeepAlive(check);
        return found;
    }
}
