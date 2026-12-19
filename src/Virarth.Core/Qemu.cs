using System.Diagnostics;

namespace Virarth;

/// <summary>Locates the QEMU binaries and turns a VmConfig into a command line.</summary>
public static class Qemu
{
    /// <summary>Only Virarth's own QEMU ("qemu" next to the exes) is used; VIRARTH_QEMU points elsewhere for testing.</summary>
    public static string Dir =>
        Environment.GetEnvironmentVariable("VIRARTH_QEMU") is { Length: > 0 } custom
            ? custom
            : Path.Combine(AppContext.BaseDirectory, "qemu");

    public static string Find(string exe)
    {
        var path = Path.Combine(Dir, exe + (OperatingSystem.IsWindows() ? ".exe" : ""));
        if (File.Exists(path)) return path;
        throw new VirarthException(Environment.GetEnvironmentVariable("VIRARTH_QEMU") is { Length: > 0 }
            ? $"{path} not found (VIRARTH_QEMU)."
            : $"Virarth's QEMU is missing ({path}). Reinstall Virarth.");
    }

    /// <param name="AgentPort">Local TCP port that COM1 is wired to for the guest agent, if any.</param>
    /// <param name="RpcPort">Local TCP port of the virarth-rpc device (the DOS shared folder, DosShareServer), if any.</param>
    public sealed record StartOptions(string? Cd, string? Floppy, string Boot, string? Display, int? AgentPort = null,
                                      int? RpcPort = null, string? FloppyB = null, string? Cd2 = null);

    /// <summary>The QEMU system emulator for a VM: QEMU's Windows builds only have WHPX in the x86_64 one.</summary>
    public static string SystemExe(VmConfig vm) => vm.RunsOnWhpx ? "qemu-system-x86_64" : "qemu-system-i386";

