#!/usr/bin/env python3
"""table.py DIR NAME...: the browser benchmark's table from run.sh's logs (DIR/NAME-rN.clean.log): for each host its
score in every run, their mean and spread, the mean against the first host's, the time from Chromium's start to the
page's ready event, a run's wall time (boot included) and the host's peak RSS; then the ratios of the scores within each
round against the first host, and every suite's mean time. The score is Speedometer's: 1000 / the geometric mean of
the suites' times in ms."""
import glob, json, os, re, statistics, sys

if len(sys.argv) < 3:
    sys.exit(__doc__)
d, names = sys.argv[1], sys.argv[2:]
runs = {}
for name in names:
    runs[name] = {}
    for path in sorted(glob.glob(os.path.join(d, f"{glob.escape(name)}-r*.clean.log"))):
        m = re.search(r"-(r\d+)\.clean\.log$", path)
        if not m:
            continue
        tag = m.group(1)
        text = open(path, encoding="utf-8", errors="replace").read()
        js = [l for l in text.splitlines() if l.startswith("[sp] json ")]
        if not js:
            print(f"{name} {tag}: no result ({path})")
            continue
        r = json.loads(js[-1][len("[sp] json "):])
        rss = re.search(r"\[host\] maxrss (\d+) kB", text)
        wall = re.search(r"\[host\] exit \d+ total (\d+)s", text)
        r["rss_mib"] = int(rss.group(1)) / 1024 if rss else float("nan")
        r["wall_s"] = int(wall.group(1)) if wall else float("nan")
        runs[name][tag] = r

def score(r):
    return r["metrics"]["Score"]["mean"]

def spread(xs):
    return statistics.stdev(xs) if len(xs) > 1 else 0.0

base = names[0]
order = lambda tags: sorted(tags, key=lambda t: int(t[1:]))
print(f"{'host':14s} {'runs':>4s} {'mean':>7s} {'sd':>6s} {'vs ' + base:>10s} {'ready s':>8s} {'wall s':>7s} {'RSS MiB':>8s}  score of each run")
means = {}
for name in names:
    rs = [runs[name][t] for t in order(runs[name])]
    if not rs:
        continue
    sc = [score(r) for r in rs]
    means[name] = statistics.mean(sc)
    rel = means[name] / means[base] if base in means else float("nan")
    each = " ".join(f"{t}:{score(runs[name][t]):.4f}" for t in order(runs[name]))
    print(f"{name:14s} {len(rs):4d} {means[name]:7.4f} {spread(sc):6.4f} {rel:10.3f} "
          f"{statistics.mean(r['startup_s'] for r in rs):8.1f} {statistics.mean(r['wall_s'] for r in rs):7.0f} "
          f"{statistics.mean(r['rss_mib'] for r in rs):8.0f}  {each}")

print()
print(f"The scores within each round, {base} against each host")
for name in names[1:]:
    common = order(set(runs[base]) & set(runs[name]))
    if not common:
        continue
    ratios = [score(runs[base][t]) / score(runs[name][t]) for t in common]
    each = " ".join(f"{t}:{x:.3f}" for t, x in zip(common, ratios))
    print(f"  {base} / {name}: mean {statistics.mean(ratios):.3f} sd {spread(ratios):.3f} (min {min(ratios):.3f}, "
          f"max {max(ratios):.3f})  {each}")

first = next((r for name in names for r in runs[name].values()), None)
if first:
    suites = [k for k in first["metrics"] if k not in ("Score", "Geomean", "Total")] + ["Geomean"]
    print()
    print(f"{'suite (mean ms)':44s} " + " ".join(f"{name:>11s}" for name in names))
    for s in suites:
        row = []
        for name in names:
            vals = [r["metrics"][s]["mean"] for r in runs[name].values() if s in r["metrics"]]
            row.append(f"{statistics.mean(vals):11.0f}" if vals else f"{'-':>11s}")
        print(f"{s:44s} " + " ".join(row))
