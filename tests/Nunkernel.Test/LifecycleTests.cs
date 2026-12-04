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

    [Fact]
    public async Task StopBeforeStart()
    {
        await using var machine = BootedMachine.CreateOrSkip();
        var result = await machine.StopAsync();
        Assert.Equal(Host.ExitKind.Stopped, result.Kind);
        Assert.Equal(LinuxMachineState.Stopped, machine.State);
    }
}
