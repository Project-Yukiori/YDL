"""End-to-end verification of Milestone M11 cross-ecosystem compatibility (Suites 1..5).

100% self-authored synthetic PMX 2.0 & PMM 0002 fixtures ONLY (zero external or private assets).
Runs cleanly under YDL_RENDERER=cpu (and hardware D3D12 Modern V2 when unset) with zero skips:

1. Suite 1 — Unused Duplicate Morph Tolerance:
   - Synthetic PMX with unique f0 ("smile") and duplicate f1 ("dup_f"), f2 ("dup_f"):
     * Unused dup_f slots (all keyframes weight == 0): inspect succeeds marking m0/f1 & m0/f2
       with ambiguous=true and candidates while m0/f0 keeps {id, name, pmxIndex, pmxName};
       import (unique tracks only), feedback summary, splice, observe (morphSafety),
       pma-classify, export-pma --verify, and render-frames ALL succeed.
     * Negative controls: scoping dup_f in import, animating m0/f1 with non-zero weight (0.5),
       explicitly targeting m0/f1 in observe/blend, and duplicate BONEs still strictly reject.

2. Suite 2 — Self-Referential Append Bone Parity:
   - Synthetic PMX with b1 AppendRotate -> self (AppendBoneIndex=1, AppendWeight=0.5) and
     b2 AppendRotate -> -1 (AppendBoneIndex=-1, AppendWeight=1.0): pma-classify (canExport=true),
     export-pma --verify, render-frames, and solve-preview ALL succeed.
   - Negative controls: out-of-range AppendBoneIndex=99, AppendWeight=5000.0, and 2-bone cycle
     (b1 <-> b2) still strictly reject.

3. Suite 3 — Extensionless Missing Leftover Texture ("lambert2") + --allow-missing-dependencies:
   - External --pmx-map synthetic PMX referencing valid white.bmp + non-existent "lambert2" +
     missing "absent.png" with path canaries:
     * assets reports "lambert2" as "missing" (NOT "unsafe external texture");
     * Default inspect & import reject with "missing dependency" (NOT "unsafe external texture");
     * inspect --allow-missing-dependencies and import --allow-missing-dependencies succeed;
     * Downstream info, feedback summary, splice-preview/splice-apply, observe, pma-classify,
       render-frames, and export-pma --allow-missing-dependencies ALL succeed on that .ydlp;
     * Mutating/creating "absent.png" after import triggers "changed dependency" on info;
     * Security negatives (with canaries, zero leak): existing extensionless file "lambert2" on
       disk, non-existent "evil.txt", and "../lambert2" traversal still reject as unsafe.

4. Suite 4 — Auto Safe Short VMD Header for render-frames & Accurate Option Hints:
   - Synthetic PMX with 29-byte model name ("LongModelNameExceeding20Bytes"):
     * render-frames succeeds WITHOUT passing modelHeaders (both .pmm and .ydlp);
     * render-frames with explicit 25-byte modelHeaders {"0": "ExplicitOverlongHeader25B"}
       rejects mentioning "modelHeaders" (and NOT "--model-header");
     * export-pma without --model-header still rejects mentioning "--model-header".

5. Suite 5 — Cross-Ecosystem MorphSafety Blink / Smile / Comic-Decal Calibration:
   - Synthetic merged-Face PMX (eyeMaterials.Count == 0, single "Face" material):
     * Curved-arch blink (rX=0.80, rY=0.45 dominant vertical sweep + 1D vertical blink island
       rX=1.0, rY=0.45) -> riskFlags == [] (0 PUPIL_SCALE_RISK);
     * Overhead 9-vertex collapsed-from-point comic icon (bR=0.015, expanding 100x upward) ->
       SPARSE_HEAD_OVERLAY (NOT PUPIL_SCALE_RISK);
     * Open-eye isotropic pupil shrink (rX=0.40, rY=0.40), pupil expand (rX=1.25, rY=1.25),
       and strong 2D collapse (rX=0.45, rY=0.25) -> ALL flagged PUPIL_SCALE_RISK.
   - Synthetic separate-iris PMX (目 48v/side + 白目 + 脸):
     * Incidental 8-vertex/side iris fringe movement during dominant vertical eyelid blink ->
       0 PUPIL_SCALE_RISK;
     * Full 48-vertex/side isotropic iris shrink (rX=0.50, rY=0.50) -> PUPIL_SCALE_RISK.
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
            "usage: python -B sample/m11_cross_ecosystem_compat.py <Ydl.Pmm.dll> <new_out_dir>"
        )
    return Path(argv[1]).resolve(), Path(argv[2]).resolve()


dll, out = parse_args(sys.argv)
assert dll.is_file(), f"Ydl.Pmm.dll not found: {dll}"
out.mkdir(parents=True, exist_ok=False)

PNG_SIG = b"\x89PNG\r\n\x1a\n"
WHITE_BMP = bitmap((255, 255, 255))
RENDERER_MODE = os.environ.get("YDL_RENDERER", "auto")
EXPECT_CPU = RENDERER_MODE == "cpu"

LINEAR_4 = bytes([20, 20, 107, 107] * 4)
LINEAR_6 = bytes([20, 20, 107, 107] * 6)
IDENTITY_Q = (0.0, 0.0, 0.0, 1.0)
ZERO_V = (0.0, 0.0, 0.0)


# =====================================================================
# Shared helpers: CLI, leak checks, PNG validation, PMX 2.0 & PMM 0002 builders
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
        msg = err_message(payload)
        if error:
            assert error in msg, (args[:6], error, payload)
        return payload
    assert p.returncode == 0, (args[:6], p.returncode, p.stderr[:800])
    assert not p.stderr, (args[:6], p.stderr[:600])
    return json.loads(p.stdout) if p.stdout else None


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
):
    assert path.is_file(), f"missing PNG: {path}"
    if expected_sha256 is not None:
        assert sha256_file(path) == expected_sha256, (path, expected_sha256)
    w, h, _ = decode_png_rgba(path)
    if expected_size is not None:
        assert (w, h) == expected_size, (path, (w, h), expected_size)


def assert_render_frames_result(res: dict, out_dir: Path, expected_frames: list[int], width: int, height: int):
    assert res["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res
    assert res["modernV2"] is (not EXPECT_CPU), res
    assert res["physicsBackend"] == "off", res
    assert [f["frame"] for f in res["frames"]] == expected_frames, res["frames"]
    for entry in res["frames"]:
        assert_png_valid(
            out_dir / entry["file"],
            expected_size=(width, height),
            expected_sha256=entry["sha256"],
        )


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


def strip_front(xs: list[float], ymin: float, ymax: float, z: float, bone_idx: int):
    """Front-facing (-Z normal) horizontal quad strip: bottom row [0..n-1], top row [n..2n-1]."""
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
    """Front-facing (-Z normal) circular fan: vertex 0 = center, vertices 1..segments = ring."""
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


def concentric_iris_48v_front(cx: float, cy: float, z: float, bone_idx: int):
    """Connected 48-vertex circular iris mesh (3 concentric rings x 16 segments).
    Angles are shifted by pi/16 so outer-ring indices 32..39 form a symmetric upper-half fringe."""
    radii = (0.05, 0.10, 0.15)
    segs = 16
    verts = []
    for r in radii:
        for k in range(segs):
            ang = 2.0 * math.pi * (k + 0.5) / segs
            px = cx + r * math.cos(ang)
            py = cy + r * math.sin(ang)
            u = 0.5 + 0.5 * (r / radii[-1]) * math.cos(ang)
            v = 0.5 - 0.5 * (r / radii[-1]) * math.sin(ang)
            verts.append((px, py, z, 0.0, 0.0, -1.0, u, v, bone_idx))
    assert len(verts) == 48
    faces = []
    # Inner polygon fan across ring 0 (verts 0..15)
    for k in range(1, segs - 1):
        faces.append((0, k + 1, k))
    # Annular quad strips: ring 0 -> ring 1, ring 1 -> ring 2
    for ring in range(2):
        r0 = ring * segs
        r1 = (ring + 1) * segs
        for k in range(segs):
            kn = (k + 1) % segs
            faces.append((r0 + k, r1 + kn, r0 + kn))
            faces.append((r0 + k, r1 + k, r1 + kn))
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
    morphs: list[tuple[str, str, int, int, list]] = (),
) -> bytes:
    """Build a valid PMX 2.0 binary (UTF-8, uint16 vertIdx, int8 tex/mat/bone/rb, int16 morphIdx)."""
    assert len(vertices) < 65535 and len(bones) < 127 and len(morphs) < 32767
    if materials is None:
        tex_idx = 0 if textures else -1
        materials = [("mat0", "mat0", (0.75, 0.72, 0.68), 1.0, 0x0D, tex_idx, len(faces) * 3)]

    data = bytearray()
    data += struct.pack("<4sf9B", b"PMX ", 2.0, 8, 1, 0, 2, 1, 1, 1, 2, 1)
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
        if morph_type == 0:
            for target_idx, weight in offsets:
                data += struct.pack("<hf", target_idx, weight)
        elif morph_type == 1:
            for vidx, dx, dy, dz in offsets:
                data += struct.pack("<H3f", vidx, dx, dy, dz)
        else:
            raise AssertionError(f"unsupported morph_type {morph_type}")

    # Display frames = 0, Rigid bodies = 0, Joints = 0
    data += integer(0) * 3
    return bytes(data)


def pmm_str(value: str, encoding: str = "cp932") -> bytes:
    raw = value.encode(encoding)
    assert len(raw) <= 255
    return bytes([len(raw)]) + raw


def pmm_fixed(value: str, width: int, encoding: str = "cp932") -> bytes:
    raw = value.encode(encoding)
    assert len(raw) <= width, (value, len(raw), width)
    return raw + bytes(width - len(raw))


def build_pmm_v2(
    models: list[dict],
    *,
    code_page: int = 932,
    last_frame: int = 20,
    current_frame: int = 0,
    fps: float = 30.0,
    camera_keys: list[tuple[int, float, tuple[float, float, float], tuple[float, float, float], int]] | None = None,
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
        morph_state_overrides = m.get("morph_state_overrides", {})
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
                    morph_states.append(struct.pack("<f", morph_state_overrides.get(mi, weight)))
                else:
                    extra_morphs.append(struct.pack("<i", ids[k]) + body)
        buf += b"".join(init_morphs)
        buf += struct.pack("<i", len(extra_morphs)) + b"".join(extra_morphs)

        # Model keyframe (frame 0 only)
        buf += struct.pack("<3iB", 0, 0, 0, 1)
        buf += bytes([1] * len(constraint_bones))
        for _, _, pm, pb in op_states:
            buf += struct.pack("<2i", pm, pb)
        buf += bytes([0])
        buf += struct.pack("<i", 0)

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
            (0, -25.0, (0.0, 12.0, 0.0), (0.0, 0.0, 0.0), 35),
            (last_frame, -25.0, (0.0, 12.0, 0.0), (0.0, 0.0, 0.0), 35),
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

    # Accessories = 0
    buf += struct.pack("<BiB", 0, 0, 0)

    # Settings + gravity + self-shadow + tail
    buf += struct.pack("<4iB3B2i", current_frame, 0, 0, 0, 0, 0, 0, 0, 0, 0)
    buf += bytes([0]) + bytes(256)  # audio
    buf += struct.pack("<2if", 0, 0, 0.0) + bytes(256) + struct.pack("<i", 0)  # video
    buf += struct.pack("<2if", 0, 0, 0.0) + bytes(256)  # image
    buf += struct.pack("<4B", 0, 0, 0, 0)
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


# =====================================================================
# SUITE 1: Unused Duplicate Morph Tolerance
# =====================================================================
def suite_1_unused_duplicate_morph_tolerance():
    d = out / "s1_dup_morph"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # Head box + 8-vertex mouth strip -> non-adjacent faces [0, 2] for blend checks
    verts, faces = [], []
    hv, hf = box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.8, 0.8, bone_idx=1)
    verts.extend(hv)
    faces.extend(hf)
    base_m = len(verts)
    mv, mf = strip_front([-0.4, -0.15, 0.15, 0.4], 13.6, 13.8, -0.82, bone_idx=1)
    verts.extend(mv)
    faces.extend((a + base_m, b + base_m, c + base_m) for a, b, c in mf)
    assert set(faces[0]).isdisjoint(set(faces[2]))

    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
    ]
    morphs = [
        ("smile", "smile", 3, 1, [(base_m + k, 0.0, 0.08, 0.0) for k in range(len(mv))]),
        ("dup_f", "dup_f_a", 3, 1, [(0, 0.0, 0.10, 0.0)]),
        ("dup_f", "dup_f_b", 3, 1, [(1, 0.0, 0.15, 0.0)]),
    ]
    pmx_path = d / "dup_morph_rig.pmx"
    pmx_bytes = build_pmx(
        name="DupMorphRig",
        english_name="DupMorphRig",
        vertices=verts,
        faces=faces,
        materials=[("顔", "Face", (0.95, 0.80, 0.68), 1.0, 0x0D, 0, len(faces) * 3)],
        bones=bones,
        morphs=morphs,
    )
    pmx_path.write_bytes(pmx_bytes)
    pmx_sha = sha256_bytes(pmx_bytes)

    # 1a. Unused dup_f slots (all keyframes weight == 0)
    pmm_unused = d / "dup_unused.pmm"
    pmm_unused.write_bytes(build_pmm_v2(
        [dict(
            index=0,
            name="DupMorphRig",
            pmx_path="dup_morph_rig.pmx",
            bone_names=["root", "頭"],
            morph_names=["smile", "dup_f", "dup_f"],
            bone_tracks={0: [(0, ZERO_V, IDENTITY_Q), (20, ZERO_V, IDENTITY_Q)]},
            morph_tracks={
                0: [(0, 0.0), (20, 0.0)],
                1: [(0, 0.0)],
                2: [(0, 0.0), (15, 0.0)],
            },
        )],
        last_frame=20,
    ))

    insp = cli("inspect", pmm_unused, 932)
    morph_entries = {m["id"]: m for m in insp["actors"][0]["morphs"]}
    f0 = morph_entries["m0/f0"]
    assert f0["id"] == "m0/f0" and f0["name"] == "smile", f0
    assert f0["pmxIndex"] == 0 and f0["pmxName"] == "smile", f0
    assert not f0.get("ambiguous"), f0

    for tid in ("m0/f1", "m0/f2"):
        entry = morph_entries[tid]
        assert entry["id"] == tid and entry["name"] == "dup_f", entry
        assert entry.get("ambiguous") is True, entry
        cands = entry.get("candidates")
        assert isinstance(cands, list) and len(cands) == 2, entry
        cand_indices = sorted(c["index"] if isinstance(c, dict) else c for c in cands)
        assert cand_indices == [1, 2], entry

    # Import scoping only unique tracks ["m0/b0", "m0/f0"]
    scope_ok = save_json(d / "scope_ok.json", dict(actor=0, start=0, end=21, tracks=["m0/b0", "m0/f0"], locks=[]))
    book_ok = d / "dup_unused.ydlp"
    cli("import", pmm_unused, 932, scope_ok, book_ok)

    # feedback summary
    fb = cli("feedback", "summary", book_ok)
    assert fb["ok"] is True, fb
    rev0 = fb["data"]["revision"]
    assert fb["data"]["modelSha256"] == pmx_sha, fb["data"]
    assert [t["track"] for t in fb["data"]["tracks"]] == ["m0/b0", "m0/f0"], fb["data"]["tracks"]

    # splice-preview + splice-apply + export
    sp_req = save_json(d / "splice_ok.json", dict(
        actor=0,
        modelSha256=pmx_sha,
        revision=rev0,
        sampleBudget=4000,
        operations=[dict(track="m0/f0", action="insert", frame=10, value=0.6)],
    ))
    sp_prev = cli("splice-preview", book_ok, sp_req)
    book_spliced = d / "dup_spliced.ydlp"
    assert cli("splice-apply", book_ok, sp_req, sp_prev["token"], book_spliced) == sp_prev
    cli("export", book_spliced, d / "dup_spliced.pmm")

    # observe (with morphSafety)
    obs = cli(
        "observe",
        book_spliced,
        save_json(d / "obs_ok.json", dict(
            actor=0,
            tracks=["m0/b0", "m0/f0"],
            start=0,
            end=20,
            morphSafety=dict(activeThreshold=0.05, overstackLimit=1.05),
        )),
    )
    assert "morphSafety" in obs, obs

    # pma-classify (raw .pmm & spliced .ydlp), export-pma --verify, render-frames
    cls_pmm = cli("pma-classify", pmm_unused, 932)
    assert cls_pmm["canExport"] is True and cls_pmm["issues"] == [], cls_pmm
    cls_ydlp = cli("pma-classify", book_spliced)
    assert cls_ydlp["canExport"] is True and cls_ydlp["issues"] == [], cls_ydlp

    exp_pma = d / "dup_unused.pma"
    exp_res = cli("export-pma", book_spliced, exp_pma, "--verify")
    assert exp_res["verified"] is True and exp_pma.is_file(), exp_res

    rf_dir = d / "frames_unused"
    rf_res = cli(
        "render-frames",
        book_spliced,
        save_json(d / "rf_ok.json", dict(frames=[0, 10], width=128, height=128, physicsMode="off")),
        rf_dir,
    )
    assert_render_frames_result(rf_res, rf_dir, [0, 10], 128, 128)

    # R2 #2: snapshot succeeds on .ydlp with unused duplicate morphs when cast uses unique tracks only,
    # and strictly rejects when blinkTrack references an ambiguous duplicate morph!
    snap_ok = cli(
        "snapshot",
        book_ok,
        save_json(d / "shot_ok.json", dict(
            revision=rev0,
            scene="S1",
            name="ShotUnusedDupOk",
            summary="Snapshot with unused duplicate morphs referencing unique tracks only",
            start=0,
            end=10,
            prerollStart=0,
            cast=[dict(
                id="lead",
                actor=0,
                modelSha256=pmx_sha,
                center="m0/b0",
                gaze="m0/b1",
                eyeTracks=["m0/f0"],
                blinkTrack="m0/f0",
            )],
            pending=[],
            plants=[],
        )),
    )
    assert snap_ok["format"] == "YDL-Shot/1" and snap_ok["digest"], snap_ok
    snap_exprs = snap_ok["snapshot"]["head"]["expressions"]
    assert "m0/f0" in snap_exprs and "m0/f1" not in snap_exprs and "m0/f2" not in snap_exprs, snap_exprs

    cli(
        "snapshot",
        book_ok,
        save_json(d / "shot_bad_blink.json", dict(
            revision=rev0,
            scene="S1",
            name="ShotBadBlinkDup",
            summary="Snapshot referencing ambiguous duplicate morph in blinkTrack",
            start=0,
            end=10,
            prerollStart=0,
            cast=[dict(
                id="lead",
                actor=0,
                modelSha256=pmx_sha,
                center="m0/b0",
                gaze="m0/b1",
                eyeTracks=["m0/f0", "m0/f1"],
                blinkTrack="m0/f1",
            )],
            pending=[],
            plants=[],
        )),
        error="ambiguous PMX binding",
    )
    passed("Suite 1a: unused duplicate morphs pass inspect/import/feedback/splice/observe(morphSafety)/pma-classify/export-pma/render-frames/snapshot (and snapshot rejects ambiguous blinkTrack)")

    # 1b. Negative: scoping dup_f in import OR explicitly targeting m0/f1 in observe/blend
    scope_dup = save_json(d / "scope_dup.json", dict(actor=0, start=0, end=21, tracks=["m0/b0", "m0/f0", "m0/f1"], locks=[]))
    blocked_book = d / "blocked_dup.ydlp"
    cli("import", pmm_unused, 932, scope_dup, blocked_book, error="ambiguous PMX binding")
    assert not blocked_book.exists()

    cli(
        "observe",
        book_ok,
        save_json(d / "obs_dup.json", dict(actor=0, tracks=["m0/b0", "m0/f1"], start=0, end=10)),
        error="ambiguous PMX binding",
    )

    err_blend = cli(
        "blend",
        book_ok,
        save_json(d / "blend_dup.json", dict(
            revision=rev0,
            actor=0,
            modelSha256=pmx_sha,
            start=0,
            end=2,
            weights=[
                dict(track="m0/f0", pmxIndex=0, weight=0.5),
                dict(track="m0/f1", pmxIndex=1, weight=0.5),
            ],
            faces=[0, 2],
            maxVertices=100000,
            maxPairs=5000,
        )),
        error="",
    )
    msg_blend = err_message(err_blend).lower()
    assert any(tok in msg_blend for tok in ("ambiguous pmx binding", "duplicate morph", "invalid blend")), err_blend

    # 1c. Negative: animated dup_f (non-zero weight 0.5 on m0/f1) rejects across inspect/import/pma-classify/export-pma
    pmm_anim = d / "dup_animated.pmm"
    pmm_anim.write_bytes(build_pmm_v2(
        [dict(
            index=0,
            name="DupMorphRig",
            pmx_path="dup_morph_rig.pmx",
            bone_names=["root", "頭"],
            morph_names=["smile", "dup_f", "dup_f"],
            morph_tracks={
                0: [(0, 0.0), (20, 0.0)],
                1: [(0, 0.0), (10, 0.5), (20, 0.0)],
                2: [(0, 0.0)],
            },
        )],
        last_frame=20,
    ))
    cli("inspect", pmm_anim, 932, error="ambiguous PMX binding")
    cli("import", pmm_anim, 932, scope_ok, blocked_book, error="ambiguous PMX binding")
    assert not blocked_book.exists()
    cls_anim = cli("pma-classify", pmm_anim, 932)
    assert cls_anim["canExport"] is False, cls_anim
    assert any("duplicate morph" in iss.lower() or "ambiguous" in iss.lower() for iss in cls_anim["issues"]), cls_anim["issues"]
    blocked_pma = d / "blocked_anim.pma"
    cli("export-pma", pmm_anim, 932, blocked_pma, error="")
    assert not blocked_pma.exists()

    # Also verify non-zero weight on frame 0 (initial morph keyframe) rejects
    pmm_init_nz = d / "dup_init_nonzero.pmm"
    pmm_init_nz.write_bytes(build_pmm_v2(
        [dict(
            index=0,
            name="DupMorphRig",
            pmx_path="dup_morph_rig.pmx",
            bone_names=["root", "頭"],
            morph_names=["smile", "dup_f", "dup_f"],
            morph_tracks={1: [(0, 0.5)]},
        )],
        last_frame=20,
    ))
    cli("inspect", pmm_init_nz, 932, error="ambiguous PMX binding")
    cls_init_nz = cli("pma-classify", pmm_init_nz, 932)
    assert cls_init_nz["canExport"] is False, cls_init_nz

    # R1 #1: Non-zero MorphStates[1].Weight = 0.5 with all timeline keyframes == 0.0 MUST reject everywhere
    pmm_state_nz = d / "dup_morph_state_nonzero.pmm"
    pmm_state_nz.write_bytes(build_pmm_v2(
        [dict(
            index=0,
            name="DupMorphRig",
            pmx_path="dup_morph_rig.pmx",
            bone_names=["root", "頭"],
            morph_names=["smile", "dup_f", "dup_f"],
            morph_tracks={
                0: [(0, 0.0), (20, 0.0)],
                1: [(0, 0.0)],
                2: [(0, 0.0)],
            },
            morph_state_overrides={1: 0.5},
        )],
        last_frame=20,
    ))
    cli("inspect", pmm_state_nz, 932, error="ambiguous PMX binding")
    cli("import", pmm_state_nz, 932, scope_ok, blocked_book, error="ambiguous PMX binding")
    assert not blocked_book.exists()
    cls_state_nz = cli("pma-classify", pmm_state_nz, 932)
    assert cls_state_nz["canExport"] is False, cls_state_nz
    assert any("duplicate morph" in iss.lower() or "ambiguous" in iss.lower() for iss in cls_state_nz["issues"]), cls_state_nz["issues"]
    blocked_pma_snz = d / "blocked_state_nz.pma"
    cli("export-pma", pmm_state_nz, 932, blocked_pma_snz, error="")
    assert not blocked_pma_snz.exists()

    # 1d. Negative: duplicate BONE still strictly rejects on inspect & import (even unused!)
    bv, bf = box_geometry_uv(-1.0, 1.0, 0.0, 4.0, -1.0, 1.0, bone_idx=0)
    (d / "dup_bone.pmx").write_bytes(build_pmx(
        name="DupBoneRig",
        vertices=bv,
        faces=bf,
        bones=[
            ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
            ("dup_b", "dup_b_a", (0.0, 1.0, 0.0), 0, 0, 0x001A, b""),
            ("dup_b", "dup_b_b", (0.0, 2.0, 0.0), 0, 0, 0x001A, b""),
        ],
    ))
    pmm_dup_bone = d / "dup_bone.pmm"
    pmm_dup_bone.write_bytes(build_pmm_v2(
        [dict(index=0, name="DupBoneRig", pmx_path="dup_bone.pmx", bone_names=["root", "dup_b", "dup_b"])],
        last_frame=10,
    ))
    scope_bone = save_json(d / "scope_bone.json", dict(actor=0, start=0, end=11, tracks=["m0/b0"], locks=[]))
    cli("inspect", pmm_dup_bone, 932, error="ambiguous PMX binding")
    cli("import", pmm_dup_bone, 932, scope_bone, blocked_book, error="ambiguous PMX binding")
    assert not blocked_book.exists()
    cls_bone = cli("pma-classify", pmm_dup_bone, 932)
    assert cls_bone["canExport"] is False and any("duplicate bone" in iss.lower() for iss in cls_bone["issues"]), cls_bone
    passed("Suite 1b-d: scoped/animated/observed/blended duplicate morphs and duplicate bones strictly reject")


# =====================================================================
# SUITE 2: Self-Referential Append Bone Parity
# =====================================================================
def suite_2_self_referential_append_bones():
    d = out / "s2_self_append"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    verts, faces = [], []
    b0v, b0f = box_geometry_uv(-1.0, 1.0, 0.0, 10.0, -0.5, 0.5, bone_idx=0)
    verts.extend(b0v)
    faces.extend(b0f)
    base3 = len(verts)
    b3v, b3f = box_geometry_uv(-0.8, 0.8, 11.0, 13.5, -0.8, 0.8, bone_idx=3)
    verts.extend(b3v)
    faces.extend((a + base3, b + base3, c + base3) for a, b, c in b3f)

    # b1: AppendRotate pointing to itself (index=1, weight=0.5)
    # b2: AppendRotate pointing to -1 (index=-1, weight=1.0)
    # b3: independent FK head bone for solve-preview verification
    (d / "self_append.pmx").write_bytes(build_pmx(
        name="SelfAppendRig",
        english_name="SelfAppendRig",
        vertices=verts,
        faces=faces,
        bones=[
            ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
            ("self_ref", "self_ref", (0.0, 4.0, 0.0), 0, 0, 0x001A | 0x0100, struct.pack("<bf", 1, 0.5)),
            ("neg_ref", "neg_ref", (0.0, 6.0, 0.0), 0, 0, 0x001A | 0x0100, struct.pack("<bf", -1, 1.0)),
            ("head_gaze", "head_gaze", (0.0, 12.0, 0.0), 0, 0, 0x001A, b""),
        ],
    ))

    pmm_ok = d / "self_append.pmm"
    pmm_ok.write_bytes(build_pmm_v2(
        [dict(
            index=0,
            name="SelfAppendRig",
            pmx_path="self_append.pmx",
            bone_names=["root", "self_ref", "neg_ref", "head_gaze"],
            bone_tracks={
                1: [(f, ZERO_V, IDENTITY_Q) for f in (0, 2, 3, 4, 5, 6, 10)],
                3: [(f, ZERO_V, IDENTITY_Q) for f in (0, 2, 3, 4, 5, 6, 10)],
            },
        )],
        last_frame=10,
    ))

    # 2a. Positive parity: pma-classify, export-pma --verify, render-frames, solve-preview (single & 2-axis), localQuaternion preview ALL succeed
    cls_ok = cli("pma-classify", pmm_ok, 932)
    assert cls_ok["canExport"] is True and cls_ok["issues"] == [], cls_ok

    out_pma = d / "self_append.pma"
    exp_ok = cli("export-pma", pmm_ok, 932, out_pma, "--verify")
    assert exp_ok["verified"] is True and out_pma.is_file(), exp_ok

    rf_dir = d / "frames_self_append"
    rf_ok = cli(
        "render-frames",
        pmm_ok,
        932,
        save_json(d / "rf_s2.json", dict(frames=[0, 4], width=128, height=128, physicsMode="off")),
        rf_dir,
    )
    assert_render_frames_result(rf_ok, rf_dir, [0, 4], 128, 128)

    scope_s2 = save_json(d / "scope_s2.json", dict(actor=0, start=0, end=11, tracks=["m0/b1", "m0/b3"], locks=[]))
    book_s2 = d / "self_append.ydlp"
    cli("import", pmm_ok, 932, scope_s2, book_s2)
    rev_s2 = cli("info", book_s2)["revision"]

    solve_req = save_json(d / "solve_s2.json", dict(
        revision=rev_s2,
        actor=0,
        start=3,
        end=6,
        mode="gaze",
        goal=dict(
            source="m0/b3",
            point=[0.0, 0.0, 0.0],
            axis=[0.0, 0.0, -1.0],
            targetWorld=[3.0, 12.0, -10.0],
        ),
        joints=[dict(track="m0/b3", pmxIndex=3, axis="Y", min=-45, max=45)],
        iterations=32,
        maxError=0.5,
        maxStep=60,
        maxAcceleration=120,
    ))
    solve_prev = cli("solve-preview", book_s2, solve_req)
    assert solve_prev["audit"]["peakError"] <= 0.5 and len(solve_prev["changes"]) == 1, solve_prev

    # R1 #2: Direct single-axis solve, 2-axis multi-axis solve, AND localQuaternion edit via preview ON m0/b1 (self-referential append bone!)
    solve_self_1ax = cli(
        "solve-preview",
        book_s2,
        save_json(d / "solve_s2_self_1ax.json", dict(
            revision=rev_s2,
            actor=0,
            start=3,
            end=6,
            mode="gaze",
            goal=dict(
                source="m0/b1",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, -1.0],
                targetWorld=[3.0, 4.0, -10.0],
            ),
            joints=[dict(track="m0/b1", pmxIndex=1, axis="Y", min=-45, max=45)],
            iterations=32,
            maxError=0.5,
            maxStep=60,
            maxAcceleration=120,
        )),
    )
    assert solve_self_1ax["audit"]["peakError"] <= 0.5 and len(solve_self_1ax["changes"]) == 1, solve_self_1ax

    solve_self_2ax = cli(
        "solve-preview",
        book_s2,
        save_json(d / "solve_s2_self_2ax.json", dict(
            revision=rev_s2,
            actor=0,
            start=3,
            end=6,
            mode="gaze",
            goal=dict(
                source="m0/b1",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, -1.0],
                targetWorld=[3.0, 6.0, -10.0],
            ),
            joints=[
                dict(track="m0/b1", pmxIndex=1, axis="Y", min=-45, max=45),
                dict(track="m0/b1", pmxIndex=1, axis="X", min=-45, max=45),
            ],
            iterations=64,
            maxError=0.5,
            maxStep=60,
            maxAcceleration=120,
        )),
    )
    assert solve_self_2ax["audit"]["peakError"] <= 0.5 and len(solve_self_2ax["changes"]) >= 1, solve_self_2ax

    half_rad = math.radians(15.0) * 0.5
    prev_lq = cli(
        "preview",
        book_s2,
        save_json(d / "edit_s2_self_lq.json", [dict(
            track="m0/b1",
            frame=4,
            action="localQuaternion",
            values=[0.0, math.sin(half_rad), 0.0, math.cos(half_rad)],
        )]),
    )
    assert len(prev_lq["changes"]) == 1 and prev_lq["changes"][0]["track"] == "m0/b1" and prev_lq["token"], prev_lq
    passed("Suite 2a: self-referential (idx=1, w=0.5) & unset (idx=-1, w=1.0) append bones pass pma-classify/export-pma/render-frames/solve-preview(1-axis & 2-axis)/localQuaternion")

    # 2b. Negative controls: out-of-range idx=99, weight=5000.0, and 2-bone cycle (b1 <-> b2) STILL reject
    nv, nf = box_geometry_uv(-1.0, 1.0, 0.0, 4.0, -1.0, 1.0, bone_idx=0)
    neg_cases = [
        (
            "oor_index_99",
            [
                ("b0", "b0", ZERO_V, -1, 0, 0x001E, b""),
                ("b1", "b1", (0.0, 1.0, 0.0), 0, 0, 0x001A | 0x0100, struct.pack("<bf", 99, 0.5)),
            ],
            ["b0", "b1"],
        ),
        (
            "bad_weight_5000",
            [
                ("b0", "b0", ZERO_V, -1, 0, 0x001E, b""),
                ("b1", "b1", (0.0, 1.0, 0.0), 0, 0, 0x001A | 0x0100, struct.pack("<bf", 0, 5000.0)),
            ],
            ["b0", "b1"],
        ),
        (
            "two_bone_cycle",
            [
                ("b0", "b0", ZERO_V, -1, 0, 0x001E, b""),
                ("b1", "b1", (0.0, 1.0, 0.0), 0, 0, 0x001A | 0x0100, struct.pack("<bf", 2, 0.5)),
                ("b2", "b2", (0.0, 2.0, 0.0), 0, 0, 0x001A | 0x0100, struct.pack("<bf", 1, 0.5)),
            ],
            ["b0", "b1", "b2"],
        ),
    ]
    for tag, neg_bones, neg_bnames in neg_cases:
        pmx_n = d / f"{tag}.pmx"
        pmx_n.write_bytes(build_pmx(name=f"Neg_{tag}", vertices=nv, faces=nf, bones=neg_bones))
        pmm_n = d / f"{tag}.pmm"
        pmm_n.write_bytes(build_pmm_v2(
            [dict(index=0, name=f"Neg_{tag}", pmx_path=pmx_n.name, bone_names=neg_bnames)],
            last_frame=10,
        ))
        cls_n = cli("pma-classify", pmm_n, 932)
        assert cls_n["canExport"] is False, (tag, cls_n)
        expected_tokens = ("bone append", "invalid or unreadable pmx") if tag == "oor_index_99" else ("bone append",)
        assert any(any(tok in iss.lower() for tok in expected_tokens) for iss in cls_n["issues"]), (tag, cls_n["issues"])
        pma_blocked = d / f"{tag}_blocked.pma"
        cli("export-pma", pmm_n, 932, pma_blocked, error="")
        assert not pma_blocked.exists()
        rf_blocked = d / f"{tag}_frames_blocked"
        cli("render-frames", pmm_n, 932, d / "rf_s2.json", rf_blocked, error="")
        assert not rf_blocked.exists()
    passed("Suite 2b: negative append controls (idx=99, weight=5000.0, 2-bone cycle b1<->b2) strictly reject")


# =====================================================================
# SUITE 3: Extensionless Missing Leftover Texture ("lambert2") + --allow-missing-dependencies
# =====================================================================
def build_multi_tex_pmx(name: str, textures: tuple[str, ...]) -> bytes:
    """Build a synthetic PMX where every texture slot in `textures` is referenced by its own material."""
    verts, faces, materials = [], [], []
    for idx, _ in enumerate(textures):
        base = len(verts)
        f_start = len(faces)
        bv, bf = box_geometry_uv(-1.0 + idx * 0.2, 1.0 + idx * 0.2, 0.0, 3.0, -1.0, 1.0, bone_idx=0)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)
        materials.append((f"mat{idx}", f"mat{idx}", (0.8, 0.8, 0.8), 1.0, 0x0D, idx, (len(faces) - f_start) * 3))
    bones = [("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")]
    morphs = [("smile", "smile", 3, 1, [(0, 0.0, 0.1, 0.0), (1, 0.0, 0.1, 0.0)])]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        textures=textures,
        materials=materials,
        bones=bones,
        morphs=morphs,
    )


def suite_3_extensionless_missing_textures_and_allow_missing_deps():
    d = out / "s3_missing_tex"
    d.mkdir()

    local = d / "relative"
    local.mkdir()
    (local / "white.bmp").write_bytes(WHITE_BMP)
    (local / "relative.pmx").write_bytes(build_multi_tex_pmx("Relative", (r".\white.bmp",)))
    relative = local / "relative.pmm"
    relative.write_bytes(build_pmm_v2(
        [dict(index=0, name="Relative", pmx_path="relative.pmx", bone_names=["root"], morph_names=["smile"])],
        last_frame=10))
    cli("inspect", relative, 932)
    passed("current-directory texture reference")

    # 3a. Positive workflow: white.bmp (present) + "lambert2" (missing extensionless) + "absent.png" (missing)
    vault = d / "SecretVaultM11Tex"
    vault.mkdir()
    (vault / "white.bmp").write_bytes(WHITE_BMP)
    ext_pmx = vault / "SecretModelM11Tex.pmx"
    ext_pmx.write_bytes(build_multi_tex_pmx("ExtMissingTexRig", ("white.bmp", "lambert2", "absent.png")))
    pmx_sha = sha256_file(ext_pmx)

    proj = d / "proj_missing"
    proj.mkdir()
    pmm_path = proj / "scene.pmm"
    pmm_path.write_bytes(build_pmm_v2(
        [dict(
            index=0,
            name="ExtMissingTexRig",
            pmx_path="absent/model.pmx",
            bone_names=["root"],
            morph_names=["smile"],
            bone_tracks={0: [(0, ZERO_V, IDENTITY_Q), (20, ZERO_V, IDENTITY_Q)]},
            morph_tracks={0: [(0, 0.0), (20, 0.0)]},
        )],
        last_frame=20,
    ))

    rec = cli("assets", pmm_path, 932)["actors"][0]["record"]
    map_path = save_json(d / "SecretMapM11Tex.json", dict(actors=[
        dict(actor=0, record=rec, file=str(ext_pmx)),
    ]))
    canaries = (b"SecretVaultM11Tex", b"SecretModelM11Tex", b"SecretMapM11Tex")

    # assets reports "lambert2" as "missing" (NOT "unsafe external texture")
    inv = cli("--pmx-map", map_path, "assets", pmm_path, 932, canaries=canaries)
    tex_states = {t["file"]: t["status"] for t in inv["actors"][0]["candidate"]["textures"]}
    assert tex_states["white.bmp"] == "present", tex_states
    assert tex_states["lambert2"] == "missing", tex_states
    assert tex_states["absent.png"] == "missing", tex_states

    # Default inspect and import reject with "missing dependency" (NOT "unsafe external texture")
    scope_path = save_json(proj / "scope.json", dict(actor=0, start=0, end=21, tracks=["m0/b0", "m0/f0"], locks=[]))
    blocked_book = proj / "blocked.ydlp"

    err_insp = cli("--pmx-map", map_path, "inspect", pmm_path, 932, error="missing dependency", canaries=canaries)
    assert "unsafe external texture" not in err_message(err_insp).lower(), err_insp
    err_imp = cli(
        "--pmx-map", map_path, "import", pmm_path, 932, scope_path, blocked_book,
        error="missing dependency",
        canaries=canaries,
    )
    assert "unsafe external texture" not in err_message(err_imp).lower(), err_imp
    assert not blocked_book.exists()

    # inspect --allow-missing-dependencies and import --allow-missing-dependencies succeed!
    insp_ok = cli(
        "--pmx-map", map_path, "inspect", pmm_path, 932, "--allow-missing-dependencies",
        canaries=canaries,
    )
    assert insp_ok["actors"][0]["index"] == 0, insp_ok

    book_path = proj / "allowed.ydlp"
    cli(
        "--pmx-map", map_path, "import", pmm_path, 932, scope_path, book_path, "--allow-missing-dependencies",
        canaries=canaries,
    )
    assert book_path.is_file()

    # Downstream: info, feedback summary, splice-preview/splice-apply, observe, pma-classify, render-frames
    info_res = cli("--pmx-map", map_path, "info", book_path, canaries=canaries)
    rev0 = info_res["revision"]
    assert rev0, info_res

    fb_res = cli("--pmx-map", map_path, "feedback", "summary", book_path, canaries=canaries)
    assert fb_res["ok"] is True and fb_res["data"]["revision"] == rev0, fb_res

    sp_req = save_json(proj / "splice.json", dict(
        actor=0,
        modelSha256=pmx_sha,
        revision=rev0,
        sampleBudget=4000,
        operations=[dict(track="m0/f0", action="insert", frame=10, value=0.5)],
    ))
    sp_prev = cli("--pmx-map", map_path, "splice-preview", book_path, sp_req, canaries=canaries)
    book_spliced = proj / "spliced.ydlp"
    assert cli(
        "--pmx-map", map_path, "splice-apply", book_path, sp_req, sp_prev["token"], book_spliced,
        canaries=canaries,
    ) == sp_prev

    obs_res = cli(
        "--pmx-map", map_path, "observe", book_spliced,
        save_json(proj / "obs.json", dict(actor=0, tracks=["m0/b0", "m0/f0"], start=0, end=20)),
        canaries=canaries,
    )
    assert obs_res["traces"], obs_res

    cls_res = cli("--pmx-map", map_path, "pma-classify", book_spliced, canaries=canaries)
    assert cls_res["canExport"] is True and cls_res["issues"] == [], cls_res

    rf_dir = proj / "frames_allowed_missing"
    rf_res = cli(
        "--pmx-map", map_path, "render-frames", book_spliced,
        save_json(proj / "rf_missing.json", dict(
            frames=[0, 10], width=128, height=128, physicsMode="off", allowMissingDependencies=True,
        )),
        rf_dir,
        canaries=canaries,
    )
    assert_render_frames_result(rf_res, rf_dir, [0, 10], 128, 128)

    pma_out = proj / "allowed_missing.pma"
    exp_res = cli(
        "--pmx-map", map_path, "export-pma", book_spliced, pma_out,
        "--allow-missing-dependencies", "--verify",
        canaries=canaries,
    )
    assert exp_res["verified"] is True and exp_res["skippedTextureCount"] == 2, exp_res
    assert all(s["reason"] == "missing" for s in exp_res["skippedTextures"]), exp_res["skippedTextures"]

    # R1 #3c: CLI render-morph-sheet on .ydlp imported with --allow-missing-dependencies
    #   - omitted allowMissingDependencies -> inherits tolerance and SUCCEEDS
    #   - explicit allowMissingDependencies=False -> FAILS atomically
    ms_inherit_dir = proj / "morph_sheet_inherit_missing"
    res_ms_inherit = cli(
        "--pmx-map", map_path, "render-morph-sheet", book_path,
        save_json(proj / "req_ms_omit.json", dict(actor=0, tileSize=128)),
        ms_inherit_dir,
        canaries=canaries,
    )
    assert res_ms_inherit["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res_ms_inherit
    assert res_ms_inherit["physicsBackend"] == "off", res_ms_inherit
    assert (ms_inherit_dir / "morph-sheet.json").is_file()
    page_ms = res_ms_inherit["pages"][0]
    assert_png_valid(
        ms_inherit_dir / page_ms["file"],
        expected_size=(page_ms["width"], page_ms["height"]),
        expected_sha256=page_ms["sha256"],
    )

    ms_deny_dir = proj / "morph_sheet_deny_missing"
    cli(
        "--pmx-map", map_path, "render-morph-sheet", book_path,
        save_json(proj / "req_ms_false.json", dict(actor=0, tileSize=128, allowMissingDependencies=False)),
        ms_deny_dir,
        error="",
        canaries=canaries,
    )
    assert not ms_deny_dir.exists()
    passed("Suite 3a: extensionless missing 'lambert2' + --allow-missing-dependencies + render-morph-sheet inheritance succeed end-to-end")

    # 3b. Creating/mutating "absent.png" after import --allow-missing-dependencies triggers "changed dependency"
    (vault / "absent.png").write_bytes(WHITE_BMP)
    cli("--pmx-map", map_path, "info", book_path, error="changed dependency", canaries=canaries)
    cli("--pmx-map", map_path, "info", book_spliced, error="changed dependency", canaries=canaries)
    passed("Suite 3b: creating previously missing 'absent.png' triggers 'changed dependency' on info")

    # 3c. Security negatives (with canaries, zero leak):
    #     (i) existing extensionless file "lambert2" on disk
    #     (ii) non-existent "evil.txt"
    #     (iii) "../lambert2" path traversal
    sec_cases = [
        ("existing_extensionless", ("white.bmp", "lambert2"), True, True, "lambert2"),
        ("missing_evil_txt", ("white.bmp", "evil.txt"), False, True, "evil.txt"),
        ("traversal_lambert2", ("white.bmp", "../lambert2"), False, False, "lambert2"),
    ]
    for tag, tex_tuple, create_lambert2, check_pma_unsafe, expected_asset_key in sec_cases:
        sv = d / f"SecretSecVault_{tag}"
        sv.mkdir()
        (sv / "white.bmp").write_bytes(WHITE_BMP)
        extra_canaries: list[bytes] = [
            f"SecretSecVault_{tag}".encode(),
            f"SecretSecModel_{tag}".encode(),
            f"SecretSecMap_{tag}".encode(),
        ]
        if create_lambert2:
            payload_canary = b"SECRET_EXTENSIONLESS_EXFIL_M11"
            (sv / "lambert2").write_bytes(payload_canary)
            extra_canaries.append(payload_canary)
        spmx = sv / f"SecretSecModel_{tag}.pmx"
        spmx.write_bytes(build_multi_tex_pmx(f"SecRig_{tag}", tex_tuple))

        sproj = d / f"proj_sec_{tag}"
        sproj.mkdir()
        spmm = sproj / "sec.pmm"
        spmm.write_bytes(build_pmm_v2(
            [dict(index=0, name=f"SecRig_{tag}", pmx_path="absent/sec.pmx", bone_names=["root"], morph_names=["smile"])],
            last_frame=10,
        ))
        srec = cli("assets", spmm, 932)["actors"][0]["record"]
        smap = save_json(d / f"SecretSecMap_{tag}.json", dict(actors=[
            dict(actor=0, record=srec, file=str(spmx)),
        ]))
        sscope = save_json(sproj / "scope.json", dict(actor=0, start=0, end=11, tracks=["m0/b0"], locks=[]))
        sbook = sproj / "blocked.ydlp"
        scanaries = tuple(extra_canaries)

        sinv = cli("--pmx-map", smap, "assets", spmm, 932, canaries=scanaries)
        stex = {t["file"]: t["status"] for t in sinv["actors"][0]["candidate"]["textures"]}
        assert stex[expected_asset_key] == "unsafe external texture", (tag, stex)

        cli("--pmx-map", smap, "inspect", spmm, 932, error="unsafe external texture", canaries=scanaries)
        cli(
            "--pmx-map", smap, "inspect", spmm, 932, "--allow-missing-dependencies",
            error="unsafe external texture",
            canaries=scanaries,
        )
        cli(
            "--pmx-map", smap, "import", spmm, 932, sscope, sbook, "--allow-missing-dependencies",
            error="unsafe external texture",
            canaries=scanaries,
        )
        assert not sbook.exists()

        if check_pma_unsafe:
            scls = cli("--pmx-map", smap, "pma-classify", spmm, 932, canaries=scanaries)
            assert scls["canExport"] is False, (tag, scls)
            assert any("unsafe non-texture" in iss.lower() for iss in scls["issues"]), (tag, scls["issues"])
            spma = sproj / "blocked.pma"
            cli(
                "--pmx-map", smap, "export-pma", spmm, 932, spma, "--allow-missing-dependencies",
                error="unsafe external texture",
                canaries=scanaries,
            )
            assert not spma.exists()
    passed("Suite 3c: security negatives (existing extensionless 'lambert2', non-existent 'evil.txt', '../lambert2') strictly reject with zero leaks")

    # R1 #3a: Local PMX (no --pmx-map) with existing extensionless "lambert2" and existing "lambert2.exe"
    # MUST reject across inspect, import, pma-classify, export-pma, and render-frames EVEN WITH allow-missing-dependencies!
    local_unsafe_cases = [
        ("local_existing_lambert2", "lambert2", b"LOCAL_EXTLESS_CANARY_M11"),
        ("local_existing_exe", "lambert2.exe", b"MZ_LOCAL_EXE_CANARY_M11"),
    ]
    for tag, bad_fname, bad_bytes in local_unsafe_cases:
        ld = d / tag
        ld.mkdir()
        (ld / "white.bmp").write_bytes(WHITE_BMP)
        (ld / bad_fname).write_bytes(bad_bytes)
        lpmx = ld / f"{tag}.pmx"
        lpmx.write_bytes(build_multi_tex_pmx(f"LocalUnsafe_{tag}", ("white.bmp", bad_fname)))
        lpmm = ld / f"{tag}.pmm"
        lpmm.write_bytes(build_pmm_v2(
            [dict(index=0, name=f"LocalUnsafe_{tag}", pmx_path=lpmx.name, bone_names=["root"], morph_names=["smile"])],
            last_frame=10,
        ))
        lscope = save_json(ld / "scope.json", dict(actor=0, start=0, end=11, tracks=["m0/b0"], locks=[]))
        lbook = ld / "blocked.ydlp"
        lpma = ld / "blocked.pma"
        lrf_req = save_json(ld / "rf_allow.json", dict(frames=[0], width=128, height=128, physicsMode="off", allowMissingDependencies=True))
        lrf_dir = ld / "blocked_frames"

        cli("inspect", lpmm, 932, error="")
        cli("inspect", lpmm, 932, "--allow-missing-dependencies", error="")
        cli("import", lpmm, 932, lscope, lbook, "--allow-missing-dependencies", error="")
        assert not lbook.exists()

        lcls = cli("pma-classify", lpmm, 932)
        assert lcls["canExport"] is False and len(lcls["issues"]) > 0, (tag, lcls)

        cli("export-pma", lpmm, 932, lpma, "--allow-missing-dependencies", error="")
        assert not lpma.exists()
        cli("render-frames", lpmm, 932, lrf_req, lrf_dir, error="")
        assert not lrf_dir.exists()
    passed("Suite 3d: local PMX with existing 'lambert2' / 'lambert2.exe' strictly rejects even with --allow-missing-dependencies")

    # R1 #3b: External PMX unsafe tokens (CON, ../lambert2, C:\lambert2, sub\..\lambert2, lambert2.)
    # MUST reject across pma-classify, export-pma --allow-missing-dependencies, and render-frames (allowMissingDependencies=true) with zero path leaks!
    ext_unsafe_tokens = [
        ("reserved_con", "CON"),
        ("parent_traversal", "../lambert2"),
        ("abs_drive", r"C:\lambert2"),
        ("mid_traversal", r"sub\..\lambert2"),
        ("trailing_dot", "lambert2."),
    ]
    for tag, bad_token in ext_unsafe_tokens:
        uv = d / f"SecretUnsafeVault_{tag}"
        uv.mkdir()
        (uv / "white.bmp").write_bytes(WHITE_BMP)
        upmx = uv / f"SecretUnsafeModel_{tag}.pmx"
        upmx.write_bytes(build_multi_tex_pmx(f"ExtUnsafe_{tag}", ("white.bmp", bad_token)))

        uproj = d / f"proj_unsafe_{tag}"
        uproj.mkdir()
        upmm = uproj / "unsafe.pmm"
        upmm.write_bytes(build_pmm_v2(
            [dict(index=0, name=f"ExtUnsafe_{tag}", pmx_path="absent/unsafe.pmx", bone_names=["root"], morph_names=["smile"])],
            last_frame=10,
        ))
        urec = cli("assets", upmm, 932)["actors"][0]["record"]
        umap = save_json(d / f"SecretUnsafeMap_{tag}.json", dict(actors=[
            dict(actor=0, record=urec, file=str(upmx)),
        ]))
        urf_req = save_json(uproj / "rf_allow.json", dict(frames=[0], width=128, height=128, physicsMode="off", allowMissingDependencies=True))
        ucanaries = (
            f"SecretUnsafeVault_{tag}".encode(),
            f"SecretUnsafeModel_{tag}".encode(),
            f"SecretUnsafeMap_{tag}".encode(),
            str(uv).encode("utf-8"),
        )
        if tag == "abs_drive":
            ucanaries = (*ucanaries, rb"C:\lambert2")

        ucls = cli("--pmx-map", umap, "pma-classify", upmm, 932, canaries=ucanaries)
        assert ucls["canExport"] is False and len(ucls["issues"]) > 0, (tag, bad_token, ucls)

        upma = uproj / "blocked.pma"
        cli(
            "--pmx-map", umap, "export-pma", upmm, 932, upma, "--allow-missing-dependencies",
            error="",
            canaries=ucanaries,
        )
        assert not upma.exists()

        urf_dir = uproj / "blocked_frames"
        cli(
            "--pmx-map", umap, "render-frames", upmm, 932, urf_req, urf_dir,
            error="",
            canaries=ucanaries,
        )
        assert not urf_dir.exists()
    passed("Suite 3e: external PMX unsafe tokens (CON, ../lambert2, C:\\lambert2, sub\\..\\lambert2, lambert2.) strictly reject across pma-classify/export-pma/render-frames with zero leaks")

    # R2 #1 (Critic R2 P0 & Challenger R2 #1): render-morph-sheet texture security across
    # standalone .pmx, local raw .pmm, AND external --pmx-map raw .pmm!
    ms_sec_root = d / "s3f_morph_sheet_sec"
    ms_sec_root.mkdir()
    req_ms_pmx_omit = save_json(ms_sec_root / "req_pmx_omit.json", dict(tileSize=128))
    req_ms_pmx_allow = save_json(ms_sec_root / "req_pmx_allow.json", dict(tileSize=128, allowMissingDependencies=True))
    req_ms_pmm_omit = save_json(ms_sec_root / "req_pmm_omit.json", dict(actor=0, tileSize=128))
    req_ms_pmm_allow = save_json(ms_sec_root / "req_pmm_allow.json", dict(actor=0, tileSize=128, allowMissingDependencies=True))

    # (i) Existing disallowed files: lambert2, lambert2.exe, secret.txt
    #     Tested with BOTH allowMissingDependencies omitted AND True across standalone .pmx, local .pmm, and external --pmx-map .pmm
    ms_existing_cases = [
        ("existing_lambert2", "lambert2", b"SECRET_MS_LAMBERT2_R2_CANARY"),
        ("existing_exe", "lambert2.exe", b"MZ_SECRET_MS_EXE_R2_CANARY"),
        ("existing_txt", "secret.txt", b"SECRET_MS_TXT_R2_CANARY"),
    ]
    for tag, bad_fname, payload_canary in ms_existing_cases:
        # Local dir (used for standalone .pmx and local raw .pmm)
        ld = ms_sec_root / f"loc_{tag}"
        ld.mkdir()
        (ld / "white.bmp").write_bytes(WHITE_BMP)
        (ld / bad_fname).write_bytes(payload_canary)
        lpmx = ld / f"loc_{tag}.pmx"
        lpmx.write_bytes(build_multi_tex_pmx(f"MsLoc_{tag}", ("white.bmp", bad_fname)))
        lpmm = ld / f"loc_{tag}.pmm"
        lpmm.write_bytes(build_pmm_v2(
            [dict(index=0, name=f"MsLoc_{tag}", pmx_path=lpmx.name, bone_names=["root"], morph_names=["smile"])],
            last_frame=10,
        ))
        loc_canaries = (payload_canary,)
        for req_tag, r_pmx, r_pmm in (("omit", req_ms_pmx_omit, req_ms_pmm_omit), ("allow", req_ms_pmx_allow, req_ms_pmm_allow)):
            out_pmx = ld / f"blk_pmx_{req_tag}"
            cli("render-morph-sheet", lpmx, r_pmx, out_pmx, error="", canaries=loc_canaries)
            assert not out_pmx.exists()
            out_pmm = ld / f"blk_pmm_{req_tag}"
            cli("render-morph-sheet", lpmm, 932, r_pmm, out_pmm, error="", canaries=loc_canaries)
            assert not out_pmm.exists()

        # External --pmx-map raw .pmm
        ev = ms_sec_root / f"SecretMsVault_{tag}"
        ev.mkdir()
        (ev / "white.bmp").write_bytes(WHITE_BMP)
        (ev / bad_fname).write_bytes(payload_canary)
        epmx = ev / f"SecretMsModel_{tag}.pmx"
        epmx.write_bytes(build_multi_tex_pmx(f"MsExt_{tag}", ("white.bmp", bad_fname)))
        ep = ms_sec_root / f"ext_proj_{tag}"
        ep.mkdir()
        epmm = ep / "ext.pmm"
        epmm.write_bytes(build_pmm_v2(
            [dict(index=0, name=f"MsExt_{tag}", pmx_path="absent/ext.pmx", bone_names=["root"], morph_names=["smile"])],
            last_frame=10,
        ))
        erec = cli("assets", epmm, 932)["actors"][0]["record"]
        emap = save_json(ms_sec_root / f"SecretMsMap_{tag}.json", dict(actors=[
            dict(actor=0, record=erec, file=str(epmx)),
        ]))
        ext_canaries = (
            payload_canary,
            f"SecretMsVault_{tag}".encode(),
            f"SecretMsModel_{tag}".encode(),
            f"SecretMsMap_{tag}".encode(),
            str(ev).encode("utf-8"),
        )
        for req_tag, r_pmm in (("omit", req_ms_pmm_omit), ("allow", req_ms_pmm_allow)):
            out_ext = ep / f"blk_ext_{req_tag}"
            cli("--pmx-map", emap, "render-morph-sheet", epmm, 932, r_pmm, out_ext, error="", canaries=ext_canaries)
            assert not out_ext.exists()

    # (ii) Unsafe tokens (with allowMissingDependencies=True): CON, ../lambert2, C:\lambert2, sub\..\lambert2, lambert2., missing evil.txt
    ms_token_cases = [
        ("tok_con", "CON"),
        ("tok_parent_extless", "../lambert2"),
        ("tok_abs_drive", r"C:\lambert2"),
        ("tok_mid_trav", r"sub\..\lambert2"),
        ("tok_trail_dot", "lambert2."),
        ("tok_missing_txt", "evil.txt"),
    ]
    for tag, bad_token in ms_token_cases:
        # Local standalone .pmx + local raw .pmm
        ld = ms_sec_root / f"loc_{tag}"
        ld.mkdir()
        (ld / "white.bmp").write_bytes(WHITE_BMP)
        lpmx = ld / f"loc_{tag}.pmx"
        lpmx.write_bytes(build_multi_tex_pmx(f"MsTokLoc_{tag}", ("white.bmp", bad_token)))
        lpmm = ld / f"loc_{tag}.pmm"
        lpmm.write_bytes(build_pmm_v2(
            [dict(index=0, name=f"MsTokLoc_{tag}", pmx_path=lpmx.name, bone_names=["root"], morph_names=["smile"])],
            last_frame=10,
        ))
        out_pmx = ld / "blk_pmx"
        cli("render-morph-sheet", lpmx, req_ms_pmx_allow, out_pmx, error="")
        assert not out_pmx.exists()
        out_pmm = ld / "blk_pmm"
        cli("render-morph-sheet", lpmm, 932, req_ms_pmm_allow, out_pmm, error="")
        assert not out_pmm.exists()

        # External --pmx-map raw .pmm
        ev = ms_sec_root / f"SecretMsTokVault_{tag}"
        ev.mkdir()
        (ev / "white.bmp").write_bytes(WHITE_BMP)
        epmx = ev / f"SecretMsTokModel_{tag}.pmx"
        epmx.write_bytes(build_multi_tex_pmx(f"MsTokExt_{tag}", ("white.bmp", bad_token)))
        ep = ms_sec_root / f"ext_proj_{tag}"
        ep.mkdir()
        epmm = ep / "ext.pmm"
        epmm.write_bytes(build_pmm_v2(
            [dict(index=0, name=f"MsTokExt_{tag}", pmx_path="absent/ext.pmx", bone_names=["root"], morph_names=["smile"])],
            last_frame=10,
        ))
        erec = cli("assets", epmm, 932)["actors"][0]["record"]
        emap = save_json(ms_sec_root / f"SecretMsTokMap_{tag}.json", dict(actors=[
            dict(actor=0, record=erec, file=str(epmx)),
        ]))
        ext_canaries = (
            f"SecretMsTokVault_{tag}".encode(),
            f"SecretMsTokModel_{tag}".encode(),
            f"SecretMsTokMap_{tag}".encode(),
            str(ev).encode("utf-8"),
        )
        if tag == "tok_abs_drive":
            ext_canaries = (*ext_canaries, rb"C:\lambert2")
        out_ext = ep / "blk_ext"
        cli("--pmx-map", emap, "render-morph-sheet", epmm, 932, req_ms_pmm_allow, out_ext, error="", canaries=ext_canaries)
        assert not out_ext.exists()

    # (iii) External --pmx-map ../outside.png strictly rejected across pma-classify, export-pma, render-frames, AND render-morph-sheet even with allowMissingDependencies=True!
    out_png_parent = ms_sec_root / "SecretOutsideParentR2"
    out_png_parent.mkdir()
    (out_png_parent / "outside.png").write_bytes(WHITE_BMP)
    ev_out = out_png_parent / "SecretMsOutsideVaultR2"
    ev_out.mkdir()
    (ev_out / "white.bmp").write_bytes(WHITE_BMP)
    epmx_out = ev_out / "SecretMsOutsideModelR2.pmx"
    epmx_out.write_bytes(build_multi_tex_pmx("MsExtOutsidePng", ("white.bmp", "../outside.png")))
    ep_out = ms_sec_root / "ext_proj_outside_png"
    ep_out.mkdir()
    epmm_out = ep_out / "ext_outside.pmm"
    epmm_out.write_bytes(build_pmm_v2(
        [dict(index=0, name="MsExtOutsidePng", pmx_path="absent/ext.pmx", bone_names=["root"], morph_names=["smile"])],
        last_frame=10,
    ))
    erec_out = cli("assets", epmm_out, 932)["actors"][0]["record"]
    emap_out = save_json(ms_sec_root / "SecretMsOutsideMapR2.json", dict(actors=[
        dict(actor=0, record=erec_out, file=str(epmx_out)),
    ]))
    out_canaries = (
        b"SecretOutsideParentR2",
        b"SecretMsOutsideVaultR2",
        b"SecretMsOutsideModelR2",
        b"SecretMsOutsideMapR2",
        str(ev_out).encode("utf-8"),
    )
    cls_ext_out = cli("--pmx-map", emap_out, "pma-classify", epmm_out, 932, canaries=out_canaries)
    assert cls_ext_out["canExport"] is False and len(cls_ext_out["issues"]) > 0, cls_ext_out
    pma_ext_out = ep_out / "blk_outside.pma"
    cli("--pmx-map", emap_out, "export-pma", epmm_out, 932, pma_ext_out, "--allow-missing-dependencies", error="", canaries=out_canaries)
    assert not pma_ext_out.exists()
    rf_req_out = save_json(ep_out / "rf_allow.json", dict(frames=[0], width=128, height=128, physicsMode="off", allowMissingDependencies=True))
    rf_ext_out = ep_out / "blk_rf_outside"
    cli("--pmx-map", emap_out, "render-frames", epmm_out, 932, rf_req_out, rf_ext_out, error="", canaries=out_canaries)
    assert not rf_ext_out.exists()
    ms_ext_out = ep_out / "blk_ms_outside"
    cli("--pmx-map", emap_out, "render-morph-sheet", epmm_out, 932, req_ms_pmm_allow, ms_ext_out, error="", canaries=out_canaries)
    assert not ms_ext_out.exists()
    passed("Suite 3f: render-morph-sheet texture security strictly rejects existing disallowed files, unsafe tokens, and external ../outside.png across .pmx / local .pmm / external --pmx-map .pmm")

    # R2 #4 (Challenger R2 #4): Directory with allowed texture extension (dir_tex.bmp) inside modelDir
    # MUST reject across inspect, pma-classify, export-pma --allow-missing-dependencies, render-frames, and render-morph-sheet!
    dir_tex_root = d / "s3g_dir_tex_bmp"
    dir_tex_root.mkdir()
    # Local modelDir with subdirectory dir_tex.bmp
    dt_loc = dir_tex_root / "local_dir_tex"
    dt_loc.mkdir()
    (dt_loc / "white.bmp").write_bytes(WHITE_BMP)
    (dt_loc / "dir_tex.bmp").mkdir()
    dt_lpmx = dt_loc / "dir_tex_loc.pmx"
    dt_lpmx.write_bytes(build_multi_tex_pmx("DirTexLoc", ("white.bmp", "dir_tex.bmp")))
    dt_lpmm = dt_loc / "dir_tex_loc.pmm"
    dt_lpmm.write_bytes(build_pmm_v2(
        [dict(index=0, name="DirTexLoc", pmx_path=dt_lpmx.name, bone_names=["root"], morph_names=["smile"])],
        last_frame=10,
    ))
    dt_rf_req = save_json(dt_loc / "rf_allow.json", dict(frames=[0], width=128, height=128, physicsMode="off", allowMissingDependencies=True))
    cli("inspect", dt_lpmm, 932, error="")
    cli("inspect", dt_lpmm, 932, "--allow-missing-dependencies", error="")
    dt_lcls = cli("pma-classify", dt_lpmm, 932)
    assert dt_lcls["canExport"] is False and len(dt_lcls["issues"]) > 0, dt_lcls
    dt_lpma = dt_loc / "blk.pma"
    cli("export-pma", dt_lpmm, 932, dt_lpma, "--allow-missing-dependencies", error="")
    assert not dt_lpma.exists()
    dt_lrf = dt_loc / "blk_rf"
    cli("render-frames", dt_lpmm, 932, dt_rf_req, dt_lrf, error="")
    assert not dt_lrf.exists()
    dt_lms_pmx = dt_loc / "blk_ms_pmx"
    cli("render-morph-sheet", dt_lpmx, req_ms_pmx_allow, dt_lms_pmx, error="")
    assert not dt_lms_pmx.exists()
    dt_lms_pmm = dt_loc / "blk_ms_pmm"
    cli("render-morph-sheet", dt_lpmm, 932, req_ms_pmm_allow, dt_lms_pmm, error="")
    assert not dt_lms_pmm.exists()

    # External --pmx-map vault with subdirectory dir_tex.bmp (zero canary/path leaks)
    dt_ev = dir_tex_root / "SecretDirTexVaultR2"
    dt_ev.mkdir()
    (dt_ev / "white.bmp").write_bytes(WHITE_BMP)
    (dt_ev / "dir_tex.bmp").mkdir()
    dt_epmx = dt_ev / "SecretDirTexModelR2.pmx"
    dt_epmx.write_bytes(build_multi_tex_pmx("DirTexExt", ("white.bmp", "dir_tex.bmp")))
    dt_ep = dir_tex_root / "ext_proj_dir_tex"
    dt_ep.mkdir()
    dt_epmm = dt_ep / "dir_tex_ext.pmm"
    dt_epmm.write_bytes(build_pmm_v2(
        [dict(index=0, name="DirTexExt", pmx_path="absent/dir_tex.pmx", bone_names=["root"], morph_names=["smile"])],
        last_frame=10,
    ))
    dt_erec = cli("assets", dt_epmm, 932)["actors"][0]["record"]
    dt_emap = save_json(dir_tex_root / "SecretDirTexMapR2.json", dict(actors=[
        dict(actor=0, record=dt_erec, file=str(dt_epmx)),
    ]))
    dt_canaries = (
        b"SecretDirTexVaultR2",
        b"SecretDirTexModelR2",
        b"SecretDirTexMapR2",
        str(dt_ev).encode("utf-8"),
    )
    cli("--pmx-map", dt_emap, "inspect", dt_epmm, 932, "--allow-missing-dependencies", error="", canaries=dt_canaries)
    dt_ecls = cli("--pmx-map", dt_emap, "pma-classify", dt_epmm, 932, canaries=dt_canaries)
    assert dt_ecls["canExport"] is False and len(dt_ecls["issues"]) > 0, dt_ecls
    dt_epma = dt_ep / "blk.pma"
    cli("--pmx-map", dt_emap, "export-pma", dt_epmm, 932, dt_epma, "--allow-missing-dependencies", error="", canaries=dt_canaries)
    assert not dt_epma.exists()
    dt_erf = dt_ep / "blk_rf"
    cli("--pmx-map", dt_emap, "render-frames", dt_epmm, 932, dt_rf_req, dt_erf, error="", canaries=dt_canaries)
    assert not dt_erf.exists()
    dt_ems = dt_ep / "blk_ms"
    cli("--pmx-map", dt_emap, "render-morph-sheet", dt_epmm, 932, req_ms_pmm_allow, dt_ems, error="", canaries=dt_canaries)
    assert not dt_ems.exists()
    passed("Suite 3g: existing directory named 'dir_tex.bmp' inside modelDir rejected across inspect/pma-classify/export-pma/render-frames/render-morph-sheet (local & external)")


# =====================================================================
# SUITE 4: Auto Safe Short VMD Header for render-frames & Accurate Option Hints
# =====================================================================
def suite_4_auto_safe_vmd_header_and_hints():
    d = out / "s4_long_header"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    long_name = "LongModelNameExceeding20Bytes"
    assert len(long_name.encode("cp932")) > 20
    overlong_explicit = "ExplicitOverlongHeader25B"
    assert len(overlong_explicit.encode("cp932")) == 25

    bv, bf = box_geometry_uv(-1.0, 1.0, 0.0, 5.0, -1.0, 1.0, bone_idx=0)
    (d / "long_name.pmx").write_bytes(build_pmx(
        name=long_name,
        english_name=long_name,
        vertices=bv,
        faces=bf,
        bones=[("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")],
    ))
    pmm_long = d / "long_name.pmm"
    pmm_long.write_bytes(build_pmm_v2(
        [dict(index=0, name=long_name, pmx_path="long_name.pmx", bone_names=["root"])],
        last_frame=10,
    ))

    # Import into .ydlp as well so we verify both .pmm and .ydlp render-frames paths
    scope_l = save_json(d / "scope.json", dict(actor=0, start=0, end=11, tracks=["m0/b0"], locks=[]))
    book_long = d / "long_name.ydlp"
    cli("import", pmm_long, 932, scope_l, book_long)

    # 4a. render-frames succeeds WITHOUT passing modelHeaders (both .pmm and .ydlp)
    rf_no_hdr = save_json(d / "rf_no_hdr.json", dict(frames=[0], width=128, height=128, physicsMode="off"))
    rf_pmm_dir = d / "frames_pmm_auto_hdr"
    res_pmm = cli("render-frames", pmm_long, 932, rf_no_hdr, rf_pmm_dir)
    assert_render_frames_result(res_pmm, rf_pmm_dir, [0], 128, 128)

    rf_ydlp_dir = d / "frames_ydlp_auto_hdr"
    res_ydlp = cli("render-frames", book_long, rf_no_hdr, rf_ydlp_dir)
    assert_render_frames_result(res_ydlp, rf_ydlp_dir, [0], 128, 128)

    # 4b. render-frames with explicit 25-byte modelHeaders rejects mentioning "modelHeaders" (NOT "--model-header")
    rf_bad_hdr = save_json(d / "rf_bad_hdr.json", dict(
        frames=[0],
        width=128,
        height=128,
        physicsMode="off",
        modelHeaders={"0": overlong_explicit},
    ))
    blocked_rf_pmm = d / "frames_blocked_pmm"
    err_rf_pmm = cli("render-frames", pmm_long, 932, rf_bad_hdr, blocked_rf_pmm, error="modelHeaders")
    assert "--model-header" not in err_message(err_rf_pmm), err_rf_pmm
    assert not blocked_rf_pmm.exists()

    blocked_rf_ydlp = d / "frames_blocked_ydlp"
    err_rf_ydlp = cli("render-frames", book_long, rf_bad_hdr, blocked_rf_ydlp, error="modelHeaders")
    assert "--model-header" not in err_message(err_rf_ydlp), err_rf_ydlp
    assert not blocked_rf_ydlp.exists()

    # 4c. export-pma without --model-header STILL rejects mentioning "--model-header"
    cls_long = cli("pma-classify", pmm_long, 932)
    assert cls_long["canExport"] is False and cls_long["actors"][0]["vmdHeaderFits20Bytes"] is False, cls_long
    assert any("--model-header" in iss for iss in cls_long["issues"]), cls_long["issues"]

    blocked_pma = d / "blocked_long.pma"
    cli("export-pma", pmm_long, 932, blocked_pma, error="--model-header")
    assert not blocked_pma.exists()

    # Positive control: export-pma WITH --model-header succeeds
    ok_pma = d / "ok_short_header.pma"
    exp_ok = cli("export-pma", pmm_long, 932, ok_pma, "--model-header", "0=ShortM11", "--verify")
    assert exp_ok["verified"] is True and ok_pma.is_file(), exp_ok

    # R1 #4: Multi-actor shared-long-prefix auto VMD headers (identical 25-byte prefix, differing only at last char)
    shared_prefix = "SharedPrefixLongModelName"
    assert len(shared_prefix.encode("cp932")) == 25
    name_a = shared_prefix + "A"
    name_b = shared_prefix + "B"
    va, fa = box_geometry_uv(-2.5, -0.5, 0.0, 4.0, -1.0, 1.0, bone_idx=0)
    vb, fb = box_geometry_uv(0.5, 2.5, 0.0, 4.0, -1.0, 1.0, bone_idx=0)
    (d / "shared_a.pmx").write_bytes(build_pmx(
        name=name_a, english_name=name_a, vertices=va, faces=fa,
        bones=[("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")],
    ))
    (d / "shared_b.pmx").write_bytes(build_pmx(
        name=name_b, english_name=name_b, vertices=vb, faces=fb,
        bones=[("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")],
    ))
    pmm_duo = d / "shared_prefix_duo.pmm"
    pmm_duo.write_bytes(build_pmm_v2(
        [
            dict(index=0, name=name_a, pmx_path="shared_a.pmx", bone_names=["root"]),
            dict(index=1, name=name_b, pmx_path="shared_b.pmx", bone_names=["root"]),
        ],
        last_frame=10,
    ))
    rf_duo_pmm_dir = d / "frames_duo_pmm"
    res_duo_pmm = cli("render-frames", pmm_duo, 932, rf_no_hdr, rf_duo_pmm_dir)
    assert_render_frames_result(res_duo_pmm, rf_duo_pmm_dir, [0], 128, 128)

    scope_duo = save_json(d / "scope_duo.json", dict(
        actor=0, actors=[0, 1], start=0, end=11, tracks=["m0/b0", "m1/b0"], locks=[],
    ))
    book_duo = d / "shared_prefix_duo.ydlp"
    cli("import", pmm_duo, 932, scope_duo, book_duo)
    rf_duo_ydlp_dir = d / "frames_duo_ydlp"
    res_duo_ydlp = cli("render-frames", book_duo, rf_no_hdr, rf_duo_ydlp_dir)
    assert_render_frames_result(res_duo_ydlp, rf_duo_ydlp_dir, [0], 128, 128)
    passed("Suite 4: render-frames auto-synthesizes safe short VMD headers (single & multi-actor shared-prefix), rejects overlong modelHeaders with accurate hint, export-pma keeps --model-header requirement")


# =====================================================================
# SUITE 5: Cross-Ecosystem MorphSafety Blink / Smile / Comic-Decal Calibration
# =====================================================================
def build_merged_face_pmx() -> bytes:
    """Synthetic merged-Face PMX (eyeMaterials.Count == 0, single 'Face' material)."""
    verts, faces = [], []

    def add_part(v_list, f_list):
        base = len(verts)
        verts.extend(v_list)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return list(range(base, base + len(v_list)))

    # Head box (weighted to 頭 bone 1)
    add_part(*box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.80, 0.80, bone_idx=1))

    eye_l = (0.55, 14.55, -0.85)
    eye_r = (-0.55, 14.55, -0.85)

    # Curved-arch eyelid strips (2x6 = 12v per side)
    arch_xs_rel = [-0.20, -0.12, -0.04, 0.04, 0.12, 0.20]
    arch_L = add_part(*strip_front([eye_l[0] + x for x in arch_xs_rel], eye_l[1] - 0.16, eye_l[1] + 0.16, -0.84, bone_idx=1))
    arch_R = add_part(*strip_front([eye_r[0] + x for x in arch_xs_rel], eye_r[1] - 0.16, eye_r[1] + 0.16, -0.84, bone_idx=1))

    # Disconnected 1D vertical blink islands (2x4 = 8v per side)
    v1d_xs_rel = [-0.18, -0.06, 0.06, 0.18]
    v1d_L = add_part(*strip_front([eye_l[0] + x for x in v1d_xs_rel], eye_l[1] - 0.11, eye_l[1] + 0.11, -0.845, bone_idx=1))
    v1d_R = add_part(*strip_front([eye_r[0] + x for x in v1d_xs_rel], eye_r[1] - 0.11, eye_r[1] + 0.11, -0.845, bone_idx=1))

    # Open-eye iris disks (17v per side on the same merged 'Face' material, weighted to 頭)
    iris_L = add_part(*disk_front(*eye_l, 0.15, 16, bone_idx=1))
    iris_R = add_part(*disk_front(*eye_r, 0.15, 16, bone_idx=1))

    # Overhead 9-vertex collapsed-from-point comic icon (bR = 0.0150, 1 center + 8 ring verts)
    # Placed at (0.45, 15.10, -0.84) so rest position is near eyes (dist ~ 0.56 <= 0.77) and expands 100x upward!
    icon_cx, icon_cy, icon_z = 0.45, 15.10, -0.84
    icon_radius = 0.015 * math.sqrt(9.0 / 8.0)  # exact RMS radius bR = 0.0150
    comic_icon_verts = add_part(*disk_front(icon_cx, icon_cy, icon_z, icon_radius, 8, bone_idx=1))
    assert len(comic_icon_verts) == 9

    materials = [("Face", "Face", (0.96, 0.80, 0.68), 1.0, 0x0D, 0, len(faces) * 3)]
    bones = [
        ("全ての親", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
        ("左目", "Eye_L", eye_l, 1, 0, 0x001A, b""),
        ("右目", "Eye_R", eye_r, 1, 0, 0x001A, b""),
    ]

    def scale_xy(v_indices: list[int], cx: float, cy: float, rx: float, ry: float):
        out_off = []
        for v in v_indices:
            px, py = verts[v][0], verts[v][1]
            out_off.append((v, (rx - 1.0) * (px - cx), (ry - 1.0) * (py - cy), 0.0))
        return out_off

    # Curved-arch blink (rX=0.80, rY=0.45) + 1D vertical blink island (rX=1.0, rY=0.45)
    curved_arch_only = scale_xy(arch_L, eye_l[0], eye_l[1], 0.80, 0.45) + scale_xy(arch_R, eye_r[0], eye_r[1], 0.80, 0.45)
    vertical_1d_only = scale_xy(v1d_L, eye_l[0], eye_l[1], 1.00, 0.45) + scale_xy(v1d_R, eye_r[0], eye_r[1], 1.00, 0.45)
    curved_arch_blink = curved_arch_only + vertical_1d_only

    # Overhead 9-vertex comic icon expanding 100x upward
    comic_icon_off = []
    for v in comic_icon_verts:
        px, py = verts[v][0], verts[v][1]
        comic_icon_off.append((v, 99.0 * (px - icon_cx), 99.0 * (py - icon_cy) + 1.50, 0.0))

    # Open-eye positive controls: shrink (0.40, 0.40), expand (1.25, 1.25), strong 2D collapse (0.45, 0.25)
    pupil_shrink_iso = scale_xy(iris_L, eye_l[0], eye_l[1], 0.40, 0.40) + scale_xy(iris_R, eye_r[0], eye_r[1], 0.40, 0.40)
    pupil_expand_iso = scale_xy(iris_L, eye_l[0], eye_l[1], 1.25, 1.25) + scale_xy(iris_R, eye_r[0], eye_r[1], 1.25, 1.25)
    pupil_collapse_2d = scale_xy(iris_L, eye_l[0], eye_l[1], 0.45, 0.25) + scale_xy(iris_R, eye_r[0], eye_r[1], 0.45, 0.25)

    # R1 #5c: Strong vertical eyelid blink COMBINED with separate connected circular iris island doing 65% isotropic shrink (rX=rY=0.35)
    blink_plus_iris_shrink_65 = (
        curved_arch_blink
        + scale_xy(iris_L, eye_l[0], eye_l[1], 0.35, 0.35)
        + scale_xy(iris_R, eye_r[0], eye_r[1], 0.35, 0.35)
    )

    morphs = [
        ("curved_arch_blink", "curved_arch_blink", 2, 1, curved_arch_blink),
        ("curved_arch_only", "curved_arch_only", 2, 1, curved_arch_only),
        ("vertical_1d_only", "vertical_1d_only", 2, 1, vertical_1d_only),
        ("comic_icon_9v", "comic_icon_9v", 4, 1, comic_icon_off),
        ("pupil_shrink_iso", "pupil_shrink_iso", 2, 1, pupil_shrink_iso),
        ("pupil_expand_iso", "pupil_expand_iso", 2, 1, pupil_expand_iso),
        ("pupil_collapse_2d", "pupil_collapse_2d", 2, 1, pupil_collapse_2d),
        ("blink_plus_iris_shrink_65", "blink_plus_iris_shrink_65", 2, 1, blink_plus_iris_shrink_65),
    ]
    return build_pmx(
        name="MergedFaceCalib",
        english_name="MergedFaceCalib",
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=morphs,
    )


def build_separate_iris_48v_pmx() -> bytes:
    """Synthetic separate-iris PMX (目 48v/side + 白目 + 脸)."""
    verts, faces, materials = [], [], []

    def add_part(v_list, f_list):
        base = len(verts)
        verts.extend(v_list)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return list(range(base, base + len(v_list)))

    eye_l = (0.55, 14.55, -0.85)
    eye_r = (-0.55, 14.55, -0.85)

    # Material 0: 脸 (Face) — head box + upper/lower eyelids (weighted to 頭 bone 1)
    m0_start = len(faces)
    add_part(*box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.80, 0.80, bone_idx=1))
    lid_xs_l = [0.30, 0.46, 0.64, 0.80]
    lid_xs_r = [-0.80, -0.64, -0.46, -0.30]
    eyelid_L_up = add_part(*strip_front(lid_xs_l, 14.70, 14.84, -0.82, bone_idx=1))
    eyelid_L_lo = add_part(*strip_front(lid_xs_l, 14.26, 14.40, -0.82, bone_idx=1))
    eyelid_R_up = add_part(*strip_front(lid_xs_r, 14.70, 14.84, -0.82, bone_idx=1))
    eyelid_R_lo = add_part(*strip_front(lid_xs_r, 14.26, 14.40, -0.82, bone_idx=1))
    materials.append(("脸", "Face", (0.96, 0.80, 0.68), 1.0, 0x0D, 0, (len(faces) - m0_start) * 3))

    # Material 1: 目 (Eye) — 48v/side connected irises weighted to 左目 (2) / 右目 (3)
    m1_start = len(faces)
    iris_L = add_part(*concentric_iris_48v_front(*eye_l, bone_idx=2))
    iris_R = add_part(*concentric_iris_48v_front(*eye_r, bone_idx=3))
    assert len(iris_L) == 48 and len(iris_R) == 48
    materials.append(("目", "Eye", (0.15, 0.35, 0.78), 1.0, 0x0D, 0, (len(faces) - m1_start) * 3))

    # Material 2: 白目 (EyeWhite) — sclera strips weighted to 頭 (1)
    m2_start = len(faces)
    sclera_L = add_part(*strip_front([0.35, 0.48, 0.62, 0.75], 14.43, 14.67, -0.835, bone_idx=1))
    sclera_R = add_part(*strip_front([-0.75, -0.62, -0.48, -0.35], 14.43, 14.67, -0.835, bone_idx=1))
    materials.append(("白目", "EyeWhite", (0.98, 0.98, 0.98), 1.0, 0x0D, 0, (len(faces) - m2_start) * 3))

    bones = [
        ("全ての親", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
        ("左目", "Eye_L", eye_l, 1, 0, 0x001A, b""),
        ("右目", "Eye_R", eye_r, 1, 0, 0x001A, b""),
    ]

    # f0: まばたき (dominant vertical eyelid blink + sclera compress + incidental 8-vertex/side iris fringe)
    fringe_L = iris_L[32:40]  # symmetric top 8 outer-ring vertices (8/48 = 16.7%)
    fringe_R = iris_R[32:40]
    fringe_cy_l = sum(verts[v][1] for v in fringe_L) / len(fringe_L)
    fringe_cy_r = sum(verts[v][1] for v in fringe_R) / len(fringe_R)

    blink_with_fringe = (
        [(v, 0.0, -0.24, 0.0) for v in eyelid_L_up + eyelid_R_up]
        + [(v, 0.0, 0.04, 0.0) for v in eyelid_L_lo + eyelid_R_lo]
        + [(v, 0.0, -0.09, 0.0) for v in sclera_L[4:] + sclera_R[4:]]
        + [(v, 0.0, 0.02, 0.0) for v in sclera_L[:4] + sclera_R[:4]]
        + [(v, -0.35 * (verts[v][0] - eye_l[0]), -0.35 * (verts[v][1] - fringe_cy_l) - 0.04, 0.0) for v in fringe_L]
        + [(v, -0.35 * (verts[v][0] - eye_r[0]), -0.35 * (verts[v][1] - fringe_cy_r) - 0.04, 0.0) for v in fringe_R]
    )

    # f1: full 48-vertex/side isotropic iris shrink (rX=0.50, rY=0.50)
    full_iris_shrink = (
        [(v, -0.50 * (verts[v][0] - eye_l[0]), -0.50 * (verts[v][1] - eye_l[1]), 0.0) for v in iris_L]
        + [(v, -0.50 * (verts[v][0] - eye_r[0]), -0.50 * (verts[v][1] - eye_r[1]), 0.0) for v in iris_R]
    )

    # f2 (R1 #5a): 13% isotropic shrink (rX=rY=0.87) on explicit separate irisMaterials -> MUST flag PUPIL_SCALE_RISK
    iris_shrink_13pct = (
        [(v, -0.13 * (verts[v][0] - eye_l[0]), -0.13 * (verts[v][1] - eye_l[1]), 0.0) for v in iris_L]
        + [(v, -0.13 * (verts[v][0] - eye_r[0]), -0.13 * (verts[v][1] - eye_r[1]), 0.0) for v in iris_R]
    )

    morphs = [
        ("まばたき", "blink", 2, 1, blink_with_fringe),
        ("pupil_shrink_48v", "pupil_shrink_48v", 2, 1, full_iris_shrink),
        ("pupil_shrink_13pct", "pupil_shrink_13pct", 2, 1, iris_shrink_13pct),
    ]
    return build_pmx(
        name="SeparateIris48v",
        english_name="SeparateIris48v",
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=morphs,
    )


def build_swapped_eyes_merged_face_pmx() -> bytes:
    """R1 #5b: Merged-Face PMX with swapped/mirrored eye X coordinates (左目 at -X, 右目 at +X)
    and 60% isotropic pupil shrink (rX=rY=0.40) -> MUST flag PUPIL_SCALE_RISK."""
    verts, faces = [], []

    def add_part(v_list, f_list):
        base = len(verts)
        verts.extend(v_list)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return list(range(base, base + len(v_list)))

    add_part(*box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.80, 0.80, bone_idx=1))
    # Mirrored/swapped eye X coordinates: 左目 at -X (-0.55), 右目 at +X (+0.55)
    eye_l_swapped = (-0.55, 14.55, -0.85)
    eye_r_swapped = (0.55, 14.55, -0.85)
    iris_L = add_part(*disk_front(*eye_l_swapped, 0.15, 16, bone_idx=1))
    iris_R = add_part(*disk_front(*eye_r_swapped, 0.15, 16, bone_idx=1))

    shrink_60 = (
        [(v, -0.60 * (verts[v][0] - eye_l_swapped[0]), -0.60 * (verts[v][1] - eye_l_swapped[1]), 0.0) for v in iris_L]
        + [(v, -0.60 * (verts[v][0] - eye_r_swapped[0]), -0.60 * (verts[v][1] - eye_r_swapped[1]), 0.0) for v in iris_R]
    )

    materials = [("Face", "Face", (0.96, 0.80, 0.68), 1.0, 0x0D, 0, len(faces) * 3)]
    bones = [
        ("全ての親", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
        ("左目", "Eye_L", eye_l_swapped, 1, 0, 0x001A, b""),
        ("右目", "Eye_R", eye_r_swapped, 1, 0, 0x001A, b""),
    ]
    return build_pmx(
        name="SwappedEyesMerged",
        english_name="SwappedEyesMerged",
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=[("swapped_pupil_shrink_60", "swapped_pupil_shrink_60", 2, 1, shrink_60)],
    )


def build_origin_manpu_decal_pmx() -> bytes:
    """R1 #5d: Overhead 9-vertex comic decal collapsed at exact world origin (0, 0, 0) on its own
    non-Face 'manpu' material -> MUST classify isHeadRelevant=true, SPARSE_HEAD_OVERLAY, 0 PUPIL_SCALE_RISK."""
    verts, faces, materials = [], [], []

    def add_part(v_list, f_list):
        base = len(verts)
        verts.extend(v_list)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return list(range(base, base + len(v_list)))

    # Material 0: Face (head box Y in [13, 16], weighted to 頭)
    m0_start = len(faces)
    add_part(*box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.80, 0.80, bone_idx=1))
    materials.append(("Face", "Face", (0.96, 0.80, 0.68), 1.0, 0x0D, 0, (len(faces) - m0_start) * 3))

    # Material 1: manpu (non-Face material, 9 vertices collapsed at exact world origin (0, 0, 0), weighted to root)
    m1_start = len(faces)
    manpu_v = [(0.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.5, 0.5, 0) for _ in range(9)]
    manpu_f = [(0, 1 + ((k + 1) % 8), 1 + k) for k in range(8)]
    manpu_verts = add_part(manpu_v, manpu_f)
    assert len(manpu_verts) == 9
    materials.append(("manpu", "manpu", (1.0, 0.90, 0.20), 1.0, 0x0D, 0, (len(faces) - m1_start) * 3))

    # Morph expands the 9 origin-collapsed vertices up to an overhead 0.35-radius comic decal at (0.50, 16.15, -0.84)
    # (strictly inside paddedHeadMax Y=16.75, overhead above headMax Y=16.0)
    target_cx, target_cy, target_z, target_r = 0.50, 16.15, -0.84, 0.35
    manpu_off = [(manpu_verts[0], target_cx, target_cy, target_z)]
    for k in range(8):
        ang = 2.0 * math.pi * k / 8
        manpu_off.append((
            manpu_verts[1 + k],
            target_cx + target_r * math.cos(ang),
            target_cy + target_r * math.sin(ang),
            target_z,
        ))

    bones = [
        ("全ての親", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
        ("左目", "Eye_L", (0.55, 14.55, -0.85), 1, 0, 0x001A, b""),
        ("右目", "Eye_R", (-0.55, 14.55, -0.85), 1, 0, 0x001A, b""),
    ]
    return build_pmx(
        name="OriginManpuRig",
        english_name="OriginManpuRig",
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=[("origin_manpu_icon", "origin_manpu_icon", 4, 1, manpu_off)],
    )


def build_origin_eye_overlay_and_shoe_pmx() -> bytes:
    """R2 #3 (Challenger R2 #3): Eye overlay material ('瞳ハイライト') with 9 rest vertices collapsed
    at exact (0, 0, 0) moving to eye on morph + non-Face 'shoe_acc' at (0, 0, 0) moving to (0, 1.0, 0).
    headBox MUST NOT be dragged down to Y=0 (boxMin[1] > 10.0) and shoe_pop stays isHeadRelevant=false/body."""
    verts, faces, materials = [], [], []

    def add_part(v_list, f_list):
        base = len(verts)
        verts.extend(v_list)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return list(range(base, base + len(v_list)))

    eye_l = (0.55, 14.55, -0.85)
    eye_r = (-0.55, 14.55, -0.85)

    # Material 0: 顔 (Face) — head box Y in [13.0, 16.0], weighted to 頭 (bone 1)
    m0_start = len(faces)
    add_part(*box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.80, 0.80, bone_idx=1))
    materials.append(("顔", "Face", (0.96, 0.80, 0.68), 1.0, 0x0D, 0, (len(faces) - m0_start) * 3))

    # Material 1: 目 (Eye) — left & right irises at head eye height, weighted to 左目/右目
    m1_start = len(faces)
    add_part(*disk_front(*eye_l, 0.14, 16, bone_idx=2))
    add_part(*disk_front(*eye_r, 0.14, 16, bone_idx=3))
    materials.append(("目", "Eye", (0.15, 0.35, 0.78), 1.0, 0x0D, 0, (len(faces) - m1_start) * 3))

    # Material 2: 瞳ハイライト (Eye overlay) — 9 rest vertices collapsed at exact (0, 0, 0), weighted to 頭 (bone 1)
    m2_start = len(faces)
    hi_v = [(0.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.5, 0.5, 1) for _ in range(9)]
    hi_f = [(0, 1 + ((k + 1) % 8), 1 + k) for k in range(8)]
    hi_verts = add_part(hi_v, hi_f)
    assert len(hi_verts) == 9
    materials.append(("瞳ハイライト", "EyeHighlight", (1.0, 1.0, 1.0), 1.0, 0x0D, 0, (len(faces) - m2_start) * 3))

    # Material 3: shoe_acc (non-Face) — 4 rest vertices at (0, 0, 0), weighted to root (bone 0)
    m3_start = len(faces)
    shoe_v = [(0.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.5, 0.5, 0) for _ in range(4)]
    shoe_f = [(0, 2, 1), (0, 3, 2)]
    shoe_verts = add_part(shoe_v, shoe_f)
    materials.append(("shoe_acc", "ShoeAcc", (0.30, 0.25, 0.20), 1.0, 0x0D, 0, (len(faces) - m3_start) * 3))

    # Morph 0: eye_hi_pop moves 9 collapsed eye-highlight verts to left eye (0.55, 14.58, -0.86)
    hi_cx, hi_cy, hi_z, hi_r = 0.55, 14.58, -0.86, 0.06
    eye_hi_off = [(hi_verts[0], hi_cx, hi_cy, hi_z)]
    for k in range(8):
        ang = 2.0 * math.pi * k / 8
        eye_hi_off.append((
            hi_verts[1 + k],
            hi_cx + hi_r * math.cos(ang),
            hi_cy + hi_r * math.sin(ang),
            hi_z,
        ))

    # Morph 1: shoe_pop moves non-Face shoe_acc from (0, 0, 0) to around (0, 1.0, -0.2)
    shoe_off = [
        (shoe_verts[0], -0.15, 0.85, -0.20),
        (shoe_verts[1], 0.15, 0.85, -0.20),
        (shoe_verts[2], 0.15, 1.15, -0.20),
        (shoe_verts[3], -0.15, 1.15, -0.20),
    ]

    bones = [
        ("全ての親", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
        ("左目", "Eye_L", eye_l, 1, 0, 0x001A, b""),
        ("右目", "Eye_R", eye_r, 1, 0, 0x001A, b""),
    ]
    return build_pmx(
        name="OriginEyeOverlayRig",
        english_name="OriginEyeOverlayRig",
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=[
            ("eye_hi_pop", "eye_hi_pop", 2, 1, eye_hi_off),
            ("shoe_pop", "shoe_pop", 4, 1, shoe_off),
        ],
    )


def suite_5_morph_safety_cross_ecosystem_calibration():
    d = out / "s5_morph_safety_calib"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # 5a. Merged-Face PMX (eyeMaterials.Count == 0, single "Face" material)
    merged_pmx = d / "merged_face.pmx"
    merged_pmx.write_bytes(build_merged_face_pmx())

    merged_sheet_dir = d / "sheet_merged_face"
    res_m = cli(
        "render-morph-sheet",
        merged_pmx,
        save_json(d / "req_sheet_m.json", dict(tileSize=128, maxCols=8)),
        merged_sheet_dir,
    )
    assert res_m["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res_m
    assert res_m["physicsBackend"] == "off", res_m
    page_m = res_m["pages"][0]
    assert_png_valid(
        merged_sheet_dir / page_m["file"],
        expected_size=(page_m["width"], page_m["height"]),
        expected_sha256=page_m["sha256"],
    )

    doc_m = json.loads((merged_sheet_dir / "morph-sheet.json").read_text(encoding="utf-8"))
    cat_m = {m["name"]: m for m in doc_m["catalog"]}

    for blink_name in ("curved_arch_blink", "curved_arch_only", "vertical_1d_only"):
        assert cat_m[blink_name]["riskFlags"] == [], (blink_name, cat_m[blink_name])

    icon = cat_m["comic_icon_9v"]
    assert "SPARSE_HEAD_OVERLAY" in icon["riskFlags"], icon
    assert "PUPIL_SCALE_RISK" not in icon["riskFlags"], icon
    assert icon["isSparseOverlay"] is True and icon["cluster"] == "decal_or_sparse_overlay", icon

    for true_pupil in ("pupil_shrink_iso", "pupil_expand_iso", "pupil_collapse_2d", "blink_plus_iris_shrink_65"):
        assert "PUPIL_SCALE_RISK" in cat_m[true_pupil]["riskFlags"], (true_pupil, cat_m[true_pupil])

    assert res_m["riskCounts"].get("PUPIL_SCALE_RISK") == 4, res_m["riskCounts"]

    # Timeline observe.morphSafety parity on Merged-Face PMX
    merged_mnames = [
        "curved_arch_blink", "curved_arch_only", "vertical_1d_only",
        "comic_icon_9v", "pupil_shrink_iso", "pupil_expand_iso", "pupil_collapse_2d",
        "blink_plus_iris_shrink_65",
    ]
    merged_pmm = d / "merged_face.pmm"
    merged_pmm.write_bytes(build_pmm_v2(
        [dict(
            index=0,
            name="MergedFaceCalib",
            pmx_path="merged_face.pmx",
            bone_names=["全ての親", "頭", "左目", "右目"],
            morph_names=merged_mnames,
            morph_tracks={
                0: [(0, 0.0), (2, 0.0), (3, 0.9), (5, 0.9), (6, 0.0)],
                3: [(0, 0.0), (8, 0.0), (9, 1.0), (11, 1.0), (12, 0.0)],
                4: [(0, 0.0), (14, 0.0), (15, 0.8), (17, 0.8), (18, 0.0)],
                5: [(0, 0.0), (20, 0.0), (21, 0.8), (23, 0.8), (24, 0.0)],
                6: [(0, 0.0), (26, 0.0), (27, 0.8), (29, 0.8), (30, 0.0)],
                7: [(0, 0.0), (32, 0.0), (33, 0.8), (35, 0.8), (36, 0.0)],
            },
        )],
        last_frame=38,
    ))
    merged_tracks = ["m0/b0", *[f"m0/f{i}" for i in range(len(merged_mnames))]]
    merged_book = d / "merged_face.ydlp"
    cli(
        "import", merged_pmm, 932,
        save_json(d / "scope_m.json", dict(actor=0, start=0, end=39, tracks=merged_tracks, locks=[])),
        merged_book,
    )
    obs_m = cli(
        "observe", merged_book,
        save_json(d / "obs_m.json", dict(
            actor=0,
            tracks=merged_tracks,
            start=0,
            end=38,
            morphSafety=dict(activeThreshold=0.05, overstackLimit=1.05, includeOtherPanel=True),
        )),
    )
    ms_m = obs_m["morphSafety"]
    assert ms_m["counts"]["pupilScale"] == 4, ms_m
    pupil_tracks_m = sorted(iv["tracks"][0] for iv in ms_m["intervals"] if iv["code"] == "PUPIL_SCALE_CAUTION")
    assert pupil_tracks_m == ["m0/f4", "m0/f5", "m0/f6", "m0/f7"], ms_m["intervals"]
    passed("Suite 5a: merged-Face MorphSafety calibration (blinks clean, 9v comic icon SPARSE_HEAD_OVERLAY only, 3 open-eye pupil scales + blink+65% iris island flagged)")

    # 5b. Separate-iris PMX (目 48v/side + 白目 + 脸, incl. R1 #5a 13% isotropic shrink rX=rY=0.87)
    sep_pmx = d / "separate_iris.pmx"
    sep_pmx.write_bytes(build_separate_iris_48v_pmx())

    sep_sheet_dir = d / "sheet_separate_iris"
    res_s = cli(
        "render-morph-sheet",
        sep_pmx,
        save_json(d / "req_sheet_s.json", dict(tileSize=128, maxCols=8)),
        sep_sheet_dir,
    )
    assert res_s["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res_s
    page_s = res_s["pages"][0]
    assert_png_valid(
        sep_sheet_dir / page_s["file"],
        expected_size=(page_s["width"], page_s["height"]),
        expected_sha256=page_s["sha256"],
    )

    doc_s = json.loads((sep_sheet_dir / "morph-sheet.json").read_text(encoding="utf-8"))
    cat_s = {m["name"]: m for m in doc_s["catalog"]}
    assert cat_s["まばたき"]["riskFlags"] == [], cat_s["まばたき"]
    assert "PUPIL_SCALE_RISK" in cat_s["pupil_shrink_48v"]["riskFlags"], cat_s["pupil_shrink_48v"]
    assert "PUPIL_SCALE_RISK" in cat_s["pupil_shrink_13pct"]["riskFlags"], cat_s["pupil_shrink_13pct"]
    assert res_s["riskCounts"].get("PUPIL_SCALE_RISK") == 2, res_s["riskCounts"]

    # Timeline observe.morphSafety parity on Separate-iris PMX
    sep_pmm = d / "separate_iris.pmm"
    sep_pmm.write_bytes(build_pmm_v2(
        [dict(
            index=0,
            name="SeparateIris48v",
            pmx_path="separate_iris.pmx",
            bone_names=["全ての親", "頭", "左目", "右目"],
            morph_names=["まばたき", "pupil_shrink_48v", "pupil_shrink_13pct"],
            morph_tracks={
                0: [(0, 0.0), (2, 0.0), (3, 0.9), (6, 0.9), (7, 0.0)],
                1: [(0, 0.0), (10, 0.0), (11, 0.8), (14, 0.8), (15, 0.0)],
                2: [(0, 0.0), (18, 0.0), (19, 0.9), (22, 0.9), (23, 0.0)],
            },
        )],
        last_frame=25,
    ))
    sep_tracks = ["m0/b0", "m0/f0", "m0/f1", "m0/f2"]
    sep_book = d / "separate_iris.ydlp"
    cli(
        "import", sep_pmm, 932,
        save_json(d / "scope_s.json", dict(actor=0, start=0, end=26, tracks=sep_tracks, locks=[])),
        sep_book,
    )
    obs_s = cli(
        "observe", sep_book,
        save_json(d / "obs_s.json", dict(
            actor=0,
            tracks=sep_tracks,
            start=0,
            end=25,
            morphSafety=dict(activeThreshold=0.05, overstackLimit=1.05),
        )),
    )
    ms_s = obs_s["morphSafety"]
    assert ms_s["counts"]["pupilScale"] == 2, ms_s
    pupil_tracks_s = sorted(iv["tracks"][0] for iv in ms_s["intervals"] if iv["code"] == "PUPIL_SCALE_CAUTION")
    assert pupil_tracks_s == ["m0/f1", "m0/f2"], ms_s["intervals"]
    passed("Suite 5b: separate-iris (48v/side) MorphSafety calibration (8v incidental iris fringe clean, full 48v 50% & 13% shrinks flagged)")

    # 5c (R1 #5b): Swapped/mirrored eye X coordinates (左目 at -X, 右目 at +X) on merged-Face PMX
    swapped_pmx = d / "swapped_eyes_merged_face.pmx"
    swapped_pmx.write_bytes(build_swapped_eyes_merged_face_pmx())
    swapped_sheet_dir = d / "sheet_swapped_eyes"
    res_sw = cli(
        "render-morph-sheet",
        swapped_pmx,
        save_json(d / "req_sheet_sw.json", dict(tileSize=128, maxCols=8)),
        swapped_sheet_dir,
    )
    assert res_sw["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res_sw
    doc_sw = json.loads((swapped_sheet_dir / "morph-sheet.json").read_text(encoding="utf-8"))
    cat_sw = {m["name"]: m for m in doc_sw["catalog"]}
    assert "PUPIL_SCALE_RISK" in cat_sw["swapped_pupil_shrink_60"]["riskFlags"], cat_sw["swapped_pupil_shrink_60"]
    assert res_sw["riskCounts"].get("PUPIL_SCALE_RISK") == 1, res_sw["riskCounts"]

    # 5d (R1 #5d): Overhead 9-vertex comic decal collapsed at exact world origin (0, 0, 0) on non-Face "manpu" material
    origin_pmx = d / "origin_manpu_decal.pmx"
    origin_pmx.write_bytes(build_origin_manpu_decal_pmx())
    origin_sheet_dir = d / "sheet_origin_manpu"
    res_o = cli(
        "render-morph-sheet",
        origin_pmx,
        save_json(d / "req_sheet_o.json", dict(tileSize=128, maxCols=8)),
        origin_sheet_dir,
    )
    assert res_o["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res_o
    page_o = res_o["pages"][0]
    assert_png_valid(
        origin_sheet_dir / page_o["file"],
        expected_size=(page_o["width"], page_o["height"]),
        expected_sha256=page_o["sha256"],
    )
    doc_o = json.loads((origin_sheet_dir / "morph-sheet.json").read_text(encoding="utf-8"))
    cat_o = {m["name"]: m for m in doc_o["catalog"]}
    manpu = cat_o["origin_manpu_icon"]
    assert manpu["isHeadRelevant"] is True, manpu
    assert "SPARSE_HEAD_OVERLAY" in manpu["riskFlags"], manpu
    assert "PUPIL_SCALE_RISK" not in manpu["riskFlags"], manpu
    assert manpu["isSparseOverlay"] is True and manpu["cluster"] == "decal_or_sparse_overlay", manpu
    assert res_o["riskCounts"].get("PUPIL_SCALE_RISK", 0) == 0, res_o["riskCounts"]
    assert any(t["name"] == "origin_manpu_icon" for t in doc_o["tiles"]), doc_o["tiles"]
    passed("Suite 5c-d: swapped-X merged-Face pupil shrink flagged; origin-collapsed non-Face 'manpu' decal classified isHeadRelevant=true + SPARSE_HEAD_OVERLAY (0 PUPIL_SCALE_RISK)")

    # 5e (R2 #3): Origin-collapsed Eye overlay ('瞳ハイライト') at (0,0,0) + non-Face 'shoe_acc' moving to (0,1,0)
    eye_ov_pmx = d / "origin_eye_overlay.pmx"
    eye_ov_pmx.write_bytes(build_origin_eye_overlay_and_shoe_pmx())
    eye_ov_sheet_dir = d / "sheet_origin_eye_overlay"
    res_e = cli(
        "render-morph-sheet",
        eye_ov_pmx,
        save_json(d / "req_sheet_e.json", dict(tileSize=128, maxCols=8)),
        eye_ov_sheet_dir,
    )
    assert res_e["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res_e
    page_e = res_e["pages"][0]
    assert_png_valid(
        eye_ov_sheet_dir / page_e["file"],
        expected_size=(page_e["width"], page_e["height"]),
        expected_sha256=page_e["sha256"],
    )
    doc_e = json.loads((eye_ov_sheet_dir / "morph-sheet.json").read_text(encoding="utf-8"))
    cam_e = doc_e["camera"]
    assert cam_e["boxMin"][1] > 10.0, cam_e
    assert 12.5 <= cam_e["lookAt"][1] <= 16.5, cam_e
    cat_e = {m["name"]: m for m in doc_e["catalog"]}
    shoe = cat_e["shoe_pop"]
    assert shoe["isHeadRelevant"] is False, shoe
    assert shoe["cluster"] == "body", shoe
    assert shoe["riskFlags"] == [], shoe
    assert not any(t["name"] == "shoe_pop" for t in doc_e["tiles"]), doc_e["tiles"]
    eye_hi = cat_e["eye_hi_pop"]
    assert eye_hi["isHeadRelevant"] is True, eye_hi
    assert any(t["name"] == "eye_hi_pop" for t in doc_e["tiles"]), doc_e["tiles"]
    passed("Suite 5e: origin-collapsed Eye overlay ('瞳ハイライト') does not drag headBox to Y=0 (boxMin[1]>10); shoe_pop stays isHeadRelevant=false/body/riskFlags=[]")


def main():
    suite_1_unused_duplicate_morph_tolerance()
    suite_2_self_referential_append_bones()
    suite_3_extensionless_missing_textures_and_allow_missing_deps()
    suite_4_auto_safe_vmd_header_and_hints()
    suite_5_morph_safety_cross_ecosystem_calibration()
    print("ALL M11 CROSS-ECOSYSTEM COMPAT SUITES PASSED", flush=True)


if __name__ == "__main__":
    main()
