/*
 * Virarth Tools INSTALL.EXE for MS-DOS and Windows 3.1 (INSTALL /U undoes it).
 * Lines it adds name C:\VIRARTH\ or VIRCD001, which is how it finds them again.
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <ctype.h>
#include <direct.h>
#include <io.h>
#include <dos.h>
#include <conio.h>

#define DEST "C:\\VIRARTH"
#define CD_NAME "VIRCD001"
#define MAX_LINES 400
#define MAX_FILE 32000
#define OFF_MARK "REM VIRARTH: "

static const char *g_from;                  /* with a trailing '\' */
static char g_fromBuf[80];

static const char *stristr(const char *s, const char *what)
{
    size_t n = strlen(what);
    for (; *s; s++)
        if (strnicmp(s, what, n) == 0) return s;
    return NULL;
}

static int exists(const char *path)
{
    return access(path, 0) == 0;
}

static int copy_file(const char *from, const char *to)
{
    static char buf[4096];
    FILE *in, *out;
    size_t n;
    int ok = 1;

    if ((in = fopen(from, "rb")) == NULL) return 0;
    if ((out = fopen(to, "wb")) == NULL) { fclose(in); return 0; }
    while ((n = fread(buf, 1, sizeof buf, in)) > 0)
        if (fwrite(buf, 1, n, out) != n) { ok = 0; break; }
    fclose(in);
    if (fclose(out) != 0) ok = 0;
    return ok;
}

typedef struct {
    char *text;
    const char *line[MAX_LINES];
    int count;
} Lines;

/* A missing file is empty; one holding zero bytes is refused (lost data, not to be overwritten). */
static int read_lines(const char *path, Lines *f)
{
    FILE *in;
    size_t n;
    char *p, *eof;

    f->count = 0;
    f->text = malloc(MAX_FILE + 1);
    if (f->text == NULL) return 0;
    if ((in = fopen(path, "rb")) == NULL) {
        if (exists(path)) { printf("Could not open %s.\n", path); return 0; }
        f->text[0] = 0;
        return 1;
    }
    n = fread(f->text, 1, MAX_FILE, in);
    fclose(in);
    if (n == MAX_FILE) { printf("%s is too large to edit.\n", path); return 0; }
    f->text[n] = 0;
    eof = memchr(f->text, 0x1A, n);
    if (memchr(f->text, 0, eof != NULL ? (size_t)(eof - f->text) : n) != NULL) {
        printf("%s is damaged (it holds zero bytes), so it was left as it is.\n", path);
        return 0;
    }
    if (eof != NULL) *eof = 0;
    for (p = f->text; *p; ) {
        char *end = strchr(p, '\n');
        if (f->count == MAX_LINES - 32) {
            printf("%s has too many lines to edit.\n", path);
            return 0;
        }
        f->line[f->count++] = p;
        if (end == NULL) break;
        *end = 0;
        if (end > p && end[-1] == '\r') end[-1] = 0;
        p = end + 1;
    }
    return 1;
}

static int write_lines(const char *path, const Lines *f)
{
    FILE *out = fopen(path, "wb");
    int i;
    if (out == NULL) return 0;
    for (i = 0; i < f->count; i++) fprintf(out, "%s\r\n", f->line[i]);
    return fclose(out) == 0;
}

static void insert_line(Lines *f, int at, const char *s)
{
    int i;
    if (f->count >= MAX_LINES) return;
    for (i = f->count; i > at; i--) f->line[i] = f->line[i - 1];
    f->line[at] = s;
    f->count++;
}

static void remove_line(Lines *f, int at)
{
    int i;
    for (i = at; i < f->count - 1; i++) f->line[i] = f->line[i + 1];
    f->count--;
}

static int ours(const char *s)
{
    return strnicmp(s, OFF_MARK, strlen(OFF_MARK)) != 0
        && (stristr(s, "\\VIRARTH\\") != NULL || stristr(s, CD_NAME) != NULL);
}

/* Drops the lines we added; with restore, also brings back the lines we turned off. */
static void remove_ours(Lines *f, int restore)
{
    int i;
    for (i = 0; i < f->count; ) {
        if (ours(f->line[i])) { remove_line(f, i); continue; }
        if (restore && strnicmp(f->line[i], OFF_MARK, strlen(OFF_MARK)) == 0)
            f->line[i] += strlen(OFF_MARK);
        i++;
    }
}

static void save_original(const char *path, const char *name)
{
    char to[80];
    sprintf(to, DEST "\\%s", name);
    if (exists(path) && !exists(to)) copy_file(path, to);
}

