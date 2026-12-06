/*
 * Virarth guest agent for Windows 95/98/Me and NT 4.0/2000.
 *
 * Talks to the host over COM1 with a line protocol (one command per '\n'-terminated line):
 *
 *   guest -> host   HELLO virarth-agent <ver> <major.minor.build> <ansi codepage> res [hlt] [mouse]
 *                                                       ("res": understands RES,
 *                                                        "hlt": VIRHLT.VXD halts the CPU when idle,
 *                                                        "mouse": absolute pointer through vmmouse,
 *                                                        "fastcpu": Windows 95's fast-CPU bugs are patched on
 *                                                        disk, so the next start may run at any speed)
 *                   CLIP <base64 of CF_TEXT bytes>      guest clipboard changed
 *                   PONG
 *                   OK <command> / ERR <command>        (RES answers "OK RES <w>x<h>")
 *                   PTR <0|1>                           NT: the host may (1) or may not (0) send MOUSE now
 *                                                       (after every HELLO, and when the input desktop changes)
 *                   OPTS mouse=<0|1> clip=.. time=.. idle=.. d3d=..   the options (answers OPTS; d3d: wine9x
 *                                                       is installed system-wide, chosen in the setup only)
 *   host -> guest   HELLO?                              ask for HELLO again
 *                   PING
 *                   TIME <yyyy> <mm> <dd> <hh> <mi> <ss>  set local time
 *                   CLIP <base64>                       set guest clipboard
 *                   RES FIT <w> <h>                     switch to the largest mode that fits
 *                   RES LOCK <w> <h>                    switch to w x h and keep it there
 *                   RES FREE                            stop keeping a locked resolution
 *                   SHUTDOWN                            shut down and power off
 *                   MOUSE <x> <y> <buttons> [<wheel>]   NT: put the pointer there (0..65535), buttons 1|2|4
 *                   SHARE <\\server\share> [<address>]  map the host's shared folder to a free drive letter;
 *                                                       with an address, name the host "server" in LMHOSTS
 *                                                       first (answers "OK SHARE <letter>:")
 *                   OPTS                                ask for the options
 *                   SET <mouse|clip|time|idle> <0|1>    change an option and keep it (answers
 *                                                       "OK SET <name> <0|1> [restart]", then HELLO;
 *                                                       "restart": takes effect when Windows restarts)
 *
 * Built without the C runtime so it only depends on APIs that Windows 95 already has.
 */
#include <windows.h>

#define AGENT_VERSION "16"            /* internal: the host reads it from HELLO to know what this agent can do */
#define TOOLS_RELEASE "B 1.0"         /* what users see (AgentBridge.ToolsRelease); every agent so far is B 1.0 */
#define MAX_CLIP (64 * 1024)
#define WM_AGENT_LINE (WM_APP + 1)
#define VIRHLT_IDLE 1                 /* DeviceIoControl codes, see virhlt.asm */
#define VIRHLT_BACKDOOR 2

static HANDLE g_com = INVALID_HANDLE_VALUE;
static HANDLE g_vxd = INVALID_HANDLE_VALUE;
static BOOL g_hlt, g_mouse;
static BOOL g_fastCpu;                /* Windows 95's fast-CPU timing bugs are patched (FixFastCpu) */
static BOOL FixFastCpu(void);
static HWND g_wnd;
static HWND g_nextViewer;
static CRITICAL_SECTION g_outLock;
static char *g_out;
static DWORD g_outLen, g_outCap;

/* Options, kept in HKLM\Software\Virarth\Tools (chosen in the setup, changed by the host with SET).
   The names are both the protocol's and the registry values'. All on when missing. */
enum { OPT_MOUSE, OPT_CLIP, OPT_TIME, OPT_IDLE, OPT_COUNT };
static const char *const OPT_NAME[OPT_COUNT] = { "mouse", "clip", "time", "idle" };
static const char OPT_KEY[] = "Software\\Virarth\\Tools";
static BOOL g_opt[OPT_COUNT];
static BOOL IsNT(void);
static void PointerCheck(BOOL force);

/* Last clipboard text we sent or received, so a sync never echoes back. */
static char *g_lastClip;
static DWORD g_lastClipLen;

/* ---- freestanding helpers (the compiler may emit calls to these; built with -fno-builtin
   so these loops are not turned back into calls to themselves) ---- */

void *memset(void *d, int c, size_t n)
{
    BYTE *p = d;
    while (n--) *p++ = (BYTE)c;
    return d;
}

void *memcpy(void *d, const void *s, size_t n)
{
    BYTE *p = d;
    const BYTE *q = s;
    while (n--) *p++ = *q++;
    return d;
}

static void *Alloc(DWORD n) { return HeapAlloc(GetProcessHeap(), 0, n ? n : 1); }
static void Free(void *p) { if (p) HeapFree(GetProcessHeap(), 0, p); }

static BOOL StartsWith(const char *s, const char *prefix)
{
    while (*prefix) if (*s++ != *prefix++) return FALSE;
    return TRUE;
}

static int ParseInt(const char **p)
{
    int v = 0;
    while (**p == ' ') (*p)++;
    while (**p >= '0' && **p <= '9') v = v * 10 + (*(*p)++ - '0');
    return v;
}

/* ---- base64 ---- */

static const char B64[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

static DWORD B64Encode(const BYTE *src, DWORD n, char *dst)
{
    DWORD i, o = 0;
    for (i = 0; i + 2 < n; i += 3) {
        DWORD v = (src[i] << 16) | (src[i + 1] << 8) | src[i + 2];
        dst[o++] = B64[v >> 18]; dst[o++] = B64[(v >> 12) & 63];
        dst[o++] = B64[(v >> 6) & 63]; dst[o++] = B64[v & 63];
    }
    if (i < n) {
        DWORD v = src[i] << 16;
        if (i + 1 < n) v |= src[i + 1] << 8;
        dst[o++] = B64[v >> 18]; dst[o++] = B64[(v >> 12) & 63];
        dst[o++] = i + 1 < n ? B64[(v >> 6) & 63] : '=';
        dst[o++] = '=';
    }
    return o;
}

static int B64Value(char c)
{
    if (c >= 'A' && c <= 'Z') return c - 'A';
    if (c >= 'a' && c <= 'z') return c - 'a' + 26;
    if (c >= '0' && c <= '9') return c - '0' + 52;
    if (c == '+') return 62;
    if (c == '/') return 63;
    return -1;
}

static DWORD B64Decode(const char *src, BYTE *dst)
{
    DWORD v = 0, bits = 0, o = 0;
    int x;
    for (; *src; src++) {
        if ((x = B64Value(*src)) < 0) continue;
        v = (v << 6) | x;
        bits += 6;
        if (bits >= 8) { bits -= 8; dst[o++] = (BYTE)(v >> bits); }
    }
    return o;
}

/* ---- output queue, flushed by the I/O thread ---- */

static void Send(const char *data, DWORD n)
{
    EnterCriticalSection(&g_outLock);
    if (g_outLen + n + 1 > g_outCap) {
        DWORD cap = (g_outLen + n + 1) * 2;
        char *buf = Alloc(cap);
        memcpy(buf, g_out, g_outLen);
        Free(g_out);
        g_out = buf;
        g_outCap = cap;
    }
    memcpy(g_out + g_outLen, data, n);
    g_outLen += n;
    g_out[g_outLen++] = '\n';
    LeaveCriticalSection(&g_outLock);
}

static void SendStr(const char *s) { Send(s, lstrlenA(s)); }

static void SendHello(void)
{
    char buf[128];
    OSVERSIONINFOA v;
    v.dwOSVersionInfoSize = sizeof v;
    GetVersionExA(&v);
    wsprintfA(buf, "HELLO virarth-agent %s %lu.%lu.%lu %u res%s%s%s", AGENT_VERSION,
              v.dwMajorVersion, v.dwMinorVersion, v.dwBuildNumber & 0xFFFF, GetACP(),
              g_hlt && g_opt[OPT_IDLE] ? " hlt" : "", g_mouse ? " mouse" : "", g_fastCpu ? " fastcpu" : "");
    SendStr(buf);
    if (IsNT()) PointerCheck(TRUE);     /* the host forgets PTR at every HELLO */
}

/* ---- VIRHLT.VXD: ring 0 helpers ---- */

/* Windows 9x needs somewhere to put the thread id: with NULL, CreateThread fails (ERROR_INVALID_PARAMETER)
   under WHPX, and only seemed to work under TCG. */
static void StartThread(LPTHREAD_START_ROUTINE fn, int priority)
{
    DWORD id;
    HANDLE thread = CreateThread(NULL, 0, fn, NULL, CREATE_SUSPENDED, &id);
    SetThreadPriority(thread, priority);
    ResumeThread(thread);
    CloseHandle(thread);
}

/* Runs at idle priority, so it only gets the CPU when nothing else wants it. Each call returns
   at the next interrupt, which is also what wakes up whatever thread has work to do. */
static DWORD WINAPI IdleThread(LPVOID unused)
{
    DWORD n;
    (void)unused;
    for (;;) {
        if (g_opt[OPT_IDLE]) DeviceIoControl(g_vxd, VIRHLT_IDLE, NULL, 0, NULL, 0, &n, NULL);
        else Sleep(500);    /* turned off by the host: just check again now and then */
    }
}

/* ---- mouse: QEMU's vmmouse (VMware absolute pointer protocol) ----
   Once the guest asks for absolute mode, QEMU stops grabbing the host mouse and reports the
   pointer position within its window (0..65535) instead of PS/2 motion. We read it through the
   VMware backdoor port and move the Windows cursor there with mouse_event. */

#define VMMOUSE_DATA 39
#define VMMOUSE_STATUS 40
#define VMMOUSE_COMMAND 41
#define VMMOUSE_CMD_ENABLE 0x45414552
#define VMMOUSE_CMD_DISABLE 0x000000f5
#define VMMOUSE_CMD_REQUEST_ABSOLUTE 0x53424152
#define VMMOUSE_VERSION_ID 0x3442554a
#define VMMOUSE_ERROR 0xffff0000
#define VMMOUSE_LEFT 0x20
#define VMMOUSE_RIGHT 0x10
#define VMMOUSE_MIDDLE 0x08
#ifndef MOUSEEVENTF_WHEEL
#define MOUSEEVENTF_WHEEL 0x0800
#endif
#ifndef WHEEL_DELTA
#define WHEEL_DELTA 120
#endif

static void Backdoor(DWORD command, DWORD arg, DWORD out[4])
{
    DWORD in[2], n;
    in[0] = arg;
    in[1] = command;
    out[0] = VMMOUSE_ERROR;
    DeviceIoControl(g_vxd, VIRHLT_BACKDOOR, in, sizeof in, out, 4 * sizeof(DWORD), &n, NULL);
}

static BOOL MouseEnable(void)
{
    DWORD r[4];
    Backdoor(VMMOUSE_COMMAND, VMMOUSE_CMD_ENABLE, r);
    Backdoor(VMMOUSE_STATUS, 0, r);
    if ((r[0] & VMMOUSE_ERROR) == VMMOUSE_ERROR || (r[0] & 0xffff) == 0) return FALSE;
    Backdoor(VMMOUSE_DATA, 1, r);
    if (r[0] != VMMOUSE_VERSION_ID) return FALSE;
    Backdoor(VMMOUSE_COMMAND, VMMOUSE_CMD_REQUEST_ABSOLUTE, r);
    return TRUE;
}

static void MouseDisable(void)
{
    DWORD r[4];
    if (g_mouse) Backdoor(VMMOUSE_COMMAND, VMMOUSE_CMD_DISABLE, r);
}

static DWORD WINAPI MouseThread(LPVOID unused)
{
    static const DWORD bits[3] = { VMMOUSE_LEFT, VMMOUSE_RIGHT, VMMOUSE_MIDDLE };
    static const DWORD down[3] = { MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_MIDDLEDOWN };
    static const DWORD up[3] = { MOUSEEVENTF_LEFTUP, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_MIDDLEUP };
    DWORD r[4], queued, buttons = 0, flags;
    int i;
    (void)unused;

    for (;;) {
        Backdoor(VMMOUSE_STATUS, 0, r);
        if ((r[0] & VMMOUSE_ERROR) == VMMOUSE_ERROR) {      /* reset (e.g. by a guest reboot) */
            Sleep(1000);
            MouseEnable();
            continue;
        }
        queued = r[0] & 0xffff;
        if (queued < 4) {
            Sleep(10);
            continue;
        }
        for (; queued >= 4; queued -= 4) {
            Backdoor(VMMOUSE_DATA, 4, r);                 /* buttons, x, y, wheel */
            flags = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_MOVE;
            for (i = 0; i < 3; i++)
                if ((r[0] ^ buttons) & bits[i]) flags |= (r[0] & bits[i]) ? down[i] : up[i];
            buttons = r[0];
            mouse_event(flags, r[1] & 0xffff, r[2] & 0xffff, 0, 0);
            if ((int)r[3] != 0) mouse_event(MOUSEEVENTF_WHEEL, 0, 0, (DWORD)(-(int)r[3] * WHEEL_DELTA), 0);
        }
    }
}

static void PathHere(const char *name, char *path);
static void StartMouse(void);
static BOOL IsNT(void);
static void SendStr(const char *s);

/* ---- mouse on Windows NT: the host sends the pointer ----
   NT has no vmmouse driver and ring 3 can't reach the backdoor port, so the host's display tells the agent
   where the pointer is over COM1 instead ("MOUSE <x> <y> <buttons> [<wheel>]", x and y 0..65535 across the
   screen, buttons 1 left 2 right 4 middle, wheel in notches, up positive). Handled on the I/O thread as the
   line arrives. mouse_event only reaches the desktop the user works on: at the logon screen, a locked
   workstation or a password-protected screen saver the input desktop is Winlogon's, and the host is told
   ("PTR 0") so it captures the mouse the old way meanwhile. */

static BOOL g_ptr;              /* the host may send MOUSE: NT, the mouse option on, our desktop has the input */
static DWORD g_ptrButtons;

static void HandlePointer(const char *p)
{
    static const DWORD down[3] = { MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_MIDDLEDOWN };
    static const DWORD up[3] = { MOUSEEVENTF_LEFTUP, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_MIDDLEUP };
    DWORD x, y, b, flags = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_MOVE;
    int i, wheel, sign = 1;

    if (!g_opt[OPT_MOUSE] || !IsNT()) return;
    x = (DWORD)ParseInt(&p);
    y = (DWORD)ParseInt(&p);
    b = (DWORD)ParseInt(&p);
    while (*p == ' ') p++;
    if (*p == '-') { sign = -1; p++; }
    wheel = sign * ParseInt(&p);
    if (x > 65535) x = 65535;
    if (y > 65535) y = 65535;
    for (i = 0; i < 3; i++)
        if ((b ^ g_ptrButtons) & (1u << i)) flags |= (b & (1u << i)) ? down[i] : up[i];
    g_ptrButtons = b;
    mouse_event(flags, x, y, 0, 0);
    if (wheel) mouse_event(MOUSEEVENTF_WHEEL, 0, 0, (DWORD)(wheel * WHEEL_DELTA), 0);
}

/* Whether the desktop the user works on is ours (not Winlogon's or the secure screen saver's). */
static BOOL OwnDesktopHasInput(void)
{
    /* Looked up at run time: Windows 95 has no desktops, and the agent must load there too. */
    typedef HDESK (WINAPI *OpenInputDesktopFn)(DWORD, BOOL, ACCESS_MASK);
    typedef BOOL (WINAPI *GetUserObjectInformationFn)(HANDLE, int, PVOID, DWORD, LPDWORD);
    typedef BOOL (WINAPI *CloseDesktopFn)(HDESK);
    static OpenInputDesktopFn open;
    static GetUserObjectInformationFn info;
    static CloseDesktopFn close;
    HMODULE user = GetModuleHandleA("USER32.DLL");
    HDESK d;
    char name[32];
    DWORD n;
    BOOL ours;

    if (!open) {
        open = (OpenInputDesktopFn)GetProcAddress(user, "OpenInputDesktop");
        info = (GetUserObjectInformationFn)GetProcAddress(user, "GetUserObjectInformationA");
        close = (CloseDesktopFn)GetProcAddress(user, "CloseDesktop");
        if (!open || !info || !close) return FALSE;
    }
    d = open(0, FALSE, DESKTOP_READOBJECTS);
    if (!d) return FALSE;                   /* Winlogon's desktop is closed to us */
    ours = info(d, UOI_NAME, name, sizeof name, &n) && lstrcmpiA(name, "Default") == 0;
    close(d);
    return ours;
}

/* Every second on NT: tells the host when the pointer can (PTR 1) or can't (PTR 0) be sent. */
static void PointerCheck(BOOL force)
{
    BOOL ptr = IsNT() && g_opt[OPT_MOUSE] && OwnDesktopHasInput();
    if (ptr == g_ptr && !force) return;
    g_ptr = ptr;
    g_ptrButtons = 0;
    SendStr(ptr ? "PTR 1" : "PTR 0");
}

/* Windows NT 4.0 / 2000 rather than 95 / 98 / Me (the high bit of GetVersion is set on 9x). */
static BOOL IsNT(void) { return (GetVersion() & 0x80000000) == 0; }

static void StartVxdHelpers(void)
{
    char path[MAX_PATH + 4];

    if (IsNT()) return;     /* VxDs are a 9x thing; NT halts when idle by itself */

    lstrcpyA(path, "\\\\.\\");
    PathHere("VIRHLT.VXD", path + 4);     /* next to the agent */
    /* Loads the dynamic VxD and keeps it loaded until Windows restarts. Not FILE_FLAG_DELETE_ON_CLOSE:
       unloading it when the agent exits (e.g. during an upgrade) could pull the code out from under
       the idle thread while it is halted inside the VxD, which froze the guest for good.
       A later agent reuses the loaded copy, so a new VxD only takes effect after a restart. */
    g_vxd = CreateFileA(path, 0, 0, NULL, 0, 0, NULL);
    if (g_vxd == INVALID_HANDLE_VALUE) return;

    StartThread(IdleThread, THREAD_PRIORITY_IDLE);
    g_hlt = TRUE;
    if (g_opt[OPT_MOUSE]) StartMouse();
}

/* Switches the pointer to vmmouse's absolute mode; also when the host turns mouse integration on. */
static void StartMouse(void)
{
    if (g_mouse || g_vxd == INVALID_HANDLE_VALUE || !MouseEnable()) return;
    StartThread(MouseThread, THREAD_PRIORITY_HIGHEST);
    g_mouse = TRUE;
}

/* ---- options ---- */

static void LoadOptions(void)
{
    HKEY key;
    DWORD v, n, type;
    int i;

    for (i = 0; i < OPT_COUNT; i++) g_opt[i] = TRUE;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_READ, &key) != ERROR_SUCCESS) return;
    for (i = 0; i < OPT_COUNT; i++) {
        n = sizeof v;
        if (RegQueryValueExA(key, OPT_NAME[i], NULL, &type, (BYTE *)&v, &n) == ERROR_SUCCESS && type == REG_DWORD)
            g_opt[i] = v != 0;
    }
    RegCloseKey(key);
}

