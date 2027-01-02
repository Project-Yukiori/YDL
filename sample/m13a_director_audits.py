"""End-to-end verification of Milestone M13A director audits (Suites 1..6).

100% self-authored synthetic PMX 2.0 & PMM 0002 fixtures ONLY (zero external or private assets,
zero hardcoded real character names). Runs 100% on CPU (YDL_RENDERER=cpu) in < 60s for CI Step 62:

1. Suite 1 — observe.anatomy:
   - 1a: Clean rest + natural elbow/knee flexion on standard MMD A-pose, T-pose, AND oblique
         LocalAxis (0x0800) rigs -> warningCount == 0, errorCount == 0, intervals == [].
   - 1b: Disaster animation (pelvis drop -8.4, CoM horizontal drift, spine flex -65 deg,
         neck pitch 45 deg, elbow 180 deg gimbal flip + non-hinge twist, upper-arm 150 deg,
         plus knee non-hinge / gimbal flip) -> detects ALL corresponding codes!
   - 1c: Explicit rig override (autoBind: false) on a custom-named partial skeleton -> binds
         specified roles cleanly, reports missing roles honestly in unknownRoles, and still
         detects spine overflex through the override.

2. Suite 2 — observe.floor + observe.selfCollision:
   - 2a: Clean standing/grounded pose with clear prop -> warningCount == 0 for both floor
         and selfCollision.
   - 2b: Broken pose: foot below floor (-0.5u -> FOOT_FLOOR_PENETRATION), sustained float
         (+1.5u for 20f -> SUSTAINED_FLOAT), grounded slide (+0.8u/f -> GROUNDED_FOOT_SLIDE),
         right hand driven deep into torso box (SELF_COLLISION_PENETRATION), and left hand
         driven deep into prop box (PROP_PENETRATION).

3. Suite 3 — observe.physics (pure CPU headless BepuMmd under YDL_RENDERER=cpu):
   - 3a: No-dynamic-bodies model -> status == "no_dynamic_bodies", warningCount == 0.
   - 3b: Synthetic dynamic cloth chain PMX (kinematic torso + 2 dynamic rigid bodies + 2 joints)
         at calm rest with preRollFrames=15 -> status == "simulated", dynamicBodyCount >= 1,
         warningCount == 0.
   - 3c: Hard cut teleport (scope.cuts=[20], actor moved +20u at frame 21) -> exemptFrames
         includes 19, 20, 21 and does NOT false-positive velocity spikes on the cut.
   - 3d: Violent non-teleport whip oscillation + smooth floor plunge -> detects
         PHYSICS_VELOCITY_SPIKE and PHYSICS_FLOOR_PENETRATION.

4. Suite 4 — observe.fluidity:
   - 4a: Clean human-like motion (pass-through 40,40,87,87 + split X/Y/Z/R curves, continuous
         breathing, 4f eyelid blink, eyes leading head by 2f, staggered landings) -> warningCount == 0.
   - 4b: Robotic AI motion (S-curves 64,0,64,127 on monotonic multi-axis path -> doubleZeroRatio > 0.5
         and uniform curves across axes, 34f dead-freeze, 14f slow blink, eyes lagging 3f behind
         head, 6 tracks landing exact same frame with ease-in 64,0,64,127) -> detects ALL 6 codes!

5. Suite 5 — camera.craft:
   - 5a: Clean 2-shot restrained camera framing actor -> warningCount == 0, shotCount == 2.
   - 5b: Outside-parent camera with 6 manual keys pushing actor out of frame ->
         ACTOR_OUT_OF_FRAME + PARENTED_CAMERA_MANUAL_DRIFT.
   - 5c: Rapid <60f cuts, high cut density, aimless micro-zoom, micro-jitter, and continuous
         240 deg orbit spin -> SHORT_CUT, HIGH_CUT_DENSITY, MICRO_ZOOM, MICRO_JITTER,
         EXCESSIVE_ORBIT_SPIN.

6. Suite 6 — Integration, --pmx-map, --report-v1, pipeline Pass 0 & Zero-Leak Canaries:
   - 6a: --report-v1 camelCase summaries for all 6 M13A audits (local & --pmx-map) plus exact
         13-key observe and 19-key camera backward compatibility when M13A sections are omitted.
   - 6b: pipeline-preview Pass 0 fast-fail BEFORE Step 0 executes on invalid M13A diagnostic
         params across all 6 new audit sections.
   - 6c: Unknown canary key zero-leak "(allowed: ...)" diagnostics across all 6 new DTOs +
         nested rig (RigRoleOverrides) in both local and --pmx-map modes.
   - 6d: pipeline-preview trailing diagnostics running observe (anatomy + fluidity) and camera
         (craft) together in ordinary & --report-v1, local & --pmx-map modes.
"""
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import subprocess
import sys

from pmm.rig import bitmap, integer, text

if not __debug__:
    raise RuntimeError("assertions required")


def parse_args(argv: list[str]) -> tuple[Path, Path]:
    if len(argv) < 3:
        raise SystemExit(
            "usage: python -B sample/m13a_director_audits.py <Ydl.Pmm.dll> <new_out_dir>"
        )
    return Path(argv[1]).resolve(), Path(argv[2]).resolve()


dll, out = parse_args(sys.argv)
assert dll.is_file(), f"Ydl.Pmm.dll not found: {dll}"
out.mkdir(parents=True, exist_ok=False)

WHITE_BMP = bitmap((255, 255, 255))
CPU_ENV = {**os.environ, "YDL_RENDERER": "cpu"}
ZERO_V = (0.0, 0.0, 0.0)


# =====================================================================
# Shared helpers: CLI, --report-v1, math, leak checks & PMX 2.0 builder
# =====================================================================

def passed(label: str):
    print("PASS:", label, flush=True)


def close(a: float, b: float, eps: float = 1e-3):
    assert abs(a - b) <= eps, (a, b, eps)


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def save_json(path: Path, value) -> Path:
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


def check_no_leak(raw: bytes, context, canaries: tuple[bytes, ...] = ()):
    for token in canaries:
        assert token not in raw, (token, context, raw[:800])


def err_message(payload: dict) -> str:
    err = payload.get("error")
    return err["message"] if isinstance(err, dict) else str(err)


def cli(
    *args,
    env: dict[str, str] | None = None,
    error: str | None = None,
    code: int = 1,
    canaries: tuple[bytes, ...] = (),
):
    p = subprocess.run(
        ["dotnet", str(dll), *map(str, args)],
        capture_output=True,
        env=env if env is not None else CPU_ENV,
    )
    check_no_leak(p.stdout + p.stderr, args[:6], canaries)
    if error is not None:
        assert p.returncode == code, (
            args[:6],
            p.returncode,
            p.stdout[:400],
            p.stderr[:600],
        )
        assert not p.stdout, (args[:6], p.stdout[:400])
        payload = json.loads(p.stderr)
        msg = err_message(payload)
        if error:
            assert error in msg, (args[:6], error, payload)
        return payload
    assert p.returncode == 0, (args[:6], p.returncode, p.stderr[:800])
    assert not p.stderr, (args[:6], p.stderr[:600])
    return json.loads(p.stdout) if p.stdout else None


def report_cli(
    *args,
    env: dict[str, str] | None = None,
    fail: str | None = None,
    code: str | None = None,
    command: str | None = None,
    canaries: tuple[bytes, ...] = (),
):
    p = subprocess.run(
        ["dotnet", str(dll), "--report-v1", *map(str, args)],
        capture_output=True,
        env=env if env is not None else CPU_ENV,
    )
    check_no_leak(p.stdout + p.stderr, ("--report-v1", *args[:6]), canaries)
    expect_fail = (fail is not None) or (code is not None)
    assert p.returncode == int(expect_fail), (
        args[:6],
        p.returncode,
        p.stdout[:400],
        p.stderr[:600],
    )
    assert not (p.stdout if expect_fail else p.stderr), (
        args[:6],
        p.stdout[:300],
        p.stderr[:300],
    )
    payload = json.loads(p.stderr if expect_fail else p.stdout)
    assert payload["schema"] == "ydl-cli/1" and payload["tool"] == "Ydl.Pmm", payload
    assert payload["ok"] is (not expect_fail) and payload["exitCode"] == p.returncode, payload
    if command is not None:
        assert payload["command"] == command, (command, payload)
    if expect_fail:
        assert payload["result"] is None and payload["error"] is not None, payload
        if fail is not None:
            assert payload["stage"] == fail, (fail, payload)
        if code is not None:
            assert payload["error"]["code"] == code, (code, payload)
        return payload
    assert payload["stage"] == "complete" and payload["error"] is None, payload
    return payload["result"]


def assert_allowed_keys(msg: str, expected_keys: tuple[str, ...]):
    assert "(allowed: " in msg, msg
    tail = msg.split("(allowed: ", 1)[1]
    assert ")" in tail, msg
    allowed_part = tail.split(")", 1)[0]
    tokens = {t.strip() for t in allowed_part.split(",") if t.strip()}
    for k in expected_keys:
        assert k in tokens, (k, tokens, msg)


def axis_angle_quat(axis: tuple[float, float, float], deg: float) -> list[float]:
    ax, ay, az = axis
    n = math.sqrt(ax * ax + ay * ay + az * az)
    assert n > 1e-8
    ax, ay, az = ax / n, ay / n, az / n
    half = math.radians(deg) * 0.5
    s = math.sin(half)
    c = math.cos(half)
    return [round(ax * s, 6), round(ay * s, 6), round(az * s, 6), round(c, 6)]


def quat_mul(a: list[float], b: list[float]) -> list[float]:
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    x = aw * bx + ax * bw + ay * bz - az * by
    y = aw * by - ax * bz + ay * bw + az * bx
    z = aw * bz + ax * by - ay * bx + az * bw
    w = aw * bw - ax * bx - ay * by - az * bz
    n = math.sqrt(x * x + y * y + z * z + w * w)
    return [round(x / n, 6), round(y / n, 6), round(z / n, 6), round(w / n, 6)]


def box_geometry_uv(
    xmin: float,
    xmax: float,
    ymin: float,
    ymax: float,
    zmin: float,
    zmax: float,
    bone_idx: int = 0,
):
    """Outward-facing closed convex box matching ContactMesh / SelfCollisionAudit winding."""
    verts = [
        (xmin, ymin, zmin, 0.0, 0.0, -1.0, 0.0, 1.0, bone_idx),
        (xmax, ymin, zmin, 0.0, 0.0, -1.0, 1.0, 1.0, bone_idx),
        (xmax, ymin, zmax, 0.0, 0.0,  1.0, 1.0, 0.0, bone_idx),
        (xmin, ymin, zmax, 0.0, 0.0,  1.0, 0.0, 0.0, bone_idx),
        (xmin, ymax, zmin, 0.0, 1.0, -1.0, 0.0, 0.0, bone_idx),
        (xmax, ymax, zmin, 0.0, 1.0, -1.0, 1.0, 0.0, bone_idx),
        (xmax, ymax, zmax, 0.0, 1.0,  1.0, 1.0, 1.0, bone_idx),
        (xmin, ymax, zmax, 0.0, 1.0,  1.0, 0.0, 1.0, bone_idx),
    ]
    faces = [
        (4, 6, 5), (4, 7, 6),
        (0, 1, 2), (0, 2, 3),
        (0, 5, 1), (0, 4, 5),
        (2, 7, 3), (2, 6, 7),
        (3, 4, 0), (3, 7, 4),
        (1, 6, 2), (1, 5, 6),
    ]
    return verts, faces


def grid_patch_uv(
    xmin: float,
    xmax: float,
    ymin: float,
    ymax: float,
    z: float,
    cols: int,
    rows: int,
    bone_idx: int,
):
    """Front-facing (-Z) subdivided planar patch for facial eyelid/mouth morph geometry."""
    verts = []
    for r in range(rows):
        ty = r / max(1, rows - 1)
        y = ymin + (ymax - ymin) * ty
        for c in range(cols):
            tx = c / max(1, cols - 1)
            x = xmin + (xmax - xmin) * tx
            verts.append((x, y, z, 0.0, 0.0, -1.0, tx, 1.0 - ty, bone_idx))
    faces = []
    for r in range(rows - 1):
        for c in range(cols - 1):
            a = r * cols + c
            b = a + 1
            d = a + cols
            e = d + 1
            faces.append((a, e, b))
            faces.append((a, d, e))
    return verts, faces


def build_pmx(
    *,
    name: str,
    english_name: str = "",
    vertices: list[tuple[float, float, float, float, float, float, float, float, int]],
    faces: list[tuple[int, int, int]],
    textures: tuple[str, ...] = ("white.bmp",),
    materials: list[tuple[str, str, tuple[float, float, float], float, int, int, int]] | None = None,
    bones: list[tuple[str, str, tuple[float, float, float], int, int, int, bytes]],
    morphs: list[tuple[str, str, int, int, list[tuple[int, float, float, float]]]] = (),
    rigid_bodies: list[tuple] = (),
    joints: list[tuple] = (),
) -> bytes:
    """Build a valid PMX 2.0 binary (UTF-8, uint16 vertex indices, int8 tex/mat/bone/morph/rb)."""
    assert len(vertices) < 65535 and len(bones) < 127 and len(morphs) < 127 and len(rigid_bodies) < 127
    if materials is None:
        tex_idx = 0 if textures else -1
        materials = [("mat0", "mat0", (0.78, 0.75, 0.72), 1.0, 0x0D, tex_idx, len(faces) * 3)]

    data = bytearray()
    data += struct.pack("<4sf9B", b"PMX ", 2.0, 8, 1, 0, 2, 1, 1, 1, 1, 1)
    data += text(name) + text(english_name) + text("") + text("")

    data += integer(len(vertices))
    for vx, vy, vz, nx, ny, nz, u, v, bidx in vertices:
        nlen = math.sqrt(nx * nx + ny * ny + nz * nz)
        if nlen > 1e-6:
            nx, ny, nz = nx / nlen, ny / nlen, nz / nlen
        else:
            nx, ny, nz = 0.0, 0.0, -1.0
        data += struct.pack("<8fBbf", vx, vy, vz, nx, ny, nz, u, v, 0, bidx, 1.0)

    data += integer(len(faces) * 3)
    for a, b, c in faces:
        data += struct.pack("<3H", a, b, c)

    data += integer(len(textures))
    for tex in textures:
        data += text(tex)

    data += integer(len(materials))
    for mname, mename, rgb, alpha, draw_mode, tidx, idx_count in materials:
        data += text(mname) + text(mename)
        data += struct.pack(
            "<11fB5f",
            rgb[0], rgb[1], rgb[2], alpha,
            0.2, 0.2, 0.2, 5.0,
            rgb[0] * 0.45, rgb[1] * 0.45, rgb[2] * 0.45,
            draw_mode,
            0.0, 0.0, 0.0, 1.0, 0.0,
        )
        data += struct.pack("<bbBBB", tidx, -1, 0, 1, 0) + text("") + integer(idx_count)

    data += integer(len(bones))
    for bname, bename, (bx, by, bz), parent, layer, flags, extra in bones:
        data += text(bname) + text(bename)
        data += struct.pack("<3fbiH3f", bx, by, bz, parent, layer, flags, 0.0, -0.5, 0.0) + extra

    data += integer(len(morphs))
    for morph_name, morph_ename, panel, morph_type, offsets in morphs:
        data += text(morph_name) + text(morph_ename) + struct.pack("<BBi", panel, morph_type, len(offsets))
        assert morph_type == 1
        for vidx, dx, dy, dz in offsets:
            data += struct.pack("<H3f", vidx, dx, dy, dz)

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

    # Joints (Spring6DOF = type 0)
    data += integer(len(joints))
    for j in joints:
        j_name, rb_a, rb_b, jpos, jrot, t_low, t_hi, r_low, r_hi, s_trans, s_rot = j
        data += text(j_name) + text("")
        data += struct.pack(
            "<Bbb24f",
            0, rb_a, rb_b,
            *jpos, *jrot,
            *t_low, *t_hi,
            *r_low, *r_hi,
            *s_trans, *s_rot,
        )

    return bytes(data)


# =====================================================================
# Synthetic Humanoid, Partial Rig & Prop PMX Generators
# =====================================================================

A_POSE_SLOPE_DEG = 25.0
A_POSE_COS = math.cos(math.radians(A_POSE_SLOPE_DEG))  # 0.906308
A_POSE_SIN = math.sin(math.radians(A_POSE_SLOPE_DEG))  # 0.422618
# Unit vector along left upper arm in A-pose and its pure forward-flexion hinge axis:
LEFT_ARM_SHAFT_A = (A_POSE_COS, -A_POSE_SIN, 0.0)
LEFT_ELBOW_HINGE_A = (A_POSE_SIN, A_POSE_COS, 0.0)  # cross(LEFT_ARM_SHAFT_A, (0,0,-1))


