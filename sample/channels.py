"""Full-channel PMM 0002 manual edits, extended VMD return, binary oracles and playback checks."""
from hashlib import sha256
import json
import math
from pathlib import Path
from struct import pack, pack_into, unpack_from
import subprocess
import sys
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2]).resolve()
out.mkdir()
template, book = out / "twins.pmm", out / "base.ydlp"
arm, face = "m7/b1", "m7/f0"


def digest(path):
    return sha256(path.read_bytes()).hexdigest().upper()


def snapshot():
    return {f.relative_to(out): digest(f) for f in out.rglob("*") if f.is_file()}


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


def save(name, data):
    path = out / (name + ".json")
    path.write_text(json.dumps(data), encoding="utf-8")
    return path


def save_raw(name, text):
    path = out / (name + ".json")
    path.write_text(text, encoding="utf-8")
    return path


def ok(label):
    print("PASS", label, flush=True)


def fixed(name, width=15):
    return name.encode("cp932").ljust(width, b"\0")


def vmd(header, bones=(), morphs=(), cameras=()):
    sections = [bones, morphs, cameras, [], [], []]
    return fixed("Vocaloid Motion Data 0002", 30) + fixed(header, 20) + b"".join(
        pack("<I", len(records)) + b"".join(records) for records in sections)


def bone_interp(cx, cy, cz, cr, phys_z=None, phys_r=None):
    table = bytearray(64)
    for ch, curve in enumerate((cx, cy, cz, cr)):
        for coord, val in enumerate(curve):
            table[4 * coord + ch] = val
    for sl in range(1, 4):
        table[16 * sl:16 * sl + (16 - sl)] = table[sl:16]
    if phys_z is not None:
        table[2] = phys_z
    if phys_r is not None:
        table[3] = phys_r
    return bytes(table)


def vmd_bone(name="右腕", frame=30, xyz=(0.0, 0.0, 0.0), quat=(0.0, 0.0, 0.0, 1.0), interp=None):
    lin = [20, 20, 107, 107]
    c = interp if interp is not None else bone_interp(lin, lin, lin, lin)
    return fixed(name) + pack("<I7f", frame, *xyz, *quat) + c


def vmd_morph(name="笑い", frame=34, weight=0.375):
    return fixed(name) + pack("<If", frame, weight)


def cam_interp(curves):
    # VMD camera stores each 4-byte channel in (x1, x2, y1, y2) order.
    raw_c = bytearray()
    for x1, y1, x2, y2 in curves:
        raw_c.extend((x1, x2, y1, y2))
    assert len(raw_c) == 24
    return bytes(raw_c)


def vmd_cam(frame, distance, interest, rotation, curves, fov, ortho=0):
    return pack("<I7f", frame, distance, *interest, *rotation) + cam_interp(curves) + pack("<IB", fov, ortho)


def bez(t, a, b):
    return 3 * (1 - t) * t * ((1 - t) * a + t * b) / 127 + t ** 3


def bez_eval(x, curve):
    lo, hi = 0.0, 1.0
    for _ in range(60):
        mid = (lo + hi) / 2
        if bez(mid, curve[0], curve[2]) < x:
            lo = mid
        else:
            hi = mid
    return bez((lo + hi) / 2, curve[1], curve[3])


def cam_eye(look_at, distance, angle):
    ax, ay, _az = angle
    # (0, 0, d) * Rz(-az) * Rx(-ax) * Ry(-ay) in System.Numerics row-vector convention.
    return (
        look_at[0] - distance * math.cos(ax) * math.sin(ay),
        look_at[1] + distance * math.sin(ax),
        look_at[2] + distance * math.cos(ax) * math.cos(ay),
    )


def cam_up(angle):
    ax, ay, az = angle
    # (0, 1, 0) * Rz(-az) * Rx(-ax) * Ry(-ay).
    return (
        math.sin(az) * math.cos(ay) + math.cos(az) * math.sin(ax) * math.sin(ay),
        math.cos(az) * math.cos(ax),
        math.sin(az) * math.sin(ay) - math.cos(az) * math.sin(ax) * math.cos(ay),
    )


def qrotate(q, v):
    x, y, z, w = q
    i, j, k = v
    tx = 2 * (y * k - z * j)
    ty = 2 * (z * i - x * k)
    tz = 2 * (x * j - y * i)
    return (
        i + w * tx + (y * tz - z * ty),
        j + w * ty + (z * tx - x * tz),
        k + w * tz + (x * ty - y * tx),
    )


