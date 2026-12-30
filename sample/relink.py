"""Two authored actors. The model library is never part of the project."""
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import wave
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2]).resolve()
out.mkdir()
library = out / "private-library"
library.mkdir()
project = out / "original"
project.mkdir()
source = project / "take.pmm"
lead = library / "lead.pmx"
other = library / "support.pmx"
pixels = library / "white.bmp"
pmx = model(timing=True)
white = bitmap((255, 255, 255))
lead.write_bytes(pmx)
other.write_bytes(pmx.replace(b"shirt", b"cloth"))


def cli(*args, error=None):
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    assert library.name.encode() not in p.stdout + p.stderr
    context = ("bound operation" if args[0] == "--pmx" else args[0], p.stderr)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], context
        assert not (project / "blocked.ydlp").exists()
    else:
        assert p.returncode == 0, context
        return json.loads(p.stdout) if p.stdout else None


def save(name, data):
    path = project / (name + ".json")
    path.write_text(json.dumps(data), encoding="utf-8")
    return path


def snapshot(folder):
    return {p.name: p.read_bytes() for p in folder.iterdir() if p.is_file()}


def ok(name):
    print("PASS", name, flush=True)


cli("timing-sample", source)
raw = source.read_bytes()
actors = cli("assets", source, 932)["actors"]
assert [(m["index"], m["name"], m["native"]) for m in actors] == [(7, "Twin", "missing"), (19, "Twin", "missing")]
a, b = [m["record"] for m in actors]
assert a != b
bind = ["--pmx", 7, a, lead, "--pmx", 19, b, other]
inventory = cli(*bind, "assets", source, 932)
for actor in inventory["actors"]:
    assert actor["external"] and actor["candidate"]["textures"] == [dict(file="white.bmp", status="missing")]
cli(*bind, "inspect", source, 932, error="missing dependency :pmx/7/0")
ok("two records and missing textures before import")

