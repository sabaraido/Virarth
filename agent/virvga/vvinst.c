/* VVINST.EXE: installs VIRVGA.INF (next to this program) for QEMU's std VGA on Windows 2000 / XP. */
#include <windows.h>
#include <setupapi.h>
#include <newdev.h>

#define HWID "PCI\\VEN_1234&DEV_1111"

/* The card's first hardware ID: Windows 2000 matches UpdateDriverForPlugAndPlayDevices against hardware IDs only. */
static BOOL FindCard(char *id, DWORD size)
{
    HDEVINFO set = SetupDiGetClassDevsA(NULL, "PCI", NULL, DIGCF_ALLCLASSES | DIGCF_PRESENT);
    SP_DEVINFO_DATA dev;
    DWORD i, n = lstrlenA(HWID);
    BOOL found = FALSE;
    if (set == INVALID_HANDLE_VALUE) return FALSE;
    dev.cbSize = sizeof dev;
    for (i = 0; !found && SetupDiEnumDeviceInfo(set, i, &dev); i++) {
        char save;
        if (!SetupDiGetDeviceRegistryPropertyA(set, &dev, SPDRP_HARDWAREID, NULL, (BYTE *)id, size, NULL)) continue;
        if ((DWORD)lstrlenA(id) < n) continue;
        save = id[n];
        id[n] = 0;
        found = lstrcmpiA(id, HWID) == 0;
        id[n] = save;
    }
    SetupDiDestroyDeviceInfoList(set);
    return found;
}

/* No C runtime (zig's needs the Universal CRT, which 2000 / XP lack): this is the entry. */
static int Run(void)
{
    char inf[MAX_PATH], *slash = NULL, *p;
    char id[512];
    BOOL reboot = FALSE;
    DWORD err;

    GetModuleFileNameA(NULL, inf, sizeof inf);
    for (p = inf; *p; p++) if (*p == '\\') slash = p;
    if (!slash) return 1;
    lstrcpyA(slash + 1, "VIRVGA.INF");

    if (!FindCard(id, sizeof id)) lstrcpyA(id, HWID);
    if (UpdateDriverForPlugAndPlayDevicesA(NULL, id, inf, INSTALLFLAG_FORCE, &reboot)) {
        MessageBoxA(NULL, reboot
            ? "Virarth VGA was installed. Restart Windows to use it."
            : "Virarth VGA was installed.", "Virarth VGA", MB_ICONINFORMATION);
        return 0;
    }
    err = GetLastError();
    {
        char msg[160];
        wsprintfA(msg, err == ERROR_NO_SUCH_DEVINST
            ? "No standard VGA was found (error %lu). Set the VM's display to standard VGA first."
            : "Virarth VGA could not be installed (error 0x%08lX).", err);
        MessageBoxA(NULL, msg, "Virarth VGA", MB_ICONERROR);
    }
    return 1;
}

void WINAPI entry(void)
{
    ExitProcess(Run());
}
