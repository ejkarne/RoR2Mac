#!/usr/bin/env python3
"""Apple GPU performance counters per render pass, from a `tools/bench.sh --trace counters` trace.

    tools/bench-gpu-counters.py <counters-*.trace>

Prints, for each Unity render pass (encoder label), the mean of the limiter counters while that pass
ran on the GPU: ALU, F32 use, texture sample/filter/write, read bandwidth and last-level cache.
A limiter near 100% is what bounds that pass: ALU-bound passes may gain from cheaper math (half
precision), texture-bound ones from fewer or cheaper samples. The counter table export is large
(about 2 GB for 15 s); it goes to a temporary folder that is removed afterwards. Samples while
overlapping encoders run are attributed to the latest-started one still running, so treat the numbers
as rough.
"""
import bisect, collections, os, re, shutil, subprocess, sys, tempfile
import xml.etree.ElementTree as ET

T = sys.argv[1]
S = tempfile.mkdtemp(prefix="ror2-counters-")
for table in ("gpu-counter-info", "gpu-counter-value"):
    with open(os.path.join(S, table + ".xml"), "wb") as out:
        subprocess.run(["xcrun", "xctrace", "export", "--input", T, "--xpath",
                        '/trace-toc/run[@number="1"]/data/table[@schema="%s"]' % table], stdout=out, check=True)
# fragment encoder intervals (top level) from the trace
p=subprocess.Popen(["xcrun","xctrace","export","--input",T,"--xpath",'/trace-toc/run[@number="1"]/data/table[@schema="metal-gpu-intervals"]'],stdout=subprocess.PIPE)
ids={}; iv=[]
for ev,row in ET.iterparse(p.stdout):
    if row.tag!="row": continue
    for x in row.iter():
        if x.get("id"): ids[x.get("id")]=x
    v=[((ids[c.get("ref")] if c.get("ref") else c).get("fmt"), (ids[c.get("ref")] if c.get("ref") else c).text) for c in row]
    row.clear()
    if v[2][0]!="Fragment" and v[2][0]!="Compute": continue
    # (all nesting levels: consecutive passes alternate between levels 0 and 1, and a pass only seen at
    # level 1 would otherwise count as idle)
    l=re.sub(r"\s*\(RoR2.*$","",v[6][0] or ""); l=re.sub(r"^Command Buffer \d+:","",l).strip()
    iv.append((int(v[0][1]), int(v[0][1])+int(v[1][1]), v[2][0][0]+":"+l))
iv.sort(); starts=[a for a,_,_ in iv]
want={"ALU Limiter","F32 Utilization","Texture Sample Limiter","Texture Filtering Limiter","Texture Write Limiter","GPU Read Bandwidth","Fragment Occupancy","GPU Last Level Cache Limiter"}
info=open(S+"/gpu-counter-info.xml").read(); names={}; idmap={}
for row in re.findall(r"<row>.*?</row>", info, re.S):
    m=re.search(r'<uint32 (?:id="(\d+)" fmt="(\d+)">\d+</uint32>|ref="(\d+)"/>)<gpu-counter-name (?:id="\d+" )?fmt="([^"]+)"', row)
    if not m: continue
    if m.group(1): idmap[m.group(1)]=m.group(2); cid=m.group(2)
    else: cid=idmap.get(m.group(3))
    names[cid]=m.group(4)
rx=re.compile(r'<row><event-time (?:id="(\d+)" fmt="[^"]*">(\d+)</event-time>|ref="(\d+)"/>)<uint32 (?:id="(\d+)" fmt="(\d+)">\d+</uint32>|ref="(\d+)"/>)<fixed-decimal (?:id="(\d+)" fmt="[^"]*">([-\d.]+)</fixed-decimal>|ref="(\d+)"/>)')
tm={}; cnt={}; val={}
acc=collections.defaultdict(lambda: collections.Counter()); n=collections.defaultdict(lambda: collections.Counter())
with open(S+"/gpu-counter-value.xml") as f:
    for line in f:
        m=rx.search(line)
        if not m: continue
        if m.group(1): tm[m.group(1)]=int(m.group(2)); t=int(m.group(2))
        else: t=tm[m.group(3)]
        if m.group(4): cnt[m.group(4)]=m.group(5); c=m.group(5)
        else: c=cnt[m.group(6)]
        if m.group(7): val[m.group(7)]=float(m.group(8)); v=float(m.group(8))
        else: v=val[m.group(9)]
        nm=names.get(c)
        if nm not in want: continue
        i=bisect.bisect_right(starts,t)-1
        lab="(idle/other)"
        for j in range(i, max(-1, i-8), -1):   # latest-started pass still running at t
            if t<iv[j][1]: lab=iv[j][2]; break
        acc[lab][nm]+=v; n[lab][nm]+=1
cols=["ALU Limiter","F32 Utilization","Fragment Occupancy","Texture Sample Limiter","Texture Filtering Limiter","Texture Write Limiter","GPU Read Bandwidth","GPU Last Level Cache Limiter"]
print("%-48s %8s"%("pass","samples")+"".join(" %9s"%c.split()[0][:4]+c.split()[1][:4] for c in cols))
for lab in sorted(n, key=lambda l:-n[l]["ALU Limiter"])[:16]:
    print("%-48s %8d"%(lab[:48], n[lab]["ALU Limiter"])+"".join(" %9.1f"%(acc[lab][c]/max(1,n[lab][c])) for c in cols))
shutil.rmtree(S, ignore_errors=True)