    public static List<string> BuildArgs(VmConfig vm, StartOptions o)
    {
        var whpx = vm.RunsOnWhpx;
        var a = new List<string>
        {
            "-name", $"Virarth - {vm.Name}",
            // WHPX kernel-irqchip=off: Hyper-V's APIC dropped the 8259-era interrupts 9x relies on, and hung NT 4.0's setup.
            // TCG: period speed and an unfixed Win95 use ips-limit, which only counts (unlike icount): Presets.SpeedCap.
            "-accel", whpx ? "whpx,kernel-irqchip=off"
                : Presets.SpeedCap(vm) is { } cap ? $"tcg,ips-limit={cap.Ips}" + (cap.Precise ? ",ips-precise=on" : "") : "tcg",
            // vmport=off: no vmmouse, so the GUI's relative movement goes through the PS/2 mouse.
            "-machine", $"pc,hpet=off,acpi={(vm.Acpi ? "on" : "off")}" + (vm.MouseIntegration ? "" : ",vmport=off"),
            "-cpu", CpuModels.QemuArg(vm.Cpu) + (Is9x(vm) ? ",-apic" : ""),
            "-m", $"{vm.RamMb}M",
            // One socket with N cores (XP Home takes one socket); DOS, 3.1 and 9x always get 1.
            "-smp", $"cores={(Is9x(vm) || vm.Preset == "win31" ? 1 : Math.Max(1, vm.Cores))},sockets=1",
            // Windows (9x and NT alike) keeps the RTC in local time.
            "-rtc", "base=localtime",
            // retrace=precise: DOS programs (JDISP.SYS) read 3DAh until two reads agree; QEMU's default flips the bit
            // on every read, so they hang.
            "-vga", vm.Vga + (vm.Preset is "win31" or "win95" or "win98" or "winme" ? ",retrace=precise" : ""),
            // The shared folder is reached through this network's NAT: \\10.0.2.2\<VM> (SmbServer).
            "-nic", vm.Network ? $"user,model={vm.Nic}" : "none",
        };
        AddExtraNics(a, vm);
        AddDisks(a, vm);

        // icount counts emulated instructions, so it only exists under TCG. Period speed uses ips-limit instead (above).
        if (!vm.PeriodSpeed && vm.Speed != "off" && !whpx)
            // No align=on: when the host can't keep up it only prints "guest is late" every second.
            a.AddRange(["-icount", vm.Speed == "auto" ? "shift=auto,sleep=on" : $"shift={vm.Speed},sleep=on"]);

        if (vm.Sound)
        {
            var driver = OperatingSystem.IsWindows() ? "dsound" : "sdl";
            // mpu401: Windows 2000's SB16 driver polls 330h until it times out without one (virarth-sb16-mpu401.patch).
            // A 46 ms DirectSound buffer keeps sound in step with video (23 ms hung QEMU).
            var audiodev = OperatingSystem.IsWindows() ? "dsound,id=snd0,out.buffer-length=46440" : $"{driver},id=snd0";
            a.AddRange(["-audiodev", audiodev, "-device", vm.UsesAc97
                ? "AC97,audiodev=snd0"
                : "sb16,audiodev=snd0" + (vm.Preset == "win2000" ? ",mpu401=0x330" : "")]);
            a[a.IndexOf("-machine") + 1] += ",pcspk-audiodev=snd0";
            // CD audio (a CUE/BIN image's music tracks) plays through the same sound (virarth-cue-cdda.patch).
            a.AddRange(["-global", "ide-cd.audiodev=snd0"]);
        }

        // The CD drive stays even when empty, so the guest's hardware doesn't change with the disc.
        if (vm.CdDrive)
        {
            var cd = o.Cd is null ? null : CdImages.ForQemu(o.Cd);
            a.AddRange(["-drive", cd is null
                ? "if=ide,index=2,media=cdrom"
                : $"file={RequireFile(cd)},if=ide,index=2,media=cdrom,format={CdImages.Format(cd)}"]);
            // The second CD drive is the secondary slave (QEMU names it ide1-cd1).
            if (vm.CdDrive2)
            {
                var cd2 = o.Cd2 is null ? null : CdImages.ForQemu(o.Cd2);
                a.AddRange(["-drive", cd2 is null
                    ? "if=ide,index=3,media=cdrom"
                    : $"file={RequireFile(cd2)},if=ide,index=3,media=cdrom,format={CdImages.Format(cd2)}"]);
            }
        }
        // With no floppy drives, a bare isa-fdc keeps QEMU from adding drive A.
        if (vm.FloppyDrives <= 0) a.AddRange(["-device", "isa-fdc"]);
        else
        {
            // An empty drive is otherwise a 2.88 MB one, and Windows 95's HSFLOP fails (code 10): its
            // sectors per track don't match the BIOS's 1.44 MB parameter table.
            a.AddRange(["-global", "isa-fdc.fallback=144"]);
            a.AddRange(["-drive", o.Floppy is null
                ? "if=floppy,index=0"
                : $"file={RequireFile(FloppyImages.ForQemu(o.Floppy))},if=floppy,index=0,format=raw"]);
            if (vm.FloppyDrives >= 2)
                a.AddRange(["-drive", o.FloppyB is null
                    ? "if=floppy,index=1"
                    : $"file={RequireFile(FloppyImages.ForQemu(o.FloppyB))},if=floppy,index=1,format=raw"]);
        }
        // LPT1 printer: QEMU writes to a spool file that PrinterSpool cuts into jobs.
        if (vm.Printer)
        {
            Directory.CreateDirectory(PrinterSpool.Folder(vm.Name));
            // The printer answers the guest's IEEE 1284 device ID request (virarth-lpt-1284.patch) with its model.
            var id = Environment.GetEnvironmentVariable("VIRARTH_PRINTER_DEVID") is { Length: > 0 } test ? test : PrinterModels.DeviceId(vm.PrinterModel);
            a.AddRange(["-chardev", $"file,id=lpt1,path={Esc(PrinterSpool.SpoolPath(vm.Name))}",
                        "-device", $"isa-parallel,chardev=lpt1,devid={Esc(id)}"]);
        }
        // OPL2 FM music at 388h, which DOS games expect next to a Sound Blaster (QEMU's SB16 has none).
        if (vm.Sound && vm.Preset == "win31") a.AddRange(["-device", "adlib,audiodev=snd0"]);
        if (vm.UsbTablet && Presets.AllowsUsbTablet(vm.Preset)) a.AddRange(["-usb", "-device", "usb-tablet"]);
        // The game port (Virarth's QEMU device). The GUI switches its 'input' off while the VM isn't in front (id joy0).
        if (vm.GameController is "pad" or "stick" or "sidewinder" or "3dpro")
            a.AddRange(["-device", $"virarth-gameport,id=joy0,kind={vm.GameController}"]);
        // -win2k-hack: Windows 2000 Setup fills the disk with empty logs when write interrupts come too early.
        // Only while installing (CD boot or not yet Installed), since it slows disk writes.
        if (vm.Preset == "win2000" && (o.Boot == "cd" || !vm.Installed)) a.Add("-win2k-hack");
        // Without ACPI QEMU has no PIIX4 power management for the APM power-off; Virarth's SeaBIOS writes 5F4h
        // instead, ending QEMU with ApmPowerOffExit.
        if (Is9x(vm) && !vm.Acpi) a.AddRange(["-device", "isa-debug-exit,iobase=0x5f4,iosize=1"]);
        // Virarth's SeaBIOS lists the motherboard devices through the PnP BIOS only when asked (Vm.PnpBios).
        if (vm.PnpBios) a.AddRange(["-fw_cfg", "name=opt/virarth/pnpbios,string=1"]);

        a.AddRange(["-boot", o.Boot switch
        {
            "cd" => "order=dc",
            "floppy" => "order=ac",
            _ => "order=c",
        }]);

        if (o.AgentPort is { } port)
            a.AddRange([
                "-chardev", $"socket,id=agent,host=127.0.0.1,port={port},server=on,wait=off",
                "-serial", "chardev:agent",
            ]);
        // DOS shared folder: VIRSF.EXE talks through ports 5F0h-5F3h (virarth-rpc) to DosShareServer.
        if (o.RpcPort is { } rpc)
            a.AddRange([
                "-chardev", $"socket,id=vrpc,host=127.0.0.1,port={rpc},server=on,wait=off",
                "-device", "virarth-rpc,chardev=vrpc",
            ]);

        // qemu-3dfx draws Glide/OpenGL into QEMU's SDL window and refuses any other display.
        var display = o.Display ?? (vm.Passthrough3d ? "sdl" : null);
        if (display is not null) a.AddRange(["-display", display]);
        return a;
    }

