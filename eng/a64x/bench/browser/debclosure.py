#!/usr/bin/env python3
# debclosure.py PACKAGES.xz INSTALLED ROOT...: the packages that ROOT... need and the guest has not, each with its
# version, file, SHA-256 and sizes (for fetch.sh). INSTALLED is dpkg-query's list of the guest's packages.
import lzma, re, sys
pk = {}
prov = {}
with lzma.open(sys.argv[1], 'rt', encoding='utf-8', errors='replace') as f:
    cur = {}
    key = None
    for line in f:
        line = line.rstrip('\n')
        if not line:
            if 'Package' in cur:
                pk[cur['Package']] = cur
                for p in re.split(r',\s*', cur.get('Provides', '')):
                    p = p.split(' ')[0].strip()
                    if p: prov.setdefault(p, []).append(cur['Package'])
            cur = {}; key = None
        elif line[0] in ' \t':
            if key: cur[key] += '\n' + line
        else:
            key, _, v = line.partition(':')
            cur[key] = v.strip()
have = set()
for line in open(sys.argv[2]):
    parts = line.split()
    if len(parts) >= 5 and parts[-1] == 'installed': have.add(parts[1].split(':')[0])
need, todo, missing = {}, list(sys.argv[3:]), []
while todo:
    n = todo.pop()
    if n in need or n in have: continue
    if n not in pk:
        c = [p for p in prov.get(n, [])]
        if any(p in have or p in need for p in c): continue
        if not c: missing.append(n); continue
        n = sorted(c)[0]
        if n in need or n in have: continue
    need[n] = pk[n]
    deps = ', '.join(x for x in (pk[n].get('Depends', ''), pk[n].get('Pre-Depends', '')) if x)
    for group in re.split(r',\s*', deps):
        if not group.strip(): continue
        alts = [re.sub(r'\s*\(.*?\)', '', a).split(':')[0].strip() for a in group.split('|')]
        if any(a in have or a in need for a in alts): continue
        pick = next((a for a in alts if a in pk), None) or next((a for a in alts if a in prov), alts[0])
        todo.append(pick)
total = 0
for n in sorted(need):
    p = need[n]; total += int(p['Size'])
    print(n, p['Version'], p['Filename'], p['SHA256'], p['Size'], p.get('Installed-Size', '?'))
print('# packages', len(need), 'bytes', total, 'missing', missing, file=sys.stderr)
