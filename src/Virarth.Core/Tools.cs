using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Virarth;

/// <summary>Builds the Virarth Tools CD (guest agent + autorun) with Windows' built-in IMAPI2.</summary>
public static class Tools
{
    public static string IsoPath(bool with3dfx) =>
        Path.Combine(VmStore.Home, "tools", with3dfx ? "virarth-tools-3dfx.iso" : "virarth-tools.iso");

    /// <summary>Whether path is one of the Tools CDs BuildIso writes.</summary>
    public static bool IsToolsIso(string path)
    {
        var full = Path.GetFullPath(path);
        return string.Equals(Path.GetDirectoryName(full), Path.GetDirectoryName(IsoPath(false)), StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(full).StartsWith("virarth-tools", StringComparison.OrdinalIgnoreCase)
            && full.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns IsoPath, or IsoPath with "-2", "-3"... when a running VM holds the old CD open.</summary>
    public static string BuildIso(bool with3dfx)
    {
        // The last CD is used again while the Tools files are the same (IMAPI takes seconds).
        var stamp = IsoPath(with3dfx) + ".stamp";
        var key = StampKey(with3dfx);
        try
        {
            if (File.ReadAllLines(stamp) is [var k, var last] && k == key && File.Exists(last)) return last;
        }
        catch (IOException) { }
        var built = Build(with3dfx);
        try { File.WriteAllLines(stamp, [key, built]); }
        catch (IOException) { }
        return built;
    }

    static string StampKey(bool with3dfx)
    {
        var tools = Path.Combine(AppContext.BaseDirectory, "tools");
        var files = Directory.Exists(tools) ? Directory.GetFiles(tools, "*", SearchOption.AllDirectories) : [];
        long newest = Environment.ProcessPath is { } exe ? File.GetLastWriteTimeUtc(exe).Ticks : 0, size = 0;
        foreach (var f in files)
        {
            var info = new FileInfo(f);
            newest = Math.Max(newest, info.LastWriteTimeUtc.Ticks);
            size += info.Length;
        }
        return $"{AgentBridge.ToolsRelease}|{with3dfx}|{files.Length}|{size}|{newest}";
    }

    static string Build(bool with3dfx)
    {
        var agent = Path.Combine(AppContext.BaseDirectory, "tools", "VIRAGT.EXE");
        if (!File.Exists(agent))
            throw new VirarthException($"Guest agent not found: {agent} (build it with agent\\build.ps1)");

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var stage = Path.Combine(Path.GetTempPath(), $"virarth-tools-{Environment.ProcessId}");
        Directory.CreateDirectory(stage);
        string written;
        try
        {
            File.Copy(agent, Path.Combine(stage, "VIRAGT.EXE"), true);
            // Optional: lets the agent halt the CPU when the guest is idle.
            var vxd = Path.Combine(AppContext.BaseDirectory, "tools", "VIRHLT.VXD");
            if (File.Exists(vxd)) File.Copy(vxd, Path.Combine(stage, "VIRHLT.VXD"), true);
            // vmdisp9x: the Windows 9x display driver for -vga std.
            CopyFolder("display", "DISPLAY");
            // Virarth VGA: the NT 4.0 / 2000 / XP display driver for -vga std.
            CopyFolder("virvga", "VIRVGA");
            if (with3dfx)
            {
                CopyFolder("3dfx", "3DFX");
                CopyD3D();
            }

            // wine9x under the names games load, with qemu-3dfx's OPENGL32.DLL; the installer parks them in VIRARTH\D3D
            // and optionally puts them in SYSTEM (DDRAW stays Windows' own).
            void CopyD3D()
            {
                var src = Path.Combine(AppContext.BaseDirectory, "tools", "wine9x");
                if (!Directory.Exists(src)) return;
                var dest = Directory.CreateDirectory(Path.Combine(stage, "D3D")).FullName;
                foreach (var (from, to) in new[] {
                    ("winedd.dll", "DDRAW.DLL"), ("wined8.dll", "D3D8.DLL"), ("wined9.dll", "D3D9.DLL"),
                    ("wined3d.dll", "WINED3D.DLL"), ("license.txt", "LICENSE.TXT"), ("COPYING.LIB", "COPYING.LIB"),
                    ("readme.txt", "WINE9X.TXT"), ("version.txt", "VERSION.TXT"), ("SOURCE.TXT", "SOURCE.TXT") })
                    File.Copy(Path.Combine(src, from), Path.Combine(dest, to), true);
                File.Copy(Path.Combine(AppContext.BaseDirectory, "tools", "3dfx", "OPENGL32.DLL"),
                          Path.Combine(dest, "OPENGL32.DLL"), true);
            }

            void CopyFolder(string from, string to)
            {
                var src = Path.Combine(AppContext.BaseDirectory, "tools", from);
                if (!Directory.Exists(src)) return;
                var dest = Directory.CreateDirectory(Path.Combine(stage, to)).FullName;
                foreach (var file in Directory.GetFiles(src))
                    File.Copy(file, Path.Combine(dest, Path.GetFileName(file).ToUpperInvariant()), true);
            }
            File.WriteAllText(Path.Combine(stage, "AUTORUN.INF"),
                "[autorun]\r\nopen=VIRAGT.EXE /install\r\nicon=VIRAGT.EXE\r\n", Encoding.ASCII);
            // Japanese Windows 9x reads text files as Shift_JIS. The source may be checked out with
            // CRLF or LF, so line endings are normalized before matching {3DFX}.
            File.WriteAllText(Path.Combine(stage, "README.TXT"), $$"""
                Virarth Tools {{AgentBridge.ToolsRelease}}

                インストール: このCDを開くか、VIRAGT.EXE /install を実行してください。
                  開いた画面で、マウス統合などを使うかどうかを選べます（あとからホストの
                  Virarth の「仮想マシン設定」→「Virarth Tools」でも変えられます）。
                アンインストール: VIRAGT.EXE /uninstall

                できること:
                  - ホストとのクリップボード共有（テキスト）
                  - 起動時にホストの時刻へ合わせる
                  - ホストから virarthctl shutdown で正常にシャットダウン
                  - 何もしていないときにCPUを休ませる（VIRHLT.VXD）
                  - マウス統合（VM の画面にマウスが閉じ込められない）
                  - 画面ドライバ vmdisp9x（Windows 95/98/Me。DISPLAY フォルダ。MIT ライセンス、JHRobotics 作）
                    インストールの画面で「Faster display driver ...」を選ぶと（最初は選ばれている）、Virarth が
                    VM の画面を標準 VGA に切り替え、Windows がこのドライバを入れる（動画やゲームがなめらかになる）
                {3DFX}
                新しい版を入れるときも、このCDを開くだけで上書きされます。

                """.ReplaceLineEndings("\n").Replace("{3DFX}\n", with3dfx ? """
                  - 3D パススルー qemu-3dfx のゲスト側（3DFX フォルダ。GPL-2.0、
                    https://github.com/kjliew/qemu-3dfx、3DFX\SOURCE.TXT 参照）
                      Glide のゲーム: インストールで C:\WINDOWS\SYSTEM に入るので、そのまま動く
                  - DirectX（Direct3D・DirectDraw）を OpenGL に変えてホストの GPU で描く wine9x
                    （D3D フォルダ。LGPL-2.1、https://github.com/JHRobotics/wine9x、D3D\SOURCE.TXT 参照）
                    インストールの画面で「DirectX 8, DirectX 9 and OpenGL games ...」を選ぶと（最初は選ばれている）:
                      DirectX 8・9 と OpenGL のゲームは、そのまま動く（D3D8・D3D9・WINED3D・OPENGL32 の DLL を
                      C:\WINDOWS\SYSTEM に入れる。元のファイルは C:\WINDOWS\VIRARTH\D3DBAK に取っておき、
                      選ぶのをやめると元に戻る）
                      DirectX 7 以前のゲームは、C:\WINDOWS\VIRARTH\D3D の中のファイルを全部ゲームのフォルダへコピーする
                      （DDRAW.DLL は Windows のものを置き換えない。2D のゲームが動かなくなることがあるため）
                    選ばないと:
                      OpenGL のゲームは C:\WINDOWS\VIRARTH\OPENGL\OPENGL32.DLL を、DirectX のゲームは
                      C:\WINDOWS\VIRARTH\D3D の中のファイルを全部、ゲームのフォルダへコピーする
                      （うまく動かないゲームは、コピーした DLL を消せば元に戻る）
                    窓の中で動くゲームは、画面の色を High Color（16 ビット）以上にしておく


                """ : "\n").ReplaceLineEndings("\r\n"), Encoding.GetEncoding(932));

            var iso = IsoPath(with3dfx);
            Directory.CreateDirectory(Path.GetDirectoryName(iso)!);
            var temp = $"{iso}.{Environment.ProcessId}.tmp";
            WriteIso(stage, temp);
            written = PutInPlace(temp, iso);
        }
        finally
        {
            // IMAPI's file items keep the staged files open until their COM wrappers are finalized.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            try { Directory.Delete(stage, true); }
            catch (IOException) { }
        }
        return written;
    }

    /// <summary>Moves the new CD at temp to iso, or to the first of iso-2, iso-3... that no running VM has open; the
    /// copies no VM uses any more are deleted.</summary>
    static string PutInPlace(string temp, string iso)
    {
        var dir = Path.GetDirectoryName(iso)!;
        var stem = Path.GetFileNameWithoutExtension(iso);
        string? placed = null;
        try
        {
            for (var n = 1; n <= 20 && placed is null; n++)
            {
                var target = n == 1 ? iso : Path.Combine(dir, $"{stem}-{n}.iso");
                try
                {
                    File.Move(temp, target, true);
                    placed = target;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            if (placed is null)
                throw new VirarthException($"The Virarth Tools CD can't be written in {dir}: other VMs have all its copies in their CD drives. Eject them there and try again.");
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        // The copies of earlier runs that no VM has open go (a VM that still has one keeps it: deleting fails).
        for (var n = 2; n <= 20; n++)
        {
            var old = Path.Combine(dir, $"{stem}-{n}.iso");
            if (old == placed || !File.Exists(old)) continue;
            try { File.Delete(old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return placed;
    }

    /// <summary>The Tools for MS-DOS and Windows 3.1 come on a floppy: DOS can't read a CD before they are installed.</summary>
    public static string FloppyPath => Path.Combine(VmStore.Home, "tools", "virarth-tools-dos.img");

    /// <summary>Builds the MS-DOS / Windows 3.1 Tools floppy: INSTALL.EXE, VBADOS' mouse drivers and XCDROM.SYS.</summary>
    public static string BuildFloppy()
    {
        var src = Path.Combine(AppContext.BaseDirectory, "tools", "dos");
        if (!File.Exists(Path.Combine(src, "INSTALL.EXE")))
            throw new VirarthException($"INSTALL.EXE not found in {src} (build it with agent\\build.ps1)");
        var files = Directory.GetFiles(src).Order()
            .Select(f => (Path.GetFileName(f).ToUpperInvariant(), File.ReadAllBytes(f)))
            .Prepend(("README.TXT", Encoding.ASCII.GetBytes("""
                Virarth Tools for MS-DOS and Windows 3.1

                Install: run A:\INSTALL from drive C:'s DOS prompt (not from inside Windows),
                then restart. Uninstall: C:\VIRARTH\INSTALL /U, or A:\INSTALL /U.

                - Mouse integration: VBMOUSE.EXE (DOS) and VBMOUSE.DRV (Windows 3.1) from
                  VBADOS by Javier S. Pedro (GPL-2.0, see COPYING and VBADOS.TXT). The
                  pointer follows the host's: no need to click into the VM or press Ctrl+Alt.
                  Programs that read the mouse by themselves may not like it: VBMOUSE INTEG OFF.
                  Windows 3.1 Setup is one: its own mouse driver only moves sideways and then
                  stops. Install Windows first, then the Tools; if the Tools are already in,
                  run C:\VIRARTH\VBMOUSE INTEG OFF before SETUP and run INSTALL again after it.
                - CD drive: XCDROM.SYS by Jack R. Ellis (GPL-2.0-or-later; its source is
                  XCDROM.ASM, see XCDROM.TXT and XCDSRC.TXT), with the MSCDEX.EXE that
                  comes with MS-DOS 6.x. A DOS without MSCDEX gets SHSUCDX.COM instead
                  (Jason Hood's MSCDEX substitute from FreeDOS; SHSULIC.TXT, SHSUSRC.TXT).

                Without Windows 3.1, only the DOS parts go in; run A:\INSTALL again after
                installing Windows for the Windows parts.
                - Windows 3.1 display: WINVBE.DRV and WINVBE.386 by ages2001 (GPL-3.0, see
                  GPL3.TXT and WINVBE.TXT; the source is WVBSRC.ZIP), when the VM's VGA is
                  "std": 1024x768 with 256 colours. Change it with WINVBECF from the WINVBE
                  release, or in SYSTEM.INI [WINVBE] (Width, Height, Depth).
                - Windows 3.1 sound: Windows' own Sound Blaster 1.5 (SNDBLST2.DRV, VSBD.386)
                  and Ad Lib (MSADLIB.DRV, VADLIBD.386) drivers. They are not on this disk:
                  INSTALL takes them from WINDOWS\SYSTEM or the Windows 3.1 CD, or asks for the
                  Windows 3.1 disk that has them (put it into drive A: when it asks).
                - Shared folder: VIRSF.EXE maps the folder the VM shares (set in Virarth) to
                  the last drive letter (LASTDRIVE=Z), for DOS and Windows 3.1 alike. Based on
                  EtherDFS by Mateusz Viste (MIT, see VIRSF.TXT). VIRSF /U unloads it.
                  Without a shared folder it stays too: it sets DOS' clock, and lets Virarth
                  shut the VM down while DOS waits at its prompt.
                - Windows 3.1 agent: VIRAGT16.EXE (started by WIN.INI load=) shares the
                  clipboard with the host, sets the clock, and lets Virarth shut Windows down.

                INSTALL changes CONFIG.SYS, AUTOEXEC.BAT and Windows' SYSTEM.INI and WIN.INI;
                the first time it keeps the original files in C:\VIRARTH (*.ORG).

                """.ReplaceLineEndings("\r\n"))));

        var img = FloppyPath;
        Directory.CreateDirectory(Path.GetDirectoryName(img)!);
        FloppyImage.Write(img, "VIRARTHDOS", files);
        return img;
    }

    static void WriteIso(string sourceDir, string isoPath)
    {
        var type = Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage")
            ?? throw new VirarthException("IMAPI2 (Windows image mastering) is not available.");
        dynamic fsi = Activator.CreateInstance(type)!;
        fsi.FileSystemsToCreate = 3;             // ISO 9660 + Joliet
        fsi.VolumeName = "VIRARTHTOOLS";
        fsi.Root.AddTree(sourceDir, false);
        dynamic image = fsi.CreateResultImage();
        var stream = (IStream)image.ImageStream;

        stream.Stat(out var stat, 1);
        using var file = File.Create(isoPath);
        var buf = new byte[64 * 1024];
        var readPtr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            for (long left = stat.cbSize; left > 0;)
            {
                stream.Read(buf, buf.Length, readPtr);
                var n = Marshal.ReadInt32(readPtr);
                if (n <= 0) break;
                file.Write(buf, 0, n);
                left -= n;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(readPtr);
        }
    }
}
