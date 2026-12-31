"""End-to-end verification of Milestone M9: pure-geometry morph safety & paginated morph contact sheets.

100% self-authored synthetic PMX 2.0/2.1 & PMM 0002 fixtures ONLY (zero external or private assets).
Works under BOTH YDL_RENDERER=cpu (CI) AND hardware D3D12 Modern V2 (when YDL_RENDERER is unset).

Covers 5 comprehensive suites:
1. Suite 1 — Pure-Geometry Morph Clustering & Eye Risks (observe.morphSafety):
   - Full-lip mouth_primary vs localized mouth_modifier, left/right eyelid sidedness isolation,
     radial inward pupil-scale (PUPIL_SCALE_RISK only) vs Z-forward eye decal & eye material alpha
     (EYE_OVERLAY_OR_SWAP only), sparse 4-vertex forehead overlay (decal_or_sparse_overlay,
     isSparseOverlay=true, coarseRegion="forehead", SPARSE_HEAD_OVERLAY), Group morph expansion,
     PMX 2.1 Flip discrete slot switching at weight 0.2 vs 0.8, non-head body morph exclusion,
     summary-first contiguous interval aggregation vs detail=true per-frame output, and exact
     backward-compatible 13-key observe --report-v1 when morphSafety is omitted.
2. Suite 2 — blend Additive morphSafety & Unchanged 17-Key --report-v1:
   - blend on conflicting mouth_primary morphs reports morphSafety with MUTUAL_EXCLUSION_CONFLICT
     in ordinary JSON while blend --report-v1 preserves the exact 17-key summary.
3. Suite 3 — render-morph-sheet Direct .pmx, .pmm, .ydlp + --pmx-map + Unicode Labels +
   --report-v1 Canary Check + 0-Morph PMX:
   - Direct .pmx with CJK + Latin + duplicate + empty morph names, default tileSize=256,
     physicsBackend="off", PNG dimension & hash verification, non-blank label strip pixel checks
     for both f<idx> code and Unicode name text, external --pmx-map on .ydlp & .pmm, rejection of
     --pmx-map on direct .pmx and out-of-folder output, zero canary leak in --report-v1, and
     clean 1-tile Neutral sheet on a 0-morph PMX.
4. Suite 4 — Auto-Pagination Above 64 Tiles:
   - Synthetic PMX with 70 head-relevant morphs (+ Neutral = 71 tiles, tileSize=128, maxCols=8,
     maxTilesPerPage=64) -> 2 pages: sheet-01.png (64 tiles, 1024x1024) and sheet-02.png
     (7 tiles, 896x128) with exact tile coordinates in morph-sheet.json.
5. Suite 5 — Negative / Boundary Validation:
   - Invalid activeThreshold (0, 1.5, NaN), invalid overstackLimit (0.1, 10), odd/out-of-range
     tileSize (63, 600), invalid maxCols/maxTilesPerPage, existing output directory rejected
     without mutation, and invalid/unknown morphIndices rejected.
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
            "usage: python -B sample/m9_morph_safety_sheet.py <Ydl.Pmm.dll> <new_out_dir>"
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
# Shared helpers: CLI, --report-v1, PNG decode, PMX 2.0/2.1 builder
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


def snapshot_dir(folder: Path) -> dict[Path, bytes]:
    return {p.relative_to(folder): p.read_bytes() for p in folder.rglob("*") if p.is_file()}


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
        pos += length + 4  # skip CRC
        if ctype == b"IHDR":
            width, height, bit_depth, color_type, comp, filt, interlace = struct.unpack(">IIBBBBB", payload)
            assert bit_depth == 8 and comp == 0 and filt == 0 and interlace == 0, (
                bit_depth,
                color_type,
                comp,
                filt,
                interlace,
            )
            assert color_type in (2, 6), color_type
        elif ctype == b"IDAT":
            idat_parts.append(payload)
        elif ctype == b"IEND":
            break

    assert width > 0 and height > 0 and idat_parts, (path, width, height)
    bpp = 4 if color_type == 6 else 3
    stride = width * bpp
    decompressed = zlib.decompress(b"".join(idat_parts))
    assert len(decompressed) == height * (1 + stride), (len(decompressed), height, stride)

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


def assert_tile_label_strip_non_blank(
    rows: list[bytearray],
    *,
    tile_x: int,
    tile_y: int,
    tile_size: int,
    label_desc: str,
    check_name_region: bool = True,
):
    """Verify the bottom label bar contains rendered bright text pixels (not a flat blank bar)."""
    bar_h = max(22, min(42, tile_size // 6))
    y0 = tile_y + tile_size - bar_h + 2
    y1 = tile_y + tile_size - 2
    x0 = tile_x + 2
    x1 = tile_x + tile_size - 2
    bright_left = 0
    bright_right = 0
    split_x = tile_x + max(24, int(tile_size * 0.16))
    for y in range(y0, y1):
        row = rows[y]
        for x in range(x0, x1):
            r = row[4 * x]
            g = row[4 * x + 1]
            b = row[4 * x + 2]
            # Label bar backdrop is ~rgb(12..30); amber f<idx>, green NEUTRAL, and white CJK/Latin glyphs exceed 110.
            if max(r, g, b) >= 110:
                if x < split_x:
                    bright_left += 1
                else:
                    bright_right += 1
    assert bright_left + bright_right >= 12, (label_desc, bright_left, bright_right)
    if check_name_region:
        assert bright_right >= 6, (label_desc, "expected visible Unicode name glyphs in label strip", bright_left, bright_right)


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
    """Front-facing (-Z normal) 4-vertex quad with 2 triangles."""
    verts = [
        (xmin, ymin, z, 0.0, 0.0, -1.0, 0.0, 1.0, bone_idx),
        (xmax, ymin, z, 0.0, 0.0, -1.0, 1.0, 1.0, bone_idx),
        (xmax, ymax, z, 0.0, 0.0, -1.0, 1.0, 0.0, bone_idx),
        (xmin, ymax, z, 0.0, 0.0, -1.0, 0.0, 0.0, bone_idx),
    ]
    faces = [(0, 2, 1), (0, 3, 2)]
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


def build_pmx(
    *,
    name: str,
    english_name: str = "",
    version: float = 2.0,
    vertices: list[tuple[float, float, float, float, float, float, float, float, int]],
    faces: list[tuple[int, int, int]],
    textures: tuple[str, ...] = ("white.bmp",),
    materials: list[tuple[str, str, tuple[float, float, float], float, int, int, int]],
    bones: list[tuple[str, str, tuple[float, float, float], int, int, int, bytes]],
    morphs: list[tuple] = (),
) -> bytes:
    """Build a valid PMX 2.0 or 2.1 binary (UTF-8, uint16 vertIdx, int8 tex/mat/bone/rb, int16 morphIdx).
    Supports morph types:
      0 (Group):    offsets = [(target_morph_idx, weight), ...]
      1 (Position): offsets = [(vidx, dx, dy, dz), ...]
      3 (UV):       offsets = [(vidx, du, dv, dz, dw), ...]
      8 (Material): offsets = [(mat_idx, op, diffuse4, spec3, spec_pow, amb3, edge4, edge_sz, tex4, sph4, toon4), ...]
      9 (Flip):     offsets = [(target_morph_idx, weight), ...]  (requires version=2.1)
    """
    assert len(vertices) < 65535 and len(bones) < 127 and len(materials) < 127 and len(morphs) < 32767
    is_v21 = abs(version - 2.1) < 1e-4
    data = bytearray()
    # globals: enc=1 (UTF-8), addUV=0, vertIdx=2, texIdx=1, matIdx=1, boneIdx=1, morphIdx=2, rbIdx=1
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
    for m_entry in morphs:
        morph_name, morph_ename, panel, morph_type, offsets = m_entry
        data += text(morph_name) + text(morph_ename) + struct.pack("<BBi", panel, morph_type, len(offsets))
        if morph_type in (0, 9):
            if morph_type == 9:
                assert is_v21, "Flip morph requires PMX 2.1"
            for target_idx, weight in offsets:
                data += struct.pack("<hf", target_idx, weight)
        elif morph_type == 1:
            for vidx, dx, dy, dz in offsets:
                data += struct.pack("<H3f", vidx, dx, dy, dz)
        elif morph_type == 3:
            for vidx, du, dv, dz, dw in offsets:
                data += struct.pack("<H4f", vidx, du, dv, dz, dw)
        elif morph_type == 8:
            for (
                mat_idx,
                op,
                diff4,
                spec3,
                spec_pow,
                amb3,
                edge4,
                edge_sz,
                tex4,
                sph4,
                toon4,
            ) in offsets:
                data += struct.pack(
                    "<bB28f",
                    mat_idx,
                    op,
                    *diff4,
                    *spec3,
                    spec_pow,
                    *amb3,
                    *edge4,
                    edge_sz,
                    *tex4,
                    *sph4,
                    *toon4,
                )
        else:
            raise AssertionError(f"unsupported morph_type {morph_type}")

    # Display frames = 0, Rigid bodies = 0, Joints = 0 (+ SoftBodies = 0 for PMX 2.1)
    data += integer(0) * (4 if is_v21 else 3)
    return bytes(data)


def build_rich_character_geometry():
    """Build reusable synthetic character mesh parts & vertex index groups for M9 suites."""
    verts = []
    faces = []
    materials = []

    def add_part(v_list, f_list):
        base = len(verts)
        verts.extend(v_list)
        f_start = len(faces)
        faces.extend((a + base, b + base, c + base) for a, b, c in f_list)
        return list(range(base, base + len(v_list))), list(range(f_start, len(faces)))

    # Material 0: 顔 (Face) — head shell + left/right eyelids + 4-vertex forehead patch
    mat0_face_start = len(faces)
    head_v, head_f = box_geometry_uv(-1.2, 1.2, 13.0, 16.0, -0.8, 0.8, bone_idx=1)
    add_part(head_v, head_f)
    el_v, el_f = strip_front([0.30, 0.55, 0.80], 14.70, 14.88, -0.82, bone_idx=1)
    eyelid_L_verts, _ = add_part(el_v, el_f)
    er_v, er_f = strip_front([-0.80, -0.55, -0.30], 14.70, 14.88, -0.82, bone_idx=1)
    eyelid_R_verts, _ = add_part(er_v, er_f)
    fh_v, fh_f = quad_front(-0.15, 0.15, 15.55, 15.80, -0.83, bone_idx=1)
    forehead_verts, _ = add_part(fh_v, fh_f)
    materials.append(("顔", "Face", (0.96, 0.80, 0.68), 1.0, 0x0D, 0, (len(faces) - mat0_face_start) * 3))

    # Material 1: 目 (Eye) — left & right 8-segment iris disks + star decal quads on eye material
    mat1_face_start = len(faces)
    eye_l_center = (0.55, 14.55, -0.84)
    eye_r_center = (-0.55, 14.55, -0.84)
    eye_lv, eye_lf = disk_front(*eye_l_center, 0.18, 8, bone_idx=1)
    eye_L_verts, _ = add_part(eye_lv, eye_lf)
    eye_rv, eye_rf = disk_front(*eye_r_center, 0.18, 8, bone_idx=1)
    eye_R_verts, _ = add_part(eye_rv, eye_rf)
    dec_lv, dec_lf = quad_front(0.47, 0.63, 14.47, 14.63, -0.78, bone_idx=1)
    decal_L_verts, _ = add_part(dec_lv, dec_lf)
    dec_rv, dec_rf = quad_front(-0.63, -0.47, 14.47, 14.63, -0.78, bone_idx=1)
    decal_R_verts, _ = add_part(dec_rv, dec_rf)
    materials.append(("目", "Eye", (0.15, 0.35, 0.78), 1.0, 0x0D, 0, (len(faces) - mat1_face_start) * 3))

    # Material 2: 眉 (Eyebrow)
    mat2_face_start = len(faces)
    bl_v, bl_f = quad_front(0.30, 0.80, 15.05, 15.18, -0.82, bone_idx=1)
    brow_L_verts, _ = add_part(bl_v, bl_f)
    br_v, br_f = quad_front(-0.80, -0.30, 15.05, 15.18, -0.82, bone_idx=1)
    brow_R_verts, _ = add_part(br_v, br_f)
    materials.append(("眉", "Eyebrow", (0.25, 0.16, 0.12), 1.0, 0x0D, 0, (len(faces) - mat2_face_start) * 3))

    # Material 3: 口 (Mouth) — 16-vertex lip strip (8 lower + 8 upper)
    mat3_face_start = len(faces)
    lip_xs = [-0.45, -0.32, -0.18, -0.06, 0.06, 0.18, 0.32, 0.45]
    mv, mf = strip_front(lip_xs, 13.60, 13.80, -0.82, bone_idx=1)
    mouth_verts, mouth_faces = add_part(mv, mf)
    materials.append(("口", "Mouth", (0.78, 0.28, 0.30), 1.0, 0x0D, 0, (len(faces) - mat3_face_start) * 3))

    # Material 4: 服 (Body/Cloth) — strictly below head bounds (Y in [0.0, 9.5])
    mat4_face_start = len(faces)
    bv, bf = box_geometry_uv(-1.5, 1.5, 0.0, 9.5, -1.0, 1.0, bone_idx=0)
    body_verts, _ = add_part(bv, bf)
    materials.append(("服", "Body", (0.25, 0.38, 0.58), 1.0, 0x0D, 0, (len(faces) - mat4_face_start) * 3))

    bones = [
        ("全ての親", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
        ("頭", "Head", (0.0, 13.0, 0.0), 0, 0, 0x001A, b""),
        ("左目", "Eye_L", eye_l_center, 1, 0, 0x001A, b""),
        ("右目", "Eye_R", eye_r_center, 1, 0, 0x001A, b""),
    ]

    parts = dict(
        eyelid_L=eyelid_L_verts,
        eyelid_R=eyelid_R_verts,
        forehead=forehead_verts,
        eye_L_center=eye_l_center,
        eye_R_center=eye_r_center,
        eye_L_ring=eye_L_verts[1:],
        eye_R_ring=eye_R_verts[1:],
        eye_decal=decal_L_verts + decal_R_verts,
        brow_L=brow_L_verts,
        brow_R=brow_R_verts,
        mouth_lower=mouth_verts[:8],
        mouth_upper=mouth_verts[8:],
        mouth_all=mouth_verts,
        mouth_faces=mouth_faces,
        body_hem=body_verts[:4],
    )
    return verts, faces, materials, bones, parts


def build_suite1_pmx() -> tuple[bytes, dict]:
    verts, faces, materials, bones, parts = build_rich_character_geometry()

    # 0: mouth_A (Panel 3 -> mouth_primary)
    mouth_A_off = (
        [(v, 0.0, -0.25, 0.0) for v in parts["mouth_lower"]]
        + [(v, 0.0, 0.08, 0.0) for v in parts["mouth_upper"]]
    )
    # 1: mouth_Big (Panel 3 -> mouth_primary)
    mouth_Big_off = (
        [(v, 0.0, -0.35, 0.0) for v in parts["mouth_lower"]]
        + [(v, 0.0, 0.12, 0.0) for v in parts["mouth_upper"]]
    )
    # 2: mouth_corner_up (Panel 3 -> mouth_modifier: 4 outer corner verts, horizontal-dominant, low vertical opening)
    corner_left = [parts["mouth_lower"][-1], parts["mouth_upper"][-1]]
    corner_right = [parts["mouth_lower"][0], parts["mouth_upper"][0]]
    mouth_corner_off = (
        [(v, 0.08, 0.04, 0.0) for v in corner_left]
        + [(v, -0.08, 0.04, 0.0) for v in corner_right]
    )
    # 3: wink_L & 4: half_L (Panel 2 -> SAME eyelid_left cluster)
    wink_L_off = [(v, 0.0, -0.18, 0.0) for v in parts["eyelid_L"]]
    half_L_off = [(v, 0.0, -0.09, 0.0) for v in parts["eyelid_L"]]
    # 5: wink_R (Panel 2 -> DIFFERENT eyelid_right cluster)
    wink_R_off = [(v, 0.0, -0.18, 0.0) for v in parts["eyelid_R"]]

    # 6: shrink_pupil (Panel 2 -> radial inward on eye ring verts -> PUPIL_SCALE_RISK ONLY)
    cx_l, cy_l, _ = parts["eye_L_center"]
    cx_r, cy_r, _ = parts["eye_R_center"]
    shrink_pupil_off = []
    for v in parts["eye_L_ring"]:
        px, py = verts[v][0], verts[v][1]
        shrink_pupil_off.append((v, -0.45 * (px - cx_l), -0.45 * (py - cy_l), 0.0))
    for v in parts["eye_R_ring"]:
        px, py = verts[v][0], verts[v][1]
        shrink_pupil_off.append((v, -0.45 * (px - cx_r), -0.45 * (py - cy_r), 0.0))

    # 7: star_eye_z (Panel 2 -> Z-axis forward pop on eye decal -> EYE_OVERLAY_OR_SWAP ONLY)
    star_eye_z_off = [(v, 0.0, 0.0, -0.09) for v in parts["eye_decal"]]

    # 8: eye_mat_swap (Panel 2 -> Eye Material Multiply Alpha=0 -> EYE_OVERLAY_OR_SWAP ONLY)
    eye_mat_swap_off = [
        (
            1,  # Material 1 ("目")
            0,  # Multiply
            (1.0, 1.0, 1.0, 0.0),
            (1.0, 1.0, 1.0),
            1.0,
            (1.0, 1.0, 1.0),
            (1.0, 1.0, 1.0, 1.0),
            1.0,
            (1.0, 1.0, 1.0, 1.0),
            (1.0, 1.0, 1.0, 1.0),
            (1.0, 1.0, 1.0, 1.0),
        )
    ]

    # 9: forehead_mark (Panel 4 -> sparse 4-vertex forehead overlay -> decal_or_sparse_overlay + SPARSE_HEAD_OVERLAY)
    forehead_mark_off = [(v, 0.0, 0.0, -0.04) for v in parts["forehead"]]

    # 10: grp_mouth_pupil (Panel 4, Group: mouth_A + shrink_pupil)
    grp_mouth_pupil_off = [(0, 1.0), (6, 1.0)]

    # 11: flip_mouth_wink (Panel 4, PMX 2.1 Flip: slot 0 = mouth_A, slot 1 = wink_R)
    flip_mouth_wink_off = [(0, 1.0), (5, 1.0)]

    # 12: body_hem (Panel 4, Position on body below head -> isHeadRelevant=false)
    body_hem_off = [(v, 0.0, 0.50, 0.0) for v in parts["body_hem"]]

    # 13: flip_eye_risks (Panel 4, PMX 2.1 Flip: slot 0 = shrink_pupil, slot 1 = star_eye_z)
    flip_eye_risks_off = [(6, 1.0), (7, 1.0)]

    # 14: flip_p3_mouth_wink (Panel 3, PMX 2.1 Flip: slot 0 = mouth_A, slot 1 = wink_R; static union -> mouth_primary)
    flip_p3_mouth_wink_off = [(0, 1.0), (5, 1.0)]

    # 15: grp_tiny_mouth (Panel 3, Group: [(mouth_A, 0.02)]; static cluster -> mouth_primary, effective weight < 0.05 at 0.8)
    grp_tiny_mouth_off = [(0, 0.02)]

    morphs = [
        ("mouth_A", "mouth_A", 3, 1, mouth_A_off),
        ("mouth_Big", "mouth_Big", 3, 1, mouth_Big_off),
        ("mouth_corner_up", "mouth_corner_up", 3, 1, mouth_corner_off),
        ("wink_L", "wink_L", 2, 1, wink_L_off),
        ("half_L", "half_L", 2, 1, half_L_off),
        ("wink_R", "wink_R", 2, 1, wink_R_off),
        ("shrink_pupil", "shrink_pupil", 2, 1, shrink_pupil_off),
        ("star_eye_z", "star_eye_z", 2, 1, star_eye_z_off),
        ("eye_mat_swap", "eye_mat_swap", 2, 8, eye_mat_swap_off),
        ("forehead_mark", "forehead_mark", 4, 1, forehead_mark_off),
        ("grp_mouth_pupil", "grp_mouth_pupil", 4, 0, grp_mouth_pupil_off),
        ("flip_mouth_wink", "flip_mouth_wink", 4, 9, flip_mouth_wink_off),
        ("body_hem", "body_hem", 4, 1, body_hem_off),
        ("flip_eye_risks", "flip_eye_risks", 4, 9, flip_eye_risks_off),
        ("flip_p3_mouth_wink", "flip_p3_mouth_wink", 3, 9, flip_p3_mouth_wink_off),
        ("grp_tiny_mouth", "grp_tiny_mouth", 3, 0, grp_tiny_mouth_off),
    ]

    pmx_bytes = build_pmx(
        name="M9SafetyRig",
        english_name="M9SafetyRig",
        version=2.1,
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=morphs,
    )
    return pmx_bytes, parts


def schedule_pulses(morph_pulses: dict[int, list[tuple[int, int, float | list[float]]]]) -> list[dict]:
    """Convert per-morph [start, end) pulses into clean piecewise-constant PMM morphKeys with 0.0 guards."""
    keys = []
    for morph_idx, pulses in morph_pulses.items():
        by_frame: dict[int, float] = {}
        for start, end, spec in pulses:
            assert start >= 1 and end > start
            by_frame.setdefault(start - 1, 0.0)
            if isinstance(spec, list):
                assert len(spec) == end - start
                for offset, val in enumerate(spec):
                    by_frame[start + offset] = val
            else:
                by_frame[start] = spec
                if end - 1 > start:
                    by_frame[end - 1] = spec
            by_frame.setdefault(end, 0.0)
        for frame in sorted(by_frame):
            if frame == 0:
                continue
            keys.append(dict(morph=morph_idx, frame=frame, weight=by_frame[frame]))
    return keys


# =====================================================================
# SUITE 1 & SUITE 2: Pure-Geometry Morph Clustering, Eye Risks, Observe & Blend
# =====================================================================
def run_suites_1_and_2() -> tuple[Path, Path, Path]:
    d = out / "s1_s2_safety"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    pmx_bytes, parts = build_suite1_pmx()
    pmx_path = d / "safety_rig.pmx"
    pmx_path.write_bytes(pmx_bytes)
    pmx_sha = sha256_bytes(pmx_bytes)

    # First verify per-morph catalog fields directly via render-morph-sheet on the Suite 1 PMX.
    sheet_check_dir = d / "s1_catalog_sheet"
    sheet_req = save_json(d / "s1_sheet_req.json", dict(tileSize=128, maxCols=8, maxTilesPerPage=64))
    cli("render-morph-sheet", pmx_path, sheet_req, sheet_check_dir)
    manifest = json.loads((sheet_check_dir / "morph-sheet.json").read_text(encoding="utf-8"))
    by_name = {m["name"]: m for m in manifest["catalog"]}
    assert len(by_name) == 16, by_name.keys()

    assert by_name["mouth_A"]["cluster"] == "mouth_primary" and by_name["mouth_A"]["isHeadRelevant"] is True
    assert by_name["mouth_Big"]["cluster"] == "mouth_primary" and by_name["mouth_Big"]["isHeadRelevant"] is True
    assert by_name["mouth_corner_up"]["cluster"] == "mouth_modifier" and by_name["mouth_corner_up"]["isHeadRelevant"] is True
    assert by_name["wink_L"]["cluster"] == by_name["half_L"]["cluster"] == "eyelid_left"
    assert by_name["wink_R"]["cluster"] == "eyelid_right"
    assert by_name["wink_L"]["cluster"] != by_name["wink_R"]["cluster"]
    assert by_name["shrink_pupil"]["riskFlags"] == ["PUPIL_SCALE_RISK"]
    assert by_name["star_eye_z"]["riskFlags"] == ["EYE_OVERLAY_OR_SWAP"]
    assert by_name["eye_mat_swap"]["riskFlags"] == ["EYE_OVERLAY_OR_SWAP"]
    assert by_name["eye_mat_swap"]["hasMaterialEffect"] is True
    assert by_name["forehead_mark"]["cluster"] == "decal_or_sparse_overlay"
    assert by_name["forehead_mark"]["isSparseOverlay"] is True
    assert by_name["forehead_mark"]["coarseRegion"] == "forehead"
    assert by_name["forehead_mark"]["riskFlags"] == ["SPARSE_HEAD_OVERLAY"]
    assert by_name["grp_mouth_pupil"]["morphType"] == "Group"
    assert "PUPIL_SCALE_RISK" in by_name["grp_mouth_pupil"]["riskFlags"]
    assert by_name["flip_mouth_wink"]["morphType"] == "Flip"
    assert by_name["flip_p3_mouth_wink"]["morphType"] == "Flip" and by_name["flip_p3_mouth_wink"]["cluster"] == "mouth_primary"
    assert by_name["grp_tiny_mouth"]["morphType"] == "Group" and by_name["grp_tiny_mouth"]["cluster"] == "mouth_primary"
    assert by_name["body_hem"]["isHeadRelevant"] is False
    assert by_name["body_hem"]["cluster"] == "body"
    # Verify non-head body_hem is excluded from default morph sheet tiles!
    tile_names = {t["name"] for t in manifest["tiles"]}
    assert "body_hem" not in tile_names and "mouth_A" in tile_names and "forehead_mark" in tile_names
    passed("Suite 1a: pure-geometry catalog (mouth_primary/modifier, L/R eyelid clusters, pupil vs eye-overlay, sparse forehead, Group/Flip, body exclusion)")

    # Build timeline PMM via init-pmm with isolated pulses for every Suite 1 rule + Flip/Group runtime isolation regressions.
    morph_keys = schedule_pulses({
        0: [
            (22, 25, 0.5), (30, 33, 0.7), (38, 41, 0.5), (78, 81, 0.9),
            (118, 121, 0.6), (142, 145, 0.6), (150, 153, 0.6),
        ],  # mouth_A
        1: [(38, 41, 0.5), (134, 137, 0.5)],  # mouth_Big
        2: [(22, 25, 0.4), (30, 33, 0.5)],  # mouth_corner_up
        3: [(5, 8, 0.5), (12, 16, [0.3, 0.4, 0.5, 0.35])],  # wink_L (peak at frame 14)
        4: [(12, 16, [0.3, 0.4, 0.5, 0.35])],  # half_L (peak at frame 14)
        5: [(5, 8, 0.5), (84, 87, 0.9), (90, 93, 0.5), (126, 129, 0.3)],  # wink_R
        6: [(46, 49, 0.6)],  # shrink_pupil
        7: [(54, 57, 0.7)],  # star_eye_z
        8: [(62, 65, 0.8)],  # eye_mat_swap
        9: [(110, 113, 0.8)],  # forehead_mark
        10: [(70, 73, 0.6)],  # grp_mouth_pupil
        11: [(78, 81, 0.2), (84, 87, 0.2), (90, 93, 0.8)],  # flip_mouth_wink
        12: [(110, 113, 1.0)],  # body_hem
        13: [(98, 101, 0.2), (104, 107, 0.8)],  # flip_eye_risks
        # flip_p3_mouth_wink: [118,121)=0.8, [126,129)=0.7, [134,137)=0.2, [150,153)=0.6 -> patched to -0.6 in binary PMM!
        14: [(118, 121, 0.8), (126, 129, 0.7), (134, 137, 0.2), (150, 153, [0.6, 0.6, 0.6])],
        15: [(142, 145, 0.8)],  # grp_tiny_mouth (effective 0.8 * 0.02 = 0.016 < 0.05)
    })

    pmm_path = d / "safety_timeline.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "recipe.json",
            dict(
                codepage=932,
                endFrame=170,
                seedEndFrameKeys=True,
                actors=[dict(path="safety_rig.pmx", morphKeys=morph_keys)],
            ),
        ),
        pmm_path,
    )

    # Patch m0/f14 (flip_p3_mouth_wink) keyframes at frames 150..152 directly in binary PMM to -0.6
    # so SelectFlipSlot(-0.6, 2) == -1 (empty ActiveLeaves) is exercised end-to-end.
    insp_tracks = cli("inspect", pmm_path, 932)["timing"]["tracks"]
    f14_keys = next(t["keys"] for t in insp_tracks if t["track"] == "m0/f14")
    pmm_raw = bytearray(pmm_path.read_bytes())
    patched_frames = []
    for k in f14_keys:
        if k["frame"] in (150, 151, 152):
            w_off = k["offset"] + 16
            old_w = struct.unpack_from("<f", pmm_raw, w_off)[0]
            assert abs(old_w - 0.6) < 1e-5, (k, old_w)
            struct.pack_into("<f", pmm_raw, w_off, -0.6)
            patched_frames.append(k["frame"])
    assert sorted(patched_frames) == [150, 151, 152], patched_frames
    pmm_path.write_bytes(pmm_raw)

    all_morph_tracks = [f"m0/f{i}" for i in range(16)]
    scope_path = save_json(
        d / "scope.json",
        dict(actor=0, start=0, end=171, tracks=["m0/b0", *all_morph_tracks], locks=[]),
    )
    book_path = d / "safety.ydlp"
    cli("import", pmm_path, 932, scope_path, book_path)
    rev = cli("info", book_path)["revision"]

    # Helper to query observe with morphSafety over [start, end)
    def run_obs(name: str, start: int, end: int, ms: dict | None):
        req = dict(actor=0, tracks=["m0/b0", *all_morph_tracks], start=start, end=end)
        if ms is not None:
            req["morphSafety"] = ms
        req_path = save_json(d / f"obs_{name}.json", req)
        return cli("observe", book_path, req_path), req_path

    ms_cfg = dict(activeThreshold=0.05, overstackLimit=1.05)

    # Full timeline observe (summary-first, detail=false)
    full_obs, full_req = run_obs("full", 0, 170, ms_cfg)
    assert "observation" in full_obs and "morphSafety" in full_obs
    ms_out = full_obs["morphSafety"]
    assert "frames" not in ms_out, "summary-first must omit per-frame frames when detail=false"
    assert ms_out["activeThreshold"] == 0.05 and ms_out["overstackLimit"] == 1.05
    cat = ms_out["catalog"]
    assert cat["totalMorphs"] == 16 and cat["headRelevantMorphs"] == 15
    sparse_by_name = {m["name"]: m for m in cat["sparseOverlayMorphs"]}
    assert "forehead_mark" in sparse_by_name, sparse_by_name
    assert sparse_by_name["forehead_mark"]["cluster"] == "decal_or_sparse_overlay"
    assert sparse_by_name["forehead_mark"]["coarseRegion"] == "forehead"
    assert "shrink_pupil" in {m["name"] for m in cat["pupilScaleRiskMorphs"]}
    assert {"star_eye_z", "eye_mat_swap"}.issubset({m["name"] for m in cat["eyeOverlayMorphs"]})
    assert "shrink_pupil" not in {m["name"] for m in cat["eyeOverlayMorphs"]}
    assert "star_eye_z" not in {m["name"] for m in cat["pupilScaleRiskMorphs"]}

    def intervals_in(w_start: int, w_end: int) -> list[dict]:
        return [iv for iv in ms_out["intervals"] if iv["start"] >= w_start and iv["end"] <= w_end]

    # Window A [5, 8): wink_L + wink_R -> 0 MUTUAL_EXCLUSION_CONFLICT, 0 MORPH_OVERSTACK
    assert intervals_in(5, 8) == [], intervals_in(5, 8)

    # Window B [12, 16): wink_L + half_L -> 1 merged interval, exact start/end/frameCount/peakFrame/peakWeights
    win_b = intervals_in(12, 16)
    assert len(win_b) == 1, win_b
    iv_b = win_b[0]
    assert iv_b["code"] == "MUTUAL_EXCLUSION_CONFLICT" and iv_b["cluster"] == "eyelid_left"
    assert iv_b["start"] == 12 and iv_b["end"] == 16 and iv_b["frameCount"] == 4
    assert iv_b["peakFrame"] == 14
    assert iv_b["peakWeights"] == {"m0/f3": 0.5, "m0/f4": 0.5}, iv_b

    # Verify detail=true populates per-frame frames for Window B
    obs_b_det, _ = run_obs("win_b_detail", 12, 16, dict(ms_cfg, detail=True))
    ms_b_det = obs_b_det["morphSafety"]
    assert "frames" in ms_b_det and [f["frame"] for f in ms_b_det["frames"]] == [12, 13, 14, 15], ms_b_det
    assert len(ms_b_det["intervals"]) == 1 and ms_b_det["intervals"][0]["peakFrame"] == 14

    # Window C [22, 25): mouth_A (0.5) + mouth_corner_up (0.4) -> 0 conflict, 0 overstack (0.9 <= 1.05)
    assert intervals_in(22, 25) == [], intervals_in(22, 25)

    # Window D [30, 33): mouth_A (0.7) + mouth_corner_up (0.5) -> 0 conflict, YES MORPH_OVERSTACK (1.2 > 1.05)
    win_d = intervals_in(30, 33)
    assert len(win_d) == 1, win_d
    assert win_d[0]["code"] == "MORPH_OVERSTACK" and win_d[0]["cluster"] == "mouth"
    assert win_d[0]["start"] == 30 and win_d[0]["end"] == 33 and win_d[0]["frameCount"] == 3
    assert abs(win_d[0]["peakWeightSum"] - 1.2) < 1e-5, win_d[0]

    # Window E [38, 41): mouth_A (0.5) + mouth_Big (0.5) -> YES MUTUAL_EXCLUSION_CONFLICT, 0 overstack
    win_e = intervals_in(38, 41)
    assert len(win_e) == 1, win_e
    assert win_e[0]["code"] == "MUTUAL_EXCLUSION_CONFLICT" and win_e[0]["cluster"] == "mouth_primary"
    assert win_e[0]["tracks"] == ["m0/f0", "m0/f1"]

    # Window F [46, 49): shrink_pupil -> PUPIL_SCALE_CAUTION only
    win_f = intervals_in(46, 49)
    assert [iv["code"] for iv in win_f] == ["PUPIL_SCALE_CAUTION"], win_f

    # Window G [54, 57): star_eye_z -> EYE_OVERLAY_CAUTION only
    win_g = intervals_in(54, 57)
    assert [iv["code"] for iv in win_g] == ["EYE_OVERLAY_CAUTION"], win_g

    # Window H [62, 65): eye_mat_swap -> EYE_OVERLAY_CAUTION only
    win_h = intervals_in(62, 65)
    assert [iv["code"] for iv in win_h] == ["EYE_OVERLAY_CAUTION"], win_h

    # Window I [70, 73): grp_mouth_pupil -> expands Group child shrink_pupil -> PUPIL_SCALE_CAUTION
    win_i = intervals_in(70, 73)
    assert [iv["code"] for iv in win_i] == ["PUPIL_SCALE_CAUTION"], win_i

    # Windows J1/J2/J3: PMX 2.1 Flip [mouth_A, wink_R] at 0.2 (slot 0 = mouth_A) vs 0.8 (slot 1 = wink_R)
    win_j1 = intervals_in(78, 81)  # flip=0.2 + mouth_A=0.9 -> slot 0 overlaps mouth_A -> MORPH_OVERSTACK!
    assert any(iv["code"] == "MORPH_OVERSTACK" and iv["tracks"] == ["m0/f0", "m0/f11"] for iv in win_j1), win_j1
    win_j2 = intervals_in(84, 87)  # flip=0.2 + wink_R=0.9 -> slot 0 (mouth_A) does NOT overlap wink_R -> 0 issues!
    assert win_j2 == [], win_j2
    win_j3 = intervals_in(90, 93)  # flip=0.8 + wink_R=0.5 -> slot 1 (wink_R) overlaps wink_R -> MORPH_OVERSTACK!
    assert any(iv["code"] == "MORPH_OVERSTACK" and iv["tracks"] == ["m0/f11", "m0/f5"] for iv in win_j3), win_j3

    # Windows K1/K2: PMX 2.1 Flip [shrink_pupil, star_eye_z] at 0.2 -> PUPIL_SCALE_CAUTION only; at 0.8 -> EYE_OVERLAY_CAUTION only
    win_k1 = intervals_in(98, 101)
    assert [iv["code"] for iv in win_k1] == ["PUPIL_SCALE_CAUTION"], win_k1
    win_k2 = intervals_in(104, 107)
    assert [iv["code"] for iv in win_k2] == ["EYE_OVERLAY_CAUTION"], win_k2

    # Window L [110, 113): body_hem + forehead_mark -> 0 conflict/caution intervals
    assert intervals_in(110, 113) == [], intervals_in(110, 113)

    # Runtime Flip/Group branch isolation regressions (Fix R1):
    # Window M1 [118, 121): Panel-3 Flip flip_p3_mouth_wink (0.8 -> slot 1 = wink_R) + mouth_A (0.6, sum=1.4)
    # -> 0 MUTUAL_EXCLUSION_CONFLICT and 0 MORPH_OVERSTACK on mouth_primary!
    assert intervals_in(118, 121) == [], intervals_in(118, 121)

    # Window M2 [126, 129): Panel-3 Flip flip_p3_mouth_wink (0.7 -> slot 1 = wink_R) + wink_R (0.3, sum=1.0)
    # -> YES MUTUAL_EXCLUSION_CONFLICT on eyelid_right, 0 MORPH_OVERSTACK!
    win_m2 = intervals_in(126, 129)
    assert any(
        iv["code"] == "MUTUAL_EXCLUSION_CONFLICT"
        and iv["cluster"] == "eyelid_right"
        and iv["tracks"] == ["m0/f14", "m0/f5"]
        for iv in win_m2
    ), win_m2
    assert not any(iv["code"] == "MORPH_OVERSTACK" for iv in win_m2), win_m2

    # Window M3 [134, 137): Panel-3 Flip flip_p3_mouth_wink (0.2 -> slot 0 = mouth_A) + mouth_Big (0.5, sum=0.7)
    # -> YES MUTUAL_EXCLUSION_CONFLICT on mouth_primary, 0 MORPH_OVERSTACK!
    win_m3 = intervals_in(134, 137)
    assert any(
        iv["code"] == "MUTUAL_EXCLUSION_CONFLICT"
        and iv["cluster"] == "mouth_primary"
        and iv["tracks"] == ["m0/f1", "m0/f14"]
        for iv in win_m3
    ), win_m3
    assert not any(iv["code"] == "MORPH_OVERSTACK" for iv in win_m3), win_m3

    # Window N [142, 145): Group grp_tiny_mouth ([(mouth_A, 0.02)]) at 0.8 (effective 0.016 < 0.05 -> empty ActiveLeaves) + mouth_A (0.6)
    # -> 0 MUTUAL_EXCLUSION_CONFLICT and 0 MORPH_OVERSTACK!
    assert intervals_in(142, 145) == [], intervals_in(142, 145)

    # Window O [150, 153): binary PMM negative-weight Flip (-0.6 -> SelectFlipSlot == -1) + mouth_A (0.6)
    # -> 0 MUTUAL_EXCLUSION_CONFLICT and 0 MORPH_OVERSTACK!
    assert intervals_in(150, 153) == [], intervals_in(150, 153)
    obs_neg, _ = run_obs("neg_flip_check", 150, 153, ms_cfg)
    f14_trace = next(t for t in obs_neg["observation"]["traces"] if t["track"] == "m0/f14")
    assert abs(f14_trace["first"]["weight"] - (-0.6)) < 1e-5, f14_trace
    assert obs_neg["morphSafety"]["intervals"] == [], obs_neg["morphSafety"]

    # Verify --report-v1 WITH morphSafety has hasMorphSafety=True
    rep_with_ms = report_cli("observe", book_path, full_req, command="observe")
    assert rep_with_ms.get("hasMorphSafety") is True and len(rep_with_ms) == 14, rep_with_ms

    # Verify backward compatibility when morphSafety is OMITTED: exact 13-key --report-v1 summary, no morphSafety!
    plain_obs, plain_req = run_obs("plain", 0, 20, None)
    assert "morphSafety" not in plain_obs and "observation" not in plain_obs and "traces" in plain_obs
    rep_plain = report_cli("observe", book_path, plain_req, command="observe")
    expected_13_keys = {
        "revision", "actor", "start", "end", "frameCount", "trackCount",
        "verifiedCount", "verifiedAllEqual", "substitutedSavedLight",
        "physicsSimulationMode", "hasRhythm", "hasContact", "hasPoseIntent",
    }
    assert set(rep_plain.keys()) == expected_13_keys and len(rep_plain) == 13, rep_plain
    assert "morphSafety" not in rep_plain and "hasMorphSafety" not in rep_plain
    passed("Suite 1b: observe.morphSafety timeline conflicts, overstack, eye cautions, Group/Flip slots, contiguous intervals, detail=true & 13-key backward compat")

    # ----- Suite 2: blend additive morphSafety & unchanged 17-key --report-v1 -----
    blend_req = save_json(
        d / "blend_req.json",
        dict(
            revision=rev,
            actor=0,
            modelSha256=pmx_sha,
            start=0,
            end=1,
            weights=[
                dict(track="m0/f0", pmxIndex=0, weight=0.5),
                dict(track="m0/f1", pmxIndex=1, weight=0.5),
            ],
            faces=parts["mouth_faces"][:4],
            maxVertices=100000,
            maxPairs=5000,
        ),
    )
    blend_full = cli("blend", book_path, blend_req)
    assert "morphSafety" in blend_full, blend_full.keys()
    bms = blend_full["morphSafety"]
    assert bms["counts"]["mutualExclusion"] == 1 and bms["counts"]["overstack"] == 0, bms
    assert any(
        f["code"] == "MUTUAL_EXCLUSION_CONFLICT" and f["cluster"] == "mouth_primary"
        for f in bms["findings"]
    ), bms["findings"]
    assert [m["name"] for m in bms["morphs"]] == ["mouth_A", "mouth_Big"]

    blend_rep = report_cli("blend", book_path, blend_req, command="blend")
    expected_17_keys = {
        "revision", "actor", "modelSha256", "start", "end", "frameCount",
        "morphCount", "faceCount", "vertexCount", "complete", "visitedPerFrame",
        "totalPerFrame", "combinedCrosses", "permittedCrosses", "uncertainPairs",
        "combinationOnlyCrosses", "substitutedSavedLight",
    }
    assert set(blend_rep.keys()) == expected_17_keys and len(blend_rep) == 17, blend_rep
    assert "morphSafety" not in blend_rep and "hasMorphSafety" not in blend_rep
    passed("Suite 2: blend additive morphSafety (MUTUAL_EXCLUSION_CONFLICT) & exact unchanged 17-key --report-v1")

    return pmx_path, pmm_path, book_path


# =====================================================================
# SUITE 3: render-morph-sheet Direct .pmx, .pmm, .ydlp + --pmx-map +
#          Unicode Labels + --report-v1 Canary Check + 0-Morph PMX
# =====================================================================
def run_suite_3():
    d = out / "s3_render_sheet"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    verts, faces, materials, bones, parts = build_rich_character_geometry()
    # Direct .pmx with CJK + Latin + duplicate + empty morph names!
    unicode_morphs = [
        ("あ", "a", 3, 1, [(v, 0.0, -0.22, 0.0) for v in parts["mouth_lower"]]),
        ("驚かす", "surprise", 2, 1, [(v, 0.0, 0.14, 0.0) for v in parts["eyelid_L"] + parts["eyelid_R"]]),
        ("星目", "star_eye", 2, 1, [(v, 0.0, 0.0, -0.09) for v in parts["eye_decal"]]),
        ("脸红", "blush", 4, 1, [(v, 0.0, 0.0, -0.04) for v in parts["forehead"]]),
        ("dup_latin", "dup_latin", 2, 1, [(v, 0.0, -0.15, 0.0) for v in parts["eyelid_L"]]),
        ("dup_latin", "dup_latin", 2, 1, [(v, 0.0, -0.15, 0.0) for v in parts["eyelid_R"]]),
        ("", "", 3, 1, [(v, 0.0, 0.08, 0.0) for v in parts["mouth_upper"]]),
    ]
    uni_pmx_bytes = build_pmx(
        name="UnicodeMorphRig",
        english_name="UnicodeMorphRig",
        version=2.0,
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=unicode_morphs,
    )
    uni_pmx = d / "unicode_rig.pmx"
    uni_pmx.write_bytes(uni_pmx_bytes)

    # 3a. Direct .pmx with default tileSize=256
    req_default = save_json(d / "req_default.json", {})
    out_direct = d / "direct_pmx_sheet"
    res_direct = cli("render-morph-sheet", uni_pmx, req_default, out_direct)
    assert res_direct["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res_direct
    assert res_direct["modernV2"] is (not EXPECT_CPU), res_direct
    assert res_direct["physicsBackend"] == "off", res_direct
    assert res_direct["tileSize"] == 256 and res_direct["pageCount"] == 1
    assert res_direct["morphCount"] == 7 and res_direct["tileCount"] == 8  # Neutral + 7 morphs

    page1 = res_direct["pages"][0]
    assert page1["file"] == "sheet-01.png" and page1["cols"] == 8 and page1["rows"] == 1
    assert page1["width"] == 8 * 256 and page1["height"] == 1 * 256
    sheet1_path = out_direct / "sheet-01.png"
    manifest_path = out_direct / "morph-sheet.json"
    assert sheet1_path.is_file() and manifest_path.is_file()
    assert sha256_file(manifest_path) == res_direct["manifest"]["sha256"]

    _, _, rows_direct = assert_png_valid(
        sheet1_path,
        expected_size=(8 * 256, 256),
        expected_sha256=page1["sha256"],
    )
    manifest_direct = json.loads(manifest_path.read_text(encoding="utf-8"))
    assert manifest_direct["schema"] == "ydl-morph-sheet/1"
    assert [t["labelCode"] for t in manifest_direct["tiles"]] == ["NEUTRAL", "f0", "f1", "f2", "f3", "f4", "f5", "f6"]
    assert [t["name"] for t in manifest_direct["tiles"]] == [
        "Neutral", "あ", "驚かす", "星目", "脸红", "dup_latin", "dup_latin", "morph_6",
    ]
    for tile in manifest_direct["tiles"]:
        assert_tile_label_strip_non_blank(
            rows_direct,
            tile_x=tile["x"],
            tile_y=tile["y"],
            tile_size=256,
            label_desc=f"{tile['labelCode']} {tile['name']}",
            check_name_region=True,
        )
    passed("Suite 3a: render-morph-sheet direct .pmx (CJK/Latin/duplicate/empty morphs, tileSize=256, physicsBackend=off, non-blank label strips)")

    # 3b. External --pmx-map on .ydlp & .pmm + negative external guards + --report-v1 canary check
    canary_vault = d / "SecretM9Vault"
    canary_vault.mkdir()
    (canary_vault / "white.bmp").write_bytes(WHITE_BMP)
    canary_morphs = [
        ("SecretMorphCanaryA", "SecretMorphCanaryA", 3, 1, [(v, 0.0, -0.22, 0.0) for v in parts["mouth_lower"]]),
        ("SecretMorphCanaryEye", "SecretMorphCanaryEye", 2, 1, [(v, 0.0, 0.0, -0.09) for v in parts["eye_decal"]]),
    ]
    canary_pmx_bytes = build_pmx(
        name="SecretActorM9",
        english_name="SecretActorM9",
        version=2.0,
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=canary_morphs,
    )
    canary_pmx = canary_vault / "SecretActorM9.pmx"
    canary_pmx.write_bytes(canary_pmx_bytes)

    proj_dir = d / "ext_proj"
    proj_dir.mkdir()
    ext_pmm = proj_dir / "ext_scene.pmm"
    ext_map = proj_dir / "secret_m9_map.json"
    cli(
        "init-pmm",
        save_json(
            proj_dir / "ext_recipe.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[dict(path=str(canary_pmx))],
            ),
        ),
        ext_pmm,
        "--emit-pmx-map",
        ext_map,
    )
    ext_scope = save_json(
        proj_dir / "ext_scope.json",
        dict(actor=0, start=0, end=11, tracks=["m0/b0", "m0/f0"], locks=[]),
    )
    ext_ydlp = proj_dir / "ext_scene.ydlp"
    cli("--pmx-map", ext_map, "import", ext_pmm, 932, ext_scope, ext_ydlp)

    canaries = (
        b"SecretM9Vault",
        b"SecretActorM9",
        b"SecretMorphCanaryA",
        b"SecretMorphCanaryEye",
        b"secret_m9_map.json",
    )

    # Reject --pmx-map on direct .pmx
    cli(
        "--pmx-map",
        ext_map,
        "render-morph-sheet",
        uni_pmx,
        req_default,
        d / "blocked_pmx_map",
        error="external PMX bindings cannot be used with .pmx input",
        canaries=canaries,
    )
    assert not (d / "blocked_pmx_map").exists()

    # Reject out-of-folder destination under --pmx-map on .ydlp and .pmm
    req_actor0 = save_json(proj_dir / "req_actor0.json", dict(actor=0, tileSize=128))
    cli(
        "--pmx-map",
        ext_map,
        "render-morph-sheet",
        ext_ydlp,
        req_actor0,
        d / "outside_ydlp_sheet",
        error="save render in template directory",
        canaries=canaries,
    )
    assert not (d / "outside_ydlp_sheet").exists()
    cli(
        "--pmx-map",
        ext_map,
        "render-morph-sheet",
        ext_pmm,
        932,
        req_actor0,
        d / "outside_pmm_sheet",
        error="save render in template directory",
        canaries=canaries,
    )
    assert not (d / "outside_pmm_sheet").exists()

    # Valid --report-v1 + --pmx-map on .ydlp AND .pmm -> zero canary leaks!
    ydlp_sheet_dir = proj_dir / "ydlp_sheet"
    rep_ydlp = report_cli(
        "--pmx-map",
        ext_map,
        "render-morph-sheet",
        ext_ydlp,
        req_actor0,
        ydlp_sheet_dir,
        command="render-morph-sheet",
        canaries=canaries,
    )
    assert rep_ydlp["physicsBackend"] == "off" and rep_ydlp["tileCount"] == 3 and rep_ydlp["morphCount"] == 2
    assert "tiles" not in rep_ydlp, "--report-v1 must omit raw morph names"
    assert (ydlp_sheet_dir / "sheet-01.png").is_file() and (ydlp_sheet_dir / "morph-sheet.json").is_file()

    pmm_sheet_dir = proj_dir / "pmm_sheet"
    rep_pmm = report_cli(
        "--pmx-map",
        ext_map,
        "render-morph-sheet",
        ext_pmm,
        932,
        req_actor0,
        pmm_sheet_dir,
        command="render-morph-sheet",
        canaries=canaries,
    )
    assert rep_pmm["physicsBackend"] == "off" and rep_pmm["tileCount"] == 3 and rep_pmm["morphCount"] == 2
    assert "tiles" not in rep_pmm
    assert (pmm_sheet_dir / "sheet-01.png").is_file() and (pmm_sheet_dir / "morph-sheet.json").is_file()
    passed("Suite 3b: render-morph-sheet .ydlp & .pmm with --pmx-map, direct-.pmx/out-of-folder rejections, zero canary leak on --report-v1")

    # 3c. Synthetic 0-morph PMX -> clean 1-tile Neutral sheet without crashing
    zero_pmx_bytes = build_pmx(
        name="ZeroMorphRig",
        english_name="ZeroMorphRig",
        version=2.0,
        vertices=verts,
        faces=faces,
        materials=materials,
        bones=bones,
        morphs=[],
    )
    zero_pmx = d / "zero_morph.pmx"
    zero_pmx.write_bytes(zero_pmx_bytes)
    zero_out = d / "zero_sheet"
    res_zero = cli("render-morph-sheet", zero_pmx, req_default, zero_out)
    assert res_zero["physicsBackend"] == "off" and res_zero["morphCount"] == 0 and res_zero["tileCount"] == 1
    assert res_zero["pageCount"] == 1
    assert_png_valid(zero_out / "sheet-01.png", expected_size=(256, 256), expected_sha256=res_zero["pages"][0]["sha256"])
    zero_manifest = json.loads((zero_out / "morph-sheet.json").read_text(encoding="utf-8"))
    assert len(zero_manifest["tiles"]) == 1 and zero_manifest["tiles"][0]["labelCode"] == "NEUTRAL"
    assert zero_manifest["tiles"][0]["pmxIndex"] is None
    passed("Suite 3c: 0-morph PMX renders 1-tile Neutral sheet cleanly")


# =====================================================================
# SUITE 4: Auto-Pagination Above 64 Tiles (70 morphs + Neutral = 71 tiles)
# =====================================================================
def run_suite_4():
    d = out / "s4_pagination"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    verts, faces, materials, bones, parts = build_rich_character_geometry()
    many_morphs = []
    for i in range(70):
        # Alternate mouth & eyelid vertices so all 70 are head-relevant Position morphs
        if i % 2 == 0:
            dy = -0.05 - 0.002 * i
            offsets = [(v, 0.0, dy, 0.0) for v in parts["mouth_lower"][:4]]
            panel = 3
        else:
            dy = -0.04 - 0.002 * i
            offsets = [(v, 0.0, dy, 0.0) for v in parts["eyelid_L"][:4]]
            panel = 2
        many_morphs.append((f"m_{i:02d}", f"m_{i:02d}", panel, 1, offsets))

    pmx_70 = d / "many_morphs.pmx"
    pmx_70.write_bytes(
        build_pmx(
            name="ManyMorphs70",
            english_name="ManyMorphs70",
            version=2.0,
            vertices=verts,
            faces=faces,
            materials=materials,
            bones=bones,
            morphs=many_morphs,
        )
    )

    req_page = save_json(d / "req_page.json", dict(tileSize=128, maxCols=8, maxTilesPerPage=64))
    out_pages = d / "paginated_sheet"
    res = cli("render-morph-sheet", pmx_70, req_page, out_pages)
    assert res["backend"] == ("cpu" if EXPECT_CPU else "d3d12"), res
    assert res["physicsBackend"] == "off"
    assert res["morphCount"] == 70 and res["tileCount"] == 71 and res["pageCount"] == 2, res

    p1, p2 = res["pages"]
    assert p1["page"] == 1 and p1["file"] == "sheet-01.png" and p1["tileCount"] == 64
    assert (p1["cols"], p1["rows"], p1["width"], p1["height"]) == (8, 8, 1024, 1024), p1
    assert p2["page"] == 2 and p2["file"] == "sheet-02.png" and p2["tileCount"] == 7
    assert (p2["cols"], p2["rows"], p2["width"], p2["height"]) == (7, 1, 896, 128), p2

    assert_png_valid(out_pages / "sheet-01.png", expected_size=(1024, 1024), expected_sha256=p1["sha256"])
    assert_png_valid(out_pages / "sheet-02.png", expected_size=(896, 128), expected_sha256=p2["sha256"])

    manifest = json.loads((out_pages / "morph-sheet.json").read_text(encoding="utf-8"))
    tiles = manifest["tiles"]
    assert len(tiles) == 71
    for k, tile in enumerate(tiles):
        assert tile["tileIndex"] == k
        if k == 0:
            assert tile["pmxIndex"] is None and tile["labelCode"] == "NEUTRAL"
        else:
            assert tile["pmxIndex"] == k - 1 and tile["labelCode"] == f"f{k - 1}"
        if k < 64:
            exp_page, exp_col, exp_row = 1, k % 8, k // 8
        else:
            exp_page, exp_col, exp_row = 2, (k - 64) % 7, 0
        assert (tile["page"], tile["col"], tile["row"], tile["x"], tile["y"], tile["width"], tile["height"]) == (
            exp_page,
            exp_col,
            exp_row,
            exp_col * 128,
            exp_row * 128,
            128,
            128,
        ), (k, tile)
    passed("Suite 4: auto-pagination for 70 morphs + Neutral (71 tiles -> sheet-01.png 1024x1024 & sheet-02.png 896x128)")


# =====================================================================
# SUITE 5: Negative / Boundary Validation
# =====================================================================
def run_suite_5(pmx_path: Path, pmm_path: Path, book_path: Path):
    d = out / "s5_negative"
    d.mkdir()

    # 5a. Invalid activeThreshold (0, 1.5, NaN) and invalid overstackLimit (0.1, 10)
    for label, ms_val, exp_err in [
        ("active_0", dict(activeThreshold=0.0), "activeThreshold"),
        ("active_1_5", dict(activeThreshold=1.5), "activeThreshold"),
        ("overstack_0_1", dict(overstackLimit=0.1), "overstackLimit"),
        ("overstack_10", dict(overstackLimit=10.0), "overstackLimit"),
    ]:
        req_p = save_json(
            d / f"obs_{label}.json",
            dict(actor=0, tracks=["m0/b0", "m0/f0"], start=0, end=5, morphSafety=ms_val),
        )
        cli("observe", book_path, req_p, error=exp_err)

    # Literal NaN & string "NaN" both rejected cleanly
    nan_raw = d / "obs_nan_raw.json"
    nan_raw.write_text(
        '{"actor":0,"tracks":["m0/b0","m0/f0"],"start":0,"end":5,"morphSafety":{"activeThreshold":NaN}}',
        encoding="utf-8",
    )
    cli("observe", book_path, nan_raw, error="")
    nan_str = save_json(
        d / "obs_nan_str.json",
        dict(actor=0, tracks=["m0/b0", "m0/f0"], start=0, end=5, morphSafety=dict(activeThreshold="NaN")),
    )
    cli("observe", book_path, nan_str, error="")

    # 5b. Invalid render-morph-sheet tileSize, maxCols, maxTilesPerPage, morphIndices, actor
    for label, req_obj, exp_err in [
        ("tile_63", dict(tileSize=63), "tileSize"),
        ("tile_65_odd", dict(tileSize=65), "tileSize"),
        ("tile_600", dict(tileSize=600), "tileSize"),
        ("cols_0", dict(maxCols=0), "maxCols"),
        ("cols_17", dict(maxCols=17), "maxCols"),
        ("tiles_0", dict(maxTilesPerPage=0), "maxTilesPerPage"),
        ("tiles_129", dict(maxTilesPerPage=129), "maxTilesPerPage"),
        ("idx_unknown", dict(morphIndices=[999]), "out of range"),
        ("idx_neg", dict(morphIndices=[-1]), "non-negative"),
        ("idx_empty", dict(morphIndices=[]), "morphIndices"),
        ("idx_dup", dict(morphIndices=[0, 0]), "distinct"),
        ("pmx_actor_nonzero", dict(actor=1), "actor must be 0 or omitted"),
    ]:
        req_p = save_json(d / f"sheet_{label}.json", req_obj)
        target = d / f"out_{label}"
        cli("render-morph-sheet", pmx_path, req_p, target, error=exp_err)
        assert not target.exists(), target

    # Missing actor on .pmm input rejected
    req_no_actor = save_json(d / "sheet_pmm_no_actor.json", dict(tileSize=128))
    cli("render-morph-sheet", pmm_path, 932, req_no_actor, d / "out_pmm_no_actor", error="actor is required")
    assert not (d / "out_pmm_no_actor").exists()

    # Existing output directory rejected without modifying existing contents
    existing_dir = d / "existing_dir"
    existing_dir.mkdir()
    sentinel = existing_dir / "keep.txt"
    sentinel.write_text("do-not-touch", encoding="utf-8")
    before = snapshot_dir(existing_dir)
    cli("render-morph-sheet", pmx_path, save_json(d / "req_ok.json", dict(tileSize=128)), existing_dir, error="destination exists")
    assert snapshot_dir(existing_dir) == before
    passed("Suite 5: negative & boundary validation (thresholds, NaN, tileSize, maxCols, maxTilesPerPage, existing dir, morphIndices)")


pmx_s1, pmm_s1, book_s1 = run_suites_1_and_2()
run_suite_3()
run_suite_4()
run_suite_5(pmx_s1, pmm_s1, book_s1)
print(f"ALL M9 SUITES PASSED (renderer={RENDERER_MODE})", flush=True)
