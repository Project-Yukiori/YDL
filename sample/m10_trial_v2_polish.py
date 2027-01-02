"""End-to-end verification of Milestone M10 trial v2 polish (Suites 1..4).

100% self-authored synthetic PMX 2.0/2.1 & PMM 0002 fixtures ONLY (zero external or private assets).
Runs cleanly under YDL_RENDERER=cpu (and hardware D3D12 Modern V2 when unset) with zero skips:

1. Suite 1 — Multi-bone FK Passive Intermediate Helper Skipping:
   - contact mode where Goal.Source is a strict descendant of Joints[0] (skipping FixedAxis twist
     helper) and subsequent bone groups in Joints are strict ancestors skipping passive intermediates
     (FixedAxis twist helper + upstream-anchored AppendRotate counter-twist bone) without modifying
     their local transforms; full apply/export/observe/undo verification.
   - Negative matrix: dynamically coupled intermediate append rejects with
     "requires independent FK rig (coupled intermediate append)"; non-ancestor order and duplicates
     reject with "invalid joint order"; gaze mode rejects strict-descendant Goal.Source.

2. Suite 2 — Explicit allowAppendFollowers + Safe Reason & Pure Track IDs:
   - Default strict isolation rejects external AppendRotate/AppendTranslate dependents outside
     descendants with pure track IDs only ("requires independent FK rig (external append dependent:
     m0/b3, ...)") and zero bone-name/path canary leaks in both local & --pmx-map modes.
   - Explicit allowAppendFollowers opt-in permits authorized followers and their descendants to move
     during interior solved frames while guard frames and unrelated bones stay strictly unchanged;
     full apply/export/undo + --report-v1 verification.
   - Invalid/wrong-actor/duplicate/solved-joint/manually-locked entries reject with
     "invalid append follower"; followers still cannot couple into IK, DeformAfterPhysics,
     DeformOuterParent, active outside-parents, active bone morphs, Protect, or feedback into
     evalClosure.

3. Suite 3 — MorphSafety Upgrades (Mixed Iris Island, EYE_WIDEN_RISK/[WIDEN], crossfadeTransitions):
   - Mixed pupil-shrink morphs (iris + surrounding eyelid vertices + disconnected shared eye material
     + slight rigid translation) still emit PUPIL_SCALE_RISK via demeaned connected-island scaling.
   - Vertical sclera-widening / wide-eye morphs (0 iris movement, CharacterMaterialPart.EyeWhite
     expansion ratioY >= 1.068 with eyelid widening or >= 1.12 standalone) emit EYE_WIDEN_RISK,
     EYE_WIDEN_CAUTION (severity "caution"), counts.eyeWiden, and [WIDEN] amber-orange pill badge in
     render-morph-sheet (index file morph-sheet.json, never manifest.json).
   - Clean short crossfade transitions (1..6 frames, 2 tracks, strictly opposite monotonic across
     [ivStart-1, ivEnd], peakWeightSum <= overstackLimit) downgrade MUTUAL_EXCLUSION_CONFLICT to
     severity "info", isCrossfade=true, counted in counts.crossfadeTransitions instead of
     counts.mutualExclusion; held flat, 7+ frame, overstacked, and 3-track overlaps stay warnings.

4. Suite 4 — Zero-Leak "unexpected property (allowed: ...)" JSON Diagnostics:
   - Unmapped JSON keys at root and nested objects ($.goal, $.joints[0], $.morphSafety, $.camera)
     across external --pmx-map and standalone init-pmm / render-morph-sheet / render-frames never
     echo unknown user keys or secret paths, and append static C# DTO allowed property names.
"""
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import subprocess
import sys
import zlib

from pmm.rig import bitmap, integer, text

if not __debug__:
    raise RuntimeError("assertions required")


def parse_args(argv: list[str]) -> tuple[Path, Path]:
    if len(argv) < 3:
        raise SystemExit(
            "usage: python -B sample/m10_trial_v2_polish.py <Ydl.Pmm.dll> <new_out_dir>"
        )
    return Path(argv[1]).resolve(), Path(argv[2]).resolve()


dll, out = parse_args(sys.argv)
assert dll.is_file(), f"Ydl.Pmm.dll not found: {dll}"
out.mkdir(parents=True, exist_ok=False)

PNG_SIG = b"\x89PNG\r\n\x1a\n"
WHITE_BMP = bitmap((255, 255, 255))
RENDERER_MODE = os.environ.get("YDL_RENDERER", "auto")
EXPECT_CPU = RENDERER_MODE == "cpu"


