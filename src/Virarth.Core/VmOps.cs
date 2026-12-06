using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Virarth;

/// <summary>What a VM is doing right now, as seen through its 'virarthctl start' process.</summary>
/// <param name="Agent">The agent's HELLO line ("virarth-agent 4 4.10.2222 932 hlt mouse") when connected.</param>
public sealed record VmState(bool Running, string? Agent)
{
    public static readonly VmState Stopped = new(false, null);
}

public sealed record Snapshot(string Tag, DateTime Date, string VmSize);

/// <param name="Now">The image went into the running VM at once.</param>
/// <param name="Floppy">The MS-DOS / Windows 3.1 Tools floppy (else the Windows 9x/NT Tools CD).</param>
/// <param name="VgaChanged">The VM's VGA was switched to std for the Tools' Windows 3.1 display driver.</param>
public sealed record ToolsResult(string Image, bool Now, bool Floppy, bool VgaChanged);

/// <summary>VM operations shared by the CLI and the GUI. Throws VirarthException with a message meant for the user.</summary>
public static partial class VmOps
{
    public static VmConfig Create(string name, Preset preset, int? ramMb = null, string? diskSize = null,
                                  string? speed = null, string? vga = null, bool sound = true, string? cpu = null,
                                  string? accel = null)
    {
        CheckName(name);
        if (VmStore.Exists(name)) throw new VirarthException($"VM '{name}' already exists.");
        var vm = VmConfig.FromPreset(name, preset);
        // NT 4.0 and Windows 2000 start on WHPX (the user's choice, 2026-12-05), where the host can run it
        vm.Accel = accel is not null ? CheckAccel(accel) : preset.Accel == "whpx" && WhpxAvailable() ? "whpx" : "tcg";
        if (ramMb is { } ram) vm.RamMb = CheckRam(ram);
        if (speed is not null) vm.Speed = CheckSpeed(speed);
        if (vga is not null) vm.Vga = CheckVga(vga);
        if (cpu is not null) vm.Cpu = CpuModels.Check(cpu, vm.Preset, vm.Accel);
        vm.Sound = sound;

        VmStore.Save(vm);
        // VRD: Virarth's own format, fast with writeback and safe when QEMU or the host dies (docs/vrd-format.md).
        if (Qemu.Run("qemu-img", ["create", "-q", "-f", "vrd", VmStore.DiskPath(name), diskSize ?? preset.DiskSize]) != 0)
            throw new VirarthException("qemu-img failed to create the disk.");
        return vm;
    }

    /// <summary>
    /// Reads a VM's settings file (a vm.json, from another Virarth or written by ExportConfig) for Import. Paths it
    /// names that are not on this PC (CD, floppy, shared folder) are dropped. Throws when it is not one.
    /// </summary>
    public static VmConfig ReadConfig(string path)
    {
        VmConfig? vm;
        try { vm = System.Text.Json.JsonSerializer.Deserialize<VmConfig>(File.ReadAllText(path)); }
        catch (System.Text.Json.JsonException) { vm = null; }
        if (vm is null || Presets.Find(vm.Preset) is null || vm.RamMb == 0)
            throw new VirarthException($"'{Path.GetFileName(path)}' is not a Virarth VM settings file (vm.json).");
        vm.LegacyQemu = null;
        if (vm.Cd is not null && !File.Exists(vm.Cd)) vm.Cd = null;
        if (vm.Floppy is not null && !File.Exists(vm.Floppy)) vm.Floppy = null;
        if (vm.Share is not null && !Directory.Exists(vm.Share)) vm.Share = null;
        return vm;
    }

