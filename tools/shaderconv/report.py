"""Shader conversion failure report and build policy.

Every shader variant or compute shader that could not be converted is recorded as a failure:
    {"file", "shader", "kind": "shader"|"compute", "stage", "keywords", "reason"}
A failure is allowed only if allowed-failures.json lists it (shader name, optionally a reason
substring, and why it is acceptable). Any other failure fails the build, because the game would
draw that material wrongly or not at all on Metal. RoR2_MAC_SHADER_STRICT=0 turns failures into
warnings, for investigating a new game version.

Intentional changes (tessellation passes/subshaders replaced by the shader's Fallback) are not
failures; they show up as counters in the report's "stats".
"""
import json
import os

HERE = os.path.dirname(os.path.abspath(__file__))
ALLOWLIST = os.path.join(HERE, "allowed-failures.json")


def failure(file, shader, kind, reason, stage=None, keywords=None):
    return {"file": os.path.basename(file) if file else None, "shader": shader, "kind": kind,
            "stage": stage, "keywords": keywords or [], "reason": reason}


def load_allowlist(path=ALLOWLIST):
    if not os.path.exists(path):
        return []
    with open(path) as f:
        return json.load(f).get("allowed", [])


def is_allowed(f, allowlist):
    return any(a.get("shader") == f["shader"] and a.get("reason", "") in f["reason"] for a in allowlist)


def evaluate(failures, allowlist):
    """Split failures into (unexpected, allowed)."""
    unexpected, allowed = [], []
    for f in failures:
        (allowed if is_allowed(f, allowlist) else unexpected).append(f)
    return unexpected, allowed


def strict():
    return os.environ.get("RoR2_MAC_SHADER_STRICT", "1") != "0"


def finish(path, stats, failures, file_errors=()):
    """Write the JSON report, print a summary and return the exit code for the build."""
    unexpected, allowed = evaluate(failures, load_allowlist())
    report = {"stats": dict(stats), "file_errors": [{"file": f, "error": e} for f, e in file_errors],
              "unexpected_failures": unexpected, "allowed_failures": allowed}
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "w") as fh:
        json.dump(report, fh, indent=1)
    os.replace(tmp, path)

    by_shader = {}
    for f in unexpected:
        by_shader.setdefault((f["kind"], f["shader"]), []).append(f)
    print("Shader report: %s (%d unexpected failures in %d shaders, %d allowed, %d file errors)"
          % (path, len(unexpected), len(by_shader), len(allowed), len(file_errors)))
    for (kind, shader), fs in sorted(by_shader.items(), key=lambda kv: str(kv[0])):
        print("  FAILED %s %s: %d x %s" % (kind, shader, len(fs), fs[0]["reason"]))
    for f, e in file_errors:
        print("  ERROR", f, e)
    if file_errors:
        if strict():
            return 1
        print("WARNING: RoR2_MAC_SHADER_STRICT=0, building anyway (those files keep their Windows shaders)")
    if unexpected:
        if strict():
            print("Some shaders could not be converted to Metal, so the game would draw them wrongly or not at all.\n"
                  "If the game was updated, update this project (git pull). To build anyway while investigating,\n"
                  "set RoR2_MAC_SHADER_STRICT=0. A failure that is known to be harmless can be listed in\n"
                  "tools/shaderconv/allowed-failures.json.")
            return 1
        print("WARNING: RoR2_MAC_SHADER_STRICT=0, building anyway")
    return 0
