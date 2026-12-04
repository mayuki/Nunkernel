# Nunkernel の構成と設計判断

初期試作 (設計書「unkernel.NET — ピュア .NET 版 unkernel 設計・実装計画」の M0〜M4) の実装をまとめる。
設計書からの変更点と、その理由を中心に記録する。

## 全体の流れ

```text
unkernel.wasm (npm パッケージの dist/unkernel.wasm)
  │  WasmModule.Parse              … セクション・名前・カスタムセクションの読み込み
  ▼
WasmCompiler.Compile               … 全関数を Reflection.Emit で CIL に変換 (約 2.6 秒)
  │
  ▼
WasmInstance.Instantiate           … ホストが確保したメモリー、インポート、テーブル、データを設定
  │
  ▼
KernelHost                         … _start を専用スレッドで実行。WASI と unkernel のインポートを C# で提供
  │                                   wasm_switch_to ごとにタスク用スレッドを起こして待機
  ▼
LinuxMachine / Nunkernel.Cli       … ライフサイクル、コンソール入出力
```

## 上流成果物

`upstream/manifest.json` に npm パッケージ `unkernel@0.3.0-261202-b033dc7` (上流コミット `b033dc7`) と SHA-256 を固定した。
使用するのは `dist/unkernel.wasm` で、UP 版の `vmlinux32.wasm` (32 ビットのメモリーとテーブル、コード中のポインターは i64) に
以下のカスタムセクションを加えたもの。

| カスタムセクション | 内容 |
|---|---|
| `unkernel.initrd` | base initramfs (BusyBox) |
| `unkernel.cmdline` | カーネルのコマンドライン |
| `unkernel.datadisk` | データディスクのテンプレート (未使用) |
| `unkernel.kernel.smp.kwpatch` | SMP 版の差分 (未使用) |

`Nunkernel.Tools.Inspect` の結果: 定義関数 15,328、インポート 83 関数 + メモリー、型 368、テーブル 8,615 要素、コード 7.0 MB。
使われている命令は MVP、sign-ext、非トラップ型の浮動小数点→整数変換、bulk memory (`memory.copy` / `memory.fill`) で、
SIMD・atomics・関数の複数戻り値・型インデックスのブロック型は使われていない (`target_features` には multivalue や reference-types が
宣言されているが、実際の命令列には現れない)。最大の関数は kwemu の `.La64.jit.emit.emitOp` (116 KB)、`.La64.decode.exec` (61 KB)、`kw_run` (35 KB)。

## Wasm→CIL コンパイラー (設計書からの変更点)

設計書は WACS を第一候補としていたが (採用は未確定と明記)、初期試作では Reflection.Emit による専用の変換器を実装した。

理由:

- タスクごとのスレッドでタスク切り替えを実現するには、**同じインスタンスに複数のスレッドから交互に呼び出しが入り、
  中断中の呼び出しフレームが保持される**ことが前提になる。Wasm の関数を静的メソッドに、Wasm の呼び出しを CLR の呼び出しに
  そのまま対応させれば、Wasm のフレームは CLR のスタックフレームそのものになり、この前提が構成上成り立つ。
  エンジン内部の実行スタックやコンテキストの扱いを検証・改修する必要がない。
- カーネルが使う命令は上記のとおり限られており、変換器は小さく保てる。
- 外部依存がなく、性能上重要な部分 (メモリーアクセスの境界検査、間接呼び出し) の生成コードを直接調整できる。

WACS など既存の変換器との比較評価は行っていない。性能やメンテナンス性で問題が出た場合の比較候補として残す。

### 生成するコード

- `Wasm.State` クラス: 静的フィールドにリニアメモリーのポインター (`byte*`)、サイズ、境界 (`MemLimit1/2/4/8` = サイズ − アクセス幅)、
  グローバル (`G{n}`)、関数テーブル (`nint[]` の関数ポインターと `int[]` の正規化型 ID)、パッシブデータ、インポートのデリゲート (`I{n}`)。
  静的フィールドを使うため、1 つの生成アセンブリーが 1 つのインスタンスに対応する (マシンごとに変換し直す)。
- `Wasm.F{n}` クラス: Wasm 関数を 2,048 個ずつ静的メソッドとして格納。名前セクションの名前をメソッド名にするので、スタックトレースにカーネルの関数名が出る。
- Wasm のオペランドスタックは CIL の評価スタックにそのまま対応させる。分岐で余分な値を捨てる場合だけ、残す値を一時ローカルに退避する。
- メモリーアクセス: `ea = (ulong)(uint)addr + offset` を `MemLimitN` と比較し、範囲外ならトラップ。ラップアラウンドは起きない。
- `call_indirect`: テーブルの型 ID を比較してから関数ポインターを `calli` で呼ぶ。構造的に同じ関数型は同じ ID にする。
- 整数の除算・剰余は CIL の `div`/`rem` を使い、ゼロ除算・オーバーフローの CLR 例外をトラップとして扱う (`rem_s` の INT_MIN % −1 は 0 を返すよう特別扱い)。
  浮動小数点の min/max/nearest/trunc、u64→f32 変換 (二重丸めを避ける) などは `WasmOps` のヘルパーで Wasm の意味に合わせる。
