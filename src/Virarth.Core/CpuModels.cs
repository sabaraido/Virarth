using System.Runtime.Intrinsics.X86;

namespace Virarth;

/// <summary>
/// A real CPU the guest can be shown: a QEMU base model plus CPUID overrides (vendor, family/model/stepping,
/// brand string, feature flags), so the guest sees the same chip on every host.
/// </summary>
/// <param name="Id">Stored in vm.json as Cpu. The ids of the plain QEMU models (486, pentium, ...) are the values
/// VMs had before the choice existed, so they keep the exact same CPU.</param>
/// <param name="Generation">4 = 486, 5 = Pentium class, 6 = P6 class; the OS minimums compare against it.</param>
public sealed record CpuModel(string Id, string Name, string Vendor, int Generation, string QemuArg, string Features);

public static class CpuModels
{
    public static readonly CpuModel[] All =
    [
        new("486", "Intel 486", "GenuineIntel", 4, "486", "—"),
        new("pentium-classic", "Intel Pentium", "GenuineIntel", 5, "pentium,-mmx,model=2,stepping=12", "—"),
        // QEMU's "pentium" is the P55C (family 5, model 4), with MMX.
        new("pentium", "Intel Pentium MMX", "GenuineIntel", 5, "pentium", "MMX"),
        new("k6-2", "AMD K6-2", "AuthenticAMD", 5,
            "pentium,vendor=AuthenticAMD,family=5,model=8,stepping=12,+3dnow,xlevel=0x80000005,model-id=AMD-K6(tm) 3D processor",
            "MMX, 3DNow!"),
        // The 6x86MX reports family 6, model 0 (it was sold as a Pentium II rival).
        new("6x86mx", "Cyrix 6x86MX", "CyrixInstead", 5, "pentium,vendor=CyrixInstead,family=6,model=0,stepping=2", "MMX"),
        new("pentium2", "Intel Pentium II", "GenuineIntel", 6, "pentium2", "MMX"),
        new("pentium3", "Intel Pentium III", "GenuineIntel", 6, "pentium3", "MMX, SSE"),
        new("athlon", "AMD Athlon", "AuthenticAMD", 6, "athlon,model-id=AMD Athlon(tm) Processor", "MMX, 3DNow!, SSE"),
    ];

    public static CpuModel? Find(string id) =>
        All.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The -cpu value; an id that isn't in the list (hand-edited vm.json) goes to QEMU as it is.</summary>
    public static string QemuArg(string id) => Find(id)?.QemuArg ?? id;

    public static string Describe(string id) => Find(id)?.Name ?? id;

    /// <summary>The oldest CPU generation the preset's Windows installs on.</summary>
    public static int MinGeneration(string preset) => preset is "winme" or "win2000" ? 5 : 4;

    /// <summary>The host CPU's vendor string; under WHPX the guest gets this one whatever -cpu says.</summary>
    public static string? HostVendor()
    {
        if (!X86Base.IsSupported) return null;
        var (_, ebx, ecx, edx) = X86Base.CpuId(0, 0);
        Span<byte> b = stackalloc byte[12];
        BitConverter.TryWriteBytes(b[..4], ebx);
        BitConverter.TryWriteBytes(b[4..8], edx);
        BitConverter.TryWriteBytes(b[8..], ecx);
        return System.Text.Encoding.ASCII.GetString(b);
    }

    /// <summary>Null when the CPU fits the VM; else why not, in English for the CLI.</summary>
    public static string? Problem(string id, string preset, string accel)
    {
        if (Find(id) is not { } cpu) return $"Unknown CPU '{id}'. Choose one of: {string.Join(", ", All.Select(c => c.Id))}";
        if (cpu.Generation < MinGeneration(preset))
            return $"{Presets.Find(preset)?.Name ?? preset} needs at least a Pentium.";
        if (accel == "whpx" && HostVendor() is { } host && host != cpu.Vendor)
            return $"With WHPX the host CPU runs the guest, and it is {host}: choose a CPU from the same maker, or use TCG.";
        return null;
    }

    public static string Check(string id, string preset, string accel) =>
        Problem(id, preset, accel) is { } p ? throw new VirarthException(p) : Find(id)!.Id;
}
