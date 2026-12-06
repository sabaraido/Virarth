# QEMU の統合計画（UTM のように、QEMU をユーザーに意識させない）

状態：**承認済み、手順 1〜8 を実装中**（2026-11-14）。末尾の「決めてほしいこと」は 5 つとも提案どおりに決まった。
数字のうち「見込み」と書いたものは未計測（計測したら「結果」に書く）。

## ねらい

- Virarth をインストールすれば、それだけで動く。QEMU を別に入れたり、フォルダを選んだりする場面をなくす。
- 使う QEMU は常に Virarth のビルド 1 つだけ（QEMU 11.1.3 + qemu-3dfx + `virarth-tcg-jmp16-wrap.patch`）。
  公式版との混在による「この VM だけ MS-DOS が止まる」のような差をなくす。
- 3D パススルーは「どの QEMU フォルダを使うか」ではなく、VM ごとのオン／オフの設定にする。

## 今の状態（調べた結果）

| 項目 | 今 |
| --- | --- |
| QEMU の探し方 | `Qemu.Find`：VM の `Qemu` フォルダ（あれば必須）→ `VIRARTH_QEMU` → `<exe>\qemu` → PATH → `Program Files\qemu` |
| 3D パススルーの判定 | `Qemu.Is3dfx`：VM の `Qemu` フォルダに `qemu-3dfx.txt` があるか。あれば `-display sdl` を強制し、Tools CD に 3DFX\ と D3D\ を入れる |
| GUI の 3D チェック | `SettingsWindow` が `Qemu` に `~/Virarth/qemu-3dfx` を入れる／消すだけ |
| 同じビルドの置き場所 | `~/Virarth/qemu-3dfx`（印あり、475MB）と `~/Virarth/bin/qemu`（印なし、475MB）の 2 つ |
| この PC の vm.json | `Qemu` が `C:\Users\kenko\Virarth\qemu-3dfx` のものが 2 つ、`null` のものが 2 つ |
| 画面 | GUI は常に `virarthctl start --display sdl --from-gui` で起動し、SDL の窓を `SetParent` で VM のタブに取り込む（`ConsoleHost.cs`）。入力は QMP、解像度は 1 秒ごとの `screendump` |

大事な事実：**qemu-3dfx のパッチは、`pc` マシンに Glide と MESA のパススルー装置（`glidept`、`mesapt`）を
常に付ける**（`virarth-qemu111-3dfx.patch` の `hw/i386/pc.c`）。つまり `~/Virarth/bin/qemu` で動いている「3D なし」の VM にも、
もう装置はある。印のあり／なしで違うのは、Virarth 側の扱い（`-display sdl` の強制と Tools CD の中身）だけ。
だから QEMU を 1 つにしても、3D なしの VM のハードウェアは変わらない。

475MB の内訳：`share` 317MB（ほぼ arm、riscv、loongarch 用の EDK2 など x86 では使わないファーム）、
`qemu-system-*.exe` 4 つで 116MB（`w` 付きの GUI 版を含む。`--strip-debug` だけ）、GTK まわりの DLL、
使わないツール（`qemu-io`、`qemu-nbd`、`qemu-storage-daemon`、`qemu-edid`）、`include`、`lib`。

## 決めること（提案）

### 1. QEMU は `<Virarth のフォルダ>\qemu` の 1 つだけ

`Qemu.Find` の順番：

1. `VIRARTH_QEMU`（開発用。ビルドしたての QEMU を試すとき）
2. `<exe>\qemu`（同梱）
3. なければエラー：「Virarth の QEMU が見つかりません。Virarth を入れ直してください。」

**PATH と `Program Files\qemu` は探さない**ようにする（提案）。理由：

- 公式の QEMU には jmp16 の修正がない（日本語版 MS-DOS が EMS ありで止まる）。qemu-3dfx の装置もないので、3D の VM が黙って 3D なしになる。
  「動くが一部だけおかしい」になり、原因を探しにくい。
