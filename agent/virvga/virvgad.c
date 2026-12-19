/* VIRVGAD.DLL: plain framebuffer display driver for VIRVGA.SYS (engine-managed bitmap, no hooks,
   software pointer). */
#include <stdarg.h>
#include <windef.h>
#include <wingdi.h>
#include <winddi.h>
#include <devioctl.h>
#include <ntddvdeo.h>

#define TAG 0x61677656      /* 'Vvga' */

/* NT 4.0's GDI: shorter GDIINFO/DEVINFO (copies stop at the size GDI passes); its USER needs RCDATA 1. */
static BOOL g_nt4;

typedef struct {
    HANDLE driver;          /* the miniport, for EngDeviceIoControl */
    HDEV hdev;
    HSURF surface;
    HPALETTE palette;
    VIDEO_MODE_INFORMATION mode;
    PVOID fb;               /* the mapped framebuffer, while the surface exists */
} PDEV;

static void Zero(void *p, ULONG n) { UCHAR *b = p; while (n--) *b++ = 0; }

static void Copy(void *d, const void *s, ULONG n)
{
    UCHAR *a = d; const UCHAR *b = s;
    while (n--) *a++ = *b++;
}

static void CopyW(WCHAR *d, const WCHAR *s, ULONG max)
{
    while (--max && *s) *d++ = *s++;
    *d = 0;
}

static DWORD Ioctl(HANDLE h, DWORD code, void *in, DWORD inLen, void *out, DWORD outLen)
{
    DWORD ret = 0;
    return EngDeviceIoControl(h, code, in, inLen, out, outLen, &ret) == 0 ? ret : (DWORD)-1;
}

/* The miniport's modes in a buffer from EngAllocMem (free with EngFreeMem); returns the count, 0 on failure. */
static ULONG GetModes(HANDLE driver, VIDEO_MODE_INFORMATION **modes)
{
    VIDEO_NUM_MODES nm;
    ULONG size;
    *modes = NULL;
    if (Ioctl(driver, IOCTL_VIDEO_QUERY_NUM_AVAIL_MODES, NULL, 0, &nm, sizeof nm) == (DWORD)-1 || nm.NumModes == 0
        || nm.ModeInformationLength != sizeof(VIDEO_MODE_INFORMATION))
        return 0;
    size = nm.NumModes * sizeof(VIDEO_MODE_INFORMATION);
    *modes = EngAllocMem(FL_ZERO_MEMORY, size, TAG);
    if (!*modes) return 0;
    if (Ioctl(driver, IOCTL_VIDEO_QUERY_AVAIL_MODES, NULL, 0, *modes, size) == (DWORD)-1) {
        EngFreeMem(*modes);
        *modes = NULL;
        return 0;
    }
    return nm.NumModes;
}

/* The mode the registry (pdm) asks for; with nothing asked, 1024x768 in 32-bit colour (or the first mode). */
static BOOL PickMode(HANDLE driver, DEVMODEW *pdm, VIDEO_MODE_INFORMATION *out)
{
    VIDEO_MODE_INFORMATION *modes;
    ULONG n = GetModes(driver, &modes), i, w = 1024, h = 768, bpp = 32, hz = 0;
    BOOL found = FALSE;
    if (n == 0) return FALSE;
    if (pdm && pdm->dmPelsWidth && pdm->dmPelsHeight && pdm->dmBitsPerPel) {
        w = pdm->dmPelsWidth; h = pdm->dmPelsHeight; bpp = pdm->dmBitsPerPel; hz = pdm->dmDisplayFrequency;
    }
    for (i = 0; i < n && !found; i++)
        if (modes[i].VisScreenWidth == w && modes[i].VisScreenHeight == h && modes[i].BitsPerPlane == bpp
            && (hz <= 1 || modes[i].Frequency == hz)) {
            *out = modes[i];
            found = TRUE;
        }
    if (!found) { *out = modes[0]; found = TRUE; }
    EngFreeMem(modes);
    return found;
}

