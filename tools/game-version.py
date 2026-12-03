#!/usr/bin/env python3
"""Print the game's version as the Windows player reports it (PlayerSettings.bundleVersion).

    game-version.py <globalgamemanagers>

The game's build ID, which every multiplayer compatibility check compares (Steam lobby search,
joining a lobby, the host's check of each player), is Unity's Application.version. On Windows that is
PlayerSettings.bundleVersion ("1.5.1"); on macOS Unity reports the app's CFBundleShortVersionString
instead. tools/build-mac.sh puts this value there, so Mac and Windows players see each other's games.
"""
import sys
import UnityPy

env = UnityPy.load(sys.argv[1])
objs = [o for o in env.objects if o.type.name == "PlayerSettings"]
version = objs[0].read_typetree().get("bundleVersion") if len(objs) == 1 else None
if not version:
    sys.exit("ERROR: no PlayerSettings.bundleVersion in " + sys.argv[1])
print(version)
