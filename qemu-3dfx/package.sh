#!/bin/bash
# Makes the QEMU Virarth ships (the "qemu" folder next to Virarth.exe) from build-qemu11.sh's install, trimmed to
# what Virarth runs, plus the GPL source archive that goes with it. Run from the MSYS2 UCRT64 environment.
# Output: $ROOT/dist/qemu (the folder) and $ROOT/dist/virarth-qemu-src-$VER.tar.xz (its source, for the release).
set -euo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=${ROOT:-/c/Users/kenko/qemu3dfx-build}
VER=11.1.3
SRC=${1:-$ROOT/install11}
DIST=$ROOT/dist
DEST=$DIST/qemu
rm -rf "$DEST"
mkdir -p "$DEST/share" "$DEST/licenses"

# qemu-system-i386 runs TCG, qemu-system-x86_64 WHPX (QEMU's Windows build has WHPX only there), qemu-img the disks.
# Not the "w" builds: Virarth starts QEMU from virarthctl, whose console is hidden anyway.
EXES="qemu-system-i386.exe qemu-system-x86_64.exe qemu-img.exe"
for exe in $EXES; do cp "$SRC/$exe" "$DEST/"; done
strip --strip-all "$DEST"/*.exe
# The host side of Glide pass-through: qemu-3dfx loads glide2x.dll / glide3x.dll from QEMU's folder
# (OpenGLide, LGPL-2.1, built by build-openglide.sh). Without them only OpenGL / Direct3D pass through.
GLIDE=$ROOT/build-openglide/.libs
test -f "$GLIDE/libglide2x.dll" || { echo "run build-openglide.sh first"; exit 1; }
cp "$GLIDE/libglide2x.dll" "$DEST/glide2x.dll"
cp "$GLIDE/libglide3x.dll" "$DEST/glide3x.dll"
strip --strip-debug "$DEST/glide2x.dll" "$DEST/glide3x.dll"

# ldd lists every DLL an exe pulls in; keep the ones that come from UCRT64 (not Windows itself).
for exe in $EXES glide2x.dll glide3x.dll; do ldd "$DEST/$exe" | awk '{print $3}' | grep -i '^/ucrt64/' || true; done |
    sort -u > "$DIST/dlls.txt"
while read -r dll; do cp "$dll" "$DEST/"; done < "$DIST/dlls.txt"

# Firmware: only what the pc machine with Virarth's devices loads (share-files.txt says why each one is there).
grep -v '^#' "$HERE/share-files.txt" | awk 'NF {print $1}' | while read -r f; do
    mkdir -p "$DEST/share/$(dirname "$f")"
    cp -r "$SRC/share/$f" "$DEST/share/$f"
done
# SeaBIOS's MP table gets ISA IRQ 5 (Windows NT 4.0's Sound Blaster 16 driver; the script says why)
python3 "$HERE/seabios-mptable-irq5.py" "$DEST/share/bios-256k.bin" || exit 1

# Licenses: QEMU's own, and each UCRT64 package a DLL came from (MSYS2 keeps them in share/licenses/<package>).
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
share\\bios-256k.bin is QEMU's SeaBIOS with one byte changed by seabios-mptable-irq5.py (MP table lists ISA IRQ 5)
and virarth-sb16-mpu401.patch (sb16,mpu401=0x330: a minimal MPU-401).
glide2x.dll and glide3x.dll: OpenGLide from qemu-xtra $(cd "$ROOT/qemu-xtra" && git rev-parse --short HEAD)
(https://github.com/kjliew/qemu-xtra, LGPL-2.1, see licenses\\OpenGLide-LICENSE.txt).
The other DLLs are MSYS2 UCRT64 packages; licenses\\packages.txt lists them with their versions.
Source: virarth-qemu-src-$VER.tar.xz, published with each Virarth release in the same place as Virarth itself.
It holds the QEMU release tarball, the qemu-3dfx files, OpenGLide, the patches and the build scripts.
EOF

# The source archive: everything needed to rebuild this folder.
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
   "$HERE/virarth-whpx-fp-win2k.patch" "$HERE/virarth-sb16-mpu401.patch" "$HERE/build-qemu11.sh" \
   "$HERE/build-openglide.sh" "$HERE/package.sh" "$HERE/share-files.txt" "$HERE/seabios-mptable-irq5.py" "$STAGE/"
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
