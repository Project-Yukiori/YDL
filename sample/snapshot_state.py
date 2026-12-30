"""End-to-end verification of M4 opt-in shot snapshot state, physics separation,
startup pop / loop seam audits, hold-drift root causes, auto-blink overlap guard,
playback equivalence audits, continuity diagnostics, external --pmx-map, and MCP parity."""
from contextlib import contextmanager
import copy
import hashlib
import json
import math
from pathlib import Path
import struct
import subprocess
import sys
from pmm.rig import bitmap, integer, text

if not __debug__:
    raise RuntimeError("assertions required")

dll, root = Path(sys.argv[1]), Path(sys.argv[2]).resolve()
root.mkdir()

LINEAR_4 = bytes([20, 20, 107, 107] * 4)
LINEAR_6 = bytes([20, 20, 107, 107] * 6)
BEZIER_Y_EASE = bytes([20, 20, 107, 107, 15, 110, 35, 122, 20, 20, 107, 107, 20, 20, 107, 107])

BONE_NAMES = [
    "Root",        # 0
    "Arm",         # 1
    "Elbow",       # 2
    "Wrist",       # 3
    "Hand",        # 4
    "Head",        # 5
    "Foot",        # 6
    "HairStrand",  # 7 (DeformAfterPhysics + Dynamic RB in physics rig)
    "SkirtPanel",  # 8 (DeformAfterPhysics + DynamicAndBoneMerge RB in physics rig)
    "HairTip",     # 9 (DeformAfterPhysics + Dynamic RB in physics rig)
]
MORPH_NAMES = ["Smile", "Blink", "SmileEye", "Wink"]

PROP_PLATE_X = """xof 0303txt 0032
Mesh PropPlate { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,2,1;; }
"""

LEGACY_SNAPSHOT_KEYS = {
    "request", "scope", "identity", "head", "tail",
    "entryStep", "exitStep", "holds", "replay", "evidence",
}
M4_OPTIONAL_KEYS = {
    "deterministicState", "physicsSummary", "startupPop",
    "loopSeam", "holdAudits", "blinkAudit", "playbackAudit",
}

SECRET_VAULT = "SECRET_SNAP_VAULT"
SECRET_MODEL = "secret_phys_model.pmx"
SECRET_MAP = "SECRET_SNAP_MAP.json"


# =====================================================================
# Generic math, IO, and CLI helpers
# =====================================================================

def q_axis(axis: str, deg: float):
    half = math.radians(deg) / 2.0
    s, c = math.sin(half), math.cos(half)
    if axis == "X":
        return (s, 0.0, 0.0, c)
    if axis == "Y":
        return (0.0, s, 0.0, c)
    assert axis == "Z"
    return (0.0, 0.0, s, c)


def v_len(v) -> float:
    return math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2])


def sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def snapshot_dir(folder: Path) -> dict[Path, bytes]:
    return {p.relative_to(folder): p.read_bytes() for p in sorted(folder.rglob("*")) if p.is_file()}


def save(path: Path, value) -> Path:
    path.write_text(json.dumps(value, indent=2), encoding="utf-8")
    return path


def cli_raw(*args, error=None, check_dir: Path | None = None):
    before = snapshot_dir(check_dir) if check_dir is not None else None
    p = subprocess.run(["dotnet", str(dll), *map(str, args)], capture_output=True)
    if check_dir is not None:
        assert snapshot_dir(check_dir) == before, ("unexpected mutation", args)
    if error is not None:
        assert p.returncode == 1, (args, p.returncode, p.stdout[:300], p.stderr[:300])
        err_obj = json.loads(p.stderr)
        assert error in err_obj["error"], (args, error, err_obj)
        return p
    assert p.returncode == 0, (args, p.returncode, p.stderr[:500])
    return p


