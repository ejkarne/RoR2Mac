#!/usr/bin/env python3
"""List pinned third-party tools that have a newer release.

    tools/check-pins.py            prints a Markdown list of what's out of date (nothing when all are current)

Each pin is read from the file that uses it, so this never needs editing when a pin is bumped; a pin it
can no longer find is reported too. Run monthly by .github/workflows/pin-check.yml, which opens (or
updates) an issue. It only reports: updating a pin, its checksum and testing the build stay manual.
Set GH_TOKEN to avoid GitHub's limit for anonymous API calls.
Not checked on purpose: Unity's Mac player (follows the game's Unity version), the Steamworks 1.42
headers (Facepunch.Steamworks' API), Wwise (must stay 2023.1.x for the game's sound banks).
"""
import json, os, re, sys, urllib.request

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def read(path):
    with open(os.path.join(REPO, path)) as f:
        return f.read()


def pin(path, pattern):
    m = re.search(pattern, read(path), re.M)
    if not m:
        raise LookupError("pin not found in %s (/%s/)" % (path, pattern))
    return m.group(1)


def get(url):
    req = urllib.request.Request(url, headers={"User-Agent": "ror2mac-pin-check", "Accept": "application/json"})
    tok = os.environ.get("GH_TOKEN")
    if tok and url.startswith("https://api.github.com/"):
        req.add_header("Authorization", "Bearer " + tok)
    with urllib.request.urlopen(req, timeout=30) as r:
        return json.load(r)


def vkey(v):
    return [int(x) for x in re.findall(r"\d+", v)]


def gh_latest(repo):
    return get("https://api.github.com/repos/%s/releases/latest" % repo)["tag_name"]


def gh_newest_tag(repo, prefix, major=None):
    """Highest non-prerelease release tag starting with prefix (and the given major version)."""
    best = None
    for page in (1, 2, 3):
        rels = get("https://api.github.com/repos/%s/releases?per_page=100&page=%d" % (repo, page))
        for r in rels:
            t = r["tag_name"]
            if r["prerelease"] or r["draft"] or not t.startswith(prefix):
                continue
            v = t[len(prefix):]
            if major is not None and vkey(v)[:1] != [major]:
                continue
            if best is None or vkey(v) > vkey(best):
                best = v
        if len(rels) < 100:
            break
    return best


def python_pin():
    v = pin("tools/fetch-python.sh", r"^PBS_TAG=(\d+)")
    pyv = pin("tools/fetch-python.sh", r"cpython-(3\.\d+\.\d+)\+")
    return ("Python (python-build-standalone)", "%s (Python %s)" % (v, pyv),
            gh_latest("astral-sh/python-build-standalone"), "tools/fetch-python.sh",
            "update PBS_TAG, the Python 3.13 file name and PBS_SHA256")


def cecil_pin():
    v = pin("tools/build-mac.sh", r"nuget\.org/api/v2/package/Mono\.Cecil/([\d.]+)")
    vs = [x for x in get("https://api.nuget.org/v3-flatcontainer/mono.cecil/index.json")["versions"] if "-" not in x]
    return ("Mono.Cecil", v, max(vs, key=vkey), "tools/build-mac.sh, tools/package-kit.sh",
            "both files and their sha256")


def hlslcc_pin():
    v = pin("tools/shaderconv/build.sh", r"^COMMIT=([0-9a-f]+)")
    head = get("https://api.github.com/repos/Unity-Technologies/HLSLcc/commits?per_page=1")[0]["sha"]
    return ("HLSLcc (shader translator)", v, v if head.startswith(v) else head[:7], "tools/shaderconv/build.sh",
            "the patch in tools/shaderconv must still apply; rebuilds every shader")


def sdl_pin():
    v = pin("tools/build-mac.sh", r"SDL/releases/download/release-(2\.[\d.]+)/")
    return ("SDL2", v, gh_newest_tag("libsdl-org/SDL", "release-", 2), "tools/build-mac.sh",
            "SDL2 only (SDL3 is a different library)")


def steamworks_pin():
    v = pin("tools/fetch-steam-api.sh", r"Steamworks\.NET/releases/download/([\d.]+)/")
    return ("Steamworks.NET (Valve's libsteam_api)", v, gh_latest("rlabrecque/Steamworks.NET"),
            "tools/fetch-steam-api.sh", "and its checksum")


def bepinex_pin():
    v = pin("tools/build-mac.sh", r"BepInEx/releases/download/v(5\.[\d.]+)/")
    return ("BepInEx (mod loader's Doorstop)", v, gh_newest_tag("BepInEx/BepInEx", "v", 5), "tools/build-mac.sh",
            "BepInEx 5 only (Windows mods use 5)")


def unitypy_pin():
    v = pin("tools/requirements.txt", r"^UnityPy==([\d.]+)")
    return ("UnityPy", v, get("https://pypi.org/pypi/UnityPy/json")["info"]["version"], "tools/requirements.txt",
            "check the shader and catalog patches still build")


CHECKS = [python_pin, cecil_pin, hlslcc_pin, sdl_pin, steamworks_pin, bepinex_pin, unitypy_pin]


def main():
    lines, errors = [], []
    for check in CHECKS:
        try:
            name, have, newest, where, note = check()
        except Exception as e:  # (one source failing shouldn't hide the others)
            errors.append("%s: %s" % (check.__name__, e))
            continue
        have_v = have.split(" ")[0]
        if newest and newest != have_v and (not re.fullmatch(r"[\d.]+", newest) or vkey(newest) > vkey(have_v)):
            lines.append("- **%s**: pinned %s, newest %s (`%s`; %s)" % (name, have, newest, where, note))
    for e in errors:
        lines.append("- Couldn't check: %s" % e)
    if lines:
        print("\n".join(lines))
    return 0


if __name__ == "__main__":
    sys.exit(main())