static void SaveOption(const char *name, BOOL on)
{
    HKEY key;
    DWORD v = on ? 1 : 0;
    if (RegCreateKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, NULL, 0, KEY_WRITE, NULL, &key, NULL) != ERROR_SUCCESS) return;
    RegSetValueExA(key, name, 0, REG_DWORD, (const BYTE *)&v, sizeof v);
    RegCloseKey(key);
}

/* Not one of the host's options: whether the setup put wine9x in the SYSTEM folder. */
static BOOL SystemD3DInstalled(void)
{
    HKEY key;
    DWORD v = 0, n = sizeof v;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_READ, &key) != ERROR_SUCCESS) return FALSE;
    RegQueryValueExA(key, "d3d", NULL, NULL, (BYTE *)&v, &n);
    RegCloseKey(key);
    return v != 0;
}

static void SendOptions(void)
{
    char buf[96];
    wsprintfA(buf, "OPTS mouse=%d clip=%d time=%d idle=%d d3d=%d", g_opt[OPT_MOUSE], g_opt[OPT_CLIP],
              g_opt[OPT_TIME], g_opt[OPT_IDLE], SystemD3DInstalled());
    SendStr(buf);
}

/* SET <name> <0|1> */
static void HandleSet(const char *p)
{
    char name[16], buf[64];
    int i, n = 0;
    BOOL on, restart = FALSE;

    while (*p && *p != ' ' && n < (int)sizeof name - 1) name[n++] = *p++;
    name[n] = 0;
    on = ParseInt(&p) != 0;
    for (i = 0; i < OPT_COUNT && lstrcmpiA(name, OPT_NAME[i]) != 0; i++) ;
    if (i == OPT_COUNT) { SendStr("ERR SET unknown option"); return; }

    g_opt[i] = on;
    SaveOption(OPT_NAME[i], on);
    if (i == OPT_MOUSE && !IsNT()) {
        /* Leaving absolute mode while Windows runs is what can freeze QEMU (see WM_DESTROY), so off waits
           for the next start. */
        if (on) StartMouse();
        else restart = g_mouse;
    }
    wsprintfA(buf, "OK SET %s %d%s", OPT_NAME[i], on, restart ? " restart" : "");
    SendStr(buf);
    SendHello();
}

/* ---- clipboard ---- */

static BOOL SameAsLast(const char *text, DWORD n)
{
    DWORD i;
    if (!g_lastClip || n != g_lastClipLen) return FALSE;
    for (i = 0; i < n; i++) if (g_lastClip[i] != text[i]) return FALSE;
    return TRUE;
}

static void RememberClip(const char *text, DWORD n)
{
    Free(g_lastClip);
    g_lastClip = Alloc(n);
    memcpy(g_lastClip, text, n);
    g_lastClipLen = n;
}

/* Sends the guest's clipboard text to the host. FALSE: the clipboard was busy or its text not ready yet (try
   again a little later). Empty text is not sent: the host would otherwise lose what it had for nothing. */
static BOOL SendClipboard(void)
{
    HANDLE h;
    const char *text;
    DWORD n;
    char *line;
    BOOL ok = FALSE;

    if (!g_opt[OPT_CLIP] || !IsClipboardFormatAvailable(CF_TEXT)) return TRUE;
    if (!OpenClipboard(g_wnd)) return FALSE;
    if ((h = GetClipboardData(CF_TEXT)) && (text = GlobalLock(h))) {
        n = lstrlenA(text);
        if (n > 0 && n <= MAX_CLIP && !SameAsLast(text, n)) {
            RememberClip(text, n);
            line = Alloc(5 + (n + 2) / 3 * 4);
            memcpy(line, "CLIP ", 5);
            Send(line, 5 + B64Encode((const BYTE *)text, n, line + 5));
            Free(line);
        }
        GlobalUnlock(h);
        ok = n > 0;
    }
    CloseClipboard();
    return ok;
}

/* The clipboard changed: read it a moment later, not inside WM_DRAWCLIPBOARD. Some programs put their text
   on the clipboard in several steps or render it only when asked; reading at once sometimes got nothing. */
#define TIMER_CLIP 2
#define TIMER_PTR 3
#define CLIP_TRIES 10
static int g_clipTries;

static void ClipboardChanged(void)
{
    g_clipTries = CLIP_TRIES;
    SetTimer(g_wnd, TIMER_CLIP, 150, NULL);
}

static void ClipboardTimer(void)
{
    if (SendClipboard() || --g_clipTries <= 0) KillTimer(g_wnd, TIMER_CLIP);
}

static void SetClipboardFromHost(const char *b64)
{
    DWORD n = lstrlenA(b64) / 4 * 3 + 3;
    HGLOBAL h;
    char *p;
    int tries;

    if (!g_opt[OPT_CLIP]) return;
    h = GlobalAlloc(GMEM_MOVEABLE | GMEM_DDESHARE, n + 1);
    p = GlobalLock(h);
    n = B64Decode(b64, (BYTE *)p);
    p[n] = 0;
    GlobalUnlock(h);
    if (n == 0) { GlobalFree(h); return; }

    /* Another program may have the clipboard open for a moment. */
    for (tries = 0; tries < 20 && !OpenClipboard(g_wnd); tries++) Sleep(50);
    if (tries < 20) {
        p = GlobalLock(h);
        RememberClip(p, n);     /* so the change this makes is not sent back */
        GlobalUnlock(h);
        EmptyClipboard();
        SetClipboardData(CF_TEXT, h);
        CloseClipboard();
    } else {
        GlobalFree(h);
    }
}

/* ---- screen resolution (RES commands) ---- */

static int g_lockW, g_lockH;                /* resolution held by RES LOCK; 0 = free */

static BOOL SetResolution(int w, int h)
{
    DEVMODEA dm;
    if (GetSystemMetrics(SM_CXSCREEN) == w && GetSystemMetrics(SM_CYSCREEN) == h) return TRUE;
    memset(&dm, 0, sizeof dm);
    dm.dmSize = sizeof dm;
    dm.dmPelsWidth = w;
    dm.dmPelsHeight = h;
    dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT;     /* keep the colour depth */
    return ChangeDisplaySettingsA(&dm, 0) == DISP_CHANGE_SUCCESSFUL;
}

/* The largest mode at the current colour depth that fits in maxW x maxH (the smallest one if none fits). */
static void BestFit(int maxW, int maxH, int *w, int *h)
{
    DEVMODEA dm;
    HDC dc = GetDC(NULL);
    DWORD bpp = GetDeviceCaps(dc, BITSPIXEL) * GetDeviceCaps(dc, PLANES), i;
    int bestW = 0, bestH = 0, minW = 0, minH = 0;
    ReleaseDC(NULL, dc);

    memset(&dm, 0, sizeof dm);
    dm.dmSize = sizeof dm;
    for (i = 0; EnumDisplaySettingsA(NULL, i, &dm); i++) {
        int mw = (int)dm.dmPelsWidth, mh = (int)dm.dmPelsHeight;
        if (dm.dmBitsPerPel != bpp) continue;
        if (minW == 0 || mw * mh < minW * minH) { minW = mw; minH = mh; }
        if (mw <= maxW && mh <= maxH && mw * mh > bestW * bestH) { bestW = mw; bestH = mh; }
    }
    *w = bestW ? bestW : minW;
    *h = bestW ? bestH : minH;
}

static void SendResult(BOOL ok)
{
    char buf[64];
    wsprintfA(buf, "%s RES %dx%d", ok ? "OK" : "ERR", GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));
    SendStr(buf);
}

/* RES FIT w h | RES LOCK w h | RES FREE */
static void HandleRes(const char *p)
{
    int w, h;
    if (StartsWith(p, "FREE")) {
        g_lockW = g_lockH = 0;
        SendStr("OK RES FREE");
        return;
    }
    if (StartsWith(p, "FIT ")) {
        p += 4;
        w = ParseInt(&p); h = ParseInt(&p);
        BestFit(w, h, &w, &h);
        SendResult(w > 0 && SetResolution(w, h));
    } else if (StartsWith(p, "LOCK ")) {
        p += 5;
        g_lockW = ParseInt(&p); g_lockH = ParseInt(&p);
        SendResult(SetResolution(g_lockW, g_lockH));
    } else {
        SendStr("ERR RES");
    }
}

/* ---- commands from the host (run on the window thread) ---- */

/* On NT, ExitWindowsEx only shuts down with the shutdown privilege enabled in our token. */
static void EnableShutdown(void)
{
    HANDLE token;
    TOKEN_PRIVILEGES tp;

    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token)) return;
    tp.PrivilegeCount = 1;
    tp.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
    if (LookupPrivilegeValueA(NULL, "SeShutdownPrivilege", &tp.Privileges[0].Luid))
        AdjustTokenPrivileges(token, FALSE, &tp, 0, NULL, NULL);
    CloseHandle(token);
}

static char g_shareUnc[MAX_PATH];

/* Maps the host's shared folder (served by virarthctl over the user network) to the last free drive letter,
   like VMware's shared folders. On its own thread: the network may still be starting at logon, and
   each attempt can take a while. Not persistent: virarthctl maps it again at every start. */
static char g_shareHostIp[32];

/* Win9x looks \\<address> up as a NetBIOS name by broadcast, which QEMU's NAT doesn't pass on, so the
   host gets a name in LMHOSTS ("10.0.2.2 VIRARTH #PRE", preloaded by nbtstat -R) and is reached by it.
   Win9x also preloads #PRE names at boot, which is what counts where nbtstat -R crashes (seen in Win98 SE):
   the installer writes the line too, so the restart after installing loads it. */