    /// <summary>9x uses only the 8259 PIC: with an APIC, a restart left LINT0 masked and the next boot hung.
    /// NT 4.0 and 2000 keep the APIC.</summary>
    public static bool Is9x(VmConfig vm) => vm.Preset is "win95" or "win98" or "winme";

    /// <summary>QEMU's exit code when the guest powered off through the APM BIOS of a VM without ACPI: the
    /// isa-debug-exit device ends QEMU with (value &lt;&lt; 1) | 1, and Virarth's SeaBIOS writes 0x2a.</summary>
    public const int ApmPowerOffExit = (0x2a << 1) | 1;

    // QEMU option values use ',' as a separator, so a literal comma is written as ',,'.
    static string Esc(string path) => path.Replace(",", ",,");

    static string RequireFile(string path) =>
        File.Exists(path) ? Esc(Path.GetFullPath(path)) : throw new VirarthException($"File not found: {path}");

    public static int Run(string exe, IEnumerable<string> args)
    {
        using var p = Start(exe, args);
        p.WaitForExit();
        return p.ExitCode;
    }

    /// <summary>Hard disks: the first on IDE (the secondary slave only without a second CD drive), the rest on an LSI 53C810
    /// SCSI controller. Without a CD drive the IDE disks are -device, else QEMU adds an empty CD drive.</summary>
    static void AddDisks(List<string> a, VmConfig vm)
    {
        var disks = VmStore.Disks(vm);
        (int Bus, int Unit)[] ide = [.. new (int, int)[] { (0, 0), (0, 1), (1, 1) }.Take(vm.IdeDiskSlots)];
        for (var i = 0; i < Math.Min(disks.Count, VmConfig.MaxDisks); i++)
        {
            var cache = DiskCache(VmStore.FormatOf(disks[i]));
            var file = $"file={Esc(disks[i])},{cache}";
            if (i < ide.Length)
            {
                var (bus, unit) = ide[i];
                // Same form as older VMs, so their standby state (Standby.Signature) still fits.
                if (vm.CdDrive) a.AddRange(["-drive", $"file={Esc(disks[i])},if=ide,index={bus * 2 + unit},media=disk,{cache}"]);
                else a.AddRange(["-drive", $"{file},if=none,id=ide{bus}-hd{unit}",
                                 "-device", $"ide-hd,drive=ide{bus}-hd{unit},bus=ide.{bus},unit={unit}"]);
                continue;
            }
            if (i == ide.Length) a.AddRange(["-device", "lsi53c810,id=scsi0"]);
            var id = i - ide.Length;
            a.AddRange(["-drive", $"{file},if=none,id=scsi0-hd{id}", "-device", $"scsi-hd,drive=scsi0-hd{id},bus=scsi0.0,scsi-id={id}"]);
        }
    }

