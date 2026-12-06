using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Virarth;

/// <summary>Builds the Virarth Tools CD (guest agent + autorun) with Windows' built-in IMAPI2.</summary>
public static class Tools
{
    public static string IsoPath(bool with3dfx) =>
        Path.Combine(VmStore.Home, "tools", with3dfx ? "virarth-tools-3dfx.iso" : "virarth-tools.iso");

    /// <param name="with3dfx">Adds the qemu-3dfx guest drivers (3DFX\), which the installer then puts
    /// in place. Only for VMs with 3D pass-through on (VmConfig.Passthrough3d); the others keep the guest's own
    /// Glide and OpenGL DLLs.</param>
    public static string BuildIso(bool with3dfx)
    {
        var agent = Path.Combine(AppContext.BaseDirectory, "tools", "VIRAGT.EXE");
        if (!File.Exists(agent))
            throw new VirarthException($"Guest agent not found: {agent} (build it with agent\\build.ps1)");

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var stage = Path.Combine(Path.GetTempPath(), $"virarth-tools-{Environment.ProcessId}");
        Directory.CreateDirectory(stage);
        try
        {
            File.Copy(agent, Path.Combine(stage, "VIRAGT.EXE"), true);
            // Optional: lets the agent halt the CPU when the guest is idle.
            var vxd = Path.Combine(AppContext.BaseDirectory, "tools", "VIRHLT.VXD");
            if (File.Exists(vxd)) File.Copy(vxd, Path.Combine(stage, "VIRHLT.VXD"), true);
            // Display driver for -vga std, installed by hand from DISPLAY\ (not verified end to end yet).
            CopyFolder("display", "DISPLAY");
            if (with3dfx)
            {
                CopyFolder("3dfx", "3DFX");
                CopyD3D();
            }

            // wine9x under the names games load, with the qemu-3dfx OPENGL32.DLL it draws through:
            // the installer parks the DLLs in VIRARTH\D3D for the user to copy next to a game, and when chosen in
            // its setup window also puts D3D8, D3D9, WINED3D and OPENGL32 in SYSTEM (DDRAW stays Windows' own).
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
                  - 画面ドライバ vmdisp9x（DISPLAY フォルダ。VGA が std のときに、デバイス マネージャの
                    「ドライバの更新」でこのフォルダを指定する。試験的。MIT ライセンス、JHRobotics 作）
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
            WriteIso(stage, iso);
        }
        finally
        {
            // IMAPI's file items keep the staged files open until their COM wrappers are finalized.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            try { Directory.Delete(stage, true); }
            catch (IOException) { }
        }
        return IsoPath(with3dfx);
    }

    /// <summary>The Tools for MS-DOS and Windows 3.1 come on a floppy: DOS can't read a CD before they are installed.</summary>
    public static string FloppyPath => Path.Combine(VmStore.Home, "tools", "virarth-tools-dos.img");

    /// <summary>
    /// Builds the MS-DOS / Windows 3.1 Tools floppy: INSTALL.EXE (agent\dosinst.c) with VBADOS' mouse drivers
    /// (VBMOUSE.EXE for DOS, VBMOUSE.DRV for Windows 3.1; mouse integration through vmmouse) and the
    /// XCDROM.SYS CD driver.
    /// </summary>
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
