# Makes Adobe-Japan1-Unicode.bin: for each CID of Adobe-Japan1 (0 to the last one), its Unicode value as a 32 bit
# little endian integer (0 for none), deflated (raw zlib stream). From Adobe's Adobe-Japan1-UCS2 CMap (BSD-3-Clause,
# https://github.com/adobe-type-tools/cmap-resources; also in poppler-data), the license in Adobe-Japan1-Unicode.LICENSE.txt.
#   python make-aj1-unicode.py path/to/Adobe-Japan1-UCS2
import re, struct, sys, zlib
src = open(sys.argv[1], encoding='latin-1').read()
m = {}
def first(hexs):
    u = [int(hexs[i:i + 4], 16) for i in range(0, len(hexs), 4)]
    if len(u) >= 2 and 0xD800 <= u[0] < 0xDC00: return 0x10000 + (u[0] - 0xD800 << 10) + (u[1] - 0xDC00)
    return u[0]
for block in re.findall(r'beginbfchar(.*?)endbfchar', src, re.S):
    for c, d in re.findall(r'<([0-9a-fA-F]+)>\s*<([0-9a-fA-F]+)>', block): m[int(c, 16)] = first(d)
for block in re.findall(r'beginbfrange(.*?)endbfrange', src, re.S):
    for lo, hi, d in re.findall(r'<([0-9a-fA-F]+)>\s*<([0-9a-fA-F]+)>\s*<([0-9a-fA-F]+)>', block):
        base = first(d)
        for c in range(int(lo, 16), int(hi, 16) + 1): m[c] = base + c - int(lo, 16)
m.pop(0, None)
n = max(m) + 1
data = b''.join(struct.pack('<I', m.get(c, 0)) for c in range(n))
open('Adobe-Japan1-Unicode.bin', 'wb').write(zlib.compress(data, 9))
print(n, 'CIDs,', len(m), 'mapped')