/* The first word of a batch line, as a file name without its folder ("C:\DOS\MOUSE.COM /Y" -> "MOUSE.COM"). */
static void command_name(const char *s, char *name, int size)
{
    const char *start, *p;
    int n;
    while (*s == ' ' || *s == '\t' || *s == '@') s++;
    if (strnicmp(s, "LH ", 3) == 0) s += 3;
    else if (strnicmp(s, "LOADHIGH ", 9) == 0) s += 9;
    while (*s == ' ') s++;
    for (start = p = s; *p && *p != ' ' && *p != '\t' && *p != '/'; p++)
        if (*p == '\\' || *p == ':') start = p + 1;
    n = (int)(p - start) < size - 1 ? (int)(p - start) : size - 1;
    memcpy(name, start, n);
    name[n] = 0;
}

static char g_cdex[80];
static int g_ownCdex;                       /* the Tools' own SHSUCDX */
static char g_win[80];

/* The DOS's own MSCDEX (or FreeDOS' SHSUCDX), else the SHSUCDX on the Tools floppy. */
static void find_cdex(void)
{
    static const char *const paths[] = {
        "C:\\DOS\\MSCDEX.EXE", "C:\\MSDOS\\MSCDEX.EXE", "C:\\WINDOWS\\MSCDEX.EXE",
        "C:\\FREEDOS\\BIN\\SHSUCDX.COM", "C:\\FDOS\\BIN\\SHSUCDX.COM",
    };
    char own[100];
    int i;
    g_cdex[0] = 0;
    g_ownCdex = 0;
    for (i = 0; i < sizeof paths / sizeof paths[0]; i++)
        if (exists(paths[i])) { strcpy(g_cdex, paths[i]); return; }
    sprintf(own, "%sSHSUCDX.COM", g_from);
    if (exists(own)) {
        strcpy(g_cdex, DEST "\\SHSUCDX.COM");
        g_ownCdex = 1;
    }
}

static void find_windows(void)
{
    char path[200], test[100];
    const char *env = getenv("PATH");
    char *dir;

    g_win[0] = 0;
    strcpy(path, "C:\\WINDOWS;");
    if (env != NULL) strncat(path, env, sizeof path - strlen(path) - 1);
    for (dir = strtok(path, ";"); dir != NULL; dir = strtok(NULL, ";")) {
        size_t n = strlen(dir);
        if (n == 0 || n > 60) continue;
        if (dir[n - 1] == '\\') dir[n - 1] = 0;
        sprintf(test, "%s\\WIN.COM", dir);
        if (!exists(test)) continue;
        sprintf(test, "%s\\SYSTEM.INI", dir);
        if (!exists(test)) continue;
        /* Windows 95+: has a COMMAND folder */
        sprintf(test, "%s\\COMMAND", dir);
        if (exists(test)) continue;
        strcpy(g_win, dir);
        return;
    }
}

/* Older Tools turned EMM386 off (REM + a NOEMS copy); put the original line back. */
static int emm386_line(const char *s)
{
    return stristr(s, "EMM386.EXE") != NULL && strnicmp(s, "REM", 3) != 0;
}

static void restore_emm386(Lines *f, int install)
{
    int i;
    for (i = 0; i < f->count; i++) {
        if (strnicmp(f->line[i], OFF_MARK, strlen(OFF_MARK)) != 0 || stristr(f->line[i], "EMM386.EXE") == NULL)
            continue;
        if (i + 1 < f->count && emm386_line(f->line[i + 1])) remove_line(f, i + 1);
        f->line[i] += strlen(OFF_MARK);
        if (install) printf("CONFIG.SYS: EMM386 with EMS again (Virarth's QEMU runs it)\n");
    }
}

/* LASTDRIVE=Z (for VIRSF) can't name C:\VIRARTH, so LASTDRV.INI records that we added it. */
#define LASTDRV_FILE DEST "\\LASTDRV.INI"

static int lastdrive_line(const char *s)
{
    while (*s == ' ' || *s == '\t') s++;
    return strnicmp(s, "LASTDRIVE", 9) == 0 && (s[9] == '=' || s[9] == ' ' || s[9] == '\t');
}

static void drop_our_lastdrive(Lines *f)
{
    int i;
    if (!exists(LASTDRV_FILE)) return;
    for (i = 0; i < f->count; i++)
        if (lastdrive_line(f->line[i]) && toupper((unsigned char)f->line[i][strlen(f->line[i]) - 1]) == 'Z') {
            remove_line(f, i);
            break;
        }
}