def z_deg(q):
    x, y, z, w = q
    if w < 0:
        x, y, z, w = -x, -y, -z, -w
    return 2 * math.degrees(math.atan2(z, w))


def observe(project, actor, tracks, start, end, verify):
    q = dict(actor=actor, tracks=tracks, start=start, end=end, detail=True, verifyFrames=verify)
    res = cli("observe", project, save("obs-req", q))
    assert res["verified"] == [dict(frame=f, equal=True) for f in verify]
    return {tr["track"]: {s["frame"]: s["pose"] for s in tr["samples"]} for tr in res["traces"]}


# --- Fixture setup (self-authored, zero external assets) ---
cli("sample", template)
raw = template.read_bytes()
assert raw.endswith(b"YDL!")
pmx = out / "actor.pmx"
pmx.write_bytes(model())
(out / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(out / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")

scope = dict(actor=7, start=0, end=76, tracks=[arm, face, "camera"], locks=[], cuts=[19])
cli("import", template, 932, save("scope", scope), book)
rev0 = cli("info", book)["revision"]

bone30 = raw.index(pack("<4i", 12, 30, 11, 13))
morph34 = raw.index(pack("<4i", 52, 34, 51, 53))
cam19 = raw.index(pack("<4if", 2, 19, 0, 5, -26))
cam20 = raw.index(pack("<4if", 5, 20, 2, 8, -18))
cam52 = raw.index(pack("<4if", 8, 52, 5, 14, -17))
assert raw[cam52 + 76] == 0 and unpack_from("<i", raw, cam52 + 77)[0] == 35

# --- 1. Direct manual patch: ALL new bone + camera channels, byte-exact oracle & perspective toggle ---
cy = [15, 90, 70, 120]
cz = [10, 110, 80, 125]
cr = [30, 5, 110, 15]
erot = [12, 84, 72, 118]
efov = [18, 96, 64, 124]
manual_edits = [
    dict(track=arm, frame=30, action="y", values=[1.5]),
    dict(track=arm, frame=30, action="z", values=[-0.75]),
    dict(track=arm, frame=30, action="curveY", values=cy),
    dict(track=arm, frame=30, action="curveZ", values=cz),
    dict(track=arm, frame=30, action="curveRotation", values=cr),
    dict(track="camera", frame=52, action="rotX", values=[0.25]),
    dict(track="camera", frame=52, action="rotY", values=[-0.5]),
    dict(track="camera", frame=52, action="rotZ", values=[0.125]),
    dict(track="camera", frame=52, action="fov", values=[50]),
    dict(track="camera", frame=52, action="perspective", values=[0]),
    dict(track="camera", frame=52, action="easeRotation", values=erot),
    dict(track="camera", frame=52, action="easeFov", values=efov),
]
patch1 = save("manual1", manual_edits)
prev1 = cli("preview", book, patch1)
changes1 = {c["action"]: c for c in prev1["changes"]}
assert len(changes1) == 12
lin = [20, 20, 107, 107]
assert changes1["y"]["offset"] == bone30 + 36 and changes1["y"]["impact"] == [26, 35] and changes1["y"]["before"] == 0
assert changes1["z"]["offset"] == bone30 + 40 and changes1["z"]["impact"] == [26, 35] and changes1["z"]["before"] == 0
assert changes1["curveY"]["offset"] == bone30 + 20 and changes1["curveY"]["impact"] == [26, 35] and changes1["curveY"]["before"] == lin
assert changes1["curveZ"]["offset"] == bone30 + 24 and changes1["curveZ"]["impact"] == [26, 35] and changes1["curveZ"]["before"] == lin
assert changes1["curveRotation"]["offset"] == bone30 + 28 and changes1["curveRotation"]["impact"] == [26, 35] and changes1["curveRotation"]["before"] == lin
assert changes1["rotX"]["offset"] == cam52 + 32 and changes1["rotX"]["impact"] == [21, 75] and changes1["rotX"]["before"] == 0
assert changes1["rotY"]["offset"] == cam52 + 36 and changes1["rotY"]["impact"] == [21, 75] and changes1["rotY"]["before"] == 0
assert changes1["rotZ"]["offset"] == cam52 + 40 and changes1["rotZ"]["impact"] == [21, 75] and changes1["rotZ"]["before"] == 0
assert changes1["fov"]["offset"] == cam52 + 77 and changes1["fov"]["impact"] == [21, 75] and changes1["fov"]["before"] == 35
assert changes1["perspective"]["offset"] == cam52 + 76 and changes1["perspective"]["impact"] == [21, 75] and changes1["perspective"]["before"] == 1
assert changes1["easeRotation"]["offset"] == cam52 + 64 and changes1["easeRotation"]["impact"] == [21, 52] and changes1["easeRotation"]["before"] == lin
assert changes1["easeFov"]["offset"] == cam52 + 72 and changes1["easeFov"]["impact"] == [21, 52] and changes1["easeFov"]["before"] == lin

m1_book = out / "manual1.ydlp"
cli("apply", book, patch1, prev1["token"], m1_book)
m1_pmm = out / "manual1.pmm"
cli("export", m1_book, m1_pmm)

expected1 = bytearray(raw)
expected1[bone30 + 20:bone30 + 24] = bytes(cy)
expected1[bone30 + 24:bone30 + 28] = bytes(cz)
expected1[bone30 + 28:bone30 + 32] = bytes(cr)
pack_into("<f", expected1, bone30 + 36, 1.5)
pack_into("<f", expected1, bone30 + 40, -0.75)
pack_into("<3f", expected1, cam52 + 32, 0.25, -0.5, 0.125)
expected1[cam52 + 64:cam52 + 68] = bytes(erot)
expected1[cam52 + 72:cam52 + 76] = bytes(efov)
expected1[cam52 + 76] = 1
pack_into("<i", expected1, cam52 + 77, 50)
assert m1_pmm.read_bytes() == expected1 and m1_pmm.read_bytes().endswith(b"YDL!")
cli("import", m1_pmm, 932, out / "scope.json", out / "reimport1.ydlp")

# Toggle perspective back 0 (orthographic) -> 1 (perspective).
patch2 = save("manual2", [dict(track="camera", frame=52, action="perspective", values=[1])])
prev2 = cli("preview", m1_book, patch2)
c_persp, = prev2["changes"]
assert c_persp["offset"] == cam52 + 76 and c_persp["before"] == 0 and c_persp["after"] == [1] and c_persp["impact"] == [21, 75]
m2_book = out / "manual2.ydlp"
cli("apply", m1_book, patch2, prev2["token"], m2_book)
m2_pmm = out / "manual2.pmm"
cli("export", m2_book, m2_pmm)
expected2 = bytearray(expected1)
expected2[cam52 + 76] = 0
assert m2_pmm.read_bytes() == expected2 and m2_pmm.read_bytes().endswith(b"YDL!")
cli("import", m2_pmm, 932, out / "scope.json", out / "reimport2.ydlp")
ok("manual full-channel preview, apply, byte-exact PMM 0002 export, perspective roundtrip and reimport")

# --- 2. Observe playback verification on bone Y/Z/curves and camera rot/fov/perspective/curves ---
b_base = observe(book, 7, [arm], 25, 36, [25, 27, 30, 35])
b_after = observe(m1_book, 7, [arm], 25, 36, [25, 27, 30, 35])
assert observe(book, 19, ["m19/b1"], 25, 36, [27, 30]) == observe(m1_book, 19, ["m19/b1"], 25, 36, [27, 30])
assert b_base[arm][25] == b_after[arm][25] and b_base[arm][35] == b_after[arm][35]
p30_a = b_base[arm][30]["local"]["position"]
p30_b = b_after[arm][30]["local"]["position"]
assert abs((p30_b[0] - p30_a[0])) < 1e-6
assert abs((p30_b[1] - p30_a[1]) - 1.5) < 1e-5
assert abs((p30_b[2] - p30_a[2]) - (-0.75)) < 1e-5
p27_a = b_base[arm][27]["local"]["position"]
p27_b = b_after[arm][27]["local"]["position"]
assert abs((p27_b[1] - p27_a[1]) - 1.5 * bez_eval(0.4, cy)) < 1e-4
assert abs((p27_b[2] - p27_a[2]) - (-0.75) * bez_eval(0.4, cz)) < 1e-4
ang27_base = z_deg(b_base[arm][27]["local"]["rotation"])
ang27_after = z_deg(b_after[arm][27]["local"]["rotation"])
assert abs(ang27_base - (-14.4)) < 1e-2
assert abs(ang27_after - (-10.0 - 11.0 * bez_eval(0.4, cr))) < 2e-2
assert abs(ang27_after - ang27_base) > 1.5

c_base = observe(book, 7, ["camera"], 20, 76, [20, 36, 52, 60])["camera"]
c_m1 = observe(m1_book, 7, ["camera"], 20, 76, [20, 36, 52, 60])["camera"]
c_m2 = observe(m2_book, 7, ["camera"], 20, 76, [20, 36, 52, 60])["camera"]
assert c_base[20] == c_m1[20] == c_m2[20]
assert c_base[36]["fov"] == 35.0 and c_base[36]["perspective"] is True
assert abs(c_m1[36]["fov"] - (35.0 + 15.0 * bez_eval(0.5, efov))) < 1e-4 and c_m1[36]["perspective"] is True
w_rot36 = bez_eval(0.5, erot)
eye36_exp = cam_eye((0.0, 12.4, 0.0), -17.5, (0.25 * w_rot36, -0.5 * w_rot36, 0.125 * w_rot36))
assert math.dist(c_m1[36]["world"]["position"], eye36_exp) < 1e-4
assert math.dist(c_m1[36]["world"]["position"], c_base[36]["world"]["position"]) > 1.0
assert c_m1[52]["fov"] == 50.0 and c_m1[52]["perspective"] is False
assert c_m2[52]["fov"] == 50.0 and c_m2[52]["perspective"] is True
eye52_exp = cam_eye((0.0, 12.4, 0.0), -17.0, (0.25, -0.5, 0.125))
assert math.dist(c_m1[52]["world"]["position"], eye52_exp) < 1e-4
assert math.dist(c_m2[52]["world"]["position"], eye52_exp) < 1e-4
up52_exp = cam_up((0.25, -0.5, 0.125))
up52_got = qrotate(c_m1[52]["world"]["rotation"], (0.0, 1.0, 0.0))
assert math.dist(up52_got, up52_exp) < 1e-4
assert c_m1[60]["perspective"] is False and c_m2[60]["perspective"] is True
assert 35.0 < c_m1[60]["fov"] < 50.0

for cur, prev_book in [(m2_book, m1_book), (m1_book, book)]:
    restored = out / ("undo-" + cur.name)
    cli("undo", cur, cli("info", cur)["revision"], restored)
    assert restored.read_bytes() == prev_book.read_bytes()
ok("observe playback verifies bone Y/Z/curves, camera rot/fov/perspective/curves and byte-exact undo")

# --- 3. vmd-draft extended: full-channel bone + morph (ignoring slice-0 physics bytes) ---
vcx = [16, 95, 66, 119]
vcy = [14, 88, 74, 112]
vcz = [22, 76, 84, 108]
vcr = [28, 12, 92, 121]
vquat = (0.5, -0.5, -0.5, 0.5)
actor_vmd = out / "actor_full.vmd"
actor_vmd.write_bytes(vmd(
    "Twin",
    bones=[
        vmd_bone("右腕", 30, (-1.25, 2.25, -0.5), vquat, bone_interp(vcx, vcy, vcz, vcr, phys_z=99, phys_r=15)),
        vmd_bone("右腕", 40, (0.5, 0.5, 0.5), (0.0, 0.0, 0.0, 1.0)),
    ],
    morphs=[vmd_morph("笑い", 34, 0.375)],
))


def pick(track, frame, action):
    return dict(track=track, frame=frame, action=action)


def vmd_req(src, fields, rev=rev0, extended=True, **extra):
    req = dict(revision=rev, sourceSha256=digest(src), actor=7, modelSha256=digest(pmx),
               start=0, end=76, take=fields)
    if extended is not None:
        req["extended"] = extended
    return req | extra


def run_draft(name, project, src, fields, rev, extended=True):
    patch_path = out / (name + ".json")
    req_path = save(name + "-req", vmd_req(src, fields, rev=rev, extended=extended))
    before = snapshot()
    report = cli("vmd-draft", project, src, req_path, patch_path)
    assert snapshot() == before | {patch_path.relative_to(out): report["draftSha256"]}
    preview = cli("preview", project, patch_path)
    assert report["changes"] == preview["changes"]
    return patch_path, report, preview["token"]


bone_take = [
    pick(arm, 30, "x"),
    pick(arm, 30, "y"),
    pick(arm, 30, "z"),
    pick(arm, 30, "localQuaternion"),
    pick(arm, 30, "curveX"),
    pick(arm, 30, "curveY"),
    pick(arm, 30, "curveZ"),
    pick(arm, 30, "curveRotation"),
    pick(face, 34, "weight"),
]
actor_patch, actor_rep, actor_tok = run_draft("vmd-actor", book, actor_vmd, bone_take, rev0, extended=True)
assert actor_rep["unsupported"] == {"bone": ["tail"], "camera": []}
assert json.loads(actor_patch.read_bytes()) == [
    dict(p, values=v) for p, v in zip(bone_take, [[-1.25], [2.25], [-0.5], list(vquat), vcx, vcy, vcz, vcr, [0.375]])
]
rec30 = next(r for r in actor_rep["records"] if r["kind"] == "bone" and r["frame"] == 30)
rec40 = next(r for r in actor_rep["records"] if r["kind"] == "bone" and r["frame"] == 40)
assert rec30["excluded"] == [] and len(rec30["adopted"]) == 8
assert set(rec40["excluded"]) == {"x", "y", "z", "localQuaternion", "curveX", "curveY", "curveZ", "curveRotation"}

vmd_actor_book = out / "vmd_actor.ydlp"
cli("apply", book, actor_patch, actor_tok, vmd_actor_book)
vmd_actor_pmm = out / "vmd_actor.pmm"
cli("export", vmd_actor_book, vmd_actor_pmm)
exp_actor = bytearray(raw)
exp_actor[bone30 + 16:bone30 + 20] = bytes(vcx)
exp_actor[bone30 + 20:bone30 + 24] = bytes(vcy)
exp_actor[bone30 + 24:bone30 + 28] = bytes(vcz)
exp_actor[bone30 + 28:bone30 + 32] = bytes(vcr)
pack_into("<3f", exp_actor, bone30 + 32, -1.25, 2.25, -0.5)
pack_into("<4f", exp_actor, bone30 + 44, *vquat)
pack_into("<f", exp_actor, morph34 + 16, 0.375)
assert vmd_actor_pmm.read_bytes() == exp_actor and vmd_actor_pmm.read_bytes().endswith(b"YDL!")
ok("vmd-draft extended full-channel bone+morph ignores slice-0 physics bytes and exports byte-exact PMM")

# --- 4. vmd-draft extended: full-channel camera (interior key + hard-cut pair) ---
cam_curves = [
    [10, 90, 50, 120],   # easeX
    [15, 85, 55, 115],   # easeY
    [20, 80, 60, 110],   # easeZ
    [25, 95, 65, 105],   # easeRotation
    [30, 100, 70, 100],  # easeDistance
    [35, 105, 75, 125],  # easeFov
]
cam_vmd = out / "cam_full.vmd"
cam_vmd.write_bytes(vmd(
    "カメラ・照明",
    cameras=[
        vmd_cam(19, -30.5, (0.5, 12.0, -0.5), (0.125, -0.125, 0.0), cam_curves, 42, ortho=1),
        vmd_cam(20, -21.5, (-0.5, 13.0, 0.5), (-0.125, 0.25, 0.0), cam_curves, 55, ortho=0),
        vmd_cam(52, -24.5, (1.25, 13.5, -2.5), (0.25, -0.375, 0.125), cam_curves, 48, ortho=1),
    ],
))
rev_actor = cli("info", vmd_actor_book)["revision"]
cam_actions = [
    ("distance", [-24.5]),
    ("lookX", [1.25]),
    ("lookY", [13.5]),
    ("lookZ", [-2.5]),
    ("rotX", [0.25]),
    ("rotY", [-0.375]),
    ("rotZ", [0.125]),
    ("fov", [48]),
    ("perspective", [0]),
    ("easeX", cam_curves[0]),
    ("easeY", cam_curves[1]),
    ("easeZ", cam_curves[2]),
    ("easeRotation", cam_curves[3]),
    ("easeDistance", cam_curves[4]),
    ("easeFov", cam_curves[5]),
]
cam_take = [pick("camera", 52, act) for act, _ in cam_actions]
cam_patch, cam_rep, cam_tok = run_draft("vmd-cam", vmd_actor_book, cam_vmd, cam_take, rev_actor, extended=True)
assert cam_rep["unsupported"] == {"bone": ["tail"], "camera": []}
assert json.loads(cam_patch.read_bytes()) == [dict(track="camera", frame=52, action=act, values=val) for act, val in cam_actions]

vmd_both_book = out / "vmd_both.ydlp"
cli("apply", vmd_actor_book, cam_patch, cam_tok, vmd_both_book)
vmd_both_pmm = out / "vmd_both.pmm"
cli("export", vmd_both_book, vmd_both_pmm)
exp_both = bytearray(exp_actor)
pack_into("<f", exp_both, cam52 + 16, -24.5)
pack_into("<3f", exp_both, cam52 + 20, 1.25, 13.5, -2.5)
pack_into("<3f", exp_both, cam52 + 32, 0.25, -0.375, 0.125)
for idx, curve in enumerate(cam_curves):
    exp_both[cam52 + 52 + 4 * idx:cam52 + 56 + 4 * idx] = bytes(curve)
exp_both[cam52 + 76] = 1
pack_into("<i", exp_both, cam52 + 77, 48)
assert vmd_both_pmm.read_bytes() == exp_both and vmd_both_pmm.read_bytes().endswith(b"YDL!")
cli("import", vmd_both_pmm, 932, out / "scope.json", out / "vmd_reimport.ydlp")

c_vmd = observe(vmd_both_book, 7, ["camera"], 51, 54, [52])["camera"]
assert c_vmd[52]["fov"] == 48.0 and c_vmd[52]["perspective"] is False and abs(c_vmd[52]["distance"] - (-24.5)) < 1e-6

# Also verify extended camera draft on a hard-cut pair (19 & 20) and byte-exact undo chain.
cut_take = [
    pick("camera", 19, "fov"),
    pick("camera", 19, "perspective"),
    pick("camera", 20, "fov"),
    pick("camera", 20, "rotY"),
    pick("camera", 20, "easeFov"),
]
cut_patch, cut_rep, cut_tok = run_draft("vmd-cut", vmd_actor_book, cam_vmd, cut_take, rev_actor, extended=True)
assert [c["after"] for c in cut_rep["changes"]] == [[42], [0], [55], [0.25], cam_curves[5]]
vmd_cut_book = out / "vmd_cut.ydlp"
cli("apply", vmd_actor_book, cut_patch, cut_tok, vmd_cut_book)
vmd_cut_pmm = out / "vmd_cut.pmm"
cli("export", vmd_cut_book, vmd_cut_pmm)
exp_cut = bytearray(exp_actor)
exp_cut[cam19 + 76] = 1
pack_into("<i", exp_cut, cam19 + 77, 42)
pack_into("<f", exp_cut, cam20 + 36, 0.25)
exp_cut[cam20 + 72:cam20 + 76] = bytes(cam_curves[5])
pack_into("<i", exp_cut, cam20 + 77, 55)
assert vmd_cut_pmm.read_bytes() == exp_cut

for cur, prev_book in [(vmd_both_book, vmd_actor_book), (vmd_actor_book, book)]:
    restored = out / ("undo-" + cur.name)
    cli("undo", cur, cli("info", cur)["revision"], restored)
    assert restored.read_bytes() == prev_book.read_bytes()
ok("vmd-draft extended full-channel camera converts VMD curves, exports byte-exact PMM and undoes cleanly")

# --- 5. Negative & boundary tests (exact error + zero filesystem mutation) ---
def reject_plan(edits, err, project=book):
    p = save("bad-plan", edits)
    cli("preview", project, p, error=err)
    cli("apply", project, p, "0" * 64, out / "blocked.ydlp", error=err)


def reject_raw_plan(text, err, project=book):
    p = save_raw("bad-raw", text)
    cli("preview", project, p, error=err)
    cli("apply", project, p, "0" * 64, out / "blocked.ydlp", error=err)


# 5a. Invalid fov
for val in (0, 180, -5, 45.5):
    reject_plan([dict(track="camera", frame=52, action="fov", values=[val])], "invalid fov")
reject_raw_plan('[{"track":"camera","frame":52,"action":"fov","values":[1e999]}]', "invalid fov")
reject_plan([dict(track="camera", frame=52, action="fov", values=[45, 50])], "invalid arity")
reject_plan([dict(track="camera", frame=52, action="fov", values=[35])], "unchanged edit")

# 5b. Invalid perspective (including -0.0)
for val in (2, -1, 0.5):
    reject_plan([dict(track="camera", frame=52, action="perspective", values=[val])], "invalid perspective")
neg_zero_json = '[{"track":"camera","frame":52,"action":"perspective","values":[-0.0]}]'
assert "-0.0" in neg_zero_json
reject_raw_plan(neg_zero_json, "invalid perspective")
reject_plan([dict(track="camera", frame=52, action="perspective", values=[0, 1])], "invalid arity")
reject_plan([dict(track="camera", frame=52, action="perspective", values=[1])], "unchanged edit")

# 5c. Bad curves on all five new curve actions
for tr, fr, act in [
    (arm, 30, "curveY"),
    (arm, 30, "curveZ"),
    (arm, 30, "curveRotation"),
    ("camera", 52, "easeRotation"),
    ("camera", 52, "easeFov"),
]:
    for bad_curve, err in [
        ([80, 20, 40, 100], "invalid curve"),
        ([20, 128, 107, 107], "invalid curve"),
        ([-1, 20, 107, 107], "invalid curve"),
        ([20.5, 20, 107, 107], "invalid curve"),
        ([20, 20, 107], "invalid arity"),
    ]:
        reject_plan([dict(track=tr, frame=fr, action=act, values=bad_curve)], err)

# 5d. Float32-loss & non-finite on all five new scalar actions + cross-track mismatches
for tr, fr, act in [
    (arm, 30, "y"),
    (arm, 30, "z"),
    ("camera", 52, "rotX"),
    ("camera", 52, "rotY"),
    ("camera", 52, "rotZ"),
]:
    reject_plan([dict(track=tr, frame=fr, action=act, values=[0.123456789])], "float32 loss")
    reject_raw_plan(f'[{{"track":"{tr}","frame":{fr},"action":"{act}","values":[1e999]}}]', "float32 loss")
reject_plan([dict(track=arm, frame=30, action="rotX", values=[0.25])], "unsupported action")
reject_plan([dict(track=arm, frame=30, action="easeFov", values=efov)], "unsupported action")
reject_plan([dict(track="camera", frame=52, action="curveY", values=cy)], "unsupported camera channel")
ok("fov, perspective (-0.0), curves, float32 loss/non-finite and cross-track rejections")

# 5e. vmd-draft extended rejections & default backward-compatibility rejections
def reject_draft(src, fields, err, extended=True, project=book, rev=rev0, **extra):
    req_path = save("bad-draft-req", vmd_req(src, fields, rev=rev, extended=extended, **extra))
    cli("vmd-draft", project, src, req_path, out / "blocked-draft.json", error=err)


bad_slice1 = bytearray(bone_interp(vcx, vcy, vcz, vcr))
bad_slice1[16] = 200  # slice 1 > 127 while slice 0 stays <= 127
bad_curve_vmd = out / "bad_slice1.vmd"
bad_curve_vmd.write_bytes(vmd("Twin", bones=[vmd_bone("右腕", 30, interp=bytes(bad_slice1))]))
reject_draft(bad_curve_vmd, [pick(arm, 30, "curveY")], "invalid curve", extended=True)

bad_quat_vmd = out / "bad_quat.vmd"
bad_quat_vmd.write_bytes(vmd("Twin", bones=[vmd_bone("右腕", 30, quat=(0.0, 0.0, 0.0, 2.0))]))
reject_draft(bad_quat_vmd, [pick(arm, 30, "localQuaternion")], "unit quaternion", extended=True)

half_turn_vmd = out / "half_turn.vmd"
half_turn_vmd.write_bytes(vmd("Twin", bones=[vmd_bone("右腕", 30, quat=(0.0, 0.0, 1.0, 0.0))]))
reject_draft(half_turn_vmd, [pick(arm, 30, "localQuaternion")], "half turn", extended=True)

reject_draft(actor_vmd, [pick(arm, 30, "rotation")], "unsupported VMD", extended=True)
reject_draft(cam_vmd, [pick("camera", 19, "fov")], "both cut states", extended=True)

# Backward compatibility: without extended (omitted and explicit false), new actions are rejected.
for ext_flag in (None, False):
    for act in ("y", "z", "localQuaternion", "curveY", "curveZ", "curveRotation"):
        reject_draft(actor_vmd, [pick(arm, 30, act)], "unsupported VMD", extended=ext_flag)
    for act in ("lookX", "rotX", "fov", "perspective", "easeX", "easeRotation", "easeFov"):
        reject_draft(cam_vmd, [pick("camera", 52, act)], "unsupported VMD", extended=ext_flag)
ok("extended VMD slice-1 bad curve, bad/half-turn quat, unsupported 'rotation' and default backward-compat rejections")

# 5f. Manual locks & interpolation-outside-selection boundaries on new channels
def scoped_book(name, **overrides):
    dest = out / (name + ".ydlp")
    cli("import", template, 932, save(name + "-scope", scope | overrides), dest)
    return dest


for f in (26, 34):
    locked_arm = scoped_book(f"lock-arm-{f}", locks=[dict(track=arm, start=f, end=f + 1)])
    for act, val in [("y", [1.5]), ("z", [-0.75]), ("curveY", cy), ("curveZ", cz), ("curveRotation", cr)]:
        reject_plan([dict(track=arm, frame=30, action=act, values=val)], "manual lock", locked_arm)
for s, e in ((27, 35), (26, 34)):
    narrow_arm = scoped_book(f"win-arm-{s}-{e}", start=s, end=e)
    for act, val in [("y", [1.5]), ("z", [-0.75]), ("curveY", cy), ("curveZ", cz), ("curveRotation", cr)]:
        reject_plan([dict(track=arm, frame=30, action=act, values=val)], "interpolation outside selection", narrow_arm)

for f in (21, 74):
    locked_cam = scoped_book(f"lock-cam-{f}", locks=[dict(track="camera", start=f, end=f + 1)])
    for act, val in [("rotX", [0.25]), ("rotY", [-0.5]), ("rotZ", [0.125]), ("fov", [50]), ("perspective", [0])]:
        reject_plan([dict(track="camera", frame=52, action=act, values=val)], "manual lock", locked_cam)
for s, e in ((22, 75), (21, 74)):
    narrow_cam = scoped_book(f"win-cam-{s}-{e}", start=s, end=e)
    for act, val in [("rotX", [0.25]), ("fov", [50]), ("perspective", [0])]:
        reject_plan([dict(track="camera", frame=52, action=act, values=val)], "interpolation outside selection", narrow_cam)

# Camera curve impact is [prev+1, key.Frame] = [21, 52], NOT [21, 75].
for f in (21, 52):
    locked_cc = scoped_book(f"lock-cc-{f}", locks=[dict(track="camera", start=f, end=f + 1)])
    for act, val in [("easeRotation", erot), ("easeFov", efov)]:
        reject_plan([dict(track="camera", frame=52, action=act, values=val)], "manual lock", locked_cc)
lock_after_key = scoped_book("lock-cam-53", locks=[dict(track="camera", start=53, end=54)])
cli("preview", lock_after_key, save("cc-ok", [
    dict(track="camera", frame=52, action="easeRotation", values=erot),
    dict(track="camera", frame=52, action="easeFov", values=efov),
]))
reject_plan([dict(track="camera", frame=52, action="fov", values=[50])], "manual lock", lock_after_key)

win_cc_exact = scoped_book("win-cc-21-53", start=21, end=53)
cli("preview", win_cc_exact, save("cc-win-ok", [
    dict(track="camera", frame=52, action="easeRotation", values=erot),
    dict(track="camera", frame=52, action="easeFov", values=efov),
]))
for act, val in [("rotX", [0.25]), ("fov", [50]), ("perspective", [0])]:
    reject_plan([dict(track="camera", frame=52, action=act, values=val)], "interpolation outside selection", win_cc_exact)
for s, e in ((22, 53), (21, 52)):
    win_cc_bad = scoped_book(f"win-cc-bad-{s}-{e}", start=s, end=e)
    for act, val in [("easeRotation", erot), ("easeFov", efov)]:
        reject_plan([dict(track="camera", frame=52, action=act, values=val)], "interpolation outside selection", win_cc_bad)

assert template.read_bytes() == raw and not list(out.rglob("*.tmp"))
ok("manual locks and interpolation-window boundaries ([prev+1,next] vs camera curve [prev+1,key.Frame])")
