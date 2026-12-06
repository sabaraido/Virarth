/*
 * Virarth guest agent for Windows 3.1 (VIRAGT16.EXE, a 16-bit Windows program).
 *
 * Speaks the same line protocol over COM1 as the Windows 9x agent (virarthagent.c), so the host side
 * (AgentBridge) is shared:
 *
 *   guest -> host   HELLO virarth-agent <ver> <major.minor> <codepage> win16
 *                   CLIP <base64 of CF_TEXT bytes>      guest clipboard changed
 *                   PONG, OPTS clip=<0|1> time=<0|1>, OK <command> / ERR <command>
 *                   BYE                                 Windows is ending (after every program agreed)
 *                   RX                                  took another 2048 characters of a CLIP line: the host
 *                                                       sends the next piece only then (COMM.DRV's input queue
 *                                                       is small and drops what doesn't fit)
 *   host -> guest   HELLO?, PING, TIME <yyyy> <mm> <dd> <hh> <mi> <ss>, CLIP <base64>,
 *                   SHUTDOWN                            leave Windows (the host turns the VM off after BYE)
 *                   OPTS, SET <clip|time> <0|1>
 *
 * Windows 3.1 has no threads: a 100 ms timer reads and writes COM1 (OpenComm/ReadComm/WriteComm).
 * A clipboard is at most 64 KB here, so CLIP lines are decoded and encoded a piece at a time instead of
 * being held whole. Options live in WIN.INI, [Virarth Tools].
 *
 * Built with Open Watcom: wcl -bt=windows -l=windows -ml -zW (see build.ps1).
 */
#include <windows.h>
#include <dos.h>
#include <string.h>
#include <stdlib.h>

/* An integer like the Windows 9x agent's (the host compares it); "win16" in HELLO tells the two apart. */
#define AGENT_VERSION "16"
#define MAX_CLIP 65000U                     /* CF_TEXT bytes, one segment */
#define LINE_MAX 256                        /* every line but CLIP */
#define OUT_MAX 4096
#define IN_QUEUE 16384                      /* COM1's input queue (COMM.DRV takes an int: 32768 is too big) */
#define OUT_QUEUE 8192
#define TIMER_ID 1
#define CLIP_STALL_MS 3000                  /* a CLIP line that stops arriving is given up */
#define INI_SECTION "Virarth Tools"