# =====================================================================
# Shared helpers: CLI, --report-v1, math, PNG decode & PMX 2.0/2.1 builder
# =====================================================================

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
        env=env,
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
    command: str | None = None,
    canaries: tuple[bytes, ...] = (),
):
    p = subprocess.run(
        ["dotnet", str(dll), "--report-v1", *map(str, args)],
        capture_output=True,
        env=env,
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


def v_dot(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def v_norm(v):
    n = math.sqrt(v_dot(v, v))
    assert n > 1e-12, v
    return (v[0] / n, v[1] / n, v[2] / n)


def v_add(a, b):
    return (a[0] + b[0], a[1] + b[1], a[2] + b[2])


def v_scale(v, s):
    return (v[0] * s, v[1] * s, v[2] * s)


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


def q_norm(q):
    n = math.sqrt(sum(c * c for c in q))
    return tuple(c / n for c in q)


def q_rot(q, v):
    qn = q_norm(q)
    return q_mul(q_mul(qn, (*v, 0.0)), q_conj(qn))[:3]


def q_axis_vec(axis, deg):
    u = v_norm(axis)
    half = math.radians(deg) * 0.5
    s, c = math.sin(half), math.cos(half)
    return (u[0] * s, u[1] * s, u[2] * s, c)


def track_keys(timing: dict, track_id: str) -> list[dict]:
    return next(t["keys"] for t in timing["tracks"] if t["track"] == track_id)


def decode_png_rgba(path: Path) -> tuple[int, int, list[bytearray]]:
    """Pure-stdlib PNG decoder supporting 8-bit RGB/RGBA with PNG filters 0..4."""
    raw = path.read_bytes()
    assert len(raw) > 33 and raw[:8] == PNG_SIG, (path, raw[:16])
    pos = 8
    width = height = bit_depth = color_type = 0
    idat_parts = []
    while pos + 8 <= len(raw):
        length, ctype = struct.unpack_from(">I4s", raw, pos)
        pos += 8
        payload = raw[pos : pos + length]
        pos += length + 4
        if ctype == b"IHDR":
            width, height, bit_depth, color_type, comp, filt, interlace = struct.unpack(">IIBBBBB", payload)
            assert bit_depth == 8 and comp == 0 and filt == 0 and interlace == 0
            assert color_type in (2, 6), color_type
        elif ctype == b"IDAT":
            idat_parts.append(payload)
        elif ctype == b"IEND":
            break

    assert width > 0 and height > 0 and idat_parts, (path, width, height)
    bpp = 4 if color_type == 6 else 3
    stride = width * bpp
    decompressed = zlib.decompress(b"".join(idat_parts))
    assert len(decompressed) == height * (1 + stride)

    def paeth(a: int, b: int, c: int) -> int:
        p = a + b - c
        pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
        if pa <= pb and pa <= pc:
            return a
        return b if pb <= pc else c

    rows: list[bytearray] = []
    prev = bytearray(stride)
    offset = 0
    for _ in range(height):
        ftype = decompressed[offset]
        offset += 1
        src = decompressed[offset : offset + stride]
        offset += stride
        cur = bytearray(stride)
        if ftype == 0:
            cur[:] = src
        elif ftype == 1:
            for i in range(stride):
                left = cur[i - bpp] if i >= bpp else 0
                cur[i] = (src[i] + left) & 0xFF
        elif ftype == 2:
            for i in range(stride):
                cur[i] = (src[i] + prev[i]) & 0xFF
        elif ftype == 3:
            for i in range(stride):
                left = cur[i - bpp] if i >= bpp else 0
                cur[i] = (src[i] + ((left + prev[i]) >> 1)) & 0xFF
        elif ftype == 4:
            for i in range(stride):
                left = cur[i - bpp] if i >= bpp else 0
                up = prev[i]
                up_left = prev[i - bpp] if i >= bpp else 0
                cur[i] = (src[i] + paeth(left, up, up_left)) & 0xFF
        else:
            raise AssertionError(f"unsupported PNG filter type {ftype}")
        prev = cur
        if bpp == 4:
            rows.append(cur)
        else:
            rgba = bytearray(width * 4)
            for x in range(width):
                rgba[4 * x] = cur[3 * x]
                rgba[4 * x + 1] = cur[3 * x + 1]
                rgba[4 * x + 2] = cur[3 * x + 2]
                rgba[4 * x + 3] = 255
            rows.append(rgba)
    return width, height, rows


def assert_png_valid(
    path: Path,
    *,
    expected_size: tuple[int, int] | None = None,
    expected_sha256: str | None = None,
) -> tuple[int, int, list[bytearray]]:
    assert path.is_file(), f"missing PNG: {path}"
    if expected_sha256 is not None:
        assert sha256_file(path) == expected_sha256, (path, expected_sha256)
    w, h, rows = decode_png_rgba(path)
    if expected_size is not None:
        assert (w, h) == expected_size, (path, (w, h), expected_size)
    return w, h, rows


def count_amber_badge_pixels(
    rows: list[bytearray],
    *,
    tile_x: int,
    tile_y: int,
    tile_size: int,
) -> int:
    """Count amber-orange [WIDEN] badge pixels in the top-right pill region of a tile.
    Uses r - b >= 120 to cleanly separate amber-orange pills from peach skin and red/cyan/brown badges."""
    x0 = tile_x + tile_size // 2
    x1 = tile_x + tile_size - 2
    y0 = tile_y + 2
    y1 = tile_y + max(24, tile_size // 3)
    hits = 0
    for y in range(y0, y1):
        row = rows[y]
        for x in range(x0, x1):
            r = row[4 * x]
            g = row[4 * x + 1]
            b = row[4 * x + 2]
            if r >= 170 and g >= 55 and b <= 65 and (r - b) >= 120 and r > g > b:
                hits += 1
    return hits


def assert_tile_label_strip_non_blank(
    rows: list[bytearray],
    *,
    tile_x: int,
    tile_y: int,
    tile_size: int,
    label_desc: str,
):
    bar_h = max(22, min(42, tile_size // 6))
    y0 = tile_y + tile_size - bar_h + 2
    y1 = tile_y + tile_size - 2
    x0 = tile_x + 2
    x1 = tile_x + tile_size - 2
    bright = 0
    for y in range(y0, y1):
        row = rows[y]
        for x in range(x0, x1):
            if max(row[4 * x], row[4 * x + 1], row[4 * x + 2]) >= 110:
                bright += 1
    assert bright >= 12, (label_desc, bright)


def box_geometry_uv(
    xmin: float,
    xmax: float,
    ymin: float,
    ymax: float,
    zmin: float,
    zmax: float,
    bone_idx: int = 0,
):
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
    faces = [
        (4, 6, 5), (4, 7, 6),
        (0, 1, 2), (0, 2, 3),
        (0, 5, 1), (0, 4, 5),
        (2, 7, 3), (2, 6, 7),
        (3, 4, 0), (3, 7, 4),
        (1, 6, 2), (1, 5, 6),
    ]
    return verts, faces


def quad_front(xmin: float, xmax: float, ymin: float, ymax: float, z: float, bone_idx: int):
    verts = [
        (xmin, ymin, z, 0.0, 0.0, -1.0, 0.0, 1.0, bone_idx),
        (xmax, ymin, z, 0.0, 0.0, -1.0, 1.0, 1.0, bone_idx),
        (xmax, ymax, z, 0.0, 0.0, -1.0, 1.0, 0.0, bone_idx),
        (xmin, ymax, z, 0.0, 0.0, -1.0, 0.0, 0.0, bone_idx),
    ]
    faces = [(0, 2, 1), (0, 3, 2)]
    return verts, faces


def strip_front(xs: list[float], ymin: float, ymax: float, z: float, bone_idx: int):
    n = len(xs)
    assert n >= 2
    verts = []
    for i, x in enumerate(xs):
        u = i / (n - 1)
        verts.append((x, ymin, z, 0.0, 0.0, -1.0, u, 1.0, bone_idx))
    for i, x in enumerate(xs):
        u = i / (n - 1)
        verts.append((x, ymax, z, 0.0, 0.0, -1.0, u, 0.0, bone_idx))
    faces = []
    for i in range(n - 1):
        b0, b1 = i, i + 1
        t0, t1 = n + i, n + i + 1
        faces.append((b0, t1, b1))
        faces.append((b0, t0, t1))
    return verts, faces


def disk_front(cx: float, cy: float, z: float, radius: float, segments: int, bone_idx: int):
    verts = [(cx, cy, z, 0.0, 0.0, -1.0, 0.5, 0.5, bone_idx)]
    for k in range(segments):
        ang = 2.0 * math.pi * k / segments
        px = cx + radius * math.cos(ang)
        py = cy + radius * math.sin(ang)
        u = 0.5 + 0.5 * math.cos(ang)
        v = 0.5 - 0.5 * math.sin(ang)
        verts.append((px, py, z, 0.0, 0.0, -1.0, u, v, bone_idx))
    faces = []
    for k in range(segments):
        a = 1 + k
        b = 1 + ((k + 1) % segments)
        faces.append((0, b, a))
    return verts, faces


def build_pmx(
    *,
    name: str,
    english_name: str = "",
    version: float = 2.0,
    vertices: list[tuple[float, float, float, float, float, float, float, float, int]],
    faces: list[tuple[int, int, int]],
    textures: tuple[str, ...] = ("white.bmp",),
    materials: list[tuple[str, str, tuple[float, float, float], float, int, int, int]] | None = None,
    bones: list[tuple[str, str, tuple[float, float, float], int, int, int, bytes]],
    morphs: list[tuple] = (),
) -> bytes:
    """Build a valid PMX 2.0/2.1 binary (UTF-8, uint16 vertIdx, int8 tex/mat/bone/rb, int16 morphIdx).
    Supports morph types 0 (Group), 1 (Position), 2 (Bone), 9 (Flip).
    """
    assert len(vertices) < 65535 and len(bones) < 127 and len(morphs) < 32767
    is_v21 = abs(version - 2.1) < 1e-4
    if materials is None:
        tex_idx = 0 if textures else -1
        materials = [("mat0", "mat0", (0.75, 0.72, 0.68), 1.0, 0x0D, tex_idx, len(faces) * 3)]

    data = bytearray()
    data += struct.pack("<4sf9B", b"PMX ", version, 8, 1, 0, 2, 1, 1, 1, 2, 1)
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
    for mname, mename, rgb, alpha, draw_mode, tex_idx, idx_count in materials:
        data += text(mname) + text(mename)
        data += struct.pack(
            "<11fB5f",
            rgb[0], rgb[1], rgb[2], alpha,
            0.2, 0.2, 0.2, 5.0,
            rgb[0] * 0.45, rgb[1] * 0.45, rgb[2] * 0.45,
            draw_mode,
            0.0, 0.0, 0.0, 1.0, 0.0,
        )
        data += struct.pack("<bbBBB", tex_idx, -1, 0, 1, 0) + text("") + integer(idx_count)

    data += integer(len(bones))
    for bname, bename, (bx, by, bz), parent, layer, flags, extra in bones:
        data += text(bname) + text(bename)
        if flags & 0x0001:
            data += struct.pack("<3fbiHb", bx, by, bz, parent, layer, flags, -1) + extra
        else:
            data += struct.pack("<3fbiH3f", bx, by, bz, parent, layer, flags, 0.0, -0.5, 0.0) + extra

    data += integer(len(morphs))
    for morph_name, morph_ename, panel, morph_type, offsets in morphs:
        data += text(morph_name) + text(morph_ename) + struct.pack("<BBi", panel, morph_type, len(offsets))
        if morph_type in (0, 9):
            if morph_type == 9:
                assert is_v21, "Flip morph requires PMX 2.1"
            for target_idx, weight in offsets:
                data += struct.pack("<hf", target_idx, weight)
        elif morph_type == 1:
            for vidx, dx, dy, dz in offsets:
                data += struct.pack("<H3f", vidx, dx, dy, dz)
        elif morph_type == 2:
            for bidx, dx, dy, dz, qx, qy, qz, qw in offsets:
                data += struct.pack("<b3f4f", bidx, dx, dy, dz, qx, qy, qz, qw)
        else:
            raise AssertionError(f"unsupported morph_type {morph_type}")

    data += integer(0) * (4 if is_v21 else 3)
    return bytes(data)


def make_box_pmx(name: str, bone_name: str, xmin: float, xmax: float, ymin: float, ymax: float, zmin: float, zmax: float) -> bytes:
    verts, faces = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=0)
    bones = [(bone_name, bone_name, (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")]
    return build_pmx(name=name, english_name=name, vertices=verts, faces=faces, bones=bones)


def assert_unexpected_property_allowed(
    msg: str,
    *,
    expected_prefix: str,
    expected_keys: tuple[str, ...],
):
    assert msg.startswith(expected_prefix), (expected_prefix, msg)
    assert "(allowed: " in msg and msg.endswith(")"), msg
    allowed_body = msg.split("(allowed: ", 1)[1][:-1]
    tokens = {t.strip() for t in allowed_body.split(",") if t.strip()}
    for k in expected_keys:
        assert k in tokens, (k, tokens, msg)


# =====================================================================
# SUITE 1: Multi-Bone FK Passive Intermediate Helper Skipping
# =====================================================================
def suite_1_fk_passive_intermediate_skipping():
    d = out / "s1_fk_passive_helpers"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # Chain with 3 passive intermediate helpers:
    # b0: root (0,0,0)
    #   b1: shoulderP (-1,12,0)        [upstream anchor above solved chain]
    #     b2: upperArm (-1,12,0)       [SOLVED Joints[1], axis Z]
    #       b3: armTwist (-1,11,0)     [PASSIVE FixedAxis=(0,-1,0)]
    #         b4: shoulderC (-1,10.5,0)[PASSIVE AppendRotate from b1 (upstream above b2), w=-0.5]
    #           b5: elbow (-1,10,0)    [SOLVED Joints[0], axis Z]
    #             b6: wristTwist (-1,9,0) [PASSIVE FixedAxis=(0,-1,0) between Joints[0] & Goal.Source]
    #               b7: wrist (-1,8,0) [Goal.Source, strict descendant of Joints[0]]
    #   b8: otherArm (1,12,0)          [unrelated sibling branch]
    verts, faces = [], []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    add_box(-0.7, 0.7, 0.0, 12.2, -0.4, 0.4, 0)
    add_box(-1.3, -0.7, 10.0, 12.0, -0.3, 0.3, 2)
    add_box(-1.25, -0.75, 8.0, 10.0, -0.25, 0.25, 5)
    add_box(-1.2, -0.8, 7.3, 8.0, -0.2, 0.2, 7)
    add_box(0.7, 1.3, 10.0, 12.0, -0.3, 0.3, 8)

    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("shoulderP", "shoulderP", (-1.0, 12.0, 0.0), 0, 0, 0x001A, b""),
        ("upperArm", "upperArm", (-1.0, 12.0, 0.0), 1, 0, 0x001A, b""),
        ("armTwist", "armTwist", (-1.0, 11.0, 0.0), 2, 0, 0x041A, struct.pack("<3f", 0.0, -1.0, 0.0)),
        ("shoulderC", "shoulderC", (-1.0, 10.5, 0.0), 3, 0, 0x011A, struct.pack("<bf", 1, -0.5)),
        ("elbow", "elbow", (-1.0, 10.0, 0.0), 4, 0, 0x001A, b""),
        ("wristTwist", "wristTwist", (-1.0, 9.0, 0.0), 5, 0, 0x041A, struct.pack("<3f", 0.0, -1.0, 0.0)),
        ("wrist", "wrist", (-1.0, 8.0, 0.0), 6, 0, 0x001A, b""),
        ("otherArm", "otherArm", (1.0, 12.0, 0.0), 0, 0, 0x001A, b""),
    ]
    (d / "arm_helpers.pmx").write_bytes(
        build_pmx(name="ArmHelpersRig", english_name="ArmHelpersRig", vertices=verts, faces=faces, bones=bones)
    )

    # Analytical contact target reachable only when BOTH elbow (<=50 deg) and upperArm (<=45 deg) rotate:
    # upperArm = +20 deg Z, elbow = +40 deg Z -> total lower angle = +60 deg Z (chord ~4.23 vs straight 4.50).
    tu_rad = math.radians(20.0)
    tot_rad = math.radians(60.0)
    elbow_w = (-1.0 + 2.0 * math.sin(tu_rad), 12.0 - 2.0 * math.cos(tu_rad), 0.0)
    anchor_w = (elbow_w[0] + 2.5 * math.sin(tot_rad), elbow_w[1] - 2.5 * math.cos(tot_rad), 0.0)
    target_pt = [round(anchor_w[0], 6), round(anchor_w[1], 6), 0.0]

    # Target Actor 1 box whose left face (-X outward normal) passes right through target_pt.
    (d / "target_box.pmx").write_bytes(
        make_box_pmx(
            "TargetBox",
            "boxRoot",
            target_pt[0],
            target_pt[0] + 1.0,
            target_pt[1] - 1.0,
            target_pt[1] + 1.0,
            -1.0,
            1.0,
        )
    )

    # Give wristTwist (b6) a real non-identity twist rotation Q(Y, 20 deg) that must remain untouched.
    q_wrist_twist = list(q_axis_vec((0.0, 1.0, 0.0), 20.0))
    pmm_path = d / "helpers.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "rec_helpers.json",
            dict(
                codepage=932,
                endFrame=12,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path="arm_helpers.pmx",
                        initialBonePoses={"wristTwist": dict(rotationQuat=q_wrist_twist)},
                        boneKeys=[
                            *[dict(bone="upperArm", frame=f) for f in (2, 3, 4, 5, 6)],
                            *[dict(bone="elbow", frame=f) for f in (2, 3, 4, 5, 6)],
                            dict(bone="wristTwist", frame=4, rotationQuat=q_wrist_twist),
                        ],
                    ),
                    dict(path="target_box.pmx"),
                ],
            ),
        ),
        pmm_path,
    )

    orig_pmm_bytes = pmm_path.read_bytes()
    orig_insp = cli("inspect", pmm_path, 932)
    orig_passive_meta = {
        tid: [(k["frame"], k["objectIndex"], k["previousIndex"], k["nextIndex"], k["offset"]) for k in track_keys(orig_insp["timing"], tid)]
        for tid in ("m0/b3", "m0/b4", "m0/b6")
    }
    solved_f4_offsets = [
        next(k["offset"] for k in track_keys(orig_insp["timing"], tid) if k["frame"] == 4)
        for tid in ("m0/b2", "m0/b5")
    ]

    # Note: passive intermediates m0/b3, m0/b4, m0/b6 are NOT even authorized in scope.tracks!
    scope_path = save_json(
        d / "scope_helpers.json",
        dict(actor=0, start=0, end=13, tracks=["m0/b2", "m0/b5", "m0/b7", "m0/b8"], locks=[]),
    )
    book0 = d / "helpers0.ydlp"
    cli("import", pmm_path, 932, scope_path, book0)
    rev0 = cli("info", book0)["revision"]

    obs_before = cli(
        "observe",
        book0,
        save_json(d / "obs_helpers_before.json", dict(actor=0, tracks=["m0/b3", "m0/b4", "m0/b6"], start=3, end=6, detail=True)),
    )
    before_locals = {
        tr["track"]: [s["pose"]["local"] for s in tr["samples"]]
        for tr in obs_before["traces"]
    }

    # 1a. Positive multi-bone contact solve skipping all 3 passive intermediate helpers
    req_ok = save_json(
        d / "solve_helpers_ok.json",
        dict(
            revision=rev0,
            actor=0,
            start=3,
            end=6,
            mode="contact",
            goal=dict(
                source="m0/b7",
                point=[0.0, -0.5, 0.0],
                axis=[0.0, -1.0, 0.0],
                targetBone="m1/b0",
                targetPoint=target_pt,
                tolerance=0.05,
            ),
            joints=[
                dict(track="m0/b5", pmxIndex=5, axis="Z", min=-50, max=50),
                dict(track="m0/b2", pmxIndex=2, axis="Z", min=-45, max=45),
            ],
            iterations=64,
            maxError=0.02,
            maxStep=60,
            maxAcceleration=120,
        ),
    )
    prev_ok = cli("solve-preview", book0, req_ok)
    assert prev_ok["audit"]["peakError"] <= 0.02, prev_ok["audit"]
    changed_tracks = {c["track"] for c in prev_ok["changes"]}
    assert changed_tracks == {"m0/b2", "m0/b5"}, changed_tracks
    for passive_tid in ("m0/b3", "m0/b4", "m0/b6"):
        assert passive_tid not in changed_tracks, (passive_tid, changed_tracks)
    world_changed = set(prev_ok["audit"]["changedWorldBones"])
    assert {"m0/b2", "m0/b5", "m0/b7"}.issubset(world_changed), world_changed
    assert not ({"m0/b0", "m0/b1", "m0/b8"} & world_changed), world_changed

    book1 = d / "helpers1.ydlp"
    assert cli("solve-apply", book0, req_ok, prev_ok["token"], book1) == prev_ok
    exp_pmm = d / "helpers1.pmm"
    exp_info = cli("export", book1, exp_pmm)

    # Confirm passive helper keyframes AND every non-solved PMM byte are 100% untouched in exported PMM
    after_pmm_bytes = exp_pmm.read_bytes()
    assert len(after_pmm_bytes) == len(orig_pmm_bytes)
    allowed_diff_ranges = [(off + 44, off + 60) for off in solved_f4_offsets]
    for idx in range(len(orig_pmm_bytes)):
        if orig_pmm_bytes[idx] != after_pmm_bytes[idx]:
            assert any(lo <= idx < hi for lo, hi in allowed_diff_ranges), (
                f"unexpected PMM byte diff outside solved frame-4 rotation bytes at offset {idx}"
            )
    for passive_tid in ("m0/b3", "m0/b4", "m0/b6"):
        after_meta = [(k["frame"], k["objectIndex"], k["previousIndex"], k["nextIndex"], k["offset"]) for k in track_keys(exp_info["timing"], passive_tid)]
        assert after_meta == orig_passive_meta[passive_tid], (passive_tid, after_meta, orig_passive_meta[passive_tid])

    # Fresh re-import & independent observe confirm world contact accuracy <= 0.02 and untouched passive local poses
    fresh = d / "helpers1_fresh.ydlp"
    cli("import", exp_pmm, 932, scope_path, fresh)
    obs_after = cli(
        "observe",
        fresh,
        save_json(
            d / "obs_helpers.json",
            dict(
                actor=0,
                tracks=["m0/b3", "m0/b4", "m0/b6", "m0/b7"],
                start=3,
                end=6,
                detail=True,
                contact=dict(
                    source="m0/b7",
                    point=[0.0, -0.5, 0.0],
                    axis=[0.0, -1.0, 0.0],
                    targetBone="m1/b0",
                    targetPoint=target_pt,
                    tolerance=0.05,
                ),
            ),
        ),
    )
    sample_f4 = next(s for s in obs_after["contact"]["samples"] if s["frame"] == 4)
    assert sample_f4["range"] <= 0.02 and sample_f4["anchorHit"]["nearSurface"] is True, sample_f4
    after_locals = {
        tr["track"]: [s["pose"]["local"] for s in tr["samples"]]
        for tr in obs_after["observation"]["traces"]
        if tr["track"] in before_locals
    }
    for passive_tid in ("m0/b3", "m0/b4", "m0/b6"):
        for lb, la in zip(before_locals[passive_tid], after_locals[passive_tid], strict=True):
            for c0, c1 in zip(lb["position"], la["position"], strict=True):
                assert abs(c0 - c1) <= 1e-4, (passive_tid, lb, la)
            dot_q = abs(sum(x * y for x, y in zip(lb["rotation"], la["rotation"], strict=True)))
            assert dot_q >= 1.0 - 1e-5, (passive_tid, lb, la)

    # Exact byte-for-byte undo
    book0_undo = d / "helpers0_undo.ydlp"
    cli("undo", book1, prev_ok["nextRevision"], book0_undo)
    assert book0_undo.read_bytes() == book0.read_bytes()
    passed("Suite 1a: multi-bone contact FK skips FixedAxis + upstream-anchored AppendRotate helpers without touching their local transforms")

    # 1b. Negative — Coupled intermediate append rejected with exact message (atomic refusal)
    coupled_verts, coupled_faces = box_geometry_uv(-0.5, 0.5, 0.0, 12.0, -0.4, 0.4, bone_idx=0)
    # b0: root -> b1: shoulder (SOLVED) -> b2: shoulderC (AppendRotate from b1, w=-1.0!) -> b3: upperArm (SOLVED) -> b4: wrist (Goal.Source)
    coupled_bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("shoulder", "shoulder", (-1.0, 12.0, 0.0), 0, 0, 0x001A, b""),
        ("shoulderC", "shoulderC", (-1.0, 11.5, 0.0), 1, 0, 0x011A, struct.pack("<bf", 1, -1.0)),
        ("upperArm", "upperArm", (-1.0, 11.0, 0.0), 2, 0, 0x001A, b""),
        ("wrist", "wrist", (-1.0, 9.0, 0.0), 3, 0, 0x001A, b""),
    ]
    (d / "coupled_arm.pmx").write_bytes(
        build_pmx(name="CoupledArmRig", english_name="CoupledArmRig", vertices=coupled_verts, faces=coupled_faces, bones=coupled_bones)
    )
    pmm_coupled = d / "coupled.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "rec_coupled.json",
            dict(
                codepage=932,
                endFrame=10,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path="coupled_arm.pmx",
                        boneKeys=[
                            *[dict(bone="shoulder", frame=f) for f in (2, 3, 4, 5, 6)],
                            *[dict(bone="upperArm", frame=f) for f in (2, 3, 4, 5, 6)],
                        ],
                    ),
                    dict(path="target_box.pmx"),
                ],
            ),
        ),
        pmm_coupled,
    )
    scope_coupled = save_json(
        d / "scope_coupled.json",
        dict(actor=0, start=0, end=11, tracks=["m0/b1", "m0/b3", "m0/b4"], locks=[]),
    )
    book_coupled = d / "coupled.ydlp"
    cli("import", pmm_coupled, 932, scope_coupled, book_coupled)
    rev_c = cli("info", book_coupled)["revision"]

    # Case 1: coupled intermediate between Joints[0] (b3) and Joints[1] (b1)
    req_coupled_mid = save_json(
        d / "req_coupled_mid.json",
        dict(
            revision=rev_c,
            actor=0,
            start=3,
            end=6,
            mode="contact",
            goal=dict(
                source="m0/b4",
                point=[0.0, -0.5, 0.0],
                axis=[0.0, -1.0, 0.0],
                targetBone="m1/b0",
                targetPoint=target_pt,
                tolerance=0.05,
            ),
            joints=[
                dict(track="m0/b3", pmxIndex=3, axis="Z", min=-45, max=45),
                dict(track="m0/b1", pmxIndex=1, axis="Z", min=-45, max=45),
            ],
            iterations=32,
            maxError=0.02,
            maxStep=60,
            maxAcceleration=120,
        ),
    )
    cli("solve-preview", book_coupled, req_coupled_mid, error="requires independent FK rig (coupled intermediate append)")
    blocked_out = d / "coupled_blocked.ydlp"
    cli("solve-apply", book_coupled, req_coupled_mid, "0" * 64, blocked_out, error="requires independent FK rig (coupled intermediate append)")
    assert not blocked_out.exists()

    # Case 2: coupled intermediate between Goal.Source (b4) and Joints[0] (b1)
    req_coupled_distal = save_json(
        d / "req_coupled_distal.json",
        dict(
            revision=rev_c,
            actor=0,
            start=3,
            end=6,
            mode="contact",
            goal=dict(
                source="m0/b4",
                point=[0.0, -0.5, 0.0],
                axis=[0.0, -1.0, 0.0],
                targetBone="m1/b0",
                targetPoint=target_pt,
                tolerance=0.05,
            ),
            joints=[dict(track="m0/b1", pmxIndex=1, axis="Z", min=-45, max=45)],
            iterations=32,
            maxError=0.02,
            maxStep=60,
            maxAcceleration=120,
        ),
    )
    cli("solve-preview", book_coupled, req_coupled_distal, error="requires independent FK rig (coupled intermediate append)")
    passed("Suite 1b: dynamically coupled intermediate append rejected with exact reason & atomic refusal")

    # 1c. Negative — Non-ancestor order, duplicates, non-descendant Goal.Source, and gaze strict-descendant
    base_contact_goal = dict(
        source="m0/b7",
        point=[0.0, -0.5, 0.0],
        axis=[0.0, -1.0, 0.0],
        targetBone="m1/b0",
        targetPoint=target_pt,
        tolerance=0.05,
    )
    for label, goal_obj, joints_list, exp_err in [
        (
            "reversed_order",
            base_contact_goal,
            [
                dict(track="m0/b2", pmxIndex=2, axis="Z", min=-45, max=45),
                dict(track="m0/b5", pmxIndex=5, axis="Z", min=-15, max=15),
            ],
            "invalid joint order",
        ),
        (
            "unrelated_sibling",
            base_contact_goal,
            [
                dict(track="m0/b5", pmxIndex=5, axis="Z", min=-15, max=15),
                dict(track="m0/b8", pmxIndex=8, axis="Z", min=-45, max=45),
            ],
            "invalid joint order",
        ),
        (
            "dup_bone_nonadj",
            base_contact_goal,
            [
                dict(track="m0/b5", pmxIndex=5, axis="Z", min=-15, max=15),
                dict(track="m0/b2", pmxIndex=2, axis="Z", min=-45, max=45),
                dict(track="m0/b5", pmxIndex=5, axis="Y", min=-15, max=15),
            ],
            "invalid joint order",
        ),
        (
            "dup_axis_same_bone",
            base_contact_goal,
            [
                dict(track="m0/b5", pmxIndex=5, axis="Z", min=-15, max=15),
                dict(track="m0/b5", pmxIndex=5, axis="Z", min=-15, max=15),
            ],
            "invalid joint order",
        ),
        (
            "goal_unrelated_branch",
            dict(base_contact_goal, source="m0/b8"),
            [dict(track="m0/b5", pmxIndex=5, axis="Z", min=-15, max=15)],
            "",
        ),
        (
            "goal_ancestor_of_j0",
            dict(base_contact_goal, source="m0/b2"),
            [dict(track="m0/b5", pmxIndex=5, axis="Z", min=-15, max=15)],
            "",
        ),
    ]:
        cli(
            "solve-preview",
            book0,
            save_json(
                d / f"neg_s1_{label}.json",
                dict(
                    revision=rev0,
                    actor=0,
                    start=3,
                    end=6,
                    mode="contact",
                    goal=goal_obj,
                    joints=joints_list,
                    iterations=16,
                    maxError=0.02,
                    maxStep=60,
                    maxAcceleration=120,
                ),
            ),
            error=exp_err,
        )

    # gaze mode must still reject strict-descendant Goal.Source != Joints[0]
    cli(
        "solve-preview",
        book0,
        save_json(
            d / "neg_s1_gaze_descendant.json",
            dict(
                revision=rev0,
                actor=0,
                start=3,
                end=6,
                mode="gaze",
                goal=dict(source="m0/b7", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, 1.0], targetWorld=[0.0, 8.0, 10.0]),
                joints=[dict(track="m0/b5", pmxIndex=5, axis="Y", min=-45, max=45)],
                iterations=16,
                maxError=0.2,
                maxStep=60,
                maxAcceleration=120,
            ),
        ),
        error="gaze requires a single pivot at its origin",
    )
    passed("Suite 1c: non-ancestor order, duplicates, invalid Goal.Source & gaze strict-descendant rejected")


