"""End-to-end verification of Ydl.Pmm PMA classification, export-pma, --report-v1 and pmm-to-pma.ps1.

Covers:
1. 4-signal explainable classifier (pma-classify) across all archetypes, flat-bones trap,
   outside-parent mounts (-1 whole-model, -1 detached, -2 ground) and zero leak guarantees.
2. Full export-pma pipeline from raw CP932/CP936 .pmm and multi-step edited .ydlp
   (apply, splice-apply, solve-apply, retime-apply) with independent .pma ZIP, PMX, VMD
   and WAV verification.
3. --pmx and --pmx-map parity, canary leak enforcement, out-of-folder rejection and input immutability.
4. --report-v1 success/failure parity with exact stage/argument/code checks.
5. Complete negative test matrix (existing destination, bad extension, PMM 0001, ordinary .x vs
   MME helper, background transforms, role/style/header validation, missing & outside-model textures).
6. Pmm/pmm-to-pma.ps1 end-to-end wrapper verification (-ClassifyOnly and default -Verify with -PmxMap).
"""
import hashlib
import json
import math
from pathlib import Path
import re
import struct
import subprocess
import sys
import time
import wave
import zipfile
from pmm.box import box
from pmm.rig import bitmap, integer, text

if not __debug__:
    raise RuntimeError("assertions required")

dll = Path(sys.argv[1]).resolve()
out = Path(sys.argv[2]).resolve()
out.mkdir()

REPO_ROOT = Path(__file__).resolve().parents[1]
PS1_SCRIPT = REPO_ROOT / "Pmm" / "pmm-to-pma.ps1"
assert PS1_SCRIPT.is_file(), PS1_SCRIPT

LINEAR_4 = bytes([20, 20, 107, 107] * 4)
LINEAR_6 = bytes([20, 20, 107, 107] * 6)
IDENTITY_Q = (0.0, 0.0, 0.0, 1.0)
ZERO_V = (0.0, 0.0, 0.0)


def passed(label: str):
    print("PASS", label, flush=True)


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def sha256_file(path: Path) -> str:
    return sha256_bytes(path.read_bytes())


def snapshot_hashes(paths: list[Path]) -> dict[Path, str]:
    return {p: sha256_file(p) for p in paths}


def save_json(path: Path, value) -> Path:
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


def check_no_leak(raw: bytes, context, canaries: tuple[bytes, ...] = ()):
    for token in canaries:
        assert token not in raw, (token, context, raw[:800])


def cli(*args, error: str | None = None, code: int = 1, canaries: tuple[bytes, ...] = ()):
    p = subprocess.run(["dotnet", str(dll), *map(str, args)], capture_output=True)
    check_no_leak(p.stdout + p.stderr, args[:5], canaries)
    if error is not None:
        assert p.returncode == code, (args[:6], p.returncode, p.stdout[:300], p.stderr[:500])
        assert not p.stdout, (args[:6], p.stdout[:300])
        payload = json.loads(p.stderr)
        msg = payload["error"]["message"] if isinstance(payload.get("error"), dict) else payload["error"]
        assert error in msg, (args[:6], error, payload)
        return payload
    assert p.returncode == 0, (args[:6], p.returncode, p.stderr[:600])
    assert not p.stderr, (args[:6], p.stderr[:400])
    return json.loads(p.stdout) if p.stdout else None


def report_cli(*args, fail: str | None = None, code: str | None = None,
               arg: int | None = None, command: str | None = None,
               canaries: tuple[bytes, ...] = ()):
    p = subprocess.run(["dotnet", str(dll), "--report-v1", *map(str, args)], capture_output=True)
    check_no_leak(p.stdout + p.stderr, ("--report-v1", *args[:5]), canaries)
    assert p.returncode == int(bool(fail)), (args[:6], p.returncode, p.stdout[:300], p.stderr[:500])
    assert not (p.stdout if fail else p.stderr), (args[:6], p.stdout[:200], p.stderr[:300])
    payload = json.loads(p.stderr if fail else p.stdout)
    assert payload["schema"] == "ydl-cli/1" and payload["tool"] == "Ydl.Pmm", payload
    assert payload["ok"] is (not fail) and payload["exitCode"] == p.returncode, payload
    assert payload["stage"] == (fail or "complete"), (args[:6], payload)
    if command is not None:
        assert payload["command"] == command, (args[:6], command, payload)
    if fail:
        assert payload["result"] is None and payload["error"] is not None, payload
        err = payload["error"]
        assert set(err.keys()) == {"code", "argument", "line", "byteInLine"}, payload
        if code is not None:
            assert err["code"] == code, (args[:6], payload)
        if arg is not None:
            assert err["argument"] == arg, (args[:6], payload)
        return err
    assert payload["error"] is None, payload
    i = 0
    while i < len(args) and args[i] in ("--pmx", "--pmx-map"):
        i += 4 if args[i] == "--pmx" else 2
    assert payload["command"] == args[i], (args[:i + 2], payload)
    return payload["result"]


def write_pcm_wav(path: Path, sample_rate: int = 22050, num_frames: int = 1102) -> bytes:
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(sample_rate)
        frames = bytearray()
        for i in range(num_frames):
            sample = int(8000 * math.sin(2.0 * math.pi * 440.0 * i / sample_rate))
            frames += struct.pack("<h", sample)
        w.writeframes(bytes(frames))
    return path.read_bytes()


# =====================================================================
# Self-authored PMX 2.0, PMM 0002, PMM 0001 builders
# =====================================================================

def pmm_str(value: str, encoding: str = "cp932") -> bytes:
    raw = value.encode(encoding)
    assert len(raw) <= 255
    return bytes([len(raw)]) + raw


def pmm_fixed(value: str, width: int, encoding: str = "cp932") -> bytes:
    raw = value.encode(encoding)
    assert len(raw) <= width, (value, len(raw), width)
    return raw + bytes(width - len(raw))


def build_pmx(
    *,
    name: str,
    english_name: str = "",
    vertices: list[tuple[float, float, float, int]],
    faces: list[tuple[int, int, int]],
    textures: tuple[str, ...] = ("white.bmp",),
    materials: list[tuple[str, tuple[float, float, float], int, int, int]] | None = None,
    bones: list[tuple[str, str, tuple[float, float, float], int, int, int, bytes]],
    morphs: list[tuple[str, int, int, list[tuple[int, float, float, float]]]] = (),
    rigid_bodies: list[tuple] = (),
) -> bytes:
    """Build a valid PMX 2.0 binary (UTF-8, uint16 vertex indices, int8 bone/tex/mat/morph/rb indices)."""
    assert len(vertices) < 65535 and len(bones) < 127
    if materials is None:
        tex_idx = 0 if textures else -1
        materials = [("mat0", (0.7, 0.7, 0.7), 0x0D, tex_idx, len(faces) * 3)]

    data = bytearray()
    # globals: encoding=1 (UTF-8), addUV=0, vertIdx=2, texIdx=1, matIdx=1, boneIdx=1, morphIdx=1, rbIdx=1
    data += struct.pack("<4sf9B", b"PMX ", 2.0, 8, 1, 0, 2, 1, 1, 1, 1, 1)
    data += text(name) + text(english_name) + text("") + text("")

    data += integer(len(vertices))
    for vx, vy, vz, bidx in vertices:
        data += struct.pack("<8fBbf", vx, vy, vz, 0.0, 0.0, -1.0, 0.0, 0.0, 0, bidx, 1.0)

    data += integer(len(faces) * 3)
    for a, b, c in faces:
        data += struct.pack("<3H", a, b, c)

    data += integer(len(textures))
    for tex in textures:
        data += text(tex)

    data += integer(len(materials))
    for mname, rgb, draw_mode, tex_idx, idx_count in materials:
        data += text(mname) + text("")
        data += struct.pack(
            "<11fB5f",
            rgb[0], rgb[1], rgb[2], 1.0,
            0.0, 0.0, 0.0, 1.0,
            rgb[0] * 0.4, rgb[1] * 0.4, rgb[2] * 0.4,
            draw_mode,
            0.0, 0.0, 0.0, 1.0, 0.0,
        )
        data += struct.pack("<bbBBB", tex_idx, -1, 0, 1, 0) + text("") + integer(idx_count)

    data += integer(len(bones))
    for bname, bename, (bx, by, bz), parent, layer, flags, extra in bones:
        data += text(bname) + text(bename)
        data += struct.pack("<3fbiH3f", bx, by, bz, parent, layer, flags, 0.0, -0.5, 0.0) + extra

    data += integer(len(morphs))
    for morph_name, panel, morph_type, offsets in morphs:
        data += text(morph_name) + text("") + struct.pack("<BBi", panel, morph_type, len(offsets))
        if morph_type == 0:
            for child_idx, weight in offsets:
                data += struct.pack("<bf", child_idx, weight)
        elif morph_type == 1:
            for vidx, dx, dy, dz in offsets:
                data += struct.pack("<H3f", vidx, dx, dy, dz)
        else:
            raise AssertionError(f"unsupported morph_type {morph_type}")

    # Display frames = 0
    data += integer(0)

    # Rigid bodies
    data += integer(len(rigid_bodies))
    for rb in rigid_bodies:
        rb_name, bidx, grp, mask, shape, size, pos, rot, mass, ld, ad, rep, fric, op = rb
        data += text(rb_name) + text("")
        data += struct.pack(
            "<bBHB3f3f3f5fB",
            bidx, grp, mask, shape,
            *size, *pos, *rot,
            mass, ld, ad, rep, fric, op,
        )

    # Joints = 0
    data += integer(0)
    return bytes(data)


def box_geometry(
    xmin: float, xmax: float, ymin: float, ymax: float, zmin: float, zmax: float,
    bone_idx: int = 0, inward: bool = False,
) -> tuple[list[tuple[float, float, float, int]], list[tuple[int, int, int]]]:
    """Return vertices & triangles for an axis-aligned box.
    When inward=True (for an enclosed indoor room), ceiling faces point downward (ny = -1)."""
    verts = [
        (xmin, ymin, zmin, bone_idx),  # 0
        (xmax, ymin, zmin, bone_idx),  # 1
        (xmax, ymin, zmax, bone_idx),  # 2
        (xmin, ymin, zmax, bone_idx),  # 3
        (xmin, ymax, zmin, bone_idx),  # 4
        (xmax, ymax, zmin, bone_idx),  # 5
        (xmax, ymax, zmax, bone_idx),  # 6
        (xmin, ymax, zmax, bone_idx),  # 7
    ]
    if inward:
        # Inward-facing room:
        # Ceiling (Y=ymax): Cross((5-4),(6-4)) = Cross((+X), (+X,+Z)) = (0, -X*Z, 0) -> ny = -1!
        faces = [
            (4, 5, 6), (4, 6, 7),  # ceiling (downward normal)
            (0, 3, 2), (0, 2, 1),  # floor (upward normal)
            (0, 1, 5), (0, 5, 4),  # wall zmin
            (2, 3, 7), (2, 7, 6),  # wall zmax
            (3, 0, 4), (3, 4, 7),  # wall xmin
            (1, 2, 6), (1, 6, 5),  # wall xmax
        ]
    else:
        faces = [
            (4, 6, 5), (4, 7, 6),  # top
            (0, 1, 2), (0, 2, 3),  # bottom
            (0, 5, 1), (0, 4, 5),  # zmin
            (2, 7, 3), (2, 6, 7),  # zmax
            (3, 4, 0), (3, 7, 4),  # xmin
            (1, 6, 2), (1, 5, 6),  # xmax
        ]
    return verts, faces