- UTM と同じく、QEMU の版を Virarth の版と一緒に固定できる。テストした組み合わせだけが動く。
- 開発中の `dotnet run`（`bin\Debug` に `qemu` がない）は、後述の MSBuild 設定で `qemu` を出力先にコピーするか、`VIRARTH_QEMU` で足りる。

VM ごとの `Qemu` フォルダ設定（`vm.json` の `Qemu`、`virarthctl set --qemu`、設定画面の QEMU 欄）は**なくす**（提案）。
別のビルドを試したい開発者は `VIRARTH_QEMU` を使う。

### 2. 3D パススルーを VM の設定にする

- `VmConfig` に `bool Passthrough3d` を足す（既定 `false`）。`Qemu.Is3dfx(vm)` は `vm.Passthrough3d` を返すだけにする
  （名前も `Uses3d` などに変える）。
- オンのときにすること（今と同じ）：
  - Tools CD を 3DFX\ と D3D\ 入りのもの（`virarth-tools-3dfx.iso`）にする。
  - `-display` が指定されていなければ `sdl`。`--display none` と 3D オンの組み合わせは、警告を出して起動する
    （ゲストの Glide／OpenGL は描く先がなくて失敗するだけ）。
- オフのとき：装置は残る（上の「大事な事実」）。ゲストにラッパーが入っていなければ誰も触らないので害はない。
  ラッパーを入れたあとでオフにしても 3D は動いてしまうが、それは許す（オフは「Tools CD に入れない」の意味）。
  装置そのものを外したいなら、後で `-machine pc,...` に qemu-3dfx 用のプロパティを足すパッチを書く（今回はしない）。
- CLI：`virarthctl set <name> --3d on|off`。`--qemu` は消す。`info` の「qemu」行は「3D パススルー」行に変える。
- GUI：設定画面の「3D パススルー」チェックは `Passthrough3d` をそのまま切り替える。QEMU のフォルダ欄は消す。
  チェックを触れるかどうか（今は `~/Virarth/qemu-3dfx` があるときだけ）の条件もなくなる。`VmItem` の表示は「標準の QEMU」をやめて、3D のオン／オフだけにする。

### 3. 既存の vm.json の移し方

`VmStore.Load` で一度だけ直して保存する（何度読んでも同じ結果になるように書く）：

| 読んだ `Qemu` | 直したあと |
| --- | --- |
| `null` | そのまま（`Passthrough3d` は `false`） |
| フォルダに `qemu-3dfx.txt` がある | `Passthrough3d = true`、`Qemu = null` |
| フォルダはないが、名前が `qemu-3dfx`（`~/Kobox\qemu-3dfx` から移した VM、印のフォルダを消した後など） | 同上 |
| それ以外のフォルダ | `Qemu = null`。`virarth.log` に「VM ごとの QEMU 指定はなくなった。同梱の QEMU で動かす」と 1 行残す |

- `Qemu` プロパティは、読むためだけに `[JsonPropertyName("Qemu")] string? LegacyQemu` として残し、保存時は書かない
  （`JsonIgnoreCondition.WhenWritingNull`）。
- 古い Virarth が新しい vm.json を読むと `Passthrough3d` を無視して 3D なしになるが、壊れはしない。
- `~/Virarth/qemu-3dfx` フォルダは自動では消さない。README に「もう使わないので消してよい」と書く。

### 4. ビルドと同梱物

`build-qemu11.sh` と `package.sh` を次のように変える。

**configure**（今の指定に足す）：

- `--disable-gtk`：GUI も CLI も SDL しか使わない（`--display gtk` は CLI のヘルプから消す）。GTK、cairo、pango、harfbuzz、
  pixbuf などの DLL がまとめて要らなくなる。
- 使わない機能を切る：`--disable-vnc --disable-curses --disable-curl --disable-libssh --disable-gnutls --disable-capstone`
  など。最終的には `ldd` の結果を見て、要らない DLL を引っぱっているものを切る。
- ターゲットは今のまま `i386-softmmu,x86_64-softmmu`（x86_64 は WHPX 用）。

