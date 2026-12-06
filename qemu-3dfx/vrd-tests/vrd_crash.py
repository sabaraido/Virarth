#!/usr/bin/env python3
"""Crash tests for the vrd driver.

kill:      qemu-io writes, killed at a random moment (TerminateProcess). Everything that completed must be there.
powerloss: qemu-io writes through blklogwrites, which logs every write and flush. Crash images are rebuilt as
           "all writes before the last flush, plus a random subset of the later ones (per 4 KiB page, in order
           within a page)" and opened as after a host crash. Writes of rounds whose flush finished before the
           crash must all be there; nothing may be older than that, garbage, or from a write that never covered
           the sector.

Every guest write fills whole sectors with a pattern byte that grows with time, so a sector's byte says which
write it came from.
"""
import os, random, shutil, struct, subprocess, sys

B = 'C:/dev/qemu3dfx-build/build11'
IMG, IO = B + '/qemu-img.exe', B + '/qemu-io.exe'
CS = 65536
SIZE = 64 << 20
SECT = 512
MARK_OFF = SIZE - CS                    # the marker cluster; not checked as data
HDR_FMT = '<4sIQQIIQQIIqQII44sI'        # VrdHeader
assert struct.calcsize(HDR_FMT) == 128

# ---- crc32c (Castagnoli), as qemu/crc32c.c: crc32c(0xffffffff, ...), final xor included ----
_T = []
for i in range(256):
    c = i
    for _ in range(8):
        c = (c >> 1) ^ 0x82F63B78 if c & 1 else c >> 1
    _T.append(c)

def crc32c(data, crc=0xffffffff):
    for b in data:
        crc = _T[(crc ^ b) & 0xff] ^ (crc >> 8)
    return crc ^ 0xffffffff

def run(args, **kw):
    return subprocess.run(args, capture_output=True, text=True, **kw)

def must(args):
    r = run(args)
    if r.returncode != 0:
        sys.exit(f'command failed: {args}\n{r.stdout}{r.stderr}')
    return r

def patch_header(path, **fields):
    """Changes fields of the newest valid header slot and rewrites its crc."""
    with open(path, 'r+b') as f:
        buf = f.read(8192)
        best = None
        for slot in (0, 1):
            raw = buf[slot * 4096: slot * 4096 + 128]
            h = list(struct.unpack(HDR_FMT, raw))
            if h[0] != b'VRD\0' or crc32c(raw[:124]) != h[-1]:
                continue
            if best is None or h[2] > best[1][2]:
                best = (slot, h)
        if best is None:
            return False
        slot, h = best
        names = ['magic', 'version', 'seq', 'disk_size', 'cluster_size', 'entry_size', 'map_cluster',
                 'map_entries', 'durable_epoch', 'dirty', 'host_boot_time', 'snap_table_cluster',
                 'snap_count', 'reserved0', 'reserved', 'crc']
        for k, v in fields.items():
            h[names.index(k)] = v
        raw = struct.pack(HDR_FMT, *h[:-1], 0)[:124]
        h[-1] = crc32c(raw)
        f.seek(slot * 4096)
        f.write(struct.pack(HDR_FMT, *h))
    return True

def dump(path, fmt='vrd'):
    """Guest contents of an image, read through its driver."""
    out = path + '.raw'
    if os.path.exists(out):
        os.remove(out)
    r = run([IMG, 'convert', '-f', fmt, '-O', 'raw', path, out])
    if r.returncode != 0:
        return None, r.stdout + r.stderr
    with open(out, 'rb') as f:
        data = f.read()
    os.remove(out)
    return data, ''

def img_check(path):
    r = run([IMG, 'check', '-f', 'vrd', path])
    return r.returncode, r.stdout + r.stderr

# ---- workload ----

