using System.Diagnostics;

namespace Virarth.Gui;

/// <summary>
/// Starts VMs through virarthctl.exe ('virarthctl start'), which stays running for the life of the VM and bridges
/// the guest agent. The GUI only talks to it over its control pipe (VmOps.State/Shutdown/Kill), so VMs
/// keep running when the GUI is closed and show up again when it is reopened.
/// </summary>
public static class VmRunner
{
    public static string LogPath(string name) => Path.Combine(VmStore.VmDir(name), "virarth.log");

    static string VirarthExe =>
        Path.Combine(AppContext.BaseDirectory, "virarthctl.exe") is var p && File.Exists(p)
            ? p : throw new VirarthException($"virarthctl.exe not found next to the GUI ({AppContext.BaseDirectory}).");

    /// <param name="boot">"disk", or "cd" / "floppy" to boot from install media.</param>
    /// <param name="parent">The tab's window QEMU creates its screen in (VIRARTH_PARENT_HWND, read by Virarth's
    /// QEMU, see qemu-3dfx/virarth-sdl-parent.patch), or 0 for a window of its own that the GUI adopts later.</param>
    public static Process Start(string name, string boot = "disk", IntPtr parent = default)
    {
        // cmd's redirection gives virarthctl and QEMU real file handles for their output, so nothing breaks
        // when the GUI exits, and the log is there to show if the start fails.
        // SDL: a plain window without menus, which the GUI adopts into the VM's tab.
        // --from-gui: no "use the GUI" notice, and virarthctl doesn't open another GUI.
        var args = $"start \"{name}\" --display sdl --from-gui --boot {boot}";
        // The previous run's log stays as virarth.old.log: it tells how that run ended (a crash, a forced kill).
        try { File.Move(LogPath(name), Path.ChangeExtension(LogPath(name), ".old.log"), true); }
        catch (IOException) { }
        var psi = new ProcessStartInfo("cmd.exe", $"/d /c \"\"{VirarthExe}\" {args} > \"{LogPath(name)}\" 2>&1\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = VmStore.VmDir(name),
        };
        // Through cmd and virarthctl to QEMU, which inherit it.
        if (parent != IntPtr.Zero) psi.Environment["VIRARTH_PARENT_HWND"] = parent.ToInt64().ToString();
        else psi.Environment.Remove("VIRARTH_PARENT_HWND");
        return Process.Start(psi) ?? throw new VirarthException("Failed to start virarthctl.exe");
    }

    public static string LogTail(string name, int lines = 15)
    {
        try
        {
            using var f = new FileStream(LogPath(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var r = new StreamReader(f);
            return string.Join("\n", r.ReadToEnd().Split('\n').TakeLast(lines)).Trim();
        }
        catch (IOException) { return ""; }
    }
}
