#!/usr/bin/env python3
"""Convert D3D11-only Unity 2021.3 shaders in asset files/bundles to Metal.

For every Shader object, each D3D11 vertex/fragment subprogram is:
  1. given back the RDEF chunk Unity stripped (rebuilt from Unity's parameter data),
  2. translated DXBC -> MSL with HLSLcc (the translator Unity itself uses for Metal),
  3. re-serialized as a Unity Metal subprogram plus a Metal parameter entry.
The shader's platform data is then switched from D3D11 (4) to Metal (14).

usage: convert.py [--dry-run] [--work DIR] <in-file> [<out-file>]
       convert.py [--dry-run] --data <Game>_Data
"""
import argparse
import hashlib
import json
import os
import subprocess
import sys
import collections
import copy
import re

import lz4.block
import UnityPy

HERE = os.path.dirname(os.path.abspath(__file__))
# RoR2_MAC_ALLOW_UNTESTED=1 (tools/build-mac.sh --allow-untested): try a game version this project
# hasn't been checked against. Optional rewrites that no longer match are left out instead of failing.
TOLERANT = os.environ.get("RoR2_MAC_ALLOW_UNTESTED") == "1"
sys.path.insert(0, HERE)
import compute  # noqa: E402
import metal  # noqa: E402
import rdef as R  # noqa: E402
import report  # noqa: E402
import unityblob as U  # noqa: E402

D3D11, METAL = 4, 14
STAGE_TYPES = {"progVertex": ({15, 16}, metal.METAL_VS), "progFragment": ({17, 18}, metal.METAL_FS)}
OTHER_STAGES = ("progGeometry", "progHull", "progDomain", "progRayTracing")
SEGMENT_LIMIT = 1 << 20
# RoR2_MAC_SHADER_KEEP_D3D11=1 (mod bundles, mods/convert-bundles.sh): Metal is added next to the D3D11
# programs instead of replacing them, so the same files still work in the Windows game (a mods folder
# shared with Windows, or the Windows version started through Wine). Shaders that would need a pass
# rewritten for Metal (geometry or tessellation stages) are left as they were.
KEEP_D3D11 = os.environ.get("RoR2_MAC_SHADER_KEEP_D3D11") == "1"

# Per-shader MSL fixups for behaviour that differs between D3D11 and Apple GPUs.
# UI/Healthbar divides by _Rect.y, which its material leaves at 0: on D3D11 the vertex outputs
# are +/-inf, the rasterizer interpolates them to NaN and no pixel is discarded. Apple GPUs
# interpolate non-finite varyings to finite values, so every pixel was discarded (empty bar).
# Geometry shaders Metal doesn't have, but that only pass each triangle through and give its three
# corners the barycentric markers (1,0,0), (0,1,0), (0,0,1) in one extra output (the classic
# wireframe trick; the Solus skins and Solus Heart props). Their geometry stage is dropped and the
# fragment shader reads Metal's [[barycentric_coord]] instead (Apple GPUs, perspective-correct like
# D3D's interpolation). Every geometry program is checked against that shape first
# (gs_barycentric_output), so a changed shader fails the build instead of rendering wrong.
BARYCENTRIC_GS = {
    "Hopoo Games/Transparent/Texture Scrolling Wireframe",
    "Hopoo Games/Deferred/Texture Scrolling Wireframe",
}


def signature(chunk, stride):
    """[(semantic name+index, components mask)] of a DXBC ISGN/OSGN (24-byte) or OSG5 (28) chunk."""
    n = U.struct.unpack_from("<I", chunk, 0)[0]
    out = []
    for i in range(n):
        base = 8 + i * stride + (4 if stride == 28 else 0)  # OSG5 entries start with a stream index
        name_off, sem_idx, sv, comp, reg, mask = U.struct.unpack_from("<5IB", chunk, base)
        out.append((chunk[name_off:chunk.index(b"\0", name_off)].decode().upper() + str(sem_idx), mask))
    return out


