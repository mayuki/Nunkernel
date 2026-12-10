namespace Nunkernel.Test;

public class LifecycleTests
{
    [Fact]
    public async Task PowerOffEndsTheMachine()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        var states = new List<LinuxMachineState>();
        machine.StateChanged += (_, s) => { lock (states) states.Add(s); };

        await machine.StartAsync(TestContext.Current.CancellationToken);
        await BootedMachine.WaitForShellAsync(machine);
        machine.SendConsoleInput("poweroff\r");
        var result = await machine.Completion.WaitAsync(BootedMachine.BootTimeout, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.Code);
        Assert.Equal(Host.ExitKind.Halt, result.Kind);
        Assert.Equal(LinuxMachineState.Stopped, machine.State);
        Assert.Contains("reboot: Power down", machine.ConsoleText);
        lock (states) Assert.Equal([LinuxMachineState.Starting, LinuxMachineState.Running, LinuxMachineState.Stopped], states);
    }

    [Fact]
    public async Task StopAsyncStopsARunningMachine()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        await machine.StartAsync(TestContext.Current.CancellationToken);
        await BootedMachine.WaitForShellAsync(machine);

        var result = await machine.StopAsync();
        Assert.Equal(Host.ExitKind.Stopped, result.Kind);
        Assert.Equal(LinuxMachineState.Stopped, machine.State);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => machine.WaitForConsoleOutputAsync("never printed", TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => machine.StartAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// A disposed machine is taken apart (its memory freed), and its compiled kernel goes to the next machine of the
    /// process, which then does not load the kernel again (<see cref="LinuxMachine.KernelReuse"/>).
    /// </summary>
    [Fact]
    public async Task ADisposedMachineIsTakenApartAndTheNextOneTakesItsKernel()
    {
        SkipUnlessTheKernelAssemblyIsCurrent();
        var before = LinuxMachine.KernelReuse;
        for (int round = 1; round <= 2; round++)
        {
            var machine = BootedMachine.CreateOrSkip(o => o with { ExtraCommandLine = "kw.root=base" });
            await machine.StartAsync(TestContext.Current.CancellationToken);
            var result = await machine.ExecuteAsync("sh", ["-c", $"echo round {round}"], cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal($"round {round}\n", result.StandardOutput);
            Assert.False(machine.IsTornDown);
            await machine.DisposeAsync();
            Assert.True(machine.IsTornDown);
        }
        // The second machine took the first one's kernel, unless another test's machine took it first, which counts too
        Assert.True(LinuxMachine.KernelReuse.Reuses > before.Reuses, $"{before} -> {LinuxMachine.KernelReuse}");
    }

    /// <summary>
    /// A secondary CPU idles in the kernel itself, in a wait on a word of its own that may have no timeout: the
    /// tear-down finds and wakes it (on Linux) instead of keeping the machine's memory.
    /// </summary>
    [Fact]
    public async Task AnSmpMachineIsTakenApartWithItsIdleCpus()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "idle CPUs are woken on Linux; elsewhere their timers end the wait");
        var machine = BootedMachine.CreateOrSkip(o => o with { Cpus = 2, ExtraCommandLine = "kw.root=base" });
        await machine.StartAsync(TestContext.Current.CancellationToken);
        var result = await machine.ExecuteAsync("nproc", cancellationToken: TestContext.Current.CancellationToken);
        Assert.SkipWhen(result.StandardOutput.Trim() == "1", "the kernel file carries no SMP kernel");
        Assert.Equal("2", result.StandardOutput.Trim());
        await Task.Delay(500, TestContext.Current.CancellationToken); // CPU 1 goes idle
        await machine.DisposeAsync();
        Assert.True(machine.IsTornDown);
    }

    private static void SkipUnlessTheKernelAssemblyIsCurrent()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "unkernel.wasm was not found (the repository's kernel/unkernel.wasm)");
        var status = KernelAssembly.Check(Runtime.Wasm.WasmModule.Parse(File.ReadAllBytes(kernel)), KernelAssembly.GetPath(kernel));
        Assert.SkipWhen(status != KernelAssemblyStatus.Current, $"the saved kernel assembly is {status}: the kernel is compiled for each machine, and only loaded kernels are kept for the next one");
    }

    [Fact]
    public async Task StopBeforeStart()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        var result = await machine.StopAsync();
        Assert.Equal(Host.ExitKind.Stopped, result.Kind);
        Assert.Equal(LinuxMachineState.Stopped, machine.State);
    }
}
