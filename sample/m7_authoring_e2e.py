"""End-to-end verification of Milestone M7 authoring & rendering improvements (GAP-01..GAP-11 + Track C).

100% self-authored synthetic PMX/PMM/VMD/BMP/TGA/PNG fixtures ONLY (zero external or private assets).
Runs cleanly under YDL_RENDERER=cpu with zero skips across all 10 suites:

1.  GAP-01: splice append/upsert (single + batch keys, IK bone, full position/rotation/curves/morph)
    on frame-0-only PMM + preview/apply allowBoundary=true + legacy insert/boundary rejections +
    byte-exact export/re-import, observe verification & exact undo.
2.  GAP-02: init-pmm initialBonePoses (object & array forms), sparse boneKeys/morphKeys/stateKeys,
    camera.keys (angleDeg/angleRad/curves), seedEndFrameKeys=true (unblocking legacy splice insert),
    plus complete negative validation matrix.
3.  GAP-03: camera keyframe authoring & atomic hard cuts (f, f+1) via splice (append/insert/upsert/
    delete/cut with from/to and top-level fields), zero interpolation bleed in observe/camera,
    exact undo, and negative matrix.
4.  GAP-04: model state track (mN/state) scoping & authoring (visible, IK by name & index,
    outsideParents set/clear/ground), independent PMM binary state-chain verification, exact undo,
    and negative matrix.
5.  GAP-05: multi-actor scope.json (actors: [0, 1], with & without actor) atomic synchronized
    authoring across Actor 0 bone + Actor 1 bone + Actor 1 state + camera cut in one transaction
    (modelSha256ByActor), multi-actor preview/apply with localQuaternion, impact, compare (CPU),
    snapshot, export, undo, and negative matrix.
6.  GAP-06: vmd-preview / vmd-copy --model-header, --codepage 936, --skip-unencodable-tracks
    (CLI flags + JSON options + --report-v1 + independent CP936/CP932 VMD binary parsing +
    token binding + full negative matrix).
7.  GAP-07: solve-preview / solve-apply tolerance: gaze with all-degenerate target mesh,
    gaze with targetWorld, contact skipping degenerate target triangles (with degenerateTargetFaces
    & warnings) while rejecting zero-valid-triangle targets, semi-standard AppendRotate helper arm
    chain (shoulderP->shoulder->shoulderC + twist FixedAxis + downstream twist1) while rejecting
    external append dependents, and inactive zero-weight vs active non-zero Bone morphs.
8.  GAP-08: observe rhythm.gait with intermediate cancel-bone & thigh-twist hierarchy plus negative
    unrelated/reversed hierarchy rejection.
9.  GAP-09: vmd-draft with --pmx-map (standard + --report-v1), preview/apply of generated draft,
    same-folder guard, and strict zero canary leak checks.
10. GAP-11 + Track C: large enclosed double-shell stage (MaxExtent=360 > 300, floor Y=0, inner
    ceiling Y=55, outer roof Y=144) + pre-morph shrunk prop (40x1x20 -> 16x0.5x8 at w=0.6) +
    humanoid character: pma-classify + export-pma --indoor-lights --verify --physics BepuMmd
    (angled shadow key aimed at the character, fill and secondary lights below the inner ceiling,
    0.20 <= environmentStrength <= 0.30), outdoor skydome & open courtyard non-indoor controls,
    and corrupt-PMX .pma rejection under YDL_RENDERER=cpu (plain + --report-v1, zero leaks).
"""
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import subprocess
import sys
import zipfile
import zlib

from pmm.rig import bitmap, integer, text

if not __debug__:
    raise RuntimeError("assertions required")

REPO_ROOT = Path(__file__).resolve().parents[1]
DEFAULT_DLL = REPO_ROOT / "Pmm" / "bin" / "Release" / "net10.0-windows" / "Ydl.Pmm.dll"


def parse_args(argv: list[str]) -> tuple[Path, Path]:
    if len(argv) < 3:
        raise SystemExit(
            "usage: python -B sample/m7_authoring_e2e.py <Ydl.Pmm.dll> <new_out_dir>"
        )
    return Path(argv[1]).resolve(), Path(argv[2]).resolve()


dll, out = parse_args(sys.argv)
assert dll.is_file(), f"Ydl.Pmm.dll not found: {dll}"
out.mkdir(parents=True, exist_ok=False)

CPU_ENV = dict(os.environ, YDL_RENDERER="cpu")
ZERO_V = (0.0, 0.0, 0.0)
LINEAR_4 = [20, 20, 107, 107] * 4
LINEAR_6 = [20, 20, 107, 107] * 6
PNG_SIG = b"\x89PNG\r\n\x1a\n"


def passed(label: str):
    print("PASS:", label, flush=True)


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def sha256_file(path: Path) -> str:
    return sha256_bytes(path.read_bytes())


def save_json(path: Path, value) -> Path:
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


def check_no_leak(raw: bytes, context, canaries: tuple[bytes, ...] = ()):
    for token in canaries:
        assert token not in raw, (token, context, raw[:800])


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
        err = payload.get("error")
        msg = err["message"] if isinstance(err, dict) else str(err)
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
    arg: int | None = None,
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
        p.stdout[:300],
        p.stderr[:600],
    )
    assert not (p.stdout if expect_fail else p.stderr), (
        args[:6],
        p.stdout[:200],
        p.stderr[:400],
    )
    payload = json.loads(p.stderr if expect_fail else p.stdout)
    assert payload["schema"] == "ydl-cli/1" and payload["tool"] == "Ydl.Pmm", payload
    assert payload["ok"] is (not expect_fail) and payload["exitCode"] == p.returncode, payload
    if fail is not None:
        assert payload["stage"] == fail, (args[:6], fail, payload)
    elif not expect_fail:
        assert payload["stage"] == "complete", (args[:6], payload)
    if command is not None:
        assert payload["command"] == command, (args[:6], command, payload)
    if expect_fail:
        assert payload["result"] is None and payload["error"] is not None, payload
        err = payload["error"]
        assert set(err.keys()) == {"code", "argument", "line", "byteInLine"}, payload
        if code is not None:
            assert err["code"] == code, (args[:6], code, payload)
        if arg is not None:
            assert err["argument"] == arg, (args[:6], arg, payload)
        return payload
    assert payload["error"] is None, payload
    return payload["result"]


def close(a: float, b: float, eps: float = 1e-3):
    assert abs(a - b) <= eps, (a, b, eps)


def q_axis(axis: tuple[float, float, float], deg: float) -> tuple[float, float, float, float]:
    rad = math.radians(deg) * 0.5
    s, c = math.sin(rad), math.cos(rad)
    return (axis[0] * s, axis[1] * s, axis[2] * s, c)


def track_keys(timing: dict, track_id: str) -> list[dict]:
    return next(t["keys"] for t in timing["tracks"] if t["track"] == track_id)


def verify_linked_track(keys: list[dict]):
    assert len(keys) >= 1 and keys[0]["frame"] == 0, keys
    for i, k in enumerate(keys):
        if i > 0:
            assert keys[i - 1]["frame"] < k["frame"], keys
            assert k["previousIndex"] == keys[i - 1]["objectIndex"], (i, keys)
        expected_next = 0 if i + 1 == len(keys) else keys[i + 1]["objectIndex"]
        assert k["nextIndex"] == expected_next, (i, keys)


# =====================================================================
# Pure-stdlib Texture, PMX 2.0, VMD, and PMM/PMA Helpers
# =====================================================================

def make_png_rgba(width: int, height: int, rgba: tuple[int, int, int, int]) -> bytes:
    def chunk(tag: bytes, payload: bytes) -> bytes:
        return (
            struct.pack(">I", len(payload))
            + tag
            + payload
            + struct.pack(">I", zlib.crc32(tag + payload) & 0xFFFFFFFF)
        )

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    row = b"\x00" + bytes(rgba) * width
    idat = zlib.compress(row * height, level=6)
    return PNG_SIG + chunk(b"IHDR", ihdr) + chunk(b"IDAT", idat) + chunk(b"IEND", b"")