def gs_barycentric_output(chunks):
    """The extra output's semantic if this geometry program passes its inputs through plus one
    3-component output, else None."""
    isgn = chunks.get(b"ISGN") or chunks.get(b"ISG1")
    osg, stride = (chunks[b"OSG5"], 28) if b"OSG5" in chunks else (chunks.get(b"OSGN"), 24)
    code = chunks.get(b"SHDR") or chunks.get(b"SHEX")
    if not isgn or not osg or not code:
        return None
    # One triangle in, the same triangle out: max output vertex count 3 and exactly 3 emits
    toks = U.struct.unpack_from("<%dI" % (len(code) // 4), code)
    i, emits, maxout = 2, 0, None
    while i < len(toks):
        op, ln = toks[i] & 0x7FF, (toks[i] >> 24) & 0x7F
        if op == 0x35:  # customdata: length in the next token
            ln = toks[i + 1]
        if op == 0x13:  # emit
            emits += 1
        elif op == 0x5E:  # dcl_maxOutputVertexCount
            maxout = toks[i + 1]
        i += max(ln, 1)
    if emits != 3 or maxout != 3:
        return None
    ins, outs = signature(isgn, 24), signature(osg, stride)
    extra = [o for o in outs if o not in ins]
    if len(extra) != 1 or len(outs) != len(ins) + 1 or extra[0][1] & 0x7 != 0x7 or extra[0][1] & 0x8:
        return None
    return extra[0][0]


def hull_output_control_points(chunks):
    """Output control point count declared by a hull program (dcl_output_control_point_count)."""
    code = chunks.get(b"SHDR") or chunks.get(b"SHEX")
    toks = U.struct.unpack_from("<%dI" % (len(code) // 4), code)
    i = 2
    while i < len(toks):
        op, ln = toks[i] & 0x7FF, (toks[i] >> 24) & 0x7F
        if op == 0x35:
            ln = toks[i + 1]
        if op == 0x94:
            return (toks[i] >> 11) & 0x3F
        i += max(ln, 1)
    return None


def tess_all_channels(msl, chans):
    """The player builds the patch kernel's vertex input from every channel the mesh has, looking up
    each one's Metal attribute in the program's channel table: a mesh channel the shader doesn't read
    (vertex colours, a second UV set) came out as attribute -1 and Metal aborted. Give every Unity
    vertex channel the program lacks an unused kernel input so the table is complete."""
    used = {src for src, _ in chans}
    # above every attribute in the library: the domain stage's control point inputs use their own
    # attribute numbers (sharing one with a placeholder made the water vertices jump around)
    nxt = max(int(x) for x in re.findall(r"\[\[ attribute\((\d+)\) \]\]", msl)) + 1
    extra, chans = [], list(chans)
    for ch in range(12):  # position, normal, tangent, colour, texcoord0-7
        if ch in used:
            continue
        extra.append("    float4 mtl_UnusedChannel%d [[ attribute(%d) ]] ;\n" % (ch, nxt))
        chans.append((ch, metal.VERTEX_ATTR0 + nxt))
        nxt += 1
    msl, n = re.subn(r"(struct Mtl_VertexIn\n\{\n)", lambda m: m.group(1) + "".join(extra), msl, count=1)
    if n != 1:
        raise ValueError("no Mtl_VertexIn in tessellation program")
    return msl, sorted(chans)


# Calm Water's tessellation subdivides each triangle by its on-screen size (up to 64x near the
# camera). Its variants with waves move the new vertices (Gerstner waves in the domain stage), but the
# variants without waves only interpolate: every domain output is the same linear function of the
# patch corners that the rasterizer interpolates anyway (positions, UVs, screen and clip coordinates;
# normals and the per-vertex light from them are constant on the flat water meshes). For those, the
# tessellation factors are set to 1: same image, without the extra triangles.
_TESS_EDGE = re.compile(r"(tessFactor\.edgeTessellationFactor\[[012]\]) = max\([^;\n]*, 1\.0\);")
_FLAT_DOMAIN_PARAMS = re.compile(r"^_\w+_ST$|^_Speeds\w*$")


def ngss_spiral(msl):
    msl, n = spiral_rotation(msl)
    msl, nr = spiral_radius(msl)
    if nr != n:
        raise ValueError("NGSS spiral: %d loops rotated but %d radii tabulated" % (n, nr))
    if n == 0 and "2.4000001" in msl:
        raise ValueError("NGSS spiral loop no longer matches (SPIRAL_SHADERS in convert.py)")
    return msl, n


def flat_tessellation(msl):
    """Returns (msl, 1) with constant tessellation factors 1 when the domain stage samples no texture
    and reads no material parameter other than texture scale/offsets and scroll speeds (no waves),
    else (msl, 0)."""
    head, sep, dom = msl.partition("// SHADER_STAGE_DOMAIN_begin\n")
    if not sep:
        return msl, 0
    dom_code = dom.partition("// SHADER_STAGE_DOMAIN_end")[0]
    params = set(re.findall(r"\bDGlobals\.(\w+)", dom_code))
    if ".sample" in dom_code or re.search(r"\b(sin|cos|sincos|exp2?|pow)\(", dom_code) or \
            any(not _FLAT_DOMAIN_PARAMS.match(p) for p in params):
        return msl, 0
    head, n = _TESS_EDGE.subn(r"\1 = 1.0;", head)
    if n != 3:
        raise ValueError("flat tessellation: %d edge factors matched, expected 3" % n)
    return head + sep + dom, 1


def tess_program(msl, refl):
    """Finish a combined tessellation program (dxbc2msl tess mode): tag each reflection item with its
    stage, move constant buffers only the domain stage uses above the patch kernel's own buffers
    (control points, factors, patch info: the player binds those at the same slots for the domain
    stage), and drop duplicate bindings. Returns (msl, refl, header tessellation words)."""
    stage, tagged = "vertex", []
    for r in refl:
        if r["kind"] == "stage":
            stage = r["name"]
            continue
        tagged.append(dict(r, stage=stage))
    info = next(r for r in tagged if r["kind"] == "tess")
    kbuf = next(r for r in tagged if r["kind"] == "tesskernel")["buffers"]
    before = {r["name"] for r in tagged if r["kind"] == "cbuffer" and r["stage"] != "domain"}
    head, _, dom = msl.partition("// SHADER_STAGE_DOMAIN_begin\n")
    # Constant buffers only the domain stage reads (its $Globals with the material's values, lighting,
    # per-frame matrices) get the slots right after the kernel's, as in programs Unity's own compiler
    # emits, and the patch kernel's control point / factor / patch info buffers move above them (the
    # header's kernel buffer base tells the player where). Unity only binds the constant buffers below
    # that base: placed above the kernel's buffers, the domain stage read whatever the previous draw left
    # in those slots (per-frame data looked right; the water's own bump tiling and scroll speeds came
    # from other materials, so its normals, reflection and refraction jumped around every frame).
    dom_only = sorted({r["index"] for r in tagged if r["kind"] == "cbuffer" and r["stage"] == "domain"
                       and r["name"] not in before and r["index"] >= kbuf})
    if dom_only != list(range(kbuf, kbuf + len(dom_only))):
        raise ValueError("domain-only cbuffers not right after the kernel's (%s, kernel base %d)" % (dom_only, kbuf))
    shift = len(dom_only)
    if shift:
        for name in ("controlPoints", "tessFactors", "patchInfo"):
            head, n = re.subn(r"(\*?\s*%s \[\[ buffer\()(\d+)(\) \]\])" % name,
                              lambda m: "%s%d%s" % (m.group(1), int(m.group(2)) + shift, m.group(3)), head)
            if n != 1:
                raise ValueError("patch kernel buffer %s not found" % name)
        kbuf += shift
    seen, out = set(), []
    for r in tagged:
        k = (r["kind"], r.get("name"), r.get("index"))
        if r["kind"] in ("cbuffer", "texture", "buffer") and k in seen:
            continue
        seen.add(k)
        out.append(r)
    msl = head + "// SHADER_STAGE_DOMAIN_begin\n" + dom
    return msl, out, (info["partition"], info["winding"], info["maxFactor"], info["patches"], kbuf)


# NGSS soft shadows place each filter tap on a golden-angle (Vogel) spiral with a sin, a cos, a sqrt
# and a division per tap; at 1440p that loop is 93% ALU-bound and about three quarters of what
# shadows cost. The angle grows by a fixed 2.4 rad per tap, so the (cos, sin) pair is the previous one
# rotated by that step: compute it once before the loop and rotate it with 4 multiplies per tap. Tap
# positions match the original to ~4e-5 of the disk radius, far below one shadow-map texel.
SPIRAL_SHADERS = {"Hidden/NGSS_Directional"}
_SPIRAL_ANGLE = re.compile(r"(?P<a>\w+(?:\.[xyzw])?) = fma\((?P<i>\w+(?:\.[xyzw])?), 2\.4000001, (?P<phi>\w+(?:\.[xyzw])?)\);\n")
_STEP_COS, _STEP_SIN = "-0.737393780", "0.675463110"  # cos/sin of float(2.4000001)


_SPIRAL_RADIUS = re.compile(
    r"(?P<x>\w+(?:\.[xyzw])?) = float\((?P<i>\w+)\);\n"
    r"(?P<mid>(?:\s*\w+(?:\.[xyzw])? = [^;\n]*;\n)??)"
    r"(?P<ind>\s*)(?P<r>\w+(?:\.[xyzw])?) = (?P=x) \+ 0\.5;\n"
    r"\s*(?P=r) = sqrt\((?P=r)\);\n"
    r"\s*(?P=r) = (?P=r) / (?P<n>\w+(?:\.[xyzw])?);\n")
SPIRAL_SQRT_TABLE = ("constant float ngss_sqrt_half[128] = {%s};\n"
                     % ", ".join("%.9g" % ((k + 0.5) ** 0.5) for k in range(128)))


def spiral_radius(msl):
    """Each tap's radius sqrt(i + 0.5) / sqrt(count) from a table times a per-pixel reciprocal
    (count is clamped to 4..128 by the shader). Returns (msl, loops rewritten)."""
    n = 0
    while True:
        m = _SPIRAL_RADIUS.search(msl)
        if not m:
            break
        g = m.groupdict()
        loop = msl.rfind("while(true){", 0, m.start())
        inv = "ngss_rinv%d" % n
        repl = "%s = float(%s);\n%s%s%s = ngss_sqrt_half[%s] * %s;\n" % (g["x"], g["i"], g["mid"], g["ind"], g["r"], g["i"], inv)
        init = "float %s = 1.0 / %s;\n" % (inv, g["n"])
        msl = msl[:loop] + init + msl[loop:m.start()] + repl + msl[m.end():]
        n += 1
    if n:
        msl = msl.replace("using namespace metal;\n", "using namespace metal;\n" + SPIRAL_SQRT_TABLE, 1)
    return msl, n


def spiral_rotation(msl):
    """Rewrite each NGSS spiral loop (see SPIRAL_SHADERS); returns (msl, loops rewritten).
    In every loop: angle = fma(i, 2.4000001, phi); then sin(angle) and cos(angle) in either order.
    The two calls are replaced by a (cos, sin) pair carried across iterations: initialised to
    cos(phi), sin(phi) before the loop and rotated by the 2.4 rad step after use."""
    n, pos = 0, 0
    while True:
        m = _SPIRAL_ANGLE.search(msl, pos)
        if not m:
            return msl, n
        g = m.groupdict()
        loop = msl.rfind("while(true){", 0, m.start())
        if loop < 0 or "}" in msl[loop:m.start()].replace("{break;}", ""):
            raise ValueError("NGSS spiral angle outside its loop")
        a = re.escape(g["a"])
        uses = list(re.finditer(r"(?m)^(\s*)(?P<dst>\w+(?:\.[xyzw])?) = (?P<f>sin|cos)\(%s\);\n" % a, msl[m.end():]))[:2]
        if sorted(u.group("f") for u in uses) != ["cos", "sin"] or uses[1].start() > 400:
            raise ValueError("NGSS spiral: no sin/cos pair after the angle")
        c, s_ = "ngss_c%d" % n, "ngss_s%d" % n
        tail = msl[m.end():]
        out, last = [], 0
        for u in uses:
            out.append(tail[last:u.start()])
            out.append("%s%s = %s;\n" % (u.group(1), u.group("dst"), c if u.group("f") == "cos" else s_))
            last = u.end()
        out.append("{ float t = %s * %s - %s * %s; %s = fma(%s, %s, %s * %s); %s = t; }\n"
                   % (c, _STEP_COS, s_, _STEP_SIN, s_, s_, _STEP_COS, c, _STEP_SIN, c))
        out.append(tail[last:])
        init = "float %s = cos(%s); float %s = sin(%s);\n" % (c, g["phi"], s_, g["phi"])
        msl = msl[:loop] + init + msl[loop:m.end()] + "".join(out)
        pos = loop + len(init) + (m.end() - loop) + 1
        n += 1


# Pixels outside every shadow cascade (the sky, anything past the shadow distance) still run NGSS's
# blocker search and filter on meaningless shadow-map coordinates; Unity's lighting fades shadows
# out completely there, so the result is never seen. Remember the cascade test and return "lit"
# for those pixels right before the first sampling loop, after every derivative and implicit-LOD
# sample of the shader (so neighbouring pixels' derivatives are unaffected).
_CASCADE_TEST = re.compile(r"(?m)^(\s*)(?P<b>u_xlatb\d+) = \((?P<d>u_xlat\d+)<UnityShadows\.unity_ShadowSplitSqRadii\);\n")


def outside_cascades_exit(msl):
    """Returns (msl, 1) with the early exit added, or (msl, 0) when the shader has no cascade test."""
    m = _CASCADE_TEST.search(msl)
    if not m:
        return msl, 0
    loop = msl.find("while(true){", m.end())
    if loop < 0:
        return msl, 0   # (hard-shadow variants: a single tap, nothing to skip)
    if "return " in msl[m.end():loop]:
        raise ValueError("NGSS cascade exit: early return before the sampling loop")
    if re.search(r"\b(dfdx|dfdy|fwidth)\(|\.sample\((?![^;]*level\()", msl[loop:]):
        raise ValueError("NGSS cascade exit: derivatives after the first sampling loop")
    if "output.SV_Target0" not in msl[loop:]:
        raise ValueError("NGSS cascade exit: no SV_Target0 output")
    line_start = msl.rfind("\n", 0, loop) + 1
    ind = msl[line_start:loop]
    keep = "%sbool ngss_in_cascade = any(%s);\n" % (m.group(1), m.group("b"))
    exit_ = "%sif (!ngss_in_cascade) { output.SV_Target0 = float4(1.0) + UnityShadows._LightShadowData.xxxx; return output; }\n" % ind
    msl = msl[:m.end()] + keep + msl[m.end():line_start] + exit_ + msl[line_start:]
    return msl, 1


# With four shadow cascades, NGSS transforms the pixel by all four cascades' WorldToShadow matrices
# and blends the results with one-hot cascade weights (1 for the selected cascade, 0 for the others,
# all 0 outside every cascade). Transform by the selected cascade's matrix only and scale by the sum of
# the weights: the same operations on the same values, so the result is bit-identical, with 12 fewer
# vector multiply-adds per pixel. (Both cascade selections, split spheres and view-depth splits, give
# one-hot weights: the spheres' weights are made exclusive and the depth ranges are contiguous.)
# Cascade-blending variants use the per-cascade results a second time (see one_cascade_transform);
# the rewrite is only made where every register it no longer writes is provably not read afterwards
# (_reads_stale), otherwise the variant is left as it was. A first version without that check broke
# the blend near cascade edges (a visible band on Wetland Aspect's ground).
def _w2s_block(v, rows):
    r1, r0, r2, r3 = rows
    return (r"(?P<ind_%(v)s>[ \t]*)(?P<%(v)s>u_xlat\d+)(?P<sw_%(v)s>\.[xyzw]{3}) = (?P<p_%(v)s>u_xlat\d+)\.yyy \* UnityShadows\.hlslcc_mtx4x4unity_WorldToShadow\[%(r1)d\]\.xyz;\n"
            r"\s*(?P=%(v)s)(?P=sw_%(v)s) = fma\(UnityShadows\.hlslcc_mtx4x4unity_WorldToShadow\[%(r0)d\]\.xyz, (?P<px_%(v)s>u_xlat\d+)\.xxx, (?P=%(v)s)(?P=sw_%(v)s)\);\n"
            r"\s*(?P=%(v)s)(?P=sw_%(v)s) = fma\(UnityShadows\.hlslcc_mtx4x4unity_WorldToShadow\[%(r2)d\]\.xyz, (?P<pz_%(v)s>u_xlat\d+)\.zzz, (?P=%(v)s)(?P=sw_%(v)s)\);\n"
            r"\s*(?P=%(v)s)(?P=sw_%(v)s) = fma\(UnityShadows\.hlslcc_mtx4x4unity_WorldToShadow\[%(r3)d\]\.xyz, (?P<pw_%(v)s>u_xlat\d+)\.www, (?P=%(v)s)(?P=sw_%(v)s)\);\n"
            % dict(v=v, r1=r1, r0=r0, r2=r2, r3=r3))


_ONE_CASCADE = re.compile(
    _w2s_block("a", (1, 0, 2, 3)) + _w2s_block("b", (5, 4, 6, 7)) + _w2s_block("c", (9, 8, 10, 11)) + _w2s_block("d", (13, 12, 14, 15)) +
    r"\s*(?P<t>u_xlat\d+)(?P<sw_t>\.[xyzw]{3}) = (?P<w>u_xlat\d+)\.yyy \* (?P=b)(?P=sw_b);\n"
    r"\s*(?P=a)(?P=sw_a) = fma\((?P=a)(?P=sw_a), (?P=w)\.xxx, (?P=t)(?P=sw_t)\);\n"
    r"\s*(?P=a)(?P=sw_a) = fma\((?P=c)(?P=sw_c), (?P=w)\.zzz, (?P=a)(?P=sw_a)\);\n"
    r"\s*(?P=a)(?P=sw_a) = fma\((?P=d)(?P=sw_d), (?P=w)\.www, (?P=a)(?P=sw_a)\);\n")


_ONE_CASCADE_KEEP0 = re.compile(
    _w2s_block("b", (5, 4, 6, 7)) + _w2s_block("c", (9, 8, 10, 11)) + _w2s_block("d", (13, 12, 14, 15)) +
    r"\s*(?P<t>u_xlat\d+)(?P<sw_t>\.[xyzw]{3}) = (?P<w>u_xlat\d+)\.yyy \* (?P=b)(?P=sw_b);\n"
    r"\s*(?P<r>u_xlat\d+)(?P<sw_r>\.[xyzw]{3}) = fma\((?P<a>u_xlat\d+\.[xyzw]{3}), (?P=w)\.xxx, (?P=t)(?P=sw_t)\);\n"
    r"\s*(?P=r)(?P=sw_r) = fma\((?P=c)(?P=sw_c), (?P=w)\.zzz, (?P=r)(?P=sw_r)\);\n"
    r"\s*(?P=r)(?P=sw_r) = fma\((?P=d)(?P=sw_d), (?P=w)\.www, (?P=r)(?P=sw_r)\);\n")


_SWZ = re.compile(r"\b(u_xlat\d+)(\.[xyzw]+)?")


def _reads_stale(code, stale, swz=_SWZ):
    """True if `code` (the rest of the function, as HLSLcc writes it: one statement per line, blocks
    opened at the end of a line and closed at the start of one) reads a component of a register in
    `stale` ({register: set of components}) before writing it. A write inside a block counts for the
    rest of that block only (it may not run)."""
    cur, stack = {k: set(v) for k, v in stale.items()}, []
    for line in code.split("\n"):
        st = line.strip()
        while st.startswith("}"):
            if stack:
                cur = stack.pop()
            st = st[1:].lstrip()
        lhs, eq, rhs = st.partition(" = ")
        if not eq:
            lhs, rhs = "", st
        for m in swz.finditer(rhs):
            comps = set(m.group(2)[1:]) if m.group(2) else set("xyzw")
            if comps & cur.get(m.group(1), set()):
                return True
        lm = swz.match(lhs)
        if lm and lm.group(1) in cur:
            cur[lm.group(1)] -= set(lm.group(2)[1:]) if lm.group(2) else set("xyzw")
        if st.endswith("{"):
            stack.append({k: set(v) for k, v in cur.items()})
    return False


def _transform(M, p, idx, out):
    return ("float3 %(o)s = %(p)s.yyy * %(M)s[%(i)s + 1].xyz; "
            "%(o)s = fma(%(M)s[%(i)s].xyz, %(p)s.xxx, %(o)s); "
            "%(o)s = fma(%(M)s[%(i)s + 2].xyz, %(p)s.zzz, %(o)s); "
            "%(o)s = fma(%(M)s[%(i)s + 3].xyz, %(p)s.www, %(o)s);" % dict(M=M, p=p, i=idx, o=out))


def one_cascade_transform(msl):
    """Returns (msl, 1) with the selected-cascade transform (see above), or (msl, 0) when the shader
    has fewer than four cascades or the rewrite can't be proven equivalent (a dropped register is
    read later); raises if a filtered four-cascade variant no longer matches at all.

    Cascade-blending variants blend into the next cascade near a cascade's edge: inside that branch
    they combine cascades 1-3 again with the same weights shifted by one (b*w.x + c*w.y + d*w.z).
    That second blend is rewritten the same way (the next cascade's matrix only, times the sum of
    those weights), from a copy of the position taken at the first blend."""
    M = "UnityShadows.hlslcc_mtx4x4unity_WorldToShadow"
    m, keep0 = _ONE_CASCADE.search(msl), False
    if not m:
        m, keep0 = _ONE_CASCADE_KEEP0.search(msl), True
    if not m:
        # (single-tap hard-shadow variants interleave the four transforms differently; they are cheap
        # and left alone. The filtered variants, with sampling loops, must match.)
        if "hlslcc_mtx4x4unity_WorldToShadow[15]" in msl and "while(true)" in msl:
            raise ValueError("NGSS four-cascade transform no longer matches (one_cascade_transform in convert.py)")
        return msl, 0
    g = m.groupdict()
    vs = "bcd" if keep0 else "abcd"
    ps = {g[k + "_" + v] for k in ("p", "px", "pz", "pw") for v in vs}
    if len(ps) != 1 or g["w"] in ps or g["w"] in {g[v] for v in vs} or (not keep0 and g["a"] in ps):
        raise ValueError("NGSS four-cascade transform: unexpected registers (one_cascade_transform in convert.py)")
    p, w = ps.pop(), g["w"]
    ind = g["ind_b"] if keep0 else g["ind_a"]
    if ind != "    ":
        return msl, 0
    out = (g["r"] + g["sw_r"]) if keep0 else (g["a"] + g["sw_a"])
    if keep0:
        sel = "int ngss_c = (%(w)s.y != 0.0) ? 4 : (%(w)s.z != 0.0) ? 8 : 12;" % dict(w=w)
        res = "%s = fma(%s, %s.xxx, ngss_t * (%s.y + %s.z + %s.w));" % (out, g["a"], w, w, w, w)
    else:
        sel = "int ngss_c = (%(w)s.x != 0.0) ? 0 : (%(w)s.y != 0.0) ? 4 : (%(w)s.z != 0.0) ? 8 : 12;" % dict(w=w)
        res = "%s = ngss_t * dot(%s, float4(1.0, 1.0, 1.0, 1.0));" % (out, w)
    first = "%s%s\n%sfloat4 ngss_p = %s;\n%s%s\n%s%s\n" % (ind, sel, ind, p, ind, _transform(M, "ngss_p", "ngss_c", "ngss_t"), ind, res)
    rest = msl[m.end():]
    # the next-cascade blend, if any: x = w.yyy * c; x = fma(b, w.xxx, x); x = fma(d, w.zzz, x)
    b_, c_, d_ = [re.escape(g[v] + g["sw_" + v]) for v in "bcd"]
    nm = re.search(r"(?P<i>[ \t]*)(?P<x>u_xlat\d+\.[xyzw]{3}) = %(w)s\.yyy \* %(c)s;\n"
                   r"\s*(?P=x) = fma\(%(b)s, %(w)s\.xxx, (?P=x)\);\n"
                   r"\s*(?P=x) = fma\(%(d)s, %(w)s\.zzz, (?P=x)\);\n" % dict(w=re.escape(w), b=b_, c=c_, d=d_), rest)
    if nm:
        between = rest[:nm.start()]
        if re.search(r"(?m)^\s*%s(\.\w+)? = " % re.escape(w), between):
            return msl, 0   # weights changed before the second blend
        i2 = nm.group("i")
        second = ("%s{ int ngss_n = (%s.x != 0.0) ? 4 : (%s.y != 0.0) ? 8 : 12; %s %s = ngss_t2 * dot(%s.xyz, float3(1.0, 1.0, 1.0)); }\n"
                  % (i2, w, w, _transform(M, "ngss_p", "ngss_n", "ngss_t2"), nm.group("x"), w))
        rest = rest[:nm.start()] + second + rest[nm.end():]
    dropped = {g[v]: set(g["sw_" + v][1:]) for v in "bcd"}
    if g["t"] != (g["r"] if keep0 else g["a"]):
        dropped.setdefault(g["t"], set()).update(g["sw_t"][1:])
    dropped.pop(out.split(".")[0], None)
    body_end = rest.rfind("\n}")   # (the function's own closing brace: inserted blocks can sit at column 0)
    if _reads_stale(rest[:body_end if body_end >= 0 else len(rest)], dropped):
        return msl, 0
    return msl[:m.start()] + first + rest, 1


# NGSS clamps its sample counts to at least 4. With the game's shadow setting on Hard, the Mac code
# (src/RoR2Mac/MacHardShadows.cs) collapses the filter to one spot and asks for 1 sample per loop:
# let a configured count below 4 (which only that mode sets; the game's own counts are 4 and 8) go
# down to 1, so a hard shadow costs a few samples instead of 12-16. Soft shadows are unchanged.
_NGSS_COUNT = re.compile(r"float\(FGlobals\.(NGSS_(?:TEST|FILTER)_SAMPLERS_DIR)\)")
_MAX_FOUR = re.compile(r"= max\((?P<v>\w+(?:\.[xyzw])?), 4\.0\);")


def ngss_count_floor(msl):
    """Returns (msl, clamps rewritten): the first max(x, 4.0) within three lines after each read of a
    sample count."""
    lines = msl.split("\n")
    n = 0
    for i, line in enumerate(lines):
        m = _NGSS_COUNT.search(line)
        if not m:
            continue
        for j in range(i, min(i + 4, len(lines))):
            c = _MAX_FOUR.search(lines[j])
            if c:
                lines[j] = lines[j][:c.start()] + "= max(%s, (FGlobals.%s < 4) ? 1.0 : 4.0);" % (c.group("v"), m.group(1)) + lines[j][c.end():]
                n += 1
                break
    return "\n".join(lines), n


# Fragment programs sample colour textures into 16-bit registers (texture2d<half>), converting the
# result to float where it is used (RoR2_MAC_HALF_TEX=0 turns it off). The textures are 8-bit, BC or
# 16-bit float, so the values are the same to well under one display level (measured: 1 level on ~1%
# of pixels at most), and it gained 1.2-1.5% fps at 1440p on an M2.
# Left in 32-bit: textures whose names suggest depth, positions or other non-colour data
# (_HALF_TEX_KEEP), vertex programs (values that move vertices), programs that discard fragments, and
# textures whose values feed a 2D lookup's coordinates (_feeds_coordinates).
_HALF_TEX_KEEP = re.compile(r"Depth|Shadow|Motion|CoC|Pos|Height|Velocity|Noise|Lut|LUT|_AOTexture|_MSVO|Occlusion|Volume|Sdf|SDF", re.I)
_TEX_DECL = re.compile(r"\b(texture(?:2d|3d|cube|2d_array|cube_array))<float, access::(sample|read)\s*> (\w+) \[\[ texture\(\d+\) \]\]")


def _wrap_calls(msl, name):
    """float4(...) around every name.sample/read/gather call."""
    out, i, n = [], 0, 0
    pat = re.compile(r"\b%s\.(sample|read|gather|sample_compare)\(" % re.escape(name))
    while True:
        m = pat.search(msl, i)
        if not m:
            out.append(msl[i:])
            return "".join(out), n
        depth, j = 0, m.end() - 1
        while True:
            if msl[j] == "(":
                depth += 1
            elif msl[j] == ")":
                depth -= 1
                if depth == 0:
                    break
            j += 1
        out.append(msl[i:m.start()] + "float4(" + msl[m.start():j + 1] + ")")
        i, n = j + 1, n + 1


_SAMPLE_COORD = re.compile(r"\b(\w+)\.sample(?:_compare)?\(\s*\w+\s*,\s*")


def _feeds_coordinates(msl, name):
    """True if a value sampled from texture `name` reaches the coordinates of a 2D texture sample
    (a ramp or remap lookup, which can jump between rows; cube map directions are smooth). Component-level taint over the program's straight-line statements;
    branches are ignored (a write inside one is treated as always happening, which can only miss a
    case if a branch overwrites the tainted value, so writes inside blocks don't clear taint)."""
    tainted, depth = {}, 0
    flat = {m.group(3) for m in _TEX_DECL.finditer(msl) if m.group(1) in ("texture2d", "texture2d_array")}
    src = re.compile(r"\b%s\.(?:sample|read|gather)\(" % re.escape(name))

    def uses(expr):
        if src.search(expr):
            return True
        for m in _SWZ_ANY.finditer(expr):
            comps = set(m.group(2)[1:]) if m.group(2) else set("xyzw")
            if comps & tainted.get(m.group(1), set()):
                return True
        return False
    for line in msl.split("\n"):
        st = line.strip()
        for c in _SAMPLE_COORD.finditer(st):
            if c.group(1) not in flat:
                continue
            j, d = c.end(), 1
            while j < len(st) and d:
                d += {"(": 1, ")": -1}.get(st[j], 0)
                j += 1
            args = st[c.end():j - 1]
            k, d = 0, 0
            while k < len(args) and not (args[k] == "," and d == 0):
                d += {"(": 1, ")": -1}.get(args[k], 0)
                k += 1
            if uses(args[:k]):
                return True
        lhs, eq, rhs = st.partition(" = ")
        lm = _SWZ_ANY.fullmatch(lhs) if eq else None
        if lm:
            comps = set(lm.group(2)[1:]) if lm.group(2) else set("xyzw")
            if uses(rhs):
                tainted.setdefault(lm.group(1), set()).update(comps)
            elif depth == 0:
                tainted[lm.group(1)] = tainted.get(lm.group(1), set()) - comps
        depth += st.count("{") - st.count("}")
    return False


_SWZ_ANY = re.compile(r"\b(u_xlat\w*?\d+|hlslcc_movcTemp)(\.[xyzw]+)?")


def half_textures(msl, shader=None):
    """Returns (msl, textures switched to half). Programs that discard fragments (alpha cutout) are
    left alone: a filtered alpha rounded to 16-bit flips some pixels at the cutout's edge. So are
    textures whose values feed another lookup's coordinates: Hopoo's deferred lighting picks a row of
    its lighting ramp by G-buffer 1's blue channel, and rounded to 16-bit a value on a row boundary
    lands on the next row and recolours a whole surface."""
    n = 0
    if "discard_fragment" in msl:
        return msl, 0
    for m in list(_TEX_DECL.finditer(msl)):
        name = m.group(3)
        if _HALF_TEX_KEEP.search(name) or _feeds_coordinates(msl, name):
            continue
        msl, calls = _wrap_calls(msl, name)
        if calls == 0:
            continue
        msl = msl.replace(m.group(0), m.group(0).replace("<float, access::", "<half, access::", 1), 1)
        n += 1
    return msl, n


# Unity's deferred reflection program draws each probe (and the sky, the default reflection) as a
# layer: colour = cubemap x the probe's HDR decode (unity_SpecCube0_HDR.x is its intensity) x the
# BRDF, alpha = the probe's blend weight from the pixel's distance to its box. Several stages set the
# sky reflection's intensity to 0 (Distant Roost, Titanic Plains, Wetland Aspect), so that full-screen
# layer's colour is always 0. With intensity 0 the program now writes colour 0 and the same alpha,
# computed by the same statements, without the G-buffer reads, cubemap sample and BRDF: identical
# output. RoR2_MAC_REFL_ZERO_SKIP=0 turns it off.
_REFL_POS_END = "    u_xlat0.xyz = u_xlat0.xyz + UnityPerCameraRare.hlslcc_mtx4x4unity_CameraToWorld[3].xyz;\n"
_REFL_ALPHA_TAIL = """    u_xlat1.xyz = u_xlat0.xyz + (-UnityReflectionProbes.unity_SpecCube0_BoxMax.xyz);
    u_xlat0.xyz = (-u_xlat0.xyz) + UnityReflectionProbes.unity_SpecCube0_BoxMin.xyz;
    u_xlat0.xyz = max(u_xlat0.xyz, u_xlat1.xyz);
    u_xlat0.xyz = max(u_xlat0.xyz, float3(0.0, 0.0, 0.0));
    u_xlat0.x = dot(u_xlat0.xyz, u_xlat0.xyz);
    u_xlat0.x = sqrt(u_xlat0.x);
    u_xlat0.x = u_xlat0.x / UnityReflectionProbes.unity_SpecCube1_ProbePosition.w;
    output.SV_Target0.w = (-u_xlat0.x) + 1.0;
    output.SV_Target0.w = clamp(output.SV_Target0.w, 0.0f, 1.0f);
    return output;
"""


def reflection_zero_skip(msl):
    """Returns (msl, 1) for the deferred reflection probe program, (msl, 0) for its other pass; raises
    if the probe program no longer has the expected shape."""
    if "unity_SpecCube0.sample(" not in msl:
        return msl, 0
    if msl.count(_REFL_POS_END) != 1 or not msl.rstrip().endswith(_REFL_ALPHA_TAIL.rstrip() + "\n}") \
            or "u_xlat0.xyz" not in _REFL_ALPHA_TAIL:
        raise ValueError("deferred reflection program no longer matches (reflection_zero_skip in convert.py)")
    # (u_xlat1 is only read after being written in the tail, so the early copy is self-contained)
    early = ("    if (UnityReflectionProbes.unity_SpecCube0_HDR.x == 0.0) {\n"
             "        output.SV_Target0.xyz = float3(0.0, 0.0, 0.0);\n"
             + _REFL_ALPHA_TAIL.replace("\n    ", "\n        ").replace("    u_xlat1", "        u_xlat1", 1) + "    }\n")
    i = msl.index(_REFL_POS_END) + len(_REFL_POS_END)
    return msl[:i] + early + msl[i:], 1



# Per pixel, the same idea: the probe's colour is multiplied by the G-buffer's occlusion (GBuffer0.a) and
# by GBuffer1.a, so wherever either is exactly 0 the colour is exactly 0 and only the blend weight
# (from the pixel's position and the probe's box) is left. An exit right after the G-buffer reads writes
# exactly that, skipping the box projection, the cubemap read and the BRDF. Same output.
# RoR2_MAC_REFL_PIXEL_SKIP=0 turns it off.
_REFL_GB = re.compile(r"    u_xlat2 = (?:float4\()?_CameraGBufferTexture0\.sample\(sampler_CameraGBufferTexture0, u_xlat1\.xy\)\)?;\n"
                      r"    u_xlat3 = (?:float4\()?_CameraGBufferTexture1\.sample\(sampler_CameraGBufferTexture1, u_xlat1\.xy\)\)?;\n"
                      r"    u_xlat1 = (?:float4\()?_CameraGBufferTexture2\.sample\(sampler_CameraGBufferTexture2, u_xlat1\.xy\)\)?;\n")


def reflection_pixel_skip(msl):
    if "unity_SpecCube0.sample(" not in msl:
        return msl, 0
    if "max(u_xlat3.y, u_xlat3.x)" in msl and "u_xlat4.xyz = u_xlat3.www * u_xlat4.xyz;" not in msl:
        return msl, 0   # (Unity's stock copy of the shader in a bundle: other formula; the game uses Hopoo's)
    gb = list(_REFL_GB.finditer(msl))
    tail_at = msl.rfind(_REFL_ALPHA_TAIL)
    mul3 = "    u_xlat4.xyz = u_xlat3.www * u_xlat4.xyz;\n"
    if len(gb) != 1 or tail_at < 0 or "    u_xlat4.xyz = u_xlat2.www * u_xlat4.xyz;\n" not in msl or mul3 not in msl \
            or re.search(r"\n    u_xlat0\.\w*[xyz]\w* = ", msl[gb[0].start():tail_at]) \
            or re.search(r"\n    u_xlat[23]\.\w*w\w* = ", msl[gb[0].end():msl.index(mul3)]):
        raise ValueError("deferred reflection program no longer matches (reflection_pixel_skip in convert.py)")
    early = ("    if (u_xlat2.w == 0.0 || u_xlat3.w == 0.0) {\n"
             "        output.SV_Target0.xyz = float3(0.0, 0.0, 0.0);\n"
             + _REFL_ALPHA_TAIL.replace("\n    ", "\n        ").replace("    u_xlat1", "        u_xlat1", 1) + "    }\n")
    return msl[:gb[0].end()] + early + msl[gb[0].end():], 1


# Hopoo's deferred directional light (Hidden/Internal-DeferredShading, DIRECTIONAL + SHADOWS_SCREEN)
# multiplies everything it adds by one attenuation: the screen-space shadow blended with the shadow
# fade. Where that is exactly 0 (in shadow, near enough not to fade) it adds exactly (0, 0, 0) and alpha
# 1. An exit right after the fade, reading the shadow first, writes exactly that and skips the G-buffer
# reads, the warp-ramp lookups and the lighting math. Same output. RoR2_MAC_LIGHT_SHADOW_SKIP=0 turns it off.
_LIGHT_UV = "    u_xlat1.xy = input.TEXCOORD0.xy / input.TEXCOORD0.ww;\n"
_LIGHT_FADE = "    u_xlat0.x = fma(u_xlat0.x, UnityShadows._LightShadowData.z, UnityShadows._LightShadowData.w);\n    u_xlat0.x = clamp(u_xlat0.x, 0.0f, 1.0f);\n"
_LIGHT_SH = "    u_xlat2 = _ShadowMapTexture.sample(sampler_ShadowMapTexture, u_xlat1.xy);\n"
_LIGHT_ATT = "    u_xlat1.x = (-u_xlat2.x) + 1.0;\n    u_xlat0.x = fma(u_xlat0.x, u_xlat1.x, u_xlat2.x);\n    u_xlat1.xyw = u_xlat0.xxx * FGlobals._LightColor.xyz;\n"


def light_shadow_skip(msl):
    if "_ShadowMapTexture" not in msl or "_LightDir" not in msl or "_LightTexture0" in msl:
        return msl, 0
    ok = all(msl.count(x) == 1 for x in (_LIGHT_UV, _LIGHT_FADE, _LIGHT_SH, _LIGHT_ATT)) and \
        msl.index(_LIGHT_UV) < msl.index(_LIGHT_FADE) < msl.index(_LIGHT_SH) < msl.index(_LIGHT_ATT)
    if ok:
        between = msl[msl.index(_LIGHT_UV) + len(_LIGHT_UV):msl.index(_LIGHT_SH)]
        after = msl[msl.index(_LIGHT_ATT) + len(_LIGHT_ATT):]
        # (u_xlat1.xy is the screen position until the shadow read; everything added is u_xlat1.xyw-scaled)
        if "output.SV_Target0.w = 1.0;" not in after and "exp2(" in after:
            return msl, 0   # (the LDR variant: light written as exp2(-x) for multiplicative blending; the game renders HDR)
        ok = not re.search(r"\n    u_xlat1(\.\w*[xy]\w*)? = ", between) and "output.SV_Target0.w = 1.0;" in after \
            and re.search(r"output\.SV_Target0\.xyz = fma\(u_xlat1\.xyz, u_xlat\d+\.xyz, u_xlat2\.xyz\);", after) \
            and "    u_xlat2.xyz = u_xlat1.xyw * float3(u_xlat11);\n" in after and "    u_xlat1.xyz = u_xlat1.xyw * u_xlat3.xyz;\n" in after
    if not ok:
        raise ValueError("deferred directional light program no longer matches (light_shadow_skip in convert.py)")
    early = ("    { float xlt_sh = _ShadowMapTexture.sample(sampler_ShadowMapTexture, u_xlat1.xy).x;\n"
             "      if (fma(u_xlat0.x, (-xlt_sh) + 1.0, xlt_sh) == 0.0) { output.SV_Target0 = float4(0.0, 0.0, 0.0, 1.0); return output; } }\n")
    i = msl.index(_LIGHT_FADE) + len(_LIGHT_FADE)
    return msl[:i] + early + msl[i:], 1


# Point lights (no cookie, no shadows: what effects and items spawn, many at once in fights): everything
# they add is multiplied by one falloff, read from _LightTextureB0 at a coordinate that only depends on
# the pixel's distance to the light. Where that read is exactly 0 (the outer part of the light's sphere)
# the pass adds exactly (0, 0, 0) and alpha 1; an exit right after the distance, doing the same read
# first, skips the G-buffer reads, the warp-ramp lookups and the lighting math. Same output.
# RoR2_MAC_LIGHT_POINT_SKIP=0 turns it off (as does RoR2_MAC_LIGHT_SHADOW_SKIP=0).
_PT_D = "    u_xlat15 = fma((-u_xlat15), FGlobals._LightPos.w, 1.0);\n"
_PT_ATT = ("    u_xlat2.x = u_xlat15 * u_xlat15;\n    u_xlat15 = fma((-u_xlat2.x), u_xlat15, 1.0);\n"
           "    u_xlat2 = float4(_LightTextureB0.sample(sampler_LightTextureB0, float2(u_xlat15)));\n"
           "    u_xlat2.xyz = u_xlat2.xxx * FGlobals._LightColor.xyz;\n")
_PT_ATT2 = re.compile(re.escape(_PT_ATT).replace(re.escape("float4(_LightTextureB0.sample(sampler_LightTextureB0, float2(u_xlat15)))"),
                                                  r"(?:float4\()?_LightTextureB0\.sample\(sampler_LightTextureB0, float2\(u_xlat15\)\)\)?"))


def light_point_skip(msl):
    if "_LightTextureB0" not in msl or "_LightTexture0" in msl or "_ShadowMapTexture" in msl or "_LightPos" not in msl:
        return msl, 0
    att = list(_PT_ATT2.finditer(msl))
    if msl.count(_PT_D) != 1 or len(att) != 1 or msl.index(_PT_D) > att[0].start():
        raise ValueError("deferred point light program no longer matches (light_point_skip in convert.py)")
    after = msl[att[0].end():]
    if "output.SV_Target0.w = 1.0;" not in after and "exp2(" in after:
        return msl, 0   # (LDR variant)
    between = msl[msl.index(_PT_D) + len(_PT_D):att[0].start()]
    if re.search(r"\n    u_xlat15 = ", between) or "output.SV_Target0.w = 1.0;" not in after \
            or not re.search(r"output\.SV_Target0\.xyz = fma\(u_xlat1\.xyz, u_xlat\d+\.xyz, u_xlat3\.xyz\);", after) \
            or "    u_xlat3.xyz = float3(u_xlat16) * u_xlat2.xyz;\n" not in after or "    u_xlat1.xyz = u_xlat1.xyz * u_xlat2.xyz;\n" not in after:
        raise ValueError("deferred point light program no longer matches (light_point_skip in convert.py)")
    early = ("    if (float(_LightTextureB0.sample(sampler_LightTextureB0, float2(fma((-(u_xlat15 * u_xlat15)), u_xlat15, 1.0))).x) == 0.0) {\n"
             "        output.SV_Target0 = float4(0.0, 0.0, 0.0, 1.0); return output;\n    }\n")
    i = msl.index(_PT_D) + len(_PT_D)
    return msl[:i] + early + msl[i:], 1

# Hopoo's RampFog (the stages' distance fog) is PPv2's only opaque-only effect, so PPv2 copies the
# whole frame to a temporary (killing NaNs) just so the fog can read it and write the camera target.
# On Apple GPUs a fragment program can read the pixel it is writing (programmable blending), so the
# fog reads the camera target's own pixel instead of _MainTex, with the same NaN kill, and
# src/RoR2Mac/MacRampFog.cs drops the copy (identical output, one full-screen pass less). Only when
# MacRampFog binds its 1x1 marker as _MainTex: anything else using the shader (mods' own fog effects,
# e.g. Starstorm 2's SS2RampFog) still gets the program as on Windows.
# RoR2_MAC_RAMPFOG_INPLACE=0 turns it off (build time: both halves are switched together).
_RAMPFOG_READ = re.compile(r"    u_xlat2 = (?:float4\()?_MainTex\.sample\(sampler_MainTex, input\.TEXCOORD0\.xy\)\)?;\n")
_RAMPFOG_SIG = "    Mtl_FragmentIn input [[ stage_in ]])\n"


def rampfog_inplace(msl):
    if len(_RAMPFOG_READ.findall(msl)) != 1 or msl.count(_RAMPFOG_SIG) != 1 or msl.count("_MainTex.sample(") != 1:
        raise ValueError("RampFog fragment program no longer matches (rampfog_inplace in convert.py)")
    # (NaN test on the bits: fast math may fold isnan away)
    m_read = _RAMPFOG_READ.search(msl).group(0)
    read = ("    if (_MainTex.get_width() == 1u) {\n"
            "        u_xlat2 = xlt_framebuffer;\n"
            "        if (any((as_type<uint4>(u_xlat2) & 0x7fffffffu) > 0x7f800000u)) { u_xlat2 = float4(0.0); }\n"
            "    } else {\n"
            "    " + m_read + "    }\n")
    msl = _RAMPFOG_READ.sub(lambda m: read, msl)
    return msl.replace(_RAMPFOG_SIG, "    float4 xlt_framebuffer [[ color(xlt_remap_o[0]) ]],\n" + _RAMPFOG_SIG), 1


# Hopoo's OutlineHighlight composites its outline over the frame in OnRenderImage, which makes Unity copy
# the frame out to a temporary and back every frame (two full-screen copies). src/RoR2Mac/MacOutline.cs
# draws that composite over the camera's own target instead, binding a 1x1 marker texture as _MainTex:
# with the marker bound the program reads the pixel it is writing (programmable blending), otherwise it
# samples _MainTex as before, so the game's own path still works. Same output.
# RoR2_MAC_OUTLINE_INPLACE=0 turns it off (build time: converter, IL patcher and runtime together).
_OUTLINE_READ = re.compile(r"    (u_xlat\d+) = (?:float4\()?_MainTex\.sample\(sampler_MainTex, input\.TEXCOORD0\.xy\)\)?;\n")


_OUTLINE_FILL_UV = "    u_xlat0.xy = input.TEXCOORD1.xy / input.TEXCOORD1.ww;\n"


def outline_inplace(msl):
    if "_OutlineMap" not in msl:
        # The mask pass compares each highlighted renderer with _CameraDepthTexture at its screen position,
        # computed from the clip position and _ProjectionParams.x (render-texture flip). That sign follows
        # Unity's render state, which differs between OnRenderImage and the camera's AfterImageEffects
        # buffers where MacOutline runs it (there it read the depth upside down). The fragment's own
        # position is that screen position in every state: the mask is full screen size (MacOutline only
        # takes over at OutlineHighlight resolution Full), the same size as the depth texture.
        if msl.count(_OUTLINE_FILL_UV) != 1 or msl.count(_RAMPFOG_SIG) != 1 or "_CameraDepthTexture" not in msl:
            raise ValueError("Outline Highlight mask program no longer matches (outline_inplace in convert.py)")
        msl = msl.replace(_OUTLINE_FILL_UV, "    u_xlat0.xy = xlt_fragcoord.xy / float2(_CameraDepthTexture.get_width(), _CameraDepthTexture.get_height());\n")
        return msl.replace(_RAMPFOG_SIG, "    float4 xlt_fragcoord [[ position ]],\n" + _RAMPFOG_SIG), 1
    reads = ("_OutlineMap.sample(sampler_OutlineMap, input.TEXCOORD0.xy)", "_SobelTex.sample(sampler_SobelTex, input.TEXCOORD0.xy)")
    if len(_OUTLINE_READ.findall(msl)) != 1 or msl.count(_RAMPFOG_SIG) != 1 or msl.count("_MainTex.sample(") != 1 \
            or any(msl.count(r) != 1 for r in reads) or msl.count("float4 mtl_FragCoord [[ position ]]") != 1:
        raise ValueError("Outline Highlight composite program no longer matches (outline_inplace in convert.py)")
    msl = _OUTLINE_READ.sub(lambda m: "    %s = (_MainTex.get_width() == 1u) ? xlt_framebuffer : float4(_MainTex.sample(sampler_MainTex, input.TEXCOORD0.xy));\n" % m.group(1), msl)
    # (in place, the mask and the Sobel buffer are read at the fragment's own position: both are full screen size)
    for r in reads:
        msl = msl.replace(r, r.replace("input.TEXCOORD0.xy", "xlt_uv"))
    msl = msl.replace("    Mtl_FragmentOut output;\n", "    Mtl_FragmentOut output;\n    float2 xlt_uv = (_MainTex.get_width() == 1u) ? "
                      "mtl_FragCoord.xy / float2(_OutlineMap.get_width(), _OutlineMap.get_height()) : input.TEXCOORD0.xy;\n", 1)
    return msl.replace(_RAMPFOG_SIG, "    float4 xlt_framebuffer [[ color(xlt_remap_o[0]) ]],\n" + _RAMPFOG_SIG), 1


# With -truehardshadows (src/RoR2Mac/MacHardShadows.cs: filter sizes 0, one sample per loop) each of
# NGSS's PCSS sections (blocker search loop, then a test loop and a filter loop at the pixel's shadow
# coordinate) reduces to: one raw depth read at the shadow coordinate; no blocker -> lit, else one
# compare sample there. In that mode (sample counts below 2 and PCSS filter sizes 0, which only it
# sets) each section is replaced by exactly that, and the blue-noise read that only feeds the sections'
# sampling angles is skipped. The result equals the full sections run with a blocker-search radius of 0;
# the full shader's blocker search is still moved by a tiny per-pixel dither (NGSS keeps the softness
# at least 0.001), so only the edge pixels of a shadow can differ, by that dither. Soft shadows are
# unchanged. Sections whose registers can't be proven unaffected later are left as they are.
# Measured 2026-11-27 (M2, 2560x1440, your settings): Distant Roost 126.0 -> 129.0 fps, Titanic Plains
# unchanged; screenshots within run-to-run noise. (Shelved on 2026-11-24 after an fps test at other
# settings; the 0.055 ms pass time quoted then counted only one GPU nesting level, the pass is ~1 ms.)
# RoR2_MAC_NGSS_HARD_PCSS=0 turns it off.
_HARD_FLAG = ("bool ngss_hard = FGlobals.NGSS_TEST_SAMPLERS_DIR < 2 && FGlobals.NGSS_FILTER_SAMPLERS_DIR < 2 && "
              "FGlobals.NGSS_PCSS_FILTER_DIR_MIN == 0.0 && FGlobals.NGSS_PCSS_FILTER_DIR_MAX == 0.0;")
_SWZ_ALL = re.compile(r"\b(u_xlat[ib]?\d+)(\.[xyzw]+)?")
_TAP_BASE = re.compile(r"(?P<b>u_xlat\d+)\.xy = fma\(u_xlat\d+\.xy, (?:float2\(u_xlat\d+(?:\.x)?\)|u_xlat\d+\.[xyzw]{2}), (?P<base>u_xlat\d+\.[xyzw]{2})\);\n"
                       r"(?:(?:.*\n){0,3}?\s*(?P<c>u_xlat\d+)\.xy = max\((?P=b)\.xy, float2\(0\.0, 0\.0\)\);\n"
                       r"\s*(?P=c)\.xy = min\((?P<lim>float2\(u_xlat\d+(?:\.x)?\)|u_xlat\d+\.[xyzw]{2}), (?P=c)\.xy\);\n)?")
_RAW_TAP = re.compile(r"(?P<s>u_xlat\d+) = _ShadowMapTexture\.sample\(sampler_linear_clamp, (?P<c>u_xlat\d+)\.xy, level\(0\.0\)\);\n"
                      r"\s*u_xlatb\d+ = (?P=s)\.x>=(?P<d>u_xlat\d+(?:\.[xyzw])?);\n")
_CMP_TAP = re.compile(r"_ShadowMapTexture\.sample_compare\(sampler_ShadowMapTexture, (?P<c>u_xlat\d+)\.xy, saturate\((?P<d>u_xlat\d+(?:\.[xyzw])?)\), level\(0\.0\)\)")


def _block_end(s, i):
    """Index just after the brace that closes the one opened at s[i]."""
    depth = 0
    for j in range(i, len(s)):
        if s[j] == "{":
            depth += 1
        elif s[j] == "}":
            depth -= 1
            if depth == 0:
                return j + 1
    raise ValueError("unbalanced braces")
def _tap(body):
    """(base, limit or None, coordinate, depth) of the one sampling tap in a loop body, or None. The
    depth is the receiver depth before the per-sample plane bias (d = z + d), if there is one."""
    b = _TAP_BASE.search(body)
    t = b and (_RAW_TAP.search(body) or _CMP_TAP.search(body))
    if not t or t.group("c") != (b.group("c") or b.group("b")):
        return None
    d = t.group("d")
    bias = re.search(r"\n\s*%s = (?P<z>u_xlat\d+(?:\.[xyzw])?) \+ %s;\n" % (re.escape(d), re.escape(d)), body)
    z = bias.group("z") if bias else d
    if not bias and re.search(r"(?m)^\s*%s(\.\w+)? = " % re.escape(d.split(".")[0]), body):
        return None
    return (b.group("base"), b.group("lim"), t.group("c"), z)


def pcss_hard_sections(msl):
    """Returns (msl, sections rewritten)."""
    sections = []
    for m in re.finditer(r"while\(true\)\{", msl):
        end = _block_end(msl, m.end() - 1)
        body = msl[m.end():end]
        if "sampler_linear_clamp" in body:
            sections.append((m.start(), end))
    if not sections:
        return msl, 0
    done, total = 0, len(sections)
    for start, loop_end in reversed(sections):
        body = msl[start:loop_end]
        t = _tap(body)
        if not t or not _RAW_TAP.search(body):
            continue
        base, lim, _, z = t
        # statements, then if(..){ <test and filter loops> } else { R = 1.0; }
        cond = re.compile(r"(?:[ \t]*u_xlat\w+(?:\.\w+)? = [^\n{}]*;\n)*[ \t]*if\(u_xlatb\d+(?:\.[xyzw])?\)\{").match(msl, loop_end + 1)
        if not cond:
            continue
        if_end = _block_end(msl, cond.end() - 1)
        tail = re.compile(r" else \{\n\s*(?P<r>u_xlat\d+(?:\.x)?) = 1\.0;\n\s*\}").match(msl, if_end)
        if not tail:
            continue
        r, sec_end = tail.group("r"), tail.end()
        section = msl[start:sec_end]
        inputs = set(re.findall(r"u_xlat\d+", base + (lim or "") + z))
        written = {}
        for line in section.split("\n"):
            lhs, eq, _ = line.strip().partition(" = ")
            lm = _SWZ_ALL.match(lhs) if eq else None
            if lm:
                written.setdefault(lm.group(1), set()).update(lm.group(2)[1:] if lm.group(2) else "xyzw")
        # every loop's tap is the same tap (base, limit, depth), and its inputs don't change before the
        # last loop ends
        spans = [(x.start(), _block_end(section, x.end() - 1)) for x in re.finditer(r"while\(true\)\{", section)]
        loops = [section[a:b] for a, b in spans]
        if not _CMP_TAP.search(section) or any(_tap(lp) is None or _tap(lp)[:2] != (base, lim) or _tap(lp)[3] != z for lp in loops):
            continue
        if re.search(r"(?m)^\s*(%s)(\.\w+)? = " % "|".join(sorted(inputs)), section[:spans[-1][1]]):
            continue
        rr = r.split(".")[0]
        stale = {k: v for k, v in written.items() if k != rr}
        if r == rr:
            pass
        else:
            stale[rr] = written.get(rr, set()) - set(r.split(".")[1])
        fn_end = msl.rfind("\n}")
        if _reads_stale(msl[sec_end:fn_end], stale, _SWZ_ALL):
            continue
        hard = ("if (ngss_hard) {\n"
                "    float2 ngss_hc = %s;\n"
                "    %s = (_ShadowMapTexture.sample(sampler_linear_clamp, ngss_hc, level(0.0)) >= %s) ? "
                "_ShadowMapTexture.sample_compare(sampler_ShadowMapTexture, ngss_hc, saturate(%s), level(0.0)) : 1.0;\n"
                "} else {\n" % ("min(%s, max(%s, float2(0.0, 0.0)))" % (lim, base) if lim else base, r, z, z))
        msl = msl[:start] + hard + section + "\n}" + msl[sec_end:]
        done += 1
    if done:
        msl = msl.replace("    Mtl_FragmentOut output;\n", "    Mtl_FragmentOut output;\n    " + _HARD_FLAG + "\n", 1)
        if done == total:
            msl, nb = re.subn(r"(u_xlat\d+) = (_BlueNoiseTextureDir\.sample\([^;]*\));", r"\1 = ngss_hard ? float4(0.0) : \2;", msl)
            if nb > 1:
                raise ValueError("NGSS hard sections: %d blue-noise reads" % nb)
    return msl, done



# PPv2's Uber pass reads the frame from a copy PPv2 makes first only to replace NaN pixels with 0
# (PostProcessLayer.Render, stopNaNPropagation). In the variants without lens distortion or chromatic
# aberration Uber reads the frame once, at its own pixel. Those now replace a NaN pixel with 0 right
# after that read (the same test as the copy's; repeating it on an already clean copy changes nothing),
# and with a 1x1 marker bound as _MainTex they read the pixel they are writing instead
# (programmable blending): src/RoR2Mac/MacUber.cs then leaves the copy out when nothing else reads the
# frame first, and draws Uber over the camera target itself when it is also Uber's destination.
# RoR2_MAC_UBER_INPLACE=0 turns it off (build time: converter, IL patcher and runtime together).
_UBER_READ = re.compile(r"    (u_xlat\d+) = (?:float4\()?_MainTex\.sample\(sampler_MainTex, input\.TEXCOORD1\.xy\)\)?;\n")
_UBER_OTHER_READS = ("DISTORT", "CHROMATIC_ABERRATION", "CHROMATIC_ABERRATION_LOW")


def uber_inplace(msl, kws):
    reads = msl.count("_MainTex.sample(")
    plain = _UBER_READ.findall(msl)
    if reads == 1 and len(plain) == 1 and msl.count(_RAMPFOG_SIG) == 1:
        r = plain[0]
        msl = _UBER_READ.sub(lambda m: (
            "    %s = (_MainTex.get_width() == 1u) ? xlt_framebuffer : float4(_MainTex.sample(sampler_MainTex, input.TEXCOORD1.xy));\n"
            "    if (any((as_type<uint4>(%s) & 0x7fffffffu) > 0x7f800000u)) { %s = float4(0.0); }\n") % (r, r, r), msl)
        return msl.replace(_RAMPFOG_SIG, "    float4 xlt_framebuffer [[ color(xlt_remap_o[0]) ]],\n" + _RAMPFOG_SIG), 1
    if not any(k in kws for k in _UBER_OTHER_READS):
        raise ValueError("Uber variant %s no longer reads the frame once at its own pixel (uber_inplace in convert.py)" % "+".join(kws))
    return msl, 0

MSL_FIXUPS = {
    "UI/Healthbar": [(r"output\.TEXCOORD2 = (u_xlat\d\.x) / VGlobals\._Rect\.y;",
                      r"output.TEXCOORD2 = (VGlobals._Rect.y == 0.0) ? 0.5 : (\1 / VGlobals._Rect.y);")],
}  # keep each decompressed blob segment modest
EMPTY_COMMON = {k: [] for k in ("m_VectorParams", "m_MatrixParams", "m_TextureParams", "m_BufferParams",
                                "m_ConstantBuffers", "m_ConstantBufferBindings", "m_UAVParams", "m_Samplers")}


def blob_entries(t, pi):
    blob = bytes(t["compressedBlob"])
    segs = [lz4.block.decompress(blob[o:o + c], uncompressed_size=d)
            for o, c, d in zip(t["offsets"][pi], t["compressedLengths"][pi], t["decompressedLengths"][pi])]
    return U.entries(segs)


class Job:
    __slots__ = ("key", "dxbc_path", "metal_path", "json_path", "checked_path", "ok", "reason", "tess")


def toolchain_id(translator):
    """Identity of the translator build (see build.sh), so the cache never mixes translator versions."""
    stamp = os.path.join(os.path.dirname(os.path.abspath(translator)), ".toolchain-id")
    if os.path.exists(stamp):
        return open(stamp).read().strip()
    with open(translator, "rb") as f:
        return hashlib.sha256(f.read()).hexdigest()[:16]


class Converter:
    def __init__(self, work, translator, checker=None):
        self.work, self.translator, self.checker = work, translator, checker
        self.toolchain = toolchain_id(translator)
        self.jobs = {}
        self.stats = collections.Counter()
        self.failures, self.file = [], None
        self.barycentric = {}  # (id(shader), subshader, pass) -> fragment input fed by [[barycentric_coord]]
        os.makedirs(work, exist_ok=True)

    def optional(self, env, fn, *args):
        """Run an optional rewrite (a speed-up with its own off switch, env). With
        RoR2_MAC_ALLOW_UNTESTED=1 a rewrite that no longer matches this game version keeps the plain
        translation and is recorded (stats "skipped optional rewrite: <env>"); otherwise it fails as before."""
        try:
            if os.environ.get("RoR2_MAC_TEST_BREAK") in (env, "shader:" + env):   # (testing the tolerant path)
                raise ValueError("RoR2_MAC_TEST_BREAK=" + env)
            return fn(*args)
        except ValueError:
            if not TOLERANT:
                raise
            self.stats["skipped optional rewrite: " + env] += 1
            return args[0], 0

    def fail(self, shader, kind, reason, stage=None, keywords=None):
        self.failures.append(report.failure(self.file, shader, kind, reason, stage, keywords))

    def job_for(self, fixed_dxbc):
        key = hashlib.sha1(self.toolchain.encode() + b"\0" + fixed_dxbc).hexdigest()
        if key not in self.jobs:
            j = Job()
            j.key, j.reason, j.tess = key, None, None
            j.dxbc_path = os.path.join(self.work, key + ".dxbc")
            j.metal_path = os.path.join(self.work, key + ".metal")
            j.json_path = os.path.join(self.work, key + ".json")
            j.checked_path = os.path.join(self.work, key + ".checked")
            j.ok = os.path.exists(j.metal_path) and os.path.exists(j.json_path)
            if not j.ok:
                tmp = "%s.%d" % (j.dxbc_path, os.getpid())
                with open(tmp, "wb") as f:
                    f.write(fixed_dxbc)
                os.replace(tmp, j.dxbc_path)
            self.jobs[key] = j
        return self.jobs[key]

    def tess_job_for(self, stages, patches):
        """One translation of a vertex+hull+domain program set into Unity's single Metal tessellation
        program (dxbc2msl tess mode)."""
        key = hashlib.sha1(self.toolchain.encode() + b"\0tess%d\0" % patches + b"\0".join(stages)).hexdigest()
        if key not in self.jobs:
            j = Job()
            j.key, j.reason = key, None
            j.dxbc_path = os.path.join(self.work, key + ".dxbc")
            j.metal_path = os.path.join(self.work, key + ".metal")
            j.json_path = os.path.join(self.work, key + ".json")
            j.checked_path = os.path.join(self.work, key + ".checked")
            j.tess = (tuple(os.path.join(self.work, "%s.%s.dxbc" % (key, n)) for n in ("vs", "hs", "ds")), patches)
            j.ok = os.path.exists(j.metal_path) and os.path.exists(j.json_path)
            if not j.ok:
                for path, data in zip(j.tess[0], stages):
                    with open("%s.%d" % (path, os.getpid()), "wb") as f:
                        f.write(data)
                    os.replace("%s.%d" % (path, os.getpid()), path)
            self.jobs[key] = j
        return self.jobs[key]

    def plan_tess(self, t, entries, p, names):
        """Plan a tessellated pass: on Metal Unity keeps no hull/domain programs; each vertex variant
        becomes one program holding the vertex function, the hull stage as a patch kernel and the
        domain stage as the post-tessellation vertex entry. Each vertex variant is paired with the
        hull and domain variants whose keywords are the largest subset of its own (stages only keep
        the keywords they use). Returns [(li, sub, d3d_prog, params, chunks, job)] or None."""
        def variants(stage):
            prog, out = p[stage], []
            common = R.params_from_common(prog["m_CommonParameters"], names)
            for li, lst in enumerate(prog["m_PlayerSubPrograms"]):
                for k, sub in enumerate(lst):
                    d3d = U.parse_program(entries[sub["m_BlobIndex"]])
                    params = R.merge(common, U.parse_params(entries[prog["m_ParameterBlobIndices"][li][k]]))
                    out.append((frozenset(d3d["keywords"]), li, sub, d3d, params))
            return out

        def best(kw, cands):
            fits = [c for c in cands if c[0] <= kw]
            if not fits:
                return None
            top = max(len(c[0]) for c in fits)
            fits = [c for c in fits if len(c[0]) == top]
            return fits[0] if len(fits) == 1 else None

        hulls, domains = variants("progHull"), variants("progDomain")
        out = []
        for kw, li, sub, d3d, params in variants("progVertex"):
            h, d = best(kw, hulls), best(kw, domains)
            if h is None or d is None:
                return None
            stages = [(d3d, params), (h[3], h[4]), (d[3], d[4])]
            # Built-in cbuffers (UnityPerDraw, ...) have one layout; HLSLcc declares a struct once per
            # library, so every stage describes the members any stage uses. Each stage's own $Globals
            # gets its own buffer (D3D lays them out per stage).
            union = {}
            for _, prm in stages:
                for g in prm["groups"]:
                    if g["name"] not in ("", "$Globals"):
                        union.setdefault(g["name"], []).append(g)
            fixed, chunks0 = [], None
            for i, (dp, prm) in enumerate(stages):
                extra = {"groups": [g for n in [x["name"] for x in prm["groups"]] for g in union.get(n, [])], "bindings": []}
                prm = R.merge(prm, extra)
                if i:
                    gname = ("HGlobals", "DGlobals")[i - 1]
                    prm = {"groups": [dict(g, name=gname) if g["name"] == "$Globals" else g for g in prm["groups"]],
                           "bindings": [dict(b, name=gname) if b["kind"] == 1 and b["name"] == "$Globals" else b
                                        for b in prm["bindings"]]}
                dx = dp["code"][dp["code"].find(b"DXBC"):]
                major, minor, ptype, chunks = R.dxbc_info(dx)
                if i == 0:
                    chunks0 = chunks
                if i == 1:
                    cps = hull_output_control_points(chunks)
                fixed.append(R.with_rdef(dx, R.build_rdef(prm, major, minor, ptype)))
            if not cps:
                return None
            patches = max(1, 32 // cps)  # Unity: 10 patches per threadgroup for 3 control points
            allp = R.merge(R.merge(params, h[4]), d[4])
            out.append((li, sub, d3d, allp, chunks0, self.tess_job_for(fixed, patches)))
        return out

    def plan_shader(self, t):
        """Phase 1: work out every subprogram's translation job. Returns a plan or None."""
        if D3D11 not in t["platforms"]:
            return None
        # Mod bundles may come from another Unity version (e.g. 2019.4, before the game moved to 2021.3),
        # whose shader data is laid out differently. Such a shader with no passes is an empty placeholder
        # (mods swap in the game's own shader at run time): nothing to translate. Any other is left as it was.
        passes = [p for ss in t["m_ParsedForm"]["m_SubShaders"] for p in ss["m_Passes"]]
        if "stageCounts" not in t or any("m_PlayerSubPrograms" not in p[st] for p in passes
                                         for st in ("progVertex", "progFragment") if p.get(st)):
            if passes:
                self.fail(t["m_ParsedForm"]["m_Name"], "shader",
                          "left as it was: made with another Unity version (this converter reads Unity 2021.3 shaders)")
            return None
        if KEEP_D3D11:
            if METAL in t["platforms"]:
                return None   # (already has Metal programs, e.g. converted before)
            if t["platforms"] != [D3D11]:
                self.fail(t["m_ParsedForm"]["m_Name"], "shader", "left as it was: D3D11 shared with other platforms")
                return None
            if any(p.get(st) and any(p[st]["m_PlayerSubPrograms"]) for ss in t["m_ParsedForm"]["m_SubShaders"]
                   for p in ss["m_Passes"] for st in OTHER_STAGES):
                self.fail(t["m_ParsedForm"]["m_Name"], "shader", "left as it was: geometry or tessellation stage")
                return None
        pi = t["platforms"].index(D3D11)
        entries = blob_entries(t, pi)
        plan = []
        for si, ss in enumerate(t["m_ParsedForm"]["m_SubShaders"]):
            for pj, p in enumerate(ss["m_Passes"]):
                extra = [st for st in OTHER_STAGES if p.get(st) and any(p[st]["m_PlayerSubPrograms"])]
                name = t["m_ParsedForm"]["m_Name"]
                if extra == ["progGeometry"] and name in BARYCENTRIC_GS:
                    gs = p["progGeometry"]
                    sems = set()
                    for lst in gs["m_PlayerSubPrograms"]:
                        for sub in lst:
                            prog = U.parse_program(entries[sub["m_BlobIndex"]])
                            dx = prog["code"][prog["code"].find(b"DXBC"):]
                            sems.add(gs_barycentric_output(R.dxbc_info(dx)[3]))
                    if len(sems) != 1 or None in sems:
                        self.fail(name, "shader", "geometry stage is no longer a barycentric passthrough "
                                  "(BARYCENTRIC_GS in convert.py)", "progGeometry", "")
                        continue
                    self.barycentric[(id(t), si, pj)] = sems.pop()  # fragment input to replace
                    gs["m_PlayerSubPrograms"] = [[] for _ in gs["m_PlayerSubPrograms"]]
                    gs["m_ParameterBlobIndices"] = [[] for _ in gs["m_ParameterBlobIndices"]]
                    self.stats["geometry stage replaced by barycentrics"] += 1
                    extra = []
                tess_vertex = None
                # Tessellated passes (Calm Water [DX11]): vertex, hull and domain become one Metal
                # tessellation program. The shader's Fallback is not a substitute (it mixes the depth
                # colour differently; Commencement's water came out white), so a pass that can't be
                # translated fails the build.
                if sorted(extra) == ["progDomain", "progHull"]:
                    tess_vertex = self.plan_tess(t, entries, p, {i: n for n, i in p["m_NameIndices"]})
                    if tess_vertex is None:
                        self.fail(name, "shader", "tessellation variants could not be paired", "progHull", "")
                        continue
                    for st in ("progHull", "progDomain"):
                        p[st]["m_PlayerSubPrograms"] = [[] for _ in p[st]["m_PlayerSubPrograms"]]
                        p[st]["m_ParameterBlobIndices"] = [[] for _ in p[st]["m_ParameterBlobIndices"]]
                    self.stats["tessellated pass converted"] += 1
                    extra = []
                if extra:
                    # Geometry/tessellation stages have no HLSLcc Metal path here: leave the pass
                    # without Metal programs so Unity skips the subshader and uses the fallback.
                    self.stats["pass disabled (%s: %s)" % ("+".join(extra), name)] += 1
                    continue
                names = {i: n for n, i in p["m_NameIndices"]}
                for li, sub, d3d_prog, params, chunks, job in tess_vertex or ():
                    plan.append((si, pj, "progVertex", li, sub, metal.METAL_VS, d3d_prog, params, chunks, job))
                for stage, (d3d_types, mtype) in STAGE_TYPES.items():
                    if tess_vertex is not None and stage == "progVertex":
                        continue
                    prog = p[stage]
                    common = R.params_from_common(prog["m_CommonParameters"], names)
                    for li, lst in enumerate(prog["m_PlayerSubPrograms"]):
                        for k, sub in enumerate(lst):
                            if sub["m_GpuProgramType"] not in d3d_types:
                                continue
                            pidx = prog["m_ParameterBlobIndices"][li][k]
                            d3d_prog = U.parse_program(entries[sub["m_BlobIndex"]])
                            params = R.merge(common, U.parse_params(entries[pidx]))
                            dx = d3d_prog["code"][d3d_prog["code"].find(b"DXBC"):]
                            major, minor, ptype, chunks = R.dxbc_info(dx)
                            fixed = R.with_rdef(dx, R.build_rdef(params, major, minor, ptype))
                            plan.append((si, pj, stage, li, sub, mtype, d3d_prog, params, chunks,
                                         self.job_for(fixed)))
        return plan

    def plan_compute(self, t):
        """Translation jobs for every D3D11 kernel variant of a ComputeShader."""
        variants = [v for v in t["variants"] if v["targetRenderer"] == compute.D3D11_RENDERER]
        if not variants or (KEEP_D3D11 and any(v["targetRenderer"] == compute.METAL_RENDERER for v in t["variants"])):
            return None
        plan = []
        for vi, v in enumerate(t["variants"]):
            if v["targetRenderer"] != compute.D3D11_RENDERER:
                continue
            for ki, k in enumerate(v["kernels"]):
                for mi, (kw, kv) in enumerate(k["variantMap"]):
                    plan.append((vi, ki, mi, self.job_for(compute.fixed_dxbc(v, kv))))
        return plan

    def build_compute(self, t, plan):
        """Replace D3D11 compute variants with Metal ones."""
        failed = False
        msl_by_cb = collections.defaultdict(dict)
        new_kernels = {}
        for vi, ki, mi, job in plan:
            kv = t["variants"][vi]["kernels"][ki]["variantMap"][mi][1]
            if not job.ok:
                self.fail(t["m_Name"], "compute", job.reason or "translate failed", "kernel %d variant %d" % (ki, mi))
                failed = True
                break
            msl = open(job.metal_path).read()
            refl = json.load(open(job.json_path))
            try:
                new_kernels[(vi, ki, mi)] = compute.metal_kernel(kv, msl, refl)
            except Exception as e:  # noqa: BLE001
                print("  compute %s: %s" % (t["m_Name"], e), file=sys.stderr)
                self.fail(t["m_Name"], "compute", "%s: %s" % (type(e).__name__, e), "kernel %d" % ki)
                failed = True
                break
            for r in refl:
                if r["kind"] == "cbuffer":
                    msl_by_cb[vi].setdefault(r["name"], msl)
        if failed:
            self.stats["compute shader left as-is"] += 1
            return None
        added = []
        for vi, v in enumerate(t["variants"]):
            if v["targetRenderer"] != compute.D3D11_RENDERER:
                continue
            if KEEP_D3D11:   # (Metal as an added variant; the D3D11 one stays)
                v = copy.deepcopy(v); added.append(v)
            for ki, k in enumerate(v["kernels"]):
                k["variantMap"] = [[kw, new_kernels[(vi, ki, mi)]] for mi, (kw, _) in enumerate(k["variantMap"])]
            v["constantBuffers"] = compute.metal_cbuffers(v, msl_by_cb[vi])
            v["targetRenderer"] = compute.METAL_RENDERER
            self.stats["compute kernels converted"] += sum(len(k["variantMap"]) for k in v["kernels"])
        t["variants"] = t["variants"] + added
        self.stats["compute shaders"] += 1
        return t

    def run_jobs(self):
        """Phase 2: translate all pending jobs in one batch process (restarting after crashes)."""
        pending = [j for j in self.jobs.values() if not j.ok]
        while pending:
            proc = subprocess.Popen([self.translator, "--batch"], stdin=subprocess.PIPE,
                                    stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
            pid = os.getpid()
            lines = "".join(("tess\t%s\t%s\t%s\t%d\t%s.%d\t%s.%d\n" % (j.tess[0] + (j.tess[1], j.metal_path, pid, j.json_path, pid))
                             if j.tess else "%s\t%s.%d\t%s.%d\n" % (j.dxbc_path, j.metal_path, pid, j.json_path, pid))
                            for j in pending)
            out, _ = proc.communicate(lines)
            done = 0
            for line in out.splitlines():
                status, n = line.split()
                j = pending[int(n)]
                j.ok = status == "ok"
                if not j.ok:
                    j.reason = "translate failed"
                if j.ok:  # publish atomically; other workers may share the cache
                    os.replace("%s.%d" % (j.metal_path, pid), j.metal_path)
                    os.replace("%s.%d" % (j.json_path, pid), j.json_path)
                done = int(n) + 1
            if done < len(pending):  # translator crashed on pending[done]
                pending[done].ok = False
                pending[done].reason = "translator crashed"
                self.stats["translator crash"] += 1
                pending = pending[done + 1:]
            else:
                pending = []

    def check_jobs(self, batch=100, procs=2):
        """Phase 2b: compile every translation not checked before with the runtime Metal compiler
        (mslcheck). A pass is remembered next to the cache entry; a failure drops the program."""
        if not self.checker:
            self.stats["metal check skipped"] += 1
            return
        pending = [j for j in self.jobs.values() if j.ok and not os.path.exists(j.checked_path)]
        batches = [pending[i:i + batch] for i in range(0, len(pending), batch)]
        while batches:
            running = []
            for b in batches[:procs]:
                p = subprocess.Popen([self.checker] + [j.metal_path for j in b], stdout=subprocess.PIPE,
                                     stderr=subprocess.STDOUT, text=True)
                running.append((b, p))
            batches = batches[procs:]
            for b, p in running:
                out, _ = p.communicate()
                failed, cur = {}, None
                for line in out.splitlines():
                    if line.startswith("FAIL "):
                        cur = line[5:].strip()
                        failed[cur] = []
                    elif line.startswith("checked "):
                        cur = None
                    elif cur is not None and line.strip():
                        failed[cur].append(line.strip())
                if p.returncode not in (0, 1) or ("checked %d" % len(b)) not in out:
                    failed.update({j.metal_path: ["mslcheck exited with %s" % p.returncode] for j in b
                                   if j.metal_path not in failed})
                for j in b:
                    if j.metal_path in failed:
                        j.ok = False
                        msg = next((m for m in failed[j.metal_path] if "error" in m), None) or \
                            (failed[j.metal_path] or ["no entry point"])[0]
                        j.reason = "Metal compiler: " + msg[:300]
                        self.stats["metal check failed"] += 1
                    else:
                        open(j.checked_path, "w").close()
                        self.stats["metal checked"] += 1

    def build_shader(self, t, plan):
        """Phase 3: replace D3D11 platform data with Metal subprograms."""
        # (keep mode: D3D11's parameter indices change first, so the lists Metal is added to have them)
        d3d_blob = self.keep_d3d11(t) if KEEP_D3D11 else None
        out_entries, cache = [], {}
        # Subshaders whose passes still need a geometry stage (not the barycentric pass-throughs above)
        # can't run on Metal here. A subshader whose passes merely have no Metal programs still counts
        # as supported, so Unity would draw it as nothing: drop them so Unity uses the Fallback.
        unsupported_subshaders = [si for si, ss in enumerate(t["m_ParsedForm"]["m_SubShaders"])
                     if any(any(p.get(st) and any(p[st]["m_PlayerSubPrograms"]) for st in OTHER_STAGES) for p in ss["m_Passes"])]

        def add(entry):
            if entry not in cache:
                cache[entry] = len(out_entries)
                out_entries.append(entry)
            return cache[entry]

        name = t["m_ParsedForm"]["m_Name"]

        def keywords(si, pj, sub):
            names = {i: n for n, i in t["m_ParsedForm"]["m_SubShaders"][si]["m_Passes"][pj]["m_NameIndices"]}
            kw = t["m_ParsedForm"].get("m_KeywordNames") or []   # (2021.2+: keywords index the shader's own list)
            return [kw[k] if k < len(kw) else names.get(k, str(k)) for k in sub["m_KeywordIndices"]]

        fixups_applied = 0
        new_lists = {}
        for (si, pj, stage, li, sub, mtype, d3d_prog, params, chunks, job) in plan:
            key = (si, pj, stage)
            if key not in new_lists:
                stage_obj = t["m_ParsedForm"]["m_SubShaders"][si]["m_Passes"][pj][stage]
                if KEEP_D3D11:   # (the D3D11 entries stay; Metal's are added to the same lists)
                    new_lists[key] = ([list(x) for x in stage_obj["m_PlayerSubPrograms"]],
                                      [list(x) for x in stage_obj["m_ParameterBlobIndices"]])
                else:
                    new_lists[key] = ([[] for _ in stage_obj["m_PlayerSubPrograms"]],
                                      [[] for _ in stage_obj["m_PlayerSubPrograms"]])
            if not job.ok:
                self.stats["variant dropped (translate failed: %s)" % t["m_ParsedForm"]["m_Name"]] += 1
                self.fail(name, "shader", job.reason or "translate failed", stage, keywords(si, pj, sub))
                continue
            try:
                msl = open(job.metal_path).read()
                for pat, rep in MSL_FIXUPS.get(t["m_ParsedForm"]["m_Name"], ()):
                    msl, n = re.subn(pat, rep, msl)
                    self.stats["msl fixups applied"] += n
                    fixups_applied += n
                if stage == "progFragment" and t["m_ParsedForm"]["m_Name"] in SPIRAL_SHADERS \
                        and os.environ.get("RoR2_MAC_NGSS_SPIRAL", "1") != "0":
                    msl, n = self.optional("RoR2_MAC_NGSS_SPIRAL", ngss_spiral, msl)
                    self.stats["NGSS spiral loops rotated"] += n
                if stage == "progFragment" and t["m_ParsedForm"]["m_Name"] in SPIRAL_SHADERS \
                        and os.environ.get("RoR2_MAC_NGSS_CASCADE_EXIT", "1") != "0":
                    msl, n = self.optional("RoR2_MAC_NGSS_CASCADE_EXIT", outside_cascades_exit, msl)   # (variants selecting cascades by view depth have no such test)
                    self.stats["NGSS outside-cascade exits"] += n
                if stage == "progFragment" and t["m_ParsedForm"]["m_Name"] in SPIRAL_SHADERS \
                        and os.environ.get("RoR2_MAC_NGSS_HARD_FLOOR", "1") != "0":
                    msl, n = self.optional("RoR2_MAC_NGSS_HARD_FLOOR", ngss_count_floor, msl)
                    self.stats["NGSS sample-count floors for hard mode"] += n
                if stage == "progFragment" and t["m_ParsedForm"]["m_Name"] in SPIRAL_SHADERS \
                        and os.environ.get("RoR2_MAC_NGSS_ONE_CASCADE", "1") != "0":
                    msl, n = self.optional("RoR2_MAC_NGSS_ONE_CASCADE", one_cascade_transform, msl)
                    self.stats["NGSS single-cascade transforms"] += n
                if stage == "progFragment" and t["m_ParsedForm"]["m_Name"] in SPIRAL_SHADERS \
                        and os.environ.get("RoR2_MAC_NGSS_HARD_PCSS", "1") != "0":
                    msl, n = self.optional("RoR2_MAC_NGSS_HARD_PCSS", pcss_hard_sections, msl)
                    self.stats["NGSS hard-mode PCSS sections"] += n
                if os.environ.get("RoR2_MAC_REFL_ZERO_SKIP", "1") != "0" and stage == "progFragment" \
                        and name == "Hidden/Internal-DeferredReflections":
                    msl, n = self.optional("RoR2_MAC_REFL_ZERO_SKIP", reflection_zero_skip, msl)
                    self.stats["deferred reflections: skip at intensity 0"] += n
                if os.environ.get("RoR2_MAC_REFL_PIXEL_SKIP", "1") != "0" and stage == "progFragment" \
                        and name == "Hidden/Internal-DeferredReflections":
                    msl, n = self.optional("RoR2_MAC_REFL_PIXEL_SKIP", reflection_pixel_skip, msl)
                    self.stats["deferred reflections: skip pixels with occlusion or GBuffer1.a 0"] += n
                if os.environ.get("RoR2_MAC_LIGHT_SHADOW_SKIP", "1") != "0" and stage == "progFragment" \
                        and name == "Hidden/Internal-DeferredShading":
                    msl, n = self.optional("RoR2_MAC_LIGHT_SHADOW_SKIP", light_shadow_skip, msl)
                    self.stats["deferred directional light: skip pixels fully in shadow"] += n
                    if os.environ.get("RoR2_MAC_LIGHT_POINT_SKIP", "1") != "0":
                        msl, n = self.optional("RoR2_MAC_LIGHT_POINT_SKIP", light_point_skip, msl)
                        self.stats["deferred point light: skip pixels its falloff reads as 0"] += n
                if os.environ.get("RoR2_MAC_HALF_TEX", "1") != "0" and stage == "progFragment":
                    msl, n = self.optional("RoR2_MAC_HALF_TEX", half_textures, msl, name)
                    self.stats["textures sampled as half"] += n
                if os.environ.get("RoR2_MAC_RAMPFOG_INPLACE", "1") != "0" and stage == "progFragment" \
                        and name == "Hidden/PostProcess/RampFog":
                    msl, n = self.optional("RoR2_MAC_RAMPFOG_INPLACE", rampfog_inplace, msl)
                    self.stats["RampFog reads its own pixel"] += n
                if os.environ.get("RoR2_MAC_UBER_INPLACE", "1") != "0" and stage == "progFragment" \
                        and name == "Hidden/PostProcessing/Uber":
                    msl, n = self.optional("RoR2_MAC_UBER_INPLACE", uber_inplace, msl, keywords(si, pj, sub))
                    self.stats["Uber: NaN kill in its read, can read its own pixel"] += n
                if os.environ.get("RoR2_MAC_OUTLINE_INPLACE", "1") != "0" and stage == "progFragment" \
                        and name == "Hopoo Games/Internal/Outline Highlight":
                    msl, n = self.optional("RoR2_MAC_OUTLINE_INPLACE", outline_inplace, msl)
                    self.stats["Outline Highlight: composite can read its own pixel, mask by fragment position"] += n
                sem = self.barycentric.get((id(t), si, pj))
                if sem and stage == "progFragment":
                    msl, n = re.subn(r"\[\[ user\(%s\) \]\]" % sem, "[[ barycentric_coord, center_perspective ]]", msl)
                    # (a depth-only pass's fragment program reads no inputs at all)
                    if n > 1 or (n == 0 and "user(%s)" % sem in msl):
                        raise ValueError("fragment input %s not replaced by barycentrics" % sem)
                dump = os.environ.get("RoR2_MAC_DUMP_MSL")   # <dir>[:<shader name>]: write final MSL (debugging)
                if dump:
                    ddir, _, dname = dump.partition(":")
                    if not dname or dname == name:
                        os.makedirs(ddir, exist_ok=True)
                        pname = t["m_ParsedForm"]["m_SubShaders"][si]["m_Passes"][pj].get("m_State", {}).get("m_Name", "")
                        tag = "%s-%d-%d-%s-%s-%d-%s" % (re.sub(r"\W+", "_", name), si, pj, re.sub(r"\W+", "_", pname) or "pass", stage, li, "+".join(keywords(si, pj, sub)) or "none")
                        open(os.path.join(ddir, tag[:200] + ".metal"), "w").write(msl)
                refl = json.load(open(job.json_path))
                tess = None
                if job.tess:
                    if os.environ.get("RoR2_MAC_WATER_FLAT_TESS", "1") != "0":
                        msl, n = self.optional("RoR2_MAC_WATER_FLAT_TESS", flat_tessellation, msl)
                        self.stats["tessellation factor 1 (no displacement)"] += n
                    msl, refl, tess = tess_program(msl, refl)
                    self.stats["tessellated vertex program"] += 1
                chans = metal.map_channels(d3d_prog["channels"], chunks,
                                           [r for r in refl if r.get("stage", "vertex") == "vertex"])
                if job.tess:
                    msl, chans = tess_all_channels(msl, chans)
                prog_e = metal.program_entry(mtype, d3d_prog, msl, chans, tess)
                param_e = metal.param_entry(msl, refl, params)
            except Exception as e:  # noqa: BLE001 - report and drop the variant
                self.stats["variant dropped (%s)" % type(e).__name__] += 1
                if self.stats["variant dropped (%s)" % type(e).__name__] <= 3:
                    print("  drop:", e, file=sys.stderr)
                self.fail(name, "shader", "%s: %s" % (type(e).__name__, e), stage, keywords(si, pj, sub))
                continue
            subs, pidx = new_lists[key]
            subs[li].append({"m_BlobIndex": add(prog_e), "m_KeywordIndices": sub["m_KeywordIndices"],
                             "m_ShaderRequirements": sub["m_ShaderRequirements"], "m_GpuProgramType": mtype})
            pidx[li].append(add(param_e))
            self.stats["variant converted"] += 1
        # A fixup that no longer matches (the game's shader changed) would bring back the bug it fixes
        if name in MSL_FIXUPS and plan and fixups_applied == 0:
            self.fail(name, "shader", "MSL fixup no longer matches the translated shader (see MSL_FIXUPS)")

        for ss in t["m_ParsedForm"]["m_SubShaders"]:
            for p in ss["m_Passes"]:
                if KEEP_D3D11:
                    p["m_Platforms"] = p["m_Platforms"] + [METAL] if D3D11 in p["m_Platforms"] else p["m_Platforms"]
                else:
                    p["m_Platforms"] = [METAL if x == D3D11 else x for x in p["m_Platforms"]]
        for si, ss in enumerate(t["m_ParsedForm"]["m_SubShaders"]):
            for pj, p in enumerate(ss["m_Passes"]):
                for stage in tuple(STAGE_TYPES) + OTHER_STAGES:
                    prog = p.get(stage)
                    if not prog:
                        continue
                    n = len(prog["m_PlayerSubPrograms"])
                    if KEEP_D3D11:
                        subs, pidx = new_lists.get((si, pj, stage), (prog["m_PlayerSubPrograms"], prog["m_ParameterBlobIndices"]))
                    else:
                        subs, pidx = new_lists.get((si, pj, stage), ([[] for _ in range(n)], [[] for _ in range(n)]))
                    prog["m_PlayerSubPrograms"] = subs
                    prog["m_ParameterBlobIndices"] = pidx
                    prog["m_CommonParameters"] = dict(EMPTY_COMMON)

        if unsupported_subshaders:
            t["m_ParsedForm"]["m_SubShaders"] = [ss for si, ss in enumerate(t["m_ParsedForm"]["m_SubShaders"]) if si not in unsupported_subshaders]
            self.stats["subshader dropped: geometry stage (uses Fallback)"] += len(unsupported_subshaders)

        blob, offs, clens, dlens = pack_blob(out_entries)
        if KEEP_D3D11:
            dblob, doffs, dclens, ddlens = d3d_blob
            t["platforms"] = [D3D11, METAL]
            t["offsets"] = [doffs, [o + len(dblob) for o in offs]]
            t["compressedLengths"] = [dclens, clens]
            t["decompressedLengths"] = [ddlens, dlens]
            t["stageCounts"] = [t["stageCounts"][0], t["stageCounts"][0]]
            t["compressedBlob"] = bytes(dblob) + bytes(blob)
            return t
        pi = t["platforms"].index(D3D11)
        t["platforms"] = [METAL]
        t["offsets"] = [offs]
        t["compressedLengths"] = [clens]
        t["decompressedLengths"] = [dlens]
        t["stageCounts"] = [t["stageCounts"][pi]]
        t["compressedBlob"] = bytes(blob)
        return t

    def keep_d3d11(self, t):
        """Keep mode: the D3D11 programs stay. m_CommonParameters is shared by every platform's programs
        (in D3D11's binding slots) and is emptied for Metal, so each D3D11 parameter entry gets the
        common parameters merged in. Returns the repacked D3D11 blob (pack_blob)."""
        entries = list(blob_entries(t, t["platforms"].index(D3D11)))
        merged = {}
        for ss in t["m_ParsedForm"]["m_SubShaders"]:
            for p in ss["m_Passes"]:
                names = {i: n for n, i in p["m_NameIndices"]}
                for stage in tuple(STAGE_TYPES) + OTHER_STAGES:
                    prog = p.get(stage)
                    if not prog:
                        continue
                    common = R.params_from_common(prog["m_CommonParameters"], names)
                    for lst, idx in zip(prog["m_PlayerSubPrograms"], prog["m_ParameterBlobIndices"]):
                        for k in range(len(lst)):
                            own = U.parse_params(entries[idx[k]])
                            m = R.merge(common, own)
                            m["version"], m["tail"] = own["version"], own["tail"]
                            e = U.write_params(m)
                            if e not in merged:
                                merged[e] = len(entries)
                                entries.append(e)
                            idx[k] = merged[e]
        return pack_blob(entries)


def pack_blob(out_entries):
    """Pack blob entries into LZ4 segments; returns (blob, offsets, compressed and decompressed lengths)."""
    # Pack into segments the way Unity does. A blob that fits in one segment is the entry table
    # followed by the entries. A larger one has the entry table alone in segment 0 and the entries
    # in segments 1..n, never straddling them: Unity keeps the table and loads/unloads the data
    # segments as chunks. (With entries in segment 0 of a multi-segment blob,
    # Shader.maximumChunksOverride, i.e. RoR2_MAC_SHADER_CHUNKS, crashed the player.)
    hdr = 4 + 12 * len(out_entries)
    single = hdr + sum(len(e) for e in out_entries) <= SEGMENT_LIMIT
    segs, cur, table = [], bytearray(), []
    for e in out_entries:
        if not single and len(cur) and len(cur) + len(e) > SEGMENT_LIMIT:
            segs.append(bytes(cur)); cur = bytearray()
        table.append(((hdr if single else 0) + len(cur), len(e), 0 if single else len(segs) + 1))
        cur += e
    segs.append(bytes(cur))
    head = bytearray(U.struct.pack("<I", len(out_entries)))
    for off, ln, sg in table:
        head += U.struct.pack("<III", off, ln, sg)
    if single:
        segs[0] = bytes(head) + segs[0]
    else:
        segs.insert(0, bytes(head))

    blob, offs, clens, dlens = bytearray(), [], [], []
    for s in segs:
        c = lz4.block.compress(s, mode="high_compression", compression=12, store_size=False)
        offs.append(len(blob)); clens.append(len(c)); dlens.append(len(s))
        blob += c
    return blob, offs, clens, dlens



def convert_file(src, dst, work, translator, dry_run=False, checker=None):
    """Convert every D3D11 shader in one bundle or serialized file; returns (stats, failures)."""
    conv = Converter(work, translator, checker)
    conv.file = src
    env = UnityPy.load(src)
    plans = []
    for o in env.objects:
        if o.type.name not in ("Shader", "ComputeShader"):
            continue
        t = o.read_typetree()
        try:
            plan = conv.plan_compute(t) if o.type.name == "ComputeShader" else conv.plan_shader(t)
        except Exception as e:  # noqa: BLE001
            conv.stats["shader skipped (%s)" % type(e).__name__] += 1
            name = t["m_ParsedForm"]["m_Name"] if "m_ParsedForm" in t else t.get("m_Name")
            print("  skip %s: %s" % (name, e), file=sys.stderr)
            conv.fail(name, "compute" if o.type.name == "ComputeShader" else "shader", "skipped: %s: %s" % (type(e).__name__, e))
            continue
        if plan is not None:
            plans.append((o, t, plan))
    if not plans:
        return conv.stats, conv.failures
    conv.stats["unique programs"] = len(conv.jobs)
    conv.run_jobs()
    conv.check_jobs()
    conv.stats["programs failed"] = sum(1 for j in conv.jobs.values() if not j.ok)

    is_bundle = open(src, "rb").read(8) == b"UnityFS\0"
    patches = []
    for o, t, plan in plans:
        if o.type.name == "ComputeShader":
            t = conv.build_compute(t, plan)
            if t is None:
                continue
        else:
            t = conv.build_shader(t, plan)
            conv.stats["shaders"] += 1
        if dry_run:
            continue
        old_start, old_size = o.byte_start, o.byte_size
        new_data = o.save_typetree(t)  # get_raw_data() would re-read the original bytes
        if not is_bundle:
            sf = o.assets_file
            patches.append((o.path_id, o.type_id, old_start - sf.header.data_offset, old_size, new_data))
    if dry_run:
        return conv.stats, conv.failures
    if is_bundle:
        # RoR2_MAC_BUNDLE_KEEP_LAYOUT=1 (mod bundles, mods/convert-bundles.sh): the original compression and
        # block layout. Mods that load a bundle from a stream and close it right away (AssetBundle.LoadFromStream)
        # need it: with plain LZ4 and the block info at the end Unity reads the stream later and crashes.
        if os.environ.get("RoR2_MAC_BUNDLE_KEEP_LAYOUT") == "1":
            data = env.file.save(packer=(env.file.dataflags, env.file._block_info_flags))
        else:
            data = env.file.save(packer="lz4")
    else:
        import serialized
        data = serialized.patch_objects(open(src, "rb").read(), patches)
    tmp = dst + ".tmp"
    with open(tmp, "wb") as f:
        f.write(data)
    os.replace(tmp, dst)
    return conv.stats, conv.failures


def _worker(args):
    src, work, translator, dry_run, checker = args
    try:
        stats, failures = convert_file(src, src, work, translator, dry_run, checker)
        return src, dict(stats), failures, None
    except Exception as e:  # noqa: BLE001
        return src, {}, [], "%s: %s" % (type(e).__name__, e)


def find_shader_files(data_dir):
    """Loose serialized files and Addressables bundles that contain Shader objects."""
    import glob
    cands = [os.path.join(data_dir, f) for f in os.listdir(data_dir)
             if f.endswith(".assets") or f.startswith("level") and not f.endswith(".resS")]
    cands += glob.glob(os.path.join(data_dir, "Resources", "unity_builtin_extra"))
    cands += glob.glob(os.path.join(data_dir, "StreamingAssets", "aa", "*", "*.bundle"))
    out = []
    for f in sorted(cands):
        try:
            env = UnityPy.load(f)
        except Exception:  # noqa: BLE001
            continue
        if any(o.type.name in ("Shader", "ComputeShader") for o in env.objects):
            out.append(f)
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--work", default=os.path.join(HERE, ".work"))
    ap.add_argument("--translator", default=os.path.join(HERE, "dxbc2msl"))
    ap.add_argument("--data", help="convert every shader file under this <Game>_Data dir in place")
    ap.add_argument("--jobs", type=int, default=4)
    ap.add_argument("--report", help="failure report (JSON); default <work>/report.json")
    ap.add_argument("--mslcheck", default=os.path.join(HERE, "mslcheck"),
                    help="Metal compile checker (built by build.sh); RoR2_MAC_MSLCHECK=0 skips the check")
    ap.add_argument("src", nargs="?")
    ap.add_argument("dst", nargs="?")
    a = ap.parse_args()
    os.makedirs(a.work, exist_ok=True)
    report_path = a.report or os.path.join(a.work, "report.json")
    checker = None if os.environ.get("RoR2_MAC_MSLCHECK", "1") == "0" else a.mslcheck
    if checker and not os.access(checker, os.X_OK):
        sys.exit("ERROR: %s not found; run tools/shaderconv/build.sh (or set RoR2_MAC_MSLCHECK=0)" % checker)

    if a.data:
        import multiprocessing as mp
        files = find_shader_files(a.data)
        print("Converting shaders in %d files..." % len(files))
        total, errors, failures = collections.Counter(), [], []
        span = [int(x) for x in os.environ.get("RoR2_MAC_PROGRESS_SPAN", "").split()[:2]] or None
        if span and len(span) != 2: span = None
        with mp.Pool(a.jobs) as pool:
            for i, (src, stats, fails, err) in enumerate(pool.imap_unordered(
                    _worker, [(f, a.work, a.translator, a.dry_run, checker) for f in files]), 1):
                total.update(stats)
                failures += fails
                if err:
                    errors.append((src, err))
                print("  [%d/%d] %s %s" % (i, len(files), os.path.basename(src), err or ""), flush=True)
                if span:   # (RoR2_MAC_PROGRESS_SPAN="30 90": the build's progress window, tools/build-mac.sh)
                    print("[progress] %d%% Converting graphics for Metal" % (span[0] + (span[1] - span[0]) * i // len(files)), flush=True)
                    print("[detail] File %s of %s" % (format(i, ","), format(len(files), ",")), flush=True)
        print(json.dumps(dict(total), indent=1))
        skipped = sorted(k.split(": ", 1)[1] for k in total if k.startswith("skipped optional rewrite: "))
        if os.environ.get("RoR2_MAC_SKIPPED_FILE"):
            with open(os.environ["RoR2_MAC_SKIPPED_FILE"], "w") as f:
                f.write("".join(e + "\n" for e in skipped))
        sys.exit(report.finish(report_path, total, failures, errors))

    stats, failures = convert_file(a.src, a.dst or a.src, a.work, a.translator, a.dry_run, checker)
    print(json.dumps(dict(stats), indent=1))
    sys.exit(report.finish(report_path, stats, failures))


if __name__ == "__main__":
    main()
