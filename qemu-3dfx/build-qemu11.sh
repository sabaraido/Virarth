#!/bin/bash
# Builds QEMU 11.1.3 + qemu-3dfx for Virarth (MSYS2 UCRT64). Output: $ROOT/install11; then package.sh.
# $ROOT needs qemu-11.1.3.tar.xz, qemu-3dfx/ (kjliew/qemu-3dfx b94d988, autocrlf=false), virarth-qemu111-3dfx.patch
set -uo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=${ROOT:-/c/Users/${USERNAME:-$USER}/qemu3dfx-build}
VER=11.1.3
SRC="$ROOT/qemu-$VER"
cd "$ROOT" || exit 1
rm -rf "$SRC"
# Some roms/ symlinks can't be created on Windows; not needed.
tar xf "qemu-$VER.tar.xz" 2>/dev/null
test -f "$SRC/configure" || exit 1
cd "$SRC"
cp -r ../qemu-3dfx/qemu-0/hw/3dfx ../qemu-3dfx/qemu-1/hw/mesa ./hw/
patch -p1 -i ../virarth-qemu111-3dfx.patch || exit 1
# 16-bit jmp IP wrap
patch -p1 -i "$HERE/virarth-tcg-jmp16-wrap.patch" || exit 1
# SDL window inside the GUI tab
patch -p1 -i "$HERE/virarth-sdl-parent.patch" || exit 1
# UTF-8 code page
patch -p1 -i "$HERE/virarth-utf8-manifest.patch" || exit 1
# VRD disk format
patch -p1 -i "$HERE/virarth-vrd.patch" || exit 1
# host RPC ports 5F0h-5F3h (shared folder)
patch -p1 -i "$HERE/virarth-rpc.patch" || exit 1
# WHPX string I/O address translation
patch -p1 -i "$HERE/virarth-whpx-gva.patch" || exit 1
# icount catch-up
patch -p1 -i "$HERE/virarth-icount-catchup.patch" || exit 1
# ips-limit speed cap
patch -p1 -i "$HERE/virarth-ips-limit.patch" || exit 1
# vmmouse jitter
patch -p1 -i "$HERE/virarth-vmmouse-still.patch" || exit 1
# WHPX fast rep ins/outs
patch -p1 -i "$HERE/virarth-whpx-string-io.patch" || exit 1
# WHPX VGA burst emulation
patch -p1 -i "$HERE/virarth-whpx-vga-burst.patch" || exit 1
# WHPX vCPU kick
patch -p1 -i "$HERE/virarth-whpx-kick.patch" || exit 1
# win2k DMA IRQ delay, WHPX 80-bit x87
patch -p1 -i "$HERE/virarth-whpx-fp-win2k.patch" || exit 1
# minimal MPU-401
patch -p1 -i "$HERE/virarth-sb16-mpu401.patch" || exit 1
# SB16 DMA pacing
patch -p1 -i "$HERE/virarth-sb16-dma-pace.patch" || exit 1
# SB16 idle stop
patch -p1 -i "$HERE/virarth-sb16-idle.patch" || exit 1
# guest volume (SB16, AC97)
patch -p1 -i "$HERE/virarth-sb16-volume.patch" || exit 1
patch -p1 -i "$HERE/virarth-ac97-volume.patch" || exit 1
# game port
patch -p1 -i "$HERE/virarth-gameport.patch" || exit 1
# WHPX savevm
patch -p1 -i "$HERE/virarth-whpx-save.patch" || exit 1
# ips-limit short naps
patch -p1 -i "$HERE/virarth-ips-nap.patch" || exit 1
# Windows timer resolution
patch -p1 -i "$HERE/virarth-win-timers.patch" || exit 1
# VGA 8-bit DAC after migration
patch -p1 -i "$HERE/virarth-vga-dac8-migration.patch" || exit 1
# YUV overlay
patch -p1 -i "$HERE/virarth-vga-overlay.patch" || exit 1
# CUE/BIN + CD audio
patch -p1 -i "$HERE/virarth-cue-cdda.patch" || exit 1
# CD audio volume
patch -p1 -i "$HERE/virarth-cd-volume.patch" || exit 1
# AdLib volume
patch -p1 -i "$HERE/virarth-midi-volume.patch" || exit 1
# IEEE 1284 device ID
patch -p1 -i "$HERE/virarth-lpt-1284.patch" || exit 1
patch -p1 -i "$HERE/virarth-whpx-init.patch" || exit 1
# USB tablet -> PS/2 on reset
patch -p1 -i "$HERE/virarth-hid-reset.patch" || exit 1
# SDL mouse mode in main loop
patch -p1 -i "$HERE/virarth-sdl-mousemode.patch" || exit 1
# LSI SCRIPTS I/O reentrancy
patch -p1 -i "$HERE/virarth-lsi-io-reentrancy.patch" || exit 1
# LSI status bits
patch -p1 -i "$HERE/virarth-lsi-status-bits.patch" || exit 1
# WHPX no IRQ while exception pending
patch -p1 -i "$HERE/virarth-whpx-event-irq.patch" || exit 1
# WHPX: injected exception marked delivered
patch -p1 -i "$HERE/virarth-whpx-excp-nr.patch" || exit 1
# Cirrus cursor colours in saved states
patch -p1 -i "$HERE/virarth-cirrus-cursor-palette.patch" || exit 1
# NIC byte counters
patch -p1 -i "$HERE/virarth-net-stats.patch" || exit 1
# Stamps the qemu-3dfx commit; the guest wrappers refuse a host with another stamp.
bash ../qemu-3dfx/scripts/sign_commit -git=../qemu-3dfx || { echo "sign_commit failed"; exit 1; }
test "$(grep -h 'rev_\[\] = ' hw/3dfx/g2xfuncs.h hw/mesa/mglfuncs.h system/vl.c | grep -c "$(cd ../qemu-3dfx && git rev-parse --short HEAD)-")" = 3 ||
    { echo "qemu-3dfx signature missing"; exit 1; }
# Build-tree symlinks need Developer Mode on Windows; we use the installed copy.
sed -i -e "s/^for source, dest in json.loads(out).items():/for source, dest in ({} if os.name == 'nt' else json.loads(out)).items():/" \
    scripts/symlink-install-tree.py
grep -q "os.name == 'nt' else json" scripts/symlink-install-tree.py || { echo "symlink-install-tree.py changed"; exit 1; }
# mkvenv can't install bundled wheels on Windows (file://C:/ URL).
python3 -c 'import pycotap' 2>/dev/null ||
    python3 -m pip install --no-index --break-system-packages python/wheels/pycotap-*.whl
rm -rf "$ROOT/build11" && mkdir "$ROOT/build11" && cd "$ROOT/build11" || exit 1
# Only SDL (+OpenGL for qemu-3dfx), slirp and DirectSound.
"$SRC/configure" --target-list=i386-softmmu,x86_64-softmmu \
    --enable-whpx --disable-guest-agent --enable-sdl --enable-opengl --enable-slirp \
    --disable-gtk --disable-vnc --disable-curses --disable-dbus-display --disable-png \
    --disable-bzip2 --disable-lzo --disable-plugins \
    --disable-docs --disable-werror --prefix="$ROOT/install11" || exit 1
# -k: some qtest programs fail to link on MinGW.
make -k -j"$(nproc)"
for exe in qemu-system-i386.exe qemu-system-x86_64.exe qemu-img.exe; do
    test -f "$exe" || { echo "missing $exe"; exit 1; }
done
rm -rf "$ROOT/install11"
./pyvenv/bin/meson install --no-rebuild
