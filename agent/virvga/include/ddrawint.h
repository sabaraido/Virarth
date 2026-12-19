/* Stand-in for the DDK's ddrawint.h, which zig's mingw-w64 headers lack: winddi.h only names these DirectDraw
   types in the prototypes of DirectDraw entry points, and VIRVGAD.DLL has no DirectDraw support. */
#ifndef VIRVGA_DDRAWINT_H
#define VIRVGA_DDRAWINT_H
typedef struct _DD_CALLBACKS DD_CALLBACKS;
typedef struct _DD_DIRECTDRAW_GLOBAL DD_DIRECTDRAW_GLOBAL;
typedef struct _DD_HALINFO DD_HALINFO;
typedef struct _DD_PALETTECALLBACKS DD_PALETTECALLBACKS;
typedef struct _DD_SURFACECALLBACKS DD_SURFACECALLBACKS;
typedef struct _DD_SURFACE_LOCAL DD_SURFACE_LOCAL, *PDD_SURFACE_LOCAL;
typedef struct _VIDEOMEMORY VIDEOMEMORY;
#endif