def cli(*args, error=None, check_dir: Path | None = None):
    p = cli_raw(*args, error=error, check_dir=check_dir)
    if error is not None:
        return json.loads(p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def ok(label: str):
    print("PASS", label, flush=True)


# =====================================================================
# Self-authored PMX 2.0 binary builder (pure kinematic & physics rigs)
# =====================================================================

def build_rig_pmx(*, physics: bool = False, extra_joints: int = 0, model_name: str = "SynthRig") -> bytes:
    """Build a 100% self-authored PMX 2.0 rig.

    When physics=False: 0 rigid bodies, 0 joints, 0 soft bodies, 0 DeformAfterPhysics bones.
    When physics=True:  6 rigid bodies (2 Static, 2 bone-bound Dynamic, 1 DynamicAndBoneMerge,
                        and 1 unattached Dynamic with BoneIndex=-1),
                        3 + extra_joints SpringDof6 joints, and 3 DeformAfterPhysics bones.
    """
    vertices = []
    materials = []

    def paint(name, rgb):
        materials.append((name, rgb, []))

    def quad(pts, bone_idx):
        start = len(vertices)
        for px, py, pz in pts:
            vertices.append(struct.pack("<8fBBf", px, py, pz, 0.0, 0.0, -1.0, 0.0, 0.0, 0, bone_idx, 1.0))
        materials[-1][2].extend((start, start + 2, start + 1, start, start + 3, start + 2))

    paint("body", (0.2, 0.45, 0.55))
    quad([(-0.8, 9.5, 0.1), (0.8, 9.5, 0.1), (0.8, 13.0, 0.1), (-0.8, 13.0, 0.1)], 0)
    quad([(-1.4, 11.5, -0.1), (-1.0, 11.5, -0.1), (-1.0, 13.0, -0.1), (-1.4, 13.0, -0.1)], 1)
    quad([(-1.4, 10.1, -0.1), (-1.0, 10.1, -0.1), (-1.0, 11.5, -0.1), (-1.4, 11.5, -0.1)], 2)
    quad([(-1.3, 9.7, -0.1), (-1.0, 9.7, -0.1), (-1.0, 10.1, -0.1), (-1.3, 10.1, -0.1)], 3)
    quad([(-1.1, 9.3, -0.1), (-0.9, 9.3, -0.1), (-0.9, 9.8, -0.1), (-1.1, 9.8, -0.1)], 4)
    quad([(-0.8, 0.0, -0.1), (-0.2, 0.0, -0.1), (-0.2, 0.4, -0.1), (-0.8, 0.4, -0.1)], 6)

    paint("head", (0.92, 0.78, 0.64))
    quad([(-0.9, 13.2, -0.1), (0.9, 13.2, -0.1), (0.9, 15.0, -0.1), (-0.9, 15.0, -0.1)], 5)
    mouth_start = len(vertices)
    quad([(-0.4, 13.6, -0.12), (0.4, 13.6, -0.12), (0.4, 13.75, -0.12), (-0.4, 13.75, -0.12)], 5)
    left_eye_start = len(vertices)
    quad([(-0.55, 14.3, -0.12), (-0.25, 14.3, -0.12), (-0.25, 14.5, -0.12), (-0.55, 14.5, -0.12)], 5)
    right_eye_start = len(vertices)
    quad([(0.25, 14.3, -0.12), (0.55, 14.3, -0.12), (0.55, 14.5, -0.12), (0.25, 14.5, -0.12)], 5)

    paint("cloth", (0.35, 0.25, 0.55))
    quad([(-0.6, 14.8, 0.2), (0.6, 14.8, 0.2), (0.6, 15.4, 0.2), (-0.6, 15.4, 0.2)], 7)
    quad([(-0.9, 8.8, 0.1), (0.9, 8.8, 0.1), (0.9, 9.5, 0.1), (-0.9, 9.5, 0.1)], 8)
    quad([(-0.5, 13.8, 0.25), (0.5, 13.8, 0.25), (0.5, 14.6, 0.25), (-0.5, 14.6, 0.25)], 9)

    assert len(vertices) < 127
    data = bytearray()
    data += struct.pack("<4sf9B", b"PMX ", 2.0, 8, 1, 0, 1, 1, 1, 1, 1, 1)
    data += text(model_name) + text(model_name) + text("") + text("")
    data += integer(len(vertices)) + b"".join(vertices)
    faces = bytes(i for _, _, tris in materials for i in tris)
    data += integer(len(faces)) + faces
    data += integer(1) + text("white.bmp")
    data += integer(len(materials))
    for name, rgb, tris in materials:
        data += text(name) + text("")
        data += struct.pack("<11fB5f", *rgb, 1.0, 0, 0, 0, 1.0, *(c * 0.4 for c in rgb), 1, 0, 0, 0, 0, 0)
        data += struct.pack("<bbBBB", 0, -1, 0, 1, 0) + text("") + integer(len(tris))

    dap = 0x1000 if physics else 0
    bone_defs = [
        ("Root", (0.0, 0.0, 0.0), -1, 0, 0x1E),
        ("Arm", (-1.2, 13.0, 0.0), 0, 0, 0x1A),
        ("Elbow", (-1.2, 11.5, 0.0), 1, 0, 0x1A),
        ("Wrist", (-1.2, 10.1, 0.0), 2, 0, 0x1A),
        ("Hand", (-1.0, 9.8, 0.0), 3, 0, 0x1A),
        ("Head", (0.0, 13.0, 0.0), 0, 0, 0x1A),
        ("Foot", (-0.5, 0.0, 0.0), 0, 0, 0x1E),
        ("HairStrand", (0.0, 15.0, 0.0), 5, 1 if physics else 0, 0x1E | dap),
        ("SkirtPanel", (0.0, 9.5, 0.0), 0, 1 if physics else 0, 0x1E | dap),
        ("HairTip", (0.0, 14.0, 0.2), 7, 1 if physics else 0, 0x1E | dap),
    ]
    assert [b[0] for b in bone_defs] == BONE_NAMES
    data += integer(len(bone_defs))
    for name, (bx, by, bz), parent, depth, flags in bone_defs:
        data += text(name) + text("")
        data += struct.pack("<3fbiH3f", bx, by, bz, parent, depth, flags, 0.0, -0.5, 0.0)

    # Morphs: 0=Smile, 1=Blink, 2=SmileEye, 3=Wink
    data += integer(4)
    # 0: Smile (mouth)
    data += text("Smile") + text("") + struct.pack("<BBi", 3, 1, 4)
    for vi in range(mouth_start, mouth_start + 4):
        data += struct.pack("<B3f", vi, 0.0, 0.15, 0.0)
    # 1: Blink (both eyes)
    data += text("Blink") + text("") + struct.pack("<BBi", 2, 1, 8)
    for vi in list(range(left_eye_start, left_eye_start + 4)) + list(range(right_eye_start, right_eye_start + 4)):
        data += struct.pack("<B3f", vi, 0.0, -0.15, 0.0)
    # 2: SmileEye (both eyes)
    data += text("SmileEye") + text("") + struct.pack("<BBi", 2, 1, 8)
    for vi in list(range(left_eye_start, left_eye_start + 4)) + list(range(right_eye_start, right_eye_start + 4)):
        data += struct.pack("<B3f", vi, 0.0, 0.1, 0.0)
    # 3: Wink (right eye)
    data += text("Wink") + text("") + struct.pack("<BBi", 2, 1, 4)
    for vi in range(right_eye_start, right_eye_start + 4):
        data += struct.pack("<B3f", vi, 0.0, -0.15, 0.0)

    # Display frames: 0
    data += integer(0)

    if not physics:
        data += integer(0)  # RigidBodies
        data += integer(0)  # Joints
        return bytes(data)

    # Real binary PMX 2.0 RigidBodies:
    # 2 Static (Head=5, Root=0), 2 bone-bound Dynamic (HairStrand=7, HairTip=9),
    # 1 DynamicAndBoneMerge (SkirtPanel=8), and 1 unattached Dynamic (BoneIndex=-1).
    rigid_bodies = [
        ("HeadAnchor", 5, 0, 0xFFFF, 0, (0.8, 0.8, 0.8), (0.0, 14.0, 0.0), (0.0, 0.0, 0.0), 1.0, 0.5, 0.5, 0.0, 0.5, 0),
        ("PelvisAnchor", 0, 0, 0xFFFF, 1, (0.8, 0.6, 0.5), (0.0, 9.5, 0.0), (0.0, 0.0, 0.0), 1.0, 0.5, 0.5, 0.0, 0.5, 0),
        ("HairBodyA", 7, 1, 0xFFFD, 2, (0.25, 0.8, 0.25), (0.0, 14.6, 0.2), (0.0, 0.0, 0.0), 0.4, 0.6, 0.6, 0.0, 0.5, 1),
        ("HairBodyB", 9, 1, 0xFFFD, 2, (0.25, 0.8, 0.25), (0.0, 13.8, 0.25), (0.0, 0.0, 0.0), 0.3, 0.6, 0.6, 0.0, 0.5, 1),
        ("SkirtBody", 8, 2, 0xFFFB, 1, (0.9, 0.7, 0.4), (0.0, 9.1, 0.1), (0.0, 0.0, 0.0), 0.5, 0.7, 0.7, 0.0, 0.5, 2),
        ("FreeCollider", -1, 3, 0xFFF7, 0, (0.3, 0.3, 0.3), (0.0, 5.0, 0.0), (0.0, 0.0, 0.0), 0.2, 0.5, 0.5, 0.0, 0.5, 1),
    ]
    data += integer(len(rigid_bodies))
    for rb_name, bone_idx, grp, mask, shape, sz, pos, rot, mass, ld, rd, rep, fric, op in rigid_bodies:
        data += text(rb_name) + text("")
        data += struct.pack(
            "<bBHB3f3f3f5fB",
            bone_idx, grp, mask, shape,
            *sz, *pos, *rot,
            mass, ld, rd, rep, fric, op,
        )

    # Real binary PMX 2.0 SpringDof6 Joints (type=0)
    joints = [
        ("HairJointA", 0, 2, (0.0, 15.0, 0.2)),
        ("HairJointB", 2, 3, (0.0, 14.2, 0.22)),
        ("SkirtJoint", 1, 4, (0.0, 9.5, 0.1)),
    ]
    for j in range(extra_joints):
        joints.append((f"ExtraSpring{j}", 2, 3, (0.0, 14.1, 0.22)))
    data += integer(len(joints))
    for jname, rb_a, rb_b, jpos in joints:
        data += text(jname) + text("")
        data += struct.pack(
            "<Bbb24f",
            0, rb_a, rb_b,
            *jpos,
            0.0, 0.0, 0.0,
            0.0, 0.0, 0.0,
            0.0, 0.0, 0.0,
            -0.3, -0.3, -0.3,
            0.3, 0.3, 0.3,
            0.0, 0.0, 0.0,
            10.0, 10.0, 10.0,
        )
    return bytes(data)


# =====================================================================
# Self-authored PMM 0002 binary builder (lossless roundtrip)
# =====================================================================

def pmm_str(value: str) -> bytes:
    raw = value.encode("cp932")
    return bytes([len(raw)]) + raw


def pmm_fixed(value: str, width: int) -> bytes:
    raw = value.encode("cp932")
    return raw + bytes(width - len(raw))


def build_pmm(
    *,
    models: list[dict],
    last_frame: int,
    camera_keys: list[tuple] | None = None,
    accessories: list[dict] | None = None,
    physics_sim_mode: int = 0,
    physics_ground: bool = True,
    gravity_accel: float = 9.8,
) -> bytes:
    """Build a 100% lossless PMM 0002 file supporting multiple models, OP mounts,
    accessories, camera cuts, custom Bezier curves, and PhysicsSimulationMode."""
    accessories = accessories or []
    if camera_keys is None:
        camera_keys = [
            (0, -26.0, (0.0, 12.0, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 35),
            (last_frame, -26.0, (0.0, 12.0, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 35),
        ]
    camera_keys = sorted(camera_keys, key=lambda r: r[0])
    assert camera_keys[0][0] == 0

    out = bytearray()
    out += b"Polygon Movie maker 0002" + bytes(6)
    first_actor = models[0]["index"]
    out += struct.pack("<3if7BBB", 800, 600, 400, 35.0, 0, 0, 0, 0, 0, 0, 0, first_actor, len(models))

    for draw_order, m in enumerate(models):
        actor_idx = m["index"]
        bone_names = m.get("bone_names", BONE_NAMES)
        morph_names = m.get("morph_names", MORPH_NAMES)
        op_subjects = m.get("op_subjects", [])
        op_states = m.get("op_states", [])
        assert len(op_subjects) == len(op_states)
        bone_tracks = m.get("bone_tracks", {})
        morph_tracks = m.get("morph_tracks", {})
        model_keys = m.get("model_keys", [(0, True, [(-1, -1)] * len(op_subjects))])
        model_keys = sorted(model_keys, key=lambda r: r[0])
        assert model_keys[0][0] == 0

        out += bytes([actor_idx])
        out += pmm_str(m["name"]) + pmm_str(m.get("en_name", m["name"])) + pmm_fixed(m["pmx_path"], 256) + bytes([0])
        out += struct.pack("<i", len(bone_names))
        for bname in bone_names:
            out += pmm_str(bname)
        out += struct.pack("<i", len(morph_names))
        for mname in morph_names:
            out += pmm_str(mname)
        out += struct.pack("<i", 0)  # constraints
        out += struct.pack("<i", len(op_subjects))
        for subj in op_subjects:
            out += struct.pack("<i", subj)
        out += struct.pack("<BBi4iBii", draw_order, 1, 0, -1, -1, -1, -1, 0, 0, last_frame)

        # Bone keyframes
        n_bones = len(bone_names)
        next_obj = n_bones + 10
        initial_bones, extra_bones, bone_states = [], [], []
        for bi in range(n_bones):
            raw_entries = bone_tracks.get(bi, [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0))])
            entries = []
            for row in sorted(raw_entries, key=lambda r: r[0]):
                f = row[0]
                pos = row[1]
                rot = row[2]
                interp = row[3] if len(row) >= 4 else LINEAR_4
                phys_off = row[4] if len(row) >= 5 else False
                entries.append((f, pos, rot, interp, phys_off))
            assert entries[0][0] == 0
            ids = [bi] + [next_obj + k for k in range(len(entries) - 1)]
            next_obj += max(0, len(entries) - 1)
            for k, (f, pos, rot, interp, phys_off) in enumerate(entries):
                prev_id = 0 if k == 0 else ids[k - 1]
                nxt_id = 0 if k + 1 == len(entries) else ids[k + 1]
                body = struct.pack("<3i", f, prev_id, nxt_id) + interp + struct.pack("<7fBB", *pos, *rot, 0, 1 if phys_off else 0)
                if k == 0:
                    initial_bones.append(body)
                    bone_states.append(struct.pack("<7f3B", *pos, *rot, 0, 1 if phys_off else 0, 0))
                else:
                    extra_bones.append(struct.pack("<i", ids[k]) + body)
        out += b"".join(initial_bones)
        out += struct.pack("<i", len(extra_bones)) + b"".join(extra_bones)

        # Morph keyframes
        n_morphs = len(morph_names)
        next_mobj = n_morphs + 10
        initial_morphs, extra_morphs, morph_states = [], [], []
        for mi in range(n_morphs):
            entries = sorted(morph_tracks.get(mi, [(0, 0.0)]), key=lambda r: r[0])
            assert entries[0][0] == 0
            ids = [mi] + [next_mobj + k for k in range(len(entries) - 1)]
            next_mobj += max(0, len(entries) - 1)
            for k, (f, weight) in enumerate(entries):
                prev_id = 0 if k == 0 else ids[k - 1]
                nxt_id = 0 if k + 1 == len(entries) else ids[k + 1]
                body = struct.pack("<3ifB", f, prev_id, nxt_id, weight, 0)
                if k == 0:
                    initial_morphs.append(body)
                    morph_states.append(struct.pack("<f", weight))
                else:
                    extra_morphs.append(struct.pack("<i", ids[k]) + body)
        out += b"".join(initial_morphs)
        out += struct.pack("<i", len(extra_morphs)) + b"".join(extra_morphs)

        # Model keyframes (visibility + outside parents)
        mk_ids = [0] + [1 + k for k in range(len(model_keys) - 1)]
        extra_mk = []
        for k, (f, vis, ops) in enumerate(model_keys):
            assert len(ops) == len(op_subjects)
            prev_id = 0 if k == 0 else mk_ids[k - 1]
            nxt_id = 0 if k + 1 == len(model_keys) else mk_ids[k + 1]
            rec = bytearray(struct.pack("<3iB", f, prev_id, nxt_id, 1 if vis else 0))
            for pm_idx, pb_idx in ops:
                rec += struct.pack("<2i", pm_idx, pb_idx)
            rec += bytes([0])  # selected
            if k == 0:
                out += rec
            else:
                extra_mk.append(struct.pack("<i", mk_ids[k]) + rec)
        out += struct.pack("<i", len(extra_mk)) + b"".join(extra_mk)

        # States + outside parent states + model tail
        out += b"".join(bone_states) + b"".join(morph_states)
        for begin_f, end_f, pm_idx, pb_idx in op_states:
            out += struct.pack("<4i", begin_f, end_f, pm_idx, pb_idx)
        out += struct.pack("<BfBB", 0, 1.0, 1, 0)

    # Camera keyframes
    cam_ids = [0] + [2 + k for k in range(len(camera_keys) - 1)]
    extra_cams = []
    for k, row in enumerate(camera_keys):
        f, dist, look, ang, pm, pb, interp, persp, fov = row
        prev_id = 0 if k == 0 else cam_ids[k - 1]
        nxt_id = 0 if k + 1 == len(camera_keys) else cam_ids[k + 1]
        rec = struct.pack("<3if6f2i", f, prev_id, nxt_id, dist, *look, *ang, pm, pb)
        rec += interp + struct.pack("<BiB", 0 if persp else 1, fov, 0)
        if k == 0:
            out += rec
        else:
            extra_cams.append(struct.pack("<i", cam_ids[k]) + rec)
    out += struct.pack("<i", len(extra_cams)) + b"".join(extra_cams)
    _, dist0, look0, ang0, _, _, _, persp0, _ = camera_keys[0]
    out += struct.pack("<9fB", *look0, look0[0], look0[1], look0[2] + dist0, *ang0, 0 if persp0 else 1)

    # Light
    out += struct.pack("<3i6fB", 0, 0, 0, 0.6, 0.6, 0.6, 0.5, -1.0, 1.0, 0)
    out += struct.pack("<i6f", 0, 0.6, 0.6, 0.6, 0.5, -1.0, 1.0)

    # Accessories
    out += struct.pack("<BiB", 0, 0, len(accessories))
    for acc in accessories:
        out += pmm_fixed(acc["name"], 100)
    for draw_idx, acc in enumerate(accessories):
        out += bytes([acc["index"]]) + pmm_fixed(acc["name"], 100) + pmm_fixed(acc["x_file"], 256) + bytes([draw_idx])
        pm = acc.get("parent_model", -1)
        pb = acc.get("parent_bone", -1)
        pos = acc.get("pos", (0.0, 0.0, 0.0))
        rot = acc.get("rot", (0.0, 0.0, 0.0))
        scale = acc.get("scale", 0.1)
        vis_byte = 1 if acc.get("visible", True) else 0
        raw_kfs = acc.get("keyframes")
        if raw_kfs is None:
            kfs = [(0, vis_byte, pm, pb, pos, rot, scale)]
        else:
            kfs = sorted(raw_kfs, key=lambda r: r[0])
            assert kfs[0][0] == 0
        kf_ids = [0] + [1 + k for k in range(len(kfs) - 1)]
        extra_acc_kfs = []
        for k, (af, avis, apm, apb, apos, arot, ascale) in enumerate(kfs):
            prev_id = 0 if k == 0 else kf_ids[k - 1]
            nxt_id = 0 if k + 1 == len(kfs) else kf_ids[k + 1]
            rec = struct.pack("<3iB2i7fBB", af, prev_id, nxt_id, avis, apm, apb, *apos, *arot, ascale, 0, 0)
            if k == 0:
                out += rec
            else:
                extra_acc_kfs.append(struct.pack("<i", kf_ids[k]) + rec)
        out += struct.pack("<i", len(extra_acc_kfs)) + b"".join(extra_acc_kfs)
        _, vis0, pm0, pb0, pos0, rot0, scale0 = kfs[0]
        out += struct.pack("<B2i7fBB", vis0, pm0, pb0, *pos0, scale0, *rot0, 0, 0)

    # Settings + PhysicsSimulationMode + Gravity + SelfShadow + Tail
    out += struct.pack("<4iB3B2i", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
    out += bytes([0]) + pmm_fixed("", 256)
    out += struct.pack("<2if", 0, 0, 0.0) + pmm_fixed("", 256) + struct.pack("<i", 0)
    out += struct.pack("<2if", 0, 0, 0.0) + pmm_fixed("", 256) + struct.pack("<4B", 0, 0, 0, 0)
    out += struct.pack("<f2ifBB", 30.0, 0, 0, 0.0, 0, physics_sim_mode)
    out += struct.pack("<fi3fB", gravity_accel, 0, 0.0, -1.0, 0.0, 0)
    out += struct.pack("<3iBif3fB", 0, 0, 0, 0, 0, gravity_accel, 0.0, -1.0, 0.0, 0)
    out += struct.pack("<i", 0)
    out += struct.pack("<Bf", 1, 0.01)
    out += struct.pack("<3iBfB", 0, 0, 0, 1, 0.01, 0)
    out += struct.pack("<i", 0)
    out += struct.pack("<3iB2i", 0, 0, 0, 0, -1, -1) + bytes(64)
    out += struct.pack("<3BiB", 0, 0, 1 if physics_ground else 0, 0, 0) + b"YDL!"
    return bytes(out)


def import_project(pmm_path: Path, scope_obj: dict, out_ydlp: Path, extra_args=()):
    scope_path = out_ydlp.with_suffix(".scope.json")
    save(scope_path, scope_obj)
    cli(*extra_args, "import", pmm_path, 932, scope_path, out_ydlp)
    return cli(*extra_args, "info", out_ydlp)


# =====================================================================
# JSON-RPC 2.0 stdio MCP client (with strict zero-leak canary guard)
# =====================================================================

def check_strict_schema(node, path="root"):
    assert isinstance(node, dict), (path, node)
    t = node.get("type")
    is_obj = t == "object" or (isinstance(t, list) and "object" in t)
    if is_obj:
        assert node.get("additionalProperties") is False, (path, node)
    for key, prop in node.get("properties", {}).items():
        check_strict_schema(prop, f"{path}.{key}")
    if "items" in node and isinstance(node["items"], dict):
        check_strict_schema(node["items"], f"{path}[]")
    for sub_key in ("$defs", "definitions"):
        for dname, dval in node.get(sub_key, {}).items():
            check_strict_schema(dval, f"{path}.{sub_key}.{dname}")
    for comb in ("anyOf", "oneOf", "allOf"):
        for i, item in enumerate(node.get(comb, [])):
            check_strict_schema(item, f"{path}.{comb}[{i}]")


def check_no_leak(raw: bytes, canaries: list[bytes], context: str):
    for secret in canaries:
        assert secret not in raw, (secret, context, raw[:600])


class DirectorClient:
    def __init__(self, proc: subprocess.Popen, canaries: list[bytes]):
        self.proc = proc
        self.canaries = canaries
        self.serial = 0

    def send_raw(self, raw: bytes):
        self.proc.stdin.write(raw + b"\n")
        self.proc.stdin.flush()

    def receive(self):
        line = self.proc.stdout.readline()
        assert line.endswith(b"\n"), line[:200]
        check_no_leak(line, self.canaries, "mcp stdout")
        item = json.loads(line)
        assert item["jsonrpc"] == "2.0" and ("result" in item) != ("error" in item), item
        return item

    def rpc(self, method: str, params=None, notify: bool = False):
        self.serial += 1
        msg = dict(jsonrpc="2.0", method=method)
        if not notify:
            msg["id"] = self.serial
        if params is not None:
            msg["params"] = params
        self.send_raw(json.dumps(msg).encode("utf-8"))
        if notify:
            return None
        resp = self.receive()
        assert resp["id"] == msg["id"], (msg, resp)
        assert "result" in resp, resp
        return resp["result"]

    def call(self, name: str, arguments=None, fail: bool = False):
        params = dict(name=name)
        if arguments is not None:
            params["arguments"] = arguments
        res = self.rpc("tools/call", params)
        assert res["isError"] is fail, (name, str(res)[:400])
        body = json.loads(res["content"][0]["text"])
        assert res["structuredContent"] == body, (name, res)
        if fail:
            assert set(body.keys()) == {"where", "message"} and body["where"] and body["message"], (name, body)
        return body


@contextmanager
def director_session(*args, prefix=(), canaries: list[bytes]):
    cmd = ["dotnet", str(dll), *map(str, prefix), "mcp", *map(str, args)]
    with subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as proc:
        client = DirectorClient(proc, canaries)
        try:
            init = client.rpc("initialize", dict(
                protocolVersion="2025-11-25",
                capabilities={},
                clientInfo=dict(name="snapshot-state-test", version="1"),
            ))
            assert init["serverInfo"] == {"name": "ydl-director", "version": "1.0.0"}
            client.rpc("notifications/initialized", notify=True)
            tools = {t["name"]: t for t in client.rpc("tools/list")["tools"]}
            check_strict_schema(tools["snapshot"]["inputSchema"], "snapshot")
            yield client, tools
        finally:
            proc.stdin.close()
            err = proc.stderr.read()
            rem = proc.stdout.read()
            check_no_leak(err + rem, canaries, "mcp shutdown")
            rc = proc.wait()
            assert rc == 0 and err == b"" and rem == b"", (rc, err[:300], rem[:200])


# =====================================================================
# Fixture 1: Pure Kinematic 2-Actor Scene (Scenarios 1, 2, 6, 7, 9)
# =====================================================================

kin_dir = root / "kin_base"
kin_dir.mkdir()
(kin_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(kin_dir / "prop_plate.x").write_text(PROP_PLATE_X, encoding="ascii")
kin_pmx = kin_dir / "kin_actor.pmx"
kin_pmx.write_bytes(build_rig_pmx(physics=False, model_name="KinRig"))
kin_sha = sha256_file(kin_pmx)

kin_models = [
    dict(
        index=7,
        name="Alpha",
        pmx_path="kin_actor.pmx",
        bone_tracks={
            # Root moves + rotates smoothly across [10, 50] so head=20 & tail=40 have linear + angular vel
            0: [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (10, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (50, (4.0, 0.0, 0.0), q_axis("Y", 40.0)),
                (260, (4.0, 0.0, 0.0), q_axis("Y", 40.0)),
            ],
            # Arm rotates cleanly so peakTailAngularVelocity is also exercised
            1: [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (20, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (40, (0.0, 0.0, 0.0), q_axis("Z", 60.0)),
                (260, (0.0, 0.0, 0.0), q_axis("Z", 60.0)),
            ],
            # Foot: planted [100, 241), guard key at 240, lift at 260
            6: [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (100, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (240, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (260, (0.0, 1.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
            ],
            # HairStrand moves gently so accessory a2 (attached to b7) also moves
            7: [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (20, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (60, (0.0, 0.0, 2.0), (0.0, 0.0, 0.0, 1.0)),
                (260, (0.0, 0.0, 2.0), (0.0, 0.0, 0.0, 1.0)),
            ],
        },
        morph_tracks={
            0: [(0, 0.0), (20, 0.0), (35, 0.5), (50, 0.5)],
            1: [(0, 0.0), (10, 0.0), (12, 0.0), (14, 0.0)],
            2: [(0, 0.0), (20, 0.0), (24, 1.0), (32, 1.0), (36, 0.0)],
            3: [(0, 0.0), (45, 0.0), (46, 1.0), (47, 0.0)],
        },
        op_subjects=[4],
        op_states=[(25, 45, 19, 3)],
        model_keys=[
            (0, True, [(-1, -1)]),
            (25, True, [(19, 3)]),
            (45, True, [(-1, -1)]),
        ],
    ),
    dict(
        index=19,
        name="Beta",
        pmx_path="kin_actor.pmx",
        bone_tracks={
            0: [(0, (2.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)), (260, (2.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0))],
        },
        morph_tracks={0: [(0, 0.0)], 1: [(0, 0.0)], 2: [(0, 0.0)], 3: [(0, 0.0)]},
    ),
]
kin_cameras = [
    (0, -26.0, (0.0, 12.0, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 35),
    (19, -26.0, (0.0, 12.0, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 35),
    (20, -20.0, (0.5, 12.0, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 40),
    (30, -20.0, (1.0, 12.0, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 40),
    (31, -24.0, (0.0, 12.5, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 35),
    (40, -24.0, (0.0, 12.5, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 35),
    (41, -28.0, (0.0, 11.5, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 30),
    (260, -28.0, (0.0, 11.5, 0.0), (0.0, 0.0, 0.0), -1, -1, LINEAR_6, True, 30),
]
kin_accessories = [
    dict(index=2, name="PropPlate", x_file="prop_plate.x", parent_model=7, parent_bone=7, pos=(0.0, 0.0, 0.0), scale=0.1, visible=True),
]
kin_pmm = kin_dir / "kin_scene.pmm"
kin_pmm.write_bytes(build_pmm(models=kin_models, last_frame=260, camera_keys=kin_cameras, accessories=kin_accessories, physics_sim_mode=0))
kin_scope = dict(
    actor=7,
    start=0,
    end=261,
    tracks=["camera", "m7/b0", "m7/b1", "m7/b6", "m7/f0", "m7/f1"],
    locks=[dict(track="m7/b4", start=0, end=261)],
    cuts=[19, 30, 40],
)
kin_book = kin_dir / "kin_scene.ydlp"
kin_info = import_project(kin_pmm, kin_scope, kin_book)
kin_rev = kin_info["revision"]
kin_orig_files = snapshot_dir(kin_dir)

# Physics-rig PMX + PhysicsSimulationMode = 0 AND PhysicsSimulationMode = 2
phys0_dir = root / "phys_sim0"
phys0_dir.mkdir()
(phys0_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(phys0_dir / "prop_plate.x").write_text(PROP_PLATE_X, encoding="ascii")
phys_pmx_bytes = build_rig_pmx(physics=True, model_name="PhysRig")
(phys0_dir / "phys_actor.pmx").write_bytes(phys_pmx_bytes)
phys_sha = sha256_file(phys0_dir / "phys_actor.pmx")

phys_model_spec = [
    dict(
        index=7,
        name="PhysLead",
        pmx_path="phys_actor.pmx",
        bone_tracks={
            0: [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)), (100, (1.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0))],
            7: [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), LINEAR_4, False),
                (50, (0.0, 0.0, 0.5), (0.0, 0.0, 0.0, 1.0), LINEAR_4, True),
                (100, (0.0, 0.0, 0.5), (0.0, 0.0, 0.0, 1.0), LINEAR_4, False),
            ],
        },
        morph_tracks={0: [(0, 0.0), (50, 0.5)], 1: [(0, 0.0)], 2: [(0, 0.0)], 3: [(0, 0.0)]},
    )
]
phys_acc = [
    dict(index=2, name="PropPlate", x_file="prop_plate.x", parent_model=7, parent_bone=7, pos=(0.0, 0.0, 0.0), scale=0.1, visible=True),
]
phys_scope = dict(actor=7, start=0, end=101, tracks=["camera", "m7/b0", "m7/f0"], locks=[], cuts=[])

phys0_pmm = phys0_dir / "phys_sim0.pmm"
phys0_pmm.write_bytes(build_pmm(models=phys_model_spec, last_frame=100, accessories=phys_acc, physics_sim_mode=0))
phys0_book = phys0_dir / "phys_sim0.ydlp"
phys0_rev = import_project(phys0_pmm, phys_scope, phys0_book)["revision"]
phys0_orig_files = snapshot_dir(phys0_dir)

phys2_dir = root / "phys_sim2"
phys2_dir.mkdir()
(phys2_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(phys2_dir / "prop_plate.x").write_text(PROP_PLATE_X, encoding="ascii")
(phys2_dir / "phys_actor.pmx").write_bytes(phys_pmx_bytes)
phys2_pmm = phys2_dir / "phys_sim2.pmm"
phys2_pmm.write_bytes(build_pmm(models=phys_model_spec, last_frame=100, accessories=phys_acc, physics_sim_mode=2))
phys2_book = phys2_dir / "phys_sim2.ydlp"
phys2_rev = import_project(phys2_pmm, phys_scope, phys2_book)["revision"]
phys2_orig_files = snapshot_dir(phys2_dir)

# Heavy physics rig (64+ SpringDof6 joints -> recommendedPrerollFrames == 90)
heavy_dir = root / "phys_heavy"
heavy_dir.mkdir()
(heavy_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(heavy_dir / "heavy_actor.pmx").write_bytes(build_rig_pmx(physics=True, extra_joints=62, model_name="HeavyRig"))
heavy_sha = sha256_file(heavy_dir / "heavy_actor.pmx")
heavy_pmm = heavy_dir / "heavy.pmm"
heavy_pmm.write_bytes(build_pmm(
    models=[dict(index=7, name="HeavyLead", pmx_path="heavy_actor.pmx")],
    last_frame=100,
    physics_sim_mode=0,
))
heavy_book = heavy_dir / "heavy.ydlp"
heavy_rev = import_project(heavy_pmm, phys_scope, heavy_book)["revision"]
heavy_orig_files = snapshot_dir(heavy_dir)


def kin_cast(*, beta_proxies: bool = False):
    c0 = dict(
        id="alpha", actor=7, modelSha256=kin_sha,
        center="m7/b0", gaze="m7/b5",
        blinkTrack="m7/f1", eyeTracks=["m7/f1", "m7/f2", "m7/f3"],
        contacts=[dict(source="m7/b7", point=[0, 0, 0], axis=[0, 0, 1], targetPoint=[0, 0, 0], accessory=2, tolerance=0.001)],
    )
    c1 = dict(id="beta", actor=19, modelSha256=kin_sha)
    if beta_proxies:
        c1.update(center="m19/b0", gaze="m19/b5", blinkTrack="m19/f1", eyeTracks=["m19/f1", "m19/f2", "m19/f3"])
    return [c0, c1]


# =====================================================================
# SCENARIO 1: Legacy Digest & Schema Compatibility
# =====================================================================

req_legacy = dict(
    revision=kin_rev, scene="s1", name="legacy", summary="baseline",
    start=20, end=41, prerollStart=16,
    cast=kin_cast(), pending=["hold stance"], plants=[],
)
req_legacy_path = save(root / "s1_legacy_req.json", req_legacy)
raw_leg_1 = cli_raw("snapshot", kin_book, req_legacy_path, check_dir=kin_dir).stdout
raw_leg_2 = cli_raw("snapshot", kin_book, req_legacy_path, check_dir=kin_dir).stdout
assert raw_leg_1 == raw_leg_2
leg_obj = json.loads(raw_leg_1)
assert leg_obj["format"] == "YDL-Shot/1" and len(leg_obj["digest"]) == 64
assert set(leg_obj["snapshot"].keys()) == LEGACY_SNAPSHOT_KEYS
assert not (set(leg_obj["snapshot"].keys()) & M4_OPTIONAL_KEYS)
assert "audit" not in leg_obj["snapshot"]["request"]

# Opting into empty-flag audit (all false) omits all 7 optional sections too
req_opt_off = dict(req_legacy, audit=dict(
    includeStateSummary=False, includePhysicsSummary=False,
    includePlaybackAudit=False, includeHoldDiagnostics=False,
))
off_obj = cli("snapshot", kin_book, save(root / "s1_optoff_req.json", req_opt_off), check_dir=kin_dir)
assert set(off_obj["snapshot"].keys()) == LEGACY_SNAPSHOT_KEYS
assert "audit" in off_obj["snapshot"]["request"] and off_obj["digest"] != leg_obj["digest"]

# PhysicsSimulationMode == 2 without audit fails closed
phys2_legacy_req = dict(
    revision=phys2_rev, scene="s1", name="phys2_legacy", summary="blocked",
    start=10, end=31, prerollStart=0,
    cast=[dict(id="phys_lead", actor=7, modelSha256=phys_sha)],
    pending=[], plants=[],
)
cli("snapshot", phys2_book, save(root / "s1_phys2_legacy.json", phys2_legacy_req),
    error="preview does not simulate physics", check_dir=phys2_dir)
ok("Scenario 1: legacy digest stability, exact key set, and PhysicsSimulationMode=2 fail-closed")


# =====================================================================
# SCENARIO 2: Rich deterministicState vs physicsSummary Separation
# =====================================================================

req_s2 = dict(
    revision=kin_rev, scene="s2", name="rich_kin", summary="state vs physics",
    start=20, end=41, prerollStart=16,
    cast=kin_cast(beta_proxies=False),
    pending=["hold stance"],
    plants=[dict(track="m7/b6", start=20, end=41, tolerance=0.01)],
    audit=dict(includeStateSummary=True, includePhysicsSummary=True, includePlaybackAudit=True, includeHoldDiagnostics=True),
)
s2 = cli("snapshot", kin_book, save(root / "s2_kin_req.json", req_s2), check_dir=kin_dir)
snap_s2 = s2["snapshot"]
ds = snap_s2["deterministicState"]
assert ds["headFrame"] == 20 and ds["tailFrame"] == 40 and ds["fps"] == 30
assert [a["actor"] for a in ds["actors"]] == [7, 19]

a7, a19 = ds["actors"]
assert a7["id"] == "alpha" and a7["rootTrack"] == "m7/b0"
assert a7["headWorldPose"] == snap_s2["head"]["world"]["m7/b0"]
assert a7["tailWorldPose"] == snap_s2["tail"]["world"]["m7/b0"]
assert a7["headLinearVelocity"] == snap_s2["entryStep"]["m7/b0"]["velocity"]
assert a7["headAngularVelocity"] == snap_s2["entryStep"]["m7/b0"]["spin"]
assert a7["tailLinearVelocity"] == snap_s2["exitStep"]["m7/b0"]["velocity"]
assert a7["tailAngularVelocity"] == snap_s2["exitStep"]["m7/b0"]["spin"]
assert v_len(a7["headLinearVelocity"]) > 0 and v_len(a7["headAngularVelocity"]) > 0
assert v_len(a7["tailLinearVelocity"]) > 0 and v_len(a7["tailAngularVelocity"]) > 0
assert a7["peakTailLinearVelocity"]["speed"] > 0 and a7["peakTailLinearVelocity"]["track"].startswith("m7/b")
assert a7["peakTailAngularVelocity"]["degreesPerFrame"] > 0 and a7["peakTailAngularVelocity"]["track"].startswith("m7/b")

# centerOfMassProxy: measured vs unknown
com7 = a7["centerOfMassProxy"]
assert com7["kind"] == "bone-point-proxy" and com7["isTrueMassCenter"] is False
assert com7["status"] == "measured" and com7["track"] == "m7/b0"
assert com7["headPosition"] == snap_s2["head"]["world"]["m7/b0"]["position"]
assert com7["tailPosition"] == snap_s2["tail"]["world"]["m7/b0"]["position"]
assert com7["tailVelocity"] == snap_s2["exitStep"]["m7/b0"]["velocity"]

com19 = a19["centerOfMassProxy"]
assert com19["kind"] == "bone-point-proxy" and com19["isTrueMassCenter"] is False
assert com19["status"] == "unknown" and com19["track"] is None and com19["headPosition"] is None and com19["tailPosition"] is None

# supportFeet: measured with accessory contact vs unknown
sf7 = a7["supportFeet"]
assert sf7["contactStatus"] == "measured" and sf7["activeAtHead"] == ["m7/b6"] and sf7["activeAtTail"] == ["m7/b6"]
assert len(sf7["declaredPlants"]) == 1 and len(sf7["headContacts"]) == 1 and len(sf7["tailContacts"]) == 1
assert sf7["tailContacts"][0]["range"] == 0 and sf7["tailContacts"][0]["anchorHit"]["nearSurface"] is True
sf19 = a19["supportFeet"]
assert sf19["contactStatus"] == "unknown" and sf19["headContacts"] == [] and sf19["tailContacts"] == []

# gaze: measured vs unknown
assert a7["gaze"]["status"] == "measured" and a7["gaze"]["track"] == "m7/b5"
assert abs(v_len(a7["gaze"]["headDirection"]) - 1.0) < 1e-5 and abs(v_len(a7["gaze"]["tailDirection"]) - 1.0) < 1e-5
assert a19["gaze"]["status"] == "unknown" and a19["gaze"]["track"] is None and a19["gaze"]["headDirection"] is None

# morphs: nearestKey, previousKey, nextKey, holdStart, holdEnd
morph_map_s2 = {m["track"]: m for m in a7["morphs"]}
assert set(morph_map_s2.keys()) == {"m7/f0", "m7/f1", "m7/f2", "m7/f3"}
# At tail=40, m7/f0 holds 0.5 from key 35 through the last key 50 -> previousKey=35, nextKey=50, nearestKey=35, holdStart=35, holdEnd=None (held past final key)
mf0 = morph_map_s2["m7/f0"]
assert abs(mf0["tailWeight"] - 0.5) < 1e-6 and mf0["previousKey"] == 35 and mf0["nextKey"] == 50
assert mf0["nearestKey"] == 35 and mf0["holdStart"] == 35 and mf0["holdEnd"] is None

# Also verify mid-hold SmileEye on shot [0, 33) (tail=32 -> previous=32, next=36, holdStart=24, holdEnd=32)
s2_hold_morph = cli("snapshot", kin_book, save(root / "s2_morph_hold.json", dict(
    req_s2, name="morph_hold", start=0, end=33, prerollStart=0, plants=[],
)), check_dir=kin_dir)
mf2_hold = next(m for m in s2_hold_morph["snapshot"]["deterministicState"]["actors"][0]["morphs"] if m["track"] == "m7/f2")
assert mf2_hold["tailWeight"] == 1.0 and mf2_hold["previousKey"] == 32 and mf2_hold["nextKey"] == 36
assert mf2_hold["nearestKey"] == 32 and mf2_hold["holdStart"] == 24 and mf2_hold["holdEnd"] == 32

# opMounts: modelOutsideParents active at tail (frame 40 inside [25, 45)) + attachedAccessories a2
op7 = a7["opMounts"]
mop7 = op7["modelOutsideParents"]
assert mop7["subjectBoneIndices"] == [4] and mop7["headActive"] == [] and mop7["hasActiveMount"] is True
assert mop7["tailActive"] == [dict(
    slot=0, subjectBoneIndex=4, subjectTrack="m7/b4",
    parentModelIndex=19, parentBoneIndex=3, parentTrack="m19/b3",
)]
assert len(op7["attachedAccessories"]) == 1
att = op7["attachedAccessories"][0]
assert att["accessoryId"] == "a2" and att["headAttached"] is True and att["tailAttached"] is True
assert att["headParentBoneIndex"] == 7 and att["tailParentBoneIndex"] == 7
assert att["visibleAtTail"] is True and att["tailWorldPose"] == snap_s2["tail"]["world"]["a2"]

# camera + hardCutBoundaries
cam = ds["camera"]
assert cam["headPose"] == snap_s2["head"]["world"]["camera"]
assert cam["tailPose"] == snap_s2["tail"]["world"]["camera"]
assert cam["headLens"] == snap_s2["head"]["camera"] and cam["tailLens"] == snap_s2["tail"]["camera"]
hcb = cam["hardCutBoundaries"]
assert hcb["headIsHardCut"] is True and hcb["tailIsHardCut"] is True
assert hcb["cutsInShot"] == [30, 40] and hcb["adjacentCuts"] == [19, 40]
assert hcb["cameraCutKeyFrames"] == [30]

# unfinishedMotionIntent
umi = ds["unfinishedMotionIntent"]
assert umi["pending"] == ["hold stance"] and umi["activeLocks"] == kin_scope["locks"]
assert umi["hasBoundaryMotion"] is True and umi["movingTrackCountAtTail"] > 0

# physicsSummary on pure kinematic rig (PhysicsSimulationMode == 0, 0 RBs, 0 joints, 0 DeformAfterPhysics)
ps_kin = snap_s2["physicsSummary"]
assert ps_kin["referenceOnly"] is True and ps_kin["recoverableCheckpoint"] is False
assert ps_kin["physicsSimulated"] is False and ps_kin["hasPhysicsElements"] is False
assert ps_kin["pmmPhysicsSimulationMode"] == 0 and ps_kin["pmmPhysicsEnabled"] is False
assert ps_kin["kinematicFallbackWithoutPhysics"] is False
assert ps_kin["recommendedPrerollFrames"] == 0
assert ps_kin["totalRigidBodies"] == 0 and ps_kin["totalDynamicRigidBodies"] == 0
assert ps_kin["totalJoints"] == 0 and ps_kin["totalSoftBodies"] == 0
assert ps_kin["totalDeformAfterPhysicsBones"] == 0 and ps_kin["totalPhysicsDisabledKeys"] == 0
assert ps_kin["recommendedPrerollRange"]["sufficientForRequestedPreroll"] is True
assert ps_kin["recommendedPrerollRange"]["truncatedAtFrameZero"] is False
assert all(not a["hasPhysics"] for a in ps_kin["actors"])

# physicsSummary on physics-rig PMX + PhysicsSimulationMode == 0 (truncated & sufficient preroll ranges)
phys0_req_trunc = dict(
    revision=phys0_rev, scene="s2", name="phys0_trunc", summary="truncated preroll",
    start=20, end=61, prerollStart=0,
    cast=[dict(id="phys_lead", actor=7, modelSha256=phys_sha)],
    pending=[], plants=[],
    audit=dict(includeStateSummary=True, includePhysicsSummary=True, includePlaybackAudit=True, includeHoldDiagnostics=True),
)
s2_p0_trunc = cli("snapshot", phys0_book, save(root / "s2_p0_trunc.json", phys0_req_trunc), check_dir=phys0_dir)
ps_p0 = s2_p0_trunc["snapshot"]["physicsSummary"]
assert ps_p0["referenceOnly"] is True and ps_p0["recoverableCheckpoint"] is False
assert ps_p0["physicsSimulated"] is False and ps_p0["hasPhysicsElements"] is True
assert ps_p0["pmmPhysicsSimulationMode"] == 0 and ps_p0["pmmPhysicsEnabled"] is False
assert ps_p0["kinematicFallbackWithoutPhysics"] is False
assert ps_p0["totalRigidBodies"] == 6 and ps_p0["totalDynamicRigidBodies"] == 4
assert ps_p0["totalJoints"] == 3 and ps_p0["totalSoftBodies"] == 0
assert ps_p0["totalDeformAfterPhysicsBones"] == 3 and ps_p0["totalPhysicsDisabledKeys"] == 1
assert ps_p0["recommendedPrerollFrames"] == 60
assert ps_p0["recommendedPrerollRange"] == dict(
    start=0, end=20, requestedPrerollFrames=20,
    sufficientForRequestedPreroll=False, truncatedAtFrameZero=True,
)
p0_actor = ps_p0["actors"][0]
assert p0_actor["rigidBodyCount"] == 6 and p0_actor["staticRigidBodyCount"] == 2
assert p0_actor["dynamicRigidBodyCount"] == 4 and p0_actor["jointCount"] == 3
assert p0_actor["deformAfterPhysicsBoneCount"] == 3 and p0_actor["physicsDrivenBoneCount"] == 3
assert p0_actor["physicsDisabledKeyCount"] == 1 and p0_actor["hasPhysics"] is True
assert len(ps_p0["unknown"]) == 2 and any("without preroll simulation" in u for u in ps_p0["unknown"])

# Sufficient preroll range (start=80, prerollStart=10 -> requested 70 >= 60, not truncated)
s2_p0_suff = cli("snapshot", phys0_book, save(root / "s2_p0_suff.json", dict(
    phys0_req_trunc, name="phys0_suff", start=80, end=101, prerollStart=10,
)), check_dir=phys0_dir)
assert s2_p0_suff["snapshot"]["physicsSummary"]["recommendedPrerollRange"] == dict(
    start=20, end=80, requestedPrerollFrames=70,
    sufficientForRequestedPreroll=True, truncatedAtFrameZero=False,
)

# physicsSummary on physics-rig PMX + PhysicsSimulationMode == 2 (allowKinematicWithoutPhysics: true)
phys2_req_ok = dict(
    revision=phys2_rev, scene="s2", name="phys2_ok", summary="kinematic fallback",
    start=20, end=61, prerollStart=0,
    cast=[dict(id="phys_lead", actor=7, modelSha256=phys_sha)],
    pending=[], plants=[],
    audit=dict(allowKinematicWithoutPhysics=True),
)
s2_p2 = cli("snapshot", phys2_book, save(root / "s2_p2_ok.json", phys2_req_ok), check_dir=phys2_dir)
ps_p2 = s2_p2["snapshot"]["physicsSummary"]
assert ps_p2["pmmPhysicsSimulationMode"] == 2 and ps_p2["pmmPhysicsEnabled"] is True
assert ps_p2["kinematicFallbackWithoutPhysics"] is True and ps_p2["recoverableCheckpoint"] is False
assert ps_p2["physicsSimulated"] is False and ps_p2["recommendedPrerollFrames"] == 60
assert ps_p2["actors"][0]["rigidBodyCount"] == 6 and ps_p2["actors"][0]["staticRigidBodyCount"] == 2
assert ps_p2["actors"][0]["dynamicRigidBodyCount"] == 4 and ps_p2["actors"][0]["jointCount"] == 3
assert ps_p2["actors"][0]["deformAfterPhysicsBoneCount"] == 3 and ps_p2["actors"][0]["physicsDrivenBoneCount"] == 3
assert len(ps_p2["unknown"]) == 3 and any("PhysicsSimulationMode is enabled" in u for u in ps_p2["unknown"])

# Heavy physics rig (65 joints >= 64 -> recommendedPrerollFrames == 90)
heavy_snap = cli("snapshot", heavy_book, save(root / "s2_heavy.json", dict(
    revision=heavy_rev, scene="s2", name="heavy", summary="90-frame tier",
    start=95, end=101, prerollStart=0,
    cast=[dict(id="heavy_lead", actor=7, modelSha256=heavy_sha)],
    pending=[], plants=[], audit={},
)), check_dir=heavy_dir)
ps_heavy = heavy_snap["snapshot"]["physicsSummary"]
assert ps_heavy["totalJoints"] == 65 and ps_heavy["recommendedPrerollFrames"] == 90
assert ps_heavy["recommendedPrerollRange"] == dict(
    start=5, end=95, requestedPrerollFrames=95,
    sufficientForRequestedPreroll=True, truncatedAtFrameZero=False,
)
ok("Scenario 2: deterministicState vs physicsSummary separation (kinematic, phys sim=0, phys sim=2, 60/90 preroll)")


# =====================================================================
# SCENARIO 3: Frame 0 -> 1 Pop / Startup Jump & Loop Seam Check
# =====================================================================

pop_dir = root / "startup_pop"
pop_dir.mkdir()
(pop_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
pop_pmx = pop_dir / "kin_actor.pmx"
pop_pmx.write_bytes(build_rig_pmx(physics=False, model_name="PopRig"))
pop_sha = sha256_file(pop_pmx)
pop_scope = dict(actor=7, start=0, end=41, tracks=["camera", "m7/b7"], locks=[], cuts=[])

# Scene with 0 -> 1 pop-out on m7/b7 (0 at f=0, 0.5 at f=1..40), steady during [10..30]
pop_pmm = pop_dir / "pop.pmm"
pop_pmm.write_bytes(build_pmm(
    models=[dict(
        index=7, name="PopActor", pmx_path="kin_actor.pmx",
        bone_tracks={
            7: [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (1, (0.0, 0.0, 0.5), (0.0, 0.0, 0.0, 1.0)),
                (40, (0.0, 0.0, 0.5), (0.0, 0.0, 0.0, 1.0)),
            ],
        },
    )],
    last_frame=40,
))
pop_book = pop_dir / "pop.ydlp"
pop_rev = import_project(pop_pmm, pop_scope, pop_book)["revision"]

# Scene with clean rest start at frame 0 -> 1 (zero jump)
clean_pmm = pop_dir / "clean_start.pmm"
clean_pmm.write_bytes(build_pmm(
    models=[dict(
        index=7, name="CleanActor", pmx_path="kin_actor.pmx",
        bone_tracks={
            7: [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)), (40, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0))],
        },
    )],
    last_frame=40,
))
clean_book = pop_dir / "clean_start.ydlp"
clean_rev = import_project(clean_pmm, pop_scope, clean_book)["revision"]
# Scene with morph jump across frame 0->1 and tail->0 (stationary bones) for weightBudget symmetry
morph_jump_pmm = pop_dir / "morph_jump.pmm"
morph_jump_pmm.write_bytes(build_pmm(
    models=[dict(
        index=7, name="MorphActor", pmx_path="kin_actor.pmx",
        morph_tracks={0: [(0, 0.0), (1, 0.5), (10, 0.5)], 1: [(0, 0.0)], 2: [(0, 0.0)], 3: [(0, 0.0)]},
    )],
    last_frame=40,
))
morph_jump_book = pop_dir / "morph_jump.ydlp"
morph_jump_rev = import_project(morph_jump_pmm, pop_scope, morph_jump_book)["revision"]
pop_orig_files = snapshot_dir(pop_dir)

pop_cfg = dict(positionBudget=0.05, angleBudget=1.0, velocityBudget=0.05, spinBudget=1.0, weightBudget=0.05)

# 3a. Static rest-pose pop-out between frame 0 and frame 1
s3_pop = cli("snapshot", pop_book, save(root / "s3_pop.json", dict(
    revision=pop_rev, scene="s3", name="pop01", summary="pop check",
    start=0, end=21, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=pop_cfg, loopSeam=pop_cfg),
)), check_dir=pop_dir)
sp = s3_pop["snapshot"]["startupPop"]
assert sp["fromFrame"] == 0 and sp["toFrame"] == 1 and sp["isFrameZeroToOne"] is True
assert sp["hasAccelerationReference"] is True and sp["incomplete"] is False
assert sp["detected"] is True and sp["result"] == "pop"
assert abs(sp["peakPositionJump"] - 0.5) < 1e-6 and sp["peakPositionTrack"] == "m7/b7"
assert abs(sp["peakVelocityJump"] - 0.5) < 1e-6 and sp["peakVelocityTrack"] == "m7/b7"
assert "m7/b7" in sp["violations"] and any(t["track"] == "m7/b7" for t in sp["offendingTracks"])

# 3b. Discontinuous loop seam on same shot
ls_bad = s3_pop["snapshot"]["loopSeam"]
assert ls_bad["fromFrame"] == 20 and ls_bad["toFrame"] == 0
assert ls_bad["detected"] is True and ls_bad["incomplete"] is False and ls_bad["result"] == "discontinuous"
assert "m7/b7" in ls_bad["violations"] and any(t["track"] == "m7/b7" for t in ls_bad["offendingTracks"])

# 3c. Intentional jump cut preserves measured violations & offendingTracks
intent_pop = dict(pop_cfg, intentionalJump=True, reason="hard cut intro")
intent_loop = dict(pop_cfg, intentionalJump=True, reason="staged loop reset")
s3_intent = cli("snapshot", pop_book, save(root / "s3_intent.json", dict(
    revision=pop_rev, scene="s3", name="intent01", summary="intentional",
    start=0, end=21, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=intent_pop, loopSeam=intent_loop),
)), check_dir=pop_dir)
sp_int = s3_intent["snapshot"]["startupPop"]
assert sp_int["result"] == "intentional jump" and sp_int["intentionalJump"] is True
assert sp_int["reason"] == "hard cut intro" and sp_int["detected"] is True
assert sp_int["violations"] == sp["violations"] and sp_int["offendingTracks"] == sp["offendingTracks"]
ls_int = s3_intent["snapshot"]["loopSeam"]
assert ls_int["result"] == "intentional jump" and ls_int["intentionalJump"] is True
assert ls_int["reason"] == "staged loop reset" and ls_int["detected"] is True
assert ls_int["violations"] == ls_bad["violations"] and ls_int["offendingTracks"] == ls_bad["offendingTracks"]

# 3d. Clean rest start (0 -> 1) + clean loop seam
s3_clean = cli("snapshot", clean_book, save(root / "s3_clean.json", dict(
    revision=clean_rev, scene="s3", name="clean01", summary="clean start and loop",
    start=0, end=21, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=pop_cfg, loopSeam=pop_cfg),
)), check_dir=pop_dir)
sp_cl = s3_clean["snapshot"]["startupPop"]
assert sp_cl["isFrameZeroToOne"] is True and sp_cl["result"] == "clean" and sp_cl["detected"] is False
assert sp_cl["violations"] == [] and sp_cl["offendingTracks"] == []
ls_cl = s3_clean["snapshot"]["loopSeam"]
assert ls_cl["result"] == "clean" and ls_cl["detected"] is False and ls_cl["incomplete"] is False
assert ls_cl["violations"] == []

# 3e. Single-frame shot -> unknown & incomplete=True for both loopSeam and startupPop;
#     and 1-frame intentionalJump -> incomplete=True, result="intentional jump"
s3_single = cli("snapshot", clean_book, save(root / "s3_single.json", dict(
    revision=clean_rev, scene="s3", name="single", summary="1 frame",
    start=10, end=11, prerollStart=10,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=pop_cfg, loopSeam=pop_cfg),
)), check_dir=pop_dir)
assert s3_single["snapshot"]["startupPop"]["result"] == "unknown" and s3_single["snapshot"]["startupPop"]["incomplete"] is True
assert s3_single["snapshot"]["loopSeam"]["result"] == "unknown" and s3_single["snapshot"]["loopSeam"]["incomplete"] is True
assert s3_single["snapshot"]["loopSeam"]["detected"] is False

s3_single_intent = cli("snapshot", clean_book, save(root / "s3_single_intent.json", dict(
    revision=clean_rev, scene="s3", name="single_intent", summary="1 frame intentional jump",
    start=0, end=1, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=dict(positionBudget=0.05, angleBudget=1.0, intentionalJump=True, reason="cut")),
)), check_dir=pop_dir)
sp_1i = s3_single_intent["snapshot"]["startupPop"]
assert sp_1i["incomplete"] is True and sp_1i["result"] == "intentional jump"
assert sp_1i["intentionalJump"] is True and sp_1i["reason"] == "cut" and sp_1i["detected"] is False

# 3f. 2-frame startupPop (hasAccelerationReference=False): omitted vs explicit velocity/spin budget
s3_2f_clean = cli("snapshot", clean_book, save(root / "s3_2f_clean.json", dict(
    revision=clean_rev, scene="s3", name="two_clean", summary="2-frame clean without accel budget",
    start=0, end=2, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=dict(positionBudget=0.05, angleBudget=1.0)),
)), check_dir=pop_dir)
sp_2c = s3_2f_clean["snapshot"]["startupPop"]
assert sp_2c["hasAccelerationReference"] is False and sp_2c["incomplete"] is False and sp_2c["result"] == "clean"
assert sp_2c["peakVelocityJump"] is None and sp_2c["peakSpinJump"] is None

s3_2f_vel = cli("snapshot", clean_book, save(root / "s3_2f_vel.json", dict(
    revision=clean_rev, scene="s3", name="two_vel", summary="2-frame unknown with velocityBudget",
    start=0, end=2, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=dict(positionBudget=0.05, angleBudget=1.0, velocityBudget=0.05)),
)), check_dir=pop_dir)
sp_2v = s3_2f_vel["snapshot"]["startupPop"]
assert sp_2v["hasAccelerationReference"] is False and sp_2v["incomplete"] is True and sp_2v["result"] == "unknown"
assert sp_2v["peakVelocityJump"] is None and sp_2v["peakSpinJump"] is None and sp_2v["detected"] is False

s3_2f_spin = cli("snapshot", clean_book, save(root / "s3_2f_spin.json", dict(
    revision=clean_rev, scene="s3", name="two_spin", summary="2-frame unknown with spinBudget",
    start=0, end=2, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=dict(positionBudget=0.05, angleBudget=1.0, spinBudget=1.0)),
)), check_dir=pop_dir)
sp_2s = s3_2f_spin["snapshot"]["startupPop"]
assert sp_2s["hasAccelerationReference"] is False and sp_2s["incomplete"] is True and sp_2s["result"] == "unknown"

s3_2f_pop = cli("snapshot", pop_book, save(root / "s3_2f_pop.json", dict(
    revision=pop_rev, scene="s3", name="two_pop", summary="2-frame pop with velocityBudget",
    start=0, end=2, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=dict(positionBudget=0.05, angleBudget=1.0, velocityBudget=0.05)),
)), check_dir=pop_dir)
sp_2p = s3_2f_pop["snapshot"]["startupPop"]
assert sp_2p["hasAccelerationReference"] is False and sp_2p["incomplete"] is True and sp_2p["result"] == "pop"
assert sp_2p["detected"] is True and "m7/b7" in sp_2p["violations"]

# 3g. Omitted vs explicit weightBudget symmetry across startupPop & loopSeam
wb_omitted = dict(positionBudget=0.0, angleBudget=0.0)
s3_wb_none = cli("snapshot", morph_jump_book, save(root / "s3_wb_none.json", dict(
    revision=morph_jump_rev, scene="s3", name="wb_none", summary="omitted weightBudget",
    start=0, end=11, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=wb_omitted, loopSeam=wb_omitted),
)), check_dir=pop_dir)
for key in ("startupPop", "loopSeam"):
    blk = s3_wb_none["snapshot"][key]
    assert blk["budgets"]["weight"] is None, (key, blk)
    assert abs(blk["peakWeightJump"] - 0.5) < 1e-6 and blk["peakWeightTrack"] == "m7/f0"
    assert blk["offendingMorphs"] == [] and blk["violations"] == [] and blk["detected"] is False and blk["result"] == "clean"

wb_zero = dict(positionBudget=0.0, angleBudget=0.0, weightBudget=0.0)
s3_wb_zero = cli("snapshot", morph_jump_book, save(root / "s3_wb_zero.json", dict(
    revision=morph_jump_rev, scene="s3", name="wb_zero", summary="explicit zero weightBudget",
    start=0, end=11, prerollStart=0,
    cast=[dict(id="actor", actor=7, modelSha256=pop_sha)],
    pending=[], plants=[],
    audit=dict(startupPop=wb_zero, loopSeam=wb_zero),
)), check_dir=pop_dir)
for key, expected_res in (("startupPop", "pop"), ("loopSeam", "discontinuous")):
    blk = s3_wb_zero["snapshot"][key]
    assert blk["budgets"]["weight"] == 0, (key, blk)
    assert abs(blk["peakWeightJump"] - 0.5) < 1e-6 and blk["peakWeightTrack"] == "m7/f0"
    assert "m7/f0" in blk["violations"] and blk["detected"] is True and blk["result"] == expected_res
    assert len(blk["offendingMorphs"]) == 1 and blk["offendingMorphs"][0]["track"] == "m7/f0"
    assert abs(blk["offendingMorphs"][0]["weightJump"] - 0.5) < 1e-6

ok("Scenario 3: frame 0->1 pop, 2-frame/1-frame edge semantics, weightBudget symmetry, and loop seam modes")


# =====================================================================
# SCENARIO 4: Long Hold Early-Drift Check ([100, 241) with lift at 260)
# =====================================================================

hold_dir = root / "hold_drift"
hold_dir.mkdir()
(hold_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
hold_pmx = hold_dir / "kin_actor.pmx"
hold_pmx.write_bytes(build_rig_pmx(physics=False, model_name="HoldRig"))
hold_sha = sha256_file(hold_pmx)
hold_scope = dict(actor=7, start=0, end=261, tracks=["camera", "m7/b0", "m7/b6"], locks=[], cuts=[])


def run_hold_case(name: str, bone_tracks: dict, tolerance: float = 0.0):
    pmm_path = hold_dir / f"{name}.pmm"
    pmm_path.write_bytes(build_pmm(
        models=[dict(index=7, name="HoldActor", pmx_path="kin_actor.pmx", bone_tracks=bone_tracks)],
        last_frame=260,
    ))
    ydlp_path = hold_dir / f"{name}.ydlp"
    rev = import_project(pmm_path, hold_scope, ydlp_path)["revision"]
    snap = cli("snapshot", ydlp_path, save(root / f"s4_{name}.json", dict(
        revision=rev, scene="s4", name=name, summary=name,
        start=0, end=261, prerollStart=0,
        cast=[dict(id="actor", actor=7, modelSha256=hold_sha)],
        pending=[],
        plants=[dict(track="m7/b6", start=100, end=241, tolerance=tolerance)],
        audit=dict(includeHoldDiagnostics=True, includeStateSummary=False, includePhysicsSummary=False, includePlaybackAudit=False),
    )), check_dir=hold_dir)
    return snap["snapshot"]["holdAudits"][0], ydlp_path, snap


# 4a. Clean hold with guard key at 240
ha_clean, hold_clean_book, hold_clean_snap = run_hold_case("clean", {
    6: [
        (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (100, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (240, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (260, (0.0, 1.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
    ],
})
assert ha_clean["earlyDrift"] is False and ha_clean["firstDriftFrame"] is None
assert ha_clean["peakDrift"] == 0 and ha_clean["cause"] == "none" and ha_clean["hasEndGuardKey"] is True
assert ha_clean["nonLinearBezier"] is False and ha_clean["driftFrameCount"] == 0

# 4b. Missing pre-hold guard key (240 moved to 200 -> drift at 201 toward lift at 260)
ha_missing, hold_missing_book, hold_missing_snap = run_hold_case("missing_guard", {
    6: [
        (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (100, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (200, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (260, (0.0, 1.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
    ],
})
assert ha_missing["earlyDrift"] is True and ha_missing["firstDriftFrame"] == 201
assert ha_missing["peakDriftFrame"] == 240 and abs(ha_missing["peakDrift"] - (2.0 / 3.0)) < 1e-5
assert ha_missing["cause"] == "missing-pre-hold-key" and ha_missing["hasEndGuardKey"] is False
assert ha_missing["lastKeyBeforeDrift"] == 200 and ha_missing["nextKeyAfterDrift"] == 260

# 4c. Non-linear Bezier curve drift inside hold
ha_bezier, _, _ = run_hold_case("bezier_drift", {
    6: [
        (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (100, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (240, (0.0, 0.25, 0.0), (0.0, 0.0, 0.0, 1.0), BEZIER_Y_EASE),
        (260, (0.0, 1.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
    ],
})
assert ha_bezier["earlyDrift"] is True and ha_bezier["firstDriftFrame"] == 101
assert ha_bezier["peakDrift"] > 0 and ha_bezier["cause"] == "bezier-curve-drift"
assert ha_bezier["nonLinearBezier"] is True and ha_bezier["hasEndGuardKey"] is True

# 4d. Interior linear key change inside hold
ha_interior, _, _ = run_hold_case("interior_key", {
    6: [
        (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (100, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (160, (0.0, 0.3, 0.0), (0.0, 0.0, 0.0, 1.0), LINEAR_4),
        (240, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (260, (0.0, 1.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
    ],
})
assert ha_interior["earlyDrift"] is True and ha_interior["firstDriftFrame"] == 101
assert ha_interior["peakDriftFrame"] == 160 and abs(ha_interior["peakDrift"] - 0.3) < 1e-5
assert ha_interior["cause"] == "interior-key-change" and ha_interior["nonLinearBezier"] is False

# 4e. Parent/ancestor motion drifting held child bone (Foot local keys constant; Root moves)
ha_ancestor, _, _ = run_hold_case("ancestor_motion", {
    0: [
        (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (100, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (150, (0.5, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (260, (0.5, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
    ],
    6: [
        (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (100, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (240, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (260, (0.0, 1.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
    ],
})
assert ha_ancestor["earlyDrift"] is True and ha_ancestor["firstDriftFrame"] == 101
assert abs(ha_ancestor["peakDrift"] - 0.5) < 1e-5 and ha_ancestor["cause"] == "ancestor-or-constraint-motion"
assert ha_ancestor["hasEndGuardKey"] is True

# 4f. Rotation-only drift in place (zero translation drift, peakRotationDriftDeg == 30)
ha_rot, _, _ = run_hold_case("rotation_only", {
    6: [
        (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (100, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (170, (0.0, 0.0, 0.0), q_axis("Z", 30.0)),
        (240, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
        (260, (0.0, 1.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
    ],
})
assert ha_rot["earlyDrift"] is False and ha_rot["peakDrift"] == 0 and ha_rot["cause"] == "none"
assert abs(ha_rot["peakRotationDriftDeg"] - 30.0) < 1e-3
ok("Scenario 4: long hold [100,241) clean, missing-pre-hold-key, bezier, interior-key, ancestor-motion, and rotation-only")


# =====================================================================
# SCENARIO 5: Auto-Blink Overlap Guard
# =====================================================================

blink_cast = kin_cast(beta_proxies=True)

# 5a. Overlapping candidates (incoming-transition, hold, outgoing-transition, pulse, candidate-pair)
s5_conflicts = cli("snapshot", kin_book, save(root / "s5_conflicts.json", dict(
    revision=kin_rev, scene="s5", name="blink_conflicts", summary="all overlap classes",
    start=0, end=71, prerollStart=0,
    cast=blink_cast, pending=[], plants=[],
    audit=dict(
        includeStateSummary=False, includePhysicsSummary=False,
        includePlaybackAudit=False, includeHoldDiagnostics=False,
        blinkCandidates=[
            dict(track="m7/f1", start=18, end=22),  # 0: incoming-transition on SmileEye (21,22)
            dict(track="m7/f1", start=26, end=30),  # 1: hold on SmileEye (26..30)
            dict(track="m7/f1", start=34, end=38),  # 2: outgoing-transition on SmileEye (34,35)
            dict(track="m7/f1", start=45, end=47),  # 3: 1-frame pulse on Wink (46)
            dict(track="m7/f1", start=52, end=58),  # 4: overlaps candidate 5
            dict(track="m7/f1", start=55, end=61),  # 5: overlaps candidate 4
        ],
    ),
)), check_dir=kin_dir)
ba_c = s5_conflicts["snapshot"]["blinkAudit"]
assert ba_c["hasConflict"] is True and ba_c["conflictCount"] == 6
assert len(ba_c["busySpans"]) == 2
span_smile = next(s for s in ba_c["busySpans"] if s["track"] == "m7/f2")
span_wink = next(s for s in ba_c["busySpans"] if s["track"] == "m7/f3")
assert (span_smile["start"], span_smile["end"], span_smile["holdStart"], span_smile["holdEnd"], span_smile["kind"]) == (20, 36, 24, 32, "hold")
assert (span_wink["start"], span_wink["end"], span_wink["firstActiveFrame"], span_wink["lastActiveFrame"], span_wink["kind"]) == (45, 47, 46, 46, "pulse")

cands_c = ba_c["candidates"]
# 0: incoming-transition
assert cands_c[0]["blinkOverlap"] is True and cands_c[0]["candidateOverlap"] is False
assert cands_c[0]["overlapFrames"] == [21, 22] and cands_c[0]["nearestClearMargin"] == 0
assert cands_c[0]["conflicts"][0]["track"] == "m7/f2" and "incoming-transition" in cands_c[0]["conflicts"][0]["kinds"]
# 1: hold
assert cands_c[1]["blinkOverlap"] is True and cands_c[1]["overlapFrames"] == [26, 27, 28, 29, 30]
assert "hold" in cands_c[1]["conflicts"][0]["kinds"] and cands_c[1]["nearestClearMargin"] == 0
# 2: outgoing-transition
assert cands_c[2]["blinkOverlap"] is True and cands_c[2]["overlapFrames"] == [34, 35]
assert "outgoing-transition" in cands_c[2]["conflicts"][0]["kinds"] and cands_c[2]["nearestClearMargin"] == 0
# 3: pulse
assert cands_c[3]["blinkOverlap"] is True and cands_c[3]["overlapFrames"] == [46]
assert cands_c[3]["conflicts"][0]["track"] == "m7/f3" and "pulse" in cands_c[3]["conflicts"][0]["kinds"]
# 4 & 5: overlapping candidates
assert cands_c[4]["candidateOverlap"] is True and cands_c[4]["blinkOverlap"] is True and cands_c[4]["overlappingCandidates"] == [5]
assert cands_c[5]["candidateOverlap"] is True and cands_c[5]["blinkOverlap"] is True and cands_c[5]["overlappingCandidates"] == [4]

# 5b. Clean candidates: positive margin, exact zero-anchor touch, and zero-eye-activity actor
s5_clean = cli("snapshot", kin_book, save(root / "s5_clean.json", dict(
    revision=kin_rev, scene="s5", name="blink_clean", summary="clean margins and zero activity",
    start=0, end=71, prerollStart=0,
    cast=blink_cast, pending=[], plants=[],
    audit=dict(
        includeStateSummary=False, includePhysicsSummary=False,
        includePlaybackAudit=False, includeHoldDiagnostics=False,
        blinkCandidates=[
            dict(track="m7/f1", start=4, end=10),    # 0: clean with margin 10 to spanStart=20
            dict(track="m7/f1", start=14, end=20),   # 1: touching exact zero-anchor 20 -> margin 0
            dict(track="m7/f1", start=36, end=40),   # 2: touching exact zero-anchor 36 -> margin 0
            dict(track="m19/f1", start=10, end=14),  # 3: actor 19 has zero eye activity -> margin None
        ],
    ),
)), check_dir=kin_dir)
ba_ok = s5_clean["snapshot"]["blinkAudit"]
assert ba_ok["hasConflict"] is False and ba_ok["conflictCount"] == 0
cands_ok = ba_ok["candidates"]
assert cands_ok[0]["blinkOverlap"] is False and cands_ok[0]["nearestClearMargin"] == 10
assert cands_ok[1]["blinkOverlap"] is False and cands_ok[1]["nearestClearMargin"] == 0
assert cands_ok[2]["blinkOverlap"] is False and cands_ok[2]["nearestClearMargin"] == 0
assert cands_ok[3]["blinkOverlap"] is False and cands_ok[3]["nearestClearMargin"] is None

# 5c. Boundary-clipped eye transitions, authored nonzero blinkTrack conflict, and head-only/tail-only accessory mounts
edge_dir = root / "edge_cases"
edge_dir.mkdir()
(edge_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(edge_dir / "prop_plate.x").write_text(PROP_PLATE_X, encoding="ascii")
edge_pmx = edge_dir / "kin_actor.pmx"
edge_pmx.write_bytes(build_rig_pmx(physics=False, model_name="EdgeRig"))
edge_sha = sha256_file(edge_pmx)
edge_pmm = edge_dir / "edge.pmm"
edge_pmm.write_bytes(build_pmm(
    models=[dict(
        index=7, name="EdgeActor", pmx_path="kin_actor.pmx",
        morph_tracks={
            0: [(0, 0.0)],
            # Authored nonzero pulse on blinkTrack (m7/f1) itself at [11..13]
            1: [(0, 0.0), (10, 0.0), (12, 1.0), (14, 0.0)],
            # Descending eye transition starting nonzero at q.Start=5 (f=4:1.0 -> f=8:0.0)
            2: [(0, 1.0), (4, 1.0), (8, 0.0)],
            # Ascending eye transition ending nonzero at tail=20 (f=17:0.0 -> f=22:1.0)
            3: [(0, 0.0), (17, 0.0), (22, 1.0)],
        },
    )],
    last_frame=30,
    accessories=[
        # a3: attached ONLY at head (frame 5), detached at frame 12 -> headAttached=True, tailAttached=False
        dict(index=3, name="HeadProp", x_file="prop_plate.x", keyframes=[
            (0, 1, 7, 4, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0), 0.1),
            (12, 1, -1, -1, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0), 0.1),
        ]),
        # a4: detached at head (frame 5), attached ONLY at tail (frame 20) -> headAttached=False, tailAttached=True
        dict(index=4, name="TailProp", x_file="prop_plate.x", keyframes=[
            (0, 1, -1, -1, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0), 0.1),
            (12, 1, 7, 5, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0), 0.1),
        ]),
    ],
))
edge_scope = dict(actor=7, start=0, end=31, tracks=["camera", "m7/b0", "m7/f1"], locks=[], cuts=[])
edge_book = edge_dir / "edge.ydlp"
edge_rev = import_project(edge_pmm, edge_scope, edge_book)["revision"]

# Boundary-pulse regression fixtures (Bug R2-1):
# bpulse_a covers cases 1a, 1b, 4, 5 on [0, 21); bpulse_b covers cases 2, 3 on [5, 21).
bpulse_a_pmm = edge_dir / "bpulse_a.pmm"
bpulse_a_pmm.write_bytes(build_pmm(
    models=[dict(
        index=7, name="EdgeActor", pmx_path="kin_actor.pmx",
        morph_tracks={
            0: [(0, 0.0)],
            1: [(0, 0.0)],
            # Case 1a: (0, 1.0),(1, 0.0) -> pulse; Case 4: (19, 0.0),(20, 1.0),(21, 0.0) -> pulse
            2: [(0, 1.0), (1, 0.0), (19, 0.0), (20, 1.0), (21, 0.0)],
            # Case 1b: (0, 1.0),(1, 0.5),(2, 0.0) -> outgoing-transition;
            # Case 5: (18, 0.0),(19, 0.5),(20, 1.0),(21, 0.5),(22, 0.0) -> pulse (f19 incoming, f20 pulse)
            3: [(0, 1.0), (1, 0.5), (2, 0.0), (18, 0.0), (19, 0.5), (20, 1.0), (21, 0.5), (22, 0.0)],
        },
    )],
    last_frame=30,
))
bpulse_a_book = edge_dir / "bpulse_a.ydlp"
bpulse_a_rev = import_project(bpulse_a_pmm, edge_scope, bpulse_a_book)["revision"]

bpulse_b_pmm = edge_dir / "bpulse_b.pmm"
bpulse_b_pmm.write_bytes(build_pmm(
    models=[dict(
        index=7, name="EdgeActor", pmx_path="kin_actor.pmx",
        morph_tracks={
            0: [(0, 0.0)],
            1: [(0, 0.0)],
            # Case 2: q.Start=5, (0, 0.0),(4, 0.0),(5, 1.0),(6, 0.0) -> pulse
            2: [(0, 0.0), (4, 0.0), (5, 1.0), (6, 0.0)],
            # Case 3: q.Start=5, (0, 0.0),(4, 0.0),(5, 1.0),(6, 0.5),(7, 0.0) -> pulse (f5 pulse, f6 outgoing)
            3: [(0, 0.0), (4, 0.0), (5, 1.0), (6, 0.5), (7, 0.0)],
        },
    )],
    last_frame=30,
))
bpulse_b_book = edge_dir / "bpulse_b.ydlp"
bpulse_b_rev = import_project(bpulse_b_pmm, edge_scope, bpulse_b_book)["revision"]

# Opposite-sign equal-magnitude jump fixture (Round 3): never misclassified as hold
bpulse_c_pmm = edge_dir / "bpulse_c.pmm"
bpulse_c_pmm.write_bytes(build_pmm(
    models=[dict(
        index=7, name="EdgeActor", pmx_path="kin_actor.pmx",
        morph_tracks={
            0: [(0, 0.0)],
            1: [(0, 0.0)],
            2: [(0, 1.0), (1, -1.0), (2, 0.0)],
            3: [(0, 0.0), (4, 0.0), (5, 1.0), (6, -1.0), (7, 1.0), (8, 0.0)],
        },
    )],
    last_frame=30,
))
bpulse_c_book = edge_dir / "bpulse_c.ydlp"
bpulse_c_rev = import_project(bpulse_c_pmm, edge_scope, bpulse_c_book)["revision"]
edge_orig_files = snapshot_dir(edge_dir)

s5_edge = cli("snapshot", edge_book, save(root / "s5_edge.json", dict(
    revision=edge_rev, scene="s5", name="edge", summary="boundary eye ramps, self-blink, partial accessory mounts",
    start=5, end=21, prerollStart=5,
    cast=[dict(id="edge_actor", actor=7, modelSha256=edge_sha,
               blinkTrack="m7/f1", eyeTracks=["m7/f1", "m7/f2", "m7/f3"])],
    pending=[], plants=[],
    audit=dict(
        includeStateSummary=True, includePhysicsSummary=False,
        includePlaybackAudit=False, includeHoldDiagnostics=False,
        blinkCandidates=[
            dict(track="m7/f1", start=5, end=7),    # 0: descending transition at q.Start on m7/f2
            dict(track="m7/f1", start=11, end=13),  # 1: authored nonzero blink on blinkTrack m7/f1 itself
            dict(track="m7/f1", start=18, end=20),  # 2: ascending transition at tail on m7/f3
        ],
    ),
)), check_dir=edge_dir)
ba_edge = s5_edge["snapshot"]["blinkAudit"]
assert ba_edge["hasConflict"] is True and ba_edge["conflictCount"] == 3
edge_spans = {s["track"]: s for s in ba_edge["busySpans"]}
assert edge_spans["m7/f2"]["kind"] == "outgoing-transition" and edge_spans["m7/f2"]["start"] == 5 and edge_spans["m7/f2"]["end"] == 8
assert edge_spans["m7/f1"]["kind"] == "pulse" and edge_spans["m7/f1"]["firstActiveFrame"] == 11 and edge_spans["m7/f1"]["lastActiveFrame"] == 13
assert edge_spans["m7/f3"]["kind"] == "incoming-transition" and edge_spans["m7/f3"]["start"] == 17 and edge_spans["m7/f3"]["end"] == 20

ec = ba_edge["candidates"]
assert ec[0]["blinkOverlap"] is True and ec[0]["overlapFrames"] == [5, 6, 7]
assert ec[0]["conflicts"][0]["track"] == "m7/f2" and ec[0]["conflicts"][0]["kinds"] == ["outgoing-transition"]
assert ec[1]["blinkOverlap"] is True and ec[1]["conflictingTracks"] == ["m7/f1"] and ec[1]["overlapFrames"] == [11, 12, 13]
assert "pulse" in ec[1]["conflicts"][0]["kinds"]
assert ec[2]["blinkOverlap"] is True and ec[2]["overlapFrames"] == [18, 19, 20]
assert ec[2]["conflicts"][0]["track"] == "m7/f3" and ec[2]["conflicts"][0]["kinds"] == ["incoming-transition"]

# Partial accessory attachment: headAttached != tailAttached in both directions
edge_accs = {a["accessoryId"]: a for a in s5_edge["snapshot"]["deterministicState"]["actors"][0]["opMounts"]["attachedAccessories"]}
assert set(edge_accs.keys()) == {"a3", "a4"}
assert edge_accs["a3"]["headAttached"] is True and edge_accs["a3"]["tailAttached"] is False
assert edge_accs["a3"]["headParentBoneIndex"] == 4 and edge_accs["a3"]["tailParentBoneIndex"] is None
assert edge_accs["a4"]["headAttached"] is False and edge_accs["a4"]["tailAttached"] is True
assert edge_accs["a4"]["headParentBoneIndex"] is None and edge_accs["a4"]["tailParentBoneIndex"] == 5

# 5d. Boundary-pulse regression assertions (5 boundary-pulse cases across q.Start=0, q.Start=5, tail=20)
edge_cast = [dict(id="edge_actor", actor=7, modelSha256=edge_sha,
                  blinkTrack="m7/f1", eyeTracks=["m7/f1", "m7/f2", "m7/f3"])]

s5_bp_a = cli("snapshot", bpulse_a_book, save(root / "s5_bpulse_a.json", dict(
    revision=bpulse_a_rev, scene="s5", name="bpulse_a", summary="boundary pulses at frame 0 and tail 20",
    start=0, end=21, prerollStart=0,
    cast=edge_cast, pending=[], plants=[],
    audit=dict(
        includeStateSummary=False, includePhysicsSummary=False,
        includePlaybackAudit=False, includeHoldDiagnostics=False,
        blinkCandidates=[
            dict(track="m7/f1", start=0, end=1),    # 0: tests case 1a (f0 pulse) & 1b (f0..1 outgoing)
            dict(track="m7/f1", start=18, end=19),  # 1: isolates case 5 f19 (incoming-transition)
            dict(track="m7/f1", start=19, end=20),  # 2: tests case 4 (f20 pulse) & case 5 (f19 incoming, f20 pulse)
        ],
    ),
)), check_dir=edge_dir)
ba_a = s5_bp_a["snapshot"]["blinkAudit"]
spans_a = {(s["track"], s["firstActiveFrame"], s["lastActiveFrame"]): s for s in ba_a["busySpans"]}
# Case 1a: q.Start=0, (0,1.0),(1,0.0) -> pulse
assert spans_a[("m7/f2", 0, 0)]["kind"] == "pulse"
# Case 1b: q.Start=0, (0,1.0),(1,0.5),(2,0.0) -> outgoing-transition
assert spans_a[("m7/f3", 0, 1)]["kind"] == "outgoing-transition"
# Case 4: tail=20, (19,0.0),(20,1.0),(21,0.0) -> pulse
assert spans_a[("m7/f2", 20, 20)]["kind"] == "pulse"
# Case 5: tail=20, (18,0.0),(19,0.5),(20,1.0),(21,0.5),(22,0.0) -> pulse (f19 incoming, f20 pulse)
assert spans_a[("m7/f3", 19, 20)]["kind"] == "pulse"

ca0 = {c["track"]: c for c in ba_a["candidates"][0]["conflicts"]}
assert ca0["m7/f2"]["overlapFrames"] == [0] and ca0["m7/f2"]["kinds"] == ["pulse"]
assert ca0["m7/f3"]["overlapFrames"] == [0, 1] and ca0["m7/f3"]["kinds"] == ["outgoing-transition"]
ca1 = {c["track"]: c for c in ba_a["candidates"][1]["conflicts"]}
assert ca1["m7/f3"]["overlapFrames"] == [19] and ca1["m7/f3"]["kinds"] == ["incoming-transition"]
ca2 = {c["track"]: c for c in ba_a["candidates"][2]["conflicts"]}
assert ca2["m7/f2"]["overlapFrames"] == [20] and ca2["m7/f2"]["kinds"] == ["pulse"]
assert ca2["m7/f3"]["overlapFrames"] == [19, 20] and ca2["m7/f3"]["kinds"] == ["incoming-transition", "pulse"]

s5_bp_b = cli("snapshot", bpulse_b_book, save(root / "s5_bpulse_b.json", dict(
    revision=bpulse_b_rev, scene="s5", name="bpulse_b", summary="boundary pulses at q.Start=5",
    start=5, end=21, prerollStart=5,
    cast=edge_cast, pending=[], plants=[],
    audit=dict(
        includeStateSummary=False, includePhysicsSummary=False,
        includePlaybackAudit=False, includeHoldDiagnostics=False,
        blinkCandidates=[
            dict(track="m7/f1", start=5, end=6),  # 0: tests case 2 (f5 pulse) & case 3 (f5 pulse, f6 outgoing)
            dict(track="m7/f1", start=6, end=7),  # 1: isolates case 3 f6 (outgoing-transition)
        ],
    ),
)), check_dir=edge_dir)
ba_b = s5_bp_b["snapshot"]["blinkAudit"]
spans_b = {(s["track"], s["firstActiveFrame"], s["lastActiveFrame"]): s for s in ba_b["busySpans"]}
# Case 2: q.Start=5, (0,0.0),(4,0.0),(5,1.0),(6,0.0) -> pulse
assert spans_b[("m7/f2", 5, 5)]["kind"] == "pulse"
# Case 3: q.Start=5, (0,0.0),(4,0.0),(5,1.0),(6,0.5),(7,0.0) -> pulse (f5 pulse, f6 outgoing)
assert spans_b[("m7/f3", 5, 6)]["kind"] == "pulse"

cb0 = {c["track"]: c for c in ba_b["candidates"][0]["conflicts"]}
assert cb0["m7/f2"]["overlapFrames"] == [5] and cb0["m7/f2"]["kinds"] == ["pulse"]
assert cb0["m7/f3"]["overlapFrames"] == [5, 6] and cb0["m7/f3"]["kinds"] == ["pulse", "outgoing-transition"]
cb1 = {c["track"]: c for c in ba_b["candidates"][1]["conflicts"]}
assert list(cb1.keys()) == ["m7/f3"]
assert cb1["m7/f3"]["overlapFrames"] == [6] and cb1["m7/f3"]["kinds"] == ["outgoing-transition"]

# Round 3 edge cases:
# (1) 1-frame shot [0, 1) matches [0, 2) & [0, 21): (0,1),(1,0.5),(2,0) -> outgoing-transition; (0,1),(1,0) -> pulse
for r3_name, r3_end in (("bpulse_1f", 1), ("bpulse_2f", 2)):
    s5_r3_len = cli("snapshot", bpulse_a_book, save(root / f"s5_{r3_name}.json", dict(
        revision=bpulse_a_rev, scene="s5", name=r3_name, summary=f"frame 0 parity on [0, {r3_end})",
        start=0, end=r3_end, prerollStart=0,
        cast=edge_cast, pending=[], plants=[],
        audit=dict(
            includeStateSummary=False, includePhysicsSummary=False,
            includePlaybackAudit=False, includeHoldDiagnostics=False,
            blinkCandidates=[],
        ),
    )), check_dir=edge_dir)
    r3_spans = {s["track"]: s for s in s5_r3_len["snapshot"]["blinkAudit"]["busySpans"]}
    assert r3_spans["m7/f2"]["kind"] == "pulse"
    assert r3_spans["m7/f3"]["kind"] == "outgoing-transition"

# (2) Opposite-sign equal-magnitude jumps: kind == "transition", holdStart is None, holdEnd is None (never "hold")
s5_bp_c = cli("snapshot", bpulse_c_book, save(root / "s5_bpulse_c.json", dict(
    revision=bpulse_c_rev, scene="s5", name="bpulse_c", summary="opposite-sign equal-magnitude morph jumps",
    start=0, end=11, prerollStart=0,
    cast=edge_cast, pending=[], plants=[],
    audit=dict(
        includeStateSummary=False, includePhysicsSummary=False,
        includePlaybackAudit=False, includeHoldDiagnostics=False,
        blinkCandidates=[dict(track="m7/f1", start=5, end=7)],
    ),
)), check_dir=edge_dir)
ba_c_r3 = s5_bp_c["snapshot"]["blinkAudit"]
spans_c_r3 = {s["track"]: s for s in ba_c_r3["busySpans"]}
for tr in ("m7/f2", "m7/f3"):
    assert spans_c_r3[tr]["kind"] == "transition"
    assert spans_c_r3[tr]["holdStart"] is None and spans_c_r3[tr]["holdEnd"] is None
cc0 = ba_c_r3["candidates"][0]["conflicts"][0]
assert cc0["track"] == "m7/f3" and "transition" in cc0["kinds"] and "hold" not in cc0["kinds"]

ok("Scenario 5: auto-blink overlap guard (incoming/hold/outgoing/pulse/boundary-pulses/self-blink/partial-acc)")


# =====================================================================
# SCENARIO 6: Playback Equivalence Audit (fromStart vs directSeek vs prerollSeek)
# =====================================================================

pa_kin = s2["snapshot"]["playbackAudit"]
assert pa_kin["allDeterministicEqual"] is True and pa_kin["prerollStart"] == 16
for side in ("head", "tail"):
    blk = pa_kin[side]
    assert blk["allDeterministicEqual"] is True
    for dom in ("bones", "morphs", "accessories", "camera"):
        assert blk[dom]["fromStartEqualsDirectSeek"] is True
        assert blk[dom]["fromStartEqualsPrerollSeek"] is True
    assert blk["bones"]["trackCount"] == 20 and blk["bones"]["maxPositionDiff"] == 0 and blk["bones"]["maxRotationDiffDeg"] == 0
    assert blk["morphs"]["trackCount"] == 8 and blk["morphs"]["maxWeightDiff"] == 0
    assert blk["accessories"]["trackCount"] == 1 and blk["accessories"]["maxPositionDiff"] == 0
    assert blk["camera"]["lensEqual"] is True and blk["camera"]["positionDiff"] == 0
assert pa_kin["physicsChannels"]["status"] == "none"
assert pa_kin["physicsChannels"]["recoverableCheckpoint"] is False
assert pa_kin["physicsChannels"]["recommendedPrerollFrames"] == 0
assert pa_kin["physicsChannels"]["affectedActors"] == []

# Physics-rig (PhysicsSimulationMode == 2, allowKinematicWithoutPhysics: true)
pa_p2 = s2_p2["snapshot"]["playbackAudit"]
assert pa_p2["allDeterministicEqual"] is True
for side in ("head", "tail"):
    blk = pa_p2[side]
    assert blk["allDeterministicEqual"] is True
    for dom in ("bones", "morphs", "accessories", "camera"):
        assert blk[dom]["fromStartEqualsDirectSeek"] is True
        assert blk[dom]["fromStartEqualsPrerollSeek"] is True
pc2 = pa_p2["physicsChannels"]
assert pc2["status"] == "unknown (unsimulated physics; preroll required)"
assert pc2["recoverableCheckpoint"] is False and pc2["recommendedPrerollFrames"] == 60
assert pc2["affectedActors"] == ["phys_lead"]
assert set(pc2["affectedDomains"]) == {"hair", "skirt", "cloth", "rigid-body-props"}
warn_p2 = s2_p2["snapshot"]["evidence"]["warning"]
assert warn_p2 and "kinematic-only" in warn_p2 and "without rigid-body simulation" in warn_p2

# shot-preview MUST still refuse PhysicsSimulationMode == 2 even with an audited snapshot
s2_p2_path = save(root / "s6_p2_snap.json", s2_p2)
p2_patch = save(root / "s6_p2_patch.json", dict(
    snapshot=s2_p2["digest"],
    edits=[dict(track="m7/f0", frame=50, action="weight", values=[0.25])],
    blinks=[],
))
cli("shot-preview", phys2_book, s2_p2_path, p2_patch, error="preview does not simulate physics", check_dir=phys2_dir)
ok("Scenario 6: playback equivalence audit (kinematic & physics sim=2 fallback) + shot-preview refusal")


# =====================================================================
# SCENARIO 7: Continuity with includeDiagnostics & Tampered Snapshot Rejection
# =====================================================================

s7_left = cli("snapshot", kin_book, save(root / "s7_left_req.json", dict(
    revision=kin_rev, scene="s7", name="shot_a", summary="left",
    start=0, end=41, prerollStart=0,
    cast=kin_cast(), pending=["keep walking"], plants=[],
    audit=dict(startupPop=pop_cfg),
)), check_dir=kin_dir)
s7_right = cli("snapshot", kin_book, save(root / "s7_right_req.json", dict(
    revision=kin_rev, scene="s7", name="shot_b", summary="right",
    start=41, end=71, prerollStart=37,
    cast=kin_cast(), pending=[], plants=[],
    audit=dict(startupPop=pop_cfg),
)), check_dir=kin_dir)
s7_left_path = save(root / "s7_left.json", s7_left)
s7_right_path = save(root / "s7_right.json", s7_right)


def make_seam(a, b, mode="continue", include_diag=None, reason=None):
    obj = {
        "from": a["digest"], "to": b["digest"], "mode": mode,
        "reason": reason if reason is not None else ("cut away" if mode == "jump" else ""),
        "position": 0, "angle": 0, "velocity": 0, "spin": 0, "weight": 0,
    }
    if include_diag is not None:
        obj["includeDiagnostics"] = include_diag
    return obj


# Legacy continuity omits diagnostics
cont_leg = cli("continuity", kin_book, s7_left_path, kin_book, s7_right_path,
               save(root / "s7_seam_leg.json", make_seam(s7_left, s7_right)), check_dir=kin_dir)
assert "diagnostics" not in cont_leg

# includeDiagnostics=True on continue across hard cut (frame 40 is in scope.cuts!)
cont_diag = cli("continuity", kin_book, s7_left_path, kin_book, s7_right_path,
                save(root / "s7_seam_diag.json", make_seam(s7_left, s7_right, include_diag=True)), check_dir=kin_dir)
diag = cont_diag["diagnostics"]
assert diag["mode"] == "continue" and diag["intentionalJump"] is False and diag["isLoop"] is False
assert diag["cameraHardCut"] is True
assert diag["peakPositionJump"] >= 0 and diag["peakAngleJump"] >= 0
assert diag["peakVelocityJump"] is not None and diag["peakSpinJump"] is not None and diag["peakWeightJump"] >= 0
assert diag["physicsBoundary"]["recoverableCheckpoint"] is False
assert diag["physicsBoundary"]["previous"]["hasPhysicsElements"] is False
assert diag["physicsBoundary"]["next"]["hasPhysicsElements"] is False
assert diag["holdDriftCount"] == {"previous": 0, "next": 0}

# includeDiagnostics=True on jump mode
cont_jump = cli("continuity", kin_book, s7_left_path, kin_book, s7_right_path,
                save(root / "s7_seam_jump.json", make_seam(s7_left, s7_right, mode="jump", include_diag=True)), check_dir=kin_dir)
assert cont_jump["result"] == "intentional jump"
assert cont_jump["diagnostics"]["mode"] == "jump" and cont_jump["diagnostics"]["intentionalJump"] is True and cont_jump["diagnostics"]["isLoop"] is False

# includeDiagnostics=True on loop mode with holdDriftCount > 0 (using hold_missing_snap!)
hold_missing_path = save(root / "s7_hold_missing.json", hold_missing_snap)
cont_loop = cli("continuity", hold_missing_book, hold_missing_path, hold_missing_book, hold_missing_path,
                save(root / "s7_seam_loop.json", make_seam(hold_missing_snap, hold_missing_snap, mode="loop", include_diag=True)),
                check_dir=hold_dir)
assert cont_loop["diagnostics"]["mode"] == "loop" and cont_loop["diagnostics"]["isLoop"] is True
assert cont_loop["diagnostics"]["cameraHardCut"] is False
assert cont_loop["diagnostics"]["holdDriftCount"] == {"previous": 1, "next": 1}

# Audited phys_sim2 roundtrip through Continuity.Verify + physicsBoundary diagnostics
s7_p2_b = cli("snapshot", phys2_book, save(root / "s7_p2_b_req.json", dict(
    phys2_req_ok, name="phys2_b", start=61, end=91, prerollStart=20,
)), check_dir=phys2_dir)
s7_p2_b_path = save(root / "s7_p2_b.json", s7_p2_b)
cont_p2 = cli("continuity", phys2_book, s2_p2_path, phys2_book, s7_p2_b_path,
              save(root / "s7_seam_p2.json", make_seam(s2_p2, s7_p2_b, include_diag=True)), check_dir=phys2_dir)
pb_p2 = cont_p2["diagnostics"]["physicsBoundary"]
assert pb_p2["recoverableCheckpoint"] is False
assert pb_p2["previous"]["kinematicFallbackWithoutPhysics"] is True and pb_p2["previous"]["pmmPhysicsSimulationMode"] == 2
assert pb_p2["next"]["kinematicFallbackWithoutPhysics"] is True and pb_p2["next"]["recommendedPrerollFrames"] == 60

# Tamper with audited snapshot -> must reject with "stale or modified snapshot"
tampered = copy.deepcopy(s7_left)
tampered["snapshot"]["deterministicState"]["headFrame"] = 999
tampered_path = save(root / "s7_tampered.json", tampered)
cli("continuity", kin_book, tampered_path, kin_book, s7_right_path,
    save(root / "s7_seam_tamper.json", make_seam(s7_left, s7_right, include_diag=True)),
    error="stale or modified snapshot", check_dir=kin_dir)

tampered_phys = copy.deepcopy(s2_p2)
tampered_phys["snapshot"]["physicsSummary"]["recommendedPrerollFrames"] = 0
tampered_phys_path = save(root / "s7_tampered_phys.json", tampered_phys)
cli("continuity", phys2_book, tampered_phys_path, phys2_book, s7_p2_b_path,
    save(root / "s7_seam_tamper_p2.json", make_seam(s2_p2, s7_p2_b, include_diag=True)),
    error="stale or modified snapshot", check_dir=phys2_dir)
# Malformed snapshot JSON rejected cleanly by Continuity.Verify on BOTH continuity and shot-preview
valid_patch_path = save(root / "s7_valid_patch.json", dict(snapshot=s7_left["digest"], edits=[], blinks=[]))
malformed_seam_path = save(root / "s7_malformed_seam.json", make_seam(s7_left, s7_right, include_diag=True))
for mlabel, raw_json in [
    ("null", "null"),
    ("empty_obj", "{}"),
    ("snap_null", '{"snapshot": null}'),
    ("req_null", '{"snapshot": {"request": null}}'),
    ("req_unknown", '{"snapshot": {"request": {"unknown": 1}}}'),
]:
    bad_snap_path = root / f"s7_malformed_{mlabel}.json"
    bad_snap_path.write_text(raw_json, encoding="utf-8")
    cli("continuity", kin_book, bad_snap_path, kin_book, s7_right_path, malformed_seam_path,
        error="stale or modified snapshot", check_dir=kin_dir)
    cli("shot-preview", kin_book, bad_snap_path, valid_patch_path,
        error="stale or modified snapshot", check_dir=kin_dir)

# ShotPatch.Compile null element refusals (and strict JSON null array refusals) on shot-preview
for plabel, patch_obj, expected_err in [
    ("null_edit_elem", dict(snapshot=s7_left["digest"], edits=[None], blinks=[]), "invalid edit"),
    ("null_blink_elem", dict(snapshot=s7_left["digest"], edits=[], blinks=[None]), "invalid blink"),
    ("null_edits_arr", dict(snapshot=s7_left["digest"], edits=None, blinks=[]), "doesn't allow null values"),
    ("null_blinks_arr", dict(snapshot=s7_left["digest"], edits=[], blinks=None), "doesn't allow null values"),
]:
    bad_patch_path = save(root / f"s7_bad_patch_{plabel}.json", patch_obj)
    cli("shot-preview", kin_book, s7_left_path, bad_patch_path, error=expected_err, check_dir=kin_dir)

ok("Scenario 7: continuity includeDiagnostics, tampered/malformed snapshot & null ShotPatch refusals")


# =====================================================================
# SCENARIO 8: --pmx-map External Model Support & MCP --director Parity
# =====================================================================

vault_dir = root / SECRET_VAULT
vault_dir.mkdir()
(vault_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
secret_pmx = vault_dir / SECRET_MODEL
secret_pmx.write_bytes(phys_pmx_bytes)
secret_sha = sha256_file(secret_pmx)

ext_dir = root / "ext_proj"
ext_dir.mkdir()
(ext_dir / "prop_plate.x").write_text(PROP_PLATE_X, encoding="ascii")
ext_model_spec = [
    dict(
        index=7,
        name="ExtLead",
        pmx_path="unlinked_missing.pmx",
        bone_tracks={
            0: [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)), (60, (1.5, 0.0, 0.0), q_axis("Y", 30.0))],
            6: [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (20, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (40, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (60, (0.0, 1.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
            ],
        },
        morph_tracks={
            0: [(0, 0.0), (30, 0.5)],
            1: [(0, 0.0)],
            2: [(0, 0.0), (10, 0.0), (12, 1.0), (16, 1.0), (18, 0.0)],
            3: [(0, 0.0)],
        },
    )
]
ext_acc = [
    dict(index=2, name="PropPlate", x_file="prop_plate.x", parent_model=7, parent_bone=7, pos=(0.0, 0.0, 0.0), scale=0.1, visible=True),
]
ext_scope = dict(actor=7, start=0, end=61, tracks=["camera", "m7/b0", "m7/b6", "m7/f0"], locks=[], cuts=[])

ext_sim0_pmm = ext_dir / "ext_sim0.pmm"
ext_sim0_pmm.write_bytes(build_pmm(models=ext_model_spec, last_frame=60, accessories=ext_acc, physics_sim_mode=0))
ext_sim2_pmm = ext_dir / "ext_sim2.pmm"
ext_sim2_pmm.write_bytes(build_pmm(models=ext_model_spec, last_frame=60, accessories=ext_acc, physics_sim_mode=2))

assets_info = cli("assets", ext_sim0_pmm, 932)
ext_record = assets_info["actors"][0]["record"]
pmx_map_path = save(root / SECRET_MAP, dict(actors=[dict(actor=7, record=ext_record, file=str(secret_pmx))]))
map_prefix = ("--pmx-map", pmx_map_path)

ext_sim0_book = ext_dir / "ext_sim0.ydlp"
ext_sim0_rev = import_project(ext_sim0_pmm, ext_scope, ext_sim0_book, extra_args=map_prefix)["revision"]
ext_sim2_book = ext_dir / "ext_sim2.ydlp"
ext_sim2_rev = import_project(ext_sim2_pmm, ext_scope, ext_sim2_book, extra_args=map_prefix)["revision"]

vault_orig_files = snapshot_dir(vault_dir)
ext_orig_files = snapshot_dir(ext_dir)

CANARIES = [
    SECRET_VAULT.encode(),
    b"secret_phys_model",
    SECRET_MAP.encode(),
    b".pmx",
    b".pmm",
    b".ydlp",
    root.name.encode(),
    str(root).encode(),
    str(root).encode().replace(b"\\", b"\\\\"),
]

ext_full_audit = dict(
    includeStateSummary=True,
    includePhysicsSummary=True,
    includePlaybackAudit=True,
    includeHoldDiagnostics=True,
    startupPop=dict(positionBudget=0.5, angleBudget=5.0, velocityBudget=0.5, spinBudget=5.0, weightBudget=0.5),
    loopSeam=dict(positionBudget=0.1, angleBudget=1.0, velocityBudget=0.1, spinBudget=1.0, weightBudget=0.1),
    blinkCandidates=[
        dict(track="m7/f1", start=12, end=15),
        dict(track="m7/f1", start=22, end=26),
    ],
)
ext_cast = [dict(
    id="ext_lead", actor=7, modelSha256=secret_sha,
    center="m7/b0", gaze="m7/b5",
    blinkTrack="m7/f1", eyeTracks=["m7/f1", "m7/f2", "m7/f3"],
    contacts=[dict(source="m7/b7", point=[0, 0, 0], axis=[0, 0, 1], targetPoint=[0, 0, 0], accessory=2, tolerance=0.001)],
)]

ext0_req = dict(
    revision=ext_sim0_rev, scene="ext", name="ext0", summary="external phys sim0",
    start=0, end=61, prerollStart=0,
    cast=ext_cast, pending=["check ext"],
    plants=[dict(track="m7/b6", start=20, end=41, tolerance=0.0)],
    audit=ext_full_audit,
)
cli_ext0_proc = cli_raw(*map_prefix, "snapshot", ext_sim0_book, save(root / "s8_ext0_req.json", ext0_req), check_dir=ext_dir)
check_no_leak(cli_ext0_proc.stdout + cli_ext0_proc.stderr, CANARIES, "cli ext0 snapshot")
cli_ext0 = json.loads(cli_ext0_proc.stdout)
assert cli_ext0["snapshot"]["physicsSummary"]["totalRigidBodies"] == 6
assert cli_ext0["snapshot"]["physicsSummary"]["totalDynamicRigidBodies"] == 4
assert cli_ext0["snapshot"]["physicsSummary"]["totalJoints"] == 3
assert cli_ext0["snapshot"]["physicsSummary"]["totalDeformAfterPhysicsBones"] == 3
assert cli_ext0["snapshot"]["physicsSummary"]["actors"][0]["physicsDrivenBoneCount"] == 3
assert cli_ext0["snapshot"]["physicsSummary"]["recommendedPrerollFrames"] == 60
assert cli_ext0["snapshot"]["blinkAudit"]["conflictCount"] == 1

ext2_req = dict(
    ext0_req, revision=ext_sim2_rev, name="ext2", summary="external phys sim2",
    audit=dict(ext_full_audit, allowKinematicWithoutPhysics=True),
)
cli_ext2_proc = cli_raw(*map_prefix, "snapshot", ext_sim2_book, save(root / "s8_ext2_req.json", ext2_req), check_dir=ext_dir)
check_no_leak(cli_ext2_proc.stdout + cli_ext2_proc.stderr, CANARIES, "cli ext2 snapshot")
cli_ext2 = json.loads(cli_ext2_proc.stdout)
assert cli_ext2["snapshot"]["physicsSummary"]["pmmPhysicsSimulationMode"] == 2
assert cli_ext2["snapshot"]["physicsSummary"]["kinematicFallbackWithoutPhysics"] is True

# MCP --director on ext_sim0.ydlp with --pmx-map
with director_session(ext_sim0_book, "--director", prefix=map_prefix, canaries=CANARIES) as (mc, _):
    # Zero-arg legacy compatibility
    mcp_legacy = mc.call("snapshot", {})
    assert mcp_legacy["format"] == "YDL-Shot/1" and set(mcp_legacy["snapshot"].keys()) == LEGACY_SNAPSHOT_KEYS
    assert "audit" not in mcp_legacy["snapshot"]["request"]
    assert mcp_legacy["snapshot"]["replay"]["consistent"] is True

    # Full M4 audit parity with CLI snapshot
    mcp_full = mc.call("snapshot", ext0_req)
    assert mcp_full == cli_ext0

    # Sanitized MCP validation errors on invalid audit arguments
    assert mc.call("snapshot", dict(audit=dict(blinkCandidates=[None])), fail=True) == dict(
        where="arguments", message="invalid arguments"
    )
    assert mc.call("snapshot", dict(audit=dict(unknownAuditFlag=True)), fail=True) == dict(
        where="arguments", message="invalid arguments"
    )
    assert mc.call("snapshot", dict(audit=dict(startupPop=dict(positionBudget=-1, angleBudget=0))), fail=True) == dict(
        where="snapshot", message="invalid budgets"
    )
    assert mc.call("snapshot", dict(audit=dict(blinkCandidates=[dict(track="m7/f2", start=5, end=10)])), fail=True) == dict(
        where="snapshot", message="undeclared blink"
    )
    assert mc.call("snapshot", dict(
        cast=ext_cast,
        audit=dict(blinkCandidates=[dict(track="m7/f2", start=5, end=10)]),
    ), fail=True) == dict(where="snapshot", message="undeclared blink")
    assert mc.call("snapshot", dict(
        cast=ext_cast,
        audit=dict(blinkCandidates=[dict(track="m7/f1", start=10, end=10)]),
    ), fail=True) == dict(where="snapshot", message="invalid blink candidate")
    assert mc.call("snapshot", dict(
        audit=dict(startupPop=dict(positionBudget=0, angleBudget=0, intentionalJump=True, reason="   ")),
    ), fail=True) == dict(where="snapshot", message="declare seam intent")

# MCP --director on ext_sim2.ydlp with --pmx-map
with director_session(ext_sim2_book, "--director", prefix=map_prefix, canaries=CANARIES) as (mc, _):
    # Default zero-arg snapshot fails closed on PhysicsSimulationMode == 2
    assert mc.call("snapshot", {}, fail=True) == dict(
        where="snapshot", message="preview does not simulate physics"
    )
    # Default window/cast succeeds when allowKinematicWithoutPhysics=True
    mcp_ext2_min = mc.call("snapshot", dict(audit=dict(allowKinematicWithoutPhysics=True)))
    assert mcp_ext2_min["snapshot"]["physicsSummary"]["kinematicFallbackWithoutPhysics"] is True
    assert mcp_ext2_min["snapshot"]["physicsSummary"]["totalRigidBodies"] == 6
    # Full explicit M4 audit matches CLI output identically
    mcp_ext2_full = mc.call("snapshot", ext2_req)
    assert mcp_ext2_full == cli_ext2

assert snapshot_dir(vault_dir) == vault_orig_files
assert snapshot_dir(ext_dir) == ext_orig_files
ok("Scenario 8: --pmx-map external physics-rig CLI & MCP --director snapshot parity, validation, and zero leaks")


# =====================================================================
# SCENARIO 9: Zero Mutation of Originals & Strict Validation Refusals
# =====================================================================

def refuse_snap(label: str, req_obj: dict, expected_err: str, book: Path = kin_book, check: Path = kin_dir):
    cli("snapshot", book, save(root / f"s9_bad_{label}.json", req_obj), error=expected_err, check_dir=check)


base_s9 = dict(
    revision=kin_rev, scene="s9", name="val", summary="validation",
    start=5, end=31, prerollStart=0,
    cast=kin_cast(beta_proxies=False), pending=[], plants=[],
)

# invalid budgets (negative on every budget field across startupPop & loopSeam)
for label, field in [
    ("neg_pos", dict(startupPop=dict(positionBudget=-0.1, angleBudget=0))),
    ("neg_ang", dict(startupPop=dict(positionBudget=0, angleBudget=-1.0))),
    ("neg_vel", dict(startupPop=dict(positionBudget=0, angleBudget=0, velocityBudget=-0.5))),
    ("neg_spin", dict(startupPop=dict(positionBudget=0, angleBudget=0, spinBudget=-0.5))),
    ("neg_wt", dict(loopSeam=dict(positionBudget=0, angleBudget=0, weightBudget=-0.01))),
    ("neg_loop_pos", dict(loopSeam=dict(positionBudget=-1, angleBudget=0))),
]:
    refuse_snap(label, dict(base_s9, audit=field), "invalid budgets")

# Non-numeric / NaN string budget rejected cleanly with zero mutation
nan_path = root / "s9_bad_nan.json"
nan_path.write_text(json.dumps(dict(base_s9, audit=dict(startupPop=dict(positionBudget="NaN", angleBudget=0)))), encoding="utf-8")
cli_raw("snapshot", kin_book, nan_path, error="could not be converted", check_dir=kin_dir)

# declare seam intent (intentionalJump=True with empty / whitespace / null reason)
for label, audit_obj in [
    ("sp_empty_reason", dict(startupPop=dict(positionBudget=0, angleBudget=0, intentionalJump=True, reason=""))),
    ("sp_ws_reason", dict(startupPop=dict(positionBudget=0, angleBudget=0, intentionalJump=True, reason="   "))),
    ("ls_null_reason", dict(loopSeam=dict(positionBudget=0, angleBudget=0, intentionalJump=True))),
]:
    refuse_snap(label, dict(base_s9, audit=audit_obj), "declare seam intent")

# undeclared blink
refuse_snap("undeclared_eye", dict(base_s9, audit=dict(blinkCandidates=[dict(track="m7/f2", start=10, end=14)])), "undeclared blink")
refuse_snap("undeclared_actor", dict(base_s9, audit=dict(blinkCandidates=[dict(track="m19/f1", start=10, end=14)])), "undeclared blink")

# invalid blink candidate (null, empty track, end <= start, start < shot.start, end > tail)
for label, cands in [
    ("blink_null", [None]),
    ("blink_empty", [dict(track="", start=10, end=14)]),
    ("blink_eq", [dict(track="m7/f1", start=10, end=10)]),
    ("blink_rev", [dict(track="m7/f1", start=14, end=10)]),
    ("blink_before_start", [dict(track="m7/f1", start=4, end=10)]),
    ("blink_past_tail", [dict(track="m7/f1", start=20, end=31)]),
]:
    refuse_snap(label, dict(base_s9, audit=dict(blinkCandidates=cands)), "invalid blink candidate")

# preview does not simulate physics (PhysicsSimulationMode == 2 without allowKinematicWithoutPhysics=True)
refuse_snap("phys2_no_audit", phys2_legacy_req, "preview does not simulate physics", book=phys2_book, check=phys2_dir)
refuse_snap(
    "phys2_flag_false",
    dict(phys2_legacy_req, audit=dict(allowKinematicWithoutPhysics=False)),
    "preview does not simulate physics",
    book=phys2_book,
    check=phys2_dir,
)

# Final byte-exact immutability check across every fixture directory
assert snapshot_dir(kin_dir) == kin_orig_files
assert snapshot_dir(phys0_dir) == phys0_orig_files
assert snapshot_dir(phys2_dir) == phys2_orig_files
assert snapshot_dir(heavy_dir) == heavy_orig_files
assert snapshot_dir(pop_dir) == pop_orig_files
assert snapshot_dir(edge_dir) == edge_orig_files
assert snapshot_dir(vault_dir) == vault_orig_files
assert snapshot_dir(ext_dir) == ext_orig_files
ok("Scenario 9: strict validation refusals and 100% zero mutation of all original fixtures")
