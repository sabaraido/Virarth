/* Virarth guest agent (Windows 95 to XP): line protocol with the host over COM1.
   Built without the C runtime so it only needs APIs Windows 95 already has. */
#include <windows.h>

#define AGENT_VERSION "26"            /* internal: the host reads it from HELLO to know what this agent can do */
#define TOOLS_RELEASE "B 2.0"         /* shown to users (AgentBridge.ToolsRelease) */
#define MAX_CLIP (64 * 1024)
#define WM_AGENT_LINE (WM_APP + 1)
#define WM_AGENT_HELLO (WM_APP + 2)   /* from VIRAGT /install: say HELLO again */
#define WM_AGENT_LOGON (WM_APP + 3)   /* 9x: from the agent the Run key starts at logon (this one runs since boot) */
#define VIRHLT_IDLE 1                 /* DeviceIoControl codes, see virhlt.asm */
#define VIRHLT_BACKDOOR 2

static HANDLE g_com = INVALID_HANDLE_VALUE;
static HANDLE g_vxd = INVALID_HANDLE_VALUE;
static BOOL g_hlt, g_mouse;
static BOOL g_service;          /* 9x: started by RunServices, registered as a service process (survives logoff) */
static BOOL g_fastCpu;
static BOOL FixFastCpu(void);
static HWND g_wnd;
static HWND g_nextViewer;
static CRITICAL_SECTION g_outLock;
static char *g_out;
static DWORD g_outLen, g_outCap;

/* Kept in HKLM\Software\Virarth\Tools; names match the protocol. All on when missing. */
enum { OPT_MOUSE, OPT_CLIP, OPT_TIME, OPT_IDLE, OPT_COUNT };
static const char *const OPT_NAME[OPT_COUNT] = { "mouse", "clip", "time", "idle" };
static const char OPT_KEY[] = "Software\\Virarth\\Tools";
static BOOL g_opt[OPT_COUNT];
static BOOL IsNT(void);
static void PointerCheck(BOOL force);
static BOOL WantsStdVga(void);
static DWORD WINAPI AskPowerCycle(LPVOID unused);

/* STANDBY answers go straight from the I/O thread: the waiting window is inside WM_POWERBROADCAST. */
static HANDLE g_standbyEvent;
static char g_standbyAnswer[160];
static LRESULT PowerBroadcast(WPARAM wp, LPARAM lp);

/* Last clipboard text we sent or received, so a sync never echoes back. */
static char *g_lastClip;
static DWORD g_lastClipLen;

/* Freestanding helpers the compiler may call; -fno-builtin keeps these loops from becoming calls to themselves. */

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
    wsprintfA(buf, "HELLO virarth-agent %s %lu.%lu.%lu %u res%s%s%s%s", AGENT_VERSION,
              v.dwMajorVersion, v.dwMinorVersion, v.dwBuildNumber & 0xFFFF, GetACP(),
              g_hlt && g_opt[OPT_IDLE] ? " hlt" : "", g_mouse ? " mouse" : "", g_fastCpu ? " fastcpu" : "",
              WantsStdVga() ? " stdvga" : "");
    SendStr(buf);
    if (IsNT()) PointerCheck(TRUE);     /* the host forgets PTR at every HELLO */
}

/* Win9x: CreateThread fails with a NULL thread id pointer. */
static void StartThread(LPTHREAD_START_ROUTINE fn, int priority)
{
    DWORD id;
    HANDLE thread = CreateThread(NULL, 0, fn, NULL, CREATE_SUSPENDED, &id);
    SetThreadPriority(thread, priority);
    ResumeThread(thread);
    CloseHandle(thread);
}

/* Idle priority; each call returns at the next interrupt. */
static DWORD WINAPI IdleThread(LPVOID unused)
{
    DWORD n;
    (void)unused;
    for (;;) {
        if (g_opt[OPT_IDLE]) DeviceIoControl(g_vxd, VIRHLT_IDLE, NULL, 0, NULL, 0, &n, NULL);
        else Sleep(500);    /* turned off by the host */
    }
}

/* QEMU vmmouse: absolute pointer read through the VMware backdoor port. */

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

static volatile BOOL g_mouseOff;    /* switched off for shutdown: the thread doesn't enable it again */

static void MouseDisable(void)
{
    DWORD r[4];
    g_mouseOff = TRUE;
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
        if (g_mouseOff) { Sleep(100); continue; }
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

/* NT: no vmmouse, so the host sends MOUSE over COM1; PTR 0 while Winlogon's desktop has the input. */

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

static void PointerCheck(BOOL force)
{
    BOOL ptr = IsNT() && g_opt[OPT_MOUSE] && OwnDesktopHasInput();
    if (ptr == g_ptr && !force) return;
    g_ptr = ptr;
    g_ptrButtons = 0;
    SendStr(ptr ? "PTR 1" : "PTR 0");
}

/* The high bit of GetVersion is set on 9x. */
static BOOL IsNT(void) { return (GetVersion() & 0x80000000) == 0; }

static void StartVxdHelpers(void)
{
    char path[MAX_PATH + 4];

    if (IsNT()) return;     /* VxDs are a 9x thing; NT halts when idle by itself */

    lstrcpyA(path, "\\\\.\\");
    PathHere("VIRHLT.VXD", path + 4);
    /* No FILE_FLAG_DELETE_ON_CLOSE: unloading while the idle thread is halted inside the VxD freezes the guest. */
    g_vxd = CreateFileA(path, 0, 0, NULL, 0, 0, NULL);
    if (g_vxd == INVALID_HANDLE_VALUE) return;

    StartThread(IdleThread, THREAD_PRIORITY_IDLE);
    g_hlt = TRUE;
    if (g_opt[OPT_MOUSE]) StartMouse();
}

static void StartMouse(void)
{
    if (g_mouse || g_vxd == INVALID_HANDLE_VALUE || !MouseEnable()) return;
    StartThread(MouseThread, THREAD_PRIORITY_HIGHEST);
    g_mouse = TRUE;
}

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
        /* Leaving absolute mode while Windows runs can freeze QEMU (see WM_DESTROY): off waits for the next start. */
        if (on) StartMouse();
        else restart = g_mouse;
    }
    wsprintfA(buf, "OK SET %s %d%s", OPT_NAME[i], on, restart ? " restart" : "");
    SendStr(buf);
    SendHello();
}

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

/* FALSE: clipboard busy or text not ready yet. Empty text is not sent. */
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

/* Read a moment later: some programs fill the clipboard in steps or render it on demand. */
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

static int g_lockW, g_lockH;                /* resolution held by RES LOCK; 0 = free */

/* 9x: the change is saved, or the taskbar stays at the old size. ResFrom (w | h << 16) is restored at start
   if Windows was left at a full-screen resolution. */
static DWORD ResFrom(void)
{
    HKEY key;
    DWORD v = 0, n = sizeof v;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_READ, &key) != ERROR_SUCCESS) return 0;
    RegQueryValueExA(key, "ResFrom", NULL, NULL, (BYTE *)&v, &n);
    RegCloseKey(key);
    return v;
}

static void SetResFrom(DWORD v)
{
    HKEY key;
    if (RegCreateKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, NULL, 0, KEY_WRITE, NULL, &key, NULL) != ERROR_SUCCESS) return;
    if (v) RegSetValueExA(key, "ResFrom", 0, REG_DWORD, (const BYTE *)&v, sizeof v);
    else RegDeleteValueA(key, "ResFrom");
    RegCloseKey(key);
}

/* The taskbar sometimes keeps its old place after a change: tell it and the desktop again, once it settled. */
static void NudgeShell(int w, int h)
{
    static const char *const cls[] = { "Shell_TrayWnd", "Progman" };
    HDC dc = GetDC(NULL);
    WPARAM bpp = (WPARAM)(GetDeviceCaps(dc, BITSPIXEL) * GetDeviceCaps(dc, PLANES));
    DWORD_PTR r;
    int i;
    ReleaseDC(NULL, dc);
    Sleep(300);
    for (i = 0; i < 2; i++) {
        HWND wnd = FindWindowA(cls[i], NULL);
        if (wnd) SendMessageTimeoutA(wnd, WM_DISPLAYCHANGE, bpp, MAKELPARAM(w, h), SMTO_ABORTIFHUNG, 2000, &r);
    }
}

static BOOL SetResolution(int w, int h)
{
    DEVMODEA dm;
    int cw = GetSystemMetrics(SM_CXSCREEN), ch = GetSystemMetrics(SM_CYSCREEN);
    DWORD from;
    BOOL ok;
    if (cw == w && ch == h) return TRUE;
    memset(&dm, 0, sizeof dm);
    dm.dmSize = sizeof dm;
    dm.dmPelsWidth = w;
    dm.dmPelsHeight = h;
    dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT;     /* keep the colour depth */
    if (IsNT()) {
        /* XP picks 256 colours when the depth is left out: ask for the current one. */
        HDC dc = GetDC(NULL);
        dm.dmBitsPerPel = (DWORD)(GetDeviceCaps(dc, BITSPIXEL) * GetDeviceCaps(dc, PLANES));
        ReleaseDC(NULL, dc);
        dm.dmFields |= DM_BITSPERPEL;
        ok = ChangeDisplaySettingsA(&dm, 0) == DISP_CHANGE_SUCCESSFUL;
        if (ok) NudgeShell(w, h);
        return ok;
    }
    from = ResFrom();
    ok = ChangeDisplaySettingsA(&dm, CDS_UPDATEREGISTRY) == DISP_CHANGE_SUCCESSFUL;
    if (ok) NudgeShell(w, h);
    if (ok && !from) SetResFrom((DWORD)cw | (DWORD)ch << 16);
    else if (ok && from == ((DWORD)w | (DWORD)h << 16)) SetResFrom(0);
    return ok;
}

