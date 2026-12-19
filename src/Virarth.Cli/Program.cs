using Virarth;

const string Usage = """
Virarth Beta 2.0 Critical Soaring - fixed-hardware QEMU launcher for Windows 3.1, 95/98/Me, NT 4.0, 2000 and XP

Use the Virarth GUI (Virarth.exe) to run VMs. This command line is for scripts and automation.

usage:
  virarthctl presets                          list hardware presets
  virarthctl create <name> --preset <id>      create a VM (disk + config)
        [--ram MB] [--disk SIZE] [--cpu ID] [--speed SHIFT|auto|off] [--vga cirrus|std] [--sound sb16|ac97] [--no-sound] [--accel tcg|whpx]
  virarthctl list                             list VMs
  virarthctl info <name>                      show config and the QEMU command line
  virarthctl start <name>                     boot the VM (deprecated by hand: shows it in the GUI)
        [--cd ISO] [--floppy IMG] [--boot disk|cd|floppy] [--speed SHIFT|auto|off] [--accel tcg|whpx]
        [--display none|sdl] [--monitor SPEC] [--qmp SPEC] [--loadvm STATE] [--dry-run]
        --display none runs headless (for scripts); without --display the VM shows up in the GUI
        booting from cd/floppy uses speed=auto unless --speed is given
        --cd / --floppy insert the image and keep it for later boots
        runs until the VM exits, bridging the Virarth Tools agent (clipboard, clock, shutdown)
        a VM in standby resumes where it was (and boots as it did then); --no-resume throws the saved
        state away and boots Windows from the start
  virarthctl status <name>                    is the VM running, is the agent connected
  virarthctl shutdown <name>                  shut the guest down cleanly (needs Virarth Tools)
  virarthctl kill <name>                      stop the VM at once (like pulling the power cord)
  virarthctl standby <name>                   save the running VM's state (memory, devices) in its folder and stop it;
                                         its next start resumes it (like VMware's suspend). Not for NT 4.0 on
                                         WHPX or 3D pass-through. The state is thrown away when the hardware settings or
                                         the disk change before then (the CD and the floppy may change)
  virarthctl standby <name> --discard         throw the saved state away (the next start boots Windows)
  virarthctl tools <name>                     insert the Virarth Tools CD (guest agent installer); for
                                         Windows 3.1 the DOS Tools floppy, and the VGA becomes std
  virarthctl options <name> [<option> on|off] show or change Virarth Tools options in the running guest
                                         (mouse, clip, time, idle; kept by the guest; needs agent 11)
  virarthctl cd <name> <ISO>                  insert an ISO or CUE/BIN image (kept until ejected; also while running)
  virarthctl floppy <name> <IMG>              insert a floppy image in drive A: (raw .img; kept until ejected;
                                         also while running, to swap install disks)
  virarthctl eject <name> [floppy]            empty the CD drive (or drive A:)
        (cd, floppy, eject: --drive 2 for the second CD drive or drive B:)
  virarthctl share <name> <folder>            share a host folder with the guest (a network drive)
                                         (read when the VM starts; max ~500MB; ASCII file names)
  virarthctl unshare <name>                   remove the shared folder
  virarthctl set <name> [--ram MB] [--cpu ID] [--speed SHIFT|auto|off] [--vga cirrus|std] [--cores N] [--sound on|off|sb16|ac97] [--accel tcg|whpx]
        [--3d on|off]                    3D pass-through (Glide, OpenGL, Direct3D) for games in the guest
        [--mouse ps2|tablet]             the guest's mouse: PS/2, or a USB tablet (2000 / XP; not recommended
                                         for 9x; none for DOS, 3.1, NT 4.0)
        [--mouse-integration on|off]     off: no vmmouse, the pointer is caught with a click (relative)
        [--gamecontroller off|pad|stick|sidewinder|3dpro]  a game port fed by the host's game controller:
                                         analog gamepad (X/Y, 4 buttons) or joystick (X/Y, rudder, throttle, 4
                                         buttons), or digital: a Microsoft SideWinder GamePad (10 buttons) or
                                         SideWinder 3D Pro (X/Y, twist, throttle, hat, 8 buttons; Windows 98/2000/XP)
                                         (both take effect at the VM's next start)
        [--cpu-speed normal|period]      period: as fast as a CPU of the OS's time (win31 ~62 MIPS), for
                                         old programs that break on fast CPUs; runs on TCG even if accel is whpx
        [--nics N]                       network adapters, 0 to 4 (the VM's model; the 2nd on is its own NAT)
        [--preset ID]                    the Windows now in the VM, after an upgrade in the guest (95 -> 98):
                                         the period speed etc. follow it; the hardware stays
                                         change the VM's hardware (VM must be stopped)
  virarthctl snapshot <name> list|save|load|delete [tag]
                                         offline disk snapshots (VM must be stopped)
  virarthctl pdf <file>...                makes a PDF of print jobs (.ps PostScript, .prn ESC/P, .txt text), next
                                         to each; a running VM's printer does it for every job by itself
  virarthctl png <file>...                the same as pictures: one 300 dpi PNG a page
  virarthctl convert <name> [--from IMAGE]    give the VM a VRD disk (VM must be stopped):
                                         without --from, its own qcow2 disk (VMs made before VRD) is converted;
                                         --from brings in another emulator's disk (.vmdk .vdi .vhd .vhdx .qcow2
                                         .img) in place of the VM's disk (create the VM first, same OS preset).
                                         The replaced disk is kept as disk.*.old (delete it when all is well);
                                         snapshots are not carried over

cpu:   the CPU the guest sees (its maker, model and features), the same on any host:
       486 (Intel 486), pentium-classic (Intel Pentium), pentium (Intel Pentium MMX), k6-2 (AMD K6-2),
       6x86mx (Cyrix 6x86MX), pentium2, pentium3, athlon. Windows may detect new hardware after a change.
speed: icount shift N runs one guest instruction every 2^N ns (3 = ~125 MIPS).
accel: tcg emulates the CPU; whpx runs it on the host CPU (Windows Hypervisor Platform),
       keeping the CPU model the guest sees but at native speed (speed is ignored).
       New VMs get whpx for nt4, win2000 and winxp (when the feature is on), tcg for the others.
env:   VIRARTH_HOME (default ~/Virarth), VIRARTH_QEMU (another build of Virarth's QEMU to run, for testing;
       default: the "qemu" folder next to virarthctl), VIRARTH_QEMU_ARGS (more QEMU options for debugging,
       e.g. "-action reboot=shutdown,shutdown=pause" keeps the screen of a guest that crashes and restarts)
""";

