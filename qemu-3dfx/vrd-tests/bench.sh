#!/bin/bash
# Disk format cost, one 4 KiB write at a time (IDE), 64 MiB: fresh image (allocating), then the same area again.
IMG=/c/dev/qemu3dfx-build/build11/qemu-img.exe
T=/c/dev/qemu3dfx-build/vrdtest/bench
rm -rf "$T"; mkdir -p "$T"; cd "$T" || exit 1
N=16384
secs() { "$IMG" bench -w -q -f "$1" -t "$2" -c $N -s 4096 -d 1 "$3" 2>&1 | grep -oE '[0-9.]+ seconds' | cut -d' ' -f1; }
printf '%-38s %10s %10s\n' "" "fresh" "rewrite"
for row in "qcow2 writethrough (Virarth until now)|qcow2|writethrough" \
           "qcow2 writeback (loses data if killed)|qcow2|writeback" \
           "vrd writeback (new)|vrd|writeback" \
           "raw writeback (no metadata at all)|raw|writeback"; do
    IFS='|' read -r label fmt cache <<< "$row"
    rm -f img; "$IMG" create -q -f "$fmt" img 256M
    a=$(secs "$fmt" "$cache" img); b=$(secs "$fmt" "$cache" img)
    printf '%-38s %9ss %9ss\n' "$label" "$a" "$b"
done