static void NameHost(const char *ip, const char *server, BOOL reload)
{
    char path[MAX_PATH], line[96], *buf;
    HANDLE f;
    DWORD size, n;
    BOOL found = FALSE;
    STARTUPINFOA si;
    PROCESS_INFORMATION pi;

    if (IsNT()) {
        GetSystemDirectoryA(path, MAX_PATH);
        lstrcatA(path, "\\drivers\\etc\\lmhosts");
    } else {
        GetWindowsDirectoryA(path, MAX_PATH);
        lstrcatA(path, "\\LMHOSTS");
    }
    wsprintfA(line, "%s %s #PRE", ip, server);

    f = CreateFileA(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, NULL, OPEN_ALWAYS, 0, NULL);
    if (f == INVALID_HANDLE_VALUE) return;
    size = GetFileSize(f, NULL);
    if (size != INVALID_FILE_SIZE && size < 1024 * 1024) {
        buf = Alloc(size + 1);
        if (ReadFile(f, buf, size, &n, NULL)) {
            DWORD i, len = lstrlenA(line);
            buf[n] = 0;
            for (i = 0; i + len <= n && !found; i++)
                found = CompareStringA(LOCALE_SYSTEM_DEFAULT, NORM_IGNORECASE, buf + i, len, line, len) == CSTR_EQUAL;
        }
        Free(buf);
    }
    if (!found) {
        SetFilePointer(f, 0, NULL, FILE_END);
        WriteFile(f, "\r\n", 2, &n, NULL);
        WriteFile(f, line, lstrlenA(line), &n, NULL);
        WriteFile(f, "\r\n", 2, &n, NULL);
    }
    CloseHandle(f);
    if (!reload || found) return;   /* already there: loaded at boot */

    memset(&si, 0, sizeof si);
    si.cb = sizeof si;
    si.dwFlags = STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;
    lstrcpyA(line, "nbtstat -R");
    if (CreateProcessA(NULL, line, NULL, NULL, FALSE, 0, NULL, NULL, &si, &pi)) {
        WaitForSingleObject(pi.hProcess, 15000);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    }
}

static char g_shareDrive[3];                /* the shared folder's drive letter ("Z:"), once mapped */

/* Windows 98 SE could hang for good on "Windows is shutting down" when an Explorer window had been open on the
   shared folder (the last SMB request, TREE DISCONNECT, was answered). Dropping the drive first avoids that. */
static void DropShare(void)
{
    if (!IsNT() && g_shareDrive[0]) WNetCancelConnection2A(g_shareDrive, 0, TRUE);
    g_shareDrive[0] = 0;
}

static DWORD WINAPI ShareThread(LPVOID unused)
{
    char local[3] = "Z:", remote[MAX_PATH], msg[64], server[32];
    NETRESOURCEA nr;
    DWORD len, err = 0, drives;
    int tries, c, i;

    (void)unused;
    if (g_shareHostIp[0]) {                 /* \\SERVER\share: the server part is the name to give the host */
        const char *p = g_shareUnc + 2;
        for (i = 0; *p && *p != '\\' && i < (int)sizeof server - 1; ) server[i++] = *p++;
        server[i] = 0;
        NameHost(g_shareHostIp, server, TRUE);
    }
    for (c = 'Z'; c >= 'D'; c--) {          /* already mapped: the host side reconnected */
        local[0] = (char)c;
        len = sizeof remote;
        if (WNetGetConnectionA(local, remote, &len) == NO_ERROR && lstrcmpiA(remote, g_shareUnc) == 0) {
            lstrcpyA(g_shareDrive, local);
            wsprintfA(msg, "OK SHARE %s", local);
            SendStr(msg);
            return 0;
        }
    }
    /* While a connect attempt waits, Win9x holds the Win16 lock and the desktop barely responds,
       so retries are few and spaced out. */
    for (tries = 0; tries < 10; tries++) {
        drives = GetLogicalDrives();
        for (c = 'Z'; c >= 'D' && (drives & (1UL << (c - 'A'))); c--) ;
        if (c < 'D') { SendStr("ERR SHARE no free drive letter"); return 0; }
        local[0] = (char)c;
        memset(&nr, 0, sizeof nr);
        nr.dwType = RESOURCETYPE_DISK;
        nr.lpLocalName = local;
        nr.lpRemoteName = g_shareUnc;
        err = WNetAddConnection2A(&nr, "", NULL, 0);
        if (err == NO_ERROR) {
            lstrcpyA(g_shareDrive, local);
            wsprintfA(msg, "OK SHARE %s", local);
            SendStr(msg);
            return 0;
        }
        Sleep(5000);
    }
    wsprintfA(msg, "ERR SHARE %lu", err);
    SendStr(msg);
    return 0;
}

static void HandleLine(const char *line)
{
    if (StartsWith(line, "PING")) {
        SendStr("PONG");
    } else if (StartsWith(line, "HELLO?")) {
        SendHello();
    } else if (StartsWith(line, "CLIP ")) {
        SetClipboardFromHost(line + 5);
    } else if (StartsWith(line, "TIME ")) {
        const char *p = line + 5;
        SYSTEMTIME t;
        if (!g_opt[OPT_TIME]) { SendStr("OK TIME off"); return; }
        memset(&t, 0, sizeof t);
        t.wYear = (WORD)ParseInt(&p); t.wMonth = (WORD)ParseInt(&p); t.wDay = (WORD)ParseInt(&p);
        t.wHour = (WORD)ParseInt(&p); t.wMinute = (WORD)ParseInt(&p); t.wSecond = (WORD)ParseInt(&p);
        SendStr(SetLocalTime(&t) ? "OK TIME" : "ERR TIME");
    } else if (StartsWith(line, "RES ")) {
        HandleRes(line + 4);
    } else if (StartsWith(line, "OPTS")) {
        SendOptions();
    } else if (StartsWith(line, "SET ")) {
        HandleSet(line + 4);
    } else if (StartsWith(line, "SHARE ")) {
        const char *p = line + 6;
        int i = 0;
        while (*p && *p != ' ' && i < (int)sizeof g_shareUnc - 1) g_shareUnc[i++] = *p++;
        g_shareUnc[i] = 0;
        while (*p == ' ') p++;
        lstrcpynA(g_shareHostIp, p, sizeof g_shareHostIp);
        StartThread(ShareThread, THREAD_PRIORITY_NORMAL);
    } else if (StartsWith(line, "SHUTDOWN")) {
        SendStr("OK SHUTDOWN");
        Sleep(200);
        if (IsNT()) EnableShutdown();
        DropShare();
        ExitWindowsEx(EWX_SHUTDOWN | EWX_POWEROFF, 0);
    } else {
        SendStr("ERR unknown command");
    }
}

/* ---- serial I/O thread ---- */

static BOOL OpenCom(void)
{
    DCB dcb;
    COMMTIMEOUTS to;

    g_com = CreateFileA("COM1", GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, 0, NULL);
    if (g_com == INVALID_HANDLE_VALUE) return FALSE;

    SetupComm(g_com, 4096, 4096);
    memset(&dcb, 0, sizeof dcb);
    dcb.DCBlength = sizeof dcb;
    GetCommState(g_com, &dcb);
    dcb.BaudRate = CBR_115200;
    dcb.ByteSize = 8;
    dcb.Parity = NOPARITY;
    dcb.StopBits = ONESTOPBIT;
    dcb.fBinary = TRUE;
    dcb.fOutxCtsFlow = dcb.fOutxDsrFlow = FALSE;
    dcb.fDtrControl = DTR_CONTROL_ENABLE;
    dcb.fRtsControl = RTS_CONTROL_ENABLE;
    dcb.fOutX = dcb.fInX = FALSE;
    SetCommState(g_com, &dcb);

    /* Return as soon as bytes arrive, or after 100ms with nothing. */
    to.ReadIntervalTimeout = MAXDWORD;
    to.ReadTotalTimeoutMultiplier = MAXDWORD;
    to.ReadTotalTimeoutConstant = 100;
    to.WriteTotalTimeoutMultiplier = 0;
    to.WriteTotalTimeoutConstant = 5000;
    SetCommTimeouts(g_com, &to);
    PurgeComm(g_com, PURGE_RXCLEAR | PURGE_TXCLEAR);
    return TRUE;
}

static DWORD WINAPI IoThread(LPVOID unused)
{
    char buf[512];
    char *line = Alloc(MAX_CLIP * 2);
    DWORD lineLen = 0, n, i, sent;
    (void)unused;

    while (!OpenCom()) Sleep(5000);
    SendHello();

    for (;;) {
        if (ReadFile(g_com, buf, sizeof buf, &n, NULL)) {
            for (i = 0; i < n; i++) {
                char c = buf[i];
                if (c == '\n' && lineLen > 6 && StartsWith(line, "MOUSE ")) {
                    line[lineLen] = 0;       /* the pointer goes straight on, not through the window's queue */
                    lineLen = 0;
                    HandlePointer(line + 6);
                } else if (c == '\n') {
                    char *copy = Alloc(lineLen + 1);
                    memcpy(copy, line, lineLen);
                    copy[lineLen] = 0;
                    lineLen = 0;
                    PostMessageA(g_wnd, WM_AGENT_LINE, 0, (LPARAM)copy);
                } else if (c != '\r' && lineLen < MAX_CLIP * 2 - 1) {
                    line[lineLen++] = c;
                }
            }
        } else {
            Sleep(100);
        }

        EnterCriticalSection(&g_outLock);
        if (g_outLen) {
            char *out = g_out;
            DWORD len = g_outLen;
            g_out = NULL;
            g_outLen = g_outCap = 0;
            LeaveCriticalSection(&g_outLock);
            WriteFile(g_com, out, len, &sent, NULL);
            Free(out);
        } else {
            LeaveCriticalSection(&g_outLock);
        }
    }
}

/* ---- window: clipboard viewer + command dispatch ---- */

static LRESULT CALLBACK WndProc(HWND w, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg) {
    case WM_AGENT_LINE:
        HandleLine((const char *)lp);
        Free((void *)lp);
        return 0;
    case WM_DISPLAYCHANGE:
        /* Something (a game, the Display control panel) changed the resolution: put a locked one back,
           after a moment so whoever changed it has finished. */
        if (g_lockW && (LOWORD(lp) != g_lockW || HIWORD(lp) != g_lockH)) SetTimer(w, 1, 1000, NULL);
        return 0;
    case WM_TIMER:
        if (wp == TIMER_CLIP) { ClipboardTimer(); return 0; }
        if (wp == TIMER_PTR) { PointerCheck(FALSE); return 0; }
        KillTimer(w, wp);
        if (g_lockW) SetResolution(g_lockW, g_lockH);
        return 0;
    case WM_ENDSESSION:
        if (wp) {
            if (g_ptr) {                     /* logging off or shutting down: the host captures the mouse again */
                g_ptr = FALSE;
                SendStr("PTR 0");
                Sleep(300);                  /* for the I/O thread to send it before the process ends */
            }
            DropShare();                     /* Windows is ending, also when the user shut it down */
            FixFastCpu();                    /* again: installing a network card may have put NDIS.VXD back */
        }
        return 0;
    case WM_DRAWCLIPBOARD:
        ClipboardChanged();
        if (g_nextViewer) SendMessageA(g_nextViewer, msg, wp, lp);
        return 0;
    case WM_CHANGECBCHAIN:
        if ((HWND)wp == g_nextViewer) g_nextViewer = (HWND)lp;
        else if (g_nextViewer) SendMessageA(g_nextViewer, msg, wp, lp);
        return 0;
    case WM_DESTROY:
        /* The pointer is deliberately NOT handed back to the PS/2 mouse (MouseDisable): switching QEMU
           out of absolute mode makes its SDL display retitle its window from the vCPU thread, which
           deadlocks QEMU on Windows. The agent only exits to be upgraded (the new one enables it again)
           or when Windows shuts down. */
        ChangeClipboardChain(w, g_nextViewer);
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcA(w, msg, wp, lp);
}

/* ---- install / uninstall ---- */

static const char RUN_KEY[] = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
static const char INSTALL_DIR[] = "VIRARTH";     /* under the Windows folder (agent 1 and 2 used the folder itself) */
/* Agents 9 and before were "Kobox": that name's window class and startup entry (files in Windows\KOBOX). */
static const char OLD_NAME[] = "KoboxAgent";

/* Writes <dir of this exe>\<name> into path. */
static void PathHere(const char *name, char *path)
{
    char *slash = path;
    char *p;
    GetModuleFileNameA(NULL, path, MAX_PATH);
    for (p = path; *p; p++) if (*p == '\\') slash = p + 1;
    lstrcpyA(slash, name);
}

/* Writes <Windows folder>\VIRARTH\<name> into path. */
static void PathInstall(const char *name, char *path)
{
    GetWindowsDirectoryA(path, MAX_PATH);
    lstrcatA(path, "\\");
    lstrcatA(path, INSTALL_DIR);
    lstrcatA(path, "\\");
    lstrcatA(path, name);
}

/* Copies source over target, trying for tries * 100ms while the target is in use. */
static BOOL CopyReplacing(const char *source, const char *target, int tries)
{
    /* Files copied from a CD keep its read-only attribute, which would block the next upgrade. */
    SetFileAttributesA(target, FILE_ATTRIBUTE_NORMAL);
    for (; tries > 0; tries--) {
        if (CopyFileA(source, target, FALSE)) {
            SetFileAttributesA(target, FILE_ATTRIBUTE_NORMAL);
            return TRUE;
        }
        if (tries > 1) Sleep(100);
    }
    return FALSE;
}

/* Copies <dir of this exe>\<name> into the install folder; target receives the destination. */
static BOOL CopyToInstallDir(const char *name, char *target, int tries)
{
    char source[MAX_PATH];

    PathHere(name, source);
    PathInstall(name, target);
    if (lstrcmpiA(source, target) == 0) return TRUE;
    return CopyReplacing(source, target, tries);
}

/* wine9x (Direct3D/DirectDraw -> OpenGL) with the qemu-3dfx OPENGL32.DLL, from the CD's D3D folder.
   Replacing Windows' DirectX would break 2D games and needs DirectX itself installed, so these are
   parked in the install folder too, for the user to copy next to a game.
   Returns the number of files that could not be copied (none when the CD has no D3D folder). */