static int edit_config(int install, int cd)
{
    static char device[80], off[140];
    Lines f;
    int i, sections = 0, have = -1;
    FILE *note;

    if (!read_lines("C:\\CONFIG.SYS", &f)) return 0;
    restore_emm386(&f, install);
    drop_our_lastdrive(&f);
    remove_ours(&f, !install);
    if (!install) {
        remove(LASTDRV_FILE);
        return write_lines("C:\\CONFIG.SYS", &f);
    }
    /* with a startup menu, only [common] applies to every choice */
    for (i = 0; i < f.count; i++) {
        if (f.line[i][0] == '[') sections = 1;
        if (lastdrive_line(f.line[i])) have = i;
    }
    if (sections && (f.count == 0 || stricmp(f.line[f.count - 1], "[COMMON]") != 0)) f.line[f.count++] = "[COMMON]";
    if (cd) {
        sprintf(device, "DEVICE=" DEST "\\XCDROM.SYS /D:" CD_NAME);
        f.line[f.count++] = device;
    }
    if (have < 0 || toupper((unsigned char)f.line[have][strlen(f.line[have]) - 1]) != 'Z') {
        if (have >= 0) {
            sprintf(off, OFF_MARK "%.120s", f.line[have]);
            f.line[have] = off;
        }
        f.line[f.count++] = "LASTDRIVE=Z";
        if ((note = fopen(LASTDRV_FILE, "w")) != NULL) {
            fprintf(note, "LASTDRIVE=Z in CONFIG.SYS was added by INSTALL (INSTALL /U removes it)\n");
            fclose(note);
        }
    }
    return write_lines("C:\\CONFIG.SYS", &f);
}

static int edit_autoexec(int install, int cd)
{
    static char cdex[100];
    static char off[MAX_LINES / 4][140];
    Lines f;
    int i, at = 0, offs = 0;
    char name[16];

    if (!read_lines("C:\\AUTOEXEC.BAT", &f)) return 0;
    remove_ours(&f, !install);
    if (install) {
        for (i = 0; i < f.count && offs < MAX_LINES / 4; i++) {
            command_name(f.line[i], name, sizeof name);
            if (stricmp(name, "MOUSE") == 0 || stricmp(name, "MOUSE.COM") == 0 || stricmp(name, "MOUSE.EXE") == 0
                || stricmp(name, "CTMOUSE") == 0 || stricmp(name, "CTMOUSE.EXE") == 0) {
                sprintf(off[offs], OFF_MARK "%.120s", f.line[i]);
                f.line[i] = off[offs++];
                printf("Turned off the other mouse driver in AUTOEXEC.BAT: %s\n", f.line[i] + strlen(OFF_MARK));
            }
        }
        /* after @ECHO/PATH/PROMPT/SET, before anything that could start Windows */
        while (at < f.count && (strnicmp(f.line[at], "@ECHO", 5) == 0 || strnicmp(f.line[at], "PATH", 4) == 0
                                || strnicmp(f.line[at], "PROMPT", 6) == 0 || strnicmp(f.line[at], "SET ", 4) == 0))
            at++;
        insert_line(&f, at, DEST "\\VBMOUSE.EXE");
        if (cd) {
            sprintf(cdex, "%s /D:" CD_NAME "%s", g_cdex, g_ownCdex ? " /Q" : "");
            insert_line(&f, at, cdex);
        }
        /* after the CD driver, so the shared folder takes the last letter */
        insert_line(&f, at + (cd ? 2 : 1), DEST "\\VIRSF.EXE /Q");
    }
    return write_lines("C:\\AUTOEXEC.BAT", &f);
}

static int other_cdex(void)
{
    Lines f;
    int i, found = 0;
    char name[16];
    if (!read_lines("C:\\AUTOEXEC.BAT", &f)) return 0;
    for (i = 0; i < f.count && !found; i++) {
        command_name(f.line[i], name, sizeof name);
        if (!ours(f.line[i]) && (strnicmp(name, "MSCDEX", 6) == 0 || strnicmp(name, "SHSUCDX", 7) == 0)) found = 1;
    }
    free(f.text);
    return found;
}

/* Japanese Windows 3.1 Setup writes "[boot]" with trailing spaces. */
static int is_section(const char *s, const char *section)
{
    size_t n = strlen(section);
    while (*s == ' ' || *s == '\t') s++;
    if (s[0] != '[' || strnicmp(s + 1, section, n) != 0 || s[1 + n] != ']') return 0;
    for (s += 2 + n; *s == ' ' || *s == '\t'; s++) ;
    return *s == 0;
}

