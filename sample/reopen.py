"""Exercise relocation and binding through the two public commands with authored inputs."""
import json
from pathlib import Path
import struct
import subprocess
import sys
from create import fixture
from pmm.rig import model, bitmap, text

if not __debug__:
    raise RuntimeError("assertions required")

embedded, pmm = sys.argv[1:3]
out = Path(sys.argv[3])
out.mkdir()
here = Path(__file__).resolve().parent
policy = here / "pmm/scope.json"
intent = here / "pmm/intent.json"


def run(dll, *args, error=None):
    result = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        detail = json.loads(result.stderr)
        assert result.returncode == 1 and error in detail["error"], (args, detail)
        print("PASS reject", error, flush=True)
        return detail
    assert result.returncode == 0, (args, result.stderr)
    return json.loads(result.stdout) if result.stdout else None


def save(name, value):
    path = out / (name + ".json")
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


source = out / "origin"
source.mkdir()
single = out / "single.ydlp"
pack = source / "embedded.ydlp"
pack.write_bytes(fixture())
pack.rename(single)
source.rmdir()
info = run(embedded, "info", single)
assert info["format"] == "YDLP1" and info["mode"] == "embedded" and len(info["resources"]) == 2
script = here / "acting.ydl"
edited = out / "edited.ydlp"
preview = run(embedded, "preview", single, script)
assert preview["revision"] == info["revision"]
run(embedded, "apply", single, script, info["revision"], preview["nextRevision"], edited)
assert run(embedded, "info", edited)["revision"] == preview["nextRevision"]
run(pmm, "diagnose", edited, error="Ydl info")
assert single.read_bytes() == fixture()
print("PASS embedded relocation and edit", flush=True)

