#!/usr/bin/env python3
# Makes tests/Nunkernel.GuestCpu.Test/Programs.cs from Programs.s (needs aarch64-linux-gnu binutils):
#   python3 eng/a64x/gen-programs.py tests/Nunkernel.GuestCpu.Test
import re, subprocess, sys, tempfile, os

d = sys.argv[1]
with tempfile.TemporaryDirectory() as t:
    o = os.path.join(t, 'p.o')
    subprocess.check_call(['aarch64-linux-gnu-as', '-o', o, os.path.join(d, 'Programs.s')])
    listing = subprocess.check_output(['aarch64-linux-gnu-objdump', '-d', '-z', o], text=True)
    symbols = subprocess.check_output(['aarch64-linux-gnu-nm', o], text=True)

labels = sorted((int(a, 16), n) for a, _, n in (l.split() for l in symbols.splitlines()) if n[0].isupper())
words = {}
for line in listing.splitlines():
    m = re.match(r'\s*([0-9a-f]+):\s+([0-9a-f]{8})\s+(.*)$', line)
    if m: words[int(m.group(1), 16)] = (int(m.group(2), 16), re.sub(r'\s+', ' ', m.group(3).split('//')[0]).strip())
# Runs of code: what stands behind a label called Pad... is left out, up to the next label
runs, run, skipping = [], [], False
starts = {a: n for a, n in labels}
for at in sorted(words):
    if at in starts:
        skip = starts[at].startswith('Pad')
        if skip != skipping or skip:
            if run: runs.append(run)
            run = []
        skipping = skip
    if not skipping: run.append((at,) + words[at])
if run: runs.append(run)
labels = [(a, n) for a, n in labels if not n.startswith('Pad')]

out = ['// Made by eng/a64x/gen-programs.py from Programs.s: do not edit.', '', 'namespace Nunkernel.GuestCpu.Test;', '',
       '/// <summary>The machine code of Programs.s, in runs by their offsets, and where each program starts.</summary>', 'internal static class Programs', '{']
for a, n in labels: out.append(f'    public const int {n} = 0x{a:x};')
out += ['', '    public static readonly (int At, uint[] Words)[] Runs =', '    [']
for r in runs:
    out.append(f'        (0x{r[0][0]:x},')
    out.append('        [')
    for at, w, text in r:
        names = [n for a, n in labels if a == at]
        if names: out.append(f'            // {names[0]}')
        out.append(f'            0x{w:08x}, // {at:4x}: {text}')
    out.append('        ]),')
out += ['    ];', '}', '']
open(os.path.join(d, 'Programs.cs'), 'w').write('\n'.join(out))
print(f'{sum(len(r) for r in runs)} words in {len(runs)} runs, {len(labels)} programs')
