using System.Diagnostics;
using System.Text;
using Nunkernel.Host;

// Nunkernel CLI: unkernel の Linux カーネル (Wasm) を CIL に変換して起動し、コンソールをつなぐ。
var opts = CliOptions.Parse(args);
if (opts is null) return 2;

string? kernelPath = opts.KernelPath ?? FindDefaultKernel();
if (kernelPath is null || !File.Exists(kernelPath))
{
    Console.Error.WriteLine("[host] kernel not found: pass --kernel PATH (unkernel.wasm or vmlinux32.wasm)");
    return 2;
}

var stdout = Console.OpenStandardOutput();
var stdoutLock = new Lock();
byte[]? initrd = opts.Initrd switch
{
    null => null,
    "none" => [],
    var path => File.ReadAllBytes(path),
};

(int, int)? consoleSize = null;
try
{
    if (!Console.IsOutputRedirected) consoleSize = (Console.WindowWidth, Console.WindowHeight);
}
catch (IOException) { }

var sw = Stopwatch.StartNew();
using var kernel = KernelHost.Load(kernelPath, new KernelOptions
{
    MemoryMiB = opts.MemoryMiB,
    CommandLine = opts.Append,
    Initrd = initrd,
    ConsoleSize = consoleSize,
    ConsoleOutput = data =>
    {
        lock (stdoutLock)
        {
            stdout.Write(data);
            stdout.Flush();
        }
    },
    Log = msg => Console.Error.WriteLine(msg),
});

Task<ExitResult> exited;
try
{
    exited = kernel.StartAsync();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[host] boot failed: {ex.Message}");
    if (opts.Verbose) Console.Error.WriteLine(ex);
    return ExitResult.CodeFatal;
}

if (opts.Verbose && kernel.Timings is { } t)
{
    Console.Error.WriteLine($"[host] {kernel.Banner}");
    Console.Error.WriteLine($"[host] parse {t.Parse.TotalMilliseconds:F0} ms, compile {t.Compile.TotalMilliseconds:F0} ms, instantiate {t.Instantiate.TotalMilliseconds:F0} ms");
}

using var cts = new CancellationTokenSource();
bool interactive = opts.Input is null && !Console.IsInputRedirected;
ConsoleMode? rawMode = null;
Task inputTask;
if (opts.Input is not null)
{
    inputTask = Task.Run(() => ScriptInput.RunAsync(kernel, opts.Input, cts.Token));
}
else if (interactive)
{
    rawMode = ConsoleMode.Enter();
    inputTask = Task.Factory.StartNew(() =>
    {
        try { InteractiveInput.Run(kernel, cts.Token); }
        catch (Exception ex) { Console.Error.WriteLine($"[host] console input failed: {ex}"); }
    }, TaskCreationOptions.LongRunning);
}
else
{
    inputTask = Task.Run(() => PipeInput.RunAsync(kernel, cts.Token));
}

Task finished = opts.TimeoutSeconds > 0
    ? await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(opts.TimeoutSeconds)))
    : await Task.WhenAny(exited);

cts.Cancel();
rawMode?.Dispose();

int code;
if (finished != exited)
{
    Console.Error.WriteLine($"\n[host] timeout after {opts.TimeoutSeconds} s");
    kernel.Stop("timeout");
    code = 124;
}
else
{
    var result = await exited;
    if (result.Kind != ExitKind.Halt || opts.Verbose)
        Console.Error.WriteLine($"\n[host] kernel exited: {result.Reason} (code {result.Code})");
    code = result.Kind == ExitKind.Stopped ? 0 : result.Code;
}

if (opts.Verbose)
    Console.Error.WriteLine($"[host] {sw.Elapsed.TotalSeconds:F2} s, {kernel.TaskSwitches} task switches, {kernel.TaskThreads} task threads, {kernel.Idles} idles");
return code;

static string? FindDefaultKernel()
{
    foreach (var baseDir in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
    {
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "artifacts", "unkernel.wasm");
            if (File.Exists(candidate)) return candidate;
        }
    }
    return null;
}

internal sealed record CliOptions
{
    public string? KernelPath { get; init; }
    public int MemoryMiB { get; init; } = 256;
    public string? Append { get; init; }
    public string? Initrd { get; init; }
    public string? Input { get; init; }
    public double TimeoutSeconds { get; init; }
    public bool Verbose { get; init; }

    public const string Usage = """
        usage: Nunkernel.Cli [options]
          --kernel PATH      unkernel.wasm (bundle) or vmlinux32.wasm (default: artifacts/unkernel.wasm)
          --mem MiB          guest memory (default 256)
          --append "ARGS"    kernel command line (default: the bundled one)
          --initrd FILE|none initramfs (default: the bundled one)
          --input "TEXT"     type TEXT into the console (\n = Enter, ^C = Ctrl-C, {N} = wait N seconds)
          --timeout SECONDS  stop after SECONDS (exit code 124)
          -v, --verbose      timings and statistics
        Interactive when stdin is a terminal; Ctrl-] quits.
        Exit codes: 0 power off, 1 halt, 2 restart, 124 timeout, 253 panic, 254 trap, 255 fatal.
        """;

