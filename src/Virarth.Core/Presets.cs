namespace Virarth;

/// <summary>A fixed hardware profile known to work with a given Windows version.</summary>
public sealed record Preset(
    string Id,
    string Name,
    string Cpu,          // QEMU -cpu model
    int RamMb,
    string DiskSize,     // qemu-img size
    string Vga,          // -vga
    string Nic,          // -nic model
    bool Acpi,
    string Speed,        // icount shift ("3" = 125 MIPS), "auto" or "off"
    string[] Notes,      // for the CLI (mentions its options)
    string[] GuiNotes,   // the same advice for the GUI, in Japanese
    bool UsbTablet = false,   // a USB tablet as the mouse: absolute pointer with the guest's own HID driver
    string Accel = "tcg",     // a new VM's accel: "whpx" for NT, if the host has Windows Hypervisor Platform (VmOps.Create)
    string SoundCard = "sb16",    // VmConfig.SoundCard of a new VM
    int Cores = 1);               // VmConfig.Cores of a new VM

public static class Presets
{
    /// <summary>Max guest IPS at "period" speed (-accel tcg,ips-limit). Turbo Pascal's CRT Delay fails from ~328 MIPS:
    /// win31/win95 stay below that for DOS software; win98/winme run at the speed of their day.</summary>
    public static long PeriodIps(string preset) => preset switch
    {
        "win31" => 62_500_000,              // a Pentium 75-90 / fast 486
        "win95" or "nt4" => 125_000_000,    // a Pentium 133-166
        "win98" => 450_000_000,             // a Pentium II / III 450 (98: 1998, SE: 1999)
        "winme" => 800_000_000,             // a Pentium III 800 (2000)
        _ => 250_000_000,                   // a Pentium II 300 (win2000)
    };

    /// <summary>Windows 95 not yet fixed by the Tools for fast CPUs: it stops with a protection error when a timing loop
    /// seems to take under 1-3 ms (FixFastCpu in agent\virarthagent.c).</summary>
    public static bool NeedsFastCpuFix(VmConfig vm) => vm.Preset == "win95" && !vm.FastCpuFixed;

    /// <summary>Windows 95/98/Me, installed without ACPI, find the PCI bus through the PnP BIOS device list (Vm.PnpBios).</summary>
    public static bool UsesPnpBios(string preset) => preset is "win95" or "win98" or "winme";

    /// <summary>The Tools' std VGA driver can replace Cirrus: vmdisp9x on 9x, Virarth VGA on NT 4.0 / 2000 / XP.</summary>
    public static bool HasStdVgaDriver(string preset) => UsesPnpBios(preset) || preset is "nt4" or "win2000" or "winxp";

    /// <summary>Up to Windows 2000; the winxp preset (Core 2 Duo) is beyond what emulation reaches anyway.</summary>
    public static bool AllowsPeriod(string preset) => preset != "winxp";

    /// <summary>AC97 is a PCI card: everything from Windows 95 on can take it (with a driver); Windows 3.1 keeps the SB16.</summary>
    public static bool AllowsAc97(string preset) => preset != "win31";

    /// <summary>The guest has a driver for QEMU's USB tablet: not DOS / 3.1 and not NT 4.0 (no USB).</summary>
    public static bool AllowsUsbTablet(string preset) => preset is not ("win31" or "nt4");
    /// <summary>9x can take the USB tablet (98 and later have HID; 95 only with the USB supplement), but PS/2
    /// with vmmouse is the way recommended there.</summary>
    public static bool RecommendsUsbTablet(string preset) => preset is "win2000" or "winxp";

    /// <summary>Precise ips-limit for an unfixed Windows 95: at 125 MIPS it still failed sometimes, at 50 never.</summary>
    public const long UnfixedWin95Ips = 50_000_000;

    /// <summary>The -accel tcg,ips-limit cap for this start, or null: PeriodIps, or UnfixedWin95Ips (precise) for an unfixed Windows 95.</summary>
    public static (long Ips, bool Precise)? SpeedCap(VmConfig vm)
    {
        if (NeedsFastCpuFix(vm) && (vm.PeriodSpeed || vm.Speed == "off"))
            return (Math.Min(UnfixedWin95Ips, PeriodIps(vm.Preset)), true);
        if (vm.PeriodSpeed) return (PeriodIps(vm.Preset), false);
        return null;
    }

