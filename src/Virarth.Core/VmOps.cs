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
                                  string? accel = null, string? soundCard = null)
    {
        CheckName(name);
        if (VmStore.Exists(name)) throw new VirarthException($"VM '{name}' already exists.");
        var vm = VmConfig.FromPreset(name, preset);
        // NT 4.0 and Windows 2000 default to WHPX when the host has it.
        vm.Accel = accel is not null ? CheckAccel(accel) : preset.Accel == "whpx" && WhpxAvailable() ? "whpx" : "tcg";
        if (ramMb is { } ram) vm.RamMb = CheckRam(ram);
        if (speed is not null) vm.Speed = CheckSpeed(speed);
        if (vga is not null) vm.Vga = CheckVga(vga);
        if (cpu is not null) vm.Cpu = CpuModels.Check(cpu, vm.Preset, vm.Accel);
        vm.Sound = sound;
        if (soundCard is not null) vm.SoundCard = CheckSoundCard(soundCard, vm.Preset);

        VmStore.Save(vm);
        // VRD: Virarth's own format, fast with writeback and safe when QEMU or the host dies (docs/vrd-format.md).
        if (Qemu.Run("qemu-img", ["create", "-q", "-f", "vrd", VmStore.DiskPath(name), diskSize ?? preset.DiskSize]) != 0)
            throw new VirarthException("qemu-img failed to create the disk.");
        return vm;
    }

    /// <summary>Reads a .vrx (or an old vm.json) for Import; paths not on this PC (CD, floppy, share) are dropped. Throws when it isn't one.</summary>
    public static VmConfig ReadConfig(string path)
    {
        VmConfig? vm;
        var text = File.ReadAllText(path);
        try { vm = Vrx.Looks(text) ? Vrx.Read(text) : System.Text.Json.JsonSerializer.Deserialize<VmConfig>(text); }
        catch (System.Text.Json.JsonException) { vm = null; }
        if (vm is not null && vm.Name.Length == 0) vm.Name = Path.GetFileNameWithoutExtension(path);
        if (vm is null || Presets.Find(vm.Preset) is null || vm.RamMb == 0)
            throw new VirarthException($"'{Path.GetFileName(path)}' is not a Virarth VM settings file (.vrx).");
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

    /// <summary>Makes a VM from imported settings under a new name, with a copy of the disk beside them or a new empty
    /// one (then not installed). Slow: call it off the UI thread.</summary>
    public static VmConfig Import(VmConfig settings, string name, string? copyDisk, string diskSize)
    {
        CheckName(name);
        if (VmStore.Exists(name)) throw new VirarthException($"VM '{name}' already exists.");
        var vm = System.Text.Json.JsonSerializer.Deserialize<VmConfig>(System.Text.Json.JsonSerializer.Serialize(settings))!;
        vm.Name = name;
        CheckRam(vm.RamMb);
        if (vm.Accel == "whpx" && !WhpxAvailable()) vm.Accel = "tcg";
        vm.Cpu = CpuModels.Check(vm.Cpu, vm.Preset, vm.Accel);
        // A new disk gets a new Windows: it can have the PnP BIOS device list from the start (Vm.PnpBios).
        if (copyDisk is null) { vm.Installed = false; vm.FastCpuFixed = false; vm.PnpBios = Presets.UsesPnpBios(vm.Preset); }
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
        vm.Disconnected = null; vm.RecentCds = null; vm.RecentFloppies = null;
        File.WriteAllText(path, Vrx.Write(vm), new System.Text.UTF8Encoding(true));
    }

    /// <summary>Changes the VM's Windows (e.g. after a 95 -> 98 upgrade): preset-dependent options follow, the hardware
    /// stays (a CPU too old becomes the preset's). Returns a note or null; takes effect at the next start.</summary>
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

    public static string CheckSoundCard(string card, string preset) =>
        card switch
        {
            "sb16" => card,
            "ac97" when Presets.AllowsAc97(preset) => card,
            "ac97" => throw new VirarthException("Windows 3.1 has no AC97 (a PCI card): keep the Sound Blaster 16."),
            _ => throw new VirarthException("The sound card must be sb16 or ac97."),
        };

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
        foreach (var disk in VmStore.Disks(vm))
            if (!File.Exists(disk)) missing.Add(new("disk", disk));
        if (vm.Cd is { } cd && vm.CdDrive && !File.Exists(cd)) missing.Add(new("cd", cd));
        if (vm.Cd2 is { } cd2 && vm.CdDrive && vm.CdDrive2 && !File.Exists(cd2)) missing.Add(new("cd", cd2));
        if (vm.Floppy is { } fd && vm.FloppyDrives > 0 && !File.Exists(fd)) missing.Add(new("floppy", fd));
        if (vm.FloppyB is { } fdb && vm.FloppyDrives > 1 && !File.Exists(fdb)) missing.Add(new("floppy", fdb));
        if (vm.Share is { } share && !Directory.Exists(share)) missing.Add(new("share", share));
        return missing;
    }

    /// <summary>Why the VM can't boot from <paramref name="boot"/> (e.g. a missing CD or floppy image), or null.</summary>
    public static string? CannotBoot(VmConfig vm, string boot)
    {
        var missing = MissingFiles(vm);
        if (missing.FirstOrDefault(m => m.Kind == "disk") is { } disk) return $"The VM's disk is missing: {disk.Path}";
        return boot switch
        {
            "cd" when !vm.CdDrive => "The VM has no CD drive (add one in its settings).",
            "floppy" when vm.FloppyDrives <= 0 => "The VM has no floppy drive (add one in its settings).",
            "disk" when VmStore.Disks(vm).Count == 0 => "The VM has no hard disk to boot from (add one in its settings, or boot from a CD).",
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

    /// <summary>Why WHPX is not recommended for this OS, or null: DOS, 3.1 and 9x lean on 8086-era behavior WHPX
    /// handles worst, native speed breaks old programs, and there is no period speed.</summary>
    public static string? WhpxNotRecommended(string preset) => preset is "win31" or "win95" or "win98" or "winme"
        ? "MS-DOS・Windows 3.1・Windows 9x（95・98・Me）の WHPX はサポート外です。起動はできますが、不具合があっても直しません（EMM386 の EMS が使えない、CPU が速すぎて古いソフトが止まる、当時並の速さにできない、などがわかっています）。TCG で使ってください。"
        : null;

    /// <summary>Why TCG is not recommended for this OS, or null: NT 4.0 and 2000 run well on WHPX.</summary>
    public static string? TcgNotRecommended(string preset) => preset is "nt4" or "win2000"
        ? "Windows NT 4.0・2000 のエミュレーション（TCG、当時並の速さも含む）は非推奨です。起動はできますが遅く、2000 では動画が乱れることがわかっています。この PC で WHPX が使えるなら、仮想化（WHPX）・速さノーマルにしてください。"
        : null;

    /// <summary>The CPU speed setting (VmConfig.CpuSpeed): normal or period.</summary>
    public static string CheckCpuSpeed(string speed, string preset) =>
        speed switch
        {
            "normal" => speed,
            "period" when Presets.AllowsPeriod(preset) => speed,
            "period" => throw new VirarthException("No period speed for Windows XP (a late-XP PC is faster than emulation can go)."),
            _ => throw new VirarthException("cpu-speed must be normal or period."),
        };

    public static int CheckCores(int cores) =>
        cores is >= 1 and <= 4 ? cores : throw new VirarthException("cores must be 1 to 4.");

    /// <summary>Sets or empties (iso null) the CD drive, in vm.json and at once if running; true when a running VM changed.</summary>
    public static bool SetCd(string name, string? iso, int drive = 0)
    {
        if (iso is not null)
        {
            iso = Path.GetFullPath(iso);
            if (!File.Exists(iso)) throw new VirarthException($"File not found: {iso}");
        }
        var vm = VmStore.Load(name);
        if (iso is not null && !vm.CdDrive) throw new VirarthException($"'{name}' has no CD drive. Add one in its settings.");
        if (drive == 1 && !(vm.CdDrive && vm.CdDrive2)) throw new VirarthException($"'{name}' has no second CD drive. Add one in its settings.");
        if (drive == 1) vm.Cd2 = iso; else vm.Cd = iso;
        if (iso is not null) vm.RecentCds = VmConfig.AddRecent(vm.RecentCds, iso);
        VmStore.Save(vm);
        var two = drive == 1 ? "2" : "";
        var reply = AgentBridge.TryRequest(name, iso is null ? "eject" + two : $"cd{two} {iso}", 15000);
        if (reply?.StartsWith("error ") == true)
            throw new VirarthException($"The CD could not be changed while '{name}' runs: {reply[6..]}");
        return reply == "ok";
    }

    /// <summary>Connects (inserts the chosen image) or disconnects (ejects, the image stays chosen) a running VM's drive:
    /// cd0, cd1, fd0, fd1. True when the VM took it.</summary>
    public static bool ConnectMedia(string name, string slot, bool connect)
    {
        var vm = VmStore.Load(name);
        var (image, insert, eject) = slot switch
        {
            "cd0" => (vm.Cd, "cd", "eject"), "cd1" => (vm.Cd2, "cd2", "eject2"),
            "fd0" => (vm.Floppy, "floppy", "eject-floppy"), "fd1" => (vm.FloppyB, "floppyb", "eject-floppyb"),
            _ => throw new ArgumentException(slot),
        };
        if (connect && image is null) return false;
        var reply = AgentBridge.TryRequest(name, connect ? $"{insert} {image}" : eject, 15000);
        if (reply?.StartsWith("error ") == true) throw new VirarthException($"The drive could not be changed while '{name}' runs: {reply[6..]}");
        return reply == "ok";
    }

    /// <summary>Like SetCd, for drive A: (image null empties it).</summary>
    public static bool SetFloppy(string name, string? image, int drive = 0)
    {
        if (image is not null)
        {
            image = Path.GetFullPath(image);
            if (!File.Exists(image)) throw new VirarthException($"File not found: {image}");
        }
        var vm = VmStore.Load(name);
        if (image is not null && vm.FloppyDrives <= drive) throw new VirarthException($"'{name}' has no floppy drive {(drive == 1 ? "B:" : "A:")}. Add one in its settings.");
        if (drive == 1) vm.FloppyB = image; else vm.Floppy = image;
        if (image is not null) vm.RecentFloppies = VmConfig.AddRecent(vm.RecentFloppies, image);
        VmStore.Save(vm);
        var b = drive == 1 ? "b" : "";
        var reply = AgentBridge.TryRequest(name, image is null ? "eject-floppy" + b : $"floppy{b} {image}", 15000);
        if (reply?.StartsWith("error ") == true)
            throw new VirarthException($"The floppy could not be changed while '{name}' runs: {reply[6..]}");
        return reply == "ok";
    }

    /// <summary>Builds a fresh Tools CD and inserts it (ejecting the old one first, which a running VM holds open). Windows
    /// 3.1 gets the DOS Tools floppy and VGA "std" instead (WINVBE breaks on Cirrus), applied at the next start.</summary>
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
        if (vm.Cd is { } cd && Tools.IsToolsIso(cd))
            SetCd(name, null);
        var iso = Tools.BuildIso(vm.Passthrough3d);
        return new(iso, SetCd(name, iso), false, false);
    }

    /// <summary>The Virarth Tools options the host can change (agent\virarthagent.c, SET): mouse integration,
    /// clipboard sharing, setting the clock at start, halting the CPU when idle. They live in the guest.</summary>
    public static readonly string[] ToolsOptions = ["mouse", "clip", "time", "idle"];

    /// <summary>The running guest's Tools options plus "d3d"; null when not running or the agent isn't connected.</summary>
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

    /// <summary>Saves the running VM for standby (Standby); throws when not running or saving failed (the VM goes on).</summary>
    public static void Standby(string name)
    {
        if (Virarth.Standby.Blocker(VmStore.Load(name)) is { } blocked) throw new VirarthException(blocked);
        switch (AgentBridge.TryRequest(name, "standby", 2000))
        {
            case null: throw new VirarthException($"VM '{name}' is not running.");
            case "ok": return;
            case var reply when reply.StartsWith("error "):
                throw new VirarthException($"The state of '{name}' could not be saved (the VM goes on): {reply[6..]}");
            case var reply: throw new VirarthException($"The state of '{name}' could not be saved: {reply}");
        }
    }

    /// <summary>Disk operations that would leave a saved standby state unusable wait until it is resumed or thrown away.</summary>
    public static void RequireNoStandby(string name)
    {
        if (Virarth.Standby.Exists(name))
            throw new VirarthException($"'{name}' is in standby: its saved state goes with the disk as it is. Start it (it resumes) and shut it down, "
                                       + $"or throw the state away (virarthctl standby {name} --discard), first.");
    }

    /// <summary>Pulls the plug: QEMU exits at once and the guest's disk is left as after a power cut.</summary>
    public static bool Kill(string name) => AgentBridge.TryRequest(name, "kill", 2000) == "ok";

    public static void RequireStopped(string name)
    {
        if (State(name).Running) throw new VirarthException($"'{name}' is running. Shut it down first.");
    }

    /// <param name="OldDisk">Where the disk it replaced was kept (renamed, not deleted), or null.</param>
    /// <param name="LostSnapshots">Snapshots the new disk lacks (convert copies only the current state).</param>
    public sealed record ConvertResult(string Disk, string? OldDisk, IReadOnlyList<string> LostSnapshots);

    /// <summary>Gives the VM a VRD disk: converts its own disk.qcow2, or imports source (vmdk, vdi, vhd/vhdx, qcow2, raw;
    /// qemu-img detects it). The disk it replaces is renamed to *.old, never deleted.</summary>
    public static ConvertResult ConvertDisk(string name, string? source = null)
    {
        VmStore.Load(name);                                  // the VM must exist
        RequireStopped(name);
        RequireNoStandby(name);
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

    /// <summary>Makes a new, empty VRD disk of <paramref name="sizeGb"/> GB in the VM's folder (disk2.vrd, disk3.vrd, ...)
    /// and returns its path. It takes no room on the host until the guest writes to it.</summary>
    public static string CreateExtraDisk(string name, int sizeGb)
    {
        if (sizeGb is < 1 or > 2048) throw new VirarthException("A new disk is 1 to 2048 GB.");
        var dir = VmStore.VmDir(name);
        Directory.CreateDirectory(dir);
        string path;
        for (var i = 2; File.Exists(path = Path.Combine(dir, $"disk{i}.vrd")); i++) { }
        if (Qemu.Capture("qemu-img", ["create", "-q", "-f", "vrd", path, $"{sizeGb}G"]).Code != 0)
            throw new VirarthException($"qemu-img could not create {path}.");
        return path;
    }

    /// <summary>The disk's size as the guest sees it, in bytes, or null if qemu-img can't tell (read with -U: works while running).</summary>
    public static long? DiskVirtualSize(string name) => DiskVirtualSizeOf(VmStore.DiskPath(name));

    /// <summary>The same for any disk file.</summary>
    public static long? DiskVirtualSizeOf(string path)
    {
        try
        {
            var (code, output) = Qemu.Capture("qemu-img", ["info", "-U", "--output=json", path]);
            if (code != 0) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            return doc.RootElement.TryGetProperty("virtual-size", out var v) ? v.GetInt64() : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or System.ComponentModel.Win32Exception or VirarthException)
        {
            return null;
        }
    }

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
        RequireNoStandby(name);
        var (code, output) = Qemu.Capture("qemu-img", ["snapshot", flag, tag, VmStore.DiskPath(name)]);
        if (code != 0) throw new VirarthException($"qemu-img snapshot failed:\n{output.Trim()}");
    }

    [GeneratedRegex(@"^\s*\S+\s+(?<tag>\S+)\s+(?<size>\d+(\.\d+)?\s*\S*B)\s+(?<date>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)")]
    private static partial Regex SnapshotRow();
}