def build_humanoid_pmx(
    name: str = "SynthActor",
    *,
    pose: str = "a_pose",
    with_ik: bool = True,
    with_physics_cloth: bool = False,
    with_blink_morphs: bool = True,
) -> bytes:
    """Build a synthetic 28..32-bone humanoid PMX 2.0 supporting:
    - pose: 'a_pose', 't_pose', or 'oblique_local_axis' (LocalAxis 0x0800 on arms)
    - with_ik: optional left/right foot IK bones
    - with_physics_cloth: optional kinematic torso + 2 dynamic cloth rigid bodies + 2 joints
    - with_blink_morphs: optional Panel-2 non-sparse eyelid blink morph ('まばたき') + Panel-3 'あ'
    """
    assert pose in ("a_pose", "t_pose", "oblique_local_axis"), pose

    verts: list[tuple[float, float, float, float, float, float, float, float, int]] = []
    faces: list[tuple[int, int, int]] = []

    def add_mesh(v_list, f_list) -> int:
        base = len(verts)
        verts.extend(v_list)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return base

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx) -> int:
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        return add_mesh(bv, bf)

    # Arm rest coordinates
    if pose == "t_pose":
        l_sh = (0.65, 13.2, 0.0)
        l_ua = (1.35, 13.0, 0.0)
        l_el = (3.55, 13.0, 0.05)
        l_wr = (5.75, 13.0, 0.0)
        arm_flags_l = 0x1A
        arm_extra_l = b""
        arm_flags_r = 0x1A
        arm_extra_r = b""
    else:
        seg = 2.4
        l_sh = (0.65, 13.2, 0.0)
        l_ua = (1.35, 13.0, 0.0)
        l_el = (l_ua[0] + seg * A_POSE_COS, l_ua[1] - seg * A_POSE_SIN, 0.05)
        l_wr = (l_el[0] + seg * A_POSE_COS, l_el[1] - seg * A_POSE_SIN, 0.0)
        if pose == "oblique_local_axis":
            arm_flags_l = 0x1A | 0x0800
            arm_extra_l = struct.pack("<6f", A_POSE_COS, -A_POSE_SIN, 0.0, 0.0, 0.0, 1.0)
            arm_flags_r = 0x1A | 0x0800
            arm_extra_r = struct.pack("<6f", -A_POSE_COS, -A_POSE_SIN, 0.0, 0.0, 0.0, 1.0)
        else:
            arm_flags_l = 0x1A
            arm_extra_l = b""
            arm_flags_r = 0x1A
            arm_extra_r = b""

    r_sh = (-l_sh[0], l_sh[1], l_sh[2])
    r_ua = (-l_ua[0], l_ua[1], l_ua[2])
    r_el = (-l_el[0], l_el[1], l_el[2])
    r_wr = (-l_wr[0], l_wr[1], l_wr[2])

    bones: list[tuple[str, str, tuple[float, float, float], int, int, int, bytes]] = [
        ("全ての親", "mother",         (0.0,  0.0,  0.0), -1, 0, 0x1E, b""),       # 0
        ("センター", "center",         (0.0,  8.5,  0.0),  0, 0, 0x1E, b""),       # 1
        ("グルーブ", "groove",         (0.0,  8.7,  0.0),  1, 0, 0x1E, b""),       # 2
        ("骨盤",     "pelvis",         (0.0,  9.4,  0.0),  2, 0, 0x1E, b""),       # 3
        ("下半身",   "lower body",     (0.0,  9.4,  0.0),  3, 0, 0x1A, b""),       # 4
        ("上半身",   "upper body",     (0.0,  9.8,  0.0),  3, 0, 0x1A, b""),       # 5
        ("上半身2",  "upper body2",    (0.0, 11.6,  0.0),  5, 0, 0x1A, b""),       # 6
        ("首",       "neck",           (0.0, 13.6,  0.0),  6, 0, 0x1A, b""),       # 7
        ("頭",       "head",           (0.0, 14.4,  0.0),  7, 0, 0x1A, b""),       # 8
        ("両目",     "eyes",           (0.0, 15.2, -0.55), 8, 0, 0x1A, b""),       # 9
        ("左目",     "left eye",       (0.35, 15.2, -0.60), 9, 0, 0x1A, b""),      # 10
        ("右目",     "right eye",      (-0.35, 15.2, -0.60), 9, 0, 0x1A, b""),     # 11
        ("左肩",     "left shoulder",  l_sh,               6, 0, 0x1A, b""),       # 12
        ("左腕",     "left arm",       l_ua,              12, 0, arm_flags_l, arm_extra_l),  # 13
        ("左ひじ",   "left elbow",     l_el,              13, 0, arm_flags_l, arm_extra_l),  # 14
        ("左手首",   "left wrist",     l_wr,              14, 0, arm_flags_l, arm_extra_l),  # 15
        ("右肩",     "right shoulder", r_sh,               6, 0, 0x1A, b""),       # 16
        ("右腕",     "right arm",      r_ua,              16, 0, arm_flags_r, arm_extra_r),  # 17
        ("右ひじ",   "right elbow",    r_el,              17, 0, arm_flags_r, arm_extra_r),  # 18
        ("右手首",   "right wrist",    r_wr,              18, 0, arm_flags_r, arm_extra_r),  # 19
        ("左足",     "left leg",       (0.85, 9.2,  0.0),  4, 0, 0x1A, b""),       # 20
        ("左ひざ",   "left knee",      (0.85, 4.9, -0.08), 20, 0, 0x1A, b""),      # 21
        ("左足首",   "left ankle",     (0.85, 0.6,  0.0), 21, 0, 0x1A, b""),       # 22
        ("左つま先", "left toe",       (0.85, 0.1, -1.1), 22, 0, 0x1A, b""),       # 23
        ("右足",     "right leg",      (-0.85, 9.2,  0.0), 4, 0, 0x1A, b""),       # 24
        ("右ひざ",   "right knee",     (-0.85, 4.9, -0.08), 24, 0, 0x1A, b""),     # 25
        ("右足首",   "right ankle",    (-0.85, 0.6,  0.0), 25, 0, 0x1A, b""),      # 26
        ("右つま先", "right toe",      (-0.85, 0.1, -1.1), 26, 0, 0x1A, b""),      # 27
    ]

    if with_ik:
        bones.append((
            "左足ＩＫ", "left leg ik", (0.85, 0.6, 0.0), 0, 1, 0x3E,
            struct.pack("<bifibBbB", 22, 20, 1.0, 2, 21, 0, 20, 0),
        ))
        bones.append((
            "右足ＩＫ", "right leg ik", (-0.85, 0.6, 0.0), 0, 1, 0x3E,
            struct.pack("<bifibBbB", 26, 20, 1.0, 2, 25, 0, 24, 0),
        ))

    cloth1_idx = -1
    cloth2_idx = -1
    if with_physics_cloth:
        cloth1_idx = len(bones)
        bones.append(("布1", "cloth1", (0.0, 10.5, 1.45), 5, 1, 0x1A, b""))
        cloth2_idx = len(bones)
        bones.append(("布2", "cloth2", (0.0,  8.8, 1.45), cloth1_idx, 1, 0x1A, b""))

    # Body core closed convex boxes (non-overlapping at rest)
    add_box(-1.00,  1.00,  9.00,  9.75, -0.65, 0.65, 4)   # lower body / pelvis
    add_box(-1.15,  1.15,  9.80, 11.55, -0.75, 0.75, 5)   # spine / torso lower
    add_box(-1.15,  1.15, 11.60, 13.40, -0.75, 0.75, 6)   # upperBody2 / chest
    add_box(-1.00,  1.00, 14.10, 16.30, -0.95, 0.95, 8)   # head

    # Arms & hands (compact closed boxes with clear gap from torso)
    def add_seg_box(p0, p1, half_w, bidx):
        mx = 0.5 * (p0[0] + p1[0])
        my = 0.5 * (p0[1] + p1[1])
        mz = 0.5 * (p0[2] + p1[2])
        dx = max(half_w, 0.35 * abs(p1[0] - p0[0]))
        dy = max(half_w, 0.35 * abs(p1[1] - p0[1]))
        add_box(mx - dx, mx + dx, my - dy, my + dy, mz - half_w, mz + half_w, bidx)

    add_seg_box(l_ua, l_el, 0.24, 13)
    add_seg_box(l_el, l_wr, 0.22, 14)
    add_box(l_wr[0] - 0.24, l_wr[0] + 0.24, l_wr[1] - 0.24, l_wr[1] + 0.24, -0.24, 0.24, 15)

    add_seg_box(r_ua, r_el, 0.24, 17)
    add_seg_box(r_el, r_wr, 0.22, 18)
    add_box(r_wr[0] - 0.24, r_wr[0] + 0.24, r_wr[1] - 0.24, r_wr[1] + 0.24, -0.24, 0.24, 19)

    # Legs & feet (soles cleanly at y = 0.0)
    add_box( 0.52,  1.15, 5.20, 8.85, -0.38, 0.38, 20)    # left thigh
    add_box( 0.55,  1.12, 0.85, 4.75, -0.34, 0.34, 21)    # left shin
    add_box( 0.55,  1.12, 0.00, 0.65, -1.10, 0.35, 22)    # left foot
    add_box(-1.15, -0.52, 5.20, 8.85, -0.38, 0.38, 24)    # right thigh
    add_box(-1.12, -0.55, 0.85, 4.75, -0.34, 0.34, 25)    # right shin
    add_box(-1.12, -0.55, 0.00, 0.65, -1.10, 0.35, 26)    # right foot

    # Optional cloth strips skinned to dynamic cloth bones
    if with_physics_cloth:
        add_box(-0.30, 0.30, 8.90, 10.45, 1.25, 1.65, cloth1_idx)
        add_box(-0.30, 0.30, 7.20,  8.75, 1.25, 1.65, cloth2_idx)

    # Facial eyelid & mouth front grids for pure-geometry MorphSafety / FluidityAudit blink detection
    morphs = []
    if with_blink_morphs:
        # 8x5 per eye = 80 eyelid vertices (> 64 so NOT IsSparseOverlay), pure downward -Y motion!
        el_v, el_f = grid_patch_uv( 0.16,  0.76, 15.05, 15.55, -0.97, 8, 5, 8)
        el_base = add_mesh(el_v, el_f)
        er_v, er_f = grid_patch_uv(-0.76, -0.16, 15.05, 15.55, -0.97, 8, 5, 8)
        er_base = add_mesh(er_v, er_f)
        blink_offsets = [
            (el_base + i, 0.0, -0.16, 0.0) for i in range(len(el_v))
        ] + [
            (er_base + i, 0.0, -0.16, 0.0) for i in range(len(er_v))
        ]
        # Mouth patch: 9x4 = 36 vertices
        m_v, m_f = grid_patch_uv(-0.45, 0.45, 14.35, 14.65, -0.97, 9, 4, 8)
        m_base = add_mesh(m_v, m_f)
        mouth_offsets = [(m_base + i, 0.0, -0.14, 0.0) for i in range(len(m_v))]
        morphs = [
            ("まばたき", "blink", 2, 1, blink_offsets),   # f0
            ("あ",       "a",     3, 1, mouth_offsets),   # f1
        ]

    rigid_bodies = []
    joints = []
    if with_physics_cloth:
        rigid_bodies = [
            # 0: Kinematic torso collider (group 0, mask 0xFFFF, op=0 static/follow bone)
            ("TorsoKinematic", 5, 0, 0xFFFF, 1, (1.0, 1.8, 0.7), (0.0, 11.2, 0.0), ZERO_V,
             1.0, 0.5, 0.5, 0.0, 0.5, 0),
            # 1: Dynamic cloth link 1 (clear behind torso z=1.45 vs torso zmax=0.7)
            ("ClothDynamic1", cloth1_idx, 1, 0xFFFD, 0, (0.35, 0.35, 0.35), (0.0, 9.8, 1.45), ZERO_V,
             1.0, 0.85, 0.85, 0.0, 0.5, 1),
            # 2: Dynamic cloth link 2
            ("ClothDynamic2", cloth2_idx, 1, 0xFFFD, 0, (0.35, 0.35, 0.35), (0.0, 8.1, 1.45), ZERO_V,
             0.8, 0.85, 0.85, 0.0, 0.5, 1),
        ]
        joints = [
            ("ClothJoint1", 0, 1, (0.0, 10.5, 1.45), ZERO_V,
             ZERO_V, ZERO_V, (-0.35, -0.35, -0.35), (0.35, 0.35, 0.35),
             (0.0, 0.0, 0.0), (15.0, 15.0, 15.0)),
            ("ClothJoint2", 1, 2, (0.0,  8.8, 1.45), ZERO_V,
             ZERO_V, ZERO_V, (-0.35, -0.35, -0.35), (0.35, 0.35, 0.35),
             (0.0, 0.0, 0.0), (15.0, 15.0, 15.0)),
        ]

    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        bones=bones,
        morphs=morphs,
        rigid_bodies=rigid_bodies,
        joints=joints,
    )


def build_partial_skeleton_pmx(name: str = "PartialRig") -> bytes:
    """Custom-named 5-bone partial rig (no arms/legs) to test explicit rig overrides & unknownRoles."""
    v0, f0 = box_geometry_uv(-1.0, 1.0, 9.0, 13.5, -0.6, 0.6, bone_idx=2)
    b1 = len(v0)
    v1, f1r = box_geometry_uv(-0.9, 0.9, 14.0, 16.2, -0.9, 0.9, bone_idx=4)
    f1 = [(a + b1, b + b1, c + b1) for a, b, c in f1r]
    bones = [
        ("custom_root",   "custom_root",   (0.0,  0.0, 0.0), -1, 0, 0x1E, b""),  # 0
        ("custom_pelvis", "custom_pelvis", (0.0,  9.2, 0.0),  0, 0, 0x1E, b""),  # 1
        ("custom_spine",  "custom_spine",  (0.0,  9.8, 0.0),  1, 0, 0x1A, b""),  # 2
        ("custom_neck",   "custom_neck",   (0.0, 13.5, 0.0),  2, 0, 0x1A, b""),  # 3
        ("custom_head",   "custom_head",   (0.0, 14.3, 0.0),  3, 0, 0x1A, b""),  # 4
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=v0 + v1,
        faces=f0 + f1,
        bones=bones,
    )


