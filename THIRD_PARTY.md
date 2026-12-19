# 同梱しているソフトウェア

Virarth 本体は GPL-2.0-or-later（[LICENSE](LICENSE)）。以下は Virarth と一緒に配っている他者のソフトウェアで、それぞれのライセンスに従う。

| 名前 | 場所 | ライセンス | ソース |
|------|------|-----------|--------|
| vmdisp9x（Win9x 用画面ドライバ） | `agent/vendor/vmdisp9x/` → Tools CD の `DISPLAY\` | MIT（`license.txt`） | https://github.com/JHRobotics/vmdisp9x |
| qemu-3dfx ゲスト側ラッパー（GLIDE*.DLL、OPENGL32.DLL、FXMEMMAP.VXD） | `agent/vendor/qemu-3dfx/` → Tools CD の `3DFX\` | GPL-2.0（`LICENSE.TXT`） | https://github.com/kjliew/qemu-3dfx（commit とビルド時の変更は `SOURCE.TXT`） |
| wine9x（Direct3D・DirectDraw を OpenGL に変える WineD3D、`winedd.dll`・`wined8.dll`・`wined9.dll`・`wined3d.dll`） | `agent/vendor/wine9x/` → qemu-3dfx 版 Tools CD の `D3D\`（`DDRAW.DLL`・`D3D8.DLL`・`D3D9.DLL` に改名） | LGPL-2.1（`license.txt`、`COPYING.LIB`） | https://github.com/JHRobotics/wine9x（版 1.7.55.45 のリリースのバイナリをそのまま。`SOURCE.TXT`） |
| VBADOS 0.67（DOS・Windows 3.x のマウスドライバ、`VBMOUSE.EXE`・`VBMOUSE.DRV`） | `agent/vendor/vbados/` → DOS 用 Tools フロッピー | GPL-2.0（`COPYING`） | https://git.javispedro.com/cgit/vbados.git（タグ v0.67、リリースのバイナリをそのまま。`VBADOS.TXT`） |
| WINVBE 1.2（Windows 3.1 用画面ドライバ、`WINVBE.DRV`・`WINVBE.386`） | `agent/vendor/winvbe/` → DOS 用 Tools フロッピー（ソース `WVBSRC.ZIP` も入れる） | GPL-3.0（`GPL3.TXT`） | https://github.com/ages2001/WINVBE（v1.2 リリースの SRC の一部を `src/` に置き、`build.sh` でビルド。Microsoft のファイルは使わない。ビットマップの形式と、コードのセグメントを MOVEABLE にする 2 か所を直してある。`WINVBE.TXT`） |
| XCDROM 2.2（DOS の ATAPI CD-ROM ドライバ、`XCDROM.SYS`） | `agent/vendor/xcdrom/` → DOS 用 Tools フロッピー（ソースの `XCDROM.ASM` も入れる） | GPL-2.0-or-later（`XCDROM.ASM` の冒頭） | https://sunsite.icm.edu.pl/packages/freedos/dos/cdrom/xcdrom/xcdrom22.zip。ディスク交換のあとの扱いを 1 か所直してある（`XCDSRC.TXT`） |
| SHSUCDX 3.09（MSCDEX の代わりの CD-ROM リダイレクタ、`SHSUCDX.COM`） | `agent/vendor/shsucdx/` → DOS 用 Tools フロッピー（MSCDEX のない DOS で使う） | zlib 形式（`SHSULIC.TXT`） | https://github.com/adoxa/shsucd 。FreeDOS のパッケージ（`repositories/latest/base/shsucdx.zip`）の 386 版のバイナリをそのまま（`SHSUSRC.TXT`） |
| EtherDFS（DOS のネットワーク リダイレクタ。Virarth の `VIRSF.EXE` の下敷き） | `agent/virsf/`（変えたソース） → DOS 用 Tools フロッピーの `VIRSF.EXE`（ライセンスは `VIRSF.TXT`） | MIT（`agent/virsf/LICENSE.TXT`）。`chint086.asm` は Open Watcom の C ライブラリから（EtherDFS と同じ） | http://etherdfs.sourceforge.net（SVN の trunk、v0.8.3 のあと）。通信をイーサネットから `virarth-rpc` に替え、引数・コードページ・時刻を足した（`virsf.c`・`install.c` の冒頭） |
| Virarth の QEMU（同梱） | `qemu-3dfx/` でビルド → `qemu\` | GPL-2.0（QEMU の `COPYING`、一部 LGPL ほか。`qemu\licenses\`） | QEMU 11.1.3 https://download.qemu.org/qemu-11.1.3.tar.xz ＋ qemu-3dfx（commit b94d988）の `hw/3dfx`・`hw/mesa` ＋ 11.1 へ移植したパッチ `qemu-3dfx/virarth-qemu111-3dfx.patch` ＋ Virarth のパッチ（`qemu-3dfx/virarth-*.patch` のうち SeaBIOS 用の 2 つを除く 38 個。当てる順は `build-qemu11.sh`）（ビルド手順は同じフォルダの `build-qemu11.sh`・`package.sh`）。対応するソース一式は `package.sh` が作る `virarth-qemu-src-11.1.3.tar.xz`（配布物と同じ場所に置く）。MSYS2 UCRT64 の DLL も各パッケージのライセンスに従う（版は `qemu\licenses\packages.txt`） |
| SeaBIOS（BIOS、`qemu\share\bios-256k.bin`） | `qemu\share\` | LGPL-3.0 | QEMU 11.1.3 の `roms/seabios`（上の QEMU の tar.xz に入っている）＋ `virarth-seabios-pnpbios.patch`（プラグ アンド プレイ BIOS、MP テーブルの IRQ 5）・`virarth-seabios-apm.patch`（APM のスタンバイ）。`qemu-3dfx/build-seabios.sh` でビルド。パッチとスクリプトも上の tar.xz に入る |
| OpenGLide（ホスト側 Glide、`glide2x.dll`・`glide3x.dll`） | `qemu\`（QEMU の隣） | LGPL-2.1 | https://github.com/kjliew/qemu-xtra の `openglide`（commit b3deabc）。64bit で `qemu-3dfx/build-openglide.sh` でビルド（`package.sh` の前に実行。ソースは上の tar.xz にも入る） |
| Adobe-Japan1 の CID → Unicode の表（PDF にする道具が、Identity-H で使われたプリンタの日本語フォントの字を引く） | `src/Virarth.Print/Data/Adobe-Japan1-Unicode.bin`（`virarthctl` に埋め込み） | BSD-3-Clause（`src/Virarth.Print/Data/Adobe-Japan1-Unicode.LICENSE.txt`。Copyright 1990-2023 Adobe） | https://github.com/adobe-type-tools/cmap-resources の `Adobe-Japan1-UCS2`（版 10.002。poppler-data に入っているものから `make-aj1-unicode.py` で作った） |
| Bootstrap Icons 1.13.2（GUI のデバイスのアイコン） | `src/Virarth.Gui/Icons/IconData.g.cs`（`Virarth.exe` に埋め込み。SVG の形だけを `make-icons.py` で取り出した） | MIT（`src/Virarth.Gui/Icons/LICENSE-bootstrap-icons.txt`。Copyright The Bootstrap Authors） | https://github.com/twbs/icons（npm の `bootstrap-icons`） |
| Fluent UI System Icons（GUI のデバイス以外のアイコン） | 同上 | MIT（`src/Virarth.Gui/Icons/LICENSE-fluentui-system-icons.txt`。Copyright Microsoft Corporation） | https://github.com/microsoft/fluentui-system-icons（npm の `@fluentui/svg-icons` 1.1.348） |

QEMU は Virarth のビルドを同梱する（公式ビルドは使わない）。

GPL のバイナリを配るときは、対応するソース（またはその入手方法）も一緒に提供すること。
