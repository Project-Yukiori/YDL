"""Independent VMD records, edited PMM bytes and playback checks on two authored twins."""
from hashlib import sha256
import json
from pathlib import Path
from struct import pack, pack_into
import subprocess
import sys
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2]).resolve()
out.mkdir()
template, book = out / "twins.pmm", out / "base.ydlp"
arm, face = "m7/b1", "m7/f0"
curve = [16, 95, 66, 119]


def cli(*args, error=None):
    if error:
        before = snapshot()
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args, p.stderr)
        assert before == snapshot()
    else:
        assert p.returncode == 0, (args, p.stderr)
        return json.loads(p.stdout) if p.stdout else None


def digest(path):
    return sha256(path.read_bytes()).hexdigest().upper()


def snapshot():
    return {f.relative_to(out): digest(f) for f in out.rglob("*") if f.is_file()}


def save(name, data):
    path = out / (name + ".json")
    path.write_text(json.dumps(data), encoding="utf-8")
    return path


def ok(label):
    print("PASS", label, flush=True)


def fixed(name, width=15):
    return name.encode("cp932").ljust(width, b"\0")


def vmd(header, bones=(), morphs=(), cameras=()):
    sections = [bones, morphs, cameras, [], [], []]
    return fixed("Vocaloid Motion Data 0002", 30) + fixed(header, 20) + b"".join(
        pack("<I", len(records)) + b"".join(records) for records in sections)


def bone(name="右腕", frame=30, x=-1.25, controls=curve):
    c = bytearray(64)
    c[:16:4] = bytes(controls)
    return fixed(name) + pack("<I7f", frame, x, 81, -5, 0, 0, 0, 1) + c


def morph(weight=.375):
    return fixed("笑い") + pack("<If", 34, weight)


def shot(frame, distance):
    return pack("<I7f", frame, distance, 9, 8, 7, .1, .2, .3) + bytes(24) + pack("<IB", 45, 0)


def pick(track, frame, action):
    return dict(track=track, frame=frame, action=action)


