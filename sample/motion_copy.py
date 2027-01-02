"""Check a current PMM edit against the VMD wire layout and sampled poses."""
import hashlib
import json
import math
from pathlib import Path
import struct
import subprocess
import sys
from pmm.rig import bitmap, model, text

if not __debug__:
    raise RuntimeError("assertions required")

editor, dll = sys.argv[1:3]
out = Path(sys.argv[3])
out.mkdir()


def snapshot():
    return {p.name: p.read_bytes() for p in out.iterdir()}


def cli(*args, error=None, tool=dll):
    if error:
        before = snapshot()
    proc = subprocess.run(["dotnet", tool, *map(str, args)], capture_output=True)
    if error:
        assert proc.returncode == 1 and error in json.loads(proc.stderr)["error"], (args, proc.stderr)
        assert not proc.stdout and snapshot() == before
        return json.loads(proc.stderr)
    assert proc.returncode == 0, (args, proc.stderr)
    return json.loads(proc.stdout) if proc.stdout else None


def save(name, data):
    path = out / (name + ".json")
    path.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
    return path


def ok(name):
    print("PASS", name, flush=True)


def offsets(inventory, track):
    keys = next(t["keys"] for t in inventory["timing"]["tracks"] if t["track"] == track)
    return {k["frame"]: k["offset"] for k in keys}


def request(book, actor, tracks, name):
    return save(name, dict(revision=cli("info", book)["revision"], actor=actor, tracks=tracks))


def confirm(book, req, token, target, error=None):
    return cli("vmd-copy", book, req, token, "--accept-loss", target, error=error)


def copy(book, req, name):
    before = snapshot()
    preview = cli("vmd-preview", book, req)
    assert snapshot() == before and preview["report"]["losses"]
    path = out / (name + ".vmd")
    assert confirm(book, req, preview["token"], path) == preview
    data = path.read_bytes()
    assert hashlib.sha256(data).hexdigest() == preview["report"]["sha256"]
    assert snapshot() == before | {path.name: data}
    save(name + "-receipt", preview)
    return data, preview


def roundtrip(name):
    src, book, target = [out / (name + ext) for ext in (".vmd", ".ydlp", "-again.vmd")]
    cli("import-vmd", src, book)
    assert cli("info", book, tool=editor)["format"] == "YDLP1"
    cli("export-vmd", book, target)
    assert src.read_bytes() == target.read_bytes()
    return cli("show", book, tool=editor)["beats"][0]["write"]


def fixed(name, width=15):
    return name.encode("cp932").ljust(width, b"\0")


def section(rows):
    return struct.pack("<I", len(rows)) + b"".join(rows)


def expected(header, bones=(), morphs=(), cameras=()):
    return (fixed("Vocaloid Motion Data 0002", 30) + fixed(header, 20)
            + section(bones) + section(morphs) + section(cameras) + bytes(12))


def bone_key(frame, offset):
    pos = offset + (16 if frame else 12)
    curves = current[pos:pos+16]
    columns = bytes(curves[i+4*j] for i in range(4) for j in range(4))
    repeated = b"".join(columns[i:] + bytes(i) for i in range(4))
    return fixed("右腕") + struct.pack("<I", frame) + current[pos+16:pos+44] + repeated


def morph_key(frame, offset):
    pos = offset + (16 if frame else 12)
    return fixed("笑い") + struct.pack("<I", frame) + current[pos:pos+4]


def camera_key(frame, offset):
    pos = offset + (16 if frame else 12)
    controls = current[pos+36:pos+60]
    curves = bytes(controls[i+j] for i in range(0, 24, 4) for j in (0, 2, 1, 3))
    return (struct.pack("<I", frame) + current[pos:pos+28] + curves
            + current[pos+61:pos+65] + current[pos+60:pos+61])


def ease(curve, fraction):
    def bezier(t, a, b):
        return 3*t*(1-t)*((1-t)*a+t*b)/127 + t**3
    x1, y1, x2, y2 = curve
    lo, hi = 0., 1.
    for _ in range(52):
        mid = (lo + hi)/2
        if bezier(mid, x1, x2) < fraction:
            lo = mid
        else:
            hi = mid
    return bezier((lo + hi)/2, y1, y2)