HUMANOID_BONE_SPECS = [
    ("センター", "center", (0.0, 8.0, 0.0), -1, 0, 0x1E, b""),
    ("上半身", "upper body", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
    ("首", "neck", (0.0, 13.0, 0.0), 1, 0, 0x1A, b""),
    ("頭", "head", (0.0, 14.0, 0.0), 2, 0, 0x1A, b""),
    ("下半身", "lower body", (0.0, 9.5, 0.0), 0, 0, 0x1A, b""),
    ("左腕", "left arm", (1.2, 13.0, 0.0), 1, 0, 0x1A, b""),
    ("左ひじ", "left elbow", (1.2, 11.5, 0.0), 5, 0, 0x1A, b""),
    ("左手首", "left wrist", (1.2, 10.1, 0.0), 6, 0, 0x1A, b""),
    ("右腕", "right arm", (-1.2, 13.0, 0.0), 1, 0, 0x1A, b""),
    ("右ひじ", "right elbow", (-1.2, 11.5, 0.0), 8, 0, 0x1A, b""),
    ("右手首", "right wrist", (-1.2, 10.1, 0.0), 9, 0, 0x1A, b""),
    ("左足", "left leg", (0.6, 9.0, 0.0), 4, 0, 0x1A, b""),
    ("左ひざ", "left knee", (0.6, 4.5, -0.1), 11, 0, 0x1A, b""),
    ("左足首", "left ankle", (0.6, 0.5, 0.0), 12, 0, 0x1A, b""),
    ("右足", "right leg", (-0.6, 9.0, 0.0), 4, 0, 0x1A, b""),
    ("右ひざ", "right knee", (-0.6, 4.5, -0.1), 14, 0, 0x1A, b""),
    ("右足首", "right ankle", (-0.6, 0.5, 0.0), 15, 0, 0x1A, b""),
    ("左足IK", "left leg ik", (0.6, 0.5, 0.0), -1, 1, 0x3E, struct.pack("<bifibBbB", 13, 20, 1.0, 2, 12, 0, 11, 0)),
    ("右足IK", "right leg ik", (-0.6, 0.5, 0.0), -1, 1, 0x3E, struct.pack("<bifibBbB", 16, 20, 1.0, 2, 15, 0, 14, 0)),
]
HUMANOID_BONE_NAMES = [b[0] for b in HUMANOID_BONE_SPECS]
HUMANOID_MORPH_NAMES = ["眉上げ", "まばたき", "あ", "笑い"]


def make_humanoid_pmx(
    name: str = "HeroRig",
    *,
    textures: tuple[str, ...] = ("white.bmp",),
    draw_mode: int = 0x0D,
    flat_bones: bool = False,
    include_morphs: bool = True,
    mesh_bounds: tuple[float, float, float, float, float, float] | None = None,
) -> bytes:
    if mesh_bounds is None:
        mesh_bounds = (-1.5, 1.5, 0.0, 16.0, -1.0, 1.0)
    verts, faces = box_geometry(*mesh_bounds, bone_idx=0, inward=False)
    if flat_bones:
        bones = [(bn, en, pos, -1, 0, 0x1E, b"") for bn, en, pos, _, _, _, _ in HUMANOID_BONE_SPECS]
    else:
        bones = list(HUMANOID_BONE_SPECS)

    morphs = []
    if include_morphs:
        morphs = [
            ("眉上げ", 1, 1, [(4, 0.0, 0.1, 0.0), (5, 0.0, 0.1, 0.0)]),
            ("まばたき", 2, 1, [(4, 0.0, -0.08, 0.0), (7, 0.0, -0.08, 0.0)]),
            ("あ", 3, 1, [(6, 0.0, -0.15, 0.0), (7, 0.0, -0.15, 0.0)]),
            ("笑い", 3, 1, [(5, 0.0, 0.12, 0.0), (6, 0.0, 0.12, 0.0)]),
        ]
    tex_idx = 0 if textures else -1
    return build_pmx(
        name=name,
        vertices=verts,
        faces=faces,
        textures=textures,
        materials=[("body", (0.85, 0.72, 0.65), draw_mode, tex_idx, len(faces) * 3)],
        bones=bones,
        morphs=morphs,
    )


def make_box_pmx(
    name: str,
    bounds: tuple[float, float, float, float, float, float],
    *,
    bone_name: str = "root",
    textures: tuple[str, ...] = ("white.bmp",),
    draw_mode: int = 0x0D,
    inward: bool = False,
    rigid_bodies: list[tuple] = (),
) -> bytes:
    verts, faces = box_geometry(*bounds, bone_idx=0, inward=inward)
    tex_idx = 0 if textures else -1
    bones = [(bone_name, bone_name, (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    return build_pmx(
        name=name,
        vertices=verts,
        faces=faces,
        textures=textures,
        materials=[("surface", (0.55, 0.62, 0.70), draw_mode, tex_idx, len(faces) * 3)],
        bones=bones,
        rigid_bodies=rigid_bodies,
    )


def make_physical_stage_pmx(name: str = "PhysStage", draw_mode: int = 0x0D) -> bytes:
    rbs = [
        ("FloorColliderL", 0, 0, 0xFFFF, 1, (20.0, 1.0, 20.0), (-15.0, 0.0, 0.0), ZERO_V, 0.0, 0.0, 0.0, 0.0, 0.5, 0),
        ("FloorColliderC", 0, 0, 0xFFFF, 1, (20.0, 1.0, 20.0), (0.0, 0.0, 0.0), ZERO_V, 0.0, 0.0, 0.0, 0.0, 0.5, 0),
        ("FloorColliderR", 0, 0, 0xFFFF, 1, (20.0, 1.0, 20.0), (15.0, 0.0, 0.0), ZERO_V, 0.0, 0.0, 0.0, 0.0, 0.5, 0),
    ]
    return make_box_pmx(name, (-30.0, 30.0, 0.0, 2.0, -30.0, 30.0), bone_name="stage_root", draw_mode=draw_mode, rigid_bodies=rbs)


def make_indoor_room_pmx(name: str = "IndoorRoom", draw_mode: int = 0x0D) -> bytes:
    return make_box_pmx(name, (-25.0, 25.0, 0.0, 24.0, -25.0, 25.0), bone_name="room_root", draw_mode=draw_mode, inward=True)


def make_outdoor_ground_pmx(name: str = "OutdoorPlain", draw_mode: int = 0x0D) -> bytes:
    return make_box_pmx(name, (-35.0, 35.0, 0.0, 0.5, -35.0, 35.0), bone_name="ground_root", draw_mode=draw_mode)


def make_compact_prop_pmx(name: str = "TeaCup", textures: tuple[str, ...] = ("white.bmp",), draw_mode: int = 0x0D) -> bytes:
    return make_box_pmx(name, (-1.0, 1.0, 0.0, 3.0, -1.0, 1.0), bone_name="prop_root", textures=textures, draw_mode=draw_mode)


def make_neutral_midsize_pmx(name: str = "NeutralBlock", draw_mode: int = 0x0D) -> bytes:
    return make_box_pmx(name, (1.0, 17.0, 0.0, 16.0, 1.0, 17.0), bone_name="block_root", draw_mode=draw_mode)


def make_cp936_pmx(name: str) -> bytes:
    verts, faces = box_geometry(-1.0, 1.0, 0.0, 15.0, -1.0, 1.0, bone_idx=0)
    bones = [
        ("中心", "center", (0.0, 8.0, 0.0), -1, 0, 0x1E, b""),
        ("腰", "waist", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
        ("脖子", "neck", (0.0, 13.0, 0.0), 1, 0, 0x1A, b""),
        ("头", "head", (0.0, 14.0, 0.0), 2, 0, 0x1A, b""),
        ("左臂", "left arm", (1.2, 13.0, 0.0), 1, 0, 0x1A, b""),
        ("左肘", "left elbow", (1.2, 11.5, 0.0), 4, 0, 0x1A, b""),
        ("右臂", "right arm", (-1.2, 13.0, 0.0), 1, 0, 0x1A, b""),
        ("右肘", "right elbow", (-1.2, 11.5, 0.0), 6, 0, 0x1A, b""),
    ]
    morphs = [
        ("微笑", 3, 1, [(4, 0.0, 0.1, 0.0)]),
    ]
    return build_pmx(
        name=name,
        vertices=verts,
        faces=faces,
        textures=("white.bmp",),
        materials=[("body_cn", (0.8, 0.7, 0.6), 0x0D, 0, len(faces) * 3)],
        bones=bones,
        morphs=morphs,
    )


def build_pmm_v2(
    models: list[dict],
    *,
    code_page: int = 932,
    last_frame: int = 30,
    current_frame: int = 0,
    fps: float = 30.0,
    camera_keys: list[tuple[int, float, tuple[float, float, float], tuple[float, float, float], int]] | None = None,
    accessories: list[tuple[int, str, str, tuple[float, float, float], float, bool]] = (),
    audio_path: str = "",
    audio_enabled: bool = False,
    video_offset: tuple[int, int] = (0, 0),
    video_scale: float = 0.0,
    video_path: str = "",
    video_enabled: int = 0,
    image_offset: tuple[int, int] = (0, 0),
    image_scale: float = 0.0,
    image_path: str = "",
    image_enabled: bool = False,
    width: int = 800,
    height: int = 600,
) -> bytes:
    enc = "cp932" if code_page == 932 else "cp936"
    assert models
    buf = bytearray()
    buf += b"Polygon Movie maker 0002" + bytes(6)
    selected_model = models[0]["index"]
    buf += struct.pack("<3if7BBB", width, height, 400, 35.0, 0, 0, 0, 0, 0, 0, 0, selected_model, len(models))

    for draw_default, m in enumerate(models):
        idx = m["index"]
        mname = m["name"]
        mename = m.get("english_name", mname)
        pmx_path = m["pmx_path"]
        bone_names = m["bone_names"]
        morph_names = m.get("morph_names", [])
        constraint_bones = m.get("constraint_bones", [])
        op_subjects = m.get("op_subjects", [])
        draw_order = m.get("draw_order", draw_default)
        visible = 1 if m.get("visible", True) else 0
        self_shadow = 1 if m.get("self_shadow", True) else 0
        bone_tracks = m.get("bone_tracks", {})
        morph_tracks = m.get("morph_tracks", {})
        model_keyframes = m.get("model_keyframes", None)
        op_states = m.get("op_states", [(0, 0, -1, -1) for _ in op_subjects])

        buf += bytes([idx])
        buf += pmm_str(mname, enc) + pmm_str(mename, enc) + pmm_fixed(pmx_path, 256, enc) + bytes([0])
        buf += struct.pack("<i", len(bone_names))
        for bn in bone_names:
            buf += pmm_str(bn, enc)
        buf += struct.pack("<i", len(morph_names))
        for mn in morph_names:
            buf += pmm_str(mn, enc)
        buf += struct.pack("<i", len(constraint_bones))
        for cb in constraint_bones:
            buf += struct.pack("<i", cb)
        buf += struct.pack("<i", len(op_subjects))
        for sb in op_subjects:
            buf += struct.pack("<i", sb)
        buf += struct.pack("<BBi4iBii", draw_order, visible, 0, -1, -1, -1, -1, 0, 0, last_frame)

        # Bone keyframes
        n_bones = len(bone_names)
        next_obj = n_bones + 10
        init_bones, extra_bones, bone_states = [], [], []
        for bi in range(n_bones):
            entries = sorted(bone_tracks.get(bi, [(0, ZERO_V, IDENTITY_Q)]), key=lambda r: r[0])
            assert entries[0][0] == 0
            ids = [bi] + [next_obj + k for k in range(len(entries) - 1)]
            next_obj += max(0, len(entries) - 1)
            for k, (frame, pos, rot) in enumerate(entries):
                prev_id = 0 if k == 0 else ids[k - 1]
                nxt_id = 0 if k + 1 == len(entries) else ids[k + 1]
                body = struct.pack("<3i", frame, prev_id, nxt_id) + LINEAR_4 + struct.pack("<7fBB", *pos, *rot, 0, 0)
                if k == 0:
                    init_bones.append(body)
                    bone_states.append(struct.pack("<7f3B", *pos, *rot, 0, 0, 0))
                else:
                    extra_bones.append(struct.pack("<i", ids[k]) + body)
        buf += b"".join(init_bones)
        buf += struct.pack("<i", len(extra_bones)) + b"".join(extra_bones)

        # Morph keyframes
        n_morphs = len(morph_names)
        next_mobj = n_morphs + 10
        init_morphs, extra_morphs, morph_states = [], [], []
        for mi in range(n_morphs):
            entries = sorted(morph_tracks.get(mi, [(0, 0.0)]), key=lambda r: r[0])
            assert entries[0][0] == 0
            ids = [mi] + [next_mobj + k for k in range(len(entries) - 1)]
            next_mobj += max(0, len(entries) - 1)
            for k, (frame, weight) in enumerate(entries):
                prev_id = 0 if k == 0 else ids[k - 1]
                nxt_id = 0 if k + 1 == len(entries) else ids[k + 1]
                body = struct.pack("<3ifB", frame, prev_id, nxt_id, weight, 0)
                if k == 0:
                    init_morphs.append(body)
                    morph_states.append(struct.pack("<f", weight))
                else:
                    extra_morphs.append(struct.pack("<i", ids[k]) + body)
        buf += b"".join(init_morphs)
        buf += struct.pack("<i", len(extra_morphs)) + b"".join(extra_morphs)

        # Model keyframes (initial + additional)
        if model_keyframes is None:
            default_ops = [(pm, pb) for _, _, pm, pb in op_states]
            model_keyframes = [(0, True, [True] * len(constraint_bones), default_ops)]
        mk_sorted = sorted(model_keyframes, key=lambda r: r[0])
        assert mk_sorted[0][0] == 0
        mk_ids = [0] + [k + 1 for k in range(len(mk_sorted) - 1)]

        def encode_model_kf(k_idx: int, extra: bool) -> bytes:
            frame, vis, c_flags, ops = mk_sorted[k_idx]
            prev_id = 0 if k_idx == 0 else mk_ids[k_idx - 1]
            nxt_id = 0 if k_idx + 1 == len(mk_sorted) else mk_ids[k_idx + 1]
            assert len(c_flags) == len(constraint_bones) and len(ops) == len(op_subjects)
            chunk = bytearray()
            if extra:
                chunk += struct.pack("<i", mk_ids[k_idx])
            chunk += struct.pack("<3iB", frame, prev_id, nxt_id, 1 if vis else 0)
            chunk += bytes(1 if f else 0 for f in c_flags)
            for pm, pb in ops:
                chunk += struct.pack("<2i", pm, pb)
            chunk += bytes([0])  # selected
            return bytes(chunk)

        buf += encode_model_kf(0, False)
        buf += struct.pack("<i", len(mk_sorted) - 1)
        for k_idx in range(1, len(mk_sorted)):
            buf += encode_model_kf(k_idx, True)

        # Current states
        buf += b"".join(bone_states)
        buf += b"".join(morph_states)
        buf += bytes([1] * len(constraint_bones))
        for st_start, st_end, pm, pb in op_states:
            buf += struct.pack("<4i", st_start, st_end, pm, pb)
        buf += struct.pack("<BfBB", 0, 1.0, self_shadow, 0)

    # Camera
    if camera_keys is None:
        camera_keys = [
            (0, -30.0, (0.0, 10.0, 0.0), (0.0, 0.0, 0.0), 35),
            (last_frame, -30.0, (0.0, 10.0, 0.0), (0.0, 0.0, 0.0), 35),
        ]
    cam_sorted = sorted(camera_keys, key=lambda r: r[0])
    cam_ids = [0] + [k + 1 for k in range(len(cam_sorted) - 1)]
    for k_idx, (frame, dist, look, angle, fov) in enumerate(cam_sorted):
        prev_id = 0 if k_idx == 0 else cam_ids[k_idx - 1]
        nxt_id = 0 if k_idx + 1 == len(cam_sorted) else cam_ids[k_idx + 1]
        if k_idx == 1:
            buf += struct.pack("<i", len(cam_sorted) - 1)
        if k_idx > 0:
            buf += struct.pack("<i", cam_ids[k_idx])
        buf += struct.pack("<3if6f2i", frame, prev_id, nxt_id, dist, *look, *angle, -1, -1)
        buf += LINEAR_6 + struct.pack("<BiB", 0, fov, 0)
    if len(cam_sorted) == 1:
        buf += struct.pack("<i", 0)
    _, d0, l0, a0, _ = cam_sorted[0]
    buf += struct.pack("<9fB", *l0, l0[0], l0[1], l0[2] + d0, *a0, 0)

    # Light
    buf += struct.pack("<3i6fB", 0, 0, 0, 0.6, 0.6, 0.6, 0.5, -1.0, 1.0, 0)
    buf += struct.pack("<i6f", 0, 0.6, 0.6, 0.6, 0.5, -1.0, 1.0)

    # Accessories
    buf += struct.pack("<BiB", 0, 0, len(accessories))
    for _, aname, _, _, _, _ in accessories:
        buf += pmm_fixed(aname, 100, enc)
    for draw_idx, (aidx, aname, xpath, apos, ascale, avis) in enumerate(accessories):
        op_vis = 1 if avis else 0
        buf += bytes([aidx]) + pmm_fixed(aname, 100, enc) + pmm_fixed(xpath, 256, enc) + bytes([draw_idx])
        buf += struct.pack("<3iB2i7fBB", 0, 0, 0, op_vis, -1, -1, *apos, 0.0, 0.0, 0.0, ascale, 0, 0)
        buf += struct.pack("<i", 0)
        buf += struct.pack("<B2i7fBB", op_vis, -1, -1, *apos, ascale, 0.0, 0.0, 0.0, 0, 0)

    # Settings + gravity + self-shadow + tail
    buf += struct.pack("<4iB3B2i", current_frame, 0, 0, 0, 0, 0, 0, 0, 0, 0)
    buf += bytes([1 if audio_enabled else 0]) + pmm_fixed(audio_path, 256, enc)
    buf += struct.pack("<2if", video_offset[0], video_offset[1], video_scale) + pmm_fixed(video_path, 256, enc) + struct.pack("<i", video_enabled)
    buf += struct.pack("<2if", image_offset[0], image_offset[1], image_scale) + pmm_fixed(image_path, 256, enc)
    buf += struct.pack("<4B", 1 if image_enabled else 0, 0, 0, 0)
    buf += struct.pack("<f2ifBB", fps, 0, 0, 0.0, 0, 0)
    buf += struct.pack("<fi3fB", 9.8, 0, 0.0, -1.0, 0.0, 0)
    buf += struct.pack("<3iBif3fB", 0, 0, 0, 0, 0, 9.8, 0.0, -1.0, 0.0, 0)
    buf += struct.pack("<i", 0)
    buf += struct.pack("<Bf", 1, 0.01)
    buf += struct.pack("<3iBfB", 0, 0, 0, 1, 0.01, 0)
    buf += struct.pack("<i", 0)
    buf += struct.pack("<3iB2i", 0, 0, 0, 0, -1, -1) + bytes(64)
    buf += struct.pack("<3BiB", 0, 0, 1, current_frame, 0) + b"YDL!"
    return bytes(buf)


def build_pmm_v1() -> bytes:
    header = b"Polygon Movie maker 0001".ljust(30, b"\0")
    name = "RigV1".encode("cp932").ljust(20, b"\0")
    curve = bytes([20, 20, 107, 107])
    path = b"actor_v1.pmd".ljust(256, b"\0")

    def pose(x: float) -> bytes:
        return curve * 4 + struct.pack("<7fB", x, 0, 0, 0, 0, 0, 1, 0)

    actor = bytes([0]) + name + path + struct.pack("<BB5iB2i", 0, 1, 1, 0, 0, 0, 0, 0, 0, 10)
    actor += struct.pack("<3i", 0, 0, 0) + pose(0) + struct.pack("<i", 0)
    actor += struct.pack("<3ifB", 0, 0, 0, 0.0, 0) + struct.pack("<i", 0)
    actor += struct.pack("<3i3Bi", 0, 0, 0, 1, 1, 0, 0)
    actor += struct.pack("<7fiBB", 0, 0, 0, 0, 0, 0, 1, 0, 0, 0) + struct.pack("<fB", 0.0, 1)

    shot = struct.pack("<7f", -25, 0, 10, 0, 0, 0, 0) + curve * 6 + struct.pack("<BiB", 0, 35, 0)
    data = header + struct.pack("<3if6xBB", 640, 480, 240, 35, 0, 1) + name + actor
    data += struct.pack("<3i", 0, 0, 0) + shot + struct.pack("<i", 0)
    data += struct.pack("<9fB", 0, 10, 0, 0, 10, -25, 0, 0, 0, 0)
    data += struct.pack("<3i6fBi6f", 0, 0, 0, 0.6, 0.6, 0.6, 0, -1, 1, 0, 0, 0.6, 0.6, 0.6, 0, -1, 1)
    data += struct.pack("<BiB", 0, 0, 0)
    data += struct.pack("<4i4B2iB", 0, 0, 0, 0, 0, 0, 0, 0, 0, 10, 0) + bytes(256)
    data += struct.pack("<2if", 0, 0, 1) + bytes(256) + struct.pack("<3if", 0, 0, 0, 1) + bytes(256)
    data += struct.pack("<4Bf2if", 0, 1, 1, 1, 30, 0, 0, 0.5)
    return data


# =====================================================================
# Independent .pma ZIP, VMD, and PMX inspectors
# =====================================================================

def open_pma_zip(pma_path: Path) -> tuple[dict, dict[str, bytes]]:
    """Independently validate and unpack a content-addressed .pma ZIP package."""
    with zipfile.ZipFile(pma_path, "r") as zf:
        names = zf.namelist()
        assert "manifest.json" in names, names
        for name in names:
            assert name == "manifest.json" or (name.startswith("blobs/") and len(name) == 6 + 64), name
        manifest = json.loads(zf.read("manifest.json").decode("utf-8"))
        assert manifest["projectPath"] == "project.mmdscene", manifest
        logical: dict[str, bytes] = {}
        for entry in manifest["files"]:
            lpath = entry["path"]
            digest = entry["sha256"]
            blob_name = f"blobs/{digest.lower()}"
            if blob_name not in names:
                blob_name = f"blobs/{digest}"
            raw = zf.read(blob_name)
            assert sha256_bytes(raw).lower() == digest.lower(), (lpath, digest)
            if "length" in entry:
                assert len(raw) == entry["length"], (lpath, len(raw), entry["length"])
            logical[lpath] = raw
    return manifest, logical


PHYSICS_ENUM = {"Bullet": 1, "Bepu": 2, "BepuMmd": 3}


def inspect_pma(pma_path: Path) -> dict:
    """Return parsed manifest, project.mmdscene, logical files, and per-pmmModelIndex lookups."""
    manifest, files = open_pma_zip(pma_path)
    assert "project.mmdscene" in files, list(files)
    scene = json.loads(files["project.mmdscene"].decode("utf-8"))
    obj_by_id = {o["id"]: o for o in scene["layout"]["objects"]}
    motion_by_id = {m["objectId"]: m for m in scene["motions"]}
    id_by_pmm = {a["pmmModelIndex"]: a["objectId"] for a in scene["pmmControls"]["actors"]}
    styles_ext = manifest.get("optionalExtensions", {}).get("org.mmd-modern.rendering-styles", {})
    return dict(
        manifest=manifest,
        files=files,
        scene=scene,
        obj_by_id=obj_by_id,
        motion_by_id=motion_by_id,
        id_by_pmm=id_by_pmm,
        styles_ext=styles_ext,
    )


def parse_vmd(data: bytes, code_page: int = 932) -> dict:
    """Parse VMD 0002 binary header, bone keyframes, morph keyframes, and camera keyframes."""
    enc = "cp932" if code_page == 932 else "cp936"
    assert data[:25] == b"Vocaloid Motion Data 0002", data[:30]
    raw_model = data[30:50]
    nul = raw_model.find(0)
    model_name = (raw_model[:nul] if nul >= 0 else raw_model).decode(enc)
    pos = 50

    bone_count = struct.unpack_from("<I", data, pos)[0]
    pos += 4
    bones = []
    for _ in range(bone_count):
        raw_b = data[pos : pos + 15]
        bnul = raw_b.find(0)
        bname = (raw_b[:bnul] if bnul >= 0 else raw_b).decode(enc)
        frame, tx, ty, tz, rx, ry, rz, rw = struct.unpack_from("<I7f", data, pos + 15)
        pos += 15 + 4 + 28 + 64
        bones.append(dict(bone=bname, frame=frame, pos=(tx, ty, tz), rot=(rx, ry, rz, rw)))

    morph_count = struct.unpack_from("<I", data, pos)[0]
    pos += 4
    morphs = []
    for _ in range(morph_count):
        raw_m = data[pos : pos + 15]
        mnul = raw_m.find(0)
        mname = (raw_m[:mnul] if mnul >= 0 else raw_m).decode(enc)
        frame, weight = struct.unpack_from("<If", data, pos + 15)
        pos += 15 + 4 + 4
        morphs.append(dict(morph=mname, frame=frame, weight=weight))

    cameras = []
    if pos + 4 <= len(data):
        cam_count = struct.unpack_from("<I", data, pos)[0]
        pos += 4
        for _ in range(cam_count):
            frame, dist, lx, ly, lz, ax, ay, az = struct.unpack_from("<I7f", data, pos)
            fov, persp = struct.unpack_from("<IB", data, pos + 32 + 24)
            pos += 61
            cameras.append(dict(frame=frame, dist=dist, look=(lx, ly, lz), angle=(ax, ay, az), fov=fov, persp=persp))

    return dict(model_name=model_name, bones=bones, morphs=morphs, cameras=cameras)


def parse_pmx_material_draw_modes(data: bytes) -> list[tuple[str, int]]:
    """Independently parse PMX 2.0/2.1 material names and DrawMode flag bytes."""
    assert data[:4] == b"PMX ", data[:4]
    ver, gcount = struct.unpack_from("<fB", data, 4)
    g = data[9 : 9 + gcount]
    enc = "utf-16-le" if g[0] == 0 else "utf-8"
    add_uv, v_sz, t_sz, m_sz, b_sz = g[1], g[2], g[3], g[4], g[5]
    pos = 9 + gcount

    def read_str():
        nonlocal pos
        n = struct.unpack_from("<i", data, pos)[0]
        pos += 4
        s = data[pos : pos + n].decode(enc)
        pos += n
        return s

    for _ in range(4):
        read_str()

    # Skip vertices
    vcount = struct.unpack_from("<i", data, pos)[0]
    pos += 4
    for _ in range(vcount):
        pos += 32 + add_uv * 16
        wtype = data[pos]
        pos += 1
        if wtype == 0:
            pos += b_sz
        elif wtype == 1:
            pos += 2 * b_sz + 4
        elif wtype == 2:
            pos += 4 * b_sz + 16
        elif wtype == 3:
            pos += 2 * b_sz + 4 + 36
        elif wtype == 4:
            pos += 4 * b_sz + 16
        else:
            raise AssertionError(f"unsupported weight type {wtype}")
        pos += 4  # edge scale

    # Skip faces
    icount = struct.unpack_from("<i", data, pos)[0]
    pos += 4 + icount * v_sz

    # Skip textures
    tcount = struct.unpack_from("<i", data, pos)[0]
    pos += 4
    for _ in range(tcount):
        read_str()

    # Read materials
    mcount = struct.unpack_from("<i", data, pos)[0]
    pos += 4
    results = []
    for _ in range(mcount):
        mname = read_str()
        read_str()
        pos += 44  # diffuse(16) + specular(12) + specPower(4) + ambient(12)
        draw_mode = data[pos]
        pos += 1
        pos += 20  # edgeColor(16) + edgeSize(4)
        pos += t_sz + t_sz + 1  # tex + sphere + sphereMode
        shared_toon = data[pos]
        pos += 1
        pos += 1 if shared_toon else t_sz
        read_str()  # memo
        pos += 4  # face index count
        results.append((mname, draw_mode))
    return results


# =====================================================================
# SUITE 1: 4-Signal Explainable Classifier (pma-classify)
# =====================================================================
def test_suite_1_classifier():
    sdir = out / "s1_classify"
    (sdir / "stages").mkdir(parents=True)
    (sdir / "characters").mkdir()
    (sdir / "neutral").mkdir()
    white = bitmap((255, 255, 255))
    for sub in ("stages", "characters", "neutral"):
        (sdir / sub / "white.bmp").write_bytes(white)

    # 7 distinct archetype models in one PMM
    (sdir / "stages" / "actor_in_stage_dir.pmx").write_bytes(make_humanoid_pmx("CanaryHeroName"))
    (sdir / "characters" / "cup_in_char_dir.pmx").write_bytes(make_compact_prop_pmx("CanaryCupName"))
    (sdir / "neutral" / "phys_floor.pmx").write_bytes(make_physical_stage_pmx("CanaryPhysStage"))
    (sdir / "neutral" / "enclosed_room.pmx").write_bytes(make_indoor_room_pmx("CanaryIndoorRoom"))
    (sdir / "neutral" / "open_plain.pmx").write_bytes(make_outdoor_ground_pmx("CanaryOutdoorPlain"))
    (sdir / "neutral" / "mid_block.pmx").write_bytes(make_neutral_midsize_pmx("CanaryNeutralBlock"))
    (sdir / "neutral" / "flat_trap.pmx").write_bytes(
        make_humanoid_pmx("CanaryFlatTrap", flat_bones=True, include_morphs=False, mesh_bounds=(1.0, 17.0, 0.0, 16.0, 1.0, 17.0))
    )

    pmm_path = sdir / "archetypes.pmm"
    pmm_path.write_bytes(build_pmm_v2([
        dict(index=0, name="CanaryHeroName", pmx_path="stages/actor_in_stage_dir.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18]),
        dict(index=1, name="CanaryCupName", pmx_path="characters/cup_in_char_dir.pmx", bone_names=["prop_root"]),
        dict(index=2, name="CanaryPhysStage", pmx_path="neutral/phys_floor.pmx", bone_names=["stage_root"]),
        dict(index=3, name="CanaryIndoorRoom", pmx_path="neutral/enclosed_room.pmx", bone_names=["room_root"]),
        dict(index=4, name="CanaryOutdoorPlain", pmx_path="neutral/open_plain.pmx", bone_names=["ground_root"]),
        dict(index=5, name="CanaryNeutralBlock", pmx_path="neutral/mid_block.pmx", bone_names=["block_root"]),
        dict(index=6, name="CanaryFlatTrap", pmx_path="neutral/flat_trap.pmx", bone_names=HUMANOID_BONE_NAMES),
    ]))

    leak_canaries = (
        b"actor_in_stage_dir", b"cup_in_char_dir", b"phys_floor", b"enclosed_room",
        b"open_plain", b"mid_block", b"flat_trap", b"archetypes.pmm",
        b"CanaryHeroName", b"CanaryCupName", b"CanaryPhysStage", b"CanaryIndoorRoom",
        b"CanaryOutdoorPlain", b"CanaryNeutralBlock", b"CanaryFlatTrap",
        b"stages/", b"characters/", b"neutral/",
    )

    res = cli("pma-classify", pmm_path, 932, canaries=leak_canaries)
    assert res["inputKind"] == "pmm" and res["codePage"] == 932 and res["canExport"] is True
    assert res["ordinaryAccessoryCount"] == 0 and res["hasBackgroundTransform"] is False
    by_idx = {a["index"]: a for a in res["actors"]}

    # 0: Humanoid in stages/ -> Character, high confidence (path token does NOT override anatomy)
    a0 = by_idx[0]
    assert a0["role"] == "Character" and a0["confidence"] == "high", a0
    a0_kinds = {s["kind"] for s in a0["signals"]}
    assert "humanoid-skeleton" in a0_kinds and "facial-morphs" in a0_kinds and "path-token:stage" in a0_kinds, a0

    # 1: Compact cup in characters/ -> Prop (path token does NOT override compact geometry)
    a1 = by_idx[1]
    assert a1["role"] == "Prop", a1
    a1_kinds = {s["kind"] for s in a1["signals"]}
    assert "compact-prop-aabb" in a1_kinds and "path-token:character" in a1_kinds, a1

    # 2: Physical stage -> Environment, physicalStage=true, environmentIndoor=null
    a2 = by_idx[2]
    assert a2["role"] == "Environment" and a2["physicalStage"] is True and a2["environmentIndoor"] is None, a2
    assert any(s["kind"] == "physical-stage-colliders" for s in a2["signals"]), a2

    # 3: Enclosed indoor room -> Environment, environmentIndoor=true, physicalStage=false
    a3 = by_idx[3]
    assert a3["role"] == "Environment" and a3["environmentIndoor"] is True and a3["physicalStage"] is False, a3
    assert any(s["kind"] == "indoor-enclosure" for s in a3["signals"]), a3

    # 4: Open flat outdoor ground -> Environment, environmentIndoor=false, physicalStage=false
    a4 = by_idx[4]
    assert a4["role"] == "Environment" and a4["environmentIndoor"] is False and a4["physicalStage"] is False, a4
    assert any(s["kind"] == "outdoor-open-ground" for s in a4["signals"]), a4

    # 5: Ambiguous 1-bone neutral mid-size mesh -> Unspecified, low confidence, note mentions "ambiguous"
    a5 = by_idx[5]
    assert a5["role"] == "Unspecified" and a5["confidence"] == "low", a5
    assert a5.get("note") and "ambiguous" in a5["note"].lower(), a5

    # 6: Flat-bones trap -> must NOT classify as Character with high confidence
    a6 = by_idx[6]
    assert not (a6["role"] == "Character" and a6["confidence"] == "high"), a6
    assert a6["role"] == "Unspecified" and a6["confidence"] == "low", a6
    assert not any(s["kind"] in ("humanoid-skeleton", "partial-humanoid-skeleton") for s in a6["signals"]), a6

    # --- 1b: Outside-Parent mount (-1 whole-model) + (-1 detached / -2 ground) sentinels ---
    op_dir = out / "s1_op"
    (op_dir / "neutral").mkdir(parents=True)
    (op_dir / "neutral" / "white.bmp").write_bytes(white)
    (op_dir / "neutral" / "host_actor.pmx").write_bytes(make_humanoid_pmx("HostHero"))
    (op_dir / "neutral" / "held_item.pmx").write_bytes(make_neutral_midsize_pmx("HeldItem"))
    (op_dir / "neutral" / "sentinel_block.pmx").write_bytes(make_neutral_midsize_pmx("SentinelBlock"))

    op_pmm = op_dir / "op_scene.pmm"
    op_pmm.write_bytes(build_pmm_v2([
        # Actor 0: Host character with bone slot 0 having detached (-1) and ground (-2) sentinels only
        dict(
            index=0, name="HostHero", pmx_path="neutral/host_actor.pmx",
            bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18],
            op_subjects=[0],
            op_states=[(0, 0, -1, -1)],
            model_keyframes=[
                (0, True, [True, True], [(-1, -1)]),
                (10, True, [True, True], [(-2, 0)]),
            ],
        ),
        # Actor 1: Whole-model OP mount (subject=-1) onto Actor 0's 右手首 (bone 10), then detached (-1, -1)
        dict(
            index=1, name="HeldItem", pmx_path="neutral/held_item.pmx",
            bone_names=["block_root"],
            op_subjects=[-1],
            op_states=[(0, 0, 0, 10)],
            model_keyframes=[
                (0, True, [], [(0, 10)]),
                (10, True, [], [(-1, -1)]),
            ],
        ),
        # Actor 2: Only -2 ground and -1 detached sentinels on bone slot 0
        dict(
            index=2, name="SentinelBlock", pmx_path="neutral/sentinel_block.pmx",
            bone_names=["block_root"],
            op_subjects=[0],
            op_states=[(0, 0, -2, 0)],
            model_keyframes=[
                (0, True, [], [(-2, 0)]),
                (10, True, [], [(-1, -1)]),
            ],
        ),
    ]))

    op_res = cli("pma-classify", op_pmm, 932, canaries=(b"HostHero", b"HeldItem", b"SentinelBlock", b"op_scene.pmm"))
    op_by = {a["index"]: a for a in op_res["actors"]}
    assert op_by[0]["role"] == "Character", op_by[0]
    host_sigs = {s["kind"]: s for s in op_by[0]["signals"]}
    assert "op-parent-host" in host_sigs and host_sigs["op-parent-host"]["weight"] == 2.0, op_by[0]
    assert "op-child-mount" not in host_sigs, op_by[0]

    assert op_by[1]["role"] == "Prop", op_by[1]
    assert any(s["kind"] == "op-child-mount" for s in op_by[1]["signals"]), op_by[1]

    assert op_by[2]["role"] == "Unspecified", op_by[2]
    s2_kinds = {s["kind"] for s in op_by[2]["signals"]}
    assert "op-child-mount" not in s2_kinds and "op-parent-host" not in s2_kinds, op_by[2]

    # Also verify OP scene exports cleanly with --verify!
    op_pma = op_dir / "op_scene.pma"
    op_exp = cli("export-pma", op_pmm, 932, op_pma, "--verify")
    assert op_exp["verified"] is True and op_exp["actorCount"] == 3 and op_pma.is_file()

    # --- 1c: Canary vault + manifest leak check on pma-classify (ordinary & --report-v1) ---
    cdir = out / "s1_canary"
    cvault = cdir / "canary_vault_secret_dir"
    cvault.mkdir(parents=True)
    (cvault / "white.bmp").write_bytes(white)
    c_pmx = cvault / "canary_actor_file.pmx"
    c_pmx.write_bytes(make_humanoid_pmx("CanaryExternalName"))
    c_pmm = cdir / "canary_scene.pmm"
    c_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="CanaryExternalName", pmx_path="missing_local/canary_local_name.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18]),
    ]))
    recs = {a["index"]: a["record"] for a in cli("assets", c_pmm, 932)["actors"]}
    cmap = save_json(cdir / "canary_manifest_secret.json", dict(actors=[
        dict(actor=0, record=recs[0], file=str(c_pmx)),
    ]))
    ext_canaries = (
        b"canary_vault_secret_dir", b"canary_actor_file", b"canary_manifest_secret",
        b"canary_scene.pmm", b"CanaryExternalName", b"canary_local_name",
    )
    c_ord = cli("--pmx-map", cmap, "pma-classify", c_pmm, 932, canaries=ext_canaries)
    c_rep = report_cli("--pmx-map", cmap, "pma-classify", c_pmm, 932, canaries=ext_canaries)
    assert c_ord["actors"][0]["role"] == "Character" and c_rep["roles"][0]["role"] == "Character"
    passed("Suite 1: 4-signal classifier (7 archetypes, flat-bones trap, OP whole-model & sentinels, zero leaks)")


# =====================================================================
# SUITE 2: Full Export Pipeline from Raw .pmm (CP932 + CP936)
# =====================================================================
def test_suite_2_raw_pmm_export():
    sdir = out / "s2_raw_pmm"
    (sdir / "AutoLuminous4").mkdir(parents=True)
    white = bitmap((255, 255, 255))
    (sdir / "white.bmp").write_bytes(white)
    # MME helper accessory (allowed by export-pma!)
    (sdir / "AutoLuminous4" / "AutoLuminous.x").write_text(box(), encoding="ascii")
    wav_bytes = write_pcm_wav(sdir / "bgm.wav")

    long_jp_name = "長いキャラクター表示名称テスト用モデル"  # 38 bytes in CP932 (> 20)
    assert len(long_jp_name.encode("cp932")) > 20

    hero_pmx = sdir / "hero.pmx"
    room_pmx = sdir / "room.pmx"
    cup_pmx = sdir / "cup.pmx"
    hero_pmx.write_bytes(make_humanoid_pmx(long_jp_name, draw_mode=0x0D))
    room_pmx.write_bytes(make_indoor_room_pmx("StageRoom", draw_mode=0x0D))
    cup_pmx.write_bytes(make_compact_prop_pmx("TeaCup", draw_mode=0x0D))

    raw_pmm = sdir / "scene_cp932.pmm"
    raw_pmm.write_bytes(build_pmm_v2(
        [
            dict(
                index=0, name=long_jp_name, english_name="LongHero", pmx_path="hero.pmx",
                bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18],
                self_shadow=False,  # Must clear CastSelfShadow|ReceiveSelfShadow in exported PMX!
                bone_tracks={
                    0: [(0, ZERO_V, IDENTITY_Q), (15, (1.5, 0.25, -0.5), IDENTITY_Q)],
                },
                morph_tracks={
                    3: [(0, 0.0), (15, 0.85)],
                },
            ),
            dict(
                index=1, name="StageRoom", pmx_path="room.pmx", bone_names=["room_root"],
                self_shadow=True,  # Must preserve CastSelfShadow|ReceiveSelfShadow!
            ),
            dict(
                index=2, name="TeaCup", pmx_path="cup.pmx", bone_names=["prop_root"],
                self_shadow=True,
            ),
        ],
        code_page=932,
        last_frame=30,
        camera_keys=[
            (0, -28.0, (0.0, 10.0, 0.0), (0.0, 0.0, 0.0), 35),
            (15, -22.0, (0.5, 11.0, 0.0), (0.0, 0.1, 0.0), 42),
            (30, -28.0, (0.0, 10.0, 0.0), (0.0, 0.0, 0.0), 35),
        ],
        accessories=[(0, "AutoLuminous", "AutoLuminous4/AutoLuminous.x", ZERO_V, 1.0, True)],
        audio_path="bgm.wav",
        audio_enabled=True,
    ))

    # Classify confirms MME helper is NOT counted as ordinary accessory, mediaCount == 1, >20B header flagged
    cls932 = cli("pma-classify", raw_pmm, 932)
    assert cls932["ordinaryAccessoryCount"] == 0 and cls932["mediaCount"] == 1
    assert cls932["canExport"] is False and cls932["actors"][0]["vmdHeaderFits20Bytes"] is False
    assert cls932["actors"][0]["selfShadowEnabled"] is False and cls932["actors"][1]["selfShadowEnabled"] is True

    # Export with BepuMmd + mmd + model styles + role overrides + --model-header + --verify
    pma_main = sdir / "scene_main.pma"
    exp_main = cli(
        "export-pma", raw_pmm, 932, pma_main,
        "--physics", "BepuMmd",
        "--style", "mmd",
        "--model-style", "0=star-rail",
        "--model-style", "2=my.custom-style_1",
        "--role", "1=Environment:indoor",
        "--role", "2=Prop",
        "--model-header", "0=LeadCP932",
        "--verify",
    )
    assert exp_main["inputKind"] == "pmm" and exp_main["verified"] is True
    assert exp_main["sha256"] == sha256_file(pma_main) and exp_main["sizeBytes"] == pma_main.stat().st_size
    assert exp_main["actorCount"] == 3 and exp_main["physics"] == "BepuMmd"
    assert exp_main["style"] == "mmd" and exp_main["modelStyles"] == {"0": "star-rail", "2": "my.custom-style_1"}
    assert exp_main["mediaCount"] == 1 and exp_main["skippedTextureCount"] == 0

    # Deep ZIP inspection: manifest.json, project.mmdscene, assets/models/..., actor.vmd, pmm-scene.vmd, audio WAV
    pkg = inspect_pma(pma_main)
    files = pkg["files"]
    scene_doc = pkg["scene"]
    assert scene_doc["settings"]["physics"]["backend"] == PHYSICS_ENUM["BepuMmd"], scene_doc["settings"]["physics"]
    assert pkg["styles_ext"]["defaultStyle"] == "mmd", pkg["styles_ext"]
    id0, id1, id2 = pkg["id_by_pmm"][0], pkg["id_by_pmm"][1], pkg["id_by_pmm"][2]
    assert pkg["styles_ext"]["modelOverrides"][id0] == "star-rail", pkg["styles_ext"]
    assert pkg["styles_ext"]["modelOverrides"][id2] == "my.custom-style_1", pkg["styles_ext"]

    # Check roles persisted in project.mmdscene
    assert pkg["obj_by_id"][id0]["purpose"]["role"] == "Character"
    assert pkg["obj_by_id"][id1]["purpose"]["role"] == "Environment" and pkg["obj_by_id"][id1]["purpose"]["environmentIndoor"] is True
    assert pkg["obj_by_id"][id2]["purpose"]["role"] == "Prop"

    # Embedded WAV track matches original PCM WAV byte-for-byte
    assert len(scene_doc["media"]) == 1 and scene_doc["media"][0]["name"] == "bgm.wav"
    assert files[scene_doc["media"][0]["assetPath"]] == wav_bytes

    # Check SelfShadow clearing in active exported PMX inside assets/models/...!
    hero_pmx_path = pkg["obj_by_id"][id0]["sourcePath"]
    room_pmx_path = pkg["obj_by_id"][id1]["sourcePath"]
    assert hero_pmx_path.startswith("assets/models/") and hero_pmx_path.endswith(".pmx"), hero_pmx_path
    assert room_pmx_path.startswith("assets/models/") and room_pmx_path.endswith(".pmx"), room_pmx_path
    hero_mats = parse_pmx_material_draw_modes(files[hero_pmx_path])
    room_mats = parse_pmx_material_draw_modes(files[room_pmx_path])
    # Hero had SelfShadowEnabled=False -> CastSelfShadow(0x04)|ReceiveSelfShadow(0x08) CLEARED, BothSides(0x01) preserved!
    assert hero_mats and all((dmode & 0x0C) == 0 and (dmode & 0x01) == 0x01 for _, dmode in hero_mats), hero_mats
    # Room had SelfShadowEnabled=True -> CastSelfShadow(0x04)|ReceiveSelfShadow(0x08) PRESERVED!
    assert room_mats and all((dmode & 0x0C) == 0x0C for _, dmode in room_mats), room_mats

    # Parse actor.vmd for Actor 0 to verify --model-header and keyframes
    assert len(scene_doc["motions"]) == 3 and all(m["name"] == "actor.vmd" for m in scene_doc["motions"])
    hero_vmd = parse_vmd(files[pkg["motion_by_id"][id0]["assetPath"]], 932)
    assert hero_vmd["model_name"] == "LeadCP932", hero_vmd
    assert any(b["bone"] == "センター" and b["frame"] == 15 and abs(b["pos"][0] - 1.5) < 1e-5 for b in hero_vmd["bones"]), hero_vmd["bones"]
    assert any(m["morph"] == "笑い" and m["frame"] == 15 and abs(m["weight"] - 0.85) < 1e-5 for m in hero_vmd["morphs"]), hero_vmd["morphs"]

    # Parse pmm-scene.vmd to verify camera keyframes
    assert scene_doc["sceneMotion"]["name"] == "pmm-scene.vmd"
    scene_vmd = parse_vmd(files[scene_doc["sceneMotion"]["assetPath"]], 932)
    assert any(c["frame"] == 15 and c["fov"] == 42 for c in scene_vmd["cameras"]), scene_vmd["cameras"]

    # Test remaining physics backends (Bepu, Bullet), styles (star-rail, custom ID), and all --role overrides!
    pma_bepu = sdir / "scene_bepu.pma"
    exp_bepu = cli(
        "export-pma", raw_pmm, 932, pma_bepu,
        "--physics", "Bepu",
        "--style", "star-rail",
        "--role", "0=Character",
        "--role", "1=Environment:outdoor",
        "--role", "2=Unspecified",
        "--model-header", "0=LeadBepu",
        "--verify",
    )
    assert exp_bepu["physics"] == "Bepu" and exp_bepu["style"] == "star-rail" and exp_bepu["verified"] is True
    roles_bepu = {r["index"]: r for r in exp_bepu["roles"]}
    assert roles_bepu[0]["role"] == "Character" and roles_bepu[0]["overridden"] is True
    assert roles_bepu[1]["role"] == "Environment" and roles_bepu[1]["environmentIndoor"] is False and roles_bepu[1]["physicalStage"] is False
    assert roles_bepu[2]["role"] == "Unspecified" and roles_bepu[2]["overridden"] is True
    pkg_bepu = inspect_pma(pma_bepu)
    assert pkg_bepu["scene"]["settings"]["physics"]["backend"] == PHYSICS_ENUM["Bepu"]
    assert pkg_bepu["styles_ext"]["defaultStyle"] == "star-rail"

    pma_bullet = sdir / "scene_bullet.pma"
    exp_bullet = cli(
        "export-pma", raw_pmm, 932, pma_bullet,
        "--physics", "Bullet",
        "--style", "my.custom-style_1",
        "--role", "1=Environment:physical",
        "--model-header", "0=LeadBullet",
        "--verify",
    )
    assert exp_bullet["physics"] == "Bullet" and exp_bullet["style"] == "my.custom-style_1" and exp_bullet["verified"] is True
    roles_bullet = {r["index"]: r for r in exp_bullet["roles"]}
    assert roles_bullet[1]["role"] == "Environment" and roles_bullet[1]["physicalStage"] is True and roles_bullet[1]["environmentIndoor"] is None
    pkg_bullet = inspect_pma(pma_bullet)
    assert pkg_bullet["scene"]["settings"]["physics"]["backend"] == PHYSICS_ENUM["Bullet"]
    assert pkg_bullet["styles_ext"]["defaultStyle"] == "my.custom-style_1"

    # --- CP936 raw .pmm export with >20-byte CP936 model name + --model-header ---
    cn_dir = out / "s2_cp936"
    cn_dir.mkdir()
    (cn_dir / "white.bmp").write_bytes(white)
    long_cn_name = "这是一个超过二十字节的简体中文角色名称"  # 38 bytes in CP936
    assert len(long_cn_name.encode("cp936")) > 20
    (cn_dir / "cn_actor.pmx").write_bytes(make_cp936_pmx(long_cn_name))
    cn_pmm = cn_dir / "scene_cp936.pmm"
    cn_pmm.write_bytes(build_pmm_v2(
        [dict(
            index=0, name=long_cn_name, english_name="LongCN", pmx_path="cn_actor.pmx",
            bone_names=["中心", "腰", "脖子", "头", "左臂", "左肘", "右臂", "右肘"],
            morph_names=["微笑"],
            bone_tracks={0: [(0, ZERO_V, IDENTITY_Q), (10, (0.0, 1.25, 0.0), IDENTITY_Q)]},
            morph_tracks={0: [(0, 0.0), (10, 0.6)]},
        )],
        code_page=936,
        last_frame=20,
    ))
    cls936 = cli("pma-classify", cn_pmm, 936)
    assert cls936["codePage"] == 936 and cls936["actors"][0]["vmdHeaderFits20Bytes"] is False
    # Fails without --model-header
    cli("export-pma", cn_pmm, 936, cn_dir / "blocked_cn.pma", error="exceeds 20 bytes")
    assert not (cn_dir / "blocked_cn.pma").exists()
    # Succeeds with --model-header in CP936!
    cn_pma = cn_dir / "scene_cp936.pma"
    exp_cn = cli("export-pma", cn_pmm, 936, cn_pma, "--model-header", "0=短名角色", "--verify")
    assert exp_cn["verified"] is True and exp_cn["actorCount"] == 1
    cn_pkg = inspect_pma(cn_pma)
    cn_id0 = cn_pkg["id_by_pmm"][0]
    cn_vmd = parse_vmd(cn_pkg["files"][cn_pkg["motion_by_id"][cn_id0]["assetPath"]], 936)
    assert cn_vmd["model_name"] == "短名角色", cn_vmd
    assert any(b["bone"] == "中心" and b["frame"] == 10 and abs(b["pos"][1] - 1.25) < 1e-5 for b in cn_vmd["bones"]), cn_vmd["bones"]
    assert any(m["morph"] == "微笑" and m["frame"] == 10 and abs(m["weight"] - 0.6) < 1e-5 for m in cn_vmd["morphs"]), cn_vmd["morphs"]
    passed("Suite 2: raw .pmm export (CP932 & CP936, BepuMmd/Bepu/Bullet, styles, roles, self-shadow clear, WAV, MME helper)")


# =====================================================================
# SUITE 3: Edited .ydlp Export after apply, splice-apply, solve-apply, retime-apply
# =====================================================================
def test_suite_3_edited_ydlp_export():
    sdir = out / "s3_edited_ydlp"
    sdir.mkdir()
    white = bitmap((255, 255, 255))
    (sdir / "white.bmp").write_bytes(white)

    # Actor 7: humanoid rig with an explicit vertex at the wrist tip for FK contact solving
    wrist_pivot = (-1.2, 10.1, 0.0)
    wrist_local = (0.0, -0.5, -0.2)
    wx, wy, wz = wrist_pivot[0] + wrist_local[0], wrist_pivot[1] + wrist_local[1], wrist_pivot[2] + wrist_local[2]
    # Rotate wrist_local by +30 deg around Z to place Actor 19's bone target cleanly within reach
    ang = math.radians(30.0)
    tx = wrist_pivot[0] + (wrist_local[0] * math.cos(ang) - wrist_local[1] * math.sin(ang))
    ty = wrist_pivot[1] + (wrist_local[0] * math.sin(ang) + wrist_local[1] * math.cos(ang))
    tz = wrist_pivot[2] + wrist_local[2]

    # Build Actor 7 PMX with bones [根(0), 右腕(1), 右ひじ(2), 右手首(3), 右人指１(4), 頭(5)]
    verts7 = [
        (-0.8, 9.5, 0.2, 0), (0.8, 9.5, 0.2, 0), (0.8, 13.0, 0.2, 0), (-0.8, 13.0, 0.2, 0),
        (wx, wy, wz, 3), (wx + 0.3, wy, wz, 3), (wx + 0.3, wy + 0.4, wz, 3), (wx, wy + 0.4, wz, 3),  # v4 = wrist tip!
        (-0.6, 13.5, -0.1, 5), (0.6, 13.5, -0.1, 5), (0.6, 14.8, -0.1, 5), (-0.6, 14.8, -0.1, 5),
    ]
    faces7 = [(0, 2, 1), (0, 3, 2), (4, 6, 5), (4, 7, 6), (8, 10, 9), (8, 11, 10)]
    bones7 = [
        ("根", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("右腕", "right arm", (-1.2, 13.0, 0.0), 0, 0, 0x1E, b""),
        ("右ひじ", "right elbow", (-1.2, 11.5, 0.0), 1, 0, 0x1A, b""),
        ("右手首", "right wrist", wrist_pivot, 2, 0, 0x1A, b""),
        ("右人指１", "right finger", (-1.0, 9.8, 0.0), 3, 0, 0x1A, b""),
        ("頭", "head", (0.0, 13.0, 0.0), 0, 0, 0x1A, b""),
    ]
    morphs7 = [("笑い", 3, 1, [(8, 0.0, 0.2, 0.0), (9, 0.0, 0.2, 0.0)])]
    (sdir / "lead.pmx").write_bytes(build_pmx(
        name="EditLead", vertices=verts7, faces=faces7, bones=bones7, morphs=morphs7,
    ))
    (sdir / "target_prop.pmx").write_bytes(make_compact_prop_pmx("TargetProp"))

    base_pmm = sdir / "edit_base.pmm"
    base_pmm.write_bytes(build_pmm_v2(
        [
            dict(
                index=7, name="EditLead", pmx_path="lead.pmx",
                bone_names=[b[0] for b in bones7], morph_names=["笑い"],
                bone_tracks={
                    0: [(0, ZERO_V, IDENTITY_Q), (20, ZERO_V, IDENTITY_Q)],
                    1: [(0, ZERO_V, IDENTITY_Q), (4, ZERO_V, IDENTITY_Q), (8, ZERO_V, IDENTITY_Q), (20, ZERO_V, IDENTITY_Q)],
                },
                morph_tracks={0: [(0, 0.0), (20, 0.0)]},
            ),
            dict(
                index=19, name="TargetProp", pmx_path="target_prop.pmx",
                bone_names=["prop_root"],
                bone_tracks={0: [(0, (tx, ty, tz), IDENTITY_Q), (20, (tx, ty, tz), IDENTITY_Q)]},
            ),
        ],
        last_frame=20,
        camera_keys=[
            (0, -28.0, (0.0, 11.0, 0.0), (0.0, 0.0, 0.0), 35),
            (10, -28.0, (0.0, 11.0, 0.0), (0.0, 0.0, 0.0), 35),
            (20, -28.0, (0.0, 11.0, 0.0), (0.0, 0.0, 0.0), 35),
        ],
    ))

    scope_path = save_json(sdir / "scope.json", dict(
        actor=7, start=0, end=21,
        tracks=["m7/b1", "m7/b2", "m7/b3", "m7/f0", "camera"],
        locks=[dict(track="m7/b4", start=0, end=21)],
    ))
    base_ydlp = sdir / "base.ydlp"
    cli("import", base_pmm, 932, scope_path, base_ydlp)

    # Export baseline .ydlp -> base.pma
    base_pma = sdir / "base.pma"
    cli("export-pma", base_ydlp, base_pma, "--verify")

    # Step 1: apply (edit bone m7/b1 y=2.25 at frame 4 AND camera fov=52 at frame 10)
    edits_path = save_json(sdir / "edits.json", [
        dict(track="m7/b1", frame=4, action="y", values=[2.25]),
        dict(track="camera", frame=10, action="fov", values=[52]),
    ])
    prev1 = cli("preview", base_ydlp, edits_path)
    step1_ydlp = sdir / "step1_applied.ydlp"
    cli("apply", base_ydlp, edits_path, prev1["token"], step1_ydlp)

    # Step 2: splice-apply (insert morph m7/f0=0.75 at frame 6)
    lead_sha = sha256_file(sdir / "lead.pmx")
    rev1 = cli("info", step1_ydlp)["revision"]
    splice_req = save_json(sdir / "splice.json", dict(
        actor=7, modelSha256=lead_sha, revision=rev1, sampleBudget=4000,
        operations=[dict(track="m7/f0", action="insert", frame=6, value=0.75)],
    ))
    prev2 = cli("splice-preview", step1_ydlp, splice_req)
    step2_ydlp = sdir / "step2_spliced.ydlp"
    cli("splice-apply", step1_ydlp, splice_req, prev2["token"], step2_ydlp)

    # Step 3: solve-apply (FK contact solve on m7/b3 targeting m19/b0 on frames [12, 15) with bakeSparse=True)
    # Note: at frames 12..14, m7/b1 has interpolated back toward y=0 from frame 4..20, so solve moves wrist to target!
    rev2 = cli("info", step2_ydlp)["revision"]
    solve_req = save_json(sdir / "solve.json", dict(
        revision=rev2, actor=7, start=12, end=15, mode="contact",
        goal=dict(
            source="m7/b3", point=list(wrist_local), axis=[0, 0, 1],
            targetBone="m19/b0", targetPoint=[0, 0, 0], vertex=4, tolerance=0.0005,
        ),
        joints=[
            dict(track="m7/b3", pmxIndex=3, axis="Z", min=-85, max=85),
            dict(track="m7/b2", pmxIndex=2, axis="Z", min=-85, max=85),
            dict(track="m7/b1", pmxIndex=1, axis="Z", min=-85, max=85),
        ],
        iterations=64, maxError=0.0005, maxStep=60, maxAcceleration=120,
        bakeSparse=True,
    ))
    prev3 = cli("solve-preview", step2_ydlp, solve_req)
    step3_ydlp = sdir / "step3_solved.ydlp"
    cli("solve-apply", step2_ydlp, solve_req, prev3["token"], step3_ydlp)

    # Step 4: retime-apply (stretch timeline 2x: speed=[1, 2])
    retime_req = save_json(sdir / "retime.json", dict(speed=[1, 2]))
    prev4 = cli("retime-preview", step3_ydlp, retime_req)
    assert prev4["token"] is not None
    step4_ydlp = sdir / "step4_retimed.ydlp"
    cli("retime-apply", step3_ydlp, retime_req, prev4["token"], step4_ydlp)

    # Export step3_solved.ydlp and step4_retimed.ydlp with --verify!
    s3_pma = sdir / "step3_solved.pma"
    s4_pma = sdir / "step4_retimed.pma"
    exp3 = cli("export-pma", step3_ydlp, s3_pma, "--verify")
    exp4 = cli("export-pma", step4_ydlp, s4_pma, "--verify")
    assert exp3["inputKind"] == "ydlp" and exp3["verified"] is True
    assert exp4["inputKind"] == "ydlp" and exp4["verified"] is True
    assert exp3["sha256"] != sha256_file(base_pma) and exp4["sha256"] != exp3["sha256"]

    def extract_lead_and_scene_vmd(pma_file: Path):
        pkg = inspect_pma(pma_file)
        lead_id = pkg["id_by_pmm"][7]
        lead = parse_vmd(pkg["files"][pkg["motion_by_id"][lead_id]["assetPath"]], 932)
        assert lead["model_name"] == "EditLead"
        svmd = parse_vmd(pkg["files"][pkg["scene"]["sceneMotion"]["assetPath"]], 932)
        return lead, svmd

    base_lead, base_cam = extract_lead_and_scene_vmd(base_pma)
    s3_lead, s3_cam = extract_lead_and_scene_vmd(s3_pma)
    s4_lead, s4_cam = extract_lead_and_scene_vmd(s4_pma)

    # Verify base.pma had unedited values
    assert any(b["bone"] == "右腕" and b["frame"] == 4 and abs(b["pos"][1]) < 1e-5 for b in base_lead["bones"])
    assert not any(m["morph"] == "笑い" and m["frame"] == 6 for m in base_lead["morphs"])
    assert any(c["frame"] == 10 and c["fov"] == 35 for c in base_cam["cameras"])

    # Verify step3_solved.pma exported apply + splice-apply + solve-apply keyframes!
    assert any(b["bone"] == "右腕" and b["frame"] == 4 and abs(b["pos"][1] - 2.25) < 1e-5 for b in s3_lead["bones"]), s3_lead["bones"]
    assert any(m["morph"] == "笑い" and m["frame"] == 6 and abs(m["weight"] - 0.75) < 1e-5 for m in s3_lead["morphs"]), s3_lead["morphs"]
    solved_wrist_keys = [b for b in s3_lead["bones"] if b["bone"] == "右手首" and b["frame"] in (12, 13, 14)]
    assert len(solved_wrist_keys) == 3, solved_wrist_keys
    assert any(abs(k["rot"][2]) > 0.05 for k in solved_wrist_keys), solved_wrist_keys
    assert any(c["frame"] == 10 and c["fov"] == 52 for c in s3_cam["cameras"]), s3_cam["cameras"]

    # Verify step4_retimed.pma exported retimed/stretched frames from retime-apply!
    assert any(b["bone"] == "右腕" and b["frame"] == 8 and abs(b["pos"][1] - 2.25) < 1e-5 for b in s4_lead["bones"]), s4_lead["bones"]
    assert any(m["morph"] == "笑い" and m["frame"] == 12 and abs(m["weight"] - 0.75) < 1e-5 for m in s4_lead["morphs"]), s4_lead["morphs"]
    assert any(c["frame"] == 20 and c["fov"] == 52 for c in s4_cam["cameras"]), s4_cam["cameras"]
    max_s4_bone_frame = max(b["frame"] for b in s4_lead["bones"])
    assert max_s4_bone_frame == 40, max_s4_bone_frame
    passed("Suite 3: edited .ydlp export (apply + splice-apply + solve-apply + retime-apply) verified in .pma VMDs")


# =====================================================================
# SUITE 4: --pmx & --pmx-map Parity, Leak Guards, Out-of-Folder Guard & Immutability
# =====================================================================
def test_suite_4_external_parity():
    sdir = out / "s4_external"
    proj = sdir / "proj"
    vault = sdir / "canary_ext_vault"
    escape_dir = sdir / "escape_out_dir"
    proj.mkdir(parents=True)
    vault.mkdir()
    escape_dir.mkdir()

    white = bitmap((255, 255, 255))
    (vault / "white.bmp").write_bytes(white)
    ext_hero = vault / "canary_ext_hero.pmx"
    ext_stage = vault / "canary_ext_stage.pmx"
    ext_hero.write_bytes(make_humanoid_pmx("CanaryExtHero"))
    ext_stage.write_bytes(make_indoor_room_pmx("CanaryExtRoom"))

    pmm_path = proj / "ext_scene.pmm"
    pmm_path.write_bytes(build_pmm_v2([
        dict(index=0, name="CanaryExtHero", pmx_path="missing_dir/canary_missing_a.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18]),
        dict(index=1, name="CanaryExtRoom", pmx_path="missing_dir/canary_missing_b.pmx", bone_names=["room_root"]),
    ]))

    recs = {a["index"]: a["record"] for a in cli("assets", pmm_path, 932)["actors"]}
    manifest = save_json(proj / "canary_ext_manifest.json", dict(actors=[
        dict(actor=0, record=recs[0], file=str(ext_hero)),
        dict(actor=1, record=recs[1], file=str(ext_stage)),
    ]))
    canaries = (
        b"canary_ext_vault", b"canary_ext_hero", b"canary_ext_stage", b"canary_ext_manifest",
        b"CanaryExtHero", b"CanaryExtRoom", b"canary_missing_a", b"canary_missing_b", b"escape_out_dir",
    )

    pmx_prefix = ["--pmx", "0", recs[0], str(ext_hero), "--pmx", "1", recs[1], str(ext_stage)]
    map_prefix = ["--pmx-map", str(manifest)]

    scope = save_json(proj / "scope.json", dict(actor=0, start=0, end=31, tracks=["m0/b0"], locks=[]))
    book = proj / "ext_scene.ydlp"
    cli(*map_prefix, "import", pmm_path, 932, scope, book)

    watched = [pmm_path, ext_hero, ext_stage, book, manifest]
    hashes_before = snapshot_hashes(watched)

    # Parity on pma-classify (raw .pmm and .ydlp)
    cls_map_pmm = cli(*map_prefix, "pma-classify", pmm_path, 932, canaries=canaries)
    cls_pmx_pmm = cli(*pmx_prefix, "pma-classify", pmm_path, 932, canaries=canaries)
    assert cls_map_pmm == cls_pmx_pmm
    assert [a["role"] for a in cls_map_pmm["actors"]] == ["Character", "Environment"]
    assert cls_map_pmm["actors"][1]["environmentIndoor"] is True

    cls_map_ydlp = cli(*map_prefix, "pma-classify", book, canaries=canaries)
    cls_pmx_ydlp = cli(*pmx_prefix, "pma-classify", book, canaries=canaries)
    assert cls_map_ydlp == cls_pmx_ydlp

    # Parity on export-pma (raw .pmm and .ydlp)
    pma_map = proj / "from_map.pma"
    pma_pmx = proj / "from_pmx.pma"
    pma_ydlp = proj / "from_ydlp.pma"
    exp_map = cli(*map_prefix, "export-pma", pmm_path, 932, pma_map, "--verify", canaries=canaries)
    exp_pmx = cli(*pmx_prefix, "export-pma", pmm_path, 932, pma_pmx, "--verify", canaries=canaries)
    exp_ydlp = cli(*map_prefix, "export-pma", book, pma_ydlp, "--verify", canaries=canaries)

    for k in ("inputKind", "fileCount", "actorCount", "physics", "style", "modelStyles", "verified", "mediaCount", "skippedTextureCount", "roles"):
        assert exp_map[k] == exp_pmx[k], (k, exp_map[k], exp_pmx[k])
    assert exp_ydlp["inputKind"] == "ydlp" and exp_ydlp["verified"] is True and exp_ydlp["roles"] == exp_map["roles"]

    # Out-of-folder .pma output MUST be rejected under both --pmx and --pmx-map!
    escape_pma = escape_dir / "escape.pma"
    cli(*map_prefix, "export-pma", pmm_path, 932, escape_pma, error="save in template directory with .pma", canaries=canaries)
    cli(*pmx_prefix, "export-pma", pmm_path, 932, escape_pma, error="save in template directory with .pma", canaries=canaries)
    cli(*map_prefix, "export-pma", book, escape_pma, error="save in template directory with .pma", canaries=canaries)
    assert not escape_pma.exists()

    # Original PMM / PMX / YDLP / manifest remain byte-identical!
    assert snapshot_hashes(watched) == hashes_before
    passed("Suite 4: --pmx and --pmx-map parity, canary leak guard, out-of-folder rejection & byte-identical inputs")


# =====================================================================
# SUITE 5: --report-v1 Parity & Failure Diagnostics for pma-classify & export-pma
# =====================================================================
def test_suite_5_report_v1():
    sdir = out / "s5_report_v1"
    proj = sdir / "proj"
    vault = sdir / "canary_rep_vault"
    escape_dir = sdir / "escape_rep_dir"
    proj.mkdir(parents=True)
    vault.mkdir()
    escape_dir.mkdir()

    white = bitmap((255, 255, 255))
    (vault / "white.bmp").write_bytes(white)
    (proj / "white.bmp").write_bytes(white)
    ext_hero = vault / "canary_rep_hero.pmx"
    ext_hero.write_bytes(make_humanoid_pmx("CanaryRepHero"))
    (proj / "local_hero.pmx").write_bytes(make_humanoid_pmx("LocalRepHero"))
    (proj / "missing_tex.pmx").write_bytes(make_compact_prop_pmx("MissingTexProp", textures=("nonexistent_tex.png",)))
    (proj / "bad_prop.x").write_text(box(), encoding="ascii")

    pmm_clean = proj / "clean.pmm"
    pmm_clean.write_bytes(build_pmm_v2([
        dict(index=0, name="LocalRepHero", pmx_path="local_hero.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18]),
    ]))
    pmm_ext = proj / "ext.pmm"
    pmm_ext.write_bytes(build_pmm_v2([
        dict(index=0, name="CanaryRepHero", pmx_path="absent/canary_rep_hero.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18]),
    ]))
    pmm_acc = proj / "with_acc.pmm"
    pmm_acc.write_bytes(build_pmm_v2(
        [dict(index=0, name="LocalRepHero", pmx_path="local_hero.pmx",
              bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18])],
        accessories=[(0, "BadProp", "bad_prop.x", ZERO_V, 1.0, True)],
    ))
    pmm_miss = proj / "with_missing_tex.pmm"
    pmm_miss.write_bytes(build_pmm_v2([
        dict(index=0, name="MissingTexProp", pmx_path="missing_tex.pmx", bone_names=["prop_root"]),
    ]))

    recs = {a["index"]: a["record"] for a in cli("assets", pmm_ext, 932)["actors"]}
    cmap = save_json(proj / "canary_rep_map.json", dict(actors=[
        dict(actor=0, record=recs[0], file=str(ext_hero)),
    ]))
    scope = save_json(proj / "scope.json", dict(actor=0, start=0, end=31, tracks=["m0/b0"], locks=[]))
    book = proj / "clean.ydlp"
    cli("import", pmm_clean, 932, scope, book)

    canaries = (
        b"canary_rep_vault", b"canary_rep_hero", b"canary_rep_map", b"CanaryRepHero",
        b"LocalRepHero", b"MissingTexProp", b"nonexistent_tex", b"bad_prop.x", b"escape_rep_dir",
    )

    # Success parity: pma-classify (.pmm, .ydlp, --pmx-map)
    ord_c = cli("pma-classify", pmm_clean, 932, canaries=canaries)
    rep_c = report_cli("pma-classify", pmm_clean, 932, canaries=canaries)
    assert rep_c["inputKind"] == ord_c["inputKind"] == "pmm"
    assert rep_c["codePage"] == 932 and rep_c["actorCount"] == 1 and rep_c["canExport"] is True
    assert rep_c["issueCount"] == 0 and rep_c["roles"][0]["role"] == "Character"

    rep_ydlp = report_cli("pma-classify", book, canaries=canaries)
    assert rep_ydlp["inputKind"] == "ydlp" and rep_ydlp["canExport"] is True and rep_ydlp["roles"][0]["role"] == "Character"

    rep_ext_c = report_cli("--pmx-map", cmap, "pma-classify", pmm_ext, 932, canaries=canaries)
    assert rep_ext_c["canExport"] is True and rep_ext_c["roles"][0]["role"] == "Character"

    # Success parity: export-pma (.pmm, .ydlp, --pmx-map)
    pma1 = proj / "rep_clean.pma"
    rep_e1 = report_cli("export-pma", pmm_clean, 932, pma1, "--verify", canaries=canaries)
    assert rep_e1["sha256"] == sha256_file(pma1) and rep_e1["verified"] is True and rep_e1["actorCount"] == 1
    pma2 = proj / "rep_ydlp.pma"
    rep_e2 = report_cli("export-pma", book, pma2, "--verify", canaries=canaries)
    assert rep_e2["inputKind"] == "ydlp" and rep_e2["sha256"] == sha256_file(pma2) and rep_e2["verified"] is True
    pma3 = proj / "rep_ext.pma"
    rep_e3 = report_cli("--pmx-map", cmap, "export-pma", pmm_ext, 932, pma3, "--verify", canaries=canaries)
    assert rep_e3["sha256"] == sha256_file(pma3) and rep_e3["verified"] is True

    # Failure cases with exact stage, argument, code and zero leaked paths/names:
    # 1:--report-v1  2:cmd  3:arg1  4:arg2  5:arg3  6:arg4  7:arg5
    report_cli("pma-classify", proj / "wrong.txt", fail="arguments", code="invalidArguments", arg=3, canaries=canaries)
    report_cli("pma-classify", pmm_clean, 933, fail="arguments", code="invalidArguments", arg=4, canaries=canaries)
    report_cli("export-pma", pmm_clean, 932, proj / "bad.zip", fail="save", code="rejected", arg=5, canaries=canaries)
    report_cli("export-pma", pmm_clean, 932, pma1, fail="save", code="rejected", arg=5, canaries=canaries)
    report_cli("export-pma", pmm_clean, 932, proj / "no.pma", "--role", "0=Character:indoor",
               fail="arguments", code="invalidArguments", arg=7, canaries=canaries)
    report_cli("export-pma", pmm_clean, 932, proj / "no.pma", "--role", "99=Prop",
               fail="validate", code="rejected", canaries=canaries)
    # Under --pmx-map (prefix=2): 1:--report-v1 2:--pmx-map 3:map 4:export-pma 5:pmm 6:932 7:out.pma
    # BUG-7: both bad .pma extension and out-of-folder containment report command=export-pma, stage=save, arg=7
    report_cli("--pmx-map", cmap, "export-pma", pmm_ext, 932, proj / "bad_ext.zip",
               fail="save", code="rejected", arg=7, command="export-pma", canaries=canaries)
    report_cli("--pmx-map", cmap, "export-pma", pmm_ext, 932, escape_dir / "escape.pma",
               fail="save", code="rejected", arg=7, command="export-pma", canaries=canaries)
    report_cli("--pmx-map", cmap, "export-pma", pmm_ext, 932, pma3,
               fail="save", code="rejected", arg=7, command="export-pma", canaries=canaries)
    # Under --pmx (prefix=4): 1:--report-v1 2:--pmx 3:0 4:rec 5:file 6:export-pma 7:pmm 8:932 9:out.pma
    pmx_prefix = ["--pmx", "0", recs[0], str(ext_hero)]
    report_cli(*pmx_prefix, "export-pma", pmm_ext, 932, proj / "bad_ext_pmx.zip",
               fail="save", code="rejected", arg=9, command="export-pma", canaries=canaries)
    report_cli(*pmx_prefix, "export-pma", pmm_ext, 932, escape_dir / "escape_pmx.pma",
               fail="save", code="rejected", arg=9, command="export-pma", canaries=canaries)
    report_cli("export-pma", pmm_acc, 932, proj / "no_acc.pma", fail="validate", code="rejected", canaries=canaries)
    report_cli("export-pma", pmm_miss, 932, proj / "no_miss.pma", fail="save", code="rejected", arg=5, canaries=canaries)
    passed("Suite 5: --report-v1 parity and exact stage/argument/code failure checks with zero leaks")


# =====================================================================
# SUITE 6: Complete Negative Matrix & Missing/Outside-Model Dependency Gates
# =====================================================================
def test_suite_6_negative_matrix():
    sdir = out / "s6_negative"
    sub = sdir / "model_dir"
    sub.mkdir(parents=True)
    white = bitmap((255, 255, 255))
    (sdir / "white.bmp").write_bytes(white)
    (sub / "white.bmp").write_bytes(white)
    # Place an outside texture in parent dir (referenced via ../outside.png from model_dir/outside_tex.pmx)
    (sdir / "outside.png").write_bytes(white)

    hero_pmx = sdir / "hero.pmx"
    hero_pmx.write_bytes(make_humanoid_pmx("NegHero"))
    (sdir / "ordinary.x").write_text(box(), encoding="ascii")

    # 1. Clean baseline PMM
    clean_pmm = sdir / "clean.pmm"
    clean_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="NegHero", pmx_path="hero.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18]),
    ]))

    # 2. PMM 0001
    v1_pmm = sdir / "legacy_v1.pmm"
    v1_pmm.write_bytes(build_pmm_v1())

    # 3. Ordinary .x accessory PMM
    acc_pmm = sdir / "with_ordinary_x.pmm"
    acc_pmm.write_bytes(build_pmm_v2(
        [dict(index=0, name="NegHero", pmx_path="hero.pmx",
              bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18])],
        accessories=[(0, "OrdinaryBox", "ordinary.x", ZERO_V, 1.0, True)],
    ))

    # 4. Background transform PMMs (VideoScale != 0|1 and ImageOffsetX != 0)
    bg_video_pmm = sdir / "bg_video_scale.pmm"
    bg_video_pmm.write_bytes(build_pmm_v2(
        [dict(index=0, name="NegHero", pmx_path="hero.pmx",
              bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18])],
        video_scale=1.5,
    ))
    bg_image_pmm = sdir / "bg_image_offset.pmm"
    bg_image_pmm.write_bytes(build_pmm_v2(
        [dict(index=0, name="NegHero", pmx_path="hero.pmx",
              bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18])],
        image_offset=(12, 0),
    ))

    # 5. Missing texture & outside-model texture PMMs
    miss_pmx = sub / "missing_tex_model.pmx"
    miss_pmx.write_bytes(make_compact_prop_pmx("MissProp", textures=("missing_tex.png",)))
    miss_pmm = sdir / "missing_tex.pmm"
    miss_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="MissProp", pmx_path="model_dir/missing_tex_model.pmx", bone_names=["prop_root"]),
    ]))

    out_tex_pmx = sub / "outside_tex_model.pmx"
    out_tex_pmx.write_bytes(make_compact_prop_pmx("OutTexProp", textures=("../outside.png",)))
    out_tex_pmm = sdir / "outside_tex.pmm"
    out_tex_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="OutTexProp", pmx_path="model_dir/outside_tex_model.pmx", bone_names=["prop_root"]),
    ]))

    # Existing destination sentinel
    existing_pma = sdir / "existing.pma"
    sentinel_bytes = b"SENTINEL_DO_NOT_OVERWRITE_PMA"
    existing_pma.write_bytes(sentinel_bytes)

    watched = [clean_pmm, v1_pmm, acc_pmm, bg_video_pmm, bg_image_pmm, miss_pmm, out_tex_pmm, hero_pmx, miss_pmx, out_tex_pmx, existing_pma]
    hashes_before = snapshot_hashes(watched)

    # Existing destination .pma refused (bytes unchanged!)
    cli("export-pma", clean_pmm, 932, existing_pma, error="destination exists")
    assert existing_pma.read_bytes() == sentinel_bytes

    # Non-.pma extensions refused
    for bad_out in (sdir / "out.zip", sdir / "out.pmm", sdir / "out.txt"):
        cli("export-pma", clean_pmm, 932, bad_out, error=".pma")
        assert not bad_out.exists()

    # PMM 0001 rejected
    cli("pma-classify", v1_pmm, 932, error="requires PMM 0002")
    cli("export-pma", v1_pmm, 932, sdir / "v1.pma", error="requires PMM 0002")
    assert not (sdir / "v1.pma").exists()

    # Ordinary .x accessory rejected
    acc_cls = cli("pma-classify", acc_pmm, 932)
    assert acc_cls["canExport"] is False and acc_cls["ordinaryAccessoryCount"] == 1
    cli("export-pma", acc_pmm, 932, sdir / "acc.pma", error="ordinary PMM accessories")
    assert not (sdir / "acc.pma").exists()

    # Background transforms rejected
    for bg_pmm in (bg_video_pmm, bg_image_pmm):
        bg_cls = cli("pma-classify", bg_pmm, 932)
        assert bg_cls["canExport"] is False and bg_cls["hasBackgroundTransform"] is True
        cli("export-pma", bg_pmm, 932, sdir / "bg.pma", error="background")
        assert not (sdir / "bg.pma").exists()

    # Invalid --role & mutually exclusive specs rejected
    for bad_role in ("0=Bogus", "badspec", "0=Environment:indoor:physical", "0=Character:indoor", "0=Prop:physical"):
        cli("export-pma", clean_pmm, 932, sdir / "bad_role.pma", "--role", bad_role, error="invalid")
        assert not (sdir / "bad_role.pma").exists()

    # Duplicate actor indices in --role, --model-style, --model-header rejected
    cli("export-pma", clean_pmm, 932, sdir / "dup.pma", "--role", "0=Character", "--role", "0=Prop", error="duplicate --role")
    cli("export-pma", clean_pmm, 932, sdir / "dup.pma", "--model-style", "0=mmd", "--model-style", "0=star-rail", error="duplicate --model-style")
    cli("export-pma", clean_pmm, 932, sdir / "dup.pma", "--model-header", "0=A", "--model-header", "0=B", error="duplicate --model-header")

    # Unknown actor indices in --role, --model-style, --model-header rejected
    cli("export-pma", clean_pmm, 932, sdir / "unk.pma", "--role", "99=Prop", error="unknown actor")
    cli("export-pma", clean_pmm, 932, sdir / "unk.pma", "--model-style", "99=mmd", error="unknown actor")
    cli("export-pma", clean_pmm, 932, sdir / "unk.pma", "--model-header", "99=Short", error="unknown actor")

    # --model-header itself exceeding 20 bytes rejected
    cli("export-pma", clean_pmm, 932, sdir / "over_hdr.pma", "--model-header", "0=" + ("A" * 21), error="exceeds 20 bytes")

    # Missing model texture: rejected without --allow-missing-dependencies, succeeds WITH it!
    cli("export-pma", miss_pmm, 932, sdir / "miss_fail.pma", error="missing")
    assert not (sdir / "miss_fail.pma").exists()
    miss_ok_pma = sdir / "miss_ok.pma"
    miss_res = cli("export-pma", miss_pmm, 932, miss_ok_pma, "--allow-missing-dependencies", "--verify")
    assert miss_res["verified"] is True and miss_res["allowMissingDependencies"] is True
    assert miss_res["skippedTextureCount"] == 1
    assert miss_res["skippedTextures"] == [dict(model=0, slot=0, reason="missing")], miss_res

    # Outside-model texture (../outside.png): rejected without --allow-missing-dependencies, succeeds WITH it!
    cli("export-pma", out_tex_pmm, 932, sdir / "outtex_fail.pma", error="missing or outside-model")
    assert not (sdir / "outtex_fail.pma").exists()
    outtex_ok_pma = sdir / "outtex_ok.pma"
    outtex_res = cli("export-pma", out_tex_pmm, 932, outtex_ok_pma, "--allow-missing-dependencies", "--verify")
    assert outtex_res["verified"] is True and outtex_res["allowMissingDependencies"] is True
    assert outtex_res["skippedTextureCount"] == 1
    assert outtex_res["skippedTextures"] == [dict(model=0, slot=0, reason="outside-model")], outtex_res

    # Verify ALL original input files (and existing sentinel) stayed byte-identical!
    assert snapshot_hashes(watched) == hashes_before
    passed("Suite 6: negative matrix (overwrite, extension, PMM 0001, .x, bg transform, opts, missing & outside textures)")