**package.sh の出力**（置き場所を `~/Virarth/qemu-3dfx` から、ビルド用フォルダの `~/qemu3dfx-build/dist/qemu` に変える。
`~/Virarth` はユーザーのデータの場所なので）：

```
qemu\
  qemu-system-i386.exe        TCG 用
  qemu-system-x86_64.exe      WHPX 用
  qemu-img.exe                ディスクの作成とスナップショット
  *.dll                       ldd で見つけた UCRT64 の DLL だけ（今と同じやり方）
  share\                      x86 の pc マシンで使うファームだけ（下の表）
  VIRARTH-QEMU.txt            版、qemu-3dfx のコミット、当てたパッチ、ソースの入手先
  licenses\                   QEMU の COPYING / COPYING.LIB、各 DLL のライセンス
```

- ホスト側の Glide（OpenGLide の `glide2x.dll`・`glide3x.dll`、`build-openglide.sh`）も入れる。qemu-3dfx は QEMU のフォルダから
  これを読む。実装中に分かったこと：今の `~/Virarth/qemu-3dfx` には入っていなかった（`package.sh` がフォルダを作り直したあと、
  `build-openglide.sh` を流し直していなかった）。なので Glide のパススルーは、OpenGL・Direct3D と違って動かなかったはず。
  `package.sh` で一緒に入れ、なければ止まるようにした。
- `w` 付きの exe は入れない：Virarth は QEMU を `virarthctl`（見えないコンソールで動く）から起動するので、コンソール版で足りる。
- `qemu-io`、`qemu-nbd`、`qemu-storage-daemon`、`qemu-edid`、`include`、`lib` は入れない。
- exe は `strip --strip-all`（今は `--strip-debug`）。
- `qemu-3dfx.txt` の印は作らない。

**share に残すもの**（最初の見込み。実際には後述の手順で確かめて決める）：

| ファイル | 使う場面 |
| --- | --- |
| `bios-256k.bin` | `pc` マシンの BIOS（SeaBIOS） |
| `vgabios-cirrus.bin`、`vgabios-stdvga.bin` | `-vga cirrus`／`-vga std` |
| `efi-pcnet.rom`（と `pxe-pcnet.rom`） | `pcnet` の NIC の ROM。PCI の NIC は既定の ROM がないと起動に失敗するので要る |
| `kvmvapic.bin` | WHPX で要るか確かめる |
| `keymaps\` | SDL が使うか確かめる（1MB なので、迷えば残す） |

EDK2、他アーキテクチャのファーム、`icons`、`locale`、`applications`、`firmware`、`trace-events-all` は入れない。
`ne2k_isa`（Windows 3.1）は ISA なので ROM は要らない。

**share の確かめ方**：残すものだけを入れた `share` で、全プリセット（win31、win95、win98、winme、nt4、win2000）を
`--display none` で起動し、cirrus／std、サウンドあり、TCG／WHPX、CD 起動、フロッピー起動を一通り通す。
QEMU が「could not load」「failed to find romfile」を出さず、BIOS の画面を越えることを QMP の `screendump` で見る。
足りないものがあれば足す。

**大きさの見込み**：exe 3 つで 40〜60MB、DLL 15MB 前後、share 2MB 前後。合わせて 60〜80MB（今の 475MB の 1/6 ほど）。
zip にすると 25MB 前後。どれも未計測なので、package.sh の最後に `du` を出して確かめる。

### 5. インストーラーが入れるもの

```
%LOCALAPPDATA%\Programs\Virarth\   （ユーザーごと。管理者権限なし）
  Virarth.exe、virarthctl.exe、*.dll     .NET の publish 出力
  tools\                                 エージェント、VXD、wine9x、3dfx のゲスト DLL（今と同じ）
  qemu\                                  上の 4 の出力
  LICENSE、THIRD_PARTY.md