    /// <summary>Whether period speed is still slow enough for Turbo Pascal's CRT (see PeriodIps).</summary>
    public static bool PeriodSafeForDos(string preset) => PeriodIps(preset) < 300_000_000;

    /// <summary>The period speed for the CLI.</summary>
    public static string DescribePeriod(string preset) => $"~{PeriodIps(preset) / 1_000_000} MIPS at most";

    /// <summary>The period speed in words, for the GUI.</summary>
    public static string PeriodText(string preset) => PeriodIps(preset) switch
    {
        62_500_000 => "約 62 MIPS（Pentium 75〜90 / 速い 486 くらい）",
        125_000_000 => "約 125 MIPS（Pentium 133〜166 くらい）",
        450_000_000 => "約 450 MIPS（Pentium II / III 450 くらい）",
        800_000_000 => "約 800 MIPS（Pentium III 800 くらい）",
        _ => "約 250 MIPS（Pentium II 300 くらい）",
    };

    /// <summary>What period speed is for, under the radio button in the settings window.</summary>
    public static string PeriodNote(string preset) => PeriodSafeForDos(preset)
        ? "速すぎる CPU で止まる古いソフト（DOS の Turbo Pascal 製の「Runtime error 200」など）向け。速さを当時の CPU くらいに固定し、時計は実際の時間に合わせる。この速さはエミュレーションでしか出せないので、仮想化（WHPX）の VM もこのときはエミュレーションで動く。"
        : "このころの PC の速さに抑える。Windows のソフトやゲームは、ふつうはノーマルで問題ない。速すぎる CPU で止まる古い DOS ソフト（Turbo Pascal 製の「Runtime error 200」など）は、この速さでも止まる。それには Windows 95 か Windows 3.1 の VM を使う。この速さはエミュレーションでしか出せないので、仮想化（WHPX）の VM もこのときはエミュレーションで動く。";