- `br` 以降などの到達不能コードは生成しない (スタック型が多相になる部分を検証せずに飛ばす)。
- `memory.grow` は 0 ページの場合だけ成功する。上流のホストもメモリーを固定サイズで与える。

### 既知の問題: 巨大な関数の JIT

CoreCLR の JIT は、IL が大きすぎる・基本ブロックやローカルが多すぎるメソッドを、製品版ランタイムでは最適化せず MinOpts でコンパイルする
(リテール版では設定で変更できない)。kwemu の命令実行ループ `kw_run` (IL 107 KB) と命令デコード `.La64.decode.exec` (IL 172 KB) が
これに該当し、ゲストのユーザー空間の実行速度の主なボトルネックになっている。

## タスク切り替え

上流は JSPI で Linux のタスクごとに Wasm のスタックを中断・再開する。Nunkernel は設計書 7.2 の方式どおり、タスクごとに CLR スレッドを割り当てる (`TaskSwitcher`)。

- `wasm_switch_to(prev, next, isNew, prevDead)`: `prev` を待機状態に登録してから `next` を起こし、自分は待機する。
  `isNew` なら新しいスレッドで `ret_from_fork(prev, next)` を実行する。再開されたときは、切り替えてきたタスクを返す。
- 実行権は常に 1 本のスレッドだけが持つ (UP カーネルのモデル)。実行権を渡すときに待機・起床するので、メモリーの可視性も保たれる。
- 終了したタスク (`prevDead`) や、停止したマシンの待機中タスクは `StackDroppedException` で CLR のスタックだけを巻き戻す
  (上流の STACK_DROPPED に相当)。生成コードには try/finally が無いので、カーネルのコードは実行されない。
- 同じタスク ID が新しいスタックで再開される場合 (`isNew` で既に待機中) は、古いスタックを破棄する。
- タスク用スレッドのスタックは 16 MiB を予約する (`_start` 用は 64 MiB)。

起動して電源を切るまでに、約 70 本のタスクスレッドと 500〜700 回程度の切り替えが発生する。

## ホスト (Nunkernel.Host)

### WASI

上流の `wasi.ts` を移植した最小限の実装 (`WasiHost`)。

- 引数 `["vmlinux", cmdline]`、ファイル `initrd` を読み取り専用のプリオープンディレクトリーで渡す。
- `fd_write` の 1 はコンソール出力。2 は直近の 4 KiB を保持し、パニック時の終了理由に使う。
- `clock_time_get` (realtime は `DateTime.UtcNow`、monotonic は `Stopwatch`)、`random_get` (`RandomNumberGenerator`)、
  `poll_oneoff` (クロックの待機。保留中の IRQ があれば待たずに戻る)、`sched_yield`、`proc_exit`。
- `proc_exit(253)` はカーネルパニック。

### unkernel のインポート

| インポート | 実装 |
|---|---|
| `wasm_switch_to` | `TaskSwitcher.SwitchTo` |
| `wasm_driver_console_size` | 端末の大きさ (行 << 16 \| 列) |
| `wasm_dump_stacktrace` | CLR のスタックトレース (生成メソッド名 = カーネルの関数名) |
| `wasm_snapshot_point` | スナップショット未対応のため 0 を返す |
| `kw_host_jit_caps` / `kw_host_jit_compile` / `kw_host_jit_free` | ゲスト JIT 無効 (0 / −1 / 何もしない)。kwemu はインタープリターで動く |
| `wasm_driver_*_init` | デバイス無し (`-ENODEV`) |
| `block_info`、`net_init` など | デバイス無しの応答 |
| その他 | 呼ばれたらトラップするスタブ (起動時には呼ばれない) |

### IRQ とコンソール入力

カーネルは `wasm_host_irqs` のアドレスにある 32 ビットのワードで保留中の IRQ を受け取る (console=1、net=2、block=3、sync=4)。
UP カーネルはこのワードを非アトミックに読み書きするので、ホストのスレッドから直接書き込むと更新が失われうる。
そこでホスト側の保留ビットを別に持ち、カーネルのスレッドがホストに入ったとき (`clock_time_get`、`sched_yield`、`poll_oneoff`) に
ワードへ反映する。入力が来たときは待機中の `poll_oneoff` を `AutoResetEvent` で起こす。

