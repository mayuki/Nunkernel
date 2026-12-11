// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
namespace Nunkernel.GuestCpu;

/// <summary>
/// The kernel's imports of the module "kw_emu" (kernel/cpu/kw_emu.c: the functions of the contract with the
/// kernel's CPU, include/kw_emu.h), as the kernel's own code calls them where the kernel's assembly holds this
/// type: each a static method of the import's name and signature (the kernel's pointers and 64-bit values are
/// long, its 32-bit values int), which the kernel's compiled functions call with nothing in between.
/// </summary>
/// <remarks>
/// The kernel's state is static fields of its assembly, one instance of the kernel to a load of the assembly, and
/// so is this: the calls go to the seat that was made last in this load (<see cref="KernelCpu.NewSeat"/>), which
/// whoever instantiates the kernel makes before the kernel runs.
/// </remarks>
/// <remarks>
/// It is also what a host knows the kernel's CPU by, and all it knows: a host that runs kernels has no name of this
/// assembly's in it. Where the kernel's assembly holds this type, the assembly itself says which type its imports
/// of the module are calls of; where it does not, this assembly says it (the assembly's metadata
/// "Nunkernel.ImportProvider": the module, "=", this type). What a host then asks of the type is the same of any
/// such part of a kernel's side: <see cref="IsSupported"/>, <see cref="Unsupported"/>, <see cref="SourceHash"/>,
/// and <see cref="Open"/> for each instance of the kernel, which gives what the host lets report, and, for a kernel
/// whose assembly does not hold this type, hands the instance's memory to and asks for the imports
/// (<see cref="Part"/>).
/// </remarks>
public static class KwEmu
{
    internal static KernelCpu.Seat? Seat;

    /// <summary>Whether this process can have the CPU.</summary>
    public static bool IsSupported => KernelCpu.IsSupported;

    /// <summary>Why not, for a log.</summary>
    public static string Unsupported => KernelCpu.Unsupported;

    /// <summary>A hash of the sources this was built from: two of these with the same are the same.</summary>
    public const string SourceHash = KernelCpu.SourceHash;

    /// <summary>
    /// The CPU for one instance of the kernel, which is one CPU of a machine, made before the instance.
    /// </summary>
    /// <param name="options">
    /// By name: "instances", how many instances the machine may come to have (more than one: its CPUs' engines are
    /// peers); "engine", what the engine makes of the guest's code (<see cref="KernelCpu.Engines"/>). Names that
    /// are not known are another part's.
    /// </param>
    /// <param name="shared">For an instance after a machine's first: the first's <see cref="Part.Shared"/>.</param>
    /// <exception cref="ArgumentException">An option's value is none of its values.</exception>
    public static object Open(IReadOnlyDictionary<string, string> options, object? shared) => new Part(options, shared);

    /// <summary>The CPU of one instance of the kernel, as a host has it.</summary>
    public sealed class Part : IDisposable
    {
        private readonly KernelCpu _cpu;
        private readonly KernelCpu.Seat _seat;

        internal Part(IReadOnlyDictionary<string, string> options, object? shared)
        {
            bool several = shared is not null || (options.TryGetValue("instances", out string? count) && int.Parse(count) > 1);
            _cpu = new KernelCpu(several, options.GetValueOrDefault("engine"), shared);
            _seat = _cpu.NewSeat();
        }

        /// <summary>The instantiated kernel's memory, for a kernel whose assembly does not hold this type (in the kernel's own assembly it has the kernel's, and this is not called).</summary>
        public void Attach(nint memory, ulong size) => _seat.Attach(memory, size);

        /// <summary>The functions of the imports, by their names, for a kernel whose code does not call them itself.</summary>
        public IReadOnlyDictionary<string, Delegate> Imports => _seat.Imports;

        /// <summary>What the machine's further instances are opened with; null: a machine of one.</summary>
        public object? Shared => _cpu.Shared;

        /// <summary>It in a few words.</summary>
        public string Description => _cpu.Description;

        /// <summary>What a log should say of it when it starts.</summary>
        public string[] Notes => _cpu.Notes;

        /// <summary>What it counts, by its own names.</summary>
        public IReadOnlyDictionary<string, long> Counters => _cpu.Counters;

        /// <summary>What it did, as lines for a log.</summary>
        public string[] Report() => _cpu.Report();

        public void Dispose() => _cpu.Dispose();
    }

    private static KernelCpu.Seat Here => Seat ?? throw new InvalidOperationException("the kernel's CPU for guest code has no seat in this instance of the kernel (KernelCpu.NewSeat)");

#pragma warning disable IDE1006 // (the names are the kernel's)
    public static void kw_cpu_init(long cpu, long size, int abi) => Here.CpuInit(cpu, size, abi);
    public static int kw_run(long cpu, long regs) => Here.Run(cpu, regs);
    public static void kw_set_pgd(long cpu, long pgd) => Here.SetPgd(cpu, pgd);
    public static void kw_flush_tlb_all(long cpu) => Here.FlushAll(cpu);
    public static void kw_flush_tlb_range(long cpu, long start, long end) => Here.FlushRange(cpu, start, end);
    public static void kw_clear_reservation(long cpu) => Here.ClearReservation(cpu);
    public static long kw_isa_supported() => KernelCpu.Seat.IsaSupported();
    public static long kw_set_isa(long cpu, long isa) => Here.SetIsa(cpu, isa);
    public static void kw_host_reset(long cpu) => Here.Reset(cpu);
#pragma warning restore IDE1006
}