static const char b64[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

#define WM_SHUTDOWN_CANCELLED (WM_USER + 1) /* from the /EXIT copy: ExitWindows returned (a program said no) */

static HINSTANCE g_inst;
static HWND g_wnd;
static HWND g_nextViewer;
static int g_com = -1;
static BOOL g_optClip = TRUE, g_optTime = TRUE;
static BOOL g_settingClip;                  /* we are putting the host's text on the clipboard */
static BOOL g_byeSent;

/* Outgoing: short lines in a ring, plus at most one CLIP being encoded from a global block. */
static char g_out[OUT_MAX];
static int g_outLen;
static HGLOBAL g_clipOut;                   /* CF_TEXT bytes waiting to be sent, or being sent */
static DWORD g_clipOutLen, g_clipOutPos;
static BOOL g_clipStarted;                  /* "CLIP " is out: nothing else until its "\n" */

/* Incoming: the current line, or a CLIP being decoded into a global block. */
static char g_line[LINE_MAX];
static int g_lineLen;
static BOOL g_inClip;
static HGLOBAL g_clipIn;
static DWORD g_clipInLen;
static unsigned long g_b64acc;
static int g_b64bits;
static BOOL g_clipInTooBig;
static DWORD g_lastRx;                      /* GetTickCount() when COM1 last gave us bytes */
static DWORD g_clipInChars, g_nextRx;       /* base64 characters of this CLIP line so far; next "RX" at */
static int g_rxOwed;                        /* "RX" lines to send as soon as no line of ours is half out */
#define RX_STEP 2048                        /* the host sends a CLIP line in pieces this long, each after "RX" */

/* The last clipboard text synced either way, so a sync never echoes back: its length and a checksum. */
static DWORD g_lastLen = 0xffffffffUL;
static unsigned long g_lastSum;

/* ---- small helpers ---- */

static unsigned long Checksum(const char __huge *p, DWORD n)
{
    unsigned long s = 5381;
    while (n--) s = s * 33 + (unsigned char)*p++;
    return s;
}

static void Queue(const char *s)
{
    int n = strlen(s);
    if (g_outLen + n + 1 > OUT_MAX) return;        /* host is not reading; drop */
    memcpy(g_out + g_outLen, s, n);
    g_outLen += n;
    g_out[g_outLen++] = '\n';
}

static int ParseInt(const char **p)
{
    int v = 0;
    while (**p == ' ') (*p)++;
    while (**p >= '0' && **p <= '9') v = v * 10 + (*(*p)++ - '0');
    return v;
}

/* ---- COM1 ---- */

static BOOL OpenCom(void)
{
    DCB dcb;

    g_com = OpenComm("COM1", IN_QUEUE, OUT_QUEUE);
    if (g_com < 0) return FALSE;
    /* No EnableCommNotification: with it, Windows 3.1 (Japanese, 386 enhanced mode) went down as soon as
       a notification came. The 100 ms timer drains the queue; the host paces long lines to fit. */
    if (BuildCommDCB("COM1:9600,n,8,1", &dcb) == 0) {
        dcb.BaudRate = CBR_19200;           /* QEMU ignores the rate; just not the slowest */
        dcb.fBinary = 1;
        dcb.fOutxCtsFlow = dcb.fOutxDsrFlow = 0;
        dcb.fOutX = dcb.fInX = 0;
        dcb.fDtrDisable = dcb.fRtsDisable = 0;
        SetCommState(&dcb);
    }
    FlushComm(g_com, 0);
    FlushComm(g_com, 1);
    return TRUE;
}

/* Writes what fits into COM1's output queue now; the rest waits for the next tick. */
static void Pump(void)
{
    COMSTAT st;
    int room, n;

    if (g_com < 0) return;
    GetCommError(g_com, &st);
    room = OUT_QUEUE - (int)st.cbOutQue - 16;
    if (room <= 0) return;

    /* "RX" (flow control for the host's CLIP) first, but never inside a CLIP line of ours. */
    while (g_rxOwed && !g_clipStarted && room >= 3) {
        WriteComm(g_com, "RX\n", 3);
        g_rxOwed--;
        room -= 3;
    }
    /* A CLIP line under way goes out whole before anything else; lines queued before it start first.
       The short lines go out whole too (they wait for room), so "RX" never lands inside one. */
    if (g_outLen && !g_clipStarted) {
        if (g_outLen > room) return;
        n = WriteComm(g_com, g_out, g_outLen);
        if (n < 0) { n = -n; GetCommError(g_com, &st); }
        memmove(g_out, g_out + n, g_outLen - n);
        g_outLen -= n;
        room -= n;
        if (g_outLen) return;
    }
    if (g_clipOut && room > 16) {
        /* base64: 3 bytes -> 4 characters, as many groups as fit (static: Win16 stacks are small) */
        static char buf[1024];
        int len = 0;
        const unsigned char __huge *p = (const unsigned char __huge *)GlobalLock(g_clipOut);
        if (room > (int)sizeof buf) room = sizeof buf;
        if (!g_clipStarted) {
            memcpy(buf, "CLIP ", 5);
            len = 5;
            g_clipStarted = TRUE;
        }
        while (g_clipOutPos < g_clipOutLen && len + 4 <= room) {
            DWORD left = g_clipOutLen - g_clipOutPos;
            unsigned long v = (unsigned long)p[g_clipOutPos] << 16;
            if (left > 1) v |= (unsigned long)p[g_clipOutPos + 1] << 8;
            if (left > 2) v |= p[g_clipOutPos + 2];
            buf[len++] = b64[(v >> 18) & 63];
            buf[len++] = b64[(v >> 12) & 63];
            buf[len++] = left > 1 ? b64[(v >> 6) & 63] : '=';
            buf[len++] = left > 2 ? b64[v & 63] : '=';
            g_clipOutPos += left > 3 ? 3 : left;
        }
        GlobalUnlock(g_clipOut);
        if (g_clipOutPos >= g_clipOutLen && len < room) {
            buf[len++] = '\n';
            GlobalFree(g_clipOut);
            g_clipOut = NULL;
            g_clipStarted = FALSE;
        }
        if (len) WriteComm(g_com, buf, len);
        if (!g_clipStarted && g_rxOwed) Pump();     /* the line is out: the owed "RX" now */
    }
}

/* Waits (up to about 2 s) until everything queued has left: before Windows ends. */
static void Drain(void)
{
    DWORD until = GetTickCount() + 2000;
    COMSTAT st;
    do {
        Pump();
        GetCommError(g_com, &st);
        if (!g_outLen && !g_clipOut && st.cbOutQue == 0) break;
        Yield();
    } while (GetTickCount() < until);
}

/* ---- clipboard ---- */

static void SendClipboard(void)
{
    HGLOBAL h, copy;
    const char __huge *src;
    char __huge *dst;
    DWORD n;

    if (!g_optClip || g_clipOut || !OpenClipboard(g_wnd)) return;
    h = GetClipboardData(CF_TEXT);
    if (h && (src = (const char __huge *)GlobalLock(h)) != NULL) {
        DWORD size = GlobalSize(h);
        for (n = 0; n < size && n < MAX_CLIP && src[n]; n++) ;
        if (!(n == g_lastLen && Checksum(src, n) == g_lastSum) &&
            (copy = GlobalAlloc(GMEM_MOVEABLE, n ? n : 1)) != NULL) {
            dst = (char __huge *)GlobalLock(copy);
            hmemcpy(dst, src, n);
            GlobalUnlock(copy);
            g_lastLen = n;
            g_lastSum = Checksum(src, n);
            g_clipOut = copy;               /* Pump sends it as one CLIP line */
            g_clipOutLen = n;
            g_clipOutPos = 0;
            g_clipStarted = FALSE;
        }
        GlobalUnlock(h);
    }
    CloseClipboard();
}

static signed char g_b64val[256];           /* character -> 0..63, or -1 */

static void InitBase64(void)
{
    int i;
    for (i = 0; i < 256; i++) g_b64val[i] = -1;
    for (i = 0; i < 64; i++) g_b64val[(unsigned char)b64[i]] = (signed char)i;
}

/* Decodes n characters of a CLIP line into g_clipIn (locked once for the whole piece). */
static void ClipInChars(const char *s, int n)
{
    char __huge *p;
    if (!g_clipIn || g_clipInTooBig) return;
    p = (char __huge *)GlobalLock(g_clipIn);
    if (!p) { g_clipInTooBig = TRUE; return; }
    while (n--) {
        int v = g_b64val[(unsigned char)*s++];
        if (v < 0) continue;                /* '=' padding and anything else */
        g_b64acc = ((g_b64acc << 6) | (unsigned long)v) & 0xffffffUL;
        g_b64bits += 6;
        if (g_b64bits >= 8) {
            g_b64bits -= 8;
            if (g_clipInLen >= MAX_CLIP) { g_clipInTooBig = TRUE; break; }
            p[g_clipInLen++] = (char)(g_b64acc >> g_b64bits);
        }
    }
    GlobalUnlock(g_clipIn);
}

/* A decoded CLIP whose clipboard was busy (another program had it open): tried again on each tick. */
static HGLOBAL g_clipPending;
static DWORD g_clipPendingSince;

static BOOL PutOnClipboard(HGLOBAL h)
{
    char buf[32];
    if (!OpenClipboard(g_wnd)) return FALSE;
    g_settingClip = TRUE;
    EmptyClipboard();
    SetClipboardData(CF_TEXT, h);           /* the clipboard owns it now */
    g_settingClip = FALSE;
    CloseClipboard();
    wsprintf(buf, "OK CLIP %lu", g_lastLen);
    Queue(buf);
    return TRUE;
}

static void RetryPendingClip(void)
{
    if (!g_clipPending) return;
    if (PutOnClipboard(g_clipPending)) {
        g_clipPending = NULL;
    } else if (GetTickCount() - g_clipPendingSince > 10000) {
        GlobalFree(g_clipPending);
        g_clipPending = NULL;
        Queue("ERR CLIP clipboard busy");
    }
}

static void ClipInEnd(void)
{
    char __huge *p;
    if (!g_clipIn) return;
    if (!g_clipInTooBig && g_optClip) {
        p = (char __huge *)GlobalLock(g_clipIn);
        p[g_clipInLen++] = 0;               /* room: the block is MAX_CLIP + 1 */
        g_lastLen = g_clipInLen - 1;
        g_lastSum = Checksum(p, g_lastLen);
        GlobalUnlock(g_clipIn);
        {
            HGLOBAL smaller = GlobalReAlloc(g_clipIn, g_clipInLen, GMEM_MOVEABLE);
            if (smaller) g_clipIn = smaller;
        }
        if (g_clipPending) GlobalFree(g_clipPending);   /* a newer text replaces one still waiting */
        g_clipPending = NULL;
        if (PutOnClipboard(g_clipIn)) {
            g_clipIn = NULL;
        } else {
            g_clipPending = g_clipIn;
            g_clipPendingSince = GetTickCount();
            g_clipIn = NULL;
        }
    } else {
        Queue(g_clipInTooBig ? "ERR CLIP too big" : "OK CLIP off");
    }
    if (g_clipIn) GlobalFree(g_clipIn);
    g_clipIn = NULL;
}

/* ---- commands ---- */

static void SendHello(void)
{
    char buf[80];
    DWORD v = GetVersion();
    wsprintf(buf, "HELLO virarth-agent %s %u.%02u %u win16", (LPSTR)AGENT_VERSION,
             (unsigned)LOBYTE(LOWORD(v)), (unsigned)HIBYTE(LOWORD(v)), (unsigned)GetKBCodePage());
    Queue(buf);
}

static void SendOptions(void)
{
    char buf[40];
    wsprintf(buf, "OPTS clip=%d time=%d", g_optClip ? 1 : 0, g_optTime ? 1 : 0);
    Queue(buf);
}

static void LoadOptions(void)
{
    g_optClip = GetProfileInt(INI_SECTION, "clip", 1) != 0;
    g_optTime = GetProfileInt(INI_SECTION, "time", 1) != 0;
}

static void HandleLine(const char *line)
{
    if (!strncmp(line, "PING", 4)) {
        Queue("PONG");
    } else if (!strncmp(line, "HELLO?", 6)) {
        SendHello();
    } else if (!strncmp(line, "TIME ", 5)) {
        const char *p = line + 5;
        struct dosdate_t d;
        struct dostime_t t;
        if (!g_optTime) { Queue("OK TIME off"); return; }
        d.year = ParseInt(&p); d.month = (unsigned char)ParseInt(&p); d.day = (unsigned char)ParseInt(&p);
        t.hour = (unsigned char)ParseInt(&p); t.minute = (unsigned char)ParseInt(&p);
        t.second = (unsigned char)ParseInt(&p); t.hsecond = 0;
        Queue(_dos_setdate(&d) == 0 && _dos_settime(&t) == 0 ? "OK TIME" : "ERR TIME");
    } else if (!strncmp(line, "OPTS", 4)) {
        SendOptions();
    } else if (!strncmp(line, "SET ", 4)) {
        const char *p = line + 4;
        BOOL on = strstr(p, " 1") != NULL;
        if (!strncmp(p, "clip ", 5)) g_optClip = on;
        else if (!strncmp(p, "time ", 5)) g_optTime = on;
        else { Queue("ERR SET unknown option"); return; }
        WriteProfileString(INI_SECTION, !strncmp(p, "clip", 4) ? "clip" : "time", on ? "1" : "0");
        {
            char buf[40];
            wsprintf(buf, "OK SET %s %d", !strncmp(p, "clip", 4) ? (LPSTR)"clip" : (LPSTR)"time", on ? 1 : 0);
            Queue(buf);
        }
        SendHello();
    } else if (!strncmp(line, "SHUTDOWN", 8)) {
        /* The program that calls ExitWindows gets no WM_QUERYENDSESSION / WM_ENDSESSION itself, and we need
           WM_ENDSESSION to say BYE: a second copy of us (/EXIT) calls it, and tells us if a program said no. */
        char path[160];
        Queue("OK SHUTDOWN");
        Drain();
        GetModuleFileName(g_inst, path, sizeof path - 8);
        lstrcat(path, " /EXIT");
        if (WinExec(path, SW_HIDE) < 32) Queue("ERR SHUTDOWN could not start");
    } else if (!strncmp(line, "SHARE ", 6)) {
        Queue("ERR SHARE not on Windows 3.1 (VIRSF.EXE maps it under DOS)");
    } else {
        Queue("ERR unknown command");
    }
}

/* Reads what COM1 has: short lines whole, CLIP lines decoded on the way into a global block. */
static void ReadCom(void)
{
    char buf[256];
    int n, i;

    for (;;) {
        n = ReadComm(g_com, buf, sizeof buf);
        if (n < 0) {
            n = -n;                         /* bytes read before an error (an overrun): keep them */
            GetCommError(g_com, NULL);
        }
        if (n == 0) break;
        g_lastRx = GetTickCount();
        for (i = 0; i < n; i++) {
            char c = buf[i];
            if (g_inClip) {
                /* the rest of this piece up to the line's end, at once */
                int j = i;
                while (j < n && buf[j] != '\n') j++;
                ClipInChars(buf + i, j - i);
                g_clipInChars += j - i;
                if (j < n) {
                    ClipInEnd();
                    g_inClip = FALSE;
                } else {
                    /* flow control: ask for the next piece (straight out, not behind a CLIP we may be sending) */
                    while (g_clipInChars >= g_nextRx) {
                        g_rxOwed++;
                        g_nextRx += RX_STEP;
                    }
                    Pump();
                }
                i = j;
                continue;
            }
            if (c == '\n') {
                g_line[g_lineLen] = 0;
                g_lineLen = 0;
                HandleLine(g_line);
            } else if (c != '\r' && g_lineLen < LINE_MAX - 1) {
                g_line[g_lineLen++] = c;
                if (g_lineLen == 5 && !memcmp(g_line, "CLIP ", 5)) {
                    g_inClip = TRUE;
                    g_lineLen = 0;
                    g_b64acc = 0;
                    g_b64bits = 0;
                    g_clipInLen = 0;
                    g_clipInTooBig = FALSE;
                    g_clipInChars = 0;
                    g_nextRx = RX_STEP;
                    g_clipIn = GlobalAlloc(GMEM_MOVEABLE | GMEM_DDESHARE, MAX_CLIP + 1);
                    if (!g_clipIn) g_clipInTooBig = TRUE;
                }
            }
        }
    }
}

/* ---- window ---- */

LRESULT CALLBACK __export WndProc(HWND w, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg) {
    case WM_CREATE:
        g_nextViewer = SetClipboardViewer(w);
        SetTimer(w, TIMER_ID, 100, NULL);
        return 0;
    case WM_TIMER:
        if (g_com < 0) {
            if (!OpenCom()) return 0;
            SendHello();
        }
        ReadCom();
        if (g_inClip && GetTickCount() - g_lastRx > CLIP_STALL_MS) {
            /* its end never came (lost bytes): drop it, or every later line would be taken for base64 */
            if (g_clipIn) GlobalFree(g_clipIn);
            g_clipIn = NULL;
            g_inClip = FALSE;
            g_lineLen = 0;
            Queue("ERR CLIP incomplete");
        }
        RetryPendingClip();
        Pump();
        return 0;
    case WM_COMMNOTIFY:
        if (g_com >= 0) {
            ReadCom();
            Pump();
        }
        return 0;
    case WM_DRAWCLIPBOARD:
        if (!g_settingClip && g_com >= 0) SendClipboard();
        if (g_nextViewer) SendMessage(g_nextViewer, msg, wp, lp);
        return 0;
    case WM_CHANGECBCHAIN:
        if ((HWND)wp == g_nextViewer) g_nextViewer = (HWND)LOWORD(lp);
        else if (g_nextViewer) SendMessage(g_nextViewer, msg, wp, lp);
        return 0;
    case WM_SHUTDOWN_CANCELLED:
        Queue("ERR SHUTDOWN cancelled");
        return 0;
    case WM_ENDSESSION:
        /* Every program agreed: Windows is really ending. The host turns the VM off if it asked. */
        if (wp && g_com >= 0 && !g_byeSent) {
            g_byeSent = TRUE;
            Queue("BYE");
            Drain();
            CloseComm(g_com);
            g_com = -1;
        }
        return 0;
    case WM_DESTROY:
        ChangeClipboardChain(w, g_nextViewer);
        KillTimer(w, TIMER_ID);
        if (g_com >= 0) CloseComm(g_com);
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProc(w, msg, wp, lp);
}

int PASCAL WinMain(HINSTANCE inst, HINSTANCE prev, LPSTR cmd, int show)
{
    WNDCLASS wc;
    MSG m;

    (void)show;
    if (_fstrstr(cmd, "/EXIT")) {
        /* started by the agent for SHUTDOWN: leave Windows; if that is refused, tell the agent */
        if (!ExitWindows(0, 0)) {
            HWND agent = FindWindow("VirarthAgent16", NULL);
            if (agent) PostMessage(agent, WM_SHUTDOWN_CANCELLED, 0, 0);
        }
        return 0;
    }
    if (prev) return 0;                     /* one agent is enough */
    g_inst = inst;
    LoadOptions();
    InitBase64();

    memset(&wc, 0, sizeof wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = inst;
    wc.lpszClassName = "VirarthAgent16";
    if (!RegisterClass(&wc)) return 0;
    /* A window that is never shown: it receives the timer and the clipboard chain. */
    g_wnd = CreateWindow("VirarthAgent16", "Virarth Agent", WS_OVERLAPPED, 0, 0, 0, 0, NULL, NULL, inst, NULL);
    if (!g_wnd) return 0;

    while (GetMessage(&m, NULL, 0, 0)) {
        TranslateMessage(&m);
        DispatchMessage(&m);
    }
    return 0;
}
