using System.Text;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Host;

/// <summary>
/// A secondary CPU of an SMP kernel (upstream js/core/cpu.ts; kernel side arch/wasm/kernel/smp.c): another instance of
/// the kernel on the same shared memory, in threads of its own. CPU 0 (<see cref="KernelHost"/>) keeps every device;
/// this side serves only what any CPU needs: its tasks (a task's stack is a thread that runs this instance's code,
/// so a task the kernel moves starts afresh on its new CPU, and the old CPU is told to drop the stack), the clocks,
/// randomness, console output, and kwemu's JIT tier, which compiles into this instance's own function table (or the
/// host's own engine for guest code, <see cref="KernelSideCpu"/>, where this CPU has an engine of its own). Its
/// idle blocks in the kernel itself (memory.atomic.wait32 on its word of pending interrupts). Any other import is a
/// kernel bug on this CPU and ends the session.
/// </summary>
internal sealed class SecondaryCpu
{
    private const int ENOSYS = 38;

    private readonly KernelHost _host;
    private readonly WasiHost _wasi;
    private readonly KernelOptions _options;
    private readonly long _idle;
    private TaskSwitcher? _tasks;
    private readonly KernelSideCpu.Seat? _cpuSeat;
    private readonly KernelThreads _threads;

    public SecondaryCpu(KernelHost host, WasiHost wasi, KernelOptions options, int number, long idle, JitHost jit, KernelThreads threads)
    {
        _host = host;
        _threads = threads;
        _wasi = wasi;
        _options = options;
        Number = number;
        _idle = idle;
        Jit = jit;
        _cpuSeat = host.GuestCpu?.NewSeat();
    }

    public int Number { get; }
    public JitHost Jit { get; }
    public TaskSwitcher? Tasks => Volatile.Read(ref _tasks);

    /// <summary>
    /// Starts the CPU's first thread, which instantiates <paramref name="kernel"/> (once it is compiled) and enters the
    /// kernel with the CPU's idle task. The kernel waits for the CPU to come online itself. The caller has counted the
    /// thread in (<see cref="KernelThreads.TryEnter"/>); it leaves when it ends.
    /// </summary>
    /// <param name="resume">The kernel was restored from a snapshot: the CPU's idle task goes on from where it was (kw_secondary_resume), without the bring-up.</param>
    public void Start(Task<CompiledModule> kernel, long initFlag, bool resume = false)
    {
        var thread = new Thread(() =>
        {
            try
            {
                Run(kernel, initFlag, resume);
            }
            finally
            {
                _threads.Leave();
            }
        }, Math.Max(_options.TaskStackSize, 64 * 1024 * 1024))
        {
            IsBackground = true,
            Name = $"kernel CPU {Number}",
        };
        try
        {
            thread.Start();
        }
        catch
        {
            _threads.Leave();
            throw;
        }
    }

    private void Run(Task<CompiledModule> kernel, long initFlag, bool resume)
    {
        try
        {
            var compiled = kernel.GetAwaiter().GetResult();
            // The start function initialises the data only while this reads 0: CPU 0's instance did that
            if (initFlag == 0 || _host.Memory.ReadU32((ulong)initFlag) != 2)
            {
                _host.Fatal($"CPU {Number}: the data-segment flag at 0x{initFlag:x} is not 2: a new instance would initialise the memory again");
                return;
            }
            var imports = new WasmImports { Memory = _host.Memory };
            _wasi.RegisterSecondary(imports);
            RegisterUnkernelImports(imports, initFlag);
            foreach (var import in compiled.Module.FunctionImports)
            {
                if (imports.TryGetFunction(import.Module, import.Name, out _)) continue;
                string name = $"{import.Module}.{import.Name}";
                imports.AddFunction(import.Module, import.Name, ImportStubs.Throwing(compiled.Module.Types[import.TypeIndex],
                    $"{name} on CPU {Number}, which only CPU 0's host serves"));
            }

            var instance = WasmInstance.Instantiate(compiled, imports);
            Jit.Attach(instance);
            _cpuSeat?.Attach(instance);
            Volatile.Write(ref _tasks, new TaskSwitcher(instance.GetFunction<Action<long, long>>("ret_from_fork"), _host.OnTrap, _host.Fatal,
                _options.TaskStackSize, _options.PlaceTasks, threads: _threads));
            if (_host.Result is not null) return;
            string entry = resume ? "kw_secondary_resume" : "kw_secondary_entry";
            if (!instance.HasExport(entry))
            {
                _host.Fatal($"CPU {Number}: the kernel has no {entry}");
                return;
            }
            instance.GetFunction<Action<long>>(entry)(_idle);
            _host.Fatal($"CPU {Number}: {entry} returned");
        }
        catch (StackDroppedException)
        {
        }
        catch (Exception ex)
        {
            _host.OnTrap(ex);
        }
    }

    private void RegisterUnkernelImports(WasmImports imports, long initFlag)
    {
        const string M = "unkernel";
        imports.AddFunction(M, "wasm_init_flag", new Func<long>(() => initFlag));
        imports.AddFunction(M, "wasm_cpu_count", new Func<int>(() => _host.Cpus));
        imports.AddFunction(M, "wasm_cpu_start", new Func<int, long, int>((cpu, idle) => -ENOSYS)); // only CPU 0 starts CPUs
        imports.AddFunction(M, "wasm_switch_to", new Func<long, long, int, int, long>((prev, next, isNew, prevDead) =>
        {
            _host.ThrowIfExited();
            return _tasks!.SwitchTo(prev, next, isNew, prevDead);
        }));
        // A task started on a fresh stack on another CPU: its old one here never runs again
        imports.AddFunction(M, "wasm_stack_drop", new Action<long>(task => _tasks!.DropStack(task)));
        imports.AddFunction(M, "wasm_dump_stacktrace", new Action<long, long>(_host.DumpStackTrace));
        imports.AddFunction(M, "kw_host_jit_caps", new Func<int>(Jit.Caps));
        // (with the host's own engine for guest code, the rewritten kernel calls the host through this import)
        if (_cpuSeat is { } cpu) imports.AddFunction(M, KernelSideCpu.Import, new Func<long, long, int, int, int>((a, b, slot, flags) => cpu.Hook(a, b, slot)));
        else imports.AddFunction(M, "kw_host_jit_compile", new Func<long, long, int, int, int>((ptr, len, slot, flags) => Jit.Compile(ptr, len, slot, flags, _host.Memory)));
        imports.AddFunction(M, "kw_host_jit_free", new Action<int>(Jit.Free));
        _cpuSeat?.AddImports(imports);
    }

    public void Stop()
    {
        Tasks?.Stop();
        Jit.Stop();
    }
}
