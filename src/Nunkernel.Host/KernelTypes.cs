namespace Nunkernel.Host;

/// <summary>How the kernel ended.</summary>
public enum ExitKind
{
    /// <summary>Power off (0), halt (1) or restart (2).</summary>
    Halt,
    /// <summary>A kernel panic (253).</summary>
    Panic,
    /// <summary>A Wasm trap or an exception inside the kernel (254).</summary>
    Trap,
    /// <summary>A violated host invariant (255).</summary>
    Fatal,
    /// <summary>Stopped at the host's request.</summary>
    Stopped,
}

/// <summary>The outcome of a kernel run. The exit codes match the upstream unkernel CLI.</summary>
public sealed record ExitResult(int Code, string Reason, ExitKind Kind, Exception? Error = null)
{
    public const int CodePowerOff = 0;
    public const int CodeHalt = 1;
    public const int CodeRestart = 2;
    public const int CodePanic = 253;
    public const int CodeTrap = 254;
    public const int CodeFatal = 255;
}

/// <summary>
/// Unwinds the stack of a suspended kernel task (the counterpart of upstream's STACK_DROPPED).
/// Generated code has no try/finally, so only the CLR stack unwinds and no kernel code runs.
/// </summary>
public sealed class StackDroppedException : Exception
{
    public StackDroppedException() : base("kernel task stack dropped") { }
}

/// <summary>
/// The kernel assemblies of a process (<see cref="KernelHost.ReuseStatistics"/>): how many were loaded (each in a load
/// context of its own, which is never unloaded), how many times one handed back by a machine that was taken apart was
/// taken again by the next machine instead, and how many wait to be taken.
/// </summary>
public sealed record KernelReuseStatistics(int Loads, int Reuses, int Pooled);
