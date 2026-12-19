/* VIRVGA.SYS: video miniport for QEMU's std VGA (Bochs VBE DISPI, PCI 1234:1111) on NT 4.0, 2000 and XP.
   DISPI: index 1CEh, data 1CFh; ENABLE = 0 hands the card back to plain VGA (blue screen, full-screen DOS). */
#include <ntdef.h>
#include <dderror.h>
#include <devioctl.h>
#include <miniport.h>
#include <ntddvdeo.h>
#include <video.h>

#define DISPI_INDEX 0x1CE
#define DISPI_ID 0
#define DISPI_XRES 1
#define DISPI_YRES 2
#define DISPI_BPP 3
#define DISPI_ENABLE 4
#define DISPI_BANK 5
#define DISPI_VIRT_WIDTH 6
#define DISPI_VIRT_HEIGHT 7
#define DISPI_X_OFFSET 8
#define DISPI_Y_OFFSET 9
#define DISPI_VIDEO_MEMORY_64K 10
#define DISPI_ENABLED 0x01
#define DISPI_LFB_ENABLED 0x40
#define DISPI_NOCLEARMEM 0x80

#define MAX_MODES 64

typedef struct {
    PUSHORT dispi;                  /* 1CEh (index), 1CFh = dispi + 1 byte */
    PUCHAR vga;                     /* 3C0h, for the DAC (3C8h/3C9h) */
    PHYSICAL_ADDRESS fbPhys;
    ULONG fbLength;                 /* bytes of video memory the card has (and the BAR maps) */
    ULONG numModes;
    ULONG current;                  /* index into modes, or MAX_MODES when none is set */
    VIDEO_MODE_INFORMATION modes[MAX_MODES];
} DEVEXT;

static void DispiWrite(DEVEXT *d, USHORT reg, USHORT val)
{
    VideoPortWritePortUshort(d->dispi, reg);
    VideoPortWritePortUshort((PUSHORT)((PUCHAR)d->dispi + 1), val);
}

static USHORT DispiRead(DEVEXT *d, USHORT reg)
{
    VideoPortWritePortUshort(d->dispi, reg);
    return VideoPortReadPortUshort((PUSHORT)((PUCHAR)d->dispi + 1));
}

static const USHORT RES[][2] = {
    { 640, 480 }, { 800, 600 }, { 1024, 768 }, { 1152, 864 }, { 1280, 720 }, { 1280, 768 }, { 1280, 800 },
    { 1280, 960 }, { 1280, 1024 }, { 1360, 768 }, { 1400, 1050 }, { 1440, 900 }, { 1600, 900 },
    { 1600, 1200 }, { 1680, 1050 }, { 1920, 1080 }, { 1920, 1200 },
};
static const UCHAR BPP[] = { 8, 16, 32 };

static void BuildModes(DEVEXT *d)
{
    ULONG r, b, n = 0;
    for (b = 0; b < sizeof BPP; b++)
        for (r = 0; r < sizeof RES / sizeof RES[0]; r++) {
            VIDEO_MODE_INFORMATION *m = &d->modes[n];
            ULONG w = RES[r][0], h = RES[r][1], bpp = BPP[b], stride = w * bpp / 8;
            if (stride * h > d->fbLength || n >= MAX_MODES) continue;
            VideoPortZeroMemory(m, sizeof *m);
            m->Length = sizeof *m;
            m->ModeIndex = n;
            m->VisScreenWidth = w;
            m->VisScreenHeight = h;
            m->ScreenStride = stride;
            m->NumberOfPlanes = 1;
            m->BitsPerPlane = bpp;
            m->Frequency = 60;
            m->XMillimeter = 320;
            m->YMillimeter = 240;
            m->AttributeFlags = VIDEO_MODE_COLOR | VIDEO_MODE_GRAPHICS;
            if (bpp == 8) {
                m->NumberRedBits = m->NumberGreenBits = m->NumberBlueBits = 6;     /* the VGA DAC */
                m->AttributeFlags |= VIDEO_MODE_PALETTE_DRIVEN | VIDEO_MODE_MANAGED_PALETTE;
            } else if (bpp == 16) {
                m->NumberRedBits = 5; m->NumberGreenBits = 6; m->NumberBlueBits = 5;
                m->RedMask = 0xF800; m->GreenMask = 0x07E0; m->BlueMask = 0x001F;
            } else {
                m->NumberRedBits = m->NumberGreenBits = m->NumberBlueBits = 8;
                m->RedMask = 0xFF0000; m->GreenMask = 0x00FF00; m->BlueMask = 0x0000FF;
            }
            m->VideoMemoryBitmapWidth = w;
            m->VideoMemoryBitmapHeight = d->fbLength / stride;
            n++;
        }
    d->numModes = n;
}