コンソール入力はバイト列のキューで、ゲストの tty がエコーと行編集を行う。CLI の対話モードはキーを端末のエスケープシーケンスに変換して送る
(Enter は `\r`、Backspace は `0x7f`、矢印キーは `ESC [ A` など)。

### 終了

| 終了の種類 | 終了コード | 契機 |
|---|---|---|
| 電源オフ / 停止 / 再起動 | 0 / 1 / 2 | カーネルの `proc_exit` |
| パニック | 253 | `proc_exit(253)` |
| トラップ | 254 | 生成コード内のトラップ・例外 |
| ホストのエラー | 255 | 未知のタスクへの切り替え、`_start` や `ret_from_fork` からの復帰など |
| 停止要求 | (CLI は 0) | `LinuxMachine.StopAsync` / Ctrl-] |

停止後もタスクのスレッドがすぐに止まるとは限らない (次にホストを呼んだ時点で巻き戻る) ため、リニアメモリーはプロセス終了まで解放しない。

## 公開 API

設計書 9.1 のライフサイクル (`Created → Starting → Running → Stopping → Stopped`、異常時 `Faulted`) で `LinuxMachine` を実装した。

- `LinuxMachine.Create(options)` → `StartAsync()` (変換と起動。カーネルが動き始めた時点で完了) → `Completion` (終了結果)。
- コンソール: `SendConsoleInput`、`ConsoleText`、`WaitForConsoleOutputAsync(text, timeout)`、`SkipConsoleOutput`、`ResizeConsole`。
- 停止済みのマシンの再起動はできない。新しいインスタンスを作る。

設計書との違い: `StartAsync` の完了はゲストの準備完了 (シェルの起動) ではなくカーネルの起動開始とした。ゲスト側の準備完了を知る仕組み
(上流のゲストエージェント) が無いため、利用者がプロンプトなどの出力を待つ。`ExecuteAsync` も同じ理由で未実装。

## 検証

- `tests/Nunkernel.Runtime.Test`: C# で Wasm を組み立てる `WasmModuleBuilder` を使い、整数・浮動小数点の意味とトラップ、余分なオペランドを捨てる分岐、
  `br_table`、ブロック引数、到達不能コード、メモリーの境界検査、bulk memory、データセグメント、`call_indirect` の型検査、インポート、グローバル、
  start 関数、インスタンスの独立性を検証する。
- `tests/Nunkernel.Host.Test`: 複数タスクのラウンドロビンで同時に 1 タスクしか動かないこと、停止・再 fork でスタックが巻き戻ること、致命的エラーの扱い。
- `tests/Nunkernel.Test`: カーネルを起動し、`uname -a`、`cat /proc/meminfo`、`echo`、パイプと awk、Ctrl-C (`$?` = 130)、`poweroff` を確認する。
  `artifacts/unkernel.wasm` が無ければスキップする。

## 性能 (初期試作の時点)

4 コアの Linux x64 コンテナー、.NET 11 ランタイム、Release ビルドでの参考値。

| 項目 | Nunkernel | 上流 (Node.js 24) |
|---|---|---|
| カーネルの CIL 変換 | 約 2.6 秒 | — |
| カーネル起動から `/init` まで (カーネル内時刻) | 約 0.65〜0.8 秒 | 約 0.05 秒 |
| シェルの 20,000 回ループ (`while [ $i -lt 20000 ]; do i=$((i+1)); done`) | 約 6.8〜7.7 秒 | 2.4 秒 (`--no-jit`)、1.2 秒 (ゲスト JIT 有効) |

ゲストのユーザー空間は kwemu のインタープリターで動き、その中心のメソッドが上記の理由で最適化されないため、上流のゲスト JIT 無効時と比べても約 3 倍遅い。

## 今後の課題

性能:

- kwemu の巨大な関数を分割する (switch のケース単位でメソッドに切り出すなど) か、IL を小さくして JIT の最適化の対象に入れる。
- `PersistedAssemblyBuilder` で変換結果をアセンブリーとして保存し、crossgen2 (ReadyToRun) で事前コンパイルする。
  事前コンパイルでは JIT のサイズ制限による MinOpts が適用されない。起動時の変換 (2.6 秒) も省ける。
- ゲスト JIT (M6): kwemu が生成する Wasm モジュールを実行時に CIL へ変換し、カーネルのメモリーとテーブルを共有して実行する。

機能:

- ブロックデバイス (`unkernel.datadisk`、ディストリビューションのディスク)、vsock とコマンド実行 (M5)。
- 構造化されたコマンド実行 API (`ExecuteAsync`)、ゲストの準備完了の検出。
- SMP 版カーネル (共有メモリーと atomics)、memory64 版カーネル。
- スナップショット (`wasm_snapshot_point`)。
- Windows x64 / Arm64 での動作確認と CI。