mesh = model()
pmx = out / "actor.pmx"
pmx.write_bytes(mesh)
(out / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(out / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
source, book = out / "take.pmm", out / "take.ydlp"
cli("sample", source)
seed = source.read_bytes()
raw = bytearray(seed)
original = cli("inspect", source, 932)
arm, face = "m7/b1", "m7/f0"
bone = offsets(original, arm)[30]
camera = offsets(original, "camera")[52]
raw[bone+28:bone+32] = bytes([9, 32, 88, 120])
struct.pack_into("<3f", raw, camera+32, .125, -.25, .5)
struct.pack_into("<Bi", raw, camera+76, 1, 47)
raw[camera+72:camera+76] = bytes([33, 1, 79, 97])
source.write_bytes(raw)
policy = dict(actor=7, start=0, end=76, tracks=[arm, face, "m7/b5", "camera"],
              locks=[dict(track="m7/b4", start=0, end=76)], cuts=[19])
scope = save("scope", policy)
cli("import", source, 932, scope, book)
initial = book.read_bytes()
old = request(book, 7, [arm, face], "old")
old_token = cli("vmd-preview", book, old)["token"]
edits = save("edits", [dict(track=t, frame=f, action=a, values=v) for t, f, a, v in [
    (arm, 30, "x", [2]), (arm, 30, "curveX", [18, 5, 42, 121]), (arm, 30, "turnZ", [-30]),
    (face, 34, "weight", [1]), ("camera", 52, "distance", [-15]),
    ("camera", 52, "easeDistance", [35, 5, 92, 120])]])
edited, spliced = out / "edited.ydlp", out / "spliced.ydlp"
token = cli("preview", book, edits)["token"]
cli("apply", book, edits, token, edited)
splice = save("splice", dict(actor=7, revision=token, modelSha256=hashlib.sha256(mesh).hexdigest().upper(),
                             operations=[dict(track=face, action="insert", frame=30, value=0)], sampleBudget=21))
stamp = cli("splice-preview", edited, splice)["token"]
cli("splice-apply", edited, splice, stamp, spliced)
native = out / "current.pmm"
inventory = cli("export", spliced, native)
current = native.read_bytes()
assert current != raw and source.read_bytes() == raw
actor_req = request(spliced, 7, [arm, face], "actor")
camera_req = request(spliced, None, ["camera"], "camera")
data, receipt = copy(spliced, actor_req, "actor")
assert receipt["report"]["revision"] == stamp and receipt["report"]["actor"] == 7
assert data == expected("Twin", [bone_key(f, p) for f, p in offsets(inventory, arm).items()],
                        [morph_key(f, p) for f, p in offsets(inventory, face).items()])
bones, morphs = roundtrip("actor")
ok("current revision after edit and splice, all bone and morph bytes, VMD reimport")

cam, camera_receipt = copy(spliced, camera_req, "shot")
assert camera_receipt["report"]["cuts"] == [19]
assert cam == expected("カメラ・照明", cameras=[camera_key(f, p) for f, p in offsets(inventory, "camera").items()])
lens, = roundtrip("shot")
assert [k["frame"] for k in lens["keys"]] == [0, 19, 20, 52, 75]
assert [k["value"][6] for k in lens["keys"]] == [-26, -26, -18, -15, -16]
assert lens["keys"][3]["value"][3:6] == [.125, -.25, .5] and not lens["keys"][3]["perspective"]
ok("independent camera, complete hard cut, signed distance, rotation, perspective and FOV")

observed = cli("observe", spliced, save("query", dict(actor=7, start=19, end=53, detail=True,
                                                       tracks=[arm, face, "camera"], verifyFrames=[19, 20, 27, 32, 36, 52])))
poses = {t["track"]: {s["frame"]: s["pose"] for s in t["samples"]} for t in observed["traces"]}
weights = {k["frame"]: k["value"] for k in morphs["keys"]}
assert weights[30] == 0 and weights[34] == 1 and poses[face][32]["weight"] == (weights[30]+weights[34])/2
key = next(k for k in bones["keys"] if k["frame"] == 30)
assert key["value"][0] == 2 and key["curves"][0] == [18, 5, 42, 121]
for f in (27, 30):
    blend = ease(key["curves"][3], (f-25)/5)
    angle = math.radians(-10 - 20*blend)/2
    q = [0, 0, math.sin(angle), math.cos(angle)]
    local = poses[arm][f]["local"]
    assert abs(abs(sum(a*b for a, b in zip(q, local["rotation"]))) - 1) < 1e-6
    assert abs(local["position"][0] - (-1.205 + 2*ease(key["curves"][0], (f-25)/5))) < 1e-4
assert [poses["camera"][f]["distance"] for f in (19, 20)] == [-26, -18]
for f in (36, 52):
    for channel, field, lo, hi in [(4, "distance", -18, -15), (5, "fov", 35, 47)]:
        mix = ease(lens["keys"][3]["curves"][channel], (f-20)/32)
        assert abs(poses["camera"][f][field] - (lo+(hi-lo)*mix)) < 1e-4
ok("independent intermediate Bezier samples, local quaternion equivalence and linear smile")

blocked = out / "blocked.vmd"
confirm(spliced, old, old_token, blocked, "stale motion revision")
confirm(spliced, actor_req, old_token, blocked, "stale motion preview")
confirm(spliced, camera_req, receipt["token"], blocked, "stale motion preview")
confirm(spliced, actor_req, receipt["token"], out / "actor.vmd", "destination exists")
confirm(spliced, actor_req, receipt["token"], out / "wrong.pmm", "save in template")
cli("vmd-copy", spliced, actor_req, receipt["token"], blocked, error="vmd-copy")
for actor, ids, reason in [(19, [arm], "scoped actor"), (7, [arm, arm], "unique authorized"),
                           (7, ["m7/b4"], "unique authorized"), (7, [arm, "camera"], "scoped actor"),
                           (None, [face], "scoped actor")]:
    cli("vmd-preview", spliced, request(spliced, actor, ids, "invalid"), error=reason)
ok("revision, selection, explicit loss consent, output protection and no partial files")

previous = out / "previous.ydlp"
cli("undo", spliced, stamp, previous)
assert previous.read_bytes() == edited.read_bytes()
restored = out / "restored.ydlp"
cli("undo", previous, token, restored)
assert restored.read_bytes() == initial and source.read_bytes() == raw
assert cli("vmd-preview", restored, old)["token"] == old_token
second = out / "second.ydlp"
cli("import", source, 932, save("second", dict(policy, actor=19, tracks=["m19/f0"])), second)
second_data, _ = copy(second, request(second, 19, ["m19/f0"], "other"), "other")
assert second_data[30:50] == data[30:50]
other, = roundtrip("other")
assert next(k["value"] for k in other["keys"] if k["frame"] == 34) == .2
ok("same model name, distinct stable actor and original mother project after two undos")


# The stored camera parameters are local to the parent in this fixture.
attached = bytearray(raw)
struct.pack_into("<ii", attached, camera+44, 7, 1)
parent = out / "parent.pmm"
parent.write_bytes(attached)
parent_book = out / "parent.ydlp"
cli("import", parent, 932, scope, parent_book)
cli("vmd-preview", parent_book, request(parent_book, None, ["camera"], "linked"), error="camera@52 requires a parent")
ok("parented camera cannot be silently copied as a world-space shot")


def pmm_name(name):
    payload = name.encode("cp932")
    return bytes([len(payload)]) + payload


def named(tag, header, names):
    variant = mesh.replace(text("Twin"), text(header))
    template = seed
    for prior, replacement in zip(["右腕", "頭", "笑い"], names, strict=True):
        assert template.count(pmm_name(prior)) == 2
        template = template.replace(pmm_name(prior), pmm_name(replacement))
        variant = variant.replace(text(prior), text(replacement))
    pmx.write_bytes(variant)
    path, project = out / (tag+".pmm"), out / (tag+".ydlp")
    path.write_bytes(template)
    cli("import", path, 932, scope, project)
    return project, request(project, 7, [arm, "m7/b5", face], tag)


try:
    full_header = "名"*10
    max_bone, max_morph = "骨"*7 + " ", "顔"*7 + "a"
    maximum, req = named("exact", full_header, [max_bone, "頭", max_morph])
    contents, checked = copy(maximum, req, "exact-motion")
    assert contents[30:50] == full_header.encode("cp932") and contents[54:69] == max_bone.encode("cp932")
    assert checked["report"]["names"][1]["trailingSpace"]
    assert len(roundtrip("exact-motion")) == 3
    ok("exact CP932 field widths and preserved trailing space")

    wide, req = named("wide", full_header+"x", ["骨"*8, "頭", "顔"*8])
    conflict = cli("vmd-preview", wide, req, error="VMD name conflict")
    assert {track for issue in conflict["conflicts"] for track in issue["tracks"]} == {"header", arm, face}
    assert "native PMM" in conflict["alternative"]
    confirm(wide, req, old_token, blocked, "VMD name conflict")
    impossible, req = named("unicode", "😀", ["右腕", "頭", "笑い"])
    why = cli("vmd-preview", impossible, req, error="VMD name conflict")
    assert "unencodable" in why["conflicts"][0]["reason"]
    ok("all oversized names and unencodable model header reported without output")

    for tag, left, right in [("width", "Ａ", "A"), ("trim", "腕", "腕 ")]:
        collision, req = named(tag, "Twin", [left, right, "笑い"])
        conflicts = cli("vmd-preview", collision, req, error="VMD name conflict")["conflicts"]
        assert conflicts == [dict(tracks=[arm, "m7/b5"], reason="name collision after width normalization or trimming")]
    ok("width and trailing-space aliases identify both conflicting tracks")
finally:
    pmx.write_bytes(mesh)

assert source.read_bytes() == raw and book.read_bytes() == initial and native.read_bytes() == current