def box_geometry_uv(
    xmin: float,
    xmax: float,
    ymin: float,
    ymax: float,
    zmin: float,
    zmax: float,
    bone_idx: int = 0,
    inward: bool = False,
) -> tuple[list[tuple[float, float, float, float, float, float, float, float, int]], list[tuple[int, int, int]]]:
    verts = [
        (xmin, ymin, zmin, 0.0, 0.0, -1.0, 0.0, 1.0, bone_idx),
        (xmax, ymin, zmin, 0.0, 0.0, -1.0, 1.0, 1.0, bone_idx),
        (xmax, ymin, zmax, 0.0, 0.0, 1.0, 1.0, 0.0, bone_idx),
        (xmin, ymin, zmax, 0.0, 0.0, 1.0, 0.0, 0.0, bone_idx),
        (xmin, ymax, zmin, 0.0, 1.0, -1.0, 0.0, 0.0, bone_idx),
        (xmax, ymax, zmin, 0.0, 1.0, -1.0, 1.0, 0.0, bone_idx),
        (xmax, ymax, zmax, 0.0, 1.0, 1.0, 1.0, 1.0, bone_idx),
        (xmin, ymax, zmax, 0.0, 1.0, 1.0, 0.0, 1.0, bone_idx),
    ]
    if inward:
        faces = [
            (4, 5, 6), (4, 6, 7),  # ceiling (ny = -1)
            (0, 3, 2), (0, 2, 1),  # floor (ny = +1)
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


def build_pmx(
    *,
    name: str,
    english_name: str = "",
    vertices: list[tuple[float, float, float, float, float, float, float, float, int]],
    faces: list[tuple[int, int, int]],
    textures: tuple[str, ...] = ("white.bmp",),
    materials: list[tuple[str, tuple[float, float, float], int, int, int]] | None = None,
    bones: list[tuple[str, str, tuple[float, float, float], int, int, int, bytes]],
    morphs: list[tuple] = (),
    rigid_bodies: list[tuple] = (),
    joints: list[tuple] = (),
    version: float | None = None,
) -> bytes:
    """Build a valid PMX 2.0/2.1 binary (UTF-8, uint16 vertex indices, int8 bone/tex/mat/morph/rb indices)."""
    assert len(vertices) < 65535 and len(bones) < 127 and len(rigid_bodies) < 127
    if materials is None:
        tex_idx = 0 if textures else -1
        materials = [("mat0", (0.75, 0.72, 0.68), 0x0D, tex_idx, len(faces) * 3)]
    pmx_version = version if version is not None else (2.1 if any(m[2] in (9, 10) for m in morphs) else 2.0)

    data = bytearray()
    # globals: encoding=1 (UTF-8), addUV=0, vertIdx=2, texIdx=1, matIdx=1, boneIdx=1, morphIdx=1, rbIdx=1
    data += struct.pack("<4sf9B", b"PMX ", pmx_version, 8, 1, 0, 2, 1, 1, 1, 1, 1)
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
    for mname, rgb, draw_mode, tex_idx, idx_count in materials:
        data += text(mname) + text("")
        data += struct.pack(
            "<11fB5f",
            rgb[0], rgb[1], rgb[2], 1.0,
            0.2, 0.2, 0.2, 5.0,
            rgb[0] * 0.45, rgb[1] * 0.45, rgb[2] * 0.45,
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
        if morph_type in (0, 9):
            for child_idx, weight in offsets:
                data += struct.pack("<bf", child_idx, weight)
        elif morph_type == 1:
            for vidx, dx, dy, dz in offsets:
                data += struct.pack("<H3f", vidx, dx, dy, dz)
        elif morph_type == 2:
            for bidx, tx, ty, tz, qx, qy, qz, qw in offsets:
                data += struct.pack("<b3f4f", bidx, tx, ty, tz, qx, qy, qz, qw)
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

    # Joints (Spring6DOF = 0)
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

    # PMX 2.1 SoftBodies = 0
    if pmx_version >= 2.1:
        data += integer(0)

    return bytes(data)


def make_authoring_rig_pmx(name: str = "SynthActor") -> bytes:
    """Synthetic rig with placement bone, pure-FK arm, IK bone, OP subject bone, and 2 vertex morphs."""
    body_v, body_f = box_geometry_uv(-1.0, 1.0, 0.0, 12.0, -0.8, 0.8, bone_idx=1)
    arm_base = len(body_v)
    arm_v, arm_f_raw = box_geometry_uv(-1.6, -1.0, 9.5, 11.8, -0.3, 0.3, bone_idx=2)
    arm_f = [(a + arm_base, b + arm_base, c + arm_base) for a, b, c in arm_f_raw]
    head_base = len(body_v) + len(arm_v)
    head_v, head_f_raw = box_geometry_uv(-0.9, 0.9, 12.0, 14.2, -0.8, 0.8, bone_idx=4)
    head_f = [(a + head_base, b + head_base, c + head_base) for a, b, c in head_f_raw]
    verts = body_v + arm_v + head_v
    faces = body_f + arm_f + head_f

    # Bones:
    # 0: 全ての親 (mother)
    # 1: センター (center)
    # 2: 右腕 (pure FK arm)
    # 3: 右ひじ (pure FK elbow)
    # 4: 頭 (head)
    # 5: 左足ＩＫ (IK constraint bone -> slot 0)
    # 6: OP基点 (DeformOuterParent -> slot 0)
    # 7: 左足首 (IK target)
    # 8: 左ひざ (IK link)
    bones = [
        ("全ての親", "mother", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("センター", "center", (0.0, 8.0, 0.0), 0, 0, 0x1E, b""),
        ("右腕", "right arm", (-1.2, 11.8, 0.0), 1, 0, 0x1E, b""),
        ("右ひじ", "right elbow", (-1.2, 10.2, 0.0), 2, 0, 0x1A, b""),
        ("頭", "head", (0.0, 13.0, 0.0), 1, 0, 0x1A, b""),
        (
            "左足ＩＫ",
            "left leg ik",
            (0.6, 0.5, 0.0),
            0,
            1,
            0x3E,
            struct.pack("<bifibB", 7, 20, 1.0, 1, 8, 0),
        ),
        (
            "OP基点",
            "op anchor",
            (0.0, 10.0, 0.5),
            0,
            0,
            0x1E | 0x2000,
            struct.pack("<i", 0),
        ),
        ("左足首", "left ankle", (0.6, 0.5, 0.0), 8, 0, 0x1A, b""),
        ("左ひざ", "left knee", (0.6, 4.5, 0.0), 1, 0, 0x1A, b""),
    ]
    morphs = [
        ("あ", 3, 1, [(head_base + 0, 0.0, -0.15, 0.0), (head_base + 1, 0.0, -0.15, 0.0)]),
        ("笑い", 3, 1, [(head_base + 4, 0.0, 0.12, 0.0), (head_base + 5, 0.0, 0.12, 0.0)]),
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        textures=("white.bmp",),
        bones=bones,
        morphs=morphs,
    )


def parse_vmd(raw: bytes, encoding: str = "cp932") -> dict:
    """Independently parse a VMD 0002 binary (header, bones, morphs, camera)."""
    assert raw[:30] == b"Vocaloid Motion Data 0002\x00\x00\x00\x00\x00", raw[:30]
    model_raw = raw[30:50].split(b"\x00", 1)[0]
    model_name = model_raw.decode(encoding)
    pos = 50
    bone_count = struct.unpack_from("<I", raw, pos)[0]
    pos += 4
    bones = []
    for _ in range(bone_count):
        bname = raw[pos : pos + 15].split(b"\x00", 1)[0].decode(encoding)
        frame = struct.unpack_from("<I", raw, pos + 15)[0]
        tx, ty, tz, qx, qy, qz, qw = struct.unpack_from("<7f", raw, pos + 19)
        interp = raw[pos + 47 : pos + 111]
        bones.append(
            dict(
                name=bname,
                frame=frame,
                pos=(tx, ty, tz),
                rot=(qx, qy, qz, qw),
                interp=interp,
            )
        )
        pos += 111
    morph_count = struct.unpack_from("<I", raw, pos)[0]
    pos += 4
    morphs = []
    for _ in range(morph_count):
        mname = raw[pos : pos + 15].split(b"\x00", 1)[0].decode(encoding)
        frame, weight = struct.unpack_from("<If", raw, pos + 15)
        morphs.append(dict(name=mname, frame=frame, weight=weight))
        pos += 23
    return dict(modelName=model_name, bones=bones, morphs=morphs, endPos=pos)


def build_vmd(
    model_name: str,
    bone_keys: list[tuple[str, int, tuple[float, float, float], tuple[float, float, float, float]]],
    morph_keys: list[tuple[str, int, float]],
    encoding: str = "cp932",
) -> bytes:
    """Build a valid VMD 0002 binary."""
    def fixed(s: str, n: int) -> bytes:
        b = s.encode(encoding)
        assert len(b) <= n, (s, len(b), n)
        return b + bytes(n - len(b))

    buf = bytearray()
    buf += b"Vocaloid Motion Data 0002\x00\x00\x00\x00\x00"
    buf += fixed(model_name, 20)
    buf += struct.pack("<I", len(bone_keys))
    interp64 = bytes([20, 20, 20, 20, 20, 20, 20, 20, 107, 107, 107, 107, 107, 107, 107, 107] * 4)
    for bname, frame, pos, rot in bone_keys:
        buf += fixed(bname, 15)
        buf += struct.pack("<I7f", frame, *pos, *rot)
        buf += interp64
    buf += struct.pack("<I", len(morph_keys))
    for mname, frame, weight in morph_keys:
        buf += fixed(mname, 15)
        buf += struct.pack("<If", frame, weight)
    # 0 camera, 0 light, 0 shadow, 0 ik/show
    buf += struct.pack("<4I", 0, 0, 0, 0)
    return bytes(buf)


def parse_state_partition_from_pmm(
    pmm_bytes: bytes, state_keys_from_inspect: list[dict], ik_count: int, op_count: int
) -> list[dict]:
    """Independently decode PMM 0002 model state keyframe records at their exact binary offsets."""
    init_size = 14 + ik_count + 8 * op_count
    extra_size = init_size + 4
    init_offset = state_keys_from_inspect[0]["offset"]
    count_offset = init_offset + init_size
    extra_count = struct.unpack_from("<i", pmm_bytes, count_offset)[0]
    assert extra_count == len(state_keys_from_inspect) - 1, (extra_count, state_keys_from_inspect)

    records = {}
    # Initial record (no 4-byte objectId prefix)
    frame, prev_idx, next_idx = struct.unpack_from("<iii", pmm_bytes, init_offset)
    vis = pmm_bytes[init_offset + 12] != 0
    ik_vals = [pmm_bytes[init_offset + 13 + j] != 0 for j in range(ik_count)]
    op_base = init_offset + 13 + ik_count
    op_vals = [
        struct.unpack_from("<ii", pmm_bytes, op_base + 8 * j)
        for j in range(op_count)
    ]
    records[0] = dict(
        objectIndex=0, frame=frame, previousIndex=prev_idx, nextIndex=next_idx,
        visible=vis, ik=ik_vals, ops=op_vals,
    )

    for i in range(extra_count):
        off = count_offset + 4 + i * extra_size
        obj_id, frame, prev_idx, next_idx = struct.unpack_from("<iiii", pmm_bytes, off)
        vis = pmm_bytes[off + 16] != 0
        ik_vals = [pmm_bytes[off + 17 + j] != 0 for j in range(ik_count)]
        op_base = off + 17 + ik_count
        op_vals = [
            struct.unpack_from("<ii", pmm_bytes, op_base + 8 * j)
            for j in range(op_count)
        ]
        assert obj_id not in records and obj_id > 0
        records[obj_id] = dict(
            objectIndex=obj_id, frame=frame, previousIndex=prev_idx, nextIndex=next_idx,
            visible=vis, ik=ik_vals, ops=op_vals,
        )

    # Walk linked list from 0 and confirm every record is visited in strictly increasing frame order
    ordered = []
    cur = 0
    prev = 0
    visited = set()
    while True:
        assert cur not in visited
        visited.add(cur)
        rec = records[cur]
        assert rec["previousIndex"] == prev, (rec, prev)
        if ordered:
            assert ordered[-1]["frame"] < rec["frame"], (ordered[-1], rec)
        ordered.append(rec)
        if rec["nextIndex"] == 0:
            break
        prev, cur = cur, rec["nextIndex"]
    assert visited == set(records.keys()), (visited, set(records.keys()))
    return ordered


def inspect_pma_scene(pma_path: Path) -> tuple[dict, dict]:
    with zipfile.ZipFile(pma_path, "r") as zf:
        names = set(zf.namelist())
        assert "manifest.json" in names, names
        manifest = json.loads(zf.read("manifest.json").decode("utf-8"))
        assert manifest["projectPath"] == "project.mmdscene", manifest
        scene_entry = next(e for e in manifest["files"] if e["path"] == "project.mmdscene")
        digest = scene_entry["sha256"]
        blob_name = f"blobs/{digest.lower()}" if f"blobs/{digest.lower()}" in names else f"blobs/{digest}"
        raw = zf.read(blob_name)
        assert sha256_bytes(raw).lower() == digest.lower()
        return manifest, json.loads(raw.decode("utf-8"))


WHITE_BMP = bitmap((255, 255, 255))


# =====================================================================
# SUITE 1 (GAP-01): splice append/upsert on frame-0-only tracks + allowBoundary
# =====================================================================
def suite_1_gap01():
    d = out / "s1_gap01"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    pmx_path = d / "actor_s1.pmx"
    pmx_path.write_bytes(make_authoring_rig_pmx("Gap01Actor"))

    # Create fresh frame-0-only PMM via init-pmm (no boneKeys/morphKeys, no seedEndFrameKeys)
    recipe = save_json(
        d / "recipe.json",
        dict(
            codepage=932,
            endFrame=60,
            actors=[dict(path="actor_s1.pmx")],
        ),
    )
    pmm = d / "fresh.pmm"
    init_res = cli("init-pmm", recipe, pmm)
    assert init_res["actors"][0]["boneKeyCount"] == 0, init_res
    assert init_res["actors"][0]["morphKeyCount"] == 0, init_res

    insp0 = cli("inspect", pmm, 932)
    assert len(track_keys(insp0["timing"], "m0/b2")) == 1
    assert len(track_keys(insp0["timing"], "m0/b5")) == 1  # IK constraint bone
    assert len(track_keys(insp0["timing"], "m0/f0")) == 1

    scope = save_json(
        d / "scope.json",
        dict(
            actor=0,
            start=0,
            end=61,
            tracks=["m0/b0", "m0/b2", "m0/b5", "m0/f0", "m0/f1", "camera"],
            locks=[],
        ),
    )
    book0 = d / "s1_0.ydlp"
    cli("import", pmm, 932, scope, book0)
    book0_bytes = book0.read_bytes()

    def fb_meta(proj: Path) -> dict:
        s = cli("feedback", "summary", proj)["data"]
        return dict(revision=s["revision"], actor=s["actor"], modelSha256=s["modelSha256"])

    # Negative: legacy insert after last key (frame 0) still rejects
    bad_ins = save_json(
        d / "bad_insert0.json",
        fb_meta(book0)
        | dict(
            sampleBudget=10000,
            operations=[dict(track="m0/b2", action="insert", frame=20, value=15.0)],
        ),
    )
    cli("splice-preview", book0, bad_ins, error="need empty interior frame")

    # Negative: preview editing frame 0 without allowBoundary rejects
    bad_b0 = save_json(
        d / "bad_b0.json",
        [dict(track="m0/b0", frame=0, action="x", values=[0.5])],
    )
    cli("preview", book0, bad_b0, error="requires existing interior key")

    # Step 1: splice append on pure-FK bone (position + rotationDeg + object curves),
    #         IK constraint bone (x,y,z + rotationQuat + 16-byte raw curves),
    #         and morph (weight) — all starting from frame-0-only tracks!
    q30y = list(q_axis((0.0, 1.0, 0.0), 30.0))
    raw_curve_16 = [25, 25, 100, 100, 20, 20, 107, 107, 20, 20, 107, 107, 40, 10, 90, 120]
    req1 = save_json(
        d / "splice_append.json",
        fb_meta(book0)
        | dict(
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b2",
                    action="append",
                    frame=20,
                    position=[1.5, 2.0, -0.5],
                    rotationDeg=[10.0, 20.0, 30.0],
                    curves=dict(x=[10, 15, 110, 120], rotation=[30, 10, 95, 115]),
                ),
                dict(
                    track="m0/b5",
                    action="append",
                    frame=30,
                    x=0.5,
                    y=1.0,
                    z=-0.25,
                    rotationQuat=q30y,
                    curves=raw_curve_16,
                ),
                dict(
                    track="m0/f0",
                    action="append",
                    frame=20,
                    weight=0.75,
                ),
            ],
        ),
    )
    prev1 = cli("splice-preview", book0, req1)
    book1 = d / "s1_1.ydlp"
    app1 = cli("splice-apply", book0, req1, prev1["token"], book1)
    assert app1 == prev1

    # Step 2: batch splice upsert (keys array) updating frame 20 + adding frame 40 on m0/b2,
    #         and adding frames 15 & 45 on m0/f1
    req2 = save_json(
        d / "splice_upsert_batch.json",
        fb_meta(book1)
        | dict(
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b2",
                    action="upsert",
                    keys=[
                        dict(frame=20, position=[1.75, 2.0, -0.5], rotationDeg=[0.0, 0.0, 25.0]),
                        dict(frame=40, position=[2.0, 1.5, 0.0], rotationDeg=[0.0, 0.0, 45.0]),
                    ],
                ),
                dict(
                    track="m0/f1",
                    action="upsert",
                    keys=[
                        dict(frame=15, weight=0.4),
                        dict(frame=45, weight=0.9),
                    ],
                ),
            ],
        ),
    )
    prev2 = cli("splice-preview", book1, req2)
    book2 = d / "s1_2.ydlp"
    cli("splice-apply", book1, req2, prev2["token"], book2)

    # Negative: legacy insert AFTER last key (frame 50 on m0/b2 whose tail is 40) still rejects
    bad_ins_tail = save_json(
        d / "bad_insert_tail.json",
        fb_meta(book2)
        | dict(
            sampleBudget=10000,
            operations=[dict(track="m0/b2", action="insert", frame=50, value=10.0)],
        ),
    )
    cli("splice-preview", book2, bad_ins_tail, error="need empty interior frame")

    # Negative: editing tail key (frame 40) WITHOUT allowBoundary rejects
    bad_tail = save_json(
        d / "bad_tail.json",
        [dict(track="m0/b2", frame=40, action="x", values=[2.5])],
    )
    cli("preview", book2, bad_tail, error="requires existing interior key")

    # Negative: move on frame 0 EVEN WITH allowBoundary=true rejects with "initial key"
    bad_move0 = save_json(
        d / "bad_move0.json",
        [dict(track="m0/b2", frame=0, action="move", values=[5], allowBoundary=True)],
    )
    cli("preview", book2, bad_move0, error="initial key")

    # Step 3: preview/apply with allowBoundary=true editing BOTH frame 0 and tail keys!
    bnd_edits = save_json(
        d / "boundary_edits.json",
        [
            dict(track="m0/b0", frame=0, action="x", values=[0.25], allowBoundary=True),
            dict(track="m0/f0", frame=0, action="weight", values=[0.25], allowBoundary=True),
            dict(track="m0/b2", frame=40, action="x", values=[2.5], allowBoundary=True),
            dict(track="m0/f1", frame=45, action="weight", values=[0.5], allowBoundary=True),
        ],
    )
    prev3 = cli("preview", book2, bnd_edits)
    book3 = d / "s1_3.ydlp"
    app3 = cli("apply", book2, bnd_edits, prev3["token"], book3)
    assert app3 == prev3

    # Export -> re-import byte-exact PMM 0002 roundtrip
    exp_pmm = d / "exported.pmm"
    exp_info = cli("export", book3, exp_pmm)
    assert exp_info["sha256"] == prev3["pmOut"] == sha256_file(exp_pmm)
    reimp_book = d / "reimported.ydlp"
    reimp_info = cli("import", exp_pmm, 932, scope, reimp_book)
    assert reimp_info["sha256"] == exp_info["sha256"]
    for trk, expected_frames in [
        ("m0/b2", [0, 20, 40]),
        ("m0/b5", [0, 30]),
        ("m0/f0", [0, 20]),
        ("m0/f1", [0, 15, 45]),
    ]:
        ks = track_keys(reimp_info["timing"], trk)
        verify_linked_track(ks)
        assert [k["frame"] for k in ks] == expected_frames, (trk, ks)

    # Observe confirms authored poses & morph weights at keyframes
    obs_req = save_json(
        d / "obs.json",
        dict(
            actor=0,
            tracks=["m0/b0", "m0/b2", "m0/b5", "m0/f0", "m0/f1"],
            start=0,
            end=50,
            detail=True,
            verifyFrames=[0, 20, 30, 40, 45],
        ),
    )
    obs = cli("observe", book3, obs_req)
    assert all(v["equal"] for v in obs["verified"]), obs["verified"]
    traces = {t["track"]: {s["frame"]: s["pose"] for s in t["samples"]} for t in obs["traces"]}
    close(traces["m0/b0"][0]["world"]["position"][0], 0.25)
    # m0/b2 local X at frame 40 is 2.5 (rest local X = -1.2 + world root X 0.25 => world X = 0.25 - 1.2 + 2.5 = 1.55)
    close(traces["m0/b2"][40]["world"]["position"][0], 1.55)
    # m0/b5 IK bone at frame 30 has local translation (0.5, 1.0, -0.25), rest (0.6, 0.5, 0) + root (0.25, 0, 0)
    close(traces["m0/b5"][30]["world"]["position"][0], 1.35)
    close(traces["m0/b5"][30]["world"]["position"][1], 1.5)
    close(traces["m0/b5"][30]["world"]["position"][2], -0.25)
    close(traces["m0/f0"][0]["weight"], 0.25)
    close(traces["m0/f0"][20]["weight"], 0.75)
    close(traces["m0/f1"][15]["weight"], 0.4)
    close(traces["m0/f1"][45]["weight"], 0.5)

    # Exact sequential undo back to original .ydlp
    u2 = d / "u2.ydlp"
    u1 = d / "u1.ydlp"
    u0 = d / "u0.ydlp"
    cli("undo", book3, prev3["token"], u2)
    assert u2.read_bytes() == book2.read_bytes()
    cli("undo", u2, prev2["token"], u1)
    assert u1.read_bytes() == book1.read_bytes()
    cli("undo", u1, prev1["token"], u0)
    assert u0.read_bytes() == book0_bytes

    # Round 1 Regression 1A: allowBoundary move pushing a terminal key past model.LastFrame must reject cleanly
    # and must not break subsequent splice-preview on the project.
    pmm_move = d / "r1_move.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1_move_recipe.json",
            dict(
                codepage=932,
                endFrame=20,
                actors=[
                    dict(
                        path="actor_s1.pmx",
                        boneKeys=[dict(bone="右腕", frame=20, position=[1.0, 0.0, 0.0])],
                    )
                ],
                camera=dict(keys=[dict(frame=35, distance=-40.0)]),
            ),
        ),
        pmm_move,
    )
    scope_move = save_json(
        d / "r1_move_scope.json",
        dict(actor=0, start=0, end=40, tracks=["m0/b2", "camera"], locks=[]),
    )
    book_move = d / "r1_move.ydlp"
    cli("import", pmm_move, 932, scope_move, book_move)
    cli(
        "preview",
        book_move,
        save_json(
            d / "r1_move_past_last.json",
            [dict(track="m0/b2", frame=20, action="move", values=[30], allowBoundary=True)],
        ),
        error="",
    )
    # Subsequent splice-preview on book_move still succeeds cleanly
    cli(
        "splice-preview",
        book_move,
        save_json(
            d / "r1_move_followup_splice.json",
            fb_meta(book_move)
            | dict(
                sampleBudget=10000,
                operations=[dict(track="m0/b2", action="append", frame=25, position=[1.5, 0.0, 0.0])],
            ),
        ),
    )

    # Round 1 Regression 1B: move with int32-overflowing frame (3000000000.0) rejects cleanly with JSON error
    ovf_json = save_json(
        d / "r1_move_overflow.json",
        [dict(track="m0/b2", frame=20, action="move", values=[3000000000.0])],
    )
    err_ovf = cli("preview", book2, ovf_json, error="")
    assert "Overflow" not in err_ovf["error"] and "Arithmetic operation" not in err_ovf["error"], err_ovf
    report_cli("preview", book2, ovf_json, fail="plan", code="rejected", command="preview")

    # Round 1 Regression 1C: allowBoundary editing a tail key when projectLast >= scope.End must reject cleanly
    scope_short = save_json(
        d / "r1_scope_short.json",
        dict(actor=0, start=0, end=50, tracks=["m0/b2"], locks=[]),
    )
    book_short = d / "r1_short.ydlp"
    cli("import", exp_pmm, 932, scope_short, book_short)
    cli(
        "preview",
        book_short,
        save_json(
            d / "r1_tail_past_scope.json",
            [dict(track="m0/b2", frame=40, action="x", values=[2.25], allowBoundary=True)],
        ),
        error="",
    )

    # Round 1 Regression 1D: splice-preview tail append/upsert when a manual lock exists AFTER max(last, frame)
    # (last=30, append/upsert at 35, lock=[40, 50)) must reject with "manual lock"
    pmm_lock = d / "r1_lock.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1_lock_recipe.json",
            dict(
                codepage=932,
                endFrame=30,
                actors=[
                    dict(
                        path="actor_s1.pmx",
                        boneKeys=[dict(bone="右腕", frame=20, position=[1.0, 0.0, 0.0])],
                    )
                ],
            ),
        ),
        pmm_lock,
    )
    scope_lock = save_json(
        d / "r1_lock_scope.json",
        dict(
            actor=0,
            start=0,
            end=60,
            tracks=["m0/b2"],
            locks=[dict(track="m0/b2", start=40, end=50)],
        ),
    )
    book_lock = d / "r1_lock.ydlp"
    cli("import", pmm_lock, 932, scope_lock, book_lock)
    for act in ("append", "upsert"):
        cli(
            "splice-preview",
            book_lock,
            save_json(
                d / f"r1_lock_{act}.json",
                fb_meta(book_lock)
                | dict(
                    sampleBudget=10000,
                    operations=[dict(track="m0/b2", action=act, frame=35, position=[1.5, 0.0, 0.0])],
                ),
            ),
            error="manual lock",
        )

    passed("Suite 1 (GAP-01): splice append/upsert on frame-0-only tracks, allowBoundary, roundtrip, observe, undo & R1 regressions")


