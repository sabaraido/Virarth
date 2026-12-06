#!/bin/bash
# Functional test of the vrd driver: the same writes go to a raw image and a vrd image, which must stay equal.
set -u
B=/c/dev/qemu3dfx-build/build11
IMG="$B/qemu-img.exe"
IO="$B/qemu-io.exe"
T=/c/dev/qemu3dfx-build/vrdtest/work
rm -rf "$T"; mkdir -p "$T"; cd "$T" || exit 1
fail=0
check() { if [ "$1" != 0 ]; then echo "FAIL: $2"; fail=1; else echo "ok: $2"; fi; }

both() {   # both <qemu-io commands...>: run on raw and vrd
    local args=()
    for c in "$@"; do args+=(-c "$c"); done
    "$IO" -f raw "${args[@]}" raw.img >/dev/null || return 1
    "$IO" -f vrd "${args[@]}" d.vrd >/dev/null || return 1
}
same() { "$IMG" compare -q -f raw -F vrd raw.img d.vrd; check $? "compare: $1"; }

"$IMG" create -q -f raw raw.img 1G
"$IMG" create -q -f vrd d.vrd 1G; check $? "create"
"$IMG" info d.vrd | head -5
ls -l d.vrd | awk '{print "file size after create:", $5}'

both "write -P 0xaa 0 64k" "write -P 0xbb 100k 4k" "write -P 0xcc 1073741312 512" "write -P 0xdd 130k 100k"
check $? "first writes"; same "first writes"
both "write -P 0x5a 120k 30k" "write -P 0x01 65536 1"; same "overwrites, odd sizes"
"$IO" -f vrd -c "read -P 0xaa 0 64k" -c "read -P 0 64k 36k" -c "read -P 0xcc 1073741312 512" d.vrd | grep -c "read" >/dev/null
"$IO" -f vrd -c "read -P 0xaa 0 64k" d.vrd | grep -q "Pattern verification failed"; [ $? = 1 ]; check $? "pattern read back"

# random workload
for i in $(seq 1 40); do
    off=$(( (RANDOM * 32768 + RANDOM) % (1073741824 - 300000) ))
    len=$(( (RANDOM % 200000) + 1 ))
    both "write -P $((i % 250 + 1)) $off $len" || { check 1 "random write $i"; break; }
done
same "40 random writes"

"$IMG" check d.vrd; check $? "check"

# snapshots
"$IMG" snapshot -c s1 d.vrd; check $? "snapshot -c s1"
cp raw.img raw-s1.img
both "write -P 0x11 0 64k" "write -P 0x22 500M 1M"; same "writes after s1 (copy on write)"
"$IMG" snapshot -c s2 d.vrd; check $? "snapshot -c s2"
cp raw.img raw-s2.img
both "write -P 0x33 32k 64k"; same "writes after s2"
"$IMG" snapshot -l d.vrd
"$IMG" snapshot -a s1 d.vrd; check $? "snapshot -a s1"
"$IMG" compare -q -f raw -F vrd raw-s1.img d.vrd; check $? "content equals s1"
cp raw-s1.img raw.img
both "write -P 0x44 700M 128k"; same "writes after going back to s1"
"$IMG" snapshot -a s2 d.vrd; check $? "snapshot -a s2"
"$IMG" compare -q -f raw -F vrd raw-s2.img d.vrd; check $? "content equals s2"
cp raw-s2.img raw.img
ls -l d.vrd | awk '{print "file size with 2 snapshots:", $5}'
"$IMG" snapshot -d s1 d.vrd; check $? "snapshot -d s1"
"$IMG" snapshot -d s2 d.vrd; check $? "snapshot -d s2"
same "after deleting both snapshots"
"$IMG" snapshot -l d.vrd
"$IMG" check d.vrd; check $? "check after deletes"
ls -l d.vrd | awk '{print "file size after deletes:", $5}'
both "write -P 0x55 0 1M"; same "writes after deletes (clusters owned again)"

# convert both ways
"$IMG" convert -O vrd raw.img conv.vrd; check $? "convert raw -> vrd"
"$IMG" compare -q -f raw -F vrd raw.img conv.vrd; check $? "converted equals"
ls -l raw.img conv.vrd | awk '{print $5, $9}'

[ $fail = 0 ] && echo "ALL PASSED" || echo "SOME FAILED"
