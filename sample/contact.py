"""Probe a skinned hand, another actor and transformed .x geometry in public CLI output."""
import json
import math
from pathlib import Path
from struct import pack
import subprocess
import sys
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")

dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()
rig = out / "rig"
rig.mkdir()
book = rig / "scene.ydlp"


def box(open_top=False):
    points = [(x,y,z) for z in (-1,1) for x,y in [(-1,-.5),(1,-.5),(1,.5),(-1,.5)]]
    faces = [(0,3,2,1), (4,5,6,7), (0,1,5,4), (0,4,7,3), (1,2,6,5)]
    if not open_top:
        faces.append((3,7,6,2))
    return ("xof 0303txt 0032\nMesh Box {\n8;\n" +
            ",\n".join(f"{x};{y};{z};" for x,y,z in points) + f";\n{len(faces)};\n" +
            ",\n".join("4;" + ",".join(map(str, f)) + ";" for f in faces) + ";\n}\n")


def save(name, data):
    path = out / (name + ".json")
    path.write_text(json.dumps(data, indent=2), encoding="utf-8")
    return path


def cli(*args, error=None):
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args, p.stderr)
        print("PASS reject", error, flush=True)
    else:
        assert p.returncode == 0, (args, p.stderr)
        return json.loads(p.stdout) if p.stdout else None


def query(label, data, project=book, error=None):
    files = {p:p.read_bytes() for p in project.parent.iterdir()}
    result = cli("observe", project, save(label+"-request", data), error=error)
    assert files == {p:p.read_bytes() for p in project.parent.iterdir()}
    if error:
        return
    save(label, result)
    assert result["observation"]["verified"] == [dict(frame=f, equal=True) for f in data["verifyFrames"]]
    contact = result["contact"]
    if data["detail"]:
        assert contact["selected"] == [contact["samples"][f-data["start"]] for f in data["verifyFrames"]]
    return contact


def request(start, end, frames, actor=7, bone=3, **options):
    source = f"m{actor}/b{bone}"
    c = dict(source=source, point=[0,-.56,-.19], axis=[0,-1,0], targetPoint=[0,0,0], tolerance=.00001)
    return dict(actor=actor, tracks=[source], start=start, end=end, verifyFrames=frames,
                detail=True, contact=dict(c, **options))


(rig/"actor.pmx").write_bytes(model())
(rig/"white.bmp").write_bytes(bitmap((255,255,255)))
for name in ["table.x","grip.x"]:
    (rig/name).write_text(box(), encoding="ascii")
pmm = rig/"take.pmm"
cli("contact-sample", pmm)
policy = save("scope", dict(actor=7, tracks=["m7/b0"], start=0, end=49,
                            locks=[dict(track="m19/b3", start=16, end=33)]))
cli("import", pmm, 932, policy, book)
table_request = request(0,13,[0,4,8,12], accessory=2, vertex=72)
table = query("table", table_request)
hands = query("hands", request(16,25,[16,20,24], point=[.34,-.16,-.19], targetBone="m19/b3",
                               targetPoint=[-.34,-.16,-.19], vertex=60))
left = query("left", request(27,43,[27,28,32,42], accessory=8, point=[.34,-.16,-.19], vertex=60))
right = query("right", request(28,37,[28,32,36], actor=19, accessory=8, point=[-.34,-.16,-.19], vertex=68))
look = query("look", request(36,41,[36,40], bone=5, axis=[0,0,1], point=[0,0,0], targetBone="m19/b5"))
mouth = query("mouth", request(44,49,[44,48], bone=5, point=[1.33,1.19,-.14], targetBone="m19/b5"))

def close(a, b, tolerance=1e-5):
    assert abs(a-b) <= tolerance, (a,b)


def xyz(p):
    return [p[c] for c in "xyz"]