# =====================================================================
# SUITE 2 (GAP-02): init-pmm poses, sparse keyframes, camera.keys, seedEndFrameKeys
# =====================================================================
def suite_2_gap02():
    d = out / "s2_gap02"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "a0.pmx").write_bytes(make_authoring_rig_pmx("InitHero"))
    (d / "a1.pmx").write_bytes(make_authoring_rig_pmx("InitHelper"))

    q30z = list(q_axis((0.0, 0.0, 1.0), 30.0))
    q45y = list(q_axis((0.0, 1.0, 0.0), 45.0))
    raw_bone_curve = [20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107, 30, 10, 95, 115]
    raw_cam_curve = [20, 20, 107, 107] * 4 + [30, 10, 90, 115] + [20, 20, 107, 107]

    recipe = save_json(
        d / "rich_recipe.json",
        dict(
            codepage=932,
            width=640,
            height=480,
            endFrame=60,
            seedEndFrameKeys=True,
            actors=[
                dict(
                    path="a0.pmx",
                    visible=True,
                    ikEnabled=True,
                    initialBonePoses={
                        "右腕": dict(position=[0.25, 0.5, 0.0], rotationDeg=[0.0, 0.0, 15.0]),
                    },
                    boneKeys=[
                        dict(
                            bone="右腕",
                            frame=15,
                            position=[0.5, 0.0, -0.25],
                            rotationDeg=[5.0, 10.0, 25.0],
                            curves=dict(x=[15, 20, 105, 110], rotation=[30, 10, 90, 120]),
                        ),
                        dict(
                            bone=2,
                            frame=30,
                            position=[1.0, 0.0, 0.0],
                            rotationQuat=q30z,
                            curves=raw_bone_curve,
                        ),
                    ],
                    morphKeys=[
                        dict(morph="あ", frame=10, weight=0.6),
                        dict(morph=1, frame=25, weight=0.85),
                    ],
                    stateKeys=[
                        dict(
                            frame=10,
                            visible=False,
                            ik={"左足ＩＫ": False},
                            outsideParents={"OP基点": dict(model=1, bone=0)},
                        ),
                        dict(
                            frame=30,
                            visible=True,
                            ik={"左足ＩＫ": True},
                            outsideParents={"OP基点": None},
                        ),
                    ],
                ),
                dict(
                    path="a1.pmx",
                    initialBonePoses=[
                        dict(bone=0, position=[3.0, 0.0, 0.0], rotationQuat=q45y),
                    ],
                ),
            ],
            camera=dict(
                lookAt=[0.0, 10.0, 0.0],
                angleDeg=[0.0, 0.0, 0.0],
                distance=-35.0,
                fov=35,
                perspective=True,
                keys=[
                    dict(
                        frame=0,
                        lookAt=[0.0, 10.0, 0.0],
                        angleDeg=[0.0, 5.0, 0.0],
                        distance=-35.0,
                        fov=35,
                        perspective=True,
                    ),
                    dict(
                        frame=20,
                        lookAt=[1.0, 11.0, 0.0],
                        angleRad=[0.0, 0.2, 0.0],
                        distance=-25.0,
                        fov=40,
                        curves=dict(distance=[10, 20, 110, 120]),
                    ),
                    dict(
                        frame=40,
                        distance=-20.0,
                        fov=30,
                        curves=raw_cam_curve,
                    ),
                ],
            ),
        ),
    )

    pmm = d / "rich.pmm"
    res = cli("init-pmm", recipe, pmm)
    assert res["actorCount"] == 2 and res["endFrame"] == 60, res
    # Actor 0 has 9 bones (all seeded at frame 60, plus 2 extra keys on bone 2 = 11)
    assert res["actors"][0]["boneKeyCount"] == 11, res["actors"][0]
    # Actor 0 has 2 morphs (both seeded at 60 + 2 extra = 4)
    assert res["actors"][0]["morphKeyCount"] == 4, res["actors"][0]
    # Actor 0 stateKeys: frame 10, 30, seeded 60 -> 3 extra
    assert res["actors"][0]["stateKeyCount"] == 3, res["actors"][0]
    # MMD 9.32 default OP slots: [-1, 0, 1, 2, 5, 6] (6 slots, OP基点 at index 5)
    assert res["actors"][0]["outsideParentCount"] == 6, res["actors"][0]
    # Camera keys: frame 20, 40, seeded 60 -> 3 extra (frame 0 updates initial key)
    assert res["cameraKeyCount"] == 3, res

    insp = cli("inspect", pmm, 932)
    binds = cli("bindings", pmm, 932)
    assert binds["unique"] is True, binds

    # Check seeded endFrame=60 keys on untouched bone m0/b3, authored bone m0/b2, morphs, state, camera
    for trk, expected in [
        ("m0/b2", [0, 15, 30, 60]),
        ("m0/b3", [0, 60]),
        ("m0/f0", [0, 10, 60]),
        ("m0/f1", [0, 25, 60]),
        ("m0/state", [0, 10, 30, 60]),
        ("m1/b0", [0, 60]),
        ("camera", [0, 20, 40, 60]),
    ]:
        ks = track_keys(insp["timing"], trk)
        verify_linked_track(ks)
        assert [k["frame"] for k in ks] == expected, (trk, ks)

    # Verify stateKeys values at frames 0, 10, 30, 60 across all 6 MMD 9.32 OP slots
    st = {k["frame"]: k["state"] for k in track_keys(insp["timing"], "m0/state")}
    unbound = dict(modelIndex=-1, boneIndex=-1)
    assert st[0]["visible"] is True and st[0]["ik"] == [True] and st[0]["parents"] == [unbound] * 6
    assert st[10]["visible"] is False and st[10]["ik"] == [False] and st[10]["parents"] == [unbound] * 5 + [dict(modelIndex=1, boneIndex=0)]
    assert st[30]["visible"] is True and st[30]["ik"] == [True] and st[30]["parents"] == [unbound] * 6
    assert st[60] == st[30]

    # Import & observe + verify seedEndFrameKeys unblocks legacy splice insert on untouched bone m0/b3!
    scope = save_json(
        d / "scope.json",
        dict(actor=0, start=0, end=61, tracks=["m0/b2", "m0/b3", "m0/f0", "camera"], locks=[]),
    )
    book = d / "rich.ydlp"
    cli("import", pmm, 932, scope, book)

    obs = cli(
        "observe",
        book,
        save_json(
            d / "obs.json",
            dict(actor=0, tracks=["m0/b2", "m0/f0", "camera"], start=0, end=61, detail=True),
        ),
    )
    traces = {t["track"]: {s["frame"]: s["pose"] for s in t["samples"]} for t in obs["traces"]}
    close(traces["m0/f0"][10]["weight"], 0.6)
    close(traces["m0/f0"][60]["weight"], 0.6)
    close(traces["camera"][0]["distance"], -35.0)
    close(traces["camera"][20]["distance"], -25.0)
    close(traces["camera"][40]["distance"], -20.0)
    close(traces["camera"][60]["distance"], -20.0)

    # Legacy splice insert on untouched m0/b3 at frame 30 succeeds immediately thanks to seedEndFrameKeys!
    meta = cli("feedback", "summary", book)["data"]
    legacy_ins = save_json(
        d / "legacy_insert.json",
        dict(
            revision=meta["revision"],
            actor=0,
            modelSha256=meta["modelSha256"],
            sampleBudget=10000,
            operations=[dict(track="m0/b3", action="insert", frame=30, value=20.0)],
        ),
    )
    prev_ins = cli("splice-preview", book, legacy_ins)
    assert prev_ins["report"]["impacts"][0]["action"] == "insert", prev_ins

    # Negative matrix for init-pmm
    neg_cases = [
        ("unknown_field", dict(unknownField=123, actors=[dict(path="a0.pmx")]), "invalid JSON input"),
        (
            "dup_bone_key",
            dict(actors=[dict(path="a0.pmx", boneKeys=[dict(bone="右腕", frame=10), dict(bone=2, frame=10)])]),
            "duplicate key",
        ),
        (
            "dup_morph_key",
            dict(actors=[dict(path="a0.pmx", morphKeys=[dict(morph="あ", frame=10, weight=0.5), dict(morph=0, frame=10, weight=0.8)])]),
            "duplicate key",
        ),
        (
            "dup_state_frame",
            dict(actors=[dict(path="a0.pmx", stateKeys=[dict(frame=10, visible=False), dict(frame=10, visible=True)])]),
            "duplicate frame",
        ),
        (
            "dup_camera_frame",
            dict(actors=[dict(path="a0.pmx")], camera=dict(keys=[dict(frame=10, distance=-30), dict(frame=10, distance=-20)])),
            "duplicate frame",
        ),
        (
            "bone_frame_zero",
            dict(actors=[dict(path="a0.pmx", boneKeys=[dict(bone="右腕", frame=0)])]),
            "1..1000000",
        ),
        (
            "morph_frame_zero",
            dict(actors=[dict(path="a0.pmx", morphKeys=[dict(morph="あ", frame=0, weight=0.5)])]),
            "1..1000000",
        ),
        (
            "state_frame_zero",
            dict(actors=[dict(path="a0.pmx", stateKeys=[dict(frame=0, visible=False)])]),
            "1..1000000",
        ),
        (
            "pose_rot_both",
            dict(actors=[dict(path="a0.pmx", initialBonePoses={"右腕": dict(rotationDeg=[0, 0, 10], rotationQuat=[0, 0, 0, 1])})]),
            "mutually exclusive",
        ),
        (
            "bone_rot_both",
            dict(actors=[dict(path="a0.pmx", boneKeys=[dict(bone="右腕", frame=5, rotationDeg=[0, 0, 10], rotationQuat=[0, 0, 0, 1])])]),
            "mutually exclusive",
        ),
        (
            "cam_angle_both",
            dict(actors=[dict(path="a0.pmx")], camera=dict(angleDeg=[0, 10, 0], angleRad=[0, 0.1, 0])),
            "mutually exclusive",
        ),
        (
            "camkey_angle_both",
            dict(actors=[dict(path="a0.pmx")], camera=dict(keys=[dict(frame=5, angleDeg=[0, 10, 0], angleRad=[0, 0.1, 0])])),
            "mutually exclusive",
        ),
        (
            "unknown_bone",
            dict(actors=[dict(path="a0.pmx", boneKeys=[dict(bone="no_such_bone", frame=5)])]),
            "unknown bone",
        ),
        (
            "unknown_morph",
            dict(actors=[dict(path="a0.pmx", morphKeys=[dict(morph="no_such_morph", frame=5, weight=0.5)])]),
            "unknown morph",
        ),
        (
            "non_ik_bone",
            dict(actors=[dict(path="a0.pmx", stateKeys=[dict(frame=5, ik={"右腕": False})])]),
            "not an IK bone",
        ),
        (
            "bad_cam_fov_zero",
            dict(actors=[dict(path="a0.pmx")], camera=dict(keys=[dict(frame=5, fov=0)])),
            "fov",
        ),
        (
            "bad_cam_fov_180",
            dict(actors=[dict(path="a0.pmx")], camera=dict(keys=[dict(frame=5, fov=180)])),
            "fov",
        ),
        (
            "bad_morph_weight",
            dict(actors=[dict(path="a0.pmx", morphKeys=[dict(morph="あ", frame=5, weight=1.5)])]),
            "weight",
        ),
        (
            "bad_bone_curve_val",
            dict(actors=[dict(path="a0.pmx", boneKeys=[dict(bone="右腕", frame=5, curves=dict(x=[0, 0, 128, 127]))])]),
            "0..127",
        ),
        (
            "bad_bone_curve_len",
            dict(actors=[dict(path="a0.pmx", boneKeys=[dict(bone="右腕", frame=5, curves=[20] * 15)])]),
            "16 integers",
        ),
        (
            "bad_cam_curve_len",
            dict(actors=[dict(path="a0.pmx")], camera=dict(keys=[dict(frame=5, curves=[20] * 20)])),
            "24 integers",
        ),
    ]
    for idx, (label, payload, expected_err) in enumerate(neg_cases):
        rpath = save_json(d / f"neg_{idx}_{label}.json", payload)
        out_pmm = d / f"neg_{idx}_{label}.pmm"
        cli("init-pmm", rpath, out_pmm, error=expected_err)
        assert not out_pmm.exists(), label

    passed("Suite 2 (GAP-02): init-pmm poses, sparse keys, camera.keys, seedEndFrameKeys & full negative matrix")


# =====================================================================
# SUITE 3 (GAP-03): Camera keyframe authoring & atomic hard cuts in splice
# =====================================================================
def suite_3_gap03():
    d = out / "s3_gap03"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "actor.pmx").write_bytes(make_authoring_rig_pmx("CamActor"))

    # Seed camera keys at 0, 60, 80 so manual lock [70, 78) is cleanly isolated from 1..59 and >80
    recipe = save_json(
        d / "recipe.json",
        dict(
            codepage=932,
            endFrame=80,
            seedEndFrameKeys=True,
            actors=[dict(path="actor.pmx")],
            camera=dict(
                lookAt=[0.0, 10.0, 0.0],
                angleDeg=[0.0, 0.0, 0.0],
                distance=-40.0,
                fov=35,
                keys=[
                    dict(frame=60, lookAt=[0.0, 10.0, 0.0], distance=-40.0, fov=35),
                    dict(frame=80, lookAt=[0.0, 10.0, 0.0], distance=-40.0, fov=35),
                ],
            ),
        ),
    )
    pmm = d / "cam.pmm"
    cli("init-pmm", recipe, pmm)

    scope = save_json(
        d / "scope.json",
        dict(
            actor=0,
            start=0,
            end=95,
            tracks=["camera", "m0/b0"],
            locks=[dict(track="camera", start=70, end=78)],
        ),
    )
    book0 = d / "c0.ydlp"
    cli("import", pmm, 932, scope, book0)

    def rev_of(proj: Path) -> str:
        return cli("info", proj)["revision"]

    def meta_of(proj: Path) -> dict:
        s = cli("feedback", "summary", proj)["data"]
        return dict(revision=s["revision"], actor=0, modelSha256=s["modelSha256"])

    # 1. insert on camera at frame 20
    r_ins = save_json(
        d / "cam_insert.json",
        dict(
            revision=rev_of(book0),
            sampleBudget=10000,
            operations=[
                dict(
                    track="camera",
                    action="insert",
                    frame=20,
                    lookAt=[0.0, 11.0, 0.0],
                    angleDeg=[0.0, 10.0, 0.0],
                    distance=-30.0,
                    fov=40,
                    perspective=True,
                    curves=dict(distance=[15, 25, 100, 115]),
                )
            ],
        ),
    )
    p_ins = cli("splice-preview", book0, r_ins)
    book1 = d / "c1.ydlp"
    cli("splice-apply", book0, r_ins, p_ins["token"], book1)

    # 2. append on camera at frame 90 (raw 24-byte curves + angleRad) -> grows timeline past 80!
    raw_cam_24 = [20, 20, 107, 107] * 5 + [10, 20, 110, 120]
    r_app = save_json(
        d / "cam_append.json",
        dict(
            revision=rev_of(book1),
            sampleBudget=10000,
            operations=[
                dict(
                    track="camera",
                    action="append",
                    frame=90,
                    lookAt=[0.0, 9.0, 0.0],
                    angleRad=[0.0, -0.15, 0.0],
                    distance=-50.0,
                    fov=30,
                    curves=raw_cam_24,
                )
            ],
        ),
    )
    p_app = cli("splice-preview", book1, r_app)
    book2 = d / "c2.ydlp"
    cli("splice-apply", book1, r_app, p_app["token"], book2)
    assert p_app["report"]["last"] == 90, p_app

    # 3. upsert batch on camera (update frame 20 + add frame 35)
    r_up = save_json(
        d / "cam_upsert.json",
        dict(
            revision=rev_of(book2),
            sampleBudget=10000,
            operations=[
                dict(
                    track="camera",
                    action="upsert",
                    keys=[
                        dict(frame=20, distance=-32.0, fov=38),
                        dict(frame=35, distance=-28.0, fov=42),
                    ],
                )
            ],
        ),
    )
    p_up = cli("splice-preview", book2, r_up)
    book3 = d / "c3.ydlp"
    cli("splice-apply", book2, r_up, p_up["token"], book3)

    # 4. atomic hard cut at frame 30 -> (30, 31) with explicit from & to
    r_cut1 = save_json(
        d / "cam_cut1.json",
        dict(
            revision=rev_of(book3),
            sampleBudget=10000,
            operations=[
                dict(
                    track="camera",
                    action="cut",
                    frame=30,
                    **{
                        "from": dict(lookAt=[0.0, 10.0, 0.0], distance=-34.0, fov=36),
                        "to": dict(lookAt=[0.0, 12.0, 0.0], angleDeg=[0.0, -15.0, 0.0], distance=-18.0, fov=24),
                    },
                )
            ],
        ),
    )
    p_cut1 = cli("splice-preview", book3, r_cut1)
    assert p_cut1["report"]["cutsAdded"] == [30] and p_cut1["report"]["scopeCuts"] == [30], p_cut1["report"]
    book4 = d / "c4.ydlp"
    cli("splice-apply", book3, r_cut1, p_cut1["token"], book4)

    # 5. atomic hard cut at frame 45 -> (45, 46) using top-level fields (no to!)
    r_cut2 = save_json(
        d / "cam_cut2.json",
        dict(
            revision=rev_of(book4),
            sampleBudget=10000,
            operations=[
                dict(
                    track="camera",
                    action="cut",
                    frame=45,
                    lookAt=[0.0, 11.0, 0.0],
                    distance=-44.0,
                    fov=45,
                )
            ],
        ),
    )
    p_cut2 = cli("splice-preview", book4, r_cut2)
    assert p_cut2["report"]["cutsAdded"] == [45] and p_cut2["report"]["scopeCuts"] == [30, 45], p_cut2["report"]
    book5 = d / "c5.ydlp"
    cli("splice-apply", book4, r_cut2, p_cut2["token"], book5)

    # 6. delete non-cut key at frame 35
    r_del = save_json(
        d / "cam_delete.json",
        dict(
            revision=rev_of(book5),
            sampleBudget=10000,
            operations=[dict(track="camera", action="delete", frame=35)],
        ),
    )
    p_del = cli("splice-preview", book5, r_del)
    book6 = d / "c6.ydlp"
    cli("splice-apply", book5, r_del, p_del["token"], book6)

    # Export & inspect linked list
    exp_pmm = d / "cam_exported.pmm"
    exp = cli("export", book6, exp_pmm)
    cam_keys = track_keys(exp["timing"], "camera")
    verify_linked_track(cam_keys)
    assert [k["frame"] for k in cam_keys] == [0, 20, 30, 31, 45, 46, 60, 80, 90], cam_keys

    # Verify sharp cut with zero interpolation bleed via observe AND camera command
    obs = cli(
        "observe",
        book6,
        save_json(d / "cam_obs.json", dict(actor=0, tracks=["camera"], start=28, end=49, detail=True)),
    )
    cs = {s["frame"]: s["pose"] for s in obs["traces"][0]["samples"]}
    close(cs[30]["distance"], -34.0)
    close(cs[30]["fov"], 36.0)
    close(cs[31]["distance"], -18.0)
    close(cs[31]["fov"], 24.0)
    close(cs[46]["distance"], -44.0)
    close(cs[46]["fov"], 45.0)
    # Frame 45 must NOT bleed toward 46's -44.0 (interpolating from 31's -18.0 to 60's -40.0)
    assert abs(cs[45]["distance"] - (-44.0)) > 5.0, (cs[45], cs[46])

    cam_eval = cli(
        "camera",
        book6,
        save_json(
            d / "cam_safety.json",
            dict(
                actor=0,
                start=29,
                end=33,
                points=[dict(name="head", bone="m0/b4", local=[0.0, 0.0, 0.0])],
                verifyFrames=[30, 31],
            ),
        ),
    )
    cur_by_f = {s["frame"]: s for s in cam_eval["current"]}
    mid_by_f = {s["frame"]: s for s in cam_eval["midpoints"]}
    assert 30 in cam_eval["cuts"] and 45 in cam_eval["cuts"], cam_eval["cuts"]
    assert 30.5 not in mid_by_f, mid_by_f
    assert 29.5 in mid_by_f and 31.5 in mid_by_f, mid_by_f
    close(cur_by_f[30]["radius"], 34.0)
    close(cur_by_f[30]["fov"], 36.0)
    close(cur_by_f[31]["radius"], 18.0)
    close(cur_by_f[31]["fov"], 24.0)

    # Exact undo back one step
    book5_undo = d / "c5_undo.ydlp"
    cli("undo", book6, p_del["token"], book5_undo)
    assert book5_undo.read_bytes() == book5.read_bytes()

    # Negative tests
    # 1. cut on bone track rejected
    cli(
        "splice-preview",
        book6,
        save_json(
            d / "neg_cut_bone.json",
            meta_of(book6)
            | dict(sampleBudget=10000, operations=[dict(track="m0/b0", action="cut", frame=10)]),
        ),
        error="cut requires camera track",
    )
    # 2. camera not in scope.tracks rejected
    no_cam_scope = save_json(
        d / "scope_nocam.json",
        dict(actor=0, start=0, end=81, tracks=["m0/b0"], locks=[]),
    )
    book_nocam = d / "nocam.ydlp"
    cli("import", pmm, 932, no_cam_scope, book_nocam)
    cli(
        "splice-preview",
        book_nocam,
        save_json(
            d / "neg_nocam.json",
            dict(
                revision=rev_of(book_nocam),
                sampleBudget=10000,
                operations=[dict(track="camera", action="cut", frame=10, distance=-25.0)],
            ),
        ),
        error="outside splice selection",
    )
    # 3. cut colliding with manual lock [70, 78) rejected
    cli(
        "splice-preview",
        book6,
        save_json(
            d / "neg_lock.json",
            dict(
                revision=rev_of(book6),
                sampleBudget=10000,
                operations=[dict(track="camera", action="cut", frame=72, distance=-25.0)],
            ),
        ),
        error="manual lock in splice neighborhood",
    )
    # 4. to + top-level fields mutually exclusive rejected
    cli(
        "splice-preview",
        book6,
        save_json(
            d / "neg_to_top.json",
            dict(
                revision=rev_of(book6),
                sampleBudget=10000,
                operations=[
                    dict(
                        track="camera",
                        action="cut",
                        frame=10,
                        distance=-20.0,
                        to=dict(distance=-30.0),
                    )
                ],
            ),
        ),
        error="cannot specify both to and top-level camera fields",
    )

    passed("Suite 3 (GAP-03): camera splice append/insert/upsert/delete/cut, zero bleed, undo & negative matrix")


