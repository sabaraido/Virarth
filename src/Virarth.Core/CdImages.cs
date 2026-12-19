namespace Virarth;

/// <summary>CD images as QEMU opens them: an ISO as raw, a CUE/BIN as Virarth's "cue" format with its audio tracks.</summary>
public static class CdImages
{
    /// <summary>The file QEMU gets for a CD image: for a .bin, the .cue of the same name if there is one.</summary>
    public static string ForQemu(string path)
    {
        if (path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
        {
            var cue = Path.ChangeExtension(path, ".cue");
            if (File.Exists(cue)) return cue;
        }
        return path;
    }

    public static string Format(string qemuPath) =>
        qemuPath.EndsWith(".cue", StringComparison.OrdinalIgnoreCase) ? "cue" : "raw";
}
