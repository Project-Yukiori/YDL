"""Exercise same-model and distinct PMM actors through the public review command."""
import json
import os
from pathlib import Path
import subprocess
import sys
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()
hardware = len(sys.argv) == 4 and sys.argv[3] == "--hardware"
assert len(sys.argv) == 3 or hardware


def cli(*args, default=False):
    env = os.environ.copy()
    if default:
        env.pop("YDL_RENDERER", None)
    else:
        env["YDL_RENDERER"] = "modern-v2" if hardware else "cpu"
    result = subprocess.run(["dotnet", dll, *map(str, args)], env=env, capture_output=True)
    assert not result.returncode, (args, result.stderr[:500])
    return json.loads(result.stdout) if result.stdout else None


def save(path, data):
    path.write_text(json.dumps(data), encoding="utf-8")
    return path


def read(path):
    return json.loads(path.read_bytes())


def render(book, edits, folder, frames, default=False):
    preview = cli("preview", book, edits)
    assert cli("compare", book, edits, preview["token"], folder,
               ",".join(map(str, frames)), default=default) == preview
    report = read(folder/"renderer.json")
    assert report["requested"] == ("auto" if default else "modern-v2" if hardware else "cpu")
    assert report["backend"] == ("d3d12" if hardware else "cpu")
    assert report["modernV2"] == hardware and report["reason"] is None
    if hardware:
        assert report["adapter"] and len(report["samples"]) == 2*len(frames)
        assert all(s["sceneDrawCalls"] > 0 for s in report["samples"])
    return preview


scope = save(out/"scope.json", dict(actor=7, start=21, end=75, tracks=["m7/b1"], locks=[]))
edits = save(out/"edits.json", [dict(track="m7/b1", frame=f, action="turnZ", values=[v])
                               for f, v in [(30,-11),(40,-13)]])
revert = save(out/"return.json", [dict(track="m7/b1", frame=f, action="turnZ", values=[v])
                                 for f, v in [(30,-21),(40,-24)]])
for case in ("solo","twins","reverse","visibility","distinct","split"):
    d = out/case
    d.mkdir()
    raw, book = d/"scene.pmm", d/"original.ydlp"
    layout = "distinct" if case == "split" else case
    cli("sample", raw, "portraits", layout)
    (d/"white.bmp").write_bytes(bitmap((255,255,255)))
    (d/"actor.pmx").write_bytes(model(portrait="hair" if case == "split" else "full"))
    if layout == "distinct":
        (d/"other.pmx").write_bytes(model(portrait="brows" if case == "split" else "other"))
    inventory = cli("import", raw, 932, scope, book)
    assert [m["index"] for m in inventory["actors"]] == ([7] if case == "solo" else [7,19])
    frames = [0,25,26,28,29,30,33,34,35,36,38,39,40,43,44,45] if case == "visibility" else [0,30,40]
    review = d/"review"
    preview = render(book, edits, review, frames, default=hardware and case == "twins")
    assert [c["impact"] for c in preview["changes"]] == [[26,35],[36,45]]
    rows = read(review/"compare.json")
    assert [r["f"] for r in rows] == frames
    # Keys at 25, 35 and 45 bound the two interpolated intervals. Actor 7 hides
    # at 29 and returns at 34. Hiding actor 19 at 39 must not mask actor 7.
    affected = [f for f in frames if 25 < f < 35 or 35 < f < 45]
    visible = [f for f in affected if case != "visibility" or not 29 <= f < 34]
    assert [r["f"] for r in rows if r["worldChanges"]] == affected
    assert all(t.startswith("m7/") for r in rows for t in r["worldChanges"])
    assert [r["f"] for r in rows if r["changed"]] == visible
    if case == "visibility":
        world = read(review/"world.json")
        reference = read(out/"twins"/"review"/"world.json")
        assert [r for r in world if r["f"] in (0,30,40)] == reference
        shoulder = {r["f"]:r for r in world if r["track"] == "m7/b1"}
        for f, old, new in [(30,-21,-11),(40,-24,-13)]:
            assert abs(shoulder[f]["zA"]-old) < 1e-5 and abs(shoulder[f]["zB"]-new) < 1e-5
        for side in ("a","b"):
            name = side+"40.png"
            assert (review/name).read_bytes() == (out/"solo"/"review"/name).read_bytes()
    if case == "twins":
        saved = d/"modified.ydlp"
        assert cli("apply", book, edits, preview["token"], saved) == preview
        assert cli("diagnose", saved)["revision"] == preview["token"]
        render(saved, revert, d/"reopened", frames)
        for f in frames:
            assert (review/f"b{f}.png").read_bytes() == (d/"reopened"/f"a{f}.png").read_bytes()
        cli("undo", saved, preview["token"], d/"undo.ydlp")
        cli("export", d/"undo.ydlp", d/"undo.pmm")
        assert (d/"undo.pmm").read_bytes() == raw.read_bytes()
    print("PASS",case,"public portrait review",flush=True)

for f in (0,30,40):
    for side in ("a","b"):
        name = f"{side}{f}.png"
        assert (out/"twins"/"review"/name).read_bytes() == (out/"reverse"/"review"/name).read_bytes()
print("PASS reverse draw order for disjoint portraits")

if hardware:
    for case in ("solo","twins","reverse","visibility","distinct","split"):
        samples = read(out/case/"review"/"renderer.json")["samples"]
        assert all(s["pcsmActive"] and s["hairDepthPrePassActive"] and s["contactShadowActive"] for s in samples), case
        # Hair on one instance and brows on another must never activate a shared stencil.
        assert all(s["eyeOverHairStencilActive"] == (case != "split") for s in samples), case
    print("PASS hair, character shadows and eye stencil isolation")
