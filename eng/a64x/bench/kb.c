// SPDX-License-Identifier: GPL-2.0-or-later
/* Integer micro-benchmarks, freestanding (no libc): the same source for aarch64 guests and for the x64 host.
 * The modes mem, fib, sha and interp are those of unkernel's test/guest/kbench.c (Copyright (C) 2026 Pooya Parsa
 * <pooya@pi0.io>, GPL-2.0-or-later), from which their code is taken; sieve is its test/guest/a64/bench.c; sort and
 * hash (a chained hash table with calls through a function pointer) are added here.
 * usage: kb [name [n]]   -- with no name every benchmark runs; each prints its checksum and its time.
 * It makes three system calls: write, clock_gettime and exit. */
typedef unsigned long u64; typedef long s64; typedef unsigned int u32; typedef int s32; typedef unsigned char u8;
typedef unsigned long size_t;

#if defined(__aarch64__)
static inline long sys3(long n, long a, long b, long c) {
	register long x8 __asm__("x8") = n, x0 __asm__("x0") = a, x1 __asm__("x1") = b, x2 __asm__("x2") = c;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2) : "memory");
	return x0;
}
#define SYS_write 64
#define SYS_exit 93
#define SYS_clock_gettime 113
__asm__(".globl _start\n_start:\n mov x29, #0\n ldr x0, [sp]\n add x1, sp, #8\n bl kmain\n mov x8, #93\n svc #0\n");
#else
static inline long sys3(long n, long a, long b, long c) {
	long r;
	__asm__ volatile("syscall" : "=a"(r) : "a"(n), "D"(a), "S"(b), "d"(c) : "rcx", "r11", "memory");
	return r;
}
#define SYS_write 1
#define SYS_exit 60
#define SYS_clock_gettime 228
__asm__(".globl _start\n_start:\n xor %ebp, %ebp\n mov (%rsp), %rdi\n lea 8(%rsp), %rsi\n and $-16, %rsp\n call kmain\n mov %eax, %edi\n mov $60, %eax\n syscall\n");
#endif

void *memcpy(void *d, const void *s, size_t n) {
	u64 *dq = d; const u64 *sq = s;
	for (; n >= 8; n -= 8) *dq++ = *sq++;
	u8 *db = (u8 *)dq; const u8 *sb = (const u8 *)sq;
	while (n--) *db++ = *sb++;
	return d;
}
void *memset(void *d, int c, size_t n) {
	u8 *p = d; u64 v = (u8)c * 0x0101010101010101ul;
	for (; n >= 8; n -= 8, p += 8) *(u64 *)p = v;
	while (n--) *p++ = (u8)c;
	return d;
}
static size_t slen(const char *s) { size_t n = 0; while (s[n]) n++; return n; }
static int seq(const char *a, const char *b) { while (*a && *a == *b) a++, b++; return *a == *b; }
static void puts_(const char *s) { sys3(SYS_write, 1, (long)s, (long)slen(s)); }
static void putx(u64 v) { char b[17]; for (int i = 15; i >= 0; i--) { b[i] = "0123456789abcdef"[v & 15]; v >>= 4; } b[16] = 0; puts_(b); }
static void putd(u64 v) { char b[24]; int i = 23; b[i] = 0; do { b[--i] = '0' + v % 10; v /= 10; } while (v); puts_(b + i); }
static u64 atou(const char *s) { u64 v = 0; while (*s >= '0' && *s <= '9') v = v * 10 + (*s++ - '0'); return v; }
static u64 now_ns(void) { u64 ts[2]; sys3(SYS_clock_gettime, 1, (long)ts, 0); return ts[0] * 1000000000ul + ts[1]; }

#define MEM_WORDS ((8u << 20) / 8)
static u64 A[MEM_WORDS], B[MEM_WORDS];

static u64 bench_mem(int n) {
	for (size_t i = 0; i < MEM_WORDS; i++) A[i] = i;
	u64 s = 0;
	for (int r = 0; r < n; r++) {
		for (size_t i = 0; i < MEM_WORDS; i++) A[i] = A[i] * 3 + 1;
		memcpy(B, A, MEM_WORDS * 8);
		for (size_t i = 0; i < MEM_WORDS; i += 7) s += B[i];
	}
	return s;
}