static void ini_set(Lines *f, const char *section, const char *key, const char *value, char *line, char *old)
{
    int i, in = 0, end = -1;
    size_t k = strlen(key);

    old[0] = 0;
    sprintf(line, "%s=%s", key, value);
    for (i = 0; i < f->count; i++) {
        const char *s = f->line[i];
        if (s[0] == '[') {
            if (in) { end = i; break; }
            in = is_section(s, section);
            continue;
        }
        if (in && strnicmp(s, key, k) == 0 && (s[k] == '=' || s[k] == ' ')) {
            const char *v = strchr(s, '=');
            if (v != NULL) strcpy(old, v + 1);
            f->line[i] = line;
            return;
        }
    }
    if (in) insert_line(f, end < 0 ? f->count : end, line);
}

static int find_section(const Lines *f, const char *section)
{
    int i;
    for (i = 0; i < f->count; i++)
        if (is_section(f->line[i], section)) return i;
    return -1;
}

static int find_in_section(const Lines *f, const char *section, const char *s)
{
    int i = find_section(f, section);
    if (i < 0) return -1;
    for (i++; i < f->count && f->line[i][0] != '['; i++) {
        const char *a = f->line[i], *b = s;
        for (;;) {
            while (*a == ' ' || *a == '\t') a++;
            while (*b == ' ') b++;
            if (*a == 0 || *b == 0 || toupper((unsigned char)*a) != toupper((unsigned char)*b)) break;
            a++, b++;
        }
        if (*a == 0 && *b == 0) return i;
    }
    return -1;
}

static void ini_add(Lines *f, const char *section, const char *s)
{
    int i = find_section(f, section);
    if (i < 0 || find_in_section(f, section, s) >= 0) return;
    for (i++; i < f->count && f->line[i][0] != '['; i++) ;
    while (i > 0 && f->line[i - 1][0] == 0) i--;
    insert_line(f, i, s);
}

static void ini_remove(Lines *f, const char *section, const char *s)
{
    int i;
    while ((i = find_in_section(f, section, s)) >= 0) remove_line(f, i);
}

/* the replaced driver is kept in DEST\<keepName> for INSTALL /U */
static void set_driver(Lines *f, const char *key, const char *value, const char *desc, const char *keepName)
{
    static char lines[4][100], olds[2][100];
    static int used;
    char saved[100];
    FILE *keep;
    char *line = lines[used], *dline = lines[used + 1], *old = olds[0], *oldDesc = olds[1];

    used = (used + 2) % 4;
    sprintf(saved, DEST "\\%s", keepName);
    ini_set(f, "boot", key, value, line, old);
    ini_set(f, "boot.description", key, desc, dline, oldDesc);
    if (stricmp(old, value) != 0 && (keep = fopen(saved, "w")) != NULL) {
        fprintf(keep, "%s\n%s\n", old, oldDesc);
        fclose(keep);
    }
}

static void restore_driver(Lines *f, const char *key, const char *was, const char *wasDesc, const char *keepName)
{
    static char lines[4][100], vals[4][100];
    static int used;
    char saved[100], old[100];
    FILE *keep;
    char *v = vals[used], *d = vals[used + 1];

    strcpy(v, was);
    strcpy(d, wasDesc);
    sprintf(saved, DEST "\\%s", keepName);
    if ((keep = fopen(saved, "r")) != NULL) {
        if (fgets(v, 100, keep) != NULL) v[strcspn(v, "\r\n")] = 0;
        if (fgets(d, 100, keep) != NULL) d[strcspn(d, "\r\n")] = 0;
        fclose(keep);
    }
    ini_set(f, "boot", key, v, lines[used], old);
    ini_set(f, "boot.description", key, d, lines[used + 1], old);
    used = (used + 2) % 4;
}

/* Bochs VBE (DISPI) registers: QEMU's std VGA, not Cirrus */
static int have_dispi(void)
{
    unsigned id;
    outpw(0x1CE, 0);
    id = inpw(0x1CF);
    return id >= 0xB0C0 && id <= 0xB0CF;
}

static int have_sb(void)
{
    int i;
    outp(0x226, 1);
    for (i = 0; i < 100; i++) inp(0x226);            /* ~3 us or more */
    outp(0x226, 0);
    for (i = 0; i < 10000; i++)
        if ((inp(0x22E) & 0x80) && inp(0x22A) == 0xAA) return 1;
    return 0;
}