def gen_rounds(rng, first_pattern, last_pattern, sleeps):
    """[(round, [(pattern, off, len), ...]), ...] with sector-aligned writes outside the marker cluster."""
    rounds, p, r = [], first_pattern, 1
    while p <= last_pattern:
        ws = []
        for _ in range(rng.randint(4, 20)):
            if p > last_pattern:
                break
            n = rng.choice([1, 8, rng.randint(1, 128), rng.randint(1, 600)])
            off = rng.randrange(0, (MARK_OFF - n * SECT) // SECT) * SECT
            ws.append((p, off, n * SECT))
            p += 1
        rounds.append((r, ws))
        r += 1
    return rounds

def commands(rounds, workdir, sleeps, rng):
    cmds = []
    for r, ws in rounds:
        for p, off, n in ws:
            cmds.append(f'write -P {p} {off} {n}')
            if sleeps and rng.random() < 0.04:
                cmds.append('sleep 1100')       # let the 1 s checkpoint timer fire mid-round
        cmds.append('flush')
        mark = os.path.join(workdir, f'mark{r}.bin')
        with open(mark, 'wb') as f:
            f.write((b'VRDMARK%04d' % r).ljust(SECT, b'.'))
        cmds.append(f'write -s {mark} {MARK_OFF} {SECT}')
    return cmds

def history(prefill, rounds):
    """sector -> [(pattern, round)] in write order. Prefill writes are round 0."""
    h = {}
    for r, ws in [(0, prefill)] + rounds:
        for p, off, n in ws:
            for s in range(off // SECT, (off + n) // SECT):
                h.setdefault(s, []).append((p, r))
    return h

def verify(data, hist, durable_round, extra_ok=None):
    """Every sector: uniform; equal to its last durable write, or a later write that covered it."""
    if len(data) != SIZE:
        return f'size {len(data)}'
    zero = bytes(SECT)
    for s in range(SIZE // SECT):
        if s * SECT >= MARK_OFF:
            break
        sec = data[s * SECT:(s + 1) * SECT]
        hs = hist.get(s)
        if not hs:
            if sec != zero:
                return f'sector {s} never written but holds {sec[0]:#x}'
            continue
        g = sec[0]
        if sec != bytes([g]) * SECT:
            return f'sector {s} mixes patterns (torn inside a sector)'
        d = 0
        for p, r in hs:
            if r <= durable_round:
                d = p
        if g == d:
            continue
        later = {p for p, r in hs if r > durable_round}
        if extra_ok is not None:
            later = extra_ok(s, hs)
        if g > d and g in later:
            continue
        return f'sector {s}: holds {g}, durable {d}, later writes {sorted(later)}'
    return None

# ---- the kill test ----

def kill_test(trials, seed):
    rng = random.Random(seed)
    work = 'C:/dev/qemu3dfx-build/vrdtest/kill'
    shutil.rmtree(work, ignore_errors=True)
    os.makedirs(work)
    fails = 0
    for t in range(trials):
        img = f'{work}/k.vrd'
        if os.path.exists(img):
            os.remove(img)
        must([IMG, 'create', '-q', '-f', 'vrd', img, str(SIZE)])
        rounds = [(1, [])]
        ws = []
        for p in range(1, 251):
            n = rng.choice([8, rng.randint(1, 600), rng.randint(2000, 16000)])
            ws.append((p, rng.randrange(0, (MARK_OFF - n * SECT) // SECT) * SECT, n * SECT))
        args = [IO, '-t', 'writeback', '-f', 'vrd']
        for p, off, n in ws:
            args += ['-c', f'write -P {p} {off} {n}']
        proc = subprocess.Popen(args + [img], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            proc.wait(timeout=rng.uniform(0.1, 1.2))
            killed = False
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
            killed = True
        data, err = dump(img)
        if data is None:
            print(f'kill {t}: FAIL open: {err}')
            fails += 1
            continue
        present = {data[i] for i in range(0, MARK_OFF, SECT)} - {0}
        q = max(present) if present else 0
        # writes before q completed (qemu-io is sequential); q may be partial; nothing after q started
        hist = history([], [(1, [w for w in ws if w[0] <= q])])
        def ok_later(s, hs, q=q):
            return {q} if any(p == q for p, _ in hs) else set()
        hist_done = {s: [(p, 1 if p < q else 2) for p, _ in hs] for s, hs in hist.items()}
        msg = verify(data, hist_done, 1, ok_later)
        code, out = img_check(img)
        if code != 0:
            msg = (msg or '') + f' / qemu-img check: {out}'
        status = 'FAIL ' + msg if msg else 'ok'
        print(f'kill {t}: {"killed" if killed else "finished"} after write {q}: {status}')
        fails += bool(msg)
    return fails

# ---- the power-loss test ----

def parse_log(path):
    data = open(path, 'rb').read()
    magic, ver, n, ss = struct.unpack_from('<QQQI', data, 0)
    assert magic == 0x6a736677736872, 'not a blklogwrites log'
    pos, out = ss, []
    for _ in range(n):
        sector, nr, flags, dlen = struct.unpack_from('<QQQQ', data, pos)
        pos += ss
        if flags & 1:
            out.append(('F', 0, b''))
        else:
            assert flags == 0, f'unexpected log flags {flags}'
            out.append(('W', sector * ss, data[pos:pos + nr * ss]))
            pos += nr * ss
    return out

def build_crash(base, log, w, rng):
    """base + every write before the last flush before w + a random in-order prefix of later writes per page."""
    img = bytearray(base)
    def put(off, d):
        if off + len(d) > len(img):
            img.extend(bytes(off + len(d) - len(img)))
        img[off:off + len(d)] = d
    p = max((i for i in range(w) if log[i][0] == 'F'), default=-1)
    for kind, off, d in log[:p + 1]:
        if kind == 'W':
            put(off, d)
    pages = {}
    for kind, off, d in log[p + 1:w]:
        if kind != 'W':
            continue
        o = off
        while o < off + len(d):
            e = min((o // 4096 + 1) * 4096, off + len(d))
            pages.setdefault(o // 4096, []).append((o, d[o - off:e - off]))
            o = e
    for chunks in pages.values():
        for o, d in chunks[:rng.randint(0, len(chunks))]:
            put(o, d)
    return bytes(img)

def powerloss_test(variant, crashes, seed):
    rng = random.Random(seed)
    work = f'C:/dev/qemu3dfx-build/vrdtest/pl-{variant}'
    shutil.rmtree(work, ignore_errors=True)
    os.makedirs(work)
    img, log = f'{work}/d.vrd', f'{work}/log.bin'
    must([IMG, 'create', '-q', '-f', 'vrd', img, str(SIZE)])

    prefill, first = [], 1
    if variant == 'snapshot':
        # data under a snapshot, so the workload copies on write and recovery must fall back to it
        for p in range(1, 31):
            n = rng.randint(1, 300)
            prefill.append((p, rng.randrange(0, (MARK_OFF - n * SECT) // SECT) * SECT, n * SECT))
        args = [IO, '-f', 'vrd']
        for p, off, n in prefill[:20]:
            args += ['-c', f'write -P {p} {off} {n}']
        must(args + [img])
        must([IMG, 'snapshot', '-c', 'base', img])
        args = [IO, '-f', 'vrd']
        for p, off, n in prefill[20:]:
            args += ['-c', f'write -P {p} {off} {n}']
        must(args + [img])
        first = 31
    base = open(img, 'rb').read()

    rounds = gen_rounds(rng, first, 250, True)
    cmds = commands(rounds, work, True, rng)
    open(log, 'wb').close()
    opts = (f'driver=vrd,file.driver=blklogwrites,file.file.driver=file,file.file.filename={img},'
            f'file.log.driver=file,file.log.filename={log},file.log-sector-size=512')
    args = [IO, '-t', 'writeback', '--image-opts']
    for c in cmds:
        args += ['-c', c]
    must(args + [opts])
    hist = history(prefill, rounds)

    # the finished image holds every write
    data, err = dump(img)
    msg = verify(data, hist, len(rounds)) if data else err
    print(f'{variant}: complete run: {"FAIL " + msg if msg else "ok"}')
    fails = int(bool(msg))

    entries = parse_log(log)
    marks = {}
    for i, (kind, off, d) in enumerate(entries):
        if kind == 'W':
            for r, _ in rounds:
                if r not in marks and (b'VRDMARK%04d' % r) in d:
                    marks[r] = i
    flushes = sum(1 for e in entries if e[0] == 'F')
    print(f'{variant}: log has {len(entries)} entries, {flushes} flushes, {len(marks)}/{len(rounds)} markers')

    crash_img = f'{work}/crash.vrd'
    reverted_runs = 0
    for c in range(crashes):
        w = rng.randint(1, len(entries))
        durable_round = max((r for r, i in marks.items() if i < w), default=0)
        with open(crash_img, 'wb') as f:
            f.write(build_crash(base, entries, w, rng))
        if not NEGATIVE and not patch_header(crash_img, host_boot_time=1):   # as if the host had rebooted
            sys.exit('could not find a valid header to mark as rebooted')
        data, err = dump(crash_img)
        if data is None:
            msg = 'open: ' + err
        else:
            msg = verify(data, hist, durable_round)
            if 'not on the disk' in err:
                reverted_runs += 1
        code, out = img_check(crash_img)
        if code != 0:
            msg = (msg or '') + f' / qemu-img check: {out.strip()}'
        if os.environ.get('VRD_KEEP') == str(c):
            shutil.copy(crash_img, f'{work}/keep.vrd')
            with open(f'{work}/keep.txt', 'w') as f:
                f.write(f'w={w} durable_round={durable_round} msg={msg}\n')
        if msg:
            if fails < 5:
                print(f'{variant}: crash {c} at log entry {w}/{len(entries)} '
                      f'(durable round {durable_round}): FAIL {msg}')
            fails += 1
    print(f'{variant}: {crashes} crash images, {fails} failed')
    return fails

NEGATIVE = os.environ.get('VRD_NEGATIVE') == '1'   # skip the reboot mark: recovery trusts everything

if __name__ == '__main__':
    mode = sys.argv[1]
    seed = int(sys.argv[2]) if len(sys.argv) > 2 else 1
    if mode == 'kill':
        f = kill_test(int(sys.argv[3]) if len(sys.argv) > 3 else 20, seed)
    else:
        f = powerloss_test(mode, int(sys.argv[3]) if len(sys.argv) > 3 else 100, seed)
    print('ALL PASSED' if f == 0 else f'{f} FAILED')