static VP_STATUS NTAPI FindAdapter(PVOID ext, PVOID ctx, PWSTR args, PVIDEO_PORT_CONFIG_INFO cfg, PUCHAR again)
{
    DEVEXT *d = ext;
    VIDEO_ACCESS_RANGE pci[4], all[6];
    USHORT vendor = 0x1234, device = 0x1111;
    ULONG slot = 0, i, n = 0, best = 0;
    USHORT id;
    VP_STATUS st;

    (void)ctx; (void)args;
    *again = FALSE;
    VideoPortZeroMemory(pci, sizeof pci);
    st = VideoPortGetAccessRanges(ext, 0, NULL, 4, pci, &vendor, &device, &slot);
    if (st != NO_ERROR) return st;

    /* The framebuffer is the biggest memory BAR (BAR0, 16 MB by default); BAR2 is QEMU's 4 KB MMIO page. */
    for (i = 0; i < 4; i++) {
        if (pci[i].RangeLength == 0 || pci[i].RangeInIoSpace) continue;
        if (pci[i].RangeLength > best) { best = pci[i].RangeLength; d->fbPhys = pci[i].RangeStart; }
        all[n++] = pci[i];
    }
    if (best == 0) return ERROR_DEV_NOT_EXIST;

    /* The legacy ports, shared with Windows' VGA driver (full-screen DOS, the boot screen). */
    VideoPortZeroMemory(&all[n], sizeof all[0] * 2);
    all[n].RangeStart.LowPart = DISPI_INDEX; all[n].RangeLength = 2;
    all[n].RangeInIoSpace = 1; all[n].RangeVisible = 0; all[n].RangeShareable = 1;
    n++;
    all[n].RangeStart.LowPart = 0x3C0; all[n].RangeLength = 0x20;
    all[n].RangeInIoSpace = 1; all[n].RangeVisible = 0; all[n].RangeShareable = 1;
    n++;
    st = VideoPortVerifyAccessRanges(ext, n, all);
    if (st != NO_ERROR) return st;

    d->dispi = VideoPortGetDeviceBase(ext, all[n - 2].RangeStart, 2, VIDEO_MEMORY_SPACE_IO);
    d->vga = VideoPortGetDeviceBase(ext, all[n - 1].RangeStart, 0x20, VIDEO_MEMORY_SPACE_IO);
    if (!d->dispi || !d->vga) return ERROR_INVALID_PARAMETER;

    id = DispiRead(d, DISPI_ID);
    if (id < 0xB0C0 || id > 0xB0CF) return ERROR_DEV_NOT_EXIST;
    d->fbLength = (ULONG)DispiRead(d, DISPI_VIDEO_MEMORY_64K) * 65536;
    if (d->fbLength == 0 || d->fbLength > best) d->fbLength = best;
    d->current = MAX_MODES;
    BuildModes(d);

    /* No VGA emulation of our own: Windows' VGA driver keeps doing the boot screen and full-screen DOS. */
    cfg->VdmPhysicalVideoMemoryAddress.QuadPart = 0;
    cfg->VdmPhysicalVideoMemoryLength = 0;
    cfg->HardwareStateSize = 0;
    return NO_ERROR;
}

static BOOLEAN NTAPI Initialize(PVOID ext)
{
    (void)ext;
    return TRUE;
}

static void SetMode(DEVEXT *d, VIDEO_MODE_INFORMATION *m, BOOLEAN clear)
{
    DispiWrite(d, DISPI_ENABLE, 0);
    DispiWrite(d, DISPI_BPP, (USHORT)m->BitsPerPlane);
    DispiWrite(d, DISPI_XRES, (USHORT)m->VisScreenWidth);
    DispiWrite(d, DISPI_YRES, (USHORT)m->VisScreenHeight);
    DispiWrite(d, DISPI_BANK, 0);
    DispiWrite(d, DISPI_VIRT_WIDTH, (USHORT)m->VisScreenWidth);
    DispiWrite(d, DISPI_VIRT_HEIGHT, (USHORT)m->VideoMemoryBitmapHeight);
    DispiWrite(d, DISPI_X_OFFSET, 0);
    DispiWrite(d, DISPI_Y_OFFSET, 0);
    DispiWrite(d, DISPI_ENABLE, DISPI_ENABLED | DISPI_LFB_ENABLED | (clear ? 0 : DISPI_NOCLEARMEM));
}

