#!/bin/bash
# Builds the host-side Glide (OpenGLide from kjliew/qemu-xtra, LGPL-2.1) as 64-bit DLLs. Run from MSYS2 UCRT64 before package.sh.
set -euo pipefail
ROOT=${ROOT:-/c/Users/${USERNAME:-$USER}/qemu3dfx-build}
for t in autoconf automake libtool; do
    command -v $t >/dev/null || pacman -S --needed --noconfirm autotools mingw-w64-ucrt-x86_64-libtool
done
cd "$ROOT/qemu-xtra/openglide"
bash ./bootstrap
rm -rf "$ROOT/build-openglide" && mkdir "$ROOT/build-openglide" && cd "$ROOT/build-openglide"
../qemu-xtra/openglide/configure --disable-sdl
make -j"$(nproc)"
ls -la .libs/libglide*.dll