static void RestoreResFrom(void)
{
    DWORD from = IsNT() ? 0 : ResFrom();
    if (!from) return;
    if (!SetResolution(LOWORD(from), HIWORD(from))) SetResFrom(0);
    SetResFrom(0);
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

/* A full-screen game (captionless window over the whole screen): changing the resolution under it breaks it. */
static BOOL FullScreenProgram(void)
{
    HWND fg = GetForegroundWindow();
    RECT r;
    char cls[32];
    if (!fg || !IsWindowVisible(fg) || !GetWindowRect(fg, &r)) return FALSE;
    if (GetClassNameA(fg, cls, sizeof cls)) {
        if (lstrcmpiA(cls, "Progman") == 0 || lstrcmpiA(cls, "WorkerW") == 0 || lstrcmpiA(cls, "Shell_TrayWnd") == 0)
            return FALSE;
    }
    if (GetWindowLongA(fg, GWL_STYLE) & WS_CAPTION) return FALSE;
    return r.left <= 0 && r.top <= 0 && r.right >= GetSystemMetrics(SM_CXSCREEN) && r.bottom >= GetSystemMetrics(SM_CYSCREEN);
}

static void HandleRes(const char *p)
{
    int w, h;
    if (StartsWith(p, "FREE")) {
        g_lockW = g_lockH = 0;
        SendStr("OK RES FREE");
        return;
    }
    if (FullScreenProgram()) {
        SendStr("ERR RES BUSY");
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
static BOOL g_waitLogon;                    /* 9x, started by RunServices: nobody is logged on yet */

/* On its own thread: the network may still be starting at logon. Not persistent: virarthctl maps it every start. */
static char g_shareHostIp[32];

/* Win9x resolves \\<address> by NetBIOS broadcast, which QEMU's NAT drops: the host gets an LMHOSTS #PRE name. */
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

/* Dropping the drive first avoids a Win98 SE hang at shutdown after Explorer had the share open. */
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
    /* Win9x holds the Win16 lock while a connect waits: few, spaced retries. */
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
        if (!g_waitLogon) StartThread(ShareThread, THREAD_PRIORITY_NORMAL);
    } else if (StartsWith(line, "VGA std")) {
        /* The host switched the VM's display card for the next start (after our "stdvga"). */
        StartThread(AskPowerCycle, THREAD_PRIORITY_NORMAL);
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

    while (!OpenCom()) Sleep(IsNT() ? 500 : 5000);
    SendHello();

    for (;;) {
        if (ReadFile(g_com, buf, sizeof buf, &n, NULL)) {
            for (i = 0; i < n; i++) {
                char c = buf[i];
                if (c == '\n' && lineLen > 6 && StartsWith(line, "MOUSE ")) {
                    line[lineLen] = 0;       /* the pointer goes straight on, not through the window's queue */
                    lineLen = 0;
                    HandlePointer(line + 6);
                } else if (c == '\n' && lineLen >= 8 && StartsWith(line, "STANDBY ")) {
                    DWORD k = lineLen < sizeof g_standbyAnswer - 1 ? lineLen : sizeof g_standbyAnswer - 1;
                    memcpy(g_standbyAnswer, line, k);
                    g_standbyAnswer[k] = 0;
                    lineLen = 0;
                    SetEvent(g_standbyEvent);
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

/* Sends line to the host and waits up to ms for its "STANDBY ..." answer; FALSE when none came. */
static BOOL AskStandby(const char *line, DWORD ms)
{
    ResetEvent(g_standbyEvent);
    g_standbyAnswer[0] = 0;
    SendStr(line);
    return WaitForSingleObject(g_standbyEvent, ms) == WAIT_OBJECT_0;
}

static char g_standbyWhy[200];

static DWORD WINAPI StandbyRefused(LPVOID unused)
{
    char msg[300];
    (void)unused;
    wsprintfA(msg, "Virarth can't put this VM in standby: %s", g_standbyWhy);
    MessageBoxA(NULL, msg, "Virarth Tools", MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND | MB_TOPMOST);
    return 0;
}

/* 9x APM suspend: the host saves the VM at PBT_APMSUSPEND and it resumes here. 2000/XP: the host saves while
   Windows asks, then the agent refuses (their display drivers refuse S3). */
static void StandbyFailed(LPARAM lp, const char *why)
{
    while (*why == ' ') why++;
    lstrcpynA(g_standbyWhy, *why ? why : "the host refused.", sizeof g_standbyWhy);
    if (lp & 1) StartThread(StandbyRefused, THREAD_PRIORITY_NORMAL);
}

static LRESULT PowerBroadcast(WPARAM wp, LPARAM lp)
{
    if (wp == PBT_APMQUERYSUSPEND) {
        if (!AskStandby("STANDBY?", 3000))
            return TRUE;     /* older host: Windows suspends as before */
        if (StartsWith(g_standbyAnswer, "STANDBY no")) {
            StandbyFailed(lp, g_standbyAnswer + 10);
            return BROADCAST_QUERY_DENY;
        }
        if (!IsNT()) return TRUE;
        /* The host stops the VM a moment after this; the wait goes on after the resume until its answer. */
        if (AskStandby("STANDBY go", 60000) && StartsWith(g_standbyAnswer, "STANDBY failed"))
            StandbyFailed(lp, g_standbyAnswer + 14);
        return BROADCAST_QUERY_DENY;
    }
    if (wp == PBT_APMSUSPEND && !IsNT()) {
        AskStandby("STANDBY go", 60000);
        return TRUE;
    }
    return TRUE;
}

static LRESULT CALLBACK WndProc(HWND w, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg) {
    case WM_AGENT_LINE:
        HandleLine((const char *)lp);
        Free((void *)lp);
        return 0;
    case WM_AGENT_HELLO:
        SendHello();
        return 0;
    case WM_POWERBROADCAST:
        return PowerBroadcast(wp, lp);
    case WM_DISPLAYCHANGE:
        /* Something changed the resolution: put a locked one back after a moment. */
        if (g_lockW && (LOWORD(lp) != g_lockW || HIWORD(lp) != g_lockH)) SetTimer(w, 1, 1000, NULL);
        return 0;
    case WM_TIMER:
        if (wp == TIMER_CLIP) { ClipboardTimer(); return 0; }
        if (wp == TIMER_PTR) { PointerCheck(FALSE); return 0; }
        KillTimer(w, wp);
        if (g_lockW && !FullScreenProgram()) SetResolution(g_lockW, g_lockH);
        return 0;
    case WM_AGENT_LOGON:
        if (g_waitLogon) {
            g_waitLogon = FALSE;
            if (g_shareUnc[0]) StartThread(ShareThread, THREAD_PRIORITY_NORMAL);
        }
        return 0;
    case WM_ENDSESSION:
        if (wp && g_service && (lp & ENDSESSION_LOGOFF)) {   /* 9x logoff: this agent stays for the next user */
            DropShare();
            g_waitLogon = TRUE;
            return 0;
        }
        if (wp) {
            MouseDisable();                  /* the host captures the mouse again until the next start */
            if (g_ptr) {                     /* logging off or shutting down: the host captures the mouse again */
                g_ptr = FALSE;
                SendStr("PTR 0");
                Sleep(300);                  /* for the I/O thread to send it before the process ends */
            }
            DropShare();
            FixFastCpu();                    /* again: a network card install may restore NDIS.VXD */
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
        /* Deliberately no MouseDisable: leaving absolute mode makes SDL retitle its window from the vCPU thread,
           which deadlocks QEMU on Windows. */
        ChangeClipboardChain(w, g_nextViewer);
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcA(w, msg, wp, lp);
}

static const char RUN_KEY[] = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
static const char RUNSERVICES_KEY[] = "Software\\Microsoft\\Windows\\CurrentVersion\\RunServices";
static const char INSTALL_DIR[] = "VIRARTH";     /* under the Windows folder */
/* Agents 9 and before were "Kobox" (files in Windows\KOBOX). */
static const char OLD_NAME[] = "KoboxAgent";

static void PathHere(const char *name, char *path)
{
    char *slash = path;
    char *p;
    GetModuleFileNameA(NULL, path, MAX_PATH);
    for (p = path; *p; p++) if (*p == '\\') slash = p + 1;
    lstrcpyA(slash, name);
}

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

static BOOL CopyToInstallDir(const char *name, char *target, int tries)
{
    char source[MAX_PATH];

    PathHere(name, source);
    PathInstall(name, target);
    if (lstrcmpiA(source, target) == 0) return TRUE;
    return CopyReplacing(source, target, tries);
}

/* wine9x (Direct3D/DirectDraw -> OpenGL) and qemu-3dfx OPENGL32.DLL, parked in the install folder to copy
   next to a game. Returns the number of files that could not be copied. */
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

/* wine9x in SYSTEM for DirectX 8/9 games; DDRAW.DLL stays Windows' own, OPENGL32.DLL becomes qemu-3dfx's.
   Replaced files are kept in VIRARTH\D3DBAK for RemoveSystemD3D. */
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

/* Windows 95 on a fast CPU: IOS.VXD, ESDI_506.PDR, SCSIPORT.PDR and NDIS.VXD divide by a near-zero loop time
   (KB 192841). Patched in place: IOS-type 65359477 / max(elapsed, 1), NDIS max(elapsed, 1) * 1024. */
static const BYTE IOS_OLD[27] = { 0x50, 0xb8, 0x40, 0x42, 0x0f, 0x00, 0x2b, 0xd2, 0xb9, 0x10, 0x27, 0x00, 0x00,
                                  0xf7, 0xe1, 0x59, 0xf7, 0xf1, 0x2b, 0xd2, 0xb9, 0x99, 0x00, 0x00, 0x00, 0xf7, 0xf1 };
static const BYTE IOS_NEW[27] = { 0x8b, 0xc8, 0x0b, 0xc9, 0x75, 0x01, 0x41, 0xb8, 0x75, 0x4e, 0xe5, 0x03, 0x2b, 0xd2,
                                  0xf7, 0xf1, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 };
static const BYTE NDIS_OLD[16] = { 0xcd, 0x20, 0x3f, 0x00, 0x01, 0x00, 0x2b, 0xc2, 0xb9, 0xe8, 0x03, 0x00, 0x00,
                                   0xf7, 0xe1, 0xa3 };
static const BYTE NDIS_NEW[16] = { 0xcd, 0x20, 0x3f, 0x00, 0x01, 0x00, 0x2b, 0xc2, 0x75, 0x01, 0x40, 0xc1, 0xe0,
                                   0x0a, 0x90, 0xa3 };
static const char *const FAST_CPU_FILES[] = { "IOS.VXD", "VMM32\\IOS.VXD", "IOSUBSYS\\ESDI_506.PDR",
                                              "IOSUBSYS\\SCSIPORT.PDR", "NDIS.VXD" };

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

/* Originals go to VIRARTH\ORIG95 the first time. TRUE when no file is left with the bug (Windows 95 only). */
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
            /* SYSTEM\VMM32\IOS.VXD goes to ORIG95\VMM32, apart from a SYSTEM\IOS.VXD */
            if (StartsWith(FAST_CPU_FILES[i], "VMM32\\")) {
                lstrcatA(orig, "\\VMM32");
                CreateDirectoryA(orig, NULL);
            }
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

/* qemu-3dfx guest drivers: GLIDE*.DLL to SYSTEM, OPENGL32.DLL parked in the install folder.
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

/* Removes the /noguiboot Tools 11-14 added (backup boot.ini.virarth), unless the user had it. TRUE if changed. */
/* 2000/XP: port 445 goes through QEMU's NAT to the host's own SMB, which fails; off, the client uses 139.
   TRUE when it was on. */
static BOOL NoDirectHosting(void)
{
    HKEY key;
    DWORD v = 1, size = sizeof v, zero = 0;
    BOOL changed = FALSE;
    if (!IsNT() || LOBYTE(GetVersion()) < 5) return FALSE;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, "SYSTEM\\CurrentControlSet\\Services\\NetBT\\Parameters", 0,
                      KEY_QUERY_VALUE | KEY_SET_VALUE, &key) != ERROR_SUCCESS)
        return FALSE;
    if (RegQueryValueExA(key, "SMBDeviceEnabled", NULL, NULL, (BYTE *)&v, &size) != ERROR_SUCCESS || v != 0)
        changed = RegSetValueExA(key, "SMBDeviceEnabled", 0, REG_DWORD, (const BYTE *)&zero, sizeof zero) == ERROR_SUCCESS;
    RegCloseKey(key);
    return changed;
}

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

/* PCI bus (Windows 9x on QEMU): SeaBIOS's PnP BIOS leaves Windows without a PCI bus (code 24). The driver key's
   DevLoader becomes pci.vxd; the CABs Windows needs meanwhile are staged in WINDOWS\VIRARTH\PCIFILES. */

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

/* The PnP BIOS driver key while it still uses bios.vxd and there is no PCI bus; FALSE when nothing to do. */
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

/* Files Windows reads from its CD while installing the PCI devices (bus, IDE, display, network and protocols). */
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

/* The .CAB holding name, from LAYOUT*.INF [SourceDisksFiles]/[SourceDisksNames]. FALSE when there is none. */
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

/* A file split across .CABs needs the next one too: writes its name into next, or "". */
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

/* Copies the CD's .CABs holding PCI_FILES into to (whole .CABs: extracting single files is far slower).
   Returns the number copied, 0 on failure. */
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
/* Once every PCI device has a driver, the staged files go and the source is the CD again. */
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

/* The probed VGA under Enum\Root fights the PCI one over the VGA ports (code 12): removed. */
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

/* 1: installed (restart), 0: not needed or skipped, -1: failure (msg says why). */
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

    /* Windows can't read the CD while it replaces the IDE controller, so its files are staged first. */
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

/* TCP/IP (Windows 95): the share needs NetBIOS over TCP/IP, which 95's setup doesn't install. Added to the
   PCI network card as the Network control panel would (NETDI.DLL has no API). */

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

/* 1: installed (restart), 0: not needed, -1: files could not be copied. */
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

    /* MSTCP.CopyFiles.sys only: setupx failed on the .win programs (ping.exe) from the staged .CABs. */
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

/* 9x Automatic Skip Driver blames the SB16 (code 11) after a VM killed during boot: let it back in.
   TRUE when it was blocked. */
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

/* Display driver (9x): vmdisp9x on QEMU's std VGA. The setup stages it in DevicePath/SourcePath and forgets
   other std VGA drivers; HELLO says "stdvga" until the host has switched the card. */

static const char DEVPATH_KEY[] = "Software\\Microsoft\\Windows\\CurrentVersion";
static const char STDVGA_ID[] = "VEN_1234&DEV_1111";      /* QEMU's std VGA (Bochs VBE) under Enum\PCI */

static BOOL VmDispInstalled(void)
{
    char path[MAX_PATH];
    PathSystem("QEMUMINI.DRV", path);
    return GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES;
}

/* Enum\PCI keeps old cards too; the present ones are listed in HKEY_DYN_DATA. */
static BOOL StdVgaPresent(void)
{
    HKEY cm;
    char name[32], path[96], hw[200];
    DWORD i, n, type;
    BOOL present = FALSE;

    if (RegOpenKeyExA(HKEY_DYN_DATA, "Config Manager\\Enum", 0, KEY_READ, &cm) != ERROR_SUCCESS) return FALSE;
    for (i = 0; !present && RegEnumKeyA(cm, i, name, sizeof name) == ERROR_SUCCESS; i++) {
        HKEY node;
        wsprintfA(path, "Config Manager\\Enum\\%s", name);
        if (RegOpenKeyExA(HKEY_DYN_DATA, path, 0, KEY_READ, &node) != ERROR_SUCCESS) continue;
        n = sizeof hw;
        if (RegQueryValueExA(node, "HardWareKey", NULL, &type, (BYTE *)hw, &n) == ERROR_SUCCESS && type == REG_SZ
            && StartsWith(hw, "PCI\\") && StartsWith(hw + 4, STDVGA_ID))
            present = TRUE;
        RegCloseKey(node);
    }
    RegCloseKey(cm);
    return present;
}

/* Forgets std VGAs with another driver, so Windows installs vmdisp9x for them as new. */
static void ForgetStdVga(void)
{
    HKEY pci, dev;
    char name[96], inst[96], path[200], drv[64], cls[96], desc[96];
    DWORD i, j;

    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, "Enum\\PCI", 0, KEY_READ, &pci) != ERROR_SUCCESS) return;
    for (i = 0; RegEnumKeyA(pci, i, name, sizeof name) == ERROR_SUCCESS; ) {
        if (!StartsWith(name, STDVGA_ID)) { i++; continue; }
        if (RegOpenKeyExA(pci, name, 0, KEY_READ | KEY_WRITE, &dev) != ERROR_SUCCESS) { i++; continue; }
        for (j = 0; RegEnumKeyA(dev, j, inst, sizeof inst) == ERROR_SUCCESS; ) {
            wsprintfA(path, "Enum\\PCI\\%s\\%s", name, inst);
            desc[0] = 0;
            if (ReadString(path, "Driver", drv, sizeof drv) && drv[0]) {
                wsprintfA(cls, "System\\CurrentControlSet\\Services\\Class\\%s", drv);
                ReadString(cls, "InfPath", desc, sizeof desc);
            }
            /* Windows keeps an OEM driver's INF as INF\OTHER\<provider><name>.INF */
            if (!(desc[0] && (lstrlenA(desc) >= 12 && lstrcmpiA(desc + lstrlenA(desc) - 12, "vmdisp9x.inf") == 0))
                && RegDeleteKeyA(dev, inst) == ERROR_SUCCESS)
                continue;                                /* the next one is now at index j */
            j++;
        }
        /* Windows 9x's RegDeleteKey takes the subkeys along: the device's key goes only when no instance is left. */
        j = RegEnumKeyA(dev, 0, inst, sizeof inst) != ERROR_SUCCESS;
        RegCloseKey(dev);
        if (j && RegDeleteKeyA(pci, name) == ERROR_SUCCESS) continue;
        i++;
    }
    RegCloseKey(pci);
}

static BOOL DisplaySwitchPending(void)
{
    char v[8];
    return ReadString(OPT_KEY, "DisplaySwitch", v, sizeof v) && v[0] == '1';
}

static BOOL VirVgaRunning(void);

/* HELLO's "stdvga": the host should switch the card (NT: until Virarth VGA runs). */
static BOOL WantsStdVga(void)
{
    if (IsNT()) return DisplaySwitchPending() && !VirVgaRunning();
    return DisplaySwitchPending() && !VmDispInstalled() && !StdVgaPresent();
}

/* Copies the CD's DISPLAY folder to WINDOWS\VIRARTH\DISPLAY; FALSE if the CD has none or a file failed. */
static BOOL StageDisplay(void)
{
    char source[MAX_PATH], target[MAX_PATH];
    WIN32_FIND_DATAA f;
    HANDLE h;
    BOOL ok = TRUE;

    PathHere("DISPLAY\\VMDISP9X.INF", source);
    if (GetFileAttributesA(source) == INVALID_FILE_ATTRIBUTES) return FALSE;
    PathInstall("DISPLAY", target);
    CreateDirectoryA(target, NULL);
    PathHere("DISPLAY\\*.*", source);
    h = FindFirstFileA(source, &f);
    if (h == INVALID_HANDLE_VALUE) return FALSE;
    do {
        if (f.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
        PathHere("DISPLAY\\", source);
        lstrcatA(source, f.cFileName);
        PathInstall("DISPLAY\\", target);
        lstrcatA(target, f.cFileName);
        if (!CopyReplacing(source, target, 20)) ok = FALSE;
    } while (FindNextFileA(h, &f));
    FindClose(h);
    return ok;
}

/* Whether two files differ (size or bytes); TRUE also when one can't be read. */
static BOOL FilesDiffer(const char *a, const char *b)
{
    HANDLE ha, hb;
    BYTE *ba = NULL, *bb = NULL;
    DWORD na, nb, da = 0, db = 0;
    BOOL differ = TRUE;

    ha = CreateFileA(a, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, 0, NULL);
    hb = CreateFileA(b, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, 0, NULL);
    if (ha != INVALID_HANDLE_VALUE && hb != INVALID_HANDLE_VALUE) {
        na = GetFileSize(ha, NULL);
        nb = GetFileSize(hb, NULL);
        if (na == nb && na != INVALID_FILE_SIZE && na < 8 * 1024 * 1024 && (ba = Alloc(na + 1)) && (bb = Alloc(nb + 1))
            && ReadFile(ha, ba, na, &da, NULL) && ReadFile(hb, bb, nb, &db, NULL) && da == na && db == nb) {
            DWORD i;
            for (i = 0; i < na && ba[i] == bb[i]; i++) ;
            differ = i < na;
        }
    }
    if (ha != INVALID_HANDLE_VALUE) CloseHandle(ha);
    if (hb != INVALID_HANDLE_VALUE) CloseHandle(hb);
    Free(ba);
    Free(bb);
    return differ;
}

/* Newer QEMUMINI.DRV/VMHAL9X.DLL from the CD; files in use go through WININIT.INI as *.VIR.
   2: restart needed, 1: done, 0: nothing newer, -1: failure. */
static int UpdateVmDisp(void)
{
    static const char *const files[] = { "QEMUMINI.DRV", "VMHAL9X.DLL" };
    char source[MAX_PATH], target[MAX_PATH], staged[MAX_PATH], wininit[MAX_PATH];
    char shortTarget[MAX_PATH], shortStaged[MAX_PATH];
    int i, result = 0;

    if (IsNT() || !VmDispInstalled()) return 0;
    for (i = 0; i < 2; i++) {
        PathHere("DISPLAY\\", source);
        lstrcatA(source, files[i]);
        PathSystem(files[i], target);
        if (GetFileAttributesA(source) == INVALID_FILE_ATTRIBUTES || !FilesDiffer(source, target)) continue;
        if (CopyReplacing(source, target, 3)) {
            if (result == 0) result = 1;
            continue;
        }
        lstrcpyA(staged, target);
        lstrcpyA(staged + lstrlenA(staged) - 3, "VIR");             /* QEMUMINI.VIR, VMHAL9X.VIR */
        if (!CopyReplacing(source, staged, 20)
            || !GetShortPathNameA(target, shortTarget, MAX_PATH) || !GetShortPathNameA(staged, shortStaged, MAX_PATH)) {
            result = -1;
            continue;
        }
        GetWindowsDirectoryA(wininit, MAX_PATH);
        lstrcatA(wininit, "\\WININIT.INI");
        if (!WritePrivateProfileStringA("rename", shortTarget, shortStaged, wininit)) { result = -1; continue; }
        if (result >= 0) result = 2;
    }
    return result;
}

/* Saves value of keyName as OPT_KEY's save (once: the first value is Windows' own), then sets it to value. */
static void SetSaving(const char *keyName, const char *name, const char *save, const char *value)
{
    char old[MAX_PATH];
    HKEY key;
    if (!ReadString(OPT_KEY, save, old, sizeof old) || !old[0]) {
        if (!ReadString(keyName, name, old, sizeof old)) old[0] = 0;
        if (!old[0]) lstrcpyA(old, "-");                 /* there was none */
        if (RegCreateKeyA(HKEY_LOCAL_MACHINE, OPT_KEY, &key) == ERROR_SUCCESS) {
            SetString(key, save, old);
            RegCloseKey(key);
        }
    }
    if (RegCreateKeyA(HKEY_LOCAL_MACHINE, keyName, &key) == ERROR_SUCCESS) {
        SetString(key, name, value);
        RegCloseKey(key);
    }
}

/* Puts back what SetSaving changed. */
static void RestoreSaved(const char *keyName, const char *name, const char *save)
{
    char old[MAX_PATH];
    HKEY key;
    if (!ReadString(OPT_KEY, save, old, sizeof old) || !old[0]) return;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, keyName, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        if (lstrcmpA(old, "-") == 0) RegDeleteValueA(key, name);
        else SetString(key, name, old);
        RegCloseKey(key);
    }
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        RegDeleteValueA(key, save);
        RegCloseKey(key);
    }
}

/* 2: std VGA present (vmdisp9x at next restart), 1: host to switch the card, 0: nothing to do. Needs the PCI bus. */
static int PrepareDisplaySwitch(void)
{
    char dir[MAX_PATH], devPath[MAX_PATH * 2], src[MAX_PATH];
    HKEY key;
    int n;

    if (IsNT() || VmDispInstalled() || PciBusMissing(dir)) return 0;
    PathInstall("DISPLAY\\VMDISP9X.INF", dir);
    if (GetFileAttributesA(dir) == INVALID_FILE_ATTRIBUTES) return 0;
    PathInstall("DISPLAY", dir);
    if (!ReadString(DEVPATH_KEY, "DevicePath", devPath, sizeof devPath) || !devPath[0]) {
        GetWindowsDirectoryA(devPath, MAX_PATH);
        lstrcatA(devPath, "\\INF");
    }
    n = lstrlenA(dir);
    {   /* already there (a setup run twice)? */
        const char *p = devPath;
        BOOL found = FALSE;
        while (*p) {
            const char *end = p;
            while (*end && *end != ';') end++;
            if (end - p == n) {
                char part[MAX_PATH];
                lstrcpynA(part, p, n + 1);
                if (lstrcmpiA(part, dir) == 0) found = TRUE;
            }
            p = *end ? end + 1 : end;
        }
        if (!found) {
            lstrcatA(devPath, ";");
            lstrcatA(devPath, dir);
        }
    }
    SetSaving(DEVPATH_KEY, "DevicePath", "DisplayDevicePath", devPath);
    lstrcpyA(src, dir);
    lstrcatA(src, "\\");
    SetSaving(SETUP_KEY, "SourcePath", "DisplaySource", src);
    if (RegCreateKeyA(HKEY_LOCAL_MACHINE, OPT_KEY, &key) == ERROR_SUCCESS) {
        SetString(key, "DisplaySwitch", "1");
        RegCloseKey(key);
    }
    ForgetStdVga();
    return StdVgaPresent() ? 2 : 1;
}

/* At every start: once vmdisp9x is installed, DevicePath and SourcePath go back to Windows' own. */
static void CleanDisplaySwitch(void)
{
    HKEY key;
    if (IsNT() || !DisplaySwitchPending() || !VmDispInstalled()) return;
    RestoreSaved(DEVPATH_KEY, "DevicePath", "DisplayDevicePath");
    RestoreSaved(SETUP_KEY, "SourcePath", "DisplaySource");
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        RegDeleteValueA(key, "DisplaySwitch");
        RegCloseKey(key);
    }
}

/* After "VGA std": shut down; the host starts the VM again with the new card. */
static DWORD WINAPI AskPowerCycle(LPVOID unused)
{
    const char *msg = !IsNT()
        ? "Virarth switched this VM to its standard VGA card, for the faster display driver "
          "(vmdisp9x: smoother video and games). The card changes when the VM starts again.\n\n"
          "Shut Windows down now? Virarth then starts the VM again by itself, and Windows installs the "
          "driver (restart when it asks)."
        : LOBYTE(GetVersion()) >= 5
        ? "Virarth switched this VM to its standard VGA card, for its display driver Virarth VGA (32-bit colour, "
          "up to 1920x1200). The card changes when the VM starts again.\n\n"
          "Shut Windows down now? Virarth then starts the VM again by itself. Windows' Found New Hardware wizard "
          "then finds Virarth VGA: click Next through it, answer Yes about the driver's signature, and Virarth "
          "Tools then offers the restart."
        : "Virarth switched this VM to its standard VGA card, for its display driver Virarth VGA (32-bit colour, "
          "up to 1920x1200), which is installed already. The card changes when the VM starts again.\n\n"
          "Shut Windows down now? Virarth then starts the VM again by itself.";
    (void)unused;
    if (MessageBoxA(NULL, msg, "Virarth Tools", MB_YESNO | MB_ICONQUESTION | MB_SETFOREGROUND | MB_TOPMOST) == IDYES) {
        if (IsNT()) EnableShutdown();
        DropShare();
        ExitWindowsEx(EWX_SHUTDOWN | EWX_POWEROFF, 0);
    }
    return 0;
}

/* Display driver (NT): Virarth VGA on QEMU's std VGA. NT 4.0 gets it installed directly (framebuf.dll);
   2000/XP find it through DevicePath once the host has switched the card. */

static BOOL VirVgaRunning(void)
{
    SC_HANDLE scm, svc;
    SERVICE_STATUS st;
    BOOL running = FALSE;
    if (!IsNT() || (scm = OpenSCManagerA(NULL, NULL, SC_MANAGER_CONNECT)) == NULL) return FALSE;
    if ((svc = OpenServiceA(scm, "virvga", SERVICE_QUERY_STATUS)) != NULL) {
        running = QueryServiceStatus(svc, &st) && st.dwCurrentState == SERVICE_RUNNING;
        CloseServiceHandle(svc);
    }
    CloseServiceHandle(scm);
    return running;
}

/* setupapi / newdev, loaded on Windows 2000 and later only (the agent also runs on 9x and NT 4.0). */
typedef BOOL (WINAPI *UpdateDriverFn)(HWND, LPCSTR, LPCSTR, DWORD, PBOOL);
typedef HANDLE (WINAPI *GetClassDevsFn)(const GUID *, PCSTR, HWND, DWORD);
typedef BOOL (WINAPI *EnumDeviceInfoFn)(HANDLE, DWORD, void *);
typedef BOOL (WINAPI *GetDevicePropertyFn)(HANDLE, void *, DWORD, PDWORD, PBYTE, DWORD, PDWORD);
typedef BOOL (WINAPI *DestroyDeviceInfoListFn)(HANDLE);
typedef struct { DWORD cbSize; GUID ClassGuid; DWORD DevInst; ULONG_PTR Reserved; } DEVINFO_DATA;

static const char VIRVGA_HWID[] = "PCI\\VEN_1234&DEV_1111";

/* The std VGA's first hardware ID: Windows 2000 matches UpdateDriverForPlugAndPlayDevices against it. */
static BOOL StdVgaCardNt(char *id, DWORD size)
{
    HMODULE lib = LoadLibraryA("SETUPAPI.DLL");
    GetClassDevsFn getDevs;
    EnumDeviceInfoFn enumDev;
    GetDevicePropertyFn getProp;
    DestroyDeviceInfoListFn destroy;
    DEVINFO_DATA dev;
    HANDLE set;
    DWORD i, n = lstrlenA(VIRVGA_HWID);
    BOOL found = FALSE;

    if (!lib) return FALSE;
    getDevs = (GetClassDevsFn)GetProcAddress(lib, "SetupDiGetClassDevsA");
    enumDev = (EnumDeviceInfoFn)GetProcAddress(lib, "SetupDiEnumDeviceInfo");
    getProp = (GetDevicePropertyFn)GetProcAddress(lib, "SetupDiGetDeviceRegistryPropertyA");
    destroy = (DestroyDeviceInfoListFn)GetProcAddress(lib, "SetupDiDestroyDeviceInfoList");
    if (getDevs && enumDev && getProp && destroy
        && (set = getDevs(NULL, "PCI", NULL, 0x4 /* DIGCF_ALLCLASSES */ | 0x2 /* DIGCF_PRESENT */)) != INVALID_HANDLE_VALUE) {
        dev.cbSize = sizeof dev;
        for (i = 0; !found && enumDev(set, i, &dev); i++) {
            char save;
            if (!getProp(set, &dev, 1 /* SPDRP_HARDWAREID */, NULL, (BYTE *)id, size, NULL)) continue;
            if ((DWORD)lstrlenA(id) < n) continue;
            save = id[n];
            id[n] = 0;
            found = lstrcmpiA(id, VIRVGA_HWID) == 0;
            id[n] = save;
        }
        destroy(set);
    }
    FreeLibrary(lib);
    return found;
}

typedef BOOL (WINAPI *RemoveDeviceFn)(HANDLE, void *);

/* Counts (with remove, removes) the devices of enumerator whose first hardware ID is hwid. 2000 and later. */
static int DevicesNt(const char *enumerator, const char *hwid, BOOL present, BOOL remove)
{
    HMODULE lib = LoadLibraryA("SETUPAPI.DLL");
    GetClassDevsFn getDevs;
    EnumDeviceInfoFn enumDev;
    GetDevicePropertyFn getProp;
    DestroyDeviceInfoListFn destroy;
    RemoveDeviceFn removeDev;
    DEVINFO_DATA dev;
    HANDLE set;
    char id[256];
    DWORD i;
    int count = 0;

    if (!lib) return 0;
    getDevs = (GetClassDevsFn)GetProcAddress(lib, "SetupDiGetClassDevsA");
    enumDev = (EnumDeviceInfoFn)GetProcAddress(lib, "SetupDiEnumDeviceInfo");
    getProp = (GetDevicePropertyFn)GetProcAddress(lib, "SetupDiGetDeviceRegistryPropertyA");
    destroy = (DestroyDeviceInfoListFn)GetProcAddress(lib, "SetupDiDestroyDeviceInfoList");
    removeDev = (RemoveDeviceFn)GetProcAddress(lib, "SetupDiRemoveDevice");
    if (getDevs && enumDev && getProp && destroy && removeDev
        && (set = getDevs(NULL, enumerator, NULL, 0x4 /* DIGCF_ALLCLASSES */ | (present ? 0x2 /* DIGCF_PRESENT */ : 0)))
           != INVALID_HANDLE_VALUE) {
        dev.cbSize = sizeof dev;
        for (i = 0; enumDev(set, i, &dev); i++) {
            if (!getProp(set, &dev, 1 /* SPDRP_HARDWAREID */, NULL, (BYTE *)id, sizeof id, NULL)) continue;
            if (lstrcmpiA(id, hwid) != 0) continue;
            if (!remove || removeDev(set, &dev)) count++;
        }
        destroy(set);
    }
    FreeLibrary(lib);
    return count;
}

/* The legacy game port 2000/XP setup found with the SB16 clashes with ACPI\PNPB02F (code 12): removed. */
static void StaleGamePortNt(void)
{
    if (!IsNT() || (GetVersion() & 0xFF) < 5) return;
    if (DevicesNt("ACPI", "ACPI\\PNPB02F", TRUE, FALSE) > 0) DevicesNt("ROOT", "*PNPB02F", FALSE, TRUE);
}

/* Copies the CD's VIRVGA folder (the driver files and VIRVGA.INF) to WINDOWS\VIRARTH\VIRVGA. */
static BOOL StageVirVga(void)
{
    static const char *const files[] = { "VIRVGA.SYS", "VIRVGAD.DLL", "VIRVGA.INF" };
    char source[MAX_PATH], target[MAX_PATH];
    int i;
    PathInstall("VIRVGA", target);
    CreateDirectoryA(target, NULL);
    for (i = 0; i < 3; i++) {
        PathHere("VIRVGA\\", source);
        lstrcatA(source, files[i]);
        PathInstall("VIRVGA\\", target);
        lstrcatA(target, files[i]);
        if (!CopyReplacing(source, target, 20)) return FALSE;
    }
    return TRUE;
}

static void SetDword(HKEY key, const char *name, DWORD value)
{
    RegSetValueExA(key, name, 0, REG_DWORD, (const BYTE *)&value, sizeof value);
}

/* NT 4.0: driver files, the virvga service and its Device0 key, as NT 4.0's display setup leaves them. */
static BOOL InstallVirVgaNt4(void)
{
    char source[MAX_PATH], target[MAX_PATH];
    SC_HANDLE scm, svc;
    HKEY key;
    BOOL ok;

    PathHere("VIRVGA\\VIRVGA.SYS", source);
    PathSystem("DRIVERS\\VIRVGA.SYS", target);
    if (!CopyReplacing(source, target, 20)) return FALSE;
    PathHere("VIRVGA\\VIRVGAD.DLL", source);
    PathSystem("VIRVGAD.DLL", target);
    if (!CopyReplacing(source, target, 20)) return FALSE;

    if ((scm = OpenSCManagerA(NULL, NULL, SC_MANAGER_ALL_ACCESS)) == NULL) return FALSE;
    svc = CreateServiceA(scm, "virvga", "virvga", SERVICE_ALL_ACCESS, SERVICE_KERNEL_DRIVER, SERVICE_SYSTEM_START,
                         SERVICE_ERROR_IGNORE, "System32\\drivers\\VIRVGA.SYS", "Video", NULL, NULL, NULL, NULL);
    if (!svc && GetLastError() == ERROR_SERVICE_EXISTS
        && (svc = OpenServiceA(scm, "virvga", SERVICE_ALL_ACCESS)) != NULL)
        ChangeServiceConfigA(svc, SERVICE_KERNEL_DRIVER, SERVICE_SYSTEM_START, SERVICE_ERROR_IGNORE,
                             "System32\\drivers\\VIRVGA.SYS", "Video", NULL, NULL, NULL, NULL, NULL);
    ok = svc != NULL;
    if (svc) CloseServiceHandle(svc);
    CloseServiceHandle(scm);
    if (!ok) return FALSE;

    if (RegCreateKeyA(HKEY_LOCAL_MACHINE, "System\\CurrentControlSet\\Services\\virvga\\Device0", &key) != ERROR_SUCCESS)
        return FALSE;
    /* framebuf.dll: VIRVGAD.DLL draws no windows on NT 4.0. */
    PathSystem("FRAMEBUF.DLL", target);
    if (GetFileAttributesA(target) != INVALID_FILE_ATTRIBUTES)
        RegSetValueExA(key, "InstalledDisplayDrivers", 0, REG_MULTI_SZ, (const BYTE *)"framebuf\0", 10);
    else
        RegSetValueExA(key, "InstalledDisplayDrivers", 0, REG_MULTI_SZ, (const BYTE *)"virvgad\0", 9);
    SetString(key, "Device Description", "Virarth VGA (QEMU standard VGA)");
    SetDword(key, "VgaCompatible", 0);
    SetDword(key, "DefaultSettings.BitsPerPel", 32);
    SetDword(key, "DefaultSettings.XResolution", 1024);
    SetDword(key, "DefaultSettings.YResolution", 768);
    SetDword(key, "DefaultSettings.VRefresh", 60);
    SetDword(key, "DefaultSettings.Flags", 0);
    SetDword(key, "DefaultSettings.XPanning", 0);
    SetDword(key, "DefaultSettings.YPanning", 0);
    RegCloseKey(key);

    /* The Cirrus driver stays installed but finds no card on the std VGA: no "a driver failed" message every start. */
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, "System\\CurrentControlSet\\Services\\cirrus", 0, KEY_SET_VALUE, &key)
        == ERROR_SUCCESS) {
        SetDword(key, "ErrorControl", 0);
        RegCloseKey(key);
    }
    return TRUE;
}