static int __attribute__((noinline)) fib(int n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }

static const u32 K[64] = {
	0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
	0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
	0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
	0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
	0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
	0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
	0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
	0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
};
#define ROR(x, n) (((x) >> (n)) | ((x) << (32 - (n))))
static void sha_block(u32 h[8], const u8 *p) {
	u32 w[64];
	for (int i = 0; i < 16; i++) w[i] = (u32)p[4 * i] << 24 | (u32)p[4 * i + 1] << 16 | (u32)p[4 * i + 2] << 8 | p[4 * i + 3];
	for (int i = 16; i < 64; i++) {
		u32 s0 = ROR(w[i - 15], 7) ^ ROR(w[i - 15], 18) ^ (w[i - 15] >> 3);
		u32 s1 = ROR(w[i - 2], 17) ^ ROR(w[i - 2], 19) ^ (w[i - 2] >> 10);
		w[i] = w[i - 16] + s0 + w[i - 7] + s1;
	}
	u32 a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
	for (int i = 0; i < 64; i++) {
		u32 t1 = hh + (ROR(e, 6) ^ ROR(e, 11) ^ ROR(e, 25)) + ((e & f) ^ (~e & g)) + K[i] + w[i];
		u32 t2 = (ROR(a, 2) ^ ROR(a, 13) ^ ROR(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
		hh = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
	}
	h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
}
static u64 bench_sha(int n) {
	size_t len = 1 << 20; u8 *buf = (u8 *)A;
	for (size_t i = 0; i < len; i++) buf[i] = (u8)(i * 131 + (i >> 9));
	u32 h[8] = {0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19};
	for (int r = 0; r < n; r++) {
		for (size_t off = 0; off < len; off += 64) sha_block(h, buf + off);
		buf[r % len] ^= (u8)h[0];
	}
	return (u64)h[0] << 32 | h[7];
}

enum { PUSH, ADD, SUB, MUL, DUP, SWAP, JNZ, DEC, LOAD, STORE, XOR, HALT };
static s64 __attribute__((noinline)) run_vm(const s32 *code, s64 *vars) {
	s64 st[64]; int sp = 0, pc = 0;
	for (;;) {
		s32 op = code[pc++];
		switch (op) {
		case PUSH: st[sp++] = code[pc++]; break;
		case ADD: sp--; st[sp - 1] += st[sp]; break;
		case SUB: sp--; st[sp - 1] -= st[sp]; break;
		case MUL: sp--; st[sp - 1] *= st[sp]; break;
		case XOR: sp--; st[sp - 1] ^= st[sp]; break;
		case DUP: st[sp] = st[sp - 1]; sp++; break;
		case SWAP: { s64 t = st[sp - 1]; st[sp - 1] = st[sp - 2]; st[sp - 2] = t; } break;
		case DEC: st[sp - 1]--; break;
		case LOAD: st[sp++] = vars[code[pc++]]; break;
		case STORE: vars[code[pc++]] = st[--sp]; break;
		case JNZ: { s32 off = code[pc++]; if (st[--sp]) pc += off; } break;
		case HALT: return sp ? st[sp - 1] : 0;
		default: return -1;
		}
	}
}
static u64 bench_interp(int n) {
	static const s32 code[] = {
		LOAD, 1, PUSH, 31, MUL, LOAD, 0, ADD, PUSH, 12345, XOR, STORE, 1,
		LOAD, 0, DEC, DUP, STORE, 0,
		JNZ, -21,
		LOAD, 1, HALT,
	};
	s64 vars[2] = {(s64)n * 100000, 1};
	return (u64)run_vm(code, vars);
}

static u64 bench_sieve(int n) {
	size_t limit = 4000000; u8 *sieve = (u8 *)A; size_t count = 0;
	for (int r = 0; r < n; r++) {
		memset(sieve, 1, limit + 1);
		sieve[0] = sieve[1] = 0;
		for (size_t i = 2; i * i <= limit; i++) {
			if (!sieve[i]) continue;
			for (size_t j = i * i; j <= limit; j += i) sieve[j] = 0;
		}
		count = 0;
		for (size_t i = 0; i <= limit; i++) count += sieve[i];
	}
	return count;
}

static u64 rng;
static u32 rnd(void) { rng ^= rng << 13; rng ^= rng >> 7; rng ^= rng << 17; return (u32)(rng >> 16); }
static void __attribute__((noinline)) qsort_u32(u32 *v, s64 lo, s64 hi) {
	while (lo < hi) {
		u32 p = v[(lo + hi) >> 1]; s64 i = lo, j = hi;
		while (i <= j) {
			while (v[i] < p) i++;
			while (v[j] > p) j--;
			if (i <= j) { u32 t = v[i]; v[i] = v[j]; v[j] = t; i++; j--; }
		}
		if (j - lo < hi - i) { qsort_u32(v, lo, j); lo = i; } else { qsort_u32(v, i, hi); hi = j; }
	}
}
static u64 bench_sort(int n) {
	u32 *v = (u32 *)A; size_t cnt = 1000000; u64 s = 0;
	rng = 88172645463325252ul;
	for (int r = 0; r < n; r++) {
		for (size_t i = 0; i < cnt; i++) v[i] = rnd();
		qsort_u32(v, 0, (s64)cnt - 1);
		for (size_t i = 0; i < cnt; i += 997) s = s * 31 + v[i];
	}
	return s;
}

/* A chained hash table of small nodes: inserts, lookups and deletes with calls through a function pointer. */
struct node { struct node *next; u64 key, val; };
#define NB (1u << 16)
static struct node *buckets[NB];
static u64 __attribute__((noinline)) h1(u64 k) { k ^= k >> 33; k *= 0xff51afd7ed558ccdul; k ^= k >> 33; return k; }
static u64 __attribute__((noinline)) h2(u64 k) { k *= 0x9e3779b97f4a7c15ul; return k ^ (k >> 29); }
static u64 bench_hash(int n) {
	struct node *pool = (struct node *)B; size_t cap = sizeof(B) / sizeof(struct node); u64 s = 0;
	u64 (*volatile hf[2])(u64) = {h1, h2};
	rng = 0x2545f4914f6cdd1dul;
	for (int r = 0; r < n; r++) {
		size_t used = 0; u64 (*h)(u64) = hf[r & 1];
		memset(buckets, 0, sizeof(buckets));
		for (size_t i = 0; i < 300000; i++) {
			u64 k = rnd() % 200000; struct node **b = &buckets[h(k) & (NB - 1)], *p = *b;
			while (p && p->key != k) p = p->next;
			if (p) p->val += i; else if (used < cap) { p = &pool[used++]; p->key = k; p->val = i; p->next = *b; *b = p; }
		}
		for (size_t i = 0; i < NB; i++) for (struct node *p = buckets[i]; p; p = p->next) s += p->val ^ p->key;
	}
	return s;
}

struct bench { const char *name; u64 (*fn)(int); int n; };
static u64 w_fib(int n) { return (u64)fib(n); }
static const struct bench benches[] = {
	{"mem", bench_mem, 6}, {"fib", w_fib, 32}, {"sha", bench_sha, 8}, {"interp", bench_interp, 40},
	{"sieve", bench_sieve, 6}, {"sort", bench_sort, 4}, {"hash", bench_hash, 12},
};
int kmain(long argc, char **argv) {
	const char *what = argc > 1 ? argv[1] : 0; int n = argc > 2 ? (int)atou(argv[2]) : 0; u64 total = 0;
	for (unsigned i = 0; i < sizeof(benches) / sizeof(benches[0]); i++) {
		const struct bench *b = &benches[i];
		if (what && !seq(what, b->name)) continue;
		u64 t0 = now_ns(); u64 r = b->fn(n ? n : b->n); u64 t = now_ns() - t0;
		puts_(b->name); puts_(": "); putx(r); puts_(" "); putd(t / 1000); puts_(" us\n"); total += t;
	}
	puts_("total: "); putd(total / 1000); puts_(" us\n");
	return 0;
}