# =====================================================================
# SUITE 7: Pmm/pmm-to-pma.ps1 End-to-End Test
# =====================================================================
def test_suite_7_powershell_wrapper():
    sdir = out / "s7_ps1"
    proj = sdir / "proj"
    vault = sdir / "canary_ps1_vault"
    proj.mkdir(parents=True)
    vault.mkdir()

    white = bitmap((255, 255, 255))
    (vault / "white.bmp").write_bytes(white)
    ext_hero = vault / "canary_ps1_hero.pmx"
    ext_room = vault / "canary_ps1_room.pmx"
    ext_hero.write_bytes(make_humanoid_pmx("CanaryPs1Hero"))
    ext_room.write_bytes(make_indoor_room_pmx("CanaryPs1Room"))

    pmm_path = proj / "ps1_scene.pmm"
    pmm_path.write_bytes(build_pmm_v2([
        dict(index=0, name="CanaryPs1Hero", pmx_path="absent/canary_ps1_hero.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18]),
        dict(index=1, name="CanaryPs1Room", pmx_path="absent/canary_ps1_room.pmx", bone_names=["room_root"]),
    ]))
    recs = {a["index"]: a["record"] for a in cli("assets", pmm_path, 932)["actors"]}
    cmap = save_json(proj / "canary_ps1_manifest.json", dict(actors=[
        dict(actor=0, record=recs[0], file=str(ext_hero)),
        dict(actor=1, record=recs[1], file=str(ext_room)),
    ]))
    canaries = (
        b"canary_ps1_vault", b"canary_ps1_hero", b"canary_ps1_room",
        b"canary_ps1_manifest", b"CanaryPs1Hero", b"CanaryPs1Room",
    )

    # 1. -ClassifyOnly
    p_cls = subprocess.run(
        [
            "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(PS1_SCRIPT),
            str(pmm_path), "-PmmDll", str(dll), "-PmxMap", str(cmap), "-ClassifyOnly",
        ],
        capture_output=True,
    )
    assert p_cls.returncode == 0, (p_cls.returncode, p_cls.stdout[:500], p_cls.stderr[:500])
    assert not p_cls.stderr, p_cls.stderr[:400]
    check_no_leak(p_cls.stdout + p_cls.stderr, "ps1 -ClassifyOnly", canaries)
    out_text = p_cls.stdout.decode("utf-8", errors="replace")
    assert "=== PMA Classification (pmm, CP932) ===" in out_text, out_text
    assert "canExport=True" in out_text and "Character" in out_text and "Environment" in out_text, out_text
    assert not (proj / "ps1_scene.pma").exists()

    # 2. Full export via -PmxMap with default -Verify enabled!
    ps1_pma = proj / "ps1_exported.pma"
    p_exp = subprocess.run(
        [
            "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(PS1_SCRIPT),
            str(pmm_path), str(ps1_pma),
            "-PmmDll", str(dll), "-PmxMap", str(cmap),
            "-Style", "star-rail", "-Physics", "BepuMmd", "-Role", "1=Environment:indoor",
        ],
        capture_output=True,
    )
    assert p_exp.returncode == 0, (p_exp.returncode, p_exp.stdout[:500], p_exp.stderr[:500])
    assert not p_exp.stderr, p_exp.stderr[:400]
    check_no_leak(p_exp.stdout + p_exp.stderr, "ps1 export -PmxMap", canaries)
    exp_text = p_exp.stdout.decode("utf-8", errors="replace")
    assert "=== PMA Classification (pmm, CP932) ===" in exp_text, exp_text
    assert "=== PMA Export Summary ===" in exp_text, exp_text
    assert "Verified        : True" in exp_text and "Style           : star-rail" in exp_text, exp_text
    assert ps1_pma.is_file()
    ps1_pkg = inspect_pma(ps1_pma)
    assert ps1_pkg["styles_ext"]["defaultStyle"] == "star-rail"
    assert ps1_pkg["scene"]["settings"]["physics"]["backend"] == PHYSICS_ENUM["BepuMmd"]

    # 3. Export .ydlp via -Pmx compact array ("actor=record=file.pmx") with default -Verify
    scope = save_json(proj / "scope.json", dict(actor=0, start=0, end=31, tracks=["m0/b0"], locks=[]))
    book = proj / "ps1_scene.ydlp"
    cli("--pmx-map", cmap, "import", pmm_path, 932, scope, book)
    ps1_ydlp_pma = proj / "ps1_ydlp.pma"
    ps_cmd = (
        f"& '{PS1_SCRIPT}' '{book}' '{ps1_ydlp_pma}' -PmmDll '{dll}' "
        f"-Pmx @('0={recs[0]}={ext_hero}', '1={recs[1]}={ext_room}')"
    )
    p_ydlp = subprocess.run(
        ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", ps_cmd],
        capture_output=True,
    )
    assert p_ydlp.returncode == 0, (p_ydlp.returncode, p_ydlp.stdout[:500], p_ydlp.stderr[:500])
    assert not p_ydlp.stderr, p_ydlp.stderr[:400]
    check_no_leak(p_ydlp.stdout + p_ydlp.stderr, "ps1 ydlp export -Pmx", canaries)
    assert ps1_ydlp_pma.is_file()
    inspect_pma(ps1_ydlp_pma)
    passed("Suite 7: Pmm/pmm-to-pma.ps1 (-ClassifyOnly, default -Verify with -PmxMap and -Pmx, zero canary leaks)")


# =====================================================================
# SUITE 8: Round-1 Critic + Challenger Regression Suite (All 10 Findings)
# =====================================================================
def test_suite_8_round1_regressions():
    sdir = out / "s8_round1"
    sdir.mkdir()
    white = bitmap((255, 255, 255))

    # --- R1.1 (BUG-1): 15B, 16B, 20B, 21B bone AND morph names in CP932 + UTF-8 trailer round-trip ---
    r1_dir = sdir / "r1_long_names"
    r1_dir.mkdir()
    (r1_dir / "white.bmp").write_bytes(white)
    long_bones = [
        "B15_01234567890",        # 15B
        "B16_012345678901",       # 16B
        "B20_0123456789012345",   # 20B
        "B21_01234567890123456",  # 21B
        "長いボーン名称二十一",     # 20B CP932
    ]
    long_morphs = [
        "M15_01234567890",        # 15B
        "M16_012345678901",       # 16B
        "M20_0123456789012345",   # 20B
        "M21_01234567890123456",  # 21B
        "長いモーフ名称二十一",     # 20B CP932
    ]
    assert [len(b.encode("cp932")) for b in long_bones] == [15, 16, 20, 21, 20]
    assert [len(m.encode("cp932")) for m in long_morphs] == [15, 16, 20, 21, 20]

    verts_r1, faces_r1 = box_geometry(-1.0, 1.0, 0.0, 3.0, -1.0, 1.0, bone_idx=0)
    bones_r1 = [
        (bn, f"en_{i}", (0.0, float(i), 0.0), -1 if i == 0 else i - 1, 0, 0x1E, b"")
        for i, bn in enumerate(long_bones)
    ]
    morphs_r1 = [(mn, 3, 1, [(0, 0.0, 0.1 * (i + 1), 0.0)]) for i, mn in enumerate(long_morphs)]
    (r1_dir / "long_names.pmx").write_bytes(build_pmx(
        name="LongTrackRig", vertices=verts_r1, faces=faces_r1, bones=bones_r1, morphs=morphs_r1,
    ))
    r1_pmm = r1_dir / "long_names.pmm"
    r1_pmm.write_bytes(build_pmm_v2([
        dict(
            index=0, name="LongTrackRig", pmx_path="long_names.pmx",
            bone_names=long_bones, morph_names=long_morphs,
            bone_tracks={
                i: [(0, ZERO_V, IDENTITY_Q), (10, (0.25 * (i + 1), 0.0, 0.0), IDENTITY_Q)]
                for i in range(len(long_bones))
            },
            morph_tracks={
                i: [(0, 0.0), (10, 0.15 * (i + 1))]
                for i in range(len(long_morphs))
            },
        ),
    ], code_page=932, last_frame=15))

    r1_pma = r1_dir / "long_names.pma"
    r1_exp = cli("export-pma", r1_pmm, 932, r1_pma, "--verify")
    assert r1_exp["verified"] is True and r1_exp["actorCount"] == 1
    r1_pkg = inspect_pma(r1_pma)
    r1_id0 = r1_pkg["id_by_pmm"][0]
    r1_vmd_raw = r1_pkg["files"][r1_pkg["motion_by_id"][r1_id0]["assetPath"]]
    # Verify UTF-8 extended name trailer preserves every >15-byte bone and morph name verbatim!
    for expected_long in (long_bones[1:] + long_morphs[1:]):
        assert expected_long.encode("utf-8") in r1_vmd_raw, (expected_long, r1_vmd_raw[-300:])

    # --- R1.2 (BUG-2): Compact non-humanoid props (standalone + OP) & stage with Panel 1-3 morphs + morph animation ---
    r2_dir = sdir / "r2_morph_props"
    (r2_dir / "neutral").mkdir(parents=True)
    (r2_dir / "neutral" / "white.bmp").write_bytes(white)

    p123_morphs = [
        ("m_brow_1", 1, 1, [(0, 0.0, 0.05, 0.0)]),
        ("m_brow_2", 1, 1, [(1, 0.0, 0.05, 0.0)]),
        ("m_eye_1", 2, 1, [(2, 0.0, 0.05, 0.0)]),
        ("m_eye_2", 2, 1, [(3, 0.0, 0.05, 0.0)]),
        ("m_lip_1", 3, 1, [(4, 0.0, 0.05, 0.0)]),
        ("m_lip_2", 3, 1, [(5, 0.0, 0.05, 0.0)]),
    ]
    p123_names = [m[0] for m in p123_morphs]
    p123_tracks = {i: [(0, 0.0), (5, 0.5), (10, 1.0)] for i in range(len(p123_morphs))}

    # Standalone 2-bone compact prop with 6 Panel 1-3 vertex morphs
    vp_s, fp_s = box_geometry(-1.0, 1.0, 0.0, 3.0, -1.0, 1.0, bone_idx=0)
    (r2_dir / "neutral" / "standalone_prop.pmx").write_bytes(build_pmx(
        name="StandaloneProp", vertices=vp_s, faces=fp_s,
        bones=[("prop_root", "root", ZERO_V, -1, 0, 0x1E, b""), ("prop_lid", "lid", (0.0, 2.0, 0.0), 0, 0, 0x1A, b"")],
        morphs=p123_morphs,
    ))
    # Humanoid host
    (r2_dir / "neutral" / "host.pmx").write_bytes(make_humanoid_pmx("MorphHost"))
    # OP-mounted compact prop with 6 Panel 1-3 vertex morphs
    (r2_dir / "neutral" / "op_prop.pmx").write_bytes(build_pmx(
        name="OpProp", vertices=vp_s, faces=fp_s,
        bones=[("op_root", "root", ZERO_V, -1, 0, 0x1E, b"")],
        morphs=p123_morphs,
    ))
    # Enclosing stage with 6 Panel 1-3 vertex morphs
    vr_s, fr_s = box_geometry(-25.0, 25.0, 0.0, 24.0, -25.0, 25.0, bone_idx=0, inward=True)
    (r2_dir / "neutral" / "morph_stage.pmx").write_bytes(build_pmx(
        name="MorphStage", vertices=vr_s, faces=fr_s,
        bones=[("room_root", "root", ZERO_V, -1, 0, 0x1E, b"")],
        morphs=p123_morphs,
    ))

    r2_pmm = r2_dir / "morph_props.pmm"
    r2_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="StandaloneProp", pmx_path="neutral/standalone_prop.pmx",
             bone_names=["prop_root", "prop_lid"], morph_names=p123_names, morph_tracks=p123_tracks),
        dict(index=1, name="MorphHost", pmx_path="neutral/host.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18]),
        dict(index=2, name="OpProp", pmx_path="neutral/op_prop.pmx",
             bone_names=["op_root"], morph_names=p123_names, morph_tracks=p123_tracks,
             op_subjects=[-1], op_states=[(0, 0, 1, 10)], model_keyframes=[(0, True, [], [(1, 10)])]),
        dict(index=3, name="MorphStage", pmx_path="neutral/morph_stage.pmx",
             bone_names=["room_root"], morph_names=p123_names, morph_tracks=p123_tracks),
    ]))
    r2_cls = cli("pma-classify", r2_pmm, 932)
    r2_by = {a["index"]: a for a in r2_cls["actors"]}
    assert r2_by[0]["role"] == "Prop", r2_by[0]
    assert r2_by[1]["role"] == "Character", r2_by[1]
    assert r2_by[2]["role"] == "Prop", r2_by[2]
    assert r2_by[3]["role"] == "Environment", r2_by[3]

    # --- R1.3 (Critic P1 #5 / BUG-3): 45-morph 22-layer Diamond Group-morph DAG + cyclic Group morphs (< 2s) ---
    r3_dir = sdir / "r3_diamond_dag"
    r3_dir.mkdir()
    (r3_dir / "white.bmp").write_bytes(white)
    dag_morphs = [("leaf_pos", 3, 1, [(0, 0.0, 0.1, 0.0)])]  # index 0
    # 22 layers x 2 group morphs = 44 group morphs (indices 1..44 -> total 45 DAG morphs, 2^22 paths!)
    for layer in range(22):
        prev = [0] if layer == 0 else [1 + 2 * (layer - 1), 2 + 2 * (layer - 1)]
        for side in (0, 1):
            dag_morphs.append((f"dag_L{layer}_{side}", 3, 0, [(idx, 0.5) for idx in prev]))
    # Plus cyclic pair (45 <-> 46) and self-cycle (47 -> 47)
    dag_morphs.append(("cyc_a", 2, 0, [(46, 1.0)]))
    dag_morphs.append(("cyc_b", 2, 0, [(45, 1.0)]))
    dag_morphs.append(("cyc_self", 1, 0, [(47, 1.0)]))
    assert len(dag_morphs) == 48
    (r3_dir / "dag.pmx").write_bytes(build_pmx(
        name="DiamondDag", vertices=vp_s, faces=fp_s,
        bones=list(HUMANOID_BONE_SPECS), morphs=dag_morphs,
    ))
    r3_pmm = r3_dir / "dag.pmm"
    r3_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="DiamondDag", pmx_path="dag.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=[m[0] for m in dag_morphs], constraint_bones=[17, 18]),
    ]))
    t0 = time.perf_counter()
    r3_cls = cli("pma-classify", r3_pmm, 932)
    elapsed = time.perf_counter() - t0
    assert elapsed < 2.0, f"diamond DAG classification took {elapsed:.3f}s (>= 2.0s)"
    assert r3_cls["actors"][0]["role"] == "Character", r3_cls["actors"][0]

    # --- R1.4 (BUG-8): 0-vertex PMX & cyclic bone hierarchy preflight parity ---
    r4_dir = sdir / "r4_preflight_parity"
    r4_dir.mkdir()
    (r4_dir / "white.bmp").write_bytes(white)
    (r4_dir / "zero_verts.pmx").write_bytes(build_pmx(
        name="ZeroVerts", vertices=[], faces=[], textures=(),
        materials=[("empty", (0.5, 0.5, 0.5), 0x0D, -1, 0)],
        bones=[("root", "root", ZERO_V, -1, 0, 0x1E, b"")],
    ))
    zero_pmm = r4_dir / "zero_verts.pmm"
    zero_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="ZeroVerts", pmx_path="zero_verts.pmx", bone_names=["root"]),
    ]))
    z_cls = cli("pma-classify", zero_pmm, 932)
    assert z_cls["canExport"] is False and len(z_cls["issues"]) > 0, z_cls
    cli("export-pma", zero_pmm, 932, r4_dir / "zero_verts.pma", error="invalid")
    assert not (r4_dir / "zero_verts.pma").exists()

    (r4_dir / "cyclic_bones.pmx").write_bytes(build_pmx(
        name="CyclicBones", vertices=vp_s, faces=fp_s,
        bones=[
            ("b0", "b0", ZERO_V, 1, 0, 0x1E, b""),
            ("b1", "b1", (0.0, 1.0, 0.0), 0, 0, 0x1E, b""),
        ],
    ))
    cyc_pmm = r4_dir / "cyclic_bones.pmm"
    cyc_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="CyclicBones", pmx_path="cyclic_bones.pmx", bone_names=["b0", "b1"]),
    ]))
    c_cls = cli("pma-classify", cyc_pmm, 932)
    assert c_cls["canExport"] is False and len(c_cls["issues"]) > 0, c_cls
    cyc_err = cli("export-pma", cyc_pmm, 932, r4_dir / "cyclic_bones.pma",
                  error="actor 0 PMX skeleton or animation binding is invalid")
    assert not re.search(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-", cyc_err["error"]), cyc_err
    assert not (r4_dir / "cyclic_bones.pma").exists()

    # --- R1.5 (Critic P2 #1/#3 / BUG-8): Extreme finite coords (±3e38f) & extreme fps = 1e30f ---
    r5_dir = sdir / "r5_extremes"
    r5_dir.mkdir()
    (r5_dir / "white.bmp").write_bytes(white)
    (r5_dir / "extreme_coords.pmx").write_bytes(make_box_pmx(
        "ExtremeCoords", (-3.0e38, 3.0e38, -3.0e38, 3.0e38, -3.0e38, 3.0e38),
    ))
    ext_coord_pmm = r5_dir / "extreme_coords.pmm"
    ext_coord_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="ExtremeCoords", pmx_path="extreme_coords.pmx", bone_names=["root"]),
    ]))
    p_extc = subprocess.run(["dotnet", str(dll), "pma-classify", str(ext_coord_pmm), "932"], capture_output=True)
    assert p_extc.returncode == 0 and not p_extc.stderr, (p_extc.returncode, p_extc.stderr[:400])
    assert b"Infinity" not in p_extc.stdout and b"NaN" not in p_extc.stdout, p_extc.stdout[:500]

    def reject_nonfinite(tok: str):
        raise AssertionError(f"non-finite JSON constant: {tok}")

    ext_coord_json = json.loads(p_extc.stdout.decode("utf-8"), parse_constant=reject_nonfinite)
    for sc in ext_coord_json["actors"][0]["scores"].values():
        assert math.isfinite(sc), ext_coord_json

    (r5_dir / "ok_prop.pmx").write_bytes(make_compact_prop_pmx("OkProp"))
    huge_fps_pmm = r5_dir / "huge_fps.pmm"
    huge_fps_pmm.write_bytes(build_pmm_v2(
        [dict(index=0, name="OkProp", pmx_path="ok_prop.pmx", bone_names=["prop_root"])],
        fps=1.0e30,
    ))
    fps_cls = cli("pma-classify", huge_fps_pmm, 932)
    assert fps_cls["canExport"] is False and len(fps_cls["issues"]) > 0, fps_cls
    p_fps = subprocess.run(
        ["dotnet", str(dll), "export-pma", str(huge_fps_pmm), "932", str(r5_dir / "huge_fps.pma")],
        capture_output=True,
    )
    assert p_fps.returncode == 1 and not p_fps.stdout, (p_fps.returncode, p_fps.stdout[:200], p_fps.stderr[:400])
    assert b"OverflowException" not in p_fps.stderr and b"System." not in p_fps.stderr, p_fps.stderr[:400]
    fps_err = json.loads(p_fps.stderr)
    assert "frame rate" in fps_err["error"].lower(), fps_err
    assert not (r5_dir / "huge_fps.pma").exists()

    # --- R1.6 (Critic P1 #3 / BUG-4): Non-contiguous actor indices (7, 19) with reversed DrawOrderIndex (1, 0) ---
    r6_dir = sdir / "r6_draworder_skipped"
    r6_dir.mkdir()
    (r6_dir / "white.bmp").write_bytes(white)
    (r6_dir / "a7.pmx").write_bytes(make_compact_prop_pmx("ActorSeven", textures=("white.bmp",)))
    (r6_dir / "a19.pmx").write_bytes(make_compact_prop_pmx("ActorNineteen", textures=("missing_19.png",)))
    r6_pmm = r6_dir / "reversed_order.pmm"
    r6_pmm.write_bytes(build_pmm_v2([
        dict(index=7, name="ActorSeven", pmx_path="a7.pmx", bone_names=["prop_root"], draw_order=1),
        dict(index=19, name="ActorNineteen", pmx_path="a19.pmx", bone_names=["prop_root"], draw_order=0),
    ]))
    r6_pma = r6_dir / "reversed_order.pma"
    r6_exp = cli("export-pma", r6_pmm, 932, r6_pma, "--allow-missing-dependencies", "--verify")
    assert r6_exp["verified"] is True and r6_exp["skippedTextureCount"] == 1
    assert r6_exp["skippedTextures"] == [dict(model=19, slot=0, reason="missing")], r6_exp["skippedTextures"]

    # Render overrides use PMM actor IDs even after serialization in draw order.
    overrides = dict(frames=[0], width=128, height=128, physicsMode="off", allowMissingDependencies=True,
                     modelStyles={"19": "star-rail"}, roles={"7": "prop"})
    cli("render-frames", r6_pma, save_json(r6_dir / "overrides.json", overrides), r6_dir / "frames")
    overrides["roles"] = {"0": "prop"}
    cli("render-frames", r6_pma, save_json(r6_dir / "unknown.json", overrides),
        r6_dir / "unknown", error="unknown actor 0")
    assert not (r6_dir / "unknown").exists()

    # --- R1.7 (Critic P0 #1): External PMX non-texture exfiltration guard (secret.txt) ---
    r7_dir = sdir / "r7_exfil_guard"
    r7_proj = r7_dir / "proj"
    r7_vault = r7_dir / "canary_exfil_vault"
    r7_proj.mkdir(parents=True)
    r7_vault.mkdir()
    (r7_vault / "secret.txt").write_bytes(b"TOP_SECRET_EXFIL_PAYLOAD_DO_NOT_COPY")
    exfil_pmx = r7_vault / "exfil_actor.pmx"
    exfil_pmx.write_bytes(make_compact_prop_pmx("ExfilProp", textures=("secret.txt",)))
    r7_pmm = r7_proj / "exfil.pmm"
    r7_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="ExfilProp", pmx_path="absent/exfil.pmx", bone_names=["prop_root"]),
    ]))
    r7_recs = {a["index"]: a["record"] for a in cli("assets", r7_pmm, 932)["actors"]}
    r7_map = save_json(r7_proj / "canary_exfil_map.json", dict(actors=[
        dict(actor=0, record=r7_recs[0], file=str(exfil_pmx)),
    ]))
    r7_canaries = (b"canary_exfil_vault", b"canary_exfil_map", b"secret.txt", b"TOP_SECRET_EXFIL_PAYLOAD")
    cli("--pmx-map", r7_map, "export-pma", r7_pmm, 932, r7_proj / "blocked1.pma",
        error="unsafe external texture", canaries=r7_canaries)
    cli("--pmx-map", r7_map, "export-pma", r7_pmm, 932, r7_proj / "blocked2.pma",
        "--allow-missing-dependencies", error="unsafe external texture", canaries=r7_canaries)
    assert not (r7_proj / "blocked1.pma").exists() and not (r7_proj / "blocked2.pma").exists()

    # --- R1.8 (Critic P0 #2 / BUG-6): Zero path canary leaks WITHOUT --pmx/--pmx-map ---
    r8_canary_dir = sdir / "canary_noleak_local_folder"
    r8_canary_dir.mkdir()
    r8_missing_pmm = r8_canary_dir / "canary_missing_local_scene.pmm"
    r8_canaries = (b"canary_noleak_local_folder", b"canary_missing_local_scene")
    cli("pma-classify", r8_missing_pmm, 932, error="not found or inaccessible", canaries=r8_canaries)
    cli("export-pma", r8_missing_pmm, 932, r8_canary_dir / "out.pma", error="not found or inaccessible", canaries=r8_canaries)
    report_cli("pma-classify", r8_missing_pmm, 932, fail="open", code="ioFailure", command="pma-classify", canaries=r8_canaries)
    report_cli("export-pma", r8_missing_pmm, 932, r8_canary_dir / "out.pma", fail="open", code="ioFailure", command="export-pma", canaries=r8_canaries)
    p_r8_ps1 = subprocess.run(
        [
            "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(PS1_SCRIPT),
            str(r8_missing_pmm), "-PmmDll", str(dll), "-ClassifyOnly",
        ],
        capture_output=True,
    )
    assert p_r8_ps1.returncode != 0, (p_r8_ps1.returncode, p_r8_ps1.stdout[:300])
    check_no_leak(p_r8_ps1.stdout + p_r8_ps1.stderr, "ps1 missing local pmm", r8_canaries)

    # --- R1.9 (BUG-7): --report-v1 with --pmx / --pmx-map on .ydlp too (exact command, stage=save, arg=6/8) ---
    r9_dir = sdir / "r9_report_ydlp"
    r9_proj = r9_dir / "proj"
    r9_vault = r9_dir / "vault"
    r9_escape = r9_dir / "escape"
    r9_proj.mkdir(parents=True)
    r9_vault.mkdir()
    r9_escape.mkdir()
    (r9_vault / "white.bmp").write_bytes(white)
    r9_pmx = r9_vault / "r9_prop.pmx"
    r9_pmx.write_bytes(make_compact_prop_pmx("R9Prop"))
    r9_pmm = r9_proj / "r9.pmm"
    r9_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="R9Prop", pmx_path="absent/r9.pmx", bone_names=["prop_root"]),
    ]))
    r9_recs = {a["index"]: a["record"] for a in cli("assets", r9_pmm, 932)["actors"]}
    r9_map = save_json(r9_proj / "r9_map.json", dict(actors=[dict(actor=0, record=r9_recs[0], file=str(r9_pmx))]))
    r9_scope = save_json(r9_proj / "scope.json", dict(actor=0, start=0, end=31, tracks=["m0/b0"], locks=[]))
    r9_book = r9_proj / "r9.ydlp"
    cli("--pmx-map", r9_map, "import", r9_pmm, 932, r9_scope, r9_book)
    # 1:--report-v1 2:--pmx-map 3:map 4:export-pma 5:r9.ydlp 6:out -> arg=6
    report_cli("--pmx-map", r9_map, "export-pma", r9_book, r9_proj / "bad.zip",
               fail="save", code="rejected", arg=6, command="export-pma")
    report_cli("--pmx-map", r9_map, "export-pma", r9_book, r9_escape / "out.pma",
               fail="save", code="rejected", arg=6, command="export-pma")
    # 1:--report-v1 2:--pmx 3:0 4:rec 5:file 6:export-pma 7:r9.ydlp 8:out -> arg=8
    r9_pmx_prefix = ["--pmx", "0", r9_recs[0], str(r9_pmx)]
    report_cli(*r9_pmx_prefix, "export-pma", r9_book, r9_proj / "bad.zip",
               fail="save", code="rejected", arg=8, command="export-pma")
    report_cli(*r9_pmx_prefix, "export-pma", r9_book, r9_escape / "out.pma",
               fail="save", code="rejected", arg=8, command="export-pma")

    # --- R1.10 (Critic P1 #4 / BUG-5): pmm-to-pma.ps1 after Set-Location with relative paths & omitted -OutputPath ---
    r10_dir = sdir / "r10_ps1_rel"
    r10_proj = r10_dir / "nested_proj"
    r10_vault = r10_dir / "canary_rel_vault"
    r10_proj.mkdir(parents=True)
    r10_vault.mkdir()
    (r10_vault / "white.bmp").write_bytes(white)
    r10_pmx = r10_vault / "canary_rel_hero.pmx"
    r10_pmx.write_bytes(make_humanoid_pmx("CanaryRelHero"))
    r10_pmm = r10_proj / "rel.pmm"
    r10_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="CanaryRelHero", pmx_path="absent/rel_hero.pmx",
             bone_names=HUMANOID_BONE_NAMES, morph_names=HUMANOID_MORPH_NAMES, constraint_bones=[17, 18]),
    ]))
    r10_recs = {a["index"]: a["record"] for a in cli("assets", r10_pmm, 932)["actors"]}
    save_json(r10_proj / "pmx-map.json", dict(actors=[
        dict(actor=0, record=r10_recs[0], file=str(r10_pmx)),
    ]))
    r10_canaries = (b"canary_rel_vault", b"canary_rel_hero", b"CanaryRelHero")
    # Run from a DIFFERENT initial cwd (r10_dir), Set-Location into nested_proj, pass relative .\rel.pmm and .\pmx-map.json with NO -OutputPath!
    ps_rel_cmd = f"Set-Location '{r10_proj}'; & '{PS1_SCRIPT}' '.\\rel.pmm' -PmxMap '.\\pmx-map.json' -PmmDll '{dll}'"
    p_rel = subprocess.run(
        ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", ps_rel_cmd],
        cwd=str(r10_dir),
        capture_output=True,
    )
    assert p_rel.returncode == 0, (p_rel.returncode, p_rel.stdout[:500], p_rel.stderr[:500])
    assert not p_rel.stderr, p_rel.stderr[:400]
    check_no_leak(p_rel.stdout + p_rel.stderr, "ps1 relative Set-Location", r10_canaries)
    expected_pma = r10_proj / "rel.pma"
    assert expected_pma.is_file() and not (r10_dir / "rel.pma").exists(), (expected_pma, list(r10_dir.iterdir()))
    inspect_pma(expected_pma)

    passed("Suite 8: Round-1 Critic+Challenger regressions (all 10 findings verified)")


