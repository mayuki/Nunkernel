// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
/*
 * The kernel's end of its CPU for guest code, where that CPU is not in the kernel's module.
 *
 * The kernel calls its CPU by the contract of upstream unkernel's include/kw_emu.h, and upstream links a CPU that
 * answers it, kwemu, into the kernel. Nunkernel's kernel is linked with this file in kwemu's place (KWEMU=, by
 * eng/build-kernel.sh): each function of the contract is a call of an import of the module "kw_emu", and the
 * imports are the kernel's CPU of kernel/cpu (KernelCpu.Seat.Imports). There is nothing of a CPU here.
 *
 * kw_cpu_init carries what this kernel was built with, the size of a CPU's block and the version of the contract,
 * for the other side to clear and to check. kw_abi_version stays a function of the kernel that returns a number:
 * the kernel compares it with its own header's before it has a CPU, and the build's tools read it out of the
 * module.
 */
#include "kw_emu.h"

#define KW_EMU(name) __attribute__((import_module("kw_emu"), import_name(#name)))

KW_EMU(kw_cpu_init) void kw_emu_cpu_init(struct kw_cpu *cpu, uint64_t size, uint32_t abi);
KW_EMU(kw_run) uint32_t kw_emu_run(struct kw_cpu *cpu, struct kw_regs *regs);
KW_EMU(kw_set_pgd) void kw_emu_set_pgd(struct kw_cpu *cpu, uint64_t pgd);
KW_EMU(kw_flush_tlb_all) void kw_emu_flush_tlb_all(struct kw_cpu *cpu);
KW_EMU(kw_flush_tlb_range) void kw_emu_flush_tlb_range(struct kw_cpu *cpu, uint64_t start, uint64_t end);
KW_EMU(kw_clear_reservation) void kw_emu_clear_reservation(struct kw_cpu *cpu);
KW_EMU(kw_isa_supported) uint64_t kw_emu_isa_supported(void);
KW_EMU(kw_set_isa) uint64_t kw_emu_set_isa(struct kw_cpu *cpu, uint64_t isa);
KW_EMU(kw_host_reset) void kw_emu_host_reset(struct kw_cpu *cpu);

void kw_cpu_init(struct kw_cpu *cpu)
{
	kw_emu_cpu_init(cpu, KW_CPU_SIZE, KW_ABI_VERSION);
}

uint32_t kw_run(struct kw_cpu *cpu, struct kw_regs *regs)
{
	return kw_emu_run(cpu, regs);
}

void kw_set_pgd(struct kw_cpu *cpu, uint64_t pgd)
{
	kw_emu_set_pgd(cpu, pgd);
}

void kw_flush_tlb_all(struct kw_cpu *cpu)
{
	kw_emu_flush_tlb_all(cpu);
}

void kw_flush_tlb_range(struct kw_cpu *cpu, uint64_t start, uint64_t end)
{
	kw_emu_flush_tlb_range(cpu, start, end);
}

void kw_clear_reservation(struct kw_cpu *cpu)
{
	kw_emu_clear_reservation(cpu);
}

uint32_t kw_abi_version(void)
{
	return KW_ABI_VERSION;
}

uint64_t kw_isa_supported(void)
{
	return kw_emu_isa_supported();
}

uint64_t kw_set_isa(struct kw_cpu *cpu, uint64_t isa)
{
	return kw_emu_set_isa(cpu, isa);
}

void kw_host_reset(struct kw_cpu *cpu)
{
	kw_emu_host_reset(cpu);
}

/*
 * For the kernel's profiler (kw_prof): which of kwemu's tiers saw the last stop, and the block that ran before
 * it. This CPU has no tiers of kwemu's to name.
 */
uint32_t kw_debug_last_stop(struct kw_cpu *cpu, uint64_t *block)
{
	(void)cpu;
	*block = 0;
	return 0;
}
