# Nunkernel

[unkernel](https://github.com/pithings/unkernel) の Linux カーネル (WebAssembly) を CIL に変換し、.NET (CoreCLR) の上で動かすプロジェクトです。
上流の JavaScript ホストを C# で書き直し、Node.js・Wasmtime・ネイティブ DLL を使わずに管理コードだけで Linux を起動します。

```text
$ dotnet run --project src/Nunkernel.Cli -c Release
[    0.000000] Linux version 7.3.4+ (unkernel@unkernel) (Ubuntu clang version 22.1.8 ...
[    0.000000] random: crng init done
...
[    0.648435] Run /init as init process
unkernel base shell (base-6db7b6735e907f23): no distro image (no disk labelled kwroot)
base ~ # uname -a
Linux unkernel 7.3.4+ #c7a405545d92 Tue Dec  1 05:18:16 UTC 2026 aarch64 Linux
```

ゲストのユーザー空間は aarch64 の BusyBox で、カーネルに組み込まれた kwemu (aarch64 ユーザーモードエミュレーター) が実行します。

## 状態

初期試作 (設計書の M0〜M4) の範囲が動いています。

- カーネル全体 (15,328 関数、コード 7 MB) を起動時に CIL へ変換して実行 (約 2.6 秒)
- BusyBox のシェルまで起動し、`uname`、`cat /proc/meminfo`、`echo`、パイプ、Ctrl-C、`poweroff` が動作
- 対話モード (端末のキー入力をゲストの tty へ) とスクリプト入力・パイプ入力
- 公開 API `LinuxMachine` (起動・停止・コンソール入出力・出力待ち)

未対応: ブロックデバイス・ネットワーク・vsock (M5)、kwemu のゲスト JIT (M6)、SMP、memory64 版カーネル。
詳しくは [docs/architecture.md](docs/architecture.md) を参照してください。

## 必要なもの

- .NET 10 SDK 以降
- unkernel のカーネル (`unkernel.wasm`)。ライセンス (GPL-2.0) の都合でリポジトリーには含めず、取得スクリプトで npm パッケージから取り出します。

```bash
eng/fetch-unkernel.sh
```

```powershell
eng/fetch-unkernel.ps1
```

`upstream/manifest.json` に固定したバージョンを取得し、SHA-256 を検証して `artifacts/unkernel.wasm` に置きます。

## 使い方

```bash
dotnet run --project src/Nunkernel.Cli -c Release
```

端末から起動すると対話モードになります。`Ctrl-]` で終了します (`Ctrl-C` はゲストに送られます)。

| オプション | 説明 |
|---|---|
| `--kernel PATH` | カーネル (`unkernel.wasm` または `vmlinux32.wasm`)。既定は `artifacts/unkernel.wasm` |
| `--mem MiB` | ゲストのメモリー (既定 256) |
| `--append "ARGS"` | カーネルのコマンドライン (既定はバンドルのもの) |
| `--initrd FILE\|none` | initramfs (既定はバンドルのもの) |
| `--input "TEXT"` | コンソールに入力する文字列。`\n` は Enter、`^C` は Ctrl-C、`{N}` は N 秒待機 |
| `--timeout SECONDS` | 指定時間で停止 (終了コード 124) |
| `-v`, `--verbose` | 時間の内訳と統計 |

```bash
dotnet run --project src/Nunkernel.Cli -c Release -- --input '{2}uname -a\ncat /proc/meminfo | head -3\npoweroff\n' --timeout 60
```

終了コードは上流の CLI と同じです: 0 電源オフ、1 停止、2 再起動、124 タイムアウト、253 パニック、254 トラップ、255 ホストのエラー。

### ライブラリーとして使う

```csharp
using Nunkernel;

await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    KernelPath = "artifacts/unkernel.wasm",
    MemoryMiB = 256,
});

await machine.StartAsync();
await machine.WaitForConsoleOutputAsync("~ # ", TimeSpan.FromMinutes(1));

machine.SendConsoleInput("uname -a\r");
string output = await machine.WaitForConsoleOutputAsync("~ # ", TimeSpan.FromSeconds(30));
Console.WriteLine(output);

await machine.StopAsync();
```

`WaitForConsoleOutputAsync` は読み取り位置以降の出力に文字列が現れるまで待ち、そこまでの出力を返します (expect 風の自動操作用)。
終了コード付きの構造化されたコマンド実行 (設計書の `ExecuteAsync`) は、上流のゲスト側コマンド実行サービスの移植が必要なため未実装です。

## プロジェクト構成

| プロジェクト | 内容 |
|---|---|
| `src/Nunkernel.Runtime` | Wasm のパーサー、Wasm→CIL コンパイラー (Reflection.Emit)、リニアメモリー、インスタンス化 |
| `src/Nunkernel.Host` | カーネルのホスト: WASI、unkernel インポート、タスク切り替え、IRQ、コンソール |
| `src/Nunkernel` | 公開 API (`LinuxMachine`) |
| `src/Nunkernel.Cli` | コンソールで起動する CLI |
| `src/Nunkernel.Tools.Inspect` | Wasm のインポート・エクスポート・命令の統計を JSON で出力する調査ツール |
| `tests/Nunkernel.Runtime.Test` | コンパイラーの単体テスト (Wasm を C# で組み立てて検証) |
| `tests/Nunkernel.Host.Test` | タスク切り替えの単体テスト |
| `tests/Nunkernel.Test` | カーネルを起動してシェルでコマンドを実行する統合テスト (カーネルが無ければスキップ) |
| `upstream/manifest.json` | 使用する上流成果物のバージョンとハッシュ |
| `eng/` | 上流成果物の取得スクリプト |

## テスト

```bash
dotnet test
```

テストは Microsoft.Testing.Platform (xUnit v3) で動きます (`global.json` で指定)。

## ライセンス

上流の unkernel (Linux カーネルを含む) は GPL-2.0 です。Wasm から CIL へ機械的に変換したものも元のライセンスから独立するとは考えません。
このリポジトリーはカーネルのバイナリーや変換結果を含まず、実行時に利用者が取得したカーネルを変換します。
変換済みカーネルを配布する場合のライセンスの扱いは配布前に別途検討が必要です。