    public static CliOptions? Parse(string[] args)
    {
        var o = new CliOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            try
            {
                o = args[i] switch
                {
                    "--kernel" => o with { KernelPath = Next() },
                    "--mem" => o with { MemoryMiB = int.Parse(Next()) },
                    "--append" => o with { Append = Next() },
                    "--initrd" => o with { Initrd = Next() },
                    "--input" => o with { Input = Next() },
                    "--timeout" => o with { TimeoutSeconds = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                    "-v" or "--verbose" => o with { Verbose = true },
                    "-h" or "--help" => throw new OperationCanceledException(),
                    var a => throw new ArgumentException($"unknown option {a}"),
                };
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine(Usage);
                return null;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine(Usage);
                return null;
            }
        }
        return o;
    }
}

/// <summary>--input のスクリプト: \n は Enter、^C は Ctrl-C、{N} は N 秒待機。</summary>
internal static class ScriptInput
{
    public static async Task RunAsync(KernelHost kernel, string script, CancellationToken ct)
    {
        var text = new StringBuilder();
        for (int i = 0; i < script.Length && !ct.IsCancellationRequested; i++)
        {
            char c = script[i];
            if (c == '\\' && i + 1 < script.Length)
            {
                char e = script[++i];
                text.Append(e switch { 'n' => '\r', 'r' => '\r', 't' => '\t', 'e' => '\x1b', '\\' => '\\', _ => e });
            }
            else if (c == '^' && i + 1 < script.Length && char.IsAsciiLetterUpper(script[i + 1]))
            {
                text.Append((char)(script[++i] - '@'));
            }
            else if (c == '{' && script.IndexOf('}', i) is int end and > 0
                && double.TryParse(script.AsSpan(i + 1, end - i - 1), System.Globalization.CultureInfo.InvariantCulture, out double seconds))
            {
                Flush();
                await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
                i = end;
            }
            else
            {
                text.Append(c);
            }
        }
        Flush();

        void Flush()
        {
            if (text.Length == 0) return;
            kernel.SendInput(text.ToString());
            text.Clear();
        }
    }
}

/// <summary>パイプされた標準入力をそのままコンソール入力にする。</summary>
internal static class PipeInput
{
    public static async Task RunAsync(KernelHost kernel, CancellationToken ct)
    {
        using var stdin = Console.OpenStandardInput();
        var buf = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            int n = await stdin.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;
            kernel.SendInput(buf.AsSpan(0, n));
        }
    }
}

/// <summary>端末からのキー入力をバイト列に変換して送る (ゲスト側の tty がエコーと行編集を行う)。</summary>
internal static class InteractiveInput
{
    public static void Run(KernelHost kernel, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!Console.KeyAvailable)
            {
                Thread.Sleep(5);
                continue;
            }
            var key = Console.ReadKey(intercept: true);
            var bytes = Translate(key);
            if (bytes is [0x1d])
            {
                Console.Error.WriteLine("\n[host] Ctrl-] pressed, exiting");
                kernel.Stop("Ctrl-]");
                return;
            }
            if (bytes.Length > 0) kernel.SendInput(bytes);
        }
    }

    private static byte[] Translate(ConsoleKeyInfo key)
    {
        string? seq = key.Key switch
        {
            ConsoleKey.UpArrow => "\x1b[A",
            ConsoleKey.DownArrow => "\x1b[B",
            ConsoleKey.RightArrow => "\x1b[C",
            ConsoleKey.LeftArrow => "\x1b[D",
            ConsoleKey.Home => "\x1b[H",
            ConsoleKey.End => "\x1b[F",
            ConsoleKey.Delete => "\x1b[3~",
            ConsoleKey.PageUp => "\x1b[5~",
            ConsoleKey.PageDown => "\x1b[6~",
            ConsoleKey.Insert => "\x1b[2~",
            ConsoleKey.Backspace => "\x7f",
            ConsoleKey.Enter => "\r",
            ConsoleKey.Escape => "\x1b",
            ConsoleKey.Tab => "\t",
            _ => null,
        };
        if (seq is not null) return Encoding.UTF8.GetBytes(seq);
        if (key.KeyChar != '\0') return Encoding.UTF8.GetBytes(key.KeyChar.ToString());
        if (!key.Modifiers.HasFlag(ConsoleModifiers.Control)) return [];
        // Unix の端末では 0x00 と 0x1c-0x1f が Ctrl+2/4-7 として、Windows では Ctrl+記号キーとして報告される。
        return key.Key switch
        {
            >= ConsoleKey.A and <= ConsoleKey.Z => [(byte)(key.Key - ConsoleKey.A + 1)],
            ConsoleKey.D2 or ConsoleKey.Spacebar => [0x00],
            ConsoleKey.D4 or ConsoleKey.Oem5 => [0x1c],
            ConsoleKey.D5 or ConsoleKey.Oem6 => [0x1d],
            ConsoleKey.D6 => [0x1e],
            ConsoleKey.D7 or ConsoleKey.OemMinus => [0x1f],
            ConsoleKey.Oem4 => [0x1b],
            _ => [],
        };
    }
}

/// <summary>対話モードの間、Ctrl-C をゲストに渡す。</summary>
internal sealed class ConsoleMode : IDisposable
{
    private readonly bool _treatControlC;

    private ConsoleMode()
    {
        _treatControlC = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
    }

    public static ConsoleMode Enter() => new();

    public void Dispose() => Console.TreatControlCAsInput = _treatControlC;
}