static int InstallD3D(void)
{
    static const char *const files[] = {
        "DDRAW.DLL", "D3D8.DLL", "D3D9.DLL", "WINED3D.DLL", "OPENGL32.DLL"
    };
    char source[MAX_PATH], target[MAX_PATH];
    int i, failed = 0;

    PathHere("D3D\\WINED3D.DLL", source);
    if (GetFileAttributesA(source) == INVALID_FILE_ATTRIBUTES) return 0;
    PathInstall("D3D", target);
    CreateDirectoryA(target, NULL);
    for (i = 0; i < (int)(sizeof files / sizeof files[0]); i++) {
        PathHere("D3D\\", source);
        lstrcatA(source, files[i]);
        PathInstall("D3D\\", target);
        lstrcatA(target, files[i]);
        if (!CopyReplacing(source, target, 20)) failed++;
    }
    return failed;
}

/* wine9x in the SYSTEM folder too, so DirectX 8 and 9 games use it without copying anything (chosen in
   the setup). DDRAW.DLL stays Windows' own: 2D games rely on it, and wine9x's readme warns against
   replacing it, so DirectX 7 and older still take the files copied next to the game.
   WINED3D.DLL draws through whichever OPENGL32.DLL Windows finds, which from SYSTEM is Windows' own
   (software only), so the qemu-3dfx one replaces it there; OpenGL games then use the host GPU too.
   (Under another name, with WINED3D.DLL patched to ask for it, the qemu-3dfx wrapper doesn't start.)
   Files that were there before are kept in VIRARTH\D3DBAK and put back by RemoveSystemD3D. */
static const char *const SYSTEM_D3D[][2] = {     /* name in SYSTEM, source in the CD's D3D folder */
    { "D3D8.DLL", "D3D8.DLL" }, { "D3D9.DLL", "D3D9.DLL" },
    { "WINED3D.DLL", "WINED3D.DLL" }, { "OPENGL32.DLL", "OPENGL32.DLL" },
};
#define SYSTEM_D3D_COUNT ((int)(sizeof SYSTEM_D3D / sizeof SYSTEM_D3D[0]))

static void PathSystem(const char *name, char *path)
{
    GetSystemDirectoryA(path, MAX_PATH);
    lstrcatA(path, "\\");
    lstrcatA(path, name);
}

/* ---- Windows 95 on a fast CPU ----
   Windows 95 stops at boot with "Windows protection error" when its CPU is too fast. IOS.VXD, ESDI_506.PDR and
   SCSIPORT.PDR time 1,000,000 LOOPs with Get_System_Time (ms) and compute 10^10 / elapsed / 153: a divide error when
   the loop took under 3 ms (elapsed 0 divides by zero, 1 or 2 overflows). NDIS.VXD times 1,048,576 LOOPs and
   divides by elapsed * 1000: a divide error under 1 ms (Microsoft KB 192841, CPUs over 350 MHz). Under QEMU that
   also happens at a modest speed: the guest's millisecond clock runs on timer interrupts, which come late while the
   host is busy, so the loop can seem to take 0-2 ms (seen at 125 MIPS, 2026-12-03). The fix changes the arithmetic,
   in place in the files (they are read at boot, not held open):
     IOS-type: 65359477 / max(elapsed, 1)   (= 10^10 / 153, the same value without the overflow)
     NDIS:     max(elapsed, 1) * 1024        (in place of * 1000: stalls 2.4% shorter, well within the ms error)
   Windows 98 and later are not affected. */
static const BYTE IOS_OLD[27] = { 0x50, 0xb8, 0x40, 0x42, 0x0f, 0x00, 0x2b, 0xd2, 0xb9, 0x10, 0x27, 0x00, 0x00,
                                  0xf7, 0xe1, 0x59, 0xf7, 0xf1, 0x2b, 0xd2, 0xb9, 0x99, 0x00, 0x00, 0x00, 0xf7, 0xf1 };
static const BYTE IOS_NEW[27] = { 0x8b, 0xc8, 0x0b, 0xc9, 0x75, 0x01, 0x41, 0xb8, 0x75, 0x4e, 0xe5, 0x03, 0x2b, 0xd2,
                                  0xf7, 0xf1, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 };
static const BYTE NDIS_OLD[16] = { 0xcd, 0x20, 0x3f, 0x00, 0x01, 0x00, 0x2b, 0xc2, 0xb9, 0xe8, 0x03, 0x00, 0x00,
                                   0xf7, 0xe1, 0xa3 };
static const BYTE NDIS_NEW[16] = { 0xcd, 0x20, 0x3f, 0x00, 0x01, 0x00, 0x2b, 0xc2, 0x75, 0x01, 0x40, 0xc1, 0xe0,
                                   0x0a, 0x90, 0xa3 };
static const char *const FAST_CPU_FILES[] = { "IOS.VXD", "IOSUBSYS\\ESDI_506.PDR", "IOSUBSYS\\SCSIPORT.PDR", "NDIS.VXD" };

static BOOL IsWin95(void)
{
    DWORD v = GetVersion();
    return (v & 0x80000000) && (v & 0xFF) == 4 && ((v >> 8) & 0xFF) == 0;
}

/* Replaces every old with new in b; returns how many. */
static int PatchBytes(BYTE *b, DWORD n, const BYTE *old, const BYTE *new_, DWORD len)
{
    DWORD i, j;
    int count = 0;
    for (i = 0; i + len <= n; i++) {
        for (j = 0; j < len && b[i + j] == old[j]; j++) ;
        if (j < len) continue;
        for (j = 0; j < len; j++) b[i + j] = new_[j];
        count++;
        i += len - 1;
    }
    return count;
}

/* Patches the files that are not yet (the originals go to VIRARTH\ORIG95 the first time). Returns TRUE when none
   of them is left with the bug. Windows 95 only; elsewhere FALSE. */
static BOOL FixFastCpu(void)
{
    char path[MAX_PATH], orig[MAX_PATH];
    const char *name;
    HANDLE h;
    BYTE *b;
    DWORD n, done, attr;
    int i, count;
    BOOL ok = TRUE;

    if (!IsWin95()) return FALSE;
    for (i = 0; i < (int)(sizeof FAST_CPU_FILES / sizeof FAST_CPU_FILES[0]); i++) {
        PathSystem(FAST_CPU_FILES[i], path);
        h = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, 0, NULL);
        if (h == INVALID_HANDLE_VALUE) continue;                 /* not installed (SCSIPORT, NDIS without a network) */
        n = GetFileSize(h, NULL);
        b = n != INVALID_FILE_SIZE && n < 4 * 1024 * 1024 ? Alloc(n) : NULL;
        if (!b || !ReadFile(h, b, n, &done, NULL) || done != n) { CloseHandle(h); Free(b); ok = FALSE; continue; }
        CloseHandle(h);
        count = PatchBytes(b, n, IOS_OLD, IOS_NEW, sizeof IOS_OLD) + PatchBytes(b, n, NDIS_OLD, NDIS_NEW, sizeof NDIS_OLD);
        if (count) {
            for (name = FAST_CPU_FILES[i]; *name; name++) ;
            while (name > FAST_CPU_FILES[i] && name[-1] != '\\') name--;
            PathInstall("ORIG95", orig);
            CreateDirectoryA(orig, NULL);
            lstrcatA(orig, "\\");
            lstrcatA(orig, name);
            if (GetFileAttributesA(orig) == INVALID_FILE_ATTRIBUTES) CopyFileA(path, orig, TRUE);
            attr = GetFileAttributesA(path);
            SetFileAttributesA(path, FILE_ATTRIBUTE_NORMAL);
            h = CreateFileA(path, GENERIC_WRITE, 0, NULL, OPEN_EXISTING, 0, NULL);
            if (h == INVALID_HANDLE_VALUE || !WriteFile(h, b, n, &done, NULL) || done != n) ok = FALSE;
            if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
            if (attr != INVALID_FILE_ATTRIBUTES) SetFileAttributesA(path, attr);
        }
        Free(b);
    }
    return ok;
}

/* Returns the number of files that could not be copied. */
static int InstallSystemD3D(void)
{
    char source[MAX_PATH], target[MAX_PATH], backup[MAX_PATH];
    BOOL first = !SystemD3DInstalled();     /* again (an upgrade): SYSTEM already has our files */
    int i, failed = 0;

    PathInstall("D3DBAK", backup);
    CreateDirectoryA(backup, NULL);
    for (i = 0; i < SYSTEM_D3D_COUNT; i++) {
        PathSystem(SYSTEM_D3D[i][0], target);
        PathInstall("D3DBAK\\", backup);
        lstrcatA(backup, SYSTEM_D3D[i][0]);
        if (first && GetFileAttributesA(target) != INVALID_FILE_ATTRIBUTES && !CopyReplacing(target, backup, 1)) {
            failed++;
            continue;
        }
        PathHere("D3D\\", source);
        lstrcatA(source, SYSTEM_D3D[i][1]);
        if (!CopyReplacing(source, target, 20)) failed++;
    }
    SaveOption("d3d", TRUE);    /* even when some failed: RemoveSystemD3D puts back whatever was there */
    return failed;
}

static int RemoveSystemD3D(void)
{
    char target[MAX_PATH], backup[MAX_PATH];
    int i, failed = 0;

    for (i = 0; i < SYSTEM_D3D_COUNT; i++) {
        PathSystem(SYSTEM_D3D[i][0], target);
        PathInstall("D3DBAK\\", backup);
        lstrcatA(backup, SYSTEM_D3D[i][0]);
        if (GetFileAttributesA(backup) != INVALID_FILE_ATTRIBUTES) {
            if (CopyReplacing(backup, target, 20)) DeleteFileA(backup);
            else failed++;
        } else {
            SetFileAttributesA(target, FILE_ATTRIBUTE_NORMAL);
            if (!DeleteFileA(target) && GetLastError() != ERROR_FILE_NOT_FOUND) failed++;
        }
    }
    if (!failed) SaveOption("d3d", FALSE);
    return failed;
}

/* qemu-3dfx guest drivers, on the Tools CD only for VMs that run a qemu-3dfx QEMU.
   Glide games load GLIDE*.DLL from SYSTEM, so those go there. OPENGL32.DLL only replaces Windows'
   own when the setup's DirectX choice is on (InstallSystemD3D): it is parked in the install folder for
   the user to copy next to OpenGL games.
   Returns -1 when the CD has no 3DFX folder, else the number of files that could not be copied. */
static int Install3dfx(void)
{
    static const char *const system_files[] = {
        "FXMEMMAP.VXD", "GLIDE.DLL", "GLIDE2X.DLL", "GLIDE3X.DLL", "GLIDE2X.OVL"
    };
    char source[MAX_PATH], target[MAX_PATH];
    int i, failed = 0;

    PathHere("3DFX\\FXMEMMAP.VXD", source);
    if (GetFileAttributesA(source) == INVALID_FILE_ATTRIBUTES) return -1;
    for (i = 0; i < (int)(sizeof system_files / sizeof system_files[0]); i++) {
        PathHere("3DFX\\", source);
        lstrcatA(source, system_files[i]);
        GetSystemDirectoryA(target, MAX_PATH);
        lstrcatA(target, "\\");
        lstrcatA(target, system_files[i]);
        if (!CopyReplacing(source, target, 20)) failed++;   /* in use by a running game */
    }
    PathInstall("OPENGL", target);
    CreateDirectoryA(target, NULL);
    PathHere("3DFX\\OPENGL32.DLL", source);
    PathInstall("OPENGL\\OPENGL32.DLL", target);
    if (!CopyReplacing(source, target, 20)) failed++;
    failed += InstallD3D();
    return failed;
}

/* ---- boot.ini: the boot screen back (NT) ---- */

/* Whether line[0..len) holds word, ignoring case. */
static BOOL LineHas(const char *line, int len, const char *word)
{
    int n = lstrlenA(word), i, j;
    for (i = 0; i + n <= len; i++) {
        for (j = 0; j < n; j++) {
            char a = line[i + j], b = word[j];
            if (a >= 'A' && a <= 'Z') a += 32;
            if (b >= 'A' && b <= 'Z') b += 32;
            if (a != b) break;
        }
        if (j == n) return TRUE;
    }
    return FALSE;
}

/* Where word starts in line[0..len) (ignoring case), or -1. */
static int LineFind(const char *line, int len, const char *word)
{
    int i;
    for (i = 0; i < len; i++)
        if (LineHas(line + i, lstrlenA(word), word)) return i;
    return -1;
}

/*
 * Tools 11 to 14 added /noguiboot to every Windows entry in boot.ini (NT 4.0 / 2000), keeping the old file as
 * boot.ini.virarth, because under WHPX the 16-colour VGA boot screen took minutes. Virarth's QEMU now runs the
 * drawing code in bursts (virarth-whpx-vga-burst.patch) and the logo costs about 2 s: the switch is taken out of
 * the Windows entries again and the backup removed, unless the backup shows it was there before Tools.
 * Returns TRUE if boot.ini was changed.
 */
