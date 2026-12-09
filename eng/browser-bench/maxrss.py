#!/usr/bin/env python3
"""maxrss.py CMD ARGS...: runs the command and reports its peak resident set size on stderr ("[host] maxrss N kB",
the largest of its process tree's, as getrusage counts children)."""
import resource, subprocess, sys
code = subprocess.call(sys.argv[1:])
print(f"[host] maxrss {resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss} kB", file=sys.stderr, flush=True)
sys.exit(code)