assert table["count"] == 13
for f, row in enumerate(table["samples"]):
    dy = (abs(f-8)-4)/16
    assert row["geometry"] == "closed convex" and row["faces"] == 12
    assert row["vertex"] == row["anchor"]
    for key in ("anchorHit","vertexHit"):
        hit = row[key]
        close(hit["signedDistance"], dy)
        close(hit["distance"], abs(dy))
        assert hit["nearSurface"] == (dy == 0)
        assert hit["penetrating"] == (dy < 0)
        close(math.dist(xyz(hit["closest"]), [-2.205,9.54,-.19]), 0)
        assert all(abs(hit["face"][s]["y"] - 9.54) < .00001 for s in "abc")
assert table["vertex"]["near"] == 2 and table["vertex"]["penetrating"] == 7
assert table["vertex"]["deepest"]["frame"] == 8
print("PASS table separation, surface contact and depth in model units", flush=True)
single = query("single", request(8,9,[8], accessory=2, vertex=72))
assert single["samples"][0] == table["samples"][8]
summary = query("summary", dict(table_request, detail=False))
assert summary == dict(table, samples=None)
print("PASS continuous frames, independent seek, single-frame and summary agree", flush=True)

proxy = query("proxy", request(4,5,[4], accessory=2, point=[0,0,0], vertex=72))
assert proxy["anchor"]["near"] == 0 and proxy["vertex"]["near"] == 1
close(proxy["anchor"]["nearest"]["anchorHit"]["distance"], .56)
print("PASS bone proxy separated while the skinned vertex touches", flush=True)

hidden = query("hidden", request(12,17,[12,13,15,16], vertex=60, targetBone="m19/b3"))
assert hidden["vertex"]["measured"] == 2
for row in hidden["samples"]:
    assert row["vertex"] == hidden["samples"][0]["vertex"]
    assert (row["anchorHit"] is None) == (13 <= row["frame"] < 16)
    assert (row["vertexHit"] is None) == (13 <= row["frame"] < 16)
print("PASS reverse draw order, target visibility changes and rebased source vertex", flush=True)
assert hands["vertex"]["near"] == 5 and hands["vertex"]["unknownInterior"] == 9
for s in hands["samples"]:
    assert s["vertexHit"]["penetrating"] is None and s["anchorHit"]["signedDistance"] is None
    assert s["vertexHit"]["nearSurface"] == (s["frame"] <= 20)
assert hands["samples"][-1]["vertexHit"]["distance"] > 1.7
back = query("lean", request(16,25,[16,24], actor=19, vertex=68, targetBone="m7/b3",
                             point=[-.34,-.16,-.19], targetPoint=[.34,-.16,-.19]))
poses = json.loads((out/"lean.json").read_bytes())["observation"]["traces"][0]["samples"]
p, q = poses[0]["pose"], poses[-1]["pose"]
close(math.dist(p["local"]["position"],q["local"]["position"]), 0)
close(math.dist(p["local"]["rotation"],q["local"]["rotation"]), 0)
assert math.dist(xyz(back["samples"][0]["vertex"]), xyz(back["samples"][-1]["vertex"])) > 1.7
assert hands["samples"][0]["vertex"] == back["samples"][0]["vertex"]
print("PASS paired hand contact breaks after lean despite unchanged local wrist", flush=True)

for f in range(28,37):
    a, b = left["samples"][f-27], right["samples"][f-28]
    assert a["target"] == b["target"]
    for row in (a,b):
        assert row["vertexHit"]["nearSurface"] and not row["vertexHit"]["penetrating"]
        assert row["anchorHit"]["nearSurface"] and not row["anchorHit"]["penetrating"]
        close(row["target"]["y"], 9.94 + (4-abs(f-32))/8)
    close(b["vertex"]["x"]-a["vertex"]["x"], 1.32)
for row in (left["samples"][0], left["samples"][-1]):
    assert row["geometry"] == "not published" and row["vertexHit"] is None
assert left["vertex"]["unknownInterior"] == 2
print("PASS two vertices on opposite faces of the bone-parented moving grip, hidden geometry unknown", flush=True)

