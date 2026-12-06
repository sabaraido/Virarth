#!/bin/bash
# All crash tests: power loss without/with a snapshot, the negative control (must fail), and QEMU kills.
P="python3 $(dirname "$0")/vrd_crash.py"
echo "== power loss, no snapshot"; $P plain 1 150 2>&1 | tail -4
echo "== power loss, under a snapshot"; $P snapshot 2 150 2>&1 | tail -4
echo "== negative control: no reboot mark, so no CRC check (should FAIL)"
VRD_NEGATIVE=1 $P snapshot 2 150 2>&1 | tail -3
echo "== QEMU killed"; $P kill 3 25 2>&1 | tail -6
