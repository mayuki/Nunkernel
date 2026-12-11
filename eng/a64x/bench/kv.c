/* AdvSIMD integer micro-benchmarks, freestanding (no libc), for aarch64 guests only: strlen and memchr in the
 * manner of the C libraries' AdvSIMD routines, a count of bytes, auto-vectorized loops (a sum, a max, a saturating
 * add), a sum of absolute differences as a video encoder's, and byte planes zipped and unzipped.
 * usage: kv [name [n]]   -- with no name every benchmark runs; each prints its checksum and its time.
 * It makes three system calls: write, clock_gettime and exit. */
#include <arm_neon.h>
typedef unsigned long u64; typedef long s64; typedef unsigned int u32; typedef int s32; typedef unsigned char u8;
typedef unsigned long size_t;
static inline long sys3(long n, long a, long b, long c) {
	register long x8 __asm__("x8") = n, x0 __asm__("x0") = a, x1 __asm__("x1") = b, x2 __asm__("x2") = c;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2) : "memory");
	return x0;
}
__asm__(".globl _start\n_start:\n mov x29, #0\n ldr x0, [sp]\n add x1, sp, #8\n bl kmain\n mov x8, #93\n svc #0\n");
void *memset(void *d, int c, size_t n) { u8 *p = d; while (n--) *p++ = (u8)c; return d; }
void *memcpy(void *d, const void *s, size_t n) { u8 *p = d; const u8 *q = s; while (n--) *p++ = *q++; return d; }
static size_t slen0(const char *s) { size_t n = 0; while (s[n]) n++; return n; }
static int seq(const char *a, const char *b) { while (*a && *a == *b) a++, b++; return *a == *b; }
static void puts_(const char *s) { sys3(64, 1, (long)s, (long)slen0(s)); }
static void putx(u64 v) { char b[17]; for (int i = 15; i >= 0; i--) { b[i] = "0123456789abcdef"[v & 15]; v >>= 4; } b[16] = 0; puts_(b); }
static void putd(u64 v) { char b[24]; int i = 23; b[i] = 0; do { b[--i] = '0' + v % 10; v /= 10; } while (v); puts_(b + i); }
static u64 atou(const char *s) { u64 v = 0; while (*s >= '0' && *s <= '9') v = v * 10 + (*s++ - '0'); return v; }
static u64 now_ns(void) { u64 ts[2]; sys3(113, 1, (long)ts, 0); return ts[0] * 1000000000ul + ts[1]; }

#define N (1 << 16)
static u8 A[N + 64] __attribute__((aligned(16))), B[N + 64] __attribute__((aligned(16)));
static u32 W[N] __attribute__((aligned(16)));
static u64 rng = 88172645463325252ul;
static u32 rnd(void) { rng ^= rng << 13; rng ^= rng >> 7; rng ^= rng << 17; return (u32)(rng >> 16); }