/* DevicePath rather than SetupCopyOEMInf, which asked about the unsigned driver once more. */
#define DEVICEPATH_KEY "Software\\Microsoft\\Windows\\CurrentVersion"

static void DevicePathVirVga(BOOL add)
{
    char dir[MAX_PATH], value[2048], out[2048], *p, *start;
    DWORD size = sizeof value, type = REG_EXPAND_SZ;
    HKEY key;
    int found = 0;

    PathInstall("VIRVGA", dir);
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, DEVICEPATH_KEY, 0, KEY_QUERY_VALUE | KEY_SET_VALUE, &key) != ERROR_SUCCESS)
        return;
    if (RegQueryValueExA(key, "DevicePath", NULL, &type, (BYTE *)value, &size) != ERROR_SUCCESS)
        lstrcpyA(value, "%SystemRoot%\\inf");
    value[sizeof value - 1] = 0;
    out[0] = 0;
    for (start = p = value; ; p++) {             /* every entry but ours, then ours at the end when adding */
        char c = *p;
        if (c != ';' && c != 0) continue;
        *p = 0;
        if (lstrcmpiA(start, dir) == 0) found = 1;
        else if (*start && lstrlenA(out) + lstrlenA(start) + 2 < (int)sizeof out) {
            if (out[0]) lstrcatA(out, ";");
            lstrcatA(out, start);
        }
        if (c == 0) break;
        start = p + 1;
    }
    if (add && lstrlenA(out) + lstrlenA(dir) + 2 < (int)sizeof out) {
        if (out[0]) lstrcatA(out, ";");
        lstrcatA(out, dir);
    }
    if (add || found)
        RegSetValueExA(key, "DevicePath", 0, type == REG_SZ ? REG_SZ : REG_EXPAND_SZ, (const BYTE *)out, lstrlenA(out) + 1);
    RegCloseKey(key);
}