# =====================================================================
# SUITE 2: Explicit allowAppendFollowers + Safe Reason & Pure Track IDs
# =====================================================================
def suite_2_allow_append_followers():
    d = out / "s2_append_followers"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    vault_dir = d / "SecretVaultM10"
    vault_dir.mkdir()
    (vault_dir / "white.bmp").write_bytes(WHITE_BMP)

    path_canaries = (b"SecretVaultM10", b"SecretMapM10")
    canaries = (
        *path_canaries,
        b"SecretFollowerSleeveM10",
        b"SecretFollowerCuffM10",
        b"SecretSecondFollowerM10",
        b"SecretUnrelatedBoneM10",
    )

    # Actor 0 rig with external AppendRotate followers outside descendants of solved joint b1:
    # b0: root (0,0,0)
    #   b1: upperArm (-1,12,0)              [SOLVED Y]
    #     b2: hand (-1,9,0)                 [descendant of b1]
    #   b3: SecretFollowerSleeveM10 (1.5,12,0)  [AppendRotate from b1, w=0.6]
    #     b4: SecretFollowerCuffM10 (1.5,10.5,0.8) [child of b3; moves in world with b3]
    #   b5: SecretSecondFollowerM10 (2.5,12,0)  [AppendRotate from b3, w=0.5 (transitive)]
    #   b6: SecretUnrelatedBoneM10 (0,6,0)      [unrelated; MUST stay unchanged]
    verts, faces = box_geometry_uv(-0.8, 0.8, 0.0, 12.0, -0.4, 0.4, bone_idx=0)
    bones_main = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("upperArm", "upperArm", (-1.0, 12.0, 0.0), 0, 0, 0x001A, b""),
        ("hand", "hand", (-1.0, 9.0, 0.0), 1, 0, 0x001A, b""),
        ("SecretFollowerSleeveM10", "SecretFollowerSleeveM10", (1.5, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 1, 0.6)),
        ("SecretFollowerCuffM10", "SecretFollowerCuffM10", (1.5, 10.5, 0.8), 3, 0, 0x001A, b""),
        ("SecretSecondFollowerM10", "SecretSecondFollowerM10", (2.5, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 3, 0.5)),
        ("SecretUnrelatedBoneM10", "SecretUnrelatedBoneM10", (0.0, 6.0, 0.0), 0, 0, 0x001A, b""),
    ]
    rig_bytes = build_pmx(name="FollowerRig", english_name="FollowerRig", vertices=verts, faces=faces, bones=bones_main)
    host_bytes = make_box_pmx("HostActor", "hostRoot", -0.5, 0.5, 0.0, 2.0, -0.5, 0.5)

    (d / "follower_rig.pmx").write_bytes(rig_bytes)
    (d / "host.pmx").write_bytes(host_bytes)
    ext_rig_pmx = vault_dir / "follower_rig.pmx"
    ext_rig_pmx.write_bytes(rig_bytes)
    ext_host_pmx = vault_dir / "host.pmx"
    ext_host_pmx.write_bytes(host_bytes)

    gaze_dir = q_rot(q_axis_vec((0.0, 1.0, 0.0), 25.0), (0.0, 0.0, 1.0))
    gaze_target = list(v_add((-1.0, 12.0, 0.0), v_scale(gaze_dir, 10.0)))

    # Local PMM + project
    pmm_local = d / "local_followers.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "rec_local.json",
            dict(
                codepage=932,
                endFrame=12,
                seedEndFrameKeys=True,
                actors=[
                    dict(path="follower_rig.pmx", boneKeys=[dict(bone="upperArm", frame=f) for f in (2, 3, 4, 5, 6)]),
                    dict(path="host.pmx"),
                ],
            ),
        ),
        pmm_local,
    )
    scope_local = save_json(
        d / "scope_local.json",
        dict(actor=0, start=0, end=13, tracks=["m0/b1", "m0/b2"], locks=[]),
    )
    book_local = d / "local0.ydlp"
    cli("import", pmm_local, 932, scope_local, book_local)
    rev_local = cli("info", book_local)["revision"]

    # External --pmx-map PMM + project (to verify zero canary/path leaks)
    ext_dir = d / "ext_proj"
    ext_dir.mkdir()
    ext_pmm = ext_dir / "ext_followers.pmm"
    ext_map = d / "SecretMapM10.json"
    cli(
        "init-pmm",
        save_json(
            ext_dir / "rec_ext.json",
            dict(
                codepage=932,
                endFrame=12,
                seedEndFrameKeys=True,
                actors=[
                    dict(path=str(ext_rig_pmx), boneKeys=[dict(bone="upperArm", frame=f) for f in (2, 3, 4, 5, 6)]),
                    dict(path=str(ext_host_pmx)),
                ],
            ),
        ),
        ext_pmm,
        "--emit-pmx-map",
        ext_map,
    )
    ext_scope = save_json(
        ext_dir / "scope_ext.json",
        dict(actor=0, start=0, end=13, tracks=["m0/b1", "m0/b2"], locks=[]),
    )
    ext_book = ext_dir / "ext0.ydlp"
    cli("--pmx-map", ext_map, "import", ext_pmm, 932, ext_scope, ext_book, canaries=path_canaries)
    rev_ext = cli("--pmx-map", ext_map, "info", ext_book, canaries=path_canaries)["revision"]

    def make_gaze_req(rev: str, **extra) -> dict:
        req = dict(
            revision=rev,
            actor=0,
            start=3,
            end=6,
            mode="gaze",
            goal=dict(source="m0/b1", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, 1.0], targetWorld=gaze_target),
            joints=[dict(track="m0/b1", pmxIndex=1, axis="Y", min=-60, max=60)],
            iterations=32,
            maxError=0.1,
            maxStep=60,
            maxAcceleration=120,
        )
        req.update(extra)
        return req

    # 2a. Default strict isolation rejects with pure track IDs only & zero canary leaks (local + external + atomic solve-apply)
    req_default_local = save_json(d / "req_default_local.json", make_gaze_req(rev_local))
    err_def_local = cli(
        "solve-preview",
        book_local,
        req_default_local,
        error="requires independent FK rig (external append dependent:",
        canaries=canaries,
    )
    assert "m0/b3" in err_def_local["error"] and "m0/b5" in err_def_local["error"], err_def_local

    blocked_apply = d / "blocked_follower_apply.ydlp"
    cli(
        "solve-apply",
        book_local,
        req_default_local,
        "0" * 64,
        blocked_apply,
        error="requires independent FK rig (external append dependent:",
        canaries=canaries,
    )
    assert not blocked_apply.exists()

    req_default_ext = save_json(ext_dir / "req_default_ext.json", make_gaze_req(rev_ext))
    err_def_ext = cli(
        "--pmx-map",
        ext_map,
        "solve-preview",
        ext_book,
        req_default_ext,
        error="requires independent FK rig (external append dependent:",
        canaries=canaries,
    )
    assert "m0/b3" in err_def_ext["error"] and "m0/b5" in err_def_ext["error"], err_def_ext

    # Partial allowAppendFollowers (omitting transitive dependent m0/b5) still rejects naming m0/b5
    req_partial = save_json(d / "req_partial.json", make_gaze_req(rev_local, allowAppendFollowers=["m0/b3"]))
    err_partial = cli(
        "solve-preview",
        book_local,
        req_partial,
        error="requires independent FK rig (external append dependent: m0/b5)",
        canaries=canaries,
    )
    assert "m0/b3" not in err_partial["error"], err_partial
    passed("Suite 2a: default strict isolation & partial opt-in report pure track IDs only with zero canary leaks")

    # 2b. Full explicit allowAppendFollowers=["m0/b3", "m0/b5"] succeeds, audits followers + descendants, preserves guards & unrelated bones
    req_allow_local = save_json(d / "req_allow_local.json", make_gaze_req(rev_local, allowAppendFollowers=["m0/b3", "m0/b5"]))
    prev_allow = cli("solve-preview", book_local, req_allow_local, canaries=canaries)
    assert prev_allow["audit"]["peakError"] < 0.1, prev_allow["audit"]
    changed_world = set(prev_allow["audit"]["changedWorldBones"])
    assert {"m0/b1", "m0/b2", "m0/b3", "m0/b4", "m0/b5"}.issubset(changed_world), changed_world
    assert "m0/b0" not in changed_world and "m0/b6" not in changed_world, changed_world
    assert {2.5, 3.0, 5.0, 5.5}.issubset(set(prev_allow["audit"]["unchangedGuards"])), prev_allow["audit"]["unchangedGuards"]

    book_local_solved = d / "local1.ydlp"
    assert cli("solve-apply", book_local, req_allow_local, prev_allow["token"], book_local_solved, canaries=canaries) == prev_allow
    cli("export", book_local_solved, d / "local1.pmm")
    book_local_undo = d / "local0_undo.ydlp"
    cli("undo", book_local_solved, prev_allow["nextRevision"], book_local_undo)
    assert book_local_undo.read_bytes() == book_local.read_bytes()

    # External --pmx-map + --report-v1 parity & zero canary leak
    req_allow_ext = save_json(ext_dir / "req_allow_ext.json", make_gaze_req(rev_ext, allowAppendFollowers=["m0/b3", "m0/b5"]))
    rep_ext = report_cli(
        "--pmx-map",
        ext_map,
        "solve-preview",
        ext_book,
        req_allow_ext,
        command="solve-preview",
        canaries=canaries,
    )
    assert rep_ext["peakError"] < 0.1 and rep_ext["changedWorldBoneCount"] >= 5, rep_ext
    passed("Suite 2b: explicit allowAppendFollowers allows followers & descendants, guards/unrelated unchanged, apply/export/undo & --report-v1 pass")

    # 2c. Negative matrix for invalid allowAppendFollowers entries -> "invalid append follower"
    for label, followers in [
        ("malformed", ["not_a_track"]),
        ("out_of_range", ["m0/b99"]),
        ("wrong_actor", ["m1/b0", "m0/b3", "m0/b5"]),
        ("duplicate", ["m0/b3", "m0/b3", "m0/b5"]),
        ("solved_joint", ["m0/b1", "m0/b3", "m0/b5"]),
    ]:
        cli(
            "solve-preview",
            book_local,
            save_json(d / f"neg_fol_{label}.json", make_gaze_req(rev_local, allowAppendFollowers=followers)),
            error="invalid append follower",
            canaries=canaries,
        )

    # Manually locked follower in scope.locks -> "invalid append follower"
    scope_locked_fol = save_json(
        d / "scope_locked_fol.json",
        dict(
            actor=0,
            start=0,
            end=13,
            tracks=["m0/b1", "m0/b2"],
            locks=[dict(track="m0/b3", start=3, end=6)],
        ),
    )
    book_locked_fol = d / "locked_fol.ydlp"
    cli("import", pmm_local, 932, scope_locked_fol, book_locked_fol)
    rev_locked = cli("info", book_locked_fol)["revision"]
    cli(
        "solve-preview",
        book_locked_fol,
        save_json(d / "neg_fol_locked.json", make_gaze_req(rev_locked, allowAppendFollowers=["m0/b3", "m0/b5"])),
        error="invalid append follower",
        canaries=canaries,
    )

    # Challenger #1a: unlocked non-append parent bone (UnrelatedChestParent) whose child
    # ChildAppendedToArm (AppendRotate -> solvedArm) is manually locked in scope.locks ->
    # passing parentTrack in allowAppendFollowers MUST reject with "invalid append follower" (no lock bypass!).
    pb_dir = d / "neg_parent_lock_bypass"
    pb_dir.mkdir()
    (pb_dir / "white.bmp").write_bytes(WHITE_BMP)
    pb_bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("upperArm", "upperArm", (-1.0, 12.0, 0.0), 0, 0, 0x001A, b""),
        ("hand", "hand", (-1.0, 9.0, 0.0), 1, 0, 0x001A, b""),
        ("UnrelatedChestParent", "UnrelatedChestParent", (1.5, 12.0, 0.0), 0, 0, 0x001A, b""),
        ("ChildAppendedToArm", "ChildAppendedToArm", (1.5, 11.0, 0.0), 3, 0, 0x011A, struct.pack("<bf", 1, 0.5)),
    ]
    (pb_dir / "rig.pmx").write_bytes(
        build_pmx(name="ParentBypassRig", english_name="ParentBypassRig", vertices=verts, faces=faces, bones=pb_bones)
    )
    pb_pmm = pb_dir / "scene.pmm"
    cli(
        "init-pmm",
        save_json(
            pb_dir / "rec.json",
            dict(
                codepage=932,
                endFrame=12,
                seedEndFrameKeys=True,
                actors=[dict(path="rig.pmx", boneKeys=[dict(bone="upperArm", frame=f) for f in (2, 3, 4, 5, 6)])],
            ),
        ),
        pb_pmm,
    )
    pb_scope = save_json(
        pb_dir / "scope.json",
        dict(
            actor=0,
            start=0,
            end=13,
            tracks=["m0/b1", "m0/b2"],
            locks=[dict(track="m0/b4", start=3, end=6)],
        ),
    )
    pb_book = pb_dir / "scene.ydlp"
    cli("import", pb_pmm, 932, pb_scope, pb_book)
    pb_rev = cli("info", pb_book)["revision"]
    for bypass_tag, fol_list in [("parent_only", ["m0/b3"]), ("parent_and_child", ["m0/b3", "m0/b4"])]:
        cli(
            "solve-preview",
            pb_book,
            save_json(pb_dir / f"req_{bypass_tag}.json", make_gaze_req(pb_rev, allowAppendFollowers=fol_list)),
            error="invalid append follower",
        )

    # Challenger #1b: unrelated AppendRotate -> root bone (not driven by solved joint) in allowAppendFollowers -> "invalid append follower"
    ur_dir = d / "neg_unrelated_append"
    ur_dir.mkdir()
    (ur_dir / "white.bmp").write_bytes(WHITE_BMP)
    ur_bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("upperArm", "upperArm", (-1.0, 12.0, 0.0), 0, 0, 0x001A, b""),
        ("hand", "hand", (-1.0, 9.0, 0.0), 1, 0, 0x001A, b""),
        ("DrivenFollower", "DrivenFollower", (1.5, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 1, 0.5)),
        ("UnrelatedRootAppend", "UnrelatedRootAppend", (2.5, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 0, 0.5)),
    ]
    (ur_dir / "rig.pmx").write_bytes(
        build_pmx(name="UnrelatedAppendRig", english_name="UnrelatedAppendRig", vertices=verts, faces=faces, bones=ur_bones)
    )
    ur_pmm = ur_dir / "scene.pmm"
    cli(
        "init-pmm",
        save_json(
            ur_dir / "rec.json",
            dict(
                codepage=932,
                endFrame=12,
                seedEndFrameKeys=True,
                actors=[dict(path="rig.pmx", boneKeys=[dict(bone="upperArm", frame=f) for f in (2, 3, 4, 5, 6)])],
            ),
        ),
        ur_pmm,
    )
    ur_scope = save_json(ur_dir / "scope.json", dict(actor=0, start=0, end=13, tracks=["m0/b1", "m0/b2"], locks=[]))
    ur_book = ur_dir / "scene.ydlp"
    cli("import", ur_pmm, 932, ur_scope, ur_book)
    ur_rev = cli("info", ur_book)["revision"]
    for ur_tag, fol_list in [("unrelated_only", ["m0/b4"]), ("driven_and_unrelated", ["m0/b3", "m0/b4"])]:
        cli(
            "solve-preview",
            ur_book,
            save_json(ur_dir / f"req_{ur_tag}.json", make_gaze_req(ur_rev, allowAppendFollowers=fol_list)),
            error="invalid append follower",
        )
    passed("Suite 2c: invalid/wrong-actor/duplicate/solved-joint/locked/parent-bypass/unrelated-append allowAppendFollowers reject with 'invalid append follower'")

    # 2d. Forbidden couplings on an authorized follower (allowAppendFollowers=["m0/b3"]) MUST STILL REJECT
    def run_coupling_variant(
        tag: str,
        bones_v: list,
        *,
        morphs_v: list = (),
        state_keys: list = (),
        morph_keys: list = (),
        extra_req: dict | None = None,
        expect_error: str | None = "requires independent FK rig",
    ):
        vd = d / f"cpl_{tag}"
        vd.mkdir()
        (vd / "white.bmp").write_bytes(WHITE_BMP)
        (vd / "rig.pmx").write_bytes(
            build_pmx(name=f"Rig_{tag}", english_name=f"Rig_{tag}", vertices=verts, faces=faces, bones=bones_v, morphs=morphs_v)
        )
        (vd / "host.pmx").write_bytes(host_bytes)
        vpmm = vd / "scene.pmm"
        actor0 = dict(path="rig.pmx", boneKeys=[dict(bone="upperArm", frame=f) for f in (2, 3, 4, 5, 6)])
        if state_keys:
            actor0["stateKeys"] = state_keys
        if morph_keys:
            actor0["morphKeys"] = morph_keys
        cli(
            "init-pmm",
            save_json(vd / "rec.json", dict(codepage=932, endFrame=12, seedEndFrameKeys=True, actors=[actor0, dict(path="host.pmx")])),
            vpmm,
        )
        vscope = save_json(vd / "scope.json", dict(actor=0, start=0, end=13, tracks=["m0/b1", "m0/b2"], locks=[]))
        vbook = vd / "scene.ydlp"
        cli("import", vpmm, 932, vscope, vbook)
        vrev = cli("info", vbook)["revision"]
        req_dict = make_gaze_req(vrev, allowAppendFollowers=["m0/b3"], **(extra_req or {}))
        return cli("solve-preview", vbook, save_json(vd / "req.json", req_dict), error=expect_error)

    base_3_bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("upperArm", "upperArm", (-1.0, 12.0, 0.0), 0, 0, 0x001A, b""),
        ("hand", "hand", (-1.0, 9.0, 0.0), 1, 0, 0x001A, b""),
    ]

    # Follower coupled into IK chain (b3 is IK link, b4 is IK target, b5 is IK controller)
    run_coupling_variant(
        "ik",
        base_3_bones + [
            ("follower", "follower", (1.5, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 1, 0.5)),
            ("ikTarget", "ikTarget", (1.5, 10.0, 0.0), 3, 0, 0x001A, b""),
            ("ikCtrl", "ikCtrl", (1.5, 10.0, 0.0), 0, 1, 0x003E, struct.pack("<bifibB", 4, 16, 1.0, 1, 3, 0)),
        ],
    )

    # Follower with DeformAfterPhysics (0x1000)
    run_coupling_variant(
        "after_physics",
        base_3_bones + [
            ("follower", "follower", (1.5, 12.0, 0.0), 0, 0, 0x111A, struct.pack("<bf", 1, 0.5)),
        ],
    )

    # Follower with DeformOuterParent (0x2000)
    run_coupling_variant(
        "deform_op",
        base_3_bones + [
            ("follower", "follower", (1.5, 12.0, 0.0), 0, 0, 0x211A, struct.pack("<bfi", 1, 0.5, 0)),
        ],
    )

    # Follower with active outside-parent in solve window
    run_coupling_variant(
        "active_op",
        base_3_bones + [
            ("follower", "follower", (1.5, 12.0, 0.0), 0, 0, 0x011E, struct.pack("<bf", 1, 0.5)),
        ],
        state_keys=[dict(frame=1, outsideParents={"follower": dict(model=1, bone=0)})],
        expect_error="unsupported outside parents or physics",
    )

    # Follower targeted by active bone morph in solve window (and control: inactive 0-weight succeeds!)
    bone_morph = [("fol_bone_morph", "fol_bone_morph", 4, 2, [(3, 0.15, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0)])]
    run_coupling_variant(
        "active_bone_morph",
        base_3_bones + [
            ("follower", "follower", (1.5, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 1, 0.5)),
        ],
        morphs_v=bone_morph,
        morph_keys=[dict(morph="fol_bone_morph", frame=f, weight=0.5) for f in (2, 3, 4, 5, 6)],
    )
    ok_zero_bm = run_coupling_variant(
        "inactive_bone_morph",
        base_3_bones + [
            ("follower", "follower", (1.5, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 1, 0.5)),
        ],
        morphs_v=bone_morph,
        expect_error=None,
    )
    assert ok_zero_bm["audit"]["peakError"] < 0.1

    # Follower targeted by Protect
    run_coupling_variant(
        "protect",
        base_3_bones + [
            ("follower", "follower", (1.5, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 1, 0.5)),
        ],
        extra_req=dict(
            protect=[
                dict(
                    source="m0/b3",
                    point=[0.0, 0.0, 0.0],
                    axis=[0.0, 0.0, 1.0],
                    targetBone="m1/b0",
                    targetPoint=[0.0, 0.0, 0.0],
                    tolerance=1.0,
                )
            ]
        ),
    )

    # Follower feeding back into evalClosure (b4 is parent of solved b1 and appends from b3!)
    run_coupling_variant(
        "feedback_closure",
        [
            ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
            ("upperArm", "upperArm", (-1.0, 12.0, 0.0), 4, 0, 0x001A, b""),
            ("hand", "hand", (-1.0, 9.0, 0.0), 1, 0, 0x001A, b""),
            ("follower", "follower", (1.5, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 1, 0.5)),
            ("feedbackParent", "feedbackParent", (-1.0, 12.0, 0.0), 0, 0, 0x011A, struct.pack("<bf", 3, 0.5)),
        ],
    )
    passed("Suite 2d: authorized followers still reject IK, DeformAfterPhysics, DeformOuterParent, active OP, active bone morph, Protect & evalClosure feedback")