static void ResetToVga(DEVEXT *d)
{
    DispiWrite(d, DISPI_ENABLE, 0);
    d->current = MAX_MODES;
}

static BOOLEAN NTAPI StartIO(PVOID ext, PVIDEO_REQUEST_PACKET rp)
{
    DEVEXT *d = ext;
    VP_STATUS st = NO_ERROR;
    ULONG info = 0, i;

    switch (rp->IoControlCode) {
    case IOCTL_VIDEO_QUERY_NUM_AVAIL_MODES: {
        VIDEO_NUM_MODES *nm = rp->OutputBuffer;
        if (rp->OutputBufferLength < sizeof *nm) { st = ERROR_INSUFFICIENT_BUFFER; break; }
        nm->NumModes = d->numModes;
        nm->ModeInformationLength = sizeof(VIDEO_MODE_INFORMATION);
        info = sizeof *nm;
        break;
    }
    case IOCTL_VIDEO_QUERY_AVAIL_MODES:
        info = d->numModes * sizeof(VIDEO_MODE_INFORMATION);
        if (rp->OutputBufferLength < info) { st = ERROR_INSUFFICIENT_BUFFER; info = 0; break; }
        VideoPortMoveMemory(rp->OutputBuffer, d->modes, info);
        break;
    case IOCTL_VIDEO_QUERY_CURRENT_MODE:
        if (d->current >= d->numModes) { st = ERROR_INVALID_FUNCTION; break; }
        if (rp->OutputBufferLength < sizeof(VIDEO_MODE_INFORMATION)) { st = ERROR_INSUFFICIENT_BUFFER; break; }
        VideoPortMoveMemory(rp->OutputBuffer, &d->modes[d->current], sizeof(VIDEO_MODE_INFORMATION));
        info = sizeof(VIDEO_MODE_INFORMATION);
        break;
    case IOCTL_VIDEO_SET_CURRENT_MODE: {
        ULONG req;
        if (rp->InputBufferLength < sizeof(VIDEO_MODE)) { st = ERROR_INSUFFICIENT_BUFFER; break; }
        req = ((VIDEO_MODE *)rp->InputBuffer)->RequestedMode;
        i = req & ~(VIDEO_MODE_NO_ZERO_MEMORY | VIDEO_MODE_MAP_MEM_LINEAR);
        if (i >= d->numModes) { st = ERROR_INVALID_PARAMETER; break; }
        SetMode(d, &d->modes[i], (req & VIDEO_MODE_NO_ZERO_MEMORY) == 0);
        d->current = i;
        break;
    }
    case IOCTL_VIDEO_RESET_DEVICE:
        ResetToVga(d);
        break;
    case IOCTL_VIDEO_MAP_VIDEO_MEMORY: {
        VIDEO_MEMORY_INFORMATION *mi = rp->OutputBuffer;
        ULONG len = d->fbLength, io = VIDEO_MEMORY_SPACE_MEMORY;
        if (rp->OutputBufferLength < sizeof *mi || rp->InputBufferLength < sizeof(VIDEO_MEMORY)) {
            st = ERROR_INSUFFICIENT_BUFFER; break;
        }
        mi->VideoRamBase = ((VIDEO_MEMORY *)rp->InputBuffer)->RequestedVirtualAddress;
        st = VideoPortMapMemory(ext, d->fbPhys, &len, &io, &mi->VideoRamBase);
        if (st != NO_ERROR) break;
        mi->VideoRamLength = len;
        mi->FrameBufferBase = mi->VideoRamBase;
        mi->FrameBufferLength = d->current < d->numModes
            ? d->modes[d->current].ScreenStride * d->modes[d->current].VisScreenHeight : len;
        info = sizeof *mi;
        break;
    }
    case IOCTL_VIDEO_UNMAP_VIDEO_MEMORY:
        if (rp->InputBufferLength < sizeof(VIDEO_MEMORY)) { st = ERROR_INSUFFICIENT_BUFFER; break; }
        st = VideoPortUnmapMemory(ext, ((VIDEO_MEMORY *)rp->InputBuffer)->RequestedVirtualAddress, 0);
        break;
    case IOCTL_VIDEO_SET_COLOR_REGISTERS: {
        VIDEO_CLUT *c = rp->InputBuffer;
        if (rp->InputBufferLength < FIELD_OFFSET(VIDEO_CLUT, LookupTable)
            || rp->InputBufferLength < FIELD_OFFSET(VIDEO_CLUT, LookupTable) + c->NumEntries * sizeof(ULONG)
            || c->FirstEntry + c->NumEntries > 256) { st = ERROR_INVALID_PARAMETER; break; }
        VideoPortWritePortUchar(d->vga + 8, (UCHAR)c->FirstEntry);      /* 3C8h: DAC write index */
        for (i = 0; i < c->NumEntries; i++) {                           /* 3C9h: R, G, B, 6 bits each */
            VideoPortWritePortUchar(d->vga + 9, c->LookupTable[i].RgbArray.Red >> 2);
            VideoPortWritePortUchar(d->vga + 9, c->LookupTable[i].RgbArray.Green >> 2);
            VideoPortWritePortUchar(d->vga + 9, c->LookupTable[i].RgbArray.Blue >> 2);
        }
        break;
    }
    default:
        st = ERROR_INVALID_FUNCTION;
        break;
    }
    rp->StatusBlock->Status = st;
    rp->StatusBlock->Information = info;
    return TRUE;
}