def build_prop_box_pmx(
    name: str,
    xmin: float,
    xmax: float,
    ymin: float,
    ymax: float,
    zmin: float,
    zmax: float,
) -> bytes:
    """Single-bone closed convex prop box."""
    verts, faces = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=0)
    bones = [("prop_root", "prop_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    return build_pmx(name=name, english_name=name, vertices=verts, faces=faces, bones=bones)


def build_drooped_a_stance_pmx(name: str = "DroopedAStance") -> bytes:
    """No-LocalAxis humanoid with slightly drooped A-pose elbow & A-stance knee (R1 anatomy regression)."""
    verts: list[tuple[float, float, float, float, float, float, float, float, int]] = []
    faces: list[tuple[int, int, int]] = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    bones = [
        ("全ての親", "mother",         (0.0,  0.0,  0.0), -1, 0, 0x1E, b""),   # 0
        ("センター", "center",         (0.0,  8.5,  0.0),  0, 0, 0x1E, b""),   # 1
        ("グルーブ", "groove",         (0.0,  8.7,  0.0),  1, 0, 0x1E, b""),   # 2
        ("骨盤",     "pelvis",         (0.0,  9.4,  0.0),  2, 0, 0x1E, b""),   # 3
        ("下半身",   "lower body",     (0.0,  9.4,  0.0),  3, 0, 0x1A, b""),   # 4
        ("上半身",   "upper body",     (0.0,  9.8,  0.0),  3, 0, 0x1A, b""),   # 5
        ("上半身2",  "upper body2",    (0.0, 11.6,  0.0),  5, 0, 0x1A, b""),   # 6
        ("首",       "neck",           (0.0, 13.6,  0.0),  6, 0, 0x1A, b""),   # 7
        ("頭",       "head",           (0.0, 14.4,  0.0),  7, 0, 0x1A, b""),   # 8
        ("両目",     "eyes",           (0.0, 15.2, -0.55), 8, 0, 0x1A, b""),   # 9
        ("左目",     "left eye",       (0.35, 15.2, -0.60), 9, 0, 0x1A, b""),  # 10
        ("右目",     "right eye",      (-0.35, 15.2, -0.60), 9, 0, 0x1A, b""), # 11
        ("左肩",     "left shoulder",  (0.65, 13.2,  0.0), 6, 0, 0x1A, b""),   # 12
        ("左腕",     "left arm",       (1.30, 13.0,  0.0), 12, 0, 0x1A, b""),  # 13
        ("左ひじ",   "left elbow",     (3.30, 11.8,  0.1), 13, 0, 0x1A, b""),  # 14
        ("左手首",   "left wrist",     (5.30, 10.3,  0.0), 14, 0, 0x1A, b""),  # 15
        ("右肩",     "right shoulder", (-0.65, 13.2, 0.0), 6, 0, 0x1A, b""),   # 16
        ("右腕",     "right arm",      (-1.30, 13.0, 0.0), 16, 0, 0x1A, b""),  # 17
        ("右ひじ",   "right elbow",    (-3.30, 11.8, 0.1), 17, 0, 0x1A, b""),  # 18
        ("右手首",   "right wrist",    (-5.30, 10.3, 0.0), 18, 0, 0x1A, b""),  # 19
        ("左足",     "left leg",       (0.85,  9.2,  0.0),  4, 0, 0x1A, b""),  # 20
        ("左ひざ",   "left knee",      (1.05,  4.9, -0.10), 20, 0, 0x1A, b""), # 21
        ("左足首",   "left ankle",     (1.05,  0.6,  0.0), 21, 0, 0x1A, b""),  # 22
        ("左つま先", "left toe",       (1.05,  0.1, -1.1), 22, 0, 0x1A, b""),  # 23
        ("右足",     "right leg",      (-0.85, 9.2,  0.0),  4, 0, 0x1A, b""),  # 24
        ("右ひざ",   "right knee",     (-1.05, 4.9, -0.10), 24, 0, 0x1A, b""), # 25
        ("右足首",   "right ankle",    (-1.05, 0.6,  0.0), 25, 0, 0x1A, b""),  # 26
        ("右つま先", "right toe",      (-1.05, 0.1, -1.1), 26, 0, 0x1A, b""),  # 27
    ]
    add_box(-1.1, 1.1, 9.0, 13.4, -0.7, 0.7, 5)
    add_box(-0.9, 0.9, 14.1, 16.2, -0.9, 0.9, 8)
    add_box(0.75, 1.35, 0.0, 0.65, -1.1, 0.35, 22)
    add_box(-1.35, -0.75, 0.0, 0.65, -1.1, 0.35, 26)
    return build_pmx(name=name, english_name=name, vertices=verts, faces=faces, bones=bones)


def build_dbone_foot_pmx(name: str = "DBoneFootRig") -> bytes:
    """Synthetic D-bone (AppendRotate) foot rig: 左足首/右足首 own 0 verts, while
    左足首D/右足首D (flags=0x011A, AppendBoneIndex=左足首/右足首) own the shoe boxes."""
    verts: list[tuple[float, float, float, float, float, float, float, float, int]] = []
    faces: list[tuple[int, int, int]] = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    bones = [
        ("全ての親", "mother",      (0.0,  0.0,  0.0), -1, 0, 0x1E, b""),  # 0
        ("センター", "center",      (0.0,  8.5,  0.0),  0, 0, 0x1E, b""),  # 1
        ("骨盤",     "pelvis",      (0.0,  9.4,  0.0),  1, 0, 0x1E, b""),  # 2
        ("下半身",   "lower body",  (0.0,  9.4,  0.0),  2, 0, 0x1A, b""),  # 3
        ("上半身",   "upper body",  (0.0,  9.8,  0.0),  2, 0, 0x1A, b""),  # 4
        ("頭",       "head",        (0.0, 14.4,  0.0),  4, 0, 0x1A, b""),  # 5
        ("左足",     "left leg",    (0.85, 9.2,  0.0),  3, 0, 0x1E, b""),  # 6 (allow translate to lift left leg cleanly)
        ("左ひざ",   "left knee",   (0.85, 4.9, -0.08), 6, 0, 0x1A, b""),  # 7
        ("左足首",   "left ankle",  (0.85, 0.6,  0.0),  7, 0, 0x1A, b""),  # 8 (0 vertices!)
        ("右足",     "right leg",   (-0.85, 9.2, 0.0),  3, 0, 0x1E, b""),  # 9
        ("右ひざ",   "right knee",  (-0.85, 4.9, -0.08), 9, 0, 0x1A, b""), # 10
        ("右足首",   "right ankle", (-0.85, 0.6, 0.0), 10, 0, 0x1A, b""),  # 11 (0 vertices!)
        # D-bones: children of knee, NOT ankle, appending 100% rotation from ankle (0x0100 AppendRotate)
        ("左足首D",  "left ankle d",  (0.85, 0.6, 0.0),  7, 1, 0x011A, struct.pack("<bf", 8, 1.0)),  # 12
        ("右足首D",  "right ankle d", (-0.85, 0.6, 0.0), 10, 1, 0x011A, struct.pack("<bf", 11, 1.0)), # 13
    ]
    add_box(-1.0,  1.0, 9.0, 13.5, -0.65, 0.65, 4)
    add_box(-0.9,  0.9, 14.1, 16.2, -0.9, 0.9, 5)
    add_box( 0.55,  1.12, 0.0, 0.65, -1.10, 0.35, 12)  # left shoe owned strictly by 左足首D
    add_box(-1.12, -0.55, 0.0, 0.65, -1.10, 0.35, 13)  # right shoe owned strictly by 右足首D
    return build_pmx(name=name, english_name=name, vertices=verts, faces=faces, bones=bones)


def build_pendulum_cloth_pmx(name: str = "PendulumCloth", *, bob_y: float = 10.5) -> bytes:
    """Horizontal dynamic pendulum cloth at y=10.5 extending +1.6u in +Z so gravity swings it downward
    during preRollFrames at start=0, separating preRollFrames=30 from preRollFrames=0."""
    verts: list[tuple[float, float, float, float, float, float, float, float, int]] = []
    faces: list[tuple[int, int, int]] = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    bones = [
        ("全ての親", "mother",     (0.0,  0.0, 0.0), -1, 0, 0x1E, b""),  # 0
        ("上半身",   "upper body", (0.0, 10.0, 0.0),  0, 0, 0x1A, b""),  # 1
        ("振子布",   "pendulum",   (0.0, 10.5, 1.5),  1, 1, 0x1A, b""),  # 2
    ]
    add_box(-1.0, 1.0, 9.0, 13.0, -0.7, 0.7, 1)
    add_box(-0.25, 0.25, bob_y - 0.25, bob_y + 0.25, 2.85, 3.35, 2)
    rigid_bodies = [
        ("TorsoStatic", 1, 0, 0xFFFD, 1, (1.0, 1.8, 0.7), (0.0, 11.0, 0.0), ZERO_V,
         1.0, 0.5, 0.5, 0.0, 0.5, 0),
        ("PendulumBob", 2, 1, 0xFFFE, 0, (0.35, 0.35, 0.35), (0.0, 10.5, 3.1), ZERO_V,
         1.0, 0.15, 0.15, 0.0, 0.5, 1),
    ]
    joints = [
        ("PendulumPivot", 0, 1, (0.0, 10.5, 1.5), ZERO_V,
         ZERO_V, ZERO_V, (-1.5, -0.1, -0.1), (1.5, 0.1, 0.1),
         ZERO_V, ZERO_V),
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        bones=bones,
        rigid_bodies=rigid_bodies,
        joints=joints,
    )


def build_noncolliding_mask_cloth_pmx(name: str = "NonCollidingMaskCloth") -> bytes:
    """Kinematic torso (group=0, mask=0xFFFD excluding group 1) + dynamic ribbon (group=1,
    mask=0xFFFE excluding group 0) starting just above torso and sagging into torso under gravity."""
    verts: list[tuple[float, float, float, float, float, float, float, float, int]] = []
    faces: list[tuple[int, int, int]] = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    bones = [
        ("全ての親", "mother",     (0.0,  0.0, 0.0), -1, 0, 0x1E, b""),  # 0
        ("上半身",   "upper body", (0.0, 10.0, 0.0),  0, 0, 0x1A, b""),  # 1
        ("非衝突布", "ribbon",     (0.0, 13.6, 0.0),  1, 1, 0x1A, b""),  # 2
    ]
    add_box(-1.2, 1.2, 9.2, 13.2, -0.8, 0.8, 1)
    # Ribbon starts strictly above torso ymax=13.2 (zero rest penetration) and sags ~2u down into torso
    add_box(-0.25, 0.25, 13.35, 13.85, -0.25, 0.25, 2)
    rigid_bodies = [
        ("TorsoMaskStatic", 1, 0, 0xFFFD, 1, (1.2, 2.0, 0.8), (0.0, 11.2, 0.0), ZERO_V,
         1.0, 0.5, 0.5, 0.0, 0.5, 0),
        ("RibbonMaskDyn",   2, 1, 0xFFFE, 0, (0.30, 0.30, 0.30), (0.0, 13.6, 0.0), ZERO_V,
         1.0, 0.80, 0.80, 0.0, 0.5, 1),
    ]
    joints = [
        ("RibbonSagJoint", 0, 1, (0.0, 13.6, 0.0), ZERO_V,
         (0.0, -2.0, 0.0), (0.0, 0.0, 0.0), (-0.1, -0.1, -0.1), (0.1, 0.1, 0.1),
         ZERO_V, (10.0, 10.0, 10.0)),
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        bones=bones,
        rigid_bodies=rigid_bodies,
        joints=joints,
    )


def build_low_damp_tail_cloth_pmx(name: str = "LowDampTailCloth") -> bytes:
    """Vertically hanging low-damping dynamic cloth pendulum so post-whip frames [12..20] keep swinging."""
    verts: list[tuple[float, float, float, float, float, float, float, float, int]] = []
    faces: list[tuple[int, int, int]] = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    bones = [
        ("全ての親", "mother",     (0.0,  0.0, 0.0), -1, 0, 0x1E, b""),  # 0
        ("上半身",   "upper body", (0.0, 10.0, 0.0),  0, 0, 0x1A, b""),  # 1
        ("尾布",     "tail cloth", (0.0, 10.5, 1.5),  1, 1, 0x1A, b""),  # 2
    ]
    add_box(-1.0, 1.0, 9.0, 13.0, -0.7, 0.7, 1)
    add_box(-0.25, 0.25, 8.45, 8.95, 1.25, 1.75, 2)  # bob hanging 1.8u straight below pivot
    rigid_bodies = [
        ("TorsoTailStatic", 1, 0, 0xFFFD, 1, (1.0, 1.8, 0.7), (0.0, 11.0, 0.0), ZERO_V,
         1.0, 0.5, 0.5, 0.0, 0.5, 0),
        ("TailBobDyn",      2, 1, 0xFFFE, 0, (0.35, 0.35, 0.35), (0.0, 8.7, 1.5), ZERO_V,
         1.0, 0.08, 0.08, 0.0, 0.5, 1),
    ]
    joints = [
        ("TailPivot", 0, 1, (0.0, 10.5, 1.5), ZERO_V,
         ZERO_V, ZERO_V, (-1.5, -1.5, -1.5), (1.5, 1.5, 1.5),
         ZERO_V, ZERO_V),
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        bones=bones,
        rigid_bodies=rigid_bodies,
        joints=joints,
    )


def patch_pmm_markers(pmm_path: Path, updates: dict[str, int]):
    """Patch PMM 0002 int32 frame markers reported by inspect['timing']['markers'] (e.g. cursor, m0/last)."""
    insp = cli("inspect", pmm_path, 932)
    by_track = {m["track"]: m for m in insp["timing"]["markers"]}
    raw = bytearray(pmm_path.read_bytes())
    for track_key, new_frame in updates.items():
        m = by_track[track_key]
        cur_val = struct.unpack_from("<i", raw, m["offset"])[0]
        assert cur_val == m["frame"], (track_key, cur_val, m)
        struct.pack_into("<i", raw, m["offset"], new_frame)
    pmm_path.write_bytes(raw)


def patch_camera_parent_in_pmm(pmm_path: Path, actor_idx: int, bone_idx: int):
    """Patch PMM 0002 camera keyframes (initial + non-initial) to mount camera to (actor_idx, bone_idx)."""
    insp = cli("inspect", pmm_path, 932)
    cam_keys = next(t["keys"] for t in insp["timing"]["tracks"] if t["track"] == "camera")
    raw = bytearray(pmm_path.read_bytes())
    for k in cam_keys:
        parent_off = k["offset"] + (40 if k["frame"] == 0 else 44)
        cur_model, cur_bone = struct.unpack_from("<2i", raw, parent_off)
        assert (cur_model, cur_bone) == (-1, -1), (k, cur_model, cur_bone)
        struct.pack_into("<2i", raw, parent_off, actor_idx, bone_idx)
    pmm_path.write_bytes(raw)


def import_book(
    folder: Path,
    pmm_path: Path,
    book_name: str,
    *,
    tracks: list[str],
    end: int,
    cuts: list[int] | None = None,
    actor: int = 0,
    actors: list[int] | None = None,
    prefix: tuple = (),
    canaries: tuple[bytes, ...] = (),
) -> Path:
    scope_dict: dict = dict(actor=actor, start=0, end=end, tracks=tracks, locks=[])
    if cuts:
        scope_dict["cuts"] = cuts
    if actors is not None:
        scope_dict["actors"] = actors
    scope_path = save_json(folder / f"{book_name}_scope.json", scope_dict)
    book_path = folder / f"{book_name}.ydlp"
    cli(*prefix, "import", pmm_path, 932, scope_path, book_path, canaries=canaries)
    return book_path


# =====================================================================
# SUITE 1 — observe.anatomy
# =====================================================================
def suite_1_anatomy():
    d = out / "s1_anatomy"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # 1a: Clean rest + natural elbow/knee flexion on A-pose, T-pose, and oblique LocalAxis 0x0800
    for pose in ("a_pose", "t_pose", "oblique_local_axis"):
        pmx_path = d / f"clean_{pose}.pmx"
        pmx_path.write_bytes(build_humanoid_pmx(f"Clean_{pose}", pose=pose, with_ik=False))

        # Natural forward elbow flexion (+35 deg around pure arm-plane hinge) and natural backward knee bend (-35 deg X)
        elbow_q = (
            axis_angle_quat((0.0, 1.0, 0.0), 35.0)
            if pose == "t_pose"
            else axis_angle_quat(LEFT_ELBOW_HINGE_A, 35.0)
        )
        pmm_path = d / f"clean_{pose}.pmm"
        cli(
            "init-pmm",
            save_json(
                d / f"r_clean_{pose}.json",
                dict(
                    codepage=932,
                    endFrame=20,
                    seedEndFrameKeys=True,
                    actors=[
                        dict(
                            path=pmx_path.name,
                            boneKeys=[
                                dict(bone=13, frame=8,  rotationDeg=[0.0, 0.0, 20.0]),
                                dict(bone=13, frame=16, rotationDeg=[0.0, 0.0, 0.0]),
                                dict(bone=14, frame=4,  rotationQuat=[0.0, 0.0, 0.0, 1.0]),
                                dict(bone=14, frame=10, rotationQuat=elbow_q),
                                dict(bone=14, frame=16, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
                                dict(bone=21, frame=4,  rotationDeg=[0.0, 0.0, 0.0]),
                                dict(bone=21, frame=10, rotationDeg=[-35.0, 0.0, 0.0]),
                                dict(bone=21, frame=16, rotationDeg=[0.0, 0.0, 0.0]),
                            ],
                        )
                    ],
                ),
            ),
            pmm_path,
        )
        book = import_book(d, pmm_path, f"clean_{pose}", tracks=["m0/b0", "m0/b1", "m0/b14", "m0/b21"], end=21)
        obs = cli(
            "observe",
            book,
            save_json(
                d / f"obs_clean_{pose}.json",
                dict(
                    actor=0,
                    tracks=["m0/b0", "m0/b14", "m0/b21"],
                    start=0,
                    end=20,
                    anatomy=dict(autoBind=True, detail=(pose == "a_pose")),
                ),
            ),
        )
        anat = obs["anatomy"]
        assert anat["summary"]["warningCount"] == 0, (pose, anat)
        assert anat["summary"]["errorCount"] == 0, (pose, anat)
        assert anat["intervals"] == [], (pose, anat)
        assert anat["rig"]["scale"] > 0 and anat["rig"]["legLength"] > 0 and anat["rig"]["torsoLength"] > 0, anat["rig"]
        assert anat["summary"]["boundRoleCount"] >= 20, anat["summary"]
        if pose == "a_pose":
            assert isinstance(anat.get("samples"), list) and len(anat["samples"]) == 20, anat.keys()
    passed("Suite 1a: observe.anatomy clean rest + natural flexion on A-pose, T-pose, and oblique LocalAxis 0x0800")

    # 1b: Disaster animation detecting ALL 11 anatomy violation codes:
    #     PELVIS_COLLAPSE, PELVIS_HORIZONTAL_OFFSET, SPINE_OVERFLEX, NECK_OVEREXTEND,
    #     ELBOW_NON_HINGE, ELBOW_GIMBAL_FLIP, ELBOW_HYPEREXTENSION,
    #     KNEE_NON_HINGE, KNEE_GIMBAL_FLIP, KNEE_HYPEREXTENSION, UPPER_ARM_EXTREME_ANGLE
    dis_pmx = d / "disaster_rig.pmx"
    dis_pmx.write_bytes(build_humanoid_pmx("DisasterActor", pose="a_pose", with_ik=True))

    elbow_twist_q = axis_angle_quat(LEFT_ARM_SHAFT_A, 55.0)
    elbow_flip_q = axis_angle_quat((0.0, 1.0, 0.0), 178.0)
    elbow_hyper_q = axis_angle_quat(LEFT_ELBOW_HINGE_A, -40.0)

    bone_keys = [
        # Window 1 (f4..8): Pelvis collapse (-8.4u drop while foot IK keeps ankles near floor)
        dict(bone=1, frame=2,  position=[0.0,  0.0, 0.0]),
        dict(bone=1, frame=4,  position=[0.0, -8.4, 0.0]),
        dict(bone=1, frame=8,  position=[0.0, -8.4, 0.0]),
        # Window 2 (f11..15): Pelvis horizontal offset (+5.5u CoM drift away from grounded feet)
        dict(bone=1, frame=10, position=[0.0,  0.0, 0.0]),
        dict(bone=1, frame=11, position=[5.5, -1.5, 0.0]),
        dict(bone=1, frame=15, position=[5.5, -1.5, 0.0]),
        dict(bone=1, frame=17, position=[0.0,  0.0, 0.0]),

        # Window 3 (f18..22): Spine overflex (-65 deg), neck overextend (+45 deg), upper arm extreme (150 deg)
        dict(bone=5,  frame=17, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=5,  frame=19, rotationDeg=[-65.0, 0.0, 0.0]),
        dict(bone=5,  frame=22, rotationDeg=[-65.0, 0.0, 0.0]),
        dict(bone=5,  frame=24, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=7,  frame=17, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=7,  frame=19, rotationDeg=[45.0, 0.0, 0.0]),
        dict(bone=7,  frame=22, rotationDeg=[45.0, 0.0, 0.0]),
        dict(bone=7,  frame=24, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=17, frame=17, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=17, frame=19, rotationDeg=[0.0, 0.0, 150.0]),
        dict(bone=17, frame=22, rotationDeg=[0.0, 0.0, 150.0]),
        dict(bone=17, frame=24, rotationDeg=[0.0, 0.0, 0.0]),

        # Window 4 (f25..29): Elbow non-hinge twist (55 deg around arm shaft)
        dict(bone=14, frame=24, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
        dict(bone=14, frame=26, rotationQuat=elbow_twist_q),
        dict(bone=14, frame=29, rotationQuat=elbow_twist_q),
        dict(bone=14, frame=30, rotationQuat=[0.0, 0.0, 0.0, 1.0]),

        # Window 5 (f32..36): Elbow ~180 deg gimbal flip
        dict(bone=14, frame=31, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
        dict(bone=14, frame=32, rotationQuat=elbow_flip_q),
        dict(bone=14, frame=36, rotationQuat=elbow_flip_q),
        dict(bone=14, frame=38, rotationQuat=[0.0, 0.0, 0.0, 1.0]),

        # Window 6 (f40..44, with leg IK off at f39): Knee non-hinge twist (45 deg Y) & knee gimbal flip (178 deg)
        dict(bone=21, frame=39, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=21, frame=41, rotationDeg=[0.0, 45.0, 0.0]),
        dict(bone=21, frame=44, rotationDeg=[0.0, 45.0, 0.0]),
        dict(bone=21, frame=45, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=25, frame=39, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=25, frame=41, rotationDeg=[178.0, 0.0, 0.0]),
        dict(bone=25, frame=44, rotationDeg=[178.0, 0.0, 0.0]),
        dict(bone=25, frame=46, rotationDeg=[0.0, 0.0, 0.0]),

        # Window 7 (f47..50): Elbow hyperextension (-40 deg backward) & knee hyperextension (+40 deg forward)
        dict(bone=14, frame=46, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
        dict(bone=14, frame=47, rotationQuat=elbow_hyper_q),
        dict(bone=14, frame=50, rotationQuat=elbow_hyper_q),
        dict(bone=14, frame=52, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
        dict(bone=21, frame=46, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=21, frame=47, rotationDeg=[40.0, 0.0, 0.0]),
        dict(bone=21, frame=50, rotationDeg=[40.0, 0.0, 0.0]),
        dict(bone=21, frame=52, rotationDeg=[0.0, 0.0, 0.0]),
    ]

    dis_pmm = d / "disaster.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_disaster.json",
            dict(
                codepage=932,
                endFrame=54,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path=dis_pmx.name,
                        boneKeys=bone_keys,
                        stateKeys=[
                            dict(frame=39, ik={"左足ＩＫ": False, "右足ＩＫ": False}),
                        ],
                    )
                ],
            ),
        ),
        dis_pmm,
    )
    dis_book = import_book(d, dis_pmm, "disaster", tracks=["m0/b0", "m0/b1", "m0/b5", "m0/b7", "m0/b14", "m0/b17"], end=55)
    dis_obs = cli(
        "observe",
        dis_book,
        save_json(
            d / "obs_disaster.json",
            dict(actor=0, tracks=["m0/b0", "m0/b1"], start=0, end=54, anatomy=dict(autoBind=True)),
        ),
    )
    dis_anat = dis_obs["anatomy"]
    found_codes = {iv["code"] for iv in dis_anat["intervals"]}
    required_codes = {
        "PELVIS_COLLAPSE",
        "PELVIS_HORIZONTAL_OFFSET",
        "SPINE_OVERFLEX",
        "NECK_OVEREXTEND",
        "ELBOW_NON_HINGE",
        "ELBOW_GIMBAL_FLIP",
        "ELBOW_HYPEREXTENSION",
        "KNEE_NON_HINGE",
        "KNEE_GIMBAL_FLIP",
        "KNEE_HYPEREXTENSION",
        "UPPER_ARM_EXTREME_ANGLE",
    }
    assert required_codes.issubset(found_codes), (required_codes - found_codes, found_codes)
    assert dis_anat["summary"]["warningCount"] + dis_anat["summary"]["errorCount"] >= len(required_codes), dis_anat["summary"]
    for iv in dis_anat["intervals"]:
        for req_k in ("code", "severity", "role", "track", "start", "end", "frameCount", "peakFrame", "peakValue", "limit"):
            assert req_k in iv, (req_k, iv)
    passed("Suite 1b: observe.anatomy disaster animation detects all 11 anatomical violation codes")

    # 1c: Explicit rig override + partial skeleton reporting unknownRoles honestly
    part_pmx = d / "partial.pmx"
    part_pmx.write_bytes(build_partial_skeleton_pmx("PartialActor"))
    part_pmm = d / "partial.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_partial.json",
            dict(
                codepage=932,
                endFrame=12,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path=part_pmx.name,
                        boneKeys=[
                            dict(bone=2, frame=4, rotationDeg=[-65.0, 0.0, 0.0]),
                            dict(bone=2, frame=8, rotationDeg=[-65.0, 0.0, 0.0]),
                            dict(bone=2, frame=10, rotationDeg=[0.0, 0.0, 0.0]),
                        ],
                    )
                ],
            ),
        ),
        part_pmm,
    )
    part_book = import_book(d, part_pmm, "partial", tracks=["m0/b0", "m0/b1", "m0/b2", "m0/b3", "m0/b4"], end=13)
    part_obs = cli(
        "observe",
        part_book,
        save_json(
            d / "obs_partial.json",
            dict(
                actor=0,
                tracks=["m0/b1", "m0/b2"],
                start=0,
                end=12,
                anatomy=dict(
                    autoBind=False,
                    rig=dict(pelvis="m0/b1", spine="m0/b2", neck="m0/b3", head="m0/b4"),
                ),
            ),
        ),
    )
    part_anat = part_obs["anatomy"]
    assert part_anat["summary"]["boundRoleCount"] == 4, part_anat["summary"]
    assert part_anat["summary"]["unknownRoleCount"] > 0, part_anat["summary"]
    unk = set(part_anat["rig"]["unknownRoles"])
    assert {"leftElbow", "leftKnee", "leftAnkle", "rightUpperArm"}.issubset(unk), unk
    part_codes = {iv["code"] for iv in part_anat["intervals"]}
    assert "SPINE_OVERFLEX" in part_codes, part_codes
    passed("Suite 1c: observe.anatomy explicit rig override & honest partial-skeleton unknownRoles")

    # 1d (R1 regression): Drooped A-pose elbow (no LocalAxis) 90 deg natural bend + A-stance knee -60 deg X,
    #     plus combined spine 80 deg lateral roll / -15 deg pitch & neck 75 deg yaw / 35 deg lateral tilt (0 pitch)
    #     -> 0 warnings, 0 errors, NO false SPINE_OVERFLEX / NECK_OVEREXTEND / ELBOW_NON_HINGE / KNEE_NON_HINGE!
    r1_pmx = d / "r1_drooped_astance.pmx"
    r1_pmx.write_bytes(build_drooped_a_stance_pmx("R1DroopedActor"))
    # Forearm v2 = (2.0, -1.5, -0.1); pure forward-flexion hinge = normalize(cross(v2, (0, 0, -1))) = (0.6, 0.8, 0.0)
    q_elbow_90 = axis_angle_quat((0.6, 0.8, 0.0), 90.0)
    # Spine: pitch -15 deg then roll 80 deg laterally (buggy atan2(-z, y) saw 57.1 deg > 52 deg!)
    q_spine_roll_pitch = quat_mul(
        axis_angle_quat((0.0, 0.0, 1.0), 80.0),
        axis_angle_quat((1.0, 0.0, 0.0), -15.0),
    )
    # Neck: 75 deg yaw + 35 deg lateral tilt, 0 deg pitch (buggy world-sagittal saw 34.1 deg > 32 deg!)
    q_neck_yaw_tilt = quat_mul(
        axis_angle_quat((0.0, 1.0, 0.0), 75.0),
        axis_angle_quat((0.0, 0.0, 1.0), 35.0),
    )
    r1_pmm = d / "r1_anatomy.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_r1_anatomy.json",
            dict(
                codepage=932,
                endFrame=22,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path=r1_pmx.name,
                        boneKeys=[
                            # Window 1 (f3..8): Drooped A-pose 90 deg elbow bend + A-stance -60 deg X knee bend
                            dict(bone=14, frame=2,  rotationQuat=[0.0, 0.0, 0.0, 1.0]),
                            dict(bone=14, frame=5,  rotationQuat=q_elbow_90),
                            dict(bone=14, frame=8,  rotationQuat=q_elbow_90),
                            dict(bone=14, frame=10, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
                            dict(bone=21, frame=2,  rotationDeg=[0.0, 0.0, 0.0]),
                            dict(bone=21, frame=5,  rotationDeg=[-60.0, 0.0, 0.0]),
                            dict(bone=21, frame=8,  rotationDeg=[-60.0, 0.0, 0.0]),
                            dict(bone=21, frame=10, rotationDeg=[0.0, 0.0, 0.0]),
                            # Window 2 (f13..18): Combined spine 80 deg roll + -15 deg pitch & neck 75 deg yaw + 35 deg tilt
                            dict(bone=5,  frame=12, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
                            dict(bone=5,  frame=15, rotationQuat=q_spine_roll_pitch),
                            dict(bone=5,  frame=18, rotationQuat=q_spine_roll_pitch),
                            dict(bone=5,  frame=20, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
                            dict(bone=7,  frame=12, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
                            dict(bone=7,  frame=15, rotationQuat=q_neck_yaw_tilt),
                            dict(bone=7,  frame=18, rotationQuat=q_neck_yaw_tilt),
                            dict(bone=7,  frame=20, rotationQuat=[0.0, 0.0, 0.0, 1.0]),
                        ],
                    )
                ],
            ),
        ),
        r1_pmm,
    )
    r1_book = import_book(d, r1_pmm, "r1_anatomy", tracks=["m0/b5", "m0/b7", "m0/b14", "m0/b21"], end=23)
    r1_obs = cli(
        "observe",
        r1_book,
        save_json(
            d / "obs_r1_anatomy.json",
            dict(actor=0, tracks=["m0/b5", "m0/b7", "m0/b14", "m0/b21"], start=0, end=22, anatomy=dict(autoBind=True)),
        ),
    )
    r1_anat = r1_obs["anatomy"]
    assert r1_anat["summary"]["warningCount"] == 0, r1_anat
    assert r1_anat["summary"]["errorCount"] == 0, r1_anat
    assert r1_anat["intervals"] == [], r1_anat

    # 1d-R2: Severe inverted -150 deg spine pitch & 180 deg neck flip MUST still trigger error-severity
    #        SPINE_OVERFLEX and NECK_OVEREXTEND (proving full 0..180 deg hemisphere coverage without asin aliasing)
    inv_pmm = d / "r2_anatomy_inverted.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_r2_anatomy_inverted.json",
            dict(
                codepage=932,
                endFrame=10,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path=r1_pmx.name,
                        boneKeys=[
                            dict(bone=5, frame=2, rotationDeg=[0.0, 0.0, 0.0]),
                            dict(bone=5, frame=4, rotationDeg=[-150.0, 0.0, 0.0]),
                            dict(bone=5, frame=7, rotationDeg=[-150.0, 0.0, 0.0]),
                            dict(bone=5, frame=9, rotationDeg=[0.0, 0.0, 0.0]),
                            dict(bone=7, frame=2, rotationDeg=[0.0, 0.0, 0.0]),
                            dict(bone=7, frame=4, rotationDeg=[180.0, 0.0, 0.0]),
                            dict(bone=7, frame=7, rotationDeg=[180.0, 0.0, 0.0]),
                            dict(bone=7, frame=9, rotationDeg=[0.0, 0.0, 0.0]),
                        ],
                    )
                ],
            ),
        ),
        inv_pmm,
    )
    inv_book = import_book(d, inv_pmm, "r2_anatomy_inverted", tracks=["m0/b5", "m0/b7"], end=11)
    inv_anat = cli(
        "observe",
        inv_book,
        save_json(
            d / "obs_r2_anatomy_inverted.json",
            dict(actor=0, tracks=["m0/b5", "m0/b7"], start=0, end=10, anatomy=dict(autoBind=True)),
        ),
    )["anatomy"]
    inv_errors = {iv["code"] for iv in inv_anat["intervals"] if iv["severity"] == "error"}
    assert "SPINE_OVERFLEX" in inv_errors, (inv_errors, inv_anat)
    assert "NECK_OVEREXTEND" in inv_errors, (inv_errors, inv_anat)
    assert inv_anat["summary"]["errorCount"] >= 2, inv_anat["summary"]
    passed("Suite 1d (R1+R2): drooped A-pose/A-stance/roll+yaw clean (0 warnings) & inverted -150 deg spine / 180 deg neck -> errors")


