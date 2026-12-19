# Virarth 技術情報

Virarth Beta 2.0「Critical Soaring」の、しくみ・設定・ビルド・確かめたことの詳しい説明。概要は [README.ja.md](README.ja.md)、
分かっている問題と回り道は [KNOWN_ISSUES.md](KNOWN_ISSUES.md)。

古いWindows（3.1 / 95 / 98 / Me / NT 4.0 / 2000 / XP）専用の、**ハードウェア完全固定**な QEMU ランチャー。

- CPU も含めて全部 QEMU の純ソフトエミュレーション（TCG）。ホストのCPUがゲストに漏れない。
- 必要なら CPU の速さに上限を付ける（Virarth の QEMU の `ips-limit`）。Win95 の「高速CPUで Windows 保護エラー」は Virarth Tools がゲストのファイルを直す（直るまでは 50 MIPS まで）。
- OSごとに「付属ドライバで動く」ハード構成をプリセット化している。

## はじめかた

**ふだんは GUI（`Virarth.exe`）を使う。** VMware Workstation や UTM と同じように、VM の作成から起動・操作まで GUI だけでできる。

1. 「ファイル」→「新しい仮想マシン」でプリセットを選んで作る
2. 「仮想マシン」→「CD に ISO を入れる」で Windows の CD を入れ、「CD から起動」でインストールする
3. インストールが終わったら「Virarth Tools をインストール」（マウス統合、クリップボード、共有フォルダ、シャットダウンなど）

コマンドライン（`virarthctl.exe`）はスクリプトや自動化のためのもの。`virarthctl start` を手で使うのは非推奨（下の「コマンドライン」参照）。

### 旧名 Kobox から

- VM などは `~/Kobox` から `~/Virarth` に移す（`virarthctl` は `~/Kobox` を読まない）。vm.json の `~/Kobox\qemu-3dfx` のような
  QEMU のパスは直さなくてよい（読み込んだときに 3D パススルーの設定に変わる。下の「QEMU」参照）。
- ゲストに入っている Kobox Tools（エージェント 9 まで）は、そのままつながる。共有フォルダも今までどおり `\\KOBOX\<VM>` でつながる。
- 新しい Tools（エージェント 10）を入れると、古いエージェントの自動起動を消して、次の再起動から新しいものに替わる。
  共有フォルダは `\\VIRARTH\<VM>` になる。
  - Win98 は LMHOSTS の名前（`#PRE`）を起動時に読み込む。読み直す `nbtstat -R` は Win98 SE で異常終了することがあり、
    動いている最中に足した名前は使えないことがある。なので新しい名前はインストールのときに書いておき、再起動で読ませる。
  - ゲストの `Windows\KOBOX` フォルダは残る（中の OpenGL・D3D の DLL をゲームにコピーしていればそのまま使える）。

## プリセット

| id    | CPU      | RAM   | VGA    | Sound | NIC   | ACPI | 速度                |
|-------|----------|-------|--------|-------|-------|------|---------------------|
| win31 | 486      | 16MB  | std    | SB16 + AdLib | ne2k_isa | off | off          |
| win95 | pentium  | 64MB  | cirrus | SB16  | pcnet | off  | off（Tools が直すまで ~50 MIPS） |
| win98 | pentium2 | 256MB | cirrus | SB16  | pcnet | on   | off                 |
| winme（β 1.0 では非推奨） | pentium3 | 256MB | cirrus | SB16  | pcnet | on   | off                 |
| nt4   | pentium2 | 128MB | cirrus | SB16  | pcnet | off  | auto                |
| win2000 | pentium3 | 256MB | cirrus | SB16 | pcnet | on  | auto                |

- **winme は β 1.0 では非推奨**（2026-12-05 に決定、2.0 で対応予定）。日本語版 Me は ACPI なしで入り、プラグ アンド プレイ BIOS から
  PCI バスが見つからない。QEMU の IDE は PCI の機器なので CD ドライブ（2 本目の IDE）も見えなくなり、Virarth Tools も入れられない
  （Tools の PCI バスの手順は CD が読める前提）。抜け道の案：CD から「CD-ROM サポートで起動」して `WIN9X` をハード ディスクにコピーし、
  デバイス マネージャで「プラグ アンド プレイ BIOS」のドライバを「PCI バス」に変える。または `setup /p j` で ACPI を強制して入れる（未試験）。
- **win31**：Windows 3.1（MS-DOS の上で動く）。ディスクは 500MB（MS-DOS 6.x がそのまま扱える大きさ）。
  フロッピーのイメージからインストールする：まず MS-DOS の 1 枚目から起動し（GUI の「フロッピーから起動」、
  または `start --floppy <img> --boot floppy`）、ディスクは動かしたまま入れ替える（下の「フロッピードライブ」）。
  サウンドは SB16（220h、IRQ 5、DMA 1/5）に加えて、DOS のゲームの FM 音源用に AdLib（OPL2、388h）を付ける。
- ゲストの音量の調整（ボリューム コントロール）：QEMU の SB16 はミキサーの値を覚えるだけで、音はいつも最大だった。
  `virarth-sb16-volume.patch` で、マスターと WAVE（ボイス）の音量（SB16 の 30h〜33h、SB Pro の 22h・04h）を音に反映する（2 dB 刻み）。
  AC97 は音量を直線で計算していて、ほとんど変わらなく聞こえたので、`virarth-ac97-volume.patch` で dB（1.5 dB 刻み）で計算する。
  2026-12-14 に Win98 のコピーで、tada.wav を QEMU の出力で録音して確かめた（中くらい 2396、いちばん上 4792、少し下げて 1498、
  全ミュートで 0）。
- MIDI のつまみ：本物の Sound Blaster では FM 音源（OPL）の音量。Virarth が FM 音源（AdLib、OPL2、388h）を付けるのは MS-DOS・Windows 3.1
  だけで、`virarth-midi-volume.patch` で SB16 の MIDI の音量（34h・35h、SB Pro の 26h）とマスターをその音にかける。2026-12-15 に
  Windows 3.1 のコピーで、OPL に直接音を出して SB16 のミキサーを書き換えて録音した（MIDI いちばん上 8192、半分 258、0 で 0、マスター 0 で 0）。
  Windows 98 SE・Me・2000・XP の MIDI は「Microsoft GS Wavetable SW Synth」（ソフトの音源）で鳴り、WAVE として出るので、
  本物のパソコンと同じく WAVE とマスターのつまみが効く（MIDI のつまみは効かない）。
- CD の音楽（CUE/BIN）は、QEMU ではサウンドカードとは別に鳴っていて、CD オーディオのつまみもマスターも効かなかった。
  `virarth-cd-volume.patch` で、SB16 の CD の音量（36h・37h、SB Pro の 28h）とマスター、AC97 の CD の音量（QEMU は書いても
  捨てていた）とマスターを CD の音楽にかける（AC97 は、ゲストが音量を設定するまではいつも最大。ドライバのないゲストではマスターが
  ミュートのままのため）。あわせて SB16 のマスター・ボイス・MIDI・CD は最大から始まる（QEMU の初期値 20h だと、ミキサーを
  触らない MS-DOS のゲームはほとんど聞こえなくなっていた。前の日の音量の修正から）。2026-12-15 に Windows 2000 のコピーで、
  CD プレーヤーで鳴らした音楽を録音して確かめた（CD オーディオのつまみ：いちばん上 14603、下げて 3666、いちばん下 0。
  マスター：いちばん下 0、いちばん上 29406）。
  ネットワークは ISA の NE2000（300h、IRQ 9。Windows for Workgroups 3.11 にドライバがある）。
  画面は標準 VGA（`std`、Bochs VBE）。Windows 3.1 は自分の VGA ドライバ（640×480・16 色）で入り、Tools が WINVBE（下）に替える。
  Virarth Tools は DOS 用のフロッピーで入れる（下の「Virarth Tools for MS-DOS / Windows 3.1」）。
  DOS は何もしていなくても CPU を回し続けるので、CONFIG.SYS に `DEVICE=C:\DOS\POWER.EXE` を入れると、ホストの CPU が少し休める。
  - 日本語版 MS-DOS 6.2V の日本語表示（JDISP.SYS）は、垂直帰線を 3DAh を 2 回続けて同じ値で読めるまで待つ。QEMU の VGA は既定で
    読むたびに値を反転させるので、そこで固まる。win31 では `-vga std,retrace=precise` にしてある。
  - 日本語版 MS-DOS の最初の起動が日本語入力（MSIMEK.SYS）のところで止まっていたのは、EMS のせいではなく QEMU の TCG のバグだった。
    MSIMEK は EMS があると、IP が 0 をまたいで回り込む 16 ビットの `jmp`（1149:04AB → FE38）を通る。QEMU 11.1.3 の
    `gen_jmp_rel` は、回り込む前の飛び先が同じページにあると 16 ビットへの切り詰めを省き、EIP=FFFFFE38 のまま
    間違った場所を実行していた（V86 モードで #UD を繰り返して止まる）。
    `qemu-3dfx/virarth-tcg-jmp16-wrap.patch` で直した QEMU（Virarth に付ける QEMU）では、EMS ありで MSIMEK も Windows 3.1 も動く。
    公式の QEMU にはまだこのバグがある（Virarth は公式の QEMU を使わない）。
  - **日本語版 MS-DOS 6.2V（6 枚）を、動かしたままフロッピーを入れ替えてインストールし、Tools まで確かめた。Windows 3.1 はまだ試していない。**
- **nt4**：ドライバはすべて NT 4.0 の CD に入っている（サウンドは I/O 220、IRQ 5、DMA 1/5）。サービスパックなしのセットアップは、
  起動するパーティションを先頭 4GB 以内に作る必要がある。マウス統合はない（クリックで閉じ込め、Ctrl+Alt で解放）。
- **win2000**：マウスは USB タブレット。Windows 2000 付属の HID ドライバだけで、マウスが画面に閉じ込められずに動く。
  USB のドライバが読むまでは PS/2 マウスに届く（クリックで閉じ込める）。QEMU はもとはゲストが一度でも USB タブレットを読むと、
  再起動のあとも USB タブレットを「今のマウス」にしたままで、XP のテキスト モードのセットアップのあとの GUI セットアップ
  （USB のドライバがまだない）でマウスが動かなかった。Virarth の QEMU（`virarth-hid-reset.patch`）は、USB タブレットが
  リセットされたら PS/2 に戻し、ドライバがまた読んだら USB タブレットにする（2026-12-12）。
  これで Windows の終了や再起動のたびにマウスのモード（絶対→相対）が変わるようになり、GUI の中の 2000 が終了の途中で QEMU ごと
  固まった（GUI も応答なし）。モードの変化は vCPU のスレッドで起きるが、QEMU の SDL はそこからウィンドウを操作し、ウィンドウの
  スレッド（QEMU のメイン ループ、vCPU が持つロックを待つ）にメッセージを送って待っていた（待ちの連鎖で確かめた）。
  `virarth-sdl-mousemode.patch` で SDL 側をメイン ループで動かす（2026-12-13。コピーで終了・再起動・画面の切り替えとも固まらない）。
  2000 / XP のセットアップは Sound Blaster 16 を古いやり方で見つけ、そのとき 201h のゲーム ポートも ROOT の機器
  （`ROOT\*PNPB02F`、場所「不明」）として入れる（setupapi.log で確かめた）。ゲーム コントローラを on にすると ACPI のゲーム ポート
  （`ACPI\PNPB02F`）が 200h〜207h を取るので、古いほうがコード 12 で残る。エージェント 24 は ACPI のほうがあるとき古いほうを
  削除する（2026-12-13 にコピーで確かめた）。
  CD から起動したとき、または Tools がまだ一度もつながっていない（インストールが終わっていない）ときは QEMU の `-win2k-hack` を付けて、
  セットアップが「ディスクがいっぱい」と言って止まるのを防ぐ（ディスクの書き込みが少し遅くなる）。Tools がつながると VM に
  「インストール済み」と記録して、次から付けない。
- どちらも CD から起動してインストールできる（`--cd <iso> --boot cd`）。**どちらもまだ実際のインストールでは試していない。**

### CPU の種類

プリセットの CPU のほかに、実在した CPU から選べる（GUI の新規作成と設定の「プロセッサ」、`virarthctl create/set --cpu <id>`）。
QEMU の CPU に、CPUID のメーカー・family/model/stepping・名前（`model-id`）・機能フラグを上書きしたもので、どのホストでも同じ CPU に見える。

| id | 表示名 | 中身（`-cpu`） |
|---|---|---|
| `486` | Intel 486 | `486` |
| `pentium-classic` | Intel Pentium | `pentium,-mmx,model=2,stepping=12` |
| `pentium` | Intel Pentium MMX | `pentium`（QEMU の pentium は MMX 付きの P55C） |
| `k6-2` | AMD K6-2 | `pentium` + AuthenticAMD、family 5 model 8、3DNow!、名前 `AMD-K6(tm) 3D processor` |
| `6x86mx` | Cyrix 6x86MX | `pentium` + CyrixInstead、family 6 model 0 |
| `pentium2` / `pentium3` | Intel Pentium II / III | そのまま |
| `athlon` | AMD Athlon | `athlon` + 名前 `AMD Athlon(tm) Processor` |

- 前からある VM の `486`・`pentium`・`pentium2`・`pentium3` は、今までと同じ `-cpu` のまま。
- Windows Me / 2000 には 486 を選べない（Pentium 以上）。
- WHPX ではホストの CPU がそのまま動くので、ホストと違うメーカーの CPU は選べない（TCG なら 3DNow! も含めてエミュレートされる）。
- 確認：K6-2 にした Win98 SE のシステムのプロパティに「AuthenticAMD / AMD-K6(tm) 3D processor」と出て、普通に起動した。
- インストール済みの VM で CPU を変えると、Windows がハードウェアを探し直すことがある。

### CPU の速さ：ノーマル／当時並（起動する前に決める）

GUI の設定画面の「プロセッサ」か、`virarthctl set <name> --cpu-speed normal|period` で選ぶ（VirtualBox の設定と同じく、
動いている最中には変えない）。既定はノーマル。

- **ノーマル**：今の PC の速さ。実行方式（TCG／WHPX）と、TCG のときの時計の設定（下の「速度」）のとおりに動く。
- **当時並**：ゲストの CPU を、その OS の時代の CPU くらいの速さに固定する。
  - win31：約 62 MIPS（Pentium 75〜90 くらい）。win95・nt4：約 125 MIPS（Pentium 133〜166）。win2000：約 250 MIPS。
    win98：約 450 MIPS（Pentium II / III 450）。winme：約 800 MIPS（Pentium III 800）。
  - **速すぎる CPU で止まる古い DOS ソフトは、win31 か win95 で。** Turbo Pascal の CRT を使う DOS のソフトは、CRT の Delay の較正ループ
    （5 命令）が 1 ティック 55ms に約 360 万回（65535 × 55）を超えると「Runtime error 200」で止まる。つまり約 328 MIPS から止まる。
    win31・win95・nt4・win2000 の当時並はそれより遅い。
  - win98・winme は、2026-12-03 からその時代の PC の速さ（DOS のソフトは win31・win95 に任せる、という決め）。それまでは win98・winme も
    Turbo Pascal が止まらない速さにしていた（250、のち 300 MIPS）。Windows のソフトやゲームは、たいてい時計で速さを合わせるので
    ノーマルで問題ない。win98・winme の当時並は、当時の PC の感じに近づけたいとき用。この PC の TCG は 1 コアで単純なループでも
    約 1,000 MIPS なので、winme の 800 はふだんの処理ではノーマルとあまり変わらない。
  - 測った値（win98、DOS 窓の MIPSR、窓を動かしている間は DOS 窓のぶん）：250 MIPS でふだん 248〜252・動かすと 53〜88、
    300 で 298〜305・78〜100、450 で 450〜454・101〜174（仮想 CPU のスレッドはふだん 1 コアの約 74%、動かすと約 82%）。
  - 仕組み（2026-12-03 から）：TCG の `-accel tcg,ips-limit=N`（Virarth の QEMU のパッチ `virarth-ips-limit.patch`）。
    翻訳ブロックが命令の数を数え、1 秒に N 命令より先に進んだぶんだけ仮想 CPU を休ませる。icount は使わないので、時計はいつも実際の時間
    （音も間延びしない）で、I/O で翻訳ブロックを切ることもない。上限より遅いときは、ノーマルの off と同じ速さで動く。
  - それまでは `-icount shift=N,align=on,sleep=on`（ゲストが先に進めば待たせ、遅れれば時計を進める `virarth-icount-catchup.patch`）だった。
    icount の TCG は重く、Windows 3.1 の処理が上限まで出ないことがあり、Win98 SE の起動は 129 秒（ノーマルは 64 秒）。
    さらに、ゲストが画面を描くと約 8 分の 1 に落ちた（下の表）。
  - 測った値（win98、Win98 SE の DOS 窓、Cirrus、試験用コピー、画面なし、2026-12-03）。`MIPSR.EXE` は CMOS の時計（ホストの時刻）で
    測るので、ゲストの時計が遅れても実際の速さが分かる。窓を動かしている間は、Windows が描くのにも CPU を使うので DOS 窓のぶんは減る。

    | 当時並の方式 | ふだん（実際の MIPS） | 窓を動かしている間 | 動かしている間のゲストの時計 |
    |------|------|------|------|
    | icount（shift=2） | 242 | **26〜33** | 実際の 35〜45%（5 秒で 31〜40 ティック） |
    | ips-limit（250 MIPS） | 248〜252 | **53〜88** | 実際の時間（DOS 窓に届くティックは Windows が後回しにする） |

    ips-limit では、窓を動かしている間の仮想 CPU のスレッドは 1 コアの約 91%（ふだんは約 24% で、残りは上限のための休み）。
    ログオン画面まで 80 秒以内（icount では約 130 秒）。
  - 窓を動かしている間の時間の使いみち（2026-12-03、当時並）：QEMU の装置（Cirrus・IDE・PIT など）の処理は 2 秒のうち最大 70ms ほど
    （約 3.5%）、TCG の翻訳のやり直しも 20 秒あまりで約 1,500 ブロックだけ。仮想 CPU の場所を抜き取ると、約 7 割が Windows の
    16 ビットのリング 3（USER のメッセージ処理など）だった。つまり重いのは QEMU の画面処理ではなく、Windows 自身が描き直す仕事で、
    それが上限（このときは 250 MIPS）を使い切る（仮想 CPU のスレッドは上限のための休みを少し残している）。当時の実機でも同じ仕事は CPU がする。
  - win31（ips-limit 62.5 MIPS、`MIPS.EXE`、2026-12-03）：1 ティック 55 万〜58 万ループで安定（icount では 490,331）。
    Turbo Pascal の上限 360 万より十分少ない。
  - WHPX には速さを抑える方法がないので、**当時並のときは WHPX の VM も TCG で動く**（実行方式の設定はそのまま残る）。
    QEMU から仮想 CPU を 1 秒に 1,000 回ほど呼び戻して休ませる方法を試したが、呼び戻すだけ（休ませなくても）で、
    日本語 MS-DOS 6.2V が EMM386 の直後にクラッシュして再起動した。Hyper-V の CPU キャップ（`WHvPartitionPropertyCodeCpuCap`）は
    「サポートされていない」で使えなかった。
  - icount のときに測った値（win31、Japanese MS-DOS 6.2V、2026-11-30）：DOS から見て 1 ティック 490,331 ループで毎回同じ（ノーマルの
    TCG・速度 off では 1,100 万〜1,480 万）。Windows 3.1 で 10 秒の試験音を鳴らすと 9.93 秒で途切れなし。ips-limit の音はまだ聞いていない
    （時計は off と同じく実際の時間なので、off と同じく途切れないはず）。
  - win95（125 MIPS、2026-12-03、インストール直後の Win95 のコピー）：約 30 秒でデスクトップ、ゲストの時計も実際の時間どおり。
  - winme・nt4・win2000 の当時並は、まだ試していない。