    /// <summary>The disk image next to a settings file (a VM folder): disk.vrd or disk.qcow2, or null.</summary>
    public static string? DiskBeside(string configPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        return new[] { "disk.vrd", "disk.qcow2" }.Select(f => Path.Combine(dir, f)).FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Makes a VM from imported settings: everything as in the file, under a new name. With a disk (a copy of the one
    /// beside the settings file) Windows stays installed; otherwise a new empty disk of diskSize is made and the VM
    /// starts as not installed. The copy can take long: call it off the UI thread.
    /// </summary>
    public static VmConfig Import(VmConfig settings, string name, string? copyDisk, string diskSize)
    {
        CheckName(name);
        if (VmStore.Exists(name)) throw new VirarthException($"VM '{name}' already exists.");
        var vm = System.Text.Json.JsonSerializer.Deserialize<VmConfig>(System.Text.Json.JsonSerializer.Serialize(settings))!;
        vm.Name = name;
        CheckRam(vm.RamMb);
        if (vm.Accel == "whpx" && !WhpxAvailable()) vm.Accel = "tcg";
        vm.Cpu = CpuModels.Check(vm.Cpu, vm.Preset, vm.Accel);
        if (copyDisk is null) { vm.Installed = false; vm.FastCpuFixed = false; }
        VmStore.Save(vm);
        try
        {
            if (copyDisk is not null)
                File.Copy(copyDisk, Path.Combine(VmStore.VmDir(name), Path.GetFileName(copyDisk)));
            else if (Qemu.Run("qemu-img", ["create", "-q", "-f", "vrd", VmStore.DiskPath(name), diskSize]) != 0)
                throw new VirarthException("qemu-img failed to create the disk.");
        }
        catch
        {
            try { Directory.Delete(VmStore.VmDir(name), true); } catch (IOException) { }
            throw;
        }
        return vm;
    }

    /// <summary>Writes a VM's settings to a file another Virarth can import (the disk is not included).</summary>
    public static void ExportConfig(string name, string path)
    {
        var vm = VmStore.Load(name);
        vm.Installed = false; vm.FastCpuFixed = false;   // they describe the disk, which stays here
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(vm, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Changes the Windows the VM runs (after an upgrade in the guest, 95 → 98 say), so that what follows the
    /// preset follows the new one: the period speed, the Win95 fast-CPU cap, Win3.1's precise retrace and AdLib,
    /// Win2000's MPU-401, the Tools disk. The hardware (CPU, VGA, NIC, ACPI) stays, since the installed Windows has
    /// its drivers; only a CPU too old for the new Windows becomes the preset's. Returns a note for the user, or null.
    /// Takes effect at the next start.
    /// </summary>
    public static string? ChangePreset(VmConfig vm, string presetId)
    {
        var p = Presets.Find(presetId)
            ?? throw new VirarthException($"Unknown preset '{presetId}'. Choose one of: {string.Join(", ", Presets.All.Select(x => x.Id))}");
        if (p.Id == vm.Preset) return null;
        vm.Preset = p.Id;
        if (CpuModels.Find(vm.Cpu) is { } cpu && cpu.Generation < CpuModels.MinGeneration(p.Id))
        {
            vm.Cpu = CpuModels.Check(p.Cpu, p.Id, vm.Accel);
            return $"The CPU became {CpuModels.Describe(vm.Cpu)}: {p.Name} needs at least a Pentium.";
        }
        return null;
    }

    // The name becomes a folder, a named pipe and part of the QEMU window title.
    public static void CheckName(string name)
    {
        if (name.Length == 0 || name.Length > 40 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.Trim() != name || name.EndsWith('.'))
            throw new VirarthException($"'{name}' can't be used as a VM name (it becomes a folder name).");
    }

    public static int CheckRam(int mb) =>
        mb is >= 16 and <= 2048 ? mb : throw new VirarthException("RAM must be between 16 and 2048 MB.");

    public static string CheckSpeed(string speed) =>
        speed is "auto" or "off" || (int.TryParse(speed, out var s) && s is >= 0 and <= 10)
            ? speed : throw new VirarthException("speed must be auto, off or an icount shift from 0 to 10.");

    public static string CheckVga(string vga) =>
        vga is "cirrus" or "std" ? vga : throw new VirarthException("VGA must be cirrus or std.");

    public static string CheckAccel(string accel) =>
        accel is "tcg" or "whpx" ? accel : throw new VirarthException("accel must be tcg or whpx.");

    /// <summary>The Windows feature "Windows Hypervisor Platform" is on: its API DLL is there only then.</summary>
    public static bool WhpxAvailable() =>
        File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WinHvPlatform.dll"));

    /// <summary>A file or folder a VM's settings name that isn't there: Kind is "disk", "cd", "floppy" or "share".</summary>
    public sealed record MissingFile(string Kind, string Path);

    /// <summary>What the VM's settings point at that is missing (moved, deleted, on a drive not plugged in).</summary>
    public static List<MissingFile> MissingFiles(VmConfig vm)
    {
        var missing = new List<MissingFile>();
        var disk = VmStore.DiskPath(vm.Name);
        if (!File.Exists(disk)) missing.Add(new("disk", disk));
        if (vm.Cd is { } cd && !File.Exists(cd)) missing.Add(new("cd", cd));
        if (vm.Floppy is { } fd && !File.Exists(fd)) missing.Add(new("floppy", fd));
        if (vm.Share is { } share && !Directory.Exists(share)) missing.Add(new("share", share));
        return missing;
    }

    /// <summary>
    /// Why the VM can't start booting from <paramref name="boot"/>, or null. Booting from a CD or floppy that isn't
    /// there only got the BIOS's "no bootable device": the VM ran, nothing booted, and with no Tools agent a
    /// shutdown waited forever.
    /// </summary>
    public static string? CannotBoot(VmConfig vm, string boot)
    {
        var missing = MissingFiles(vm);
        if (missing.FirstOrDefault(m => m.Kind == "disk") is { } disk) return $"The VM's disk is missing: {disk.Path}";
        return boot switch
        {
            "cd" when vm.Cd is null => "There is no ISO in the CD drive to boot from.",
            "cd" when missing.Any(m => m.Kind == "cd") => $"The CD image to boot from is missing: {vm.Cd}",
            "floppy" when vm.Floppy is null => "There is no image in the floppy drive to boot from.",
            "floppy" when missing.Any(m => m.Kind == "floppy") => $"The floppy image to boot from is missing: {vm.Floppy}",
            _ => null,
        };
    }

    /// <summary>Asks the VM's 'virarthctl start' process over its control pipe; quick when it isn't running.</summary>
    public static VmState State(string name) => AgentBridge.TryRequest(name, "status", 300) switch
    {
        null => VmState.Stopped,
        "no-agent" => new VmState(true, null),
        var reply => new VmState(true, reply.StartsWith("agent ") ? reply[6..] : reply),
    };

    /// <summary>Asks the guest to shut down; false when the agent isn't connected.</summary>
    public static bool Shutdown(string name) => AgentBridge.TryRequest(name, "shutdown", 2000) == "ok";

    /// <summary>
    /// Why WHPX is not recommended for this OS (it still starts), or null. MS-DOS, Windows 3.1 and 9x lean on the
    /// 8086-era machine that WHPX handles worst: EMM386 got no EMS page frame, Windows 3.1's enhanced mode needed a
    /// QEMU fix to start at all, the native speed breaks old programs (Runtime error 200, Win95's fast-CPU
    /// protection error) and there is no period speed.
    /// </summary>
    public static string? WhpxNotRecommended(string preset) => preset is "win31" or "win95" or "win98" or "winme"
        ? "MS-DOS・Windows 3.1・Windows 9x（95・98・Me）の WHPX はサポート外です。起動はできますが、不具合があっても直しません（EMM386 の EMS が使えない、CPU が速すぎて古いソフトが止まる、当時並の速さにできない、などがわかっています）。TCG で使ってください。"
        : null;

    /// <summary>The CPU speed setting (VmConfig.CpuSpeed): normal or period.</summary>
    public static string CheckCpuSpeed(string speed) =>
        speed is "normal" or "period" ? speed : throw new VirarthException("cpu-speed must be normal or period.");

    /// <summary>
    /// Puts an ISO in the CD drive, or empties it (iso null), stopped or running: it is kept in vm.json, and a
    /// running VM's drive changes at once. Returns true when it was changed in a running VM.
    /// </summary>
    public static bool SetCd(string name, string? iso)
    {
        if (iso is not null)
        {
            iso = Path.GetFullPath(iso);
            if (!File.Exists(iso)) throw new VirarthException($"File not found: {iso}");
        }
        var vm = VmStore.Load(name);
        vm.Cd = iso;
        VmStore.Save(vm);
        var reply = AgentBridge.TryRequest(name, iso is null ? "eject" : $"cd {iso}", 15000);
        if (reply?.StartsWith("error ") == true)
            throw new VirarthException($"The CD could not be changed while '{name}' runs: {reply[6..]}");
        return reply == "ok";
    }

    /// <summary>
    /// Puts a floppy image (raw, e.g. a 1.44MB .img) in drive A:, or empties it (image null), like SetCd.
    /// Returns true when it was changed in a running VM.
    /// </summary>
    public static bool SetFloppy(string name, string? image)
    {
        if (image is not null)
        {
            image = Path.GetFullPath(image);
            if (!File.Exists(image)) throw new VirarthException($"File not found: {image}");
        }
        var vm = VmStore.Load(name);
        vm.Floppy = image;
        VmStore.Save(vm);
        var reply = AgentBridge.TryRequest(name, image is null ? "eject-floppy" : $"floppy {image}", 15000);
        if (reply?.StartsWith("error ") == true)
            throw new VirarthException($"The floppy could not be changed while '{name}' runs: {reply[6..]}");
        return reply == "ok";
    }

    /// <summary>
    /// Builds a fresh Virarth Tools CD for the VM and inserts it (at once if it runs). A running VM that has the
    /// previous Tools CD in its drive holds the ISO open, so that one is ejected before the file is rewritten.
    /// Windows 3.1 VMs get the MS-DOS Tools floppy in drive A: instead (Floppy true), and their VGA becomes "std":
    /// the Tools' display driver (WINVBE) drives QEMU's standard VGA and shows a broken screen on the Cirrus card.
    /// Returns the image, whether it went into a running VM, and whether the VGA was changed (QEMU picks that
    /// up at its next start: a running VM has to be powered off and started again before INSTALL sees it).
    /// </summary>
    public static ToolsResult InsertTools(string name)
    {
        var vm = VmStore.Load(name);
        if (vm.Preset == "win31")
        {
            var vgaChanged = vm.Vga != "std";
            if (vgaChanged)
            {
                vm.Vga = "std";
                VmStore.Save(vm);
            }
            var img = Tools.FloppyPath;
            if (vm.Floppy is { } fd && string.Equals(Path.GetFullPath(fd), img, StringComparison.OrdinalIgnoreCase))
                SetFloppy(name, null);
            Tools.BuildFloppy();
            return new(img, SetFloppy(name, img), true, vgaChanged);
        }
        var iso = Tools.IsoPath(vm.Passthrough3d);
        if (vm.Cd is { } cd && string.Equals(Path.GetFullPath(cd), iso, StringComparison.OrdinalIgnoreCase))
            SetCd(name, null);
        Tools.BuildIso(vm.Passthrough3d);
        return new(iso, SetCd(name, iso), false, false);
    }

    /// <summary>The Virarth Tools options the host can change (agent\virarthagent.c, SET): mouse integration,
    /// clipboard sharing, setting the clock at start, halting the CPU when idle. They live in the guest.</summary>
    public static readonly string[] ToolsOptions = ["mouse", "clip", "time", "idle"];

    /// <summary>
    /// The running guest's Virarth Tools options, plus "d3d" (wine9x in SYSTEM, chosen in the guest's setup).
    /// Null when the VM isn't running or its agent isn't connected.
    /// </summary>
    public static Dictionary<string, bool>? GetToolsOptions(string name)
    {
        var reply = AgentBridge.TryRequest(name, "options", 5000);
        if (reply is null or "no-agent") return null;
        if (!reply.StartsWith("opts ")) throw ToolsOptionError(name, reply);
        return reply[5..].Split(' ').Select(p => p.Split('=')).Where(kv => kv.Length == 2)
            .ToDictionary(kv => kv[0], kv => kv[1] == "1");
    }

    /// <summary>Changes a Virarth Tools option in the running guest, which keeps it. Returns true when it only
    /// takes effect after Windows restarts (turning mouse integration off).</summary>
    public static bool SetToolsOption(string name, string option, bool on)
    {
        if (!ToolsOptions.Contains(option))
            throw new VirarthException($"Unknown option '{option}' (one of: {string.Join(", ", ToolsOptions)}).");
        return AgentBridge.TryRequest(name, $"set {option} {(on ? 1 : 0)}", 5000) switch
        {
            "ok" => false,
            "ok restart" => true,
            null or "no-agent" => throw new VirarthException($"Virarth Tools is not connected in '{name}': start the VM and wait for Windows."),
            var reply => throw ToolsOptionError(name, reply),
        };
    }

    static VirarthException ToolsOptionError(string name, string reply) => new(reply == "old-agent"
        ? $"The Virarth Tools in '{name}' are too old to change options. Install the new ones (Virarth Tools CD)."
        : $"Virarth Tools in '{name}' did not take it: {reply}");

    /// <summary>Pulls the plug: QEMU exits at once and the guest's disk is left as after a power cut.</summary>
    public static bool Kill(string name) => AgentBridge.TryRequest(name, "kill", 2000) == "ok";

    public static void RequireStopped(string name)
    {
        if (State(name).Running) throw new VirarthException($"'{name}' is running. Shut it down first.");
    }

    // ---- disk conversion (qemu-img convert) ----

    /// <param name="OldDisk">Where the disk it replaced was kept (renamed, not deleted), or null.</param>
    /// <param name="LostSnapshots">Snapshots of the old disk that the new one doesn't have (convert copies only the
    /// current state).</param>
    public sealed record ConvertResult(string Disk, string? OldDisk, IReadOnlyList<string> LostSnapshots);

    /// <summary>
    /// Gives the VM a VRD disk. Without source: converts its own disk.qcow2 (VMs made before VRD). With source: a disk
    /// image from another emulator (VMware .vmdk, VirtualBox .vdi, Hyper-V / Virtual PC .vhd/.vhdx, qcow2, raw .img;
    /// qemu-img finds the format) becomes the VM's disk. The disk it replaces is renamed to *.old, never deleted.
    /// qemu-img writes its progress to the console.
    /// </summary>
    public static ConvertResult ConvertDisk(string name, string? source = null)
    {
        VmStore.Load(name);                                  // the VM must exist
        RequireStopped(name);
        var current = VmStore.DiskPath(name);
        if (source is null)
        {
            if (VmStore.DiskFormat(name) == "vrd")
                throw new VirarthException($"'{name}' already has a VRD disk. To bring in a disk from another emulator, add --from <image>.");
            source = current;
        }
        else
        {
            source = Path.GetFullPath(source);
            if (!File.Exists(source)) throw new VirarthException($"File not found: {source}");
            if (string.Equals(source, Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase))
                throw new VirarthException("That is the VM's own disk. Without --from, convert changes a qcow2 disk to VRD.");
        }

        var lost = new List<string>();
        if (File.Exists(current) && string.Equals(source, current, StringComparison.OrdinalIgnoreCase))
            try { lost.AddRange(Snapshots(name).Select(s => s.Tag)); } catch (VirarthException) { }

        var dir = VmStore.VmDir(name);
        var target = Path.Combine(dir, "disk.vrd");
        var temp = Path.Combine(dir, "disk.vrd.converting");
        File.Delete(temp);
        // No -f: qemu-img recognizes the format (a raw image too, with a warning). -p: progress.
        if (Qemu.Run("qemu-img", ["convert", "-p", "-O", "vrd", source, temp]) != 0)
        {
            File.Delete(temp);
            throw new VirarthException($"qemu-img could not convert {source}.");
        }

        string? old = null;
        if (File.Exists(current))
        {
            old = current + ".old";
            for (var i = 2; File.Exists(old); i++) old = $"{current}.old{i}";
            File.Move(current, old);
        }
        File.Move(temp, target);
        return new ConvertResult(target, old, lost);
    }

    /// <summary>The disk's size as the guest sees it, in bytes, or null if qemu-img can't tell (read with -U: works while running).</summary>
    public static long? DiskVirtualSize(string name)
    {
        try
        {
            var (code, output) = Qemu.Capture("qemu-img", ["info", "-U", "--output=json", VmStore.DiskPath(name)]);
            if (code != 0) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            return doc.RootElement.TryGetProperty("virtual-size", out var v) ? v.GetInt64() : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or System.ComponentModel.Win32Exception or VirarthException)
        {
            return null;
        }
    }

    // ---- offline disk snapshots (qemu-img) ----

    public static IReadOnlyList<Snapshot> Snapshots(string name)
    {
        var (code, output) = Qemu.Capture("qemu-img", ["snapshot", "-l", VmStore.DiskPath(name)]);
        if (code != 0) throw new VirarthException($"qemu-img could not read the snapshots:\n{output}");
        var list = new List<Snapshot>();
        foreach (var line in output.Split('\n'))
        {
            // "1         before-update      0 B 2026-10-29 21:04:05  0000:00:00.000  --"
            var m = SnapshotRow().Match(line);
            if (m.Success)
                list.Add(new Snapshot(m.Groups["tag"].Value,
                    DateTime.ParseExact(m.Groups["date"].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    m.Groups["size"].Value));
        }
        return list;
    }

    public static void SaveSnapshot(string name, string tag) => SnapshotAction(name, "-c", CheckTag(tag));
    public static void LoadSnapshot(string name, string tag) => SnapshotAction(name, "-a", tag);
    public static void DeleteSnapshot(string name, string tag) => SnapshotAction(name, "-d", tag);

    static string CheckTag(string tag) =>
        tag.Length is > 0 and <= 60 && !tag.Any(c => char.IsWhiteSpace(c) || c == ',')
            ? tag : throw new VirarthException("A snapshot name can't be empty or contain spaces or commas.");

    static void SnapshotAction(string name, string flag, string tag)
    {
        RequireStopped(name);
        var (code, output) = Qemu.Capture("qemu-img", ["snapshot", flag, tag, VmStore.DiskPath(name)]);
        if (code != 0) throw new VirarthException($"qemu-img snapshot failed:\n{output.Trim()}");
    }

    [GeneratedRegex(@"^\s*\S+\s+(?<tag>\S+)\s+(?<size>\d+(\.\d+)?\s*\S*B)\s+(?<date>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)")]
    private static partial Regex SnapshotRow();
}
