#!/bin/bash
# Builds Virarth's SeaBIOS (bios.bin) from QEMU's tree plus the PnP BIOS and APM patches.
# Needs MSYS2: pacman -S gcc make mingw-w64-ucrt-x86_64-x86_64-elf-gcc mingw-w64-ucrt-x86_64-python
set -euo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=${ROOT:-/c/dev/qemu3dfx-build}
VER=11.1.3
export PATH=/usr/bin:/ucrt64/bin:$PATH
W=$ROOT/seabios-virarth
rm -rf "$W"
cp -r "$ROOT/qemu-$VER/roms/seabios" "$W"
(cd "$W" && patch -p1 < "$HERE/virarth-seabios-pnpbios.patch")
(cd "$W" && patch -p1 < "$HERE/virarth-seabios-apm.patch")
mkdir -p "$W/out"
cp "$ROOT/qemu-$VER/roms/config.seabios-256k" "$W/out/.config"
M=(make -C "$W" CROSS_PREFIX=x86_64-elf- EXTRAVERSION=-virarth KCONFIG_CONFIG="$W/out/.config" PYTHON=/ucrt64/bin/python3)
"${M[@]}" oldnoconfig >/dev/null
"${M[@]}" -j"$(nproc)"
ls -l "$W/out/bios.bin"
