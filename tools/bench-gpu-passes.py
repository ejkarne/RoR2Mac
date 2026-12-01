#!/usr/bin/env python3
"""GPU time per frame for each render pass in Metal System Traces, side by side.

    tools/bench-gpu-passes.py <a.trace> [<b.trace> ...]

Takes traces recorded by `tools/bench.sh --trace metal`. Passes are Unity's encoder labels
("[R] RenderDeferred.GBuffer", "[R] Camera.ImageEffects", ...). Only top-level GPU intervals are
counted, so overlapping work counts once. Times are ms per frame; "busy" is the share of wall time
each GPU channel had work. Use it to A/B a change: differences of a few hundredths of a ms are
noise. The last column is how many GPU intervals (roughly, passes) per frame the first trace had.
"""
import sys, re, collections, subprocess, xml.etree.ElementTree as ET
def rows(src):
    ids={}
    for ev,row in ET.iterparse(src):
        if row.tag!="row": continue
        for x in row.iter():
            if x.get("id"): ids[x.get("id")]=x
        yield [((ids[c.get("ref")] if c.get("ref") else c).get("fmt"), (ids[c.get("ref")] if c.get("ref") else c).text) for c in row]
        row.clear()
def passes(trace):
    p=subprocess.Popen(["xcrun","xctrace","export","--input",trace,"--xpath",'/trace-toc/run[@number="1"]/data/table[@schema="metal-gpu-intervals"]'],stdout=subprocess.PIPE)
    lab=collections.Counter(); cnt=collections.Counter(); frames=set(); busy=collections.Counter(); t0=None; t1=0
    for v in rows(p.stdout):
        st=int(v[0][1]); du=int(v[1][1]); ch=v[2][0]; label=v[6][0] or ""
        t0=st if t0 is None else min(t0,st); t1=max(t1,st+du)
        busy[ch]+=du
        if v[5][0]!="0": continue
        frames.add(v[3][0])
        l=re.sub(r"\s*\(RoR2.*$","",label); l=re.sub(r"^Command Buffer \d+:","",l).strip()
        lab[(ch,l)]+=du; cnt[(ch,l)]+=1
    nf=len(frames)
    return {k:w/1e6/nf for k,w in lab.items()}, nf, {k:w/(t1-t0) for k,w in busy.items()}, {k:c/nf for k,c in cnt.items()}
res=[passes(t) for t in sys.argv[1:]]
keys=sorted(set().union(*[r[0] for r in res]), key=lambda k:-res[0][0].get(k,0))
print("frames", [r[1] for r in res], "busy", [{k:round(v,2) for k,v in r[2].items()} for r in res])
tot=[collections.Counter() for _ in res]
for k in keys:
    vals=[r[0].get(k,0) for r in res]
    for i,v in enumerate(vals): tot[i][k[0]]+=v
    if max(vals)<0.02: continue
    print("  %-9s %-45s %s   (%.1f intervals/frame)"%(k[0],k[1][:45],"  ".join("%6.3f"%v for v in vals),res[0][3].get(k,0)))
for ch in ("Fragment","Compute","Vertex"): print("  total %-9s %s"%(ch,"  ".join("%6.3f"%t[ch] for t in tot)))
