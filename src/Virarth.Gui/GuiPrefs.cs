using System.IO;

namespace Virarth.Gui;

/// <summary>gui.ini in Virarth's folder, one "name=value" per line.</summary>
static class GuiPrefs
{
    static string File => Path.Combine(VmStore.Home, "gui.ini");

    public static bool FullScreenScale
    {
        get => Get("fullscreen-scale") != "off";
        set => Set("fullscreen-scale", value ? "on" : "off");
    }

    public static bool FullScreenResolution
    {
        get => Get("fullscreen-resolution") != "off";
        set => Set("fullscreen-resolution", value ? "on" : "off");
    }

    public static bool ConfirmPowerOff
    {
        get => Get("confirm-poweroff") != "off";
        set => Set("confirm-poweroff", value ? "on" : "off");
    }

    static string? Get(string name)
    {
        try
        {
            foreach (var line in System.IO.File.ReadAllLines(File))
                if (line.StartsWith(name + "=")) return line[(name.Length + 1)..].Trim();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    static void Set(string name, string value)
    {
        try
        {
            var lines = System.IO.File.Exists(File) ? System.IO.File.ReadAllLines(File).Where(l => !l.StartsWith(name + "=")).ToList() : [];
            lines.Add($"{name}={value}");
            Directory.CreateDirectory(VmStore.Home);
            System.IO.File.WriteAllLines(File, lines);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