/* 256 colours: Windows' 20 reserved colours at both ends, a 6x6x6 colour cube and grays in between. */
static void DefaultPalette(PALETTEENTRY *pal)
{
    static const UCHAR low[10][3] = {
        { 0, 0, 0 }, { 0x80, 0, 0 }, { 0, 0x80, 0 }, { 0x80, 0x80, 0 }, { 0, 0, 0x80 }, { 0x80, 0, 0x80 },
        { 0, 0x80, 0x80 }, { 0xC0, 0xC0, 0xC0 }, { 0xC0, 0xDC, 0xC0 }, { 0xA6, 0xCA, 0xF0 },
    };
    static const UCHAR high[10][3] = {
        { 0xFF, 0xFB, 0xF0 }, { 0xA0, 0xA0, 0xA4 }, { 0x80, 0x80, 0x80 }, { 0xFF, 0, 0 }, { 0, 0xFF, 0 },
        { 0xFF, 0xFF, 0 }, { 0, 0, 0xFF }, { 0xFF, 0, 0xFF }, { 0, 0xFF, 0xFF }, { 0xFF, 0xFF, 0xFF },
    };
    ULONG i, n = 10;
    for (i = 0; i < 10; i++) {
        pal[i].peRed = low[i][0]; pal[i].peGreen = low[i][1]; pal[i].peBlue = low[i][2]; pal[i].peFlags = 0;
        pal[246 + i].peRed = high[i][0]; pal[246 + i].peGreen = high[i][1]; pal[246 + i].peBlue = high[i][2];
        pal[246 + i].peFlags = 0;
    }
    for (i = 0; i < 216; i++, n++) {
        pal[n].peRed = (UCHAR)(i / 36 * 51); pal[n].peGreen = (UCHAR)(i / 6 % 6 * 51);
        pal[n].peBlue = (UCHAR)(i % 6 * 51); pal[n].peFlags = 0;
    }
    for (i = 0; n < 246; i++, n++) {
        UCHAR g = (UCHAR)(8 + i * 8);
        pal[n].peRed = pal[n].peGreen = pal[n].peBlue = g; pal[n].peFlags = 0;
    }
}

static BOOL LoadPalette(PDEV *p, PALETTEENTRY *pal, ULONG first, ULONG count)
{
    ULONG size = sizeof(VIDEO_CLUT) + count * sizeof(ULONG), i;
    VIDEO_CLUT *clut = EngAllocMem(FL_ZERO_MEMORY, size, TAG);
    BOOL ok;
    if (!clut) return FALSE;
    clut->NumEntries = (USHORT)count;
    clut->FirstEntry = (USHORT)first;
    for (i = 0; i < count; i++) {
        clut->LookupTable[i].RgbArray.Red = pal[i].peRed;
        clut->LookupTable[i].RgbArray.Green = pal[i].peGreen;
        clut->LookupTable[i].RgbArray.Blue = pal[i].peBlue;
    }
    ok = Ioctl(p->driver, IOCTL_VIDEO_SET_COLOR_REGISTERS, clut, size, NULL, 0) != (DWORD)-1;
    EngFreeMem(clut);
    return ok;
}

static const LOGFONTW SystemFont = { 16, 7, 0, 0, 700, 0, 0, 0, ANSI_CHARSET, OUT_DEFAULT_PRECIS,
    CLIP_DEFAULT_PRECIS, DEFAULT_QUALITY, VARIABLE_PITCH | FF_DONTCARE, L"System" };
static const LOGFONTW AnsiVarFont = { 12, 9, 0, 0, 400, 0, 0, 0, ANSI_CHARSET, OUT_DEFAULT_PRECIS,
    CLIP_STROKE_PRECIS, PROOF_QUALITY, VARIABLE_PITCH | FF_DONTCARE, L"MS Sans Serif" };
static const LOGFONTW AnsiFixFont = { 12, 9, 0, 0, 400, 0, 0, 0, ANSI_CHARSET, OUT_DEFAULT_PRECIS,
    CLIP_STROKE_PRECIS, PROOF_QUALITY, FIXED_PITCH | FF_DONTCARE, L"Courier" };

