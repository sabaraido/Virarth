#!/usr/bin/env python3
"""inspect.py <image> <guest cluster> [base image]: header slots, the map entry, snapshot entries, the data."""
import os, struct, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from vrd_crash import HDR_FMT, crc32c, CS

def info(path, gc):
    d = open(path, 'rb').read()
    print(f'{path}: {len(d)} bytes = {len(d) / CS:.2f} clusters')
    best = None
    for slot in (0, 1):
        raw = d[slot * 4096: slot * 4096 + 128]
        h = struct.unpack(HDR_FMT, raw)
        ok = h[0] == b'VRD\0' and crc32c(raw[:124]) == h[-1]
        print(f'  slot {slot}: valid={ok} seq={h[2]} map_cluster={h[6]} durable={h[8]} dirty={h[9]} '
              f'boot={h[10]} snap_table={h[11]} snaps={h[12]}')
        if ok and (best is None or h[2] > best[2]):
            best = h
    h = best
    def entry(map_cluster, i):
        return struct.unpack_from('<QQIIQ', d, map_cluster * CS + i * 32)
    e = entry(h[6], gc)
    print(f'  current entry {gc}: cluster={e[0]} prev={e[1]} epoch={e[2]} crc={e[3]:#x}')
    if e[0] and (e[0] + 1) * CS <= len(d):
        data = d[e[0] * CS:(e[0] + 1) * CS]
        print(f'    data crc={crc32c(data):#x} bytes per sector: {[data[i] for i in range(0, CS, 512)][:128]}')
    if h[12]:
        t = h[11] * CS
        for k in range(h[12]):
            sn = struct.unpack_from('<IIQ', d, t + 16 + k * 256)
            se = entry(sn[2], gc)
            print(f'  snapshot {sn[0]} map at {sn[2]}: entry cluster={se[0]}')
            if se[0]:
                data = d[se[0] * CS:(se[0] + 1) * CS]
                print(f'    data: {[data[i] for i in range(0, CS, 512)][:128]}')

info(sys.argv[1], int(sys.argv[2]))
if len(sys.argv) > 3:
    info(sys.argv[3], int(sys.argv[2]))