static BOOL GuiBootBack(void)
{
    char path[MAX_PATH], backup[MAX_PATH + 8], *in, *out;
    HANDLE h;
    DWORD size, got, attr;
    int i, j, o = 0, start, end, inOs = 0, changed = 0;

    if (!GetEnvironmentVariableA("SystemDrive", path, 4)) lstrcpyA(path, "C:");
    lstrcatA(path, "\\boot.ini");
    lstrcpyA(backup, path);
    lstrcatA(backup, ".virarth");
    attr = GetFileAttributesA(path);
    if (attr == INVALID_FILE_ATTRIBUTES) return FALSE;
    /* a /noguiboot already in the original (the user's own) stays */
    h = CreateFileA(backup, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (h != INVALID_HANDLE_VALUE) {
        size = GetFileSize(h, NULL);
        if (size == INVALID_FILE_SIZE || size > 65536) { CloseHandle(h); return FALSE; }
        in = (char *)HeapAlloc(GetProcessHeap(), 0, size + 1);
        if (!in || !ReadFile(h, in, size, &got, NULL) || got != size) { CloseHandle(h); return FALSE; }
        CloseHandle(h);
        i = LineFind(in, (int)size, "/noguiboot");
        HeapFree(GetProcessHeap(), 0, in);
        if (i >= 0) return FALSE;
    }
    h = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (h == INVALID_HANDLE_VALUE) return FALSE;
    size = GetFileSize(h, NULL);
    if (size == INVALID_FILE_SIZE || size > 65536) { CloseHandle(h); return FALSE; }
    in = (char *)HeapAlloc(GetProcessHeap(), 0, size + 1);
    out = (char *)HeapAlloc(GetProcessHeap(), 0, size * 2 + 256);
    if (!in || !out || !ReadFile(h, in, size, &got, NULL) || got != size) {
        CloseHandle(h);
        return FALSE;
    }
    CloseHandle(h);
    in[size] = 0;

    for (start = 0; start < (int)size; start = end) {
        int len, s = start;
        for (end = start; end < (int)size && in[end] != '\n'; end++) {}
        len = end - start;
        if (len && in[start + len - 1] == '\r') len--;
        if (end < (int)size) end++;                       /* past the '\n' */
        while (s < start + len && (in[s] == ' ' || in[s] == '\t')) s++;
        if (in[s] == '[') inOs = LineHas(in + s, len - (s - start), "[operating systems]");
        i = inOs && in[s] != '[' && in[s] != ';' ? LineFind(in + start, len, " /noguiboot") : -1;
        if (i >= 0) {                                     /* the line without " /noguiboot" (11 characters) */
            for (j = 0; j < len; j++)
                if (j < i || j >= i + 11) out[o++] = in[start + j];
            changed = 1;
        } else {
            for (j = 0; j < len; j++) out[o++] = in[start + j];
        }
        if (end > start + len) { out[o++] = '\r'; out[o++] = '\n'; }
    }
    if (changed) {
        SetFileAttributesA(path, FILE_ATTRIBUTE_NORMAL);
        h = CreateFileA(path, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
        if (h != INVALID_HANDLE_VALUE) {
            WriteFile(h, out, (DWORD)o, &got, NULL);
            CloseHandle(h);
        } else changed = 0;
        SetFileAttributesA(path, attr);
    }
    if (changed) DeleteFileA(backup);
    HeapFree(GetProcessHeap(), 0, in);
    HeapFree(GetProcessHeap(), 0, out);
    return changed != 0;
}

/* ---- PCI bus (Windows 98 / Me on QEMU) ----
   SeaBIOS's Plug and Play BIOS answers only one of the calls Windows makes. Windows 98 then marks the
   "Plug and Play BIOS" device with code 24 and never creates the PCI bus under it: no PCI devices at all (no
   network card, the Sound Blaster 16 without resources, no VGA std driver). The cure is what Device Manager does
   when you update that device's driver to "PCI bus" (MACHINE.INF, PCI_DRV): the driver key's DevLoader becomes
   pci.vxd. Windows then finds the PCI devices at the next start and installs them, reading its files from the
   source folder. Not the CD: while the IDE controller is being replaced, the CD can't be read (the network card
   comes after it). So the CD's .CABs that hold the files those devices need (PCI_FILES), about 20 MB of 120, are
   copied into WINDOWS\VIRARTH\PCIFILES first, and removed when every PCI device is installed. */

static const char PNPBIOS_KEY[] = "Enum\\Root\\*PNP0C00\\0000";
static const char SETUP_KEY[] = "Software\\Microsoft\\Windows\\CurrentVersion\\Setup";

static BOOL KeyExists(const char *name)
{
    HKEY key;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, name, 0, KEY_READ, &key) != ERROR_SUCCESS) return FALSE;
    RegCloseKey(key);
    return TRUE;
}

static BOOL ReadString(const char *keyName, const char *value, char *out, DWORD size)
{
    HKEY key;
    DWORD type;
    LONG r;
    out[0] = 0;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, keyName, 0, KEY_READ, &key) != ERROR_SUCCESS) return FALSE;
    r = RegQueryValueExA(key, value, NULL, &type, (BYTE *)out, &size);
    RegCloseKey(key);
    return r == ERROR_SUCCESS && type == REG_SZ;
}

/* The PnP BIOS device's driver key (Services\Class\System\NNNN) when it still uses bios.vxd and Windows has no PCI
   bus; FALSE when there is nothing to do (NT, ACPI, a PCI bus already, or a real PnP BIOS that works). */
static BOOL PciBusMissing(char *classKey)
{
    char driver[64], loader[32];
    if (IsNT() || KeyExists("Enum\\PCI") || KeyExists("Enum\\ACPI")) return FALSE;
    if (!ReadString(PNPBIOS_KEY, "Driver", driver, sizeof driver) || !driver[0]) return FALSE;
    lstrcpyA(classKey, "System\\CurrentControlSet\\Services\\Class\\");
    lstrcatA(classKey, driver);
    /* Windows 98 loads the PnP BIOS enumerator from bios.vxd, Windows 95 has it built into VMM32 (*bios). */
    return ReadString(classKey, "DevLoader", loader, sizeof loader)
           && (lstrcmpiA(loader, "bios.vxd") == 0 || lstrcmpiA(loader, "*bios") == 0);
}

static BOOL HasSetupFiles(const char *dir)
{
    char path[MAX_PATH + 16];
    lstrcpyA(path, dir);
    if (path[0] && path[lstrlenA(path) - 1] != '\\') lstrcatA(path, "\\");
    lstrcatA(path, "PRECOPY1.CAB");
    return GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES;
}

/* The folder with Windows' setup files (*.CAB): where Windows was installed from, or \WIN98 (\WIN95) on a CD. */
static BOOL FindSetupFiles(char *dir)
{
    char root[] = "D:\\";
    if (ReadString(SETUP_KEY, "SourcePath", dir, MAX_PATH) && HasSetupFiles(dir)) return TRUE;
    for (; root[0] <= 'Z'; root[0]++) {
        if (GetDriveTypeA(root) != DRIVE_CDROM) continue;
        lstrcpyA(dir, root);
        lstrcatA(dir, "WIN98");
        if (HasSetupFiles(dir)) return TRUE;
        lstrcpyA(dir, root);
        lstrcatA(dir, "WIN9X");
        if (HasSetupFiles(dir)) return TRUE;
        lstrcpyA(dir, root);
        lstrcatA(dir, "WIN95");
        if (HasSetupFiles(dir)) return TRUE;
    }
    return FALSE;
}

static HWND g_status;

static void ShowStatus(const char *text)
{
    MSG msg;
    if (!g_status) {
        g_status = CreateWindowExA(WS_EX_TOPMOST | WS_EX_DLGMODALFRAME, "STATIC", "", WS_POPUP | WS_VISIBLE | SS_CENTER,
                                   GetSystemMetrics(SM_CXSCREEN) / 2 - 200, GetSystemMetrics(SM_CYSCREEN) / 2 - 30,
                                   400, 60, NULL, NULL, GetModuleHandleA(NULL), NULL);
        SendMessageA(g_status, WM_SETFONT, (WPARAM)GetStockObject(DEFAULT_GUI_FONT), 0);
    }
    SetWindowTextA(g_status, text);
    UpdateWindow(g_status);
    while (PeekMessageA(&msg, NULL, 0, 0, PM_REMOVE)) DispatchMessageA(&msg);
}

static void HideStatus(void)
{
    if (g_status) DestroyWindow(g_status);
    g_status = NULL;
}

/* The files Windows 98 reads from its CD while it installs the PCI devices: the bus and bridges (MACHINE*.INF), the
   IDE controller (MSHDC.INF), the display and monitor (MSDISP.INF, MONITOR.INF), and the network card (NETAMD.INF,
   PCIpcnet.ndi) with what Windows sets up again for it: NDIS (NET.INF NET_NDIS2.add, NET_NOTPRIMARY.add,
   NET_ANYNET.Add) and the protocols, clients and services it may be bound to (MSTCP, NetBEUI, IPX, the Microsoft
   and NetWare clients, file sharing, Internet Connection Sharing), with each INF's catalog. Found by following
   CopyFiles/Needs/Ndi\Install in those INFs (146 files, about 6 MB, in 15 of the CD's .CABs). */
static const char PCI_FILES[] =
    "monitor.inf monitor2.inf monitor3.inf monitor4.inf monitor5.inf monitor6.inf monitor7.inf monitor8.inf "
    "monitor9.inf monitr10.inf monitr11.inf icshare.cat icsharep.cat machine.cat machine2.cat monitor.cat "
    "msdisp.cat mshdc.cat net.cat netamd.cat netcli.cat netservr.cat nettrans.cat compaq.drv lmouse.drv "
    "power.drv supervga.drv wd.drv cpqae05.exe cpqae06.exe cpqmode.ini cpqmon.ini pcimp.pci acpi.sys apmbatt.sys "
    "battc.sys cmbatt.sys compbatt.sys ec.sys update.sys wmiacpi.sys wmilib.sys bios.vxd compaq.vxd eisa.vxd "
    "isapnp.vxd lmouse.vxd pci.vxd vpowerd.vxd wd.vxd networks protocol services vdhcp.386 vip.386 vnbt.386 "
    "vtcp.386 vtdi.386 vudp.386 net.932 neth.932 winpopup.cnt choosusr.dll dhcpcsvc.dll icmp.dll inetmib1.dll "
    "ipcfgdll.dll iphlpapi.dll msab32.dll msnet32.dll msnp32.dll mspp32.dll msshrui.dll nw16.dll nwab32.dll "
    "nwapi32.dll nwnet32.dll nwnp32.dll nwpp32.dll pmspl.dll rpcltc1.dll rpcltc5.dll rpclts5.dll sapnsp.dll "
    "secur32.dll snmpapi.dll svrapi.dll vlb32.dll pcntnd.dos protman.dos arp.exe ftp.exe ipconfig.exe "
    "lmscript.exe locproxy.exe locprxy2.exe nbtstat.exe net.exe netstat.exe nwlscon.exe nwlsproc.exe ping.exe "
    "protman.exe route.exe telnet.exe tracert.exe winipcfg.exe winpopup.exe telnet.hlp winpopup.hlp net.msg "
    "neth.msg lmscript.pif hosts.sam lmhosts.sam ndishlp.sys ndiswmi.sys pcntn4m.sys dfs.vxd filesec.vxd "
    "mssp.vxd ndis.vxd ndis2sup.vxd netbeui.vxd nscl.vxd nwlink.vxd nwredir.vxd nwsp.vxd vnetbios.vxd "
    "vnetsup.vxd vredir.vxd vserver.vxd framebuf.dll sxciext.dll framebuf.drv mga.drv xga.drv mga.vxd oak.vxd "
    "video7.vxd xga.vxd vgafull.3gr system.drv vga.drv vdd.vxd vflatd.vxd "
    /* Windows 95 only: its PCnet driver and what its TCP/IP adds (NETAMD.INF, NETTRANS.INF MSTCP.Install) */
    "pcntn3.vxd afvxd.vxd wshtcp.vxd rpcltc3.dll rpclts3.dll ";


#define MAX_CABS 64

/* The .CAB on the Windows CD that holds name, from LAYOUT*.INF: "name=disk,..." under [SourceDisksFiles] and
   "disk=\"label\",CABNAME,..." under [SourceDisksNames]. FALSE when this Windows has no such file. */
static BOOL CabOf(const char *name, char *cab)
{
    static const char *const layouts[] = { "LAYOUT.INF", "LAYOUT1.INF", "LAYOUT2.INF" };
    char layout[MAX_PATH], buf[128], disk[8], *s;
    int j, k;
    for (k = 0; k < 3; k++) {
        GetWindowsDirectoryA(layout, MAX_PATH);
        lstrcatA(layout, "\\INF\\");
        lstrcatA(layout, layouts[k]);
        if (!GetPrivateProfileStringA("SourceDisksFiles", name, "", buf, sizeof buf, layout)) continue;
        for (j = 0; buf[j] >= '0' && buf[j] <= '9' && j < 7; j++) disk[j] = buf[j];
        disk[j] = 0;
        if (!GetPrivateProfileStringA("SourceDisksNames", disk, "", buf, sizeof buf, layout)) continue;
        for (s = buf; *s && *s != ','; s++) if (*s == '"') { s++; while (*s && *s != '"') s++; if (!*s) break; }
        if (*s != ',') continue;
        for (s++; *s == ' ' || *s == '"'; s++) ;
        for (j = 0; s[j] && s[j] != ',' && s[j] != '"' && s[j] != ' ' && j < 15; j++) cab[j] = s[j];
        cab[j] = 0;
        return cab[0] != 0;
    }
    return FALSE;
}

static BOOL Listed(const char *list, const char *name)   /* list: names separated (and ended) by spaces */
{
    int n = lstrlenA(name), i;
    const char *p;
    for (p = list; *p; ) {
        for (i = 0; i < n && p[i] && (p[i] | 0x20) == (name[i] | 0x20); i++) ;
        if (i == n && p[i] == ' ') return TRUE;
        while (*p && *p != ' ') p++;
        while (*p == ' ') p++;
    }
    return FALSE;
}

/* A file that a .CAB holds only the start of goes on in the next one (its CFFILE folder index says so): when it's
   one of PCI_FILES, the next .CAB (named in the header) is needed too. Writes its name into next, or "". */
static void NextCabNeeded(const char *path, char *next)
{
    static BYTE b[32768];
    HANDLE h;
    DWORD n = 0, off, flags, files, i, folder;
    char *name;

    next[0] = 0;
    h = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (h == INVALID_HANDLE_VALUE) return;
    ReadFile(h, b, sizeof b, &n, NULL);
    CloseHandle(h);
    if (n < 0x24 || b[0] != 'M' || b[1] != 'S' || b[2] != 'C' || b[3] != 'F') return;
    flags = b[0x1E] | b[0x1F] << 8;
    if (!(flags & 2)) return;                            /* the last cabinet */
    off = 0x24;
    if (flags & 4) off += 4 + (b[0x24] | b[0x25] << 8);  /* reserved area */
    if (flags & 1) {                                     /* skip szCabinetPrev, szDiskPrev */
        for (i = 0; i < 2; i++) { while (off < n && b[off]) off++; off++; }
    }
    if (off >= n) return;
    name = (char *)b + off;                              /* szCabinetNext */
    files = b[0x1C] | b[0x1D] << 8;
    off = b[0x10] | b[0x11] << 8 | b[0x12] << 16 | (DWORD)b[0x13] << 24;   /* coffFiles */
    for (i = 0; i < files && off + 16 < n; i++) {
        folder = b[off + 8] | b[off + 9] << 8;
        if ((folder == 0xFFFE || folder == 0xFFFF) && Listed(PCI_FILES, (char *)b + off + 16)) {
            lstrcpynA(next, name, 16);
            return;
        }
        off += 16;
        while (off < n && b[off]) off++;
        off++;
    }
}