try
{
    return Run(args);
}
catch (VirarthException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 1;
}

static int Run(string[] args)
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
    {
        Console.WriteLine(Usage);
        return 0;
    }

    var (pos, opts) = Parse(args[1..]);
    switch (args[0])
    {
        case "presets":
            foreach (var p in Presets.All)
            {
                Console.WriteLine($"{p.Id,-6} {p.Name}");
                Console.WriteLine($"       cpu={p.Cpu} ({CpuModels.Describe(p.Cpu)}){(p.Cores > 1 ? $" cores={p.Cores}" : "")} ram={p.RamMb}MB disk={p.DiskSize} vga={p.Vga} nic={p.Nic} sound={p.SoundCard} acpi={(p.Acpi ? "on" : "off")}");
                Console.WriteLine($"       speed={Presets.DescribeSpeed(p.Speed)} accel={p.Accel}");
            }
            return 0;

        case "create":
        {
            var name = Need(pos, 0, "name");
            var preset = Presets.Find(Opt(opts, "preset") ?? throw new VirarthException("--preset is required (see: virarthctl presets)"))
                ?? throw new VirarthException("Unknown preset (see: virarthctl presets)");
            VmOps.Create(name, preset, Opt(opts, "ram") is { } ram ? Int(ram, "--ram") : null, Opt(opts, "disk"),
                Opt(opts, "speed"), Opt(opts, "vga"), sound: !opts.ContainsKey("no-sound"), cpu: Opt(opts, "cpu"),
                soundCard: Opt(opts, "sound"),
                accel: Opt(opts, "accel"));

            var created = VmStore.Load(name);
            Console.WriteLine($"Created '{name}' ({preset.Name}) in {VmStore.VmDir(name)}, accel {created.Accel}");
            if (preset.Accel == "whpx" && created.Accel == "tcg" && Opt(opts, "accel") is null)
                Console.WriteLine("  * Windows Hypervisor Platform is off on this PC: the VM runs on TCG (turn the feature on, then: set --accel whpx).");
            foreach (var n in preset.Notes) Console.WriteLine($"  * {n}");
            return 0;
        }

        case "list":
            foreach (var vm in VmStore.List())
                Console.WriteLine($"{vm.Name,-16} {vm.Preset,-6} {vm.Cpu,-15} {vm.RamMb}MB  {Presets.DescribeSpeed(vm)}{(Standby.Exists(vm.Name) ? "  [standby]" : "")}");
            return 0;

        case "info":
        {
            var vm = VmStore.Load(Need(pos, 0, "name"));
            Console.WriteLine($"name   {vm.Name}\npreset {vm.Preset}\ncpu    {CpuModels.Describe(vm.Cpu)} ({vm.Cpu}){(vm.Cores > 1 ? $", {vm.Cores} cores" : "")}\nram    {vm.RamMb}MB\nvga    {vm.Vga}\nnic    {vm.Nic}");
            Console.WriteLine($"sound  {(!vm.Sound ? "off" : vm.UsesAc97 ? "ac97" : "sb16")}\nacpi   {(vm.Acpi ? "on" : "off")}");
            Console.WriteLine(vm.PeriodSpeed
                ? $"cpu speed period ({Presets.DescribePeriod(vm.Preset)}, real-time clock; runs on TCG{(vm.Accel == "whpx" ? " although accel is whpx" : "")})"
                : "cpu speed normal");
            Console.WriteLine(vm.Accel == "whpx" ? "accel  whpx (host CPU, native speed)" : $"accel  tcg\nspeed  {Presets.DescribeSpeed(vm)}");
            Console.WriteLine($"cd     {vm.Cd ?? "(empty)"}");
            Console.WriteLine($"floppy {vm.Floppy ?? "(empty)"}");
            Console.WriteLine($"share  {vm.Share ?? "(none)"}");
            Console.WriteLine($"3d     {(vm.Passthrough3d ? "on (qemu-3dfx pass-through)" : "off")}");
            Console.WriteLine("standby " + (Standby.Exists(vm.Name) ? $"state saved {Standby.Load(vm.Name)?.SavedAt:yyyy-MM-dd HH:mm:ss}"
                : Standby.Blocker(vm) is { } noStandby ? $"not possible: {noStandby}" : "none"));
            Console.WriteLine($"\n{Qemu.SystemExe(vm)} {Qemu.Quote(Qemu.BuildArgs(vm, new(IfPresent(vm.Cd, "CD"), IfPresent(vm.Floppy, "floppy"), "disk", null)))}");
            return 0;
        }

        case "start":
        {
            var vm = VmStore.Load(Need(pos, 0, "name"));
            if (Opt(opts, "cd") is { } iso && !opts.ContainsKey("dry-run"))
            {
                vm.Cd = FullFile(iso);
                VmStore.Save(vm);
            }
            if (Opt(opts, "floppy") is { } img && !opts.ContainsKey("dry-run"))
            {
                vm.Floppy = FullFile(img);
                VmStore.Save(vm);
            }
            var dryRun = opts.ContainsKey("dry-run");
            Standby.Info? resume = null;
            if (!dryRun && Standby.Exists(vm.Name))
            {
                if (opts.ContainsKey("no-resume"))
                {
                    Standby.Discard(vm.Name);
                    Console.WriteLine("standby: the saved state was thrown away (--no-resume); Windows starts from the beginning.");
                }
                else if (Standby.Load(vm.Name) is { } info) resume = info;
                else
                {
                    Standby.Discard(vm.Name);
                    Console.WriteLine("standby: the saved state could not be read; it was thrown away and Windows starts from the beginning.");
                }
            }
            var boot = resume?.Boot ?? Opt(opts, "boot") ?? "disk";
            if (resume is not null && Opt(opts, "boot") is { } askedBoot && askedBoot != resume.Boot)
                Console.WriteLine($"note: resuming from standby: --boot {askedBoot} is not used (add --no-resume to boot instead).");
            if (!dryRun && VmOps.CannotBoot(vm, boot) is { } cannot)
                throw new VirarthException(cannot);
            if (vm.Share is not null && !Directory.Exists(vm.Share))
                throw new VirarthException($"Shared folder not found: {vm.Share} (change it with: virarthctl share / virarthctl unshare)");
            // Shown in the GUI unless --display is given: a QEMU window of its own can freeze when the agent switches the mouse mode.
            var display = Opt(opts, "display");
            var openGui = !dryRun && !opts.ContainsKey("from-gui") && display is null;
            if (!dryRun && !opts.ContainsKey("from-gui") && display != "none")
            {
                Console.Error.WriteLine("note: starting VMs from the command line is deprecated; use the Virarth GUI (Virarth.exe).");
                Console.Error.WriteLine("      'virarthctl start' stays for scripts, best with --display none (no window).");
                if (openGui) Console.Error.WriteLine("      Showing this VM in the Virarth GUI.");
                else Console.Error.WriteLine("warning: a QEMU window outside the GUI can freeze once Virarth Tools runs in the guest.");
            }
            if (openGui) display = "sdl";
            // QEMU inherits VIRARTH_PARENT_HWND (the GUI tab to create its window in); only the GUI may pass it.
            if (!opts.ContainsKey("from-gui")) Environment.SetEnvironmentVariable("VIRARTH_PARENT_HWND", null);
            else if (Environment.GetEnvironmentVariable("VIRARTH_PARENT_HWND") is { Length: > 0 } parent)
                Console.WriteLine($"display: in the GUI's tab (window {parent})");
            if (display == "none" && vm.Passthrough3d)
                Console.Error.WriteLine("warning: 3D pass-through draws into QEMU's window; with --display none the guest's 3D calls fail.");
            // 9x/NT/2000 use SMB; DOS/3.1 use VIRSF.EXE through virarth-rpc (DosShareServer), which is always there
            // since VIRSF also sets the clock and powers off.
            var dosShare = vm.Preset == "win31";
            if (!dryRun) ActivityStats.Open(vm.Name);
            var share = vm.Share is not null && !dosShare && !dryRun ? new SmbServer(vm.Name, vm.Share) : null;
            share?.Start();
            var o = new Qemu.StartOptions(
                vm.CdDrive ? Opt(opts, "cd") ?? (vm.ConnectsAtStart("cd0") ? IfPresent(vm.Cd, "CD") : null) : null,
                vm.FloppyDrives > 0 ? Opt(opts, "floppy") ?? (vm.ConnectsAtStart("fd0") ? IfPresent(vm.Floppy, "floppy") : null) : null,
                boot, display,
                AgentPort: dryRun ? null : Qemu.FreePort(),
                RpcPort: !dosShare ? null : dryRun ? 0 : Qemu.FreePort(),
                FloppyB: vm.FloppyDrives > 1 && vm.ConnectsAtStart("fd1") ? IfPresent(vm.FloppyB, "floppy B") : null,
                Cd2: vm.CdDrive && vm.CdDrive2 && vm.ConnectsAtStart("cd1") ? IfPresent(vm.Cd2, "CD 2") : null);
            if (o.Cd is not null) Console.WriteLine($"cd: {Path.GetFileName(o.Cd)}");
            if (o.Floppy is not null) Console.WriteLine($"floppy: {Path.GetFileName(o.Floppy)}");
            // DOS CD-ROM drivers on Win9x boot media (OAKCDROM.SYS) hang under a fixed icount
            // faster than ~31 MIPS, so setup boots use an adaptive clock unless told otherwise.
            if (Opt(opts, "accel") is { } accel) vm.Accel = VmOps.CheckAccel(accel);
            if (Opt(opts, "speed") is { } speed) vm.Speed = VmOps.CheckSpeed(speed);
            else if (vm.Accel == "tcg" && o.Boot != "disk" && int.TryParse(vm.Speed, out var shift) && shift < 5)
            {
                vm.Speed = "auto";
                Console.WriteLine("note: booting setup media, using speed=auto for this boot (fixed speed hangs OAKCDROM.SYS).");
            }
            if (Opt(opts, "cpu-speed") is { } cpuSpeed) vm.CpuSpeed = VmOps.CheckCpuSpeed(cpuSpeed, vm.Preset);
            if (!vm.RunsOnWhpx && Presets.NeedsFastCpuFix(vm) && Presets.SpeedCap(vm) is { } cap)
                Console.WriteLine($"cpu speed: ~{cap.Ips / 1_000_000} MIPS until Virarth Tools fix Windows 95 for fast CPUs "
                                  + "(it stops with a protection error on a fast CPU)");
            else if (vm.PeriodSpeed)
                Console.WriteLine($"cpu speed: period, {Presets.DescribePeriod(vm.Preset)} on TCG"
                                  + (vm.Accel == "whpx" ? " (WHPX can't run at a period speed)" : ""));
            var qargs = Qemu.BuildArgs(vm, o);
            // Debug: extra QEMU options, e.g. "-action reboot=shutdown,shutdown=pause".
            if (Environment.GetEnvironmentVariable("VIRARTH_QEMU_ARGS") is { Length: > 0 } extra)
            {
                qargs.AddRange(extra.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                Console.WriteLine($"extra QEMU options (VIRARTH_QEMU_ARGS): {extra}");
            }
            if (Opt(opts, "monitor") is { } monitor) qargs.AddRange(["-monitor", monitor]);
            if (Opt(opts, "qmp") is { } qmp) qargs.AddRange(["-qmp", qmp]);
            if (Opt(opts, "loadvm") is { } state) qargs.AddRange(["-loadvm", state]);
            if (vm.RunsOnWhpx)
                Console.WriteLine("accel: whpx (host CPU at native speed; only the CPU model is fixed)");
            if (CpuModels.Problem(vm.Cpu, vm.Preset, vm.RunsOnWhpx ? "whpx" : "tcg") is { } cpuProblem) Console.WriteLine($"warning: {cpuProblem}");
            var signature = Standby.Signature(vm, o);
            int? incomingPort = null;
            if (resume is not null)
            {
                if (Standby.Problem(vm, resume, signature) is { } problem)
                {
                    Standby.Discard(vm.Name);
                    Console.WriteLine($"standby: the saved state can't be used ({problem}); it was thrown away and Windows starts from the beginning.");
                }
                else
                {
                    incomingPort = Qemu.FreePort();
                    qargs.AddRange(Standby.IncomingArgs(incomingPort.Value));
                    Console.WriteLine($"standby: resuming the state saved {resume.SavedAt:yyyy-MM-dd HH:mm:ss}");
                }
            }
            if (dryRun)
            {
                Console.WriteLine($"{Qemu.Find(Qemu.SystemExe(vm))} {Qemu.Quote(qargs)}");
                return 0;
            }

            // QMP for the GUI's input; its port is published in the VM folder.
            var qmpPort = Qemu.FreePort();
            qargs.AddRange(["-qmp", $"tcp:127.0.0.1:{qmpPort},server=on,wait=off"]);
            var portFile = VmStore.QmpPortPath(vm.Name);
            // A second QMP for this process (control pipe requests).
            var ctlQmpPort = Qemu.FreePort();
            qargs.AddRange(["-qmp", $"tcp:127.0.0.1:{ctlQmpPort},server=on,wait=off"]);

            var exitCode = 0;
            try
            {
                while (true)
                {
                    using var qemu = Qemu.Start(Qemu.SystemExe(vm), qargs, VmStore.VmDir(vm.Name));
                    File.WriteAllText(portFile, qmpPort.ToString());
                    if (openGui) OpenGui();
                    openGui = false;
                    DosShareServer? dos = null;
                    if (o.RpcPort is { } rpcPort)
                    {
                        dos = new DosShareServer(vm.Share, rpcPort, qemu)
                        {
                            PowerOff = () =>
                            {
                                if (QmpCommand.Execute(ctlQmpPort, "quit") is { } error) Console.WriteLine($"virarth: power off failed: {error}");
                            },
                        };
                        dos.Start();
                    }
                    var bridge = new AgentBridge(vm.Name, o.AgentPort!.Value, qemu, ctlQmpPort, share, dos);
                    var notice = vm.Printer && (display != "none" || Environment.GetEnvironmentVariable("VIRARTH_PRINT_NOTICE") == "1")
                        ? new PrintNotice(vm.Name) : null;
                    var printer = vm.Printer
                        ? new PrinterSpool(vm.Name)
                        {
                            Receiving = bytes => notice?.Receiving(bytes),
                            Printed = path =>
                            {
                                Console.WriteLine($"printer: {DateTime.Now:HH:mm:ss} printed {path}");
                                var made = ConvertJob(path, OutputOf(vm.PrintOutput));
                                notice?.Printed(made ?? path);
                            },
                        }
                        : null;
                    printer?.Start();
                    if (vm.NicCount > 0 && !vm.ConnectsAtStart("net")) _ = Task.Run(() => UnplugNics(ctlQmpPort));
                    var savedForStandby = false;
                    bridge.StandbyBlocked = () =>
                        bridge.RestartForDisplay ? "Windows is about to restart for its new display driver; let it restart first."
                        : incomingPort is not null ? "the VM is still resuming."
                        : Standby.Blocker(vm);
                    bridge.StandbyRequested = () =>
                    {
                        if (bridge.StandbyBlocked() is { } blocked) return blocked;
                        Console.WriteLine($"virarth: {DateTime.Now:HH:mm:ss} standby requested");
                        var error = Standby.Save(vm, ctlQmpPort, Console.WriteLine);
                        if (error is not null)
                        {
                            Console.WriteLine($"virarth: standby failed, the VM goes on: {error}");
                            return error;
                        }
                        savedForStandby = true;
                        if (QmpCommand.Execute(ctlQmpPort, "quit") is { } quitError)
                            Console.WriteLine($"virarth: quit after standby failed: {quitError}");
                        return null;
                    };
                    string? resumeError = null;
                    Thread? feeder = null;
                    if (incomingPort is { } inPort)
                    {
                        feeder = new Thread(() =>
                        {
                            resumeError = Standby.Feed(vm.Name, inPort, ctlQmpPort, qemu);
                            if (resumeError is not null) return;
                            incomingPort = null;
                            Standby.Discard(vm.Name);
                            Console.WriteLine($"standby: {DateTime.Now:HH:mm:ss} resumed");
                            bridge.Resumed();
                        }) { IsBackground = true };
                        feeder.Start();
                    }
                    bridge.Run();
                    qemu.WaitForExit();
                    feeder?.Join();
                    printer?.Stop();
                    notice?.Close();
                    // 0: the guest powered off or QEMU's window was closed.
                    Console.WriteLine($"virarth: {DateTime.Now:HH:mm:ss} QEMU exited (code {qemu.ExitCode})");
                    exitCode = qemu.ExitCode;
                    if (exitCode == Qemu.ApmPowerOffExit && Qemu.Is9x(vm) && !vm.Acpi)
                    {
                        Console.WriteLine("virarth: the guest powered off (APM, no ACPI)");
                        exitCode = 0;
                    }
                    if (savedForStandby)
                    {
                        Standby.Commit(vm.Name, signature, boot);
                        Console.WriteLine($"standby: {DateTime.Now:HH:mm:ss} the VM is in standby; its next start resumes it");
                        exitCode = 0;
                        break;
                    }
                    if (resumeError is not null)
                    {
                        Console.WriteLine($"standby: {resumeError}; the saved state was thrown away, starting Windows from the beginning");
                        Standby.Discard(vm.Name);
                        bridge.Release();
                        qargs.RemoveRange(qargs.IndexOf("-incoming"), 2);
                        incomingPort = null;
                        continue;
                    }
                    if (!bridge.RestartForDisplay || exitCode != 0) break;
                    bridge.Release();
                    // Windows shut down for the Tools' display driver: start again on the std VGA.
                    vm.Vga = "std";
                    var fresh = Qemu.BuildArgs(vm, o);
                    qargs[qargs.IndexOf("-vga") + 1] = fresh[fresh.IndexOf("-vga") + 1];
                    if (qargs.IndexOf("-loadvm") is var lv and >= 0) qargs.RemoveRange(lv, 2);
                    signature = Standby.Signature(vm, o);
                    Console.WriteLine($"virarth: {DateTime.Now:HH:mm:ss} starting again with the std VGA (the Tools' display driver)");
                }
            }
            finally
            {
                File.Delete(portFile);
                share?.Stop();
            }
            return exitCode;
        }

        case "shutdown":
        {
            var name = Need(pos, 0, "name");
            VmStore.Load(name);
            switch (AgentBridge.Request(name, "shutdown"))
            {
                case "ok":
                    Console.WriteLine($"Shutting down '{name}'.");
                    return 0;
                default:
                    throw new VirarthException($"The Virarth Tools agent is not running in '{name}'. Install it with: virarthctl tools {name}");
            }
        }

        case "status":
        {
            var name = Need(pos, 0, "name");
            VmStore.Load(name);
            var state = VmOps.State(name);
            // Users see the Tools release (B 1.0 before agent 23), not the agent's internal number.
            var features = state.Agent?.Split(' ').Skip(4).Where(f => f is not ("res" or "win16")) ?? [];
            Console.WriteLine(!state.Running
                ? Standby.Exists(name) ? $"standby (state saved {Standby.Load(name)?.SavedAt:yyyy-MM-dd HH:mm:ss}; the next start resumes it)" : "stopped"
                : state.Agent is null ? "running, agent not connected"
                : $"running, {AgentBridge.DescribeAgent(state.Agent)}" + (features.Any() ? $" [{string.Join(' ', features)}]" : ""));
            return 0;
        }

        case "kill":
        {
            var name = Need(pos, 0, "name");
            VmStore.Load(name);
            if (!VmOps.Kill(name)) throw new VirarthException($"VM '{name}' is not running.");
            Console.WriteLine($"Stopped '{name}' (like pulling the power cord).");
            return 0;
        }

        case "standby":
        {
            var name = Need(pos, 0, "name");
            var vm = VmStore.Load(name);
            if (opts.ContainsKey("discard"))
            {
                if (VmOps.State(name).Running) throw new VirarthException($"'{name}' is running: it has no saved state to throw away.");
                Console.WriteLine(Standby.Exists(name) ? $"Threw away the saved state of '{name}': its next start boots Windows." : $"'{name}' is not in standby.");
                Standby.Discard(name);
                return 0;
            }
            if (Standby.Blocker(vm) is { } blocked) throw new VirarthException(blocked);
            Console.WriteLine($"Saving the state of '{name}'...");
            VmOps.Standby(name);
            Console.WriteLine($"'{name}' is in standby ({Standby.StatePath(name)}). Start it to resume.");
            return 0;
        }

        case "cpu":
            throw new VirarthException("'virarthctl cpu' is gone: the CPU speed is now a setting, chosen before the VM " +
                                       "starts: virarthctl set <name> --cpu-speed normal|period");

        case "tools":
        {
            var vm = VmStore.Load(Need(pos, 0, "name"));
            var with3dfx = vm.Passthrough3d;
            var r = VmOps.InsertTools(vm.Name);
            var (image, now) = (r.Image, r.Now);
            if (r.Floppy)
            {
                Console.WriteLine($"Inserted the Virarth Tools floppy for MS-DOS / Windows 3.1 ({image}){(now ? ", in the running VM" : "")}.");
                if (r.VgaChanged)
                    Console.WriteLine("The VM's VGA is now std (the Tools' Windows display driver needs it)."
                        + (now ? " Power the VM off and start it again first: QEMU only changes its VGA at start." : ""));
                Console.WriteLine("At the DOS prompt (not inside Windows), run A:\\INSTALL, then restart the guest."
                    + " For sound it uses Windows 3.1's own drivers: from the Windows CD if it is in, or it asks"
                    + " for the Windows disk that has them (swap it in with: virarthctl floppy <name> <disk.img>).");
                return 0;
            }
            Console.WriteLine($"Inserted Virarth Tools CD ({image}){(with3dfx ? ", with the qemu-3dfx guest drivers" : "")}{(now ? ", in the running VM" : "")}.");
            Console.WriteLine("In the guest, open the CD drive (or run VIRAGT.EXE /install from it).");
            return 0;
        }

        case "options":
        {
            var name = Need(pos, 0, "name");
            VmStore.Load(name);
            if (pos.Count > 1)
            {
                var on = Need(pos, 2, "on|off") switch
                {
                    "on" => true,
                    "off" => false,
                    _ => throw new VirarthException("Use on or off."),
                };
                var restart = VmOps.SetToolsOption(name, pos[1], on);
                Console.WriteLine($"{pos[1]} {(on ? "on" : "off")}{(restart ? " (from the next start of Windows)" : "")}.");
                return 0;
            }
            var options = VmOps.GetToolsOptions(name)
                ?? throw new VirarthException($"Virarth Tools is not connected in '{name}': start the VM and wait for Windows.");
            foreach (var (k, v) in options) Console.WriteLine($"{k,-6} {(v ? "on" : "off")}");
            return 0;
        }

        case "cd":
        {
            var name = Need(pos, 0, "name");
            var iso = FullFile(Need(pos, 1, "ISO"));
            Console.WriteLine($"Inserted {iso}{(VmOps.SetCd(name, iso, DriveOpt(opts)) ? " (in the running VM)" : "")}");
            return 0;
        }

        case "floppy":
        {
            var name = Need(pos, 0, "name");
            var image = FullFile(Need(pos, 1, "IMG"));
            Console.WriteLine($"Inserted {image}{(VmOps.SetFloppy(name, image, DriveOpt(opts)) ? " (in the running VM)" : "")}");
            return 0;
        }

        case "eject" when pos.Count > 1 && pos[1] == "floppy":
        {
            var vm = VmStore.Load(pos[0]);
            var d = DriveOpt(opts);
            var now = VmOps.SetFloppy(vm.Name, null, d);
            var was = d == 1 ? vm.FloppyB : vm.Floppy;
            Console.WriteLine(was is null && !now ? $"Drive {(d == 1 ? "B:" : "A:")} is already empty." : $"Ejected {was ?? "the floppy"}{(now ? " (in the running VM)" : "")}");
            return 0;
        }

        case "eject":
        {
            var vm = VmStore.Load(Need(pos, 0, "name"));
            var d = DriveOpt(opts);
            var now = VmOps.SetCd(vm.Name, null, d);
            var was = d == 1 ? vm.Cd2 : vm.Cd;
            Console.WriteLine(was is null && !now ? "CD drive is already empty." : $"Ejected {was ?? "the CD"}{(now ? " (in the running VM)" : "")}");
            return 0;
        }

        case "share":
        {
            var vm = VmStore.Load(Need(pos, 0, "name"));
            var folder = Need(pos, 1, "folder");
            if (!Directory.Exists(folder)) throw new VirarthException($"Folder not found: {folder}");
            VmOps.RequireStopped(vm.Name);
            vm.Share = Path.GetFullPath(folder);
            VmStore.Save(vm);
            Console.WriteLine($"Sharing {vm.Share}.");
            if (vm.Preset == "win31")
                Console.WriteLine("MS-DOS and Windows 3.1 read and write it as a drive (the last letter, Z: with the Tools' LASTDRIVE=Z): "
                                  + "the Virarth Tools for MS-DOS (VIRSF.EXE in AUTOEXEC.BAT) map it at boot.");
            else
                Console.WriteLine($"The guest reads and writes it as a network drive (\\\\{SmbServer.ServerName}\\<VM name>); Virarth Tools maps it to a drive letter.");
            return 0;
        }

        case "unshare":
        {
            var vm = VmStore.Load(Need(pos, 0, "name"));
            VmOps.RequireStopped(vm.Name);
            Console.WriteLine(vm.Share is null ? "Nothing is shared." : $"Stopped sharing {vm.Share}.");
            vm.Share = null;
            VmStore.Save(vm);
            return 0;
        }

        case "set":
        {
            var vm = VmStore.Load(Need(pos, 0, "name"));
            // First, so that --cpu is checked against the new Windows.
            var presetNote = Opt(opts, "preset") is { } preset ? VmOps.ChangePreset(vm, preset) : null;
            if (Opt(opts, "ram") is { } ram) vm.RamMb = VmOps.CheckRam(Int(ram, "--ram"));
            if (Opt(opts, "speed") is { } speed) vm.Speed = VmOps.CheckSpeed(speed);
            if (Opt(opts, "vga") is { } vga) vm.Vga = VmOps.CheckVga(vga);
            if (Opt(opts, "cores") is { } cores) vm.Cores = VmOps.CheckCores(Int(cores, "--cores"));
            if (Opt(opts, "sound") is { } sound)
            {
                if (sound is "on" or "off") vm.Sound = sound == "on";
                else { vm.SoundCard = VmOps.CheckSoundCard(sound, vm.Preset); vm.Sound = true; }
            }
            if (Opt(opts, "accel") is { } accel) vm.Accel = VmOps.CheckAccel(accel);
            if (Opt(opts, "cpu-speed") is { } cpuSpeed) vm.CpuSpeed = VmOps.CheckCpuSpeed(cpuSpeed, vm.Preset);
            if (Opt(opts, "cpu") is { } cpu || opts.ContainsKey("accel"))
                vm.Cpu = CpuModels.Check(Opt(opts, "cpu") ?? vm.Cpu, vm.Preset, vm.Accel);
            if (Opt(opts, "3d") is { } on3d)
                vm.Passthrough3d = on3d switch
                {
                    "on" => true, "off" => false,
                    _ => throw new VirarthException($"--3d is on or off, not '{on3d}'"),
                };
            if (Opt(opts, "mouse") is { } mouse)
                vm.UsbTablet = mouse switch
                {
                    "ps2" => false,
                    "tablet" when Presets.AllowsUsbTablet(vm.Preset) => true,
                    "tablet" => throw new VirarthException("MS-DOS / Windows 3.1 / Windows NT 4.0 have no USB driver: the mouse stays PS/2."),
                    _ => throw new VirarthException($"--mouse is ps2 or tablet, not '{mouse}'"),
                };
            if (Opt(opts, "mouse-integration") is { } integration)
                vm.MouseIntegration = integration switch
                {
                    "on" => true, "off" => false,
                    _ => throw new VirarthException($"--mouse-integration is on or off, not '{integration}'"),
                };
            if (Opt(opts, "gamecontroller") is { } gc)
                vm.GameController = gc is "off" or "pad" or "stick" or "sidewinder" or "3dpro"
                    ? gc : throw new VirarthException($"--gamecontroller is off, pad, stick, sidewinder or 3dpro, not '{gc}'");
            if (Opt(opts, "nics") is { } nics)
            {
                var n = Int(nics, "--nics");
                if (n < 0 || n > VmConfig.MaxNetworkAdapters) throw new VirarthException($"--nics is 0 to {VmConfig.MaxNetworkAdapters}");
                vm.Network = n > 0;
                vm.NetworkAdapters = n > 1 ? n : null;
            }
            VmStore.Save(vm);
            if (presetNote is not null) Console.WriteLine(presetNote);
            Console.WriteLine($"Updated '{vm.Name}': preset={vm.Preset} cpu={vm.Cpu} cores={vm.Cores} ram={vm.RamMb}MB vga={vm.Vga} accel={vm.Accel} speed={Presets.DescribeSpeed(vm)} cpu-speed={vm.CpuSpeed} sound={(!vm.Sound ? "off" : vm.UsesAc97 ? "ac97" : "sb16")} 3d={(vm.Passthrough3d ? "on" : "off")} mouse={(vm.UsbTablet && Presets.AllowsUsbTablet(vm.Preset) ? "tablet" : "ps2")} mouse-integration={(vm.MouseIntegration ? "on" : "off")} gamecontroller={vm.GameController} nics={vm.NicCount}");
            if (opts.ContainsKey("mouse") && vm.UsbTablet && !Presets.RecommendsUsbTablet(vm.Preset))
                Console.WriteLine("Note: the USB tablet is not recommended for Windows 9x; PS/2 has mouse integration too (vmmouse, Virarth Tools).");
            if ((vm.Accel != "whpx" || vm.PeriodSpeed) && VmOps.TcgNotRecommended(vm.Preset) is not null)
                Console.WriteLine("Note: TCG (and period speed, which runs on TCG) is not recommended for Windows NT 4.0 / 2000: "
                                  + "it is slow and Windows 2000 can't keep up with video. Use --accel whpx --cpu-speed normal if the host has WHPX.");
            if (vm.PeriodSpeed)
                Console.WriteLine($"Period CPU speed: {Presets.DescribePeriod(vm.Preset)} on a real-time clock"
                                  + (vm.Accel == "whpx" ? "; it runs on TCG (WHPX can't run at a period speed)." : "."));
            if (opts.ContainsKey("3d") && vm.Passthrough3d)
                Console.WriteLine("Insert the Tools CD (virarthctl tools) and reinstall Tools in the guest for its 3D drivers.");
            return 0;
        }

        case "pdf" or "png":
        {
            if (pos.Count == 0) throw new VirarthException("give the print job files to convert (.ps, .prn, .txt)");
            var output = args[0] == "pdf" ? Virarth.Print.PrintToPdf.Output.Pdf : Virarth.Print.PrintToPdf.Output.Png;
            var failed = 0;
            foreach (var file in pos)
                if (ConvertJob(Path.GetFullPath(file), output) is null) failed++;
            return failed == 0 ? 0 : 1;
        }

        case "convert":
        {
            var name = Need(pos, 0, "name");
            var from = Opt(opts, "from");
            Console.WriteLine(from is null ? $"Converting '{name}' to a VRD disk..." : $"Bringing {from} into '{name}' as a VRD disk...");
            var r = VmOps.ConvertDisk(name, from);
            Console.WriteLine($"Done: {r.Disk}");
            if (r.OldDisk is not null)
                Console.WriteLine($"The previous disk is kept as {r.OldDisk}. Delete it once the VM runs well.");
            if (r.LostSnapshots.Count > 0)
                Console.WriteLine($"Its snapshots stay in that file only: {string.Join(", ", r.LostSnapshots)}");
            if (from is not null)
                Console.WriteLine("Windows will find new hardware at the first start (Virarth's fixed PC differs from the other "
                                  + "emulator's). Windows NT/2000 from a SCSI or SATA disk may not start (INACCESSIBLE_BOOT_DEVICE): "
                                  + "it needs the standard IDE driver enabled in the old emulator first.");
            return 0;
        }

        case "snapshot":
        {
            var name = Need(pos, 0, "name");
            VmStore.Load(name);
            switch (Need(pos, 1, "list|save|load|delete"))
            {
                case "list":
                    foreach (var s in VmOps.Snapshots(name)) Console.WriteLine($"{s.Tag,-24} {s.Date:yyyy-MM-dd HH:mm:ss}");
                    break;
                case "save": VmOps.SaveSnapshot(name, Need(pos, 2, "tag")); break;
                case "load": VmOps.LoadSnapshot(name, Need(pos, 2, "tag")); break;
                case "delete": VmOps.DeleteSnapshot(name, Need(pos, 2, "tag")); break;
                case var x: throw new VirarthException($"Unknown snapshot action '{x}'");
            }
            return 0;
        }

        default:
            throw new VirarthException($"Unknown command '{args[0]}'. Run: virarthctl help");
    }
}

