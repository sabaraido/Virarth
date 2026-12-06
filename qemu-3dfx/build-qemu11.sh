#!/bin/bash
# Builds QEMU 11.1.3 with qemu-3dfx (Glide + MESA GL pass-through) for Virarth.
# Run from the MSYS2 UCRT64 environment. Expects in $ROOT:
#   qemu-11.1.3.tar.xz          https://download.qemu.org/qemu-11.1.3.tar.xz
#   qemu-3dfx/                  git clone -c core.autocrlf=false https://github.com/kjliew/qemu-3dfx (commit b94d988)
#   virarth-qemu111-3dfx.patch    qemu-3dfx's 9.2 patch ported to 11.1 (this folder)
# Output: $ROOT/install11; package.sh then makes the trimmed copy Virarth ships ($ROOT/dist/qemu).
set -uo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=${ROOT:-/c/Users/kenko/qemu3dfx-build}
VER=11.1.3
SRC="$ROOT/qemu-$VER"
cd "$ROOT" || exit 1
rm -rf "$SRC"
# A few firmware sources under roms/ are symlinks Windows can't create; QEMU doesn't need them.
tar xf "qemu-$VER.tar.xz" 2>/dev/null
test -f "$SRC/configure" || exit 1
cd "$SRC"
cp -r ../qemu-3dfx/qemu-0/hw/3dfx ../qemu-3dfx/qemu-1/hw/mesa ./hw/
patch -p1 -i ../virarth-qemu111-3dfx.patch || exit 1
# TCG fix: a 16-bit jmp whose IP wraps past 0 (MS-DOS 6.2V MSIMEK.SYS with EMS on) ran from the unwrapped address.
patch -p1 -i "$HERE/virarth-tcg-jmp16-wrap.patch" || exit 1
# The SDL window is created inside the GUI's VM tab (VIRARTH_PARENT_HWND) instead of showing on the desktop first.
patch -p1 -i "$HERE/virarth-sdl-parent.patch" || exit 1
# The exes run with the UTF-8 code page, so SDL's UTF-8 argv and the ANSI file APIs agree (paths with Japanese names).
patch -p1 -i "$HERE/virarth-utf8-manifest.patch" || exit 1
# VRD, Virarth's disk format (block/vrd.c): fast with writeback, safe when QEMU or the host dies. docs/vrd-format.md
patch -p1 -i "$HERE/virarth-vrd.patch" || exit 1
# virarth-rpc: ports 5F0h-5F3h to the host, for the MS-DOS / Windows 3.1 shared folder (VIRSF.EXE)
patch -p1 -i "$HERE/virarth-rpc.patch" || exit 1
# WHPX: string I/O translates guest addresses through Hyper-V (Windows 3.1 enhanced mode quit to DOS without it)
patch -p1 -i "$HERE/virarth-whpx-gva.patch" || exit 1
# -icount shift=N,align=on: a guest that fell behind real time catches up (Virarth's "period" CPU speed)
patch -p1 -i "$HERE/virarth-icount-catchup.patch" || exit 1
# -accel tcg,ips-limit=N: a speed cap without icount (Virarth's "period" CPU speed since 2026-12-03; after catchup)
patch -p1 -i "$HERE/virarth-ips-limit.patch" || exit 1
# vmmouse's PS/2 interrupt packet no longer moves 1 to the right (the Windows 9x pointer shook under integration)
patch -p1 -i "$HERE/virarth-vmmouse-still.patch" || exit 1
# WHPX: a whole rep insw/outsw at once, one translation per page (Windows 2000's NTLDR read ~300 KB/s; after gva)
patch -p1 -i "$HERE/virarth-whpx-string-io.patch" || exit 1
# WHPX: after a VGA exit, the following instructions run in QEMU's emulator (Windows 2000's boot logo; after string-io)
patch -p1 -i "$HERE/virarth-whpx-vga-burst.patch" || exit 1
# WHPX: a run is canceled only while the vCPU is in one (Windows NT 4.0's setup hung, kernel-irqchip=off; after vga-burst)
patch -p1 -i "$HERE/virarth-whpx-kick.patch" || exit 1
# -win2k-hack delays the DMA completion IRQ too (Windows 2000's GUI setup rebooted under WHPX); WHPX keeps all
# 80 bits of the x87 registers (after kick)
patch -p1 -i "$HERE/virarth-whpx-fp-win2k.patch" || exit 1
# sb16,mpu401=0x330: a minimal MPU-401 (Windows 2000's SB16 driver waited ~17 s for one at every boot)
patch -p1 -i "$HERE/virarth-sb16-mpu401.patch" || exit 1
# qemu-3dfx's own step: fits hw/3dfx and hw/mesa to this QEMU and stamps its commit (rev_) into them and vl.c.
# The guest wrappers refuse a host whose stamp differs ("OPENGL32.DLL can't start"), so this is not optional.
bash ../qemu-3dfx/scripts/sign_commit -git=../qemu-3dfx || { echo "sign_commit failed"; exit 1; }
test "$(grep -h 'rev_\[\] = ' hw/3dfx/g2xfuncs.h hw/mesa/mglfuncs.h system/vl.c | grep -c "$(cd ../qemu-3dfx && git rev-parse --short HEAD)-")" = 3 ||
    { echo "qemu-3dfx signature missing"; exit 1; }
# Windows only allows the build-tree symlinks in Developer Mode; we run the installed copy.
sed -i -e "s/^for source, dest in json.loads(out).items():/for source, dest in ({} if os.name == 'nt' else json.loads(out)).items():/" \
    scripts/symlink-install-tree.py
grep -q "os.name == 'nt' else json" scripts/symlink-install-tree.py || { echo "symlink-install-tree.py changed"; exit 1; }
# configure's mkvenv can't install its bundled wheels on Windows (pip rejects the file://C:/ URL).
python3 -c 'import pycotap' 2>/dev/null ||
    python3 -m pip install --no-index --break-system-packages python/wheels/pycotap-*.whl
rm -rf "$ROOT/build11" && mkdir "$ROOT/build11" && cd "$ROOT/build11" || exit 1
# Only what Virarth uses: SDL is the one display (the GUI adopts its window and qemu-3dfx draws into it, so
# OpenGL stays), slirp the network, DirectSound the sound. GTK, VNC, curses and D-Bus display only added DLLs.
"$SRC/configure" --target-list=i386-softmmu,x86_64-softmmu \
    --enable-whpx --disable-guest-agent --enable-sdl --enable-opengl --enable-slirp \
    --disable-gtk --disable-vnc --disable-curses --disable-dbus-display --disable-png \
    --disable-bzip2 --disable-lzo --disable-plugins \
    --disable-docs --disable-werror --prefix="$ROOT/install11" || exit 1
# -k: some qtest programs may fail to link on MinGW; they aren't installed, so keep going.
make -k -j"$(nproc)"
for exe in qemu-system-i386.exe qemu-system-x86_64.exe qemu-img.exe; do
    test -f "$exe" || { echo "missing $exe"; exit 1; }
done
rm -rf "$ROOT/install11"
./pyvenv/bin/meson install --no-rebuild