- 以前の「実行中に変えられる CPU の制限（`virarthctl cpu`、ツールバーの CPU）」はやめた。ホストから QEMU のスレッドを止める方式で、
  短い時間で見ると粗く（10% にしても 1 ティック 290 万〜420 万ループ）、古いソフトを確実には守れなかった。

#### 速度（TCG でノーマルのときの時計）

速度を固定（`-icount shift=N`）すると、QEMU 11.1（Windows 版）では起動の一部がとても遅くなる。
QEMU は CPU を 100% 使っているのに、ゲストの時計が実際の 1/20 くらいでしか進まない。

- Win98 の起動メニューのカウントダウンが進まない、ScanDisk が何分も止まって見える
- Win98 SE の起動が、shift=3 で 135〜250 秒（auto なら 45 秒）。shift=2 以上の速さでは起動しない
- 起動メディアの OAKCDROM.SYS：shift=4 以上の速さで止まる

なので固定はやめた。win98 / winme は 2026-12-03 から `off`（icount なし、下の「win98 が速度 off の理由」）。それまでは `auto`。
nt4・win2000 は `auto` のまま（off は未検証）。
作成済みの VM は `virarthctl set <name> --speed off`（または GUI の設定の「時計」）で切り替えられる。

#### win95：「Windows 保護エラー」と Virarth Tools の修正

Windows 95 は CPU が速すぎると、起動中に「Windows 保護エラーです。」で止まる（「デバイス IOS を初期化中」、または
何も出ずに）。原因（2026-12-03、ゲストの例外を QEMU で記録して突き止めた）：

- IOS.VXD・ESDI_506.PDR・SCSIPORT.PDR は `LOOP $` を 1,000,000 回まわした時間を VMM の Get_System_Time（ms）で測り、
  10^10 / 時間 / 153 を計算する。時間が 2 ms 以下だと割り算があふれて #DE。
- NDIS.VXD は 1,048,576 回の LOOP の時間 × 1000 で割る。時間が 0 だと #DE（KB 192841）。

QEMU では上限を付けても防ぎきれない。ips-limit の貯金（最大 20 ms 分を一気に走る）と、ホストが忙しいとき（ほかの QEMU が
動いているとき）にタイマー割り込みが遅れてゲストの ms 時計が遅れることの両方で、測った時間が短くなる：

| 速度（ほかの QEMU 2 つを負荷に） | 結果 |
|------|------|
| 上限 125 / 500 / 1000 MIPS | 約 3 回に 1 回 保護エラー（NDIS、IOS） |
| 上限 125 / 250 MIPS + `ips-precise=on` | 約 5 回に 1 回（負荷なしでも 125 で 6 回に 2 回） |
| 上限 50 MIPS + `ips-precise=on` | 11/11 OK（負荷あり 5 回を含む） |
| icount shift=3 | 3/3 OK、ただし起動に約 160 秒 |
| **ファイルを直した Win95、上限なし** | **6/6 OK** |