# =====================================================================
# SUITE 4 (GAP-04): Model state track (mN/state) scoping & authoring
# =====================================================================
def suite_4_gap04():
    d = out / "s4_gap04"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "a0.pmx").write_bytes(make_authoring_rig_pmx("StateActor"))
    (d / "a1.pmx").write_bytes(make_authoring_rig_pmx("StateHost"))

    recipe = save_json(
        d / "recipe.json",
        dict(
            codepage=932,
            endFrame=60,
            actors=[dict(path="a0.pmx"), dict(path="a1.pmx")],
        ),
    )
    pmm = d / "state.pmm"
    cli("init-pmm", recipe, pmm)

    # Negative: unauthorized actor m9/state in scope.tracks rejected
    bad_scope = save_json(
        d / "bad_scope.json",
        dict(actor=0, start=0, end=61, tracks=["m0/b0", "m9/state"], locks=[]),
    )
    cli("import", pmm, 932, bad_scope, d / "blocked.ydlp", error="outside actor m9/state")

    scope = save_json(
        d / "scope.json",
        dict(actor=0, start=0, end=61, tracks=["m0/b0", "m0/state"], locks=[]),
    )
    book0 = d / "st0.ydlp"
    cli("import", pmm, 932, scope, book0)

    # Verify info, diagnose, feedback summary all accept m0/state cleanly
    info0 = cli("info", book0)
    assert "m0/state" in info0["scope"]["tracks"], info0
    diag0 = cli("diagnose", book0)
    assert diag0["revision"] == info0["revision"], diag0
    fb0 = cli("feedback", "summary", book0)["data"]
    assert any(t["track"] == "m0/state" and t["binding"] is None for t in fb0["tracks"]), fb0

    def meta_of(proj: Path) -> dict:
        s = cli("feedback", "summary", proj)["data"]
        return dict(revision=s["revision"], actor=0, modelSha256=s["modelSha256"])

    # 1. append at frame 10: visible=false, IK by bone name ("左足ＩＫ": false), OP -> actor 1 bone 0
    r1 = save_json(
        d / "st_append1.json",
        meta_of(book0)
        | dict(
            sampleBudget=10000,
            operations=[
                dict(
                    track="m0/state",
                    action="append",
                    frame=10,
                    visible=False,
                    ik={"左足ＩＫ": False},
                    outsideParents={"OP基点": dict(model=1, bone=0)},
                )
            ],
        ),
    )
    p1 = cli("splice-preview", book0, r1)
    book1 = d / "st1.ydlp"
    cli("splice-apply", book0, r1, p1["token"], book1)

    # 2. append at frame 25: visible=true, IK by bone index ("5": true), clear OP (null)
    r2 = save_json(
        d / "st_append2.json",
        meta_of(book1)
        | dict(
            sampleBudget=10000,
            operations=[
                dict(
                    track="m0/state",
                    action="append",
                    frame=25,
                    visible=True,
                    ik={"5": True},
                    outsideParents={"OP基点": None},
                )
            ],
        ),
    )
    p2 = cli("splice-preview", book1, r2)
    book2 = d / "st2.ydlp"
    cli("splice-apply", book1, r2, p2["token"], book2)

    # 3. upsert batch: update frame 25 OP to ground (-2, -1) and add frame 40 visible=false
    r3 = save_json(
        d / "st_upsert.json",
        meta_of(book2)
        | dict(
            sampleBudget=10000,
            operations=[
                dict(
                    track="m0/state",
                    action="upsert",
                    keys=[
                        dict(frame=25, outsideParents={"OP基点": dict(model=-2, bone=-1)}),
                        dict(frame=40, visible=False),
                    ],
                )
            ],
        ),
    )
    p3 = cli("splice-preview", book2, r3)
    book3 = d / "st3.ydlp"
    cli("splice-apply", book2, r3, p3["token"], book3)

    # Export book3 and independently binary-parse PMM state partition & Clock links
    exp3_pmm = d / "st3.pmm"
    exp3 = cli("export", book3, exp3_pmm)
    st_keys = track_keys(exp3["timing"], "m0/state")
    verify_linked_track(st_keys)
    parsed_bin = parse_state_partition_from_pmm(exp3_pmm.read_bytes(), st_keys, ik_count=1, op_count=6)
    u5 = [(-1, -1)] * 5
    assert [(r["frame"], r["visible"], r["ik"], r["ops"]) for r in parsed_bin] == [
        (0, True, [True], u5 + [(-1, -1)]),
        (10, False, [False], u5 + [(1, 0)]),
        (25, True, [True], u5 + [(-2, -1)]),
        (40, False, [True], u5 + [(-2, -1)]),
    ], parsed_bin

    # 4. delete frame 40
    r4 = save_json(
        d / "st_delete.json",
        meta_of(book3)
        | dict(sampleBudget=10000, operations=[dict(track="m0/state", action="delete", frame=40)]),
    )
    p4 = cli("splice-preview", book3, r4)
    book4 = d / "st4.ydlp"
    cli("splice-apply", book3, r4, p4["token"], book4)
    exp4_pmm = d / "st4.pmm"
    exp4 = cli("export", book4, exp4_pmm)
    st4_keys = track_keys(exp4["timing"], "m0/state")
    verify_linked_track(st4_keys)
    assert [k["frame"] for k in st4_keys] == [0, 10, 25], st4_keys

    # Exact undo back to book3
    book3_undo = d / "st3_undo.ydlp"
    cli("undo", book4, p4["token"], book3_undo)
    assert book3_undo.read_bytes() == book3.read_bytes()

    # Negative tests: unknown IK bone, invalid OP target
    cli(
        "splice-preview",
        book4,
        save_json(
            d / "neg_ik.json",
            meta_of(book4)
            | dict(
                sampleBudget=10000,
                operations=[dict(track="m0/state", action="append", frame=45, ik={"NoSuchIK": False})],
            ),
        ),
        error="unknown IK bone",
    )
    cli(
        "splice-preview",
        book4,
        save_json(
            d / "neg_op.json",
            meta_of(book4)
            | dict(
                sampleBudget=10000,
                operations=[
                    dict(
                        track="m0/state",
                        action="append",
                        frame=45,
                        outsideParents={"OP基点": dict(model=99, bone=0)},
                    )
                ],
            ),
        ),
        error="invalid outside parent target",
    )

    passed("Suite 4 (GAP-04): mN/state scoping, visible/IK/OP authoring, binary PMM verification, undo & negatives")


# =====================================================================
# SUITE 5 (GAP-05): Multi-actor scope.json ("actors": [0, 1]) atomic synchronized authoring
# =====================================================================
def suite_5_gap05():
    d = out / "s5_gap05"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "a0.pmx").write_bytes(make_authoring_rig_pmx("MultiHeroA"))
    (d / "a1.pmx").write_bytes(make_authoring_rig_pmx("MultiHeroB"))

    recipe = save_json(
        d / "recipe.json",
        dict(
            codepage=932,
            endFrame=40,
            seedEndFrameKeys=True,
            actors=[
                dict(path="a0.pmx", position=[-2.0, 0.0, 0.0]),
                dict(path="a1.pmx", position=[2.0, 0.0, 0.0]),
            ],
        ),
    )
    pmm = d / "multi.pmm"
    cli("init-pmm", recipe, pmm)

    # Form A: omit "actor", specify "actors": [0, 1]
    scope_a = save_json(
        d / "scope_a.json",
        dict(
            actors=[0, 1],
            start=0,
            end=41,
            tracks=["m0/b2", "m1/b2", "m1/state", "camera"],
            locks=[],
        ),
    )
    book_a = d / "ma.ydlp"
    cli("import", pmm, 932, scope_a, book_a)
    info_a = cli("info", book_a)
    assert info_a["scope"]["actor"] == 0 and info_a["scope"]["actors"] == [0, 1], info_a

    # Form B: pass consistent "actor": 0, "actors": [0, 1]
    scope_b = save_json(
        d / "scope_b.json",
        dict(
            actor=0,
            actors=[0, 1],
            start=0,
            end=41,
            tracks=["m0/b2", "m1/b2", "m1/state", "camera"],
            locks=[],
        ),
    )
    book0 = d / "m0.ydlp"
    cli("import", pmm, 932, scope_b, book0)
    insp0 = cli("inspect", pmm, 932)
    info0 = cli("info", book0)
    diag0 = cli("diagnose", book0)
    assert diag0["revision"] == info0["revision"], diag0
    assert len(insp0["actors"]) == 2

    fb0 = cli("feedback", "summary", book0)["data"]
    assert fb0["actors"] == [0, 1], fb0
    hashes = fb0["modelSha256ByActor"]
    assert set(hashes.keys()) == {"0", "1"}, fb0

    # Negative: stale hash in modelSha256ByActor rejected
    cli(
        "splice-preview",
        book0,
        save_json(
            d / "neg_stale_hash.json",
            dict(
                revision=fb0["revision"],
                modelSha256ByActor={"0": hashes["0"], "1": "0" * 64},
                sampleBudget=20000,
                operations=[
                    dict(track="m0/b2", action="upsert", frame=20, position=[0.5, 0.0, 0.0]),
                    dict(track="m1/b2", action="upsert", frame=20, position=[-0.5, 0.0, 0.0]),
                ],
            ),
        ),
        error="stale splice or actor binding",
    )

    # Atomic multi-actor splice: Actor 0 bone + Actor 1 bone + Actor 1 state + camera cut in ONE transaction!
    q20z = list(q_axis((0.0, 0.0, 1.0), 20.0))
    req_sync = save_json(
        d / "sync_splice.json",
        dict(
            revision=fb0["revision"],
            modelSha256ByActor=hashes,
            sampleBudget=30000,
            operations=[
                dict(track="m0/b2", action="upsert", frame=20, position=[0.5, 0.25, 0.0], rotationDeg=[0.0, 0.0, 15.0]),
                dict(track="m1/b2", action="upsert", frame=20, position=[-0.5, 0.25, 0.0], rotationQuat=q20z),
                dict(track="m1/state", action="upsert", frame=20, visible=False),
                dict(
                    track="camera",
                    action="cut",
                    frame=20,
                    **{
                        "from": dict(distance=-45.0, fov=30),
                        "to": dict(distance=-22.0, fov=40),
                    },
                ),
            ],
        ),
    )
    prev_sync = cli("splice-preview", book0, req_sync)
    assert set(prev_sync["report"]["actorEnds"].keys()) == {"0", "1"}, prev_sync["report"]
    book1 = d / "m1.ydlp"
    cli("splice-apply", book0, req_sync, prev_sync["token"], book1)

    # Multi-actor preview/apply with localQuaternion on BOTH actors simultaneously!
    q_a0 = list(q_axis((0.0, 0.0, 1.0), 30.0))
    q_a1 = list(q_axis((0.0, 1.0, 0.0), -25.0))
    edits_multi = save_json(
        d / "multi_localquat.json",
        [
            dict(track="m0/b2", frame=20, action="localQuaternion", values=q_a0),
            dict(track="m1/b2", frame=20, action="localQuaternion", values=q_a1),
        ],
    )
    prev_lq = cli("preview", book1, edits_multi)
    assert len(prev_lq["changes"]) == 2, prev_lq

    # Motion diff (impact) & visual+world diff (compare under CPU) across both actors
    imp_res = cli(
        "impact",
        book1,
        edits_multi,
        save_json(d / "impact_req.json", dict(start=0, end=41, tracks=["m0/b2", "m1/b2"])),
    )
    imp_traces = {t["track"]: t for t in imp_res["impact"]["traces"]}
    assert imp_traces["m0/b2"]["local"]["changed"] > 0 and imp_traces["m1/b2"]["local"]["changed"] > 0, imp_res

    cmp_dir = d / "compare_cpu"
    cli("compare", book1, edits_multi, prev_lq["token"], cmp_dir, "0,20,40", env=CPU_ENV)
    assert (cmp_dir / "compare.json").is_file() and (cmp_dir / "world.json").is_file()

    book2 = d / "m2.ydlp"
    cli("apply", book1, edits_multi, prev_lq["token"], book2)

    # Snapshot capturing BOTH actors
    rev2 = cli("info", book2)["revision"]
    snap_req = save_json(
        d / "snap_req.json",
        dict(
            revision=rev2,
            scene="m7-multi",
            name="shot-1",
            summary="multi-actor atomic test",
            start=0,
            end=41,
            prerollStart=0,
            cast=[
                dict(id="heroA", actor=0, modelSha256=hashes["0"], center="m0/b1"),
                dict(id="heroB", actor=1, modelSha256=hashes["1"], center="m1/b1"),
            ],
            pending=[],
            plants=[],
        ),
    )
    snap = cli("snapshot", book2, snap_req)
    assert snap["format"] == "YDL-Shot/1" and snap["snapshot"]["replay"]["consistent"] is True, snap

    # Export & exact undo
    exp_pmm = d / "multi_exported.pmm"
    exp = cli("export", book2, exp_pmm)
    assert exp["sha256"] == prev_lq["pmOut"] == sha256_file(exp_pmm)
    book1_undo = d / "m1_undo.ydlp"
    cli("undo", book2, prev_lq["token"], book1_undo)
    assert book1_undo.read_bytes() == book1.read_bytes()

    # Negative scope.json matrix
    bad_scopes = [
        ("empty_actors", dict(actors=[], start=0, end=41, tracks=["m0/b2"], locks=[]), "invalid actor scope"),
        ("dup_actors", dict(actors=[0, 0], start=0, end=41, tracks=["m0/b2"], locks=[]), "invalid actor scope"),
        ("inconsistent_actor", dict(actor=1, actors=[0], start=0, end=41, tracks=["m0/b2"], locks=[]), "invalid actor scope"),
        ("unknown_actor", dict(actors=[0, 9], start=0, end=41, tracks=["m0/b2"], locks=[]), "unknown actor"),
        ("unknown_prop", dict(actors=[0, 1], extraProp=1, start=0, end=41, tracks=["m0/b2"], locks=[]), "unknown scope property"),
    ]
    for label, sc, expected_err in bad_scopes:
        sp = save_json(d / f"bad_scope_{label}.json", sc)
        cli("import", pmm, 932, sp, d / f"blocked_{label}.ydlp", error=expected_err)

    passed("Suite 5 (GAP-05): multi-actor scope, atomic splice, localQuaternion, impact, compare, snapshot, export, undo & negatives")