/* 2: installed for the present std VGA (restart), 1: host to switch the card, 0: failed. */
static int PrepareVirVga(void)
{
    char inf[MAX_PATH], id[512];
    HKEY key;
    int result = 0;

    if (LOBYTE(GetVersion()) < 5) {
        if (InstallVirVgaNt4()) result = 1;
    } else if (StageVirVga()) {
        HMODULE newdev = LoadLibraryA("NEWDEV.DLL");
        UpdateDriverFn update = newdev ? (UpdateDriverFn)GetProcAddress(newdev, "UpdateDriverForPlugAndPlayDevicesA") : NULL;
        BOOL reboot = FALSE;
        PathInstall("VIRVGA\\VIRVGA.INF", inf);
        if (StdVgaCardNt(id, sizeof id)) {
            if (update && update(NULL, id, inf, 0x1 /* INSTALLFLAG_FORCE */, &reboot)) result = 2;
        } else {
            DevicePathVirVga(TRUE);
            result = 1;
        }
        if (newdev) FreeLibrary(newdev);
    }
    if (result == 1 && RegCreateKeyA(HKEY_LOCAL_MACHINE, OPT_KEY, &key) == ERROR_SUCCESS) {
        SetString(key, "DisplaySwitch", "1");
        RegCloseKey(key);
    }
    return result;
}

