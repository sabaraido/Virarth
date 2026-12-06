Tests of the VRD disk format (virarth-vrd.patch, docs/vrd-format.md).

Run from MSYS2 UCRT64 against the QEMU build tree that build-qemu11.sh makes (build11 under
/c/dev/qemu3dfx-build: change B= / the paths at the top of each script if yours is elsewhere).

  test-basic.sh   the same writes to a raw and a vrd image, which must stay equal: partial and crossing
                  clusters, the last sector, random writes, snapshots (create, revert, delete), convert
  crash-all.sh    vrd_crash.py: power loss without and with a snapshot (crash images rebuilt from a
                  blklogwrites log), the negative control (must FAIL), and QEMU killed mid-write
  bench.sh        16384 writes of 4 KiB, one at a time: qcow2 writethrough/writeback, vrd, raw
  inspect.py      <image> <guest cluster>: header slots, map entry, snapshot entries and data

Results when VRD was added (2026-11-27):
  test-basic: all passed. Power loss: 150 + 150 crash images, 0 failed. Negative control: 10 of 150
  failed (as it should). QEMU killed: 30 runs, killed after write 12..250, 0 failed.
  bench (fresh / rewrite): qcow2 writethrough 24.2 s / 19.3 s, qcow2 writeback 0.49 / 0.43,
  vrd 0.68 / 0.42, raw 0.44 / 0.44.
