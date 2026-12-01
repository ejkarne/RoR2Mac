#!/usr/bin/env python3
"""Addresses in Unity's Mac player for the mod loader's plugin type fix (mods/loader/MacPluginTypes.cs).

    unity-hooks.py <UnityPlayer.dylib> <UnityPlayer.dSYM> <out.txt>

The player ships without symbols; its debug symbols (lib/unity/symbols/UnityPlayer.dSYM, kept by
tools/extract-unity-player.sh) name every function. This writes the player's LC_UUID and the offsets
of the functions and the global the fix needs, only when the dSYM was made for this very player (same
UUID); otherwise it writes nothing and exits 1, and mods start without the fix. At run time the loader
checks the loaded player's UUID against the file again before it touches anything.
"""
import os
import struct
import sys

# What BepInEx's FixPluginTypesSerialization (Windows) hooks in Unity 2021.3, by symbol name
SYMBOLS = {
    "awake_from_load": "__ZN11MonoManager13AwakeFromLoadE17AwakeFromLoadMode",
    "is_assembly_created": "__ZN11MonoManager17IsAssemblyCreatedEi",
    "scripting_manager_dtor": "__ZN16ScriptingManagerD2Ev",
    "scripting_assemblies": "_m_ScriptingAssemblies",
    "convert_separators": "__Z27ConvertSeparatorsToPlatformRN4core12basic_stringIcNS_20StringStorageDefaultIcEEEE",
    "malloc_internal": "__Z15malloc_internalmm10MemLabelId15AllocateOptionsPKci",
    "free_alloc_internal": "__Z19free_alloc_internalPv10MemLabelIdPKci",
}

CPU_ARM64 = 0x0100000C
LC_SYMTAB, LC_UUID, LC_SEGMENT_64 = 0x2, 0x1B, 0x19


def arm64_slice(data):
    magic = struct.unpack_from(">I", data, 0)[0]
    if magic in (0xCAFEBABE, 0xCAFEBABF):   # fat
        n = struct.unpack_from(">I", data, 4)[0]
        wide = magic == 0xCAFEBABF
        for i in range(n):
            if wide:
                cpu, _, off, size = struct.unpack_from(">iiQQ", data, 8 + i * 32)[:4]
            else:
                cpu, _, off, size = struct.unpack_from(">iiII", data, 8 + i * 20)[:4]
            if cpu == CPU_ARM64:
                return data[off:off + size]
        raise ValueError("no arm64 slice")
    return data


def macho(path):
    with open(path, "rb") as f:
        d = arm64_slice(f.read())
    if struct.unpack_from("<I", d, 0)[0] != 0xFEEDFACF:
        raise ValueError("%s: not a 64-bit Mach-O" % path)
    ncmds = struct.unpack_from("<I", d, 16)[0]
    p, uuid, symtab, text_vmaddr = 32, None, None, None
    for _ in range(ncmds):
        cmd, size = struct.unpack_from("<II", d, p)
        if cmd == LC_UUID:
            uuid = d[p + 8:p + 24].hex()
        elif cmd == LC_SYMTAB:
            symtab = struct.unpack_from("<IIII", d, p + 8)
        elif cmd == LC_SEGMENT_64 and d[p + 8:p + 24].rstrip(b"\0") == b"__TEXT":
            text_vmaddr = struct.unpack_from("<Q", d, p + 24)[0]
        p += size
    return d, uuid, symtab, text_vmaddr


def main():
    player, dsym, out = sys.argv[1:4]
    if os.path.isdir(dsym):
        dsym = os.path.join(dsym, "Contents/Resources/DWARF", os.path.basename(player))
    _, puuid, _, ptext = macho(player)
    d, duuid, symtab, dtext = macho(dsym)
    if not puuid or puuid != duuid:
        print("unity-hooks: the symbols don't belong to this player (UUID %s vs %s)" % (puuid, duuid))
        return 1
    symoff, nsyms, stroff, _ = symtab
    want = {v: k for k, v in SYMBOLS.items()}
    found = {}
    for i in range(nsyms):
        strx, ntype, _, _, value = struct.unpack_from("<IBBHQ", d, symoff + i * 16)
        if ntype & 0xE0:   # debugging entries
            continue
        end = d.index(b"\0", stroff + strx)
        name = d[stroff + strx:end].decode("latin-1")
        if name in want and value:
            found[want[name]] = value - (dtext or 0)
    missing = [k for k in SYMBOLS if k not in found]
    if missing:
        print("unity-hooks: not in the player's symbols: " + ", ".join(SYMBOLS[k] for k in missing))
        return 1
    with open(out, "w") as f:
        f.write("# Unity player offsets for RoR2Mac's mod loader (tools/unity-hooks.py)\n")
        f.write("uuid %s\n" % puuid)
        for k in SYMBOLS:
            f.write("%s 0x%x\n" % (k, found[k]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
