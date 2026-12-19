using System.Diagnostics;

namespace Virarth.Gui;

/// <summary>Starts VMs via 'virarthctl start', which outlives the GUI; the GUI only uses its control pipe.</summary>
public static class VmRunner
{
    public static string LogPath(string name) => Path.Combine(VmStore.VmDir(name), "virarth.log");

    static string VirarthExe =>
        Path.Combine(AppContext.BaseDirectory, "virarthctl.exe") is var p && File.Exists(p)
            ? p : throw new VirarthException($"virarthctl.exe not found next to the GUI ({AppContext.BaseDirectory}).");

    /// <param name="parent">Window QEMU creates its screen in (VIRARTH_PARENT_HWND), or 0.</param>
    public static Process Start(string name, string boot = "disk", IntPtr parent = default, bool noResume = false)
    {
        // cmd's redirection gives virarthctl and QEMU real file handles, so nothing breaks when the GUI exits.
        // --from-gui: no "use the GUI" notice and no second GUI.
        var args = $"start \"{name}\" --display sdl --from-gui --boot {boot}" + (noResume ? " --no-resume" : "");
        try { File.Move(LogPath(name), Path.ChangeExtension(LogPath(name), ".old.log"), true); }
        catch (IOException) { }
        var psi = new ProcessStartInfo("cmd.exe", $"/d /c \"\"{VirarthExe}\" {args} > \"{LogPath(name)}\" 2>&1\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = VmStore.VmDir(name),
        };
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