/* Copies the .CABs of the Windows CD (from: its WIN98 folder) that hold PCI_FILES into to
   (WINDOWS\<INSTALL_DIR>\PCIFILES), about 20 MB of the CD's 120. Windows' setup finds the files in them from
   LAYOUT*.INF as it does on the CD. (Taking just the files out is far slower: setup unpacks the LZX .CABs file
   by file.) Returns the number of .CABs copied, 0 when one could not be. */
static int StagePciFiles(const char *from, const char *to)
{
    static char cabs[MAX_CABS][16];
    char name[16], cab[16], src[MAX_PATH * 2], dst[MAX_PATH * 2], text[160];
    const char *p;
    int ncabs = 0, i, j;

    for (p = PCI_FILES; *p; ) {
        for (j = 0; *p && *p != ' ' && j < 15; ) name[j++] = *p++;
        name[j] = 0;
        while (*p == ' ') p++;
        if (!CabOf(name, cab)) continue;                 /* another language's Windows may not have it */
        for (j = 0; j < ncabs && lstrcmpiA(cabs[j], cab) != 0; j++) ;
        if (j == ncabs && ncabs < MAX_CABS) lstrcpyA(cabs[ncabs++], cab);
    }
    for (i = 0; i < ncabs; i++) {                        /* grows as continuations are found */
        wsprintfA(src, "%s\\%s", from, cabs[i]);
        NextCabNeeded(src, cab);
        if (!cab[0]) continue;
        for (j = 0; j < ncabs && lstrcmpiA(cabs[j], cab) != 0; j++) ;
        if (j == ncabs && ncabs < MAX_CABS) lstrcpyA(cabs[ncabs++], cab);
    }

    CreateDirectoryA(to, NULL);
    for (i = 0; i < ncabs; i++) {
        wsprintfA(text, "\nCopying the Windows files the PCI devices need (%d of %d): %s", i + 1, ncabs, cabs[i]);
        ShowStatus(text);
        wsprintfA(src, "%s\\%s", from, cabs[i]);
        wsprintfA(dst, "%s\\%s", to, cabs[i]);
        if (!CopyReplacing(src, dst, 1)) { ncabs = 0; break; }
    }
    HideStatus();
    return ncabs;
}
/* Once Windows has installed every PCI device (each has a driver), the staged files go and Windows looks for its
   files where it did before (the CD). Runs at every agent start until then. */
static void CleanPciFiles(void)
{
    char dir[MAX_PATH], old[MAX_PATH], path[MAX_PATH * 2], dev[96], inst[96], drv[64];
    HKEY key, pci, d;
    DWORD i, j;
    WIN32_FIND_DATAA f;
    HANDLE h;

    if (!ReadString(OPT_KEY, "PciFiles", dir, sizeof dir) || !dir[0]) return;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, "Enum\\PCI", 0, KEY_READ, &pci) != ERROR_SUCCESS) return;
    for (i = 0; RegEnumKeyA(pci, i, dev, sizeof dev) == ERROR_SUCCESS; i++) {
        if (RegOpenKeyExA(pci, dev, 0, KEY_READ, &d) != ERROR_SUCCESS) continue;
        for (j = 0; RegEnumKeyA(d, j, inst, sizeof inst) == ERROR_SUCCESS; j++) {
            wsprintfA(path, "Enum\\PCI\\%s\\%s", dev, inst);
            if (!ReadString(path, "Driver", drv, sizeof drv) || !drv[0]) {   /* not installed yet */
                RegCloseKey(d);
                RegCloseKey(pci);
                return;
            }
        }
        RegCloseKey(d);
    }
    RegCloseKey(pci);

    wsprintfA(path, "%s\\*.*", dir);
    h = FindFirstFileA(path, &f);
    if (h != INVALID_HANDLE_VALUE) {
        do {
            if (f.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
            wsprintfA(path, "%s\\%s", dir, f.cFileName);
            DeleteFileA(path);
        } while (FindNextFileA(h, &f));
        FindClose(h);
    }
    RemoveDirectoryA(dir);
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        if (ReadString(OPT_KEY, "PciSource", old, sizeof old) && old[0]) {
            HKEY setup;
            if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, SETUP_KEY, 0, KEY_WRITE, &setup) == ERROR_SUCCESS) {
                RegSetValueExA(setup, "SourcePath", 0, REG_SZ, (const BYTE *)old, lstrlenA(old) + 1);
                RegCloseKey(setup);
            }
        }
        RegDeleteValueA(key, "PciFiles");
        RegDeleteValueA(key, "PciSource");
        RegCloseKey(key);
    }
}

static BOOL RunAndWait(char *cmd)
{
    STARTUPINFOA si;
    PROCESS_INFORMATION pi;
    MSG msg;
    memset(&si, 0, sizeof si);
    si.cb = sizeof si;
    if (!CreateProcessA(NULL, cmd, NULL, NULL, FALSE, 0, NULL, NULL, &si, &pi)) return FALSE;
    while (MsgWaitForMultipleObjects(1, &pi.hProcess, FALSE, INFINITE, QS_ALLINPUT) != WAIT_OBJECT_0)
        while (PeekMessageA(&msg, NULL, 0, 0, PM_REMOVE)) DispatchMessageA(&msg);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return TRUE;
}

static void SetString(HKEY key, const char *name, const char *value)
{
    RegSetValueExA(key, name, 0, REG_SZ, (const BYTE *)value, lstrlenA(value) + 1);
}

/* Without a PCI bus, Windows setup found the VGA by probing and recorded it under Enum\Root (*PNP09xx, e.g.
   "Cirrus Logic"). Once the PCI bus is there the same card shows up again as a PCI device, and the two fight over
   the VGA ports (code 12). The probed one goes, as Device Manager's Remove does; Windows installs the PCI one. */
static void RemoveLegacyDisplays(void)
{
    HKEY root, dev;
    char name[64], inst[16], path[128], cls[32];
    DWORD i, j;

    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, "Enum\\Root", 0, KEY_READ, &root) != ERROR_SUCCESS) return;
    for (i = 0; RegEnumKeyA(root, i, name, sizeof name) == ERROR_SUCCESS; i++) {
        if (!StartsWith(name, "*PNP09")) continue;
        if (RegOpenKeyExA(root, name, 0, KEY_READ, &dev) != ERROR_SUCCESS) continue;
        for (j = 0; RegEnumKeyA(dev, j, inst, sizeof inst) == ERROR_SUCCESS; ) {
            wsprintfA(path, "Enum\\Root\\%s\\%s", name, inst);
            if (ReadString(path, "Class", cls, sizeof cls) && lstrcmpiA(cls, "Display") == 0
                && RegDeleteKeyA(dev, inst) == ERROR_SUCCESS)
                continue;                                /* the next one is now at index j */
            j++;
        }
        RegCloseKey(dev);
    }
    RegCloseKey(root);
}

/* Returns 1 when the PCI bus was installed (Windows must restart), 0 when not needed or skipped, -1 on failure
   (msg then says why). */
static int InstallPciBus(char *msg)
{
    static const BYTE zero[4] = { 0, 0, 0, 0 }, configFlags[4] = { 0, 2, 0, 0 };
    char classKey[96], dir[MAX_PATH], src[MAX_PATH], stage[MAX_PATH], path[MAX_PATH], desc[64], cmd[MAX_PATH + 64];
    HKEY key;
    BOOL staged;

    if (!PciBusMissing(classKey)) return 0;
    if (MessageBoxA(NULL, "Windows does not see this VM's PCI bus (QEMU's Plug and Play BIOS is incomplete): "
                    "there is no network card, the sound card has no resources and the display driver can't "
                    "be installed.\n\nVirarth Tools can install the PCI bus now. It needs the Windows CD: in "
                    "Virarth, put the Windows CD in the VM's CD drive in place of the Virarth Tools CD, then "
                    "press OK. The files Windows needs for the new devices (about 20 MB) are copied from it to "
                    "the hard disk, and removed once the devices are installed.",
                    "Virarth Tools", MB_OKCANCEL | MB_ICONQUESTION) != IDOK)
        return 0;
    while (!FindSetupFiles(dir)) {
        if (MessageBoxA(NULL, "The Windows setup files (WIN98\\ or WIN95\\PRECOPY1.CAB) were not found. Put the Windows CD "
                        "in the VM's CD drive and press Retry.", "Virarth Tools",
                        MB_RETRYCANCEL | MB_ICONWARNING) != IDRETRY) {
            lstrcpyA(msg, "The PCI bus was not installed (no Windows CD). Open the Virarth Tools CD again to retry.");
            return -1;
        }
    }
    if (dir[lstrlenA(dir) - 1] == '\\') dir[lstrlenA(dir) - 1] = 0;

    /* While Windows replaces the IDE controller it can't read the CD, so the files it needs then are copied to the
       hard disk first (CleanPciFiles removes them when every PCI device is installed). If none could be copied,
       Windows reads the CD, and may ask for it again. */
    PathInstall("PCIFILES", stage);
    staged = StagePciFiles(dir, stage);
    if (staged) {
        if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS
            || RegCreateKeyA(HKEY_LOCAL_MACHINE, OPT_KEY, &key) == ERROR_SUCCESS) {
            SetString(key, "PciFiles", stage);
            lstrcpyA(src, dir);
            lstrcatA(src, "\\");
            SetString(key, "PciSource", src);           /* where Windows looks once they are gone: the CD */
            RegCloseKey(key);
        }
        lstrcpyA(src, stage);
    } else
        lstrcpyA(src, dir);
    lstrcatA(src, "\\");
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, SETUP_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        SetString(key, "SourcePath", src);               /* where Windows looks for its files from now on */
        RegCloseKey(key);
    }

    /* Windows' own section: copies PCI.VXD and PCIMP.PCI and writes its settings under Services\VxD\PCI. */
    ShowStatus("\nInstalling the PCI bus...");
    lstrcpyA(cmd, "rundll.exe setupx.dll,InstallHinfSection PCI_DRV 0 MACHINE.INF");
    RunAndWait(cmd);
    HideStatus();
    PathSystem("PCI.VXD", path);
    if (GetFileAttributesA(path) == INVALID_FILE_ATTRIBUTES) {
        lstrcpyA(msg, "The PCI bus was not installed: Windows could not copy PCI.VXD from its setup files.");
        return -1;
    }

    /* What Device Manager writes when the device's driver is changed to "PCI bus". */
    GetWindowsDirectoryA(path, MAX_PATH);
    lstrcatA(path, "\\INF\\MACHINE.INF");
    GetPrivateProfileStringA("Strings", "*pnp0a03.DeviceDesc", "PCI bus", desc, sizeof desc, path);
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, classKey, 0, KEY_WRITE, &key) != ERROR_SUCCESS) {
        lstrcpyA(msg, "The PCI bus was not installed: the device's registry key could not be opened.");
        return -1;
    }
    SetString(key, "DevLoader", "pci.vxd");
    SetString(key, "EnumPropPages", "sysclass.dll,PCIEnumPropPages");
    SetString(key, "InfSection", "PCI_DRV");
    SetString(key, "DriverDesc", desc);
    SetString(key, "MatchingDeviceId", "*PNP0A03");
    RegSetValueExA(key, "PCIDevice", 0, REG_BINARY, zero, sizeof zero);
    RegCloseKey(key);
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, PNPBIOS_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        SetString(key, "DeviceDesc", desc);
        RegSetValueExA(key, "ConfigFlags", 0, REG_BINARY, configFlags, sizeof configFlags);
        RegCloseKey(key);
    }
    RemoveLegacyDisplays();
    lstrcpyA(msg, "The PCI bus is installed. When Windows restarts it finds the PCI devices (network card, display, "
                  "IDE controller...) and installs them: answer its questions, and restart when it asks.");
    if (!staged)
        lstrcatA(msg, " Leave the Windows CD in the drive until then.");
    return 1;
}

/* ---- TCP/IP (Windows 95) ----
   The shared folder is \\10.0.2.2\<VM> over NetBIOS on TCP/IP. Windows 95 doesn't install TCP/IP: its setup puts
   the Dial-Up Adapter in with IPX/SPX and NetBEUI, and the network card the PCI bus brings later gets those. So once
   the card is installed, the agent adds TCP/IP to it as the Network control panel does (Add, Protocol, Microsoft,
   TCP/IP), from a registry export of that on Windows 95 (2026-12-03): the files of NETTRANS.INF MSTCP.Install
   (setupx, from the staged .CABs or the CD), the driver key Class\NetTrans\NNNN (MSTCP.ndi.reg, MSTCP.AddReg), the
   instance Enum\Network\MSTCP\0000 bound to the card and to a new instance of the Microsoft client (VREDIR), and
   the Winsock / RPC settings. The 16-bit NETDI.DLL that does this in the control panel has no API to call. */

static const char TCPIP_INF[] =
    "[Version]\r\nsignature=\"$CHICAGO$\"\r\nLayoutFile=layout.inf\r\n\r\n"
    "[VirarthTcpIp]\r\nCopyFiles=MSTCP.CopyFiles.sys\r\n\r\n"
    "[MSTCP.CopyFiles.sys]\r\nvtdi.386\r\nvip.386\r\nvtcp.386\r\nvdhcp.386\r\nvnbt.386\r\nicmp.dll\r\nafvxd.vxd\r\n"
    "wshtcp.vxd\r\nrpcltc3.dll\r\nrpclts3.dll\r\n\r\n"
    "[DestinationDirs]\r\nMSTCP.CopyFiles.sys=11\r\n";

static HKEY CreateKey(const char *name)
{
    HKEY key;
    return RegCreateKeyA(HKEY_LOCAL_MACHINE, name, &key) == ERROR_SUCCESS ? key : NULL;
}

static void PutString(const char *keyName, const char *name, const char *value)
{
    HKEY key = CreateKey(keyName);
    if (!key) return;
    SetString(key, name, value);
    RegCloseKey(key);
}

static void PutBinary(const char *keyName, const char *name, const BYTE *value, DWORD n)
{
    HKEY key = CreateKey(keyName);
    if (!key) return;
    RegSetValueExA(key, name, 0, REG_BINARY, value, n);
    RegCloseKey(key);
}