static (List<string> pos, Dictionary<string, string?> opts) Parse(string[] args)
{
    string[] flags = ["dry-run", "no-sound", "from-gui", "no-resume", "discard"];
    var pos = new List<string>();
    var opts = new Dictionary<string, string?>();
    for (var i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--")) { pos.Add(args[i]); continue; }
        var key = args[i][2..];
        if (flags.Contains(key)) opts[key] = null;
        else if (i + 1 < args.Length) opts[key] = args[++i];
        else throw new VirarthException($"--{key} needs a value");
    }
    return (pos, opts);
}

static string? Opt(Dictionary<string, string?> opts, string key) => opts.GetValueOrDefault(key);

// A running GUI picks up new VMs by itself.
static void OpenGui()
{
    if (System.Diagnostics.Process.GetProcessesByName("Virarth").Length > 0) return;
    var gui = Path.Combine(AppContext.BaseDirectory, "Virarth.exe");
    if (!File.Exists(gui))
    {
        Console.Error.WriteLine($"warning: Virarth.exe not found next to virarthctl.exe; the VM's window stays outside the GUI.");
        return;
    }
    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(gui) { UseShellExecute = true });
}

static int Int(string value, string what) =>
    int.TryParse(value, out var n) ? n : throw new VirarthException($"{what} needs a number");

