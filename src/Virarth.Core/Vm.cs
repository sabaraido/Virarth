using System.Text.Json;
using System.Text.Json.Serialization;

namespace Virarth;

/// <summary>Per-VM configuration, stored as vm.json next to the disk image.</summary>
public sealed class VmConfig
{
    public string Name { get; set; } = "";
    public string Preset { get; set; } = "";
    public string Cpu { get; set; } = "";
    public int RamMb { get; set; }
    public string Vga { get; set; } = "";
    public string Nic { get; set; } = "";
    public bool Acpi { get; set; }
    public string Speed { get; set; } = "";
    public bool Sound { get; set; } = true;
    /// <summary>"tcg" (everything emulated, default) or "whpx" (the host CPU runs guest code through
    /// Windows Hypervisor Platform; the CPU model is still reported as Cpu, but speed is native).</summary>
    public string Accel { get; set; } = "tcg";
    /// <summary>3D pass-through (qemu-3dfx Glide / OpenGL, and Direct3D through wine9x): the Tools CD carries the
    /// guest side, and QEMU shows the VM in its SDL window, which the 3D output is drawn into. The host side is in
    /// every VM (Virarth's QEMU always has the pass-through devices); this only decides what the guest gets.</summary>
    public bool Passthrough3d { get; set; }
    /// <summary>Before Virarth shipped one QEMU, the folder of the QEMU build a VM used; a qemu-3dfx build there
    /// meant 3D pass-through. Only read, so VmStore.Load can turn it into Passthrough3d.</summary>
    [JsonPropertyName("Qemu"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyQemu { get; set; }
    /// <summary>ISO kept in the CD drive across boots; null when the drive is empty.</summary>
    public string? Cd { get; set; }
    /// <summary>Floppy image (raw .img) kept in drive A: across boots; null when the drive is empty.</summary>
    public string? Floppy { get; set; }
    /// <summary>Host folder shown to the guest as an extra read-only FAT16 hard disk; null when not shared.</summary>
    public string? Share { get; set; }
    /// <summary>The mouse is a USB tablet (absolute pointer through the guest's HID driver) instead of PS/2.</summary>
    public bool UsbTablet { get; set; }
    /// <summary>"normal" (today's speed) or "period" (as fast as a CPU of the preset's time: Presets.PeriodIps).
    /// Chosen before the VM starts. Period runs on TCG with an instructions-per-second cap, also for a WHPX VM: WHPX has no
    /// way to slow the guest down (kicking its vCPU out often enough crashed the guest).</summary>
    public string CpuSpeed { get; set; } = "normal";

    /// <summary>Windows is installed: set the first time Virarth Tools' agent connects. Until then Windows 2000
    /// boots with QEMU's -win2k-hack, which its Setup needs (Qemu.BuildArgs).</summary>
    public bool Installed { get; set; }

    /// <summary>Windows 95 only: Virarth Tools have patched its fast-CPU timing bugs on disk (the agent's HELLO says
    /// "fastcpu"; agent 14 and later). Until then a win95 VM is held at period speed (Presets.SpeedCap).</summary>
    public bool FastCpuFixed { get; set; }

    [JsonIgnore] public bool PeriodSpeed => CpuSpeed == "period";
    /// <summary>Whether this run uses WHPX: only when chosen and not at period speed.</summary>
    [JsonIgnore] public bool RunsOnWhpx => Accel == "whpx" && !PeriodSpeed;

    public static VmConfig FromPreset(string name, Preset p) => new()
    {
        Name = name, Preset = p.Id, Cpu = p.Cpu, RamMb = p.RamMb,
        Vga = p.Vga, Nic = p.Nic, Acpi = p.Acpi, Speed = p.Speed, UsbTablet = p.UsbTablet,
    };
}

public static class VmStore
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string Home =>
        Environment.GetEnvironmentVariable("VIRARTH_HOME") is { Length: > 0 } h
            ? h
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Virarth");

    public static string VmDir(string name) => Path.Combine(Home, "vms", name);
    /// <summary>The VM's disk: disk.vrd (Virarth's own format, docs/vrd-format.md) for new VMs; VMs made
    /// before it keep their disk.qcow2.</summary>
    public static string DiskPath(string name)
    {
        var vrd = Path.Combine(VmDir(name), "disk.vrd");
        var qcow2 = Path.Combine(VmDir(name), "disk.qcow2");
        return !File.Exists(vrd) && File.Exists(qcow2) ? qcow2 : vrd;
    }

    /// <summary>QEMU's format name for the disk at DiskPath.</summary>
    public static string DiskFormat(string name) =>
        Path.GetExtension(DiskPath(name)).Equals(".qcow2", StringComparison.OrdinalIgnoreCase) ? "qcow2" : "vrd";
    static string ConfigPath(string name) => Path.Combine(VmDir(name), "vm.json");
    /// <summary>While the VM runs: the local TCP port of its QMP monitor (the GUI sends input through it).</summary>
    public static string QmpPortPath(string name) => Path.Combine(VmDir(name), "qmp.port");

    public static bool Exists(string name) => File.Exists(ConfigPath(name));

    public static VmConfig Load(string name)
    {
        if (!Exists(name)) throw new VirarthException($"VM '{name}' not found. See: virarthctl list");
        var vm = JsonSerializer.Deserialize<VmConfig>(File.ReadAllText(ConfigPath(name)))!;
        if (vm.LegacyQemu is not null) MigrateQemu(vm);
        return vm;
    }

    /// <summary>
    /// A VM from before Virarth shipped its own QEMU names a QEMU folder ("Qemu"). Every VM now runs the bundled
    /// one; a qemu-3dfx folder becomes 3D pass-through. Its marker file tells, or its name: the folder may be gone
    /// already (or still under ~/Kobox). Saved right away, so this happens once.
    /// </summary>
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
        File.WriteAllText(ConfigPath(vm.Name), JsonSerializer.Serialize(vm, Json));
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