/* The installed network card on the PCI bus: its Enum key (Enum\PCI\...\...), with a driver of class Net. */
static BOOL FindPciNetCard(char *path)
{
    HKEY pci, d;
    char dev[96], inst[96], cls[16], drv[64];
    DWORD i, j;
    BOOL found = FALSE;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, "Enum\\PCI", 0, KEY_READ, &pci) != ERROR_SUCCESS) return FALSE;
    for (i = 0; !found && RegEnumKeyA(pci, i, dev, sizeof dev) == ERROR_SUCCESS; i++) {
        if (RegOpenKeyExA(pci, dev, 0, KEY_READ, &d) != ERROR_SUCCESS) continue;
        for (j = 0; !found && RegEnumKeyA(d, j, inst, sizeof inst) == ERROR_SUCCESS; j++) {
            wsprintfA(path, "Enum\\PCI\\%s\\%s", dev, inst);
            found = ReadString(path, "Class", cls, sizeof cls) && lstrcmpiA(cls, "Net") == 0
                    && ReadString(path, "Driver", drv, sizeof drv) && drv[0];
        }
        RegCloseKey(d);
    }
    RegCloseKey(pci);
    return found;
}

/* The first NNNN under keyName that doesn't exist yet (above every one that does). */
static int FreeIndex(const char *keyName)
{
    HKEY key;
    char sub[16];
    DWORD i;
    int n, next = 0;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, keyName, 0, KEY_READ, &key) != ERROR_SUCCESS) return 0;
    for (i = 0; RegEnumKeyA(key, i, sub, sizeof sub) == ERROR_SUCCESS; i++) {
        const char *p = sub;
        n = ParseInt(&p);
        if (!*p && n >= next) next = n + 1;
    }
    RegCloseKey(key);
    return next;
}

/* Returns 1 when TCP/IP was installed (Windows must restart), 0 when not needed, -1 when its files could not be
   copied. */
static int InstallTcpIp(void)
{
    static const BYTE flags[4] = { 0x10, 0, 0, 0 }, sockLen[4] = { 0x10, 0, 0, 0 }, ndisMajor = 3, ndisMinor = 0x0A,
                      local[4] = { 0xF3, 1, 0, 0 }, hosts[4] = { 0xF4, 1, 0, 0 }, dns[4] = { 0xD0, 7, 0, 0 },
                      netbt[4] = { 0xD1, 7, 0, 0 }, spClass[4] = { 8, 0, 0, 0 };
    char card[192], path[MAX_PATH * 2], cls[96], key[128], vredir[64], clientDrv[64], desc[96], text[160], inf[MAX_PATH];
    HANDLE h;
    DWORD n;
    int trans, client;

    if (!IsWin95() || KeyExists("Enum\\Network\\MSTCP") || !FindPciNetCard(card)) return 0;
    if (!ReadString("Enum\\Network\\VREDIR\\0000", "Driver", clientDrv, sizeof clientDrv) || !clientDrv[0])
        return 0;                                        /* no Microsoft client: nothing to share with */

    /* The files of NETTRANS.INF MSTCP.CopyFiles.sys (wsock and winsock are Windows 95's own already). Not the
       programs of MSTCP.CopyFiles.win (ping, ftp...): the share doesn't need them, and setupx stopped on ping.exe
       with a "setup file (CAB) error" when it read the staged .CABs (2026-12-03). setupx shows its own progress, so
       no status window (it was on top of setupx's questions). */
    PathInstall("VIRTCP.INF", inf);
    h = CreateFileA(inf, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h != INVALID_HANDLE_VALUE) {
        WriteFile(h, TCPIP_INF, sizeof TCPIP_INF - 1, &n, NULL);
        CloseHandle(h);
    }
    wsprintfA(path, "rundll.exe setupx.dll,InstallHinfSection VirarthTcpIp 4 %s", inf);
    RunAndWait(path);
    DeleteFileA(inf);
    PathSystem("VTCP.386", path);
    if (GetFileAttributesA(path) == INVALID_FILE_ATTRIBUTES) return -1;

    /* The driver key (NETTRANS.INF MSTCP.ndi.reg and MSTCP.AddReg's HKR). */
    trans = FreeIndex("System\\CurrentControlSet\\Services\\Class\\NetTrans");
    wsprintfA(cls, "System\\CurrentControlSet\\Services\\Class\\NetTrans\\%04d", trans);
    PutString(cls, "DriverDesc", "TCP/IP");
    PutString(cls, "IPAddress", "0.0.0.0");
    PutString(cls, "IPMask", "0.0.0.0");
    PutString(cls, "DeviceVxDs", "vtdi.386,vip.386,vtcp.386,vdhcp.386,vnbt.386");
    PutString(cls, "InstallVnbt", "0");
    PutString(cls, "InfPath", "NETTRANS.INF");
    PutString(cls, "DevLoader", "*ndis");
    wsprintfA(key, "%s\\Ndi", cls);
    PutString(key, "DeviceID", "MSTCP");
    PutString(key, "MaxInstance", "8");
    PutString(key, "NdiInstaller", "mstcp.dll,TcpNdiProc");
    PutString(key, "InstallInf", "");
    PutString(key, "InfSection", "MSTCP.ndi");
    GetWindowsDirectoryA(path, MAX_PATH);
    lstrcatA(path, "\\INF\\NETTRANS.INF");
    if (GetPrivateProfileStringA("Strings", "MSTCP_HELP", "", text, sizeof text, path))
        PutString(key, "HelpText", text);
    wsprintfA(key, "%s\\Ndi\\Install", cls);
    PutString(key, "", "MSTCP.Install");
    wsprintfA(key, "%s\\Ndi\\Remove", cls);
    PutString(key, "", "MSTCP.Remove");
    wsprintfA(key, "%s\\Ndi\\Interfaces", cls);
    PutString(key, "DefUpper", "netbios,tdi,winsock");
    PutString(key, "DefLower", "ndis2,ndis3,odi");
    PutString(key, "UpperRange", "netbios,tdi,winsock");
    PutString(key, "LowerRange", "ndis2,ndis3,odi");
    PutString(key, "Upper", "netbios,tdi,winsock");
    PutString(key, "Lower", "ndis2,ndis3,odi");
    wsprintfA(key, "%s\\Ndi\\Params\\None", cls);
    GetPrivateProfileStringA("Strings", "PARAM_NONE", "None", text, sizeof text, path);
    PutString(key, "ParamDesc", text);
    PutString(key, "default", "");
    PutString(key, "type", "keyonly");
    PutString(key, "", "");
    wsprintfA(key, "%s\\Ndi\\RenameBase", cls);
    GetWindowsDirectoryA(path, MAX_PATH);
    lstrcatA(path, "\\winsock");
    PutString(key, "file1", path);
    GetSystemDirectoryA(path, MAX_PATH);
    lstrcatA(path, "\\winsock");
    PutString(key, "file2", path);
    GetSystemDirectoryA(path, MAX_PATH);
    lstrcatA(path, "\\win32s\\winsock");
    PutString(key, "file3", path);
    wsprintfA(key, "%s\\NDIS", cls);
    PutString(key, "LogDriverName", "MSTCP");
    PutBinary(key, "MajorNdisVersion", &ndisMajor, 1);
    PutBinary(key, "MinorNdisVersion", &ndisMinor, 1);

    /* A new instance of the Microsoft client for TCP/IP to bind to, as the control panel makes. */
    client = FreeIndex("Enum\\Network\\VREDIR");
    wsprintfA(vredir, "VREDIR\\%04d", client);
    wsprintfA(key, "Enum\\Network\\%s", vredir);
    ReadString("Enum\\Network\\VREDIR\\0000", "DeviceDesc", desc, sizeof desc);
    PutString(key, "Class", "NetClient");
    PutString(key, "Driver", clientDrv);
    PutString(key, "MasterCopy", "Enum\\Network\\VREDIR\\0000");
    PutString(key, "DeviceDesc", desc);
    PutString(key, "CompatibleIDs", "VREDIR");
    PutString(key, "Mfg", "Microsoft");
    PutBinary(key, "ConfigFlags", flags, 4);
    lstrcatA(key, "\\Bindings");
    RegCloseKey(CreateKey(key));

    /* TCP/IP itself, bound to that client and to the network card. */
    PutString("Enum\\Network\\MSTCP\\0000", "Class", "NetTrans");
    wsprintfA(text, "NetTrans\\%04d", trans);
    PutString("Enum\\Network\\MSTCP\\0000", "Driver", text);
    PutString("Enum\\Network\\MSTCP\\0000", "MasterCopy", "Enum\\Network\\MSTCP\\0000");
    PutString("Enum\\Network\\MSTCP\\0000", "DeviceDesc", "TCP/IP");
    PutString("Enum\\Network\\MSTCP\\0000", "CompatibleIDs", "MSTCP");
    PutString("Enum\\Network\\MSTCP\\0000", "Mfg", "Microsoft");
    PutBinary("Enum\\Network\\MSTCP\\0000", "ConfigFlags", flags, 4);
    PutString("Enum\\Network\\MSTCP\\0000\\Bindings", vredir, "");
    wsprintfA(key, "%s\\Bindings", card);
    PutString(key, "MSTCP\\0000", "");

    /* Winsock and RPC (MSTCP.AddReg's HKLM lines, and the LMHOSTS default of MSTCP.ndi.reg). */
    PutString("System\\CurrentControlSet\\Services\\VxD\\Winsock", "Ancillary Function Driver for Winsock", "afvxd.vxd");
    PutString("System\\CurrentControlSet\\Services\\VxD\\AFVXD", "MSTCP Helper for Winsock", "wshtcp.vxd");
    PutBinary("System\\CurrentControlSet\\Services\\VxD\\MSTCP\\Parameters\\Winsock", "MaxSockAddrLength", sockLen, 4);
    PutBinary("System\\CurrentControlSet\\Services\\VxD\\MSTCP\\Parameters\\Winsock", "MinSockAddrLength", sockLen, 4);
    PutString("System\\CurrentControlSet\\Services\\VxD\\MSTCP\\Parameters\\Winsock", "HelperDllName",
              "%windir%\\system\\wsock32.dll");
    PutString("Software\\Microsoft\\Rpc\\ClientProtocols", "ncacn_ip_tcp", "rpcltc3.dll");
    PutString("Software\\Microsoft\\Rpc\\ServerProtocols", "ncacn_ip_tcp", "rpclts3.dll");
    RegCloseKey(CreateKey("System\\CurrentControlSet\\Control\\ServiceProvider\\Order\\ExcludedProviders"));
    PutString("System\\CurrentControlSet\\Control\\ServiceProvider\\Order\\ProviderOrder", "MSTCP", "");
    PutBinary("System\\CurrentControlSet\\Services\\VxD\\MSTCP\\ServiceProvider", "LocalPriority", local, 4);
    PutBinary("System\\CurrentControlSet\\Services\\VxD\\MSTCP\\ServiceProvider", "HostsPriority", hosts, 4);
    PutBinary("System\\CurrentControlSet\\Services\\VxD\\MSTCP\\ServiceProvider", "DnsPriority", dns, 4);
    PutBinary("System\\CurrentControlSet\\Services\\VxD\\MSTCP\\ServiceProvider", "NetbtPriority", netbt, 4);
    PutBinary("System\\CurrentControlSet\\Services\\VxD\\MSTCP\\ServiceProvider", "Class", spClass, 4);
    PutString("System\\CurrentControlSet\\Services\\VxD\\MSTCP\\ServiceProvider", "ProviderPath",
              "%windir%\\system\\wsock32.dll");
    PutString("System\\CurrentControlSet\\Services\\Winsock\\Parameters", "MSTCP", "");
    PutString("System\\CurrentControlSet\\Services\\VxD\\MSTCP", "EnableDNS", "0");
    if (!ReadString("System\\CurrentControlSet\\Services\\VxD\\MSTCP", "LMHostFile", path, MAX_PATH) || !path[0]) {
        GetWindowsDirectoryA(path, MAX_PATH);
        lstrcatA(path, "\\lmhosts");
        PutString("System\\CurrentControlSet\\Services\\VxD\\MSTCP", "LMHostFile", path);
    }
    return 1;
}

/* Windows 9x's Automatic Skip Driver: when Windows hangs while it starts a device, it never starts that device
   again (code 11 in Device Manager). A VM killed while Windows boots (a hang somewhere else, or just the power
   pulled) gets its Sound Blaster 16 blamed that way and stays silent for good. Virarth's SB16 doesn't hang
   Windows, so it is let back in. Returns TRUE when it was blocked. */
static BOOL UnblockSoundBlaster(void)
{
    static const BYTE zero = 0;
    HKEY key;
    BYTE v = 0;
    DWORD n = 1;
    BOOL blocked = FALSE;
    if (IsNT() || RegOpenKeyExA(HKEY_LOCAL_MACHINE,
                                "System\\CurrentControlSet\\Control\\ASD\\Prob\\{CF2524C0-29AE-11CF-97EA-00AA0034319D}",
                                0, KEY_READ | KEY_WRITE, &key) != ERROR_SUCCESS)
        return FALSE;
    if (RegQueryValueExA(key, "ROOT\\*PNPB003\\0000", NULL, NULL, &v, &n) == ERROR_SUCCESS && v != 0) {
        RegSetValueExA(key, "ROOT\\*PNPB003\\0000", 0, REG_BINARY, &zero, 1);
        blocked = TRUE;
    }
    RegCloseKey(key);
    return blocked;
}

/* ---- setup window (VIRAGT.EXE /install) ---- */

#define ID_OPTION 100            /* + OPT_* */
#define ID_SYSTEM_D3D 110

static const char *const OPT_LABEL[OPT_COUNT] = {
    "&Mouse integration: the pointer moves in and out of the VM freely",
    "Shared &clipboard (text)",
    "Set the &clock to the host's time at every start",
    "Let the CPU &rest when Windows is idle (saves host CPU)",
};
static HWND g_setupBox[OPT_COUNT], g_setupD3DBox;
static BOOL g_setupOk, g_setupD3D;

