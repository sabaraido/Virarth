using System.Text.Json;
using System.Text.Json.Serialization;

namespace Virarth;

/// <summary>Per-VM configuration, stored as &lt;name&gt;.vrx (Vrx) next to the disk image.</summary>
public sealed class VmConfig
{
    public string Name { get; set; } = "";
    public string Preset { get; set; } = "";
    public string Cpu { get; set; } = "";
    public int RamMb { get; set; }
    /// <summary>CPU cores (-smp cores=N). XP picks its HAL at Setup: installed with 1 it keeps 1 after a change.</summary>
    public int Cores { get; set; } = 1;
    public string Vga { get; set; } = "";
    public string Nic { get; set; } = "";
    public bool Acpi { get; set; }
    public string Speed { get; set; } = "";
    public bool Sound { get; set; } = true;
    /// <summary>"sb16" (default) or "ac97" (PCI); not for Windows 3.1 (Presets.AllowsAc97).</summary>
    public string SoundCard { get; set; } = "sb16";
    /// <summary>"tcg" (emulated, default) or "whpx" (Windows Hypervisor Platform; the CPU model is still Cpu).</summary>
    public string Accel { get; set; } = "tcg";
    /// <summary>3D pass-through (qemu-3dfx, wine9x): decides what the Tools CD gives the guest; QEMU draws in its SDL window.</summary>
    public bool Passthrough3d { get; set; }
    /// <summary>Legacy: only read, VmStore.Load turns it into Passthrough3d.</summary>
    [JsonPropertyName("Qemu"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyQemu { get; set; }
    /// <summary>Hard disks in boot order: names in the VM's folder, else full paths. Null means the VM's own disk
    /// (VmStore.DiskPath); empty, none. IDE takes the first ones (IdeDiskSlots), SCSI the rest.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Disks { get; set; }
    public const int MaxDisks = 10;
    /// <summary>The VM has a CD drive (the secondary IDE master). Off: no drive at all.</summary>
    public bool CdDrive { get; set; } = true;
    /// <summary>A second CD drive (the secondary IDE slave, which a third IDE disk has otherwise). Only with CdDrive.</summary>
    public bool CdDrive2 { get; set; }
    /// <summary>ISO kept in the CD drive across boots; null when the drive is empty.</summary>
    public string? Cd { get; set; }
    /// <summary>ISO kept in the second CD drive; null when empty.</summary>
    public string? Cd2 { get; set; }
    /// <summary>The IDE places the hard disks get: primary master and slave, and the secondary slave unless the second
    /// CD drive is there. The rest go on SCSI.</summary>
    [JsonIgnore] public int IdeDiskSlots => CdDrive && CdDrive2 ? 2 : 3;
    /// <summary>Floppy drives: 0, 1 (A:) or 2 (A: and B:).</summary>
    public int FloppyDrives { get; set; } = 1;
    /// <summary>Floppy image (raw .img) kept in drive A: across boots; null when the drive is empty.</summary>
    public string? Floppy { get; set; }
    /// <summary>Floppy image kept in drive B: (when FloppyDrives is 2); null when empty.</summary>
    public string? FloppyB { get; set; }
    /// <summary>What is left unconnected at power on (the image stays chosen): cd0, cd1, fd0, fd1, net.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Disconnected { get; set; }
    public bool ConnectsAtStart(string slot) => Disconnected?.Contains(slot) != true;
    public void SetConnectsAtStart(string slot, bool on)
    {
        Disconnected ??= [];
        Disconnected.Remove(slot);
        if (!on) Disconnected.Add(slot);
        if (Disconnected.Count == 0) Disconnected = null;
    }
    /// <summary>Images used in this VM, newest first.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RecentCds { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RecentFloppies { get; set; }
    /// <summary>Where this VM's image dialogs open: the folder of the image in use, else of the last one used.</summary>
    public string ImageFolder(bool cd) =>
        Path.GetDirectoryName(cd ? Cd ?? Cd2 ?? RecentCds?.FirstOrDefault() : Floppy ?? FloppyB ?? RecentFloppies?.FirstOrDefault()) ?? "";
    public static List<string> AddRecent(List<string>? list, string image) =>
        [image, .. (list ?? []).Where(i => !string.Equals(i, image, StringComparison.OrdinalIgnoreCase)).Take(7)];
    /// <summary>The network adapter (Nic) is plugged in. Off: no network card.</summary>
    public bool Network { get; set; } = true;
    /// <summary>How many network adapters (all of the Nic model) when more than one; null is one. Only with Network.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? NetworkAdapters { get; set; }
    public const int MaxNetworkAdapters = 4;
    /// <summary>The number of network adapters the VM has (0 without Network).</summary>
    [JsonIgnore] public int NicCount => Network ? Math.Clamp(NetworkAdapters ?? 1, 1, MaxNetworkAdapters) : 0;
    /// <summary>A printer on LPT1: print jobs go to the VM's "printer" folder (PrinterSpool).</summary>
    public bool Printer { get; set; }
    /// <summary>The LPT1 printer model (PrinterModels); null is PostScript.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrinterModel { get; set; }
    /// <summary>What is made of each print job besides the job file itself: "pdf" (null, the default), "png" (a
    /// picture of each page), "both" or "none".</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrintOutput { get; set; }
    /// <summary>Host folder shared with the guest; null when not shared.</summary>
    public string? Share { get; set; }
    /// <summary>The mouse is a USB tablet (absolute pointer through the guest's HID driver) instead of PS/2.</summary>
    public bool UsbTablet { get; set; }
    /// <summary>Absolute pointer (vmmouse, the agent on NT 4.0, or the USB tablet). Off: vmport=off and relative PS/2
    /// movement only, e.g. while XP Setup has no USB driver. Taken at start.</summary>
    public bool MouseIntegration { get; set; } = true;
    /// <summary>Game port controller: "off", "pad", "stick", "sidewinder" (SideWinder GamePad) or "3dpro"
    /// (SideWinder 3D Pro). Taken at start.</summary>
    public string GameController { get; set; } = "off";
    /// <summary>"normal" or "period" (Presets.PeriodIps). Period runs on TCG with an IPS cap, also for a WHPX VM:
    /// WHPX can't slow the guest down.</summary>
    public string CpuSpeed { get; set; } = "normal";

    /// <summary>Set when the Tools agent first connects; until then Windows 2000 boots with -win2k-hack.</summary>
    public bool Installed { get; set; }

    /// <summary>Windows 95's fast-CPU bugs are patched on disk ("fastcpu"); until then it is capped (Presets.SpeedCap).</summary>
    public bool FastCpuFixed { get; set; }

    /// <summary>Virarth's SeaBIOS lists motherboard devices through the PnP BIOS so 9x without ACPI finds the PCI bus.
    /// Off for older 9x VMs, whose Windows would then see those devices twice.</summary>
    public bool PnpBios { get; set; }

    /// <summary>This run gets the AC97 (a vm.json that says ac97 on Windows 3.1, after a preset change, gets the SB16).</summary>
    [JsonIgnore] public bool UsesAc97 => Sound && SoundCard == "ac97" && Presets.AllowsAc97(Preset);
    /// <summary>For the user: "Sound Blaster 16", "AC97" or null when there is no sound.</summary>
    [JsonIgnore] public string? SoundName => !Sound ? null : UsesAc97 ? "AC97" : "Sound Blaster 16";
    [JsonIgnore] public bool PeriodSpeed => CpuSpeed == "period" && Presets.AllowsPeriod(Preset);
    /// <summary>Whether this run uses WHPX: only when chosen and not at period speed.</summary>
    [JsonIgnore] public bool RunsOnWhpx => Accel == "whpx" && !PeriodSpeed;

    public static VmConfig FromPreset(string name, Preset p) => new()
    {
        Name = name, Preset = p.Id, Cpu = p.Cpu, RamMb = p.RamMb,
        Vga = p.Vga, Nic = p.Nic, Acpi = p.Acpi, Speed = p.Speed, UsbTablet = p.UsbTablet,
        PnpBios = Presets.UsesPnpBios(p.Id), SoundCard = p.SoundCard, Cores = p.Cores,
    };
}

public static class VmStore
{

    public static string Home =>
        Environment.GetEnvironmentVariable("VIRARTH_HOME") is { Length: > 0 } h
            ? h
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Virarth");

    public static string VmDir(string name) => Path.Combine(Home, "vms", name);
    /// <summary>The full paths of the VM's hard disks (VmConfig.Disks), in order.</summary>
    public static List<string> Disks(VmConfig vm) =>
        vm.Disks is null ? [DiskPath(vm.Name)] : vm.Disks.Select(d => Path.Combine(VmDir(vm.Name), d)).ToList();

    /// <summary>The disk Windows boots from (the first), or null when the VM has none.</summary>
    public static string? MainDisk(VmConfig vm) => Disks(vm).FirstOrDefault();

    /// <summary>How a disk path is kept in VmConfig.Disks: its name when it is in the VM's folder.</summary>
    public static string DiskEntry(string name, string path)
    {
        var full = Path.GetFullPath(path);
        return string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(VmDir(name)), StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileName(full) : full;
    }

    /// <summary>QEMU's format name for a disk file: qcow2 by its extension, a raw image (.img, .ima) as raw, else VRD.</summary>
    public static string FormatOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".qcow2" => "qcow2",
        ".img" or ".ima" or ".raw" => "raw",
        _ => "vrd",
    };

    public static string DiskPath(string name)
    {
        var vrd = Path.Combine(VmDir(name), "disk.vrd");
        var qcow2 = Path.Combine(VmDir(name), "disk.qcow2");
        return !File.Exists(vrd) && File.Exists(qcow2) ? qcow2 : vrd;
    }

    /// <summary>QEMU's format name for the disk at DiskPath.</summary>
    public static string DiskFormat(string name) =>
        Path.GetExtension(DiskPath(name)).Equals(".qcow2", StringComparison.OrdinalIgnoreCase) ? "qcow2" : "vrd";
    public static string ConfigPath(string name) => Path.Combine(VmDir(name), name + Vrx.Extension);
    /// <summary>The settings file before .vrx; Load turns it into one.</summary>
    static string JsonPath(string name) => Path.Combine(VmDir(name), "vm.json");
    /// <summary>While the VM runs: the local TCP port of its QMP monitor (the GUI sends input through it).</summary>
    public static string QmpPortPath(string name) => Path.Combine(VmDir(name), "qmp.port");

    public static bool Exists(string name) => File.Exists(ConfigPath(name)) || File.Exists(JsonPath(name));

    public static VmConfig Load(string name)
    {
        if (!Exists(name)) throw new VirarthException($"VM '{name}' not found. See: virarthctl list");
        if (!File.Exists(ConfigPath(name)))
        {
            var old = JsonSerializer.Deserialize<VmConfig>(File.ReadAllText(JsonPath(name)))!;
            old.Name = name;
            Save(old);
            try { File.Move(JsonPath(name), JsonPath(name) + ".old", true); }
            catch (IOException) { }
        }
        var vm = Vrx.Read(ReadShared(ConfigPath(name)));
        vm.Name = name;
        if (vm.LegacyQemu is not null) MigrateQemu(vm);
        return vm;
    }

    // The GUI and virarthctl read while the other writes: retry a moment on a sharing violation.
    static string ReadShared(string path)
    {
        for (var i = 0; ; i++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException) when (i < 20 && File.Exists(path)) { Thread.Sleep(25); }
        }
    }