# =====================================================================
# SUITE 2 — observe.floor + observe.selfCollision
# =====================================================================
def suite_2_floor_and_self_collision():
    d = out / "s2_floor_selfcol"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    hero_pmx = d / "hero.pmx"
    hero_pmx.write_bytes(build_humanoid_pmx("S2Actor", pose="a_pose", with_ik=False))
    # Prop box placed where left hand swings at +55 deg Y rotation: (3.845, 10.972, -3.563),
    # completely clear of rest hand at (5.700, 10.972, 0.0)!
    prop_pmx = d / "prop.pmx"
    prop_pmx.write_bytes(build_prop_box_pmx("S2Prop", 2.6, 5.1, 9.7, 12.2, -4.8, -2.3))

    # 2a: Clean standing/grounded pose -> 0 floor warnings, 0 selfCollision warnings
    clean_pmm = d / "clean_ground.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_clean_ground.json",
            dict(
                codepage=932,
                endFrame=20,
                seedEndFrameKeys=True,
                actors=[
                    dict(path=hero_pmx.name),
                    dict(path=prop_pmx.name),
                ],
            ),
        ),
        clean_pmm,
    )
    clean_book = import_book(d, clean_pmm, "clean_ground", tracks=["m0/b0", "m0/b22", "m0/b26"], end=21)
    clean_obs = cli(
        "observe",
        clean_book,
        save_json(
            d / "obs_clean_ground.json",
            dict(
                actor=0,
                tracks=["m0/b0", "m0/b22", "m0/b26"],
                start=0,
                end=20,
                floor=dict(floorY=0.0, autoBind=True),
                selfCollision=dict(autoBind=True, targetProps=[1], step=2),
            ),
        ),
    )
    fl_clean = clean_obs["floor"]
    sc_clean = clean_obs["selfCollision"]
    assert fl_clean["summary"]["warningCount"] == 0, fl_clean
    assert fl_clean["summary"]["penetrationIntervals"] == 0, fl_clean
    assert fl_clean["summary"]["floatIntervals"] == 0, fl_clean
    assert fl_clean["summary"]["slideIntervals"] == 0, fl_clean
    close(fl_clean["summary"]["minFootY"], 0.0, eps=0.05)
    assert sc_clean["summary"]["warningCount"] == 0, sc_clean
    assert sc_clean["summary"]["selfIntervals"] == 0 and sc_clean["summary"]["propIntervals"] == 0, sc_clean
    passed("Suite 2a: observe.floor & observe.selfCollision clean grounded pose reports 0 warnings")

    # 2b: Broken pose triggering FOOT_FLOOR_PENETRATION, SUSTAINED_FLOAT, GROUNDED_FOOT_SLIDE,
    #     SELF_COLLISION_PENETRATION, and PROP_PENETRATION
    slide_keys = [dict(bone=0, frame=35 + i, position=[0.8 * i, 0.0, 0.0]) for i in range(9)]
    broken_keys = [
        # Window A (f2..8): Foot floor penetration (-0.5u)
        dict(bone=0, frame=1,  position=[0.0,  0.0, 0.0]),
        dict(bone=0, frame=2,  position=[0.0, -0.5, 0.0]),
        dict(bone=0, frame=8,  position=[0.0, -0.5, 0.0]),
        dict(bone=0, frame=10, position=[0.0,  0.0, 0.0]),

        # Window B (f12..32): Sustained float (+1.5u for 20f >= 12f)
        dict(bone=0, frame=11, position=[0.0,  0.0, 0.0]),
        dict(bone=0, frame=12, position=[0.0,  1.5, 0.0]),
        dict(bone=0, frame=32, position=[0.0,  1.5, 0.0]),
        dict(bone=0, frame=34, position=[0.0,  0.0, 0.0]),

        # Window C (f35..43): Grounded foot slide (+0.8u/frame at y=0.0)
        *slide_keys,
        dict(bone=0, frame=45, position=[0.0,  0.0, 0.0]),
        dict(bone=0, frame=61, position=[0.0,  0.0, 0.0]),

        # Window D (f46..52): Right hand driven deep into torso box b5 (center (+0.22, 10.95, 0.0))
        dict(bone=17, frame=45, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=17, frame=46, rotationDeg=[0.0, 0.0, 45.0]),
        dict(bone=17, frame=52, rotationDeg=[0.0, 0.0, 45.0]),
        dict(bone=17, frame=54, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=18, frame=45, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=18, frame=46, rotationDeg=[0.0, 0.0, 115.0]),
        dict(bone=18, frame=52, rotationDeg=[0.0, 0.0, 115.0]),
        dict(bone=18, frame=54, rotationDeg=[0.0, 0.0, 0.0]),

        # Window E (f55..61): Left hand driven deep into Actor 1 prop box
        dict(bone=13, frame=54, rotationDeg=[0.0, 0.0, 0.0]),
        dict(bone=13, frame=55, rotationDeg=[0.0, 55.0, 0.0]),
        dict(bone=13, frame=61, rotationDeg=[0.0, 55.0, 0.0]),
    ]

    broken_pmm = d / "broken_ground.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_broken_ground.json",
            dict(
                codepage=932,
                endFrame=62,
                seedEndFrameKeys=True,
                actors=[
                    dict(path=hero_pmx.name, boneKeys=broken_keys),
                    dict(path=prop_pmx.name),
                ],
            ),
        ),
        broken_pmm,
    )
    broken_book = import_book(d, broken_pmm, "broken_ground", tracks=["m0/b0", "m0/b13", "m0/b17", "m0/b18"], end=63)
    broken_obs = cli(
        "observe",
        broken_book,
        save_json(
            d / "obs_broken_ground.json",
            dict(
                actor=0,
                tracks=["m0/b0", "m0/b15", "m0/b19"],
                start=0,
                end=62,
                floor=dict(floorY=0.0, autoBind=True, step=1),
                selfCollision=dict(autoBind=True, targetProps=[1], step=2, penetrationDepth=0.15),
            ),
        ),
    )
    fl_bad = broken_obs["floor"]
    sc_bad = broken_obs["selfCollision"]
    fl_codes = {iv["code"] for iv in fl_bad["intervals"]}
    sc_codes = {iv["code"] for iv in sc_bad["intervals"]}

    assert {"FOOT_FLOOR_PENETRATION", "SUSTAINED_FLOAT", "GROUNDED_FOOT_SLIDE"}.issubset(fl_codes), (fl_codes, fl_bad)
    assert fl_bad["summary"]["penetrationIntervals"] >= 1, fl_bad["summary"]
    assert fl_bad["summary"]["floatIntervals"] >= 1, fl_bad["summary"]
    assert fl_bad["summary"]["slideIntervals"] >= 1, fl_bad["summary"]
    assert fl_bad["summary"]["minFootY"] <= -0.45, fl_bad["summary"]

    assert {"SELF_COLLISION_PENETRATION", "PROP_PENETRATION"}.issubset(sc_codes), (sc_codes, sc_bad)
    assert sc_bad["summary"]["selfIntervals"] >= 1, sc_bad["summary"]
    assert sc_bad["summary"]["propIntervals"] >= 1, sc_bad["summary"]
    assert sc_bad["summary"]["peakDepth"] >= 0.15, sc_bad["summary"]
    passed("Suite 2b: observe.floor & observe.selfCollision detect all 5 floor/self/prop violation codes")

    # 2c (R1 regression): Synthetic D-bone (AppendRotate flags=0x011A) foot rig where 左足首/右足首 have 0 verts
    #     and 左足首D/右足首D own the shoe boxes; lifting ONLY left leg +0.5u at f=5 while right foot stays planted
    #     must track feet individually (NOT "foot bone roles unknown") with 0 false GROUNDED_FOOT_SLIDE!
    dbone_pmx = d / "dbone_foot.pmx"
    dbone_pmx.write_bytes(build_dbone_foot_pmx("R1DBoneFoot"))
    dbone_pmm = d / "dbone_foot.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_dbone_foot.json",
            dict(
                codepage=932,
                endFrame=12,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path=dbone_pmx.name,
                        boneKeys=[
                            dict(bone=6, frame=4,  position=[0.0, 0.0, 0.0]),
                            dict(bone=6, frame=5,  position=[0.0, 0.5, 0.0]),
                            dict(bone=6, frame=8,  position=[0.0, 0.5, 0.0]),
                            dict(bone=6, frame=10, position=[0.0, 0.0, 0.0]),
                        ],
                    )
                ],
            ),
        ),
        dbone_pmm,
    )
    dbone_book = import_book(d, dbone_pmm, "dbone_foot", tracks=["m0/b0", "m0/b6", "m0/b8", "m0/b11"], end=13)
    dbone_obs = cli(
        "observe",
        dbone_book,
        save_json(
            d / "obs_dbone_foot.json",
            dict(actor=0, tracks=["m0/b0", "m0/b6"], start=0, end=12, floor=dict(floorY=0.0, autoBind=True, step=1)),
        ),
    )
    fl_db = dbone_obs["floor"]
    unknown_notes = " ".join(str(x) for x in (fl_db.get("unknown") or []))
    assert "foot bone roles unknown" not in unknown_notes.lower(), fl_db
    db_codes = {iv["code"] for iv in fl_db["intervals"]}
    assert "GROUNDED_FOOT_SLIDE" not in db_codes, (db_codes, fl_db)
    assert fl_db["summary"]["slideIntervals"] == 0 and fl_db["summary"]["warningCount"] == 0, fl_db
    passed("Suite 2c (R1): D-bone (AppendRotate) foot rig tracks per-foot meshes with 0 false GROUNDED_FOOT_SLIDE")