source.mkdir()
run(pmm, "sample", source / "twins.pmm")
(source / "actor.pmx").write_bytes(model())
(source / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(source / "marker.x").write_text("xof 0303txt 0032\n", encoding="ascii")
take = source / "take.ydlp"
inventory = run(pmm, "import", source / "twins.pmm", 932, policy, take)
before = run(pmm, "info", take)
assert before["format"] == "YDL-PMM/1" and before["mode"] == "external"
assert before["dependencies"] == inventory["dependencies"]
assert before["templateName"] == "twins.pmm" and before["original"] == inventory["sha256"]
moved = out / "moved"
source.rename(moved)
book = moved / take.name
original = book.read_bytes()
assert not source.exists() and run(pmm, "info", book) == before
run(embedded, "show", book, error="Ydl.Pmm info")
alone = out / "alone.ydlp"
alone.write_bytes(original)
run(pmm, "info", alone, error="missing template twins.pmm")
texture = moved / "white.bmp"
texture.rename(out / texture.name)
run(pmm, "info", book, error="missing dependency white.bmp")
(out / texture.name).rename(texture)
print("PASS external relocation and inventory", flush=True)

template = moved / "twins.pmm"
raw = template.read_bytes()
pmx = moved / "actor.pmx"
smile = "笑い"
arm = "右腕"
other = arm.encode("cp932").decode("gbk")
mesh = model()
morph = struct.pack("<i", 1) + text(smile)
assert mesh.count(morph) == 1
prefix, suffix = mesh.split(morph)
record = text(smile) + suffix[:-12]
duplicate = prefix + struct.pack("<i", 2) + record * 2 + suffix[-12:]
failed = moved / "failed.ydlp"
for case, data, track, name, candidates in [
    ("bone", mesh.replace(text("頭"), text(arm)), "m7/b1", arm, [(1, arm), (5, arm)]),
    ("morph", duplicate, "m7/f0", smile, [(0, smile), (1, smile)]),
    ("encoding", mesh.replace(text("頭"), text(other)), "m7/b1", arm, [(1, arm), (5, other)]),
]:
    pmx.write_bytes(data)
    detail = run(pmm, "import", template, 932, policy, failed, error="ambiguous PMX binding")["binding"]
    assert detail["actor"] == 7 and detail["id"] == track and detail["name"] == name
    assert [(c["index"], c["name"]) for c in detail["candidates"]] == candidates
    if case == "encoding":
        assert [(c["page"], c["name"]) for c in detail["readings"]] == [(932, arm), (936, other)]
    save(case, detail)
    assert not failed.exists() and template.read_bytes() == raw and pmx.read_bytes() == data

padded = "腕  "
alternate = moved / "spaces.pmm"
alternate.write_bytes(raw.replace(arm.encode("cp932"), padded.encode("cp932")))
pmx.write_bytes(mesh.replace(text(arm), text(padded)))
bone = run(pmm, "inspect", alternate, 932)["actors"][0]["bones"][1]
assert bone == dict(id="m7/b1", name=padded, pmxIndex=1, pmxName=padded)
pmx.write_bytes(mesh.replace(text(arm), text(padded.rstrip())))
missing = run(pmm, "import", alternate, 932, policy, failed, error="unmatched PMX track")["binding"]
assert missing["name"] == padded and missing["candidates"] == [] and not failed.exists()
pmx.write_bytes(mesh)
repeated = moved / "repeated.pmm"
repeated.write_bytes(raw.replace("頭".encode("cp932"), "根".encode("cp932")))
conflict = run(pmm, "import", repeated, 932, policy, failed, error="ambiguous PMX binding")["binding"]
assert conflict["id"] == "m7/b5" and conflict["previous"] == "m7/b0"
assert conflict["candidates"] == [dict(index=0, name="根")] and not failed.exists()
print("PASS exact binding and trailing spaces", flush=True)

plan = moved / "plan.json"
run(pmm, "advise", book, intent, plan)
manual = [dict(track=t, frame=f, action=a, values=[v]) for t, f, a, v in [
    ("m7/b1", 30, "turnZ", -11), ("m7/b1", 40, "turnZ", -13),
    ("m7/f0", 24, "move", 39), ("m7/f0", 34, "move", 49),
    ("m7/f0", 44, "move", 59), ("camera", 52, "distance", -16)]]
proposal = run(pmm, "preview", book, plan)
written = save("manual", manual)
assert run(pmm, "preview", book, written) == proposal
for label, path in [("advised", plan), ("written", written)]:
    run(pmm, "apply", book, path, proposal["token"], moved / (label + ".ydlp"))
assert (moved / "advised.ydlp").read_bytes() == (moved / "written.ydlp").read_bytes()
combined = save("combined", manual + [dict(track="m7/f0", frame=34, action="weight", values=[.75])])
review = run(pmm, "preview", book, combined)
save("review", review)
assert review["revision"] == before["revision"]
assert review["original"] == before["original"] and review["actor"] == 7
peak = [c for c in review["changes"] if c["frame"] == 34]
assert [c["action"] for c in peak] == ["move", "weight"]
assert all(c["objectIndex"] == 52 and c["targetFrame"] == 49 and c["impact"] == [25, 59] for c in peak)
locked = json.loads(policy.read_bytes())
locked["locks"].append(dict(track="m7/f0", start=57, end=58))
restricted = moved / "locked.ydlp"
run(pmm, "import", template, 932, save("lock", locked), restricted)
run(pmm, "apply", restricted, combined, review["token"], failed, error="manual lock m7/f0 affected by frame 34")
run(pmm, "apply", book, combined, proposal["token"], failed, error="stale preview")
new = moved / "combined.ydlp"
run(pmm, "apply", book, combined, review["token"], new)
copy = moved / "combined.pmm"
run(pmm, "export", new, copy)
data = copy.read_bytes()
peak_header = struct.pack("<4i", 52, 34, 51, 53)
assert raw.count(peak_header) == 2
assert data[raw.index(peak_header):][:20] == struct.pack("<4if", 52, 49, 51, 53, .75)
assert data[raw.rindex(peak_header):][:20] == struct.pack("<4if", 52, 34, 51, 53, .2)
for cut in [(2, 19, 0, 5, -26), (5, 20, 2, 8, -18)]:
    key = struct.pack("<4if", *cut)
    assert raw.count(key) == 1 and data[raw.index(key):][:len(key)] == key
next_edit = save("next", [dict(track="m7/f0", frame=49, action="weight", values=[.6])])
run(pmm, "preview", book, next_edit, error="requires existing interior key")
old_edit = save("old", [dict(track="m7/f0", frame=34, action="weight", values=[.6])])
run(pmm, "preview", new, old_edit, error="requires existing interior key")
second = run(pmm, "preview", new, next_edit)
change = second["changes"][0]
assert change["objectIndex"] == 52 and change["frame"] == change["targetFrame"] == 49
assert change["before"] == .75 and second["revision"] == review["token"]
fine = moved / "fine.ydlp"
run(pmm, "apply", new, next_edit, review["token"], failed, error="stale preview")
run(pmm, "apply", new, next_edit, second["token"], fine)
run(pmm, "undo", fine, review["token"], failed, error="undo mismatch")
back = moved / "back.ydlp"
run(pmm, "undo", fine, second["token"], back)
assert back.read_bytes() == new.read_bytes()
restored = moved / "restored.ydlp"
run(pmm, "undo", back, review["token"], restored)
assert restored.read_bytes() == book.read_bytes() == original
assert not failed.exists() and template.read_bytes() == raw and pmx.read_bytes() == mesh
print("PASS combined edit, stable key, cuts and undo")
