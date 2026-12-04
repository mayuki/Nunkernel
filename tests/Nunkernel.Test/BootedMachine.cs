namespace Nunkernel.Test;

/// <summary>
/// 起動してシェルのプロンプトまで進んだマシン。カーネルの変換と起動には数秒かかるので、テストクラスで共有する。
/// unkernel.wasm が無い環境 (eng/fetch-unkernel を実行していない) ではテストをスキップする。
/// </summary>
public sealed class BootedMachine : IAsyncLifetime
{
    public const string Prompt = "~ # ";
    public static readonly TimeSpan BootTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    private LinuxMachine? _machine;

    public LinuxMachine Machine => _machine ?? throw new InvalidOperationException("the machine was not started");

    public static LinuxMachine CreateOrSkip()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "artifacts/unkernel.wasm was not found (run eng/fetch-unkernel.sh or eng/fetch-unkernel.ps1)");
        return LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernel, MemoryMiB = 128 });
    }

    public static async Task WaitForShellAsync(LinuxMachine machine)
        => await machine.WaitForConsoleOutputAsync(Prompt, BootTimeout, TestContext.Current.CancellationToken);

    public async ValueTask InitializeAsync()
    {
        if (LinuxMachine.FindKernel() is null) return; // 各テストでスキップする
        _machine = CreateOrSkip();
        await _machine.StartAsync(TestContext.Current.CancellationToken);
        await WaitForShellAsync(_machine);
    }

    /// <summary>
    /// コマンドを実行して出力を返す。終わりの目印は入力のエコーと区別できるように引用符で分割して書く。
    /// </summary>
    public async Task<string> RunAsync(string command)
    {
        Assert.SkipWhen(_machine is null, "artifacts/unkernel.wasm was not found");
        Machine.SkipConsoleOutput();
        Machine.SendConsoleInput($"{command}; echo __DO\"\"NE__\r");
        string output = await Machine.WaitForConsoleOutputAsync("__DONE__", CommandTimeout, TestContext.Current.CancellationToken);
        await Machine.WaitForConsoleOutputAsync(Prompt, CommandTimeout, TestContext.Current.CancellationToken);
        return output;
    }

    public async ValueTask DisposeAsync()
    {
        if (_machine is not null) await _machine.DisposeAsync();
    }
}
