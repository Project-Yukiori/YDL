"""End-to-end verification of Ydl.Pmm Yukiori engine integration:
init-pmm, BepuMmd --verify + --indoor-lights export-pma, render-frames, render-video, and --report-v1.

Covers 5 comprehensive test suites using 100% self-authored synthetic PMX/TGA/PNG fixtures:
1. init-pmm: positive multi-actor CP936 (mixed Japanese half-width katakana + Chinese names) &
   CP932 rotationQuat recipes, --emit-pmx-map parity, byte-exact roundtrip, inspect/bindings/import/
   pma-classify compatibility, plus full negative rejection matrix.
2. export-pma: --verify --physics BepuMmd --indoor-lights (real managed BepuMmd runtime verification
   and native stage light placement in project.mmdscene), Bullet metadata-only verify, and
   default unverified/no-indoor-lights baselines.
3. render-frames: CPU kinematic path (YDL_RENDERER=cpu, physicsMode=off) across .pma/.pmm/.ydlp
   with PNG + contact_sheet.png verification, full negative gate matrix, and hardware D3D12 Modern V2
   + BepuMmd + multi-style (star-rail, wuthering-waves, endfield) verification when not forced to CPU.
4. render-video: negative gate matrix (missing YDL_FFMPEG/YDL_FFPROBE, CPU refusal, overwrite refusal,
   encoder/extension mismatch) plus full hardware D3D12 Modern V2 + BepuMmd + H.264 MP4 + ffprobe
   decode validation + single-pass contact sheet when GPU and YDL_FFMPEG/YDL_FFPROBE are available.
5. --report-v1: exact ydl-cli/1 envelope, stage/code/argument checks, and strict zero-leak canary
   enforcement across stdout and stderr for init-pmm, render-frames, and render-video.
"""
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import zipfile
import zlib
from pmm.rig import integer, text

if not __debug__:
    raise RuntimeError("assertions required")

REPO_ROOT = Path(__file__).resolve().parents[1]
DEFAULT_DLL = REPO_ROOT / "Pmm" / "bin" / "Release" / "net10.0-windows" / "Ydl.Pmm.dll"


def parse_args(argv: list[str]) -> tuple[Path, Path]:
    if len(argv) <= 1:
        return DEFAULT_DLL.resolve(), Path("yukiori-render-result").resolve()
    if len(argv) == 2:
        if argv[1].lower().endswith(".dll"):
            return Path(argv[1]).resolve(), Path("yukiori-render-result").resolve()
        return DEFAULT_DLL.resolve(), Path(argv[1]).resolve()
    return Path(argv[1]).resolve(), Path(argv[2]).resolve()


dll, out = parse_args(sys.argv)
assert dll.is_file(), f"Ydl.Pmm.dll not found: {dll}"
out.mkdir(parents=True, exist_ok=False)

PNG_SIG = b"\x89PNG\r\n\x1a\n"
ZERO_V = (0.0, 0.0, 0.0)


def passed(label: str):
    print("PASS", label, flush=True)


def skipped(label: str):
    print("SKIP", label, flush=True)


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


def cli(*args, env: dict[str, str] | None = None, error: str | None = None,
        code: int = 1, canaries: tuple[bytes, ...] = ()):
    p = subprocess.run(["dotnet", str(dll), *map(str, args)], capture_output=True, env=env)
    check_no_leak(p.stdout + p.stderr, args[:5], canaries)
    if error is not None:
        assert p.returncode == code, (args[:6], p.returncode, p.stdout[:300], p.stderr[:500])
        assert not p.stdout, (args[:6], p.stdout[:300])
        payload = json.loads(p.stderr)
        msg = payload["error"]["message"] if isinstance(payload.get("error"), dict) else payload["error"]
        if error:
            assert error in msg, (args[:6], error, payload)
        return payload
    assert p.returncode == 0, (args[:6], p.returncode, p.stderr[:600])
    assert not p.stderr, (args[:6], p.stderr[:400])
    return json.loads(p.stdout) if p.stdout else None


def report_cli(*args, env: dict[str, str] | None = None, fail: str | None = None,
               code: str | None = None, codes: tuple[str, ...] | None = None,
               arg: int | None = None, command: str | None = None,
               canaries: tuple[bytes, ...] = ()):
    p = subprocess.run(["dotnet", str(dll), "--report-v1", *map(str, args)], capture_output=True, env=env)
    check_no_leak(p.stdout + p.stderr, ("--report-v1", *args[:5]), canaries)
    expect_fail = (fail is not None) or (code is not None) or (codes is not None)
    assert p.returncode == int(expect_fail), (args[:6], p.returncode, p.stdout[:300], p.stderr[:500])
    assert not (p.stdout if expect_fail else p.stderr), (args[:6], p.stdout[:200], p.stderr[:300])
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
        if codes is not None:
            assert err["code"] in codes, (args[:6], codes, payload)
        if arg is not None:
            assert err["argument"] == arg, (args[:6], arg, payload)
        return payload
    assert payload["error"] is None, payload
    return payload["result"]


def assert_valid_png(path: Path, expected_sha256: str | None = None,
                     expected_size: tuple[int, int] | None = None) -> bytes:
    assert path.is_file(), f"missing PNG: {path}"
    raw = path.read_bytes()
    assert len(raw) > 33 and raw[:8] == PNG_SIG, (path, raw[:16])
    assert raw[12:16] == b"IHDR", (path, raw[12:16])
    w, h = struct.unpack_from(">II", raw, 16)
    assert w > 0 and h > 0, (path, w, h)
    if expected_size is not None:
        assert (w, h) == expected_size, (path, (w, h), expected_size)
    if expected_sha256 is not None:
        assert sha256_bytes(raw) == expected_sha256, (path, expected_sha256)
    return raw


# =====================================================================
# Pure-stdlib Synthetic Texture Writers (24-bit TGA, 32-bit RLE zero-alpha TGA, PNG)
# =====================================================================

def make_tga_24_uncompressed(width: int, height: int, rgb: tuple[int, int, int]) -> bytes:
    """Create a valid 24-bit uncompressed top-to-bottom TGA (imageType=2, bpp=24)."""
    r, g, b = rgb
    header = struct.pack(
        "<BBBHHBHHHHBB",
        0,      # idLength
        0,      # colorMapType
        2,      # imageType: uncompressed true-color
        0, 0, 0,  # color map spec
        0, 0,   # xOrigin, yOrigin
        width, height,
        24,     # bpp
        0x20,   # descriptor: top-to-bottom, 0 alpha bits
    )
    pixel = bytes([b, g, r])
    return header + pixel * (width * height)


def make_tga_32_rle_zero_alpha(width: int, height: int, rgb: tuple[int, int, int]) -> bytes:
    """Create a valid 32-bit RLE TGA with descriptor=0x00 and alpha=0 on every pixel.
    Exercises the zero-alpha opaque-promotion guard in the TGA decoder."""
    assert 1 <= width <= 128
    r, g, b = rgb
    header = struct.pack(
        "<BBBHHBHHHHBB",
        0,      # idLength
        0,      # colorMapType
        10,     # imageType: RLE true-color
        0, 0, 0,  # color map spec
        0, 0,   # xOrigin, yOrigin
        width, height,
        32,     # bpp
        0x00,   # descriptor: bottom-to-top, 0 attribute/alpha bits (triggers zero-alpha guard)
    )
    row_packet = bytes([0x80 | (width - 1), b, g, r, 0])
    return header + row_packet * height


