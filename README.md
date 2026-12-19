# Virarth

English | [日本語](README.ja.md)

**Virarth Beta 2.0 "Critical Soaring"** (Virarth Tools B 2.0)

A virtual machine manager made just for old Windows: 3.1, 95, 98, Me, NT 4.0, 2000 and XP. It runs on QEMU, and each
version of Windows gets a preset of hardware that its own built-in drivers already support. A GUI in the style of
VMware Workstation takes you from creating a VM to using it.

> **The user interface is in Japanese only for now**, and testing was done mainly with Japanese editions of Windows.
> The menu names below are given in Japanese so you can find them.

- [KNOWN_ISSUES.md](KNOWN_ISSUES.md): known problems and workarounds (Japanese)
- [TECHNICAL.md](TECHNICAL.md): how it works, settings, the command line, building (Japanese; in the source only, not in the release)

## Requirements

- Windows 10 (1903 or later) or 11, 64-bit
- .NET 9 Desktop Runtime
- For NT 4.0 / 2000 / XP at full speed: the Windows feature "Windows Hypervisor Platform" (WHPX)
- Installation media and product keys for the guest Windows (not included; bring your own)

## Getting started

1. Start `Virarth.exe`, choose ファイル (File) → 新しい仮想マシン (New Virtual Machine) and pick a preset.
2. Insert your Windows CD with 仮想マシン (VM) → CD に ISO を入れる (Insert ISO), then install with CD から起動 (Boot from CD).
   Windows 3.1 installs from MS-DOS floppies.
3. When Windows is installed, choose Virarth Tools をインストール (Install Virarth Tools).

## Presets

| Preset | OS | CPU | Memory |
|---|---|---|---|
| win31 | Windows 3.1 (MS-DOS) | 486 | 16 MB |
| win95 | Windows 95 | Pentium MMX | 64 MB |
| win98 | Windows 98 SE | Pentium II | 256 MB |
| winme | Windows Me | Pentium III | 256 MB |
| nt4 | Windows NT 4.0 | Pentium II | 128 MB |
| win2000 | Windows 2000 | Pentium III | 256 MB |
| winxp | Windows XP (experimental) | Core 2 Duo (1 core) | 2 GB |

The CPU model and speed (today's speed or period-correct speed), memory, disks and devices can all be changed later.

## Features

- **Virarth Tools**: mouse integration, shared clipboard, clock sync, shutdown from the host, shared folders,
  resizing the guest screen to the window, and display drivers. There is also a version for MS-DOS / Windows 3.1.
- **Standby**: saves the VM's state and stops it; the next start continues where it left off (also from the guest's own Stand by).
- **Snapshots** of the disks.
- **Devices**: hard disks (IDE and SCSI), two CD/DVD drives (including BIN/CUE and CD audio), two floppy drives, networking,
  sound (Sound Blaster 16 and AC97), game controllers and a printer. Media can be swapped from the device bar at the bottom right.
- **Printer**: shows up as a PostScript (color), dot-matrix (ESC/P) or text printer, and every print job becomes a PDF automatically.
- **Full screen**: sets the guest's resolution to match the monitor; screens that can't change are scaled up by whole numbers.
- **3D pass-through** (Glide and OpenGL, experimental).
- **Command line**: `virarthctl.exe` does everything the GUI does, for scripts and automation.
- Imports disks from other emulators (VMware, VirtualBox, Hyper-V and more) with `virarthctl convert`.

## License

Virarth is licensed under **GPL-2.0-or-later** ([LICENSE](LICENSE)). The other software bundled with it keeps its own license
([THIRD_PARTY.md](THIRD_PARTY.md)). No Windows or other Microsoft files are included.