DHPDEV APIENTRY DrvEnablePDEV(DEVMODEW *pdm, LPWSTR logAddress, ULONG cPat, HSURF *phsurfPatterns,
                              ULONG cjCaps, ULONG *pdevcaps, ULONG cjDevInfo, DEVINFO *pdi, HDEV hdev,
                              LPWSTR deviceName, HANDLE driver)
{
    PDEV *p;
    GDIINFO gi;
    DEVINFO di;
    VIDEO_MODE_INFORMATION *m;
    ULONG bpp;

    p = EngAllocMem(FL_ZERO_MEMORY, sizeof *p, TAG);
    if (!p) return NULL;
    p->driver = driver;
    if (!PickMode(driver, pdm, &p->mode)) { EngFreeMem(p); return NULL; }
    m = &p->mode;
    bpp = m->BitsPerPlane;

    Zero(&gi, sizeof gi);
    gi.ulVersion = g_nt4 ? GDI_DRIVER_VERSION : 0x5000;
    gi.ulTechnology = DT_RASDISPLAY;
    gi.ulHorzSize = m->XMillimeter;
    gi.ulVertSize = m->YMillimeter;
    gi.ulHorzRes = m->VisScreenWidth;
    gi.ulVertRes = m->VisScreenHeight;
    gi.cBitsPixel = bpp;
    gi.cPlanes = 1;
    gi.ulNumColors = bpp == 8 ? 20 : (ULONG)-1;
    gi.flRaster = bpp == 8 ? RC_PALETTE : 0;
    gi.ulLogPixelsX = gi.ulLogPixelsY = pdm && pdm->dmLogPixels ? pdm->dmLogPixels : 96;
    gi.flTextCaps = TC_RA_ABLE;
    gi.ulDACRed = m->NumberRedBits;
    gi.ulDACGreen = m->NumberGreenBits;
    gi.ulDACBlue = m->NumberBlueBits;
    gi.ulAspectX = 0x24;
    gi.ulAspectY = 0x24;
    gi.ulAspectXY = 0x33;
    gi.xStyleStep = 1;
    gi.yStyleStep = 1;
    gi.denStyleStep = 3;
    gi.szlPhysSize.cx = m->VisScreenWidth;
    gi.szlPhysSize.cy = m->VisScreenHeight;
    gi.ulNumPalReg = bpp == 8 ? 256 : 0;
    gi.ciDevice.Red.x = 6700; gi.ciDevice.Red.y = 3300;
    gi.ciDevice.Green.x = 2100; gi.ciDevice.Green.y = 7100;
    gi.ciDevice.Blue.x = 1400; gi.ciDevice.Blue.y = 800;
    gi.ciDevice.Cyan.x = 1750; gi.ciDevice.Cyan.y = 3950;
    gi.ciDevice.Magenta.x = 4050; gi.ciDevice.Magenta.y = 2050;
    gi.ciDevice.Yellow.x = 4400; gi.ciDevice.Yellow.y = 5200;
    gi.ciDevice.AlignmentWhite.x = 3127; gi.ciDevice.AlignmentWhite.y = 3290;
    gi.ciDevice.RedGamma = gi.ciDevice.GreenGamma = gi.ciDevice.BlueGamma = 20000;
    gi.ulDevicePelsDPI = 0;
    gi.ulPrimaryOrder = PRIMARY_ORDER_CBA;
    gi.ulHTPatternSize = HT_PATSIZE_4x4_M;
    gi.ulHTOutputFormat = bpp == 8 ? HT_FORMAT_8BPP : bpp == 16 ? HT_FORMAT_16BPP : HT_FORMAT_32BPP;
    gi.flHTFlags = HT_FLAG_ADDITIVE_PRIMS;
    gi.ulVRefresh = m->Frequency;
    gi.ulBltAlignment = 1;
    gi.ulPhysicalPixelCharacteristics = PPC_DEFAULT;
    gi.ulPhysicalPixelGamma = PPG_DEFAULT;
    Copy(pdevcaps, &gi, cjCaps < sizeof gi ? cjCaps : sizeof gi);

    Zero(&di, sizeof di);
    di.flGraphicsCaps = GCAPS_OPAQUERECT | GCAPS_MONO_DITHER
        | (bpp == 8 ? GCAPS_PALMANAGED | GCAPS_COLOR_DITHER : 0);
    di.lfDefaultFont = SystemFont;
    di.lfAnsiVarFont = AnsiVarFont;
    di.lfAnsiFixFont = AnsiFixFont;
    di.cFonts = 0;
    di.iDitherFormat = bpp == 8 ? BMF_8BPP : bpp == 16 ? BMF_16BPP : BMF_32BPP;
    di.cxDither = di.cyDither = 8;
    if (bpp == 8) {
        PALETTEENTRY *pal = EngAllocMem(0, 256 * sizeof(PALETTEENTRY), TAG);
        if (pal) {
            DefaultPalette(pal);
            p->palette = EngCreatePalette(PAL_INDEXED, 256, (ULONG *)pal, 0, 0, 0);
            EngFreeMem(pal);
        }
    } else {
        p->palette = EngCreatePalette(PAL_BITFIELDS, 0, NULL, m->RedMask, m->GreenMask, m->BlueMask);
    }
    if (!p->palette) { EngFreeMem(p); return NULL; }
    di.hpalDefault = p->palette;
    Copy(pdi, &di, cjDevInfo < sizeof di ? cjDevInfo : sizeof di);
    return (DHPDEV)p;
}