static int g_display, g_sound;

/* Windows' own drivers (not redistributable): from SYSTEM or the user's Windows CD / disks */
static const char *const g_sbFiles[] = { "SNDBLST2.DRV", "VSBD.386", "MSADLIB.DRV", "VADLIBD.386" };
#define SB_FILES (sizeof g_sbFiles / sizeof g_sbFiles[0])

static int expand_file(const char *from, const char *to)
{
    char cmd[200];
    if (!exists("C:\\DOS\\EXPAND.EXE")) return 0;
    sprintf(cmd, "C:\\DOS\\EXPAND.EXE %s %s >NUL", from, to);
    system(cmd);
    return exists(to);
}

static int fetch_windows_file(const char *name, const char *to)
{
    static const char *const dirs[] = { "\\WINDOWS\\", "\\WINDOWS\\SYSTEM\\", "\\", "\\WIN31\\", "\\DISK1\\",
                                        "\\DISK2\\", "\\DISK3\\", "\\DISK4\\", "\\DISK5\\", "\\DISK6\\" };
    char path[100], packed[20];
    int drive, i;

    if (exists(to)) return 1;
    strcpy(packed, name);
    packed[strlen(packed) - 1] = '_';
    for (drive = 'C'; drive <= 'Z'; drive++) {
        struct diskfree_t disk;
        if (_dos_getdiskfree(drive - 'A' + 1, &disk) != 0) continue;
        for (i = 0; i < sizeof dirs / sizeof dirs[0]; i++) {
            sprintf(path, "%c:%s%s", drive, dirs[i], name);
            if (exists(path)) return copy_file(path, to);
            sprintf(path, "%c:%s%s", drive, dirs[i], packed);
            if (exists(path)) return expand_file(path, to);
        }
    }
    return 0;
}

static int fetch_from_a(const char *name, const char *to)
{
    char path[40];
    sprintf(path, "A:\\%s", name);
    if (exists(path)) return copy_file(path, to);
    path[strlen(path) - 1] = '_';
    return exists(path) && expand_file(path, to);
}

/* SETUP.INF: "4:sndblst2.drv" and [disks] 4 =. ,"label" (too large for read_lines) */
static int windows_disk(const char *name, char *label, int size)
{
    static char line[300];
    char inf[100], *s;
    FILE *in;
    int disk = 0, n;

    label[0] = 0;
    sprintf(inf, "%s\\SYSTEM\\SETUP.INF", g_win);
    if ((in = fopen(inf, "r")) == NULL) return 0;
    while (disk == 0 && fgets(line, sizeof line, in) != NULL) {
        for (s = line; (s = (char *)stristr(s, name)) != NULL; s++)
            if (s > line + 1 && s[-1] == ':' && isdigit((unsigned char)s[-2])) {
                const char *d = s - 2;
                while (d > line && isdigit((unsigned char)d[-1])) d--;
                disk = atoi(d);
                break;
            }
    }
    rewind(in);
    while (disk != 0 && fgets(line, sizeof line, in) != NULL) {
        for (s = line; *s == ' ' || *s == '\t'; s++) ;
        if (!isdigit((unsigned char)*s) || atoi(s) != disk || (s = strchr(s, '"')) == NULL) continue;
        n = (int)(strcspn(s + 1, "\"") < (size_t)size - 1 ? strcspn(s + 1, "\"") : (size_t)size - 1);
        memcpy(label, s + 1, n);
        label[n] = 0;
        break;
    }
    fclose(in);
    return disk;
}

/* Returns how many sound driver files are still missing. */
static int ask_windows_disks(void)
{
    char to[100], label[80];
    int i, j, disk, missing = 0;

    for (i = 0; i < SB_FILES; i++) {
        sprintf(to, "%s\\SYSTEM\\%s", g_win, g_sbFiles[i]);
        if (exists(to)) continue;
        disk = windows_disk(g_sbFiles[i], label, sizeof label);
        for (;;) {
            int key;
            if (disk != 0)
                printf("\nSound: put Windows 3.1 disk %d%s%s%s into drive A:\n", disk,
                       label[0] ? " (" : "", label, label[0] ? ")" : "");
            else
                printf("\nSound: put the Windows 3.1 disk that has %s into drive A:\n", g_sbFiles[i]);
            printf("  (in Virarth: insert its image into the floppy drive), then press Enter.\n"
                   "  Esc: no sound for now.\n");
            while ((key = getch()) != '\r' && key != 27) ;
            if (key == 27) {
                for (; i < SB_FILES; i++) {
                    sprintf(to, "%s\\SYSTEM\\%s", g_win, g_sbFiles[i]);
                    if (!exists(to)) missing++;
                }
                return missing;
            }
            if (fetch_from_a(g_sbFiles[i], to)) break;
            printf("  %s is not on the disk in drive A:.\n", g_sbFiles[i]);
        }
        for (j = i + 1; j < SB_FILES; j++) {
            sprintf(to, "%s\\SYSTEM\\%s", g_win, g_sbFiles[j]);
            if (!exists(to)) fetch_from_a(g_sbFiles[j], to);
        }
    }
    return 0;
}