static string FullFile(string path) =>
    File.Exists(path) ? Path.GetFullPath(path) : throw new VirarthException($"File not found: {path}");

static string? IfPresent(string? image, string drive)
{
    if (image is null || File.Exists(image)) return image;
    Console.Error.WriteLine($"warning: remembered {drive} image not found, booting with an empty drive: {image}");
    return null;
}

// "Connect at power on" off for the network: the cables start pulled out.
static void UnplugNics(int qmpPort)
{
    for (var tries = 0; tries < 50; tries++)
    {
        var (info, error) = QmpCommand.Call(qmpPort, "human-monitor-command", new() { ["command-line"] = "info network" });
        if (error is null && info?.GetValue<string>() is { } text)
        {
            foreach (var line in text.Split('\n'))
                if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && line.Contains("type=nic"))
                    QmpCommand.Execute(qmpPort, "set_link", new() { ["name"] = line[..line.IndexOf(':')], ["up"] = false });
            Console.WriteLine("network: the cables start unplugged (connect at power on is off)");
            return;
        }
        Thread.Sleep(100);
    }
}

static string Need(List<string> pos, int i, string what) =>
    i < pos.Count ? pos[i] : throw new VirarthException($"missing <{what}>. Run: virarthctl help");

/// <summary>--drive 2 (or b): the second CD drive or floppy drive B:, as an index (0 or 1).</summary>
static int DriveOpt(Dictionary<string, string?> opts) => opts.TryGetValue("drive", out var d) && d is "2" or "b" or "B" ? 1
    : d is null or "1" or "a" or "A" ? 0 : throw new VirarthException($"--drive is 1 or 2, not '{d}'");