# =====================================================================
# SUITE 6 (GAP-06): vmd-preview / vmd-copy --model-header, --codepage 936, --skip-unencodable-tracks
# =====================================================================
def suite_6_gap06():
    d = out / "s6_gap06"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # Synthetic CP936 model: Chinese >20B name + mix of CP932-encodable & CP932-unencodable bones/morphs
    verts, faces = box_geometry_uv(-1.0, 1.0, 0.0, 12.0, -1.0, 1.0, bone_idx=0)
    bones = [
        ("センター", "center", (0.0, 8.0, 0.0), -1, 0, 0x1E, b""),
        ("右腕", "right arm", (-1.2, 11.0, 0.0), 0, 0, 0x1A, b""),
        ("测试骨骼", "cn bone", (0.0, 10.0, 0.5), 0, 0, 0x1A, b""),  # CP936-only
    ]
    morphs = [
        ("あ", 3, 1, [(0, 0.0, 0.1, 0.0)]),
        ("开心表情", 3, 1, [(1, 0.0, 0.2, 0.0)]),  # CP936-only
    ]
    long_cn_name = "合成角色测试模型超长名称示范"  # 28B in CP936, unencodable in CP932
    (d / "cn_actor.pmx").write_bytes(
        build_pmx(name=long_cn_name, english_name="SynthCn", vertices=verts, faces=faces, bones=bones, morphs=morphs)
    )

    recipe = save_json(
        d / "recipe.json",
        dict(
            codepage=936,
            endFrame=30,
            seedEndFrameKeys=True,
            actors=[
                dict(
                    path="cn_actor.pmx",
                    boneKeys=[
                        dict(bone="センター", frame=15, position=[1.0, 0.0, 0.0]),
                        dict(bone="右腕", frame=15, rotationDeg=[0.0, 0.0, 20.0]),
                        dict(bone="测试骨骼", frame=15, rotationDeg=[0.0, 15.0, 0.0]),
                    ],
                    morphKeys=[
                        dict(morph="あ", frame=15, weight=0.5),
                        dict(morph="开心表情", frame=15, weight=0.75),
                    ],
                )
            ],
        ),
    )
    pmm = d / "cn.pmm"
    cli("init-pmm", recipe, pmm)

    all_tracks = ["m0/b0", "m0/b1", "m0/b2", "m0/f0", "m0/f1"]
    scope = save_json(
        d / "scope.json",
        dict(actor=0, start=0, end=31, tracks=all_tracks + ["camera"], locks=[]),
    )
    book = d / "cn.ydlp"
    cli("import", pmm, 936, scope, book)
    rev = cli("info", book)["revision"]

    base_req = save_json(d / "req_base.json", dict(revision=rev, actor=0, tracks=all_tracks))

    # 1. Default vmd-preview (CP932) fails with VMD name conflict
    conflict = cli("vmd-preview", book, base_req, error="VMD name conflict")
    assert len(conflict["conflicts"]) >= 3, conflict

    # 2. --model-header ShortName --codepage 936 succeeds and produces valid CP936 VMD bytes
    prev_936 = cli("vmd-preview", book, base_req, "--model-header", "ShortName", "--codepage", "936")
    rep_936 = prev_936["report"]
    assert rep_936["codePage"] == 936 and rep_936["modelHeader"] == "ShortName", rep_936
    assert len(rep_936["tracks"]) == 5 and "skippedTracks" not in rep_936, rep_936
    vmd_936 = d / "out_936.vmd"
    cli(
        "vmd-copy",
        book,
        base_req,
        prev_936["token"],
        "--accept-loss",
        vmd_936,
        "--model-header",
        "ShortName",
        "--codepage",
        "936",
    )
    assert sha256_file(vmd_936).lower() == rep_936["sha256"]
    parsed_936 = parse_vmd(vmd_936.read_bytes(), encoding="cp936")
    assert parsed_936["modelName"] == "ShortName", parsed_936
    assert {b["name"] for b in parsed_936["bones"]} == {"センター", "右腕", "测试骨骼"}, parsed_936
    assert {m["name"] for m in parsed_936["morphs"]} == {"あ", "开心表情"}, parsed_936

    # 3. --model-header ShortName --skip-unencodable-tracks (CP932) skips ONLY CP932-unencodable tracks
    prev_skip = cli(
        "vmd-preview", book, base_req, "--model-header", "ShortName", "--skip-unencodable-tracks"
    )
    rep_skip = prev_skip["report"]
    assert rep_skip["codePage"] == 932 and rep_skip["modelHeader"] == "ShortName", rep_skip
    skipped_ids = {s["id"] for s in rep_skip["skippedTracks"]}
    assert skipped_ids == {"m0/b2", "m0/f1"}, rep_skip["skippedTracks"]
    assert any("m0/b2" in loss for loss in rep_skip["losses"]), rep_skip["losses"]
    assert any("m0/f1" in loss for loss in rep_skip["losses"]), rep_skip["losses"]
    assert {t["id"] for t in rep_skip["tracks"]} == {"m0/b0", "m0/b1", "m0/f0"}, rep_skip["tracks"]

    # Approval token is bound to skipped-track report: token from 936 run must fail for skip run
    cli(
        "vmd-copy",
        book,
        base_req,
        prev_936["token"],
        "--accept-loss",
        d / "wrong_tok.vmd",
        "--model-header",
        "ShortName",
        "--skip-unencodable-tracks",
        error="stale motion preview",
    )

    vmd_skip = d / "out_skip.vmd"
    cli(
        "vmd-copy",
        book,
        base_req,
        prev_skip["token"],
        "--accept-loss",
        vmd_skip,
        "--model-header",
        "ShortName",
        "--skip-unencodable-tracks",
    )
    assert sha256_file(vmd_skip).lower() == rep_skip["sha256"]
    parsed_skip = parse_vmd(vmd_skip.read_bytes(), encoding="cp932")
    assert parsed_skip["modelName"] == "ShortName"
    assert {b["name"] for b in parsed_skip["bones"]} == {"センター", "右腕"}, parsed_skip
    assert {m["name"] for m in parsed_skip["morphs"]} == {"あ"}, parsed_skip

    # --report-v1 summary exposes modelHeaderOverridden & skippedTrackCount
    rv1_skip = report_cli(
        "vmd-preview", book, base_req, "--model-header", "ShortName", "--skip-unencodable-tracks",
        command="vmd-preview",
    )
    assert rv1_skip["modelHeaderOverridden"] is True and rv1_skip["skippedTrackCount"] == 2, rv1_skip

    # 4. JSON request options (modelHeader, codePage, skipUnencodableTracks) without CLI flags
    req_json_936 = save_json(
        d / "req_json_936.json",
        dict(revision=rev, actor=0, tracks=all_tracks, modelHeader="JsonHdr", codePage=936),
    )
    p_j936 = cli("vmd-preview", book, req_json_936)
    assert p_j936["report"]["codePage"] == 936 and p_j936["report"]["modelHeader"] == "JsonHdr"

    req_json_skip = save_json(
        d / "req_json_skip.json",
        dict(revision=rev, actor=0, tracks=all_tracks, modelHeader="JsonHdr", skipUnencodableTracks=True),
    )
    p_jskip = cli("vmd-preview", book, req_json_skip)
    assert {s["id"] for s in p_jskip["report"]["skippedTracks"]} == {"m0/b2", "m0/f1"}

    # 5. Negative tests
    cli("vmd-preview", book, base_req, "--codepage", "1252", error="expected --codepage 932 or 936")
    cli("vmd-preview", book, req_json_936, "--model-header", "OtherHdr", error="conflicting modelHeader")
    cli("vmd-preview", book, req_json_936, "--codepage", "932", error="conflicting codePage")
    req_skip_false = save_json(
        d / "req_skip_false.json",
        dict(revision=rev, actor=0, tracks=all_tracks, modelHeader="ShortName", skipUnencodableTracks=False),
    )
    cli("vmd-preview", book, req_skip_false, "--skip-unencodable-tracks", error="conflicting skipUnencodableTracks")
    cli(
        "vmd-preview",
        book,
        base_req,
        "--model-header",
        "ThisHeaderIsWayOverTwentyBytesLong",
        "--codepage",
        "936",
        error="VMD name conflict",
    )
    cam_req = save_json(d / "req_cam.json", dict(revision=rev, actor=None, tracks=["camera"]))
    cli("vmd-preview", book, cam_req, "--model-header", "ShortName", error="camera VMD header cannot be overridden")
    cli("vmd-preview", book, cam_req, "--codepage", "936", error="camera VMD requires codePage 932")
    cli("vmd-preview", book, cam_req, "--skip-unencodable-tracks", error="camera VMD does not support skipUnencodableTracks")

    only_bad_req = save_json(d / "req_only_bad.json", dict(revision=rev, actor=0, tracks=["m0/b2", "m0/f1"]))
    cli(
        "vmd-preview",
        book,
        only_bad_req,
        "--model-header",
        "ShortName",
        "--skip-unencodable-tracks",
        error="no encodable tracks remain",
    )

    passed("Suite 6 (GAP-06): vmd-preview/vmd-copy --model-header, --codepage 936, --skip-unencodable-tracks & negatives")


