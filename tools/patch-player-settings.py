#!/usr/bin/env python3
"""Mac-only Player Settings in globalgamemanagers (run by build-mac.sh after patch-graphics-api.py).

metalFramebufferOnly = 1: the window's Metal layer is only ever rendered to, never read or copied by
the CPU, which lets the GPU keep it compressed (measured +1% fps at 2560x1440 on an M2, identical
image). Windows ignores this setting; the game ships it off. RoR2_MAC_FRAMEBUFFER_ONLY=0 skips it.

The field is found through Unity's own type information (UnityPy) and changed in place (one byte), so
a game update that moves or drops it makes this fail loudly instead of corrupting the file.
"""
import os, sys
import UnityPy

FIELDS = {"metalFramebufferOnly": True}


def patch(path):
    if os.environ.get("RoR2_MAC_FRAMEBUFFER_ONLY") == "0":
        print("Player Settings: metalFramebufferOnly left as shipped (RoR2_MAC_FRAMEBUFFER_ONLY=0)")
        return True
    env = UnityPy.load(path)
    objs = [o for o in env.objects if o.type.name == "PlayerSettings"]
    if len(objs) != 1:
        print(f"ERROR: expected one PlayerSettings object, found {len(objs)}", file=sys.stderr)
        return False
    obj = objs[0]
    start, raw0 = obj.byte_start, bytes(obj.get_raw_data())
    tree = obj.read_typetree()
    changes = {k: v for k, v in FIELDS.items() if tree.get(k) != v}
    missing = [k for k in FIELDS if k not in tree]
    if missing:
        print(f"ERROR: PlayerSettings has no {', '.join(missing)} (new Unity version?)", file=sys.stderr)
        return False
    if not changes:
        print("Player Settings: already set")
        return True
    # Serialize the changed object once to find which bytes the fields occupy, then change only those
    # bytes in the original file (UnityPy's full re-save would rewrite the whole file layout).
    tree.update(changes)
    obj.save_typetree(tree)
    saved = UnityPy.load(env.file.save())
    raw1 = bytes([o for o in saved.objects if o.type.name == "PlayerSettings"][0].get_raw_data())
    diff = [i for i in range(len(raw0)) if raw0[i] != raw1[i]] if len(raw0) == len(raw1) else None
    if not diff or len(diff) != len(changes):
        print("ERROR: could not locate the Player Settings bytes to change", file=sys.stderr)
        return False
    data = bytearray(open(path, "rb").read())
    if bytes(data[start:start + len(raw0)]) != raw0:
        print("ERROR: PlayerSettings data not where UnityPy reported it", file=sys.stderr)
        return False
    for i in diff:
        data[start + i] = raw1[i]
    open(path, "wb").write(data)
    check = [o for o in UnityPy.load(path).objects if o.type.name == "PlayerSettings"][0].read_typetree()
    if any(check[k] != v for k, v in FIELDS.items()):
        print("ERROR: Player Settings patch did not read back", file=sys.stderr)
        return False
    print("Player Settings: " + ", ".join(f"{k} -> {v}" for k, v in changes.items()))
    return True


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print(f"Usage: {sys.argv[0]} <globalgamemanagers>")
        sys.exit(1)
    sys.exit(0 if patch(sys.argv[1]) else 1)