なので直すのはゲストの方。Virarth Tools（エージェント 14 から）が Windows 95 のとき、IOS・ESDI_506・SCSIPORT・NDIS のファイルの割り算を、時間が 0 でも
あふれないように書き換える（IOS 型：`時間 = max(時間, 1)` で 10^10/153 を割る、NDIS：`(時間 or 1) << 10`）。元のファイルは
`WINDOWS\VIRARTH\ORIG95\` に残す。書き換えはエージェントの起動時とシャットダウン時（Windows のセットアップが戻した場合）にも確かめる。
エージェントは HELLO に `fastcpu` を付けて知らせ、ホストは `VmConfig.FastCpuFixed` に覚える。

IOS は普通 `VMM32.VXD` の中にあり（そこには、この割り算はない）、更新版（OSR2 など）は `SYSTEM\VMM32\IOS.VXD` に置かれて、
中のものの代わりに読まれる。エージェント 18 までは `SYSTEM\IOS.VXD` しか直していなかったので、`SYSTEM\VMM32\IOS.VXD` のある
Windows 95 では、`fastcpu` と言いながら全速で「デバイス IOS を初期化中: Windows 保護エラー」で止まった（2026-12-07、テスト用コピー）。
エージェント 19 は `SYSTEM\VMM32\IOS.VXD` も直す（元は `ORIG95\VMM32\`）。ホストは 19 からの `fastcpu` だけを信じ、18 までの VM は
Tools を入れ直すまで 50 MIPS の上限のまま動く。直したあと、そのコピーは上限なしで 3 回続けて起動できた。

win95 のプリセットは `off`。Tools が直すまで（`FastCpuFixed` が false の間）は 50 MIPS の上限に `ips-precise=on`
（`Presets.SpeedCap`、当時並のときも。QEMU の `-accel tcg,ips-limit=N,ips-precise=on`：約 50 µs ごとに上限を守り、貯金をせず、
1 ms 未満の先走りは寝ずに待つ。ホストの CPU を少し余計に使う）。125 MIPS + precise では、ほかに QEMU が動いていなくても
6 回に 2 回 IOS で止まった。50 MIPS では 11 回とも起動した（6 回はほかに何もなし、5 回はほかの QEMU 2 つと一緒。デスクトップまで 90 秒以内）。
それでも止まったらリセットする。直ったあとは上限なし。WHPX では上限が付けられない（9x の WHPX はサポート外）。

#### win98 が速度 off の理由（画面を描くと CPU が遅くなる）

auto（`-icount shift=auto`）の win98 で、「画面が変わると CPU まで遅くなる」。Win98 SE の DOS 窓で CPU の速さを測りながら
（`MIPSL.EXE`：1 ティック 55ms に回るループの数を 1 秒ごとに出す）、別の窓のタイトルバーをつかんで 12 秒ほど動かした（2026-12-03、試験用コピー、Cirrus）。

| 速度・画面 | ふだん | 窓を動かしている間 |
|------|------|------|
| auto、GUI の中 | 500〜565 MIPS | **7〜9 MIPS** |
| auto、画面なし（`--display none`） | 150〜510 MIPS | **10〜12 MIPS** |
| off、画面なし | 1,100〜1,340 MIPS | 300〜600 MIPS |
| off、GUI の中 | 1,110〜1,360 MIPS | 290〜520 MIPS |

- 画面を出さなくても同じように落ちるので、原因は画面の表示（SDL、GUI への埋め込み）ではない。QEMU に時間を測る仕掛けを入れて確かめると、
  画面の更新にかかる時間は窓を動かしている間でも 2 秒のうち約 50ms（2.4%）、1 回の更新は 2.7ms 以下だった。
- 原因は icount。命令を数えるので TCG がふだんから約 2.5 倍遅く、ゲストが画面（Cirrus の VGA）を描くたびに
  QEMU の装置のコードに処理を回す重い道を通るので、描いている間はさらに数十倍遅くなる。
- off の代償は win31 と同じで、DOS から見た CPU が速い（1 ティック約 900 万ループ）。速すぎる CPU で止まる古い DOS ソフトは「当時並」で。
  当時並も以前は icount で、画面を描くと同じように遅くなっていた。2026-12-03 から icount を使わない方式に変えた（上の「CPU の速さ」）。

QEMU の `-icount ...,align=on`（ゲストが実際の時間より先に進まないように待つ）は使っていない。
手元のPCではホストが 125 MIPS に追いつかないので効果がなく、「guest is late」という警告を毎秒出し続けるだけだったため。

#### win31 が速度 off の理由（音）

Windows 3.1 の SB16 の音が、プチプチ途切れていた。10 秒の試験音（440 Hz）を鳴らし、ホストのスピーカーに出た音を録音して測った
（WASAPI ループバック）。

| 速度 | 10 秒の音にかかった時間 | 音の飛び |
|------|------|------|
| auto（以前の既定） | 14 秒 | 1 秒に約 8 回 |
| shift=4 + align + 遅れたら時計を進める（試作） | 10.0〜10.6 秒 | ホストが空いていれば 1 回、ほかのアプリが CPU を使っていると 1 秒に約 10 回 |
| off（今の既定） | 10.0 秒 | 0〜1 回（ほかのアプリが CPU を使っていても 0 回） |

- auto では、Windows 3.1 が CPU を休ませないため、ゲストの時計が実際の時間より 0.2 秒進んだり 0.7 秒遅れたりを繰り返した
  （QEMU の shift の自動調整は 2 倍刻みで揺れ、たまった遅れを取り戻さない）。QEMU の音はその時計で動くので、間延びして途切れた。
- icount を使うと TCG がかなり遅くなる（Windows 3.1 で約 15〜60 MIPS）。時計を実際の時間に合わせても、ホストが忙しいと
  ゲストのサウンドドライバが DMA のバッファを補充しきれず、古い音がもう一度鳴った。
- ゲストの中だけで録音すると（QEMU の wav）どの速度でも途切れないので、Sound Blaster のエミュレーション自体は問題ない。
  Windows 3.1 のドライバ（Windows 付属の `sndblst2.drv`）は 8 ビットなので、「サー」という雑音（S/N 約 42 dB）は残る。

**off の代償：DOS から見た CPU が速すぎる。** 測った値（1 ティック 55ms に回る 7 命令のループの回数）：

| 速度 | 1 ティックのループ数 |
|------|------|
| auto | 約 7,600（直前まで暇だったとき。忙しいと上がる） |
| off、CPU 100% | 1,100 万〜1,480 万 |
| off、CPU 25% | 155 万〜317 万 |
| off、CPU 10% | 294 万〜417 万（制限が短い時間では粗く、25% より速いことがある） |

Turbo Pascal の CRT を使う古い DOS ソフトは、1 ティックに約 360 万回より多く回ると「Runtime error 200」で止まる。
そういうソフトを使うときは、CPU の速さを「当時並」にする（上の節。音も途切れない）。
前に作った win31 の VM は、`virarthctl set <name> --speed off` で off になる。

### WHPX モード（試験的）

`virarthctl set <name> --accel whpx`（または `start --accel whpx`）で、ゲストのコードをホストの CPU で直接動かす（Windows Hypervisor Platform）。

- **新しく作る nt4・win2000 の VM は、最初から WHPX**（2026-12-05 から。Windows の機能「Windows ハイパーバイザー プラットフォーム」が
  オフの PC では TCG。`create --accel tcg` で TCG にもできる。前に作った VM の設定はそのまま）。GUI の作成画面の注意書きにも出る。
- **WHPX でサポートするのは NT 系（nt4・win2000、のちの XP 以降）だけ。MS-DOS・Windows 3.1・Windows 95/98/Me の WHPX はサポート外**
  （2026-12-05 に決定。起動はできるが、WHPX でだけ起きる不具合は直さない。NT と比べて不具合が多すぎるため）。
  GUI の設定で WHPX を選ぶと、その下に「⚠ …WHPX はサポート外です。」と理由が出る（起動するときには何も言わない。CPU の速さが
  当時並のときは TCG で動くので出ない）。理由：DOS から見た CPU が速すぎる（Turbo Pascal の「Runtime error 200」や 9x の「高速 CPU で
  保護エラー」）、EMM386 の EMS がページフレームを作れない、9x は VGA への書き込みが多くて速くならない。
- **逆に NT 4.0・2000 は TCG（エミュレーション）が非推奨**（2026-12-08 に決定。起動はできる）。GUI の設定で TCG か CPU の速さ「当時並」
  （TCG で動く）を選ぶと「⚠ …エミュレーション（TCG、当時並の速さも含む）は非推奨です。」と出て、`virarthctl set` も注意を出す。
  理由：2026-12-07 の動画再生の測定で、2000 は TCG 当時並（250 MIPS）だと Video 1・Cinepak・MPEG-1 が全部乱れ、WHPX では全部正常。
  NT 4.0 は TCG 当時並でも正常だったが、WHPX でも同じく正常で、TCG にする利点がない。NT 系の WHPX の不具合は直す対象。
- **Windows 2000 の起動が WHPX だととても遅い**（TCG から WHPX に切り替えると、7 分たっても起動ロゴのまま）。原因は起動ロゴ画面
  （bootvid の 16 色 VGA）：VGA への書き込み 1 回ごとに仮想 CPU が止まり、QEMU の VGA エミュレーションに処理が回る。
  WHPX はこの行き来が TCG よりずっと重い。`boot.ini` に `/noguiboot` を付けてロゴを出さないと、WHPX でも TCG でも約 100 秒でデスクトップが出た
  （2026-12-01、win2000 のコピーで測定。QEMU の `kernel-irqchip=on` にしても変わらなかった）。
  - Virarth Tools 11〜14（NT 系）は、インストールするときに `boot.ini` の Windows の行に `/noguiboot` を足していた（元のファイルは
    `boot.ini.virarth`）。下の VGA バーストでロゴが重くなくなったので、**Tools 15 からは逆に外す**（`[operating systems]` の行から
    ` /noguiboot` を消し、`boot.ini.virarth` も消す。`boot.ini.virarth` の元のファイルに `/noguiboot` があったら、ユーザーが自分で
    付けたものとしてそのまま）。前から入っている VM は、Tools CD を入れてインストールし直し、Windows を再起動するとロゴが戻る
    （w2kt のコピーで確認：ロゴが出て、エージェント 15 がつながるまで virarthctl から 41 秒）。
  - `/noguiboot` のあとも WHPX は TCG より遅かった（2026-12-04、エージェントがつながるまで WHPX 77〜92 秒、TCG 上限なし 51〜55 秒）。
    VM exit を数えて分かった原因は 2 つで、どちらも QEMU 側で直した（ログオンまで 36〜53 秒）：
    - NTLDR が BIOS でディスクを読む間、`rep insw` を QEMU の命令エミュレータが 1 ワードずつ処理し、1 セクタに 1.5〜2 ms かかっていた
      （約 300 KB/s、約 20 秒）。`virarth-whpx-string-io.patch` で、まとめて 1 回で処理する（アドレス変換はページごとに 1 回）。
    - Windows 2000 の Creative SB16 ドライバ（ctlsb16.sys）が、MPU-401（330h）の返事を待ってポート 331h を読み続けていた（約 17 秒）。
      QEMU の SB16 には MPU-401 がない。`virarth-sb16-mpu401.patch` で、UART モードの MPU-401 の最小限の受け口を足した
      （`-device sb16,mpu401=0x330`。MIDI のデータは捨てる）。Virarth は win2000 のプリセットのときだけ付ける。
    - Windows 本体のディスクはバスマスタ DMA で、こちらは遅くなかった。
  - 起動ロゴも、ロゴありで 300 秒たってもロゴのままだったのが、ロゴなしとほぼ同じ時間で起動するようにした
    （2026-12-04、w2kt のコピーを QEMU から直接・SB16 と MPU-401 付きで：ロゴあり 38 秒 ×6 回（1 回だけ 47 秒）、ロゴなし 36〜37 秒）。
    bootvid.dll は 16 色 VGA に 1 バイトずつ書く（`mov [edi],cl / inc edi / … / jnz` のループ）ので、1 バイトごとに VM exit になっていた。
    `virarth-whpx-vga-burst.patch`：VGA のメモリ（A0000〜BFFFF）か VGA のポート（3C0〜3DF）で exit したら、そのあとの命令を
    VGA に触っている間は QEMU の x86 エミュレータで続けて実行する（32 ビットのカーネルのコードだけ。VGA にもポートにも触らない命令が
    48 個続くか、実行できない命令か、割り込みが来たら終わり。アドレス変換・セグメント・命令のバイトは 1 回の exit の間だけ覚えておく）。
    `VIRARTH_NOBURST=1` で切れる。`VIRARTH_VBSTAT=1` で、1 秒ごとにバーストと exit の数・止まった理由・多いポートを標準エラーに出す。
    - 最初の版（ジャンプだけ足した）はロゴありで約 60 秒だった。数えると、バーストが 1 回 30 命令ほどで、ret・pop・push・lea で止まっていた
      （bootvid は 1 ピクセルごとに関数を呼ぶ）。call・ret・push・pop・leave・pushf・lea・shr・sar・shl・imul・cwd/cdq・cbw/cwde・setcc・cmov・
      neg・nop をこのパッチで足した（スタックはベース 0・4GB・32 ビットのときだけ）。
    - QEMU の `exec_neg` は、結果を書く先を間違えている（`neg` の結果が反映されず、別の場所に 0 を書く）。バーストが長くなったら
      Windows 2000 が STOP 0x50（PAGE_FAULT_IN_NONPAGED_AREA、0xF0010321）で止まった。上流の `neg` に戻すと 2 回とも再現し、
      自前の `neg` では 13 回以上起動して一度も出ない。
    - QEMU のデコーダは、知らない命令（`popf`、x87 など）に出会うと QEMU ごと止める。call・ret で先へ進めるようになったら、Win3.1 の
      エンハンスドモードで `failed to decode instruction 9d` で落ちた。バーストで実行できる命令以外は、デコードする前に止める。
      そのあと Win3.1 のエンハンスドモードが WHPX でプログラム マネージャーまで起動することを確かめた。
    - ロゴの間は、ロゴの下の青い帯のアニメーションが毎秒約 1200 回描き直し、CPU の 2 割ほどを使う（ゲストはほとんど HLT で待っている
      区間なので、時間にはあまり響かない）。残りの差 1〜2 秒は、最初にロゴ全体を描く約 1.5 秒。
    - ユーザーと決めて（2026-12-04）、ロゴを出すことにした（Tools 15）。WHPX の起動の速さの修正はここまでで終わり。
- **NT 4.0 も WHPX では `kernel-irqchip=off`（QEMU の APIC）で動かす**（2026-12-18 から。2026-12-05〜17 は on だった。
  下の `virarth-whpx-event-irq.patch` でハングが直ったので戻した）。ほかのプリセットはずっと off
  （Hyper-V の APIC だと Win9x でシリアルの割り込みが来なかった）。NT 4.0 の HAL は IRQL を APIC の TPR で切り替える。
  off（QEMU の APIC）だと、第 2 段階のセットアップでウィザードが空のまま固まった（LAPIC の ISR に IDE の割り込み 177 が残る。
  ユーザーの nt4 のコピーを QEMU から直接起動して 4〜6 割）。on では 13 回ともウィザードが出た。エージェント（COM1）は、
  NT 系で on でも双方向に動くことを win2000 のコピーで確かめた（`HELLO?` に毎回返事）。直したこと（QEMU 側）：
  - `virarth-whpx-kick.patch`：WHPX は仮想 CPU を止める（cancel）とき、実行中でなくても止めていた。止めるのが実行の外で起きると、
    次の実行が 1 命令も進まずに 10 µs で戻る。RTC のように何度も割り込みを上げる装置があると、ゲストがほとんど進まなかった。
    実行中（とその直前）だけ止めるようにした（実行の外で来た停止や run_on_cpu の頼みは、次の実行の直前に見て止める）。
    off でもバーストを切れば、これで 5 回ともハングしなくなった。
  - バースト：Hyper-V の APIC のときに TPR への書き込みをバーストが QEMU 側で処理してしまい、vga.dll で STOP 0x0A になった（9 回に 1 回）。
    バーストは割り込みコントローラ（0xFEC00000 以上）に触らない、ポートは VGA（3B0〜3DF）だけ、割り込みが待っているときは始めない。
  - off でバーストありのときのハング（3〜6 割、ISR 177）：`virarth-whpx-event-irq.patch`（2026-12-18）で直した。VGA メモリへの
    `rep movsd`（cirrus.dll の描画）を QEMU のエミュレーターが途中まで実行して例外になると、その例外を Hyper-V に渡す
    （`WHvRegisterPendingEvent`）。その実行がキャンセルされ、次の実行で IDE の割り込みも `WHvRegisterPendingInterruption` で
    入れると、Hyper-V は片方だけ配ってもう片方を捨てる。QEMU の APIC は割り込みを処理中（ISR）にしたままなので、それ以下の
    優先度（キーボード・マウス・DPC）が二度と来なくなっていた。例外がまだ配られていない間は割り込みを入れないようにした
    （割り込みは要求されたまま残り、例外が配られた後に入る）。メモリに記録して最後に書き出す版の QEMU で突き止めた。
    セットアップの GUI 部分まで：直す前 9 回中 3 回ハング → 直した後 20 回ともハングなし（記録版 10 回・配布版 10 回）。
    ユーザーの nt4 のコピーも off で起動・ログオンできた（ほかに 3 回起動して 3 回ともログオン画面まで）。on のときの vga.dll の STOP 0x0A（9 回に 1 回）も off なので起きない。
  - スタンバイ：再開するとすぐ hal.dll で STOP 0x0A になっていた（アイドル ループの HLT の次で、アドレス 0 の #PF）。
    QEMU の WHPX は例外を Hyper-V に渡したあと `exception_injected` だけを消し、`exception_nr` を最後の例外（VGA の
    バーストで起きた #PF など）のまま残していた。読み込みのとき x86 の `cpu_post_load` は `exception_nr` が -1 でなければ
    「配っている途中の例外」とみなすので、再開した直後に古い #PF（CR2 = 0）が入っていた。`virarth-whpx-excp-nr.patch` で、
    渡した例外を KVM と同じく配り終えた扱い（`exception_nr = -1`）にした。2026-12-18 にコピーで、ログオン画面とデスクトップで
    4 回ずつ、続けて 4 回のスタンバイ・再開をして、毎回スタート メニューが開くのを確かめた（2000 のコピーも 1 回）。
- **Windows 2000 のインストールが WHPX で途中で再起動する**（2026-12-05、`virarth-whpx-fp-win2k.patch`）。GUI セットアップの
  「コンポーネントのインストール」で IIS の構成が終わった直後に、セットアップの画面が消え（ブルースクリーンではない）、約 30 秒後に
  Windows が自分で再起動して GUI セットアップがやり直しになった（4 回中 2 回）。VirtualBox のマニュアルにある、Windows 2000 の
  ディスク ドライバーの競合（IDE の割り込みが早すぎると壊れる。VirtualBox は IRQDelay で回避）と同じ症状。QEMU の `-win2k-hack` は
  PIO の書き込み（16 回に 1 回）しか遅らせず、GUI セットアップが使うバスマスタ DMA には効いていなかった。`-win2k-hack` のときは
  DMA の完了割り込みも 1 ms 遅らせるようにした（Virarth が付けるのはインストールが終わるまで）。プロダクト キーの入力があるので
  インストールの通しはこちらでは試していない。ついでに、WHPX のレジスタ同期が x87 の 80 ビットのうち仮数しか書き戻していなかった
  （符号と指数は未初期化のスタック）のも直した（DOS の検査プログラムでは壊れる様子は出なかった。たまたま同じ値が残っていたため）。

    テストのとき：QEMU を直接起動するテスト（`guest\w2k\rawboot.ps1`）は、SB16 を付けないと MPU-401 の待ち（ポート 331h、約 20 秒）が
    そのまま残る。`-Extra @('-audiodev','none,id=snd0','-device','sb16,audiodev=snd0,mpu401=0x330')` を付けて測ること。

- CPU の型番（CPUID で見える Pentium II など）とその他のハードウェアは固定のまま。速度だけがネイティブになる。
- 速度の固定（icount）は使えない。Win95/98 の「高速CPUで Windows 保護エラー」が出るかもしれない。
- CPUID で隠した機能（SSE など）も、実際には使えてしまう。細かい挙動はホストの CPU 次第。
- Windows の機能「Windows ハイパーバイザー プラットフォーム」が必要。QEMU の Windows 版では x86_64 版の QEMU だけが WHPX に対応しているので、自動でそちらを使う。
- Virarth Tools はエージェント 6 以降が必要。5 までは WHPX だとエージェントのスレッドが作れず（`CreateThread` にスレッド ID の置き場所を渡していなかった。
  Win9x ではこれが必須で、TCG ではたまたま動いていた）、ホストにつながらなかった。WHPX で使う VM には、新しい Tools CD を入れ直すこと。
- WHPX では、シャットダウンのあと Windows の終了画面（真っ黒）のまま電源が切れないことがある。そのときは「パワーオフ」で止める。
- Windows 3.1 の 386 拡張モードは、QEMU そのままでは起動せず、黙って DOS に戻った。WHPX では文字列の I/O（`rep insw` など）を
  QEMU の x86 エミュレータが代わりに実行するが、そのページテーブルの読み取りが、ページングで割り当て直されたメモリ
  （拡張モードの DOS 仮想マシン）で違う物理アドレスを返し、BIOS 経由で読んだ KRNL386.EXE が壊れていた。
  Virarth の QEMU（`virarth-whpx-gva.patch`）は、アドレスの変換を Hyper-V（`WHvTranslateGva`）に任せる。
- win31 を WHPX で動かしたとき（Japanese MS-DOS 6.2V + Windows 3.1、2026-11-30）：DOS、拡張モードと標準モードの Windows が起動し、
  SB16 の 10 秒の試験音は途切れずに鳴った（TCG の速度 off と同じ）。DOS から見た CPU は 1 ティック約 980 万ループで、
  Turbo Pascal の「Runtime error 200」は避けられない。テスト用の道具でキーを 40ms 間隔・60ms 押しっぱなし（前のキーを離す前に
  次を押す）で送ると DOS が取りこぼしたが、250ms 間隔では取りこぼさなかった。人が GUI で打つ場合は未確認（その速さでは打てない）。

## GUI

`Virarth.exe`（`virarthctl.exe` と同じフォルダ）は VMware Workstation に似た画面で、左のライブラリから VM を選ぶとタブで開く。
メニューとツールバーから、作成・起動・シャットダウン・スタンバイ・パワーオフ・設定・スナップショット・CD の入れ替え・
共有フォルダ・Virarth Tools の挿入ができる。アイコンは Bootstrap Icons（デバイス）と Fluent UI System Icons（そのほか）。

### デバイス バー

VM の画面が出ているあいだ、ウィンドウの右下に VM のデバイスのアイコンが並ぶ（VMware・VirtualBox と同じ）。

- ハードディスク・CD/DVD・フロッピーは、読み書きしている間、右下のランプが緑に光る。
- CD/DVD（2 台目も）とフロッピー（B: も）：クリックか右クリックで「イメージを選ぶ」「取り出す」。動いたまま入れ替わり、
  次に起動したときもそのまま。
- ネットワーク：「ケーブルを抜く」「ケーブルをつなぐ」（ゲストからはケーブルが抜けたように見える）。抜いたままにできるのは
  GUI が動いている間と、その VM を止めるまで（次の起動ではつながっている）。
- プリンタ：「印刷したものを開く」、共有フォルダ：「共有フォルダを開く」。
- アイコンにマウスを載せると、何がつながっているか出る。
- ダイアログは、データが消える・不安定になるもの（削除・パワーオフ・スタンバイの状態を捨てる・スナップショットに戻す・
  起動ディスクを外すなど）と、うまくいかなかったときだけ。それ以外のお知らせ（Tools の CD を入れた、見当たらない CD を空にして
  起動した、Tools が応答しないなど）は、ウィンドウの下のステータス バーに数秒出る。
- CLI では `virarthctl cd <name> <ISO> --drive 2`・`virarthctl floppy <name> <IMG> --drive 2`・`virarthctl eject <name> --drive 2`
  が 2 台目の CD/DVD とフロッピー B: を入れ替える。

### 画面

- 起動した VM の画面（QEMU の SDL ウィンドウ）は、その VM のタブの中に表示する。GUI から起動したときは、QEMU が窓を最初から
  タブの中に作る（GUI がタブの窓を環境変数 `VIRARTH_PARENT_HWND` で渡し、Virarth の QEMU の `virarth-sdl-parent.patch` がそこに作る）。
  なので、窓がいったんデスクトップに出てからタブに移ることはない。3D パススルーで qemu-3dfx が窓を作り直すときも同じ。
  `virarthctl start` を手で使ったときだけは、QEMU が自分の窓を作り、あとから GUI が取り込む。
- ウィンドウでは、画面はいつもゲストの解像度のまま、**拡大も縮小もしない（1:1）**。ゲームの画面がぼやけない。
  - 普通の大きさのウィンドウでは、ゲストの解像度が変わると、ウィンドウの大きさが画面にぴったり合うように変わる。
    「表示」→「今すぐウィンドウを画面に合わせる」でも合わせられる。
  - 最大化しているときは、ウィンドウの大きさはそのまま。画面がタブより大きければスクロールバーが出る。
- 全画面（Ctrl+Alt+Enter）では、Virarth Tools がつながっていれば、ゲストにモニターに入るいちばん大きい解像度を頼む
  （エージェントの `RES FIT`。制御パイプの `res fit <w> <h>`）。全画面を終えると、前の解像度に戻す。ただし、自分の解像度を使う
  全画面のゲームが動いている間は戻さない（その下で解像度を変えるとゲームが壊れ、黒い画面になっていた）。ゲームが終わってゲストが
  全画面で頼んだ解像度に戻ったら、そのとき戻す。エージェント 25 からは、全画面のプログラム（枠のない窓が画面全体を覆っている）が
  前にいる間は `RES` を断る（`ERR RES BUSY`）ので、ゲーム中に全画面にしても解像度は変わらない。
  Windows 9x は、保存しない解像度の変更（ゲームがするもの）ではタスクバーを動かさないので、全画面で 1920×1080 にすると
  タスクバーが 800×600 のときの場所に残り、消えたように見えた。エージェント 25 は 9x では「画面のプロパティ」と同じく保存して
  変え（`CDS_UPDATEREGISTRY`）、変える前の解像度を `HKLM\Software\Virarth\Tools` の `ResFrom` に覚えておく。全画面のまま VM が
  止まったら、次にエージェントが起動したときに戻す（2026-12-15 に Win98 のコピーで、タスクバーが下に移るのと、全画面のまま
  止めて起動し直すと 800×600 に戻るのを確かめた。XP は保存しない変更でもタスクバーが動く）。ゲストが合わせられない画面
  （ゲームが自分で選んだ解像度、MS-DOS、Tools なし）は、モニターに入るいちばん大きい整数倍（1 倍・2 倍・3 倍…）に拡大し、
  まわりは黒くなる（1 画素がそのまま 2×2・3×3 の画素になるので、ぼやけない）。モニターより大きい画面だけは、縦横比を保って縮小する。
  拡大は「表示」→「全画面で拡大する（整数倍）」か、全画面の上の帯のボタンでオン・オフでき（オフなら 1 倍のまま）、`gui.ini` に残る。QEMU の SDL は窓いっぱいに
  描く（`SDL_RenderSetLogicalSize`）ので、GUI は QEMU の窓をちょうどその大きさにする。マウスの位置は窓の上で決まるのでずれない
  （2026-12-13 に Me のコピーで、1920×1080 への切り替え・800×600 の拡大・終えたときに 1024×768 に戻るのを確かめた）。
- QEMU が同じ起動の中で起動し直したとき（Tools の画面ドライバのための std VGA への切り替え）も、GUI は次の問い合わせで新しい窓を
  取り込む（2026-12-13 に 2000 のコピーで確かめた）。
- ゲストの解像度は、GUI が 1 秒ごとに QEMU に問い合わせている（QMP の `screendump` を使う。QEMU の窓は取り込まれると自分では大きさを変えなくなるため）。

### マウスとキーボード

マウスとキーボードは GUI が受け取って、QMP で QEMU に送る（QEMU の窓は表示だけで、入力は受けない）。

- Virarth Tools のマウス統合が有効なら、ホストのカーソルの位置がそのままゲストのカーソルになる。
  画面の上ではホストのカーソルは消えて、ゲストのカーソルだけが見える。画面のまわりの余白では、ゲストには何も送らない。
- マウス統合がないとき（Tools を入れる前など）は、画面をクリックするとマウスが VM に閉じ込められる。**Ctrl+Alt** で放す。
- Windows キー、アプリケーション キー、Ctrl+Esc もホストではなく VM に送る。Ctrl+Alt+Del はツールバーのボタンかメニューから。
- VM の画面にキー入力があるあいだは、ホストの IME を切っている（キーがホスト側で文字に変換されないように）。

### 起動と終了

- VM は GUI が裏で `virarthctl start` を呼んで起動する。
- **GUI を閉じると、画面のある VM も止める**（VM のタブを閉じたときは、その VM だけ）。閉じる前に聞かれる:
  - はい：ゲストをシャットダウンして、止まってから閉じる（Virarth Tools がなければ、ゲストの中で Windows を終了する）
  - いいえ：パワーオフ（強制終了）して閉じる
  - キャンセル：閉じない
  
  シャットダウンを待っているあいだにもう一度閉じると、パワーオフするか聞かれる。
  QEMU の窓を GUI の外に戻すと固まることがあるため（「注意」参照）、VM を GUI だけ残して動かし続けることはしない。
- 画面のない VM（`virarthctl start --display none`）は、GUI を閉じても動き続ける。
- 起動時の出力は VM のフォルダの `virarth.log` に残る。QEMU が終わると、その時刻と終了コードが書かれる
  （`virarth: 16:31:47 QEMU exited (code 0)`）。パワーオフやシャットダウンを頼んだときも、その旨が残る。
- パワーオフは、まず QMP で QEMU に `quit` を頼み、30 秒たっても終わらなければプロセスを止める（そのときは `virarth.log` に残る）。
- ディスクは Virarth 用の形式 **VRD**（`disk.vrd`、設計と確かめたことは [docs/vrd-format.md](docs/vrd-format.md)）。
  writeback（`cache.writeback=on`）で速く、QEMU を `taskkill /F` で止めても何も消えない。ホストが停電で落ちても、
  失うのは最後の約 1 秒の書き込みだけで、イメージは壊れない（データも管理情報もすぐファイルに書き、1 秒ごとにフラッシュする。
  停電のあとは、最後の 1 秒に書いたところを CRC で確かめて、届いていなかったものを前に戻す）。
  4KB の書き込みを 1 つずつ 64MB：qcow2 の writethrough 24.2 秒 → VRD 0.68 秒（上書きは 0.42 秒で raw と同じ）。
  日本語版 MS-DOS 6.2V で `XCOPY C:\WINDOWS`（20.3MB）：qcow2 の writethrough 約 75〜81 秒 → VRD 約 21 秒。
  XCOPY が終わった 1 秒後に QEMU を `taskkill /F` で止めても、コピーしたファイルは全部残り、`CHKDSK` も問題なし。
  スナップショットは今までどおり `qemu-img snapshot`。
- 前からある VM の `disk.qcow2` はそのまま使え、今までどおり writethrough（`cache.writeback=off`）で開く。qcow2 は管理情報を
  QEMU のメモリに溜めるので、writeback だと QEMU が落ちたときにゲストが書いたはずのデータが消えた（DOS や Windows 9x は
  フラッシュを頼まないので、起動してから書いたもの全部のこともある。実際に、入れたばかりの MS-DOS や Windows 3.1 が消えた）。
  その代わり書き込みが遅い（DOS で 14.4MB のコピー：16.8 秒 → 47.3 秒）。VRD に移すには、VM を止めて
  `virarthctl convert <name>`（`VmOps.ConvertDisk`。`qemu-img convert -O vrd` で `disk.vrd` を作り、元のディスクは `disk.qcow2.old` に
  名前を変えて残す。qcow2 のスナップショットは移らず、`.old` の中にだけ残る）。1.1GB の win2000 で約 13 秒。
- ほかのエミュレータの VM から乗り換えるときは、Virarth で同じ OS のプリセットの VM を作ってから
  `virarthctl convert <name> --from <ディスク>`（VMware `.vmdk`、VirtualBox `.vdi`、Hyper-V / Virtual PC `.vhd`・`.vhdx`、`.qcow2`、
  raw の `.img`。形式は qemu-img が見分ける）。VM の今のディスクは `.old` で残る。ハードウェアが変わるので、最初の起動で Windows が
  新しいハードウェアを見つける。Windows NT / 2000 を SCSI や SATA のディスクから移すと INACCESSIBLE_BOOT_DEVICE で起動しないことが
  ある（元のエミュレータで標準の IDE ドライバを使えるようにしておく）。CLI だけ（GUI にはない）。
  2026-12-04 に、win2000 のコピーの qcow2 を変換して起動し、その qcow2 から作った `.vmdk` を `--from` で入れて `qemu-img compare` で同一を確かめた。
- CLI と GUI は同じ設定（`~/Virarth/vms/<name>/<name>.vrx`）を使う。`.vrx` は INI 風のテキスト（`[vm]` の下に `キー = 値`、
  リストは同じキーを繰り返す、知らないキーは読み飛ばす）。前の版の `vm.json` は読んだときに `.vrx` にして `vm.json.old` に残す。
  `.vrx` をダブルクリックすると GUI が読み込む（登録済みならその VM を開く。GUI は 1 つだけで、2 つ目はファイルを渡して終わる）。

### スタンバイ（VMware の「一時停止」）

動いている VM の状態（メモリと機器の状態）を VM のフォルダに保存して QEMU を終わらせ、次のパワーオンでその続きから再開する。
Windows のシャットダウンも起動も待たなくてよく、開いていたウィンドウもそのまま戻る。

- GUI：ツールバーの月のボタン、または「仮想マシン」→「スタンバイ」。スタンバイ中の VM はライブラリの丸が青、タブが青い月で、
  状態は「スタンバイ中」。「パワーオン」（VM のページでは「この仮想マシンを再開」）で続きから動く。
  「仮想マシン」→「スタンバイの状態を破棄」で、保存した状態を捨てられる（次は Windows が最初から起動する。電源を切ったのと同じ）。
- CLI：`virarthctl standby <name>`、`virarthctl start <name>`（スタンバイ中なら再開）、`--no-resume`、`virarthctl standby <name> --discard`。
  `status`・`list`・`info` にスタンバイ中かどうかが出る。
- ファイル：`standby.state`（状態。中身はおおよそゲストが使っているメモリの分：256MB の Win98 のデスクトップで約 90MB）と
  `standby.json`（保存したときの機器構成とディスクの大きさ・更新時刻）。再開すると両方消える。
- 時間：256MB の Win98 で保存 1〜3 秒、再開 1〜2 秒（ディスクのキャッシュ次第）。
- 再開すると、Virarth Tools のエージェントがつながり直したところでホストが時計（TIME）を送る。スタンバイの間止まっていた
  ゲストの時計が今の時刻に戻る（Tools の「時計を合わせる」が on のとき。既定で on）。共有フォルダもつなぎ直す。
- Cirrus（NT 4.0 の画面）は、ハードウェア カーソルの色（隠しパレット）も保存する（`virarth-cirrus-cursor-palette.patch`）。
  元の QEMU は保存しないので、再開するとポインタが真っ黒だった（この版より前に保存したスタンバイは黒いまま）。
- **使えないとき**（ボタンは押せず、ツールチップとメニューに理由が出る。CLI はエラー）：
  - WHPX の VM（NT 4.0・2000・XP）も使える（NT 4.0 は 2026-12-18 から。上の `virarth-whpx-excp-nr.patch`）：元の QEMU は WHPX の VM の保存を一律に断るが（`State blocked due
    to missing dirty memory tracking support…`）、割り込みコントローラーが QEMU 側なら CPU の状態は QEMU が全部持っているので、
    Virarth の QEMU は断らない（`virarth-whpx-save.patch`）。止めてから保存するので、書き換わったメモリの追跡もいらない。
    ただし QEMU は WHPX では毎回全部のメモリを書き換わったとみなすので、保存の停止時間の上限を目いっぱい（2000 秒）にしてある
    （既定の 300 ms のままだと終わらず、メモリを何度も書き続けた）。
  - **3D パススルー（qemu-3dfx）**：3D の状態はホストの OpenGL の中にあり、保存できない。
- **状態が捨てられるとき**：保存したあとに、機器の設定（メモリ・CPU・コア数・画面・音・ネットワーク・動かし方・速さなど）か
  ディスクが変わったら、次の起動で状態を捨てて Windows を最初から起動する（`virarth.log` に理由が出る）。保存した状態は、
  そのときのディスクの中身とセットでしか正しくないため。CD とフロッピーは入れ替えてもよい。共有フォルダも変えてよい。
  スタンバイ中はスナップショットと `convert` を断る（ディスクが変わるので）。GUI では、設定でハードウェアを変えて保存するときだけ注意が出る（CD・フロッピーの入れ替えでは出ない）。
  QEMU が状態を読めなかったとき（Virarth を更新して QEMU が変わったときなど）も、状態を捨てて最初から起動する。
- 起動のしかた（CD・フロッピーから）は保存したときと同じになる。スタンバイ中に「CD から起動」を選ぶと、状態を捨ててよいか聞く。
- しくみ：QEMU のマイグレーション。`virarthctl start` がゲストを止め（`stop`）、QMP の `migrate` でローカルの TCP に流させて
  ファイルに書き、QEMU を終わらせる。再開は `-incoming tcp:127.0.0.1:<port>` で起動した QEMU にファイルを流し込み、読み終わったら
  `cont`。QEMU の `file:` マイグレーションは Windows では使えない（ファイルを non-blocking にできず `Failed to set FD nonblocking` で失敗する）。
  ディスクは QEMU の外のまま、コピーしない。VRD は保存のときにディスクを手放して「閉じた」印を付け、再開のときに読み直してから
  使い始める（`virarth-vrd.patch` の `bdrv_inactivate` と `bdrv_co_invalidate_cache`。前はマイグレーションを断っていた）。
  標準 VGA の 8 ビット DAC の印が QEMU の保存に入っておらず、vmdisp9x の 256 色の画面が再開すると色化けした（青緑と灰色が黒に）
  ので、`virarth-vga-dac8-migration.patch` で直した。
- 確かめたこと（2026-12-07、Win98 SE のコピー、TCG・std VGA + vmdisp9x・SB16・Tools 17・共有フォルダ）：共有フォルダを開いたまま
  スタンバイ → 6 分後に再開で、画面がそのまま戻り、時計が合い、エージェントがつながり直し（`options` が返る）、共有フォルダに
  スタンバイ中にホストで足したファイルが見える。音は、再開した直後に鳴らしたチャイムが 2 回目と同じ長さ・大きさで録れた。
  クリップボードは、ホストのクリップボードを書き換えないように実際のコピーは試していない（同じシリアルの通り道の `options` で確認）。
  ディスクを変えたとき・メモリを変えたときに状態が捨てられること、スタンバイ中にスナップショットを断ることも確かめた。
  GUI でも ⏸ → 「スタンバイ中」・🌙 の表示 → 「この仮想マシンを再開」で続きから動く → もう一度 ⏸ を確かめた（UI Automation）。
- 試していないもの：Windows 3.1（DOS の共有フォルダの `virarth-rpc` は状態を保存しないので、VIRSF がやり取りしている最中に
  保存すると、その 1 回は失敗するはず）、NT 4.0・2000・XP、AC97、USB タブレット、Cirrus。

#### ゲストの「スタンバイ」「サスペンド」から（Windows 95 / 98 / Me はエージェント 18、2000 / XP は 20 から）

Windows 98 / Me / 2000 の「Windows の終了」（「Windows のシャットダウン」）の **スタンバイ**、Windows 95 のスタート メニューの **サスペンド** を選ぶと、Virarth のスタンバイになる
（上と同じ：状態を保存して QEMU が終わり、次のパワーオンで続きから）。

- メニューに出るのは Virarth の BIOS のおかげ（`virarth-seabios-apm.patch`）。SeaBIOS の APM は「スタンバイもサスペンドもできない」と
  答えていたので、Windows は出さなかった。今は「できる」と答える。これは Tools がなくても出る（その場合、選んでも何も起きずに戻る）。
- 保存するのはエージェント（18 から）。Windows はスタンバイの前に全部のプログラムに知らせる（`WM_POWERBROADCAST`）。
  - `PBT_APMQUERYSUSPEND` で、エージェントはホストに「いいか」と聞く（`STANDBY?`）。ホストは 3D パススルー・
    画面ドライバの切り替え待ち・再開の途中なら断り（`STANDBY no <理由>`）、Windows はスタンバイをやめて、エージェントが理由を出す。
  - `PBT_APMSUSPEND` で、エージェントは `STANDBY go` を送って待つ。そのあいだにホストが保存して QEMU を終わらせる。
  - 再開すると、ホストが `STANDBY resumed` を送り、エージェントの待ちが終わる。Windows はそのままスタンバイを続けて BIOS を呼ぶ
    （BIOS は何もしない）。そのあとの「起きた」の知らせ（APM の Get PM Event の Resume）も BIOS が返すので、キーを押さなくても画面が戻る
    （返す前は、再開すると黒い画面のまま、マウスかキーを動かすまで止まっていた）。
- Windows 2000 / XP（エージェント 20 から）：メニューのスタンバイは ACPI（S3）なので BIOS の変更はいらない。ただ、そのまま進めると
  QEMU の画面（Cirrus など）のドライバが断り、「'Cirrus Logic 5446 互換グラフィック アダプタ' デバイスのドライバが原因で、
  コンピュータがスタンバイ状態に入れません」で終わる（Tools がないときはこれ）。そこでエージェントは、`PBT_APMQUERYSUSPEND`
  （問い合わせ）のうちに `STANDBY go` を送ってホストに保存させ、再開したら「だめ」と答える。Windows はスタンバイをやめて、
  何も出さずにそのまま動き続ける（S3 には入らない）。
- BIOS の変更は、VM を最初から起動したときに効く（スタンバイから再開した VM は、保存したときの BIOS のまま動く）。
- 確かめたこと（2026-12-07）：Win98 SE のコピー（std VGA + vmdisp9x、TCG）で、メモ帳を開いたまま「スタンバイ」→ 1 秒で保存して終わり
  → 起動すると何も押さずにメモ帳ごと戻る。Win95 のコピー（当時並の速さ）で、スタート メニューの「サスペンド」で同じ。
  Win95 で、画面ドライバの切り替え待ちのときにサスペンドを選ぶと、理由が出て Windows がそのまま動き続けること。
  ついでに、Win95 でもエージェント 17 の vmdisp9x の自動インストールが通った（Cirrus → 電源を切る → std VGA で起動 → 自動で入る）。
  Me のコピーでも「スタンバイ」が出て、保存 → 再開できた（エージェント 18 のまま、変更なし）。
  Win2000 のコピー（Cirrus、TCG、ACPI）にエージェント 20 を入れ、「Windows のシャットダウン」→「スタンバイ」→ 1 秒で保存して終わり
  → 起動するとデスクトップがそのまま戻り、ダイアログも出なかった。

## ビルド

```
dotnet publish src\Virarth.Cli\Virarth.Cli.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o <出力先>
dotnet publish src\Virarth.Gui\Virarth.Gui.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o <出力先>
```

- `src\Virarth.Core`: 共通部分（VM の設定、プリセット、QEMU の起動、Tools CD、エージェントとの通信）
- `src\Virarth.Cli`: `virarthctl.exe`
- `src\Virarth.Gui`: `Virarth.exe`（WPF）
- ゲストエージェントは先に `agent\build.ps1` でビルドしておく（下の「Virarth Tools」参照）
- QEMU は先に MSYS2 UCRT64 で `qemu-3dfx\build-qemu11.sh`、`build-openglide.sh`、`package.sh` の順にビルドしておく
  （下の「QEMU」参照）。`package.sh` の出力（`~/qemu3dfx-build/dist/qemu`）は、ビルドのときに出力先の `qemu\` にコピーされる
  （`Virarth.Core.csproj`。別の場所なら `-p:VirarthQemuDir=<フォルダ>`）。

### QEMU

**Virarth が使う QEMU は、Virarth に同梱したもの 1 つだけ**（UTM と同じ）。QEMU を別に入れたり、選んだりする必要はない。

- 場所は `Virarth.exe` の隣の `qemu\`。PATH や `Program Files\qemu` の QEMU は使わない（公式の QEMU には下の修正がなく、
  同じ VM が少し違って動いてしまうため）。別のビルドを試すときだけ、環境変数 `VIRARTH_QEMU` にそのフォルダを入れる。
- 調べもの用に、環境変数 `VIRARTH_QEMU_ARGS` に書いた引数を QEMU のコマンドラインの最後に足す（例：`-d guest_errors -D C:\tmp\q.log`）。
- 中身：QEMU 11.1.3 + [qemu-3dfx](https://github.com/kjliew/qemu-3dfx)（3D パススルー）+ `virarth-tcg-jmp16-wrap.patch`
  （日本語版 MS-DOS が EMS ありで止まる TCG のバグの修正）+ `virarth-utf8-manifest.patch`（下）+ `virarth-vrd.patch`
  （ディスクの形式 VRD の `block/vrd.c`。テストは `qemu-3dfx/vrd-tests`）+ `virarth-rpc.patch`（MS-DOS / Windows 3.1 の
  共有フォルダが使う装置 `hw/misc/virarth-rpc.c`）+ `virarth-vmmouse-still.patch`（下の「マウス統合」）+ `virarth-vga-dac8-migration.patch`
  （スタンバイから戻ったとき、VGA の 8 ビット DAC の設定を戻す）+ `virarth-hid-reset.patch`（上の win2000）+ `virarth-sdl-mousemode.patch`（マウスのモードの変化で固まらない）+ ほかの修正（一覧は `qemu-3dfx/build-qemu11.sh`）+ ホスト側の Glide（OpenGLide）。
- QEMU の exe は、manifest（`activeCodePage`）で UTF-8 のコードページで動く（`virarth-utf8-manifest.patch`）。
  SDL を使う QEMU は `main` が SDL の `SDL_main` になり、引数が UTF-8 で渡される。一方 QEMU はファイルを ANSI の API（`CreateFileA`）で
  開くので、日本語版 Windows（コードページ 932）ではパスの読み方が食い違い、`C:\Users\<日本語の名前>\Virarth` の VM のディスクが
  「見つからない」と言って起動しなかった。UTF-8 にそろえると、日本語の入ったパスでも開ける（Windows 10 1903 以降）。
  QEMU のメッセージも UTF-8 になるので、`Qemu.Capture` は UTF-8 で読む。
- 入れているのは Virarth が使うものだけ：`qemu-system-i386.exe`（TCG）、`qemu-system-x86_64.exe`（WHPX）、`qemu-img.exe`、
  それらが使う DLL、x86 の BIOS と VGA・NIC の ROM（`qemu-3dfx\share-files.txt`）。表示は SDL だけ（GTK・VNC などはビルドしない）。
- 3D パススルーは VM ごとの設定（`.vrx` の `passthrough3d`、GUI の「モニタ」、`virarthctl set --3d on|off`）。
  前の版の vm.json にある `"Qemu"`（VM ごとの QEMU のフォルダ）は、読み込んだときに消える。`qemu-3dfx` のフォルダだったら
  3D パススルーがオンになる。そのことは VM の `virarth.log` に 1 行残る。
- 前の版の `~/Virarth/qemu-3dfx`（qemu-3dfx 版の QEMU を置いていたフォルダ）は、もう使わないので消してよい。
- ライセンス：QEMU と qemu-3dfx は GPL-2.0、OpenGLide と多くの DLL は LGPL-2.1 など。`qemu\licenses\` と `qemu\VIRARTH-QEMU.txt` 参照。
  再ビルドに要るソース一式は `package.sh` が `virarth-qemu-src-11.1.3.tar.xz` に作る。配布するときは、これを同じ場所に置く。

## コマンドライン（スクリプト・自動化向け）

GUI と同じ設定を使うので、作成・設定・スナップショット・CD・共有フォルダ・シャットダウンなどはどちらからでもできる。

```
virarthctl presets
virarthctl create retro98 --preset win98
virarthctl snapshot retro98 save clean                          # 素の状態を保存
virarthctl snapshot retro98 load clean                          # 巻き戻し
virarthctl start retro98 --display none                         # 画面なしで起動（スクリプト向け）
virarthctl start retro98 --dry-run                              # QEMUコマンドを表示するだけ
virarthctl convert old2k                                        # 前からある qcow2 のディスクを VRD に
virarthctl create my98 --preset win98
virarthctl convert my98 --from D:\VMs\Win98\Win98.vmdk          # VMware などのディスクを持ってくる
virarthctl shutdown retro98
virarthctl standby retro98                                      # いまの状態を保存して止める（次の start で再開）
virarthctl standby retro98 --discard                            # 保存した状態を捨てる
virarthctl start retro98 --no-resume                            # スタンバイ中でも状態を捨てて普通に起動
```

`virarthctl start` は VM が終了するまでフォアグラウンドで動き続けて、Virarth Tools のエージェントとの橋渡しをする（GUI も裏でこれを使っている）。

- **手で `virarthctl start` を使うのは非推奨**。実行すると注意を出す。
- `--display` を付けなければ、VM の画面は GUI のタブに出る（GUI が開いていなければ開く。開いていれば新しいタブが増える）。
  QEMU の窓を GUI の外に出したままにすると固まることがあるため（「注意」参照）。
- `--display none` なら GUI は開かず、画面なしで動く。スクリプトから使うときはこれ。
- `--display sdl` を明示すると QEMU の窓のまま動く（固まることがあるという警告を出す）。

### Virarth Tools（ゲストエージェント）

VMware Tools の基礎部分にあたるもの。ゲストの COM1 を通して、ホストの `virarthctl start` とやりとりする。

- テキストのクリップボード共有（双方向。日本語版 Win9x の Shift_JIS ⇔ Unicode を自動変換、最大 64KB）
- 起動したときに、ゲストの時計をホストの時刻に合わせる
- `virarthctl shutdown <name>` で、ゲストを正常にシャットダウンして電源を切る
- ゲストが何もしていないときに CPU を HLT させて、ホストの CPU を休ませる（VIRHLT.VXD）
- マウス統合：マウスが VM の画面に閉じ込められず、ホストのカーソル位置がそのままゲストのカーソルになる（ホイール対応）
- 共有フォルダを、空いている最後のドライブ文字に自動でつなぐ（エージェント 9 から。後述）
- 画面ドライバ vmdisp9x（9x）：セットアップで選ぶと VM を標準 VGA に切り替えて入れる（エージェント 17 から、後述）
- 画面ドライバ Virarth VGA（NT 4.0 / 2000 / XP）：同じく標準 VGA に切り替えて入れる（エージェント 21 から、後述）
- Windows 95 / 98 / Me の「サスペンド」「スタンバイ」で、Virarth のスタンバイになる（エージェント 18 から。2000 / XP は 20 から。「スタンバイ」参照）
- Windows 98 / Me で PCI バスが見えていなければ入れる（エージェント 12 から。13 からは CD の要る部分、約 20MB だけをコピー。
  Windows の CD が要る。「注意」参照）

```
virarthctl tools retro98          # Virarth Tools のCDを入れる（VM が動いていればすぐ入る）
                             # ゲストで CD ドライブを開くと自動でインストールされる
