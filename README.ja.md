# Virarth（バーチャラーズ）

[English](README.md) | 日本語

**Virarth Beta 2.0「Critical Soaring」**（Virarth Tools B 2.0）

古い Windows（3.1 / 95 / 98 / Me / NT 4.0 / 2000 / XP）専用の仮想マシン ソフト。QEMU を使い、OS ごとに
「Windows に付属のドライバで動く」ハードウェアをプリセットにしてある。VMware Workstation のような GUI で、作成から操作までできる。

- [KNOWN_ISSUES.md](KNOWN_ISSUES.md)：分かっている問題と回り道
- [TECHNICAL.md](TECHNICAL.md)：しくみ・設定・コマンドライン・ビルドなどの技術情報（ソースのほうにだけあり、配布版には入っていない）

## 動かすのに要るもの

- Windows 10（1903 以降）/ 11 の 64 ビット版
- .NET 9 デスクトップ ランタイム
- NT 4.0 / 2000 / XP を速く動かすなら、Windows の機能「Windows ハイパーバイザー プラットフォーム」（WHPX）
- ゲストの Windows のインストール メディアとプロダクト キー（自分で用意する）

## はじめかた

1. `Virarth.exe` を起動し、「ファイル」→「新しい仮想マシン」でプリセットを選んで作る
2. 「仮想マシン」→「CD に ISO を入れる」で Windows の CD を入れ、「CD から起動」でインストールする
   （Windows 3.1 は MS-DOS のフロッピーから）
3. 終わったら「Virarth Tools をインストール」

## プリセット

| プリセット | OS | CPU | メモリ |
|---|---|---|---|
| win31 | Windows 3.1（MS-DOS） | 486 | 16MB |
| win95 | Windows 95 | Pentium MMX | 64MB |
| win98 | Windows 98 SE | Pentium II | 256MB |
| winme | Windows Me | Pentium III | 256MB |
| nt4 | Windows NT 4.0 | Pentium II | 128MB |
| win2000 | Windows 2000 | Pentium III | 256MB |
| winxp | Windows XP（試験的） | Core 2 Duo（1 コア） | 2GB |

CPU の種類と速さ（今の PC の速さ／その時代の速さ）、メモリ、ディスク、デバイスは後から変えられる。

## できること

- **Virarth Tools**：マウス統合、クリップボードの共有、時計合わせ、シャットダウン、共有フォルダ、画面の大きさ合わせ、
  画面ドライバ。MS-DOS / Windows 3.1 用もある。
- **スタンバイ**：VM の状態を保存して止め、次の起動でそのまま続ける（ゲストの「スタンバイ」からも）。
- **スナップショット**（ディスク）。
- **デバイス**：ハードディスク（IDE・SCSI）、CD/DVD 2 台（BIN/CUE と CD の音楽も）、フロッピー 2 台、ネットワーク、
  サウンド（Sound Blaster 16・AC97）、ゲーム コントローラー、プリンタ。画面の右下のデバイス バーから入れ替えられる。
- **プリンタ**：PostScript（カラー）・ドット（ESC/P）・テキストのプリンタとして見え、印刷したものは自動で PDF になる。
- **全画面**：ゲストの解像度をモニターに合わせる。合わせられない画面は整数倍に拡大する。
- **3D パススルー**（Glide・OpenGL、試験的）。
- **コマンドライン**：`virarthctl.exe` で GUI と同じ操作ができる（スクリプト・自動化向け）。
- 他のエミュレータのディスク（VMware・VirtualBox・Hyper-V など）を取り込める（`virarthctl convert`）。

## ライセンス

Virarth は **GPL-2.0-or-later**（[LICENSE](LICENSE)）。同梱している他のソフトウェアはそれぞれのライセンスに従う
（[THIRD_PARTY.md](THIRD_PARTY.md)）。Windows や Microsoft のファイルは一切同梱しない。