/* Reinstalls Virarth VGA when the CD's VIRVGA.SYS differs. 2: restart, 0: unchanged, -1: failed. */
static int UpdateVirVga(void)
{
    char source[MAX_PATH], target[MAX_PATH], inf[MAX_PATH], id[512];
    HMODULE newdev;
    UpdateDriverFn update;
    BOOL reboot = FALSE;
    int result = -1;

    if (!IsNT() || LOBYTE(GetVersion()) < 5 || !VirVgaRunning()) return 0;
    PathHere("VIRVGA\\VIRVGA.SYS", source);
    PathSystem("DRIVERS\\VIRVGA.SYS", target);
    if (GetFileAttributesA(source) == INVALID_FILE_ATTRIBUTES || !FilesDiffer(source, target)) return 0;
    if (!StageVirVga() || !StdVgaCardNt(id, sizeof id)) return -1;
    PathInstall("VIRVGA\\VIRVGA.INF", inf);
    newdev = LoadLibraryA("NEWDEV.DLL");
    update = newdev ? (UpdateDriverFn)GetProcAddress(newdev, "UpdateDriverForPlugAndPlayDevicesA") : NULL;
    if (update && update(NULL, id, inf, 0x1 /* INSTALLFLAG_FORCE */, &reboot)) result = 2;
    if (newdev) FreeLibrary(newdev);
    return result;
}

/* 2000 doesn't ask for the restart after installing Virarth VGA: waits for the virvga service, then offers it. */
static BOOL VirVgaInstalled(void)
{
    SC_HANDLE scm, svc;
    BOOL found = FALSE;
    if ((scm = OpenSCManagerA(NULL, NULL, SC_MANAGER_CONNECT)) == NULL) return FALSE;
    if ((svc = OpenServiceA(scm, "virvga", SERVICE_QUERY_STATUS)) != NULL) {
        found = TRUE;
        CloseServiceHandle(svc);
    }
    CloseServiceHandle(scm);
    return found;
}