# =====================================================================
# SUITE 3 — observe.physics (Pure CPU Headless BepuMmd)
# =====================================================================
def suite_3_physics():
    d = out / "s3_physics"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # 3a: No-dynamic-bodies model -> status == "no_dynamic_bodies", warningCount == 0
    static_pmx = d / "static_hero.pmx"
    static_pmx.write_bytes(build_humanoid_pmx("StaticHero", with_ik=False, with_physics_cloth=False))
    static_pmm = d / "static_hero.pmm"
    cli(
        "init-pmm",
        save_json(d / "r_static.json", dict(codepage=932, endFrame=15, seedEndFrameKeys=True, actors=[dict(path=static_pmx.name)])),
        static_pmm,
    )
    static_book = import_book(d, static_pmm, "static_hero", tracks=["m0/b0"], end=16)
    static_obs = cli(
        "observe",
        static_book,
        save_json(d / "obs_static.json", dict(actor=0, tracks=["m0/b0"], start=0, end=15, physics=dict(preRollFrames=10))),
        env=CPU_ENV,
    )
    p_static = static_obs["physics"]
    assert p_static["status"] == "no_dynamic_bodies", p_static
    assert p_static["backend"] == "BepuMmd", p_static
    assert p_static["dynamicBodyCount"] == 0, p_static
    assert p_static["summary"]["status"] == "no_dynamic_bodies" and p_static["summary"]["warningCount"] == 0, p_static
    assert p_static["intervals"] == [], p_static
    passed("Suite 3a: observe.physics no-dynamic-bodies model reports status='no_dynamic_bodies', 0 warnings")

    # 3b: Synthetic dynamic cloth chain PMX at calm rest with preRollFrames=15
    cloth_pmx = d / "cloth_hero.pmx"
    cloth_pmx.write_bytes(build_humanoid_pmx("ClothHero", with_ik=False, with_physics_cloth=True))
    calm_pmm = d / "calm_cloth.pmm"
    cli(
        "init-pmm",
        save_json(d / "r_calm.json", dict(codepage=932, endFrame=20, seedEndFrameKeys=True, actors=[dict(path=cloth_pmx.name)])),
        calm_pmm,
    )
    calm_book = import_book(d, calm_pmm, "calm_cloth", tracks=["m0/b0", "m0/b5"], end=21)
    calm_obs = cli(
        "observe",
        calm_book,
        save_json(d / "obs_calm.json", dict(actor=0, tracks=["m0/b0"], start=0, end=20, physics=dict(preRollFrames=15, floorY=0.0))),
        env=CPU_ENV,
    )
    p_calm = calm_obs["physics"]
    assert p_calm["status"] == "simulated", p_calm
    assert p_calm["backend"] == "BepuMmd", p_calm
    assert p_calm["dynamicBodyCount"] >= 1, p_calm
    assert p_calm["summary"]["status"] == "simulated" and p_calm["summary"]["warningCount"] == 0, p_calm
    assert p_calm["intervals"] == [], p_calm
    passed("Suite 3b: observe.physics pure CPU headless BepuMmd calm cloth chain -> simulated, 0 warnings")

    # 3c: Hard cut teleport (scope.cuts at frame 20, actor teleports +20u at frame 21)
    cut_pmm = d / "cut_teleport.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_cut.json",
            dict(
                codepage=932,
                endFrame=35,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path=cloth_pmx.name,
                        boneKeys=[
                            dict(bone=0, frame=20, position=[0.0, 0.0, 0.0]),
                            dict(bone=0, frame=21, position=[20.0, 0.0, 0.0]),
                            dict(bone=0, frame=35, position=[20.0, 0.0, 0.0]),
                        ],
                    )
                ],
                camera=dict(
                    lookAt=[0.0, 10.0, 0.0],
                    distance=-28.0,
                    fov=35,
                    keys=[
                        dict(frame=20, lookAt=[0.0, 10.0, 0.0], distance=-28.0, fov=35),
                        dict(frame=21, lookAt=[20.0, 10.0, 0.0], distance=-28.0, fov=35),
                        dict(frame=35, lookAt=[20.0, 10.0, 0.0], distance=-28.0, fov=35),
                    ],
                ),
            ),
        ),
        cut_pmm,
    )
    cut_book = import_book(d, cut_pmm, "cut_teleport", tracks=["m0/b0", "camera"], end=36, cuts=[20])
    cut_obs = cli(
        "observe",
        cut_book,
        save_json(d / "obs_cut.json", dict(actor=0, tracks=["m0/b0"], start=10, end=30, physics=dict(preRollFrames=15))),
        env=CPU_ENV,
    )
    p_cut = cut_obs["physics"]
    assert p_cut["status"] == "simulated", p_cut
    exempt_set = set(p_cut["exemptFrames"])
    assert {19, 20, 21}.issubset(exempt_set), (p_cut["exemptFrames"], p_cut["summary"])
    assert p_cut["summary"]["exemptFrameCount"] >= 3, p_cut["summary"]
    # Verify NO false-positive velocity spike on the cut frames 19..21
    for iv in p_cut["intervals"]:
        if iv["code"] == "PHYSICS_VELOCITY_SPIKE":
            assert not (iv["start"] <= 21 and iv["end"] > 19), iv
    passed("Suite 3c: observe.physics hard-cut teleport exempts frames 19..21 without cut velocity false positive")

    # 3d: Extreme violent oscillation (sub-teleport step < 5.0u + high torso whip) + smooth floor plunge (3u/f steps)
    violent_keys = [
        # Violent whip on frames 4..12: <= 4.2u/frame root shift (< 5.0u RootTeleportThreshold) + 120 deg/frame torso spin
        dict(bone=0, frame=4,  position=[0.0,  0.0, 0.0]),
        dict(bone=0, frame=5,  position=[4.2,  0.0, 0.0]),
        dict(bone=0, frame=6,  position=[0.0,  0.0, 0.0]),
        dict(bone=0, frame=7,  position=[-4.2, 0.0, 0.0]),
        dict(bone=0, frame=8,  position=[0.0,  0.0, 0.0]),
        dict(bone=0, frame=9,  position=[4.2,  0.0, 0.0]),
        dict(bone=0, frame=10, position=[0.0,  0.0, 0.0]),
        dict(bone=0, frame=11, position=[-4.2, 0.0, 0.0]),
        dict(bone=0, frame=12, position=[0.0,  0.0, 0.0]),

        dict(bone=5, frame=4,  rotationDeg=[0.0,    0.0,  0.0]),
        dict(bone=5, frame=5,  rotationDeg=[0.0,  110.0, 40.0]),
        dict(bone=5, frame=6,  rotationDeg=[0.0, -110.0, -40.0]),
        dict(bone=5, frame=7,  rotationDeg=[0.0,  110.0, 40.0]),
        dict(bone=5, frame=8,  rotationDeg=[0.0, -110.0, -40.0]),
        dict(bone=5, frame=9,  rotationDeg=[0.0,  110.0, 40.0]),
        dict(bone=5, frame=10, rotationDeg=[0.0, -110.0, -40.0]),
        dict(bone=5, frame=11, rotationDeg=[0.0,    0.0,  0.0]),

        # Smooth floor plunge (3.0u/frame < 5.0u teleport threshold) down to y = -12.0 so cloth goes below floorY = 0.0
        dict(bone=0, frame=15, position=[0.0,   0.0, 0.0]),
        dict(bone=0, frame=16, position=[0.0,  -3.0, 0.0]),
        dict(bone=0, frame=17, position=[0.0,  -6.0, 0.0]),
        dict(bone=0, frame=18, position=[0.0,  -9.0, 0.0]),
        dict(bone=0, frame=19, position=[0.0, -12.0, 0.0]),
        dict(bone=0, frame=28, position=[0.0, -12.0, 0.0]),
    ]
    viol_pmm = d / "violent_cloth.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_violent.json",
            dict(codepage=932, endFrame=30, seedEndFrameKeys=True, actors=[dict(path=cloth_pmx.name, boneKeys=violent_keys)]),
        ),
        viol_pmm,
    )
    viol_book = import_book(d, viol_pmm, "violent_cloth", tracks=["m0/b0", "m0/b5"], end=31)
    viol_obs = cli(
        "observe",
        viol_book,
        save_json(
            d / "obs_violent.json",
            dict(actor=0, tracks=["m0/b0"], start=0, end=30, physics=dict(preRollFrames=10, floorY=0.0, maxVertexSpeed=3.5)),
        ),
        env=CPU_ENV,
    )
    p_viol = viol_obs["physics"]
    viol_codes = {iv["code"] for iv in p_viol["intervals"]}
    assert p_viol["status"] == "simulated", p_viol
    assert "PHYSICS_VELOCITY_SPIKE" in viol_codes, (viol_codes, p_viol["summary"])
    assert "PHYSICS_FLOOR_PENETRATION" in viol_codes, (viol_codes, p_viol["summary"])
    assert p_viol["summary"]["velocityIntervals"] >= 1, p_viol["summary"]
    assert p_viol["summary"]["floorPenetrationIntervals"] >= 1, p_viol["summary"]
    assert p_viol["summary"]["warningCount"] >= 2, p_viol["summary"]
    passed("Suite 3d: observe.physics violent whip & floor plunge detect PHYSICS_VELOCITY_SPIKE + PHYSICS_FLOOR_PENETRATION")

    # 3e (R1 regression): Gravity-displaced pendulum at start==0 -> preRollFrames=30 measurably settles/differs from preRollFrames=0
    pend_pmx = d / "pendulum_cloth.pmx"
    pend_pmx.write_bytes(build_pendulum_cloth_pmx("R1Pendulum"))
    pend_pmm = d / "pendulum_cloth.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_pendulum.json",
            dict(codepage=932, endFrame=10, seedEndFrameKeys=True, actors=[dict(path=pend_pmx.name)]),
        ),
        pend_pmm,
    )
    pend_book = import_book(d, pend_pmm, "pendulum_cloth", tracks=["m0/b0"], end=11)
    p_pre0 = cli(
        "observe",
        pend_book,
        save_json(
            d / "obs_pend_pre0.json",
            dict(actor=0, tracks=["m0/b0"], start=0, end=8, physics=dict(preRollFrames=0, floorY=10.0, detail=True)),
        ),
        env=CPU_ENV,
    )["physics"]
    p_pre30 = cli(
        "observe",
        pend_book,
        save_json(
            d / "obs_pend_pre30.json",
            dict(actor=0, tracks=["m0/b0"], start=0, end=8, physics=dict(preRollFrames=30, floorY=10.0, detail=True)),
        ),
        env=CPU_ENV,
    )["physics"]
    assert p_pre0["status"] == "simulated" and p_pre30["status"] == "simulated", (p_pre0, p_pre30)
    assert p_pre30["samples"] != p_pre0["samples"], "preRollFrames=30 at start=0 must measurably differ from preRollFrames=0"
    assert p_pre30["samples"][0]["maxFloorPenetration"] > p_pre0["samples"][0]["maxFloorPenetration"] + 0.05, (
        p_pre0["samples"][0],
        p_pre30["samples"][0],
    )
    passed("Suite 3e (R1): observe.physics preRollFrames=30 at start==0 measurably settles pendulum vs preRollFrames=0")

    if os.environ.get("YDL_RENDERER") == "modern-v2":
        # A static timeline lets us compare held pre-roll to normal playback from zero.
        side = d / "side.pmm"
        cli("init-pmm", save_json(d / "side.json", dict(
            codepage=932, endFrame=10, seedEndFrameKeys=True, actors=[dict(path=pend_pmx.name)],
            camera=dict(lookAt=[0, 10, 1], angleDeg=[0, 90, 0], distance=-12, fov=40))), side)
        frames = [0, 2, 10]
        poses = {}
        for count in (0, 10, 300):
            rendered = cli("render-frames", side, 932, save_json(d / f"warm_{count}.json", dict(
                frames=frames, width=480, height=360, preRollFrames=count, physicsMode="bepu")),
                d / f"warm_{count}", env=dict(os.environ))
            assert [f["frame"] for f in rendered["frames"]] == frames
            poses[count] = [f["sha256"] for f in rendered["frames"]]
        assert len({poses[n][0] for n in poses}) == 3, poses
        assert poses[10] == [poses[0][-1]] * 3, poses
        assert len(set(poses[300])) == 1, poses
        passed("Suite 3e: D3D12 pre-roll holds frame zero and preserves source frames")

    # The mesh's rest offset below the origin is not floor penetration.
    low_pmx = d / "low.pmx"
    low_pmx.write_bytes(build_pendulum_cloth_pmx("Low", bob_y=-0.5))
    low_pmm = d / "low.pmm"
    cli("init-pmm", save_json(d / "low.json", dict(codepage=932, endFrame=10, seedEndFrameKeys=True,
        actors=[dict(path=low_pmx.name)])), low_pmm)
    low_book = import_book(d, low_pmm, "low", tracks=["m0/b0"], end=11)
    low = cli("observe", low_book, save_json(d / "low_obs.json", dict(
        actor=0, tracks=["m0/b0"], start=0, end=1,
        physics=dict(preRollFrames=0, floorY=1.0, detail=True))), env=CPU_ENV)["physics"]
    sample = low["samples"][0]
    peak = next(i for i in low["intervals"] if i["code"] == "PHYSICS_FLOOR_PENETRATION")
    assert peak["peakValue"] == sample["maxFloorPenetration"] == 1.0, (peak, sample)
    passed("Suite 3e: floor interval peak excludes below-origin rest offset")

    # 3f (R1 regression): Non-colliding PMX rigid body group mask (group 0 mask=0xFFFD vs group 1 mask=0xFFFE)
    #     ribbon sagging into torso at calm rest -> 0 false PHYSICS_BODY_PENETRATION!
    mask_pmx = d / "noncolliding_mask.pmx"
    mask_pmx.write_bytes(build_noncolliding_mask_cloth_pmx("R1NonCollidingMask"))
    mask_pmm = d / "noncolliding_mask.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_noncolliding_mask.json",
            dict(codepage=932, endFrame=16, seedEndFrameKeys=True, actors=[dict(path=mask_pmx.name)]),
        ),
        mask_pmm,
    )
    mask_book = import_book(d, mask_pmm, "noncolliding_mask", tracks=["m0/b0"], end=17)
    p_mask = cli(
        "observe",
        mask_book,
        save_json(
            d / "obs_noncolliding_mask.json",
            dict(actor=0, tracks=["m0/b0"], start=0, end=15, physics=dict(preRollFrames=20, floorY=0.0)),
        ),
        env=CPU_ENV,
    )["physics"]
    mask_codes = {iv["code"] for iv in p_mask["intervals"]}
    assert p_mask["status"] == "simulated" and p_mask["dynamicBodyCount"] >= 1, p_mask
    assert "PHYSICS_BODY_PENETRATION" not in mask_codes, (mask_codes, p_mask)
    assert p_mask["summary"]["bodyPenetrationIntervals"] == 0, p_mask["summary"]
    passed("Suite 3f (R1): observe.physics respects PMX non-colliding group masks -> 0 false PHYSICS_BODY_PENETRATION")

    # 3g (R2 regression): Unseeded (seedEndFrameKeys: false) mid-animation whip stopping at f=10 (endFrame=25 via camera key)
    #     audited across [0, 22) with preRollFrames=15 -> post-motion cloth tail frames [12..20] still swing (> 0.05 speed)!
    tail_pmx = d / "low_damp_tail.pmx"
    tail_pmx.write_bytes(build_low_damp_tail_cloth_pmx("R2TailCloth"))
    tail_pmm = d / "unseeded_whip_tail.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_unseeded_whip_tail.json",
            dict(
                codepage=932,
                endFrame=25,
                seedEndFrameKeys=False,
                actors=[
                    dict(
                        path=tail_pmx.name,
                        boneKeys=[
                            dict(bone=1, frame=4,  rotationDeg=[0.0,   0.0,   0.0]),
                            dict(bone=1, frame=6,  rotationDeg=[0.0,  80.0,  35.0]),
                            dict(bone=1, frame=8,  rotationDeg=[0.0, -80.0, -35.0]),
                            dict(bone=1, frame=10, rotationDeg=[0.0,  80.0,  35.0]),
                        ],
                    )
                ],
                camera=dict(
                    lookAt=[0.0, 10.0, 0.0],
                    distance=-26.0,
                    fov=32,
                    keys=[dict(frame=25, lookAt=[0.0, 10.0, 0.0], distance=-26.0, fov=32)],
                ),
            ),
        ),
        tail_pmm,
    )
    tail_insp = cli("inspect", tail_pmm, 932)
    b1_frames = [k["frame"] for t in tail_insp["timing"]["tracks"] if t["track"] == "m0/b1" for k in t["keys"]]
    assert b1_frames[-1] == 10, b1_frames
    tail_book = import_book(d, tail_pmm, "unseeded_whip_tail", tracks=["m0/b0", "m0/b1"], end=26)
    p_tail = cli(
        "observe",
        tail_book,
        save_json(
            d / "obs_unseeded_whip_tail.json",
            dict(actor=0, tracks=["m0/b0", "m0/b1"], start=0, end=22, physics=dict(preRollFrames=15, detail=True)),
        ),
        env=CPU_ENV,
    )["physics"]
    assert p_tail["status"] == "simulated" and p_tail["dynamicBodyCount"] >= 1, p_tail
    tail_speeds = [(s["frame"], s["maxVertexSpeed"]) for s in p_tail["samples"] if 12 <= s["frame"] <= 20]
    assert len(tail_speeds) == 9, tail_speeds
    assert max(v for _, v in tail_speeds) > 0.05, ("post-motion cloth tail frozen!", tail_speeds)
    assert sum(1 for _, v in tail_speeds if v > 0.05) >= 4, ("post-motion cloth tail barely moved!", tail_speeds)
    passed("Suite 3g (R2): unseeded whip stopping at f=10 still simulates cloth tail across [12..20] (> 0.05 speed)")

    # 3h (R2 regression): PMM where CurrentFrame = 40 and LastFrame = 0 audited on [0, 30) with preRollFrames = 15
    #     -> exits 0 with status == "simulated"!
    cf_pmm = d / "current_frame_40_last_0.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_cf40_last0.json",
            dict(codepage=932, endFrame=0, seedEndFrameKeys=False, actors=[dict(path=cloth_pmx.name)]),
        ),
        cf_pmm,
    )
    patch_pmm_markers(cf_pmm, {"cursor": 40, "cursorText": 40})
    cf_insp = cli("inspect", cf_pmm, 932)
    cf_markers = {m["track"]: m["frame"] for m in cf_insp["timing"]["markers"]}
    assert cf_markers["cursor"] == 40 and cf_markers["m0/last"] == 0, cf_markers
    cf_book = import_book(d, cf_pmm, "cf40_last0", tracks=["m0/b0"], end=31)
    p_cf = cli(
        "observe",
        cf_book,
        save_json(
            d / "obs_cf40_last0.json",
            dict(actor=0, tracks=["m0/b0"], start=0, end=30, physics=dict(preRollFrames=15)),
        ),
        env=CPU_ENV,
    )["physics"]
    assert p_cf["status"] == "simulated" and p_cf["dynamicBodyCount"] >= 1, p_cf
    passed("Suite 3h (R2): PMM with CurrentFrame=40 & LastFrame=0 audits [0, 30) cleanly (status='simulated')")