VOID APIENTRY DrvCompletePDEV(DHPDEV dhpdev, HDEV hdev)
{
    ((PDEV *)dhpdev)->hdev = hdev;
}

VOID APIENTRY DrvDisablePDEV(DHPDEV dhpdev)
{
    PDEV *p = (PDEV *)dhpdev;
    if (p->palette) EngDeletePalette(p->palette);
    EngFreeMem(p);
}

static BOOL SetMode(PDEV *p)
{
    VIDEO_MODE vm;
    vm.RequestedMode = p->mode.ModeIndex;
    return Ioctl(p->driver, IOCTL_VIDEO_SET_CURRENT_MODE, &vm, sizeof vm, NULL, 0) != (DWORD)-1;
}

HSURF APIENTRY DrvEnableSurface(DHPDEV dhpdev)
{
    PDEV *p = (PDEV *)dhpdev;
    VIDEO_MEMORY vm;
    VIDEO_MEMORY_INFORMATION mi;
    SIZEL size;
    HBITMAP bm;
    ULONG fmt = p->mode.BitsPerPlane == 8 ? BMF_8BPP : p->mode.BitsPerPlane == 16 ? BMF_16BPP : BMF_32BPP;

    if (!SetMode(p)) return NULL;
    vm.RequestedVirtualAddress = NULL;
    if (Ioctl(p->driver, IOCTL_VIDEO_MAP_VIDEO_MEMORY, &vm, sizeof vm, &mi, sizeof mi) == (DWORD)-1) return NULL;
    p->fb = mi.FrameBufferBase;
    if (p->mode.BitsPerPlane == 8) {
        PALETTEENTRY pal[256];
        DefaultPalette(pal);
        LoadPalette(p, pal, 0, 256);
    }
    size.cx = p->mode.VisScreenWidth;
    size.cy = p->mode.VisScreenHeight;
    bm = EngCreateBitmap(size, p->mode.ScreenStride, fmt, BMF_TOPDOWN, p->fb);
    if (!bm) goto fail;
    if (!EngAssociateSurface((HSURF)bm, p->hdev, 0)) { EngDeleteSurface((HSURF)bm); goto fail; }
    p->surface = (HSURF)bm;
    return p->surface;
fail:
    vm.RequestedVirtualAddress = p->fb;
    Ioctl(p->driver, IOCTL_VIDEO_UNMAP_VIDEO_MEMORY, &vm, sizeof vm, NULL, 0);
    p->fb = NULL;
    return NULL;
}

VOID APIENTRY DrvDisableSurface(DHPDEV dhpdev)
{
    PDEV *p = (PDEV *)dhpdev;
    VIDEO_MEMORY vm;
    if (p->surface) { EngDeleteSurface(p->surface); p->surface = NULL; }
    if (p->fb) {
        vm.RequestedVirtualAddress = p->fb;
        Ioctl(p->driver, IOCTL_VIDEO_UNMAP_VIDEO_MEMORY, &vm, sizeof vm, NULL, 0);
        p->fb = NULL;
    }
}