# =====================================================================
# SUITE 3: MorphSafety Upgrades (Mixed Iris Island, EYE_WIDEN_RISK/[WIDEN], crossfadeTransitions)
# =====================================================================
def build_m10_safety_character():
    """Synthetic anime character PMX where PmxCharacterParts properly separates:
      - Material 0: 顔 (Face) — head box + upper/lower eyelid strips (weighted to 頭)
      - Material 1: 目 (Eye)  — iris disks + disconnected rim quads (weighted to 左目/右目 -> CharacterMaterialPart.Eye)
      - Material 2: 白目 (EyeWhite) — sclera strips (weighted to 頭, moved by blink -> CharacterMaterialPart.EyeWhite)
      - Material 3: まつげ (Eyelash) — lash strips (weighted to 頭 -> CharacterMaterialPart.BrowOrLash)
      - Material 4: 口 (Mouth) — 16-vertex lip strip
      - Material 5: 服 (Body)  — body box below head
    """
    verts = []
    faces = []
    materials = []

    def add_part(v_list, f_list):
        base = len(verts)
        verts.extend(v_list)
        f_start = len(faces)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return list(range(base, base + len(v_list))), list(range(f_start, len(faces)))

    # Material 0: 顔 (Face)
    m0_start = len(faces)
    hv, hf = box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.8, 0.8, bone_idx=1)
    add_part(hv, hf)
    el_up_v, el_up_f = strip_front([0.30, 0.55, 0.80], 14.70, 14.84, -0.82, bone_idx=1)
    eyelid_L_up, _ = add_part(el_up_v, el_up_f)
    el_lo_v, el_lo_f = strip_front([0.30, 0.55, 0.80], 14.26, 14.40, -0.82, bone_idx=1)
    eyelid_L_lo, _ = add_part(el_lo_v, el_lo_f)
    er_up_v, er_up_f = strip_front([-0.80, -0.55, -0.30], 14.70, 14.84, -0.82, bone_idx=1)
    eyelid_R_up, _ = add_part(er_up_v, er_up_f)
    er_lo_v, er_lo_f = strip_front([-0.80, -0.55, -0.30], 14.26, 14.40, -0.82, bone_idx=1)
    eyelid_R_lo, _ = add_part(er_lo_v, er_lo_f)
    materials.append(("顔", "Face", (0.96, 0.80, 0.68), 1.0, 0x0D, 0, (len(faces) - m0_start) * 3))

    # Material 1: 目 (Eye) — iris disks weighted to 左目(2)/右目(3) + disconnected rim quads on same material
    m1_start = len(faces)
    eye_l_center = (0.55, 14.55, -0.85)
    eye_r_center = (-0.55, 14.55, -0.85)
    il_v, il_f = disk_front(*eye_l_center, 0.14, 8, bone_idx=2)
    iris_L, _ = add_part(il_v, il_f)
    ir_v, ir_f = disk_front(*eye_r_center, 0.14, 8, bone_idx=3)
    iris_R, _ = add_part(ir_v, ir_f)
    rim_lv, rim_lf = quad_front(0.36, 0.74, 14.68, 14.78, -0.85, bone_idx=2)
    eye_rim_L, _ = add_part(rim_lv, rim_lf)
    rim_rv, rim_rf = quad_front(-0.74, -0.36, 14.68, 14.78, -0.85, bone_idx=3)
    eye_rim_R, _ = add_part(rim_rv, rim_rf)
    materials.append(("目", "Eye", (0.15, 0.35, 0.78), 1.0, 0x0D, 0, (len(faces) - m1_start) * 3))

    # Material 2: 白目 (EyeWhite) — sclera strips (half-height = 0.12 around y=14.55), weighted to 頭(1)
    m2_start = len(faces)
    sl_v, sl_f = strip_front([0.35, 0.48, 0.62, 0.75], 14.43, 14.67, -0.835, bone_idx=1)
    sclera_L, _ = add_part(sl_v, sl_f)
    sr_v, sr_f = strip_front([-0.75, -0.62, -0.48, -0.35], 14.43, 14.67, -0.835, bone_idx=1)
    sclera_R, _ = add_part(sr_v, sr_f)
    materials.append(("白目", "EyeWhite", (0.98, 0.98, 0.98), 1.0, 0x0D, 0, (len(faces) - m2_start) * 3))

    # Material 3: まつげ (Eyelash) — weighted to 頭(1)
    m3_start = len(faces)
    ll_v, ll_f = strip_front([0.30, 0.55, 0.80], 14.74, 14.82, -0.855, bone_idx=1)
    lash_L, _ = add_part(ll_v, ll_f)
    lr_v, lr_f = strip_front([-0.80, -0.55, -0.30], 14.74, 14.82, -0.855, bone_idx=1)
    lash_R, _ = add_part(lr_v, lr_f)
    materials.append(("まつげ", "Eyelash", (0.12, 0.08, 0.08), 1.0, 0x0D, 0, (len(faces) - m3_start) * 3))

    # Material 4: 口 (Mouth) — 16-vertex lip strip
    m4_start = len(faces)
    lip_xs = [-0.45, -0.32, -0.18, -0.06, 0.06, 0.18, 0.32, 0.45]
    mv, mf = strip_front(lip_xs, 13.60, 13.80, -0.82, bone_idx=1)
    mouth_verts, mouth_faces = add_part(mv, mf)
    materials.append(("口", "Mouth", (0.78, 0.28, 0.30), 1.0, 0x0D, 0, (len(faces) - m4_start) * 3))

    # Material 5: 服 (Body)
    m5_start = len(faces)
    bv, bf = box_geometry_uv(-1.5, 1.5, 0.0, 9.5, -1.0, 1.0, bone_idx=0)
    add_part(bv, bf)
    materials.append(("服", "Body", (0.25, 0.38, 0.58), 1.0, 0x0D, 0, (len(faces) - m5_start) * 3))

    bones = [
        ("全ての親", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
        ("左目", "Eye_L", eye_l_center, 1, 0, 0x001A, b""),
        ("右目", "Eye_R", eye_r_center, 1, 0, 0x001A, b""),
    ]

    mouth_lo = mouth_verts[:8]
    mouth_up = mouth_verts[8:]
    sclera_lo = sclera_L[:4] + sclera_R[:4]
    sclera_up = sclera_L[4:] + sclera_R[4:]
    eyelid_up = eyelid_L_up + eyelid_R_up + lash_L + lash_R
    eyelid_lo = eyelid_L_lo + eyelid_R_lo

    # f0, f1, f2: 3 mouth_primary morphs for crossfade & overlap testing
    mouth_A = [(v, 0.0, -0.25, 0.0) for v in mouth_lo] + [(v, 0.0, 0.08, 0.0) for v in mouth_up]
    mouth_I = (
        [(v, 0.04 if verts[v][0] > 0 else -0.04, -0.18, 0.0) for v in mouth_lo]
        + [(v, 0.04 if verts[v][0] > 0 else -0.04, 0.06, 0.0) for v in mouth_up]
    )
    mouth_U = (
        [(v, -0.04 if verts[v][0] > 0 else 0.04, -0.20, 0.0) for v in mouth_lo]
        + [(v, -0.04 if verts[v][0] > 0 else 0.04, 0.07, 0.0) for v in mouth_up]
    )

    # f3: まばたき (blink) — closes eyelids & compresses sclera (ratioY = 0.50); triggers EyeWhite part classification, 0 risks!
    blink_off = (
        [(v, 0.0, -0.24, 0.0) for v in eyelid_up]
        + [(v, 0.0, 0.04, 0.0) for v in eyelid_lo]
        + [(v, 0.0, -0.10, 0.0) for v in sclera_up]
        + [(v, 0.0, 0.02, 0.0) for v in sclera_lo]
    )

    # f4: mixed_pupil_shrink — iris radial shrink (-40%) + rigid translation + disconnected same-mat rim + surrounding eyelids
    cx_l, cy_l, _ = eye_l_center
    cx_r, cy_r, _ = eye_r_center
    mixed_pupil = []
    for v in iris_L:
        px, py = verts[v][0], verts[v][1]
        mixed_pupil.append((v, -0.40 * (px - cx_l) + 0.01, -0.40 * (py - cy_l) - 0.045, 0.0))
    for v in iris_R:
        px, py = verts[v][0], verts[v][1]
        mixed_pupil.append((v, -0.40 * (px - cx_r) - 0.01, -0.40 * (py - cy_r) - 0.045, 0.0))
    for v in eye_rim_L + eye_rim_R:
        mixed_pupil.append((v, 0.0, 0.08, 0.0))
    for v in eyelid_up:
        mixed_pupil.append((v, 0.0, 0.04, 0.0))
    for v in eyelid_lo:
        mixed_pupil.append((v, 0.0, -0.02, 0.0))

    # f5: wide_eye_with_lid — 0 iris movement, sclera ratioY = 0.132/0.12 = 1.10 (>=1.068, <1.12) + eyelid widening -> EYE_WIDEN_RISK
    wide_with_lid = (
        [(v, 0.0, 0.012, 0.0) for v in sclera_up]
        + [(v, 0.0, -0.012, 0.0) for v in sclera_lo]
        + [(v, 0.0, 0.06, 0.0) for v in eyelid_up]
        + [(v, 0.0, -0.04, 0.0) for v in eyelid_lo]
    )

    # f6: wide_eye_standalone — 0 iris movement, 0 eyelid movement, sclera ratioY = 0.148/0.12 = 1.233 (>=1.12) -> EYE_WIDEN_RISK
    wide_standalone = (
        [(v, 0.0, 0.028, 0.0) for v in sclera_up]
        + [(v, 0.0, -0.028, 0.0) for v in sclera_lo]
    )

    # f7: subtle_sclera_shift — negative control (ratioY = 1.017 < 1.068, 0 eyelid movement -> NO risk)
    subtle_sclera = (
        [(v, 0.0, 0.002, 0.0) for v in sclera_up]
        + [(v, 0.0, -0.002, 0.0) for v in sclera_lo]
    )

    # f8: PMX 2.1 Flip snapping slot 0 = まばたき (f3) -> slot 1 = mouth_A (f0) @ 1.0
    flip_blink_to_mouth = [(3, 1.0), (0, 1.0)]
    # f9: empty no-op morph for sub-threshold Flip slot 1
    # f10: PMX 2.1 Flip [mouth_A@1.0, まばたき@1.0] (at raw 0.03 -> slot 0 = mouth_A@1.0)
    # f11: PMX 2.1 Flip [mixed_pupil_shrink@1.0, noop_morph@1.0] (at raw 0.03 -> slot 0 = pupil_shrink@1.0)
    # f12: boosted Group(mouth_A, 2.0) (at raw 0.04 -> effective 0.08 >= 0.05)
    # f13: clean Group(mouth_A, 1.0) (crossfade against mouth_I exercises Group path in TryEvaluateClusterContribution)
    morphs = [
        ("mouth_A", "mouth_A", 3, 1, mouth_A),
        ("mouth_I", "mouth_I", 3, 1, mouth_I),
        ("mouth_U", "mouth_U", 3, 1, mouth_U),
        ("まばたき", "blink", 2, 1, blink_off),
        ("mixed_pupil_shrink", "mixed_pupil_shrink", 2, 1, mixed_pupil),
        ("wide_eye_with_lid", "wide_eye_with_lid", 2, 1, wide_with_lid),
        ("wide_eye_standalone", "wide_eye_standalone", 2, 1, wide_standalone),
        ("subtle_sclera_shift", "subtle_sclera_shift", 2, 1, subtle_sclera),
        ("flip_blink_to_mouthA", "flip_blink_to_mouthA", 4, 9, flip_blink_to_mouth),
        ("noop_morph", "noop_morph", 4, 1, []),
        ("flip_mouthA_blink", "flip_mouthA_blink", 4, 9, [(0, 1.0), (3, 1.0)]),
        ("flip_pupil_noop", "flip_pupil_noop", 4, 9, [(4, 1.0), (9, 1.0)]),
        ("grp_boosted_mouthA", "grp_boosted_mouthA", 4, 0, [(0, 2.0)]),
        ("grp_clean_mouthA", "grp_clean_mouthA", 4, 0, [(0, 1.0)]),
    ]
    pmx_bytes = build_pmx(
        name="M10SafetyRig",
        english_name="M10SafetyRig",
        version=2.1,
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=morphs,
    )
    return pmx_bytes, dict(mouth_faces=mouth_faces)


def build_asymmetric_rigid_iris_pmx() -> bytes:
    """Synthetic PMX with asymmetrically tessellated iris islands (12 vertices clustered in one
    quadrant + 2 opposite vertices) undergoing pure rigid translation (-0.15, -0.15, 0.0).
    Must NOT false-trigger PUPIL_SCALE_RISK."""
    verts, faces, materials = [], [], []

    def add_part(v_list, f_list):
        base = len(verts)
        verts.extend(v_list)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return list(range(base, base + len(v_list)))

    m0_start = len(faces)
    add_part(*box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.8, 0.8, bone_idx=1))
    materials.append(("顔", "Face", (0.96, 0.80, 0.68), 1.0, 0x0D, 0, (len(faces) - m0_start) * 3))

    def asym_fan(cx: float, cy: float, z: float, r: float, bone_idx: int):
        # 12 clustered angles in [5..70 deg] + 2 opposite angles [210, 240 deg] around center vertex 0.
        angles_deg = [5.0 + 65.0 * k / 11.0 for k in range(12)] + [210.0, 240.0]
        fv = [(cx, cy, z, 0.0, 0.0, -1.0, 0.5, 0.5, bone_idx)]
        for deg in angles_deg:
            rad = math.radians(deg)
            fv.append((cx + r * math.cos(rad), cy + r * math.sin(rad), z, 0.0, 0.0, -1.0, 0.5, 0.5, bone_idx))
        n = len(angles_deg)
        ff = [(0, 1 + ((k + 1) % n), 1 + k) for k in range(n)]
        return fv, ff

    m1_start = len(faces)
    c_l = (0.55, 14.55, -0.85)
    c_r = (-0.55, 14.55, -0.85)
    iris_L = add_part(*asym_fan(*c_l, 0.14, bone_idx=2))
    iris_R = add_part(*asym_fan(*c_r, 0.14, bone_idx=3))
    materials.append(("目", "Eye", (0.15, 0.35, 0.78), 1.0, 0x0D, 0, (len(faces) - m1_start) * 3))

    bones = [
        ("全ての親", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
        ("左目", "Eye_L", c_l, 1, 0, 0x001A, b""),
        ("右目", "Eye_R", c_r, 1, 0, 0x001A, b""),
    ]

    rigid_off = [(v, -0.15, -0.15, 0.0) for v in iris_L + iris_R]
    return build_pmx(
        name="AsymRigidIrisRig",
        english_name="AsymRigidIrisRig",
        version=2.0,
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=[("asym_rigid_shift", "asym_rigid_shift", 2, 1, rigid_off)],
    )


def build_shared_eye_mat_pmx() -> bytes:
    """Synthetic PMX with NO eye bones and a single shared '目' material containing iris disks +
    disconnected eyelid/highlight quads, testing demeaned connected-island radial pupil detection."""
    verts, faces, materials = [], [], []

    def add_part(v_list, f_list):
        base = len(verts)
        verts.extend(v_list)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return list(range(base, base + len(v_list)))

    m0_start = len(faces)
    hv, hf = box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.8, 0.8, bone_idx=1)
    add_part(hv, hf)
    materials.append(("顔", "Face", (0.96, 0.80, 0.68), 1.0, 0x0D, 0, (len(faces) - m0_start) * 3))

    m1_start = len(faces)
    c_l = (0.55, 14.55, -0.84)
    c_r = (-0.55, 14.55, -0.84)
    iris_L = add_part(*disk_front(*c_l, 0.16, 8, bone_idx=1))
    iris_R = add_part(*disk_front(*c_r, 0.16, 8, bone_idx=1))
    lid_L = add_part(*quad_front(0.32, 0.78, 14.72, 14.84, -0.84, bone_idx=1))
    lid_R = add_part(*quad_front(-0.78, -0.32, 14.72, 14.84, -0.84, bone_idx=1))
    materials.append(("目", "Eye", (0.20, 0.40, 0.80), 1.0, 0x0D, 0, (len(faces) - m1_start) * 3))

    bones = [
        ("全ての親", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
    ]

    mixed_off = []
    for v in iris_L:
        px, py = verts[v][0], verts[v][1]
        mixed_off.append((v, -0.42 * (px - c_l[0]) + 0.015, -0.42 * (py - c_l[1]) - 0.05, 0.0))
    for v in iris_R:
        px, py = verts[v][0], verts[v][1]
        mixed_off.append((v, -0.42 * (px - c_r[0]) - 0.015, -0.42 * (py - c_r[1]) - 0.05, 0.0))
    for v in lid_L + lid_R:
        mixed_off.append((v, 0.0, -0.12, 0.0))

    return build_pmx(
        name="SharedEyeMatRig",
        english_name="SharedEyeMatRig",
        version=2.0,
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=[("shared_mixed_pupil", "shared_mixed_pupil", 2, 1, mixed_off)],
    )


def suite_3_morph_safety_upgrades() -> tuple[Path, Path, Path]:
    d = out / "s3_morph_safety_m10"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    pmx_bytes, parts = build_m10_safety_character()
    pmx_path = d / "m10_safety_rig.pmx"
    pmx_path.write_bytes(pmx_bytes)
    pmx_sha = sha256_bytes(pmx_bytes)

    # 3a. render-morph-sheet on m10_safety_rig.pmx & shared_eye_mat_rig.pmx + [WIDEN] badge & morph-sheet.json check
    sheet_dir = d / "sheet_m10"
    res_sheet = cli("render-morph-sheet", pmx_path, save_json(d / "req_sheet.json", dict(tileSize=128, maxCols=8)), sheet_dir)
    assert res_sheet["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res_sheet
    assert res_sheet["modernV2"] is (not EXPECT_CPU), res_sheet
    assert res_sheet["physicsBackend"] == "off", res_sheet
    assert res_sheet["manifest"]["file"] == "morph-sheet.json", res_sheet["manifest"]
    assert (sheet_dir / "morph-sheet.json").is_file()
    assert not (sheet_dir / "manifest.json").exists(), "morph sheet index must be morph-sheet.json, never manifest.json"

    sheet_doc = json.loads((sheet_dir / "morph-sheet.json").read_text(encoding="utf-8"))
    by_name = {m["name"]: m for m in sheet_doc["catalog"]}
    assert "PUPIL_SCALE_RISK" in by_name["mixed_pupil_shrink"]["riskFlags"], by_name["mixed_pupil_shrink"]
    assert "EYE_WIDEN_RISK" not in by_name["mixed_pupil_shrink"]["riskFlags"], by_name["mixed_pupil_shrink"]
    assert by_name["wide_eye_with_lid"]["riskFlags"] == ["EYE_WIDEN_RISK"], by_name["wide_eye_with_lid"]
    assert by_name["wide_eye_standalone"]["riskFlags"] == ["EYE_WIDEN_RISK"], by_name["wide_eye_standalone"]
    assert by_name["まばたき"]["riskFlags"] == [], by_name["まばたき"]
    assert by_name["subtle_sclera_shift"]["riskFlags"] == [], by_name["subtle_sclera_shift"]

    assert res_sheet["riskCounts"].get("PUPIL_SCALE_RISK") == 2, res_sheet["riskCounts"]
    assert res_sheet["riskCounts"].get("EYE_WIDEN_RISK") == 2, res_sheet["riskCounts"]

    # Decode sheet-01.png and verify amber-orange [WIDEN] badge pixels on wide-eye tiles only
    page1 = res_sheet["pages"][0]
    _, _, rows = assert_png_valid(
        sheet_dir / page1["file"],
        expected_size=(page1["width"], page1["height"]),
        expected_sha256=page1["sha256"],
    )
    tiles_by_name = {t["name"]: t for t in sheet_doc["tiles"]}
    for t in sheet_doc["tiles"]:
        assert_tile_label_strip_non_blank(rows, tile_x=t["x"], tile_y=t["y"], tile_size=128, label_desc=t["name"])
    for widen_name in ("wide_eye_with_lid", "wide_eye_standalone"):
        tw = tiles_by_name[widen_name]
        amber_px = count_amber_badge_pixels(rows, tile_x=tw["x"], tile_y=tw["y"], tile_size=128)
        assert amber_px >= 25, (widen_name, "expected visible amber-orange [WIDEN] badge pixels", amber_px)
    for clean_name in ("まばたき", "subtle_sclera_shift", "mouth_A"):
        tc = tiles_by_name[clean_name]
        amber_px = count_amber_badge_pixels(rows, tile_x=tc["x"], tile_y=tc["y"], tile_size=128)
        assert amber_px == 0, (clean_name, "unexpected amber badge pixels on clean tile", amber_px)

    # Secondary PMX: single shared Eye material (no eye bones) + disconnected lid + slight rigid translation
    shared_pmx = d / "shared_eye_mat_rig.pmx"
    shared_pmx.write_bytes(build_shared_eye_mat_pmx())
    shared_sheet_dir = d / "sheet_shared_eye"
    cli("render-morph-sheet", shared_pmx, save_json(d / "req_shared_sheet.json", dict(tileSize=128)), shared_sheet_dir)
    shared_doc = json.loads((shared_sheet_dir / "morph-sheet.json").read_text(encoding="utf-8"))
    shared_entry = next(m for m in shared_doc["catalog"] if m["name"] == "shared_mixed_pupil")
    assert "PUPIL_SCALE_RISK" in shared_entry["riskFlags"], shared_entry

    # Challenger #5: asymmetrically tessellated iris with pure rigid translation (-0.15, -0.15, 0) MUST NOT trigger PUPIL_SCALE_RISK
    asym_pmx = d / "asym_iris_rigid.pmx"
    asym_pmx.write_bytes(build_asymmetric_rigid_iris_pmx())
    asym_sheet_dir = d / "sheet_asym_rigid"
    cli("render-morph-sheet", asym_pmx, save_json(d / "req_asym_sheet.json", dict(tileSize=128)), asym_sheet_dir)
    asym_doc = json.loads((asym_sheet_dir / "morph-sheet.json").read_text(encoding="utf-8"))
    asym_entry = next(m for m in asym_doc["catalog"] if m["name"] == "asym_rigid_shift")
    assert "PUPIL_SCALE_RISK" not in asym_entry["riskFlags"], asym_entry
    assert "EYE_WIDEN_RISK" not in asym_entry["riskFlags"], asym_entry
    passed("Suite 3a: mixed iris island PUPIL_SCALE_RISK, asymmetric rigid-shift negative, EYE_WIDEN_RISK (with-lid & standalone), [WIDEN] badge & morph-sheet.json")

    # 3b. Timeline observe.morphSafety: clean crossfadeTransitions vs warning overlaps + EYE_WIDEN_CAUTION
    # Explicit per-frame schedule with zero guards around every isolated test window.
    morph_frames: dict[int, dict[int, float]] = {i: {} for i in range(14)}

    def set_window(tracks_by_frame: dict[int, dict[int, float]]):
        all_f = sorted(tracks_by_frame)
        lo, hi = all_f[0], all_f[-1]
        involved = {m for fdict in tracks_by_frame.values() for m in fdict}
        for m in involved:
            morph_frames[m].setdefault(lo - 1, 0.0)
            morph_frames[m].setdefault(hi + 1, 0.0)
        for f, fdict in tracks_by_frame.items():
            for m in involved:
                morph_frames[m][f] = fdict.get(m, 0.0)

    # Window A [10, 13): clean 3-frame opposite monotonic crossfade (mouth_A -> mouth_I)
    set_window({
        9: {0: 1.0, 1: 0.0},
        10: {0: 0.75, 1: 0.25},
        11: {0: 0.50, 1: 0.50},
        12: {0: 0.25, 1: 0.75},
        13: {0: 0.0, 1: 1.0},
    })
    # Window B [20, 21): clean 1-frame crossfade boundary
    set_window({
        19: {0: 1.0, 1: 0.0},
        20: {0: 0.50, 1: 0.50},
        21: {0: 0.0, 1: 1.0},
    })
    # Window C [30, 36): clean 6-frame crossfade boundary
    win_c = {29: {0: 1.0, 1: 0.0}, 36: {0: 0.0, 1: 1.0}}
    for k in range(6):
        win_c[30 + k] = {0: (6 - k) / 7.0, 1: (k + 1) / 7.0}
    set_window(win_c)
    # Window D [45, 48): held simultaneous flat overlap (0.5 + 0.5) -> warning!
    set_window({
        45: {0: 0.5, 1: 0.5},
        46: {0: 0.5, 1: 0.5},
        47: {0: 0.5, 1: 0.5},
    })
    # Window E [55, 62): 7-frame crossfade (> 6 frames) -> warning!
    win_e = {54: {0: 1.0, 1: 0.0}, 62: {0: 0.0, 1: 1.0}}
    for k in range(7):
        win_e[55 + k] = {0: (7 - k) / 8.0, 1: (k + 1) / 8.0}
    set_window(win_e)
    # Window F [70, 73): overstacked 3-frame transition (peak 1.40 > 1.05) -> warning + MORPH_OVERSTACK!
    set_window({
        69: {0: 1.0, 1: 0.0},
        70: {0: 0.85, 1: 0.35},
        71: {0: 0.70, 1: 0.70},
        72: {0: 0.35, 1: 0.85},
        73: {0: 0.0, 1: 1.0},
    })
    # Window G [80, 82): 3-track simultaneous overlap (0.3+0.3+0.3 = 0.9 <= 1.05) -> warning!
    set_window({
        80: {0: 0.3, 1: 0.3, 2: 0.3},
        81: {0: 0.3, 1: 0.3, 2: 0.3},
    })
    # Window H [90, 93): mixed_pupil_shrink -> PUPIL_SCALE_CAUTION only
    set_window({f: {4: 0.7} for f in (90, 91, 92)})
    # Window I [98, 101): wide_eye_with_lid -> EYE_WIDEN_CAUTION only
    set_window({f: {5: 0.8} for f in (98, 99, 100)})
    # Window J [106, 109): wide_eye_standalone -> EYE_WIDEN_CAUTION only
    set_window({f: {6: 0.8} for f in (106, 107, 108)})
    # Window K [114, 117): まばたき (blink) -> 0 cautions
    set_window({f: {3: 0.9} for f in (114, 115, 116)})
    # Window L [122, 125): subtle_sclera_shift -> 0 cautions
    set_window({f: {7: 1.0} for f in (122, 123, 124)})
    # Window M [130, 134): flat held plateau (1.0, 0.0) -> (0.5, 0.5)^4 -> (0.0, 1.0) -> MUST stay warning!
    set_window({
        129: {0: 1.0, 1: 0.0},
        130: {0: 0.5, 1: 0.5},
        131: {0: 0.5, 1: 0.5},
        132: {0: 0.5, 1: 0.5},
        133: {0: 0.5, 1: 0.5},
        134: {0: 0.0, 1: 1.0},
    })
    # Window N [140, 144): flat held plateau (0.5, 0.0) -> (0.5, 0.5)^4 -> (0.0, 0.5) -> MUST stay warning!
    set_window({
        139: {0: 0.5, 1: 0.0},
        140: {0: 0.5, 1: 0.5},
        141: {0: 0.5, 1: 0.5},
        142: {0: 0.5, 1: 0.5},
        143: {0: 0.5, 1: 0.5},
        144: {0: 0.0, 1: 0.5},
    })
    # Window O [150, 152): negative-weight overlap (-0.5 -> -0.35 -> -0.15 -> 0.0 vs 0.0 -> 0.15 -> 0.35 -> 0.5;
    # authored positive below, then patched to negative float32 in binary PMM) -> MUST stay warning!
    set_window({
        149: {0: 0.50, 1: 0.00},
        150: {0: 0.35, 1: 0.15},
        151: {0: 0.15, 1: 0.35},
        152: {0: 0.00, 1: 0.50},
    })
    # Window P [160, 163): PMX 2.1 Flip (f8: blink -> mouth_A@1.0) snapping into mouth_I (f1) -> MUST stay warning!
    set_window({
        159: {8: 0.25, 1: 1.00},
        160: {8: 0.70, 1: 0.25},
        161: {8: 0.80, 1: 0.15},
        162: {8: 0.90, 1: 0.08},
        163: {8: 1.00, 1: 0.00},
    })
    # Window Q [170, 173): sub-threshold raw Flip f10 ([mouth_A@1.0, blink@1.0] @ 0.03) + mouth_I (f1 @ 1.0) -> MUTUAL_EXCLUSION_CONFLICT warning!
    set_window({f: {10: 0.03, 1: 1.0} for f in (170, 171, 172)})
    # Window R [178, 181): sub-threshold raw Flip f11 ([pupil_shrink@1.0, noop@1.0] @ 0.03) -> PUPIL_SCALE_CAUTION!
    set_window({f: {11: 0.03} for f in (178, 179, 180)})
    # Window S [186, 189): boosted Group(mouth_A, 2.0) f12 @ raw 0.04 (effective 0.08 >= 0.05) + mouth_I (f1 @ 1.0) -> MUTUAL_EXCLUSION_CONFLICT warning!
    set_window({f: {12: 0.04, 1: 1.0} for f in (186, 187, 188)})
    # Window T [196, 199): clean 3-frame crossfade of Group(mouth_A, 1.0) f13 against mouth_I (f1) -> info + isCrossfade=true!
    set_window({
        195: {13: 1.00, 1: 0.00},
        196: {13: 0.75, 1: 0.25},
        197: {13: 0.50, 1: 0.50},
        198: {13: 0.25, 1: 0.75},
        199: {13: 0.00, 1: 1.00},
    })

    morph_keys = []
    for m_idx, fdict in morph_frames.items():
        for frame in sorted(fdict):
            if frame == 0:
                continue
            morph_keys.append(dict(morph=m_idx, frame=frame, weight=fdict[frame]))

    pmm_path = d / "m10_safety_timeline.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "rec_safety.json",
            dict(
                codepage=932,
                endFrame=215,
                seedEndFrameKeys=True,
                actors=[dict(path="m10_safety_rig.pmx", morphKeys=morph_keys)],
            ),
        ),
        pmm_path,
    )

    # Patch m0/f0 keyframes at frames 149..151 directly in binary PMM to negative float32 (-0.50, -0.35, -0.15)
    insp_m10 = cli("inspect", pmm_path, 932)["timing"]["tracks"]
    f0_keys = next(t["keys"] for t in insp_m10 if t["track"] == "m0/f0")
    pmm_raw = bytearray(pmm_path.read_bytes())
    neg_targets = {149: -0.50, 150: -0.35, 151: -0.15}
    patched_neg = []
    for k in f0_keys:
        if k["frame"] in neg_targets:
            w_off = k["offset"] + 16
            old_w = struct.unpack_from("<f", pmm_raw, w_off)[0]
            assert abs(old_w - abs(neg_targets[k["frame"]])) < 1e-5, (k, old_w)
            struct.pack_into("<f", pmm_raw, w_off, neg_targets[k["frame"]])
            patched_neg.append(k["frame"])
    assert sorted(patched_neg) == [149, 150, 151], patched_neg
    pmm_path.write_bytes(pmm_raw)

    all_tracks = ["m0/b0", *[f"m0/f{i}" for i in range(14)]]
    scope_path = save_json(d / "scope_safety.json", dict(actor=0, start=0, end=216, tracks=all_tracks, locks=[]))
    book_path = d / "m10_safety.ydlp"
    cli("import", pmm_path, 932, scope_path, book_path)
    rev = cli("info", book_path)["revision"]

    def run_obs(tag: str, start: int, end: int, detail: bool = False) -> dict:
        req_p = save_json(
            d / f"obs_{tag}.json",
            dict(
                actor=0,
                tracks=all_tracks,
                start=start,
                end=end,
                morphSafety=dict(activeThreshold=0.05, overstackLimit=1.05, detail=detail),
            ),
        )
        return cli("observe", book_path, req_p)

    # Clean crossfade-only window [8, 16): counts.mutualExclusion == 0, counts.crossfadeTransitions == 1, 0 warnings!
    obs_clean = run_obs("clean_xfade", 8, 16)
    ms_clean = obs_clean["morphSafety"]
    assert ms_clean["counts"]["mutualExclusion"] == 0, ms_clean["counts"]
    assert ms_clean["counts"]["crossfadeTransitions"] == 1, ms_clean["counts"]
    assert ms_clean["counts"]["overstack"] == 0, ms_clean["counts"]
    assert len(ms_clean["intervals"]) == 1, ms_clean["intervals"]
    iv_a = ms_clean["intervals"][0]
    assert iv_a["code"] == "MUTUAL_EXCLUSION_CONFLICT" and iv_a["severity"] == "info", iv_a
    assert iv_a.get("isCrossfade") is True and iv_a["start"] == 10 and iv_a["end"] == 13 and iv_a["frameCount"] == 3, iv_a

    # Critic #2: detail=true per-frame frames parity on BOTH clean crossfade AND held overlap!
    obs_clean_det = run_obs("clean_xfade_det", 8, 16, detail=True)
    ms_clean_det = obs_clean_det["morphSafety"]
    assert ms_clean_det["intervals"][0]["severity"] == "info"
    assert ms_clean_det["intervals"][0].get("isCrossfade") is True
    assert [fr["frame"] for fr in ms_clean_det["frames"]] == [10, 11, 12], ms_clean_det["frames"]
    for fr in ms_clean_det["frames"]:
        me_findings = [f for f in fr["findings"] if f["code"] == "MUTUAL_EXCLUSION_CONFLICT"]
        assert len(me_findings) == 1, fr
        assert me_findings[0]["severity"] == "info" and me_findings[0].get("isCrossfade") is True, fr

    obs_held_det = run_obs("held_overlap_det", 44, 49, detail=True)
    ms_held_det = obs_held_det["morphSafety"]
    assert [fr["frame"] for fr in ms_held_det["frames"]] == [45, 46, 47], ms_held_det["frames"]
    for fr in ms_held_det["frames"]:
        me_findings = [f for f in fr["findings"] if f["code"] == "MUTUAL_EXCLUSION_CONFLICT"]
        assert len(me_findings) == 1, fr
        assert me_findings[0]["severity"] == "warning" and "isCrossfade" not in me_findings[0], fr

    # Verify patched negative weight in Window O actually evaluates -0.35 at frame 150
    obs_neg_chk = run_obs("neg_weight_chk", 150, 152)
    f0_neg_trace = next(t for t in obs_neg_chk["observation"]["traces"] if t["track"] == "m0/f0")
    assert abs(f0_neg_trace["first"]["weight"] - (-0.35)) < 1e-5, f0_neg_trace

    # Full timeline [0, 210) check
    obs_full = run_obs("full", 0, 210)
    ms_full = obs_full["morphSafety"]
    counts = ms_full["counts"]
    assert counts["crossfadeTransitions"] == 4, counts
    assert counts["mutualExclusion"] == 10, counts
    assert counts["overstack"] >= 1, counts
    assert counts["pupilScale"] == 2, counts
    assert counts["eyeWiden"] == 2, counts

    def ivs_in(lo: int, hi: int) -> list[dict]:
        return [iv for iv in ms_full["intervals"] if iv["start"] >= lo and iv["end"] <= hi]

    # Clean crossfades A (3f), B (1f), C (6f), and T (Group(mouth_A, 1.0) vs mouth_I, 3f) -> info + isCrossfade=true
    for name_w, lo, hi, exp_len in [
        ("A_3f", 9, 14, 3),
        ("B_1f", 19, 22, 1),
        ("C_6f", 29, 37, 6),
        ("T_grp_3f", 195, 200, 3),
    ]:
        w = ivs_in(lo, hi)
        assert len(w) == 1, (name_w, w)
        assert w[0]["code"] == "MUTUAL_EXCLUSION_CONFLICT" and w[0]["severity"] == "info", (name_w, w[0])
        assert w[0].get("isCrossfade") is True and w[0]["frameCount"] == exp_len, (name_w, w[0])

    # Isolated clean Group crossfade window [194, 202): 0 warnings, 1 crossfadeTransition
    obs_grp_xfade = run_obs("grp_clean_xfade", 194, 202)
    ms_grp_xf = obs_grp_xfade["morphSafety"]
    assert ms_grp_xf["counts"]["mutualExclusion"] == 0 and ms_grp_xf["counts"]["crossfadeTransitions"] == 1, ms_grp_xf["counts"]
    assert len(ms_grp_xf["intervals"]) == 1 and ms_grp_xf["intervals"][0]["severity"] == "info" and ms_grp_xf["intervals"][0].get("isCrossfade") is True, ms_grp_xf["intervals"]

    # Non-crossfade overlaps D (flat), E (7f), G (3 tracks), M & N (flat plateaus), O (negative weights),
    # P (PMX 2.1 Flip), Q (sub-threshold Flip @ 0.03), S (boosted Group @ 0.04) -> warning + not isCrossfade
    for name_w, lo, hi in [
        ("D_flat", 44, 49),
        ("E_7f", 54, 63),
        ("G_3trk", 79, 83),
        ("M_plateau_10", 129, 135),
        ("N_plateau_05", 139, 145),
        ("O_neg_weight", 149, 153),
    ]:
        w = ivs_in(lo, hi)
        assert len(w) == 1, (name_w, w)
        assert w[0]["code"] == "MUTUAL_EXCLUSION_CONFLICT" and w[0]["severity"] == "warning", (name_w, w[0])
        assert "isCrossfade" not in w[0], (name_w, w[0])

    for name_w, lo, hi, exp_tracks in [
        ("P_flip_snap", 159, 164, ["m0/f1", "m0/f8"]),
        ("Q_flip_subthresh", 169, 174, ["m0/f1", "m0/f10"]),
        ("S_grp_boosted_subthresh", 185, 190, ["m0/f1", "m0/f12"]),
    ]:
        win_c = ivs_in(lo, hi)
        me_c = [iv for iv in win_c if iv["code"] == "MUTUAL_EXCLUSION_CONFLICT"]
        assert len(me_c) == 1 and me_c[0]["severity"] == "warning" and "isCrossfade" not in me_c[0], (name_w, win_c)
        assert me_c[0]["tracks"] == exp_tracks, (name_w, me_c[0])

    win_f = ivs_in(69, 74)
    f_me = [iv for iv in win_f if iv["code"] == "MUTUAL_EXCLUSION_CONFLICT"]
    f_os = [iv for iv in win_f if iv["code"] == "MORPH_OVERSTACK"]
    assert len(f_me) == 1 and f_me[0]["severity"] == "warning" and "isCrossfade" not in f_me[0], win_f
    assert len(f_os) == 1, win_f

    # Eye cautions: H (mixed_pupil) & R (sub-threshold Flip pupil @ 0.03) = PUPIL_SCALE_CAUTION;
    # I & J = EYE_WIDEN_CAUTION; K & L = empty
    win_h = ivs_in(89, 94)
    assert len(win_h) == 1 and win_h[0]["code"] == "PUPIL_SCALE_CAUTION" and win_h[0]["severity"] == "caution", win_h
    win_r = ivs_in(177, 182)
    assert len(win_r) == 1 and win_r[0]["code"] == "PUPIL_SCALE_CAUTION" and win_r[0]["severity"] == "caution" and win_r[0]["tracks"] == ["m0/f11"], win_r
    for name_w, lo, hi in [("I_wide_lid", 97, 102), ("J_wide_standalone", 105, 110)]:
        w = ivs_in(lo, hi)
        assert len(w) == 1 and w[0]["code"] == "EYE_WIDEN_CAUTION" and w[0]["severity"] == "caution", (name_w, w)
    assert ivs_in(113, 118) == [], ivs_in(113, 118)
    assert ivs_in(121, 126) == [], ivs_in(121, 126)
    passed("Suite 3b: observe.morphSafety crossfadeTransitions (leaf & Group + detail=true vs plateaus/7f/overstack/3-track/neg-weight/Flip/sub-threshold Flip+Group) & EYE_WIDEN_CAUTION")

    # 3c. blend static combination reports EYE_WIDEN_CAUTION & preserves 17-key --report-v1
    blend_req = save_json(
        d / "blend_widen.json",
        dict(
            revision=rev,
            actor=0,
            modelSha256=pmx_sha,
            start=0,
            end=1,
            weights=[
                dict(track="m0/f5", pmxIndex=5, weight=0.8),
                dict(track="m0/f0", pmxIndex=0, weight=0.4),
            ],
            faces=parts["mouth_faces"][:4],
            maxVertices=100000,
            maxPairs=5000,
        ),
    )
    blend_full = cli("blend", book_path, blend_req)
    bms = blend_full["morphSafety"]
    assert bms["counts"]["eyeWiden"] == 1 and bms["counts"]["pupilScale"] == 0, bms
    assert any(f["code"] == "EYE_WIDEN_CAUTION" and f["severity"] == "caution" for f in bms["findings"]), bms["findings"]

    blend_rep = report_cli("blend", book_path, blend_req, command="blend")
    assert len(blend_rep) == 17 and "morphSafety" not in blend_rep, blend_rep
    passed("Suite 3c: blend emits EYE_WIDEN_CAUTION (counts.eyeWiden=1) while keeping exact 17-key --report-v1")

    # 3d. render-morph-sheet --report-v1 + --pmx-map with canary morph/actor names reports EYE_WIDEN_RISK cleanly with zero leaks
    s3_vault = d / "SecretWidenVaultM10"
    s3_vault.mkdir()
    (s3_vault / "white.bmp").write_bytes(WHITE_BMP)
    s3_ext_pmx = s3_vault / "SecretWidenActorM10.pmx"
    s3_ext_pmx.write_bytes(pmx_bytes)
    s3_proj = d / "s3_ext_proj"
    s3_proj.mkdir()
    s3_ext_pmm = s3_proj / "widen_ext.pmm"
    s3_ext_map = d / "SecretWidenMapM10.json"
    s3_canaries = (
        b"SecretWidenVaultM10",
        b"SecretWidenActorM10",
        b"SecretWidenMapM10",
        b"wide_eye_with_lid",
        b"wide_eye_standalone",
        b"mixed_pupil_shrink",
    )
    cli(
        "init-pmm",
        save_json(s3_proj / "rec.json", dict(codepage=932, endFrame=5, actors=[dict(path=str(s3_ext_pmx))])),
        s3_ext_pmm,
        "--emit-pmx-map",
        s3_ext_map,
    )
    rep_sheet = report_cli(
        "--pmx-map",
        s3_ext_map,
        "render-morph-sheet",
        s3_ext_pmm,
        932,
        save_json(s3_proj / "req_widen_sheet.json", dict(actor=0, tileSize=128)),
        s3_proj / "widen_sheet_out",
        command="render-morph-sheet",
        canaries=s3_canaries,
    )
    assert rep_sheet["riskCounts"].get("EYE_WIDEN_RISK") == 2, rep_sheet["riskCounts"]
    assert rep_sheet["riskCounts"].get("PUPIL_SCALE_RISK") == 2, rep_sheet["riskCounts"]
    assert rep_sheet["manifest"]["file"] == "morph-sheet.json", rep_sheet["manifest"]
    assert "tiles" not in rep_sheet
    passed("Suite 3d: render-morph-sheet --report-v1 + --pmx-map reports EYE_WIDEN_RISK & PUPIL_SCALE_RISK with zero canary leaks")

    return pmx_path, pmm_path, book_path