    /// <summary>Extra NICs, each on its own NAT. ISA NE2000s get their own port and IRQ; PCI ones fixed slots at the end,
    /// so other PCI devices don't move and get found again as new hardware.</summary>
    static void AddExtraNics(List<string> a, VmConfig vm)
    {
        (string Io, int Irq)[] isa = [("0x320", 10), ("0x340", 11), ("0x360", 15)];
        for (var i = 1; i < vm.NicCount; i++)
        {
            var net = $"net=10.0.{2 + i}.0/24";
            if (vm.Nic == "ne2k_isa")
                a.AddRange(["-netdev", $"user,id=nic{i},{net}", "-device", $"ne2k_isa,netdev=nic{i},iobase={isa[i - 1].Io},irq={isa[i - 1].Irq}"]);
            else a.AddRange(["-netdev", $"user,id=nic{i},{net}", "-device", $"{vm.Nic},netdev=nic{i},addr=0x{0x17 + i:x}"]);
        }
    }

    static string DiskCache(string format) => format switch
    {
        // VRD flushes to the host every second itself, so writeback loses nothing when QEMU is killed.
        "vrd" => "format=vrd,cache.writeback=on",
        // qcow2 keeps its metadata in memory until a flush, which DOS and 9x never do: writethrough, or a killed
        // QEMU loses everything written since boot.
        "raw" => "format=raw,cache.writeback=off",
        _ => "format=qcow2,cache.writeback=off",
    };

    /// <summary>Runs a QEMU tool and returns its exit code with stdout and stderr together.</summary>
    public static (int Code, string Output) Capture(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(Find(exe))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            // Virarth's QEMU runs with the UTF-8 code page (virarth-utf8-manifest.patch), so its messages
            // (paths with Japanese folder names, say) are UTF-8, not the console's code page.
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi) ?? throw new VirarthException($"Failed to start {exe}");
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd() + err.Result;
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    /// <param name="workDir">Folder QEMU runs in; files it drops there (OpenGLide's OpenGLid.ini and
    /// OpenGLid.log under qemu-3dfx) then stay with the VM.</param>
    public static Process Start(string exe, IEnumerable<string> args, string? workDir = null)
    {
        var psi = new ProcessStartInfo(Find(exe)) { UseShellExecute = false };
        if (workDir is not null) psi.WorkingDirectory = workDir;
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        // QEMU's SDL window isn't DPI-aware, so Windows scaling blurs it; per-monitor awareness through SDL's
        // environment hints keeps the guest screen pixel-for-pixel.
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SDL_WINDOWS_DPI_AWARENESS") is null)
            psi.Environment["SDL_WINDOWS_DPI_AWARENESS"] = "permonitorv2";
        return Process.Start(psi) ?? throw new VirarthException($"Failed to start {exe}");
    }

    public static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public static string Quote(IEnumerable<string> args) =>
        string.Join(' ', args.Select(x => x.Contains(' ') || x.Contains('"') ? $"\"{x.Replace("\"", "\\\"")}\"" : x));
}