    /// <summary>Migrates a VM from before the bundled QEMU: a qemu-3dfx folder (marker file or name) becomes Passthrough3d.</summary>
    static void MigrateQemu(VmConfig vm)
    {
        var dir = vm.LegacyQemu!;
        var was3dfx = File.Exists(Path.Combine(dir, "qemu-3dfx.txt"))
            || Path.GetFileName(dir.TrimEnd('\\', '/')).Equals("qemu-3dfx", StringComparison.OrdinalIgnoreCase);
        if (was3dfx) vm.Passthrough3d = true;
        vm.LegacyQemu = null;
        Save(vm);
        try
        {
            File.AppendAllText(Path.Combine(VmDir(vm.Name), "virarth.log"),
                $"virarth: the VM's own QEMU ({dir}) is no longer used; it runs Virarth's QEMU"
                + (was3dfx ? ", with 3D pass-through on.\n" : ".\n"));
        }
        catch (IOException) { }   // the log is held open while the VM runs; the setting is what matters
    }

    public static void Save(VmConfig vm)
    {
        Directory.CreateDirectory(VmDir(vm.Name));
        var path = ConfigPath(vm.Name);
        var temp = path + ".tmp";
        File.WriteAllText(temp, Vrx.Write(vm), new System.Text.UTF8Encoding(true));
        File.Move(temp, path, true);
    }

    public static IEnumerable<VmConfig> List()
    {
        var dir = Path.Combine(Home, "vms");
        if (!Directory.Exists(dir)) yield break;
        foreach (var d in Directory.GetDirectories(dir).Order())
        {
            var name = Path.GetFileName(d);
            if (Exists(name)) yield return Load(name);
        }
    }
}

public sealed class VirarthException(string message) : Exception(message);