# =====================================================================
# SUITE 4 — observe.fluidity
# =====================================================================
def suite_4_fluidity():
    d = out / "s4_fluidity"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    pmx_path = d / "fluid_hero.pmx"
    pmx_path.write_bytes(build_humanoid_pmx("FluidActor", pose="a_pose", with_ik=False, with_blink_morphs=True))

    # Split non-zero-slope pass-through curves per channel (all entry/exit slopes > 0.55)
    split_curves = dict(
        x=[35, 35, 92, 92],
        y=[42, 48, 84, 90],
        z=[30, 38, 95, 88],
        rotation=[40, 40, 87, 87],
    )
    # 4a: Clean human-like motion -> warningCount == 0
    clean_bone_keys = [
        # Monotonic multi-axis pass-through path on center (b1) with split per-channel pass-through curves
        dict(bone=1, frame=8,  position=[0.5, 0.15, 0.0], rotationDeg=[0.0,  4.0, 0.0], curves=split_curves),
        dict(bone=1, frame=16, position=[1.0, 0.30, 0.0], rotationDeg=[0.0,  8.0, 0.0], curves=split_curves),
        dict(bone=1, frame=24, position=[1.5, 0.45, 0.0], rotationDeg=[0.0, 12.0, 0.0], curves=split_curves),
        dict(bone=1, frame=32, position=[2.0, 0.60, 0.0], rotationDeg=[0.0, 16.0, 0.0], curves=split_curves),
        dict(bone=1, frame=40, position=[2.5, 0.75, 0.0], rotationDeg=[0.0, 20.0, 0.0], curves=split_curves),

        # Continuous breathing on spine (b5) every 12 frames so no dead-freeze ever occurs
        dict(bone=5, frame=12, rotationDeg=[ 1.5, 0.0, 0.0], curves=split_curves),
        dict(bone=5, frame=24, rotationDeg=[-1.0, 0.0, 0.0], curves=split_curves),
        dict(bone=5, frame=36, rotationDeg=[ 1.5, 0.0, 0.0], curves=split_curves),
        dict(bone=5, frame=48, rotationDeg=[-1.0, 0.0, 0.0], curves=split_curves),
        dict(bone=5, frame=60, rotationDeg=[ 1.5, 0.0, 0.0], curves=split_curves),
        dict(bone=5, frame=72, rotationDeg=[-1.0, 0.0, 0.0], curves=split_curves),
        dict(bone=5, frame=84, rotationDeg=[ 1.5, 0.0, 0.0], curves=split_curves),

        # Eyes (b9) lead head (b8) by 2 frames!
        dict(bone=9, frame=10, rotationDeg=[0.0,  0.0, 0.0], curves=split_curves),
        dict(bone=9, frame=14, rotationDeg=[0.0, 15.0, 0.0], curves=split_curves),
        dict(bone=8, frame=12, rotationDeg=[0.0,  0.0, 0.0], curves=split_curves),
        dict(bone=8, frame=18, rotationDeg=[0.0, 25.0, 0.0], curves=split_curves),

        # Staggered gentle arm gestures (different landing frames, no simultaneous landing)
        dict(bone=13, frame=26, rotationDeg=[0.0, 0.0, 12.0], curves=split_curves),
        dict(bone=17, frame=34, rotationDeg=[0.0, 0.0, -12.0], curves=split_curves),
    ]
    # Fast 4f natural blink on まばたき (f0): f20=0 -> f22=1 -> f24=0
    clean_morph_keys = [
        dict(morph=0, frame=20, weight=0.0),
        dict(morph=0, frame=22, weight=1.0),
        dict(morph=0, frame=24, weight=0.0),
    ]
    clean_pmm = d / "clean_fluid.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_clean_fluid.json",
            dict(
                codepage=932,
                endFrame=90,
                seedEndFrameKeys=True,
                actors=[dict(path=pmx_path.name, boneKeys=clean_bone_keys, morphKeys=clean_morph_keys)],
            ),
        ),
        clean_pmm,
    )
    clean_book = import_book(d, clean_pmm, "clean_fluid", tracks=["m0/b1", "m0/b5", "m0/b8", "m0/b9", "m0/f0"], end=91)
    clean_obs = cli(
        "observe",
        clean_book,
        save_json(
            d / "obs_clean_fluid.json",
            dict(actor=0, tracks=["m0/b1", "m0/b5", "m0/b8", "m0/b9", "m0/f0"], start=0, end=90, fluidity=dict(autoBind=True)),
        ),
    )
    fl_clean = clean_obs["fluidity"]
    assert fl_clean["summary"]["warningCount"] == 0, fl_clean
    assert fl_clean["summary"]["passThroughCount"] > 0, fl_clean["summary"]
    assert fl_clean["summary"]["doubleZeroCount"] == 0, fl_clean["summary"]
    assert fl_clean["summary"]["deadFreezeCount"] == 0, fl_clean["summary"]
    assert fl_clean["summary"]["slowBlinkCount"] == 0, fl_clean["summary"]
    assert fl_clean["summary"]["eyeLagCount"] == 0, fl_clean["summary"]
    assert fl_clean["summary"]["simultaneousLandingCount"] == 0, fl_clean["summary"]
    assert fl_clean["warnings"] == [], fl_clean["warnings"]
    passed("Suite 4a: observe.fluidity clean human-like motion reports 0 warnings")

    # 4b: Robotic AI motion detecting ALL 6 fluidity warnings
    s_curve = dict(
        x=[64, 0, 64, 127],
        y=[64, 0, 64, 127],
        z=[64, 0, 64, 127],
        rotation=[64, 0, 64, 127],
    )
    robot_bone_keys = [
        # Monotonic multi-axis path on center (b1) across 5 segments with IDENTICAL S-curves [64,0,64,127]
        # -> triggers HIGH_DOUBLE_ZERO_STUTTER (doubleZeroRatio > 0.5) AND UNIFORM_CURVE_RIGIDITY!
        dict(bone=1, frame=6,  position=[0.6, 0.2, 0.0], rotationDeg=[0.0,  4.0, 0.0], curves=s_curve),
        dict(bone=1, frame=12, position=[1.2, 0.4, 0.0], rotationDeg=[0.0,  8.0, 0.0], curves=s_curve),
        dict(bone=1, frame=18, position=[1.8, 0.6, 0.0], rotationDeg=[0.0, 12.0, 0.0], curves=s_curve),
        dict(bone=1, frame=24, position=[2.4, 0.8, 0.0], rotationDeg=[0.0, 16.0, 0.0], curves=s_curve),
        dict(bone=1, frame=30, position=[3.0, 1.0, 0.0], rotationDeg=[0.0, 20.0, 0.0], curves=s_curve),
        # Hold static from f30..f64 (34 static frames > 24 -> DEAD_FREEZE!)
        dict(bone=1, frame=64, position=[3.0, 1.0, 0.0], rotationDeg=[0.0, 20.0, 0.0], curves=s_curve),

        # 5 additional tracks landing on EXACT same frame 30 with ease-in [64,0,64,127] (6 total >= 5 -> SIMULTANEOUS_LANDING!)
        dict(bone=5,  frame=24, rotationDeg=[0.0,  0.0,  0.0], curves=s_curve),
        dict(bone=5,  frame=30, rotationDeg=[5.0,  0.0,  0.0], curves=s_curve),
        dict(bone=5,  frame=64, rotationDeg=[5.0,  0.0,  0.0], curves=s_curve),
        dict(bone=13, frame=24, rotationDeg=[0.0,  0.0,  0.0], curves=s_curve),
        dict(bone=13, frame=30, rotationDeg=[0.0,  0.0, 15.0], curves=s_curve),
        dict(bone=14, frame=24, rotationDeg=[0.0,  0.0,  0.0], curves=s_curve),
        dict(bone=14, frame=30, rotationDeg=[0.0, 15.0,  0.0], curves=s_curve),
        dict(bone=17, frame=24, rotationDeg=[0.0,  0.0,  0.0], curves=s_curve),
        dict(bone=17, frame=30, rotationDeg=[0.0,  0.0, -15.0], curves=s_curve),
        dict(bone=18, frame=24, rotationDeg=[0.0,  0.0,  0.0], curves=s_curve),
        dict(bone=18, frame=30, rotationDeg=[0.0, -15.0,  0.0], curves=s_curve),

        # Eye lag: Head (b8) turns at f68->f76 (+25 deg), eyes (b9) start 3f LATER at f71->f78 (+15 deg) -> EYE_LEAD_LAG!
        dict(bone=8, frame=68, rotationDeg=[0.0,  0.0, 0.0], curves=s_curve),
        dict(bone=8, frame=76, rotationDeg=[0.0, 25.0, 0.0], curves=s_curve),
        dict(bone=9, frame=71, rotationDeg=[0.0,  0.0, 0.0], curves=s_curve),
        dict(bone=9, frame=78, rotationDeg=[0.0, 15.0, 0.0], curves=s_curve),
    ]
    # Slow 14f blink on まばたき (f0): f40=0 -> f47=1 -> f54=0 (> 8f -> SLOW_BLINK!)
    robot_morph_keys = [
        dict(morph=0, frame=40, weight=0.0),
        dict(morph=0, frame=47, weight=1.0),
        dict(morph=0, frame=54, weight=0.0),
    ]
    robot_pmm = d / "robot_fluid.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_robot_fluid.json",
            dict(
                codepage=932,
                endFrame=90,
                seedEndFrameKeys=True,
                actors=[dict(path=pmx_path.name, boneKeys=robot_bone_keys, morphKeys=robot_morph_keys)],
            ),
        ),
        robot_pmm,
    )
    robot_book = import_book(d, robot_pmm, "robot_fluid", tracks=["m0/b1", "m0/b5", "m0/b8", "m0/b9", "m0/f0"], end=91)
    robot_obs = cli(
        "observe",
        robot_book,
        save_json(
            d / "obs_robot_fluid.json",
            dict(actor=0, tracks=["m0/b1", "m0/b5", "m0/b8", "m0/b9", "m0/f0"], start=0, end=90, fluidity=dict(autoBind=True, detail=True)),
        ),
    )
    fl_bot = robot_obs["fluidity"]
    bot_codes = {w["code"] for w in fl_bot["warnings"]}
    expected_fluid_codes = {
        "HIGH_DOUBLE_ZERO_STUTTER",
        "UNIFORM_CURVE_RIGIDITY",
        "DEAD_FREEZE",
        "SLOW_BLINK",
        "EYE_LEAD_LAG",
        "SIMULTANEOUS_LANDING",
    }
    assert expected_fluid_codes.issubset(bot_codes), (expected_fluid_codes - bot_codes, bot_codes, fl_bot["summary"])
    assert fl_bot["summary"]["doubleZeroRatio"] > 0.5, fl_bot["summary"]
    assert fl_bot["summary"]["deadFreezeCount"] >= 1, fl_bot["summary"]
    assert fl_bot["summary"]["slowBlinkCount"] >= 1, fl_bot["summary"]
    assert fl_bot["summary"]["eyeLagCount"] >= 1, fl_bot["summary"]
    assert fl_bot["summary"]["simultaneousLandingCount"] >= 1, fl_bot["summary"]
    assert fl_bot["summary"]["warningCount"] >= 6, fl_bot["summary"]
    passed("Suite 4b: observe.fluidity robotic AI motion detects all 6 fluidity warning codes")

    # The six landings at frame 30 include one multi-axis arrival.
    # The same key belongs to exactly one side of a cut between audit windows.
    for lo, hi, segments, landings in [(0, 30, 4, 0), (0, 31, 5, 1), (30, 32, 1, 1), (31, 33, 0, 0)]:
        window = save_json(d / f"arrival_{lo}_{hi}.json", dict(
            actor=0, tracks=["m0/b1"], start=lo, end=hi, fluidity=dict(detail=True)))
        metrics = cli("observe", robot_book, window)["fluidity"]["metrics"]
        assert (metrics["multiActiveSegments"], metrics["simultaneousLandingCount"]) == (segments, landings), metrics
    passed("Suite 4c: fluidity arrivals use the half-open window on both boundaries")