static int edit_system_ini(int install)
{
    static char ini[100], line[6][100], old[100];
    Lines f;
    FILE *keep;

    sprintf(ini, "%s\\SYSTEM.INI", g_win);
    if (!read_lines(ini, &f)) return 0;
    if (find_section(&f, "boot") < 0) {
        printf("%s has no [boot] section (damaged or empty?), so it was left as it is.\n", ini);
        return 0;
    }
    if (install) {
        set_driver(&f, "mouse.drv", "vbmouse.drv", "VBMouse int33 absolute mouse driver", "MOUSE.INI");
        if (g_display) {
            set_driver(&f, "display.drv", "winvbe.drv", "WINVBE VESA display driver (Virarth)", "DISPLAY.INI");
            ini_add(&f, "386Enh", "device=winvbe.386");
            /* 256 colours for palette-based games; the user's own settings stay */
            if (find_section(&f, "WINVBE") < 0) {
                f.line[f.count++] = "";
                f.line[f.count++] = "[WINVBE]";
                f.line[f.count++] = "Width=1024";
                f.line[f.count++] = "Height=768";
                f.line[f.count++] = "Depth=8";
            }
        } else if (exists(DEST "\\DISPLAY.INI")) {
            /* WINVBE breaks the screen on Cirrus: back to the earlier driver */
            restore_driver(&f, "display.drv", "vga.drv", "VGA", "DISPLAY.INI");
            ini_remove(&f, "386Enh", "device=winvbe.386");
            remove(DEST "\\DISPLAY.INI");
            g_display = -1;
        }
        if (g_sound) {
            static char oldMidi[100];
            FILE *keep;
            ini_set(&f, "drivers", "wave", "sndblst2.drv", line[0], old);
            ini_set(&f, "drivers", "midi", "msadlib.drv", line[1], oldMidi);
            if (stricmp(old, "sndblst2.drv") != 0 && (keep = fopen(DEST "\\SOUND.INI", "w")) != NULL) {
                fprintf(keep, "%s\n%s\n", old, oldMidi);
                fclose(keep);
            }
            ini_add(&f, "386Enh", "device=vsbd.386");
            ini_add(&f, "386Enh", "device=vadlibd.386");
            /* QEMU's sb16: 220h, IRQ 5, DMA 1 */
            if (find_section(&f, "sndblst.drv") < 0) {
                f.line[f.count++] = "";
                f.line[f.count++] = "[sndblst.drv]";
            }
            ini_set(&f, "sndblst.drv", "port", "220", line[2], old);
            ini_set(&f, "sndblst.drv", "int", "5", line[3], old);
        }
    } else {
        restore_driver(&f, "mouse.drv", "mouse.drv", "Microsoft, or IBM PS/2", "MOUSE.INI");
        if (exists(DEST "\\DISPLAY.INI")) {
            restore_driver(&f, "display.drv", "vga.drv", "VGA", "DISPLAY.INI");
            ini_remove(&f, "386Enh", "device=winvbe.386");
            remove(DEST "\\DISPLAY.INI");
        }
        if ((keep = fopen(DEST "\\SOUND.INI", "r")) != NULL) {
            static char was[2][100];
            int k;
            for (k = 0; k < 2; k++)
                if (fgets(was[k], 100, keep) != NULL) was[k][strcspn(was[k], "\r\n")] = 0;
            fclose(keep);
            ini_remove(&f, "drivers", "wave=sndblst2.drv");
            ini_remove(&f, "drivers", "midi=msadlib.drv");
            if (was[0][0]) ini_set(&f, "drivers", "wave", was[0], line[0], old);
            if (was[1][0]) ini_set(&f, "drivers", "midi", was[1], line[1], old);
            ini_remove(&f, "386Enh", "device=vsbd.386");
            ini_remove(&f, "386Enh", "device=vadlibd.386");
            remove(DEST "\\SOUND.INI");
        }
    }
    return write_lines(ini, &f);
}