static DWORD WINAPI VirVgaRestartThread(LPVOID unused)
{
    char id[512];
    int i;
    (void)unused;
    for (i = 0; i < 600; i++) {
        if (VirVgaInstalled()) {
            if (MessageBoxA(NULL, "Virarth VGA is installed. It starts when Windows restarts.\n\nRestart Windows now?",
                            "Virarth Tools", MB_YESNO | MB_ICONQUESTION | MB_SETFOREGROUND) == IDYES) {
                EnableShutdown();
                ExitWindowsEx(EWX_REBOOT, 0);
            }
            return 0;
        }
        if (i == 0 && !StdVgaCardNt(id, sizeof id)) return 0;     /* still the Cirrus: nothing to wait for */
        Sleep(3000);
    }
    return 0;
}

static void WatchVirVgaInstall(void)
{
    if (IsNT() && LOBYTE(GetVersion()) >= 5 && DisplaySwitchPending() && !VirVgaRunning())
        StartThread(VirVgaRestartThread, THREAD_PRIORITY_NORMAL);
}

/* 9x with an empty password: Windows Logon as primary logon (registry only), so no network password dialog. */
typedef DWORD (WINAPI *WNetVerifyPasswordFn)(LPCSTR, BOOL *);

static BOOL WindowsLogon9x(void)
{
    char user[64], primary[64];
    DWORD size = sizeof user;
    BOOL match = FALSE, changed = FALSE;
    HMODULE mpr;
    WNetVerifyPasswordFn verify;
    HKEY key;

    if (IsNT() || !ReadString("Network\\Logon", "PrimaryProvider", primary, sizeof primary) || !primary[0])
        return FALSE;                                   /* no network client, or Windows Logon already */
    if (!GetUserNameA(user, &size) || !user[0]) return FALSE;    /* nobody logged on (the dialog was cancelled) */
    if ((mpr = LoadLibraryA("MPR.DLL")) == NULL) return FALSE;
    verify = (WNetVerifyPasswordFn)GetProcAddress(mpr, "WNetVerifyPasswordA");
    if (verify && verify("", &match) == NO_ERROR && match
        && RegOpenKeyExA(HKEY_LOCAL_MACHINE, "Network\\Logon", 0, KEY_SET_VALUE, &key) == ERROR_SUCCESS) {
        SetString(key, "PrimaryProvider", "");
        RegCloseKey(key);
        changed = TRUE;
    }
    FreeLibrary(mpr);
    return changed;
}

/* At every start on NT: once Virarth VGA runs, the switch is done. */
static void CleanVirVgaSwitch(void)
{
    HKEY key;
    if (!IsNT() || !DisplaySwitchPending() || !VirVgaRunning()) return;
    if (LOBYTE(GetVersion()) >= 5) DevicePathVirVga(FALSE);
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        RegDeleteValueA(key, "DisplaySwitch");
        RegCloseKey(key);
    }
}

#define ID_OPTION 100            /* + OPT_* */
#define ID_SYSTEM_D3D 110
#define ID_DISPLAY 111

static const char *const OPT_LABEL[OPT_COUNT] = {
    "&Mouse integration: the pointer moves in and out of the VM freely",
    "Shared &clipboard (text)",
    "Set the &clock to the host's time at every start",
    "Let the CPU &rest when Windows is idle (saves host CPU)",
};
static HWND g_setupBox[OPT_COUNT], g_setupD3DBox, g_setupDisplayBox;
static BOOL g_setupOk, g_setupD3D, g_setupDisplay;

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
            g_setupDisplay = g_setupDisplayBox && SendMessageA(g_setupDisplayBox, BM_GETCHECK, 0, 0) == BST_CHECKED;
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

/* Option dialog (plus wine9x in SYSTEM, std VGA switch). FALSE when cancelled. */
static BOOL SetupWindow(BOOL offerD3D, BOOL d3dOn, BOOL offerDisplay)
{
    const int width = 440, height = 240 + (offerD3D ? 64 : 0) + (offerDisplay ? 44 : 0);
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
    if (offerDisplay) {
        g_setupDisplayBox = AddControl(w, "BUTTON", IsNT()
                                       ? "Better dis&play driver (Virarth VGA: 32-bit colour, up to 1920x1200): Virarth "
                                         "switches the VM to its standard VGA card"
                                       : "Faster dis&play driver for video and games (vmdisp9x): Virarth "
                                         "switches the VM to its standard VGA card, then Windows installs the driver",
                                       BS_AUTOCHECKBOX | BS_MULTILINE | WS_TABSTOP, 20, y, width - 32, 36, ID_DISPLAY);
        SendMessageA(g_setupDisplayBox, BM_SETCHECK, BST_CHECKED, 0);
        y += 44;
    }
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

static BOOL StopNtService(BOOL remove);
static void InstallNtService(const char *exe);

static int Install(void)
{
    char target[MAX_PATH], vxd[MAX_PATH], msg[2200], soundMsg[1600];
    HKEY key;
    int waited, fx, d3dFailed = 0, i, display = -1;
    BOOL restart = FALSE;
    BOOL offerD3D, offerDisplay, firstSetup;
    HWND agent;

    soundMsg[0] = 0;
    LoadOptions();
    firstSetup = RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_READ, &key) != ERROR_SUCCESS;
    if (!firstSetup) RegCloseKey(key);
    PathHere("D3D\\WINED3D.DLL", target);
    offerD3D = !IsNT() && GetFileAttributesA(target) != INVALID_FILE_ATTRIBUTES;
    PathHere(IsNT() ? "VIRVGA\\VIRVGA.SYS" : "DISPLAY\\VMDISP9X.INF", target);
    offerDisplay = (IsNT() ? LOBYTE(GetVersion()) >= 4 && !VirVgaRunning() : !VmDispInstalled())
                   && GetFileAttributesA(target) != INVALID_FILE_ATTRIBUTES;
    if (!SetupWindow(offerD3D, firstSetup || SystemD3DInstalled(), offerDisplay)) return 0;
    for (i = 0; i < OPT_COUNT; i++) SaveOption(OPT_NAME[i], g_opt[i]);

    PathInstall("", target);
    CreateDirectoryA(target, NULL);

    if (IsNT()) StopNtService(FALSE);          /* it has VIRAGT.EXE open */
    /* Agents 3+ keep their VxD loaded on exit, so they can be stopped; older ones would freeze the guest. */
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
    if (IsNT()) InstallNtService(target);     /* NT: the logon screen and after a logoff */
    /* 9x: started before the logon dialog too, so the mouse is integrated there and across logoffs. */
    if (!IsNT() && RegCreateKeyExA(HKEY_LOCAL_MACHINE, RUNSERVICES_KEY, 0, NULL, 0, KEY_WRITE, NULL, &key, NULL) == ERROR_SUCCESS) {
        char svc[MAX_PATH + 16];
        wsprintfA(svc, "%s /service", target);
        RegSetValueExA(key, "VirarthAgent", 0, REG_SZ, (const BYTE *)svc, lstrlenA(svc) + 1);
        RegCloseKey(key);
    }
    fx = IsNT() ? -1 : Install3dfx();     /* the qemu-3dfx drivers here are for 9x (FXMEMMAP.VXD) */
    if (offerD3D && g_setupD3D) d3dFailed = InstallSystemD3D();
    else if (SystemD3DInstalled()) d3dFailed = RemoveSystemD3D();
    NameHost("10.0.2.2", "VIRARTH", FALSE);   /* the shared folder's host, as the host will name it */
    if (IsNT()) GuiBootBack();                 /* the boot screen back */
    if (NoDirectHosting()) {
        lstrcatA(soundMsg, "\n\nThe shared folder works after Windows restarts.");
        restart = TRUE;
    }
    if (IsWin95() && FixFastCpu())
        lstrcpyA(soundMsg, "\n\nWindows 95's \"Windows protection error\" on fast CPUs is fixed (IOS, NDIS): from the "
                           "next start the VM can run at full speed.");
    if (offerDisplay && g_setupDisplay && IsNT()) {
        display = PrepareVirVga();
        if (display == 0) display = -2;
    } else if (offerDisplay && g_setupDisplay && StageDisplay()) {
        if (RegCreateKeyA(HKEY_LOCAL_MACHINE, OPT_KEY, &key) == ERROR_SUCCESS) {
            SetString(key, "DisplayWanted", "1");      /* if the PCI bus comes first: the agent prepares it then */
            RegCloseKey(key);
        }
        display = PrepareDisplaySwitch();
    }
    if (IsNT() && display == 2)
        lstrcatA(soundMsg, "\n\nThe display driver Virarth VGA is installed: it works after Windows restarts.");
    else if (IsNT() && display == 1)
        lstrcatA(soundMsg, "\n\nFor the display driver Virarth VGA, Virarth switches the VM to its standard VGA card and "
                           "then asks you to shut Windows down; it starts the VM again by itself. (If the VM has the "
                           "standard VGA already, restart Windows.)");
    else if (display == -2)
        lstrcatA(soundMsg, "\n\nThe display driver Virarth VGA could not be installed.");
    else if (display == 2)
        lstrcatA(soundMsg, "\n\nThe faster display driver (vmdisp9x) is installed when Windows restarts.");
    else if (display == 1)
        lstrcatA(soundMsg, "\n\nFor the faster display driver (vmdisp9x), Virarth switches the VM to its standard VGA "
                           "card and then asks you to shut Windows down; it starts the VM again by itself.");
    else if (display == 0)
        lstrcatA(soundMsg, "\n\nThe faster display driver (vmdisp9x) is set up once the PCI bus is installed.");
    if (display != 2) {
        int upd = UpdateVirVga();
        if (upd == 2) {
            lstrcatA(soundMsg, "\n\nThe display driver Virarth VGA was updated: after Windows restarts, \"Stand by\" works "
                               "(it puts the VM in Virarth's standby).");
            display = 3;
        } else if (upd == -1) {
            lstrcatA(soundMsg, "\n\nThe display driver Virarth VGA could not be updated.");
        }
    }
    {
        int upd = UpdateVmDisp();
        if (upd == 2) {
            lstrcatA(soundMsg, "\n\nThe display driver (vmdisp9x) was updated, with a video overlay for Media Player: "
                               "it takes effect after Windows restarts.");
            restart = TRUE;
        }
        else if (upd == -1)
            lstrcatA(soundMsg, "\n\nThe display driver (vmdisp9x) could not be updated.");
    }
    if (WindowsLogon9x())
        lstrcatA(soundMsg, "\n\nYour network password is empty, so Windows no longer asks for it at every start "
                           "(the primary network logon is now Windows Logon; the shared folder works as before).");
    if (UnblockSoundBlaster()) {
        lstrcatA(soundMsg, "\n\nThe Sound Blaster 16 had been switched off by Windows after a start that did not finish "
                           "(code 11). It works again after Windows restarts.");
        restart = TRUE;
    }
    /* A running Kobox agent may not stop safely: the new one takes over at the next restart. */
    if ((agent = FindWindowA("VirarthAgent", NULL)) != NULL || FindWindowA(OLD_NAME, NULL)) {
        lstrcpyA(msg, "Virarth Tools " TOOLS_RELEASE " installed. Restart Windows to switch to the new agent.");
        restart = TRUE;
        if (agent) PostMessageA(agent, WM_AGENT_HELLO, 0, 0);   /* tells the host "stdvga" */
    } else {
        char run[MAX_PATH + 16];
        wsprintfA(run, IsNT() ? "%s" : "%s /service /logon", target);
        WinExec(run, SW_HIDE);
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
    /* With the PCI bus missing, its own step below asks for the restart (it needs one too). */
    if ((display == 2 || display == 3 || restart) && !PciBusMissing(vxd)) {
        lstrcatA(msg, "\n\nRestart Windows now?");
        if (MessageBoxA(NULL, msg, "Virarth Tools", MB_YESNO | (fx > 0 || d3dFailed ? MB_ICONWARNING : MB_ICONQUESTION))
            == IDYES) {
            if (IsNT()) EnableShutdown();
            ExitWindowsEx(EWX_REBOOT, 0);
        }
        return 0;
    }
    MessageBoxA(NULL, msg, "Virarth Tools", fx > 0 || d3dFailed ? MB_ICONWARNING : MB_ICONINFORMATION);

    /* 9x pages code from where it was started, so the hard disk copy runs while the CD is swapped. */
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

/* Only removes the agent from startup: stopping an old one could freeze the guest. */
static int Uninstall(void)
{
    HKEY key;
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, RUN_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        RegDeleteValueA(key, "VirarthAgent");
        RegDeleteValueA(key, OLD_NAME);
        RegCloseKey(key);
    }
    if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, RUNSERVICES_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
        RegDeleteValueA(key, "VirarthAgent");
        RegCloseKey(key);
    }
    if (IsNT()) StopNtService(TRUE);
    if (SystemD3DInstalled()) RemoveSystemD3D();    /* Windows' own D3D8/D3D9 back in SYSTEM */
    MessageBoxA(NULL, "Virarth Tools removed from startup. The agent stops when Windows restarts.",
                "Virarth Tools", MB_ICONINFORMATION);
    return 0;
}

