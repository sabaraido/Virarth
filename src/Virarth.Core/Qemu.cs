using System.Diagnostics;

namespace Virarth;

/// <summary>Locates the QEMU binaries and turns a VmConfig into a command line.</summary>
public static class Qemu
{
    /// <summary>
    /// Virarth runs only its own QEMU, in "qemu" next to its programs (qemu-3dfx/build-qemu11.sh and package.sh):
    /// it has fixes the official build lacks (the 16-bit jmp wrap that hung Japanese MS-DOS with EMS) and the
    /// qemu-3dfx pass-through devices. Another QEMU (PATH, Program Files) would run the same VM a little differently,
    /// so none is looked for. VIRARTH_QEMU points elsewhere, for trying a new build.
    /// </summary>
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
                                      int? RpcPort = null);

    /// <summary>The QEMU system emulator for a VM: QEMU's Windows builds only have WHPX in the x86_64 one.</summary>
    public static string SystemExe(VmConfig vm) => vm.RunsOnWhpx ? "qemu-system-x86_64" : "qemu-system-i386";

    public static List<string> BuildArgs(VmConfig vm, StartOptions o)
    {
        var whpx = vm.RunsOnWhpx;
        var a = new List<string>
        {
            "-name", $"Virarth - {vm.Name}",
            // tcg: pure emulation, the guest never sees the host CPU.
            // whpx: guest code runs on the host CPU; -cpu still sets what CPUID reports.
            // kernel-irqchip=off: QEMU emulates the interrupt controllers itself; with Hyper-V's
            // APIC the 8259-era interrupts Win9x relies on (e.g. the serial port) weren't delivered.
            // (Windows 2000 boots no faster with it on: its slow WHPX boot is the boot screen, see the README.)
            // kernel-irqchip=on for NT 4.0: its HAL drives the local APIC (the IRQL is the APIC's TPR), and with
            // QEMU's APIC its setup hung in the GUI part (an interrupt left in service); Hyper-V's APIC has no such
            // trouble, and the serial port (Virarth Tools' agent) works with it on NT (tried on Windows 2000).
            // Period speed: TCG capped at so many instructions a second (Virarth's QEMU, virarth-ips-limit.patch).
            // It only counts, unlike icount, so the guest doesn't slow down further while it draws on the screen,
            // and the clock stays real time (no icount: Speed is not used). An unfixed Windows 95 is capped at "off"
            // too, and keeps to the cap over short spans (ips-precise): Presets.SpeedCap.
            "-accel", whpx ? $"whpx,kernel-irqchip={(vm.Preset == "nt4" ? "on" : "off")}"
                : Presets.SpeedCap(vm) is { } cap ? $"tcg,ips-limit={cap.Ips}" + (cap.Precise ? ",ips-precise=on" : "") : "tcg",
            "-machine", $"pc,hpet=off,acpi={(vm.Acpi ? "on" : "off")}",
            "-cpu", CpuModels.QemuArg(vm.Cpu) + (Is9x(vm) ? ",-apic" : ""),
            "-m", $"{vm.RamMb}M",
            // Windows (9x and NT alike) keeps the RTC in local time.
            "-rtc", "base=localtime",
            // DOS programs that wait for vertical retrace read 3DAh until two reads agree (the Japanese DOS/V
            // display driver JDISP.SYS does); QEMU's default flips the bit on every read, so they hang. Every
            // DOS-based Windows gets it: Japanese Windows Me hung in that loop at its first boot after Setup
            // (real mode, 2026-12-05).
            "-vga", vm.Vga + (vm.Preset is "win31" or "win95" or "win98" or "winme" ? ",retrace=precise" : ""),
            // The shared folder is reached through this network's NAT: \\10.0.2.2\<VM> (SmbServer).
            "-nic", $"user,model={vm.Nic}",
            "-drive", $"file={Esc(VmStore.DiskPath(vm.Name))},if=ide,index=0,media=disk,{DiskCache(vm.Name)}",
        };

        // icount counts emulated instructions, so it only exists under TCG. Period speed uses ips-limit instead (above).
        if (!vm.PeriodSpeed && vm.Speed != "off" && !whpx)
            // No align=on: when the host can't keep up it only prints "guest is late" every second.
            a.AddRange(["-icount", vm.Speed == "auto" ? "shift=auto,sleep=on" : $"shift={vm.Speed},sleep=on"]);

        if (vm.Sound)
        {
            var driver = OperatingSystem.IsWindows() ? "dsound" : "sdl";
            // Windows 2000's SB16 driver polls an MPU-401 at 330h until it times out when there is none (~17 s of
            // every boot under WHPX); Virarth's QEMU has a minimal one (virarth-sb16-mpu401.patch).
            a.AddRange(["-audiodev", $"{driver},id=snd0", "-device",
                "sb16,audiodev=snd0" + (vm.Preset == "win2000" ? ",mpu401=0x330" : "")]);
            a[a.IndexOf("-machine") + 1] += ",pcspk-audiodev=snd0";
        }

        // The CD drive is always present (empty if no ISO) so the guest's hardware never changes.
        a.AddRange(["-drive", o.Cd is null
            ? "if=ide,index=2,media=cdrom"
            : $"file={RequireFile(o.Cd)},if=ide,index=2,media=cdrom"]);
        // Drive A: likewise (QEMU's pc machine has it anyway); images can be swapped while the VM runs.
        a.AddRange(["-drive", o.Floppy is null
            ? "if=floppy,index=0"
            : $"file={RequireFile(FloppyImages.ForQemu(o.Floppy))},if=floppy,index=0,format=raw"]);
        // OPL2 FM music at 388h, which DOS games expect next to a Sound Blaster (QEMU's SB16 has none).
        if (vm.Sound && vm.Preset == "win31") a.AddRange(["-device", "adlib,audiodev=snd0"]);
        if (vm.UsbTablet) a.AddRange(["-usb", "-device", "usb-tablet"]);
        // Windows 2000 Setup's IDE driver fills the disk with empty logs when write interrupts come too
        // early ("disk full"); QEMU's hack delays them. Only while installing: it slows disk writes. That is the CD
        // boot (text-mode Setup) and the disk boots of GUI-mode Setup, which without it started over after its
        // reboot, again and again; installed = Virarth Tools' agent has connected once (VmConfig.Installed).
        if (vm.Preset == "win2000" && (o.Boot == "cd" || !vm.Installed)) a.Add("-win2k-hack");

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
        // The DOS shared folder: VIRSF.EXE in the guest asks through I/O ports 5F0h-5F3h (Virarth's QEMU device
        // virarth-rpc), DosShareServer in 'virarthctl start' answers.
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

    /// <summary>
    /// Windows 95/98/Me only use the 8259 PIC. With a local APIC present, a restart from Windows left the
    /// APIC with LINT0 masked, so the PIC's timer interrupt never reached the CPU and the next boot hung on
    /// the logo screen (waiting for the BIOS tick). Without an APIC the PIC is wired straight to the CPU.
    /// NT 4.0 and 2000 can use the APIC, and an installed 2000 depends on it, so they keep it.
    /// </summary>
    public static bool Is9x(VmConfig vm) => vm.Preset is "win95" or "win98" or "winme";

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

    static string DiskCache(string name) => VmStore.DiskFormat(name) switch
    {
        // VRD hands every write, data and metadata alike, to the host's file cache at once and flushes it
        // every second itself (block/vrd.c in Virarth's QEMU), so writeback loses nothing when QEMU is killed
        // and at most the last second when the host goes down.
        "vrd" => "format=vrd,cache.writeback=on",
        // qcow2 (VMs made before VRD) keeps its metadata in QEMU's memory until a flush, and DOS and Windows 9x
        // never flush: with writeback, a QEMU that was killed lost everything written since boot. So writethrough:
        // every write, with the metadata it changed, reaches the host first. It costs time on heavy writes
        // (a 14.4MB copy under DOS: 16.8 s -> 47.3 s). Not cache.no-flush=on with it: that is writeback again.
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
        // QEMU's SDL window doesn't declare DPI awareness, so with Windows display scaling above
        // 100% Windows stretches it into a blurry, oversized window. SDL reads its hints from the
        // environment; per-monitor awareness keeps the guest screen pixel-for-pixel.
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