#define AGENT16 DEST "\\VIRAGT16.EXE"

static int edit_win_ini(int install)
{
    static char ini[100], line[300], old[300], val[300];
    Lines f;
    const char *p;
    size_t n = strlen(AGENT16);

    sprintf(ini, "%s\\WIN.INI", g_win);
    if (!read_lines(ini, &f)) return 0;
    if (find_section(&f, "windows") < 0) return 0;
    ini_set(&f, "windows", "load", "", line, old);          /* line is f's load= line from now on */
    val[0] = 0;
    for (p = old; *p; ) {
        const char *w;
        while (*p == ' ' || *p == '\t') p++;
        for (w = p; *p && *p != ' ' && *p != '\t'; p++) ;
        if (p == w || ((size_t)(p - w) == n && strnicmp(w, AGENT16, n) == 0)) continue;
        if (val[0]) strcat(val, " ");
        strncat(val, w, p - w);
    }
    if (install) {
        if (val[0]) strcat(val, " ");
        strcat(val, AGENT16);
    }
    sprintf(line, "load=%s", val);
    return write_lines(ini, &f);
}

static int copy_in(const char *name, const char *to)
{
    char from[100];
    sprintf(from, "%s%s", g_from, name);
    if (stricmp(from, to) == 0) return 1;
    if (copy_file(from, to)) return 1;
    printf("Could not copy %s to %s\n", from, to);
    if (!exists(from)) printf("Put the Virarth Tools floppy in drive A: and run A:\\INSTALL.\n");
    return 0;
}

static int install(void)
{
    static const char *const files[] = { "INSTALL.EXE", "VBMOUSE.EXE", "VBMOUSE.EN", "XCDROM.SYS", "README.TXT",
                                         "VIRSF.EXE", "VIRSF.TXT" };
    char to[100];
    int i, cd;

    struct diskfree_t disk;
    if (_dos_getdiskfree(3, &disk) != 0) { printf("There is no drive C: to install to.\n"); return 1; }
    mkdir(DEST);
    save_original("C:\\CONFIG.SYS", "CONFIG.ORG");
    save_original("C:\\AUTOEXEC.BAT", "AUTOEXEC.ORG");
    for (i = 0; i < sizeof files / sizeof files[0]; i++) {
        sprintf(to, DEST "\\%s", files[i]);
        if (!copy_in(files[i], to)) return 1;
    }

    find_cdex();
    cd = g_cdex[0] != 0 && !other_cdex();
    if (cd && g_ownCdex && !copy_in("SHSUCDX.COM", g_cdex)) return 1;
    if (!edit_config(1, cd) || !edit_autoexec(1, cd)) { printf("Could not change CONFIG.SYS / AUTOEXEC.BAT.\n"); return 1; }
    printf("Mouse integration: " DEST "\\VBMOUSE.EXE (AUTOEXEC.BAT)\n");
    if (cd)
        printf("CD drive: XCDROM.SYS (CONFIG.SYS) and %s (AUTOEXEC.BAT)%s\n", g_cdex,
               g_ownCdex ? ",\n  FreeDOS' MSCDEX substitute: this DOS has no MSCDEX" : "");
    else if (g_cdex[0] != 0)
        printf("CD drive: left as it is (AUTOEXEC.BAT already loads a CD driver)\n");
    else
        printf("CD drive: not set up (no MSCDEX, and no SHSUCDX.COM next to INSTALL)\n");
    printf("Shared folder: VIRSF.EXE (AUTOEXEC.BAT) with LASTDRIVE=Z (CONFIG.SYS):\n"
           "  the host's folder is the last drive letter, when the VM shares one\n");

    find_windows();
    if (g_win[0] != 0) {
        save_original(strcat(strcpy(to, g_win), "\\SYSTEM.INI"), "SYSTEM.ORG");
        save_original(strcat(strcpy(to, g_win), "\\WIN.INI"), "WIN.ORG");
        if (!copy_in("VIRAGT16.EXE", AGENT16)) return 1;
        if (!edit_win_ini(1)) { printf("Could not change WIN.INI.\n"); return 1; }
        printf("Windows: agent VIRAGT16.EXE (WIN.INI load=): clipboard, clock, shutdown\n");
        sprintf(to, "%s\\SYSTEM\\VBMOUSE.DRV", g_win);
        if (!copy_in("VBMOUSE.DRV", to)) return 1;

        g_display = have_dispi();
        if (g_display) {
            sprintf(to, "%s\\SYSTEM\\WINVBE.DRV", g_win);
            if (!copy_in("WINVBE.DRV", to)) return 1;
            sprintf(to, "%s\\SYSTEM\\WINVBE.386", g_win);
            if (!copy_in("WINVBE.386", to)) return 1;
        }

        if (have_sb()) {
            int missing = 0;
            for (i = 0; i < SB_FILES; i++) {
                sprintf(to, "%s\\SYSTEM\\%s", g_win, g_sbFiles[i]);
                if (!fetch_windows_file(g_sbFiles[i], to)) missing++;
            }
            if (missing) missing = ask_windows_disks();
            g_sound = !missing;
            if (missing)
                printf("Sound: left as it is (Windows 3.1's Sound Blaster driver was not found).\n"
                       "  Put the Windows 3.1 CD or disks in and run INSTALL again.\n");
        }

        if (!edit_system_ini(1)) { printf("Could not change SYSTEM.INI.\n"); return 1; }
        printf("Windows (%s): mouse driver VBMOUSE.DRV (SYSTEM.INI)\n", g_win);
        if (g_display > 0)
            printf("Windows: display driver WINVBE.DRV, 1024x768 with 256 colours\n"
                   "  (to change it: SYSTEM.INI [WINVBE] Width, Height, Depth)\n");
        else
            printf("Windows: display driver %s (the VM's VGA is not std).\n"
                   "  Virarth sets the VGA to std when it inserts the Tools; QEMU takes it when the\n"
                   "  VM is powered off and started again. Then run INSTALL again for WINVBE.\n",
                   g_display < 0 ? "back to the one before WINVBE" : "left as it is");
        if (g_sound)
            printf("Windows: sound with Windows' Sound Blaster 1.5 and Ad Lib drivers (220h, IRQ 5)\n");
        else if (!have_sb())
            printf("Windows: no Sound Blaster found (turn the VM's sound on), sound left as it is\n");
    } else {
        /* with VBMOUSE on, Windows Setup's own mouse driver gets only QEMU's dummy PS/2 packets */
        printf("Windows: not found. To install Windows 3.1 now, first run\n"
               "  " DEST "\\VBMOUSE INTEG OFF\n"
               "(else the mouse in Windows Setup only moves sideways and then stops),\n"
               "and run A:\\INSTALL from the Tools floppy again when Windows is in\n"
               "(the Windows parts were not installed).\n");
    }
    printf("\nDone. Restart the computer (Ctrl+Alt+Del) to use Virarth Tools.\n"
           "The original files are in " DEST " (*.ORG). INSTALL /U undoes the changes.\n");
    return 0;
}