static Virarth.Print.PrintToPdf.Output OutputOf(string? setting) => setting switch
{
    "png" => Virarth.Print.PrintToPdf.Output.Png,
    "both" => Virarth.Print.PrintToPdf.Output.Pdf | Virarth.Print.PrintToPdf.Output.Png,
    "none" => Virarth.Print.PrintToPdf.Output.None,
    _ => Virarth.Print.PrintToPdf.Output.Pdf,
};

/// <summary>Returns what the notice opens (the PDF, else the first PNG), or null.</summary>
static string? ConvertJob(string path, Virarth.Print.PrintToPdf.Output output)
{
    if (output == Virarth.Print.PrintToPdf.Output.None) return null;
    try
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (pdf, pngs, r) = Virarth.Print.PrintToPdf.ConvertFile(path, output);
        var names = new List<string>();
        if (pdf is not null) names.Add(Path.GetFileName(pdf));
        if (pngs.Count > 0) names.Add(pngs.Count == 1 ? Path.GetFileName(pngs[0]) : $"{pngs.Count} PNGs");
        Console.WriteLine($"printer: {string.Join(" + ", names)} ({r.Pages} page{(r.Pages == 1 ? "" : "s")}, {sw.ElapsedMilliseconds} ms)");
        foreach (var n in r.Notes.Take(5)) Console.WriteLine($"printer:   {n}");
        return pdf ?? pngs.FirstOrDefault();
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                                  or ArgumentException or IndexOutOfRangeException or NullReferenceException
                                  or InvalidCastException or OverflowException or FormatException or NotSupportedException)
    {
        Console.WriteLine($"printer: could not convert {Path.GetFileName(path)}: {e.GetType().Name}: {e.Message}");
        return null;
    }
}