def make_png_rgba(width: int, height: int, rgba: tuple[int, int, int, int]) -> bytes:
    """Create a valid RGBA PNG using Python stdlib zlib/struct only."""
    def chunk(tag: bytes, payload: bytes) -> bytes:
        return struct.pack(">I", len(payload)) + tag + payload + struct.pack(">I", zlib.crc32(tag + payload) & 0xFFFFFFFF)

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    row = b"\x00" + bytes(rgba) * width
    idat = zlib.compress(row * height, level=6)
    return PNG_SIG + chunk(b"IHDR", ihdr) + chunk(b"IDAT", idat) + chunk(b"IEND", b"")


# =====================================================================
# Pure-stdlib Synthetic PMX 2.0 Builders (with Rigid Bodies & Joints)
# =====================================================================

def box_geometry_uv(
    xmin: float, xmax: float, ymin: float, ymax: float, zmin: float, zmax: float,
    bone_idx: int = 0, inward: bool = False,
) -> tuple[list[tuple[float, float, float, float, float, float, float, float, int]], list[tuple[int, int, int]]]:
    """Axis-aligned box with unit normals and valid UVs.
    When inward=True, ceiling faces point downward (ny = -1) for indoor enclosure classification."""
    # Vertices: (x, y, z, nx, ny, nz, u, v, bone_idx)
    verts = [
        (xmin, ymin, zmin, 0.0, 0.0, -1.0, 0.0, 1.0, bone_idx),  # 0
        (xmax, ymin, zmin, 0.0, 0.0, -1.0, 1.0, 1.0, bone_idx),  # 1
        (xmax, ymin, zmax, 0.0, 0.0,  1.0, 1.0, 0.0, bone_idx),  # 2
        (xmin, ymin, zmax, 0.0, 0.0,  1.0, 0.0, 0.0, bone_idx),  # 3
        (xmin, ymax, zmin, 0.0, 1.0, -1.0, 0.0, 0.0, bone_idx),  # 4
        (xmax, ymax, zmin, 0.0, 1.0, -1.0, 1.0, 0.0, bone_idx),  # 5
        (xmax, ymax, zmax, 0.0, 1.0,  1.0, 1.0, 1.0, bone_idx),  # 6
        (xmin, ymax, zmax, 0.0, 1.0,  1.0, 0.0, 1.0, bone_idx),  # 7
    ]
    if inward:
        faces = [
            (4, 5, 6), (4, 6, 7),  # ceiling (downward normal ny = -1)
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


def build_pmx(
    *,
    name: str,
    english_name: str = "",
    vertices: list[tuple[float, float, float, float, float, float, float, float, int]],
    faces: list[tuple[int, int, int]],
    textures: tuple[str, ...],
    materials: list[tuple[str, tuple[float, float, float], int, int, int]],
    bones: list[tuple[str, str, tuple[float, float, float], int, int, int, bytes]],
    morphs: list[tuple[str, int, int, list[tuple[int, float, float, float]]]] = (),
    rigid_bodies: list[tuple] = (),
    joints: list[tuple] = (),
) -> bytes:
    """Build a valid PMX 2.0 binary (UTF-8, uint16 vertex indices, int8 bone/tex/mat/morph/rb indices)."""
    assert len(vertices) < 65535 and len(bones) < 127 and len(rigid_bodies) < 127
    data = bytearray()
    data += struct.pack("<4sf9B", b"PMX ", 2.0, 8, 1, 0, 2, 1, 1, 1, 1, 1)
    data += text(name) + text(english_name) + text("") + text("")

    data += integer(len(vertices))
    for vx, vy, vz, nx, ny, nz, u, v, bidx in vertices:
        inv_n = (nx * nx + ny * ny + nz * nz) ** 0.5
        if inv_n > 1e-6:
            nx, ny, nz = nx / inv_n, ny / inv_n, nz / inv_n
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


def build_hero_pmx(name: str = "HeroRig") -> bytes:
    """Synthetic humanoid character PMX 2.0 with:
    - Mixed Japanese half-width katakana ('ｾﾝﾀｰ', 'ﾊﾝｶｸ') + Chinese ('中文骨') + standard bones
    - Placement bone '全ての親' + IK bones ('左足ＩＫ', '右足ＩＫ')
    - Two TGA textures (24-bit uncompressed + 32-bit RLE zero-alpha guard)
    - 1 kinematic static rigid body + 1 dynamic rigid body + 1 spring-6dof joint for BepuMmd."""
    body_v, body_f = box_geometry_uv(-1.6, 1.6, 0.0, 12.0, -1.0, 1.0, bone_idx=1, inward=False)
    head_base = len(body_v)
    head_v, head_f_raw = box_geometry_uv(-1.1, 1.1, 12.0, 16.0, -0.9, 0.9, bone_idx=4, inward=False)
    head_f = [(a + head_base, b + head_base, c + head_base) for a, b, c in head_f_raw]
    tassel_base = head_base + len(head_v)
    tassel_v, tassel_f_raw = box_geometry_uv(-0.35, 0.35, 10.5, 12.2, 0.5, 1.1, bone_idx=6, inward=False)
    tassel_f = [(a + tassel_base, b + tassel_base, c + tassel_base) for a, b, c in tassel_f_raw]

    verts = body_v + head_v + tassel_v
    faces = body_f + head_f + tassel_f

    bones = [
        ("全ての親", "mother",      (0.0,  0.0,  0.0), -1, 0, 0x1E, b""),
        ("ｾﾝﾀｰ",    "center",      (0.0,  8.0,  0.0),  0, 0, 0x1E, b""),
        ("上半身",  "upper body",  (0.0, 10.0,  0.0),  1, 0, 0x1A, b""),
        ("首",      "neck",        (0.0, 13.0,  0.0),  2, 0, 0x1A, b""),
        ("頭",      "head",        (0.0, 14.0,  0.0),  3, 0, 0x1A, b""),
        ("下半身",  "lower body",  (0.0,  9.5,  0.0),  1, 0, 0x1A, b""),
        ("中文骨",  "cn_tassel",   (0.0, 12.0,  0.6),  2, 1, 0x1A, b""),
        ("左腕",    "left arm",    (1.2, 13.0,  0.0),  2, 0, 0x1A, b""),
        ("左ひじ",  "left elbow",  (1.2, 11.5,  0.0),  7, 0, 0x1A, b""),
        ("左手首",  "left wrist",  (1.2, 10.1,  0.0),  8, 0, 0x1A, b""),
        ("右腕",    "right arm",   (-1.2, 13.0, 0.0),  2, 0, 0x1A, b""),
        ("右ひじ",  "right elbow", (-1.2, 11.5, 0.0), 10, 0, 0x1A, b""),
        ("右手首",  "right wrist", (-1.2, 10.1, 0.0), 11, 0, 0x1A, b""),
        ("左足",    "left leg",    (0.6,  9.0,  0.0),  5, 0, 0x1A, b""),
        ("左ひざ",  "left knee",   (0.6,  4.5, -0.1), 13, 0, 0x1A, b""),
        ("左足首",  "left ankle",  (0.6,  0.5,  0.0), 14, 0, 0x1A, b""),
        ("右足",    "right leg",   (-0.6, 9.0,  0.0),  5, 0, 0x1A, b""),
        ("右ひざ",  "right knee",  (-0.6, 4.5, -0.1), 16, 0, 0x1A, b""),
        ("右足首",  "right ankle", (-0.6, 0.5,  0.0), 17, 0, 0x1A, b""),
        ("左足ＩＫ", "left leg ik",  (0.6, 0.5, 0.0),  0, 1, 0x3E, struct.pack("<bifibBbB", 15, 20, 1.0, 2, 14, 0, 13, 0)),
        ("右足ＩＫ", "right leg ik", (-0.6, 0.5, 0.0), 0, 1, 0x3E, struct.pack("<bifibBbB", 18, 20, 1.0, 2, 17, 0, 16, 0)),
    ]

    morphs = [
        ("あ",    3, 1, [(head_base + 0, 0.0, -0.15, 0.0), (head_base + 1, 0.0, -0.15, 0.0)]),
        ("笑い",  3, 1, [(head_base + 4, 0.0,  0.12, 0.0), (head_base + 5, 0.0,  0.12, 0.0)]),
        ("ﾊﾝｶｸ",  2, 1, [(head_base + 2, 0.0, -0.08, 0.0), (head_base + 3, 0.0, -0.08, 0.0)]),
        ("眉上げ", 1, 1, [(head_base + 6, 0.0,  0.10, 0.0), (head_base + 7, 0.0,  0.10, 0.0)]),
    ]

    rigid_bodies = [
        # Static / kinematic body anchored to 上半身 (bone 2)
        ("TorsoKinematic", 2, 0, 0xFFFF, 1, (1.0, 2.0, 0.8), (0.0, 10.0, 0.0), ZERO_V,
         1.0, 0.5, 0.5, 0.0, 0.5, 0),
        # Dynamic physics body driving 中文骨 (bone 6)
        ("TasselDynamic",  6, 1, 0xFFFF, 0, (0.4, 0.4, 0.4), (0.0, 11.4, 0.8), ZERO_V,
         1.0, 0.5, 0.5, 0.1, 0.5, 1),
    ]
    joints = [
        ("TasselJoint", 0, 1, (0.0, 12.0, 0.6), ZERO_V,
         ZERO_V, ZERO_V, (-0.5, -0.5, -0.5), (0.5, 0.5, 0.5), (10.0, 10.0, 10.0), (5.0, 5.0, 5.0)),
    ]

    materials = [
        ("hero_body",   (0.88, 0.62, 0.48), 0x0D, 0, len(body_f) * 3),
        ("hero_head",   (0.92, 0.85, 0.78), 0x0D, 1, (len(head_f) + len(tassel_f)) * 3),
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        textures=("hero_24.tga", "hero_32rle_zeroalpha.tga"),
        materials=materials,
        bones=bones,
        morphs=morphs,
        rigid_bodies=rigid_bodies,
        joints=joints,
    )


def build_indoor_room_pmx(name: str = "IndoorRoom") -> bytes:
    """Synthetic enclosed indoor room PMX 2.0 (Height=24 >= 18, MaxExtent=50 < 250, encloses origin,
    ceiling downward normals + 4 walls + floor, PNG texture) so PmaClassifier classifies it as
    Environment with environmentIndoor=true and physicalStage=false."""
    verts, faces = box_geometry_uv(-25.0, 25.0, 0.0, 24.0, -25.0, 25.0, bone_idx=0, inward=True)
    bones = [("room_root", "room_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    materials = [("room_walls", (0.82, 0.79, 0.74), 0x0D, 0, len(faces) * 3)]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        textures=("room_wall.png",),
        materials=materials,
        bones=bones,
    )


def inspect_pma_scene(pma_path: Path) -> tuple[dict, dict]:
    """Independently open a .pma ZIP archive and return (manifest, project.mmdscene)."""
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


# =====================================================================
# Author Synthetic Shared Fixtures (verified byte-identical at end)
# =====================================================================
models_dir = out / "models"
models_dir.mkdir()
hero_tga24 = models_dir / "hero_24.tga"
hero_tga32 = models_dir / "hero_32rle_zeroalpha.tga"
room_png = models_dir / "room_wall.png"
hero_pmx = models_dir / "hero.pmx"
room_pmx = models_dir / "room.pmx"

hero_tga24.write_bytes(make_tga_24_uncompressed(16, 16, (220, 140, 100)))
hero_tga32.write_bytes(make_tga_32_rle_zero_alpha(16, 16, (90, 160, 230)))
room_png.write_bytes(make_png_rgba(16, 16, (215, 208, 196, 255)))
hero_pmx.write_bytes(build_hero_pmx("HeroRig"))
room_pmx.write_bytes(build_indoor_room_pmx("IndoorRoom"))

fixture_files = [hero_tga24, hero_tga32, room_png, hero_pmx, room_pmx]
fixture_hashes_before = {p: sha256_file(p) for p in fixture_files}


# =====================================================================
# SUITE 1: init-pmm (positive + --emit-pmx-map + bindings + negative matrix)
# =====================================================================
s1_dir = out / "s1_init"
s1_dir.mkdir()

recipe_936 = save_json(s1_dir / "recipe_936.json", dict(
    codepage=936,
    width=1280,
    height=720,
    endFrame=60,
    physicsMode=1,
    fps=30,
    actors=[
        dict(
            path=str(hero_pmx),
            name="HeroRig",
            englishName="HeroRig",
            position=[0.0, 0.0, 0.0],
            rotationDeg=[0.0, 12.0, 0.0],
            visible=True,
            ikEnabled=True,
            initialMorphs={"あ": 0.4, "笑い": 0.25, "ﾊﾝｶｸ": 0.5},
            edgeWidth=1.0,
            selfShadow=True,
        ),
        dict(
            path=str(room_pmx),
            name="IndoorRoom",
            englishName="IndoorRoom",
            position=[0.0, 0.0, 0.0],
            selfShadow=True,
        ),
    ],
    camera=dict(
        lookAt=[0.0, 10.0, 0.0],
        angleDeg=[0.0, 0.0, 0.0],
        distance=-20.0,
        fov=35,
        perspective=True,
    ),
    light=dict(color=[0.6, 0.6, 0.6], direction=[-0.5, -1.0, 0.5]),
    gravity=dict(acceleration=9.8, direction=[0.0, -1.0, 0.0], noise=0, noiseEnabled=False),
    selfShadow=dict(enabled=True, mode=1, distance=0.0113),
))

scene_pmm = s1_dir / "scene.pmm"
pmx_map = s1_dir / "map.json"
init_res = cli("init-pmm", recipe_936, scene_pmm, "--emit-pmx-map", pmx_map)

assert init_res["codepage"] == 936, init_res
assert init_res["actorCount"] == 2, init_res
assert init_res["endFrame"] == 60, init_res
assert init_res["pmxMapEmitted"] is True, init_res
assert scene_pmm.is_file() and pmx_map.is_file()
assert init_res["sha256"] == sha256_file(scene_pmm), init_res
assert init_res["sizeBytes"] == scene_pmm.stat().st_size, init_res

map_data = json.loads(pmx_map.read_text(encoding="utf-8"))
assert len(map_data["actors"]) == 2, map_data
for i in range(2):
    assert init_res["actors"][i]["index"] == i, init_res["actors"][i]
    assert init_res["actors"][i]["record"] == map_data["actors"][i]["record"], (i, init_res, map_data)
assert init_res["actors"][0]["placementBone"] == "全ての親", init_res["actors"][0]
assert init_res["actors"][0]["ikCount"] == 2, init_res["actors"][0]
assert init_res["actors"][1]["placementBone"] == "room_root", init_res["actors"][1]

# Downstream inspect, bindings (100% unique incl. half-width katakana + Chinese), import, pma-classify
insp = cli("--pmx-map", pmx_map, "inspect", scene_pmm, 936)
assert insp["version"] == 2 and insp["ansiCodePage"] == 936 and len(insp["actors"]) == 2, insp

binds = cli("--pmx-map", pmx_map, "bindings", scene_pmm, 936)
assert binds["unique"] is True, binds
a0_bind = next(a for a in binds["actors"] if a["index"] == 0)
assert a0_bind["unique"] is True and a0_bind["status"] == "present", a0_bind
bound_bones = {b["binding"]["pmxName"]: b for b in a0_bind["bones"] if b.get("binding")}
bound_morphs = {m["binding"]["pmxName"]: m for m in a0_bind["morphs"] if m.get("binding")}
assert len(bound_bones) == len(a0_bind["bones"]) and len(bound_morphs) == len(a0_bind["morphs"]), a0_bind
for must_bone in ("全ての親", "ｾﾝﾀｰ", "中文骨", "右腕", "左足ＩＫ"):
    assert must_bone in bound_bones and bound_bones[must_bone]["issues"] == [], (must_bone, a0_bind)
for must_morph in ("あ", "笑い", "ﾊﾝｶｸ"):
    assert must_morph in bound_morphs and bound_morphs[must_morph]["issues"] == [], (must_morph, a0_bind)

scope_path = save_json(s1_dir / "scope.json", dict(
    actor=0, start=0, end=61, tracks=["m0/b0", "m0/f0", "camera"], locks=[],
))
scene_ydlp = s1_dir / "scene.ydlp"
cli("--pmx-map", pmx_map, "import", scene_pmm, 936, scope_path, scene_ydlp)
assert scene_ydlp.is_file()
info_ydlp = cli("--pmx-map", pmx_map, "info", scene_ydlp)
assert info_ydlp["format"] == "YDL-PMM/1" and len(info_ydlp["revision"]) == 64, info_ydlp

cls_pmm = cli("--pmx-map", pmx_map, "pma-classify", scene_pmm, 936)
assert cls_pmm["canExport"] is True and cls_pmm["codePage"] == 936, cls_pmm
cls_by = {a["index"]: a for a in cls_pmm["actors"]}
assert cls_by[0]["role"] == "Character", cls_by[0]
assert cls_by[1]["role"] == "Environment" and cls_by[1]["environmentIndoor"] is True and cls_by[1]["physicalStage"] is False, cls_by[1]

# Positive 1B: rotationQuat + CP932 recipe
recipe_932 = save_json(s1_dir / "recipe_932.json", dict(
    codepage=932,
    endFrame=30,
    actors=[
        dict(
            path=str(hero_pmx),
            position=[1.0, 0.0, -0.5],
            rotationQuat=[0.0, 0.1305262, 0.0, 0.9914449],
            initialMorphs={"あ": 0.3, "ﾊﾝｶｸ": 0.6},
        ),
    ],
))
pmm_932 = s1_dir / "scene_932.pmm"
map_932 = s1_dir / "map_932.json"
res_932 = cli("init-pmm", recipe_932, pmm_932, "--emit-pmx-map", map_932)
assert res_932["codepage"] == 932 and res_932["actorCount"] == 1 and res_932["sha256"] == sha256_file(pmm_932)
assert cli("--pmx-map", map_932, "bindings", pmm_932, 932)["unique"] is True

# Negative 1C: full rejection matrix
scene_pmm_orig = scene_pmm.read_bytes()
pmx_map_orig = pmx_map.read_bytes()

# 1. Existing .pmm overwrite refused (original stays byte-identical)
cli("init-pmm", recipe_936, scene_pmm, error="destination exists")
assert scene_pmm.read_bytes() == scene_pmm_orig

# 2. Existing --emit-pmx-map overwrite refused (map stays byte-identical, new .pmm not created)
no_pmm = s1_dir / "should_not_exist_map.pmm"
cli("init-pmm", recipe_936, no_pmm, "--emit-pmx-map", pmx_map, error="pmx map destination exists")
assert pmx_map.read_bytes() == pmx_map_orig and not no_pmm.exists()

# 3. Missing PMX refused
r_missing = save_json(s1_dir / "bad_missing.json", dict(actors=[dict(path=str(models_dir / "does_not_exist.pmx"))]))
cli("init-pmm", r_missing, s1_dir / "bad_missing.pmm", error="not found")

# 4. Invalid codepage (1252) refused
r_cp = save_json(s1_dir / "bad_cp.json", dict(codepage=1252, actors=[dict(path=str(hero_pmx))]))
cli("init-pmm", r_cp, s1_dir / "bad_cp.pmm", error="932 or 936")

# 5. Unknown morph in initialMorphs refused
r_morph = save_json(s1_dir / "bad_morph.json", dict(
    actors=[dict(path=str(hero_pmx), initialMorphs={"no_such_morph": 0.5})]
))
cli("init-pmm", r_morph, s1_dir / "bad_morph.pmm", error="unknown initial morph")

# 6. Both rotationDeg + rotationQuat refused
r_rot = save_json(s1_dir / "bad_rot.json", dict(
    actors=[dict(path=str(hero_pmx), rotationDeg=[0, 10, 0], rotationQuat=[0, 0, 0, 1])]
))
cli("init-pmm", r_rot, s1_dir / "bad_rot.pmm", error="mutually exclusive")

# 7. Non-.pmx actor refused
non_pmx = s1_dir / "not_a_model.txt"
non_pmx.write_text("hello", encoding="utf-8")
r_ext = save_json(s1_dir / "bad_ext.json", dict(actors=[dict(path=str(non_pmx))]))
cli("init-pmm", r_ext, s1_dir / "bad_ext.pmm", error=".pmx")

# 8. Malformed JSON refused
r_badjson = s1_dir / "bad_json.json"
r_badjson.write_text("{ malformed json", encoding="utf-8")
cli("init-pmm", r_badjson, s1_dir / "bad_json.pmm", error="")

passed("Suite 1: init-pmm (CP936/CP932, half-width katakana + Chinese bindings, --emit-pmx-map, negative matrix)")


# =====================================================================
# SUITE 2: export-pma --verify --physics BepuMmd --indoor-lights
# =====================================================================
# Note: with --pmx-map, export-pma requires destination .pma inside the template folder (s1_dir).
bepu_indoor_pma = s1_dir / "bepu_indoor.pma"
exp_bepu = cli(
    "--pmx-map", pmx_map,
    "export-pma", scene_pmm, 936, bepu_indoor_pma,
    "--verify", "--physics", "BepuMmd", "--indoor-lights", "--style", "star-rail",
)
assert exp_bepu["verified"] is True, exp_bepu
assert exp_bepu["physicsVerified"] == "bepu-runtime", exp_bepu
assert exp_bepu["indoorLightsAdded"] >= 1, exp_bepu
assert exp_bepu["style"] == "star-rail", exp_bepu
assert exp_bepu["physics"] == "BepuMmd" and exp_bepu["actorCount"] == 2, exp_bepu
assert bepu_indoor_pma.is_file() and exp_bepu["sha256"] == sha256_file(bepu_indoor_pma), exp_bepu

# Inspect exported .pma ZIP (project.mmdscene) to prove a native key and fill + conservative indoor environmentStrength (0.20..0.30)
_, pma_scene = inspect_pma_scene(bepu_indoor_pma)
pma_lights = pma_scene["layout"]["lights"]
assert len(pma_lights) == exp_bepu["indoorLightsAdded"] == 10, pma_lights
key, fill, *pools = pma_lights
assert all(l["enabled"] is True for l in pma_lights), pma_lights
assert key["kind"] == "Spot" and key["castShadows"] is True, key
assert fill["kind"] == "Area" and fill["castShadows"] is False, fill
assert key["intensity"] > fill["intensity"] > 0, pma_lights
assert all(l["kind"] == "Spot" and l["castShadows"] is True for l in pools), pools
assert 0.20 <= pma_scene["layout"]["settings"]["environmentStrength"] <= 0.30, pma_scene["layout"]["settings"]

# Bullet --verify reports physicsVerified == "metadata-only" and indoorLightsAdded == 0
bullet_pma = s1_dir / "bullet_meta.pma"
exp_bullet = cli("--pmx-map", pmx_map, "export-pma", scene_pmm, 936, bullet_pma, "--physics", "Bullet", "--verify")
assert exp_bullet["verified"] is True and exp_bullet["physicsVerified"] == "metadata-only", exp_bullet
assert exp_bullet["indoorLightsAdded"] == 0, exp_bullet

# Without --verify: physicsVerified is None and indoorLightsAdded == 0
noverify_pma = s1_dir / "no_verify.pma"
exp_noverify = cli("--pmx-map", pmx_map, "export-pma", scene_pmm, 936, noverify_pma)
assert exp_noverify["verified"] is False and exp_noverify["physicsVerified"] is None, exp_noverify
assert exp_noverify["indoorLightsAdded"] == 0, exp_noverify
_, pma_scene_nolights = inspect_pma_scene(noverify_pma)
assert pma_scene_nolights["layout"]["lights"] == [], pma_scene_nolights["layout"]["lights"]

passed("Suite 2: export-pma --verify BepuMmd (bepu-runtime) + --indoor-lights (angled key and fill) + Bullet metadata-only")


# =====================================================================
# SUITE 3: render-frames (CPU CI path + negative gates + hardware D3D12 Modern V2)
# =====================================================================
s3_dir = out / "s3_frames"
s3_dir.mkdir()
cpu_env = dict(os.environ, YDL_RENDERER="cpu")

cpu_req = save_json(s3_dir / "cpu_req.json", dict(
    frames=[0, 30, 60],
    width=320,
    height=240,
    physicsMode="off",
    contactSheet=True,
))

# 3A: Explicit CPU kinematic path works on .pma, .pmm (with --pmx-map), and .ydlp (with --pmx-map)
# Note: with --pmx-map, render-frames enforces output directory inside the input template directory (s1_dir).
for label, prefix, input_args, fdir in [
    ("pma", (), (bepu_indoor_pma,), s3_dir / "cpu_pma"),
    ("pmm", ("--pmx-map", pmx_map), (scene_pmm, 936), s1_dir / "cpu_pmm"),
    ("ydlp", ("--pmx-map", pmx_map), (scene_ydlp,), s1_dir / "cpu_ydlp"),
]:
    rf = cli(*prefix, "render-frames", *input_args, cpu_req, fdir, env=cpu_env)
    assert rf["backend"] == "cpu" and rf["modernV2"] is False, (label, rf)
    assert rf["physicsBackend"] == "off", (label, rf)
    assert rf["width"] == 320 and rf["height"] == 240, (label, rf)
    assert [f["frame"] for f in rf["frames"]] == [0, 30, 60], (label, rf)
    assert [f["file"] for f in rf["frames"]] == [
        "frame-00000000.png", "frame-00000030.png", "frame-00000060.png"
    ], (label, rf)
    for fentry in rf["frames"]:
        assert_valid_png(fdir / fentry["file"], expected_sha256=fentry["sha256"], expected_size=(320, 240))
    cs = rf["contactSheet"]
    assert cs is not None and cs["file"] == "contact_sheet.png" and cs["frameCount"] == 3, (label, cs)
    assert_valid_png(fdir / cs["file"], expected_sha256=cs["sha256"])

# Explicitly requesting lights on an already lit PMA preserves the authored layout.
# A previously unlit PMA gets the same layout as a fresh export, in memory only.
relight_req = save_json(s3_dir / "relight.json", dict(
    frames=[0], width=320, height=240, physicsMode="off", indoorLights=True,
))
for source, expected in [(bepu_indoor_pma, 0), (bullet_pma, len(pma_lights))]:
    original = sha256_file(source)
    result = cli("render-frames", source, relight_req, s3_dir / source.stem, env=cpu_env)
    assert result["indoorLightsAdded"] == expected, result
    assert sha256_file(source) == original

# 3B: Negative gates (always run)
# 1. Existing output dir refused (sentinel untouched)
existing_dir = s3_dir / "existing_dir"
existing_dir.mkdir()
sentinel = existing_dir / "keep.txt"
sentinel.write_bytes(b"SENTINEL_UNMODIFIED")
cli("render-frames", bepu_indoor_pma, cpu_req, existing_dir, env=cpu_env, error="")
assert sentinel.read_bytes() == b"SENTINEL_UNMODIFIED"

# 2. Out-of-range frame refused
req_oob = save_json(s3_dir / "req_oob.json", dict(frames=[999], width=320, height=240, physicsMode="off"))
cli("render-frames", bepu_indoor_pma, req_oob, s3_dir / "neg_oob", env=cpu_env, error="")
assert not (s3_dir / "neg_oob").exists()

# 3. YDL_RENDERER=cpu + physicsMode="bepu" refused explicitly
req_bepu_cpu = save_json(s3_dir / "req_bepu_cpu.json", dict(frames=[0], width=320, height=240, physicsMode="bepu"))
cli("render-frames", bepu_indoor_pma, req_bepu_cpu, s3_dir / "neg_bepu_cpu", env=cpu_env, error="")
assert not (s3_dir / "neg_bepu_cpu").exists()

# 4. Unknown style refused
req_bad_style = save_json(s3_dir / "req_bad_style.json", dict(
    frames=[0], width=320, height=240, physicsMode="off", style="not-a-style"
))
cli("render-frames", bepu_indoor_pma, req_bad_style, s3_dir / "neg_style", env=cpu_env, error="")
assert not (s3_dir / "neg_style").exists()

# 5. Odd dimensions refused
req_odd = save_json(s3_dir / "req_odd.json", dict(frames=[0], width=641, height=360, physicsMode="off"))
cli("render-frames", bepu_indoor_pma, req_odd, s3_dir / "neg_odd", env=cpu_env, error="")
assert not (s3_dir / "neg_odd").exists()

# 6. preRollFrames > 0 with physicsMode="off" refused
req_preroll = save_json(s3_dir / "req_preroll.json", dict(
    frames=[0], width=320, height=240, physicsMode="off", preRollFrames=10
))
cli("render-frames", bepu_indoor_pma, req_preroll, s3_dir / "neg_preroll", env=cpu_env, error="")
assert not (s3_dir / "neg_preroll").exists()

# 7. --pmx-map on .pma input refused
cli("--pmx-map", pmx_map, "render-frames", bepu_indoor_pma, cpu_req, s3_dir / "neg_pma_map", env=cpu_env, error="")
assert not (s3_dir / "neg_pma_map").exists()

# 8. --pmx-map output outside template directory refused
cli("--pmx-map", pmx_map, "render-frames", scene_pmm, 936, cpu_req, s3_dir / "neg_outside_dir", env=cpu_env, error="")
assert not (s3_dir / "neg_outside_dir").exists()

passed("Suite 3A/3B: render-frames CPU kinematic (.pma/.pmm/.ydlp + contactSheet) & negative gates")

# 3C: Hardware GPU D3D12 Modern V2 path (auto-enabled unless YDL_RENDERER=cpu)
renderer_mode = os.environ.get("YDL_RENDERER", "").strip().lower()
if renderer_mode != "cpu":
    gpu_req_sr = save_json(s3_dir / "gpu_star_rail.json", dict(
        frames=[0, 15, 30],
        width=640,
        height=360,
        style="star-rail",
        physicsMode="bepu",
        antialiasing="smaa",
        shadowResolution=2048,
        contactSheet=True,
    ))
    gpu_pma_dir = s3_dir / "gpu_pma_star_rail"
    r_pma = cli("render-frames", bepu_indoor_pma, gpu_req_sr, gpu_pma_dir)
    assert r_pma["backend"] == "d3d12" and r_pma["modernV2"] is True, r_pma
    assert isinstance(r_pma["adapter"], str) and len(r_pma["adapter"]) > 0, r_pma
    assert r_pma["physicsBackend"] == "BepuMmd" and r_pma["style"] == "star-rail", r_pma
    assert r_pma["sceneDrawCalls"] > 0, r_pma
    for fentry in r_pma["frames"]:
        assert_valid_png(gpu_pma_dir / fentry["file"], expected_sha256=fentry["sha256"], expected_size=(640, 360))
    assert r_pma["contactSheet"] is not None and r_pma["contactSheet"]["frameCount"] == 3, r_pma
    assert_valid_png(gpu_pma_dir / r_pma["contactSheet"]["file"], expected_sha256=r_pma["contactSheet"]["sha256"])

    # .pmm with --pmx-map + indoorLights: true (output dir inside template dir s1_dir)
    gpu_req_pmm = save_json(s3_dir / "gpu_pmm_indoor.json", dict(
        frames=[0, 15, 30],
        width=640,
        height=360,
        style="star-rail",
        physicsMode="bepu",
        antialiasing="smaa",
        shadowResolution=2048,
        indoorLights=True,
        contactSheet=True,
    ))
    gpu_pmm_dir = s1_dir / "gpu_pmm_star_rail"
    r_pmm = cli("--pmx-map", pmx_map, "render-frames", scene_pmm, 936, gpu_req_pmm, gpu_pmm_dir)
    assert r_pmm["backend"] == "d3d12" and r_pmm["modernV2"] is True, r_pmm
    assert r_pmm["physicsBackend"] == "BepuMmd" and r_pmm["indoorLightsAdded"] == len(pma_lights), r_pmm
    assert r_pmm["sceneDrawCalls"] > 0, r_pmm
    for fentry in r_pmm["frames"]:
        assert_valid_png(gpu_pmm_dir / fentry["file"], expected_sha256=fentry["sha256"], expected_size=(640, 360))
    assert r_pmm["contactSheet"] is not None and r_pmm["contactSheet"]["frameCount"] == 3, r_pmm
    assert_valid_png(gpu_pmm_dir / r_pmm["contactSheet"]["file"], expected_sha256=r_pmm["contactSheet"]["sha256"])

    # Multi-style verification: wuthering-waves & endfield
    for st in ("wuthering-waves", "endfield"):
        st_req = save_json(s3_dir / f"gpu_{st}.json", dict(
            frames=[0, 15],
            width=640,
            height=360,
            style=st,
            physicsMode="bepu",
            antialiasing="smaa",
            shadowResolution=2048,
        ))
        st_dir = s3_dir / f"gpu_{st}"
        r_st = cli("render-frames", bepu_indoor_pma, st_req, st_dir)
        assert r_st["backend"] == "d3d12" and r_st["modernV2"] is True and r_st["style"] == st, r_st
        assert r_st["physicsBackend"] == "BepuMmd" and r_st["sceneDrawCalls"] > 0, r_st
        for fentry in r_st["frames"]:
            assert_valid_png(st_dir / fentry["file"], expected_sha256=fentry["sha256"], expected_size=(640, 360))

    # Regression: Bullet-tagged .pma renders cleanly with physicsMode="bepu" (managed BepuMmd override)
    gpu_bullet_req = save_json(s3_dir / "gpu_bullet_bepu.json", dict(
        frames=[0, 15],
        width=640,
        height=360,
        style="star-rail",
        physicsMode="bepu",
        antialiasing="smaa",
        shadowResolution=2048,
    ))
    gpu_bullet_dir = s3_dir / "gpu_bullet_bepu"
    r_bul = cli("render-frames", bullet_pma, gpu_bullet_req, gpu_bullet_dir)
    assert r_bul["backend"] == "d3d12" and r_bul["modernV2"] is True, r_bul
    assert r_bul["physicsBackend"] == "BepuMmd" and r_bul["sceneDrawCalls"] > 0, r_bul
    for fentry in r_bul["frames"]:
        assert_valid_png(gpu_bullet_dir / fentry["file"], expected_sha256=fentry["sha256"], expected_size=(640, 360))

    passed("Suite 3C: render-frames hardware D3D12 Modern V2 + BepuMmd + Bullet->BepuMmd + indoorLights + multi-style")
else:
    skipped("Suite 3C: hardware D3D12 Modern V2 render-frames (YDL_RENDERER=cpu)")


# =====================================================================
# SUITE 4: render-video (negative gates always + real MP4 + ffprobe decode when GPU & ffmpeg set)
# =====================================================================
s4_dir = out / "s4_video"
s4_dir.mkdir()

env_no_ff = {k: v for k, v in os.environ.items() if k.upper() not in ("YDL_FFMPEG", "YDL_FFPROBE")}
vid_base_req = save_json(s4_dir / "vid_base.json", dict(
    startFrame=0,
    endFrame=15,
    fps=30,
    width=640,
    height=360,
    encoder="h264",
    style="star-rail",
    physicsMode="bepu",
))

# 4A: Negative gates (always run)
# 1. Missing YDL_FFMPEG / YDL_FFPROBE refused
cli("render-video", bepu_indoor_pma, vid_base_req, s4_dir / "neg_no_ff.mp4", env=env_no_ff, error="")
assert not (s4_dir / "neg_no_ff.mp4").exists()

# 2. YDL_RENDERER=cpu refused explicitly (even if dummy ffmpeg/ffprobe files exist)
dummy_ff = s4_dir / "dummy_ffmpeg.exe"
dummy_fp = s4_dir / "dummy_ffprobe.exe"
dummy_ff.write_bytes(b"MZ")
dummy_fp.write_bytes(b"MZ")
cpu_with_ff_env = dict(os.environ, YDL_RENDERER="cpu", YDL_FFMPEG=str(dummy_ff), YDL_FFPROBE=str(dummy_fp))
cli("render-video", bepu_indoor_pma, vid_base_req, s4_dir / "neg_cpu.mp4", env=cpu_with_ff_env, error="")
assert not (s4_dir / "neg_cpu.mp4").exists()

# 3. Existing output .mp4 refused (sentinel untouched)
existing_mp4 = s4_dir / "existing.mp4"
existing_mp4.write_bytes(b"EXISTING_MP4_SENTINEL")
cli("render-video", bepu_indoor_pma, vid_base_req, existing_mp4, env=cpu_with_ff_env, error="")
assert existing_mp4.read_bytes() == b"EXISTING_MP4_SENTINEL"

# 4. Mismatched encoder/extension refused: encoder="raw" to .mp4 AND encoder="h264" to .avi
req_raw = save_json(s4_dir / "vid_raw.json", dict(
    startFrame=0, endFrame=5, fps=30, width=640, height=360, encoder="raw", physicsMode="bepu"
))
cli("render-video", bepu_indoor_pma, req_raw, s4_dir / "mismatch_raw.mp4", env=env_no_ff, error="")
assert not (s4_dir / "mismatch_raw.mp4").exists()
cli("render-video", bepu_indoor_pma, vid_base_req, s4_dir / "mismatch_h264.avi", env=env_no_ff, error="")
assert not (s4_dir / "mismatch_h264.avi").exists()

passed("Suite 4A: render-video negative gates (missing ffmpeg, CPU refusal, overwrite, extension mismatch)")

# 4B: Positive hardware E2E when GPU enabled AND YDL_FFMPEG/YDL_FFPROBE env vars point to existing files
ffmpeg_env = os.environ.get("YDL_FFMPEG", "").strip()
ffprobe_env = os.environ.get("YDL_FFPROBE", "").strip()
have_ff = bool(ffmpeg_env and ffprobe_env and Path(ffmpeg_env).is_file() and Path(ffprobe_env).is_file())
if renderer_mode != "cpu" and have_ff:
    # With --pmx-map, render-video outputs (.mp4 & contactSheetPath) must sit in the template folder (s1_dir).
    cs_video_png = s1_dir / "video_contact_sheet.png"
    out_mp4 = s1_dir / "take_star_rail.mp4"
    vid_hw_req = save_json(s4_dir / "vid_hw.json", dict(
        startFrame=0,
        endFrame=15,
        fps=30,
        width=640,
        height=360,
        encoder="h264",
        style="star-rail",
        physicsMode="bepu",
        indoorLights=True,
        contactSheetPath=str(cs_video_png),
        contactSheetCount=4,
    ))
    rv = cli("--pmx-map", pmx_map, "render-video", scene_pmm, 936, vid_hw_req, out_mp4)
    assert rv["backend"] == "d3d12" and rv["modernV2"] is True, rv
    assert rv["physicsBackend"] == "BepuMmd" and rv["encoder"] == "h264", rv
    assert rv["completedFrames"] == 16 and rv["simulationTicks"] >= 60, rv
    assert rv["indoorLightsAdded"] == len(pma_lights), rv
    val = rv["validation"]
    assert val["decoded"] is True and val["codec"] == "h264" and val["frames"] == 16, val
    assert out_mp4.is_file() and rv["sha256"] == sha256_file(out_mp4), rv
    assert rv["sizeBytes"] == out_mp4.stat().st_size and rv["sizeBytes"] > 0, rv
    cs_v = rv["contactSheet"]
    assert cs_v is not None and cs_v["frameCount"] == 4, cs_v
    assert_valid_png(cs_video_png, expected_sha256=cs_v["sha256"])

    # Start at zero and exceed one fixed-pose initialization batch.
    warm_req = save_json(s4_dir / "warm.json", dict(
        startFrame=0, endFrame=4, fps=30, width=640, height=360,
        encoder="h264", style="mmd", physicsMode="bepu", preRollFrames=75))
    warm = cli("render-video", bepu_indoor_pma, warm_req, s4_dir / "warm.mp4")
    assert warm["simulationTicks"] == (75 + 4) * 4, warm
    assert warm["completedFrames"] == warm["validation"]["frames"] == 5 and warm["validation"]["decoded"], warm
    passed("Suite 4B: full pre-roll at frame zero without extra output frames")

    # Regression: render-video with physicsMode="off" (kinematic 5-frame H.264 clip)
    out_kinematic_mp4 = s4_dir / "take_kinematic.mp4"
    vid_kin_req = save_json(s4_dir / "vid_kinematic.json", dict(
        startFrame=0,
        endFrame=4,
        fps=30,
        width=640,
        height=360,
        encoder="h264",
        style="mmd",
        physicsMode="off",
    ))
    rv_kin = cli("render-video", bepu_indoor_pma, vid_kin_req, out_kinematic_mp4)
    assert rv_kin["backend"] == "d3d12" and rv_kin["modernV2"] is True, rv_kin
    assert rv_kin["physicsBackend"] == "off" and rv_kin["completedFrames"] == 5, rv_kin
    val_kin = rv_kin["validation"]
    assert val_kin["decoded"] is True and val_kin["codec"] == "h264" and val_kin["frames"] == 5, val_kin
    assert out_kinematic_mp4.is_file() and rv_kin["sha256"] == sha256_file(out_kinematic_mp4), rv_kin

    passed("Suite 4B: render-video hardware D3D12 Modern V2 + BepuMmd & physicsMode=off + H.264 MP4 + ffprobe + contactSheet")
else:
    reason = "YDL_RENDERER=cpu" if renderer_mode == "cpu" else "YDL_FFMPEG/YDL_FFPROBE not configured"
    skipped(f"Suite 4B: hardware render-video E2E ({reason})")


# =====================================================================
# SUITE 5: --report-v1 Schema & Strict Zero-Leak Canary Enforcement
# =====================================================================
s5_dir = out / "s5_canary_vault_x9q7"
s5_dir.mkdir()
canary_hero = s5_dir / "canary_hero_q1f4.pmx"
(s5_dir / "hero_24.tga").write_bytes(hero_tga24.read_bytes())
(s5_dir / "hero_32rle_zeroalpha.tga").write_bytes(hero_tga32.read_bytes())
canary_hero.write_bytes(hero_pmx.read_bytes())

canary_recipe = save_json(s5_dir / "canary_recipe_z8k2.json", dict(
    codepage=936,
    endFrame=20,
    actors=[dict(path=str(canary_hero), name="CanaryActorToken")],
))
canary_pmm = s5_dir / "canary_scene_m4v1.pmm"
canary_map = s5_dir / "canary_map_p3w6.json"
canary_frames = s5_dir / "canary_frames_r5t9"
canary_video = s5_dir / "canary_video_b2n8.mp4"

canaries = (
    b"s5_canary_vault_x9q7",
    b"canary_hero_q1f4",
    b"canary_recipe_z8k2",
    b"canary_scene_m4v1",
    b"canary_map_p3w6",
    b"canary_frames_r5t9",
    b"canary_video_b2n8",
    b"CanaryActorToken",
    str(out).encode(),
    str(out).encode().replace(b"\\", b"\\\\"),
)

# 5.1: init-pmm success under --report-v1
r_init = report_cli(
    "init-pmm", canary_recipe, canary_pmm, "--emit-pmx-map", canary_map,
    command="init-pmm", canaries=canaries,
)
assert r_init["actorCount"] == 1 and r_init["pmxMapEmitted"] is True, r_init
assert r_init["sha256"] == sha256_file(canary_pmm), r_init

# 5.2: init-pmm failures under --report-v1 (existing destination -> stage="save", arg=4; malformed JSON -> stage="recipe", arg=3)
report_cli(
    "init-pmm", canary_recipe, canary_pmm,
    command="init-pmm", fail="save", code="rejected", arg=4, canaries=canaries,
)
canary_bad_json = s5_dir / "canary_bad_json.json"
canary_bad_json.write_text("{ broken", encoding="utf-8")
report_cli(
    "init-pmm", canary_bad_json, s5_dir / "canary_unused.pmm",
    command="init-pmm", fail="recipe", code="invalidJson", arg=3, canaries=canaries,
)

# 5.3: render-frames CPU kinematic success under --report-v1
canary_rf_req = save_json(s5_dir / "canary_rf_req.json", dict(
    frames=[0, 20], width=320, height=240, physicsMode="off", contactSheet=True
))
r_rf = report_cli(
    "render-frames", canary_pmm, 936, canary_rf_req, canary_frames,
    env=cpu_env, command="render-frames", canaries=canaries,
)
assert r_rf["backend"] == "cpu" and r_rf["modernV2"] is False and len(r_rf["frames"]) == 2, r_rf
assert r_rf["contactSheet"] is not None and r_rf["contactSheet"]["frameCount"] == 2, r_rf
for fentry in r_rf["frames"]:
    assert_valid_png(canary_frames / fentry["file"], expected_sha256=fentry["sha256"], expected_size=(320, 240))

# 5.4: render-frames failure under --report-v1 (overwrite existing dir + CPU with bepu)
report_cli(
    "render-frames", canary_pmm, 936, canary_rf_req, canary_frames,
    env=cpu_env, command="render-frames", code="rejected", canaries=canaries,
)
canary_rf_bepu = save_json(s5_dir / "canary_rf_bepu.json", dict(
    frames=[0], width=320, height=240, physicsMode="bepu"
))
report_cli(
    "render-frames", canary_pmm, 936, canary_rf_bepu, s5_dir / "canary_frames_bepu_fail",
    env=cpu_env, command="render-frames", codes=("rejected", "invalidArguments"), canaries=canaries,
)

# 5.5: render-video failure under --report-v1 (missing ffmpeg & CPU refusal) with zero canary leaks
canary_rv_req = save_json(s5_dir / "canary_rv_req.json", dict(
    startFrame=0, endFrame=10, fps=30, width=640, height=360, encoder="h264", physicsMode="bepu"
))
report_cli(
    "render-video", canary_pmm, 936, canary_rv_req, canary_video,
    env=env_no_ff, command="render-video", codes=("rejected", "invalidArguments"), canaries=canaries,
)
report_cli(
    "render-video", canary_pmm, 936, canary_rv_req, canary_video,
    env=cpu_with_ff_env, command="render-video", codes=("rejected", "invalidArguments"), canaries=canaries,
)

# 5.6: Regression — malformed/truncated 18-byte RLE TGA referenced by PMX fails with error.code == "rejected" (NOT "ioFailure") and zero canary leaks
bad_tga_dir = s5_dir / "canary_bad_tga_box"
bad_tga_dir.mkdir()
bad_tga_file = bad_tga_dir / "canary_corrupt_rle.tga"
# Valid 18-byte TGA header claiming 4x4 32-bit RLE (imageType=10), but 0 bytes of pixel data -> truncated RLE packet!
bad_tga_file.write_bytes(struct.pack("<BBBHHBHHHHBB", 0, 0, 10, 0, 0, 0, 0, 0, 4, 4, 32, 0x00))
bt_verts, bt_faces = box_geometry_uv(-1.0, 1.0, 0.0, 4.0, -1.0, 1.0, bone_idx=0, inward=False)
bad_tga_pmx = bad_tga_dir / "canary_bad_tga_model.pmx"
bad_tga_pmx.write_bytes(build_pmx(
    name="BadTgaProp",
    english_name="BadTgaProp",
    vertices=bt_verts,
    faces=bt_faces,
    textures=("canary_corrupt_rle.tga",),
    materials=[("bad_mat", (0.8, 0.8, 0.8), 0x0D, 0, len(bt_faces) * 3)],
    bones=[("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")],
))
bad_tga_recipe = save_json(bad_tga_dir / "canary_bad_tga_recipe.json", dict(
    codepage=936, endFrame=10, actors=[dict(path=str(bad_tga_pmx))]
))
bad_tga_pmm = bad_tga_dir / "canary_bad_tga_scene.pmm"
cli("init-pmm", bad_tga_recipe, bad_tga_pmm)
bad_tga_canaries = canaries + (
    b"canary_bad_tga_box", b"canary_corrupt_rle", b"canary_bad_tga_model",
    b"canary_bad_tga_recipe", b"canary_bad_tga_scene", b"BadTgaProp",
)
bad_tga_req = save_json(bad_tga_dir / "req.json", dict(
    frames=[0], width=320, height=240, physicsMode="off"
))
bad_tga_out = bad_tga_dir / "should_not_exist_bad_tga"
report_cli(
    "render-frames", bad_tga_pmm, 936, bad_tga_req, bad_tga_out,
    env=cpu_env, command="render-frames", code="rejected", canaries=bad_tga_canaries,
)
assert not bad_tga_out.exists()

passed("Suite 5: --report-v1 schema, stage/code/argument, malformed TGA rejected-code & zero-leak canary checks")

# Final immutability check: all original synthetic fixture files remain byte-identical!
fixture_hashes_after = {p: sha256_file(p) for p in fixture_files}
assert fixture_hashes_after == fixture_hashes_before, (fixture_hashes_before, fixture_hashes_after)
passed("All original synthetic PMX/TGA/PNG fixtures verified byte-identical")
