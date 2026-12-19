#!/bin/bash
# Builds the qemu-3dfx guest wrappers for Win9x guests. Run from MSYS2 MINGW32; Open Watcom adds the DOS32 OVL.
set -euo pipefail
BUILD=${BUILD:-/c/Users/${USERNAME:-$USER}/qemu3dfx-build}
ROOT=$BUILD/qemu-3dfx/wrappers
export WATCOM=${WATCOM:-/c/Users/${USERNAME:-$USER}/watcom}
# gendef is 64-bit only; the UCRT64 one works.
export PATH="$PATH:/ucrt64/bin:$WATCOM/binnt64:$WATCOM/binnt"
export INCLUDE="$WATCOM/h"
# MSYS2 i686 CRT uses SSE2: use msvcrt printf and our own basename instead.
COMPAT=$BUILD
gcc -march=pentium2 -O2 -c -o "$COMPAT/virarth_compat.o" "$COMPAT/virarth_compat.c"
rm -f "$COMPAT/libvirarthcompat.a" && ar rcs "$COMPAT/libvirarthcompat.a" "$COMPAT/virarth_compat.o"
for w in 3dfx mesa; do
    cd "$ROOT/$w"
    rm -rf build && mkdir build && cd build
    bash ../../../scripts/conf_wrapper
    # Guests are a Pentium II (no SSE).
    sed -i -e 's/-march=x86-64-v2 -mtune=generic -mfpmath=sse/-march=pentium2 -mtune=pentium2/' Makefile
    grep -q 'march=pentium2' Makefile
    sed -i -e 's/^\(CFLAGS=-march=pentium2 -mtune=pentium2\)/\1 -D__USE_MINGW_ANSI_STDIO=0/' \
        -e "s|^LDFLAGS=-static-libgcc|LDFLAGS=-static-libgcc -L$COMPAT -lvirarthcompat|" Makefile
    grep -q 'lvirarthcompat' Makefile
    make
done
for f in "$ROOT"/mesa/build/*.dll "$ROOT"/3dfx/build/*.dll; do
    if objdump -d "$f" | grep -q '%xmm'; then echo "SSE code left in $f"; exit 1; fi
done