for i, row in enumerate(look["samples"]):
    close(row["gazeDegrees"], 90-i*22.5)
    close(row["range"], 2)
    close(row["localOffset"]["z"], 2*math.sin(i*math.pi/8))
assert look["aligned"]["frame"] == 40 and "visibility" in look["unknown"]
print("PASS frame-by-frame gaze transfer and relative bearing without a visibility claim", flush=True)

a, b = mouth["samples"][0], mouth["samples"][-1]
assert a["anchor"] == b["anchor"] and a["target"] == b["target"]
assert a["anchorHit"]["distance"] > .02 and b["anchorHit"]["nearSurface"]
assert b["anchorHit"]["face"]["index"] != a["anchorHit"]["face"]["index"]
assert any(abs(b["anchorHit"]["face"][v]["y"]-14.19) < 1e-5 for v in "abc")
print("PASS animated expression deforms target triangles although both bone anchors stay fixed", flush=True)


def variant(name, mesh, table_text):
    folder = out / name
    folder.mkdir()
    for asset in ["take.pmm","white.bmp","grip.x"]:
        (folder/asset).write_bytes((rig/asset).read_bytes())
    (folder/"actor.pmx").write_bytes(mesh)
    (folder/"table.x").write_text(table_text, encoding="ascii")
    dest = folder/"scene.ydlp"
    cli("import", folder/"take.pmm", 932, policy, dest)
    return dest


opened = variant("open", model(), box(open_top=True))
hole = query("hole", request(8,9,[8], accessory=2, vertex=72), opened)["samples"][0]
assert hole["geometry"] == "open or inconsistent" and hole["faces"] == 10
assert hole["anchorHit"]["penetrating"] is None and hole["vertexHit"]["signedDistance"] is None
close(hole["vertexHit"]["distance"], .75)
print("PASS opening removes the lid, no inferred inside", flush=True)

# Collapse one triangle of the authored trousers by duplicating its first vertex position.
mesh = model()
corner = pack("<3f", -.9, 8, .1)
index = mesh.index(corner)
assert mesh[index+38:index+50] == pack("<3f", -.1, 8, .1)
fold = variant("collapsed", mesh[:index+38] + corner + mesh[index+50:], box())
broken = query("broken", request(16,17,[16], targetBone="m19/b3"), fold)["samples"][0]
assert broken["degenerate"] == 1 and broken["anchorHit"]["penetrating"] is None
print("PASS degenerate face skipped, no volume claim", flush=True)

for i, (changes, reason) in enumerate([
    (dict(source="m19/b3"), "select contact source bone"),
    (dict(targetBone="m19/b3"), "select one contact target"),
    (dict(accessory=None), "select one contact target"),
    (dict(accessory=None, targetBone="m7/b1"), "different target actor"),
    (dict(accessory=None, targetBone="m19/f0"), "unknown target bone"),
    (dict(accessory=0), "unknown target accessory"),
    (dict(vertex=128), "invalid source vertex"),
    (dict(vertex=-1), "invalid source vertex"),
    (dict(point=[0,1]), "invalid contact vector"),
    (dict(axis=[0,0,0]), "invalid gaze axis"),
    (dict(targetPoint=[1e90,0,0]), "invalid contact vector"),
    (dict(tolerance=-1), "invalid contact tolerance")
]):
    query(f"reject-{i}", dict(table_request, contact=dict(table_request["contact"], **changes)), error=reason)
query("off-end", dict(table_request, end=50), error="window exceeds playback")
query("off-check", dict(table_request, verifyFrames=[13]), error="invalid verification frame")
legacy = dict(table_request)
del legacy["contact"]
old = cli("observe", book, save("legacy", legacy))
assert "contact" not in old and "contact" not in old["request"]
assert old["locks"] == [dict(track="m19/b3",start=16,end=33)]
export = rig / "copy.pmm"
cli("export", book, export)
assert export.read_bytes() == pmm.read_bytes()
print("PASS old observation schema and lock intact, exported bytes identical", flush=True)