# =====================================================================
# SUITE 7 (GAP-07): solve-preview / solve-apply real-rig & target mesh tolerance
# =====================================================================
def suite_7_gap07():
    d = out / "s7_gap07"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # Helper to build simple head actor for gaze tests
    def make_head_pmx() -> bytes:
        v0, f0 = box_geometry_uv(-0.8, 0.8, 0.0, 12.0, -0.5, 0.5, bone_idx=0)
        hb = len(v0)
        v1, f1r = box_geometry_uv(-0.7, 0.7, 12.0, 14.0, -0.6, 0.6, bone_idx=1)
        f1 = [(a + hb, b + hb, c + hb) for a, b, c in f1r]
        bones = [
            ("根", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
            ("頭", "head", (0.0, 13.0, 0.0), 0, 0, 0x1A, b""),
        ]
        return build_pmx(name="HeadRig", vertices=v0 + v1, faces=f0 + f1, bones=bones)

    # All-degenerate target actor (collinear zero-area triangles only!)
    def make_all_degenerate_target_pmx() -> bytes:
        verts = [
            (0.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0),
            (1.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.5, 0.0, 0),
            (2.0, 0.0, 0.0, 0.0, 0.0, -1.0, 1.0, 0.0, 0),
        ]
        faces = [(0, 1, 2), (0, 0, 1)]  # 2 degenerate triangles, 0 valid triangles
        bones = [("target_root", "target_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
        return build_pmx(name="DegenTarget", vertices=verts, faces=faces, bones=bones)

    # Valid box target + 2 extra degenerate zero-area triangles
    def make_mixed_degenerate_target_pmx() -> bytes:
        verts, faces = box_geometry_uv(1.5, 2.5, 6.0, 7.5, -0.5, 0.5, bone_idx=0)
        base = len(verts)
        verts.extend([
            (1.5, 6.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0),
            (2.0, 6.0, 0.0, 0.0, 0.0, -1.0, 0.5, 0.0, 0),
            (2.5, 6.0, 0.0, 0.0, 0.0, -1.0, 1.0, 0.0, 0),
        ])
        faces.append((base, base + 1, base + 2))  # degenerate #1
        faces.append((base, base, base + 1))      # degenerate #2
        bones = [("target_root", "target_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
        return build_pmx(name="MixedTarget", vertices=verts, faces=faces, bones=bones)

    # Semi-standard AppendRotate helper arm chain + optional external dependent + optional Bone/Flip morph
    def make_semistandard_arm_pmx(
        *,
        add_external_append: bool = False,
        add_bone_morph: bool = False,
        add_flip_bone_morph: bool = False,
    ) -> bytes:
        # 0: root
        # 1: shoulderP (parent 0)
        # 2: shoulder (parent 1)
        # 3: shoulderC (parent 2, AppendRotate <- shoulderP w=-1.0)
        # 4: upperArm (parent 3, (0, 10, 0))
        # 5: twist (parent 4, (0, 9, 0), FixedAxis=(0, -1, 0))
        # 6: elbow (parent 5, (0, 8, 0))
        # 7: twist1 (parent 4, (0, 9, 0), AppendRotate <- twist w=0.5) -- downstream inside descendants
        # Optional 8: extFollower (parent 0, OUTSIDE descendants, AppendRotate <- upperArm w=0.5)
        v0, f0 = box_geometry_uv(-0.5, 0.5, 0.0, 12.0, -0.4, 0.4, bone_idx=0)
        eb = len(v0)
        v1, f1r = box_geometry_uv(-0.2, 0.2, 6.0, 8.0, -0.2, 0.2, bone_idx=6)
        f1 = [(a + eb, b + eb, c + eb) for a, b, c in f1r]
        bones = [
            ("根", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
            ("肩P", "shoulderP", (0.0, 12.0, 0.0), 0, 0, 0x1A, b""),
            ("肩", "shoulder", (0.0, 12.0, 0.0), 1, 0, 0x1A, b""),
            ("肩C", "shoulderC", (0.0, 12.0, 0.0), 2, 0, 0x1A | 0x0100, struct.pack("<bf", 1, -1.0)),
            ("腕", "upperArm", (0.0, 10.0, 0.0), 3, 0, 0x1A, b""),
            ("腕捩", "twist", (0.0, 9.0, 0.0), 4, 0, 0x1A | 0x0400, struct.pack("<3f", 0.0, -1.0, 0.0)),
            ("ひじ", "elbow", (0.0, 8.0, 0.0), 5, 0, 0x1A, b""),
            ("腕捩1", "twist1", (0.0, 9.0, 0.0), 4, 0, 0x1A | 0x0100, struct.pack("<bf", 5, 0.5)),
        ]
        if add_external_append:
            bones.append(
                ("外部従属", "extFollower", (1.0, 10.0, 0.0), 0, 0, 0x1A | 0x0100, struct.pack("<bf", 4, 0.5))
            )
        morphs = []
        if add_bone_morph or add_flip_bone_morph:
            qb = q_axis((0.0, 0.0, 1.0), 15.0)
            morphs.append(("腕補正", 4, 2, [(4, 0.0, 0.0, 0.0, *qb)]))
        if add_flip_bone_morph:
            # PMX 2.1 PmxMorphType.Flip (9) driving Bone morph index 0 ("腕補正")
            morphs.append(("切替駆動", 4, 9, [(0, 1.0)]))
        return build_pmx(name="ArmRig", vertices=v0 + v1, faces=f0 + f1, bones=bones, morphs=morphs)

    (d / "head.pmx").write_bytes(make_head_pmx())
    (d / "degen_target.pmx").write_bytes(make_all_degenerate_target_pmx())
    (d / "mixed_target.pmx").write_bytes(make_mixed_degenerate_target_pmx())
    (d / "arm_semi.pmx").write_bytes(make_semistandard_arm_pmx(add_external_append=False, add_bone_morph=True))
    (d / "arm_ext_bad.pmx").write_bytes(make_semistandard_arm_pmx(add_external_append=True, add_bone_morph=False))
    (d / "arm_flip.pmx").write_bytes(make_semistandard_arm_pmx(add_external_append=False, add_flip_bone_morph=True))

    # --- 7A: Gaze with ALL-degenerate target triangles -> SUCCEEDS ---
    pmm_7a = d / "s7a.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r7a.json",
            dict(
                codepage=932,
                endFrame=5,
                actors=[
                    dict(
                        path="head.pmx",
                        boneKeys=[dict(bone=1, frame=f) for f in range(1, 6)],
                    ),
                    dict(path="degen_target.pmx", position=[4.0, 14.0, 10.0]),
                ],
            ),
        ),
        pmm_7a,
    )
    book_7a = d / "s7a.ydlp"
    cli("import", pmm_7a, 932, save_json(d / "sc7a.json", dict(actor=0, start=0, end=6, tracks=["m0/b1"], locks=[])), book_7a)
    rev_7a = cli("info", book_7a)["revision"]
    req_7a = save_json(
        d / "solve7a.json",
        dict(
            revision=rev_7a,
            actor=0,
            start=0,
            end=5,
            mode="gaze",
            goal=dict(
                source="m0/b1",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, 1.0],
                targetPoint=[0.0, 0.0, 0.0],
                tolerance=2.0,
                targetBone="m1/b0",
            ),
            joints=[
                dict(track="m0/b1", pmxIndex=1, axis="Y", min=-80.0, max=80.0),
                dict(track="m0/b1", pmxIndex=1, axis="X", min=-60.0, max=60.0),
            ],
            iterations=40,
            maxError=1.5,
            maxStep=45.0,
            maxAcceleration=90.0,
        ),
    )
    prev_7a = cli("solve-preview", book_7a, req_7a)
    assert prev_7a["audit"]["peakError"] <= 1.5, prev_7a["audit"]
    cli("solve-apply", book_7a, req_7a, prev_7a["token"], d / "s7a_solved.ydlp")

    # --- 7B: Gaze with targetWorld (no target actor or accessory!) + negatives ---
    pmm_7b = d / "s7b.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r7b.json",
            dict(
                codepage=932,
                endFrame=5,
                actors=[
                    dict(
                        path="head.pmx",
                        boneKeys=[dict(bone=1, frame=f) for f in range(1, 6)],
                    )
                ],
            ),
        ),
        pmm_7b,
    )
    book_7b = d / "s7b.ydlp"
    cli("import", pmm_7b, 932, save_json(d / "sc7b.json", dict(actor=0, start=0, end=6, tracks=["m0/b1"], locks=[])), book_7b)
    rev_7b = cli("info", book_7b)["revision"]
    req_7b = save_json(
        d / "solve7b.json",
        dict(
            revision=rev_7b,
            actor=0,
            start=0,
            end=5,
            mode="gaze",
            goal=dict(
                source="m0/b1",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, 1.0],
                targetPoint=[0.0, 0.0, 0.0],
                tolerance=2.0,
                targetWorld=[4.0, 15.0, 10.0],
            ),
            joints=[
                dict(track="m0/b1", pmxIndex=1, axis="Y", min=-80.0, max=80.0),
                dict(track="m0/b1", pmxIndex=1, axis="X", min=-60.0, max=60.0),
            ],
            iterations=40,
            maxError=1.5,
            maxStep=45.0,
            maxAcceleration=90.0,
        ),
    )
    prev_7b = cli("solve-preview", book_7b, req_7b)
    assert prev_7b["audit"]["peakError"] <= 1.5, prev_7b["audit"]
    cli("solve-apply", book_7b, req_7b, prev_7b["token"], d / "s7b_solved.ydlp")

    # Negative 7B-1: targetWorld in protect probe rejected
    cli(
        "solve-preview",
        book_7b,
        save_json(
            d / "neg7b_protect.json",
            dict(
                revision=rev_7b,
                actor=0,
                start=0,
                end=5,
                mode="gaze",
                goal=dict(
                    source="m0/b1",
                    point=[0.0, 0.0, 0.0],
                    axis=[0.0, 0.0, 1.0],
                    targetPoint=[0.0, 0.0, 0.0],
                    tolerance=2.0,
                    targetWorld=[4.0, 15.0, 10.0],
                ),
                protect=[
                    dict(
                        source="m0/b1",
                        point=[0.0, 0.0, 0.0],
                        axis=[0.0, 0.0, 1.0],
                        targetPoint=[0.0, 0.0, 0.0],
                        tolerance=1.0,
                        targetWorld=[4.0, 15.0, 10.0],
                    )
                ],
                joints=[dict(track="m0/b1", pmxIndex=1, axis="Y", min=-80.0, max=80.0)],
                iterations=20,
                maxError=1.5,
                maxStep=45.0,
                maxAcceleration=90.0,
            ),
        ),
        error="targetWorld is only supported in gaze mode",
    )
    # Negative 7B-2: targetWorld combined with targetBone rejected
    cli(
        "solve-preview",
        book_7a,
        save_json(
            d / "neg7b_both.json",
            dict(
                revision=rev_7a,
                actor=0,
                start=0,
                end=5,
                mode="gaze",
                goal=dict(
                    source="m0/b1",
                    point=[0.0, 0.0, 0.0],
                    axis=[0.0, 0.0, 1.0],
                    targetPoint=[0.0, 0.0, 0.0],
                    tolerance=2.0,
                    targetBone="m1/b0",
                    targetWorld=[4.0, 15.0, 10.0],
                ),
                joints=[dict(track="m0/b1", pmxIndex=1, axis="Y", min=-80.0, max=80.0)],
                iterations=20,
                maxError=1.5,
                maxStep=45.0,
                maxAcceleration=90.0,
            ),
        ),
        error="select one contact target",
    )

    # --- 7C + 7D + 7E: Semi-standard AppendRotate helper chain + inactive zero-weight Bone morph +
    #                   contact skipping degenerate target triangles! ---
    # Target point (1.5, 6.5, 0.0) sits on the face of mixed_target.pmx (which also has 2 degenerate triangles!)
    # Arm chain: shoulderP -> shoulder -> shoulderC (AppendRotate<-shoulderP, w=-1)
    #         -> upperArm (4) -> twist (5, FixedAxis) -> elbow (6) + twist1 (7, AppendRotate<-twist)
    # Plus Bone morph "腕補正" targeting upperArm with weight 0.0 across [0, 5] -> SUCCEEDS!
    pmm_7c = d / "s7c.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r7c.json",
            dict(
                codepage=932,
                endFrame=5,
                actors=[
                    dict(
                        path="arm_semi.pmx",
                        initialMorphs={"腕補正": 0.0},
                        boneKeys=[
                            dict(bone=b, frame=f)
                            for b in (4, 5, 6)
                            for f in range(1, 6)
                        ],
                    ),
                    dict(path="mixed_target.pmx"),
                ],
            ),
        ),
        pmm_7c,
    )
    book_7c = d / "s7c.ydlp"
    cli(
        "import",
        pmm_7c,
        932,
        save_json(d / "sc7c.json", dict(actor=0, start=0, end=6, tracks=["m0/b4", "m0/b5", "m0/b6"], locks=[])),
        book_7c,
    )
    rev_7c = cli("info", book_7c)["revision"]
    req_7c = save_json(
        d / "solve7c.json",
        dict(
            revision=rev_7c,
            actor=0,
            start=0,
            end=5,
            mode="contact",
            goal=dict(
                source="m0/b6",
                point=[0.0, -2.0, 0.0],
                axis=[0.0, -1.0, 0.0],
                targetPoint=[1.5, 6.5, 0.0],
                tolerance=0.25,
                targetBone="m1/b0",
            ),
            joints=[
                dict(track="m0/b6", pmxIndex=6, axis="Z", min=-90.0, max=90.0),
                dict(track="m0/b5", pmxIndex=5, axis="Y", min=-60.0, max=60.0),
                dict(track="m0/b4", pmxIndex=4, axis="Z", min=-90.0, max=90.0),
            ],
            iterations=60,
            maxError=0.2,
            maxStep=60.0,
            maxAcceleration=120.0,
        ),
    )
    prev_7c = cli("solve-preview", book_7c, req_7c)
    assert prev_7c["degenerateTargetFaces"] == 2, prev_7c
    assert prev_7c["warnings"] and "Skipped 2 degenerate target triangle(s)" in prev_7c["warnings"][0], prev_7c
    assert prev_7c["audit"]["peakError"] <= 0.2, prev_7c["audit"]
    cli("solve-apply", book_7c, req_7c, prev_7c["token"], d / "s7c_solved.ydlp")

    # Negative 7C-1: contact against target with ZERO valid triangles STILL rejects
    pmm_7c_bad = d / "s7c_zero.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r7c_zero.json",
            dict(
                codepage=932,
                endFrame=5,
                actors=[
                    dict(
                        path="arm_semi.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (4, 5, 6) for f in range(1, 6)],
                    ),
                    dict(path="degen_target.pmx", position=[1.5, 6.5, 0.0]),
                ],
            ),
        ),
        pmm_7c_bad,
    )
    book_7c_bad = d / "s7c_zero.ydlp"
    cli("import", pmm_7c_bad, 932, d / "sc7c.json", book_7c_bad)
    rev_7c_bad = cli("info", book_7c_bad)["revision"]
    req_7c_bad = save_json(
        d / "solve7c_zero.json",
        dict(
            revision=rev_7c_bad,
            actor=0,
            start=0,
            end=5,
            mode="contact",
            goal=dict(
                source="m0/b6",
                point=[0.0, -2.0, 0.0],
                axis=[0.0, -1.0, 0.0],
                targetPoint=[0.0, 0.0, 0.0],
                tolerance=0.25,
                targetBone="m1/b0",
            ),
            joints=[
                dict(track="m0/b6", pmxIndex=6, axis="Z", min=-90.0, max=90.0),
                dict(track="m0/b5", pmxIndex=5, axis="Y", min=-60.0, max=60.0),
                dict(track="m0/b4", pmxIndex=4, axis="Z", min=-90.0, max=90.0),
            ],
            iterations=40,
            maxError=0.2,
            maxStep=60.0,
            maxAcceleration=120.0,
        ),
    )
    cli("solve-preview", book_7c_bad, req_7c_bad, error="missing or degenerate target geometry")

    # Negative 7D-1: external AppendRotate dependent OUTSIDE descendants STILL rejects
    pmm_7d_bad = d / "s7d_ext.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r7d_ext.json",
            dict(
                codepage=932,
                endFrame=5,
                actors=[
                    dict(
                        path="arm_ext_bad.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (4, 5, 6) for f in range(1, 6)],
                    ),
                    dict(path="mixed_target.pmx"),
                ],
            ),
        ),
        pmm_7d_bad,
    )
    book_7d_bad = d / "s7d_ext.ydlp"
    cli("import", pmm_7d_bad, 932, d / "sc7c.json", book_7d_bad)
    rev_7d_bad = cli("info", book_7d_bad)["revision"]
    req_7d_bad = json.loads((d / "solve7c.json").read_text(encoding="utf-8"))
    req_7d_bad["revision"] = rev_7d_bad
    cli("solve-preview", book_7d_bad, save_json(d / "solve7d_ext.json", req_7d_bad), error="requires independent FK rig")

    # Negative 7E-1: active non-zero Bone morph (weight 0.5 in [start, end]) STILL rejects
    pmm_7e_bad = d / "s7e_bm.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r7e_bm.json",
            dict(
                codepage=932,
                endFrame=5,
                actors=[
                    dict(
                        path="arm_semi.pmx",
                        initialMorphs={"腕補正": 0.5},
                        boneKeys=[dict(bone=b, frame=f) for b in (4, 5, 6) for f in range(1, 6)],
                    ),
                    dict(path="mixed_target.pmx"),
                ],
            ),
        ),
        pmm_7e_bad,
    )
    book_7e_bad = d / "s7e_bm.ydlp"
    cli("import", pmm_7e_bad, 932, d / "sc7c.json", book_7e_bad)
    rev_7e_bad = cli("info", book_7e_bad)["revision"]
    req_7e_bad = json.loads((d / "solve7c.json").read_text(encoding="utf-8"))
    req_7e_bad["revision"] = rev_7e_bad
    cli("solve-preview", book_7e_bad, save_json(d / "solve7e_bm.json", req_7e_bad), error="requires independent FK rig")

    # Round 1 Regression 7E-2: active PMX 2.1 Flip morph driving a Bone morph on a solved joint MUST reject
    # (while inactive weight=0.0 Flip morph succeeds as positive control).
    pmm_7e_flip_ok = d / "s7e_flip_ok.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r7e_flip_ok.json",
            dict(
                codepage=932,
                endFrame=5,
                actors=[
                    dict(
                        path="arm_flip.pmx",
                        initialMorphs={"腕補正": 0.0, "切替駆動": 0.0},
                        boneKeys=[dict(bone=b, frame=f) for b in (4, 5, 6) for f in range(1, 6)],
                    ),
                    dict(path="mixed_target.pmx"),
                ],
            ),
        ),
        pmm_7e_flip_ok,
    )
    book_7e_flip_ok = d / "s7e_flip_ok.ydlp"
    cli("import", pmm_7e_flip_ok, 932, d / "sc7c.json", book_7e_flip_ok)
    req_7e_flip_ok = json.loads((d / "solve7c.json").read_text(encoding="utf-8"))
    req_7e_flip_ok["revision"] = cli("info", book_7e_flip_ok)["revision"]
    prev_7e_flip_ok = cli("solve-preview", book_7e_flip_ok, save_json(d / "solve7e_flip_ok.json", req_7e_flip_ok))
    assert prev_7e_flip_ok["audit"]["peakError"] <= 0.2, prev_7e_flip_ok["audit"]

    pmm_7e_flip_bad = d / "s7e_flip_bad.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r7e_flip_bad.json",
            dict(
                codepage=932,
                endFrame=5,
                actors=[
                    dict(
                        path="arm_flip.pmx",
                        initialMorphs={"腕補正": 0.0, "切替駆動": 0.5},
                        boneKeys=[dict(bone=b, frame=f) for b in (4, 5, 6) for f in range(1, 6)],
                    ),
                    dict(path="mixed_target.pmx"),
                ],
            ),
        ),
        pmm_7e_flip_bad,
    )
    book_7e_flip_bad = d / "s7e_flip_bad.ydlp"
    cli("import", pmm_7e_flip_bad, 932, d / "sc7c.json", book_7e_flip_bad)
    req_7e_flip_bad = json.loads((d / "solve7c.json").read_text(encoding="utf-8"))
    req_7e_flip_bad["revision"] = cli("info", book_7e_flip_bad)["revision"]
    cli(
        "solve-preview",
        book_7e_flip_bad,
        save_json(d / "solve7e_flip_bad.json", req_7e_flip_bad),
        error="requires independent FK rig",
    )

    passed("Suite 7 (GAP-07): solve gaze/contact degenerate tolerance, targetWorld, AppendRotate chain, Bone & PMX 2.1 Flip morph gating")


# =====================================================================
# SUITE 8 (GAP-08): observe rhythm.gait intermediate cancel-bone hierarchy
# =====================================================================
def suite_8_gap08():
    d = out / "s8_gap08"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    verts, faces = box_geometry_uv(-0.8, 0.8, 0.0, 12.0, -0.5, 0.5, bone_idx=0)
    # Hierarchy:
    # 0: pelvis
    # 1: waist_cancel_L (parent 0) -> 2: hip_L (parent 1) -> 3: thigh_twist_L (parent 2) -> 4: knee_L (parent 3) -> 5: foot_L (parent 4)
    # 6: waist_cancel_R (parent 0) -> 7: hip_R (parent 6) -> 8: thigh_twist_R (parent 7) -> 9: knee_R (parent 8) -> 10: foot_R (parent 9)
    # 11: shoulder (parent 0) -- unrelated bone for negative test
    bones = [
        ("pelvis", "pelvis", (0.0, 10.0, 0.0), -1, 0, 0x1E, b""),
        ("waist_cancel_L", "waist_cancel_L", (0.4, 9.8, 0.0), 0, 0, 0x1A, b""),
        ("hip_L", "hip_L", (0.6, 9.0, 0.0), 1, 0, 0x1A, b""),
        ("thigh_twist_L", "thigh_twist_L", (0.6, 7.0, 0.0), 2, 0, 0x1A, b""),
        ("knee_L", "knee_L", (0.6, 5.0, 0.0), 3, 0, 0x1A, b""),
        ("foot_L", "foot_L", (0.6, 0.5, 0.0), 4, 0, 0x1A, b""),
        ("waist_cancel_R", "waist_cancel_R", (-0.4, 9.8, 0.0), 0, 0, 0x1A, b""),
        ("hip_R", "hip_R", (-0.6, 9.0, 0.0), 6, 0, 0x1A, b""),
        ("thigh_twist_R", "thigh_twist_R", (-0.6, 7.0, 0.0), 7, 0, 0x1A, b""),
        ("knee_R", "knee_R", (-0.6, 5.0, 0.0), 8, 0, 0x1A, b""),
        ("foot_R", "foot_R", (-0.6, 0.5, 0.0), 9, 0, 0x1A, b""),
        ("shoulder", "shoulder", (1.2, 13.0, 0.0), 0, 0, 0x1A, b""),
    ]
    (d / "biped.pmx").write_bytes(build_pmx(name="CancelBiped", vertices=verts, faces=faces, bones=bones))

    pmm = d / "walk.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_walk.json",
            dict(
                codepage=932,
                endFrame=24,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path="biped.pmx",
                        boneKeys=[
                            dict(bone="pelvis", frame=12, position=[0.0, -0.2, 2.0]),
                            dict(bone="pelvis", frame=24, position=[0.0, 0.0, 4.0]),
                            dict(bone="hip_L", frame=12, rotationDeg=[20.0, 0.0, 0.0]),
                            dict(bone="knee_L", frame=12, rotationDeg=[-25.0, 0.0, 0.0]),
                            dict(bone="hip_R", frame=12, rotationDeg=[-15.0, 0.0, 0.0]),
                        ],
                    )
                ],
            ),
        ),
        pmm,
    )
    all_tracks = [f"m0/b{i}" for i in range(12)]
    book = d / "walk.ydlp"
    cli("import", pmm, 932, save_json(d / "sc_walk.json", dict(actor=0, start=0, end=25, tracks=all_tracks, locks=[])), book)

    gait_supports = [
        dict(side="left", start=0, end=14, landing=True),
        dict(side="right", start=10, end=24, landing=True),
    ]
    obs_ok = cli(
        "observe",
        book,
        save_json(
            d / "obs_gait.json",
            dict(
                actor=0,
                tracks=all_tracks,
                start=0,
                end=25,
                detail=True,
                rhythm=dict(
                    gait=dict(
                        pelvis="m0/b0",
                        left=dict(hip="m0/b2", knee="m0/b4", foot="m0/b5"),
                        right=dict(hip="m0/b7", knee="m0/b9", foot="m0/b10"),
                        supports=gait_supports,
                        slideBudget=5.0,
                    )
                ),
            ),
        ),
    )
    gait = obs_ok["rhythm"]["gait"]
    # Exact rest lengths: |9.0-5.0| + |5.0-0.5| = 4.0 + 4.5 = 8.5
    close(gait["leftLength"], 8.5, 1e-4)
    close(gait["rightLength"], 8.5, 1e-4)
    assert len(gait["steps"]) == 2 and len(gait["support"]) == 2 and len(gait["doubleSupport"]) == 1, gait
    assert gait["steps"][1]["side"] == "right" and gait["steps"][1]["step"] is not None, gait["steps"]
    assert gait["leftMostExtended"]["left"]["ratio"] > 0.0, gait["leftMostExtended"]

    # Negative 1: unrelated hierarchy (foot = shoulder m0/b11)
    cli(
        "observe",
        book,
        save_json(
            d / "obs_gait_bad_unrelated.json",
            dict(
                actor=0,
                tracks=all_tracks,
                start=0,
                end=25,
                rhythm=dict(
                    gait=dict(
                        pelvis="m0/b0",
                        left=dict(hip="m0/b2", knee="m0/b4", foot="m0/b11"),
                        right=dict(hip="m0/b7", knee="m0/b9", foot="m0/b10"),
                        supports=gait_supports,
                    )
                ),
            ),
        ),
        error="expected pelvis-hip-knee-foot hierarchy",
    )
    # Negative 2: reversed hierarchy (hip = knee, knee = hip)
    cli(
        "observe",
        book,
        save_json(
            d / "obs_gait_bad_reversed.json",
            dict(
                actor=0,
                tracks=all_tracks,
                start=0,
                end=25,
                rhythm=dict(
                    gait=dict(
                        pelvis="m0/b0",
                        left=dict(hip="m0/b4", knee="m0/b2", foot="m0/b5"),
                        right=dict(hip="m0/b7", knee="m0/b9", foot="m0/b10"),
                        supports=gait_supports,
                    )
                ),
            ),
        ),
        error="expected pelvis-hip-knee-foot hierarchy",
    )

    # Round 1 Regression 8: rhythm.gait.supports: [null] and rhythm.efforts: [null] reject cleanly (no NRE)
    err_null_sup = cli(
        "observe",
        book,
        save_json(
            d / "obs_gait_null_support.json",
            dict(
                actor=0,
                tracks=all_tracks,
                start=0,
                end=25,
                rhythm=dict(
                    gait=dict(
                        pelvis="m0/b0",
                        left=dict(hip="m0/b2", knee="m0/b4", foot="m0/b5"),
                        right=dict(hip="m0/b7", knee="m0/b9", foot="m0/b10"),
                        supports=[None],
                    )
                ),
            ),
        ),
        error="",
    )
    assert "NullReference" not in err_null_sup["error"] and "Object reference" not in err_null_sup["error"], err_null_sup

    err_null_eff = cli(
        "observe",
        book,
        save_json(
            d / "obs_rhythm_null_effort.json",
            dict(
                actor=0,
                tracks=all_tracks,
                start=0,
                end=25,
                rhythm=dict(efforts=[None]),
            ),
        ),
        error="",
    )
    assert "NullReference" not in err_null_eff["error"] and "Object reference" not in err_null_eff["error"], err_null_eff

    passed("Suite 8 (GAP-08): observe rhythm.gait intermediate cancel-bone + thigh-twist hierarchy, negatives & null-element R1 regressions")


