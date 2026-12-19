#!/bin/bash
# Makes the trimmed QEMU folder Virarth ships plus its GPL source archive (MSYS2 UCRT64).
# Output: $ROOT/dist/qemu and $ROOT/dist/virarth-qemu-src-$VER.tar.xz
set -euo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=${ROOT:-/c/Users/${USERNAME:-$USER}/qemu3dfx-build}
VER=11.1.3
SRC=${1:-$ROOT/install11}
# Refuse stale install11 exes (make without 'meson install').
for exe in qemu-system-i386.exe qemu-system-x86_64.exe qemu-img.exe; do
    if [ -f "$ROOT/build11/$exe" ] && [ "$ROOT/build11/$exe" -nt "$SRC/$exe" ]; then
        echo "$ROOT/build11/$exe is newer than $SRC/$exe: run 'meson install --no-rebuild' in build11 first"; exit 1
    fi
done
DIST=$ROOT/dist
DEST=$DIST/qemu
rm -rf "$DEST"
mkdir -p "$DEST/share" "$DEST/licenses"

# i386 = TCG, x86_64 = WHPX (Windows build has WHPX only there).
EXES="qemu-system-i386.exe qemu-system-x86_64.exe qemu-img.exe"
for exe in $EXES; do cp "$SRC/$exe" "$DEST/"; done
strip --strip-all "$DEST"/*.exe
# Host-side Glide (OpenGLide, LGPL-2.1).
GLIDE=$ROOT/build-openglide/.libs
test -f "$GLIDE/libglide2x.dll" || { echo "run build-openglide.sh first"; exit 1; }
cp "$GLIDE/libglide2x.dll" "$DEST/glide2x.dll"
cp "$GLIDE/libglide3x.dll" "$DEST/glide3x.dll"
strip --strip-debug "$DEST/glide2x.dll" "$DEST/glide3x.dll"

# UCRT64 DLLs only.
for exe in $EXES glide2x.dll glide3x.dll; do ldd "$DEST/$exe" | awk '{print $3}' | grep -i '^/ucrt64/' || true; done |
    sort -u > "$DIST/dlls.txt"
while read -r dll; do cp "$dll" "$DEST/"; done < "$DIST/dlls.txt"

# Firmware list: share-files.txt
grep -v '^#' "$HERE/share-files.txt" | awk 'NF {print $1}' | while read -r f; do
    mkdir -p "$DEST/share/$(dirname "$f")"
    cp -r "$SRC/share/$f" "$DEST/share/$f"
done
# Virarth SeaBIOS; fallback: QEMU's with the MP table IRQ 5 byte patch.
if [ -f "$ROOT/seabios-virarth/out/bios.bin" ]; then
    cp "$ROOT/seabios-virarth/out/bios.bin" "$DEST/share/bios-256k.bin"
else
    echo "warning: no seabios-virarth build (build-seabios.sh); using QEMU's SeaBIOS with the MP table patch"
    python3 "$HERE/seabios-mptable-irq5.py" "$DEST/share/bios-256k.bin" || exit 1
fi

# Licenses: QEMU, qemu-3dfx, OpenGLide, each UCRT64 package used.
SRCTREE=$ROOT/qemu-$VER
cp "$SRCTREE/COPYING" "$DEST/licenses/QEMU-COPYING.txt"
cp "$SRCTREE/COPYING.LIB" "$DEST/licenses/QEMU-COPYING.LIB.txt"
cp "$ROOT/qemu-3dfx/LICENSE" "$DEST/licenses/qemu-3dfx-LICENSE.txt"
cp "$ROOT/qemu-xtra/LICENSE" "$DEST/licenses/OpenGLide-LICENSE.txt"
: > "$DEST/licenses/packages.txt"
while read -r dll; do pacman -Qqo "$dll"; done < "$DIST/dlls.txt" | sort -u | while read -r pkg; do
    pacman -Q "$pkg" >> "$DEST/licenses/packages.txt"
    name=${pkg#mingw-w64-ucrt-x86_64-}   # the licenses folder drops the package prefix
    if [ -d "/ucrt64/share/licenses/$name" ]; then cp -r "/ucrt64/share/licenses/$name" "$DEST/licenses/"
    else echo "no license folder for $pkg" >&2; fi
done

QEMU3DFX_REV=$(cd "$ROOT/qemu-3dfx" && git rev-parse --short HEAD)
cat > "$DEST/VIRARTH-QEMU.txt" <<EOF
QEMU $VER built for Virarth (GPL-2.0, see licenses\\QEMU-COPYING.txt).
Changes from the QEMU release: qemu-3dfx $QEMU3DFX_REV (https://github.com/kjliew/qemu-3dfx) hw/3dfx and hw/mesa
with virarth-qemu111-3dfx.patch, virarth-tcg-jmp16-wrap.patch (a TCG fix for 16-bit jmp wrapping past IP 0)
virarth-sdl-parent.patch (the SDL window is created inside Virarth's window)
virarth-utf8-manifest.patch (the exes run with the UTF-8 code page, for paths with non-ASCII names)
virarth-vrd.patch (block/vrd.c, the VRD disk image format Virarth's VMs use)
virarth-rpc.patch (hw/misc/virarth-rpc.c, the device the MS-DOS / Windows 3.1 shared folder talks through)
virarth-whpx-gva.patch (WHPX: string I/O translates guest addresses through Hyper-V)
virarth-icount-catchup.patch (-icount shift=N,align=on: a guest that fell behind real time catches up)
virarth-ips-limit.patch (-accel tcg,ips-limit=N: at most N guest instructions a second, without icount)
virarth-vmmouse-still.patch (vmmouse's PS/2 interrupt packet carries no movement)
virarth-whpx-string-io.patch (WHPX: a whole rep insw/outsw at once)
virarth-whpx-vga-burst.patch (WHPX: after a VGA exit, the following instructions run in QEMU's emulator)
virarth-whpx-kick.patch (WHPX: a run is canceled only while the vCPU is in one)
virarth-whpx-fp-win2k.patch (-win2k-hack delays the DMA IRQ too; WHPX keeps all 80 bits of the x87 registers)
virarth-sb16-dma-pace.patch (the SB16 DMA moves only as fast as it plays)
virarth-ips-nap.patch (ips-limit sleeps in short naps on a high-resolution timer)
virarth-win-timers.patch (Windows: no timer throttling, high-resolution main-loop waits)
virarth-vga-dac8-migration.patch (the VGA's 8-bit DAC flag is set again after a migration, for Virarth's standby)
virarth-vga-overlay.patch (a YUV video overlay on the std VGA, for DirectDraw video on Windows 9x)
virarth-cue-cdda.patch (block/cue.c, CUE/BIN CD images; CD audio on the IDE CD drive, through ide-cd's audiodev)
virarth-whpx-init.patch (WHPX: a halted vCPU with an INIT pending is not idle)
virarth-sb16-idle.patch (SB16: the voice goes off when the DMA stops asking for data)
virarth-sb16-volume.patch (SB16: the mixer volumes change the sound)
virarth-ac97-volume.patch (AC97: volumes in dB)
virarth-cd-volume.patch (CD audio follows the mixer's CD and master volumes)
virarth-midi-volume.patch (FM music follows the SB16's MIDI and master volumes)
virarth-lpt-1284.patch (the parallel port answers IEEE 1284 device ID requests: Plug and Play printers)
virarth-gameport.patch (a game port with a gamepad or joystick, analog or SideWinder, fed by the host's game controller)
virarth-whpx-save.patch (WHPX VMs with kernel-irqchip=off can be saved: standby on Windows 2000/XP)
virarth-lsi-io-reentrancy.patch (the LSI 53C810 may move data into its own I/O registers: Windows 98's SCSI driver)
virarth-lsi-status-bits.patch (the LSI 53C810's ISTAT CON and FIFO clear bits as on the real chip: Windows Me's SCSI driver)
virarth-whpx-event-irq.patch (WHPX, kernel-irqchip=off: no interrupt injected while an exception is pending; Windows NT 4.0 setup hang)
virarth-whpx-excp-nr.patch (WHPX: an injected exception is marked delivered, so a saved state does not inject it again; Windows NT 4.0 standby)
virarth-cirrus-cursor-palette.patch (a saved state keeps the Cirrus hardware cursor's colours: the pointer is not black after standby, Windows NT 4.0)
virarth-net-stats.patch (each NIC counts the bytes it received and sent, shown by "info network": the GUI's network lamp)
share\\bios-256k.bin is Virarth's SeaBIOS (virarth-seabios-pnpbios.patch: PnP BIOS device nodes, MP table lists ISA IRQ 5; virarth-seabios-apm.patch: APM can stand by, for Windows 95/98)
and virarth-sb16-mpu401.patch (sb16,mpu401=0x330: a minimal MPU-401).
glide2x.dll and glide3x.dll: OpenGLide from qemu-xtra $(cd "$ROOT/qemu-xtra" && git rev-parse --short HEAD)
(https://github.com/kjliew/qemu-xtra, LGPL-2.1, see licenses\\OpenGLide-LICENSE.txt).
The other DLLs are MSYS2 UCRT64 packages; licenses\\packages.txt lists them with their versions.
Source: virarth-qemu-src-$VER.tar.xz, published with each Virarth release in the same place as Virarth itself.
It holds the QEMU release tarball, the qemu-3dfx files, OpenGLide, the patches and the build scripts.
EOF

STAGE=$DIST/virarth-qemu-src-$VER
rm -rf "$STAGE"
mkdir -p "$STAGE/qemu-3dfx"
cp "$ROOT/qemu-$VER.tar.xz" "$STAGE/"
cp -r "$ROOT/qemu-3dfx/qemu-0/hw/3dfx" "$ROOT/qemu-3dfx/qemu-1/hw/mesa" "$ROOT/qemu-3dfx/scripts" "$STAGE/qemu-3dfx/"
cp "$ROOT/qemu-3dfx/LICENSE" "$STAGE/qemu-3dfx/" 2>/dev/null || true
echo "qemu-3dfx commit: $(cd "$ROOT/qemu-3dfx" && git rev-parse HEAD)" > "$STAGE/qemu-3dfx/COMMIT.txt"
mkdir -p "$STAGE/qemu-xtra"
(cd "$ROOT/qemu-xtra" && git archive --format=tar HEAD openglide LICENSE README.md) | tar -C "$STAGE/qemu-xtra" -xf -
echo "qemu-xtra commit: $(cd "$ROOT/qemu-xtra" && git rev-parse HEAD)" > "$STAGE/qemu-xtra/COMMIT.txt"
cp "$HERE/virarth-qemu111-3dfx.patch" "$HERE/virarth-tcg-jmp16-wrap.patch" "$HERE/virarth-sdl-parent.patch" \
   "$HERE/virarth-utf8-manifest.patch" "$HERE/virarth-vrd.patch" "$HERE/virarth-rpc.patch" \
   "$HERE/virarth-whpx-gva.patch" "$HERE/virarth-icount-catchup.patch" "$HERE/virarth-ips-limit.patch" "$HERE/virarth-vmmouse-still.patch" \
   "$HERE/virarth-whpx-string-io.patch" "$HERE/virarth-whpx-vga-burst.patch" "$HERE/virarth-whpx-kick.patch" \
   "$HERE/virarth-whpx-fp-win2k.patch" "$HERE/virarth-sb16-mpu401.patch" "$HERE/virarth-sb16-dma-pace.patch" "$HERE/virarth-ips-nap.patch" \
   "$HERE/virarth-win-timers.patch" "$HERE/virarth-vga-dac8-migration.patch" "$HERE/virarth-vga-overlay.patch" "$HERE/virarth-cue-cdda.patch" "$HERE/virarth-whpx-init.patch" "$HERE/virarth-sb16-idle.patch" "$HERE/virarth-sb16-volume.patch" "$HERE/virarth-ac97-volume.patch" "$HERE/virarth-cd-volume.patch" "$HERE/virarth-midi-volume.patch" "$HERE/virarth-lpt-1284.patch" "$HERE/virarth-gameport.patch" "$HERE/virarth-whpx-save.patch" \
   "$HERE/virarth-hid-reset.patch" "$HERE/virarth-sdl-mousemode.patch" "$HERE/virarth-lsi-io-reentrancy.patch" "$HERE/virarth-lsi-status-bits.patch" \
   "$HERE/virarth-whpx-event-irq.patch" "$HERE/virarth-whpx-excp-nr.patch" "$HERE/virarth-cirrus-cursor-palette.patch" "$HERE/virarth-net-stats.patch" "$HERE/build-qemu11.sh" \
   "$HERE/build-openglide.sh" "$HERE/package.sh" "$HERE/share-files.txt" "$HERE/seabios-mptable-irq5.py" "$HERE/build-seabios.sh" "$HERE/virarth-seabios-pnpbios.patch" "$HERE/virarth-seabios-apm.patch" "$STAGE/"
cp "$DEST/licenses/packages.txt" "$STAGE/msys2-packages.txt"
cat > "$STAGE/README.txt" <<EOF
Source of the QEMU in Virarth's "qemu" folder.
Build in MSYS2 UCRT64: put qemu-$VER.tar.xz, a qemu-3dfx checkout at the commit in qemu-3dfx/COMMIT.txt
(https://github.com/kjliew/qemu-3dfx), qemu-xtra/ (OpenGLide, also at https://github.com/kjliew/qemu-xtra)
and virarth-qemu111-3dfx.patch in one folder, then run (with ROOT=<that folder>)
build-qemu11.sh, build-openglide.sh and package.sh.
The DLLs are the MSYS2 packages in msys2-packages.txt; their sources are at https://repo.msys2.org/mingw/sources/
EOF
tar -C "$DIST" -cJf "$DIST/virarth-qemu-src-$VER.tar.xz" "virarth-qemu-src-$VER"
rm -rf "$STAGE"

ls "$DEST"
du -sh "$DEST" "$DIST/virarth-qemu-src-$VER.tar.xz"
