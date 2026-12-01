#!/usr/bin/env python3
"""Helpers for running RoR2's Windows Wwise bindings against the macOS AkSoundEngine.

RoR2's AK.Wwise.Unity.API.dll is the Windows build of the Wwise 2023.1 Unity integration.
ILPatcher (--wwise-mac) rebinds its P/Invokes to the macOS engine using Audiokinetic's generated
Mac bindings; the few without a macOS counterpart (Windows-only settings and devices) are routed
to libAkSoundEngineCompat.dylib, built here.

usage: wwise-compat.py exports <macOS AkSoundEngine binary> <out.txt>
       wwise-compat.py compat  <unmatched.txt> <out dir>
"""
import os
import struct
import subprocess
import sys


def macho_exports(path):
    """Names of the defined external symbols of the arm64 code in a Mach-O file (what `nm -gU -arch
    arm64` lists), read directly, so no Xcode command-line tools are needed."""
    data = open(path, "rb").read()
    base = 0
    magic = struct.unpack_from(">I", data, 0)[0]
    if magic in (0xCAFEBABE, 0xCAFEBABF):   # universal binary: find the arm64 slice
        n = struct.unpack_from(">I", data, 4)[0]
        wide = magic == 0xCAFEBABF
        for i in range(n):
            if wide:
                cpu, _, off = struct.unpack_from(">iiQ", data, 8 + i * 32)
            else:
                cpu, _, off = struct.unpack_from(">iiI", data, 8 + i * 20)
            if cpu == 0x0100000C:
                base = off
                break
        else:
            raise ValueError("%s has no arm64 code" % path)
    if struct.unpack_from("<I", data, base)[0] != 0xFEEDFACF:
        raise ValueError("%s is not a 64-bit Mach-O file" % path)
    ncmds = struct.unpack_from("<I", data, base + 16)[0]
    off = base + 32
    for _ in range(ncmds):
        cmd, size = struct.unpack_from("<II", data, off)
        if cmd == 0x2:   # LC_SYMTAB
            symoff, nsyms, stroff, _ = struct.unpack_from("<IIII", data, off + 8)
            names = set()
            for i in range(nsyms):
                strx, ntype, _, _, _ = struct.unpack_from("<IBBHQ", data, base + symoff + i * 16)
                if ntype & 0xE0 or not ntype & 0x01 or (ntype & 0x0E) == 0:   # stabs, local, undefined
                    continue
                end = data.index(b"\0", base + stroff + strx)
                names.add(data[base + stroff + strx:end].decode())
            return names
        off += size
    raise ValueError("%s has no symbol table" % path)

mode = sys.argv[1]
if mode == "exports":
    binary, out = sys.argv[2:4]
    names = sorted({n.lstrip("_") for n in macho_exports(binary)})
    with open(out, "w") as f:
        f.write("\n".join(names) + "\n")
    print("Wwise: macOS engine exports %d symbols" % len(names))
elif mode == "compat":
    listing, out = sys.argv[2:4]
    missing = [l.strip() for l in open(listing) if l.strip()]
    os.makedirs(out, exist_ok=True)
    # Every stub returns 0 in both the integer and the floating-point return register, so it is a
    # safe default for any signature (void, bool, int, pointer, float).
    asm = [".text"]
    for name in missing:
        asm += [".globl _%s" % name, ".p2align 2", "_%s:" % name, "  mov x0, #0", "  fmov d0, xzr", "  ret"]
    src = os.path.join(out, "akcompat.s")
    with open(src, "w") as f:
        f.write("\n".join(asm) + "\n")
    subprocess.run(["clang", "-arch", "arm64", "-shared", "-install_name", "@rpath/libAkSoundEngineCompat.dylib",
                    src, "-o", os.path.join(out, "libAkSoundEngineCompat.dylib")], check=True)
    print("Wwise: %d entry points without a macOS counterpart -> libAkSoundEngineCompat" % len(missing))
else:
    sys.exit(__doc__)
