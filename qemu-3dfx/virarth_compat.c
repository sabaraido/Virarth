/* Virarth: plain basename() for the guest wrappers. mingw-w64's libgen version (via
 * do_get_path_info) is built with SSE2, which faults on the emulated Pentium II. */
char *basename(char *name)
{
    char *p, *base = name;

    if (!name || !*name)
        return name;
    for (p = name; *p; p++)
        if (*p == '/' || *p == '\\' || *p == ':')
            base = p + 1;
    return base;
}
