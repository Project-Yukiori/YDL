"""Independent checks on the two authored PMM fixtures. Writes only to a new directory."""
import json
import math
from pathlib import Path
import subprocess
import sys
import wave
from pmm.rig import bitmap, model, text

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()
assets = Path(__file__).parent / "pmm"


def cli(*args, error=None):
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args, p.stderr)
        print("PASS reject", error, flush=True)
    else:
        assert p.returncode == 0, (args, p.stderr)
        return json.loads(p.stdout) if p.stdout else None


def save(name, data):
    path = out / (name + ".json")
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


def observe(book, name, query, error=None):
    request = save(name + "-request", query)
    before = {p: p.read_bytes() for p in book.parent.iterdir() if p.is_file()}
    result = cli("observe", book, request, error=error)
    assert before == {p: p.read_bytes() for p in book.parent.iterdir() if p.is_file()}
    if not error:
        save(name, result)
        assert result["verified"] == [dict(frame=f, equal=True) for f in query.get("verifyFrames", [])]
        return result


def fixture(name, timing=False):
    root = out / name
    root.mkdir()
    (root / "actor.pmx").write_bytes(model(timing))
    (root / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (root / "marker.x").write_text("xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n",
                                   encoding="ascii")
    source = root / "take.pmm"
    cli("timing-sample" if timing else "sample", source)
    if timing:
        with wave.open(str(root / "cues.wav"), "wb") as audio:
            audio.setparams((1, 1, 3000, 0, "NONE", "not compressed"))
            audio.writeframes(bytes([128]) * 63000)
    else:
        # Keep the same PMM and PMX morph name, substitute just the authored eyelid offsets.
        smile = text("笑い") + text("")
        blink = text("Blink") + text("")
        (root / "other.pmx").write_bytes(model().split(smile)[0] + smile + model(True).split(blink)[1])
        data = source.read_bytes()
        pos = data.rindex(b"actor.pmx")
        source.write_bytes(data[:pos] + b"other.pmx" + data[pos+9:])
    return source, root / "take.ydlp"


def trace(result, track):
    return next(row for row in result["traces"] if row["track"] == track)


def sample(result, track, frame):
    item = trace(result, track)["samples"][frame - result["request"]["start"]]
    assert item["frame"] == frame
    return item


def pose(result, track, frame):
    return sample(result, track, frame)["pose"]


def apply(book, plan, prefix=""):
    dest = book.with_name(prefix + "edit.ydlp")
    token = cli(prefix + "preview", book, plan)["token"]
    cli(prefix + "apply", book, plan, token, dest)
    return dest


source, book = fixture("twins")
scope = json.loads((assets / "scope.json").read_bytes())
cli("import", source, 932, save("scope", dict(scope, cuts=[19])), book)
regions = [dict(label="mouth", min=[-.8, 13.8, -.2], max=[.8, 14, 0]),
           dict(label="eyes", min=[-.8, 14.4, -.2], max=[.8, 14.9, 0])]
query = dict(actor=7, tracks=["m7/b1", "m7/b4", "m7/f0", "camera"], start=17, end=65,
             regions=regions, rapidDegreesPerFrame=10, relativeTo="m7/b3", verifyFrames=[19, 20, 30, 59])
summary = observe(book, "summary", query)
assert all(t["samples"] is None for t in summary["traces"])
query["detail"] = True
before = observe(book, "original", query)
for t in before["traces"]:
    assert dict(t, samples=None) == trace(summary, t["track"])
other = observe(book, "other", dict(query, actor=19, tracks=["m19/f0"]))
a, b = [result["profile"]["morphs"][0] for result in (before, other)]
assert a["binding"]["name"] == b["binding"]["name"] == "笑い"
assert (a["label"], a["moved"], a["maxDelta"]) == ("mouth", 4, .32)
assert b["label"] == "eyes" and 0 < b["moved"] <= 32 and b["maxDelta"] == .19
assert max(b["vertices"]) < min(a["vertices"])
finger = before["profile"]["bones"][1]
assert finger["parentIndex"] == 3 and finger["binding"]["pmxIndex"] == 4
assert math.isclose(finger["restLength"], math.hypot(.195, .3), abs_tol=1e-6)
print("PASS rest geometry and distinct same-name morph regions", flush=True)
correction = dict(track="m7/f0", modelSha256=before["profile"]["modelSha256"], label="corners")
manual = observe(book, "manual", dict(query, corrections=[correction]))
assert manual["profile"]["morphs"][0] == dict(a, manual="corners", label="corners")
assert manual["traces"] == before["traces"]
print("PASS hash-bound correction leaves motion unchanged", flush=True)
proposal = out / "proposal.json"
cli("advise", book, assets / "intent.json", proposal)
after = observe(apply(book, proposal), "adjusted", query)
p, q = [pose(r, "m7/b4", 30) for r in (before, after)]
assert math.dist(p["world"]["position"], q["world"]["position"]) > .1
assert math.dist(p["local"]["position"], q["local"]["position"]) < .00001
assert math.dist(p["local"]["rotation"], q["local"]["rotation"]) < .000001
assert math.dist(p["direction"], q["direction"]) > .1
assert abs(p["range"] - finger["restLength"]) < .00001
assert pose(before, "m7/f0", 34)["weight"] == pose(after, "m7/f0", 49)["weight"] > 0
print("PASS local finger lock, world displacement, relative direction and delayed smile", flush=True)

source, parent = fixture("timed", True)
scope = dict(actor=19, start=0, end=601, tracks=["m19/b1"], locks=[], cuts=[449])
inventory = cli("import", source, 932, save("parent-scope", scope), parent)["timing"]
linked = dict(actor=7, tracks=["m7/b3", "m7/b4", "m7/f1", "camera"], start=430, end=458,
              detail=True, verifyFrames=[431, 432, 444, 450, 455, 456], relativeTo="m19/b1")
first = observe(parent, "linked", linked)
edited = apply(parent, save("parent-plan", [dict(track="m19/b1", action="turnZ", frame=450, values=[30])]))
second = observe(edited, "follow", linked)
slow = apply(parent, save("slower", dict(start=420, end=480, speed=[1, 4])), "retime-")
third = observe(slow, "aligned", dict(linked, start=464, end=566, verifyFrames=[468, 516, 539, 540, 564]))

arm = trace(before, "m7/b1")
assert arm["rapid"] == [dict(first=59, last=59)]
assert dict(first=51, last=58) in arm["holds"]
assert arm["rotation"] == dict(frame=59, value=16)
assert abs(arm["angularAcceleration"]["value"] - 16) < .00001
tip = trace(before, "m7/b4")
for key in ("speed", "acceleration"):
    assert tip[key]["frame"] == 59
xyz = [pose(before, "m7/b4", f)["world"]["position"] for f in (57, 58, 59)]
assert abs(tip["speed"]["value"] - math.dist(xyz[1], xyz[2])) < .00001
expected = math.hypot(*(x - 2*y + z for x, y, z in zip(*xyz)))
assert abs(tip["acceleration"]["value"] - expected) < .00001
print("PASS stationary arm, rapid accent, velocity and acceleration", flush=True)
camera = trace(before, "camera")
cut, = camera["cuts"]
assert (cut["left"], cut["right"], cut["before"]["distance"], cut["after"]["distance"]) == (19, 20, -26, -18)
assert camera["transitions"] == 46 and 0 < camera["speed"]["value"] < .05
assert sample(before, "camera", 20)["velocity"] is None
assert sample(before, "camera", 21)["acceleration"] is None
assert pose(before, "camera", 52)["world"] == dict(position=[0, 12.4, -17], rotation=[0, 0, 0, 1])
edge = observe(book, "edge", dict(query, start=20, end=21, verifyFrames=[]))
assert edge["partialCuts"] == [19] and trace(edge, "camera")["speed"] is None
print("PASS paired and clipped cuts excluded from dolly rates", flush=True)

assert first["substitutedSavedLight"] and "initial light key" in first["warning"]
assert not before["substitutedSavedLight"] and before["warning"] is None
original = source.read_bytes()
exported = source.with_name("unchanged.pmm")
cli("export", parent, exported)
assert exported.read_bytes() == original
changed = source.with_name("changed.pmm")
cli("export", edited, changed)
data = changed.read_bytes()
keys = next(t["keys"] for t in inventory["tracks"] if t["track"] == "m19/b1")
offset = next(k["offset"] for k in keys if k["frame"] == 450) + 44
assert data != original and data[:offset] == original[:offset] and data[offset+16:] == original[offset+16:]
print("PASS startup lighting isolated, original export exact and only parent rotation edited", flush=True)

states = first["states"]
assert states["outsideParentSubjectBoneIndices"] == [3] and states["constraintBoneIndices"] == [6]
assert [k["frame"] for k in states["keys"]] == [0, 432, 456]
assert [k["state"]["ik"] for k in states["keys"]] == [[True], [False], [True]]
assert states["keys"][1]["state"]["parents"] == [dict(modelIndex=19, boneIndex=1)]
for f in (431, 432, 444, 450, 455, 456):
    a, b = (pose(r, "m7/b4", f)["world"]["position"] for r in (first, second))
    if f in (431, 432, 456):
        assert a == b
    else:
        assert math.dist(a, b) > (.2 if f == 450 else .03)
assert pose(first, "m7/b3", 450)["direction"] is None
assert pose(first, "m7/b3", 450)["world"]["rotation"] != pose(second, "m7/b3", 450)["world"]["rotation"]
print("PASS unchanged actor follows external parent, continuous and independent evaluation", flush=True)
assert [k["frame"] for k in third["states"]["keys"]] == [0, 468, 564]
assert pose(first, "m7/f1", 444)["weight"] == pose(third, "m7/f1", 516)["weight"] == 1
for f in (431, 432, 444, 450, 455, 456):
    for track in ("m7/b3", "m7/b4"):
        assert pose(first, track, f) == pose(third, track, 420 + 4*(f-420))
assert trace(third, "camera")["cuts"] == [dict(trace(first, "camera")["cuts"][0], left=539, right=540)]
print("PASS retimed parent, IK, blink and cut alignment", flush=True)

for n, (options, reason) in enumerate([
    (dict(actor=17), "unknown actor"),
    (dict(tracks=["m19/b1"]), "invalid observation tracks"),
    (dict(tracks=["camera", "camera"]), "invalid observation tracks"),
    (dict(start=65), "invalid observation window"),
    (dict(end=77), "window exceeds playback"),
    (dict(relativeTo="m7/f0"), "invalid reference bone"),
    (dict(verifyFrames=[65]), "invalid verification frame"),
    (dict(rapidDegreesPerFrame=0), "invalid rapid threshold"),
    (dict(regions=regions * 2), "invalid semantic region"),
    (dict(corrections=[dict(correction, modelSha256=other["profile"]["modelSha256"])]), "stale correction")
]):
    observe(book, f"bad{n}", dict(query, **options), error=reason)

light = next(t["keys"][0]["offset"] for t in inventory["tracks"] if t["track"] == "light")
invalid = source.with_name("invalid.pmm")
invalid.write_bytes(original[:light+24] + bytes(12) + original[light+36:])
bad = parent.with_name("invalid.ydlp")
cli("import", invalid, 932, out / "parent-scope.json", bad)
observe(bad, "dark", linked, error="invalid initial light direction")

baked = source.with_name("baked.pmm")
cli("timing-sample", baked, "baked")
dense = parent.with_name("baked.ydlp")
cli("import", baked, 932, save("dense", dict(scope, cuts=[])), dense)
dolly = observe(dense, "dolly", dict(actor=7, tracks=["camera"], start=444, end=453))
row = trace(dolly, "camera")
assert not row["cuts"] and row["transitions"] == 8 and row["samples"] is None
assert abs(row["speed"]["value"] - .01) < .00001
assert abs(row["last"]["distance"] - row["first"]["distance"] - .08) < .00001
print("PASS adjacent baked camera keys remain ordinary motion", flush=True)

ambiguous = dict(actor=7, tracks=["m7/f0"], start=0, end=2, regions=[
    regions[0], dict(regions[0], label="overlap")])
unknown = observe(book, "ambiguous", ambiguous)
assert unknown["profile"]["morphs"][0]["label"] is None
assert {"contact", "physics", "visibility and occlusion"} <= set(unknown["unknown"])
print("PASS ambiguous anatomy and unsupported evidence remain unknown", flush=True)
