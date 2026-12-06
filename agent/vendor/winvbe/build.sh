#!/bin/sh
# Builds WINVBE.DRV (Windows 3.1) and WINVBE.386 from src/ and the source archive WVBSRC.ZIP that goes with
# them on the Tools floppy. Run it from MSYS2 (bash build.sh) with:
#   - Open Watcom 2 in $WATCOM (default ~/watcom)
#   - NASM (pacman -S nasm) and Python 3 (pacman -S mingw-w64-ucrt-x86_64-python) on the PATH
# No Microsoft files are used: the bitmaps, cursors and icons are WINVBE's own artwork (src/res).
set -e
here=$(cd "$(dirname "$0")" && pwd)
if [ -z "$WATCOM" ]; then
    WATCOM=$HOME/watcom
    # MSYS2's home is not the Windows user folder, where agent/build.ps1 looks too.
    [ -d "$WATCOM" ] || WATCOM=/c/Users/${USERNAME:-$USER}/watcom
fi
[ -d "$WATCOM" ] || { echo "Open Watcom not found: set WATCOM" >&2; exit 1; }
export WATCOM
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cp -r "$here/src" "$work/SRC"
cd "$work/SRC"
# The linker scripts name /opt/watcom (upstream builds on Linux); on Windows the 64-bit tools come first,
# the 32-bit binnt ones crash under current Windows.
sed -i "s#libpath /opt/watcom#libpath $(cygpath -m "$WATCOM")#" drv/display.lnk
sed -i 's#export PATH="$WATCOM/binl64#export PATH="$WATCOM/binnt64:$WATCOM/binl64#' owenv.sh
sh drv/build.sh
sh vxd/build.sh
cp drv/obj/winvbe.drv "$here/WINVBE.DRV"
cp vxd/obj/winvbe.386 "$here/WINVBE.386"
cd "$here"
rm -f WVBSRC.ZIP
python3 - <<'EOF'
import os, zipfile
with zipfile.ZipFile('WVBSRC.ZIP', 'w', zipfile.ZIP_DEFLATED) as z:
    for root, _, files in os.walk('src'):
        for f in sorted(files):
            p = os.path.join(root, f)
            z.write(p, os.path.relpath(p, 'src').replace(os.sep, '/'))
    z.write('build.sh', 'VIRARTH/build.sh')
    z.write('WINVBE.TXT', 'VIRARTH/WINVBE.TXT')
EOF
ls -l WINVBE.DRV WINVBE.386 WVBSRC.ZIP