    public static readonly Preset[] All =
    [
        new("win31", "Windows 3.1 (on MS-DOS)",
            Cpu: "486", RamMb: 16, DiskSize: "500M",
            // No icount: Windows 3.1 never halts the CPU, so icount skews its clock and the sound crackles. DOS then sees
            // the host's speed, too fast for Turbo Pascal ("Runtime error 200"): lower the CPU limit.
            Vga: "std", Nic: "ne2k_isa", Acpi: false, Speed: "off",
            Notes:
            [
                "Install from floppy images: MS-DOS first (--floppy <disk1.img> --boot floppy), then Windows 3.1. Swap disks while it runs with: virarthctl floppy <name> <next.img>.",
                "A 500MB disk stays within what MS-DOS 6.x handles without extra drivers (FAT16, one 2GB partition at most).",
                "Standard VGA (Bochs VBE): Windows 3.1 installs with its own VGA driver (640x480, 16 colours); the Tools then put in WINVBE (GPL), 1024x768 with 256 colours (16-bit colour works too: SYSTEM.INI [WINVBE] Depth=16).",
                "Sound Blaster 16 at 220h, IRQ 5, DMA 1/5, plus an AdLib (OPL2) at 388h for DOS games. The NIC is an ISA NE2000 at 300h, IRQ 9 (Windows for Workgroups 3.11 has a driver).",
                "Virarth Tools for DOS come on a floppy (virarthctl tools <name>; run A:\\INSTALL at the DOS prompt): mouse integration (VBADOS' VBMOUSE, also in Windows 3.1), the CD drive (XCDROM + the DOS's MSCDEX), and in Windows 3.1 the WINVBE display driver and sound (Windows' own Sound Blaster 1.5 and Ad Lib drivers, taken from the Windows CD, or INSTALL asks for the Windows disk that has them). No clipboard sharing or shutdown from the host. Install Windows 3.1 before the Tools: with VBMOUSE loaded, Windows Setup's own mouse driver only moves sideways and then stops (C:\\VIRARTH\\VBMOUSE INTEG OFF before SETUP if the Tools are already in, and run INSTALL again after it).",
                "EMS works with the QEMU that comes with Virarth (it fixes a TCG bug that hung the Japanese IME MSIMEK.SYS at boot). With the official QEMU, press F8 at boot and skip EMM386.",
                "DEVICE=C:\\DOS\\POWER.EXE in CONFIG.SYS lets DOS rest the CPU when idle.",
            ],
            GuiNotes:
            [
                "フロッピーのイメージからインストールします。まず MS-DOS の 1 枚目から起動し、次に Windows 3.1 を入れます。ディスクは動かしたまま「フロッピーにイメージを入れる」で入れ替えられます。",
                "ディスクは 500MB（MS-DOS 6.x がそのまま扱える大きさ）。",
                "サウンドは Sound Blaster 16（220h、IRQ 5、DMA 1/5）と、DOS のゲーム用の AdLib。ネットワークは ISA の NE2000（300h、IRQ 9）。",
                "Virarth Tools は DOS 用のフロッピーで入れます（DOS のプロンプトで A:\\INSTALL）。マウス統合（Windows 3.1 の中でも）と CD ドライブが使えるようになります。Windows 3.1 には画面ドライバ WINVBE（1024×768・256 色）とサウンド（Windows に付いている Sound Blaster 1.5 と Ad Lib のドライバ）も入ります。サウンドのドライバは Windows の CD から取ります。フロッピーから入れた場合は、INSTALL が「ディスク 4 を A: に」のように聞いてくるので、そのディスクのイメージに入れ替えてください。",
                "Tools は Windows 3.1 を入れたあとに入れてください。先に入れると、Windows のセットアップ中にマウスが横にしか動かず、途中で止まります。もう入れてしまったときは、SETUP の前に C:\\VIRARTH\\VBMOUSE INTEG OFF を実行し、セットアップが終わったら A:\\INSTALL をもう一度実行してください。",
                "日本語版 MS-DOS は、Virarth に付いている QEMU なら EMS ありでそのまま起動します（公式の QEMU には日本語入力のところで止まるバグがあり、そのときは起動時に F8 を押して EMM386 を飛ばしてください）。",
            ]),
        new("win95", "Windows 95 (OSR2 recommended)",
            Cpu: "pentium", RamMb: 64, DiskSize: "2G",
            // Speed off, but held at ~50 MIPS until Virarth Tools fix Win95's fast-CPU bugs (Presets.SpeedCap).
            Vga: "cirrus", Nic: "pcnet", Acpi: false, Speed: "off",
            Notes:
            [
                "Speed is off (no icount). Windows 95 stops at boot on a fast CPU ('Windows protection error'): until Virarth Tools have fixed that (they patch IOS and NDIS), the VM runs at ~50 MIPS (if it still stops, reset it); after the next start, at full speed. --cpu-speed period (~125 MIPS) for old DOS software.",
                "Keep RAM <= 480MB; Win95 crashes above that.",
                "Original Win95 (not OSR2) uses FAT16, so a 2GB disk is the limit.",
                "Many Win95 CDs are not bootable: use --floppy with a boot disk image.",
            ],
            GuiNotes:
            [
                "Windows 95 は CPU が速いと起動中に「Windows 保護エラー」で止まります。Virarth Tools がこれを直すまでは CPU を約 50 MIPS に抑え（それでも止まったらリセットしてください）、直したあとの起動からは全速で動きます。",
                "メモリは 480MB 以下に（それより多いと Win95 が落ちます）。最初の Win95（OSR2 でないもの）はディスク 2GB まで。",
                "多くの Win95 の CD は起動できません。そのときは起動ディスクのイメージをフロッピーに入れて、フロッピーから起動してください。",
            ]),
        new("win98", "Windows 98 SE",
            Cpu: "pentium2", RamMb: 256, DiskSize: "8G",
            // No icount: it slows the guest down a lot, worst while Windows draws; a fixed shift is worse still.
            Vga: "cirrus", Nic: "pcnet", Acpi: true, Speed: "off",
            Notes:
            [
                "Speed is off (no icount): icount makes TCG about 2.5x slower, and drawing on the screen (VGA access) far slower still. A fixed icount shift also makes parts of the boot crawl. DOS programs in the guest see the host's speed: use --cpu-speed period for old ones that stop on fast CPUs.",
                "Keep RAM <= 512MB; above that Win98 needs vcache patches.",
                "Cirrus gives 16-bit colour with the built-in driver; for true colour install the VBEMP driver with --vga std.",
                "The Win98 SE CD is bootable: start with --cd <iso> --boot cd.",
            ],
            GuiNotes:
            [
                "メモリは 512MB 以下に（それより多いと Win98 が起動しません）。",
                "画面は Cirrus（Windows 付属のドライバで 16bit カラー）。",
                "Win98 SE の CD から、そのまま起動してインストールできます。",
            ]),
        new("winme", "Windows Me (not recommended in beta 1.0)",
            Cpu: "pentium3", RamMb: 256, DiskSize: "8G",
            Vga: "cirrus", Nic: "pcnet", Acpi: true, Speed: "off",
            Notes:
            [
                "Not recommended in Virarth beta 1.0 (planned for 2.0): Windows Me usually installs without ACPI, then finds no PCI bus, so the CD drive and the network disappear and Virarth Tools cannot be installed.",
                "Speed is off, as for win98 (icount slows TCG down, most of all while drawing; not yet tried on Me).",
                "Keep RAM <= 512MB.",
                "The Win Me CD is bootable: start with --cd <iso> --boot cd.",
            ],
            GuiNotes:
            [
                "⚠ Windows Me は β 1.0 では非推奨です（2.0 で対応予定）。インストールはできますが、ACPI なしで入ると PCI バスが見つからず、CD ドライブとネットワークが使えなくなり、Virarth Tools も入れられません。",
                "メモリは 512MB 以下に。",
                "Windows Me の CD から、そのまま起動してインストールできます。",
            ]),
        new("nt4", "Windows NT 4.0",
            Cpu: "pentium2", RamMb: 128, DiskSize: "4G",
            Vga: "cirrus", Nic: "pcnet", Acpi: false, Speed: "auto",
            Notes:
            [
                "No ACPI (NT 4.0 predates it). Cirrus, PCnet and Sound Blaster 16 all have drivers on the NT 4.0 CD; the SB16 is at I/O 220, IRQ 5, DMA 1/5.",
                "Setup without a service pack can only boot from the first 4GB (FAT, converted to NTFS later): keep the system partition within that.",
                "The NT 4.0 CD is bootable: start with --cd <iso> --boot cd.",
                "Mouse integration comes from Virarth Tools in the GUI (the agent moves the pointer); before logon, or without the Tools, " +
                "click into the screen and Ctrl+Alt lets go. The Tools also give clipboard sharing, clock and shutdown.",
            ],
            GuiNotes:
            [
                "ACPI はありません（NT 4.0 は ACPI より前の OS です）。画面・ネットワーク・サウンドのドライバは NT 4.0 の CD に入っています（サウンドは I/O 220、IRQ 5、DMA 1/5）。",
                "サービスパックなしのセットアップでは、起動するパーティションを先頭 4GB 以内に作ってください。",
                "NT 4.0 の CD から、そのまま起動してインストールできます。",
                "Virarth Tools を入れると、マウス統合・クリップボード共有・時計合わせ・シャットダウンが使えます。ログオン画面と Tools を入れる前は、画面をクリックするとマウスが閉じ込められ、Ctrl+Alt で放せます。",
            ],
            Accel: "whpx"),
        new("win2000", "Windows 2000",
            Cpu: "pentium3", RamMb: 256, DiskSize: "8G",
            Vga: "cirrus", Nic: "pcnet", Acpi: true, Speed: "auto",
            Notes:
            [
                "The mouse is a USB tablet: Windows 2000's own HID driver gives an absolute pointer, no Virarth Tools needed for that.",
                "Until Windows is installed (Virarth Tools' agent has connected once), every boot adds -win2k-hack (slower disk writes): Setup needs it, the CD part ('disk full') and the GUI part after its reboot (without it GUI-mode Setup started over again and again).",
                "The Windows 2000 CD is bootable: start with --cd <iso> --boot cd.",
            ],
            GuiNotes:
            [
                "マウスは USB タブレットです。Windows 2000 付属のドライバだけで、マウスが画面に閉じ込められずに動きます。",
                "インストールが終わるまで（Virarth Tools が初めてつながるまで）は、セットアップ用の設定を付けて起動します（ディスクの書き込みが少し遅くなります）。これがないと、CD の段階では「ディスクがいっぱい」になり、GUI の段階では再起動のあとセットアップが最初からやり直しになります。",
                "Windows 2000 の CD から、そのまま起動してインストールできます。",
            ],
            UsbTablet: true, Accel: "whpx"),
        new("winxp", "Windows XP (experimental)",
            Cpu: "core2duo", RamMb: 2048, DiskSize: "40G",
            // Std VGA: XP's Cirrus driver stops at 16-bit colour; VIRVGA (Tools CD) gives 32-bit.
            Vga: "std", Nic: "rtl8139", Acpi: true, Speed: "auto",
            Notes:
            [
                "Experimental (full support planned for Virarth 2.0). A late-XP PC (2008-2014, SP3): Core 2 Duo (1 core for now), 2GB, 40GB. The same base as win2000: ACPI, WHPX, a USB tablet as the mouse (XP's own HID driver, absolute pointer).",
                "Sound is an AC97 and the network an RTL8139: Windows XP has drivers for both. The display is standard VGA, for Virarth VGA (Virarth's own driver, up to 1920x1200 in 32-bit colour): XP itself has no driver for it, so until it is in the screen is 640x480, 16 colours. Install it from the Tools CD: VIRVGA\\VVINST.EXE (--vga cirrus gives XP's own driver instead, up to 16-bit colour).",
                "Install with 1 core: with 2 cores on WHPX, Setup stops (a known issue, not being worked on). XP picks its HAL in Setup, so an XP installed with 1 core keeps using 1. No period speed (emulation can't reach a late-XP PC).",
                "Keep the disk at 128GB or less (XP without SP1 can't use more; nothing from XP's time needs it).",
                "Windows XP asks for activation again when the hardware changes a lot: change the CPU, network or sound card only when you have to.",
                "The Windows XP CD is bootable: start with --cd <iso> --boot cd.",
            ],
            GuiNotes:
            [
                "試験的です（Virarth 2.0 で本格対応の予定）。XP 後期（2008〜2014 年、SP3）の PC です：Core 2 Duo（1 コアで動かします）、メモリ 2GB、ディスク 40GB。マウスは USB タブレット（XP 付属のドライバで、画面に閉じ込められずに動きます）。",
                "サウンドは AC97、ネットワークは RTL8139 です。どちらも XP 付属のドライバで動きます。",
                "画面は標準 VGA です。Virarth の画面ドライバ「Virarth VGA」（最大 1920×1200・32 ビット カラー）用で、XP 自体にはドライバがないため、入れるまでは 640×480・16 色です。Virarth Tools の CD の VIRVGA\\VVINST.EXE で入れてください（設定で Cirrus にすると、XP 付属のドライバで 16 ビット カラーまで出ます）。",
                "1 コアで入れてください。WHPX で 2 コアにすると、XP のセットアップが止まります（既知の問題です）。XP はセットアップのときにコア数に合わせた作りになるので、1 コアで入れた XP は 1 コアのまま使います。",
                "ディスクは 128GB 以下に（サービスパックなしの XP はそれより大きいディスクを扱えません。当時のソフトにはそれで十分です）。",
                "XP はハードウェアが大きく変わるとライセンス認証をやり直すよう求めます。CPU・ネットワーク・サウンドは、必要なときだけ変えてください。",
                "Windows XP の CD から、そのまま起動してインストールできます。",
            ],
            UsbTablet: true, Accel: "whpx", SoundCard: "ac97"),
            // 1 core: XP Setup hangs with 2 cores on WHPX (known issue).
    ];

    public static Preset? Find(string id) =>
        All.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Human readable speed: icount shift N means one instruction every 2^N ns.</summary>
    public static string DescribeSpeed(VmConfig vm) =>
        vm.Speed == "off" && NeedsFastCpuFix(vm)
            ? $"off, but ~{UnfixedWin95Ips / 1_000_000} MIPS until Virarth Tools fix Windows 95 for fast CPUs"
            : DescribeSpeed(vm.Speed);

    public static string DescribeSpeed(string speed) => speed switch
    {
        "off" => "unlimited (host speed, not fixed)",
        "auto" => "auto (deterministic clock, adapts to host)",
        _ when int.TryParse(speed, out var shift) => $"~{1000 >> shift} MIPS (icount shift={shift})",
        _ => speed,
    };
}