cli("sample", template)
raw = template.read_bytes()
pmx = out / "actor.pmx"
pmx.write_bytes(model())
(out / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(out / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
scope = dict(actor=7, start=0, end=76, tracks=[arm, face, "camera"], locks=[], cuts=[19])
cli("import", template, 932, save("scope", scope), book)
revision = cli("info", book)["revision"]
actor = out / "local.vmd"
actor.write_bytes(vmd("Twin", [bone(), bone(frame=40)], [morph()]))
camera = out / "shot.vmd"
camera.write_bytes(vmd("カメラ・照明", cameras=[shot(19, -31), shot(20, -22)]))
take = [pick(arm, 30, "x"), pick(arm, 30, "curveX"), pick(face, 34, "weight")]
cuts = [pick("camera", f, "distance") for f in [19, 20]]


def request(src, fields, rev=revision):
    return dict(revision=rev, sourceSha256=digest(src), actor=7, modelSha256=digest(pmx),
                start=0, end=76, take=fields)


def draft(name, project, src, fields, rev):
    path = out / (name + ".json")
    req = save(name + "-request", request(src, fields, rev))
    before = snapshot()
    report = cli("vmd-draft", project, src, req, path)
    assert snapshot() == before | {path.relative_to(out): report["draftSha256"]}
    assert report["sourceSha256"] == digest(src) and report["revision"] == rev
    save(name + "-report", report)
    preview = cli("preview", project, path)
    assert report["changes"] == preview["changes"]
    return path, report, preview["token"]


patch, report, token = draft("actor", book, actor, take, revision)
assert json.loads(patch.read_bytes()) == [dict(p, values=v) for p, v in zip(take, [[-1.25], curve, [.375]])]
assert [c["impact"] for c in report["changes"]] == [[26, 35], [26, 35], [25, 44]]
assert report["records"][0]["adopted"] == [dict(action=f, track=arm) for f in ("x", "curveX")]
assert report["records"][1]["excluded"] == ["x", "curveX"] and "rotation" in report["unsupported"]["bone"]
ok("explicit local fields, excluded records and identical manual preview")

review = out / "review"
cli("compare", book, patch, token, review, "25,27,30,34,40")
world = json.loads((review / "world.json").read_bytes())
rows = {r["f"]: r for r in json.loads((review / "compare.json").read_bytes())}


def xdelta(frame):
    r = next(t for t in world if t["track"] == arm and t["f"] == frame)
    return r["positionB"][0] - r["positionA"][0]


def bez(t, a, b):
    return 3 * (1-t) * t * ((1-t)*a + t*b) / 127 + t**3


lo, hi = 0., 1.
for _ in range(50):
    mid = (lo + hi)/2
    if bez(mid, curve[0], curve[2]) < .4:
        lo = mid
    else:
        hi = mid
assert abs(xdelta(30) + 1.25) < 1e-6 and abs(xdelta(27) + 1.25 * bez(mid, curve[1], curve[3])) < 1e-4
assert all(t["equal"] for t in world if t["track"].startswith("m19/"))
for f in (27, 30, 34):
    m = next(item for item in rows[f]["morphs"] if item["actor"] == 7)
    assert abs(m["right"]["0"] - (f-24)*.0375) < 1e-6
ok("independent Bezier X, linear weight, key and intermediate playback, other twin unchanged")

edited = out / "actor.ydlp"
cli("apply", book, patch, token, edited)
r2 = cli("info", edited)["revision"]
cam, report, approval = draft("camera", edited, camera, cuts, r2)
assert [c["after"] for c in report["changes"]] == [[-31], [-22]]
cli("compare", edited, cam, approval, out / "cut", "19,20,36")
views = json.loads((out / "cut/compare.json").read_bytes())
assert [r["b"] for r in views[:2]] == [-31, -22] and abs(views[2]["b"] + 19.5) < 1e-5
both = out / "both.ydlp"
cli("apply", edited, cam, approval, both)
native = out / "native.pmm"
cli("export", both, native)
expected = bytearray(raw)
bone_key = raw.index(pack("<4i", 12, 30, 11, 13))
expected[bone_key+16:bone_key+20] = bytes(curve)
pack_into("<f", expected, bone_key+32, -1.25)
pack_into("<f", expected, raw.index(pack("<4i", 52, 34, 51, 53))+16, .375)
for anchor, distance in [((2, 19, 0, 5, -26), -31), ((5, 20, 2, 8, -18), -22)]:
    pack_into("<f", expected, raw.index(pack("<4if", *anchor))+16, distance)
assert native.read_bytes() == expected and raw.endswith(b"YDL!")
cli("import", native, 932, out / "scope.json", out / "reopen.ydlp")
ok("both hard cut states, signed distance, exact native PMM bytes and reimport")

for current, prior in [(both, edited), (edited, book)]:
    restored = out / ("undo-" + current.name)
    cli("undo", current, cli("info", current)["revision"], restored)
    assert restored.read_bytes() == prior.read_bytes()
ok("undo restores both project revisions byte for byte")


def reject(error, src=actor, fields=take, project=book, **changes):
    req = request(src, fields) | changes
    cli("vmd-draft", project, src, save("rejected", req), out / "blocked.json", error=error)


reject("stale revision", project=edited)
reject("changed VMD", sourceSha256=digest(camera))
reject("wrong actor", actor=19)
reject("wrong actor", modelSha256="0"*64)
reject("outside selection", fields=[pick("m19/b1", 30, "x")])
reject("outside selection", start=31)
reject("interpolation outside selection", start=26)
reject("duplicate selection", fields=take+take[:1])
reject("missing VMD", fields=[pick(arm, 31, "x")])
reject("unsupported VMD", fields=take+[pick(arm, 30, "rotation")])
reject("both cut states", camera, cuts[:1])
reject("separate camera", fields=take+cuts)
ok("stale, wrong actor, unsupported field, duplicate selection, frame window and partial cut reject atomically")

locked = out / "locked.ydlp"
policy = dict(scope, locks=[dict(track=arm, start=26, end=27)])
cli("import", template, 932, save("locked", policy), locked)
reject("manual lock", project=locked, revision=cli("info", locked)["revision"])
invalid = out / "invalid.vmd"
for data, err in [
    (vmd("Other", [bone()]), "model header"),
    (vmd("Twin", [bone(), bone()]), "duplicate"),
    (vmd("Twin", [bone(), bone("右腕 ")]), "aliases"),
    (vmd("Twin", [bone("右腕 ")]), "missing VMD"),
    (vmd("Twin", [bone(frame=31)]), "interior key"),
    (vmd("Twin", [bone(controls=[108, 0, 12, 120])]), "invalid curve"),
    (vmd("Twin", [bone(controls=[200, 0, 90, 120])]), "control points"),
    (vmd("Twin", [bone(x=float("inf"))]), "finite"),
    (vmd("Twin", [bone()], [morph(1.5)]), "weight range"),
    (actor.read_bytes().replace(fixed("右腕"), b"\x81" + bytes(14), 1), "CP932"),
    (actor.read_bytes().replace(b"0002", b"0001", 1), "0002"),
]:
    invalid.write_bytes(data)
    fields = take if err == "weight range" else [pick(arm, 31 if err == "interior key" else 30,
                                                        "curveX" if err == "invalid curve" else "x")]
    reject(err, invalid, fields)
parented = bytearray(raw)
offset = raw.index(pack("<4if", 2, 19, 0, 5, -26))
pack_into("<ii", parented, offset+44, 7, 0)
parent = out / "parent.pmm"
parent.write_bytes(parented)
parent_book = out / "parent.ydlp"
cli("import", parent, 932, out / "scope.json", parent_book)
reject("parented camera", camera, cuts, parent_book, revision=cli("info", parent_book)["revision"])
ok("neighbour lock, wrong header, missing destination, CP932, duplicates, aliases, bad curves and numeric range")

cli("vmd-draft", book, actor, out / "actor-request.json", patch, error="destination exists")
cli("apply", book, patch, token, edited, error="destination exists")
cli("apply", book, cam, approval, out / "blocked.ydlp", error="stale preview")
cli("apply", book, patch, approval, out / "blocked.ydlp", error="stale preview")
changed = json.loads(patch.read_bytes())
changed[0]["values"] = [1.5]
cli("apply", book, save("different", changed), token, out / "blocked.ydlp", error="stale preview")
cli("vmd-draft", book, actor, out / "actor-request.json", out / "blocked.ydlp", error="template directory")
cli("vmd-draft", book, actor, out / "actor-request.json", str(template) + ":blocked.json",
    error="invalid local draft path")
cli("--pmx", 7, "denied", pmx, "vmd-draft", book, actor, out / "actor-request.json", out / "blocked.json",
    error="stale PMM record")
sub = out / "sub"
sub.mkdir()
(sub / "other.vmd").write_bytes(actor.read_bytes())
reject("template directory", sub / "other.vmd")

# Positive --pmx and --pmx-map vmd-draft tests (roundtrip, same-folder guard, zero path leak)
vault = out / "secret_vault"
vault.mkdir()
ext_pmx = vault / "SecretActor.pmx"
ext_pmx.write_bytes(model())
(vault / "white.bmp").write_bytes(bitmap((255, 255, 255)))
ext_dir = out / "ext_proj"
ext_dir.mkdir()
ext_pmm = ext_dir / "twins.pmm"
ext_pmm.write_bytes(raw)
(ext_dir / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
ext_actor = ext_dir / "local.vmd"
ext_actor.write_bytes(actor.read_bytes())
ext_camera = ext_dir / "shot.vmd"
ext_camera.write_bytes(camera.read_bytes())
ext_recs = {a["index"]: a["record"] for a in cli("assets", ext_pmm, 932)["actors"]}
pmx_prefix = ["--pmx", 7, ext_recs[7], ext_pmx, "--pmx", 19, ext_recs[19], ext_pmx]
ext_map = ext_dir / "secret_map.json"
ext_map.write_text(json.dumps(dict(actors=[
    dict(actor=7, record=ext_recs[7], file=str(ext_pmx)),
    dict(actor=19, record=ext_recs[19], file=str(ext_pmx)),
])), encoding="utf-8")
map_prefix = ["--pmx-map", ext_map]
ext_scope = ext_dir / "scope.json"
ext_scope.write_text(json.dumps(scope), encoding="utf-8")
ext_book = ext_dir / "ext.ydlp"
cli(*map_prefix, "import", ext_pmm, 932, ext_scope, ext_book)
ext_rev = cli(*map_prefix, "info", ext_book)["revision"]
ext_req = ext_dir / "actor-request.json"
ext_req.write_text(json.dumps(dict(
    revision=ext_rev, sourceSha256=digest(ext_actor), actor=7,
    modelSha256=digest(ext_pmx), start=0, end=76, take=take)), encoding="utf-8")
ext_cam_req = ext_dir / "camera-request.json"
ext_cam_req.write_text(json.dumps(dict(
    revision=ext_rev, sourceSha256=digest(ext_camera), actor=7,
    modelSha256=digest(ext_pmx), start=0, end=76, take=cuts)), encoding="utf-8")


def cli_external(*args, error=None):
    if error:
        before = snapshot()
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    combined = p.stdout + p.stderr
    for secret in (b"secret_vault", b"SecretActor.pmx", b"secret_map.json"):
        assert secret not in combined, (secret, args[:4], combined[:400])
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args[:4], p.stderr)
        assert before == snapshot()
        return None
    assert p.returncode == 0, (args[:4], p.stderr)
    return json.loads(p.stdout) if p.stdout else None


ext_patch_pmx = ext_dir / "draft-pmx.json"
rep_pmx = cli_external(*pmx_prefix, "vmd-draft", ext_book, ext_actor, ext_req, ext_patch_pmx)
assert ext_patch_pmx.read_bytes() == patch.read_bytes()
assert b"secret_vault" not in ext_patch_pmx.read_bytes() and b"SecretActor" not in ext_patch_pmx.read_bytes()
assert rep_pmx["changes"] == cli_external(*pmx_prefix, "preview", ext_book, ext_patch_pmx)["changes"]

ext_patch_map = ext_dir / "draft-map.json"
rep_map = cli_external(*map_prefix, "vmd-draft", ext_book, ext_actor, ext_req, ext_patch_map)
assert ext_patch_map.read_bytes() == patch.read_bytes() and rep_map == rep_pmx

ext_cam_patch = ext_dir / "draft-cam.json"
rep_cam = cli_external(*map_prefix, "vmd-draft", ext_book, ext_camera, ext_cam_req, ext_cam_patch)
assert [c["after"] for c in rep_cam["changes"]] == [[-31], [-22]]

cli_external("vmd-draft", ext_book, ext_actor, ext_req, ext_dir / "blocked.json", error="explicit PMX")
cli_external("--pmx", 7, "denied", ext_pmx, "--pmx", 19, ext_recs[19], ext_pmx,
             "vmd-draft", ext_book, ext_actor, ext_req, ext_dir / "blocked.json", error="stale PMM record")
cli_external(*map_prefix, "vmd-draft", ext_book, actor, ext_req, ext_dir / "blocked.json", error="template directory")
cli_external(*map_prefix, "vmd-draft", ext_book, ext_actor, ext_req, out / "blocked.json", error="template directory")
ok("external --pmx and --pmx-map vmd-draft roundtrip, same-folder guard and zero path leak")

assert raw == template.read_bytes() and not list(out.rglob("*.tmp"))
assert actor.read_bytes() == vmd("Twin", [bone(), bone(frame=40)], [morph()])
assert camera.read_bytes() == vmd("カメラ・照明", cameras=[shot(19, -31), shot(20, -22)])
ok("no overwrites, stale manual approvals, no paths supplied by motion and no partial files")
