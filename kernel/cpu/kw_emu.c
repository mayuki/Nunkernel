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
 * What the kernel's host and the kernel's CPU have to say to each other, as exports of the kernel: the host of a
 * kernel knows the kernel by its imports and exports, and the CPU is a part of the kernel. The words go through
 * one page of the kernel's memory, kw_emu_words, as text that ends with a zero byte (UTF-8); the host uses it for
 * one instance of the kernel at a time (the CPUs of an SMP kernel are instances with the same memory, and so
 * with the same page).
 *
 * kw_emu_option: the host has written "name=value", something the machine was asked for (which engine the CPU
 * is, how many instances of the kernel there may come to be), before the kernel runs. 0: taken, or a name that
 * this CPU has no use for; -1: not a value of that name, and the page has why.
 *
 * kw_emu_text: the CPU writes the index-th line of a kind into the page, and its length is returned; -1: the
 * kind has no such line. The lines of a kind are made when its line 0 is asked for. Kinds: 0, what the CPU is,
 * in a few words (one line); 1, what a log should say of it when it starts; 2, what it did so far, for a log;
 * 3, what it counts, each line "name=number".
 *
 * kw_emu_close: the instance of the kernel runs no more, and its CPU lets go of what it holds outside the
 * kernel's memory.
 */
#define KW_HOST(name) __attribute__((export_name(#name), used))

static char words[4096];

KW_EMU(kw_option) int32_t kw_emu_take_option(char *words, uint64_t size);
KW_EMU(kw_text) int32_t kw_emu_give_text(uint32_t kind, uint32_t index, char *words, uint64_t size);
KW_EMU(kw_close) void kw_emu_let_go(void);

KW_HOST(kw_emu_words) char *kw_emu_words(void)
{
	return words;
}

KW_HOST(kw_emu_option) int32_t kw_emu_option(void)
{
	return kw_emu_take_option(words, sizeof(words));
}

KW_HOST(kw_emu_text) int32_t kw_emu_text(uint32_t kind, uint32_t index)
{
	return kw_emu_give_text(kind, index, words, sizeof(words));
}

KW_HOST(kw_emu_close) void kw_emu_close(void)
{
	kw_emu_let_go();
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