virarthctl status retro98         # VM が動いているか、エージェントがつながっているか
virarthctl options retro98        # Tools の設定を見る（VM が動いていて、エージェント 11 以降のとき）
virarthctl options retro98 clip off   # クリップボード共有をやめる（mouse / clip / time / idle）
virarthctl shutdown retro98       # 正常にシャットダウン
virarthctl kill retro98           # すぐに電源を切る（電源コードを抜くのと同じ。Tools がなくても使える）
virarthctl set retro98 --cpu-speed period   # 次の起動から CPU を当時並の速さに（normal で元に戻る）
```

#### ホストとの通信（COM1 の行プロトコル）

1 行に 1 つのコマンド（`\n` で終わる）。Windows 3.1 のエージェント（`VIRAGT16.EXE`）も同じ。

| 向き | 行 | 意味 |
|---|---|---|
| ゲスト→ホスト | `HELLO virarth-agent <版> <OS の版> <ANSI コードページ> res [hlt] [mouse] [fastcpu]` | つながった。`res`：RES が使える、`hlt`：VIRHLT.VXD がある、`mouse`：vmmouse の絶対座標、`fastcpu`：Win95 の速い CPU の修正がディスクに入った |
| | `CLIP <base64>` | ゲストのクリップボードが変わった（CF_TEXT のバイト列） |
| | `PONG` / `OK <コマンド>` / `ERR <コマンド>` | 返事（RES は `OK RES <w>x<h>`） |
| | `PTR <0\|1>` | NT：今 MOUSE を送ってよいか（HELLO のたびと、入力デスクトップが変わったとき） |
| | `OPTS mouse=.. clip=.. time=.. idle=.. d3d=..` | 設定（OPTS への返事。d3d はセットアップでだけ選ぶ） |
| ホスト→ゲスト | `HELLO?` / `PING` | HELLO を送り直させる／生きているか |
| | `TIME <yyyy> <mm> <dd> <hh> <mi> <ss>` | 時計をホストの時刻にする |
| | `CLIP <base64>` | ゲストのクリップボードを書き換える |
| | `RES FIT <w> <h>` / `RES LOCK <w> <h>` / `RES FREE` | 入るいちばん大きい解像度にする／その解像度に固定する／固定をやめる。全画面のプログラムが前にいる間は `ERR RES BUSY` |
| | `SHUTDOWN` | シャットダウンして電源を切る |
| | `MOUSE <x> <y> <ボタン> [<ホイール>]` | NT：ポインタをそこへ（0〜65535、ボタンは 1・2・4） |
| | `SHARE <\\server\share> [<アドレス>]` | 共有フォルダを空いているドライブ文字につなぐ（アドレスがあれば先に LMHOSTS に書く。返事は `OK SHARE <文字>:`） |
| | `OPTS` / `SET <mouse\|clip\|time\|idle> <0\|1>` | 設定を聞く／変えて残す（返事 `OK SET <名前> <0\|1> [restart]` のあと HELLO） |

エージェントは C ランタイムなしでビルドし、Windows 95 にある API だけを使う。

Windows 3.1 のエージェントの違い：HELLO の最後が `win16`、設定は clip と time だけ（WIN.INI の `[Virarth Tools]`）。
Windows が終わるときに `BYE` を送る（ホストは BYE のあと VM を止める）。COMM.DRV の受信バッファが小さいので、長い CLIP の行は
2048 文字受け取るごとに `RX` を返し、ホストはそれを待ってから続きを送る。スレッドがないので、100 ms のタイマーで COM1 を読み書きする。

#### セットアップと設定（エージェント 11 から）

CD を開くと、セットアップの画面が出る。マウス統合・クリップボード共有・時計合わせ・CPU を休ませる（HLT）を、使うかどうか選べる
（最初はすべてオン。入れ直すときは、今の設定から始まる）。3D パススルーの VM では、DirectX と OpenGL をシステム全体で使うかどうかも選べる（後述）。
シャットダウン・共有フォルダ・画面の大きさ合わせは、いつも有効。

設定はゲストのレジストリ（`HKLM\Software\Virarth\Tools`）に残る。あとからは、ホストの GUI の「仮想マシン設定」→「Virarth Tools」タブか、
`virarthctl options` で変えられる（VM が動いていて、エージェントがつながっているとき）。すぐに切り替わる。

- マウス統合を切るのだけは、ゲストの Windows を再起動してから。動いている最中に絶対座標モードから戻すと、QEMU が固まるため（「注意」参照）。
  入れるほうは、すぐに入る。
- NT 4.0 / 2000 では HLT はもともと使わないので、選べない。マウス統合は NT 4.0 では選べる（エージェント 16 から、下の
  「NT 4.0 のマウス統合」）。Windows 2000 は USB タブレットなので、選べない。
- エージェント 10 以前は設定を持たない（GUI のタブは「古い」と出る）。CD を入れ直すと、11 になる。

ゲスト側の `VIRAGT.EXE` は C ランタイムを使わない C プログラムで、Windows 95 にある API だけを使っている。
NT 4.0 / 2000 でも動く（エージェント 6 から）。NT ではクリップボード共有・時計合わせ・シャットダウンが使える。
HLT 用の VxD、vmmouse のマウス統合、3dfx のドライバは Windows 9x 専用なので、NT では使わない（NT はアイドル時に自分で HLT する。
Windows 2000 のマウスは USB タブレットで足りる。NT 4.0 のマウス統合はエージェント 16 から、ホストから位置を送る別の方法）。
インストールすると Windows のフォルダの `VIRARTH\`（`C:\WINDOWS\VIRARTH\`、NT なら `C:\WINNT\VIRARTH\`）にコピーされて、スタートアップに登録される。外すときは `VIRAGT.EXE /uninstall`（次の再起動から動かなくなる）。
新しい版のCDを開くと、動いているエージェントを止めてから上書きする。

エージェント 2 以前（`C:\WINDOWS\VIRAGT.EXE`）は、終了するときに VxD をメモリから外していた。
VxD の中で HLT しているスレッドがいるときに外れると、ゲストが固まることがあった。
3 からは VxD を再起動まで外さない。2 以前が動いているときはインストーラーはそれを止めず、「再起動すると切り替わります」と表示する。
新しい VxD も、再起動してから有効になる。

HLT は Ring 0 の命令なので、エージェントは小さな動的 VxD（`VIRHLT.VXD`）を読み込んで、優先度が最低のスレッドからそれを呼ぶ。
SYSTEM.INI は書き換えない。`virarthctl status` でエージェントの後ろに `hlt` と出ていれば有効。

Win98 SE で測った結果（ACPI あり、アイドル時のホストCPU使用率）:

| | ゲストCPUが HLT している割合 | ホストCPU（1コアあたり） |
|---|---|---|
| VxD なし | 約70%（Win98 自身もアイドル時に HLT する） | 約20% |
| VxD あり | 約80% | 約16% |

Win98 はもともと HLT するので、効果は小さめ。Win95（ACPI なし）では、もっと効くはず（未検証）。

マウス統合は、QEMU が最初から持っている VMware 互換のマウス（vmmouse）を使う。外部のマウスドライバは使わない。
エージェントが VxD 経由で VMware のバックドアポート（0x5658）を読み、絶対座標モードに切り替える。
そのあとは、QEMU が教えてくれるカーソル位置へ `mouse_event` で Windows のカーソルを動かす。
エージェントが動くまで（ログオン前など）は、今までどおり PS/2 マウスで操作する（GUI なら Ctrl+Alt、QEMU の窓を直接使っているなら Ctrl+Alt+G で解放）。
`virarthctl status` で `mouse` と出ていれば有効。

マウス統合中にポインタがぶれることがあった（2026-12-02 に直した）。QEMU の vmmouse は、新しい位置が来るたびに PS/2 マウスの割り込みを
起こして（ゲストに vmmouse を読みに来させるため）、そのパケットに「右へ 1」の動きを入れていた。Windows 9x の PS/2 ドライバがそれを
エージェントの絶対座標の合間に反映していた。Virarth の QEMU（`virarth-vmmouse-still.patch`）では、このパケットに動きを入れない。
割り込みはそのまま起きるので、Windows 3.1 の VBMOUSE など、割り込みで vmmouse を読むドライバはこれまでどおり動く。
（原因はソースで確かめ、直した QEMU で Win98 が動くことは確かめた。ぶれが消えたことは、まだ実際のマウスで見ていない。）

### NT 4.0 のマウス統合（エージェント 16 から、GUI だけ）

NT 4.0 には vmmouse のドライバがなく、USB もない。ユーザーモードからはバックドアポートも読めない。そこで、ホストの GUI が
ポインタの位置とボタンをエージェントに送り、エージェントが `mouse_event` で動かす（VMware の画面と同じ使い心地）。

- 通り道：GUI → 名前付きパイプ `virarth-<vm>-ptr`（`virarthctl start` が用意する）→ COM1 → エージェント。
  1 行 `MOUSE <x> <y> <ボタン> [<ホイール>]`（x・y は画面全体で 0〜65535）。速いマウスの動きはまとめて、1 秒に 100 回まで。
  クリックとホイールはまとめない。
- QEMU の絶対座標（vmmouse・USB タブレット）が使えるときは、そちらを使う。
- ログオン画面・Ctrl+Alt+Del の画面・ロック中・パスワード付きスクリーンセーバーは Winlogon のデスクトップで、`mouse_event` が
  届かない。エージェントは 1 秒ごとに入力デスクトップを見て、その間は `PTR 0` を送る。GUI はその間、今まで通り
  クリックで取り込み、Ctrl+Alt で離す。デスクトップに戻ると `PTR 1` で、またマウス統合になる。
- QEMU の窓を直接使っているとき（`virarthctl start` の SDL の窓）は、マウス統合にならない（パイプにつなぐのは GUI だけ）。

クリップボード共有で、ときどき何もコピーされない（空になる）ことがあった（2026-12-02 に直した）。
- ゲスト：コピーを知らせるメッセージ（WM_DRAWCLIPBOARD）の中ですぐ読んでいたので、文字を何回かに分けて置くプログラムや、
  あとから作るプログラムでは、読めなかったり空だったりした。今は 0.15 秒後に読み、読めなければ 1.5 秒まで読み直す。空の文字は送らない。
  ホストからの文字は、ほかのプログラムがクリップボードを開いていたら 1 秒まで待つ。
- ホスト：ほかのプログラムがクリップボードを開いていて書けなかったとき、ゲストの文字を捨てていた。今は次の回（0.3 秒後）に書き直す。
  空の文字が来たときにホストのクリップボードを空白 1 文字で上書きしていたのもやめた。
- 実機での確認はまだ（試すとホストのクリップボードを上書きするため）。

#### 画面ドライバ（試験的）

[vmdisp9x](https://github.com/JHRobotics/vmdisp9x)（MIT ライセンス、JHRobotics 作）の 2D 版を、CD の `DISPLAY` フォルダに入れている。
QEMU の `-vga std` 用（Cirrus には効かない）。

**エージェント 17 から（2026-12-06）：** Tools のセットアップ画面の「Faster display driver ...」（最初は選ばれている）で、自動で入る。
9x は Cirrus のままセットアップし、Tools を入れるときに切り替えるのが標準の流れ。Cirrus より動画の音と映像が合う。

1. セットアップがドライバを `C:\WINDOWS\VIRARTH\DISPLAY` にコピーし、そのフォルダを `DevicePath`（新しい機器のドライバを探す場所）と、
   入るまでの間だけ `SourcePath`（ないとドライバのディスクを聞かれる）に入れる。別のドライバ（16 色の VGA）で入っている std VGA は
   忘れさせる（デバイス マネージャの削除と同じ）。
2. VM が Cirrus なら、エージェントの HELLO の `stdvga` でホストが設定の VGA を `std` にし、ゲストに電源を切るか聞く。
   電源が切れると `virarthctl start` が std VGA で QEMU を起動し直す（GUI からでも同じ）。もう std なら Windows を再起動するだけ。
3. Windows が std VGA を新しい機器として見つけ、vmdisp9x を聞かずに入れる（再起動を聞かれる）。次の起動でエージェントが
   `DevicePath` と `SourcePath` を元に戻す。
4. PCI バスがない Win98 では、PCI バスの機器が入り終わってから同じことをする。

Win98 SE（ユーザーの win98 のコピー）で、std・16 色からと、Cirrus から の両方を試した。GUI の中での起動し直しはまだ見ていない。
2026-12-02 に Win98 SE（試験用のコピー、VGA std、PCI バスを入れたあと）で、「QEMU STD VGA PCI Adapter」として入り、再起動後に
Windows が起動して終了できることを確かめた。高い解像度や色数に切り替えられるかは、まだ見ていない。

- PCI バスがない Win98（下の「注意」）では、VGA std が見えないので入れられない。先に Tools で PCI バスを入れる。
- `virarthctl set <name> --vga std` で VGA を切り替えると、Win98 からは別のグラフィックカードに見える。
  デバイス マネージャ →「ディスプレイ アダプタ」→「標準 PCI グラフィック アダプタ (VGA)」→ ドライバの更新 →
  「特定の場所にあるすべてのドライバの一覧を作成し…」→「ディスク使用」で、Tools CD の `D:\DISPLAY` を指定する。
  ファイルのコピーに 1〜2 分かかる（止まって見えても待つ）。
- VGA std と速度固定（shift=3）の組み合わせでは、起動途中（DOS の段階）で止まることがあった。std にするなら `--speed auto` も一緒に。
- 試すなら、先に `virarthctl snapshot <name> save` しておくこと。
- **画面は速くならない**（2026-12-03、試験用コピー、DOS 窓で `MIPSR.EXE` を動かしながら窓を 30 往復ドラッグ。実際の MIPS）。
  窓の移動は画面の中のコピーで、Cirrus はそれを装置の BitBLT（QEMU が C でまとめて処理）でするが、vmdisp9x は 1 ピクセルずつ
  ゲストの CPU で描く。ホストのほかの VM も動いていたので、値のばらつきは大きい。

  | VGA | 当時並（250 MIPS）ふだん／ドラッグ中 | 速度 off ふだん／ドラッグ中 |
  |------|------|------|
  | Cirrus | 248〜252 ／ 53〜88 | 221〜416 ／ 119〜231 |
  | std ＋ vmdisp9x | 242〜252 ／ 56〜116 | 631〜810 ／ **7〜77** |

  当時並で、ふだん仮想 CPU のスレッドが使うのは Cirrus で 1 コアの約 24%、std で約 57%。

#### 画面ドライバ Virarth VGA（NT 4.0 / 2000 / XP、エージェント 21 から）

自作の std VGA 用ドライバ（`agent\virvga`：ミニポート `VIRVGA.SYS` と表示 DLL `VIRVGAD.DLL`）。CD の `VIRVGA` フォルダにある。
8・16・32 ビット色、640×480〜1920×1200。NT 4.0 / 2000 は Cirrus のドライバで 1024×768 まで、2000 の Cirrus はスタンバイも断る。

セットアップ画面の「Better display driver (Virarth VGA ...)」（最初は選ばれている）で、9x の vmdisp9x と同じ流れで入る：
VM が Cirrus なら、HELLO の `stdvga` でホストが VGA を `std` にし、ゲストが電源を切ると std VGA で起動し直す。

- **NT 4.0**（プラグ アンド プレイがない）：セットアップがその場で入れる（`system32\drivers\VIRVGA.SYS`、サービス `virvga`、
  その `Device0` に 1024×768・32 ビット色）。表示 DLL は NT 4.0 に最初からある `framebuf.dll` を使う（`VIRVGAD.DLL` も NT 4.0 で
  動くが、`framebuf.dll` がないときの予備）。std VGA で起動すると Cirrus のドライバが失敗するが、
  そのエラー表示は出さないようにする（`cirrus` サービスの ErrorControl を 0 に）。std VGA で起動すると、そのまま 1024×768 になる。
- **Windows 2000 / XP**：セットアップがドライバを `WINNT\VIRARTH\VIRVGA` に置き、そのフォルダを Windows がドライバを探す場所
  （`DevicePath`）に足す。std VGA で起動すると「新しいハードウェアの検出ウィザード」がそこから Virarth VGA を見つける。「次へ」と、
  署名なしの確認に「はい」。2000 のウィザードは再起動を言わないので、エージェントがドライバが入ったのを見て再起動を勧める
  （エージェント 23、2026-12-12。前は INF を入れる時点でも署名なしの確認が出て、2 回だった）。切り替えが済むと `DevicePath` から外す。
  std VGA がもうある（XP）ときは、その場で入れる。手で入れるなら `VIRVGA\VVINST.EXE`。
- 確かめたこと（2026-12-07、コピーで）：NT 4.0（Tools 21、Cirrus → std → 1024×768、ログオン・ホストからのシャットダウン）、
  2000（同じく 1024×768）。XP はまだ。

NT 4.0 の起動後にエージェントの HELLO が届かず、ホストからのシャットダウンが「エージェントがいない」で失敗していた（2026-12-07 に直した）。
NT 4.0 は起動中にシリアル マウスを探して COM1 に何か書くので、それがエージェントの最初の行の前にくっついていた。ホストは行の途中の
`HELLO virarth-agent` も拾う。

#### 3D パススルー（qemu-3dfx、試験的）

Virarth の QEMU には [qemu-3dfx](https://github.com/kjliew/qemu-3dfx)（GPL-2.0）を QEMU 11.1.3 に移植して組み込んである。VM の 3D パススルーをオンにすると、
ゲストの Glide（3dfx Voodoo 向け）と OpenGL の描画をホストの GPU で行える。DirectX も、wine9x を通せば同じように動く。

```
virarthctl set retro98 --3d on        # この VM の 3D パススルーをオン（GUI なら「仮想マシン設定」→「モニタ」）
virarthctl tools retro98              # 3DFX 入りの Tools CD（virarth-tools-3dfx.iso）が入る
```

- ゲストで CD を開いてインストールすると、Glide のファイルが `C:\WINDOWS\SYSTEM` に入る。Glide のゲームはそのまま動く。
- DirectX は [wine9x](https://github.com/JHRobotics/wine9x)（Wine の WineD3D を 9x に移植したもの、LGPL-2.1）が
  Direct3D を OpenGL に変え、それを qemu-3dfx がホストの GPU に渡す。
- **システム全体で使う**（セットアップの画面の DirectX のチェック。最初はオン）：DirectX 8・9 と OpenGL のゲームは、ファイルをコピーしなくても動く。
  - wine9x の D3D8.DLL・D3D9.DLL・WINED3D.DLL と、qemu-3dfx の OPENGL32.DLL を `C:\WINDOWS\SYSTEM` に入れる。
    もとからあったファイルは `C:\WINDOWS\VIRARTH\D3DBAK\` に取っておき、チェックを外して入れ直すか、`VIRAGT.EXE /uninstall` で元に戻す。
  - OPENGL32.DLL も置き換えるのは、SYSTEM の WINED3D.DLL が SYSTEM の OPENGL32.DLL（Windows のものはソフトウェア描画だけ）を読むため。
    qemu-3dfx の OPENGL32.DLL を別の名前で置いて、WINED3D.DLL の読む名前を書き換える方法も試したが、それでは wined3d が起動しなかった。
  - DDRAW.DLL（DirectX 7 以前と DirectDraw）は Windows のものを置き換えない。2D のゲームが動かなくなることがあり、wine9x の説明書も勧めていないため。
    DirectX 7 以前のゲームは、下と同じくファイルをゲームのフォルダにコピーする。
  - Windows の DirectX を後から入れ直すと、D3D8・D3D9 が上書きされることがある。そのときは Tools の CD を開いて入れ直す。
  - 確かめたこと：Direct3D 9 のテスト（DLL を横に置かない exe）が SYSTEM の wine9x で全画面で動き、ホストで 137.9 FPS。
    チェックを外すと元に戻る（Win98 SE にはもとの D3D9.DLL がないので、なくなる）こと。OpenGL と Direct3D 8 のゲームでは、まだ試していない。
- **ゲームのフォルダにコピーする**（チェックを外したとき、または DirectX 7 以前のゲーム）：
  - OpenGL のゲームは、`C:\WINDOWS\VIRARTH\OPENGL\OPENGL32.DLL` をゲームのフォルダにコピーする。
  - DirectX のゲームは、`C:\WINDOWS\VIRARTH\D3D\` の中のファイルを全部ゲームのフォルダにコピーする。
    うまく動かないゲームは、コピーした DLL を消せば元に戻る。
- どちらでも：
  - Windows に DirectX が入っていなくても動く。
  - 256 色のデスクトップでは、窓の中に描くゲームが動かない（全画面なら動く）。窓で遊ぶなら画面の色を High Color（16 ビット）以上にする。
  - 全画面のゲームを終えたあと、デスクトップの解像度が元に戻らないことがある。
  - 確かめたのは Direct3D 9 の簡単なテストだけ（全画面と 16 ビット色のデスクトップの窓の中。ホストの Intel UHD で）。
    DDRAW.DLL と D3D8.DLL もゲームのフォルダのものが読み込まれることは確かめたが、描画はまだ。実際のゲームもまだ。
- 3D パススルーの VM は、`--display` を付けなくても SDL 表示になる（qemu-3dfx は SDL のウィンドウに描くため）。オフでも、ホスト側の装置はどの VM にもある（ゲストに 3D のドライバを入れないだけ）。
- ホスト側の Glide は OpenGLide（kjliew/qemu-xtra、LGPL-2.1）の 64bit ビルド。
- QEMU 側のビルド手順とパッチは `qemu-3dfx\` フォルダ。ゲスト側のドライバは SSE を使わないようにビルドしている（Pentium II で動かすため）。

エージェントのビルド:

```
agent\build.ps1      # agent\out\ に VIRAGT.EXE と VIRHLT.VXD を作る。virarthctl のビルドで tools\ にコピーされる
```

- VIRAGT.EXE は Zig で作る（`winget install zig.zig`）
- VIRHLT.VXD は Open Watcom v2 で作る。VxD の形式（LE）を出力できるリンカが、今はこれしかないため。
  `WATCOM` 環境変数か `~\watcom` に置く。DDK は不要。見つからなければ VxD だけ飛ばす

### Virarth Tools for MS-DOS / Windows 3.1

DOS は、CD ドライバを入れるまで CD を読めないので、win31 の VM の「Virarth Tools をインストール」（`virarthctl tools`）は
CD ではなくフロッピー（`~/Virarth/tools/virarth-tools-dos.img`）をドライブ A: に入れる。DOS のプロンプトで（Windows を終えてから）
`A:\INSTALL` を実行して、再起動する。`C:\VIRARTH\INSTALL /U` で元に戻る。

- **マウス統合**：VBADOS（Javier S. Pedro、GPL-2.0）の `VBMOUSE.EXE` を AUTOEXEC.BAT で読み込む。QEMU の vmmouse（VMware 方式）
  と話して、ポインタがホストのマウスの位置に付いてくる（クリックで閉じ込めたり、Ctrl+Alt で放したりしなくてよい）。
  Windows 3.1 があれば、SYSTEM.INI の `mouse.drv` を `VBMOUSE.DRV` にする（元のドライバは `C:\VIRARTH\MOUSE.INI` に覚えておく）。
  絶対座標になるのは、プログラムがマウスを初期化（INT 33h の 0）してから。自分でマウスを読むゲームと合わないときは `VBMOUSE INTEG OFF`。
  Windows 3.1 のセットアップもその一つ：VBMOUSE がいると、vmmouse の座標は VBMOUSE しか読まず、Windows 標準の mouse.drv には
  QEMU のダミーの PS/2 パケット（いつも右に 1）だけが届く。マウスは横にしか動かず、vmmouse のキューがいっぱいになると止まる。
  だから Tools は Windows のあとに入れる。先に入れていたら、SETUP の前に `C:\VIRARTH\VBMOUSE INTEG OFF`、終わったら INSTALL をもう一度
  （Windows がないとき、INSTALL もそう表示する）。
  ほかのマウスドライバ（MOUSE.COM など）の行は `REM VIRARTH: ` を付けて止める。
- **CD ドライブ**：XCDROM 2.2（Jack R. Ellis、GPL-2.0-or-later）を CONFIG.SYS に、DOS 付属の MSCDEX（MS-DOS 6.x の `C:\DOS\MSCDEX.EXE`、
  FreeDOS なら SHSUCDX）を AUTOEXEC.BAT に入れる。ドライブ名は `VIRCD001`。AUTOEXEC.BAT に別の CD ドライバがあれば触らない。
  MSCDEX のない DOS（MS-DOS 5 以前など）では、フロッピーの SHSUCDX 3.09（Jason Hood、FreeDOS の MSCDEX の代わり、zlib 形式の
  ライセンス）を `C:\VIRARTH\SHSUCDX.COM /D:VIRCD001 /Q` として使う（確かめたこと：MSCDEX.EXE をなくした MS-DOS 6.2V で、
  再起動後に CD の中身が読めた）。
  XCDROM は 1 か所だけ直してある：ディスク交換のあとの「Unit Attention」で、ドライブをリセットしてから再試行する
  （QEMU の CD ドライブは REQUEST SENSE かリセットが来るまで Unit Attention を返し続けるので、元のままだと入れ替えたあと
  ずっと「Not ready」になる）。ソースの `XCDROM.ASM` も同じに直して、フロッピーに入れてある。
  - FreeDOS の ATAPICDD はデバッグ出力が多いうえに QEMU の CD を読めず、GCDROM は SATA のネイティブモード専用で QEMU の IDE を
    見つけられなかった。UDVD2 は再配布の許可が書かれていないので使っていない。
- **Windows 3.1 の画面**：VM の VGA が `std` のとき（INSTALL が Bochs VBE のポート 1CEh で確かめる）、
  [WINVBE](https://github.com/ages2001/WINVBE) 1.2（ages2001、GPL-3.0）の `WINVBE.DRV` と `WINVBE.386` を WINDOWS\SYSTEM に入れ、
  SYSTEM.INI を `display.drv=winvbe.drv`、`[386Enh] device=winvbe.386`、`[WINVBE]` Width=1024・Height=768・Depth=8 にする
  （`[WINVBE]` がもうあれば触らない。元の display.drv は `C:\VIRARTH\DISPLAY.INI`）。フォントの設定は変えない（日本語版の j18*.fon のまま）。
  - WINVBE は Cirrus では画面がずれるので、win31 の VM に Tools を入れるとき（GUI・`virarthctl tools`）、Virarth が VM の VGA を
    `std` にする。QEMU は起動するときにしか VGA を変えないので、動いている VM なら一度電源を切って起動し直してから INSTALL する。
    VGA が std でないまま INSTALL すると、前に入れた WINVBE を元のドライバに戻す（Cirrus で Windows が見えなくならないように）。
  - リリースの WINVBE.DRV には Microsoft の VGA ドライバのビットマップなどが入っているので使わず、`agent/vendor/winvbe/src`
    （リリースの SRC の一部）から `agent/vendor/winvbe/build.sh` でビルドする（Open Watcom 2、MSYS2 の NASM と Python）。
    絵は WINVBE 自身のもの。フロッピーにはそのソース（`WVBSRC.ZIP`）も入れる。
  - 1 か所直した：WINVBE 自身のビットマップを、Microsoft のドライバと同じ BITMAPCOREHEADER で書く（`tools/stockres.py`）。
    日本語版 Windows 3.1 の USER はシステムのビットマップをこの形式でしか読めず、BITMAPINFOHEADER のままだと起動の途中で
    「ロード エラー: PROGMAN.EXE」で終わった。
  - もう 1 か所：コードのセグメントを MOVEABLE にした（元は FIXED。データは FIXED のまま。`drv/display.lnk`）。
    Windows 3.x は DLL の FIXED セグメントを 1MB より下に置くので、WINVBE のコード 83KB が、日本語版 Windows 3.1 で
    残っていた 1MB 未満のメモリを使い切っていた。そのせいで 16 ビットカラーでは「ロード エラー: PROGMAN.EXE」になり
    （タスクを作るのに 1MB 未満のメモリが要る）、Sound Blaster のドライバも DMA バッファを取れなかった。
    MOVEABLE なら 1MB より上に置かれる。動かされても中身がコピーされるだけ（セレクタは同じ）なので、割り込みの中から
    呼ばれるカーソルの処理もそのまま動く。GlobalFix・GlobalPageLock で固定すると、また 1MB より下へ移されてしまう。
    （この wlink は `segment type CODE`/`DATA` を逆に扱うので、`segment class` で指定している。）
  - 既定は 256 色（パレットを使うゲームのため）。16 ビットカラーも動く（`[WINVBE] Depth=16`）。
  - WINVBE の設定ツール WINVBECF はフォントを英語版の vgasys.fon などに書き換えるので、日本語版では使わない。
- **Windows 3.1 のサウンド**：Sound Blaster（220h の DSP）が見つかれば、Windows 3.1 付属の Sound Blaster 1.5（`SNDBLST2.DRV`・`VSBD.386`）と
  Ad Lib（`MSADLIB.DRV`・`VADLIBD.386`）のドライバを組み込む（`[drivers] wave=`・`midi=`、`[sndblst.drv] port=220 int=5`）。
  ドライバは Microsoft のものなので同梱せず、WINDOWS\SYSTEM、Windows の CD やディスク（C:〜Z: の `\WINDOWS`、`\`、`\DISK1`〜…、
  圧縮された `*.DR_` は DOS の EXPAND で展開）から取る。元の wave・midi は `C:\VIRARTH\SOUND.INI`。
  - フロッピーから入れた Windows では、どれも見つからない。そのときは Windows のセットアップと同じように、ディスクを聞く：
    Windows が SYSTEM に残す SETUP.INF から、どのファイルが何枚目にあるか（`4:sndblst2.drv`、`5:vsbd.386`）と
    ディスクの名前（`[disks]`）を読み、「Windows 3.1 disk 4 を A: に入れて Enter（Esc で音はあとで）」と出す。
    ユーザーは Virarth の「フロッピーにイメージを入れる」で入れ替える。Virarth（ホスト）はディスクイメージを読まない。
    （確かめたこと：ディスク 4 に圧縮した `SNDBLST2.DR_`・`MSADLIB.DR_`、ディスク 5 に `VSBD.386`・`VADLIBD.386` を入れた
    テスト用のイメージで、2 回聞かれて 4 つとも元と同じ中身で入った。）
  - 386 エンハンスドモードでは、このドライバは DMA バッファを固定メモリ（GlobalAlloc）で取り、その線形アドレスが 16MB 未満で
    ないと諦める。固定メモリは 1MB 未満から割り当てられるので、そこが空いていれば通る。WINVBE が 1MB 未満を使い切っていた間は、
    バッファが 0x80000000 台に置かれ、wave の出力デバイスが 0 個になっていた（上の WINVBE の変更で直った）。
    調べ方：QEMU の `memory_region_ops_*` トレースで SB のポートを、ゲストのメモリダンプからドライバの変数を、
    ドライバに一時的に入れた `out 0E9h`（debugcon）で通り道を見た。
  - 確かめたこと（日本語版、TCG）：INSTALL のあと、エンハンスドモードでコントロールパネルの「サウンド」のテストが鳴る
    （QEMU の `-audiodev wav` で録音して確認）。256 色と 16 ビットカラーの両方で。MS-DOS プロンプトの行き来も。
- **EMM386**：EMS はそのまま使う（Virarth の QEMU で直した。上の win31 の注意）。前の Tools が `REM VIRARTH: ` で止めて
  `NOEMS` の行を足していたら、INSTALL がそれを元に戻す。
- **共有フォルダ**（`VIRSF.EXE`）：VM の共有フォルダ（`virarthctl share`、GUI の設定）を、DOS のネットワーク ドライブとして
  最後のドライブ文字（Tools の `LASTDRIVE=Z` で Z:）に出す。DOS からも Windows 3.1（ファイル マネージャー、DOS 窓）からも読み書きできる。
  AUTOEXEC.BAT で `C:\VIRARTH\VIRSF.EXE /Q` として読み込む（共有していない VM でも、時計とシャットダウンのために常駐する。下）。`VIRSF /U` で外す。
  - [EtherDFS](http://etherdfs.sourceforge.net)（Mateusz Viste、MIT）を下敷きにした DOS のリダイレクタ（INT 2Fh の 11xxh）。
    イーサネットの代わりに、Virarth の QEMU の装置 `virarth-rpc`（I/O ポート 5F0h〜5F3h、`virarth-rpc.patch`）でホストと話し、
    `virarthctl start` の中の `DosShareServer` が答える（EtherDFS の EDF5 の要求をそのまま）。割り込みも DMA も使わないので、
    Windows 3.1 の 386 エンハンスドモードの DOS 窓からでも同じに動く。常駐は約 10KB。
  - DOS は 8.3 の名前しか扱えないので、ホストの長い名前や DOS で使えない名前は `LONGFI~1.TXT` の形の短い名前にする
    （もともと 8.3 の名前はそのまま、大文字）。日本語の名前は Shift_JIS で、8.3 に収まれば（`フォルダ`）そのまま。
    DOS が短い名前で上書きしたファイルは、ホストでは元の長い名前のファイル。
  - 読み込んだとき、ゲストのコードページをホストに伝え、ホストの今の時刻で DOS の時計を合わせる（Windows を起動しなくても合う）。
  - **共有フォルダがなくても常駐する**（2026-12-02 から）。`virarth-rpc` の装置は win31 の VM にいつも付けるので、ドライブは作らずに
    時計合わせとシャットダウンだけをする。ホストは HELLO の答えに「共有しているか」を足す（新しい VIRSF は HELLO に `V2` を付けて
    それを知らせる。古い VIRSF には今までどおりの 7 バイトで答え、共有がなければ Z: は「パスが見つかりません」になる）。
  - **ホストからのシャットダウン（MS-DOS だけのとき）**：VIRSF は DOS の待ち時間の割り込み（INT 28h。プロンプトでキーを待っている間
    など）で、1 秒に 1 回ホストに「終了の要求はあるか」を聞く（POLL）。要求があれば DOS のバッファ（INT 21h AH=0Dh）と SMARTDRV の
    キャッシュ（INT 2Fh AX=4A10h）を書き出してから BYE を送り、ホストが QEMU を止める。`virarthctl status` は、その間
    `agent virsf-dos` と答える（GUI は「接続中」）。
    - Windows 3.1 が動いている間（INT 2Fh 1605h〜1606h）は聞かない。Windows のエージェント（VIRAGT16）がシャットダウンする。
    - ゲームなど、キーを DOS を通さずに読むソフトを動かしている間は INT 28h が来ないので、ホストからは終われない
      （GUI は「応答しませんでした」と出す）。ソフトを終えてプロンプトに戻れば終われる。
    - Tools を入れ直すと（`A:\INSTALL`）新しい VIRSF.EXE になる。
  - 確かめたこと（日本語版 MS-DOS 6.2V、TCG、2026-12-02、試験用コピー）：共有なしで時計がホストと同じになり、`virarthctl shutdown` で
    1.3 秒で電源が切れた。共有ありでも `DIR Z:` と同じシャットダウン。Windows 3.1 を起動中は VIRAGT16 経由で終わった（3.7 秒）。
    古い VIRSF と新しいホストの組み合わせも固まらない。ユーザーの win31 でも、Tools を入れ直したあと GUI からシャットダウンできた。
  - 確かめたこと（日本語版 MS-DOS 6.2V + Windows 3.1、TCG）：`DIR`、`TYPE`、5MB のファイルの読み（5.9 秒）と書き（3.8 秒、
    ホストで SHA-256 が元と同じ）、`FC /B`、`MD`・`COPY`・`REN`・`DEL`・`RD`、共有フォルダの中のバッチファイルの実行、
    日本語の名前のファイルとフォルダ、Windows 3.1 のファイル マネージャーでの表示（日本語のフォルダの中も）。
- **Windows 3.1 のエージェント**（`VIRAGT16.EXE`）：Windows 9x のエージェントと同じ行のプロトコルで COM1 から話す 16 ビットの
  Windows プログラム（`agent\viragt16.c`）。WIN.INI の `[windows] load=` で起動する（INSTALL が足す。元の load= の中身は残す）。
  - クリップボードの共有（日本語も。64KB まで）、ホストの時刻合わせ、`virarthctl shutdown`（GUI で閉じるとき）。
  - Windows 3.1 には電源を切る仕組みがないので、シャットダウンは Windows を終えて DOS に戻ったところで、Virarth が QEMU を止める。
    `ExitWindows` を呼んだプログラム自身には終わりの知らせ（`WM_ENDSESSION`）が来ないので、エージェントはもう 1 つの自分
    （`VIRAGT16 /EXIT`）に `ExitWindows` を呼ばせ、Windows が本当に終わる（どのプログラムも「いいえ」と言わなかった）ときに
    `BYE` を送る。Virarth はそのあと 3 秒待って QEMU を止める。メモ帳の「保存しますか」で「キャンセル」なら、VM は止まらない。
    自分で Windows を終えたときは、VM は DOS のまま動き続ける。
  - Windows 3.1 の COM のドライバは、受信キューに入りきらない分を捨てる（キューは 16KB まで。32KB にすると何も受け取れなかった）。
    なので長いクリップボードは 2048 文字ずつ送り、エージェントの `RX` を待ってから次を送る。
    `EnableCommNotification` を使うと、通知が来たとたんに Windows 3.1 が落ちたので使わず、100 ミリ秒ごとに読む。
  - 確かめたこと：ホスト → メモ帳、メモ帳 → ホストの日本語（17,498 バイトの往復が同じ、48,998 バイトも届いた）、時刻、
    シャットダウン（保存の確認で「キャンセル」なら止まらず、「いいえ」なら止まる。自分で終えたときは止まらない）。
- 最初のインストールで、元の CONFIG.SYS・AUTOEXEC.BAT・SYSTEM.INI・WIN.INI を `C:\VIRARTH\*.ORG` に取っておく。
- Windows がないとき（MS-DOS だけ）は、Windows 用のファイル（`VBMOUSE.DRV`、`VIRAGT16.EXE`、WINVBE、サウンドのドライバ）を入れない。
  あとから Windows を入れたら、フロッピーの `A:\INSTALL` をもう一度実行する（`C:\VIRARTH` には DOS の分しかない）。
- フロッピーは Virarth が自分で作る FAT12 のイメージ（`FloppyImage.cs`）。インストーラー `INSTALL.EXE` は `agent\dosinst.c` を
  Open Watcom（16 ビット DOS、ラージモデル）でビルドしたもの（`agent\build.ps1`）。
- 確かめたこと（日本語版 MS-DOS 6.2V、TCG）：インストールとアンインストール、起動時のドライバの読み込み、`DIR D:`、動かしたままの
  CD の入れ替え、INT 33h のマウス位置が QMP の絶対座標どおりに動くこと。Windows 3.1 の中のマウスは、まだ試していない。
  新しいインストーラーで、きれいな状態からの INSTALL → 再起動で Z: に共有フォルダ → `win` でエージェントが自動で起動 →
  `virarthctl shutdown` で電源が切れる、と `INSTALL /U` で CONFIG.SYS・AUTOEXEC.BAT・WIN.INI が元に戻ること。

### CDドライブ

CDドライブは、ISO が入っていなくても常に VM につながっている（ゲストから見えるハード構成が変わらないように）。
`start --cd ISO` で入れた ISO は 設定（`.vrx`）に記憶される。次の起動からは、`--cd` を付けなくても自動でつながる。

```
virarthctl cd retro98 D:\iso\drivers.iso     # CDを入れ替える（VM の起動中でもすぐ入れ替わる）
virarthctl eject retro98                     # CDを取り出す（空のドライブにする）
virarthctl info retro98                      # 今入っているCDを確認する
```

- 起動中の入れ替えは、`virarthctl start` が自分用に持つ QMP の口から QEMU に伝える。GUI の「CD を入れる」「取り出す」「Virarth Tools を入れる」も同じ。
  Windows 9x は CD が入るとすぐ気づき、自動再生も動く（Tools CD ならインストーラーが開く）。

### フロッピードライブ

ドライブ A: も CD と同じで、いつも VM につながっている（イメージが入っていなければ空）。入れたイメージは 設定（`.vrx`）に記憶される。
使えるのは生のイメージ（1.44MB の `.img` / `.ima` / `.vfd` など）。

```
virarthctl floppy w31 D:\img\dos622-1.img     # フロッピーを入れる（VM の起動中でもすぐ入れ替わる）
virarthctl eject w31 floppy                    # フロッピーを取り出す
virarthctl start w31 --floppy D:\img\dos622-1.img --boot floppy   # フロッピーから起動する
```

- GUI では「仮想マシン」メニューの「フロッピーにイメージを入れる」「フロッピーを取り出す」「フロッピーから起動」、
  設定画面の「フロッピー」、新しい VM の画面の「インストール フロッピー」（入れると、作ったあとフロッピーから起動する）。
- 何枚もあるインストールディスクは、セットアップが「ディスク 2 を入れてください」と言ったところで入れ替える。
  ゲストはイメージを書き換えることがあるので、元のイメージはコピーを使うとよい。
- 空のドライブは 1.44MB のドライブ（`-global isa-fdc.fallback=144`）。QEMU の既定は 2.88MB で、BIOS の 1.44MB 用の
  パラメーター表とセクタ数が合わず、Windows 95 の HSFLOP.PDR が初期化を断っていた（コントローラーがコード 10、A: は MS-DOS 互換モード）。
  2.88MB のイメージは、VM を起動するときに入れておけば使える。
- 日本の 1.23MB の 2HD イメージ（1,261,568 バイト、1 セクタ 1024 バイト。PC-98 や 3 モードのドライブ用）は、QEMU の
  フロッピー装置では読めない（512 バイトのセクタしか扱えず、ゲストには壊れたディスクに見える）。Virarth はこれを入れると、
  中のファイル・ラベル・日付をそのまま 1.44MB のイメージに詰め直して（`FloppyImages.cs`）、`~/Virarth/floppy-cache/` に置き、
  そちらをゲストに渡す。元のイメージは書き換えない（ゲストが書いた分はコピーに残る。元のイメージが変わると作り直す）。
  最後に使ってから 3 日たったコピーは、次にフロッピーを入れたときに消える（ゲストが書いた分も一緒に消える）。
  起動ディスクにはならない（PC/AT 用の起動コードではないので、もともと起動できない）。

### デバイスの追加と削除（「仮想マシン設定」→「ハードウェア」）

VMware と同じく、一覧の下の「追加…」「削除」でデバイスを足したり外したりできる（VM の次の起動から）。メモリ・CPU・速さ・マウス・
モニタ（3D パススルーはモニタのページ）はいつもある。ほかは削除でき、上限まで追加できる：

| デバイス | 上限 | つなぎ方 |
|---|---|---|
| ハードディスク | 10 台 | 1〜3 台目は IDE（プライマリ マスター・スレーブ、セカンダリ スレーブ）、残りは SCSI（LSI 53C810、ID 0〜6）。1 台目が起動ディスク |
| CD/DVD | 2 台 | 1 台目は IDE セカンダリ マスター、2 台目はセカンダリ スレーブ（そのときハードディスクの IDE は 2 台までで、3 台目からは SCSI） |
| フロッピー | 2 台 | A: と B: |
| ネットワーク | 4 枚 | VM を作ったときのアダプター（NAT）。2 枚目からは同じ機種で、それぞれ別の NAT（10.0.3.0/24、10.0.4.0/24…）。ISA の NE2000 は 2 枚目から 320h/IRQ 10、340h/IRQ 11、360h/IRQ 15。PCI のものは PCI の最後のスロット（18h〜1Ah）に固定するので、足しても外しても、ほかの PCI の機器のスロットは変わらない（変わると Windows が新しいハードウェアとして見つけ直す）。95（PnP BIOS あり）・98 SE（3 枚）・Me・2000（2 枚）のコピーで、ドライバが自動で入り、それぞれの NAT から IP をもらうのを確かめた（2026-12-17）。`virarthctl set <name> --nics N` でも |
| サウンド・ゲームコントローラー・共有フォルダ・プリンタ | 1 つずつ | |

- ハードディスク：新しく作る（VRD、VM のフォルダの `disk2.vrd` など。容量は 1〜2048 GB、使った分だけ）か、あるファイル（.vrd・.qcow2・
  そのままのイメージ .img）を使う。ディスクのページの「別のディスク ファイルに変える…」で差し替えられる。削除してもファイルは消えない。
  `.vrx` の `disks`（VM のフォルダの中はファイル名だけ）。SCSI は Windows 2000・XP なら何もしなくても使える（2026-12-15 に
  コピーで、ディスクの管理に SCSI のディスクが出るのを確かめた）。NT 4.0 は「コントロール パネル」→「SCSI アダプタ」→「ドライバ」→
  「追加」で Symbios Logic C810 を選ぶ（NT 4.0 の CD の `I386\SYMC810.SYS`。NT 4.0 では試していない：ログオンが要るため）。
  Windows 95・98・Me は「新しいハードウェアの追加」で SCSI のドライバ（95 は PCI NCR C810、98・Me は Symbios 8100S）が入り、
  SCSI のディスクが使える（2026-12-16 に 98 SE、12-17 に 95（OSR2）・Me のコピーで確かめた）。ただし 95 は PnP BIOS の付いた VM
  （2026-12-06 から作った VM）だけ：それより前の 95 の VM は PCI の機器が見えないので、SCSI も PCI のネットワークも使えない。
  以前は 98 が「コード 10」で動かなかった：ドライバの SCRIPTS がチップ自身の I/O レジスタ（DSA）に書き込むのを QEMU が止めていた
  （`virarth-lsi-io-reentrancy.patch` で直した）。Me はコントローラは動くのにディスクが出なかった：Me の新しいドライバは、データの
  途中で相手が次の段階に移ったとき、ISTAT の CON（つながっている）と FIFO を消すビットが元に戻るのを見る。QEMU はどちらも本物の
  チップと違ったので、相手が消えたと思ってバスをリセットしていた（`virarth-lsi-status-bits.patch` で直した）。
  MS-DOS は BIOS（SeaBIOS）から使える。はじめは LSI 53C895A にしていたが、Windows 2000 にドライバがなかったので 53C810 に変えた。
- 何も足したり外したりしていない VM の QEMU のコマンドは前と同じ（スタンバイの状態がそのまま使える）。CD ドライブを外した VM だけは、
  IDE のディスクを `-device ide-hd` で渡す（QEMU は、名前付きの IDE がないと空の CD ドライブを足すため）。フロッピーなしは、ドライブの
  ないフロッピー コントローラー（`-device isa-fdc`）で QEMU が A: を足すのを止める。
- CD/DVD の 2 台目は `.vrx` の `cd-drive2` と `cd2`（QEMU では `ide1-cd1`）。動いている VM の ISO の入れ替え（メニュー・`virarthctl cd`）は 1 台目だけで、
  2 台目は設定で入れて次の起動から（2026-12-15 に QEMU が CD 2 台・IDE ディスク 2 台・SCSI 1 台で起動するのを確かめた）。
- 2026-12-14 に確かめたこと（Win98 のコピー、`virarthctl`）：ディスク 5 台（IDE 3・SCSI 2）・CD なし・フロッピー 2 台・ネットワークなしで
  起動し、QEMU のドライブの一覧がそのとおりだった。GUI の設定画面は、画面がロックされていて操作の試験ができていない。

### プリンタ（LPT1）

プリンタを追加すると、ゲストの LPT1（パラレル ポート。PC にはいつもある）に送られたものが、VM のフォルダの `printer` にファイルとして
残る。QEMU が LPT1 の出力を `printer\lpt1.spool` に書き（`-chardev file`）、`virarthctl start` の `PrinterSpool` が、4 秒何も届かなかったら
そこまでを 1 つの印刷として `printer\<日付-時刻>.<種類>` に切り出す。種類は中身で決める：PostScript（`%!` で始まる、PJL の後も）は
`.ps`、文字・改行・タブ・改ページだけなら `.txt`、それ以外（ESC/P・PCL など）は `.prn`。
2026-12-14 に Win98 のコピーで、DOS の `dir > lpt1` が `.txt`（Shift-JIS のまま）になるのを確かめた。

印刷が届き始めると、ホストの画面の右下に「🖨 印刷しています…」（VM の名前と届いた大きさ）が出て、保存すると「🖨 印刷しました」
（PDF のファイル名）に変わり、8 秒で消える。クリックすると PDF を開く（PDF にできなかったときはエクスプローラーで印刷のファイルを見せる）。フォーカスは取らない（VM のキーボードは
そのまま）。出すのは `virarthctl start` の `PrintNotice`（Windows フォームの小さな窓）で、`--display none` のときは出さない
（`VIRARTH_PRINT_NOTICE=1` で出す）。2026-12-16 に 2000 のコピーで、印刷の始めから保存の 8 秒後まで出るのを確かめた。

プリンタは 3 種類から選ぶ（設定の「プリンタ」、`.vrx` の `printer-model`）：

| 種類 | 機種（ゲストに答える名前） | 出てくるもの |
|---|---|---|
| カラー PostScript（`postscript`、はじめ） | Apple Color LW 12/660 PS（`MFG:Apple Computer;MDL:Apple Color LW 12/660 PS`） | `.ps`（カラー。図・画像も入る） |
| ドット（`dot`） | EPSON VP-600（`MFG:EPSON;MDL:VP-600`、ESC/P J84） | `.prn`（ESC/P。MS-DOS のアプリが直接送るのもこの形） |
| テキストのみ（`text`） | Generic / Text Only（`MFG:Generic;MDL:Generic_/_Text_Only`） | `.txt`（文字だけ） |

本物のプリンタと同じく、ゲストに IEEE 1284 のデバイス ID（ニブル モード）で機種名を答える（`virarth-lpt-1284.patch`、
`isa-parallel` の `devid`）。Windows 95 以降はそれから Plug and Play の ID を作り（`LPTENUM\` + MFG と MDL の先頭 20 文字
（空白は `_`）+ MFG と MDL の 16 ビットのチェックサム）、自分の CD のドライバを入れる。チェックサムは Windows 2000 の
`parallel.sys` から読み取った CRC-16（表の最後の 1 つが普通の CRC-16 と違う。`PrinterModels.Checksum`）で、これで INF の ID と
合う機種名を決めた（`Apple_ComputerApple_7B68`、`EPSONVP-60026F4`、`GenericGeneric_/_Tex8040`）。
2026-12-15〜16 にコピーで確かめたこと：

| | カラー PostScript | ドット | テキストのみ |
|---|---|---|---|
| 98 SE | 自動で入る（CD が要る）。ペイントの絵が `colorimage`・`DeviceRGB` のカラーの `.ps` に | 自動で入る。`.prn` | 自動では入らない（98 の INF の Text Only に検出用の ID がない）。「プリンタの追加」で選ぶ |
| 2000 | 自動で入る。カラーの `.ps` | 自動で入る。`.prn`（文字も 180 dpi の絵で来る） | 自動で入る。メモ帳が `.txt` に |
| XP | 自動で入る | 自動で入る。`.prn` | 自動で入る |

95・Me は試していない。Windows 3.1・NT 4.0 は Plug and Play でないので、「プリンタの追加」で同じ機種を LPT1 に入れる。
画像の入ったページは大きい（ペイントの画面 1 枚で 1.6 MB）。TCG の 2000 では、ゲストのドライバが PostScript を作るのに
約 5 分かかった（できたデータの送り出し自体は 1 分かからない）。
#### PDF・PNG にする

印刷が保存されるたびに、同じ名前の `.pdf` をそばに作る（印刷のファイルはそのまま残る）。設定の「プリンタ」で、PDF の代わりに
PNG（1 ページ 1 枚、300 dpi。複数ページは `名前-1.png`・`名前-2.png`…）、両方、どちらも作らない（そのまま）も選べる
（`.vrx` の `print-output`：`png`・`both`・`none`、なしは PDF）。手で作るときは `virarthctl pdf <ファイル>...`・
`virarthctl png <ファイル>...`。PNG は自作のラスタライザーで描く（塗りは 1 画素を縦 4 段に分けたアンチエイリアス、線は太さ・
つなぎ・端・破線を塗りに直す、画像は JPEG も自作で読む（ベースラインのみ。プログレッシブは灰色の四角））。どれも Virarth の自作（`src\Virarth.Print`。Ghostscript は AGPL なので使わない。
ほかのライブラリにも頼らず、Windows の API も使わないので Mac・Linux でも動く）：

- **PostScript（`.ps`）**：PostScript レベル 2 の処理系を自作した（スタック・辞書・手続き・`save`/`restore`・フィルター
  （ASCIIHex・ASCII85・RunLength・LZW・Flate・DCT・SubFile・eexec）・パス・クリップ・色空間（Indexed・Separation・
  CIE は近似）・画像（`image`・`colorimage`・`imagemask`・ImageType 4 の透明色）・フォント（Type 1・Type 3・Type 42・
  合成フォント））。ジョブに入っていないフォントはホストの TrueType で代わりに描く（Helvetica → Arial、Times → Times New Roman、
  Courier → Courier New。Mac・Linux では Liberation など）。プリンタ内蔵の日本語の書体（`Ryumin-Light-RKSJ-H`・
  `GothicBBB-Medium-H`・`HeiseiMin-W3-90ms-RKSJ-V` など）は、明朝系を MS 明朝、ほかを MS ゴシックで描く（Linux では IPA）。
  文字の符号は CMap の名前どおりに読む（Shift-JIS・JIS・EUC・UCS-2/UTF-16・UTF-8）。`-V` は縦書きで、全角は立てたまま、
  半角・「ー」・括弧は 90 度回し、「、」「。」は右上、小さい「っ」などは少し右上に寄せる（フォントの縦書き用の字形は使っていない）。
  CIDFont と CMap を `findresource` して `composefont` で組むジョブも同じ：プリンタの CIDFont（`Ryumin-Light` など）と CMap
  （`90ms-RKSJ-H` など）は代わりを返し（`resourcestatus` は本物のプリンタと同じく「ない」と答え、送れるものは送らせる）、
  CMap の名前が日本語のもの（ジョブが自分で定義したものも）なら、その符号どおりに字を読み、プリンタの CIDFont はホストのフォントで、
  ジョブが送ってきた CIDFont（Adobe-Japan1）は字を下の表で CID にして、送られてきた字形で描く（縦書きも同じ置き方で）。
  CID がそのまま来る CMap（`Identity-H`・`Identity-V`、日本語の名前でないジョブの CMap）でプリンタの CIDFont を使うときは、
  Adobe の Adobe-Japan1 の CID → Unicode の表（`Data\Adobe-Japan1-Unicode.bin`、BSD-3-Clause。THIRD_PARTY.md）で字を引く。
  文字は PDF の Type 3 フォントにする（同じ形は 1 度だけ）。
  JPEG はそのまま、ほかの画像は Flate で縮める。PJL の前置き・終わりの Ctrl-D と UEL は飛ばす。
- **ESC/P（`.prn`）**：ESC/P と ESC/P J84（漢字。`FS &`）、ドライバが使う ESC/P2 の部分（リモート モード・`ESC (` の命令・
  ラスター）。絵（`ESC *` の 8・24 ドット、`ESC .`）は 360 dpi のページの絵にして 1 ビット（色が出たら CMYK を重ねた 16 色）で、
  文字（DOS のアプリが送るもの）はホストのフォントで描く。本物と同じく漢字も ANK もはじめは明朝（MS 明朝）で、`FS k 1` で漢字、
  `ESC k 1` で ANK がゴシック（MS ゴシック）になる。プリンタの文字送り（10・12・15・17 cpi、倍角、太字、斜体、
  下線、`ESC r` の色）どおりに描く。ジョブが送ってきたダウンロード文字（`ESC &`、`ESC % 1` で使う）と外字（`FS 2`、24×24 ドット）は、
  送られた点のとおりに描く。
- **テキスト（`.txt`）**：Shift-JIS（BOM があれば UTF-8・UTF-16）を A4 に 80 桁・66 行（行がいっぱいか FF で次のページ）。
  全角は 2 桁。

2026-12-16 に 2000 のコピーで確かめたこと（ホストの画面は使わず、Windows の PDF 表示で絵にして見た）：メモ帳（Type 3 の
ビットマップ文字、日本語の見出し）、WordPad（Times New Roman 48 の赤い字。ホストのフォントで）、ペイントの画面 2 ページ（カラーの絵）、
HP の PostScript（PJL 付き）、EPSON（絵の文字）、`dir > lpt1`（テキスト）がそれぞれ正しく PDF になり、印刷のたびに自動で
作られた（1 つ 0.1〜0.4 秒）。自作の ESC/P（漢字・倍角・色・ビット イメージ）も確かめた。98 の AdobePS の `.ps` はまだ試していない。

### 共有フォルダ（VMware の共有フォルダと同じ形）

```
virarthctl share retro98 C:\Users\me\retro      # このフォルダをゲストと共有する（VM を止めてから）
virarthctl unshare retro98                      # 共有をやめる（VM を止めてから）
```

- ゲストからは**ネットワークドライブ**として見え、**読み書きできる**。ゲストが書いた内容はすぐホストのフォルダに入り、
  ホスト側で変えたものもすぐゲストから見える。
- Tools 9 以降が入っていれば、起動のたびに空いている最後のドライブ文字（Z: など）へ自動でつなぐ。
  共有の名前は VM の名前（英数字を大文字にしたもの、12 文字まで）で、手でつなぐなら `\\VIRARTH\<VM の名前>`（パスワードなし）。
- 共有の設定を変えられるのは、VM を止めているときだけ。
- 仕組み:
  - `virarthctl start` の中で小さな SMB サーバー（LANMAN 2.1、Windows 9x の「Microsoft ネットワーク クライアント」が話せるもの）を動かす。
    パスワードはチャレンジ／レスポンス方式を求める（応答は確かめない）。以前の「平文」方式では、平文のパスワードを送らない
    NT 4.0 SP3 以降（Windows 2000 も）がエラー 1326 でつながらなかった。Windows 2000 で Z: につながることを確かめた（2026-12-02）。
    Windows 98 SE（PCI バスを入れたあと）でも Z: につながり、ホストのファイルが見えることを確かめた（2026-12-02）。
    ホストの 127.0.0.1 の 139 番ポートで待ち、ゲストからは QEMU のユーザーネットワークの NAT を通って `10.0.2.2:139` に見える。
    ホストの外には公開しない。
  - 139 番ポートを持てるのは 1 つのプロセスだけなので、動いている VM の `virarthctl start` が 1 つのサーバーを共用する
    （最初に起動したものがポートを持ち、それが終わると別の VM のものが引き継ぐ）。どの共有がどのフォルダかは `VIRARTH_HOME\run\shares` に置く。
  - Windows 9x は `\\10.0.2.2` を IP アドレスとしてではなく NetBIOS の名前としてブロードキャストで探すため、そのままではつながらない
    （エラー 53）。エージェントがゲストの LMHOSTS に `10.0.2.2 VIRARTH #PRE` を書いて `nbtstat -R` で読み込ませ、`\\VIRARTH\...` でつなぐ。
  - 最初は QEMU の guestfwd（chardev）で `10.0.2.100:139` をつないでいた。NAT にしたのは、ゲストの接続ごとにホストの接続が分かれるため
    （guestfwd ではすべての接続が 1 本の流れに混ざる）。
  - ファイル名はゲストのコードページ（日本語版なら Shift_JIS）で、日本語の名前もそのまま使える。共有フォルダの外は見えない。
- ゲストに必要なもの:
  - PCI の機器が見えていること（後述の「プラグ アンド プレイ BIOS」の注意を参照）
  - LAN アダプタのドライバ（PCnet）と「Microsoft ネットワーク クライアント」
  - ネットワークへのログオン（「優先的にログオンするネットワーク」を Microsoft ネットワーク クライアントにして、起動時のログオン画面で OK を押す）。
    ログオンしていないと、`net use` が「エラー 3787: ログオンしてください」になる。
- 確かめたこと（新しく入れた Windows 98 SE で）: エージェントによる Z: への自動接続（エクスプローラーに「'Virarth' の Smbtest (Z:)」と出る）、
  一覧（日本語の長い名前を含む）、読み込み、書き込み、フォルダの作成、つないだままのシャットダウン。
  ホストからの試験用クライアントでは、名前の変更・削除・フォルダの削除・共有の外へ出られないことも。
- つながろうとしている間（つながらないとき）は、Windows 9x のデスクトップがほとんど反応しなくなる。
  Win9x はネットワークの接続待ちの間、画面全体に関わるロックを持ったままにするため。エージェントは 5 秒おきに 10 回まで試してあきらめる。
- 以前の vvfat（起動時のフォルダの中身から作る読み取り専用のハードディスク）はやめた。
- MS-DOS / Windows 3.1（win31 の VM）は SMB を話せないので、同じ共有フォルダを `VIRSF.EXE` がドライブ Z: として出す
  （上の「Virarth Tools for MS-DOS / Windows 3.1」）。win31 の VM では SMB のサーバーは動かさない。

`create` のオプション: `--ram MB` `--disk SIZE` `--speed N|auto|off` `--vga cirrus|std` `--no-sound`
`set` で作成後に変更できる: `virarthctl set <name> --ram MB --speed N|auto|off --vga cirrus|std --sound on|off`（VM を止めてから）

ゲストの中で Windows をアップグレードしたら（95 → 98 など）、`virarthctl set <name> --preset win98`（GUI は「仮想マシン設定」→
「オプション」の「ゲスト OS」）で VM の OS も合わせる。当時並の速さ（`Presets.PeriodIps`）、Windows 95 の速い CPU 対策の上限、
win31 の retrace=precise と AdLib、win2000 の MPU-401、Tools のディスクの種類が、次の起動から新しい OS のものになる。
ハードウェア（ネットワーク・ACPI・VGA）は、入っているドライバのためにそのまま。CPU も、新しい OS に古すぎるとき
（win31 の 486 → Me / 2000）だけプリセットの CPU に替わる（`VmOps.ChangePreset`）。

VM の保存先は `~/Virarth/vms/<name>/` （`VIRARTH_HOME` で変更可）。

## 注意

- **Windows 95 の電源オフ**（2026-12-07 から）：win95 は ACPI なし（`acpi=off`）で動く。Windows 95 は終了の最後に APM の BIOS に
  電源オフを頼む（5307h、CX=3）。ところが SeaBIOS は ACPI の電源管理（PIIX4）に書いて切るので、`acpi=off` の QEMU では書く先がなく、
  黒い画面のまま止まっていた（「パワーオフ」が要った）。今は、ACPI なしの 9x の VM には `isa-debug-exit`（I/O 5F4h）が付き、
  Virarth の SeaBIOS（`virarth-seabios-apm.patch`）がそこに書くと QEMU が終了コード 85 で終わり、virarthctl はそれを電源オフとして扱う。
  スタート メニューからでも `virarthctl shutdown` からでも、約 6 秒で電源が切れる。VM を一度普通に起動し直すと効く。
  機器が 1 つ増えるので、それより前のスタンバイの状態は次の起動で捨てられる（ゲストからは見えない ISA の口で、新しいハードウェアは出ない）。

- CD/フロッピーから起動したとき（`--boot cd|floppy`）は、速度が固定（shift 0〜4）なら、その回だけ `speed=auto` になる（off はそのまま）。
  Win9x の起動メディアに入っている DOS 用 CD-ROM ドライバ（OAKCDROM.SYS）は、icount で速度を固定すると約31 MIPS より速い設定で止まってしまうため。
  ハードディスクから起動するときは、プリセットの固定速度に戻る。`start --speed` で手動で上書きもできる。

- **QEMU の窓（SDL）を GUI に取り込まないまま動かすと、VM が「応答なし」で固まることがある**。
  Virarth Tools のエージェントがマウス統合（vmmouse）を切り替えたとき（エージェントの起動時やインストール直後）に、QEMU の SDL が止まるため。
  GUI のタブに取り込まれていれば起きない。なので `virarthctl start` は、`--display` を付けなければ画面を GUI に出し、
  GUI を閉じるときは VM も止める。
  CLI だけで使うなら `--display none`（画面なし）で起動すること。
  固まったら `virarthctl kill` で止めるしかなく、Windows 9x はレジストリが壊れて、起動時に古いバックアップへ戻されることがある。
- **Windows 98 が PCI の機器（LAN アダプタなど）を見つけない**。QEMU の BIOS（SeaBIOS）のプラグ アンド プレイ BIOS は一部しか作られておらず、
  Win98 はそこから PCI バスを見つけられない（デバイス マネージャで「プラグ アンド プレイ BIOS」に !、コード 24）。
  LAN がないので共有フォルダもつながらず、VGA std も見えない。
  **Virarth Tools（エージェント 12 から。下の手順は 13）が直す**：Tools をインストールすると、この状態なら「PCI バスを入れますか」と聞いてくる。
  1. Virarth で、VM の CD を Tools CD から Windows 98 の CD に入れ替えて OK を押す（ここからはハード ディスクに入った
     `C:\WINDOWS\VIRARTH\VIRAGT.EXE /pcibus` が続ける。CD から動いたままだと、Windows 9x はプログラムの続きを元の CD から読もうとして、
     「CD-ROM 読み取りエラー」の青い画面になるため）。
  2. PCI の機器が使うファイル（146 個、約 6MB）が入っている CD の CAB だけ（15 個、約 20MB。CD の `WIN98` 全部だと約 120MB）を
     `C:\WINDOWS\VIRARTH\PCIFILES` にコピーし、Windows がファイルを探す場所（`SourcePath`）をそこにする。PCI の機器を入れる途中で
     IDE コントローラが入れ替わり、その起動の間は CD が読めなくなる（LAN はちょうどそのときに入る）ため。
     どのファイルが要るかは、各 INF（MACHINE、MSHDC、MSDISP、MONITOR、NETAMD の PCnet、NET の NDIS、TCP/IP・NetBEUI・IPX・
     クライアント・ファイル共有・インターネット接続の共有）の CopyFiles をたどって決め、どの CAB に入っているかは `LAYOUT*.INF` で調べる。
     ファイルを 1 個ずつ取り出す方法は、Win98 の CAB が LZX 圧縮で、SETUPAPI.DLL では展開できず、setupx で取り出すと
     1 ファイルごとに CAB を頭から展開し直して 15 分以上かかったのでやめた（CAB ごとのコピーは 1 分ほど）。
     PCI の機器が全部入ったら（`Enum\PCI` の全部にドライバが付いたら）、エージェントが起動したときに `PCIFILES` を消し、
     `SourcePath` を CD（`D:\WIN98\` など）に戻す。
  3. Windows の `MACHINE.INF` の `PCI_DRV`（デバイス マネージャで「PCI バス」を選んだときと同じもの）を `rundll.exe setupx.dll,InstallHinfSection`
     で実行して `PCI.VXD` などを入れ、プラグ アンド プレイ BIOS のドライバのキーを PCI バスのものに書き換える
     （手で入れたときのレジストリの差分を取って、同じにした）。
  4. PCI バスがなかったころに検出された画面アダプタ（`Enum\Root\*PNP09xx`。例：「Cirrus Logic」）を消す。PCI の同じカードと
     VGA のポートを取り合って、コード 12 になるため。
  5. 再起動すると、PCI の機器（ホスト ブリッジ、IDE、ISA ブリッジ、VGA、LAN…）が順に見つかる。「新しいハードウェアの追加ウィザード」は
     そのまま「次へ」で進め（フロッピーの検索は外してよい）、再起動を求められたら再起動する。CD は入っていなくてよい。
     LAN が入ると、起動のたびに「ネットワーク パスワードの入力」が出る（空のまま OK でよい）。Tools B 2.0（エージェント 23）は、
     パスワードが空なら優先ログオンを「Windows ログオン」にする（`HKLM\Network\Logon` の `PrimaryProvider` を空に。コントロール パネルで
     変えると Windows の CD から NDIS.VXD などをコピーし直すので、レジストリだけ書く）。次の起動からダイアログは出ず、共有フォルダもつながる
     （2026-12-13 に Win95 のコピーで確かめた。Me も同じダイアログで、Tools のメッセージまで確かめた）。パスワードを付けていれば何も変えない。
     Winlogon の `AutoAdminLogon`（TweakUI の自動ログオン）は Win95 では効かなかった。
  2026-12-03 に、ユーザーの win98 のコピー（試験用）で、CD を抜いて再起動し、ここまで通して確かめた（ディスクを求められることはなく、
  共有フォルダ Z: もつながり、`PCIFILES` も消えた）。2026-12-02 の版（CD を全部コピー）では「PCI ISA Bridge」が最初の回にエラー（12D）で
  「?」で残ったが、今の版では出なかった。残ったら、デバイス マネージャの「ドライバの再インストール」で入る。
  手で直すとき（Tools を入れられないなど）:
  デバイス マネージャ → システム デバイス → プラグ アンド プレイ BIOS → プロパティ → ドライバ → ドライバの更新 →
  「特定の場所にあるすべてのドライバの一覧を作成し…」→「すべてのハードウェアを表示」→「(標準システム デバイス)」の「PCI バス」→ 再起動。
  そのあと PCI の機器が順に見つかり、何度か再起動を求められる。途中、CD ドライブがしばらく読めなくなる（IDE コントローラが入れ替わるため）ので、
  先に Win98 の CD の `WIN98` フォルダを `C:\WIN98` などにコピーしておき、ファイルを聞かれたらそこを指定すると楽。
  ファイルのコピーを取り消すとネットワークの部品が中途半端に入り、あとで「vnetsup.vxd が見つからない」などになる
  （ネットワークのコントロール パネルで Microsoft ネットワーク クライアントを削除して入れ直せば直る）。
- **Windows 95 の共有フォルダがつながらない**（`ERR SHARE 1222`、ネットワークがない）。理由は 2 つ：
  1. Win98 と同じく PCI バスがない。Win95 ではプラグ アンド プレイ BIOS のドライバが VMM32 に組み込みで、`DevLoader` が `bios.vxd` でなく
     `*bios` なので、Tools 13 までは PCI の手順を出さなかった。**エージェント 14 から Win95 でも出る**（CD の `WIN95` フォルダも探す。
     Win95 の PCnet のドライバ `pcntn3.vxd` と TCP/IP のファイルも `PCI_FILES` に足した）。
  2. **Win95 は TCP/IP を入れない**。セットアップがダイヤルアップ アダプタと一緒に IPX/SPX・NetBEUI を入れ、あとから入った LAN にも
     それが付く。`\\10.0.2.2` は TCP/IP の上の NetBIOS なので、つながらない。**エージェント 14 は、LAN が入ったあとの起動で TCP/IP を足す**
     （`InstallTcpIp`）。ネットワークのコントロール パネルで「追加 → プロトコル → Microsoft → TCP/IP」としたときのレジストリの差分を取って
     同じにした：`NETTRANS.INF` の `MSTCP.CopyFiles.sys` のファイル（setupx で、PCIFILES の CAB か CD から）、`Class\NetTrans\NNNN`、
     LAN と Microsoft ネットワーク クライアントの新しいインスタンスにつながった `Enum\Network\MSTCP\0000`、Winsock と RPC の設定。
     終わると再起動を聞く（コントロール パネルの中身は 16 ビットの NETDI.DLL で、呼べる API がないので、レジストリを直接書く）。
     ping・ftp などの `MSTCP.CopyFiles.win` は入れない（共有には要らず、PCIFILES の CAB から読むと ping.exe で「セットアップ ファイル (CAB) エラー」になった）。
  2026-12-03 に、インストール直後の Win95 のコピー（試験用、Tools 13 入り）で通して確かめた：Tools 14 → PCI バス（Win95 の CD）→
  再起動 2 回で LAN → エージェントが TCP/IP を入れて再起動 → もう 1 回の再起動（IDE）→ 共有フォルダ Z: につながる。
  最初の「NETDEF.INF の既定のプロトコルに MSTCP を足す」案は効かなかった（ネットワークの部品がもうあるので、既定は使われない）。
  手で直すとき：ネットワークのコントロール パネルで TCP/IP を追加する（Win95 の CD が要る）。
- **Windows 98 の Sound Blaster 16 に「!」（コード 11）**：Windows 9x の「自動スキップ ドライバ」（ASD）は、起動途中で Windows が止まると、
  そのとき起動していたデバイスを「止める原因」として、以後ずっと起動しない。起動中に VM を止めると（当時並の速さで黒い画面のまま止めた、など）、
  SB16 がこれにされることがある。Tools（エージェント 12 から）は、インストールのときに SB16 のこの印（`HKLM\System\CurrentControlSet\Control\
  ASD\Prob\{CF2524C0-…}` の `ROOT\*PNPB003\0000`）を消す。再起動すると鳴る。手でなら、`ASD.EXE`（ファイル名を指定して実行）で SB16 を有効にする。
- **Windows 98 SE が「Windows を終了しています」のまま止まる**：共有フォルダをエクスプローラで開いたことがあると、終了の最後で止まった
  （SMB は最後の TREE DISCONNECT まで答えていた。Win98 SE の終了時の既知の問題に近い）。エージェント 12 は、終了の前（ホストからのシャットダウンと、
  Windows が終わるときの WM_ENDSESSION）に共有フォルダのドライブを切る。ホストからのシャットダウンで直ったのを確かめた（直す前は 2 回とも止まり、
  直したあとは 21 秒で電源が切れた）。ゲストのスタート メニューからの終了は、まだ試していない。
- Windows 98 の CD の ISO から起動すると、QEMU 11.1 では起動途中（0000:7E00）で止まることがある。そのときは ISO の中の起動フロッピー
  （El Torito のイメージ、ISO の 21 セクタ目から 1.44MB）を取り出して `--floppy <img> --boot floppy` で起動すればセットアップできる。
  最初の再起動の前にフロッピーを取り出しておくこと（入れたままだとセットアップが最初からやり直しになる）。

- Windows 95/98/Me の VM の CPU には APIC を付けない（`-cpu pentium2,-apic` など）。APIC があると、Windows から再起動したときに
  APIC の LINT0 が止められたまま残り、タイマーの割り込みが CPU に届かず、次の起動がロゴ画面で必ず止まっていた。
  9x はもともと APIC を使わないので、外しても困らない。NT 4.0 / 2000 は APIC を使うことがあるので、そのまま付けておく。

- 日本語版 Win98 のセットアップの最初に出る「キーボードのタイプを判定します」は、キー入力待ちの画面で、止まっているわけではない。
  ホストが日本語環境だと、【半角/全角】キーを押しても VM に届かないことがある。その場合は Space（101キーボード）で先に進める。
- Windows のインストールメディアとプロダクトキーは自分で用意すること。
- スナップショットはディスクのオフラインスナップショット。VM を止めてから使うこと。
- QEMU は高 DPI 対応（`SDL_WINDOWS_DPI_AWARENESS=permonitorv2`）で起動する。Windows の拡大率が 100% より大きいと、
  ゲストの画面はぼやけない代わりに小さく見える。自分で `SDL_WINDOWS_DPI_AWARENESS` を設定していればそちらが優先される。

## ライセンス

Virarth（ランチャー、ゲストエージェント、VIRHLT.VXD）は **GPL-2.0-or-later**。全文は [LICENSE](LICENSE)。

同梱している他のソフトウェアは、それぞれのライセンスに従う。一覧は [THIRD_PARTY.md](THIRD_PARTY.md)。
Windows や Microsoft のファイルは一切同梱しない。