/* NT: VIRAGT.EXE /ntservice, a LocalSystem service. While no user's agent runs (the logon screen, after a logoff) it
   holds COM1 for the pointer, the clock and the host's shutdown; the user's agent takes COM1 over at logon. The service
   functions are looked up at run time: Windows 9x's ADVAPI32 doesn't have them all. */

#define SVC_NAME "VirarthAgent"

static volatile BOOL g_svcShutdown, g_svcShutdownAt;

typedef SC_HANDLE (WINAPI *OpenSCManagerFn)(LPCSTR, LPCSTR, DWORD);
typedef SC_HANDLE (WINAPI *OpenServiceFn)(SC_HANDLE, LPCSTR, DWORD);
typedef SC_HANDLE (WINAPI *CreateServiceFn)(SC_HANDLE, LPCSTR, LPCSTR, DWORD, DWORD, DWORD, DWORD, LPCSTR, LPCSTR,
                                            LPDWORD, LPCSTR, LPCSTR, LPCSTR);
typedef BOOL (WINAPI *ChangeServiceConfigFn)(SC_HANDLE, DWORD, DWORD, DWORD, LPCSTR, LPCSTR, LPDWORD, LPCSTR, LPCSTR,
                                             LPCSTR, LPCSTR);
typedef BOOL (WINAPI *StartServiceFn)(SC_HANDLE, DWORD, LPCSTR *);
typedef BOOL (WINAPI *ControlServiceFn)(SC_HANDLE, DWORD, LPSERVICE_STATUS);
typedef BOOL (WINAPI *QueryServiceStatusFn)(SC_HANDLE, LPSERVICE_STATUS);
typedef BOOL (WINAPI *ServiceHandleFn)(SC_HANDLE);
typedef BOOL (WINAPI *StartDispatcherFn)(const SERVICE_TABLE_ENTRYA *);
typedef SERVICE_STATUS_HANDLE (WINAPI *RegisterHandlerFn)(LPCSTR, LPHANDLER_FUNCTION);
typedef BOOL (WINAPI *SetServiceStatusFn)(SERVICE_STATUS_HANDLE, LPSERVICE_STATUS);
typedef BOOL (WINAPI *InitiateShutdownFn)(LPSTR, LPSTR, DWORD, BOOL, BOOL);
typedef HDESK (WINAPI *OpenInputDesktopFn2)(DWORD, BOOL, ACCESS_MASK);
typedef BOOL (WINAPI *SetThreadDesktopFn)(HDESK);
typedef BOOL (WINAPI *CloseDesktopFn2)(HDESK);
typedef BOOL (WINAPI *GetUserObjectInformationFn2)(HANDLE, int, PVOID, DWORD, LPDWORD);

static FARPROC Advapi(const char *name) { return GetProcAddress(LoadLibraryA("ADVAPI32.DLL"), name); }
static FARPROC User32(const char *name) { return GetProcAddress(GetModuleHandleA("USER32.DLL"), name); }

/* Held by the logged-on user's agent; Global on 2000/XP, where a second user may log on in another session. */
static const char *UserMutexName(void)
{
    return (GetVersion() & 0xFF) >= 5 ? "Global\\VirarthAgentUser" : "VirarthAgentUser";
}

static BOOL UserAgentRuns(void)
{
    HANDLE m = OpenMutexA(SYNCHRONIZE, FALSE, UserMutexName());
    if (!m) return FALSE;
    CloseHandle(m);
    return TRUE;
}

static SERVICE_STATUS_HANDLE g_svcHandle;
static SERVICE_STATUS g_svcStatus;

static void WINAPI SvcControl(DWORD control)
{
    SetServiceStatusFn set = (SetServiceStatusFn)Advapi("SetServiceStatus");
    if (control == SERVICE_CONTROL_STOP || control == SERVICE_CONTROL_SHUTDOWN) {
        if (g_com != INVALID_HANDLE_VALUE) CloseHandle(g_com);
        g_svcStatus.dwCurrentState = SERVICE_STOPPED;
        set(g_svcHandle, &g_svcStatus);
        ExitProcess(0);
    }
    set(g_svcHandle, &g_svcStatus);
}

/* The thread moves to whichever desktop has the input (Winlogon's at the logon screen) before moving the pointer. */
static void FollowInputDesktop(void)
{
    static HDESK current;
    static char currentName[32];
    OpenInputDesktopFn2 open = (OpenInputDesktopFn2)User32("OpenInputDesktop");
    SetThreadDesktopFn setDesk = (SetThreadDesktopFn)User32("SetThreadDesktop");
    CloseDesktopFn2 close = (CloseDesktopFn2)User32("CloseDesktop");
    GetUserObjectInformationFn2 info = (GetUserObjectInformationFn2)User32("GetUserObjectInformationA");
    HDESK d;
    char name[32];
    DWORD n;
    if (!open || !setDesk || !close || !info) return;
    d = open(0, FALSE, MAXIMUM_ALLOWED);
    if (!d) return;
    if (!info(d, UOI_NAME, name, sizeof name, &n)) name[0] = 0;
    if (current && lstrcmpiA(name, currentName) == 0) { close(d); return; }
    if (!setDesk(d)) { close(d); return; }
    if (current) close(current);
    current = d;
    lstrcpynA(currentName, name, sizeof currentName);
}

static void SvcHello(void)
{
    char buf[128];
    OSVERSIONINFOA v;
    v.dwOSVersionInfoSize = sizeof v;
    GetVersionExA(&v);
    wsprintfA(buf, "HELLO virarth-agent %s %lu.%lu.%lu %u logon", AGENT_VERSION,
              v.dwMajorVersion, v.dwMinorVersion, v.dwBuildNumber & 0xFFFF, GetACP());
    SendStr(buf);
    SendStr(g_opt[OPT_MOUSE] ? "PTR 1" : "PTR 0");
}

static void SvcShutdown(void)
{
    InitiateShutdownFn initiate = (InitiateShutdownFn)Advapi("InitiateSystemShutdownA");
    EnableShutdown();
    /* NT 4.0: ExitWindowsEx does nothing from a service, and its HAL can't power off, so it restarts (the host
       takes that as the power-off). 2000+: InitiateSystemShutdown stops at "safe to turn off". */
    if ((GetVersion() & 0xFF) >= 5 && ExitWindowsEx(EWX_SHUTDOWN | EWX_POWEROFF | EWX_FORCE, 0)) return;
    if (initiate) initiate(NULL, NULL, 0, TRUE, (GetVersion() & 0xFF) < 5);
}

static void SvcLine(const char *line)
{
    if (StartsWith(line, "PING")) {
        SendStr("PONG");
    } else if (StartsWith(line, "HELLO?")) {
        SvcHello();
    } else if (StartsWith(line, "MOUSE ")) {
        FollowInputDesktop();
        HandlePointer(line + 6);
    } else if (StartsWith(line, "TIME ")) {
        const char *p = line + 5;
        SYSTEMTIME t;
        if (!g_opt[OPT_TIME]) { SendStr("OK TIME off"); return; }
        memset(&t, 0, sizeof t);
        t.wYear = (WORD)ParseInt(&p); t.wMonth = (WORD)ParseInt(&p); t.wDay = (WORD)ParseInt(&p);
        t.wHour = (WORD)ParseInt(&p); t.wMinute = (WORD)ParseInt(&p); t.wSecond = (WORD)ParseInt(&p);
        SendStr(SetLocalTime(&t) ? "OK TIME" : "ERR TIME");
    } else if (StartsWith(line, "SHUTDOWN")) {
        SendStr("OK SHUTDOWN");
        g_svcShutdown = TRUE;
    } else if (StartsWith(line, "RES ")) {
        SendStr("ERR RES logon");
    } else if (StartsWith(line, "OPTS")) {
        SendStr("ERR logon");
    }
    /* CLIP, SHARE and the rest wait for the user's agent. */
}

