namespace Nunkernel.Test;

/// <summary>
/// A machine booted to the shell prompt. Compiling and booting takes seconds, so a test class shares one.
/// Tests are skipped when unkernel.wasm is missing (eng/fetch-unkernel was not run).
/// </summary>
public sealed class BootedMachine : IAsyncLifetime
{
    public const string Prompt = "~ # ";
    public static readonly TimeSpan BootTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    private LinuxMachine? _machine;

    public LinuxMachine Machine => _machine ?? throw new InvalidOperationException("the machine was not started");

    public static LinuxMachine CreateOrSkip(Func<LinuxMachineOptions, LinuxMachineOptions>? configure = null)
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "artifacts/unkernel.wasm was not found (run eng/fetch-unkernel.sh or eng/fetch-unkernel.ps1)");
        var options = new LinuxMachineOptions { KernelPath = kernel, MemoryMiB = 128 };
        return LinuxMachine.Create(configure?.Invoke(options) ?? options);
    }

    public static async Task WaitForShellAsync(LinuxMachine machine)
        => await machine.WaitForConsoleOutputAsync(Prompt, BootTimeout, TestContext.Current.CancellationToken);

    /// <summary>
    /// A script of several lines for the guest's shell. The lines of a raw string end as the source file's do, CR LF
    /// in a checkout that converts them (Git on Windows), and the shell takes a CR for part of the line: of a command's
    /// last argument, or of the word that should end a here-document.
    /// </summary>
    public static string Script(string lines) => lines.ReplaceLineEndings("\n");

    public async ValueTask InitializeAsync()
    {
        if (LinuxMachine.FindKernel() is null) return; // each test skips itself
        _machine = CreateOrSkip();
        await _machine.StartAsync(TestContext.Current.CancellationToken);
        await WaitForShellAsync(_machine);
    }

    /// <summary>
    /// Runs a command and returns its output. The end marker is split by quotes so that the echoed input does not match it.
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