```

- 形は **Inno Setup のユーザーごとのインストーラー**と、同じ中身の **zip**（ポータブル版）の 2 つを提案。
  ドライバもサービスも入れないので、管理者権限は要らない。
- Program Files に入れても動くか：VM、Tools の ISO、ログはすべて `~/Virarth` に書くので、プログラムのフォルダは読むだけで済む
  （`Tools.IsoPath` も `VmStore.Home` の下）。qemu-3dfx の `OpenGLid.ini` も VM のフォルダ（作業フォルダ）に書かれる。
- アンインストールは `~/Virarth`（VM）を消さない。
- .NET 9：self-contained で publish し、ランタイムを別に入れなくて済むようにする（今の publish の形を確かめてから決める）。
- WHPX（Windows ハイパーバイザー プラットフォーム）はインストーラーでは有効にしない。今どおり、使うときに GUI が案内する。
- 開発中：`Virarth.Gui.csproj` に、`$(VirarthQemuDir)`（既定 `~/qemu3dfx-build/dist/qemu`）があれば出力先の `qemu\` に
  コピーする項目を足す。これで `dotnet run` でも publish でも同梱の形になり、PATH に頼らなくてよい。

**GPL／LGPL への対応**（法律の確認は別途。ここでは技術的な準備だけ）：

- QEMU（GPL-2.0）と qemu-3dfx（GPL-2.0）はバイナリで配るので、対応するソースを用意する。
  リリースごとに**同じ配布場所**へ `virarth-qemu-src-<版>.tar.xz` を置く（GPLv2 第 3 条の「同じ場所からの入手」）。中身：
  QEMU 11.1.3 の公式 tarball、qemu-3dfx の該当コミットの `hw/3dfx`・`hw/mesa`、2 つのパッチ、`build-qemu11.sh`、`package.sh`。
- UCRT64 の DLL（glib、SDL2、pixman、libslirp など。LGPL、zlib、MIT、BSD が混ざる）：`pacman -Q` で版を記録し、
  `licenses\` に各ライセンス文を入れる。LGPL のものは MSYS2 のソースパッケージも上の tar に入れる（入手先の URL だけより確実）。
- `VIRARTH-QEMU.txt` にソースの入手先を書く。インストーラーの最後の画面と `THIRD_PARTY.md` からも参照する。

### 6. 画面の埋め込み

**当面は今のまま（SDL の窓を `SetParent` で取り込む）**。qemu-3dfx は Glide／OpenGL を SDL の窓に直接描くので、
3D パススルーとの相性ではこれがいちばん確か。既知のくせ（メモ：SDL の子窓、単独の SDL の固まり）は対処済み。

QEMU を自分でビルドするようになったので、**次の段階で小さなパッチを足して、くせの元を QEMU 側で消す**（提案。別の作業として）：

1. 解像度が変わったら QMP のイベント（例 `VIRARTH_DISPLAY_RESIZE`、幅と高さ付き）を出す。GUI の 1 秒ごとの
   `screendump` をやめられ、画面の切り替わりにすぐ追いつく。
2. 親の窓のハンドルを起動時に渡せるようにする（例：環境変数 `VIRARTH_PARENT_HWND`）。SDL の窓を最初から子窓として作り、
   自分では大きさを変えない。起動直後に窓が一瞬デスクトップに出るのと、1px ずらしの細工がなくなる。
   **→ 2026-11-14 に実装済み（窓を最初から子にするところまで）**：`qemu-3dfx/virarth-sdl-parent.patch`。`sdl2_window_create` で、
   `VIRARTH_PARENT_HWND` があれば窓を隠して作り、枠を外して GUI のタブの窓の子にしてから表示する。GUI は VM のタブの窓を渡し
   （`VmRunner.Start`）、タブの中の子窓から QEMU の窓を探す（`Native.FindQemuWindow`）。
   確認：GUI から t3dfx を起動し、20ms ごとに 30 秒見て、デスクトップに出た回数は 0。Glide を始めると qemu-3dfx が窓を作り直すが、
   新しい窓もタブの中に作られ（出た回数 0）、GUI が取り込み直した。OpenGL（Intel UHD、141 fps）も Glide（60 FPS）も、タブの中で動いた。
   SDL が自分で大きさを変えない件（1px ずらし）と、解像度の QMP イベント（1）は、まだ。
   ただし、GUI を閉じて窓が親を失ったときの固まり（メモ：単独の SDL）はこれでは直らない。今どおり GUI なしでは動かさない。

**しないこと**：UTM のように QEMU の画面を別の仕組み（SPICE、D-Bus display の共有メモリ）で受け取って WPF で描く方法。
3D パススルーが SDL の窓に描く作りと合わず、qemu-3dfx 側を大きく直す必要がある。必要になったら別に検討する。

## 手順

1. **ビルド**：`build-qemu11.sh` に `--disable-gtk` などを足す。`package.sh` を `dist/qemu` への出力、exe の取捨、
   `--strip-all`、ライセンスとソース tar の作成に書き換える。`du` で大きさを記録。
2. **share の確定**：上の確かめ方で全プリセットを通し、残すファイルの一覧を `package.sh` に書く。
3. **Core**：`VmConfig.Passthrough3d` と移行処理、`Qemu.Find` から PATH と Program Files を外す、`Is3dfx` の置き換え、
   `Qemu.Start` の `dir` 引数を消す。
4. **CLI**：`set --3d on|off`、`--qemu` と `--display gtk` を消す、`info` の表示。
5. **GUI**：設定画面の QEMU 欄を消し、3D チェックを `Passthrough3d` に。`VmItem` の表示。`Default3dfx` を消す。
6. **MSBuild**：`VirarthQemuDir` を出力先の `qemu\` にコピー。
7. **README／THIRD_PARTY**：同梱の QEMU、3D の設定、`~/Virarth/qemu-3dfx` は消してよいこと、ソースの入手先。
8. **確認**：この PC の 3D の VM 2 つが移行後も 3D で動く（mesapt の FPS 行が `virarth.log` に出る）。3D なしの VM が
   変わらず動く。日本語版 MS-DOS が EMS ありで起動する（jmp16 の修正が入っていること）。WHPX の VM が起動する。
   ユーザーの動いている VM には触らず、確認用の VM は `--display none` で動かす。
9. **インストーラー**：Inno Setup のスクリプトと zip 作成。新しい Windows ユーザーで、何も入っていない状態から入れて動くか。
10. （別の作業）QEMU 側の画面パッチ（6 の 1 と 2）。

1〜8 で「QEMU を選ばない」は達成できる。9 は配布の形が決まってから、10 は独立して進められる。

## 結果（2026-11-14、手順 1〜8）

- 大きさ：`dist/qemu` は **66MB**（前は 475MB）。`qemu-system-i386.exe`・`qemu-system-x86_64.exe` が 24MB ずつ、`qemu-img.exe` 1.8MB、
  `share` 508KB、残りは DLL（SDL2、glib、pixman、libslirp、epoxy、zstd など 18 個）と Glide。ソース一式の tar.xz は 136MB（大半は QEMU の tarball）。
- `share` は `bios-256k.bin`、`vgabios-cirrus.bin`、`vgabios-stdvga.bin`、`efi-pcnet.rom`、`kvmvapic.bin` の 5 つで確定。
  - 中身のない VM で、6 つのプリセットと CD 起動・フロッピー起動・WHPX・std VGA の 10 通りを起動した。エラーは出ず、6 秒後の画面は前の（削る前の）QEMU とバイト単位で同じ。
  - `efi-pcnet.rom` がないと QEMU は起動しない（`failed to find romfile`）。`kvmvapic.bin` がないと NT 4.0 と 2000 でエラーが出る。
- 実際の OS（ユーザーの VM のディスクを読むだけの qcow2 オーバーレイで、画面なしで起動）：
  - win31：日本語版 MS-DOS が日本語表示で、MSIMEK のところで止まらずにプロンプトまで進んだ。
  - t3dfx：vm.json の `Qemu` が `Passthrough3d: true` に変わり、Windows 98 のデスクトップまで起動した。
- vm.json の移行：一時フォルダで 4 通り（`~/Virarth/qemu-3dfx`、`~/Kobox` の下の `qemu-3dfx\`、`Program Files\qemu`、`null`）を試し、表のとおりになった。
- 3D（`~/Virarth/bin` に入れ、t3dfx を GUI のタブで起動。ゲストへの入力は追加の `--qmp` から）：
  - 最初のビルドでは、ゲストの qemu-3dfx 版 OPENGL32.DLL が「開始できません」で止まった。リポジトリの `build-qemu11.sh` に
    qemu-3dfx の `sign_commit`（ソースを QEMU に合わせ、コミットの印 `rev_` を入れる）がなかったため。前の `~/Virarth/qemu-3dfx` は、
    この手順を含む `~/qemu3dfx-build` 側の古いコピーでビルドされていた。`build-qemu11.sh` で必ず流し、印が 3 か所に入ったか確かめるようにした。
  - 直したあと、OpenGL：ゲストの小さなテスト（回る三角形、qemu-3dfx の OPENGL32.DLL を隣に置く）で、renderer が「Intel(R) UHD Graphics」、
    347 fps。ホスト側の mesapt のログは 363.5 FPS。
  - Glide：同じく Glide 2 のテスト（`grSstWinOpen` で 640x480、画面を塗って 5 秒）。ホストが同梱の `glide2x.dll` を読み、
    `LFB mode is Shared Memory (fast)`、60.0 FPS（垂直同期。ゲストは 118 回スワップ）。
  - このゲストの SYSTEM の OPENGL32 は Windows のもの（GDI Generic）だった。システム全体の DirectX・OpenGL のチェックが今は外れているらしい。
- `~/Virarth/bin` に入れた（前の QEMU は `~/Virarth/bin.qemu-old` に退避）。t3dfx と win98 の vm.json は、次に読んだときに移行される（t3dfx は移行済み）。

## 危険と対策

| 危険 | 対策 |
| --- | --- |
| share を削りすぎて、ある組み合わせ（std VGA、WHPX、CD 起動など）でだけ起動しない | 手順 2 で全組み合わせを通す。迷ったファイルは残す（小さい） |
| `--disable-gtk` などで、qemu-3dfx が使う SDL／OpenGL の経路まで切れる | 手順 8 で 3D の VM の FPS を見る。切れたら該当の `--disable` を戻す |
| PATH を探さなくなり、同梱がないと何も動かない（開発中や壊れたインストール） | 分かりやすいエラーにし、`VIRARTH_QEMU` と MSBuild のコピーで開発は困らないようにする |
| 移行で 3D の VM を 3D なしにしてしまう（フォルダ名が違う、など） | 印のファイルとフォルダ名の両方で判定。直した内容を `virarth.log` に残す。GUI のチェックで戻せる |
| 古い Virarth に戻すと 3D が外れる | 許容（壊れない）。README に書く |
| 3D オフでも装置があるので、厳密には「オフ」でない | ハードウェア固定の方針には合う（全 VM で同じ装置）。気になれば後で装置を外すプロパティを足す |
| ソースの用意が漏れる（GPL） | ソース tar の作成を package.sh に入れ、リリースの手順に組み込む |
| exe の署名がなく SmartScreen に止められる | 配布前にコード署名を検討（この計画の外） |
| 次の QEMU に上げるとき、2 つのパッチを当て直す必要がある | 版を固定し、上げるときは手順 8 の確認を通す。上げるかどうかは Virarth の版と一緒に決める |

## 決めてほしいこと

1. PATH と `Program Files\qemu` を探すのをやめてよいか（提案：やめる。`VIRARTH_QEMU` だけ残す）。
2. VM ごとの QEMU フォルダ設定（`--qemu`）を消してよいか（提案：消す）。
3. GTK を切って SDL だけにしてよいか（`virarthctl start --display gtk` がなくなる）。
4. 配布の形（提案：ユーザーごとの Inno Setup インストーラー + zip）。
5. 画面の QEMU 側パッチ（6 の 1 と 2）を、この統合と同時にやるか、後にするか（提案：後）。
