namespace Nunkernel.Test;

/// <summary>Commands work in the BusyBox shell (the M4 exit criteria of the design document).</summary>
public class ShellTests(BootedMachine booted) : IClassFixture<BootedMachine>
{
    [Fact]
    public void KernelBannerIsAvailable()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "artifacts/unkernel.wasm was not found");
        Assert.Equal(LinuxMachineState.Running, booted.Machine.State);
        Assert.StartsWith("Linux version 7.", booted.Machine.Banner);
        Assert.Contains("Run /init as init process", booted.Machine.ConsoleText);
    }

    [Fact]
    public async Task Uname()
    {
        string output = await booted.RunAsync("uname -a");
        Assert.Contains("Linux unkernel 7.", output);
        Assert.Contains("aarch64", output);
    }

    [Fact]
    public async Task ProcMeminfo()
    {
        string output = await booted.RunAsync("cat /proc/meminfo");
        Assert.Matches(@"MemTotal:\s+\d+ kB", output);
        Assert.Contains("MemFree:", output);
    }

    [Fact]
    public async Task Echo()
    {
        string output = await booted.RunAsync("echo hello from nunkernel");
        Assert.Contains("\nhello from nunkernel", output.Replace("\r", ""));
    }

    [Fact]
    public async Task PipesAndArithmetic()
    {
        string output = await booted.RunAsync("seq 1 100 | awk '{ s += $1 } END { print \"sum=\" s }'");
        Assert.Contains("sum=5050", output);
    }

    [Fact]
    public async Task CtrlCInterruptsAForegroundProcess()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "artifacts/unkernel.wasm was not found");
        var machine = booted.Machine;
        machine.SkipConsoleOutput();
        machine.SendConsoleInput("sleep 1000\r");
        await machine.WaitForConsoleOutputAsync("sleep 1000", BootedMachine.CommandTimeout, TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        machine.SendConsoleInput("\x03");
        await machine.WaitForConsoleOutputAsync(BootedMachine.Prompt, BootedMachine.CommandTimeout, TestContext.Current.CancellationToken);

        string output = await booted.RunAsync("echo status=$?");
        Assert.Contains("status=130", output); // 128 + SIGINT
    }
}
