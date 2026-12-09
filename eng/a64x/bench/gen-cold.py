#!/usr/bin/env python3
# Writes cold.c: N distinct small functions (integer code, a load or a store and a branch or two each) called one after
# another, pass after pass. A pass runs about 0.9 million instructions of 1 million distinct ones (N = 40000), so the
# first pass is what an emulator makes of code it has never seen, and the later ones of code that fills no cache.
#   gen-cold.py [N] > cold.c        the program: cold [passes]
import random, sys

N = int(sys.argv[1]) if len(sys.argv) > 1 else 40000
G = max(1, N // 100)
random.seed(12345)
kb = open(__file__.rsplit('/', 1)[0] + '/kb.c').read()
out = [kb[kb.index('typedef unsigned long u64;'):kb.index('#define MEM_WORDS')], 'static u64 g[1024];\n']
for i in range(N):
    k = [random.getrandbits(64) | 1 for _ in range(4)]
    m = 1 << random.randrange(1, 12)
    v = i % 4
    if v == 0:
        body = (f'u64 a = g[(x >> 3) & 1023]; x = x * {k[0]}ul + a; if (x & {m}) {{ g[x & 1023] = x ^ {k[1]}ul; '
                f'x += {k[2] & 0xffff}; }} else x = (x >> 7) | (x << 57); return x ^ {k[3]}ul;')
    elif v == 1:
        body = (f'u32 w = (u32)x * {k[0] & 0xffffffff}u; if (w > {k[1] & 0xffffffff}u) w -= {k[2] & 0xfff}; '
                f'g[w & 1023] += x; x ^= (u64)w << {random.randrange(1, 31)}; return x + g[(x >> 9) & 1023];')
    elif v == 2:
        body = (f'for (int j = 0; j < 2; j++) x += (x >> {random.randrange(3, 40)}) ^ {k[0]}ul; '
                f'if ((s64)x < 0) x = -x; return x + (g[x & 1023] & {k[1] & 0xffff});')
    else:
        body = (f'u8 *p = (u8 *)g + (x & 4095); u64 s = p[0] + (p[1] << 8) + {k[0] & 0xffff}; x = x * 31 + s; '
                f'p[2] = (u8)x; if (x % {random.randrange(3, 99)} == 0) x += {k[1] & 0xfff}; return x;')
    out.append(f'static __attribute__((noinline)) u64 f{i}(u64 x) {{ {body} }}\n')
per = N // G
for gi in range(G):
    calls = ' '.join(f'x = f{gi * per + j}(x);' for j in range(per))
    out.append(f'static __attribute__((noinline)) u64 grp{gi}(u64 x) {{ {calls} return x; }}\n')
out.append('static u64 pass(u64 x) { ' + ' '.join(f'x = grp{gi}(x);' for gi in range(G)) + ' return x; }\n')
out.append('''
int kmain(long argc, char **argv) {
	int passes = argc > 1 ? (int)atou(argv[1]) : 8; u64 x = 1, t0 = now_ns(), first = 0, t;
	for (int r = 0; r < passes; r++) {
		u64 s = now_ns(); x = pass(x); t = now_ns() - s;
		if (r < 4 || r == passes - 1) { puts_("pass "); putd(r + 1); puts_(": "); putd(t / 1000); puts_(" us\\n"); }
		if (r == 0) first = t;
	}
	t = now_ns() - t0;
	puts_("checksum "); putx(x); puts_(" total "); putd(t / 1000); puts_(" us");
	if (passes > 1) { puts_(", later passes "); putd((t - first) / (passes - 1) / 1000); puts_(" us each"); }
	puts_("\\n");
	return 0;
}
''')
sys.stdout.write(''.join(out))