pixels.write_bytes(white)
(project / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
with wave.open(str(project / "cues.wav"), "wb") as audio:
    audio.setparams((1, 1, 3000, 0, "NONE", "not compressed"))
    audio.writeframes(bytes([128]) * 100)
cli("--pmx", 7, b, lead, "inspect", source, 932, error="stale PMM record")
cli(*bind, *bind, "inspect", source, 932, error="duplicate")
for bad in ["lead.pmx", library / ".." / "lead.pmx", pixels, str(lead) + ":stream.pmx", "//host/share/file.pmx"]:
    cli("--pmx", 7, a, bad, "inspect", source, 932, error="invalid external PMX path")
for token in [b"../xx.bmp", b"white.txt", b"/root.bmp"]:
    lead.write_bytes(pmx.replace(b"white.bmp", token))
    cli(*bind, "inspect", source, 932, error="unsafe external texture")
lead.write_bytes(pmx)
for command in ["vmd-draft", "legacy-inspect", "export-vmd", "clip-list"]:
    cli(*bind, command, source, error="not supported")
if os.name == "nt":
    import _winapi
    alias = out / "redirect"
    _winapi.CreateJunction(str(library), str(alias))
    try:
        cli(*bind[:3], alias / lead.name, *bind[4:], "inspect", source, 932, error="external binding")
        assert cli(*bind[:3], alias / lead.name, *bind[4:], "assets", source, 932)[
            "actors"][0]["candidate"]["status"] == "unsafe or inaccessible"
    finally:
        alias.rmdir()
ok("record, duplicate, path, texture and authority boundaries")

# A stored absolute path never gives the process permission to open it.
outside = project / "outside.pmm"
reference = bytes([ord("X"), 58, 92]) + b"a.pmx"
outside.write_bytes(raw.replace(b"actor.pmx", reference + bytes(1)))
missing = cli("assets", outside, 932)["actors"]
assert all(actor["native"] == "outside project" for actor in missing)
cli("inspect", outside, 932, error="outside project")
cli(*bind, "inspect", outside, 932, error="stale PMM record")
explicit = ["--pmx", 7, missing[0]["record"], lead, "--pmx", 19, missing[1]["record"], other]
cli(*explicit, "inspect", outside, 932)
inside = library / "inside.pmm"
inside.write_bytes(raw)
cli(*bind, "inspect", inside, 932, error="outside the model directory")
ok("original absolute references require fresh selection")

(project / "actor.pmx").write_bytes(pmx)
(project / "white.bmp").write_bytes(white)
legacy = project / "legacy.ydlp"
scope = save("scope", dict(actor=7, start=0, end=601, tracks=["m7/f0"],
                           locks=[dict(track="m7/b4", start=0, end=601)], cuts=[449]))
tracks = cli("import", source, 932, scope, legacy)["timing"]["tracks"]
old = cli("info", legacy)
external_book = project / "outside.ydlp"
cli(*explicit, "import", outside, 932, scope, external_book)
external_copy = project / "outside-copy.pmm"
cli(*explicit, "export", external_book, external_copy)
assert external_copy.read_bytes() == outside.read_bytes()
(project / "actor.pmx").rename(out / "old.pmx")
(project / "white.bmp").rename(out / "old.bmp")
cli("info", legacy, error="missing dependency")
cli(*bind, "info", legacy, error="conflicting dependency")
assert cli(*bind[:-1], lead, "info", legacy)["revision"] == old["revision"]
ok("old relative keys and conflicting shared resource")

# Set the lead smile peak to frame 120 using the native linked record.
keys = next(t["keys"] for t in tracks if t["track"] == "m7/f0")
image = bytearray(raw)
for key, frame in zip(keys[1:], [120, 180, 360, 440, 500], strict=True):
    struct.pack_into("<i", image, key["offset"] + 4, frame)
    struct.pack_into("<f", image, key["offset"] + 16, float(frame == 120))
source.write_bytes(image)
before = snapshot(library)
book = project / "take.ydlp"
cli("import", source, 932, scope, book, error="missing dependency")
detail = cli(*bind, "import", source, 932, scope, book)
assert detail["dependencies"][":pmx/7"] == hashlib.sha256(pmx).hexdigest().upper()
assert detail["dependencies"][":pmx/19"] != detail["dependencies"][":pmx/7"]
assert detail["dependencies"][":pmx/7/0"] == hashlib.sha256(white).hexdigest().upper()
cli("info", book, error="explicit PMX")
forged = json.loads(book.read_bytes())
forged["files"] = None
forged_path = project / "forged.ydlp"
forged_path.write_text(json.dumps(forged), encoding="utf-8")
cli(*bind, "info", forged_path, error="invalid project or request JSON")
cli(*bind[:4], "info", book, error="explicit PMX")
cli(*bind[:3], other, *bind[4:], "info", book, error="changed dependency")
ok("per-actor content and no implicit authority")

edit = save("weight", [dict(track="m7/f0", frame=120, action="weight", values=[.5])])
token = cli(*bind, "preview", book, edit)["token"]
blocked = project / "blocked.ydlp"
for path, replacement in [(lead, other.read_bytes()), (pixels, bitmap((1, 2, 3)))]:
    path.write_bytes(replacement)
    cli(*bind, "apply", book, edit, token, blocked, error="changed dependency")
    path.write_bytes(before[path.name])
cli(*bind, "apply", book, edit, "expired", blocked, error="stale preview")
cli(*bind, "apply", book, edit, token, library / "new.ydlp", error="save in template")
cli(*bind, "compare", book, edit, token, library / "review", "120", error="save review")
ok("replaced contents, expired approval and output containment")

for asset in library.iterdir():
    asset.chmod(0o444)
updated = project / "updated.ydlp"
cli(*bind, "compare", book, edit, token, project / "blocked-review", "112", error="visible accessory")
assert not (project / "blocked-review").exists()
# Rendering requires a separate fixture without the visible prop at frame 432.
prop = struct.pack("<iiiiBii", 2, 432, 0, 4, 1, 7, 3)
assert image.count(prop) == 1
hidden = bytearray(image)
hidden[hidden.index(prop) + 16] = 0
stage, review = project / "stage.pmm", project / "stage.ydlp"
# The timing fixture also has no saved light direction. Author a usable editor
# view in the render fixture only, keeping all animated light records intact.
unlit, dark = project / "unlit.pmm", project / "unlit.ydlp"
unlit.write_bytes(hidden)
cli(*bind, "import", unlit, 932, scope, dark)
dark_token = cli(*bind, "preview", dark, edit)["token"]
cli(*bind, "compare", dark, edit, dark_token, project / "unlit-review", "112", error="external binding")
assert not (project / "unlit-review").exists()
last_light = struct.pack("<iiii", 8, 456, 6, 0)
assert hidden.count(last_light) == 1
saved_direction = hidden.index(last_light) + 41 + 12
assert hidden[saved_direction:saved_direction + 12] == bytes(12)
struct.pack_into("<3f", hidden, saved_direction, 0, -1, 0)
stage.write_bytes(hidden)
assert not cli(*bind, "import", stage, 932, scope, review)["visibleAccessory"]
approval = cli(*bind, "preview", review, edit)["token"]
cli(*bind, "compare", review, edit, approval, project / "review", "112,113,120")
assert (project / "review" / "b120.png").is_file()
rows = json.loads((project / "review" / "compare.json").read_bytes())
assert [r["f"] for r in rows] == [112, 113, 120]
assert rows[-1]["changed"] > 0
ok("compare preserves accessory guard and renders the authored hidden-prop fixture")
cli(*bind, "apply", book, edit, token, updated)
project = project.rename(out / "moved")
book, updated = project / book.name, project / updated.name
assert cli(*bind, "info", updated)["revision"] == token
native = project / "new.pmm"
report = cli(*bind, "export", updated, native)
assert "original references" in report["externalNotice"]
expected = bytearray(image)
struct.pack_into("<f", expected, keys[1]["offset"] + 16, .5)
assert native.read_bytes() == expected and (project / "take.pmm").read_bytes() == image
assert cli(*bind, "inspect", native, 932) == report
cli("inspect", native, 932, error="missing dependency")
restored = project / "restored.ydlp"
cli(*bind, "undo", updated, token, restored)
assert restored.read_bytes() == book.read_bytes()
ok("move, reopen, exact native copy and undo")

query = save("observe", dict(actor=7, tracks=["m7/f0"], start=112, end=121, detail=True,
                             verifyFrames=[112, 113, 120]))


def observe(path):
    result = cli(*bind, "observe", path, query)
    assert result["verified"] == [dict(frame=f, equal=True) for f in [112, 113, 120]]
    assert result["profile"]["modelSha256"] == detail["dependencies"][":pmx/7"]
    return {s["frame"]: s["pose"]["weight"] for s in result["traces"][0]["samples"]}


original_weights = observe(restored)
assert original_weights[112] > .9 and original_weights[120] == 1
assert observe(updated)[120] == .5
ok("observe reflects the selected model and history")

# A zero at 112 delays the lead smile without changing the peak at 120.
revision = cli(*bind, "info", book)["revision"]
operation = dict(track="m7/f0", action="insert", frame=112, value=0)
request = save("splice", dict(actor=7, revision=revision, modelSha256=detail["dependencies"][":pmx/7"],
                              operations=[operation], sampleBudget=241))
cli("splice-preview", book, request, error="explicit PMX")
preview = cli(*bind, "splice-preview", book, request)
cli(*bind, "splice-apply", book, request, token, project / "blocked.ydlp", error="stale preview")
spliced = project / "spliced.ydlp"
assert cli(*bind, "splice-apply", book, request, preview["token"], spliced) == preview
assert cli(*bind, "info", spliced)["revision"] == preview["token"]
result = observe(spliced)
assert [result[f] for f in (112, 113, 120)] == [0, .125, 1]
ok("splice replay with external actors and exact weights at 112, 113 and 120")

# Two initial morphs, eight additional records, largest native object id 74.
# Only the count and two links change in the original 0002 payload.
target = bytearray(image)
start = keys[0]["offset"]
count_at = start + 2 * 17
assert struct.unpack_from("<ii", target, count_at) == (8, 50)
struct.pack_into("<i", target, start + 8, 75)
struct.pack_into("<i", target, count_at, 9)
struct.pack_into("<i", target, count_at + 4 + 8, 75)
end = count_at + 4 + 8 * 21
target[end:end] = struct.pack("<iiiifB", 75, 112, 0, 50, 0, 0)
copy = project / "spliced.pmm"
cli(*bind, "export", spliced, copy)
assert copy.read_bytes() == target
assert cli(*bind, "inspect", copy, 932)["sha256"] == preview["pmOut"]
reopened = project / "spliced-copy.ydlp"
cli(*bind, "import", copy, 932, project / "scope.json", reopened)
assert observe(reopened) == result
undone = project / "unspliced.ydlp"
cli(*bind, "undo", spliced, preview["token"], undone)
assert undone.read_bytes() == book.read_bytes()
ok("exact spliced native bytes, reimport, playback and undo")

assert snapshot(library) == before and len(list(library.iterdir())) == len(before)
assert all(library.name.encode() not in data for data in snapshot(project).values())
ok("library unchanged and no external paths persisted")