static LRESULT CALLBACK SetupProc(HWND w, UINT msg, WPARAM wp, LPARAM lp)
{
    int i;
    switch (msg) {
    case WM_COMMAND:
        if (LOWORD(wp) == IDOK) {
            for (i = 0; i < OPT_COUNT; i++)
                if (IsWindowEnabled(g_setupBox[i]))
                    g_opt[i] = SendMessageA(g_setupBox[i], BM_GETCHECK, 0, 0) == BST_CHECKED;
            g_setupD3D = g_setupD3DBox && SendMessageA(g_setupD3DBox, BM_GETCHECK, 0, 0) == BST_CHECKED;
            g_setupOk = TRUE;
            DestroyWindow(w);
        } else if (LOWORD(wp) == IDCANCEL) {
            DestroyWindow(w);
        }
        return 0;
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcA(w, msg, wp, lp);
}

static HWND AddControl(HWND parent, const char *cls, const char *text, DWORD style, int x, int y, int cx, int cy, int id)
{
    HWND c = CreateWindowExA(0, cls, text, WS_CHILD | WS_VISIBLE | style, x, y, cx, cy, parent,
                             (HMENU)(INT_PTR)id, GetModuleHandleA(NULL), NULL);
    SendMessageA(c, WM_SETFONT, (WPARAM)GetStockObject(DEFAULT_GUI_FONT), 0);
    return c;
}

/* Lets the user choose the options (starting from the ones saved, all on the first time) and, when
   offerD3D, whether to put wine9x in SYSTEM. Returns FALSE when cancelled. */
static BOOL SetupWindow(BOOL offerD3D, BOOL d3dOn)
{
    const int width = 440, height = offerD3D ? 304 : 240;
    WNDCLASSA wc;
    RECT r;
    HWND w;
    MSG msg;
    int i, y = 12;

    memset(&wc, 0, sizeof wc);
    wc.lpfnWndProc = SetupProc;
    wc.hInstance = GetModuleHandleA(NULL);
    wc.hCursor = LoadCursorA(NULL, IDC_ARROW);
    wc.hbrBackground = (HBRUSH)(COLOR_BTNFACE + 1);
    wc.lpszClassName = "VirarthSetup";
    RegisterClassA(&wc);

    r.left = r.top = 0;
    r.right = width;
    r.bottom = height;
    AdjustWindowRectEx(&r, WS_CAPTION | WS_SYSMENU, FALSE, WS_EX_DLGMODALFRAME);
    w = CreateWindowExA(WS_EX_DLGMODALFRAME, "VirarthSetup", "Virarth Tools " TOOLS_RELEASE " Setup", WS_CAPTION | WS_SYSMENU,
                        (GetSystemMetrics(SM_CXSCREEN) - (r.right - r.left)) / 2,
                        (GetSystemMetrics(SM_CYSCREEN) - (r.bottom - r.top)) / 2,
                        r.right - r.left, r.bottom - r.top, NULL, NULL, wc.hInstance, NULL);

    AddControl(w, "STATIC", "Virarth Tools always lets the host shut Windows down, connects the shared folder "
               "and fits the screen to the window. Choose what else it does:", 0, 12, y, width - 24, 30, -1);
    y += 38;
    for (i = 0; i < OPT_COUNT; i++, y += 22) {
        g_setupBox[i] = AddControl(w, "BUTTON", OPT_LABEL[i], BS_AUTOCHECKBOX | WS_TABSTOP, 20, y, width - 32, 20,
                                   ID_OPTION + i);
        /* Idle: 9x only. Mouse: 9x through vmmouse, NT 4.0 through the host; Windows 2000 has a USB tablet. */
        if ((i == OPT_IDLE && IsNT()) || (i == OPT_MOUSE && IsNT() && LOBYTE(GetVersion()) >= 5))
            EnableWindow(g_setupBox[i], FALSE);
        else if (g_opt[i]) SendMessageA(g_setupBox[i], BM_SETCHECK, BST_CHECKED, 0);
    }
    AddControl(w, "STATIC", "You can change these later on the host: the VM's settings, Virarth Tools.",
               0, 12, y + 4, width - 24, 18, -1);
    y += 30;
    if (offerD3D) {
        g_setupD3DBox = AddControl(w, "BUTTON", "Run &DirectX 8/9 and OpenGL games on the host GPU without copying "
                                   "files (puts wine9x and qemu-3dfx's OPENGL32.DLL in the SYSTEM folder; Windows' "
                                   "own files are kept and come back when you clear this)",
                                   BS_AUTOCHECKBOX | BS_MULTILINE | WS_TABSTOP,
                                   20, y, width - 32, 60, ID_SYSTEM_D3D);
        if (d3dOn) SendMessageA(g_setupD3DBox, BM_SETCHECK, BST_CHECKED, 0);
    }
    AddControl(w, "BUTTON", "Install", BS_DEFPUSHBUTTON | WS_TABSTOP, width - 196, height - 36, 88, 24, IDOK);
    AddControl(w, "BUTTON", "Cancel", WS_TABSTOP, width - 100, height - 36, 88, 24, IDCANCEL);

    ShowWindow(w, SW_SHOW);
    SetForegroundWindow(w);
    SetFocus(GetDlgItem(w, IDOK));
    while (GetMessageA(&msg, NULL, 0, 0) > 0) {
        if (IsDialogMessageA(w, &msg)) continue;
        TranslateMessage(&msg);
        DispatchMessageA(&msg);
    }
    return g_setupOk;
}

static int Install(void)
{
    char target[MAX_PATH], vxd[MAX_PATH], msg[1000], soundMsg[400];
    HKEY key;
    int waited, fx, d3dFailed = 0, i;
    BOOL offerD3D, firstSetup;

    soundMsg[0] = 0;
    LoadOptions();
    firstSetup = RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_READ, &key) != ERROR_SUCCESS;
    if (!firstSetup) RegCloseKey(key);
    PathHere("D3D\\WINED3D.DLL", target);
    offerD3D = !IsNT() && GetFileAttributesA(target) != INVALID_FILE_ATTRIBUTES;
    if (!SetupWindow(offerD3D, firstSetup || SystemD3DInstalled())) return 0;
    for (i = 0; i < OPT_COUNT; i++) SaveOption(OPT_NAME[i], g_opt[i]);

    PathInstall("", target);
    CreateDirectoryA(target, NULL);

    /* An agent running from the install folder holds its file. Such an agent (3 or later) keeps its
       VxD loaded when it exits, so it is safe to stop it and retry. An older agent runs from the
       Windows folder itself and unloads its VxD on exit, which can freeze the guest; it is left
       running and replaced at the next restart instead. */
    if (!CopyToInstallDir("VIRAGT.EXE", target, 1)) {
        PostMessageA(FindWindowA("VirarthAgent", NULL), WM_CLOSE, 0, 0);
        for (waited = 0; waited < 50 && FindWindowA("VirarthAgent", NULL); waited++) Sleep(100);
        if (!CopyToInstallDir("VIRAGT.EXE", target, 50)) {
            MessageBoxA(NULL, "Could not copy the agent to the Windows folder.", "Virarth Tools", MB_ICONERROR);
            return 1;
        }
    }
    /* optional: without it the agent just doesn't halt or integrate the mouse (9x only) */
    if (!IsNT()) CopyToInstallDir("VIRHLT.VXD", vxd, 50);
    if (RegCreateKeyExA(HKEY_LOCAL_MACHINE, RUN_KEY, 0, NULL, 0, KEY_WRITE, NULL, &key, NULL) == ERROR_SUCCESS) {
        RegSetValueExA(key, "VirarthAgent", 0, REG_SZ, (const BYTE *)target, lstrlenA(target) + 1);
        RegDeleteValueA(key, OLD_NAME);
        RegCloseKey(key);
    }
    fx = IsNT() ? -1 : Install3dfx();     /* the qemu-3dfx drivers here are for 9x (FXMEMMAP.VXD) */
    if (offerD3D && g_setupD3D) d3dFailed = InstallSystemD3D();
    else if (SystemD3DInstalled()) d3dFailed = RemoveSystemD3D();
    NameHost("10.0.2.2", "VIRARTH", FALSE);   /* the shared folder's host, as the host will name it */
    if (IsNT()) GuiBootBack();                 /* the boot screen back (Tools 11-14 had switched it off) */
    if (IsWin95() && FixFastCpu())
        lstrcpyA(soundMsg, "\n\nWindows 95's \"Windows protection error\" on fast CPUs is fixed (IOS, NDIS): from the "
                           "next start the VM can run at full speed.");
    if (UnblockSoundBlaster())
        lstrcatA(soundMsg, "\n\nThe Sound Blaster 16 had been switched off by Windows after a start that did not finish "
                           "(code 11). It works again after Windows restarts.");
    /* A running Kobox agent holds COM1 and may be one that can't be stopped safely: the new agent
       takes over at the next restart. */
    if (FindWindowA("VirarthAgent", NULL) || FindWindowA(OLD_NAME, NULL)) {
        lstrcpyA(msg, "Virarth Tools " TOOLS_RELEASE " installed. Restart Windows to switch to the new agent.");
    } else {
        WinExec(target, SW_HIDE);
        lstrcpyA(msg, "Virarth Tools " TOOLS_RELEASE " installed. The agent now runs at every startup.");
    }
    if (fx == 0 && offerD3D && g_setupD3D)
        lstrcatA(msg, "\n\n3D pass-through (qemu-3dfx) drivers installed: Glide, OpenGL, DirectX 8 and DirectX 9 "
                      "games work as they are. For an older DirectX game, copy all files in VIRARTH\\D3D from the "
                      "Windows folder into the game's folder.");
    else if (fx == 0)
        lstrcatA(msg, "\n\n3D pass-through (qemu-3dfx) drivers installed: Glide games work as they are. "
                      "For an OpenGL game, copy VIRARTH\\OPENGL\\OPENGL32.DLL from the Windows folder "
                      "into the game's folder. For a DirectX game, copy all files in VIRARTH\\D3D.");
    if (fx > 0 || d3dFailed)
        lstrcatA(msg, "\n\nSome 3D pass-through files were in use and could not be replaced. "
                      "Close running games and open the CD again.");
    lstrcatA(msg, soundMsg);
    MessageBoxA(NULL, msg, "Virarth Tools", fx > 0 || d3dFailed ? MB_ICONWARNING : MB_ICONINFORMATION);

    /* The PCI bus needs the Windows CD in place of this one, and Windows 9x loads a program's code from where it
       was started as it runs: the copy on the hard disk carries on. */
    if (PciBusMissing(vxd)) {
        lstrcatA(target, " /pcibus");
        WinExec(target, SW_SHOWNORMAL);
    }
    return 0;
}

/* VIRAGT.EXE /pcibus, started by the setup from the install folder. */
static int PciBusSetup(void)
{
    char msg[800];
    switch (InstallPciBus(msg)) {
    case 1:
        lstrcatA(msg, "\n\nRestart Windows now?");
        if (MessageBoxA(NULL, msg, "Virarth Tools", MB_YESNO | MB_ICONQUESTION) == IDYES) ExitWindowsEx(EWX_REBOOT, 0);
        break;
    case -1:
        MessageBoxA(NULL, msg, "Virarth Tools", MB_ICONWARNING);
        break;
    }
    return 0;
}

/* Only removes the agent from startup: stopping an older agent (2 and before) could freeze the guest. */
static int Uninstall(void)
{
    HKEY key;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, RUN_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        RegDeleteValueA(key, "VirarthAgent");
        RegDeleteValueA(key, OLD_NAME);
        RegCloseKey(key);
    }
    if (SystemD3DInstalled()) RemoveSystemD3D();    /* Windows' own D3D8/D3D9 back in SYSTEM */
    MessageBoxA(NULL, "Virarth Tools removed from startup. The agent stops when Windows restarts.",
                "Virarth Tools", MB_ICONINFORMATION);
    return 0;
}

/* ---- entry point ---- */

static int Run(void)
{
    WNDCLASSA wc;
    MSG msg;
    int tcpip;
    const char *cmd = GetCommandLineA();

    /* Skip argv[0] (possibly quoted) to find the switches. */
    if (*cmd == '"') { cmd++; while (*cmd && *cmd != '"') cmd++; if (*cmd) cmd++; }
    else while (*cmd && *cmd != ' ') cmd++;
    while (*cmd == ' ') cmd++;
    if (StartsWith(cmd, "/install")) return Install();
    if (StartsWith(cmd, "/uninstall")) return Uninstall();
    if (StartsWith(cmd, "/pcibus")) return PciBusSetup();
    CreateMutexA(NULL, TRUE, "VirarthAgent");
    if (GetLastError() == ERROR_ALREADY_EXISTS) return 0;

    InitializeCriticalSection(&g_outLock);
    LoadOptions();
    StartVxdHelpers();
    /* Before CleanPciFiles: TCP/IP's files are in the staged .CABs too. */
    tcpip = InstallTcpIp();
    if (!IsNT()) CleanPciFiles();
    g_fastCpu = FixFastCpu();

    memset(&wc, 0, sizeof wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = GetModuleHandleA(NULL);
    wc.lpszClassName = "VirarthAgent";
    RegisterClassA(&wc);
    g_wnd = CreateWindowExA(0, "VirarthAgent", "Virarth Agent", 0, 0, 0, 0, 0, NULL, NULL, wc.hInstance, NULL);
    g_nextViewer = SetClipboardViewer(g_wnd);
    if (IsNT()) SetTimer(g_wnd, TIMER_PTR, 1000, NULL);

    /* Above normal on NT: it moves the pointer, which should keep up while a program is busy. */
    StartThread(IoThread, IsNT() ? THREAD_PRIORITY_ABOVE_NORMAL : THREAD_PRIORITY_NORMAL);

    if (tcpip == 1 && MessageBoxA(NULL, "Virarth Tools installed TCP/IP for the network card, for the shared folder. "
                                  "It works after Windows restarts.\n\nRestart Windows now?", "Virarth Tools",
                                  MB_YESNO | MB_ICONQUESTION) == IDYES)
        ExitWindowsEx(EWX_REBOOT, 0);
    else if (tcpip < 0)
        MessageBoxA(NULL, "Virarth Tools could not install TCP/IP for the shared folder: Windows could not copy its "
                    "files. Put the Windows CD in the VM's CD drive and restart Windows, or add it yourself: Control "
                    "Panel, Network, Add, Protocol, Microsoft, TCP/IP.", "Virarth Tools", MB_ICONWARNING);

    while (GetMessageA(&msg, NULL, 0, 0) > 0) DispatchMessageA(&msg);
    return 0;
}

void __stdcall entry(void)
{
    ExitProcess(Run());
}
