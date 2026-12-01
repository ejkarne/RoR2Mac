#!/usr/bin/env python3
"""Where the CPU time goes, from a Time Profiler trace (tools/bench.sh --trace time).

    tools/bench-cpu-profile.py <time-*.trace> [thread name part] [top N] [perf-<pid>.map]

Prints each thread's share of samples, then for one thread (default: the main thread) the functions
with the most self time and the most inclusive time (any frame on the stack), with their binary.
Mono JIT frames have no symbol unless a Mono JIT map is given (bench.sh --trace time saves one as
run-1/jitmap.txt: a diag build writes it when RoR2_MAC_JITMAP=1, see native-stubs/macupscale.m). UnityPlayer is stripped; bench.sh symbolicates the trace with lib/unity/symbols (UnityPlayer.dSYM
from the Mac Build Support installer) when present, otherwise its frames are addresses.
"""
import collections, subprocess, sys
import xml.etree.ElementTree as ET

trace = sys.argv[1]
want = sys.argv[2] if len(sys.argv) > 2 else "Main Thread"
top = int(sys.argv[3]) if len(sys.argv) > 3 else 25
jit = []
if len(sys.argv) > 4:
    for line in open(sys.argv[4]):
        a, n, name = line.rstrip("\n").split(" ", 2)
        jit.append((int(a, 16), int(n, 16), name))
    jit.sort()
import bisect
jstarts = [j[0] for j in jit]


def jitname(addr):
    i = bisect.bisect_right(jstarts, addr) - 1
    if i >= 0 and addr < jit[i][0] + jit[i][1]:
        return jit[i][2]
    return None
bins = collections.Counter()
p = subprocess.Popen(["xcrun", "xctrace", "export", "--input", trace, "--xpath",
                      '/trace-toc/run[@number="1"]/data/table[@schema="time-profile"]'], stdout=subprocess.PIPE)
ids = {}
threads = collections.Counter()
self_t = collections.Counter()
incl_t = collections.Counter()
n_want = 0
for ev, el in ET.iterparse(p.stdout):
    if el.tag != "row":
        continue
    for x in el.iter():
        if x.get("id"):
            ids[x.get("id")] = x

    def deref(x):
        return ids.get(x.get("ref"), x) if x is not None and x.get("ref") else x
    th = deref(el.find("thread"))
    tname = th.get("fmt", "?") if th is not None else "?"
    w = deref(el.find("weight"))
    weight = int(w.text) if w is not None and w.text else 1
    threads[tname.split(" (")[0] if "Main Thread" not in tname else "Main Thread"] += weight
    if want not in tname:
        el.clear()
        continue
    n_want += weight
    bt = deref(el.find("tagged-backtrace"))
    if bt is None:
        bt = deref(el.find("backtrace"))
    frames = []
    if bt is not None:
        for fr in bt.findall("frame"):
            fr = deref(fr)
            name = fr.get("name") or "??"
            b = fr.find("binary")
            b = deref(b) if b is not None else None
            binary = b.get("name") if b is not None else "JIT"
            if binary == "JIT" and name.startswith("0x"):
                jn = jitname(int(fr.get("addr", name), 16))
                name = jn or "?? (JIT)"
            frames.append("%s [%s]" % (name, binary))
    if frames:
        self_t[frames[0]] += weight
        bins[frames[0].rsplit(" [", 1)[1][:-1]] += weight
        for f in set(frames):
            incl_t[f] += weight
    el.clear()
tot = sum(threads.values()) or 1
print("threads by CPU samples:")
for t, c in threads.most_common(12):
    print("  %5.1f%%  %s" % (100.0 * c / tot, t))
print("\n%s: self time by binary" % want)
for f, c in bins.most_common(10):
    print("  %5.1f%%  %s" % (100.0 * c / max(n_want, 1), f))
print("\n%s: self time" % want)
for f, c in self_t.most_common(top):
    print("  %5.1f%%  %s" % (100.0 * c / max(n_want, 1), f[:150]))
print("\n%s: inclusive time" % want)
for f, c in incl_t.most_common(top):
    print("  %5.1f%%  %s" % (100.0 * c / max(n_want, 1), f[:150]))