# =====================================================================
# SUITE 5 — camera.craft
# =====================================================================
def suite_5_camera_craft():
    d = out / "s5_camera_craft"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    pmx_path = d / "cam_hero.pmx"
    pmx_path.write_bytes(build_humanoid_pmx("CamActor", pose="a_pose", with_ik=False))
    cam_points = [
        dict(name="head",  bone="m0/b8", local=[0.0, 0.5, 0.0]),
        dict(name="chest", bone="m0/b6", local=[0.0, 0.4, 0.0]),
    ]

    # 5a: Clean 2-shot restrained camera framing actor -> warningCount == 0
    clean_pmm = d / "clean_cam.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_clean_cam.json",
            dict(
                codepage=932,
                endFrame=200,
                seedEndFrameKeys=True,
                actors=[dict(path=pmx_path.name)],
                camera=dict(
                    lookAt=[0.0, 11.5, 0.0],
                    angleDeg=[0.0, 0.0, 0.0],
                    distance=-26.0,
                    fov=32,
                    keys=[
                        dict(frame=100, lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   8.0, 0.0], distance=-26.0, fov=32),
                        dict(frame=101, lookAt=[0.0, 13.0, 0.0], angleDeg=[0.0, -15.0, 0.0], distance=-18.0, fov=30),
                        dict(frame=199, lookAt=[0.0, 13.0, 0.0], angleDeg=[0.0, -10.0, 0.0], distance=-18.0, fov=30),
                    ],
                ),
            ),
        ),
        clean_pmm,
    )
    clean_book = import_book(d, clean_pmm, "clean_cam", tracks=["camera"], end=201, cuts=[100])
    clean_cam = cli(
        "camera",
        clean_book,
        save_json(
            d / "q_clean_cam.json",
            dict(actor=0, start=0, end=200, points=cam_points, step=2, craft=dict()),
        ),
    )
    cr_clean = clean_cam["craft"]
    assert cr_clean["summary"]["warningCount"] == 0, cr_clean
    assert cr_clean["summary"]["shotCount"] == 2, cr_clean["summary"]
    assert cr_clean["summary"]["outOfFrameIntervals"] == 0, cr_clean["summary"]
    assert cr_clean["summary"]["shortCutCount"] == 0, cr_clean["summary"]
    assert cr_clean["summary"]["excessiveOrbitCount"] == 0, cr_clean["summary"]
    assert cr_clean["summary"]["parentedManualDrift"] is False, cr_clean["summary"]
    assert cr_clean["warnings"] == [], cr_clean["warnings"]
    passed("Suite 5a: camera.craft clean 2-shot restrained camera reports 0 warnings")

    # 5b: Outside-parent camera with 6 manual keys pushing actor out of frame
    parent_pmm = d / "parent_drift.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_parent_drift.json",
            dict(
                codepage=932,
                endFrame=60,
                seedEndFrameKeys=True,
                actors=[dict(path=pmx_path.name)],
                camera=dict(
                    lookAt=[0.0, 3.0, -24.0],
                    angleDeg=[0.0, 0.0, 0.0],
                    distance=-24.0,
                    fov=32,
                    keys=[
                        dict(frame=10, lookAt=[80.0, 3.0, -24.0], angleDeg=[0.0, 0.0, 0.0], distance=-24.0, fov=32),
                        dict(frame=20, lookAt=[85.0, 3.5, -24.0], angleDeg=[0.0, 2.0, 0.0], distance=-24.0, fov=32),
                        dict(frame=30, lookAt=[90.0, 4.0, -24.0], angleDeg=[0.0, 4.0, 0.0], distance=-24.0, fov=32),
                        dict(frame=40, lookAt=[95.0, 3.5, -24.0], angleDeg=[0.0, 2.0, 0.0], distance=-24.0, fov=32),
                        dict(frame=50, lookAt=[85.0, 3.0, -24.0], angleDeg=[0.0, 0.0, 0.0], distance=-24.0, fov=32),
                    ],
                ),
            ),
        ),
        parent_pmm,
    )
    patch_camera_parent_in_pmm(parent_pmm, actor_idx=0, bone_idx=1)
    parent_book = import_book(d, parent_pmm, "parent_drift", tracks=["camera"], end=61)
    parent_cam = cli(
        "camera",
        parent_book,
        save_json(
            d / "q_parent_drift.json",
            dict(actor=0, start=0, end=60, points=cam_points, step=1, craft=dict(detail=True)),
        ),
    )
    cr_par = parent_cam["craft"]
    par_codes = {w["code"] for w in cr_par["warnings"]}
    assert "ACTOR_OUT_OF_FRAME" in par_codes, (par_codes, cr_par["summary"])
    assert "PARENTED_CAMERA_MANUAL_DRIFT" in par_codes, (par_codes, cr_par["summary"])
    assert cr_par["summary"]["outOfFrameIntervals"] >= 1, cr_par["summary"]
    assert cr_par["summary"]["parentedManualDrift"] is True, cr_par["summary"]
    passed("Suite 5b: camera.craft parented manual drift & out-of-frame detection")

    for name, selection in (("step", dict(step=2)), ("gaps", dict(frames=[10, 11, 14, 15]))):
        sparse = cli("camera", parent_book, save_json(d / f"sparse_{name}.json", dict(
            actor=0, start=10, end=16, points=cam_points, craft={}, **selection)))["craft"]
        assert sparse["metrics"]["outOfFrameSampleCount"] == (3 if name == "step" else 4), sparse
        assert sparse["summary"]["outOfFrameIntervals"] == 0, sparse
    passed("Suite 5b: sparse coverage never bridges unsampled frames")

    # 5c: Rapid <60f cuts, high cut density, micro-zoom, micro-jitter, and continuous 240 deg orbit spin
    chaos_pmm = d / "chaos_cam.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_chaos_cam.json",
            dict(
                codepage=932,
                endFrame=200,
                seedEndFrameKeys=True,
                actors=[dict(path=pmx_path.name)],
                camera=dict(
                    lookAt=[0.0, 11.5, 0.0],
                    angleDeg=[0.0, 0.0, 0.0],
                    distance=-26.0,
                    fov=32,
                    keys=[
                        # Shot 1 [0, 21) -> SHORT_CUT
                        dict(frame=20,  lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   0.0, 0.0], distance=-26.0, fov=32),
                        # Shot 2 [21, 41) -> SHORT_CUT
                        dict(frame=21,  lookAt=[0.0, 12.5, 0.0], angleDeg=[0.0,  20.0, 0.0], distance=-20.0, fov=32),
                        dict(frame=40,  lookAt=[0.0, 12.5, 0.0], angleDeg=[0.0,  20.0, 0.0], distance=-20.0, fov=32),
                        # Shot 3 [41, 61) -> SHORT_CUT
                        dict(frame=41,  lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0, -20.0, 0.0], distance=-24.0, fov=32),
                        dict(frame=60,  lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0, -20.0, 0.0], distance=-24.0, fov=32),
                        # Shot 4 [61, 131): aimless micro-zoom (2.5u) + micro-jitter (1.5 deg)
                        dict(frame=61,  lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   0.0, 0.0], distance=-26.0, fov=32),
                        dict(frame=75,  lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   0.0, 0.0], distance=-23.5, fov=32),
                        dict(frame=90,  lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   0.0, 0.0], distance=-26.0, fov=32),
                        dict(frame=100, lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   0.0, 0.0], distance=-26.0, fov=32),
                        dict(frame=110, lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   1.5, 0.0], distance=-26.0, fov=32),
                        dict(frame=120, lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   0.0, 0.0], distance=-26.0, fov=32),
                        dict(frame=130, lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   0.0, 0.0], distance=-26.0, fov=32),
                        # Shot 5 [131, 200): continuous 240 deg orbit spin (> 180 deg)
                        dict(frame=131, lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,   0.0, 0.0], distance=-26.0, fov=32),
                        dict(frame=152, lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0,  80.0, 0.0], distance=-26.0, fov=32),
                        dict(frame=174, lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0, 160.0, 0.0], distance=-26.0, fov=32),
                        dict(frame=196, lookAt=[0.0, 11.5, 0.0], angleDeg=[0.0, 240.0, 0.0], distance=-26.0, fov=32),
                    ],
                ),
            ),
        ),
        chaos_pmm,
    )
    chaos_book = import_book(d, chaos_pmm, "chaos_cam", tracks=["camera"], end=201, cuts=[20, 40, 60, 130])
    chaos_cam = cli(
        "camera",
        chaos_book,
        save_json(
            d / "q_chaos_cam.json",
            dict(actor=0, start=0, end=200, points=cam_points, step=2, craft=dict()),
        ),
    )
    cr_chaos = chaos_cam["craft"]
    chaos_codes = {w["code"] for w in cr_chaos["warnings"]}
    expected_chaos = {
        "SHORT_CUT",
        "HIGH_CUT_DENSITY",
        "MICRO_ZOOM",
        "MICRO_JITTER",
        "EXCESSIVE_ORBIT_SPIN",
    }
    assert expected_chaos.issubset(chaos_codes), (expected_chaos - chaos_codes, chaos_codes, cr_chaos["summary"])
    assert cr_chaos["summary"]["shotCount"] == 5, cr_chaos["summary"]
    assert cr_chaos["summary"]["shortCutCount"] >= 3, cr_chaos["summary"]
    assert cr_chaos["summary"]["excessiveOrbitCount"] >= 1, cr_chaos["summary"]
    assert cr_chaos["summary"]["cutsPer1000Frames"] > 6.0, cr_chaos["summary"]
    passed("Suite 5c: camera.craft detects SHORT_CUT, HIGH_CUT_DENSITY, MICRO_ZOOM, MICRO_JITTER, EXCESSIVE_ORBIT_SPIN")

    # 5d (R1 regression): 3 stationary parented shots separated by cuts [99, 199] (2 identical hold keys per shot,
    #     different fixed framing across shots) -> parentedManualDrift == False!
    #     Plus stationary identical parented keys with parentedManualKeyWarning: 1 -> parentedManualDrift == False!
    cuts_par_pmm = d / "parent_cuts_stationary.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_parent_cuts_stationary.json",
            dict(
                codepage=932,
                endFrame=300,
                seedEndFrameKeys=False,
                actors=[dict(path=pmx_path.name)],
                camera=dict(
                    lookAt=[0.0, 3.0, -24.0],
                    angleDeg=[0.0, 0.0, 0.0],
                    distance=-24.0,
                    fov=32,
                    keys=[
                        # Shot 1 [0, 100): identical hold at f0 and f99
                        dict(frame=99,  lookAt=[0.0, 3.0, -24.0], angleDeg=[0.0,   0.0, 0.0], distance=-24.0, fov=32),
                        # Shot 2 [100, 200): identical hold at f100 and f199 (different fixed framing from Shot 1)
                        dict(frame=100, lookAt=[0.5, 4.0, -20.0], angleDeg=[0.0,  10.0, 0.0], distance=-20.0, fov=32),
                        dict(frame=199, lookAt=[0.5, 4.0, -20.0], angleDeg=[0.0,  10.0, 0.0], distance=-20.0, fov=32),
                        # Shot 3 [200, 300): identical hold at f200 and f299 (different fixed framing from Shot 2)
                        dict(frame=200, lookAt=[-0.5, 3.5, -22.0], angleDeg=[0.0, -10.0, 0.0], distance=-22.0, fov=32),
                        dict(frame=299, lookAt=[-0.5, 3.5, -22.0], angleDeg=[0.0, -10.0, 0.0], distance=-22.0, fov=32),
                    ],
                ),
            ),
        ),
        cuts_par_pmm,
    )
    patch_camera_parent_in_pmm(cuts_par_pmm, actor_idx=0, bone_idx=1)
    cuts_par_book = import_book(d, cuts_par_pmm, "parent_cuts_stationary", tracks=["camera"], end=301, cuts=[99, 199])
    cr_cuts_par = cli(
        "camera",
        cuts_par_book,
        save_json(
            d / "q_parent_cuts_stationary.json",
            dict(actor=0, start=0, end=300, points=cam_points, step=5, craft=dict()),
        ),
    )["craft"]
    assert cr_cuts_par["summary"]["parentedManualDrift"] is False, cr_cuts_par
    assert "PARENTED_CAMERA_MANUAL_DRIFT" not in {w["code"] for w in cr_cuts_par["warnings"]}, cr_cuts_par

    # Stationary identical parented keys with parentedManualKeyWarning: 1 -> still parentedManualDrift == False!
    stat_par_pmm = d / "parent_identical_warn1.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_parent_identical_warn1.json",
            dict(
                codepage=932,
                endFrame=60,
                seedEndFrameKeys=False,
                actors=[dict(path=pmx_path.name)],
                camera=dict(
                    lookAt=[0.0, 3.0, -24.0],
                    angleDeg=[0.0, 0.0, 0.0],
                    distance=-24.0,
                    fov=32,
                    keys=[
                        dict(frame=20, lookAt=[0.0, 3.0, -24.0], angleDeg=[0.0, 0.0, 0.0], distance=-24.0, fov=32),
                        dict(frame=40, lookAt=[0.0, 3.0, -24.0], angleDeg=[0.0, 0.0, 0.0], distance=-24.0, fov=32),
                        dict(frame=59, lookAt=[0.0, 3.0, -24.0], angleDeg=[0.0, 0.0, 0.0], distance=-24.0, fov=32),
                    ],
                ),
            ),
        ),
        stat_par_pmm,
    )
    patch_camera_parent_in_pmm(stat_par_pmm, actor_idx=0, bone_idx=1)
    stat_par_book = import_book(d, stat_par_pmm, "parent_identical_warn1", tracks=["camera"], end=61)
    cr_stat_par = cli(
        "camera",
        stat_par_book,
        save_json(
            d / "q_parent_identical_warn1.json",
            dict(actor=0, start=0, end=60, points=cam_points, step=2, craft=dict(parentedManualKeyWarning=1)),
        ),
    )["craft"]
    assert cr_stat_par["summary"]["parentedManualDrift"] is False, cr_stat_par
    assert "PARENTED_CAMERA_MANUAL_DRIFT" not in {w["code"] for w in cr_stat_par["warnings"]}, cr_stat_par
    passed("Suite 5d (R1): multi-shot stationary parented holds & parentedManualKeyWarning=1 -> parentedManualDrift==False")