static void FlushOut(void)
{
    DWORD sent;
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

static void WINAPI SvcMain(DWORD argc, LPSTR *argv)
{
    RegisterHandlerFn reg = (RegisterHandlerFn)Advapi("RegisterServiceCtrlHandlerA");
    SetServiceStatusFn set = (SetServiceStatusFn)Advapi("SetServiceStatus");
    char buf[256], line[512];
    DWORD n, i, len;
    (void)argc; (void)argv;

    g_svcHandle = reg(SVC_NAME, SvcControl);
    g_svcStatus.dwServiceType = SERVICE_WIN32_OWN_PROCESS | SERVICE_INTERACTIVE_PROCESS;
    g_svcStatus.dwCurrentState = SERVICE_RUNNING;
    g_svcStatus.dwControlsAccepted = SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN;
    set(g_svcHandle, &g_svcStatus);

    InitializeCriticalSection(&g_outLock);
    for (;;) {
        if (UserAgentRuns() || !OpenCom()) { Sleep(500); continue; }
        LoadOptions();
        len = 0;
        SvcHello();
        while (!UserAgentRuns() && !g_svcShutdown) {
            if (ReadFile(g_com, buf, sizeof buf, &n, NULL)) {
                for (i = 0; i < n; i++) {
                    if (buf[i] == '\n') { line[len] = 0; SvcLine(line); len = 0; }
                    else if (buf[i] != '\r' && len < sizeof line - 1) line[len++] = buf[i];
                }
            } else {
                Sleep(100);
            }
            FlushOut();
        }
        if (g_svcShutdown) {
            Sleep(200);
            SvcShutdown();
            g_svcShutdown = FALSE;
            g_svcShutdownAt = TRUE;
        }
        CloseHandle(g_com);
        g_com = INVALID_HANDLE_VALUE;
        /* Shutting down: a new HELLO would tell the host Windows came back. */
        if (g_svcShutdownAt) { Sleep(120000); g_svcShutdownAt = FALSE; }
    }
}

static int RunService(void)
{
    StartDispatcherFn start = (StartDispatcherFn)Advapi("StartServiceCtrlDispatcherA");
    SERVICE_TABLE_ENTRYA table[2];
    table[0].lpServiceName = SVC_NAME;
    table[0].lpServiceProc = SvcMain;
    table[1].lpServiceName = NULL;
    table[1].lpServiceProc = NULL;
    return start && start(table) ? 0 : 1;
}

/* Stops the service (it keeps VIRAGT.EXE open); TRUE when it had been there. */
static BOOL StopNtService(BOOL remove)
{
    OpenSCManagerFn openScm = (OpenSCManagerFn)Advapi("OpenSCManagerA");
    OpenServiceFn openSvc = (OpenServiceFn)Advapi("OpenServiceA");
    ControlServiceFn control = (ControlServiceFn)Advapi("ControlService");
    QueryServiceStatusFn query = (QueryServiceStatusFn)Advapi("QueryServiceStatus");
    ServiceHandleFn del = (ServiceHandleFn)Advapi("DeleteService");
    ServiceHandleFn closeSvc = (ServiceHandleFn)Advapi("CloseServiceHandle");
    SC_HANDLE scm, svc;
    SERVICE_STATUS st;
    int i;
    if (!openScm || !openSvc || !control || !query || !del || !closeSvc) return FALSE;
    if (!(scm = openScm(NULL, NULL, SC_MANAGER_ALL_ACCESS))) return FALSE;
    svc = openSvc(scm, SVC_NAME, SERVICE_ALL_ACCESS);
    if (svc) {
        control(svc, SERVICE_CONTROL_STOP, &st);
        for (i = 0; i < 50 && query(svc, &st) && st.dwCurrentState != SERVICE_STOPPED; i++) Sleep(100);
        if (remove) del(svc);
        closeSvc(svc);
    }
    closeSvc(scm);
    return svc != NULL;
}

/* Installs (or points at the new path) and starts the service. */
static void InstallNtService(const char *exe)
{
    OpenSCManagerFn openScm = (OpenSCManagerFn)Advapi("OpenSCManagerA");
    OpenServiceFn openSvc = (OpenServiceFn)Advapi("OpenServiceA");
    CreateServiceFn create = (CreateServiceFn)Advapi("CreateServiceA");
    ChangeServiceConfigFn change = (ChangeServiceConfigFn)Advapi("ChangeServiceConfigA");
    StartServiceFn startSvc = (StartServiceFn)Advapi("StartServiceA");
    ServiceHandleFn closeSvc = (ServiceHandleFn)Advapi("CloseServiceHandle");
    const DWORD type = SERVICE_WIN32_OWN_PROCESS | SERVICE_INTERACTIVE_PROCESS;
    char cmd[MAX_PATH + 24];
    SC_HANDLE scm, svc;
    if (!openScm || !openSvc || !create || !change || !startSvc || !closeSvc) return;
    if (!(scm = openScm(NULL, NULL, SC_MANAGER_ALL_ACCESS))) return;
    wsprintfA(cmd, "\"%s\" /ntservice", exe);
    svc = openSvc(scm, SVC_NAME, SERVICE_ALL_ACCESS);
    if (svc) change(svc, type, SERVICE_AUTO_START, SERVICE_ERROR_IGNORE, cmd, NULL, NULL, NULL, NULL, NULL, "Virarth Tools");
    else svc = create(scm, SVC_NAME, "Virarth Tools", SERVICE_ALL_ACCESS, type, SERVICE_AUTO_START, SERVICE_ERROR_IGNORE,
                      cmd, NULL, NULL, NULL, NULL, NULL);
    if (svc) {
        startSvc(svc, 0, NULL);
        closeSvc(svc);
    }
    closeSvc(scm);
}

static void SetupTasks(void);
static void SetupPrompts(void);

static int Run(void)
{
    WNDCLASSA wc;
    MSG msg;
    const char *cmd = GetCommandLineA();

    /* Skip argv[0] (possibly quoted) to find the switches. */
    if (*cmd == '"') { cmd++; while (*cmd && *cmd != '"') cmd++; if (*cmd) cmd++; }
    else while (*cmd && *cmd != ' ') cmd++;
    while (*cmd == ' ') cmd++;
    if (StartsWith(cmd, "/install")) return Install();
    if (StartsWith(cmd, "/uninstall")) return Uninstall();
    if (StartsWith(cmd, "/pcibus")) return PciBusSetup();
    if (IsNT() && StartsWith(cmd, "/ntservice")) return RunService();
    if (!IsNT() && StartsWith(cmd, "/service")) {
        typedef DWORD (WINAPI *RSP)(DWORD, DWORD);
        RSP rsp = (RSP)GetProcAddress(GetModuleHandleA("KERNEL32.DLL"), "RegisterServiceProcess");
        if (rsp) rsp(0, 1);
        g_service = TRUE;
        g_waitLogon = !StartsWith(cmd, "/service /logon");     /* /logon: started by the installer, a user is on */
    }
    CreateMutexA(NULL, TRUE, "VirarthAgent");
    if (GetLastError() == ERROR_ALREADY_EXISTS) {
        /* The Run key at logon while the RunServices agent runs: tell it someone logged on. */
        int i;
        HWND agent = NULL;
        if (g_service || IsNT()) return 0;
        for (i = 0; i < 100 && !(agent = FindWindowA("VirarthAgent", NULL)); i++) Sleep(100);
        if (agent) PostMessageA(agent, WM_AGENT_LOGON, 0, 0);
        LoadOptions();
        SetupTasks();
        SetupPrompts();
        return 0;
    }
    if (IsNT()) CreateMutexA(NULL, TRUE, UserMutexName());   /* the service hands COM1 over */

    InitializeCriticalSection(&g_outLock);
    g_standbyEvent = CreateEventA(NULL, TRUE, FALSE, NULL);
    LoadOptions();
    StartVxdHelpers();
    if (!g_waitLogon) SetupTasks();
    g_fastCpu = FixFastCpu();

    memset(&wc, 0, sizeof wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = GetModuleHandleA(NULL);
    wc.lpszClassName = "VirarthAgent";
    RegisterClassA(&wc);
    g_wnd = CreateWindowExA(0, "VirarthAgent", "Virarth Agent", 0, 0, 0, 0, 0, NULL, NULL, wc.hInstance, NULL);
    g_nextViewer = SetClipboardViewer(g_wnd);
    if (IsNT()) SetTimer(g_wnd, TIMER_PTR, 1000, NULL);
    RestoreResFrom();

    /* Above normal on NT: it moves the pointer, which should keep up while a program is busy. */
    StartThread(IoThread, IsNT() ? THREAD_PRIORITY_ABOVE_NORMAL : THREAD_PRIORITY_NORMAL);
    WatchVirVgaInstall();

    if (!g_waitLogon) SetupPrompts();
    while (GetMessageA(&msg, NULL, 0, 0) > 0) DispatchMessageA(&msg);
    return 0;
}

static int g_tcpip, g_display;

/* The one-time fixes after an install or a hardware change; at logon (9x: the Run key's agent, while the RunServices
   one keeps running), since their questions need someone logged on. */
static void SetupTasks(void)
{
    int tcpip, display;
    /* Before CleanPciFiles: TCP/IP's files are in the staged .CABs too. */
    tcpip = InstallTcpIp();
    if (!IsNT()) CleanPciFiles();
    display = 0;
    CleanVirVgaSwitch();
    NoDirectHosting();                         /* for the shared folder */
    WindowsLogon9x();                          /* no network password dialog at every start (empty password) */
    StaleGamePortNt();                         /* the game port 2000/XP setup found with the Sound Blaster */
    if (!IsNT()) {
        char v[MAX_PATH];
        CleanDisplaySwitch();
        /* Chosen in the setup while the PCI bus was missing: now that its devices are installed. */
        if (ReadString(OPT_KEY, "DisplayWanted", v, sizeof v) && v[0] == '1' && !DisplaySwitchPending()
            && !(ReadString(OPT_KEY, "PciFiles", v, sizeof v) && v[0]))
            display = PrepareDisplaySwitch();
        if (display || VmDispInstalled()) {
            HKEY key;
            if (RegOpenKeyExA(HKEY_LOCAL_MACHINE, OPT_KEY, 0, KEY_WRITE, &key) == ERROR_SUCCESS) {
                RegDeleteValueA(key, "DisplayWanted");
                RegCloseKey(key);
            }
        }
    }
    g_tcpip = tcpip;
    g_display = display;
}

static void SetupPrompts(void)
{
    int tcpip = g_tcpip, display = g_display;
    if (tcpip == 1 && MessageBoxA(NULL, "Virarth Tools installed TCP/IP for the network card, for the shared folder. "
                                  "It works after Windows restarts.\n\nRestart Windows now?", "Virarth Tools",
                                  MB_YESNO | MB_ICONQUESTION) == IDYES)
        ExitWindowsEx(EWX_REBOOT, 0);
    else if (display == 2 && MessageBoxA(NULL, "Virarth Tools set up the faster display driver (vmdisp9x): Windows "
                                         "installs it when it restarts.\n\nRestart Windows now?", "Virarth Tools",
                                         MB_YESNO | MB_ICONQUESTION) == IDYES)
        ExitWindowsEx(EWX_REBOOT, 0);
    else if (tcpip < 0)
        MessageBoxA(NULL, "Virarth Tools could not install TCP/IP for the shared folder: Windows could not copy its "
                    "files. Put the Windows CD in the VM's CD drive and restart Windows, or add it yourself: Control "
                    "Panel, Network, Add, Protocol, Microsoft, TCP/IP.", "Virarth Tools", MB_ICONWARNING);
}

void __stdcall entry(void)
{
    ExitProcess(Run());
}
