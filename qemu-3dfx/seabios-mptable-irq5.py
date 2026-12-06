# seabios-mptable-irq5.py BIOS: patches QEMU 11.1.3's prebuilt SeaBIOS (pc-bios/bios-256k.bin) so that its MP table
# lists ISA IRQ 5.
#
# SeaBIOS leaves the ISA IRQs it keeps for PCI (BUILD_PCI_IRQS = 5, 9, 10, 11; src/config.h) out of the MP table
# (src/fw/mptable.c). Windows NT 4.0 with its MPS HAL ("UP MPS 1.4 - APIC platform") connects only interrupts the MP
# table lists, so the Sound Blaster 16 driver couldn't get any of its IRQs (5, 9, 10: "the interrupt is used elsewhere
# in the system"; 7 is the printer port). On QEMU's pc machine SeaBIOS gives PCI devices IRQ 10 and 11 only, and
# IRQ 9 is the ACPI SCI, so IRQ 5 is free for ISA: the skip mask 0xe20 becomes 0xe00. Only guests that read the MP
# table see a difference (ACPI guests use the MADT). A source patch would need a 32-bit ELF toolchain, which the
# Windows build doesn't have; this checks the exact bytes first and refuses any other BIOS.
import sys

OFF = 0x224d0
OLD = bytes.fromhex('b8200e0000')   # mov $0xe20,%eax  (then bt %ecx,%eax; jb skip) in mptable_setup
NEW = bytes.fromhex('b8000e0000')   # mov $0xe00,%eax

path = sys.argv[1]
data = bytearray(open(path, 'rb').read())
cur = bytes(data[OFF:OFF + 5])
if cur == NEW:
    print(f'{path}: already patched')
    sys.exit(0)
if len(data) != 262144 or cur != OLD:
    sys.exit(f'{path}: not the expected SeaBIOS build (bytes at {OFF:#x}: {cur.hex()})')
data[OFF:OFF + 5] = NEW
open(path, 'wb').write(data)
print(f'{path}: MP table now lists ISA IRQ 5')