/* strlen as glibc's: 16 bytes a step, cmeq then shrn to a 64-bit mask, rbit and clz for the place */
static size_t __attribute__((noinline)) vstrlen(const char *s) {
	const u8 *p = (const u8 *)s;
	for (size_t i = 0;; i += 16) {
		uint8x16_t v = vld1q_u8(p + i);
		uint8x16_t z = vceqzq_u8(v);
		u64 m = vget_lane_u64(vreinterpret_u64_u8(vshrn_n_u16(vreinterpretq_u16_u8(z), 4)), 0);
		if (m) return i + (__builtin_ctzl(m) >> 2);
	}
}
static u64 bench_strlen(int n) {
	for (int i = 0; i < N; i++) A[i] = 1 + rnd() % 255;
	u64 s = 0;
	for (int r = 0; r < n; r++)
		for (int k = 0; k < 2000; k++) {
			int len = rnd() % 2000; A[len] = 0; s += vstrlen((const char *)A); A[len] = 7;
		}
	return s;
}
/* memchr as musl's or newlib's NEON: umaxv to test a block */
static const u8 *__attribute__((noinline)) vmemchr(const u8 *p, u8 c, size_t n) {
	uint8x16_t cc = vdupq_n_u8(c);
	for (size_t i = 0; i + 16 <= n; i += 16) {
		uint8x16_t e = vceqq_u8(vld1q_u8(p + i), cc);
		if (vmaxvq_u8(e)) { for (int j = 0; j < 16; j++) if (p[i + j] == c) return p + i + j; }
	}
	return 0;
}
static u64 bench_memchr(int n) {
	for (int i = 0; i < N; i++) A[i] = 'a' + rnd() % 26;
	u64 s = 0;
	for (int r = 0; r < n; r++)
		for (int k = 0; k < 400; k++) { int at = rnd() % (N - 16); u8 o = A[at]; A[at] = '!'; const u8 *f = vmemchr(A, '!', N); s += f ? (u64)(f - A) : 0; A[at] = o; }
	return s;
}
/* bytes equal to a value: cmeq and sub as counters, widened every 255 steps */
static u64 bench_count(int n) {
	for (int i = 0; i < N; i++) A[i] = rnd() & 15;
	u64 s = 0;
	for (int r = 0; r < n * 40; r++) {
		uint8x16_t c = vdupq_n_u8(r & 15); uint32x4_t tot = vdupq_n_u32(0);
		for (int i = 0; i < N; i += 255 * 16) {
			uint8x16_t acc = vdupq_n_u8(0);
			for (int j = i; j < i + 255 * 16 && j < N; j += 16) acc = vsubq_u8(acc, vceqq_u8(vld1q_u8(A + j), c));
			tot = vaddq_u32(tot, vpaddlq_u16(vpaddlq_u8(acc)));
		}
		s += vaddvq_u32(tot);
	}
	return s;
}
/* auto-vectorized loops: a sum, a max and a saturating add */
static u64 __attribute__((noinline)) sum32(const u32 *w, int n) { u32 s = 0; for (int i = 0; i < n; i++) s += w[i] ^ (w[i] >> 3); return s; }
static u32 __attribute__((noinline)) max32(const u32 *w, int n) { u32 m = 0; for (int i = 0; i < n; i++) m = w[i] > m ? w[i] : m; return m; }
static void __attribute__((noinline)) blend(u8 *d, const u8 *a, const u8 *b, int n) { for (int i = 0; i < n; i++) { unsigned v = a[i] + b[i]; d[i] = v > 255 ? 255 : v; } }
static u64 bench_auto(int n) {
	for (int i = 0; i < N; i++) { W[i] = rnd(); A[i] = rnd(); B[i] = rnd(); }
	u64 s = 0;
	for (int r = 0; r < n * 20; r++) { s += sum32(W, N); s += max32(W, N - r); blend(A, A, B, N); s += A[r & (N - 1)]; }
	return s;
}
/* sum of absolute differences of 16x16 blocks, as a video encoder's */
static u64 bench_sad(int n) {
	for (int i = 0; i < N; i++) { A[i] = rnd(); B[i] = rnd(); }
	u64 s = 0;
	for (int r = 0; r < n * 3; r++)
		for (int off = 0; off < 4096; off += 3) {
			uint16x8_t acc = vdupq_n_u16(0);
			for (int y = 0; y < 16; y++) { uint8x16_t a = vld1q_u8(A + y * 256 + (off & 255)), b = vld1q_u8(B + y * 256 + ((off * 7) & 255)); acc = vabal_u8(vabal_u8(acc, vget_low_u8(a), vget_low_u8(b)), vget_high_u8(a), vget_high_u8(b)); }
			s += vaddvq_u16(acc);
		}
	return s;
}
/* byte planes to interleaved pairs and back: zip and uzp */
static u64 bench_zip(int n) {
	for (int i = 0; i < N; i++) A[i] = rnd();
	u64 s = 0;
	for (int r = 0; r < n * 40; r++) {
		for (int i = 0; i < N / 2; i += 16) {
			uint8x16_t a = vld1q_u8(A + i), b = vld1q_u8(A + N / 2 + i);
			uint8x16_t lo = vzip1q_u8(a, b), hi = vzip2q_u8(a, b);
			vst1q_u8(B + 2 * i, vuzp2q_u8(lo, hi)); vst1q_u8(B + 2 * i + 16, vrev64q_u8(vuzp1q_u8(lo, hi)));
		}
		s += B[r & (N - 1)] + B[(r * 31) & (N - 1)];
		u8 *t = (u8 *)A; A[r & (N - 1)] ^= t[N - 1 - (r & 1023)];
	}
	return s;
}

struct bench { const char *name; u64 (*fn)(int); int n; };
static const struct bench benches[] = {
	{"strlen", bench_strlen, 10}, {"memchr", bench_memchr, 4}, {"count", bench_count, 4}, {"auto", bench_auto, 4},
	{"sad", bench_sad, 4}, {"zip", bench_zip, 4},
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