# =====================================================================
# SUITE 9: Round-2 Challenger Regressions (BUG R2-1, BUG R2-2, [P2] -Role "")
# =====================================================================
def test_suite_9_round2_regressions():
    sdir = out / "s9_round2"
    sdir.mkdir()
    white = bitmap((255, 255, 255))
    guid_re = re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")

    # --- R2.1 (BUG R2-1): .ydlp missing template .pmm & missing local/external texture/PMX/audio ---
    # 1a: Local .ydlp with canary subdirs/files
    lproj = sdir / "r21_local_proj"
    (lproj / "canary_model_sub").mkdir(parents=True)
    (lproj / "canary_audio_sub").mkdir()
    l_tex = lproj / "canary_model_sub" / "canary_local_tex.bmp"
    l_pmx = lproj / "canary_model_sub" / "canary_local_actor.pmx"
    l_wav = lproj / "canary_audio_sub" / "canary_local_bgm.wav"
    l_tex.write_bytes(white)
    l_pmx.write_bytes(make_compact_prop_pmx("CanaryR2Local", textures=("canary_local_tex.bmp",)))
    write_pcm_wav(l_wav)

    l_pmm = lproj / "canary_local_template.pmm"
    l_pmm.write_bytes(build_pmm_v2(
        [dict(index=0, name="CanaryR2Local", pmx_path="canary_model_sub/canary_local_actor.pmx", bone_names=["prop_root"])],
        audio_path="canary_audio_sub/canary_local_bgm.wav",
        audio_enabled=True,
    ))
    l_scope = save_json(lproj / "scope.json", dict(actor=0, start=0, end=31, tracks=["m0/b0"], locks=[]))
    l_book = lproj / "local_project.ydlp"
    cli("import", l_pmm, 932, l_scope, l_book)

    l_canaries = (
        b"canary_model_sub", b"canary_audio_sub", b"canary_local_tex",
        b"canary_local_actor", b"canary_local_bgm", b"canary_local_template",
        b"CanaryR2Local",
    )

    def assert_missing_dep_leaks_zero(book_path: Path, target_file: Path, expected_err: str,
                                      prefix: tuple[str, ...] = (), ps1_extra: list[str] = (),
                                      canaries: tuple[bytes, ...] = ()):
        backup = target_file.read_bytes()
        target_file.unlink()
        try:
            out_pma = book_path.parent / "blocked_r21.pma"
            cli(*prefix, "pma-classify", book_path, error=expected_err, canaries=canaries)
            cli(*prefix, "export-pma", book_path, out_pma, error=expected_err, canaries=canaries)
            report_cli(*prefix, "pma-classify", book_path,
                       fail="open", code="rejected", command="pma-classify", canaries=canaries)
            report_cli(*prefix, "export-pma", book_path, out_pma,
                       fail="open", code="rejected", command="export-pma", canaries=canaries)
            p_ps1 = subprocess.run(
                [
                    "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(PS1_SCRIPT),
                    str(book_path), "-PmmDll", str(dll), *ps1_extra, "-ClassifyOnly",
                ],
                capture_output=True,
            )
            assert p_ps1.returncode != 0, (target_file.name, p_ps1.returncode, p_ps1.stdout[:300])
            check_no_leak(p_ps1.stdout + p_ps1.stderr, ("r21 ps1", target_file.name), canaries)
            assert not out_pma.exists()
        finally:
            target_file.write_bytes(backup)

    # Test missing template .pmm, missing texture, missing PMX, missing audio on local .ydlp
    assert_missing_dep_leaks_zero(l_book, l_pmm, "missing template PMM referenced by project", canaries=l_canaries)
    assert_missing_dep_leaks_zero(l_book, l_tex, "missing project dependency file", canaries=l_canaries)
    assert_missing_dep_leaks_zero(l_book, l_pmx, "missing project dependency file", canaries=l_canaries)
    assert_missing_dep_leaks_zero(l_book, l_wav, "missing project dependency file", canaries=l_canaries)

    # 1b: External --pmx-map .ydlp missing template .pmm, missing audio, missing external texture
    eproj = sdir / "r21_ext_proj"
    evault = sdir / "canary_r21_vault"
    eproj.mkdir()
    evault.mkdir()
    e_tex = evault / "canary_ext_tex.bmp"
    e_pmx = evault / "canary_ext_actor.pmx"
    e_tex.write_bytes(white)
    e_pmx.write_bytes(make_compact_prop_pmx("CanaryR2Ext", textures=("canary_ext_tex.bmp",)))
    e_wav = eproj / "canary_ext_bgm.wav"
    write_pcm_wav(e_wav)
    e_pmm = eproj / "canary_ext_template.pmm"
    e_pmm.write_bytes(build_pmm_v2(
        [dict(index=0, name="CanaryR2Ext", pmx_path="absent/canary_ext_actor.pmx", bone_names=["prop_root"])],
        audio_path="canary_ext_bgm.wav",
        audio_enabled=True,
    ))
    e_recs = {a["index"]: a["record"] for a in cli("assets", e_pmm, 932)["actors"]}
    e_map = save_json(eproj / "canary_r21_map.json", dict(actors=[
        dict(actor=0, record=e_recs[0], file=str(e_pmx)),
    ]))
    e_scope = save_json(eproj / "scope.json", dict(actor=0, start=0, end=31, tracks=["m0/b0"], locks=[]))
    e_book = eproj / "ext_project.ydlp"
    cli("--pmx-map", e_map, "import", e_pmm, 932, e_scope, e_book)

    e_canaries = (
        b"canary_r21_vault", b"canary_ext_tex", b"canary_ext_actor",
        b"canary_ext_bgm", b"canary_ext_template", b"canary_r21_map", b"CanaryR2Ext",
    )
    e_prefix = ("--pmx-map", str(e_map))
    e_ps1 = ["-PmxMap", str(e_map)]
    assert_missing_dep_leaks_zero(e_book, e_pmm, "missing template PMM referenced by project", e_prefix, e_ps1, e_canaries)
    assert_missing_dep_leaks_zero(e_book, e_wav, "missing project dependency file", e_prefix, e_ps1, e_canaries)
    assert_missing_dep_leaks_zero(e_book, e_tex, "missing project dependency file", e_prefix, e_ps1, e_canaries)

    # --- R2.2 (BUG R2-2): pma-classify preflight parity & SceneActorAnimationException wrapping ---
    r22 = sdir / "r22_preflight"
    r22.mkdir()
    (r22 / "white.bmp").write_bytes(white)
    ok_prop = r22 / "ok_prop.pmx"
    ok_prop.write_bytes(make_compact_prop_pmx("OkProp"))

    def assert_preflight_parity(pmm_file: Path, expected_issue_sub: str, expected_export_err: str | None = None,
                                prefix: tuple[str, ...] = (), canaries: tuple[bytes, ...] = ()):
        c = cli(*prefix, "pma-classify", pmm_file, 932, canaries=canaries)
        assert c["canExport"] is False and len(c["issues"]) > 0, (pmm_file.name, c)
        assert any(expected_issue_sub.lower() in iss.lower() for iss in c["issues"]), (pmm_file.name, expected_issue_sub, c["issues"])
        out_pma = pmm_file.with_suffix(".pma")
        p = subprocess.run(["dotnet", str(dll), *prefix, "export-pma", str(pmm_file), "932", str(out_pma)], capture_output=True)
        check_no_leak(p.stdout + p.stderr, ("r22 export-pma", pmm_file.name), canaries)
        assert p.returncode == 1 and not p.stdout, (pmm_file.name, p.returncode, p.stdout[:200], p.stderr[:400])
        err_payload = json.loads(p.stderr)
        err_msg = err_payload["error"]
        assert "external binding or command failed" not in err_msg, (pmm_file.name, err_payload)
        assert not guid_re.search(err_msg), (pmm_file.name, err_payload)
        if expected_export_err is not None:
            assert expected_export_err in err_msg, (pmm_file.name, expected_export_err, err_payload)
        assert not out_pma.exists()
        return err_msg

    # (a) fps = 1e-35f
    pmm_tiny_fps = r22 / "tiny_fps.pmm"
    pmm_tiny_fps.write_bytes(build_pmm_v2(
        [dict(index=0, name="OkProp", pmx_path="ok_prop.pmx", bone_names=["prop_root"])],
        fps=1.0e-35,
    ))
    assert_preflight_parity(pmm_tiny_fps, "frame rate", "frame rate")

    # (b) CurrentFrame = -1
    pmm_neg_frame = r22 / "neg_frame.pmm"
    pmm_neg_frame.write_bytes(build_pmm_v2(
        [dict(index=0, name="OkProp", pmx_path="ok_prop.pmx", bone_names=["prop_root"])],
        current_frame=-1,
    ))
    assert_preflight_parity(pmm_neg_frame, "current frame", "current frame")

    # (c) OutputWidth = 0
    pmm_zero_w = r22 / "zero_width.pmm"
    pmm_zero_w.write_bytes(build_pmm_v2(
        [dict(index=0, name="OkProp", pmx_path="ok_prop.pmx", bone_names=["prop_root"])],
        width=0, height=600,
    ))
    assert_preflight_parity(pmm_zero_w, "dimensions")

    # (d) Blank / whitespace-only bone name
    vp_r2, fp_r2 = box_geometry(-1.0, 1.0, 0.0, 3.0, -1.0, 1.0, bone_idx=0)
    (r22 / "blank_bone.pmx").write_bytes(build_pmx(
        name="BlankBone", vertices=vp_r2, faces=fp_r2,
        bones=[("   ", "", ZERO_V, -1, 0, 0x1E, b"")],
    ))
    pmm_blank_bone = r22 / "blank_bone.pmm"
    pmm_blank_bone.write_bytes(build_pmm_v2([
        dict(index=0, name="BlankBone", pmx_path="blank_bone.pmx", bone_names=["   "]),
    ]))
    assert_preflight_parity(pmm_blank_bone, "blank bone name")

    # (e) Bound animated duplicate PMX morph names (non-zero weight=0.5 blocks export)
    (r22 / "dup_morph.pmx").write_bytes(build_pmx(
        name="DupMorph", vertices=vp_r2, faces=fp_r2,
        bones=[("root", "root", ZERO_V, -1, 0, 0x1E, b"")],
        morphs=[
            ("dup_m", 3, 1, [(0, 0.0, 0.1, 0.0)]),
            ("dup_m", 3, 1, [(1, 0.0, 0.2, 0.0)]),
        ],
    ))
    pmm_dup_morph = r22 / "dup_morph.pmm"
    pmm_dup_morph.write_bytes(build_pmm_v2([
        dict(
            index=0, name="DupMorph", pmx_path="dup_morph.pmx",
            bone_names=["root"], morph_names=["dup_m"],
            morph_tracks={0: [(0, 0.0), (10, 0.5)]},
        ),
    ]))
    assert_preflight_parity(pmm_dup_morph, "duplicate morph")

    # (f) Invalid bone append reference/weight -> exact wrapped SceneActorAnimationException (local AND --pmx-map!)
    (r22 / "bad_append.pmx").write_bytes(build_pmx(
        name="BadAppend", vertices=vp_r2, faces=fp_r2,
        bones=[
            ("b0", "b0", ZERO_V, -1, 0, 0x1E, b""),
            ("b1", "b1", (0.0, 1.0, 0.0), 0, 0, 0x1A | 0x0100, struct.pack("<bf", 0, 5000.0)),
        ],
    ))
    pmm_bad_append = r22 / "bad_append.pmm"
    pmm_bad_append.write_bytes(build_pmm_v2([
        dict(index=0, name="BadAppend", pmx_path="bad_append.pmx", bone_names=["b0", "b1"]),
    ]))
    assert_preflight_parity(
        pmm_bad_append,
        "bone append",
        "actor 0 PMX skeleton or animation binding is invalid",
    )

    # Also test bad_append under --pmx-map to prove no "external binding or command failed" or GUID leaks!
    r22_vault = sdir / "canary_r22_vault"
    r22_vault.mkdir()
    (r22_vault / "white.bmp").write_bytes(white)
    ext_bad_append = r22_vault / "canary_bad_append.pmx"
    ext_bad_append.write_bytes((r22 / "bad_append.pmx").read_bytes())
    pmm_ext_append = r22 / "ext_bad_append.pmm"
    pmm_ext_append.write_bytes(build_pmm_v2([
        dict(index=0, name="BadAppend", pmx_path="absent/bad_append.pmx", bone_names=["b0", "b1"]),
    ]))
    r22_recs = {a["index"]: a["record"] for a in cli("assets", pmm_ext_append, 932)["actors"]}
    r22_map = save_json(r22 / "canary_append_map.json", dict(actors=[
        dict(actor=0, record=r22_recs[0], file=str(ext_bad_append)),
    ]))
    assert_preflight_parity(
        pmm_ext_append,
        "bone append",
        "actor 0 PMX skeleton or animation binding is invalid",
        prefix=("--pmx-map", str(r22_map)),
        canaries=(b"canary_r22_vault", b"canary_bad_append", b"canary_append_map"),
    )

    # (g) ik_switch_21B (21-byte IK bone name in CP932)
    ik_21 = "IK_SWITCH_NAME_21BYTE"
    assert len(ik_21.encode("cp932")) == 21
    (r22 / "ik_21.pmx").write_bytes(build_pmx(
        name="IkLongRig", vertices=vp_r2, faces=fp_r2,
        bones=[
            ("root", "root", ZERO_V, -1, 0, 0x1E, b""),
            ("tip", "tip", (0.0, 2.0, 0.0), 0, 0, 0x1A, b""),
            (ik_21, "ik21", (0.0, 2.0, 0.0), -1, 1, 0x3E, struct.pack("<bifibB", 1, 10, 1.0, 1, 0, 0)),
        ],
    ))
    pmm_ik21 = r22 / "ik_21.pmm"
    pmm_ik21.write_bytes(build_pmm_v2([
        dict(index=0, name="IkLongRig", pmx_path="ik_21.pmx", bone_names=["root", "tip", ik_21], constraint_bones=[2]),
    ]))
    assert_preflight_parity(pmm_ik21, "ik bone name")

    # (h) External PMX non-texture reference (secret.txt under --pmx-map): pma-classify parity!
    (r22_vault / "secret.txt").write_bytes(b"SECRET_R22_EXFIL_PAYLOAD")
    ext_secret_pmx = r22_vault / "canary_secret_ref.pmx"
    ext_secret_pmx.write_bytes(make_compact_prop_pmx("SecretRef", textures=("secret.txt",)))
    pmm_ext_secret = r22 / "ext_secret_ref.pmm"
    pmm_ext_secret.write_bytes(build_pmm_v2([
        dict(index=0, name="SecretRef", pmx_path="absent/secret_ref.pmx", bone_names=["prop_root"]),
    ]))
    sec_recs = {a["index"]: a["record"] for a in cli("assets", pmm_ext_secret, 932)["actors"]}
    sec_map = save_json(r22 / "canary_sec_map.json", dict(actors=[
        dict(actor=0, record=sec_recs[0], file=str(ext_secret_pmx)),
    ]))
    sec_canaries = (b"canary_r22_vault", b"canary_secret_ref", b"canary_sec_map", b"secret.txt", b"SECRET_R22_EXFIL_PAYLOAD")
    assert_preflight_parity(
        pmm_ext_secret,
        "unsafe non-texture",
        "unsafe external texture",
        prefix=("--pmx-map", str(sec_map)),
        canaries=sec_canaries,
    )

    # --- R2.3 ([P2]): Pmm/pmm-to-pma.ps1 -Role "" forwards cleanly to Ydl.Pmm.dll ---
    r23 = sdir / "r23_ps1_empty_role"
    r23.mkdir()
    (r23 / "white.bmp").write_bytes(white)
    (r23 / "ok_prop.pmx").write_bytes(make_compact_prop_pmx("EmptyRoleProp"))
    r23_pmm = r23 / "empty_role.pmm"
    r23_pmm.write_bytes(build_pmm_v2([
        dict(index=0, name="EmptyRoleProp", pmx_path="ok_prop.pmx", bone_names=["prop_root"]),
    ]))
    r23_out = r23 / "should_not_exist.pma"
    ps_empty_role_cmd = f"& '{PS1_SCRIPT}' '{r23_pmm}' '{r23_out}' -PmmDll '{dll}' -Role ''"
    p_er = subprocess.run(
        ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", ps_empty_role_cmd],
        capture_output=True,
    )
    assert p_er.returncode == 1, (p_er.returncode, p_er.stdout[:400], p_er.stderr[:400])
    err_text = p_er.stderr.decode("utf-8", errors="replace")
    assert "Cannot bind argument to parameter 'CliArgs'" not in err_text, err_text
    assert "ParentContainsErrorRecordException" not in err_text, err_text
    err_json = json.loads(err_text)
    assert "invalid" in err_json["error"].lower(), err_json
    assert not r23_out.exists()

    passed("Suite 9: Round-2 Challenger regressions (BUG R2-1 leak-free .ydlp, BUG R2-2 parity & wrapping, P2 -Role '')")


if __name__ == "__main__":
    test_suite_1_classifier()
    test_suite_2_raw_pmm_export()
    test_suite_3_edited_ydlp_export()
    test_suite_4_external_parity()
    test_suite_5_report_v1()
    test_suite_6_negative_matrix()
    test_suite_7_powershell_wrapper()
    test_suite_8_round1_regressions()
    test_suite_9_round2_regressions()