# =====================================================================
# SUITE 6 — Integration, --pmx-map, --report-v1, pipeline Pass 0 & Zero-Leak Canaries
# =====================================================================
def suite_6_integration_and_canaries():
    d = out / "s6_integration"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    hero_bytes = build_humanoid_pmx("IntActor", pose="a_pose", with_ik=False, with_physics_cloth=True, with_blink_morphs=True)
    prop_bytes = build_prop_box_pmx("IntProp", 8.0, 10.0, 9.0, 11.0, -1.0, 1.0)

    # Local project
    (d / "hero.pmx").write_bytes(hero_bytes)
    (d / "prop.pmx").write_bytes(prop_bytes)
    local_pmm = d / "local.pmm"
    recipe_actors = [
        dict(
            path="hero.pmx",
            boneKeys=[
                dict(bone=13, frame=f) for f in range(1, 8)
            ] + [
                dict(bone=5, frame=10, rotationDeg=[1.5, 0.0, 0.0]),
                dict(bone=5, frame=20, rotationDeg=[-1.0, 0.0, 0.0]),
            ],
        ),
        dict(path="prop.pmx"),
    ]
    cli(
        "init-pmm",
        save_json(
            d / "r_local.json",
            dict(
                codepage=932,
                endFrame=30,
                seedEndFrameKeys=True,
                actors=recipe_actors,
                camera=dict(lookAt=[0.0, 11.5, 0.0], distance=-26.0, fov=32),
            ),
        ),
        local_pmm,
    )
    scope_tracks = ["m0/b0", "m0/b1", "m0/b5", "m0/b8", "m0/b9", "m0/b13", "m0/b14", "m0/f0", "m0/f1", "camera"]
    local_book = import_book(d, local_pmm, "local", tracks=scope_tracks, end=31)
    local_fb = cli("feedback", "summary", local_book)["data"]
    local_rev = local_fb["revision"]
    local_sha = local_fb["modelSha256"]

    # External --pmx-map twin with vault/file/manifest canaries
    vault = d / "SecretVaultM13A"
    vault.mkdir()
    (vault / "white.bmp").write_bytes(WHITE_BMP)
    ext_hero = vault / "SecretHeroM13A.pmx"
    ext_prop = vault / "SecretPropM13A.pmx"
    ext_hero.write_bytes(hero_bytes)
    ext_prop.write_bytes(prop_bytes)

    ext_dir = d / "ext_proj"
    ext_dir.mkdir()
    ext_pmm = ext_dir / "ext.pmm"
    ext_map = d / "SecretMapM13A.json"
    ext_actors = [
        dict(recipe_actors[0], path=str(ext_hero)),
        dict(path=str(ext_prop)),
    ]
    cli(
        "init-pmm",
        save_json(
            d / "r_ext.json",
            dict(
                codepage=932,
                endFrame=30,
                seedEndFrameKeys=True,
                actors=ext_actors,
                camera=dict(lookAt=[0.0, 11.5, 0.0], distance=-26.0, fov=32),
            ),
        ),
        ext_pmm,
        "--emit-pmx-map",
        ext_map,
    )
    path_canaries = (b"SecretVaultM13A", b"SecretHeroM13A", b"SecretPropM13A", b"SecretMapM13A")
    ext_prefix = ("--pmx-map", ext_map)
    ext_book = import_book(ext_dir, ext_pmm, "ext", tracks=scope_tracks, end=31, prefix=ext_prefix, canaries=path_canaries)
    ext_fb = cli(*ext_prefix, "feedback", "summary", ext_book, canaries=path_canaries)["data"]
    ext_rev = ext_fb["revision"]
    ext_sha = ext_fb["modelSha256"]

    cam_points = [
        dict(name="head",  bone="m0/b8", local=[0.0, 0.5, 0.0]),
        dict(name="chest", bone="m0/b6", local=[0.0, 0.4, 0.0]),
    ]

    # 6a: --report-v1 camelCase summaries + backward compatibility + --pmx-map parity
    plain_obs_req = save_json(d / "q_plain_obs.json", dict(actor=0, tracks=["m0/b0", "m0/b5"], start=0, end=20))
    rep_plain_obs = report_cli("observe", local_book, plain_obs_req, command="observe")
    expected_13_obs = {
        "revision", "actor", "start", "end", "frameCount", "trackCount",
        "verifiedCount", "verifiedAllEqual", "substitutedSavedLight",
        "physicsSimulationMode", "hasRhythm", "hasContact", "hasPoseIntent",
    }
    assert set(rep_plain_obs.keys()) == expected_13_obs, rep_plain_obs

    plain_cam_req = save_json(d / "q_plain_cam.json", dict(actor=0, start=0, end=20, points=cam_points, step=2))
    rep_plain_cam = report_cli("camera", local_book, plain_cam_req, command="camera")
    assert "hasCraft" not in rep_plain_cam and "craftSummary" not in rep_plain_cam, rep_plain_cam

    all_obs_req = save_json(
        d / "q_all_obs.json",
        dict(
            actor=0,
            tracks=["m0/b0", "m0/b1", "m0/b5", "m0/b8", "m0/b9", "m0/f0"],
            start=0,
            end=20,
            anatomy=dict(autoBind=True),
            floor=dict(floorY=0.0, autoBind=True),
            selfCollision=dict(autoBind=True, targetProps=[1], step=2),
            physics=dict(preRollFrames=10, floorY=0.0),
            fluidity=dict(autoBind=True),
        ),
    )
    all_cam_req = save_json(
        d / "q_all_cam.json",
        dict(actor=0, start=0, end=20, points=cam_points, step=2, craft=dict()),
    )

    for label, prefix, book, canaries in (
        ("local", (), local_book, ()),
        ("pmx-map", ext_prefix, ext_book, path_canaries),
    ):
        ord_obs = cli(*prefix, "observe", book, all_obs_req, canaries=canaries)
        rep_obs = report_cli(*prefix, "observe", book, all_obs_req, command="observe", canaries=canaries)
        for flag_k, sum_k, section_k in (
            ("hasAnatomy", "anatomySummary", "anatomy"),
            ("hasFloor", "floorSummary", "floor"),
            ("hasSelfCollision", "selfCollisionSummary", "selfCollision"),
            ("hasPhysics", "physicsSummary", "physics"),
            ("hasFluidity", "fluiditySummary", "fluidity"),
        ):
            assert rep_obs.get(flag_k) is True, (label, flag_k, rep_obs)
            assert rep_obs.get(sum_k) == ord_obs[section_k]["summary"], (label, sum_k, rep_obs, ord_obs[section_k]["summary"])
            # Confirm strict camelCase keys (no PascalCase or snake_case)
            for k in rep_obs[sum_k]:
                assert k[0].islower() and "_" not in k, (label, sum_k, k)

        ord_cam = cli(*prefix, "camera", book, all_cam_req, canaries=canaries)
        rep_cam = report_cli(*prefix, "camera", book, all_cam_req, command="camera", canaries=canaries)
        assert rep_cam.get("hasCraft") is True, (label, rep_cam)
        assert rep_cam.get("craftSummary") == ord_cam["craft"]["summary"], (label, rep_cam, ord_cam["craft"]["summary"])
        for k in rep_cam["craftSummary"]:
            assert k[0].islower() and "_" not in k, (label, "craftSummary", k)
    passed("Suite 6a: --report-v1 camelCase summaries (all 6 M13A audits), 13/19-key backward compat & --pmx-map parity")

    # 6b: pipeline-preview Pass 0 fast-fail BEFORE Step 0 executes on invalid M13A diagnostic params
    def unreachable_solve_step() -> dict:
        return dict(
            kind="solve",
            request=dict(
                actor=0,
                start=0,
                end=5,
                mode="contact",
                goal=dict(
                    source="m0/b13",
                    point=[2.0, -1.0, 0.0],
                    axis=[1.0, 0.0, 0.0],
                    tolerance=0.05,
                    targetWorld=[999.0, 999.0, 0.0],
                ),
                joints=[dict(track="m0/b13", pmxIndex=13, axis="Z", min=-90.0, max=90.0)],
                iterations=12,
                maxError=0.05,
                maxStep=100.0,
                maxAcceleration=200.0,
            ),
        )

    # Control: unreachable Step 0 alone fails at runtime with "pipeline step 0 (solve) failed"
    cli(
        "pipeline-preview",
        local_book,
        save_json(d / "p6b_ctrl.json", dict(revision=local_rev, modelSha256ByActor={"0": local_sha}, steps=[unreachable_solve_step()])),
        error="pipeline step 0 (solve) failed",
    )

    bad_diags = [
        ("physics_neg_preroll", "observe", dict(actor=0, tracks=["m0/b0"], start=0, end=10, physics=dict(preRollFrames=-1))),
        ("anatomy_zero_spine",  "observe", dict(actor=0, tracks=["m0/b0"], start=0, end=10, anatomy=dict(spineFlexMaxDeg=0))),
        ("floor_zero_step",     "observe", dict(actor=0, tracks=["m0/b0"], start=0, end=10, floor=dict(step=0))),
        ("selfcol_zero_tris",   "observe", dict(actor=0, tracks=["m0/b0"], start=0, end=10, selfCollision=dict(maxTriangles=0))),
        ("fluidity_bad_freeze", "observe", dict(actor=0, tracks=["m0/b0"], start=0, end=10, fluidity=dict(deadFreezeFrames=1))),
        ("craft_zero_minshot",  "camera",  dict(actor=0, start=0, end=10, points=cam_points, craft=dict(minShotFrames=0))),
    ]
    for tag, kind, diag_req in bad_diags:
        p_req = save_json(
            d / f"p6b_{tag}.json",
            dict(
                revision=local_rev,
                modelSha256ByActor={"0": local_sha},
                steps=[unreachable_solve_step()],
                diagnostics=[dict(kind=kind, request=diag_req)],
            ),
        )
        err = cli("pipeline-preview", local_book, p_req, error=f"pipeline diagnostic 0 ({kind}) failed:")
        assert "pipeline step 0" not in err_message(err), (tag, err)
    passed("Suite 6b: pipeline-preview Pass 0 fast-fails before Step 0 on invalid M13A diagnostic params")

    # 6c: Unknown canary key zero-leak "(allowed: ...)" across ALL 6 new DTOs + nested rig (local & --pmx-map)
    canary_cases = [
        (
            "anatomy",
            "observe",
            b"SecretCanaryAnatomyM13A",
            dict(actor=0, tracks=["m0/b0"], start=0, end=10, anatomy=dict(SecretCanaryAnatomyM13A=1)),
            ("rig", "autoBind", "pelvisDropRatio", "spineFlexMaxDeg", "detail"),
        ),
        (
            "anatomy_rig",
            "observe",
            b"SecretCanaryRigM13A",
            dict(actor=0, tracks=["m0/b0"], start=0, end=10, anatomy=dict(rig=dict(SecretCanaryRigM13A="m0/b0"))),
            ("center", "pelvis", "spine", "head", "leftElbow", "rightHip", "..."),
        ),
        (
            "floor",
            "observe",
            b"SecretCanaryFloorM13A",
            dict(actor=0, tracks=["m0/b0"], start=0, end=10, floor=dict(SecretCanaryFloorM13A=1)),
            ("floorY", "floorActor", "penetrationThreshold", "floatThreshold", "minFloatFrames", "slideThreshold", "step", "detail"),
        ),
        (
            "selfCollision",
            "observe",
            b"SecretCanarySelfColM13A",
            dict(actor=0, tracks=["m0/b0"], start=0, end=10, selfCollision=dict(SecretCanarySelfColM13A=1)),
            ("rig", "autoBind", "step", "penetrationDepth", "targetProps", "maxTriangles", "detail"),
        ),
        (
            "physics",
            "observe",
            b"SecretCanaryPhysicsM13A",
            dict(actor=0, tracks=["m0/b0"], start=0, end=10, physics=dict(SecretCanaryPhysicsM13A=1)),
            ("preRollFrames", "step", "floorY", "maxVertexSpeed", "maxStretchRatio", "sharedPhysicsWorld", "detail"),
        ),
        (
            "fluidity",
            "observe",
            b"SecretCanaryFluidityM13A",
            dict(actor=0, tracks=["m0/b0"], start=0, end=10, fluidity=dict(SecretCanaryFluidityM13A=1)),
            ("stutterSlopeThreshold", "stutterWarningRatio", "deadFreezeFrames", "maxBlinkFrames", "eyeLeadWindowFrames", "simultaneousLandingMinTracks", "detail"),
        ),
        (
            "craft",
            "camera",
            b"SecretCanaryCraftM13A",
            dict(actor=0, start=0, end=10, points=cam_points, craft=dict(SecretCanaryCraftM13A=1)),
            ("minShotFrames", "maxCutsPer1000Frames", "minOutOfFrameFrames", "microZoomMaxDelta", "microJitterMaxDeg", "maxContinuousOrbitDeg", "parentedManualKeyWarning", "detail"),
        ),
    ]
    for tag, cmd, canary_b, req_obj, expected_allowed in canary_cases:
        req_file = save_json(d / f"canary_{tag}.json", req_obj)
        err_loc = cli(cmd, local_book, req_file, error="(allowed: ", canaries=(canary_b,))
        assert_allowed_keys(err_message(err_loc), expected_allowed)
        err_ext = cli(*ext_prefix, cmd, ext_book, req_file, error="(allowed: ", canaries=(canary_b, *path_canaries))
        assert_allowed_keys(err_message(err_ext), expected_allowed)
    passed("Suite 6c: zero-leak '(allowed: ...)' diagnostics across all 6 M13A DTOs + rig in local & --pmx-map")

    # 6d: pipeline-preview trailing diagnostics running observe (anatomy + fluidity) AND camera (craft) together
    for label, prefix, book, rev, sha, canaries in (
        ("local", (), local_book, local_rev, local_sha, ()),
        ("pmx-map", ext_prefix, ext_book, ext_rev, ext_sha, path_canaries),
    ):
        pipe_req = save_json(
            d / f"p6d_{label}.json",
            dict(
                revision=rev,
                modelSha256ByActor={"0": sha},
                steps=[
                    dict(
                        kind="splice",
                        request=dict(
                            actor=0,
                            sampleBudget=20000,
                            operations=[
                                dict(
                                    track="m0/f1",
                                    action="envelope",
                                    holdUntil=2,
                                    onset=5,
                                    peak=10,
                                    weight=0.7,
                                    release=18,
                                )
                            ],
                        ),
                    )
                ],
                diagnostics=[
                    dict(
                        kind="observe",
                        request=dict(
                            actor=0,
                            tracks=["m0/b0", "m0/b1", "m0/b5", "m0/b8", "m0/b9", "m0/f0", "m0/f1"],
                            start=0,
                            end=25,
                            anatomy=dict(autoBind=True),
                            fluidity=dict(autoBind=True),
                        ),
                    ),
                    dict(
                        kind="camera",
                        request=dict(
                            actor=0,
                            start=0,
                            end=25,
                            points=cam_points,
                            step=2,
                            craft=dict(),
                        ),
                    ),
                ],
            ),
        )
        before_files = sorted(p.name for p in book.parent.iterdir())
        ord_pipe = cli(*prefix, "pipeline-preview", book, pipe_req, canaries=canaries)
        rep_pipe = report_cli(*prefix, "pipeline-preview", book, pipe_req, command="pipeline-preview", canaries=canaries)
        assert sorted(p.name for p in book.parent.iterdir()) == before_files

        assert ord_pipe["ok"] is True and rep_pipe["ok"] is True
        assert ord_pipe["stepCount"] == 1 and ord_pipe["diagnosticCount"] == 2
        assert rep_pipe["stepCount"] == 1 and rep_pipe["diagnosticCount"] == 2
        assert len(ord_pipe["approvalToken"]) == 64 and ord_pipe["approvalToken"] == rep_pipe["approvalToken"]

        diag0_ord = ord_pipe["diagnostics"][0]
        diag1_ord = ord_pipe["diagnostics"][1]
        assert diag0_ord["kind"] == "observe" and "anatomy" in diag0_ord["report"] and "fluidity" in diag0_ord["report"]
        assert diag1_ord["kind"] == "camera" and "craft" in diag1_ord["report"]

        diag0_rep = rep_pipe["diagnostics"][0]
        diag1_rep = rep_pipe["diagnostics"][1]
        assert diag0_rep["report"]["hasAnatomy"] is True and diag0_rep["report"]["hasFluidity"] is True
        assert diag0_rep["report"]["anatomySummary"] == diag0_ord["report"]["anatomy"]["summary"]
        assert diag0_rep["report"]["fluiditySummary"] == diag0_ord["report"]["fluidity"]["summary"]
        assert diag1_rep["report"]["hasCraft"] is True
        assert diag1_rep["report"]["craftSummary"] == diag1_ord["report"]["craft"]["summary"]
    passed("Suite 6d: pipeline-preview trailing diagnostics observe(anatomy+fluidity) + camera(craft) parity (local & --pmx-map)")


# =====================================================================
# Main entry point
# =====================================================================
if __name__ == "__main__":
    suite_1_anatomy()
    suite_2_floor_and_self_collision()
    suite_3_physics()
    suite_4_fluidity()
    suite_5_camera_craft()
    suite_6_integration_and_canaries()
    print("ALL M13A DIRECTOR AUDIT SUITES PASSED", flush=True)