/* Blue screen / reboot: back to VGA, then the HAL sets text mode through the BIOS (FALSE = do that). */
static BOOLEAN NTAPI ResetHw(PVOID ext, ULONG cols, ULONG rows)
{
    (void)cols; (void)rows;
    ResetToVga(ext);
    return FALSE;
}

/* One child monitor: without a child descriptor the video port gives the card no power management (no sleep). */
#define MONITOR_UID 0x1117
static VP_STATUS NTAPI GetChildDescriptor(PVOID ext, PVIDEO_CHILD_ENUM_INFO info, PVIDEO_CHILD_TYPE type,
                                          PUCHAR desc, PULONG uid, PULONG unused)
{
    (void)ext; (void)desc; (void)unused;
    if (info->ChildIndex == 0) return VIDEO_ENUM_INVALID_DEVICE;  /* asks about ACPI-enumerated children: none */
    if (info->ChildIndex > 1) return VIDEO_ENUM_NO_MORE_DEVICES;
    *type = Monitor;
    *uid = MONITOR_UID;
    return VIDEO_ENUM_MORE_DEVICES;
}

static VP_STATUS NTAPI GetPowerState(PVOID ext, ULONG id, PVIDEO_POWER_MANAGEMENT p)
{
    (void)ext; (void)id; (void)p;
    return NO_ERROR;
}

static VP_STATUS NTAPI SetPowerState(PVOID ext, ULONG id, PVIDEO_POWER_MANAGEMENT p)
{
    DEVEXT *d = ext;
    (void)id;
    /* Back from standby: the card lost its mode (QEMU keeps it, but be safe). */
    if (p->PowerState == VideoPowerOn && d->current < d->numModes) SetMode(d, &d->modes[d->current], FALSE);
    return NO_ERROR;
}

/* Legacy ports FindAdapter claims: unlisted ones make 2000/XP treat it as a legacy driver and disable sleep. */
static VIDEO_ACCESS_RANGE legacyRanges[2] = {
    { { { DISPI_INDEX, 0 } }, 2, 1, 0, 1, 0 },
    { { { 0x3C0, 0 } }, 0x20, 1, 0, 1, 0 },
};

ULONG NTAPI DriverEntry(PVOID ctx1, PVOID ctx2)
{
    VIDEO_HW_INITIALIZATION_DATA init;
    ULONG st;
    VideoPortZeroMemory(&init, sizeof init);
    init.HwInitDataSize = SIZE_OF_W2K_VIDEO_HW_INITIALIZATION_DATA;
    init.AdapterInterfaceType = PCIBus;
    init.HwFindAdapter = FindAdapter;
    init.HwInitialize = Initialize;
    init.HwStartIO = StartIO;
    init.HwResetHw = ResetHw;
    init.HwGetPowerState = GetPowerState;
    init.HwGetVideoChildDescriptor = GetChildDescriptor;
    init.HwSetPowerState = SetPowerState;
    init.HwLegacyResourceList = legacyRanges;
    init.HwLegacyResourceCount = 2;
    init.HwDeviceExtensionSize = sizeof(DEVEXT);
    st = VideoPortInitialize(ctx1, ctx2, &init, NULL);
    /* NT 4.0's video port rejects a larger structure: its size without the 2000 power management fields. */
    if (st != NO_ERROR) {
        init.HwInitDataSize = SIZE_OF_NT4_VIDEO_HW_INITIALIZATION_DATA;
        st = VideoPortInitialize(ctx1, ctx2, &init, NULL);
    }
    return st;
}