/* Leaving for full-screen DOS (or coming back): VGA mode for Windows' VGA driver, then our mode again. */
BOOL APIENTRY DrvAssertMode(DHPDEV dhpdev, BOOL enable)
{
    PDEV *p = (PDEV *)dhpdev;
    if (enable) {
        if (!SetMode(p)) return FALSE;
        if (p->mode.BitsPerPlane == 8) {
            /* GDI sends the palette again with DrvSetPalette; until then the default one. */
            PALETTEENTRY pal[256];
            DefaultPalette(pal);
            LoadPalette(p, pal, 0, 256);
        }
        return TRUE;
    }
    return Ioctl(p->driver, IOCTL_VIDEO_RESET_DEVICE, NULL, 0, NULL, 0) != (DWORD)-1;
}

BOOL APIENTRY DrvSetPalette(DHPDEV dhpdev, PALOBJ *ppalo, FLONG fl, ULONG iStart, ULONG cColors)
{
    PDEV *p = (PDEV *)dhpdev;
    PALETTEENTRY pal[256];
    if (p->mode.BitsPerPlane != 8 || iStart >= 256 || cColors == 0) return FALSE;
    if (iStart + cColors > 256) cColors = 256 - iStart;
    if (PALOBJ_cGetColors(ppalo, iStart, cColors, (ULONG *)pal) != cColors) return FALSE;
    return LoadPalette(p, pal, iStart, cColors);
}

ULONG APIENTRY DrvGetModes(HANDLE driver, ULONG cjSize, DEVMODEW *pdm)
{
    VIDEO_MODE_INFORMATION *modes;
    ULONG n = GetModes(driver, &modes), i, fit;
    if (n == 0) return 0;
    if (!pdm) { EngFreeMem(modes); return n * sizeof(DEVMODEW); }
    fit = cjSize / sizeof(DEVMODEW);
    if (fit > n) fit = n;
    for (i = 0; i < fit; i++) {
        DEVMODEW *d = &pdm[i];
        Zero(d, sizeof *d);
        CopyW(d->dmDeviceName, L"virvga", CCHDEVICENAME);
        d->dmSpecVersion = DM_SPECVERSION;
        d->dmDriverVersion = DM_SPECVERSION;
        d->dmSize = sizeof *d;
        d->dmBitsPerPel = modes[i].BitsPerPlane;
        d->dmPelsWidth = modes[i].VisScreenWidth;
        d->dmPelsHeight = modes[i].VisScreenHeight;
        d->dmDisplayFrequency = modes[i].Frequency;
        d->dmFields = DM_BITSPERPEL | DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY | DM_DISPLAYFLAGS;
    }
    EngFreeMem(modes);
    return fit * sizeof(DEVMODEW);
}

VOID APIENTRY DrvDisableDriver(VOID)
{
}

static DRVFN Functions[] = {
    { INDEX_DrvEnablePDEV, (PFN)DrvEnablePDEV },
    { INDEX_DrvCompletePDEV, (PFN)DrvCompletePDEV },
    { INDEX_DrvDisablePDEV, (PFN)DrvDisablePDEV },
    { INDEX_DrvEnableSurface, (PFN)DrvEnableSurface },
    { INDEX_DrvDisableSurface, (PFN)DrvDisableSurface },
    { INDEX_DrvAssertMode, (PFN)DrvAssertMode },
    { INDEX_DrvSetPalette, (PFN)DrvSetPalette },
    { INDEX_DrvGetModes, (PFN)DrvGetModes },
    { INDEX_DrvDisableDriver, (PFN)DrvDisableDriver },
};

BOOL APIENTRY DrvEnableDriver(ULONG iEngineVersion, ULONG cj, DRVENABLEDATA *pded)
{
    if (cj < sizeof(DRVENABLEDATA)) return FALSE;
    g_nt4 = iEngineVersion < DDI_DRIVER_VERSION_NT5;
    pded->iDriverVersion = g_nt4 ? DDI_DRIVER_VERSION_NT4 : DDI_DRIVER_VERSION_NT5;
    pded->c = sizeof Functions / sizeof Functions[0];
    pded->pdrvfn = Functions;
    return TRUE;
}