static int uninstall(void)
{
    if (!edit_config(0, 0) || !edit_autoexec(0, 0)) { printf("Could not change CONFIG.SYS / AUTOEXEC.BAT.\n"); return 1; }
    find_windows();
    if (g_win[0] != 0 && (!edit_system_ini(0) || !edit_win_ini(0))) { printf("Could not change SYSTEM.INI / WIN.INI.\n"); return 1; }
    printf("Removed Virarth Tools from CONFIG.SYS and AUTOEXEC.BAT%s.\n"
           "Restart the computer (Ctrl+Alt+Del). The files in " DEST " can be deleted.\n",
           g_win[0] != 0 ? ", SYSTEM.INI and WIN.INI" : "");
    return 0;
}

/* no "Abort, Retry, Fail?" for an empty CD drive while searching drives */
static int __far on_hard_error(unsigned deverr, unsigned errcode, unsigned __far *devhdr)
{
    (void)deverr; (void)errcode; (void)devhdr;
    return _HARDERR_FAIL;
}

int main(int argc, char **argv)
{
    char *slash;

    _harderr(on_hard_error);

    strncpy(g_fromBuf, argv[0], sizeof g_fromBuf - 1);
    if ((slash = strrchr(g_fromBuf, '\\')) != NULL) slash[1] = 0;
    else g_fromBuf[0] = 0;
    g_from = g_fromBuf;

    printf("Virarth Tools B 2.0 for MS-DOS and Windows 3.1\n\n");
    if (argc > 1 && (stricmp(argv[1], "/U") == 0 || stricmp(argv[1], "-U") == 0)) return uninstall();
    if (argc > 1) { printf("usage: INSTALL [/U]\n"); return 1; }
    return install();
}
