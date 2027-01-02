"""End-to-end verification of dependency-scoped FK independence, same-bone multi-axis
co-solving, opt-in sparse track baking (bakeSparse) and external --pmx/--pmx-map parity."""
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

dll, out = Path(sys.argv[1]), Path(sys.argv[2]).resolve()
out.mkdir()


# =====================================================================
# Independent math & multi-axis quaternion helpers (double precision)
# =====================================================================

AXIS_VEC = {"X": (1.0, 0.0, 0.0), "Y": (0.0, 1.0, 0.0), "Z": (0.0, 0.0, 1.0)}


def v_dot(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def v_cross(a, b):
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def v_add(a, b):
    return (a[0] + b[0], a[1] + b[1], a[2] + b[2])


def q_mul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return (
        aw * bx + ax * bw + ay * bz - az * by,
        aw * by - ax * bz + ay * bw + az * bx,
        aw * bz + ax * by - ay * bx + az * bw,
        aw * bw - ax * bx - ay * by - az * bz,
    )


def q_conj(q):
    return (-q[0], -q[1], -q[2], q[3])


def q_dot(a, b):
    return sum(x * y for x, y in zip(a, b))


def q_norm(q):
    n = math.sqrt(q_dot(q, q))
    return tuple(c / n for c in q)


def q_rot(q, v):
    qn = q_norm(q)
    return q_mul(q_mul(qn, (*v, 0.0)), q_conj(qn))[:3]


def q_axis(axis_name, deg):
    u = AXIS_VEC[axis_name]
    half = math.radians(deg) / 2.0
    s, c = math.sin(half), math.cos(half)
    return (u[0] * s, u[1] * s, u[2] * s, c)


def q_compose(axis_names, degs, ref=(0.0, 0.0, 0.0, 1.0)):
    acc = (0.0, 0.0, 0.0, 1.0)
    for name, deg in reversed(list(zip(axis_names, degs, strict=True))):
        acc = q_mul(acc, q_axis(name, deg))
    acc = q_norm(acc)
    if q_dot(acc, ref) < 0.0:
        acc = tuple(-c for c in acc)
    return acc


def q_decompose(q, axis_names):
    qn = q_norm(q)
    axes = [AXIS_VEC[a] for a in axis_names]
    if len(axes) == 2:
        u0, u1 = axes
        u2 = v_cross(u1, u0)
        v = qn[:3]
        q0, q1, q2, qw = v_dot(v, u0), v_dot(v, u1), v_dot(v, u2), qn[3]
        t0 = math.degrees(math.atan2(2.0 * (qw * q0 + q1 * q2), qw * qw - q0 * q0 + q1 * q1 - q2 * q2))
        t1 = math.degrees(math.atan2(2.0 * (qw * q1 + q0 * q2), qw * qw + q0 * q0 - q1 * q1 - q2 * q2))
        return [t0, t1]
    assert len(axes) == 3
    u0, u1, u2 = axes
    s = v_dot(v_cross(u0, u1), u2)
    r0, r1, r2 = q_rot(qn, u0), q_rot(qn, u1), q_rot(qn, u2)
    r00, r01, r02 = v_dot(r0, u0), v_dot(r0, u1), v_dot(r0, u2)
    r12, r22 = v_dot(r1, u2), v_dot(r2, u2)
    cos1 = math.hypot(r00, r01)
    assert cos1 > 1e-3, ("singularity", cos1)
    t1 = math.degrees(math.atan2(-s * r02, cos1))
    t2 = math.degrees(math.atan2(s * r01, r00))
    t0 = math.degrees(math.atan2(s * r12, r22))
    return [t0, t1, t2]


# =====================================================================
# Self-authored realistic character PMX rig (15 bones, 2 morphs)
# =====================================================================

BONE_NAMES = [
    "根",        # 0: root
    "右腕",      # 1: shoulder (pure FK)
    "右ひじ",    # 2: elbow (pure FK)
    "右手首",    # 3: wrist (pure FK)
    "右人指１",  # 4: finger (pure FK)
    "頭",        # 5: head (pure FK)
    "下半身",    # 6: lower body (ancestor of foot IK chain)
    "左足",      # 7: left thigh (IK link)
    "左ひざ",    # 8: left knee (IK link)
    "左足首",    # 9: left ankle (IK target)
    "左足ＩＫ",  # 10: left foot IK controller
    "髪揺れ",    # 11: hair DeformAfterPhysics
    "装飾元",    # 12: unrelated append source
    "装飾従",    # 13: unrelated AppendRotate follower
    "表情骨",    # 14: unrelated PmxMorphType.Bone target
]
MORPH_NAMES = ["笑い", "装飾動"]

WRIST_PIVOT = (-1.2, 10.1, 0.0)
WRIST_LOCAL_PT = (0.0, -0.5, -0.2)
HEAD_PIVOT = (0.0, 13.0, 0.0)
PROTECT_ROOT_PT = (-0.8, 9.5, 0.2)
WRIST_TIP_VERTEX = 12


def build_realistic_pmx(*, arm_append=False, wrist_fixed_axis=False, wrist_local_axis=False):
    """Build a 100% self-authored PMX 2.0 character rig containing active foot IK,
    hair DeformAfterPhysics, unrelated AppendRotate, unrelated Bone morph, and a
    pure-FK arm chain + head."""
    vertices = []
    materials = []

    def paint(name, rgb):
        materials.append((name, rgb, []))

    def quad(pts, bone_idx):
        start = len(vertices)
        for px, py, pz in pts:
            vertices.append(struct.pack("<8fBBf", px, py, pz, 0.0, 0.0, -1.0, 0.0, 0.0, 0, bone_idx, 1.0))
        materials[-1][2].extend((start, start + 2, start + 1, start, start + 3, start + 2))

    # 0..3: torso skinned to root (vertex 0 sits at PROTECT_ROOT_PT = (-0.8, 9.5, 0.2))
    paint("torso", (0.15, 0.45, 0.55))
    quad([(-0.8, 9.5, 0.2), (0.8, 9.5, 0.2), (0.8, 13.0, 0.2), (-0.8, 13.0, 0.2)], 0)

    # 4..19: pure-FK right arm (shoulder=1, elbow=2, wrist=3, finger=4)
    paint("arm", (0.88, 0.42, 0.22))
    quad([(-1.45, 11.5, -0.1), (-0.95, 11.5, -0.1), (-0.95, 13.0, -0.1), (-1.45, 13.0, -0.1)], 1)
    quad([(-1.42, 10.1, -0.15), (-0.98, 10.1, -0.15), (-0.98, 11.5, -0.15), (-1.42, 11.5, -0.15)], 2)
    # Vertex 12 is WRIST_TIP_VERTEX at WRIST_PIVOT + WRIST_LOCAL_PT = (-1.2, 9.6, -0.2)
    wx, wy, wz = v_add(WRIST_PIVOT, WRIST_LOCAL_PT)
    assert len(vertices) == WRIST_TIP_VERTEX
    quad([(wx, wy, wz), (wx + 0.35, wy, wz), (wx + 0.35, wy + 0.45, wz), (wx, wy + 0.45, wz)], 3)
    quad([(-1.1, 9.1, -0.22), (-0.9, 9.1, -0.22), (-0.9, 9.8, -0.22), (-1.1, 9.8, -0.22)], 4)

    # 20..27: head + mouth skinned to head (bone 5)
    paint("head", (0.95, 0.78, 0.62))
    quad([(-0.9, 13.2, -0.1), (0.9, 13.2, -0.1), (0.9, 15.0, -0.1), (-0.9, 15.0, -0.1)], 5)
    mouth_start = len(vertices)
    quad([(-0.4, 13.6, -0.12), (0.4, 13.6, -0.12), (0.4, 13.75, -0.12), (-0.4, 13.75, -0.12)], 5)

    # 28..39: left leg skinned to IK chain bones 7, 8, 9
    paint("leg", (0.2, 0.25, 0.42))
    quad([(0.2, 4.5, 0.1), (0.8, 4.5, 0.1), (0.8, 9.0, 0.1), (0.2, 9.0, 0.1)], 7)
    quad([(0.25, 0.5, 0.1), (0.75, 0.5, 0.1), (0.75, 4.5, 0.1), (0.25, 4.5, 0.1)], 8)
    quad([(0.25, 0.0, -0.2), (0.75, 0.0, -0.2), (0.75, 0.5, 0.1), (0.25, 0.5, 0.1)], 9)

    # 40..51: hair (11), append follower (13), bone-morph target (14)
    paint("extras", (0.35, 0.22, 0.52))
    quad([(-0.6, 14.8, 0.2), (0.6, 14.8, 0.2), (0.6, 15.6, 0.2), (-0.6, 15.6, 0.2)], 11)
    quad([(0.7, 10.6, 0.0), (1.1, 10.6, 0.0), (1.1, 11.4, 0.0), (0.7, 11.4, 0.0)], 13)
    quad([(-0.2, 13.3, -0.3), (0.2, 13.3, -0.3), (0.2, 13.7, -0.3), (-0.2, 13.7, -0.3)], 14)

    assert len(vertices) < 127
    data = bytearray()
    data += struct.pack("<4sf9B", b"PMX ", 2.0, 8, 1, 0, 1, 1, 1, 1, 1, 1)
    data += text("RealisticRig") + text("RealisticRig") + text("") + text("")
    data += integer(len(vertices)) + b"".join(vertices)
    faces = bytes(i for _, _, tris in materials for i in tris)
    data += integer(len(faces)) + faces
    data += integer(1) + text("white.bmp")
    data += integer(len(materials))
    for name, rgb, tris in materials:
        data += text(name) + text("")
        data += struct.pack("<11fB5f", *rgb, 1.0, 0, 0, 0, 1.0, *(c * 0.4 for c in rgb), 1, 0, 0, 0, 0, 0)
        data += struct.pack("<bbBBB", 0, -1, 0, 1, 0) + text("") + integer(len(tris))

    local_axis_vecs = None
    if wrist_local_axis is True:
        local_axis_vecs = ((1.0, 0.0, 0.0), (0.0, 0.0, 1.0))
    elif wrist_local_axis:
        local_axis_vecs = wrist_local_axis
    wrist_flags = 0x1A
    if wrist_fixed_axis:
        wrist_flags |= 0x0400
    if local_axis_vecs is not None:
        wrist_flags |= 0x0800

    # (name, pos, parent, depth, flags, extra_bytes)
    append_src = 3 if arm_append else 12
    bone_defs = [
        ("根", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("右腕", (-1.2, 13.0, 0.0), 0, 0, 0x1A, b""),
        ("右ひじ", (-1.2, 11.5, 0.0), 1, 0, 0x1A, b""),
        (
            "右手首",
            WRIST_PIVOT,
            2,
            0,
            wrist_flags,
            (struct.pack("<3f", 0.0, 0.0, 1.0) if wrist_fixed_axis else b"")
            + (struct.pack("<6f", *local_axis_vecs[0], *local_axis_vecs[1]) if local_axis_vecs is not None else b""),
        ),
        ("右人指１", (-1.0, 9.8, 0.0), 3, 0, 0x1A, b""),
        ("頭", HEAD_PIVOT, 0, 0, 0x1A, b""),
        ("下半身", (0.0, 9.5, 0.0), 0, 0, 0x1A, b""),
        ("左足", (0.5, 9.0, 0.0), 6, 0, 0x1A, b""),
        ("左ひざ", (0.5, 4.5, -0.1), 7, 0, 0x1A, b""),
        ("左足首", (0.5, 0.5, 0.0), 8, 0, 0x1A, b""),
        (
            "左足ＩＫ",
            (0.5, 0.5, 0.0),
            0,
            1,
            0x3E,  # AllowRotate|AllowTranslate|Visible|AllowControl|Ik
            struct.pack("<bifibBbB", 9, 40, 1.0, 2, 8, 0, 7, 0),
        ),
        ("髪揺れ", (0.0, 15.0, 0.2), 0, 1, 0x1A | 0x1000, b""),  # DeformAfterPhysics
        ("装飾元", (0.9, 12.0, 0.0), 0, 0, 0x1A, b""),
        ("装飾従", (0.9, 11.0, 0.0), 0, 0, 0x1A | 0x0100, struct.pack("<bf", append_src, 0.5)),  # AppendRotate
        ("表情骨", (0.0, 13.5, -0.3), 0, 0, 0x1A, b""),
    ]
    assert [b[0] for b in bone_defs] == BONE_NAMES
    data += integer(len(bone_defs))
    for name, (bx, by, bz), parent, depth, flags, extra in bone_defs:
        data += text(name) + text("")
        data += struct.pack("<3fbiH3f", bx, by, bz, parent, depth, flags, 0.0, -0.5, 0.0)
        data += extra

    # Morphs: 0 = vertex morph ("笑い"), 1 = bone morph ("装飾動" targeting bone 14)
    data += integer(2)
    data += text("笑い") + text("") + struct.pack("<BBi", 3, 1, 4)
    for vi in range(mouth_start, mouth_start + 4):
        data += struct.pack("<B3f", vi, 0.0, 0.15, 0.0)
    bm_q = q_axis("Z", 10.0)
    data += text("装飾動") + text("") + struct.pack("<BBi", 4, 2, 1)
    data += struct.pack("<b3f4f", 14, 0.0, 0.2, 0.0, *bm_q)

    # Display frames, rigid bodies, joints = 0
    data += integer(0) * 3
    return bytes(data)


# =====================================================================
# Self-authored PMM 0002 builder + independent binary parser
# =====================================================================

LINEAR_4 = bytes([20, 20, 107, 107] * 4)
LINEAR_6 = bytes([20, 20, 107, 107] * 6)
TARGET_BOX_X = """xof 0303txt 0032
Mesh TargetBox {
8;
-0.5;-1.0;-0.5;,0.5;-1.0;-0.5;,0.5;0.0;-0.5;,-0.5;0.0;-0.5;,
-0.5;-1.0;0.5;,0.5;-1.0;0.5;,0.5;0.0;0.5;,-0.5;0.0;0.5;;
6;
4;0,3,2,1;,4;4,5,6,7;,4;0,1,5,4;,4;0,4,7,3;,4;1,2,6,5;,4;3,7,6,2;;
}
"""


def pmm_str(value):
    raw = value.encode("cp932")
    assert len(raw) <= 255
    return bytes([len(raw)]) + raw


def pmm_fixed(value, width):
    raw = value.encode("cp932")
    assert len(raw) <= width
    return raw + bytes(width - len(raw))


def build_pmm(
    *,
    last_frame,
    bone_tracks,
    accessories,
    morph_tracks=None,
    pmx_path="actor.pmx",
    actor_idx=7,
    constraint_bones=(10,),
    op_subjects=(),
    op_bindings=None,
):
    """Build a valid PMM 0002 binary for the 15-bone realistic rig."""
    morph_tracks = morph_tracks or {0: [(0, 0.0)], 1: [(0, 0.6)]}
    if op_bindings is None:
        op_bindings = [(-1, -1)] * len(op_subjects)
    assert len(op_bindings) == len(op_subjects)
    out_bytes = bytearray()

    # Header (30B) + view/panel settings
    out_bytes += b"Polygon Movie maker 0002" + bytes(6)
    out_bytes += struct.pack("<3if7BBB", 800, 600, 400, 35.0, 0, 0, 0, 0, 0, 0, 0, actor_idx, 1)

    # Single model (actor_idx)
    out_bytes += bytes([actor_idx])
    out_bytes += pmm_str("RigA") + pmm_str("RigA") + pmm_fixed(pmx_path, 256) + bytes([0])
    out_bytes += struct.pack("<i", len(BONE_NAMES))
    for bname in BONE_NAMES:
        out_bytes += pmm_str(bname)
    out_bytes += struct.pack("<i", len(MORPH_NAMES))
    for mname in MORPH_NAMES:
        out_bytes += pmm_str(mname)
    out_bytes += struct.pack("<i", len(constraint_bones))
    for cb in constraint_bones:
        out_bytes += struct.pack("<i", cb)
    out_bytes += struct.pack("<i", len(op_subjects))
    for op_subj in op_subjects:
        out_bytes += struct.pack("<i", op_subj)
    out_bytes += struct.pack("<BBi4iBii", 0, 1, 0, -1, -1, -1, -1, 0, 0, last_frame)

    # Bone keyframes (linked lists per bone)
    n_bones = len(BONE_NAMES)
    next_obj = n_bones + 10
    initial_bones = []
    extra_bones = []
    bone_states = []
    for bi in range(n_bones):
        entries = sorted(bone_tracks.get(bi, [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None)]), key=lambda r: r[0])
        assert entries[0][0] == 0
        ids = [bi] + [next_obj + k for k in range(len(entries) - 1)]
        next_obj += max(0, len(entries) - 1)
        for k, (frame, pos, rot, interp) in enumerate(entries):
            prev_id = 0 if k == 0 else ids[k - 1]
            nxt_id = 0 if k + 1 == len(entries) else ids[k + 1]
            ctrl = LINEAR_4 if interp is None else bytes(interp)
            body = struct.pack("<3i", frame, prev_id, nxt_id) + ctrl + struct.pack("<7fBB", *pos, *rot, 0, 0)
            if k == 0:
                initial_bones.append(body)
                bone_states.append(struct.pack("<7f3B", *pos, *rot, 0, 0, 0))
            else:
                extra_bones.append(struct.pack("<i", ids[k]) + body)

    out_bytes += b"".join(initial_bones)
    out_bytes += struct.pack("<i", len(extra_bones)) + b"".join(extra_bones)

    # Morph keyframes
    n_morphs = len(MORPH_NAMES)
    next_mobj = n_morphs + 10
    initial_morphs = []
    extra_morphs = []
    morph_states = []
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
                initial_morphs.append(body)
                morph_states.append(struct.pack("<f", weight))
            else:
                extra_morphs.append(struct.pack("<i", ids[k]) + body)

    out_bytes += b"".join(initial_morphs)
    out_bytes += struct.pack("<i", len(extra_morphs)) + b"".join(extra_morphs)

    # Initial model keyframe + 0 extra model keyframes
    out_bytes += struct.pack("<3iB", 0, 0, 0, 1)
    out_bytes += bytes([1] * len(constraint_bones))
    for pm, pb in op_bindings:
        out_bytes += struct.pack("<2i", pm, pb)
    out_bytes += bytes([0])  # Selected=0
    out_bytes += struct.pack("<i", 0)

    # BoneStates, MorphStates, ConstraintStates, OutsideParentStates, Model tail flags
    out_bytes += b"".join(bone_states)
    out_bytes += b"".join(morph_states)
    out_bytes += bytes([1] * len(constraint_bones))
    for pm, pb in op_bindings:
        out_bytes += struct.pack("<4i", 0, 0, pm, pb)
    out_bytes += struct.pack("<BfBB", 0, 1.0, 1, 0)

    # Camera: initial at 0 + extra key at last_frame so playback duration >= last_frame
    cam_next = 2 if last_frame > 0 else 0
    out_bytes += struct.pack("<3if6f2i", 0, 0, cam_next, -26.0, 0.0, 12.0, 0.0, 0.0, 0.0, 0.0, -1, -1)
    out_bytes += LINEAR_6 + struct.pack("<BiB", 0, 35, 0)
    if last_frame > 0:
        out_bytes += struct.pack("<i", 1)
        out_bytes += struct.pack("<4if6f2i", 2, last_frame, 0, 0, -26.0, 0.0, 12.0, 0.0, 0.0, 0.0, 0.0, -1, -1)
        out_bytes += LINEAR_6 + struct.pack("<BiB", 0, 35, 0)
    else:
        out_bytes += struct.pack("<i", 0)
    out_bytes += struct.pack("<9fB", 0.0, 12.0, 0.0, 0.0, 12.0, -26.0, 0.0, 0.0, 0.0, 0)

    # Light
    out_bytes += struct.pack("<3i6fB", 0, 0, 0, 0.6, 0.6, 0.6, 0.5, -1.0, 1.0, 0)
    out_bytes += struct.pack("<i6f", 0, 0.6, 0.6, 0.6, 0.5, -1.0, 1.0)

    # Accessories
    out_bytes += struct.pack("<BiB", 0, 0, len(accessories))
    for _, name, _, _, _ in accessories:
        out_bytes += pmm_fixed(name, 100)
    for draw_idx, (acc_idx, name, x_file, pos, scale) in enumerate(accessories):
        out_bytes += bytes([acc_idx]) + pmm_fixed(name, 100) + pmm_fixed(x_file, 256) + bytes([draw_idx])
        # Initial accessory keyframe: trans, rot, scale
        out_bytes += struct.pack("<3iB2i7fBB", 0, 0, 0, 1, -1, -1, *pos, 0.0, 0.0, 0.0, scale, 0, 0)
        out_bytes += struct.pack("<i", 0)
        # Saved accessory state: trans, scale, rot
        out_bytes += struct.pack("<B2i7fBB", 1, -1, -1, *pos, scale, 0.0, 0.0, 0.0, 0, 0)

    # Settings + Gravity + SelfShadow + Tail
    out_bytes += struct.pack("<4iB3B2i", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
    out_bytes += bytes([0]) + pmm_fixed("", 256)
    out_bytes += struct.pack("<2if", 0, 0, 0.0) + pmm_fixed("", 256) + struct.pack("<i", 0)
    out_bytes += struct.pack("<2if", 0, 0, 0.0) + pmm_fixed("", 256) + struct.pack("<4B", 0, 0, 0, 0)
    out_bytes += struct.pack("<f2ifBB", 30.0, 0, 0, 0.0, 0, 0)  # PhysicsSimulationMode = 0
    # Gravity
    out_bytes += struct.pack("<fi3fB", 9.8, 0, 0.0, -1.0, 0.0, 0)
    out_bytes += struct.pack("<3iBif3fB", 0, 0, 0, 0, 0, 9.8, 0.0, -1.0, 0.0, 0)
    out_bytes += struct.pack("<i", 0)
    # SelfShadow
    out_bytes += struct.pack("<Bf", 1, 0.01)
    out_bytes += struct.pack("<3iBfB", 0, 0, 0, 1, 0.01, 0)
    out_bytes += struct.pack("<i", 0)
    # Settings tail
    out_bytes += struct.pack("<3iB2i", 0, 0, 0, 0, -1, -1) + bytes(64)
    out_bytes += struct.pack("<3BiB", 0, 0, 1, 0, 0)
    out_bytes += b"YDL!"
    return bytes(out_bytes)


def parse_pmm_bone_keys(data):
    """Independently parse PMM 0002 model-0 bone keyframes directly from raw bytes,
    verifying doubly-linked list integrity and returning (track, frame) -> record info."""
    assert data[:24] == b"Polygon Movie maker 0002"
    pos = 30 + 16 + 7 + 1
    model_count = data[pos]
    pos += 1
    assert model_count == 1
    actor_idx = data[pos]
    pos += 1
    for _ in range(2):
        n = data[pos]
        pos += 1 + n
    pos += 256 + 1  # path + FixedTrackCount
    bone_count = struct.unpack_from("<i", data, pos)[0]
    pos += 4
    for _ in range(bone_count):
        n = data[pos]
        pos += 1 + n
    morph_count = struct.unpack_from("<i", data, pos)[0]
    pos += 4
    for _ in range(morph_count):
        n = data[pos]
        pos += 1 + n
    ik_count = struct.unpack_from("<i", data, pos)[0]
    pos += 4 + 4 * ik_count
    op_count = struct.unpack_from("<i", data, pos)[0]
    pos += 4 + 4 * op_count
    pos += 1 + 1 + 4 + 16  # drawOrder, visible, selectedBone, selectedMorphs[4]
    exp_count = data[pos]
    pos += 1 + exp_count + 4 + 4  # expansionStates, vscroll, lastFrame

    by_obj = {}
    for bi in range(bone_count):
        rec_off = pos
        frame, prev_id, nxt_id = struct.unpack_from("<3i", data, pos)
        interp = data[pos + 12 : pos + 28]
        tr = struct.unpack_from("<3f", data, pos + 28)
        rot = struct.unpack_from("<4f", data, pos + 40)
        by_obj[bi] = dict(offset=rec_off, rotOffset=rec_off + 40, objectIndex=bi, frame=frame,
                          prev=prev_id, nxt=nxt_id, trans=tr, rot=rot, interp=interp)
        pos += 58

    extra_count = struct.unpack_from("<i", data, pos)[0]
    pos += 4
    for _ in range(extra_count):
        rec_off = pos
        obj_id, frame, prev_id, nxt_id = struct.unpack_from("<4i", data, pos)
        interp = data[pos + 16 : pos + 32]
        tr = struct.unpack_from("<3f", data, pos + 32)
        rot = struct.unpack_from("<4f", data, pos + 44)
        assert obj_id not in by_obj and obj_id >= bone_count
        by_obj[obj_id] = dict(offset=rec_off, rotOffset=rec_off + 44, objectIndex=obj_id, frame=frame,
                              prev=prev_id, nxt=nxt_id, trans=tr, rot=rot, interp=interp)
        pos += 62

    # Walk every bone's doubly-linked list and verify strict frame monotonicity & total coverage
    reached = set()
    tracks = {}
    for bi in range(bone_count):
        track_id = f"m{actor_idx}/b{bi}"
        cur, prev_expected, prev_frame = bi, 0, -1
        while True:
            assert cur not in reached
            reached.add(cur)
            rec = by_obj[cur]
            assert rec["prev"] == prev_expected and rec["frame"] > prev_frame
            assert (rec["frame"] == 0) == (cur == bi)
            tracks[track_id, rec["frame"]] = rec
            if rec["nxt"] == 0:
                break
            prev_expected, cur, prev_frame = cur, rec["nxt"], rec["frame"]
    assert reached == set(by_obj)
    return tracks


# =====================================================================
# Shared CLI / test helpers
# =====================================================================

def save(path: Path, data):
    path.write_text(json.dumps(data, indent=2), encoding="utf-8")
    return path


def snapshot(folder: Path):
    return {p.relative_to(folder): p.read_bytes() for p in folder.rglob("*") if p.is_file()}


def sha256_file(path: Path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def cli(*args, error=None, forbid=()):
    p = subprocess.run(["dotnet", str(dll), *map(str, args)], capture_output=True)
    for secret in forbid:
        assert secret not in (p.stdout + p.stderr), (secret, args[:4])
    if error is not None:
        assert p.returncode == 1, (args[:4], p.returncode, p.stderr[:500], p.stdout[:300])
        payload = json.loads(p.stderr)
        assert error in payload["error"], (args[:4], error, payload)
        return payload
    assert p.returncode == 0, (args[:4], p.returncode, p.stderr[:500])
    return json.loads(p.stdout) if p.stdout else None


def ok(label):
    print("PASS", label, flush=True)


def dense_rig_tracks(last_frame, overrides=None):
    """Build dense 0..last_frame tracks for all 15 bones with active IK & AppendRotate."""
    overrides = overrides or {}
    tracks = {}
    for bi in range(len(BONE_NAMES)):
        rows = []
        for f in range(last_frame + 1):
            pos = (0.0, 0.0, 0.0)
            rot = (0.0, 0.0, 0.0, 1.0)
            if bi == 10:  # active foot IK target shifted so leg bends!
                pos = (0.0, 0.6, -0.4)
            elif bi == 12:  # active unrelated AppendRotate source!
                rot = q_axis("Z", 20.0)
            if (bi, f) in overrides:
                ov = overrides[bi, f]
                if len(ov) == 4:
                    rot = ov
                else:
                    pos, rot = ov
            rows.append((f, pos, rot, None))
        tracks[bi] = rows
    return tracks


def observe_tracks(folder: Path, book: Path, tracks, start, end, prefix=(), contact=None, pose_intent=None, label="obs"):
    req = dict(actor=7, tracks=list(tracks), start=start, end=end, detail=True)
    if contact is not None:
        req["contact"] = contact
    if pose_intent is not None:
        req["poseIntent"] = pose_intent
    return cli(*prefix, "observe", book, save(folder / f"{label}.json", req))


def trace_map(obs_result):
    root = obs_result["observation"] if "observation" in obs_result else obs_result
    return {row["track"]: [s["pose"] for s in row["samples"]] for row in root["traces"]}


def verify_native_quaternion_changes(
    preview, orig_pmm_bytes, exported_pmm_bytes, axis_groups, *, is_baked=False
):
    """Independently parse exported PMM 0002 bytes, verify every multi-axis localQuaternion
    change matches exact stored float32 bytes, unit length, hemisphere, and independent
    Euler decomposition against audit.motion."""
    orig_keys = parse_pmm_bone_keys(orig_pmm_bytes)
    new_keys = parse_pmm_bone_keys(exported_pmm_bytes)
    expected_bytes = bytearray(orig_pmm_bytes) if not is_baked else None

    motion_by_track = {}
    for m in preview["audit"]["motion"]:
        motion_by_track.setdefault(m["track"], []).append(m)

    start = preview["request"]["start"]
    for change in preview["changes"]:
        track, f = change["track"], change["frame"]
        assert change["action"] == "localQuaternion", change
        rec = new_keys[track, f]
        assert change["objectIndex"] == rec["objectIndex"]
        assert change["offset"] == rec["rotOffset"]
        stored_q = struct.unpack_from("<4f", exported_pmm_bytes, rec["rotOffset"])
        assert math.dist(stored_q, change["after"]) < 1e-6, (stored_q, change["after"])
        assert abs(q_dot(stored_q, stored_q) - 1.0) < 1e-6, stored_q
        before_q = change["before"]
        assert q_dot(before_q, stored_q) > 0.0, ("hemisphere flipped", before_q, stored_q)

        # Independent Python multi-axis decomposition must match audit.motion angles
        axes = axis_groups[track]
        decomp = q_decompose(stored_q, axes)
        frame_idx = f - start
        audited = [entry["angles"][frame_idx] for entry in motion_by_track[track]]
        for d_val, a_val in zip(decomp, audited, strict=True):
            assert abs(d_val - a_val) < 1e-3, (track, f, axes, decomp, audited)

        if expected_bytes is not None:
            off = rec["rotOffset"]
            expected_bytes[off : off + 16] = exported_pmm_bytes[off : off + 16]

    if expected_bytes is not None:
        assert bytes(expected_bytes) == exported_pmm_bytes != orig_pmm_bytes


def reject_solve(folder: Path, book: Path, req_obj, error, label, prefix=()):
    plan = save(folder / f"reject_{label}.json", req_obj)
    before = snapshot(folder)
    cli(*prefix, "solve-preview", book, plan, error=error)
    refusal = cli(*prefix, "solve-apply", book, plan, "unapproved", folder / "blocked.ydlp", error=error)
    assert snapshot(folder) == before, f"atomic refusal violated in {label}"
    return refusal


UNRELATED_TRACKS = [f"m7/b{i}" for i in (6, 7, 8, 9, 10, 11, 12, 13, 14)]


# =====================================================================
# SCENARIO 1: Dependency-Scoped FK Independence on Realistic Rig
# =====================================================================
s1 = out / "scenario1_realistic_rig"
s1.mkdir()
(s1 / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(s1 / "actor.pmx").write_bytes(build_realistic_pmx())
(s1 / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
(s1 / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")

s1_target_pos = v_add(WRIST_PIVOT, q_rot(q_axis("Z", 22.0), WRIST_LOCAL_PT))
s1_pmm = s1 / "scene.pmm"
s1_pmm.write_bytes(build_pmm(
    last_frame=10,
    bone_tracks=dense_rig_tracks(10),
    accessories=[
        (0, "Target", "target.x", s1_target_pos, 1.0),
        (1, "Floor", "floor.x", PROTECT_ROOT_PT, 1.0),
    ],
))
s1_scope = save(s1 / "scope.json", dict(
    actor=7, start=0, end=11,
    tracks=[f"m7/b{i}" for i in range(1, 15)],
    locks=[dict(track="m7/b4", start=0, end=11)],
))
s1_book = s1 / "rig.ydlp"
cli("import", s1_pmm, 932, s1_scope, s1_book)
s1_rev = cli("info", s1_book)["revision"]

s1_goal = dict(
    source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
    accessory=0, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005,
)
s1_protect = [dict(
    source="m7/b0", point=[0, 0, 0], axis=[0, 0, 1],
    accessory=1, targetPoint=[0, 0, 0], vertex=0, tolerance=0.00005,
)]
s1_req_obj = dict(
    revision=s1_rev, actor=7, start=3, end=6, mode="contact",
    goal=s1_goal,
    joints=[dict(track=f"m7/b{i}", pmxIndex=i, axis="Z", min=-60, max=60) for i in (3, 2, 1)],
    iterations=48, maxError=0.00005, maxStep=35, maxAcceleration=70,
    protect=s1_protect,
)
s1_req = save(s1 / "arm_req.json", s1_req_obj)

# Verify realistic rig features are genuinely active before solve
s1_obs_before = observe_tracks(s1, s1_book, [f"m7/b{i}" for i in range(15)], 0, 11, contact=s1_goal, label="obs_before")
s1_traces_before = trace_map(s1_obs_before)
# Foot IK moved ankle (b9) away from rest (0.5, 0.5, 0) toward shifted target (0.5, 1.1, -0.4) and bent knee (b8)
assert math.dist(s1_traces_before["m7/b9"][4]["world"]["position"], (0.5, 0.5, 0.0)) > 0.5
assert math.dist(s1_traces_before["m7/b9"][4]["world"]["position"], (0.5, 1.1, -0.4)) < 0.1
assert abs(s1_traces_before["m7/b8"][4]["world"]["rotation"][3]) < 0.999
# Unrelated AppendRotate rotated b13 (~10 deg around Z)
assert abs(s1_traces_before["m7/b13"][4]["world"]["rotation"][2] - math.sin(math.radians(5.0))) < 1e-4
# Unrelated PmxMorphType.Bone displaced b14 (+0.12 in Y from weight 0.6 * 0.2)
assert abs(s1_traces_before["m7/b14"][4]["world"]["position"][1] - 13.62) < 1e-4

# Pure-FK arm solve on realistic rig succeeds cleanly
snap_before = snapshot(s1)
s1_prev = cli("solve-preview", s1_book, s1_req)
assert snapshot(s1) == snap_before
assert s1_prev["audit"]["peakError"] <= 0.00005
assert [c["track"] for c in s1_prev["changes"]] == ["m7/b3"]
assert abs(s1_prev["changes"][0]["after"][0] - 22.0) < 1e-3

s1_solved = s1 / "solved.ydlp"
assert cli("solve-apply", s1_book, s1_req, s1_prev["token"], s1_solved) == s1_prev
s1_exp = s1 / "solved.pmm"
cli("export", s1_solved, s1_exp)
s1_fresh = s1 / "fresh.ydlp"
cli("import", s1_exp, 932, s1_scope, s1_fresh)

s1_obs_after = observe_tracks(s1, s1_fresh, [f"m7/b{i}" for i in range(15)], 0, 11, contact=s1_goal, label="obs_after")
s1_traces_after = trace_map(s1_obs_after)
assert s1_obs_after["contact"]["samples"][4]["range"] <= 0.00005
assert s1_obs_after["contact"]["samples"][4]["vertexHit"]["nearSurface"]
# All unrelated leg IK, hair DeformAfterPhysics, AppendRotate, and Bone-morph bones are bit-for-bit untouched
for tr in UNRELATED_TRACKS:
    assert s1_traces_after[tr] == s1_traces_before[tr], f"unrelated bone world pose changed: {tr}"

s1_undo = s1 / "undo.ydlp"
cli("undo", s1_solved, s1_prev["nextRevision"], s1_undo)
assert s1_undo.read_bytes() == s1_book.read_bytes()
ok("Scenario 1a: pure-FK arm solve succeeds on realistic rig with active foot IK, hair physics, append & bone morph untouched")

# Scenario 1b: Rejection cases on the same realistic rig family (all must refuse atomically)
def s1_reject_bone(label, bone_idx):
    tr = f"m7/b{bone_idx}"
    req = dict(
        revision=s1_rev, actor=7, start=3, end=6, mode="contact",
        goal=dict(source=tr, point=[0, -0.2, 0], axis=[0, 0, 1], accessory=0, targetPoint=[0, 0, 0], tolerance=0.05),
        joints=[dict(track=tr, pmxIndex=bone_idx, axis="Z", min=-45, max=45)],
        iterations=16, maxError=0.05, maxStep=30, maxAcceleration=60,
    )
    reject_solve(s1, s1_book, req, "requires independent FK rig", label)

s1_reject_bone("ik_link_knee", 8)
s1_reject_bone("ik_link_thigh", 7)
s1_reject_bone("ik_target_ankle", 9)
s1_reject_bone("ik_controller", 10)
s1_reject_bone("ik_ancestor_lowerbody", 6)
s1_reject_bone("hair_deform_after_physics", 11)
s1_reject_bone("bone_morph_target", 14)

# Unauthorized AppendRotate dependent OUTSIDE arm's descendant chain
s1_app = out / "scenario1_arm_append"
s1_app.mkdir()
(s1_app / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(s1_app / "actor.pmx").write_bytes(build_realistic_pmx(arm_append=True))
(s1_app / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
(s1_app / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")
(s1_app / "scene.pmm").write_bytes(s1_pmm.read_bytes())
s1_app_book = s1_app / "rig.ydlp"
cli("import", s1_app / "scene.pmm", 932, s1_scope, s1_app_book)
s1_app_rev = cli("info", s1_app_book)["revision"]
reject_solve(s1_app, s1_app_book, dict(s1_req_obj, revision=s1_app_rev),
             "requires independent FK rig", "external_append_dependent")
ok("Scenario 1b: all 7 coupled IK / hair / bone-morph / external-append rejection cases refused atomically")


# =====================================================================
# SCENARIO 2: Same-Bone 2-Axis & 3-Axis Co-Solving (Position + poseIntent)
# =====================================================================
s2 = out / "scenario2_multiaxis"
s2.mkdir()
(s2 / "white.bmp").write_bytes(bitmap((255, 255, 255)))
s2_pmx = s2 / "actor.pmx"
s2_pmx.write_bytes(build_realistic_pmx())
s2_target_x = s2 / "target.x"
s2_target_x.write_text(TARGET_BOX_X, encoding="ascii")
(s2 / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")

# Target positions:
# a0: out-of-plane 3D wrist contact from [X, Y] = [28, -34]
q_2a = q_compose(["X", "Y"], [28.0, -34.0])
pos_2a = v_add(WRIST_PIVOT, q_rot(q_2a, WRIST_LOCAL_PT))
# a1: elevated off-center head gaze target
pos_gaze = (3.0, 15.2, 4.0)
# a2: 3-axis contact + directional facing from [X, Y, Z] = [25, -32, 40]
q_3a = q_compose(["X", "Y", "Z"], [25.0, -32.0, 40.0])
pos_3a = v_add(WRIST_PIVOT, q_rot(q_3a, WRIST_LOCAL_PT))
dir_3a = q_rot(q_3a, (0.0, 0.0, 1.0))

s2_pmm = s2 / "scene.pmm"
s2_pmm_bytes = build_pmm(
    last_frame=10,
    bone_tracks=dense_rig_tracks(10),
    accessories=[
        (0, "Target2A", "target.x", pos_2a, 1.0),
        (1, "GazeMark", "target.x", pos_gaze, 1.0),
        (2, "Target3A", "target.x", pos_3a, 1.0),
        (3, "Floor", "floor.x", PROTECT_ROOT_PT, 1.0),
    ],
)
s2_pmm.write_bytes(s2_pmm_bytes)
s2_scope = save(s2 / "scope.json", dict(
    actor=7, start=0, end=11,
    tracks=["m7/b1", "m7/b2", "m7/b3", "m7/b5"],
    locks=[dict(track="m7/b4", start=0, end=11)],
))
s2_book = s2 / "rig.ydlp"
cli("import", s2_pmm, 932, s2_scope, s2_book)
s2_rev = cli("info", s2_book)["revision"]
s2_protect = [dict(source="m7/b0", point=[0, 0, 0], axis=[0, 0, 1], accessory=3, targetPoint=[0, 0, 0], vertex=0, tolerance=0.00005)]
s2_before_traces = trace_map(observe_tracks(s2, s2_book, UNRELATED_TRACKS, 0, 11, label="s2_unrel_before"))

# --- 2a: 2-axis position-only contact ([m7/b3.X, m7/b3.Y]) ---
goal_2a = dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
               accessory=0, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005)
joints_2a = [
    dict(track="m7/b3", pmxIndex=3, axis="X", min=-80, max=80),
    dict(track="m7/b3", pmxIndex=3, axis="Y", min=-80, max=80),
]
req_2a_obj = dict(
    revision=s2_rev, actor=7, start=3, end=6, mode="contact",
    goal=goal_2a, joints=joints_2a, iterations=64, maxError=0.00005,
    maxStep=60, maxAcceleration=120, protect=s2_protect,
)
req_2a = save(s2 / "req_2a.json", req_2a_obj)
snap = snapshot(s2)
prev_2a = cli("solve-preview", s2_book, req_2a)
assert snapshot(s2) == snap
assert len(prev_2a["changes"]) == 1 and prev_2a["changes"][0]["action"] == "localQuaternion"
assert prev_2a["audit"]["peakError"] <= 0.00005
assert all(abs(m["angles"][1]) > 10.0 for m in prev_2a["audit"]["motion"])

solved_2a = s2 / "solved_2a.ydlp"
assert cli("solve-apply", s2_book, req_2a, prev_2a["token"], solved_2a) == prev_2a
exp_2a = s2 / "solved_2a.pmm"
cli("export", solved_2a, exp_2a)
verify_native_quaternion_changes(prev_2a, s2_pmm_bytes, exp_2a.read_bytes(), {"m7/b3": ["X", "Y"]})

fresh_2a = s2 / "fresh_2a.ydlp"
cli("import", exp_2a, 932, s2_scope, fresh_2a)
obs_2a = observe_tracks(s2, fresh_2a, ["m7/b3", *UNRELATED_TRACKS], 0, 11, contact=goal_2a, label="obs_2a")
assert obs_2a["contact"]["samples"][4]["range"] <= 0.00005
assert obs_2a["contact"]["samples"][4]["vertexHit"]["nearSurface"]
t_2a = trace_map(obs_2a)
for tr in UNRELATED_TRACKS:
    assert t_2a[tr] == s2_before_traces[tr]
undo_2a = s2 / "undo_2a.ydlp"
cli("undo", solved_2a, prev_2a["nextRevision"], undo_2a)
assert undo_2a.read_bytes() == s2_book.read_bytes()
ok("Scenario 2a: 2-axis position-only contact (wrist X+Y) with native PMM byte check, observe & undo")

# --- 2b: 3-DOF [wrist.X, wrist.Y, elbow.Z] prefers 1-bone multi-axis over moving elbow ---
req_pref = save(s2 / "req_pref.json", dict(
    req_2a_obj,
    joints=[*joints_2a, dict(track="m7/b2", pmxIndex=2, axis="Z", min=-80, max=80)],
))
prev_pref = cli("solve-preview", s2_book, req_pref)
assert prev_pref["audit"]["peakError"] <= 0.00005
assert [c["track"] for c in prev_pref["changes"]] == ["m7/b3"]
assert prev_pref["audit"]["motion"][2]["track"] == "m7/b2"
assert prev_pref["audit"]["motion"][2]["angles"] == [0, 0, 0]
ok("Scenario 2b: 3-DOF [wrist.X, wrist.Y, elbow.Z] prefers 1-bone multi-axis over moving elbow")

# --- 2c: 2-axis head gaze (head.Y + head.X aiming at elevated off-center target) ---
goal_gaze = dict(source="m7/b5", point=[0, 0, 0], axis=[0, 0, 1],
                 accessory=1, targetPoint=[0, 0, 0], tolerance=0.001)
req_gaze = save(s2 / "req_gaze.json", dict(
    revision=s2_rev, actor=7, start=3, end=6, mode="gaze",
    goal=goal_gaze,
    joints=[
        dict(track="m7/b5", pmxIndex=5, axis="Y", min=-90, max=90),
        dict(track="m7/b5", pmxIndex=5, axis="X", min=-90, max=90),
    ],
    iterations=64, maxError=0.001, maxStep=60, maxAcceleration=120, protect=s2_protect,
))
prev_gaze = cli("solve-preview", s2_book, req_gaze)
assert len(prev_gaze["changes"]) == 1 and prev_gaze["changes"][0]["action"] == "localQuaternion"
assert prev_gaze["audit"]["peakError"] <= 0.001
assert all(abs(m["angles"][1]) > 10.0 for m in prev_gaze["audit"]["motion"])
solved_gaze = s2 / "solved_gaze.ydlp"
assert cli("solve-apply", s2_book, req_gaze, prev_gaze["token"], solved_gaze) == prev_gaze
exp_gaze = s2 / "solved_gaze.pmm"
cli("export", solved_gaze, exp_gaze)
verify_native_quaternion_changes(prev_gaze, s2_pmm_bytes, exp_gaze.read_bytes(), {"m7/b5": ["Y", "X"]})
fresh_gaze = s2 / "fresh_gaze.ydlp"
cli("import", exp_gaze, 932, s2_scope, fresh_gaze)
obs_gaze = observe_tracks(s2, fresh_gaze, ["m7/b5", *UNRELATED_TRACKS], 0, 11, contact=goal_gaze, label="obs_gaze")
assert obs_gaze["contact"]["samples"][4]["gazeDegrees"] <= 0.001
for tr in UNRELATED_TRACKS:
    assert trace_map(obs_gaze)[tr] == s2_before_traces[tr]
undo_gaze = s2 / "undo_gaze.ydlp"
cli("undo", solved_gaze, prev_gaze["nextRevision"], undo_gaze)
assert undo_gaze.read_bytes() == s2_book.read_bytes()
ok("Scenario 2c: 2-axis head gaze (head Y+X) to elevated off-center target, PMM bytes, observe & undo")

# --- 2d: 3-axis poseIntent co-solving (wrist X+Y+Z simultaneous 3D contact + directional facing) ---
pmx_sha = sha256_file(s2_pmx)
x_sha = sha256_file(s2_target_x)
goal_3a = dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
               accessory=2, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005)
intent_3a = dict(
    revision=s2_rev, modelSha256=pmx_sha, source="m7/b3",
    point=list(WRIST_LOCAL_PT), axis=[0, 0, 1], twistAxis=[0, 1, 0],
    target=dict(frame="a2", sha256=x_sha, point=[0, 0, 0]),
    facing=dict(frame="world", point=[0, 0, 0], axis=list(dir_3a)),
    vertices=[WRIST_TIP_VERTEX],
    intent="3-axis wrist contact with calibrated facing",
    limits=dict(position=0.00005, facingDegrees=0.001, bendDegrees=180,
                absoluteTwistDegrees=120, jointStepDegrees=120),
)
joints_3a = [
    dict(track="m7/b3", pmxIndex=3, axis="X", min=-85, max=85),
    dict(track="m7/b3", pmxIndex=3, axis="Y", min=-85, max=85),
    dict(track="m7/b3", pmxIndex=3, axis="Z", min=-85, max=85),
]
req_3a_obj = dict(
    revision=s2_rev, actor=7, start=3, end=6, mode="contact",
    goal=goal_3a, joints=joints_3a, iterations=64, maxError=0.00005,
    maxStep=60, maxAcceleration=120, protect=s2_protect, poseIntent=intent_3a,
)
req_3a = save(s2 / "req_3a.json", req_3a_obj)
prev_3a = cli("solve-preview", s2_book, req_3a)
assert len(prev_3a["changes"]) == 1 and prev_3a["changes"][0]["action"] == "localQuaternion"
assert prev_3a["audit"]["peakError"] <= 0.00005
assert all(abs(m["angles"][1]) > 10.0 for m in prev_3a["audit"]["motion"])
pi_report = prev_3a["trials"][-1]["poseIntent"]
pi_center = pi_report["samples"][1]
assert pi_center["checks"]["facing"] and pi_center["checks"]["position"] and pi_center["checks"]["twist"]
assert pi_center["facingDegrees"] <= 0.001 and pi_center["positionError"] <= 0.00005

solved_3a = s2 / "solved_3a.ydlp"
assert cli("solve-apply", s2_book, req_3a, prev_3a["token"], solved_3a) == prev_3a
exp_3a = s2 / "solved_3a.pmm"
cli("export", solved_3a, exp_3a)
verify_native_quaternion_changes(prev_3a, s2_pmm_bytes, exp_3a.read_bytes(), {"m7/b3": ["X", "Y", "Z"]})

fresh_3a = s2 / "fresh_3a.ydlp"
cli("import", exp_3a, 932, s2_scope, fresh_3a)
fresh_3a_rev = cli("info", fresh_3a)["revision"]
obs_3a = observe_tracks(
    s2, fresh_3a, ["m7/b3", *UNRELATED_TRACKS], 3, 6,
    contact=goal_3a, pose_intent=dict(intent_3a, revision=fresh_3a_rev), label="obs_3a",
)
assert obs_3a["poseIntent"] == pi_report
assert obs_3a["contact"]["samples"][1]["range"] <= 0.00005
assert obs_3a["contact"]["samples"][1]["vertexHit"]["nearSurface"]
for tr in UNRELATED_TRACKS:
    assert trace_map(obs_3a)[tr] == s2_before_traces[tr][3:6]
undo_3a = s2 / "undo_3a.ydlp"
cli("undo", solved_3a, prev_3a["nextRevision"], undo_3a)
assert undo_3a.read_bytes() == s2_book.read_bytes()
ok("Scenario 2d: 3-axis poseIntent co-solving (wrist X+Y+Z) with PMM byte check, observe & undo")

# --- 2e: Scenario 2 Rejections ---
# 1. Duplicate axis on same bone
reject_solve(s2, s2_book, dict(req_2a_obj, joints=[
    dict(track="m7/b3", pmxIndex=3, axis="X", min=-80, max=80),
    dict(track="m7/b3", pmxIndex=3, axis="X", min=-80, max=80),
]), "invalid joint order", "dup_axis")

# 2. Non-contiguous bone
reject_solve(s2, s2_book, dict(req_2a_obj, joints=[
    dict(track="m7/b3", pmxIndex=3, axis="X", min=-80, max=80),
    dict(track="m7/b2", pmxIndex=2, axis="Z", min=-80, max=80),
    dict(track="m7/b3", pmxIndex=3, axis="Y", min=-80, max=80),
]), "invalid joint order", "non_contiguous")

# 3 & 4. FixedAxis rejected; orthogonal LocalAxis succeeds; skewed LocalAxis rejected
fdir_fixed = out / "scenario2_fixed_axis"
fdir_fixed.mkdir()
(fdir_fixed / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(fdir_fixed / "actor.pmx").write_bytes(build_realistic_pmx(wrist_fixed_axis=True))
(fdir_fixed / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
(fdir_fixed / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")
(fdir_fixed / "scene.pmm").write_bytes(s2_pmm_bytes)
fbook_fixed = fdir_fixed / "rig.ydlp"
cli("import", fdir_fixed / "scene.pmm", 932, s2_scope, fbook_fixed)
frev_fixed = cli("info", fbook_fixed)["revision"]
reject_solve(fdir_fixed, fbook_fixed, dict(req_2a_obj, revision=frev_fixed), "unsupported local rotation controls", "fixed_axis")

# 4a. Orthogonal LocalAxis (canonical & permuted) succeeds in multi-axis solve-preview + solve-apply + export
for la_label, la_vecs, la_joints, check_canon in [
    ("local_axis_ortho", ((1.0, 0.0, 0.0), (0.0, 0.0, 1.0)), joints_2a, True),
    ("local_axis_permuted", ((0.0, 1.0, 0.0), (0.0, 0.0, 1.0)), [
        dict(track="m7/b3", pmxIndex=3, axis="Y", min=-80, max=80),
        dict(track="m7/b3", pmxIndex=3, axis="X", min=-80, max=80),
    ], False),
]:
    fdir = out / f"scenario2_{la_label}"
    fdir.mkdir()
    (fdir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (fdir / "actor.pmx").write_bytes(build_realistic_pmx(wrist_local_axis=la_vecs))
    (fdir / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
    (fdir / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")
    (fdir / "scene.pmm").write_bytes(s2_pmm_bytes)
    fbook = fdir / "rig.ydlp"
    cli("import", fdir / "scene.pmm", 932, s2_scope, fbook)
    frev = cli("info", fbook)["revision"]
    freq = save(fdir / "req.json", dict(req_2a_obj, revision=frev, joints=la_joints))
    fprev = cli("solve-preview", fbook, freq)
    assert len(fprev["changes"]) == 1 and fprev["changes"][0]["action"] == "localQuaternion", fprev
    assert fprev["audit"]["peakError"] <= 0.00005, fprev["audit"]
    fsolved = fdir / "solved.ydlp"
    assert cli("solve-apply", fbook, freq, fprev["token"], fsolved) == fprev
    fexp = fdir / "solved.pmm"
    cli("export", fsolved, fexp)
    if check_canon:
        verify_native_quaternion_changes(fprev, s2_pmm_bytes, fexp.read_bytes(), {"m7/b3": ["X", "Y"]})
    else:
        # Permuted (lx=(0,1,0), ly=(-1,0,0), lz=(0,0,1)) with [Y, X] recovers [-28, -34]
        motion = fprev["audit"]["motion"]
        assert abs(motion[0]["angles"][1] - (-28.0)) < 1e-2, motion[0]
        assert abs(motion[1]["angles"][1] - (-34.0)) < 1e-2, motion[1]
        ffresh = fdir / "fresh.ydlp"
        cli("import", fexp, 932, s2_scope, ffresh)
        fobs = observe_tracks(fdir, ffresh, ["m7/b3"], 3, 6, contact=goal_2a, label="obs")
        assert fobs["contact"]["samples"][1]["range"] <= 0.00005, fobs["contact"]
        assert fobs["contact"]["samples"][1]["vertexHit"]["nearSurface"]
    fundo = fdir / "undo.ydlp"
    cli("undo", fsolved, fprev["nextRevision"], fundo)
    assert fundo.read_bytes() == fbook.read_bytes()

# 4b. Non-orthogonal / skewed LocalAxis strictly rejects with "nonorthogonal PMX axes"
fdir_skew = out / "scenario2_local_axis_skewed"
fdir_skew.mkdir()
(fdir_skew / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(fdir_skew / "actor.pmx").write_bytes(build_realistic_pmx(wrist_local_axis=((1.0, 0.0, 0.0), (0.5, 0.866, 0.0))))
(fdir_skew / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
(fdir_skew / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")
(fdir_skew / "scene.pmm").write_bytes(s2_pmm_bytes)
fbook_skew = fdir_skew / "rig.ydlp"
cli("import", fdir_skew / "scene.pmm", 932, s2_scope, fbook_skew)
frev_skew = cli("info", fbook_skew)["revision"]
reject_solve(fdir_skew, fbook_skew, dict(req_2a_obj, revision=frev_skew), "nonorthogonal PMX axes", "local_axis_skewed")

# 5. Off-manifold 2-axis initial key
def s2_variant(name, overrides, req_builder, expected_err):
    vdir = out / f"scenario2_{name}"
    vdir.mkdir()
    (vdir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (vdir / "actor.pmx").write_bytes(build_realistic_pmx())
    (vdir / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
    (vdir / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")
    vpmm = vdir / "scene.pmm"
    vpmm.write_bytes(build_pmm(
        last_frame=10,
        bone_tracks=dense_rig_tracks(10, overrides=overrides),
        accessories=[
            (0, "Target2A", "target.x", pos_2a, 1.0),
            (1, "GazeMark", "target.x", (-5.0, 13.0, 0.0), 1.0),
            (2, "Target3A", "target.x", pos_3a, 1.0),
            (3, "Floor", "floor.x", PROTECT_ROOT_PT, 1.0),
        ],
    ))
    vbook = vdir / "rig.ydlp"
    cli("import", vpmm, 932, s2_scope, vbook)
    vrev = cli("info", vbook)["revision"]
    reject_solve(vdir, vbook, req_builder(vrev), expected_err, name)

s2_variant(
    "off_manifold",
    {(3, 4): q_compose(["X", "Y", "Z"], [15.0, -20.0, 30.0])},
    lambda rev: dict(req_2a_obj, revision=rev),
    "requires normalized multi-axis FK keys",
)

# 6. 3-axis gimbal singularity (|theta1| == 90 deg)
s2_variant(
    "gimbal_singularity",
    {(3, 4): q_compose(["X", "Y", "Z"], [10.0, 90.0, 20.0])},
    lambda rev: dict(req_2a_obj, revision=rev, joints=joints_3a),
    "gimbal singularity",
)

# 7a. Input half-turn (W == 0, non-singular Euler [120, 60, -90])
s2_variant(
    "input_half_turn",
    {(3, 4): q_compose(["X", "Y", "Z"], [120.0, 60.0, -90.0])},
    lambda rev: dict(req_2a_obj, revision=rev, joints=[
        dict(track="m7/b3", pmxIndex=3, axis=ax, min=-150, max=150) for ax in ("X", "Y", "Z")
    ]),
    "requires normalized multi-axis FK keys",
)

# 7b. Solved half-turn (orig Y=+90 to solved Y=-90 => dot(orig, qNew) == 0)
s2_variant(
    "solved_half_turn",
    {(5, 3): q_axis("Y", 45.0), (5, 4): q_axis("Y", 90.0), (5, 5): q_axis("Y", 45.0)},
    lambda rev: dict(
        revision=rev, actor=7, start=3, end=6, mode="gaze",
        goal=dict(source="m7/b5", point=[0, 0, 0], axis=[0, 0, 1], accessory=1, targetPoint=[0, 0, 0], tolerance=0.001),
        joints=[
            dict(track="m7/b5", pmxIndex=5, axis="Y", min=-120, max=120),
            dict(track="m7/b5", pmxIndex=5, axis="X", min=-60, max=60),
        ],
        iterations=32, maxError=0.001, maxStep=179, maxAcceleration=360,
    ),
    "ambiguous half turn",
)
ok("Scenario 2e: duplicate axis, non-contiguous bone, FixedAxis, skewed LocalAxis, off-manifold, gimbal & half-turn rejected; orthogonal LocalAxis solved")


# =====================================================================
# SCENARIO 3: Opt-In Sparse Track Safe Baking (bakeSparse: true)
# =====================================================================

def make_sparse_tracks(last_frame, wrist_entries):
    tracks = {}
    for bi in range(len(BONE_NAMES)):
        if bi == 0:
            tracks[bi] = [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None),
                (last_frame, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None),
            ]
        elif bi == 3:
            tracks[bi] = wrist_entries
        elif bi == 10:
            tracks[bi] = [(0, (0.0, 0.6, -0.4), (0.0, 0.0, 0.0, 1.0), None)]
        elif bi == 12:
            tracks[bi] = [(0, (0.0, 0.0, 0.0), q_axis("Z", 20.0), None)]
        else:
            tracks[bi] = [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None)]
    return tracks


# --- 3a: Sparse append-tail track (arm bones only at frame 0, solving [4, 7)) ---
s3a = out / "scenario3a_sparse_tail"
s3a.mkdir()
(s3a / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(s3a / "actor.pmx").write_bytes(build_realistic_pmx())
(s3a / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
(s3a / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")

s3a_pmm = s3a / "sparse_tail.pmm"
s3a_pmm_bytes = build_pmm(
    last_frame=20,
    bone_tracks=make_sparse_tracks(20, [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None)]),
    accessories=[
        (0, "Target2A", "target.x", pos_2a, 1.0),
        (1, "Floor", "floor.x", PROTECT_ROOT_PT, 1.0),
    ],
)
s3a_pmm.write_bytes(s3a_pmm_bytes)
s3a_scope = save(s3a / "scope.json", dict(
    actor=7, start=0, end=21,
    tracks=["m7/b1", "m7/b2", "m7/b3"],
    locks=[dict(track="m7/b4", start=0, end=21)],
))
s3a_book = s3a / "sparse.ydlp"
cli("import", s3a_pmm, 932, s3a_scope, s3a_book)
s3a_rev = cli("info", s3a_book)["revision"]

s3a_goal = dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
                accessory=0, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005)
s3a_protect = [dict(source="m7/b0", point=[0, 0, 0], axis=[0, 0, 1],
                    accessory=1, targetPoint=[0, 0, 0], vertex=0, tolerance=0.00005)]
s3a_base_req = dict(
    revision=s3a_rev, actor=7, start=4, end=7, mode="contact",
    goal=s3a_goal, joints=joints_2a, iterations=64, maxError=0.00005,
    maxStep=60, maxAcceleration=120, protect=s3a_protect,
)

# Default (omitted and false) must still reject with "missing FK key"
reject_solve(s3a, s3a_book, s3a_base_req, "missing FK key", "tail_omitted")
reject_solve(s3a, s3a_book, dict(s3a_base_req, bakeSparse=False), "missing FK key", "tail_false")

# Opt-in bakeSparse: true succeeds
s3a_req = save(s3a / "bake_req.json", dict(s3a_base_req, bakeSparse=True))
snap = snapshot(s3a)
s3a_prev = cli("solve-preview", s3a_book, s3a_req)
assert snapshot(s3a) == snap
assert s3a_prev["bake"]["addedKeys"] == 3
assert s3a_prev["bake"]["tracks"][0]["insertedFrames"] == [4, 5, 6]
assert s3a_prev["bake"]["tracks"][0]["peakOutsideDegrees"] == 0
assert s3a_prev["audit"]["peakError"] <= 0.00005

s3a_solved = s3a / "solved.ydlp"
assert cli("solve-apply", s3a_book, s3a_req, s3a_prev["token"], s3a_solved) == s3a_prev
s3a_hist = json.loads(s3a_solved.read_bytes())["history"]
assert len(s3a_hist) == 1 and set(s3a_hist[0]) == {"bake", "edits", "output"}
assert cli("info", s3a_solved)["revision"] == s3a_prev["nextRevision"]

s3a_exp = s3a / "solved.pmm"
s3a_insp = cli("export", s3a_solved, s3a_exp)
assert cli("inspect", s3a_exp, 932)["sha256"] == s3a_insp["sha256"]
wrist_frames = [k["frame"] for t in s3a_insp["timing"]["tracks"] if t["track"] == "m7/b3" for k in t["keys"]]
assert wrist_frames == [0, 4, 5, 6]
verify_native_quaternion_changes(s3a_prev, s3a_pmm_bytes, s3a_exp.read_bytes(), {"m7/b3": ["X", "Y"]}, is_baked=True)

# Re-import exported PMM and verify observe readback
s3a_fresh = s3a / "fresh.ydlp"
cli("import", s3a_exp, 932, s3a_scope, s3a_fresh)
s3a_obs_before = observe_tracks(s3a, s3a_book, ["m7/b3", *UNRELATED_TRACKS], 0, 21, contact=s3a_goal, label="s3a_obs_before")
s3a_obs_after = observe_tracks(s3a, s3a_fresh, ["m7/b3", *UNRELATED_TRACKS], 0, 21, contact=s3a_goal, label="s3a_obs_after")
assert s3a_obs_after["contact"]["samples"][5]["range"] <= 0.00005
assert s3a_obs_after["contact"]["samples"][5]["vertexHit"]["nearSurface"]
for f in [0, 1, 2, 3, 4, 6, 7, 10, 15, 20]:
    assert trace_map(s3a_obs_after)["m7/b3"][f] == trace_map(s3a_obs_before)["m7/b3"][f]

# Follow-up ordinary hand edit on newly baked interior frame 5
q_hand = q_compose(["X", "Y"], [20.0, -25.0])
hand_edit = save(s3a / "hand_edit.json", [dict(track="m7/b3", frame=5, action="localQuaternion", values=list(q_hand))])
hand_prev = cli("preview", s3a_solved, hand_edit)
s3a_hand = s3a / "hand.ydlp"
cli("apply", s3a_solved, hand_edit, hand_prev["token"], s3a_hand)
s3a_hand_undo = s3a / "hand_undo.ydlp"
cli("undo", s3a_hand, hand_prev["token"], s3a_hand_undo)
assert s3a_hand_undo.read_bytes() == s3a_solved.read_bytes()

# Single-step undo restores original sparse .ydlp byte-for-byte
s3a_undo = s3a / "undo.ydlp"
cli("undo", s3a_solved, s3a_prev["nextRevision"], s3a_undo)
assert s3a_undo.read_bytes() == s3a_book.read_bytes()
ok("Scenario 3a: sparse append-tail bakeSparse (BakeStep, replay, export/reimport, hand edit & byte-exact undo)")

# --- 3b: Sparse moving interior gap (keys at 0 and 20, solving [5, 9)) ---
s3b = out / "scenario3b_sparse_gap"
s3b.mkdir()
(s3b / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(s3b / "actor.pmx").write_bytes(build_realistic_pmx())
(s3b / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
(s3b / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")

# Target reachable by [X, Z] = [15, 10.5] near the moving Z ramp [7.5..12.0] across frames [5..8]
q_gap_target = q_compose(["X", "Z"], [15.0, 10.5])
pos_gap_target = v_add(WRIST_PIVOT, q_rot(q_gap_target, WRIST_LOCAL_PT))
s3b_pmm = s3b / "sparse_gap.pmm"
s3b_pmm_bytes = build_pmm(
    last_frame=20,
    bone_tracks=make_sparse_tracks(20, [
        (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None),
        (20, (0.0, 0.0, 0.0), q_axis("Z", 30.0), None),
    ]),
    accessories=[
        (0, "TargetGap", "target.x", pos_gap_target, 1.0),
        (1, "Floor", "floor.x", PROTECT_ROOT_PT, 1.0),
    ],
)
s3b_pmm.write_bytes(s3b_pmm_bytes)
s3b_book = s3b / "gap.ydlp"
cli("import", s3b_pmm, 932, s3a_scope, s3b_book)
s3b_rev = cli("info", s3b_book)["revision"]

s3b_goal = dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
                accessory=0, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005)
joints_xz = [
    dict(track="m7/b3", pmxIndex=3, axis="X", min=-80, max=80),
    dict(track="m7/b3", pmxIndex=3, axis="Z", min=-80, max=80),
]
s3b_base_req = dict(
    revision=s3b_rev, actor=7, start=5, end=9, mode="contact",
    goal=s3b_goal, joints=joints_xz, iterations=64, maxError=0.00005,
    maxStep=35, maxAcceleration=60, protect=s3a_protect,
)

reject_solve(s3b, s3b_book, s3b_base_req, "missing FK key", "gap_omitted")
reject_solve(s3b, s3b_book, dict(s3b_base_req, bakeSparse=False), "missing FK key", "gap_false")

s3b_obs_before = observe_tracks(s3b, s3b_book, ["m7/b3", *UNRELATED_TRACKS], 0, 21, contact=s3b_goal, label="s3b_obs_before")
s3b_req = save(s3b / "gap_bake_req.json", dict(s3b_base_req, bakeSparse=True))
s3b_prev = cli("solve-preview", s3b_book, s3b_req)
assert s3b_prev["bake"]["addedKeys"] == 4
assert s3b_prev["bake"]["tracks"][0]["insertedFrames"] == [5, 6, 7, 8]
assert s3b_prev["bake"]["tracks"][0]["peakOutsideDegrees"] <= 0.01
assert s3b_prev["audit"]["peakError"] <= 0.00005
assert [c["frame"] for c in s3b_prev["changes"]] == [6, 7]

s3b_solved = s3b / "solved.ydlp"
assert cli("solve-apply", s3b_book, s3b_req, s3b_prev["token"], s3b_solved) == s3b_prev
assert len(json.loads(s3b_solved.read_bytes())["history"]) == 1
assert cli("info", s3b_solved)["revision"] == s3b_prev["nextRevision"]

s3b_exp = s3b / "solved.pmm"
s3b_insp = cli("export", s3b_solved, s3b_exp)
assert cli("inspect", s3b_exp, 932)["sha256"] == s3b_insp["sha256"]
gap_frames = [k["frame"] for t in s3b_insp["timing"]["tracks"] if t["track"] == "m7/b3" for k in t["keys"]]
assert gap_frames == [0, 5, 6, 7, 8, 20]
verify_native_quaternion_changes(s3b_prev, s3b_pmm_bytes, s3b_exp.read_bytes(), {"m7/b3": ["X", "Z"]}, is_baked=True)

s3b_fresh = s3b / "fresh.ydlp"
cli("import", s3b_exp, 932, s3a_scope, s3b_fresh)
s3b_obs_after = observe_tracks(s3b, s3b_fresh, ["m7/b3", *UNRELATED_TRACKS], 0, 21, contact=s3b_goal, label="s3b_obs_after")
for f in (6, 7):
    assert s3b_obs_after["contact"]["samples"][f]["range"] <= 0.00005
    assert s3b_obs_after["contact"]["samples"][f]["vertexHit"]["nearSurface"]

# Frames outside [Start, End) (plus guards 5 and 8) preserve original moving trajectory cleanly!
b_wrist = trace_map(s3b_obs_before)["m7/b3"]
a_wrist = trace_map(s3b_obs_after)["m7/b3"]
for f in [*range(0, 6), *range(8, 21)]:
    assert math.dist(a_wrist[f]["world"]["position"], b_wrist[f]["world"]["position"]) < 1e-4, f
    assert abs(q_dot(a_wrist[f]["world"]["rotation"], b_wrist[f]["world"]["rotation"])) > 1.0 - 1e-6, f

# Ordinary follow-up hand edit on newly baked interior frame 6
q_hand_gap = q_compose(["X", "Z"], [12.0, 11.0])
gap_hand = save(s3b / "gap_hand.json", [dict(track="m7/b3", frame=6, action="localQuaternion", values=list(q_hand_gap))])
gap_hand_prev = cli("preview", s3b_solved, gap_hand)
s3b_hand = s3b / "hand.ydlp"
cli("apply", s3b_solved, gap_hand, gap_hand_prev["token"], s3b_hand)
s3b_hand_undo = s3b / "hand_undo.ydlp"
cli("undo", s3b_hand, gap_hand_prev["token"], s3b_hand_undo)
assert s3b_hand_undo.read_bytes() == s3b_solved.read_bytes()

# Single-step undo restores original sparse moving-gap .ydlp byte-for-byte
s3b_undo = s3b / "undo.ydlp"
cli("undo", s3b_solved, s3b_prev["nextRevision"], s3b_undo)
assert s3b_undo.read_bytes() == s3b_book.read_bytes()
ok("Scenario 3b: sparse moving interior gap bakeSparse preserves outer trajectory, hand edit & byte-exact undo")

# --- 3c: Manual lock conflicts on guard, interior & moving split gap ---
for lock_label, src_dir, src_pmm, base_req, lock_start, lock_end in [
    ("guard_lock", s3a, s3a_pmm, s3a_base_req, 4, 5),
    ("interior_lock", s3a, s3a_pmm, s3a_base_req, 5, 6),
    ("moving_gap_lock", s3b, s3b_pmm, s3b_base_req, 15, 16),
]:
    lscope = save(src_dir / f"scope_{lock_label}.json", dict(
        actor=7, start=0, end=21, tracks=["m7/b1", "m7/b2", "m7/b3"],
        locks=[dict(track="m7/b4", start=0, end=21), dict(track="m7/b3", start=lock_start, end=lock_end)],
    ))
    lbook = src_dir / f"{lock_label}.ydlp"
    cli("import", src_pmm, 932, lscope, lbook)
    lrev = cli("info", lbook)["revision"]
    reject_solve(src_dir, lbook, dict(base_req, revision=lrev, bakeSparse=True), "manual lock", lock_label)
ok("Scenario 3c: manual lock conflicts on guard frame, interior frame and moving split gap refused atomically")


# =====================================================================
# SCENARIO 4: External --pmx & --pmx-map Parity with Multi-Axis + Sparse Bake
# =====================================================================
SECRET_VAULT = "ext_multiaxis_vault_secret"
SECRET_MAP = "ext_multiaxis_manifest_secret.json"
vault = out / SECRET_VAULT
vault.mkdir()
vault_pmx = vault / "actor.pmx"
vault_pmx.write_bytes(build_realistic_pmx())
(vault / "white.bmp").write_bytes(bitmap((255, 255, 255)))
vault_before = snapshot(vault)
SECRETS = (SECRET_VAULT.encode(), SECRET_MAP.encode(), str(vault).encode())


def run_external_mode(mode_name, use_map):
    wdir = out / f"scenario4_{mode_name}"
    wdir.mkdir()
    # Notice: NO actor.pmx and NO white.bmp in wdir!
    (wdir / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
    (wdir / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")
    epmm = wdir / "sparse_ext.pmm"
    epmm.write_bytes(s3a_pmm_bytes)
    assets = cli("assets", epmm, 932, forbid=SECRETS)
    rec7 = assets["actors"][0]["record"]
    if use_map:
        manifest = save(out / SECRET_MAP, {"actors": [dict(actor=7, record=rec7, file=str(vault_pmx))]})
        prefix = ["--pmx-map", manifest]
    else:
        prefix = ["--pmx", 7, rec7, vault_pmx]

    escope = save(wdir / "scope.json", dict(
        actor=7, start=0, end=21, tracks=["m7/b1", "m7/b2", "m7/b3"],
        locks=[dict(track="m7/b4", start=0, end=21)],
    ))
    ebook = wdir / "ext.ydlp"
    cli(*prefix, "import", epmm, 932, escope, ebook, forbid=SECRETS)
    einfo = cli(*prefix, "info", ebook, forbid=SECRETS)
    erev = einfo["revision"]

    ereq = save(wdir / "req.json", dict(
        revision=erev, actor=7, start=4, end=7, mode="contact",
        goal=s3a_goal, joints=joints_2a, iterations=64, maxError=0.00005,
        maxStep=60, maxAcceleration=120, protect=s3a_protect, bakeSparse=True,
    ))

    # Missing external selection must be rejected
    cli("info", ebook, error="explicit PMX", forbid=SECRETS)
    cli("solve-preview", ebook, ereq, error="explicit PMX", forbid=SECRETS)

    eprev = cli(*prefix, "solve-preview", ebook, ereq, forbid=SECRETS)
    assert eprev["bake"]["addedKeys"] == 3 and eprev["audit"]["peakError"] <= 0.00005
    esolved = wdir / "solved.ydlp"
    assert cli(*prefix, "solve-apply", ebook, ereq, eprev["token"], esolved, forbid=SECRETS) == eprev

    # Zero external path strings anywhere in .ydlp sidecars
    for secret in SECRETS:
        assert secret not in ebook.read_bytes(), (secret, ebook)
        assert secret not in esolved.read_bytes(), (secret, esolved)

    assert cli(*prefix, "info", esolved, forbid=SECRETS)["revision"] == eprev["nextRevision"]
    eexp = wdir / "solved.pmm"
    cli(*prefix, "export", esolved, eexp, forbid=SECRETS)
    cli("export", esolved, wdir / "blocked.pmm", error="explicit PMX", forbid=SECRETS)
    verify_native_quaternion_changes(eprev, s3a_pmm_bytes, eexp.read_bytes(), {"m7/b3": ["X", "Y"]}, is_baked=True)

    eobs_before = observe_tracks(wdir, ebook, ["m7/b3", *UNRELATED_TRACKS], 0, 21, prefix=prefix, contact=s3a_goal, label="eobs_before")
    eobs = observe_tracks(wdir, esolved, ["m7/b3", *UNRELATED_TRACKS], 0, 21, prefix=prefix, contact=s3a_goal, label="eobs")
    assert eobs["contact"]["samples"][5]["range"] <= 0.00005
    assert eobs["contact"]["samples"][5]["vertexHit"]["nearSurface"]
    for tr in UNRELATED_TRACKS:
        assert trace_map(eobs)[tr] == trace_map(eobs_before)[tr]
    cli("observe", esolved, wdir / "eobs.json", error="explicit PMX", forbid=SECRETS)
    cli("undo", esolved, eprev["nextRevision"], wdir / "blocked_undo.ydlp", error="explicit PMX", forbid=SECRETS)

    eundo = wdir / "undo.ydlp"
    cli(*prefix, "undo", esolved, eprev["nextRevision"], eundo, forbid=SECRETS)
    assert eundo.read_bytes() == ebook.read_bytes()
    return dict(
        preview=eprev,
        book=ebook.read_bytes(),
        solved=esolved.read_bytes(),
        exported=eexp.read_bytes(),
        obs=eobs,
    )


res_pmx = run_external_mode("pmx", use_map=False)
res_map = run_external_mode("pmx_map", use_map=True)
assert res_pmx["preview"] == res_map["preview"]
assert res_pmx["book"] == res_map["book"]
assert res_pmx["solved"] == res_map["solved"]
assert res_pmx["exported"] == res_map["exported"]
assert res_pmx["obs"] == res_map["obs"]
assert snapshot(vault) == vault_before
ok("Scenario 4: --pmx and --pmx-map byte-identical parity with realistic rig, multi-axis & sparse bake, zero path leak")


# =====================================================================
# SCENARIO 5: Round-1 Regression Coverage (P1-1, P1-2, P1-3, Bugs 1&2, P2-3, P2-5)
# =====================================================================

# --- 5.1: poseIntent 1-bone over 2-bone priority (Critic P1-1) ---
s5a = out / "scenario5a_poseintent_bone_priority"
s5a.mkdir()
(s5a / "white.bmp").write_bytes(bitmap((255, 255, 255)))
s5a_pmx = s5a / "actor.pmx"
s5a_pmx.write_bytes(build_realistic_pmx())
s5a_x = s5a / "target.x"
s5a_x.write_text(TARGET_BOX_X, encoding="ascii")
# Place wrist pivot coincident with elbow pivot (-1.2, 11.5, 0) via local translation (0, 1.4, 0)
# on frames 3..5 so both 1-bone (b3.X=50, b3.Y=40, travel=90) and 2-bone (b3.Y~24.4, b2.X~57.3,
# travel~81.7) achieve zero contact error AND exact facing direction!
coinc_pos = (-1.2, 11.5, 0.0)
coinc_overrides = {(3, f): ((0.0, 1.4, 0.0), (0.0, 0.0, 0.0, 1.0)) for f in (3, 4, 5)}
s5a_pmm = s5a / "scene.pmm"
s5a_pmm.write_bytes(build_pmm(
    last_frame=10,
    bone_tracks=dense_rig_tracks(10, overrides=coinc_overrides),
    accessories=[(0, "Coinc", "target.x", coinc_pos, 1.0)],
))
s5a_scope = save(s5a / "scope.json", dict(actor=7, start=0, end=11, tracks=["m7/b2", "m7/b3"], locks=[]))
s5a_book = s5a / "rig.ydlp"
cli("import", s5a_pmm, 932, s5a_scope, s5a_book)
s5a_rev = cli("info", s5a_book)["revision"]

dir_p11 = q_rot(q_compose(["X", "Y"], [50.0, 40.0]), (0.0, 0.0, 1.0))
goal_p11 = dict(source="m7/b3", point=[0, 0, 0], axis=[0, 0, 1], accessory=0, targetPoint=[0, 0, 0], tolerance=0.00005)
intent_p11 = dict(
    revision=s5a_rev, modelSha256=sha256_file(s5a_pmx), source="m7/b3",
    point=[0, 0, 0], axis=[0, 0, 1],
    target=dict(frame="a0", sha256=sha256_file(s5a_x), point=[0, 0, 0]),
    facing=dict(frame="world", point=[0, 0, 0], axis=list(dir_p11)),
    intent="prefer single-bone multi-axis over cheaper two-bone pose",
    limits=dict(position=0.00005, facingDegrees=0.001),
)
req_p11 = save(s5a / "req_p11.json", dict(
    revision=s5a_rev, actor=7, start=3, end=6, mode="contact", goal=goal_p11,
    joints=[
        dict(track="m7/b3", pmxIndex=3, axis="X", min=-120, max=120),
        dict(track="m7/b3", pmxIndex=3, axis="Y", min=-120, max=120),
        dict(track="m7/b2", pmxIndex=2, axis="X", min=-120, max=120),
    ],
    iterations=64, maxError=0.00005, maxStep=90, maxAcceleration=180, poseIntent=intent_p11,
))
prev_p11 = cli("solve-preview", s5a_book, req_p11)
eligible_p11 = [c["choice"] for c in prev_p11["trials"][0]["considered"] if c["eligible"]]
# Confirm the cheaper 2-bone candidate WAS eligible, yet 1-bone m7/b3 won!
assert any(ch.get("changedBones") == 2 and ch["travel"] < 85.0 for ch in eligible_p11), eligible_p11
assert [c["track"] for c in prev_p11["changes"]] == ["m7/b3"]
assert prev_p11["changes"][0]["action"] == "localQuaternion"
assert prev_p11["audit"]["motion"][2]["track"] == "m7/b2"
assert prev_p11["audit"]["motion"][2]["angles"] == [0, 0, 0]
ok("Scenario 5.1: poseIntent prefers 1-bone multi-axis over smaller-travel 2-bone candidate (Critic P1-1)")

# --- 5.2: 6-DOF poseIntent 2-bone solve & residual-ordered fallback (Critic P1-2) ---
s5b = out / "scenario5b_6dof_poseintent"
s5b.mkdir()
(s5b / "white.bmp").write_bytes(bitmap((255, 255, 255)))
s5b_pmx = s5b / "actor.pmx"
s5b_pmx.write_bytes(build_realistic_pmx())
s5b_x = s5b / "target.x"
s5b_x.write_text(TARGET_BOX_X, encoding="ascii")

ELBOW_PIVOT = (-1.2, 11.5, 0.0)
WRIST_REL = (0.0, -1.4, 0.0)
q_el = q_compose(["X", "Y", "Z"], [-22.0, 18.0, -16.0])
q_wr = q_compose(["X", "Y", "Z"], [20.0, -15.0, 24.0])
q_wr_world = q_mul(q_el, q_wr)
pos_6dof = v_add(v_add(ELBOW_PIVOT, q_rot(q_el, WRIST_REL)), q_rot(q_wr_world, WRIST_LOCAL_PT))
dir_6dof = q_rot(q_wr_world, (0.0, 0.0, 1.0))

# Near-threshold infeasible target: push 0.002 past strict straight-arm max reach from elbow
# (elbow -> wrist = 1.4, wrist -> tip (0,-0.5,0) = 0.5 => max reach = 1.9; 1.902 is unreachable).
q_el_max = q_compose(["X", "Y", "Z"], [30.0, -20.0, 15.0])
q_wr_max = q_axis("Y", 25.0)
straight_tip_local = (0.0, -0.5, 0.0)
max_end_pt = v_add(v_add(ELBOW_PIVOT, q_rot(q_el_max, WRIST_REL)), q_rot(q_mul(q_el_max, q_wr_max), straight_tip_local))
rad_vec = (max_end_pt[0] - ELBOW_PIVOT[0], max_end_pt[1] - ELBOW_PIVOT[1], max_end_pt[2] - ELBOW_PIVOT[2])
rad_len = math.sqrt(v_dot(rad_vec, rad_vec))
pos_near_infeas = v_add(max_end_pt, tuple(0.002 * c / rad_len for c in rad_vec))
dir_near_infeas = q_rot(q_mul(q_el_max, q_wr_max), (0.0, 0.0, 1.0))

s5b_pmm = s5b / "scene.pmm"
s5b_pmm_bytes = build_pmm(
    last_frame=10,
    bone_tracks=dense_rig_tracks(10),
    accessories=[
        (0, "Target6D", "target.x", pos_6dof, 1.0),
        (1, "NearMax", "target.x", pos_near_infeas, 1.0),
    ],
)
s5b_pmm.write_bytes(s5b_pmm_bytes)
s5b_book = s5b / "rig.ydlp"
cli("import", s5b_pmm, 932, s5a_scope, s5b_book)
s5b_rev = cli("info", s5b_book)["revision"]

joints_6dof = [
    *[dict(track="m7/b3", pmxIndex=3, axis=ax, min=-75, max=75) for ax in ("X", "Y", "Z")],
    *[dict(track="m7/b2", pmxIndex=2, axis=ax, min=-75, max=75) for ax in ("X", "Y", "Z")],
]
goal_6dof = dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
                 accessory=0, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005)
intent_6dof = dict(
    revision=s5b_rev, modelSha256=sha256_file(s5b_pmx), source="m7/b3",
    point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
    target=dict(frame="a0", sha256=sha256_file(s5b_x), point=[0, 0, 0]),
    facing=dict(frame="world", point=[0, 0, 0], axis=list(dir_6dof)),
    intent="6-DOF two-bone contact and facing",
    limits=dict(position=0.00005, facingDegrees=0.001),
)
req_6dof = save(s5b / "req_6dof.json", dict(
    revision=s5b_rev, actor=7, start=3, end=6, mode="contact",
    goal=goal_6dof, joints=joints_6dof, iterations=256,
    maxError=0.00005, maxStep=75, maxAcceleration=150, poseIntent=intent_6dof,
))
prev_6dof = cli("solve-preview", s5b_book, req_6dof)
assert {c["track"] for c in prev_6dof["changes"]} == {"m7/b3", "m7/b2"}
assert all(c["action"] == "localQuaternion" for c in prev_6dof["changes"])
assert prev_6dof["audit"]["peakError"] <= 0.00005
solved_6dof = s5b / "solved.ydlp"
assert cli("solve-apply", s5b_book, req_6dof, prev_6dof["token"], solved_6dof) == prev_6dof
exp_6dof = s5b / "solved.pmm"
cli("export", solved_6dof, exp_6dof)
verify_native_quaternion_changes(prev_6dof, s5b_pmm_bytes, exp_6dof.read_bytes(),
                                 {"m7/b3": ["X", "Y", "Z"], "m7/b2": ["X", "Y", "Z"]})
undo_6dof = s5b / "undo.ydlp"
cli("undo", solved_6dof, prev_6dof["nextRevision"], undo_6dof)
assert undo_6dof.read_bytes() == s5b_book.read_bytes()

# Near-threshold infeasible 6-DOF poseIntent exercises .Take(16) residual-ordered fallback
goal_fb = dict(source="m7/b3", point=list(straight_tip_local), axis=[0, 0, 1],
               accessory=1, targetPoint=[0, 0, 0], tolerance=0.00005)
intent_fb = dict(
    revision=s5b_rev, modelSha256=sha256_file(s5b_pmx), source="m7/b3",
    point=list(straight_tip_local), axis=[0, 0, 1],
    target=dict(frame="a1", sha256=sha256_file(s5b_x), point=[0, 0, 0]),
    facing=dict(frame="world", point=[0, 0, 0], axis=list(dir_near_infeas)),
    intent="near-threshold 6-DOF residual fallback check",
    limits=dict(position=0.00005, facingDegrees=0.001),
)
refusal_fb = reject_solve(s5b, s5b_book, dict(
    revision=s5b_rev, actor=7, start=3, end=6, mode="contact",
    goal=goal_fb, joints=joints_6dof, iterations=128,
    maxError=0.00005, maxStep=75, maxAcceleration=150, poseIntent=intent_fb,
), "no verified pose in bounded search", "6dof_near_threshold_fallback")
considered_fb = refusal_fb["evidence"]["trials"][0]["considered"]
assert len(considered_fb) == 16
assert considered_fb[0]["choice"]["changedBones"] == 2
assert considered_fb[0]["range"] < 0.005 and considered_fb[0]["facingDegrees"] < 0.1
ok("Scenario 5.2: 6-DOF poseIntent two-bone solve & residual-ordered near-threshold fallback (Critic P1-2)")

# --- 5.3: Sparse bake starting at frame 0 [0, 3) (Critic P1-3 / Challenger Bug 2) ---
s5c = out / "scenario5c_bake_frame0"
s5c.mkdir()
(s5c / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(s5c / "actor.pmx").write_bytes(build_realistic_pmx())
(s5c / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
s5c_pmm = s5c / "sparse0.pmm"
s5c_pmm_bytes = build_pmm(
    last_frame=10,
    bone_tracks=make_sparse_tracks(10, [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None)]),
    accessories=[(0, "Target2A", "target.x", pos_2a, 1.0)],
)
s5c_pmm.write_bytes(s5c_pmm_bytes)
s5c_scope = save(s5c / "scope.json", dict(actor=7, start=0, end=11, tracks=["m7/b3"], locks=[]))
s5c_book = s5c / "sparse0.ydlp"
cli("import", s5c_pmm, 932, s5c_scope, s5c_book)
s5c_rev = cli("info", s5c_book)["revision"]

s5c_req = save(s5c / "req0.json", dict(
    revision=s5c_rev, actor=7, start=0, end=3, mode="contact",
    goal=dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
              accessory=0, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005),
    joints=joints_2a, iterations=64, maxError=0.00005, maxStep=60, maxAcceleration=120, bakeSparse=True,
))
s5c_prev = cli("solve-preview", s5c_book, s5c_req)
assert s5c_prev["bake"]["addedKeys"] == 2
assert s5c_prev["bake"]["tracks"][0]["insertedFrames"] == [1, 2]
assert [c["frame"] for c in s5c_prev["changes"]] == [1]
assert s5c_prev["audit"]["peakError"] <= 0.00005
s5c_solved = s5c / "solved0.ydlp"
assert cli("solve-apply", s5c_book, s5c_req, s5c_prev["token"], s5c_solved) == s5c_prev
assert cli("info", s5c_solved)["revision"] == s5c_prev["nextRevision"]
s5c_exp = s5c / "solved0.pmm"
s5c_insp = cli("export", s5c_solved, s5c_exp)
f0_frames = [k["frame"] for t in s5c_insp["timing"]["tracks"] if t["track"] == "m7/b3" for k in t["keys"]]
assert f0_frames == [0, 1, 2]
s5c_undo = s5c / "undo0.ydlp"
cli("undo", s5c_solved, s5c_prev["nextRevision"], s5c_undo)
assert s5c_undo.read_bytes() == s5c_book.read_bytes()
ok("Scenario 5.3: sparse bake starting at frame 0 [0, 3) bakes [1, 2], replays & undoes cleanly (Critic P1-3 / Bug 2)")

# --- 5.4: BakeStep tamper rejection checks (Challenger Bug 1) ---
s5d = out / "scenario5d_bakestep_tamper"
s5d.mkdir()
(s5d / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(s5d / "actor.pmx").write_bytes(build_realistic_pmx())
(s5d / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
# m7/b2 is dense (0..20), while m7/b3 is sparse (keys at 0 and 20)
tamper_tracks = make_sparse_tracks(20, [
    (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None),
    (20, (0.0, 0.0, 0.0), q_axis("Z", 30.0), None),
])
tamper_tracks[2] = [(f, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None) for f in range(21)]
s5d_pmm = s5d / "mixed.pmm"
s5d_pmm.write_bytes(build_pmm(
    last_frame=20, bone_tracks=tamper_tracks,
    accessories=[(0, "TargetGap", "target.x", pos_gap_target, 1.0)],
))
s5d_scope = save(s5d / "scope.json", dict(actor=7, start=0, end=21, tracks=["m7/b2", "m7/b3"], locks=[]))
s5d_book = s5d / "mixed.ydlp"
cli("import", s5d_pmm, 932, s5d_scope, s5d_book)
s5d_rev = cli("info", s5d_book)["revision"]
s5d_req = save(s5d / "req.json", dict(
    revision=s5d_rev, actor=7, start=5, end=9, mode="contact",
    goal=dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
              accessory=0, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005),
    joints=joints_xz, iterations=64, maxError=0.00005, maxStep=35, maxAcceleration=60, bakeSparse=True,
))
s5d_prev = cli("solve-preview", s5d_book, s5d_req)
s5d_solved = s5d / "solved.ydlp"
cli("solve-apply", s5d_book, s5d_req, s5d_prev["token"], s5d_solved)
base_doc = json.loads(s5d_solved.read_bytes())
assert base_doc["history"][0]["bake"]["tracks"] == [dict(track="m7/b3", frames=[5, 6, 7, 8])]

def check_tamper(label, mutator, expected_err):
    doc = json.loads(json.dumps(base_doc))
    mutator(doc["history"][0])
    tpath = save(s5d / f"tamper_{label}.ydlp", doc)
    cli("info", tpath, error=expected_err)

check_tamper("dense_empty_frames", lambda st: st["bake"]["tracks"].append(dict(track="m7/b2", frames=[])),
             "empty bake track")
check_tamper("dense_existing_frame", lambda st: st["bake"]["tracks"].append(dict(track="m7/b2", frames=[4])),
             "bake frame already exists")
check_tamper("existing_frame_20", lambda st: st["bake"]["tracks"][0]["frames"].append(20),
             "bake frame already exists")
check_tamper("existing_frame_0", lambda st: st["bake"]["tracks"][0]["frames"].insert(0, 0),
             "invalid bake frames")
check_tamper("zero_tracks", lambda st: st["bake"].update(tracks=[]),
             "invalid bake tracks")
check_tamper("empty_edits", lambda st: st.update(edits=[]),
             "invalid bake step")
check_tamper("perturbed_edit", lambda st: st["edits"][0].update(values=list(q_compose(["X", "Z"], [5.0, 5.0]))),
             "bake replay differs")
check_tamper("forged_output_hash", lambda st: st.update(output="0" * 64),
             "bake replay differs")
check_tamper("empty_output_hash", lambda st: st.update(output=""),
             "invalid bake step")
ok("Scenario 5.4: all 9 BakeStep tamper vectors rejected cleanly on info replay (Challenger Bug 1)")

# --- 5.5a: Non-linear Bezier moving-gap bakeSparse: true (Critic P2-5) ---
s5e = out / "scenario5e_bezier_gap"
s5e.mkdir()
(s5e / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(s5e / "actor.pmx").write_bytes(build_realistic_pmx())
(s5e / "target.x").write_text(TARGET_BOX_X, encoding="ascii")

NONLINEAR_BEZIER = bytes([60, 10, 95, 118] * 4)
s5e_pmm = s5e / "bezier.pmm"
s5e_pmm_bytes = build_pmm(
    last_frame=20,
    bone_tracks=make_sparse_tracks(20, [
        (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), None),
        (20, (0.0, 0.0, 0.0), q_axis("Z", 30.0), NONLINEAR_BEZIER),
    ]),
    accessories=[(0, "TargetBez", "target.x", pos_gap_target, 1.0)],
)
s5e_pmm.write_bytes(s5e_pmm_bytes)
s5e_scope = save(s5e / "scope.json", dict(actor=7, start=0, end=21, tracks=["m7/b3"], locks=[]))
s5e_book = s5e / "bezier.ydlp"
cli("import", s5e_pmm, 932, s5e_scope, s5e_book)
s5e_rev = cli("info", s5e_book)["revision"]

s5e_obs_before = observe_tracks(s5e, s5e_book, ["m7/b3"], 0, 21, label="bez_before")
bez_before = trace_map(s5e_obs_before)["m7/b3"]
# Confirm the moving gap is genuinely non-linear (frame 5 angle != linear 7.5 deg)
z5_deg = q_decompose(bez_before[5]["local"]["rotation"], ["X", "Z"])[1]
assert abs(z5_deg - 7.5) > 1.5, f"expected non-linear Bezier progress at frame 5, got {z5_deg}"

s5e_req = save(s5e / "req_bez.json", dict(
    revision=s5e_rev, actor=7, start=5, end=9, mode="contact",
    goal=dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
              accessory=0, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005),
    joints=joints_xz, iterations=64, maxError=0.00005, maxStep=35, maxAcceleration=60, bakeSparse=True,
))
s5e_prev = cli("solve-preview", s5e_book, s5e_req)
assert s5e_prev["bake"]["addedKeys"] == 4
assert s5e_prev["bake"]["tracks"][0]["insertedFrames"] == [5, 6, 7, 8]
assert s5e_prev["bake"]["tracks"][0]["peakOutsideDegrees"] <= 0.5
assert s5e_prev["audit"]["peakError"] <= 0.00005
s5e_solved = s5e / "solved.ydlp"
assert cli("solve-apply", s5e_book, s5e_req, s5e_prev["token"], s5e_solved) == s5e_prev
s5e_exp = s5e / "solved.pmm"
cli("export", s5e_solved, s5e_exp)
bez_keys = parse_pmm_bone_keys(s5e_exp.read_bytes())
# Subdivided outer segments must retain non-linear Bezier control bytes (not degenerate linear)
assert bez_keys["m7/b3", 5]["interp"] != LINEAR_4 and bez_keys["m7/b3", 20]["interp"] != LINEAR_4

s5e_fresh = s5e / "fresh.ydlp"
cli("import", s5e_exp, 932, s5e_scope, s5e_fresh)
bez_after = trace_map(observe_tracks(s5e, s5e_fresh, ["m7/b3"], 0, 21, label="bez_after"))["m7/b3"]
for f in [*range(0, 6), *range(8, 21)]:
    assert math.dist(bez_after[f]["world"]["position"], bez_before[f]["world"]["position"]) < 1e-3, f
    dot_val = min(1.0, abs(q_dot(bez_after[f]["world"]["rotation"], bez_before[f]["world"]["rotation"])))
    ang_deg = math.degrees(2.0 * math.acos(dot_val))
    assert ang_deg <= 0.5, (f, ang_deg)
s5e_undo = s5e / "undo.ydlp"
cli("undo", s5e_solved, s5e_prev["nextRevision"], s5e_undo)
assert s5e_undo.read_bytes() == s5e_book.read_bytes()
ok("Scenario 5.5a: non-linear Bezier moving-gap bakeSparse preserves outer curve via De Casteljau & undoes byte-exact")

# --- 5.5b: Unattached OP slots allowed; active OP (-1 & wrist) rejected; malformed protect:[null] rejected ---
op_free_dir = out / "scenario5_unattached_op"
op_free_dir.mkdir()
(op_free_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(op_free_dir / "actor.pmx").write_bytes(build_realistic_pmx())
(op_free_dir / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
op_free_pmm = op_free_dir / "op_free.pmm"
op_free_pmm.write_bytes(build_pmm(
    last_frame=10, bone_tracks=dense_rig_tracks(10),
    accessories=[(0, "Target2A", "target.x", pos_2a, 1.0)],
    op_subjects=(-1, 3),
    op_bindings=[(-1, -1), (-1, -1)],
))
op_free_book = op_free_dir / "op_free.ydlp"
cli("import", op_free_pmm, 932, s5a_scope, op_free_book)
op_free_rev = cli("info", op_free_book)["revision"]
op_free_req = save(op_free_dir / "req.json", dict(
    revision=op_free_rev, actor=7, start=3, end=6, mode="contact",
    goal=dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
              accessory=0, targetPoint=[0, 0, 0], tolerance=0.00005),
    joints=joints_2a, iterations=32, maxError=0.00005, maxStep=60, maxAcceleration=120,
))
op_free_prev = cli("solve-preview", op_free_book, op_free_req)
assert op_free_prev["audit"]["peakError"] <= 0.00005, op_free_prev["audit"]
assert len(op_free_prev["changes"]) == 1 and op_free_prev["changes"][0]["action"] == "localQuaternion"

for op_label, op_subj, op_bind in [
    ("whole_model_op_active", (-1,), [(-2, -1)]),
    ("solved_wrist_op_active", (3,), [(-2, -1)]),
]:
    op_dir = out / f"scenario5_{op_label}"
    op_dir.mkdir()
    (op_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (op_dir / "actor.pmx").write_bytes(build_realistic_pmx())
    (op_dir / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
    op_pmm = op_dir / "op.pmm"
    op_pmm.write_bytes(build_pmm(
        last_frame=10, bone_tracks=dense_rig_tracks(10),
        accessories=[(0, "Target2A", "target.x", pos_2a, 1.0)],
        op_subjects=op_subj,
        op_bindings=op_bind,
    ))
    op_book = op_dir / "op.ydlp"
    cli("import", op_pmm, 932, s5a_scope, op_book)
    op_rev = cli("info", op_book)["revision"]
    reject_solve(op_dir, op_book, dict(
        revision=op_rev, actor=7, start=3, end=6, mode="contact",
        goal=dict(source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
                  accessory=0, targetPoint=[0, 0, 0], tolerance=0.00005),
        joints=joints_2a, iterations=32, maxError=0.00005, maxStep=60, maxAcceleration=120,
    ), "unsupported outside parents or physics", op_label)

# Malformed protect: [null] cleanly rejects with "invalid protected probe" (Critic P2-3)
reject_solve(s2, s2_book, dict(req_2a_obj, protect=[None]), "invalid protected probe", "null_protect")
ok("Scenario 5.5b: Unattached OP allowed, active OP (-1 & wrist) rejected & malformed protect:[null] rejected cleanly")