# =====================================================================
# SUITE 4: Zero-Leak "unexpected property (allowed: ...)" JSON Diagnostics
# =====================================================================
def suite_4_allowed_property_json_diagnostics(pmx_path: Path):
    d = out / "s4_json_allowed_props"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    vault = d / "SecretVaultJsonM10"
    vault.mkdir()
    (vault / "white.bmp").write_bytes(WHITE_BMP)
    ext_rig = vault / "SecretActorJsonM10.pmx"
    ext_rig.write_bytes(make_box_pmx("SecretActorJsonM10", "root", -0.5, 0.5, 0.0, 2.0, -0.5, 0.5))

    proj_dir = d / "ext_proj"
    proj_dir.mkdir()
    ext_pmm = proj_dir / "scene.pmm"
    ext_map = d / "SecretMapJsonM10.json"
    cli(
        "init-pmm",
        save_json(proj_dir / "rec_ok.json", dict(codepage=932, endFrame=10, actors=[dict(path=str(ext_rig))])),
        ext_pmm,
        "--emit-pmx-map",
        ext_map,
    )
    ext_scope = save_json(proj_dir / "scope.json", dict(actor=0, start=0, end=11, tracks=["m0/b0"], locks=[]))
    ext_book = proj_dir / "scene.ydlp"

    path_canary_key = str(proj_dir.resolve() / "PrivateCanaryDir" / "Model.pmx")
    path_canaries_s4 = (b"SecretVaultJsonM10", b"SecretMapJsonM10", b"PrivateCanaryDir")
    canaries = (
        *path_canaries_s4,
        b"SecretActorJsonM10",
        b"SecretUnknownRootM10",
        b"SecretUnknownGoalM10",
        b"SecretUnknownJointM10",
        b"SecretUnknownMsM10",
        b"SecretUnknownSheetM10",
        b"SecretUnknownCamM10",
        b"SecretUnknownFramesM10",
    )

    cli("--pmx-map", ext_map, "import", ext_pmm, 932, ext_scope, ext_book, canaries=path_canaries_s4)
    ext_rev = cli("--pmx-map", ext_map, "info", ext_book, canaries=path_canaries_s4)["revision"]

    valid_goal = dict(source="m0/b0", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, 1.0], targetWorld=[0.0, 0.0, 10.0])
    valid_joint = dict(track="m0/b0", pmxIndex=0, axis="Y", min=-45, max=45)
    valid_solve = dict(
        revision=ext_rev,
        actor=0,
        start=2,
        end=5,
        mode="gaze",
        goal=valid_goal,
        joints=[valid_joint],
        iterations=16,
        maxError=0.1,
        maxStep=60,
        maxAcceleration=120,
    )

    # 4a. External --pmx-map solve-preview: root, path-like root key, nested $.goal, nested $.joints[0]
    req_root_bad = save_json(proj_dir / "solve_bad_root.json", dict(valid_solve, SecretUnknownRootM10=1))
    err_root = cli("--pmx-map", ext_map, "solve-preview", ext_book, req_root_bad, error="unexpected property", canaries=canaries)
    assert_unexpected_property_allowed(
        err_root["error"],
        expected_prefix="invalid project or request JSON: unexpected property (allowed: ",
        expected_keys=("actor", "goal", "joints", "mode"),
    )

    req_path_key = save_json(proj_dir / "solve_bad_pathkey.json", {**valid_solve, path_canary_key: True})
    err_path_key = cli("--pmx-map", ext_map, "solve-preview", ext_book, req_path_key, error="unexpected property", canaries=canaries)
    assert_unexpected_property_allowed(
        err_path_key["error"],
        expected_prefix="invalid project or request JSON: unexpected property (allowed: ",
        expected_keys=("actor", "goal", "joints"),
    )

    req_goal_bad = save_json(
        proj_dir / "solve_bad_goal.json",
        dict(valid_solve, goal=dict(valid_goal, SecretUnknownGoalM10=42)),
    )
    err_goal = cli("--pmx-map", ext_map, "solve-preview", ext_book, req_goal_bad, error="unexpected property at $.goal", canaries=canaries)
    assert_unexpected_property_allowed(
        err_goal["error"],
        expected_prefix="invalid project or request JSON: unexpected property at $.goal (allowed: ",
        expected_keys=("source", "point", "axis"),
    )

    req_joint_bad = save_json(
        proj_dir / "solve_bad_joint.json",
        dict(valid_solve, joints=[dict(valid_joint, SecretUnknownJointM10="x")]),
    )
    err_joint = cli("--pmx-map", ext_map, "solve-preview", ext_book, req_joint_bad, error="unexpected property at $.joints[0]", canaries=canaries)
    assert_unexpected_property_allowed(
        err_joint["error"],
        expected_prefix="invalid project or request JSON: unexpected property at $.joints[0] (allowed: ",
        expected_keys=("track", "pmxIndex", "axis", "min", "max"),
    )

    # 4b. External --pmx-map observe: nested $.morphSafety
    req_ms_bad = save_json(
        proj_dir / "obs_bad_ms.json",
        dict(actor=0, tracks=["m0/b0"], start=0, end=5, morphSafety=dict(SecretUnknownMsM10=True)),
    )
    err_ms = cli("--pmx-map", ext_map, "observe", ext_book, req_ms_bad, error="unexpected property at $.morphSafety", canaries=canaries)
    assert_unexpected_property_allowed(
        err_ms["error"],
        expected_prefix="invalid project or request JSON: unexpected property at $.morphSafety (allowed: ",
        expected_keys=("activeThreshold", "overstackLimit", "detail", "includeOtherPanel"),
    )

    # 4c. Standalone render-morph-sheet, init-pmm (root + $.camera), render-frames (atomic refusal)
    req_sheet_bad = save_json(d / "sheet_bad.json", dict(tileSize=128, SecretUnknownSheetM10=1))
    sheet_blocked = d / "sheet_blocked"
    err_sheet = cli("render-morph-sheet", pmx_path, req_sheet_bad, sheet_blocked, error="unexpected property", canaries=canaries)
    assert not sheet_blocked.exists()
    assert_unexpected_property_allowed(
        err_sheet["error"],
        expected_prefix="invalid JSON input: unexpected property (allowed: ",
        expected_keys=("actor", "tileSize", "maxCols", "maxTilesPerPage"),
    )

    rec_root_bad = save_json(d / "rec_bad_root.json", dict(codepage=932, actors=[dict(path=str(pmx_path))], SecretUnknownRootM10=1))
    pmm_blocked1 = d / "blocked1.pmm"
    err_rec_root = cli("init-pmm", rec_root_bad, pmm_blocked1, error="unexpected property", canaries=canaries)
    assert not pmm_blocked1.exists()
    assert_unexpected_property_allowed(
        err_rec_root["error"],
        expected_prefix="invalid JSON input: unexpected property (allowed: ",
        expected_keys=("actors", "camera", "codepage"),
    )

    rec_cam_bad = save_json(
        d / "rec_bad_cam.json",
        dict(codepage=932, actors=[dict(path=str(pmx_path))], camera=dict(distance=-30.0, SecretUnknownCamM10=99)),
    )
    pmm_blocked2 = d / "blocked2.pmm"
    err_rec_cam = cli("init-pmm", rec_cam_bad, pmm_blocked2, error="unexpected property at $.camera", canaries=canaries)
    assert not pmm_blocked2.exists()
    assert_unexpected_property_allowed(
        err_rec_cam["error"],
        expected_prefix="invalid JSON input: unexpected property at $.camera (allowed: ",
        expected_keys=("lookAt", "distance", "fov"),
    )

    req_frames_bad = save_json(proj_dir / "frames_bad.json", dict(frames=[0], physicsMode="off", SecretUnknownFramesM10=7))
    frames_blocked = proj_dir / "frames_blocked"
    err_frames = cli("--pmx-map", ext_map, "render-frames", ext_book, req_frames_bad, frames_blocked, error="unexpected property", canaries=canaries)
    assert not frames_blocked.exists()
    assert_unexpected_property_allowed(
        err_frames["error"],
        expected_prefix="invalid project or request JSON: unexpected property (allowed: ",
        expected_keys=("frames", "height"),
    )

    # Standalone (non-external) render-frames also returns "invalid JSON input: unexpected property (allowed: ...)"
    local_pmm_s4 = d / "local_s4.pmm"
    (d / "local_box.pmx").write_bytes(make_box_pmx("LocalBoxS4", "root", -0.5, 0.5, 0.0, 2.0, -0.5, 0.5))
    cli(
        "init-pmm",
        save_json(d / "rec_local_s4.json", dict(codepage=932, endFrame=5, actors=[dict(path="local_box.pmx")])),
        local_pmm_s4,
    )
    frames_blocked_local = d / "frames_blocked_local"
    err_frames_local = cli("render-frames", local_pmm_s4, 932, req_frames_bad, frames_blocked_local, error="unexpected property", canaries=canaries)
    assert not frames_blocked_local.exists()
    assert_unexpected_property_allowed(
        err_frames_local["error"],
        expected_prefix="invalid JSON input: unexpected property (allowed: ",
        expected_keys=("frames", "height"),
    )

    # Critic #3 + Challenger #6A: init-pmm nested custom-converter sub-DTOs (initialBonePoses array & map, stateKeys.outsideParents)
    # MUST report the nested sub-DTO's (allowed: ...) — NOT root recipe fields — with ZERO canary leaks!
    nested_canaries = (*canaries, b"SecretCanaryBone", b"SecretCanaryProp", b"SecretCanaryOP", b"SecretCanaryScopeKey")
    root_recipe_keys = {"codepage", "endFrame", "actors"}

    def assert_nested_subdto_allowed(msg: str, expected_keys: tuple[str, ...]):
        assert msg.startswith("invalid JSON input: unexpected property"), msg
        assert "(allowed: " in msg and msg.endswith(")"), msg
        allowed_tokens = {t.strip() for t in msg.split("(allowed: ", 1)[1][:-1].split(",") if t.strip()}
        for k in expected_keys:
            assert k in allowed_tokens, (k, allowed_tokens, msg)
        assert not (root_recipe_keys & allowed_tokens), ("must report nested sub-DTO allowed keys, not root recipe keys", allowed_tokens, msg)

    rec_ibp_arr = save_json(
        d / "rec_bad_ibp_arr.json",
        dict(
            codepage=932,
            actors=[dict(path="local_box.pmx", initialBonePoses=[dict(bone="root", SecretCanaryProp=1)])],
        ),
    )
    pmm_blocked_ibp_arr = d / "blocked_ibp_arr.pmm"
    err_ibp_arr = cli("init-pmm", rec_ibp_arr, pmm_blocked_ibp_arr, error="unexpected property", canaries=nested_canaries)
    assert not pmm_blocked_ibp_arr.exists()
    assert_nested_subdto_allowed(err_ibp_arr["error"], ("bone", "position", "rotationDeg", "rotationQuat"))

    rec_ibp_map = save_json(
        d / "rec_bad_ibp_map.json",
        dict(
            codepage=932,
            actors=[dict(path="local_box.pmx", initialBonePoses={"SecretCanaryBone": dict(SecretCanaryProp=1)})],
        ),
    )
    pmm_blocked_ibp_map = d / "blocked_ibp_map.pmm"
    err_ibp_map = cli("init-pmm", rec_ibp_map, pmm_blocked_ibp_map, error="unexpected property", canaries=nested_canaries)
    assert not pmm_blocked_ibp_map.exists()
    assert_nested_subdto_allowed(err_ibp_map["error"], ("position", "rotationDeg", "rotationQuat"))

    rec_op_nested = save_json(
        d / "rec_bad_op_nested.json",
        dict(
            codepage=932,
            actors=[
                dict(
                    path="local_box.pmx",
                    stateKeys=[dict(frame=1, outsideParents={"SecretCanaryBone": dict(model=0, bone=0, SecretCanaryOP=1)})],
                )
            ],
        ),
    )
    pmm_blocked_op = d / "blocked_op_nested.pmm"
    err_op_nested = cli("init-pmm", rec_op_nested, pmm_blocked_op, error="unexpected property", canaries=nested_canaries)
    assert not pmm_blocked_op.exists()
    assert_nested_subdto_allowed(err_op_nested["error"], ("model", "bone"))

    # Challenger #6B: standalone import with unknown scope.json property -> "unknown scope property" + "allowed:" + ZERO canary leak!
    bad_scope_file = save_json(
        d / "bad_scope.json",
        dict(actor=0, start=0, end=6, tracks=["m0/b0"], locks=[], SecretCanaryScopeKey=1),
    )
    scope_blocked_ydlp = d / "blocked_scope.ydlp"
    err_scope = cli(
        "import",
        local_pmm_s4,
        932,
        bad_scope_file,
        scope_blocked_ydlp,
        error="unknown scope property",
        canaries=nested_canaries,
    )
    assert not scope_blocked_ydlp.exists()
    scope_msg = err_scope["error"]
    assert "unknown scope property" in scope_msg and "allowed:" in scope_msg, scope_msg
    scope_allowed_part = scope_msg.split("allowed:", 1)[1].rstrip(") ")
    scope_tokens = {t.strip() for t in scope_allowed_part.split(",") if t.strip()}
    for k in ("actor", "actors", "start", "end", "tracks", "locks", "cuts"):
        assert k in scope_tokens, (k, scope_tokens, scope_msg)

    # Critic R2 #1 & #2 + Challenger R2 #1 & #2:
    # 4e. Crafted Case-A injection key ("was missing required properties 'SecretCanaryInjectM10'")
    #     MUST classify as "unexpected property (allowed: ...)", NEVER "missing required properties", with ZERO canary leak!
    inject_key = "was missing required properties 'SecretCanaryInjectM10'"
    r2_canaries = (
        *nested_canaries,
        b"SecretCanaryInjectM10",
        b"SecretCanaryCurveM10",
        b"CurveCanaryM10",
    )

    req_sheet_inj = save_json(d / "sheet_bad_inject.json", {"tileSize": 128, inject_key: 1})
    sheet_inj_blocked = d / "sheet_inj_blocked"
    err_sheet_inj = cli("render-morph-sheet", pmx_path, req_sheet_inj, sheet_inj_blocked, error="unexpected property", canaries=r2_canaries)
    assert not sheet_inj_blocked.exists()
    assert "missing required properties" not in err_sheet_inj["error"], err_sheet_inj
    assert_unexpected_property_allowed(
        err_sheet_inj["error"],
        expected_prefix="invalid JSON input: unexpected property (allowed: ",
        expected_keys=("actor", "tileSize", "maxCols", "maxTilesPerPage"),
    )

    rec_init_inj = save_json(d / "rec_bad_inject.json", {"codepage": 932, "actors": [{"path": "local_box.pmx"}], inject_key: 1})
    pmm_inj_blocked = d / "blocked_inject.pmm"
    err_init_inj = cli("init-pmm", rec_init_inj, pmm_inj_blocked, error="unexpected property", canaries=r2_canaries)
    assert not pmm_inj_blocked.exists()
    assert "missing required properties" not in err_init_inj["error"], err_init_inj
    assert_unexpected_property_allowed(
        err_init_inj["error"],
        expected_prefix="invalid JSON input: unexpected property (allowed: ",
        expected_keys=("actors", "camera", "codepage"),
    )

    req_solve_inj = save_json(proj_dir / "solve_bad_inject.json", {**valid_solve, inject_key: 1})
    err_solve_inj = cli("--pmx-map", ext_map, "solve-preview", ext_book, req_solve_inj, error="unexpected property", canaries=r2_canaries)
    assert "missing required properties" not in err_solve_inj["error"], err_solve_inj
    assert_unexpected_property_allowed(
        err_solve_inj["error"],
        expected_prefix="invalid project or request JSON: unexpected property (allowed: ",
        expected_keys=("actor", "goal", "joints", "mode"),
    )

    # 4f. SpliceCurvesConverter in standalone & --pmx-map splice-preview:
    #     unknown curve key, null unknown curve key, and Case-A injected curve key -> ZERO canary leak!
    local_scope_s4 = save_json(d / "local_scope_s4.json", dict(actor=0, start=0, end=6, tracks=["m0/b0"], locks=[]))
    local_book_s4 = d / "local_s4.ydlp"
    cli("import", local_pmm_s4, 932, local_scope_s4, local_book_s4)
    local_fb_s4 = cli("feedback", "summary", local_book_s4)["data"]
    ext_fb_s4 = cli("--pmx-map", ext_map, "feedback", "summary", ext_book, canaries=path_canaries_s4)["data"]

    curve_cases = [
        ("unknown", {"SecretCanaryCurveM10": [20, 20, 107, 107]}),
        ("null_unknown", {"SecretCanaryCurveM10": None}),
        ("injected", {"was missing required properties 'CurveCanaryM10'": [20, 20, 107, 107]}),
    ]
    for c_tag, curves_obj in curve_cases:
        req_sp_local = save_json(
            d / f"splice_curve_local_{c_tag}.json",
            dict(
                revision=local_fb_s4["revision"],
                actor=0,
                modelSha256=local_fb_s4["modelSha256"],
                sampleBudget=10000,
                operations=[dict(track="m0/b0", action="upsert", frame=2, position=[0.1, 0.0, 0.0], curves=curves_obj)],
            ),
        )
        err_sp_local = cli("splice-preview", local_book_s4, req_sp_local, error="unknown curve property", canaries=r2_canaries)
        assert "missing required properties" not in err_sp_local["error"], err_sp_local
        assert "unknown curve property (allowed: x, y, z, rotation, distance, fov)" in err_sp_local["error"], err_sp_local

        req_sp_ext = save_json(
            proj_dir / f"splice_curve_ext_{c_tag}.json",
            dict(
                revision=ext_fb_s4["revision"],
                actor=0,
                modelSha256=ext_fb_s4["modelSha256"],
                sampleBudget=10000,
                operations=[dict(track="m0/b0", action="upsert", frame=2, position=[0.1, 0.0, 0.0], curves=curves_obj)],
            ),
        )
        err_sp_ext = cli("--pmx-map", ext_map, "splice-preview", ext_book, req_sp_ext, error="invalid project or request JSON", canaries=r2_canaries)
        assert "missing required properties" not in err_sp_ext["error"], err_sp_ext

    # 4g. Fix R3: standalone & --pmx-map `feedback query-range` unknown & Case-A injected properties ->
    #     exit code 2, valid YDL-FEEDBACK/1 JSON, unexpected property + allowed:, zero canary leaks in message & path!
    r3_canaries = (*r2_canaries, b"SecretCanaryFbM10", b"SecretCanaryFbInjectM10")
    fb_range_cases = [
        ("unknown", {"SecretCanaryFbM10": 1}),
        ("injected", {"was missing required properties 'SecretCanaryFbInjectM10'": 1}),
    ]
    for fb_tag, fb_obj in fb_range_cases:
        fb_req = save_json(d / f"fb_range_bad_{fb_tag}.json", fb_obj)
        fb_local_err = cli(
            "feedback",
            "query-range",
            local_book_s4,
            fb_req,
            error="unexpected property",
            code=2,
            canaries=r3_canaries,
        )
        assert fb_local_err["protocol"] == "YDL-FEEDBACK/1" and fb_local_err["operation"] == "query-range", fb_local_err
        assert fb_local_err["ok"] is False and fb_local_err["code"] == 2, fb_local_err
        fb_l_e = fb_local_err["error"]
        assert fb_l_e["where"] == "range" and fb_l_e["path"] == "$", fb_l_e
        assert "unexpected property" in fb_l_e["message"] and "allowed:" in fb_l_e["message"], fb_l_e
        assert "missing required properties" not in fb_l_e["message"], fb_l_e

        fb_ext_err = cli(
            "--pmx-map",
            ext_map,
            "feedback",
            "query-range",
            ext_book,
            fb_req,
            error="unexpected property",
            code=2,
            canaries=r3_canaries,
        )
        assert fb_ext_err["protocol"] == "YDL-FEEDBACK/1" and fb_ext_err["operation"] == "query-range", fb_ext_err
        assert fb_ext_err["ok"] is False and fb_ext_err["code"] == 2, fb_ext_err
        fb_e_e = fb_ext_err["error"]
        assert fb_e_e["where"] == "range" and fb_e_e["path"] is None, fb_e_e
        assert "unexpected property" in fb_e_e["message"] and "allowed:" in fb_e_e["message"], fb_e_e
        assert "missing required properties" not in fb_e_e["message"], fb_e_e

    # 4d. --report-v1 unmapped properties still report invalidJson cleanly with zero canary leak
    report_cli("--pmx-map", ext_map, "solve-preview", ext_book, req_root_bad, fail="request", code="invalidJson", command="solve-preview", canaries=r3_canaries)
    report_cli("--pmx-map", ext_map, "solve-preview", ext_book, req_goal_bad, fail="request", code="invalidJson", command="solve-preview", canaries=r3_canaries)
    report_cli("--pmx-map", ext_map, "solve-preview", ext_book, req_solve_inj, fail="request", code="invalidJson", command="solve-preview", canaries=r3_canaries)
    report_cli("render-morph-sheet", pmx_path, req_sheet_bad, d / "sheet_rep_blocked", fail="request", code="invalidJson", command="render-morph-sheet", canaries=r3_canaries)
    report_cli("import", local_pmm_s4, 932, bad_scope_file, d / "blocked_scope_rep.ydlp", fail="scope", code="invalidJson", command="import", canaries=r3_canaries)
    assert not (d / "sheet_rep_blocked").exists() and not (d / "blocked_scope_rep.ydlp").exists()

    passed("Suite 4: zero-leak 'unexpected property [at $.path] (allowed: ...)' JSON diagnostics (root, nested sub-DTOs, scope.json, Case-A injection, SpliceCurvesConverter, feedback query-range) + --report-v1")


suite_1_fk_passive_intermediate_skipping()
suite_2_allow_append_followers()
pmx_s3, _, _ = suite_3_morph_safety_upgrades()
suite_4_allowed_property_json_diagnostics(pmx_s3)
print(f"ALL M10 SUITES PASSED (renderer={RENDERER_MODE})", flush=True)
