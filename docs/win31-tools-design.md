# Virarth Tools for MS-DOS / Windows 3.1：エージェントと共有フォルダの設計

状態：全部作った（2026-11-28）。Win16 エージェント `agent\viragt16.c`、共有フォルダ `agent\virsf\`（VIRSF.EXE）と
`src\Virarth.Core\DosShareServer.cs`、QEMU の装置 `qemu-3dfx\virarth-rpc.patch`、INSTALL.EXE の変更。使い方と確かめたことは
README の「Virarth Tools for MS-DOS / Windows 3.1」。以下は設計と、作りながら分かったこと。

## 設計から変えたこと

- **電源を切る**：`ExitWindows` を呼んだプログラム自身には `WM_QUERYENDSESSION`・`WM_ENDSESSION` が来なかった。
  なのでエージェントは `SHUTDOWN` で自分をもう 1 つ（`VIRAGT16 /EXIT`）起動し、そちらに `ExitWindows` を呼ばせる。
  本体は普通のプログラムとして `WM_ENDSESSION` を受け取り `BYE` を送る。断られたら `/EXIT` の側が本体に知らせ、
  本体が `ERR SHUTDOWN cancelled` を送る。ホストは `virarthctl shutdown` から 2 分以内の `BYE` でだけ電源を切る。
- **CLIP のフロー制御**（`RX`）：下の「分かったこと」。
- **共有フォルダの最初のやりとり**：VIRSF は読み込んだとき、Virarth だけの要求（AL=F0h）でコードページを送り、ホストの今の時刻を受け取る。
- **装置の 4 つ目のポート**（返事の長さ）は使わず、データのポートから最初に読む 1 語を長さにした。
- **INSTALL と LASTDRIVE**：`LASTDRIVE=Z` の行は `C:\VIRARTH` を含められないので、足したことを `C:\VIRARTH\LASTDRV.INI` に覚えておく。

## 進み具合（2026-11-27）

- **Win16 エージェント**：win31 の VM（日本語版 MS-DOS 6.2V + Windows 3.1）で、`WIN C:\VIRARTH\VIRAGT16.EXE` で起動して確かめた。
  - ホストにつながる（`virarth-agent 16 3.10 932 win16`）、時刻合わせ（`OK TIME`）。
  - クリップボード：ホスト → ゲストの日本語（メモ帳に貼れた）、ゲスト → ホストの日本語。17,498 バイトの往復が元と同じ。
    48,998 バイトもゲストに届いた（`OK CLIP 48998`）。
  - 分かったこと：
    - `OpenComm` の受信キューは 32768 だと受信できない（int で負になる）。16384 にした。
    - `EnableCommNotification` を使うと、通知が来たとたんに Windows 3.1 が落ちた。使わず、100 ミリ秒のタイマーで読む。
    - COMM.DRV は受信キューに入りきらない分を捨てる。速さで調整してもだめだった（Windows が忙しいとタイマーが来ない）ので、
      長い CLIP は 2048 文字ずつ送り、エージェントの `RX` を待ってから次を送る（フロー制御）。
    - ほかのプログラムがクリップボードを開いているとき（メモ帳が大きな貼り付けをしている間など）は、10 秒まで入れ直す。
  - シャットダウン（11-28）：保存の確認で「キャンセル」なら VM は止まらない（`ERR SHUTDOWN cancelled`）、「いいえ」なら
    `BYE` のあと止まる、自分で Windows を終えたときは止まらない。
  - まだ確かめていないこと：クリップボードを入れ直す処理（ビルドは通ったが、ホストのクリップボードが他から変わって試験が乱れた。
    ホストのクリップボードを書き換えるので、ユーザーが PC を使っていないときに試す）。
  - 試験の道具：`C:\dev\qemu3dfx-build\guest`（`vmctl.py`：QMP でキーと画面。DOS は 106 キー配列、Windows 3.1 の中は
    101 配列で `:` などがずれる。`restart-agent.ps1`、`clipround.ps1`）。試験のあと win31 は `clean-install` に戻してある。
- **共有フォルダ**（11-28）：README のとおり確かめた。分かったこと：
  - Watcom のインラインアセンブラでは、変数名 `st` は FPU のレジスタと解釈される（「Operands must be the same size」、行番号もずれる）。
    `rep insw` もニーモニックでは通らないので、バイトで書いた。
  - EtherDFS は割り込みハンドラの中の印（`MVet`）を決まった位置で探していた。コードを変えると位置がずれるので、先頭から探すようにした。

Windows 9x 用の Tools にあって、MS-DOS / Windows 3.1 用にまだないもの：

- クリップボード共有、ホストからのシャットダウン、時刻合わせ（Win16 のエージェント）
- 共有フォルダ（ホストのフォルダをゲストのドライブとして読み書きする）

## 1. Win16 エージェント（VIRAGT16.EXE）

Windows 9x のエージェント（`agent\virarthagent.c`）と**同じ行のプロトコル**を、同じ COM1（ホストでは `virarthctl start` の
`AgentBridge` につながる TCP）で話す。ホスト側はほとんど変えずに済む。

| ホスト → ゲスト | ゲストですること |
|---|---|
| `HELLO?` | `HELLO virarth-agent <版> 3.10 win16 <コードページ>`（日本語版なら 932） |
| `TIME yyyy MM dd HH mm ss` | DOS の日付と時刻を設定（INT 21h の 2Bh・2Dh を `DOS3Call` で） |
| `CLIP <base64>` | クリップボードに CF_TEXT で入れる |
| `SHUTDOWN` | `OK SHUTDOWN` と `BYE` を送って `ExitWindows` |

- ゲストのクリップボードが変わったら（クリップボードビューアのチェーンに入って `WM_DRAWCLIPBOARD`）、`CLIP <base64>` を送る。
- Win16 はスレッドがないので、COM1 の読み書き（`OpenComm`・`ReadComm`・`WriteComm`）は 100 ミリ秒ごとのタイマーでする。
- 自動起動は `WIN.INI` の `[windows] load=`（INSTALL.EXE が足す。元の行は残す）。
- Open Watcom で 16 ビット Windows の実行ファイルとしてビルドする（`wcl -bt=windows`）。

**電源を切る**：Windows 3.1 には電源を切る仕組みがなく、`ExitWindows` は DOS のプロンプトに戻るだけ。そこで、エージェントの `BYE` のあと
COM1 が閉じてから 3 秒待って、ホストが QMP の `quit` で QEMU を終える（`AgentBridge` に足す）。DOS のプロンプトでは、
`SMARTDRV /X`（Tools がそうしている）ならディスクに書きかけのものはない。VRD なら、QEMU を終えても書いたものは消えない。

## 2. 共有フォルダ

### 方式

DOS の**ネットワーク リダイレクタ**（INT 2Fh の 11xxh）を使う TSR、`VIRSF.EXE` を作る。MSCDEX が CD を DOS のドライブにするのと
同じ仕組みで、DOS のプログラムからも、Windows 3.1（ファイルマネージャー、DOS 窓）からも、ふつうのドライブ（例：`Z:`）に見える。

- Windows 3.1 は Windows for Workgroups ではないので、SMB のクライアントがない（Windows 9x の共有フォルダの方式は使えない）。
  DOS 用の Microsoft のネットワーク クライアントは再配布できない。
- 名前は DOS の 8.3 形式。ホストの長い名前や DOS で使えない名前は、ホスト側で `LONGFI~1.TXT` の形の短い名前に置き換える
  （同じフォルダの中で重ならないように、フォルダごとに覚えておく）。日本語の名前は Shift_JIS（ゲストのコードページ）に変える。

### ゲストとホストのつなぎ方

TSR が速く、確実にホストと話せる道がいる。

- COM ポート：Windows 3.1 の 386 エンハンスドモードは COM ポートを仮想化していて、TSR が直接触ると「デバイスの競合」になる。
  COM1 はエージェントも使う。
- ネットワーク（NE2000）：DOS の TCP/IP が要り、重い。
- **QEMU に小さな ISA の装置を足す**（`virarth-rpc`、Virarth の QEMU のパッチ）。I/O ポートを 4 つ（`0x5F0`〜`0x5F3`、
  ほかの装置と重ならない場所）だけ持ち、ゲストが書いた要求をそのままホストに送り、返事をゲストに読ませる。
  ホスト側は chardev（`virarthctl start` の TCP）。Windows は知らない I/O ポートを横取りしないので、DOS 窓の中からでも使える。
  → これにする。

| ポート | 向き | 中身 |
|---|---|---|
| `0x5F0` | 書く | 命令：1 = 要求を送る、0 = 中身を捨てる |
| `0x5F1` | 読む | 状態：0 = 何もない、1 = ホストが処理中、2 = 返事がある、3 = ホストにつながっていない |
| `0x5F2` | 読み書き（16 ビット） | データ（`REP OUTSW` / `REP INSW` で要求と返事を流す） |
| `0x5F3` | 読む | 返事の長さ（2 回読んで下位・上位） |

- TSR は要求を書いて `0x5F0` に 1 を書き、状態が 2 になるまで `0x5F1` を読み続ける（ホストは同じ PC の別プロセスなので、
  ふつうは 1 ミリ秒もかからない）。割り込みも DMA も使わないので、DOS でも Windows の DOS 窓でも同じに動く。
- 1 回の要求と返事は 64KB まで。読み書きは 1 回に 32KB ずつ。

### TSR（VIRSF.EXE）

- 起動：`AUTOEXEC.BAT` から `C:\VIRARTH\VIRSF.EXE`（INSTALL.EXE が足す）。`CONFIG.SYS` に `LASTDRIVE=Z` が要る（INSTALL.EXE が足す）。
  空いている最後のドライブ文字を使い、`VIRSF /U` で外す。装置がない（Virarth でない QEMU、共有していない VM）ときは何もせずに終わる。
- 中身：INT 2Fh をつなぎ、DOS の CDS（ドライブの表）にネットワーク ドライブとして載せる。DOS から来る各操作
  （ファイルを開く・作る・読む・書く・閉じる・シーク、検索、削除、名前の変更、フォルダの作成・削除・移動、属性、空き容量）を、
  ほとんどそのままホストに送る。DOS の SFT（開いているファイルの表）は TSR が書き込む。
- 起動したときに、ホストの時刻も聞いて DOS の時計を合わせる（Windows を起動しなくても時刻が合う）。
- 常駐する大きさは 10KB くらいを目指す。Open Watcom の C とアセンブラ。
- 下敷き：**EtherDFS**（Mateusz Viste、MIT ライセンス。Open Watcom の C で書かれた DOS のリダイレクタで、イーサネットで
  ホストのサーバーと話す）。リダイレクタの部分を土台にして、通信の部分をこの I/O ポートに置き換える。
  リダイレクタは DOS の内部構造に細かく合わせる必要があり、動いている実装を土台にするほうが確実。

### ホスト（DosShareServer）

`virarthctl start` の中で、`SmbServer`（Windows 9x 用）と並べて動かす。共有するフォルダは同じ（`vm.json` の `Share`）。

- 要求ごとに、共有フォルダの中のファイルを操作する（共有フォルダの外には出られない。`SmbServer` と同じ確かめ方）。
- 開いているファイルはホスト側で番号を付けて持ち、TSR はその番号で読み書きする。VM が止まったら全部閉じる。
- 8.3 の名前の割り当て、Shift_JIS との変換、検索（`FINDFIRST`/`FINDNEXT`、ワイルドカードは DOS の FCB 形式の 11 文字）をする。

## 3. INSTALL.EXE と Tools フロッピーの変更

- フロッピーに `VIRAGT16.EXE` と `VIRSF.EXE` を足す。
- INSTALL：`C:\VIRARTH` にコピー、`AUTOEXEC.BAT` に `C:\VIRARTH\VIRSF.EXE`、`CONFIG.SYS` に `LASTDRIVE=Z`
  （もっと小さい LASTDRIVE があれば書き換える）、`WIN.INI` の `load=` に `C:\VIRARTH\VIRAGT16.EXE`。`/U` で元に戻す。

## 4. Virarth の変更

- QEMU：`virarth-rpc` 装置のパッチ（`hw/misc/virarth-rpc.c`）。win31 のプリセットで、共有フォルダがあるときに付ける。
- `AgentBridge`：Win16 エージェントの `BYE` のあと、電源を切る。
- `DosShareServer`（新しい）。
- GUI の共有フォルダの設定は、win31 でも使えるようにする（今は Windows 9x 向けの説明）。

## 5. 確かめ方

QMP でキーを送り画面を撮る道具（`vmctl.py`）で、win31 の VM を外から操作して確かめる。

- 共有フォルダ：`DIR`、`COPY` で行き来（大きなファイル、日本語の名前、長い名前）、`MD`・`RD`・`DEL`・`REN`、`XCOPY /S`、
  ファイルマネージャーから。ホストで変えたものがすぐ見えること。共有フォルダの外に出られないこと。
- エージェント：ホストでコピーした日本語の文字列がメモ帳に貼れること、その逆、`virarthctl shutdown` で Windows が終わり VM が止まること、
  時刻が合うこと。
- 速さ：共有フォルダへの 20MB のコピー。

## 6. 順番

1. Win16 エージェント（小さく、すぐ役に立つ）
2. QEMU の `virarth-rpc` 装置と `DosShareServer`
3. `VIRSF.EXE`
4. INSTALL.EXE と Tools フロッピー、README
