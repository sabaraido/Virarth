#!/bin/bash
# Builds the qemu-3dfx guest wrappers (Glide DLLs/OVL, FXMEMMAP.VXD, MESA OPENGL32.DLL) for Win9x guests.
# Run from the MSYS2 MINGW32 environment (i686 gcc). Open Watcom on PATH adds the DOS32 OVL wrapper.
set -euo pipefail
ROOT=/c/Users/kenko/qemu3dfx-build/qemu-3dfx/wrappers
export WATCOM=/c/Users/kenko/watcom
# gendef only exists as a 64-bit package now; it just reads DLLs, so the UCRT64 one does.
export PATH="$PATH:/ucrt64/bin:$WATCOM/binnt64:$WATCOM/binnt"
export INCLUDE="$WATCOM/h"
# MSYS2's i686 CRT is built for SSE2 CPUs. Keep its SSE2 code out of the wrappers: use msvcrt's
# printf instead of mingw's (__USE_MINGW_ANSI_STDIO=0) and our own basename (no LTO, so it is
# just a library the linker reaches before libmingwex).
COMPAT=/c/Users/kenko/qemu3dfx-build
gcc -march=pentium2 -O2 -c -o "$COMPAT/virarth_compat.o" "$COMPAT/virarth_compat.c"
rm -f "$COMPAT/libvirarthcompat.a" && ar rcs "$COMPAT/libvirarthcompat.a" "$COMPAT/virarth_compat.o"
for w in 3dfx mesa; do
    cd "$ROOT/$w"
    rm -rf build && mkdir build && cd build
    bash ../../../scripts/conf_wrapper
    # Upstream targets guests on a modern host CPU (x86-64-v2, SSE maths); Virarth guests are a
    # TCG-emulated Pentium II, where those instructions would fault.
    sed -i -e 's/-march=x86-64-v2 -mtune=generic -mfpmath=sse/-march=pentium2 -mtune=pentium2/' Makefile
    grep -q 'march=pentium2' Makefile
    sed -i -e 's/^\(CFLAGS=-march=pentium2 -mtune=pentium2\)/\1 -D__USE_MINGW_ANSI_STDIO=0/' \
        -e "s|^LDFLAGS=-static-libgcc|LDFLAGS=-static-libgcc -L$COMPAT -lvirarthcompat|" Makefile
    grep -q 'lvirarthcompat' Makefile
    make
done
# Fail if any SSE code is left (Pentium II: MMX only).
for f in "$ROOT"/mesa/build/*.dll "$ROOT"/3dfx/build/*.dll; do
    if objdump -d "$f" | grep -q '%xmm'; then echo "SSE code left in $f"; exit 1; fi
done
