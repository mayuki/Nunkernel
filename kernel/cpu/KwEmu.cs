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
public static class KwEmu
{
    internal static KernelCpu.Seat? Seat;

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