# =====================================================================
# SUITE 9 (GAP-09): vmd-draft with --pmx-map & zero canary leaks
# =====================================================================
def suite_9_gap09():
    d = out / "s9_gap09"
    d.mkdir()
    vault = d / "ext_vault_s9_canary"
    vault.mkdir()
    work = d / "work"
    work.mkdir()
    sibling = d / "sibling"
    sibling.mkdir()

    canaries = (b"ext_vault_s9_canary", b"secret_map_s9_canary")
    (vault / "white.bmp").write_bytes(WHITE_BMP)
    ext_pmx = vault / "ext_actor.pmx"
    ext_pmx.write_bytes(make_authoring_rig_pmx("ExtDraftActor"))

    pmm = work / "scene.pmm"
    pmx_map = work / "secret_map_s9_canary.json"
    cli(
        "init-pmm",
        save_json(
            d / "recipe_s9.json",
            dict(
                codepage=932,
                endFrame=30,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path=str(ext_pmx),
                        boneKeys=[dict(bone="右腕", frame=15, position=[0.5, 0.0, 0.0])],
                        morphKeys=[dict(morph="あ", frame=15, weight=0.25)],
                    )
                ],
            ),
        ),
        pmm,
        "--emit-pmx-map",
        pmx_map,
    )

    prefix = ("--pmx-map", pmx_map)
    scope = save_json(
        work / "scope.json",
        dict(actor=0, start=0, end=31, tracks=["m0/b2", "m0/f0"], locks=[]),
    )
    book = work / "scene.ydlp"
    cli(*prefix, "import", pmm, 932, scope, book, canaries=canaries)
    info = cli(*prefix, "info", book, canaries=canaries)
    fb = cli(*prefix, "feedback", "summary", book, canaries=canaries)["data"]

    # Build an edited VMD in the same folder with updated bone X=1.75 & morph weight=0.75 at frame 15
    src_vmd = work / "edited.vmd"
    src_vmd.write_bytes(
        build_vmd(
            "ExtDraftActor",
            [("右腕", 15, (1.75, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0))],
            [("あ", 15, 0.75)],
            encoding="cp932",
        )
    )
    vmd_sha = sha256_file(src_vmd)

    draft_req = save_json(
        work / "draft_req.json",
        dict(
            revision=info["revision"],
            sourceSha256=vmd_sha,
            actor=0,
            modelSha256=fb["modelSha256"],
            start=0,
            end=31,
            take=[
                dict(track="m0/b2", frame=15, action="x"),
                dict(track="m0/f0", frame=15, action="weight"),
            ],
        ),
    )
    draft_out = work / "draft_patch.json"
    draft_res = cli(*prefix, "vmd-draft", book, src_vmd, draft_req, draft_out, canaries=canaries)
    assert draft_out.is_file() and draft_res["draftSha256"] == sha256_file(draft_out), draft_res
    check_no_leak(draft_out.read_bytes(), "draft_patch.json", canaries)

    # Also verify --report-v1 vmd-draft with --pmx-map
    draft_out_v1 = work / "draft_patch_v1.json"
    rv1 = report_cli(
        *prefix, "vmd-draft", book, src_vmd, draft_req, draft_out_v1,
        command="vmd-draft", canaries=canaries,
    )
    assert rv1["editCount"] == 2 and rv1["draftSha256"] == draft_res["draftSha256"], rv1
    assert draft_out_v1.read_bytes() == draft_out.read_bytes()

    # Apply the generated draft patch cleanly with preview/apply under --pmx-map
    prev = cli(*prefix, "preview", book, draft_out, canaries=canaries)
    book_applied = work / "applied.ydlp"
    cli(*prefix, "apply", book, draft_out, prev["token"], book_applied, canaries=canaries)

    # Confirm applied values via observe
    obs = cli(
        *prefix,
        "observe",
        book_applied,
        save_json(work / "obs.json", dict(actor=0, tracks=["m0/b2", "m0/f0"], start=15, end=16, detail=True)),
        canaries=canaries,
    )
    traces = {t["track"]: t["samples"][0]["pose"] for t in obs["traces"]}
    # Rest local X of m0/b2 is -1.2; local X=1.75 => world X=0.55
    close(traces["m0/b2"]["world"]["position"][0], 0.55)
    close(traces["m0/f0"]["weight"], 0.75)

    # Negative: same-folder guard enforced (output or VMD in sibling directory rejected, zero canary leaks)
    cli(
        *prefix,
        "vmd-draft",
        book,
        src_vmd,
        draft_req,
        sibling / "outside.json",
        error="save in template directory",
        canaries=canaries,
    )
    sib_vmd = sibling / "outside.vmd"
    sib_vmd.write_bytes(src_vmd.read_bytes())
    cli(
        *prefix,
        "vmd-draft",
        book,
        sib_vmd,
        draft_req,
        work / "blocked_out.json",
        error="save in template directory",
        canaries=canaries,
    )

    # Round 1 Regression 9: multi-actor .ydlp (actors: [0, 1]) with m0/state in scope.tracks:
    # vmd-draft with actor=0 targeting cross-actor "m1/b0" OR state track "m0/state" MUST reject cleanly
    # (no unhandled KeyNotFoundException, zero canary leaks).
    work_multi = d / "work_multi"
    work_multi.mkdir()
    ext_pmx2 = vault / "ext_partner.pmx"
    ext_pmx2.write_bytes(make_authoring_rig_pmx("ExtDraftPartner"))
    pmm_multi = work_multi / "scene_multi.pmm"
    pmx_map_multi = work_multi / "secret_map_s9_canary_multi.json"
    cli(
        "init-pmm",
        save_json(
            d / "recipe_s9_multi.json",
            dict(
                codepage=932,
                endFrame=30,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path=str(ext_pmx),
                        boneKeys=[dict(bone="右腕", frame=15, position=[0.5, 0.0, 0.0])],
                    ),
                    dict(
                        path=str(ext_pmx2),
                        boneKeys=[dict(bone="全ての親", frame=15, position=[1.0, 0.0, 0.0])],
                    ),
                ],
            ),
        ),
        pmm_multi,
        "--emit-pmx-map",
        pmx_map_multi,
    )
    prefix_multi = ("--pmx-map", pmx_map_multi)
    scope_multi = save_json(
        work_multi / "scope_multi.json",
        dict(
            actors=[0, 1],
            start=0,
            end=31,
            tracks=["m0/b0", "m0/b2", "m0/state", "m1/b0"],
            locks=[],
        ),
    )
    book_multi = work_multi / "scene_multi.ydlp"
    cli(*prefix_multi, "import", pmm_multi, 932, scope_multi, book_multi, canaries=canaries)
    fb_multi = cli(*prefix_multi, "feedback", "summary", book_multi, canaries=canaries)["data"]
    multi_vmd = work_multi / "multi_edited.vmd"
    multi_vmd.write_bytes(
        build_vmd(
            "ExtDraftActor",
            [
                ("全ての親", 15, (0.25, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                ("右腕", 15, (1.5, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
            ],
            [],
            encoding="cp932",
        )
    )
    multi_vmd_sha = sha256_file(multi_vmd)

    for label, bad_track in (("cross_actor", "m1/b0"), ("state_track", "m0/state")):
        bad_req = save_json(
            work_multi / f"draft_req_{label}.json",
            dict(
                revision=fb_multi["revision"],
                sourceSha256=multi_vmd_sha,
                actor=0,
                modelSha256=fb_multi["modelSha256ByActor"]["0"],
                start=0,
                end=31,
                take=[dict(track=bad_track, frame=15, action="x")],
            ),
        )
        blocked_out = work_multi / f"blocked_{label}.json"
        err_d = cli(
            *prefix_multi,
            "vmd-draft",
            book_multi,
            multi_vmd,
            bad_req,
            blocked_out,
            error="",
            canaries=canaries,
        )
        assert not blocked_out.exists(), label
        assert (
            "external binding or command failed" not in err_d["error"]
            and "KeyNotFound" not in err_d["error"]
            and "given key" not in err_d["error"]
        ), (label, err_d)
        report_cli(
            *prefix_multi,
            "vmd-draft",
            book_multi,
            multi_vmd,
            bad_req,
            work_multi / f"blocked_{label}_v1.json",
            fail="plan",
            code="rejected",
            command="vmd-draft",
            canaries=canaries,
        )

    passed("Suite 9 (GAP-09): vmd-draft with --pmx-map, preview/apply, same-folder guard, multi-actor/state R1 regressions & zero leaks")


# =====================================================================
# SUITE 10 (GAP-11 + Track C): Large double-shell indoor stage, pre-morph shrunk prop,
#                              outdoor negative controls & corrupt-PMX .pma rejection
# =====================================================================
def build_double_shell_hall_pmx() -> bytes:
    """Large enclosed double-shell stage:
    - X in [-180, 180] (Width=360 > 300), Z in [-120, 120] (Depth=240)
    - Walkable floor at Y=0 (ny=+1, subdivided 6x6 grid)
    - Real inner ceiling at Y=55 (ny=-1, subdivided 6x6 grid)
    - 4 enclosed perimeter walls from Y=0 to Y=55
    - Outer roof ornament/dome shell extending from Y=55 to Y=144 (so AABB max.Y=144!)
    """
    verts: list[tuple[float, float, float, float, float, float, float, float, int]] = []
    faces: list[tuple[int, int, int]] = []

    def add_grid_plane(y: float, ny: float, nx_div: int = 6, nz_div: int = 6):
        base = len(verts)
        for iz in range(nz_div + 1):
            z = -120.0 + 240.0 * iz / nz_div
            for ix in range(nx_div + 1):
                x = -180.0 + 360.0 * ix / nx_div
                verts.append((x, y, z, 0.0, ny, 0.0, ix / nx_div, iz / nz_div, 0))
        stride = nx_div + 1
        for iz in range(nz_div):
            for ix in range(nx_div):
                v00 = base + iz * stride + ix
                v10 = v00 + 1
                v01 = v00 + stride
                v11 = v01 + 1
                if ny > 0:
                    # Cross(v01-v00, v11-v00) = Cross((0,0,+dz), (+dx,0,+dz)) = (0, +dx*dz, 0) -> ny = +1
                    faces.append((v00, v01, v11))
                    faces.append((v00, v11, v10))
                else:
                    # Cross(v10-v00, v11-v00) = Cross((+dx,0,0), (+dx,0,+dz)) = (0, -dx*dz, 0) -> ny = -1
                    faces.append((v00, v10, v11))
                    faces.append((v00, v11, v01))

    # Walkable floor at Y=0 and real inner ceiling at Y=55
    add_grid_plane(0.0, +1.0)
    add_grid_plane(55.0, -1.0)

    # 4 enclosed perimeter walls from Y=0 to Y=55 (inward normals)
    def add_wall(p0, p1, p2, p3, n):
        b = len(verts)
        for (px, py, pz), (u, v) in zip((p0, p1, p2, p3), ((0, 1), (1, 1), (1, 0), (0, 0))):
            verts.append((px, py, pz, n[0], n[1], n[2], float(u), float(v), 0))
        faces.append((b, b + 1, b + 2))
        faces.append((b, b + 2, b + 3))

    add_wall((-180.0, 0.0, -120.0), (180.0, 0.0, -120.0), (180.0, 55.0, -120.0), (-180.0, 55.0, -120.0), (0, 0, 1))
    add_wall((180.0, 0.0, 120.0), (-180.0, 0.0, 120.0), (-180.0, 55.0, 120.0), (180.0, 55.0, 120.0), (0, 0, -1))
    add_wall((-180.0, 0.0, 120.0), (-180.0, 0.0, -120.0), (-180.0, 55.0, -120.0), (-180.0, 55.0, 120.0), (1, 0, 0))
    add_wall((180.0, 0.0, -120.0), (180.0, 0.0, 120.0), (180.0, 55.0, 120.0), (180.0, 55.0, -120.0), (-1, 0, 0))

    # Outer roof shell / dome box from Y=55 to Y=144 (pushes AABB max.Y to 144!)
    roof_base = len(verts)
    rv, rf = box_geometry_uv(-180.0, 180.0, 55.0, 144.0, -120.0, 120.0, bone_idx=0, inward=True)
    verts.extend(rv)
    faces.extend((a + roof_base, b + roof_base, c + roof_base) for a, b, c in rf)

    bones = [("hall_root", "hall_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    materials = [("hall_mat", (0.82, 0.78, 0.74), 0x0D, 0, len(faces) * 3)]
    return build_pmx(
        name="GrandHall",
        english_name="GrandHall",
        vertices=verts,
        faces=faces,
        textures=("wall.png",),
        materials=materials,
        bones=bones,
    )


def build_premorph_shrunk_prop_pmx() -> bytes:
    """Rest box 40x1x20 with Position morph 'shrink' shrinking it to 16x0.5x8 at weight=0.6."""
    verts, faces = box_geometry_uv(-20.0, 20.0, 0.0, 1.0, -10.0, 10.0, bone_idx=0)
    # At weight = 0.6:
    # X: +-20 + (-20)*0.6 = +-8 -> width = 16
    # Y: 0..1 -> 1 + (-5/6)*0.6 = 0.5 -> height = 0.5
    # Z: +-10 + (-10)*0.6 = +-4 -> depth = 8
    offsets = []
    for vi, (vx, vy, vz, *_rest) in enumerate(verts):
        dx = -vx
        dy = -(5.0 / 6.0) * vy
        dz = -vz
        offsets.append((vi, dx, dy, dz))
    bones = [("prop_root", "prop_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    morphs = [("shrink", 4, 1, offsets)]
    return build_pmx(
        name="TableItem",
        english_name="TableItem",
        vertices=verts,
        faces=faces,
        textures=("white.bmp",),
        bones=bones,
        morphs=morphs,
    )


def build_humanoid_bepu_pmx() -> bytes:
    """Synthetic humanoid character with full skeleton, 4 facial morphs, rigid bodies & joint."""
    body_v, body_f = box_geometry_uv(-1.5, 1.5, 0.0, 12.0, -0.9, 0.9, bone_idx=1)
    hb = len(body_v)
    head_v, head_fr = box_geometry_uv(-1.0, 1.0, 12.0, 16.0, -0.8, 0.8, bone_idx=4)
    head_f = [(a + hb, b + hb, c + hb) for a, b, c in head_fr]
    tb = hb + len(head_v)
    tassel_v, tassel_fr = box_geometry_uv(-0.3, 0.3, 10.5, 12.2, 0.5, 1.1, bone_idx=6)
    tassel_f = [(a + tb, b + tb, c + tb) for a, b, c in tassel_fr]
    verts = body_v + head_v + tassel_v
    faces = body_f + head_f + tassel_f

    bones = [
        ("全ての親", "mother", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("センター", "center", (0.0, 8.0, 0.0), 0, 0, 0x1E, b""),
        ("上半身", "upper body", (0.0, 10.0, 0.0), 1, 0, 0x1A, b""),
        ("首", "neck", (0.0, 13.0, 0.0), 2, 0, 0x1A, b""),
        ("頭", "head", (0.0, 14.0, 0.0), 3, 0, 0x1A, b""),
        ("下半身", "lower body", (0.0, 9.5, 0.0), 1, 0, 0x1A, b""),
        ("飾り", "tassel", (0.0, 12.0, 0.6), 2, 1, 0x1A, b""),
        ("左腕", "left arm", (1.2, 13.0, 0.0), 2, 0, 0x1A, b""),
        ("左ひじ", "left elbow", (1.2, 11.5, 0.0), 7, 0, 0x1A, b""),
        ("左手首", "left wrist", (1.2, 10.1, 0.0), 8, 0, 0x1A, b""),
        ("右腕", "right arm", (-1.2, 13.0, 0.0), 2, 0, 0x1A, b""),
        ("右ひじ", "right elbow", (-1.2, 11.5, 0.0), 10, 0, 0x1A, b""),
        ("右手首", "right wrist", (-1.2, 10.1, 0.0), 11, 0, 0x1A, b""),
        ("左足", "left leg", (0.6, 9.0, 0.0), 5, 0, 0x1A, b""),
        ("左ひざ", "left knee", (0.6, 4.5, -0.1), 13, 0, 0x1A, b""),
        ("左足首", "left ankle", (0.6, 0.5, 0.0), 14, 0, 0x1A, b""),
        ("右足", "right leg", (-0.6, 9.0, 0.0), 5, 0, 0x1A, b""),
        ("右ひざ", "right knee", (-0.6, 4.5, -0.1), 16, 0, 0x1A, b""),
        ("右足首", "right ankle", (-0.6, 0.5, 0.0), 17, 0, 0x1A, b""),
        ("左足ＩＫ", "left leg ik", (0.6, 0.5, 0.0), 0, 1, 0x3E, struct.pack("<bifibBbB", 15, 20, 1.0, 2, 14, 0, 13, 0)),
        ("右足ＩＫ", "right leg ik", (-0.6, 0.5, 0.0), 0, 1, 0x3E, struct.pack("<bifibBbB", 18, 20, 1.0, 2, 17, 0, 16, 0)),
    ]
    morphs = [
        ("あ", 3, 1, [(hb + 0, 0.0, -0.1, 0.0)]),
        ("笑い", 3, 1, [(hb + 4, 0.0, 0.1, 0.0)]),
        ("まばたき", 2, 1, [(hb + 2, 0.0, -0.08, 0.0)]),
        ("眉上げ", 1, 1, [(hb + 6, 0.0, 0.08, 0.0)]),
    ]
    rigid_bodies = [
        ("TorsoStatic", 2, 0, 0xFFFF, 1, (1.0, 2.0, 0.8), (0.0, 10.0, 0.0), ZERO_V, 1.0, 0.5, 0.5, 0.0, 0.5, 0),
        ("TasselDyn", 6, 1, 0xFFFF, 0, (0.35, 0.35, 0.35), (0.0, 11.4, 0.8), ZERO_V, 1.0, 0.5, 0.5, 0.1, 0.5, 1),
    ]
    joints = [
        ("TasselJoint", 0, 1, (0.0, 12.0, 0.6), ZERO_V, ZERO_V, ZERO_V, (-0.5, -0.5, -0.5), (0.5, 0.5, 0.5), (10.0, 10.0, 10.0), (5.0, 5.0, 5.0)),
    ]
    return build_pmx(
        name="HeroS10",
        english_name="HeroS10",
        vertices=verts,
        faces=faces,
        textures=("white.bmp",),
        bones=bones,
        morphs=morphs,
        rigid_bodies=rigid_bodies,
        joints=joints,
    )


def build_skydome_pmx(radius: float = 200.0) -> bytes:
    """Spherical outdoor skydome (MaxExtent=400 >= 250) -> environmentIndoor=false."""
    lat_div, lon_div = 10, 16
    verts = []
    faces = []
    for ilat in range(lat_div + 1):
        phi = math.pi * ilat / lat_div
        y = radius * math.cos(phi)
        r = radius * math.sin(phi)
        for ilon in range(lon_div):
            theta = 2.0 * math.pi * ilon / lon_div
            x = r * math.cos(theta)
            z = r * math.sin(theta)
            verts.append((x, y, z, -x, -y, -z, ilon / lon_div, ilat / lat_div, 0))
    for ilat in range(lat_div):
        for ilon in range(lon_div):
            nxt = (ilon + 1) % lon_div
            v00 = ilat * lon_div + ilon
            v01 = ilat * lon_div + nxt
            v10 = (ilat + 1) * lon_div + ilon
            v11 = (ilat + 1) * lon_div + nxt
            faces.append((v00, v10, v11))
            faces.append((v00, v11, v01))
    bones = [("sky_root", "sky_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    return build_pmx(name="SkySphere", vertices=verts, faces=faces, textures=("white.bmp",), bones=bones)


def build_open_courtyard_pmx() -> bytes:
    """Open-top courtyard (floor Y=0 + 4 walls up to Y=25, NO ceiling) -> NOT environmentIndoor=true."""
    verts, all_faces = box_geometry_uv(-40.0, 40.0, 0.0, 25.0, -40.0, 40.0, bone_idx=0, inward=True)
    # Remove the 2 ceiling triangles (indices 0, 1 in inward box)
    faces = all_faces[2:]
    bones = [("yard_root", "yard_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    return build_pmx(name="OpenYard", vertices=verts, faces=faces, textures=("white.bmp",), bones=bones)


def suite_10_gap11_and_track_c():
    d = out / "s10_gap11"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "wall.png").write_bytes(make_png_rgba(16, 16, (210, 204, 194, 255)))
    (d / "hero_s10.pmx").write_bytes(build_humanoid_bepu_pmx())
    (d / "grand_hall.pmx").write_bytes(build_double_shell_hall_pmx())
    (d / "shrunk_prop.pmx").write_bytes(build_premorph_shrunk_prop_pmx())
    (d / "skydome.pmx").write_bytes(build_skydome_pmx())
    (d / "courtyard.pmx").write_bytes(build_open_courtyard_pmx())

    # 10A: Large enclosed double-shell stage + pre-morph shrunk prop + off-center humanoid character
    char_x, char_z = 60.0, 10.0
    pmm_main = d / "hall_scene.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_hall.json",
            dict(
                codepage=932,
                endFrame=30,
                actors=[
                    dict(path="hero_s10.pmx", position=[char_x, 0.0, char_z]),
                    dict(path="grand_hall.pmx"),
                    dict(path="shrunk_prop.pmx", initialMorphs={"shrink": 0.6}),
                ],
                camera=dict(lookAt=[char_x, 10.0, char_z], distance=-35.0, fov=35),
            ),
        ),
        pmm_main,
    )

    cls = cli("pma-classify", pmm_main, 932)
    assert cls["canExport"] is True, cls
    by_idx = {a["index"]: a for a in cls["actors"]}
    assert by_idx[0]["role"] == "Character", by_idx[0]
    assert (
        by_idx[1]["role"] == "Environment"
        and by_idx[1]["environmentIndoor"] is True
        and by_idx[1]["physicalStage"] is False
    ), by_idx[1]
    assert any(s["kind"] == "indoor-enclosure" for s in by_idx[1]["signals"]), by_idx[1]["signals"]
    assert by_idx[2]["role"] == "Prop", by_idx[2]
    assert any(s["kind"] == "pre-morph-scaled-prop" for s in by_idx[2]["signals"]), by_idx[2]["signals"]

    # export-pma --indoor-lights --verify --physics BepuMmd
    pma_main = d / "hall_indoor.pma"
    exp = cli(
        "export-pma",
        pmm_main,
        932,
        pma_main,
        "--indoor-lights",
        "--verify",
        "--physics",
        "BepuMmd",
    )
    assert exp["verified"] is True and exp["physicsVerified"] == "bepu-runtime", exp
    assert exp["indoorLightsAdded"] >= 1, exp

    _, pma_scene = inspect_pma_scene(pma_main)
    lights = pma_scene["layout"]["lights"]
    assert len(lights) == exp["indoorLightsAdded"] and len(lights) >= 1, lights

    def light_xyz(light: dict) -> tuple[float, float, float]:
        pos = light["position"]
        if isinstance(pos, dict):
            return float(pos["x"]), float(pos["y"]), float(pos["z"])
        return float(pos[0]), float(pos[1]), float(pos[2])

    # The 55-unit room supports the full front-left throw. The actor mesh is
    # centred 0.1 units ahead of its root. Neither the prop nor roof may shift it.
    assert len(lights) == 31 and all(lt["enabled"] is True for lt in lights), lights
    key, fill, *pools = lights
    assert key["kind"] == "Spot" and key["castShadows"] is True, key
    assert fill["kind"] == "Area" and fill["castShadows"] is False, fill
    assert math.dist(light_xyz(fill), (char_x, 52.525, char_z + 0.1)) < 1e-4, fill
    assert math.dist(light_xyz(key), (char_x - 33, 42.9, char_z + 0.1 - 24.75)) < 1e-4, key
    # Rotate local -Z independently and reconstruct the saved world-space target.
    x, y, z, w = key["rotation"]
    direction = (-2 * (x*z + w*y), 2 * (w*x - y*z), 2 * (x*x + y*y) - 1)
    target = [p + d * key["aimDistance"] for p, d in zip(light_xyz(key), direction)]
    assert math.dist(target, (char_x, 11, char_z + 0.1)) < 1e-4, target
    assert all(lt["kind"] == "Spot" and lt["castShadows"] is True for lt in pools), pools
    for lt in [fill, *pools]:
        _, ly, _ = light_xyz(lt)
        assert 45.0 < ly < 55.0, (ly, lt)

    env_strength = pma_scene["layout"]["settings"]["environmentStrength"]
    assert 0.20 <= env_strength <= 0.30, pma_scene["layout"]["settings"]

    # 10B: Outdoor skydome & open-top courtyard must NOT classify as environmentIndoor=true
    pmm_outdoor = d / "outdoor.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_outdoor.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[dict(path="skydome.pmx"), dict(path="courtyard.pmx")],
            ),
        ),
        pmm_outdoor,
    )
    cls_out = cli("pma-classify", pmm_outdoor, 932)
    out_by = {a["index"]: a for a in cls_out["actors"]}
    assert out_by[0]["role"] == "Environment" and out_by[0]["environmentIndoor"] is False, out_by[0]
    assert out_by[1]["role"] == "Environment" and out_by[1]["environmentIndoor"] is not True, out_by[1]

    # 10C: Corrupt-PMX .pma rejection (PmxFormatException & EndOfStreamException) under YDL_RENDERER=cpu
    corrupt_dir = d / "s10_corrupt_canary_dir"
    corrupt_dir.mkdir()
    canaries = (
        b"s10_corrupt_canary_dir",
        b"corrupt_trunc_canary",
        b"corrupt_trunc_body_canary",
        b"corrupt_magic_canary",
    )

    def forge_corrupt_pma(dest: Path, corrupt_payload: bytes):
        """Build a hash-consistent .pma archive whose packaged model.pmx is corrupt/truncated bytes,
        ensuring archive integrity passes and PmxReader.Read raises PmxFormatException/EndOfStreamException."""
        with zipfile.ZipFile(pma_main, "r") as zin:
            manifest = json.loads(zin.read("manifest.json").decode("utf-8"))
            blobs: dict[str, bytes] = {
                item.filename: zin.read(item.filename)
                for item in zin.infolist()
                if item.filename != "manifest.json"
            }

            pmx_entry = next(e for e in manifest["files"] if e["path"].lower().endswith("/model.pmx"))
            old_prefix = pmx_entry["path"].rsplit("/", 1)[0]  # assets/models/<oldPkgHash>
            old_pkg_hash = old_prefix.rsplit("/", 1)[1]
            old_pmx_digest = pmx_entry["sha256"].lower()
            new_pmx_digest = sha256_bytes(corrupt_payload).lower()

            # Update per-model manifest.json so inner package integrity is valid
            model_manifest_path = f"{old_prefix}/manifest.json"
            mm_entry = next(e for e in manifest["files"] if e["path"] == model_manifest_path)
            old_mm_digest = mm_entry["sha256"].lower()
            mm_doc = json.loads(blobs[f"blobs/{old_mm_digest}"].decode("utf-8"))
            for mf in mm_doc["files"]:
                if mf["name"] == "model.pmx":
                    mf["length"] = len(corrupt_payload)
                    mf["sha256"] = new_pmx_digest
            new_mm_bytes = json.dumps(mm_doc, separators=(",", ":")).encode("utf-8")
            new_pkg_hash = sha256_bytes(new_mm_bytes).lower()
            new_prefix = f"assets/models/{new_pkg_hash}"

            # Update project.mmdscene to point to the re-hashed model package directory
            scene_entry = next(e for e in manifest["files"] if e["path"] == "project.mmdscene")
            old_scene_digest = scene_entry["sha256"].lower()
            scene_text = blobs[f"blobs/{old_scene_digest}"].decode("utf-8").replace(old_pkg_hash, new_pkg_hash)
            new_scene_bytes = scene_text.encode("utf-8")
            new_scene_digest = sha256_bytes(new_scene_bytes).lower()

            # Update top-level manifest entries & blob map
            for entry in manifest["files"]:
                if entry["path"].startswith(old_prefix + "/"):
                    entry["path"] = new_prefix + entry["path"][len(old_prefix):]
                if entry["path"] == f"{new_prefix}/model.pmx":
                    entry["length"] = len(corrupt_payload)
                    entry["sha256"] = new_pmx_digest
                elif entry["path"] == f"{new_prefix}/manifest.json":
                    entry["length"] = len(new_mm_bytes)
                    entry["sha256"] = new_pkg_hash
                elif entry["path"] == "project.mmdscene":
                    entry["length"] = len(new_scene_bytes)
                    entry["sha256"] = new_scene_digest
            for mentry in manifest.get("models", []):
                for field in ("originalModelPath", "editedModelPath"):
                    if isinstance(mentry.get(field), str) and mentry[field].startswith(old_prefix + "/"):
                        mentry[field] = new_prefix + mentry[field][len(old_prefix):]

            blobs[f"blobs/{new_pmx_digest}"] = corrupt_payload
            blobs[f"blobs/{new_pkg_hash}"] = new_mm_bytes
            blobs[f"blobs/{new_scene_digest}"] = new_scene_bytes
            referenced = {f"blobs/{e['sha256'].lower()}" for e in manifest["files"]}

            with zipfile.ZipFile(dest, "w", compression=zipfile.ZIP_DEFLATED) as zout:
                zout.writestr("manifest.json", json.dumps(manifest, indent=2).encode("utf-8"))
                for bname in sorted(referenced):
                    zout.writestr(bname, blobs[bname])

    with zipfile.ZipFile(pma_main, "r") as zin:
        m_main = json.loads(zin.read("manifest.json").decode("utf-8"))
        orig_pmx_entry = next(e for e in m_main["files"] if e["path"].lower().endswith("/model.pmx"))
        orig_pmx_bytes = zin.read(f"blobs/{orig_pmx_entry['sha256'].lower()}")

    corrupt_trunc = corrupt_dir / "corrupt_trunc_canary.pma"
    forge_corrupt_pma(corrupt_trunc, b"PMX \x00\x00\x00@\x08\x01")
    corrupt_trunc_body = corrupt_dir / "corrupt_trunc_body_canary.pma"
    forge_corrupt_pma(corrupt_trunc_body, orig_pmx_bytes[:60])
    corrupt_magic = corrupt_dir / "corrupt_magic_canary.pma"
    forge_corrupt_pma(corrupt_magic, b"NOT_A_PMX_HEADER_CORRUPT_PAYLOAD_12345678")

    rf_req = save_json(d / "rf_cpu.json", dict(frames=[0], width=160, height=120, physicsMode="off"))
    for label, bad_pma in (
        ("truncated_hdr", corrupt_trunc),
        ("truncated_body", corrupt_trunc_body),
        ("badmagic", corrupt_magic),
    ):
        out_plain = d / f"render_plain_{label}"
        err_payload = cli(
            "render-frames",
            bad_pma,
            rf_req,
            out_plain,
            env=CPU_ENV,
            error="",
            canaries=canaries,
        )
        assert err_payload["error"] in (
            "failed to load PMA project",
            "invalid scene asset or texture",
        ), (label, err_payload)
        assert not out_plain.exists()
        out_v1 = d / f"render_v1_{label}"
        report_cli(
            "render-frames",
            bad_pma,
            rf_req,
            out_v1,
            env=CPU_ENV,
            fail="open",
            code="rejected",
            command="render-frames",
            canaries=canaries,
        )
        assert not out_v1.exists()

    passed("Suite 10 (GAP-11 + Track C): double-shell indoor hall, pre-morph shrunk prop, BepuMmd lights, outdoor controls & corrupt-PMX .pma rejection")


def main():
    suite_1_gap01()
    suite_2_gap02()
    suite_3_gap03()
    suite_4_gap04()
    suite_5_gap05()
    suite_6_gap06()
    suite_7_gap07()
    suite_8_gap08()
    suite_9_gap09()
    suite_10_gap11_and_track_c()
    passed("ALL 10 M7 suites passed cleanly under YDL_RENDERER=cpu")


if __name__ == "__main__":
    main()
