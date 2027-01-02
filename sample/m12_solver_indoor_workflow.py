"""End-to-end verification of Milestone M12 solver, indoor lighting, prop classifier,
morph envelope & atomic pipeline upgrades (Suites 1..5).

100% self-authored synthetic PMX 2.0 & PMM 0002 fixtures ONLY (zero external or private assets).
Runs cleanly under YDL_RENDERER=cpu (and hardware D3D12 Modern V2 when unset) with zero skips:

1. Suite 1 — Solver M12 Upgrades:
   - 1a: contact + targetWorld (omitting targetPoint, with tolerance & maxError <= tolerance) ->
         solve-preview, solve-apply, export, undo; negatives for maxError > tolerance & missing tolerance.
   - 1b: Same-actor self-contact (arm reaching toward head surface on SAME actor 0) -> excludes
         arm-skinned triangles from target ContactMesh; negative for targetBone inside solved chain/descendants.
   - 1c: Zero-weight inactive Bone Morph on a LocalAxis (0x0800) bone -> single-axis & multi-axis
         solve-preview/apply succeed at weight=0.0, still reject when keyed non-zero (0.5).
   - 1d: Subordinate Follower IK (allowSubordinateIk: true vs default false):
         Rig A (eyes-limit IK inside head descendants) and Rig B (sibling sleeve-follower IK whose
         IK bone is child of upperArm while link+target sit on dead-end sibling branch off shoulder);
         default rejects with pure IK track ID ("requires independent FK rig (ik coupled: m0/b...)"),
         zero bone-name/path leak; allowSubordinateIk: true succeeds & FkAudit isolates unrelated bones;
         negatives for IK link on evalClosure, Protect, or scope.locks still reject even when true.
   - 1e: snapToSurface: true on contact with targetBone (omitted targetPoint & off-surface seed) ->
         snaps to surface, reports top-level snappedTargetPoint, converges; negatives with targetWorld
         or mode="gaze" reject with "snapToSurface requires a contact mesh target".

2. Suite 2 — Skybox-Safe Local Indoor Detection & Effective Indoor Lighting:
   - Synthetic 40x25x40 enclosed interior room wrapped inside a giant 4000x1400x4000 outer skybox
     (Y in [-600, 800]) -> pma-classify reports role="Environment", environmentIndoor=true;
     export-pma --indoor-lights places stage lights strictly inside local room (Y < 30, not +800);
     render-frames with indoorLights=true reports the exported count. D3D12 frames must be
     measurably brighter than with indoorLights=false.
   - Negative control: pure open 4000x1400x4000 skybox dome with no interior room -> environmentIndoor=false
     ("outdoor-skydome").

3. Suite 3 — Prop Classification Fixes (Constant Keys & Ultra-Thin Small Slab):
   - 3a: Compact 31-bone non-humanoid prop (3.9x0.69x3.73) with init-pmm seedEndFrameKeys=true
         (constant keys) -> role="Prop", NO rich-bone-animation signal.
   - 3b: Ultra-thin small slab (39.6x0.62x20.0, 4 bones, 7 morphs) -> role="Prop".
   - 3c: Large flat outdoor ground (60x0.5x60, 1 bone, 0 morphs) -> role="Environment",
         environmentIndoor=false ("outdoor-open-ground").

4. Suite 4 — Declarative Morph Envelope (splice action: "envelope"):
   - 4-point envelope (holdUntil -> onset -> peak -> release), 5-point envelope (with settle +
     settleWeight + releaseTo, and plateau hold omitting settleWeight), and multi-envelope
     envelopes: [...] -> exact keyframe weights at every frame (including anti-slow-bleed 0.0),
     exact PMM 0002 export & undo.
   - Negatives: overlapping envelopes, non-monotonic frames, settleWeight without settle, wrong
     tracks (bone/camera/ambiguous morph), lock boundary violation, mixed envelopes+inline fields,
     unknown properties with zero canary echo.

5. Suite 5 — Atomic Transaction Pipeline (pipeline-preview & pipeline-apply) + Zero-Leak JSON Audit:
   - Single-transaction pipeline with steps=[splice(envelope + declareCut), solve(contact + targetWorld)]
     and diagnostics=[observe(morphSafety), camera, blend] -> pipeline-preview writes 0 files and
     returns approvalToken, stepCount=2, diagnosticCount=3; pipeline-apply publishes 1 .ydlp with
     updated scope.cuts, exact export, and single-step undo back to base revision.
   - Atomic rollback negative (step 0 ok, step 1 fails -> cites "pipeline step 1", 0 files written,
     original .ydlp untouched); cross-token confusion negatives (pipeline vs splice/solve/apply);
     --pmx-map + --report-v1 parity with zero canary/path leaks; zero-leak "(allowed: ...)" audit
     across pipeline-preview, splice envelope, --pmx-map manifest, and scope.json locks[0].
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


def parse_args(argv: list[str]) -> tuple[Path, Path]:
    if len(argv) < 3:
        raise SystemExit(
            "usage: python -B sample/m12_solver_indoor_workflow.py <Ydl.Pmm.dll> <new_out_dir>"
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
# Shared helpers: CLI, --report-v1, PNG decode, PMA inspection & PMX 2.0 builder
# =====================================================================

def passed(label: str):
    print("PASS:", label, flush=True)


def close(a: float, b: float, eps: float = 1e-3):
    assert abs(a - b) <= eps, (a, b, eps)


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


def assert_unexpected_property_allowed(
    msg: str,
    *,
    expected_keys: tuple[str, ...],
    expected_path: str | None = None,
):
    assert "unexpected property" in msg, msg
    assert "(allowed: " in msg and msg.endswith(")"), msg
    if expected_path is not None:
        assert expected_path in msg, (expected_path, msg)
    allowed_part = msg.split("(allowed: ", 1)[1][:-1]
    tokens = {t.strip() for t in allowed_part.split(",") if t.strip()}
    for k in expected_keys:
        assert k in tokens, (k, tokens, msg)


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


def mean_rgb_brightness(path: Path) -> float:
    w, h, rows = decode_png_rgba(path)
    total = 0
    for row in rows:
        for x in range(0, w * 4, 4):
            total += row[x] + row[x + 1] + row[x + 2]
    return total / (w * h * 3.0)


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


def box_geometry_uv(
    xmin: float,
    xmax: float,
    ymin: float,
    ymax: float,
    zmin: float,
    zmax: float,
    bone_idx: int = 0,
    inward: bool = False,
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
    if inward:
        faces = [
            (4, 5, 6), (4, 6, 7),
            (0, 3, 2), (0, 2, 1),
            (0, 1, 5), (0, 5, 4),
            (2, 3, 7), (2, 7, 6),
            (3, 0, 4), (3, 4, 7),
            (1, 2, 6), (1, 6, 5),
        ]
    else:
        faces = [
            (4, 6, 5), (4, 7, 6),
            (0, 1, 2), (0, 2, 3),
            (0, 5, 1), (0, 4, 5),
            (2, 7, 3), (2, 6, 7),
            (3, 4, 0), (3, 7, 4),
            (1, 6, 2), (1, 5, 6),
        ]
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
        if isinstance(bidx, tuple):
            kind, bindices, bweights = bidx
            assert kind == "bdef4" and len(bindices) == 4 and len(bweights) == 4, bidx
            data += struct.pack(
                "<8fB4b5f",
                vx, vy, vz, nx, ny, nz, u, v,
                2,
                bindices[0], bindices[1], bindices[2], bindices[3],
                bweights[0], bweights[1], bweights[2], bweights[3],
                1.0,
            )
        else:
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
        elif morph_type == 2:
            for bidx, dx, dy, dz, qx, qy, qz, qw in offsets:
                data += struct.pack("<b3f4f", bidx, dx, dy, dz, qx, qy, qz, qw)
        else:
            raise AssertionError(f"unsupported morph_type {morph_type}")

    # Display frames = 0, Rigid bodies = 0, Joints = 0
    data += integer(0) * 3
    return bytes(data)


def make_simple_arm_pmx(name: str = "ArmRig") -> bytes:
    """3-bone pure FK arm: b0 root (0,0,0), b1 upperArm (0,10,0), b2 elbow (0,6,0)."""
    v0, f0 = box_geometry_uv(-0.5, 0.5, 0.0, 10.5, -0.5, 0.5, bone_idx=0)
    b1 = len(v0)
    v1, f1r = box_geometry_uv(-0.3, 0.3, 6.0, 10.0, -0.3, 0.3, bone_idx=1)
    f1 = [(a + b1, b + b1, c + b1) for a, b, c in f1r]
    b2 = b1 + len(v1)
    v2, f2r = box_geometry_uv(-0.25, 0.25, 3.0, 6.0, -0.25, 0.25, bone_idx=2)
    f2 = [(a + b2, b + b2, c + b2) for a, b, c in f2r]
    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("upperArm", "upperArm", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
        ("elbow", "elbow", (0.0, 6.0, 0.0), 1, 0, 0x1A, b""),
    ]
    return build_pmx(name=name, english_name=name, vertices=v0 + v1 + v2, faces=f0 + f1 + f2, bones=bones)


def make_self_contact_pmx(*, tiny_bdef4_wrist: bool = False) -> bytes:
    """Single character with torso (b1), head (b2), and raised arm (b3 upperArm, b4 elbow, b5 wrist).
    Head +X face sits at X=1.0, Y in [12.5, 15.5], Z in [-1.0, 1.0].
    Wrist box wraps rest anchor at (4.0, 14.5, 0.0) so unexcluded self-arm mesh would trivially report 0.0!
    When tiny_bdef4_wrist=True (R3 Bug 2A), wrist box vertices use Bdef4 BoneIndices=[head(2), wrist(5), -1, -1],
    BoneWeights=[0.0, 1e-7, 0.0, 0.0], which Yukiori normalizes to 100% wrist and ContactGeometry MUST still exclude."""
    verts = []
    faces = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    add_box(-1.5, 1.5, 6.0, 12.5, -1.0, 1.0, 1)  # torso
    add_box(-1.0, 1.0, 12.5, 15.5, -1.0, 1.0, 2)  # head (+X face at X=1.0)
    add_box(2.0, 4.0, 12.2, 12.8, -0.3, 0.3, 3)  # upperArm
    add_box(3.7, 4.3, 12.5, 14.5, -0.3, 0.3, 4)  # forearm
    wrist_skin = ("bdef4", (2, 5, -1, -1), (0.0, 1e-7, 0.0, 0.0)) if tiny_bdef4_wrist else 5
    add_box(3.6, 4.4, 14.1, 14.9, -0.4, 0.4, wrist_skin)  # wrist surrounding rest anchor (4.0, 14.5, 0.0)

    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("torso", "torso", (0.0, 8.0, 0.0), 0, 0, 0x1A, b""),
        ("head", "head", (0.0, 14.0, 0.0), 1, 0, 0x1A, b""),
        ("upperArm", "upperArm", (2.0, 12.5, 0.0), 1, 0, 0x1A, b""),
        ("elbow", "elbow", (4.0, 12.5, 0.0), 3, 0, 0x1A, b""),
        ("wrist", "wrist", (4.0, 14.5, 0.0), 4, 0, 0x1A, b""),
    ]
    model_name = "SelfContactTinyBdef4" if tiny_bdef4_wrist else "SelfContactHero"
    return build_pmx(name=model_name, english_name=model_name, vertices=verts, faces=faces, bones=bones)


def make_local_axis_bm_pmx() -> bytes:
    """Rig with LocalAxis (0x0800) bone 両目 (b2) targeted by a PMX Bone morph 目位置補正."""
    verts, faces = box_geometry_uv(-1.0, 1.0, 12.0, 16.0, -1.0, 1.0, bone_idx=1)
    eb = len(verts)
    ev, ef = box_geometry_uv(-0.4, 0.4, 14.2, 14.8, -1.05, -0.45, bone_idx=2)
    verts.extend(ev)
    faces.extend((a + eb, b + eb, c + eb) for a, b, c in ef)

    tilt = math.radians(25.0)
    lx = (math.cos(tilt), math.sin(tilt), 0.0)
    lz = (0.0, 0.0, 1.0)
    local_extra = struct.pack("<6f", *lx, *lz)

    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("head", "head", (0.0, 14.0, 0.0), 0, 0, 0x1A, b""),
        ("両目", "both_eyes", (0.0, 14.5, -0.5), 1, 0, 0x1A | 0x0800, local_extra),
    ]
    morphs = [
        ("目位置補正", "eye_offset", 4, 2, [(2, 0.0, 0.25, 0.0, 0.0, 0.0, 0.0, 1.0)]),
    ]
    return build_pmx(
        name="LocalAxisEyes",
        english_name="LocalAxisEyes",
        vertices=verts,
        faces=faces,
        bones=bones,
        morphs=morphs,
    )


def make_subordinate_ik_rig_a_pmx() -> bytes:
    """Rig A: eyes-limit IK strictly inside head (b2) descendants."""
    verts, faces = box_geometry_uv(-1.0, 1.0, 12.0, 16.0, -1.0, 1.0, bone_idx=2)
    ik_extra = struct.pack("<bifibB", 4, 10, 0.8, 1, 3, 0)
    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("neck", "neck", (0.0, 12.0, 0.0), 0, 0, 0x1A, b""),
        ("head", "head", (0.0, 13.5, 0.0), 1, 0, 0x1A, b""),
        ("eye_link", "eye_link", (0.0, 14.5, -0.3), 2, 0, 0x1A, b""),
        ("eye_target", "eye_target", (0.0, 14.5, -1.0), 3, 0, 0x1A, b""),
        ("SecretEyeIkBone", "SecretEyeIkBone", (0.0, 14.5, -1.0), 2, 1, 0x3E, ik_extra),
    ]
    return build_pmx(name="SubIkRigA", english_name="SubIkRigA", vertices=verts, faces=faces, bones=bones)


def make_subordinate_ik_rig_b_pmx(couple_solved_joint: bool = False) -> bytes:
    """Rig B: sleeve-follower IK whose IK bone (b7) is child of upperArm (b3), while link (b5) +
    target (b6) sit on a dead-end sibling branch off shoulder (b2).
    When couple_solved_joint=True, IK link sits directly on upperArm (b3) so it MUST reject."""
    verts = []
    faces = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    add_box(-1.0, 1.0, 8.0, 13.0, -0.8, 0.8, 1)  # torso
    add_box(2.5, 4.5, 11.7, 12.3, -0.3, 0.3, 3)  # upperArm
    add_box(4.5, 6.0, 11.7, 12.3, -0.3, 0.3, 4)  # elbow
    add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 5)  # sleeve
    add_box(-2.3, -1.7, 9.7, 10.3, -0.3, 0.3, 8)  # unrelated prop bone

    if couple_solved_joint:
        ik_extra = struct.pack("<bifibB", 4, 20, 1.0, 1, 3, 0)
    else:
        ik_extra = struct.pack("<bifibB", 6, 20, 1.0, 1, 5, 0)

    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("torso", "torso", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
        ("shoulder", "shoulder", (1.5, 12.0, 0.0), 1, 0, 0x1A, b""),
        ("upperArm", "upperArm", (2.5, 12.0, 0.0), 2, 0, 0x1A, b""),
        ("elbow", "elbow", (4.5, 12.0, 0.0), 3, 0, 0x1A, b""),
        ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 2, 0, 0x1A, b""),
        ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 5, 0, 0x1A, b""),
        ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E, ik_extra),
        ("unrelated_bone", "unrelated_bone", (-2.0, 10.0, 0.0), 1, 0, 0x1A, b""),
    ]
    return build_pmx(
        name="SubIkRigBCoupled" if couple_solved_joint else "SubIkRigB",
        english_name="SubIkRigB",
        vertices=verts,
        faces=faces,
        bones=bones,
    )


def make_subordinate_ik_rig_b_after_phys_parent_pmx() -> bytes:
    """R1 Negative A: DeformAfterPhysics intermediate bone (b7) between solved upperArm (b3) and
    subIK (b8), while subIK/link/target themselves have NO DeformAfterPhysics flag."""
    verts = []
    faces = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    add_box(-1.0, 1.0, 8.0, 13.0, -0.8, 0.8, 1)
    add_box(2.5, 4.5, 11.7, 12.3, -0.3, 0.3, 3)
    add_box(4.5, 6.0, 11.7, 12.3, -0.3, 0.3, 4)
    add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 5)
    add_box(-2.3, -1.7, 9.7, 10.3, -0.3, 0.3, 9)

    ik_extra = struct.pack("<bifibB", 6, 20, 1.0, 1, 5, 0)
    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("torso", "torso", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
        ("shoulder", "shoulder", (1.5, 12.0, 0.0), 1, 0, 0x1A, b""),
        ("upperArm", "upperArm", (2.5, 12.0, 0.0), 2, 0, 0x1A, b""),
        ("elbow", "elbow", (4.5, 12.0, 0.0), 3, 0, 0x1A, b""),
        ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 2, 0, 0x1A, b""),
        ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 5, 0, 0x1A, b""),
        ("after_phys_mid", "after_phys_mid", (3.5, 11.5, 0.0), 3, 0, 0x1A | 0x1000, b""),
        ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 7, 1, 0x3E, ik_extra),
        ("unrelated_bone", "unrelated_bone", (-2.0, 10.0, 0.0), 1, 0, 0x1A, b""),
    ]
    return build_pmx(
        name="SubIkRigBAfterPhysParent",
        english_name="SubIkRigBAfterPhysParent",
        vertices=verts,
        faces=faces,
        bones=bones,
    )


def make_subordinate_ik_rig_b_self_append_link_pmx() -> bytes:
    """R1 Negative B: subIK (b7) has Flags = Ik | AppendRotate with AppendBoneIndex pointing to its own IkLink (b5)."""
    verts = []
    faces = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    add_box(-1.0, 1.0, 8.0, 13.0, -0.8, 0.8, 1)
    add_box(2.5, 4.5, 11.7, 12.3, -0.3, 0.3, 3)
    add_box(4.5, 6.0, 11.7, 12.3, -0.3, 0.3, 4)
    add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 5)
    add_box(-2.3, -1.7, 9.7, 10.3, -0.3, 0.3, 8)

    # PMX 2.0 extra byte order: AppendRotate (0x0100) precedes IK (0x0020)
    ik_append_extra = struct.pack("<bf", 5, 0.5) + struct.pack("<bifibB", 6, 20, 1.0, 1, 5, 0)
    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("torso", "torso", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
        ("shoulder", "shoulder", (1.5, 12.0, 0.0), 1, 0, 0x1A, b""),
        ("upperArm", "upperArm", (2.5, 12.0, 0.0), 2, 0, 0x1A, b""),
        ("elbow", "elbow", (4.5, 12.0, 0.0), 3, 0, 0x1A, b""),
        ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 2, 0, 0x1A, b""),
        ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 5, 0, 0x1A, b""),
        ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E | 0x0100, ik_append_extra),
        ("unrelated_bone", "unrelated_bone", (-2.0, 10.0, 0.0), 1, 0, 0x1A, b""),
    ]
    return build_pmx(
        name="SubIkRigBSelfAppendLink",
        english_name="SubIkRigBSelfAppendLink",
        vertices=verts,
        faces=faces,
        bones=bones,
    )


def make_subordinate_ik_r2_negative_pmx(variant: str) -> bytes:
    """R2 Negative rigs (Critic R2 #1 & Challenger R2 Track 3) for subordinate IK validation:
    - 'anc_after_phys': sibling ancestor of IkLink appends from a DeformAfterPhysics bone
    - 'anc_from_link': sibling ancestor of IkLink appends from IkLink (sleeve_link)
    - 'link_from_target': IkLink appends from its own IkTarget (sleeve_tip)
    - 'target_from_ik': IkTarget appends from subIK
    - 'mutual_ik_cycle': 2 subordinate IKs with mutual cross-append (subIK1 <- link2, subIK2 <- link1)
    """
    verts = []
    faces = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    add_box(-1.0, 1.0, 8.0, 13.0, -0.8, 0.8, 1)
    add_box(2.5, 4.5, 11.7, 12.3, -0.3, 0.3, 3)
    add_box(4.5, 6.0, 11.7, 12.3, -0.3, 0.3, 4)

    base_bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("torso", "torso", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
        ("shoulder", "shoulder", (1.5, 12.0, 0.0), 1, 0, 0x1A, b""),
        ("upperArm", "upperArm", (2.5, 12.0, 0.0), 2, 0, 0x1A, b""),
        ("elbow", "elbow", (4.5, 12.0, 0.0), 3, 0, 0x1A, b""),
    ]

    if variant == "anc_after_phys":
        # b5: DeformAfterPhysics source; b6: sibling ancestor of IkLink appending from b5;
        # b7: sleeve_link (child of b6); b8: sleeve_tip (child of b7); b9: subIK (child of upperArm b3)
        add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 7)
        bones = base_bones + [
            ("after_phys_src", "after_phys_src", (-1.0, 11.0, 0.0), 1, 0, 0x1A | 0x1000, b""),
            ("sleeve_parent", "sleeve_parent", (2.0, 11.5, 0.0), 2, 0, 0x1A | 0x0100, struct.pack("<bf", 5, 0.5)),
            ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 6, 0, 0x1A, b""),
            ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 7, 0, 0x1A, b""),
            ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E, struct.pack("<bifibB", 8, 20, 1.0, 1, 7, 0)),
        ]
    elif variant == "anc_from_link":
        # b5: sibling ancestor of IkLink appending from b6 (sleeve_link); b6: sleeve_link; b7: sleeve_tip; b8: subIK
        add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 6)
        bones = base_bones + [
            ("sleeve_parent", "sleeve_parent", (2.0, 11.5, 0.0), 2, 0, 0x1A | 0x0100, struct.pack("<bf", 6, 0.5)),
            ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 5, 0, 0x1A, b""),
            ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 6, 0, 0x1A, b""),
            ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E, struct.pack("<bifibB", 7, 20, 1.0, 1, 6, 0)),
        ]
    elif variant == "link_from_target":
        # b5: sleeve_link appending from its own IkTarget b6 (sleeve_tip); b6: sleeve_tip; b7: subIK
        add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 5)
        bones = base_bones + [
            ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 2, 0, 0x1A | 0x0100, struct.pack("<bf", 6, 0.5)),
            ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 5, 0, 0x1A, b""),
            ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E, struct.pack("<bifibB", 6, 20, 1.0, 1, 5, 0)),
        ]
    elif variant == "target_from_ik":
        # b5: sleeve_link; b6: sleeve_tip (IkTarget) appending from b7 (subIK); b7: subIK
        add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 5)
        bones = base_bones + [
            ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 2, 0, 0x1A, b""),
            ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 5, 0, 0x1A | 0x0100, struct.pack("<bf", 7, 0.5)),
            ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E, struct.pack("<bifibB", 6, 20, 1.0, 1, 5, 0)),
        ]
    elif variant == "mutual_ik_cycle":
        # b5/b6: link1/tip1; b7/b8: link2/tip2;
        # b9: subIK1 (Ik|AppendRotate <- link2 b7); b10: subIK2 (Ik|AppendRotate <- link1 b5)
        add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 5)
        add_box(2.5, 4.5, 10.1, 10.6, -0.3, 0.3, 7)
        ik1_extra = struct.pack("<bf", 7, 0.5) + struct.pack("<bifibB", 6, 20, 1.0, 1, 5, 0)
        ik2_extra = struct.pack("<bf", 5, 0.5) + struct.pack("<bifibB", 8, 20, 1.0, 1, 7, 0)
        bones = base_bones + [
            ("link1", "link1", (2.5, 11.0, 0.2), 2, 0, 0x1A, b""),
            ("tip1", "tip1", (4.5, 11.0, 0.2), 5, 0, 0x1A, b""),
            ("link2", "link2", (2.5, 11.0, -0.2), 2, 0, 0x1A, b""),
            ("tip2", "tip2", (4.5, 11.0, -0.2), 7, 0, 0x1A, b""),
            ("SecretSleeveIk1", "SecretSleeveIk1", (4.5, 11.0, 0.2), 3, 1, 0x3E | 0x0100, ik1_extra),
            ("SecretSleeveIk2", "SecretSleeveIk2", (4.5, 11.0, -0.2), 3, 1, 0x3E | 0x0100, ik2_extra),
        ]
    else:
        raise AssertionError(f"unknown R2 subordinate IK variant: {variant}")

    return build_pmx(
        name=f"SubIkR2_{variant}",
        english_name=f"SubIkR2_{variant}",
        vertices=verts,
        faces=faces,
        bones=bones,
    )


def make_subordinate_ik_r3_pmx(variant: str) -> bytes:
    """R3 regression rigs (Challenger R3 Bugs 3A, 3B, 3C, 3D) for unified transitive upstream BFS:
    - 'leaf_ribbon': leaf_ribbon has parent=DeformAfterPhysics and AppendRotate from sleeve_link
    - 'hybrid_bridge': phys_bone <- bridge -> bridge_child <- sleeve_parent -> sleeve_link
    - 'hidden_cycle': bridgeA <-> bridgeB -> bridge_child <- sleeve_parent -> sleeve_link
    - 'anc_morph_op': clean sibling ancestor sleeve_parent (b5) with PMX Bone Morph targeting b5
                      (positive baseline when morph=0 & OP inactive; rejects when morph=0.5 or OP active!)
    """
    verts = []
    faces = []

    def add_box(xmin, xmax, ymin, ymax, zmin, zmax, bidx):
        base = len(verts)
        bv, bf = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=bidx)
        verts.extend(bv)
        faces.extend((a + base, b + base, c + base) for a, b, c in bf)

    add_box(-1.0, 1.0, 8.0, 13.0, -0.8, 0.8, 1)
    add_box(2.5, 4.5, 11.7, 12.3, -0.3, 0.3, 3)
    add_box(4.5, 6.0, 11.7, 12.3, -0.3, 0.3, 4)

    base_bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("torso", "torso", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
        ("shoulder", "shoulder", (1.5, 12.0, 0.0), 1, 0, 0x1A, b""),
        ("upperArm", "upperArm", (2.5, 12.0, 0.0), 2, 0, 0x1A, b""),
        ("elbow", "elbow", (4.5, 12.0, 0.0), 3, 0, 0x1A, b""),
    ]
    morphs = ()

    if variant == "leaf_ribbon":
        # b5: sleeve_link; b6: sleeve_tip; b7: subIK; b8: phys_anchor (DeformAfterPhysics);
        # b9: leaf_ribbon (parent=b8 DeformAfterPhysics, AppendRotate <- sleeve_link b5)
        add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 5)
        bones = base_bones + [
            ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 2, 0, 0x1A, b""),
            ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 5, 0, 0x1A, b""),
            ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E, struct.pack("<bifibB", 6, 20, 1.0, 1, 5, 0)),
            ("phys_anchor", "phys_anchor", (-1.0, 11.0, 0.0), 1, 0, 0x1A | 0x1000, b""),
            ("leaf_ribbon", "leaf_ribbon", (2.5, 10.5, 0.0), 8, 0, 0x1A | 0x0100, struct.pack("<bf", 5, 0.5)),
        ]
    elif variant == "hybrid_bridge":
        # phys_bone (b5) <- bridge (b6) -> bridge_child (b7) <- sleeve_parent (b8) -> sleeve_link (b9) -> sleeve_tip (b10), subIK (b11)
        add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 9)
        bones = base_bones + [
            ("phys_bone", "phys_bone", (-1.0, 11.0, 0.0), 1, 0, 0x1A | 0x1000, b""),
            ("bridge", "bridge", (-0.5, 11.0, 0.0), 1, 0, 0x1A | 0x0100, struct.pack("<bf", 5, 0.5)),
            ("bridge_child", "bridge_child", (0.5, 11.0, 0.0), 6, 0, 0x1A, b""),
            ("sleeve_parent", "sleeve_parent", (2.0, 11.5, 0.0), 2, 0, 0x1A | 0x0100, struct.pack("<bf", 7, 0.5)),
            ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 8, 0, 0x1A, b""),
            ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 9, 0, 0x1A, b""),
            ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E, struct.pack("<bifibB", 10, 20, 1.0, 1, 9, 0)),
        ]
    elif variant == "hidden_cycle":
        # bridgeA (b5) <-> bridgeB (b6) -> bridge_child (b7) <- sleeve_parent (b8) -> sleeve_link (b9) -> sleeve_tip (b10), subIK (b11)
        add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 9)
        bones = base_bones + [
            ("bridgeA", "bridgeA", (-1.0, 11.0, 0.0), 1, 0, 0x1A | 0x0100, struct.pack("<bf", 6, 0.5)),
            ("bridgeB", "bridgeB", (-0.5, 11.0, 0.0), 1, 0, 0x1A | 0x0100, struct.pack("<bf", 5, 0.5)),
            ("bridge_child", "bridge_child", (0.5, 11.0, 0.0), 6, 0, 0x1A, b""),
            ("sleeve_parent", "sleeve_parent", (2.0, 11.5, 0.0), 2, 0, 0x1A | 0x0100, struct.pack("<bf", 7, 0.5)),
            ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 8, 0, 0x1A, b""),
            ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 9, 0, 0x1A, b""),
            ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E, struct.pack("<bifibB", 10, 20, 1.0, 1, 9, 0)),
        ]
    elif variant == "anc_morph_op":
        # Clean sibling ancestor sleeve_parent (b5) -> sleeve_link (b6) -> sleeve_tip (b7), subIK (b8)
        # + Bone Morph "袖基部補正" targeting b5 (sleeve_parent)
        add_box(2.5, 4.5, 10.7, 11.3, -0.3, 0.3, 6)
        bones = base_bones + [
            ("sleeve_parent", "sleeve_parent", (2.0, 11.5, 0.0), 2, 0, 0x1E, b""),
            ("sleeve_link", "sleeve_link", (2.5, 11.0, 0.0), 5, 0, 0x1A, b""),
            ("sleeve_tip", "sleeve_tip", (4.5, 11.0, 0.0), 6, 0, 0x1A, b""),
            ("SecretSleeveIk", "SecretSleeveIk", (4.5, 11.0, 0.0), 3, 1, 0x3E, struct.pack("<bifibB", 7, 20, 1.0, 1, 6, 0)),
        ]
        morphs = [
            ("袖基部補正", "sleeve_parent_offset", 4, 2, [(5, 0.0, 0.2, 0.0, 0.0, 0.0, 0.0, 1.0)]),
        ]
    else:
        raise AssertionError(f"unknown R3 subordinate IK variant: {variant}")

    return build_pmx(
        name=f"SubIkR3_{variant}",
        english_name=f"SubIkR3_{variant}",
        vertices=verts,
        faces=faces,
        bones=bones,
        morphs=morphs,
    )


def make_box_target_pmx(
    name: str,
    xmin: float,
    xmax: float,
    ymin: float,
    ymax: float,
    zmin: float,
    zmax: float,
) -> bytes:
    verts, faces = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=0)
    bones = [("target_root", "target_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    return build_pmx(name=name, english_name=name, vertices=verts, faces=faces, bones=bones)


# =====================================================================
# SUITE 1 — Solver M12 Upgrades
# =====================================================================
def suite_1_solver_upgrades():
    d = out / "s1_solver"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # --- 1a: contact + targetWorld ---
    (d / "arm_1a.pmx").write_bytes(make_simple_arm_pmx("Arm1A"))
    pmm_1a = d / "s1a.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1a.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="arm_1a.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (1, 2) for f in range(1, 7)],
                    )
                ],
            ),
        ),
        pmm_1a,
    )
    scope_1a = save_json(d / "sc1a.json", dict(actor=0, start=0, end=6, tracks=["m0/b1", "m0/b2"], locks=[]))
    book_1a = d / "s1a.ydlp"
    cli("import", pmm_1a, 932, scope_1a, book_1a)
    rev_1a = cli("info", book_1a)["revision"]

    # Positive 1a: omit targetPoint, specify tolerance & targetWorld, maxError <= tolerance
    req_1a = save_json(
        d / "solve_1a.json",
        dict(
            revision=rev_1a,
            actor=0,
            start=0,
            end=5,
            mode="contact",
            goal=dict(
                source="m0/b2",
                point=[0.0, -3.0, 0.0],
                axis=[0.0, -1.0, 0.0],
                tolerance=0.05,
                targetWorld=[2.5, 4.0, 0.0],
            ),
            joints=[
                dict(track="m0/b2", pmxIndex=2, axis="Z", min=-90.0, max=90.0),
                dict(track="m0/b1", pmxIndex=1, axis="Z", min=-90.0, max=90.0),
            ],
            iterations=48,
            maxError=0.05,
            maxStep=100.0,
            maxAcceleration=200.0,
        ),
    )
    prev_1a = cli("solve-preview", book_1a, req_1a)
    assert prev_1a["audit"]["peakError"] <= 0.05, prev_1a["audit"]
    solved_1a = d / "s1a_solved.ydlp"
    cli("solve-apply", book_1a, req_1a, prev_1a["token"], solved_1a)
    exp_1a = d / "s1a_solved.pmm"
    exp_1a_info = cli("export", solved_1a, exp_1a)
    assert exp_1a_info["sha256"] == prev_1a["pmOut"] == sha256_file(exp_1a)
    undo_1a = d / "s1a_undone.ydlp"
    cli("undo", solved_1a, prev_1a["nextRevision"], undo_1a)
    assert undo_1a.read_bytes() == book_1a.read_bytes()

    # Negative 1a-1: maxError > tolerance rejected
    bad_1a_err = json.loads(req_1a.read_text(encoding="utf-8"))
    bad_1a_err["goal"]["tolerance"] = 0.02
    bad_1a_err["maxError"] = 0.05
    cli("solve-preview", book_1a, save_json(d / "neg_1a_tol.json", bad_1a_err), error="contact error exceeds contact band")

    # Negative 1a-2: missing tolerance rejected
    bad_1a_missing = json.loads(req_1a.read_text(encoding="utf-8"))
    del bad_1a_missing["goal"]["tolerance"]
    cli("solve-preview", book_1a, save_json(d / "neg_1a_missing_tol.json", bad_1a_missing), error="missing contact tolerance")
    passed("Suite 1a: contact + targetWorld solve/apply/export/undo & tolerance negatives")

    # --- 1b: Same-actor self-contact ---
    (d / "self_contact.pmx").write_bytes(make_self_contact_pmx())
    pmm_1b = d / "s1b.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1b.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="self_contact.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (2, 3, 4, 5) for f in range(1, 7)],
                    )
                ],
            ),
        ),
        pmm_1b,
    )
    scope_1b = save_json(
        d / "sc1b.json",
        dict(actor=0, start=0, end=6, tracks=["m0/b2", "m0/b3", "m0/b4", "m0/b5"], locks=[]),
    )
    book_1b = d / "s1b.ydlp"
    cli("import", pmm_1b, 932, scope_1b, book_1b)
    rev_1b = cli("info", book_1b)["revision"]

    # Arm [m0/b4 elbow, m0/b3 upperArm] reaches hand anchor m0/b5 toward m0/b2 (head) +X surface (local [1,0,0])
    req_1b = save_json(
        d / "solve_1b.json",
        dict(
            revision=rev_1b,
            actor=0,
            start=0,
            end=5,
            mode="contact",
            goal=dict(
                source="m0/b5",
                point=[0.0, 0.0, 0.0],
                axis=[-1.0, 0.0, 0.0],
                targetBone="m0/b2",
                targetPoint=[1.0, 0.0, 0.0],
                tolerance=0.1,
            ),
            joints=[
                dict(track="m0/b4", pmxIndex=4, axis="Z", min=-140.0, max=140.0),
                dict(track="m0/b3", pmxIndex=3, axis="Z", min=-140.0, max=140.0),
            ],
            iterations=64,
            maxError=0.05,
            maxStep=120.0,
            maxAcceleration=200.0,
        ),
    )
    prev_1b = cli("solve-preview", book_1b, req_1b)
    # Non-tautological check: arm/wrist triangles around rest anchor (4.0, 14.5, 0) MUST be excluded
    # from the self-contact target ContactMesh, so initial anchorHit.distance to torso/head is > 2.0 (NOT 0.0)!
    before_hit = prev_1b["audit"]["review"][0]["before"]["anchorHit"]
    assert before_hit is not None and before_hit["distance"] > 2.0, before_hit
    assert prev_1b["audit"]["peakError"] <= 0.05, prev_1b["audit"]
    assert prev_1b["audit"]["review"][0]["after"]["anchorHit"]["nearSurface"] is True
    solved_1b = d / "s1b_solved.ydlp"
    cli("solve-apply", book_1b, req_1b, prev_1b["token"], solved_1b)
    cli("export", solved_1b, d / "s1b_solved.pmm")
    undo_1b = d / "s1b_undone.ydlp"
    cli("undo", solved_1b, prev_1b["nextRevision"], undo_1b)
    assert undo_1b.read_bytes() == book_1b.read_bytes()

    # Negative 1b: self-contact targeting bone inside solved chain (m0/b4) or descendant (m0/b5) rejects
    for bad_target in ("m0/b4", "m0/b5"):
        bad_1b = json.loads(req_1b.read_text(encoding="utf-8"))
        bad_1b["goal"]["targetBone"] = bad_target
        cli(
            "solve-preview",
            book_1b,
            save_json(d / f"neg_1b_{bad_target.replace('/', '_')}.json", bad_1b),
            error="self-contact target moves with solved chain",
        )

    # R3 Regression 1b-2 (Challenger Bug 2A): Bdef4 moving-arm wrist vertices with BoneIndices=[head, wrist, -1, -1]
    # and tiny weight BoneWeights=[0.0, 1e-7, 0.0, 0.0] MUST still be excluded from self-contact ContactMesh
    # (initial anchorHit distance stays > 2.0 to head surface, never collapsing to 0.0 onto own moving wrist!).
    (d / "self_contact_tiny_bdef4.pmx").write_bytes(make_self_contact_pmx(tiny_bdef4_wrist=True))
    pmm_1b_tiny = d / "s1b_tiny.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1b_tiny.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="self_contact_tiny_bdef4.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (2, 3, 4, 5) for f in range(1, 7)],
                    )
                ],
            ),
        ),
        pmm_1b_tiny,
    )
    book_1b_tiny = d / "s1b_tiny.ydlp"
    cli("import", pmm_1b_tiny, 932, scope_1b, book_1b_tiny)
    rev_1b_tiny = cli("info", book_1b_tiny)["revision"]
    req_1b_tiny_data = json.loads(req_1b.read_text(encoding="utf-8"))
    req_1b_tiny_data["revision"] = rev_1b_tiny
    req_1b_tiny = save_json(d / "solve_1b_tiny.json", req_1b_tiny_data)
    prev_1b_tiny = cli("solve-preview", book_1b_tiny, req_1b_tiny)
    before_hit_tiny = prev_1b_tiny["audit"]["review"][0]["before"]["anchorHit"]
    assert before_hit_tiny is not None and before_hit_tiny["distance"] > 2.0, (
        "Bdef4 1e-7 wrist triangles must still be excluded from self-contact ContactMesh",
        before_hit_tiny,
    )
    assert prev_1b_tiny["audit"]["peakError"] <= 0.05, prev_1b_tiny["audit"]
    assert prev_1b_tiny["audit"]["review"][0]["after"]["anchorHit"]["nearSurface"] is True
    cli("solve-apply", book_1b_tiny, req_1b_tiny, prev_1b_tiny["token"], d / "s1b_tiny_solved.ydlp")
    passed("Suite 1b: same-actor self-contact (incl. R3 Bdef4 1e-7 tiny-weight exclusion) & solved-chain target negative")

    # --- 1c: Zero-weight inactive Bone Morph on a LocalAxis (0x0800) bone ---
    (d / "local_axis_bm.pmx").write_bytes(make_local_axis_bm_pmx())
    pmm_1c = d / "s1c.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1c.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="local_axis_bm.pmx",
                        initialMorphs={"目位置補正": 0.0},
                        boneKeys=[dict(bone=2, frame=f) for f in range(1, 7)],
                    )
                ],
            ),
        ),
        pmm_1c,
    )
    scope_1c = save_json(d / "sc1c.json", dict(actor=0, start=0, end=6, tracks=["m0/b2", "m0/f0"], locks=[]))
    book_1c = d / "s1c.ydlp"
    cli("import", pmm_1c, 932, scope_1c, book_1c)
    rev_1c = cli("info", book_1c)["revision"]

    tilt = math.radians(25.0)
    # Single-axis Y gaze target in plane perpendicular to LocalYAxis
    target_1c_single = [3.0 * math.cos(tilt), 14.5 + 3.0 * math.sin(tilt), -10.0]
    req_1c_single = save_json(
        d / "solve_1c_single.json",
        dict(
            revision=rev_1c,
            actor=0,
            start=0,
            end=5,
            mode="gaze",
            goal=dict(
                source="m0/b2",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, -1.0],
                targetWorld=target_1c_single,
            ),
            joints=[dict(track="m0/b2", pmxIndex=2, axis="Y", min=-60.0, max=60.0)],
            iterations=40,
            maxError=0.5,
            maxStep=60.0,
            maxAcceleration=120.0,
        ),
    )
    prev_1c_s = cli("solve-preview", book_1c, req_1c_single)
    assert prev_1c_s["audit"]["peakError"] <= 0.5, prev_1c_s["audit"]
    cli("solve-apply", book_1c, req_1c_single, prev_1c_s["token"], d / "s1c_single.ydlp")

    # Multi-axis [Y, X] gaze solve on LocalAxis bone with zero-weight bone morph (exercises LocalRotation.Target!)
    req_1c_multi = save_json(
        d / "solve_1c_multi.json",
        dict(
            revision=rev_1c,
            actor=0,
            start=0,
            end=5,
            mode="gaze",
            goal=dict(
                source="m0/b2",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, -1.0],
                targetWorld=[3.0, 16.5, -10.5],
            ),
            joints=[
                dict(track="m0/b2", pmxIndex=2, axis="Y", min=-60.0, max=60.0),
                dict(track="m0/b2", pmxIndex=2, axis="X", min=-60.0, max=60.0),
            ],
            iterations=48,
            maxError=0.5,
            maxStep=60.0,
            maxAcceleration=120.0,
        ),
    )
    prev_1c_m = cli("solve-preview", book_1c, req_1c_multi)
    assert prev_1c_m["audit"]["peakError"] <= 0.5, prev_1c_m["audit"]
    assert any(c.get("action") == "localQuaternion" for c in prev_1c_m["changes"]), prev_1c_m["changes"]
    solved_1c_m = d / "s1c_multi.ydlp"
    cli("solve-apply", book_1c, req_1c_multi, prev_1c_m["token"], solved_1c_m)
    cli("export", solved_1c_m, d / "s1c_multi.pmm")
    undo_1c_m = d / "s1c_multi_undone.ydlp"
    cli("undo", solved_1c_m, prev_1c_m["nextRevision"], undo_1c_m)
    assert undo_1c_m.read_bytes() == book_1c.read_bytes()

    # Negative 1c: active non-zero Bone Morph (weight=0.5 keyed at frame 2 in [0, 5]) STILL rejects both single & multi!
    pmm_1c_active = d / "s1c_active.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1c_active.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="local_axis_bm.pmx",
                        initialMorphs={"目位置補正": 0.0},
                        morphKeys=[dict(morph="目位置補正", frame=2, weight=0.5)],
                        boneKeys=[dict(bone=2, frame=f) for f in range(1, 7)],
                    )
                ],
            ),
        ),
        pmm_1c_active,
    )
    book_1c_active = d / "s1c_active.ydlp"
    cli("import", pmm_1c_active, 932, scope_1c, book_1c_active)
    rev_1c_active = cli("info", book_1c_active)["revision"]
    for label, base_req in (("single", req_1c_single), ("multi", req_1c_multi)):
        bad_1c = json.loads(base_req.read_text(encoding="utf-8"))
        bad_1c["revision"] = rev_1c_active
        cli(
            "solve-preview",
            book_1c_active,
            save_json(d / f"neg_1c_{label}.json", bad_1c),
            error="requires independent FK rig (bone morph coupled)",
        )

    # R1 Regression (Critic #1 & Challenger BUG 3): out-of-window active Bone Morph (0.5 at frame 1 & frame 20,
    # strictly 0.0 across [4, 10]) -> BOTH single-axis AND 2-axis (localQuaternion) solve on [5, 10) MUST succeed,
    # while activating m0/f0 = 0.5 inside [4, 10] still strictly rejects!
    pmm_1c_outwin = d / "s1c_outwin.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1c_outwin.json",
            dict(
                codepage=932,
                endFrame=25,
                actors=[
                    dict(
                        path="local_axis_bm.pmx",
                        initialMorphs={"目位置補正": 0.0},
                        morphKeys=[
                            dict(morph="目位置補正", frame=1, weight=0.5),
                            dict(morph="目位置補正", frame=4, weight=0.0),
                            dict(morph="目位置補正", frame=10, weight=0.0),
                            dict(morph="目位置補正", frame=20, weight=0.5),
                        ],
                        boneKeys=[dict(bone=2, frame=f) for f in range(1, 26)],
                    )
                ],
            ),
        ),
        pmm_1c_outwin,
    )
    scope_1c_outwin = save_json(
        d / "sc1c_outwin.json",
        dict(actor=0, start=0, end=26, tracks=["m0/b2", "m0/f0"], locks=[]),
    )
    book_1c_outwin = d / "s1c_outwin.ydlp"
    cli("import", pmm_1c_outwin, 932, scope_1c_outwin, book_1c_outwin)
    rev_1c_outwin = cli("info", book_1c_outwin)["revision"]

    req_1c_ow_single = json.loads(req_1c_single.read_text(encoding="utf-8"))
    req_1c_ow_single.update(revision=rev_1c_outwin, start=5, end=10)
    prev_1c_ow_s = cli("solve-preview", book_1c_outwin, save_json(d / "solve_1c_ow_single.json", req_1c_ow_single))
    assert prev_1c_ow_s["audit"]["peakError"] <= 0.5, prev_1c_ow_s["audit"]

    req_1c_ow_multi_path = save_json(
        d / "solve_1c_ow_multi.json",
        dict(json.loads(req_1c_multi.read_text(encoding="utf-8")), revision=rev_1c_outwin, start=5, end=10),
    )
    prev_1c_ow_m = cli("solve-preview", book_1c_outwin, req_1c_ow_multi_path)
    assert prev_1c_ow_m["audit"]["peakError"] <= 0.5, prev_1c_ow_m["audit"]
    assert any(c.get("action") == "localQuaternion" for c in prev_1c_ow_m["changes"]), prev_1c_ow_m["changes"]
    solved_1c_ow_m = d / "s1c_ow_multi.ydlp"
    cli("solve-apply", book_1c_outwin, req_1c_ow_multi_path, prev_1c_ow_m["token"], solved_1c_ow_m)
    cli("export", solved_1c_ow_m, d / "s1c_ow_multi.pmm")
    undo_1c_ow_m = d / "s1c_ow_multi_undone.ydlp"
    cli("undo", solved_1c_ow_m, prev_1c_ow_m["nextRevision"], undo_1c_ow_m)
    assert undo_1c_ow_m.read_bytes() == book_1c_outwin.read_bytes()

    # Negative control: activating m0/f0 = 0.5 inside [4, 10] (at boundary frame 4 and interior frame 7) still rejects!
    for act_tag, act_frame in (("boundary4", 4), ("interior7", 7)):
        pmm_1c_in = d / f"s1c_inwin_{act_tag}.pmm"
        cli(
            "init-pmm",
            save_json(
                d / f"r1c_inwin_{act_tag}.json",
                dict(
                    codepage=932,
                    endFrame=25,
                    actors=[
                        dict(
                            path="local_axis_bm.pmx",
                            initialMorphs={"目位置補正": 0.0},
                            morphKeys=[
                                dict(morph="目位置補正", frame=act_frame, weight=0.5),
                                dict(morph="目位置補正", frame=12, weight=0.0),
                            ],
                            boneKeys=[dict(bone=2, frame=f) for f in range(1, 26)],
                        )
                    ],
                ),
            ),
            pmm_1c_in,
        )
        book_1c_in = d / f"s1c_inwin_{act_tag}.ydlp"
        cli("import", pmm_1c_in, 932, scope_1c_outwin, book_1c_in)
        rev_1c_in = cli("info", book_1c_in)["revision"]
        for mode_tag, tmpl in (("single", req_1c_ow_single), ("multi", json.loads(req_1c_ow_multi_path.read_text(encoding="utf-8")))):
            bad_in = dict(tmpl, revision=rev_1c_in)
            cli(
                "solve-preview",
                book_1c_in,
                save_json(d / f"neg_1c_inwin_{act_tag}_{mode_tag}.json", bad_in),
                error="requires independent FK rig (bone morph coupled)",
            )
    passed("Suite 1c: zero-weight & out-of-window Bone Morph on LocalAxis bone (single + multi-axis) & in-window negatives")

    # --- 1d: Subordinate Follower IK (allowSubordinateIk) ---
    ik_canaries = (b"SecretEyeIkBone", b"SecretSleeveIk")

    # Rig A: eyes-limit IK strictly inside head (b2) descendants
    (d / "sub_ik_a.pmx").write_bytes(make_subordinate_ik_rig_a_pmx())
    pmm_1da = d / "s1da.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1da.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="sub_ik_a.pmx",
                        boneKeys=[dict(bone=2, frame=f) for f in range(1, 7)],
                    )
                ],
            ),
        ),
        pmm_1da,
    )
    scope_1da = save_json(d / "sc1da.json", dict(actor=0, start=0, end=6, tracks=["m0/b2"], locks=[]))
    book_1da = d / "s1da.ydlp"
    cli("import", pmm_1da, 932, scope_1da, book_1da)
    rev_1da = cli("info", book_1da)["revision"]

    base_1da = dict(
        revision=rev_1da,
        actor=0,
        start=0,
        end=5,
        mode="gaze",
        goal=dict(source="m0/b2", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, -1.0], targetWorld=[4.0, 13.5, -10.0]),
        joints=[dict(track="m0/b2", pmxIndex=2, axis="Y", min=-60.0, max=60.0)],
        iterations=40,
        maxError=0.5,
        maxStep=60.0,
        maxAcceleration=120.0,
    )
    # Default (omitted & explicit false) MUST reject with pure IK track ID and zero bone-name leak!
    err_1da_def = cli(
        "solve-preview",
        book_1da,
        save_json(d / "s1da_default.json", base_1da),
        error="requires independent FK rig (ik coupled:",
        canaries=ik_canaries,
    )
    assert "m0/b5" in err_message(err_1da_def), err_1da_def
    err_1da_false = cli(
        "solve-preview",
        book_1da,
        save_json(d / "s1da_false.json", dict(base_1da, allowSubordinateIk=False)),
        error="requires independent FK rig (ik coupled:",
        canaries=ik_canaries,
    )
    assert "m0/b5" in err_message(err_1da_false), err_1da_false

    # allowSubordinateIk: true SUCCEEDS
    req_1da_ok = save_json(d / "s1da_allow.json", dict(base_1da, allowSubordinateIk=True))
    prev_1da = cli("solve-preview", book_1da, req_1da_ok, canaries=ik_canaries)
    assert prev_1da["audit"]["peakError"] <= 0.5, prev_1da["audit"]
    solved_1da = d / "s1da_solved.ydlp"
    cli("solve-apply", book_1da, req_1da_ok, prev_1da["token"], solved_1da, canaries=ik_canaries)
    cli("export", solved_1da, d / "s1da_solved.pmm")
    undo_1da = d / "s1da_undone.ydlp"
    cli("undo", solved_1da, prev_1da["nextRevision"], undo_1da)
    assert undo_1da.read_bytes() == book_1da.read_bytes()

    # Rig B: sibling sleeve-follower IK (IK bone b7 child of upperArm b3; link b5 + target b6 off shoulder b2)
    (d / "sub_ik_b.pmx").write_bytes(make_subordinate_ik_rig_b_pmx(couple_solved_joint=False))
    (d / "sub_ik_b_target.pmx").write_bytes(make_box_target_pmx("ProtTarget", 2.0, 3.0, 10.5, 11.5, -0.5, 0.5))
    pmm_1db = d / "s1db.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1db.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="sub_ik_b.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (3, 4) for f in range(1, 7)],
                    ),
                    dict(path="sub_ik_b_target.pmx"),
                ],
            ),
        ),
        pmm_1db,
    )
    scope_1db = save_json(d / "sc1db.json", dict(actor=0, start=0, end=6, tracks=["m0/b3", "m0/b4"], locks=[]))
    book_1db = d / "s1db.ydlp"
    cli("import", pmm_1db, 932, scope_1db, book_1db)
    rev_1db = cli("info", book_1db)["revision"]

    base_1db = dict(
        revision=rev_1db,
        actor=0,
        start=0,
        end=5,
        mode="contact",
        goal=dict(
            source="m0/b4",
            point=[1.5, 0.0, 0.0],
            axis=[1.0, 0.0, 0.0],
            tolerance=0.1,
            targetWorld=[5.0, 14.0, 0.0],
        ),
        joints=[
            dict(track="m0/b4", pmxIndex=4, axis="Z", min=-120.0, max=120.0),
            dict(track="m0/b3", pmxIndex=3, axis="Z", min=-120.0, max=120.0),
        ],
        iterations=64,
        maxError=0.05,
        maxStep=90.0,
        maxAcceleration=180.0,
    )
    err_1db_def = cli(
        "solve-preview",
        book_1db,
        save_json(d / "s1db_default.json", base_1db),
        error="requires independent FK rig (ik coupled:",
        canaries=ik_canaries,
    )
    assert "m0/b7" in err_message(err_1db_def), err_1db_def

    req_1db_ok = save_json(d / "s1db_allow.json", dict(base_1db, allowSubordinateIk=True))
    prev_1db = cli("solve-preview", book_1db, req_1db_ok, canaries=ik_canaries)
    assert prev_1db["audit"]["peakError"] <= 0.05, prev_1db["audit"]
    changed_1db = set(prev_1db["audit"]["changedWorldBones"])
    assert "m0/b8" not in changed_1db, ("unrelated bone must remain unchanged", changed_1db)
    assert changed_1db & {"m0/b5", "m0/b6", "m0/b7"}, ("subordinate sleeve branch should follow", changed_1db)
    solved_1db = d / "s1db_solved.ydlp"
    cli("solve-apply", book_1db, req_1db_ok, prev_1db["token"], solved_1db, canaries=ik_canaries)
    cli("export", solved_1db, d / "s1db_solved.pmm")
    undo_1db = d / "s1db_undone.ydlp"
    cli("undo", solved_1db, prev_1db["nextRevision"], undo_1db)
    assert undo_1db.read_bytes() == book_1db.read_bytes()

    # Negative 1d-1: IK link ON solved joint (evalClosure) STILL rejects even with allowSubordinateIk=true!
    (d / "sub_ik_b_coupled.pmx").write_bytes(make_subordinate_ik_rig_b_pmx(couple_solved_joint=True))
    pmm_1d_bad1 = d / "s1d_bad1.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1d_bad1.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="sub_ik_b_coupled.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (3, 4) for f in range(1, 7)],
                    )
                ],
            ),
        ),
        pmm_1d_bad1,
    )
    book_1d_bad1 = d / "s1d_bad1.ydlp"
    cli("import", pmm_1d_bad1, 932, scope_1db, book_1d_bad1)
    rev_1d_bad1 = cli("info", book_1d_bad1)["revision"]
    cli(
        "solve-preview",
        book_1d_bad1,
        save_json(d / "s1d_bad1_req.json", dict(base_1db, revision=rev_1d_bad1, allowSubordinateIk=True)),
        error="requires independent FK rig (ik coupled:",
        canaries=ik_canaries,
    )

    # Negative 1d-2: subordinate IK touching a Protect probe STILL rejects even with allowSubordinateIk=true!
    req_1d_prot = dict(
        base_1db,
        allowSubordinateIk=True,
        protect=[
            dict(
                source="m0/b5",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, 1.0],
                targetBone="m1/b0",
                targetPoint=[2.5, 11.0, 0.0],
                tolerance=1.0,
            )
        ],
    )
    cli(
        "solve-preview",
        book_1db,
        save_json(d / "s1d_bad2_prot.json", req_1d_prot),
        error="requires independent FK rig (ik coupled:",
        canaries=ik_canaries,
    )

    # Negative 1d-3: subordinate IK touching a scope.locks entry STILL rejects even with allowSubordinateIk=true!
    scope_1d_lock = save_json(
        d / "sc1db_lock.json",
        dict(
            actor=0,
            start=0,
            end=6,
            tracks=["m0/b3", "m0/b4"],
            locks=[dict(track="m0/b5", start=0, end=6)],
        ),
    )
    book_1d_lock = d / "s1db_lock.ydlp"
    cli("import", pmm_1db, 932, scope_1d_lock, book_1d_lock)
    rev_1d_lock = cli("info", book_1d_lock)["revision"]
    cli(
        "solve-preview",
        book_1d_lock,
        save_json(d / "s1d_bad3_lock.json", dict(base_1db, revision=rev_1d_lock, allowSubordinateIk=True)),
        error="requires independent FK rig (ik coupled:",
        canaries=ik_canaries,
    )

    # R1 Negative 1d-4 (Critic #2A): DeformAfterPhysics intermediate parent bone between upperArm and subIK
    # STILL rejects even with allowSubordinateIk=true!
    (d / "sub_ik_b_after_phys.pmx").write_bytes(make_subordinate_ik_rig_b_after_phys_parent_pmx())
    pmm_1d_ap = d / "s1d_after_phys.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1d_after_phys.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="sub_ik_b_after_phys.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (3, 4) for f in range(1, 7)],
                    )
                ],
            ),
        ),
        pmm_1d_ap,
    )
    book_1d_ap = d / "s1d_after_phys.ydlp"
    cli("import", pmm_1d_ap, 932, scope_1db, book_1d_ap)
    rev_1d_ap = cli("info", book_1d_ap)["revision"]
    cli(
        "solve-preview",
        book_1d_ap,
        save_json(d / "s1d_bad4_after_phys.json", dict(base_1db, revision=rev_1d_ap, allowSubordinateIk=True)),
        error="requires independent FK rig (ik coupled:",
        canaries=ik_canaries,
    )

    # R1 Negative 1d-5 (Critic #2B): subIK with Flags = Ik | AppendRotate whose AppendBoneIndex points
    # to its own IkLink STILL rejects even with allowSubordinateIk=true!
    (d / "sub_ik_b_self_append.pmx").write_bytes(make_subordinate_ik_rig_b_self_append_link_pmx())
    pmm_1d_sa = d / "s1d_self_append.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1d_self_append.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="sub_ik_b_self_append.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (3, 4) for f in range(1, 7)],
                    )
                ],
            ),
        ),
        pmm_1d_sa,
    )
    book_1d_sa = d / "s1d_self_append.ydlp"
    cli("import", pmm_1d_sa, 932, scope_1db, book_1d_sa)
    rev_1d_sa = cli("info", book_1d_sa)["revision"]
    cli(
        "solve-preview",
        book_1d_sa,
        save_json(d / "s1d_bad5_self_append.json", dict(base_1db, revision=rev_1d_sa, allowSubordinateIk=True)),
        error="requires independent FK rig (ik coupled:",
        canaries=ik_canaries,
    )

    # R2 Negatives 1d-6..1d-10 (Critic R2 #1 & Challenger R2 Track 3):
    # sibling ancestor appending from DeformAfterPhysics / IkLink, IkLink appending from IkTarget,
    # IkTarget appending from subIK, and mutual 2-subordinate-IK cross-append cycle MUST ALL strictly reject!
    for r2_tag in ("anc_after_phys", "anc_from_link", "link_from_target", "target_from_ik", "mutual_ik_cycle"):
        pmx_name = f"sub_ik_r2_{r2_tag}.pmx"
        (d / pmx_name).write_bytes(make_subordinate_ik_r2_negative_pmx(r2_tag))
        pmm_r2 = d / f"s1d_r2_{r2_tag}.pmm"
        cli(
            "init-pmm",
            save_json(
                d / f"r1d_r2_{r2_tag}.json",
                dict(
                    codepage=932,
                    endFrame=6,
                    actors=[
                        dict(
                            path=pmx_name,
                            boneKeys=[dict(bone=b, frame=f) for b in (3, 4) for f in range(1, 7)],
                        )
                    ],
                ),
            ),
            pmm_r2,
        )
        book_r2 = d / f"s1d_r2_{r2_tag}.ydlp"
        cli("import", pmm_r2, 932, scope_1db, book_r2)
        rev_r2 = cli("info", book_r2)["revision"]
        cli(
            "solve-preview",
            book_r2,
            save_json(d / f"s1d_r2_bad_{r2_tag}.json", dict(base_1db, revision=rev_r2, allowSubordinateIk=True)),
            error="requires independent FK rig (ik coupled:",
            canaries=ik_canaries,
        )

    # R3 Negatives 1d-11..1d-15 (Challenger R3 Bugs 3A, 3B, 3C, 3D — unified transitive upstream BFS):
    # Bugs 3A & 3B: leaf_ribbon (parent=DeformAfterPhysics, AppendRotate<-sleeve_link),
    # hybrid_bridge (phys_bone<-bridge->bridge_child<-sleeve_parent), and
    # hidden_cycle (bridgeA<->bridgeB->bridge_child<-sleeve_parent) MUST all reject with "ik coupled:"
    # cleanly (never crashing in Yukiori)!
    for r3_tag in ("leaf_ribbon", "hybrid_bridge", "hidden_cycle"):
        pmx_name = f"sub_ik_r3_{r3_tag}.pmx"
        (d / pmx_name).write_bytes(make_subordinate_ik_r3_pmx(r3_tag))
        pmm_r3 = d / f"s1d_r3_{r3_tag}.pmm"
        cli(
            "init-pmm",
            save_json(
                d / f"r1d_r3_{r3_tag}.json",
                dict(
                    codepage=932,
                    endFrame=6,
                    actors=[
                        dict(
                            path=pmx_name,
                            boneKeys=[dict(bone=b, frame=f) for b in (3, 4) for f in range(1, 7)],
                        )
                    ],
                ),
            ),
            pmm_r3,
        )
        book_r3 = d / f"s1d_r3_{r3_tag}.ydlp"
        cli("import", pmm_r3, 932, scope_1db, book_r3)
        rev_r3 = cli("info", book_r3)["revision"]
        cli(
            "solve-preview",
            book_r3,
            save_json(d / f"s1d_r3_bad_{r3_tag}.json", dict(base_1db, revision=rev_r3, allowSubordinateIk=True)),
            error="requires independent FK rig (ik coupled:",
            canaries=ik_canaries,
        )

    # Bugs 3C & 3D: clean sibling ancestor sleeve_parent (b5) positive baseline (morph=0, OP inactive),
    # then active Bone Morph (weight=0.5) on sleeve_parent -> "requires independent FK rig (bone morph coupled)",
    # and active Outside Parent on sleeve_parent -> "unsupported outside parents or physics"!
    (d / "sub_ik_r3_anc_morph_op.pmx").write_bytes(make_subordinate_ik_r3_pmx("anc_morph_op"))

    # Positive baseline (proves Bugs 3C & 3D rejections are strictly due to active morph / active OP on sleeve_parent!)
    pmm_r3_ok = d / "s1d_r3_anc_ok.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1d_r3_anc_ok.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="sub_ik_r3_anc_morph_op.pmx",
                        initialMorphs={"袖基部補正": 0.0},
                        outsideParentSubjects=[5],
                        boneKeys=[dict(bone=b, frame=f) for b in (3, 4) for f in range(1, 7)],
                    ),
                    dict(path="sub_ik_b_target.pmx"),
                ],
            ),
        ),
        pmm_r3_ok,
    )
    book_r3_ok = d / "s1d_r3_anc_ok.ydlp"
    cli("import", pmm_r3_ok, 932, scope_1db, book_r3_ok)
    rev_r3_ok = cli("info", book_r3_ok)["revision"]
    prev_r3_ok = cli(
        "solve-preview",
        book_r3_ok,
        save_json(d / "s1d_r3_anc_ok_req.json", dict(base_1db, revision=rev_r3_ok, allowSubordinateIk=True)),
        canaries=ik_canaries,
    )
    assert prev_r3_ok["audit"]["peakError"] <= 0.05, prev_r3_ok["audit"]

    # Bug 3C: active Bone Morph (weight=0.5 in solve window) on sibling ancestor sleeve_parent
    pmm_r3_bm = d / "s1d_r3_anc_bm.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1d_r3_anc_bm.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="sub_ik_r3_anc_morph_op.pmx",
                        initialMorphs={"袖基部補正": 0.5},
                        outsideParentSubjects=[5],
                        boneKeys=[dict(bone=b, frame=f) for b in (3, 4) for f in range(1, 7)],
                    ),
                    dict(path="sub_ik_b_target.pmx"),
                ],
            ),
        ),
        pmm_r3_bm,
    )
    book_r3_bm = d / "s1d_r3_anc_bm.ydlp"
    cli("import", pmm_r3_bm, 932, scope_1db, book_r3_bm)
    rev_r3_bm = cli("info", book_r3_bm)["revision"]
    cli(
        "solve-preview",
        book_r3_bm,
        save_json(d / "s1d_r3_bad_anc_bm.json", dict(base_1db, revision=rev_r3_bm, allowSubordinateIk=True)),
        error="requires independent FK rig (bone morph coupled)",
        canaries=ik_canaries,
    )

    # Bug 3D: active Outside Parent on sibling ancestor sleeve_parent (b5) inside solve window
    pmm_r3_op = d / "s1d_r3_anc_op.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1d_r3_anc_op.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="sub_ik_r3_anc_morph_op.pmx",
                        initialMorphs={"袖基部補正": 0.0},
                        outsideParentSubjects=[5],
                        stateKeys=[dict(frame=1, outsideParents={"sleeve_parent": dict(model=1, bone=0)})],
                        boneKeys=[dict(bone=b, frame=f) for b in (3, 4) for f in range(1, 7)],
                    ),
                    dict(path="sub_ik_b_target.pmx"),
                ],
            ),
        ),
        pmm_r3_op,
    )
    book_r3_op = d / "s1d_r3_anc_op.ydlp"
    cli("import", pmm_r3_op, 932, scope_1db, book_r3_op)
    rev_r3_op = cli("info", book_r3_op)["revision"]
    cli(
        "solve-preview",
        book_r3_op,
        save_json(d / "s1d_r3_bad_anc_op.json", dict(base_1db, revision=rev_r3_op, allowSubordinateIk=True)),
        error="unsupported outside parents or physics",
        canaries=ik_canaries,
    )
    passed("Suite 1d: allowSubordinateIk (Rig A + Rig B) & strict negatives (incl. R1/R2/R3 unified transitive BFS, hybrid bridge, hidden cycle, ancestor morph & OP guards)")

    # --- 1e: snapToSurface: true on contact with targetBone ---
    (d / "snap_box.pmx").write_bytes(make_box_target_pmx("SnapBox", 1.8, 3.0, 4.0, 6.0, -1.0, 1.0))
    pmm_1e = d / "s1e.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r1e.json",
            dict(
                codepage=932,
                endFrame=6,
                actors=[
                    dict(
                        path="arm_1a.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (1, 2) for f in range(1, 7)],
                    ),
                    dict(path="snap_box.pmx"),
                ],
            ),
        ),
        pmm_1e,
    )
    book_1e = d / "s1e.ydlp"
    cli("import", pmm_1e, 932, scope_1a, book_1e)
    rev_1e = cli("info", book_1e)["revision"]

    # Positive 1e-1: snapToSurface=true omitting targetPoint -> snaps onto box surface (1.8, 4.0, 0.0)
    req_1e_omit = save_json(
        d / "solve_1e_omit.json",
        dict(
            revision=rev_1e,
            actor=0,
            start=0,
            end=5,
            mode="contact",
            goal=dict(
                source="m0/b2",
                point=[0.0, -3.0, 0.0],
                axis=[0.0, -1.0, 0.0],
                targetBone="m1/b0",
                tolerance=0.1,
                snapToSurface=True,
            ),
            joints=[
                dict(track="m0/b2", pmxIndex=2, axis="Z", min=-90.0, max=90.0),
                dict(track="m0/b1", pmxIndex=1, axis="Z", min=-90.0, max=90.0),
            ],
            iterations=48,
            maxError=0.08,
            maxStep=100.0,
            maxAcceleration=200.0,
        ),
    )
    prev_1e_omit = cli("solve-preview", book_1e, req_1e_omit)
    snapped1 = prev_1e_omit.get("snappedTargetPoint")
    assert isinstance(snapped1, list) and len(snapped1) == 3, prev_1e_omit
    close(snapped1[0], 1.8, eps=2e-2)
    close(snapped1[1], 4.0, eps=2e-2)
    close(snapped1[2], 0.0, eps=2e-2)
    assert prev_1e_omit["audit"]["peakError"] <= 0.08, prev_1e_omit["audit"]

    # Positive 1e-2: snapToSurface=true with off-surface seed [0.5, 4.8, 0.0] -> snaps onto [1.8, 4.8, 0.0]
    req_1e_seed = save_json(
        d / "solve_1e_seed.json",
        dict(
            revision=rev_1e,
            actor=0,
            start=0,
            end=5,
            mode="contact",
            goal=dict(
                source="m0/b2",
                point=[0.0, -3.0, 0.0],
                axis=[0.0, -1.0, 0.0],
                targetBone="m1/b0",
                targetPoint=[0.5, 4.8, 0.0],
                tolerance=0.1,
                snapToSurface=True,
            ),
            joints=[
                dict(track="m0/b2", pmxIndex=2, axis="Z", min=-90.0, max=90.0),
                dict(track="m0/b1", pmxIndex=1, axis="Z", min=-90.0, max=90.0),
            ],
            iterations=48,
            maxError=0.08,
            maxStep=100.0,
            maxAcceleration=200.0,
        ),
    )
    prev_1e_seed = cli("solve-preview", book_1e, req_1e_seed)
    snapped2 = prev_1e_seed.get("snappedTargetPoint")
    assert isinstance(snapped2, list) and len(snapped2) == 3, prev_1e_seed
    close(snapped2[0], 1.8, eps=2e-2)
    close(snapped2[1], 4.8, eps=2e-2)
    close(snapped2[2], 0.0, eps=2e-2)
    assert prev_1e_seed["audit"]["peakError"] <= 0.08, prev_1e_seed["audit"]
    cli("solve-apply", book_1e, req_1e_seed, prev_1e_seed["token"], d / "s1e_solved.ydlp")

    # Negative 1e-1: snapToSurface=true with targetWorld rejects
    neg_1e_tw = save_json(
        d / "neg_1e_tw.json",
        dict(
            revision=rev_1e,
            actor=0,
            start=0,
            end=5,
            mode="contact",
            goal=dict(
                source="m0/b2",
                point=[0.0, -3.0, 0.0],
                axis=[0.0, -1.0, 0.0],
                tolerance=0.1,
                targetWorld=[2.5, 4.0, 0.0],
                snapToSurface=True,
            ),
            joints=[dict(track="m0/b2", pmxIndex=2, axis="Z", min=-90.0, max=90.0)],
            iterations=20,
            maxError=0.08,
            maxStep=60.0,
            maxAcceleration=120.0,
        ),
    )
    cli("solve-preview", book_1e, neg_1e_tw, error="snapToSurface requires a contact mesh target")

    # Negative 1e-2: snapToSurface=true with mode="gaze" rejects
    neg_1e_gaze = save_json(
        d / "neg_1e_gaze.json",
        dict(
            revision=rev_1e,
            actor=0,
            start=0,
            end=5,
            mode="gaze",
            goal=dict(
                source="m0/b2",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, 1.0],
                targetBone="m1/b0",
                targetPoint=[1.8, 4.8, 0.0],
                snapToSurface=True,
            ),
            joints=[dict(track="m0/b2", pmxIndex=2, axis="Y", min=-90.0, max=90.0)],
            iterations=20,
            maxError=1.0,
            maxStep=60.0,
            maxAcceleration=120.0,
        ),
    )
    cli("solve-preview", book_1e, neg_1e_gaze, error="snapToSurface requires a contact mesh target")

    # R2 Negative 1e-3: standalone observe with contact.snapToSurface=true rejects cleanly
    neg_1e_obs = save_json(
        d / "neg_1e_observe_snap.json",
        dict(
            actor=0,
            tracks=["m0/b2"],
            start=0,
            end=5,
            contact=dict(
                source="m0/b2",
                point=[0.0, -3.0, 0.0],
                axis=[0.0, -1.0, 0.0],
                targetBone="m1/b0",
                targetPoint=[1.8, 4.0, 0.0],
                tolerance=0.1,
                snapToSurface=True,
            ),
        ),
    )
    cli("observe", book_1e, neg_1e_obs, error="snapToSurface requires a contact mesh target")
    passed("Suite 1e: snapToSurface on contact + targetBone (omitted & off-surface seed) & negatives (incl. standalone observe)")


# =====================================================================
# SUITE 2 — Skybox-Safe Local Indoor Detection & Effective Indoor Lighting
# =====================================================================
def build_skybox_sphere_geometry(
    rx: float = 2000.0,
    ymin: float = -600.0,
    ymax: float = 800.0,
    rz: float = 2000.0,
    lat_div: int = 10,
    lon_div: int = 18,
):
    """Giant 4000x1400x4000 outer starfield skybox ellipsoid shell spanning Y in [-600, 800]."""
    cy = 0.5 * (ymin + ymax)
    ry = 0.5 * (ymax - ymin)
    verts = []
    faces = []
    for ilat in range(lat_div + 1):
        phi = math.pi * ilat / lat_div
        y = cy + ry * math.cos(phi)
        sr = math.sin(phi)
        for ilon in range(lon_div):
            theta = 2.0 * math.pi * ilon / lon_div
            x = rx * sr * math.cos(theta)
            z = rz * sr * math.sin(theta)
            verts.append((x, y, z, -x, -(y - cy), -z, ilon / lon_div, ilat / lat_div, 0))
    for ilat in range(lat_div):
        for ilon in range(lon_div):
            nxt = (ilon + 1) % lon_div
            v00 = ilat * lon_div + ilon
            v01 = ilat * lon_div + nxt
            v10 = (ilat + 1) * lon_div + ilon
            v11 = (ilat + 1) * lon_div + nxt
            faces.append((v00, v10, v11))
            faces.append((v00, v11, v01))
    return verts, faces


def build_room_inside_skybox_pmx(
    *,
    half_span: float = 20.0,
    floor_y: float = 0.0,
    height: float = 25.0,
    open_plus_z: bool = False,
    name: str = "RoomWithSkybox",
) -> bytes:
    """Enclosed interior room (X,Z in [-half_span, half_span], floor Y=floor_y, ceiling Y=floor_y+height,
    4 inward walls or 3 walls with +Z panoramic window open) wrapped inside a giant
    4000x1400x4000 outer starfield skybox (Y in [-600, 800])."""
    verts = []
    faces = []
    ceil_y = floor_y + height

    def add_grid_plane(y: float, ny: float, span: float = half_span, divs: int = 6):
        base = len(verts)
        for iz in range(divs + 1):
            z = -span + 2.0 * span * iz / divs
            for ix in range(divs + 1):
                x = -span + 2.0 * span * ix / divs
                verts.append((x, y, z, 0.0, ny, 0.0, ix / divs, iz / divs, 0))
        stride = divs + 1
        for iz in range(divs):
            for ix in range(divs):
                v00 = base + iz * stride + ix
                v10 = v00 + 1
                v01 = v00 + stride
                v11 = v01 + 1
                if ny > 0:
                    faces.append((v00, v01, v11))
                    faces.append((v00, v11, v10))
                else:
                    faces.append((v00, v10, v11))
                    faces.append((v00, v11, v01))

    # Floor Y=floor_y (upward) & inner ceiling Y=ceil_y (downward)
    add_grid_plane(floor_y, +1.0, span=half_span, divs=6)
    add_grid_plane(ceil_y, -1.0, span=half_span, divs=6)

    # Perimeter walls (subdivided 2x2 so mid-height vertices exist at Y=floor_y+height/2)
    def add_wall_grid(p0, p1, y0: float, y1: float, n: tuple[float, float, float], divs: int = 2):
        base = len(verts)
        for iy in range(divs + 1):
            ty = iy / divs
            y = y0 + (y1 - y0) * ty
            for ix in range(divs + 1):
                tx = ix / divs
                x = p0[0] + (p1[0] - p0[0]) * tx
                z = p0[1] + (p1[1] - p0[1]) * tx
                verts.append((x, y, z, n[0], n[1], n[2], tx, 1.0 - ty, 0))
        stride = divs + 1
        for iy in range(divs):
            for ix in range(divs):
                v00 = base + iy * stride + ix
                v10 = v00 + 1
                v01 = v00 + stride
                v11 = v01 + 1
                faces.append((v00, v10, v11))
                faces.append((v00, v11, v01))

    hs = half_span
    add_wall_grid((-hs, -hs), (hs, -hs), floor_y, ceil_y, (0.0, 0.0, 1.0))  # -Z wall
    if not open_plus_z:
        add_wall_grid((hs, hs), (-hs, hs), floor_y, ceil_y, (0.0, 0.0, -1.0))  # +Z wall
    add_wall_grid((-hs, hs), (-hs, -hs), floor_y, ceil_y, (1.0, 0.0, 0.0))  # -X wall
    add_wall_grid((hs, -hs), (hs, hs), floor_y, ceil_y, (-1.0, 0.0, 0.0))  # +X wall

    room_idx_count = len(faces) * 3

    # Giant outer skybox shell (4000x1400x4000, Y in [-600, 800])
    sky_base = len(verts)
    sv, sf = build_skybox_sphere_geometry(rx=2000.0, ymin=-600.0, ymax=800.0, rz=2000.0)
    verts.extend(sv)
    faces.extend((a + sky_base, b + sky_base, c + sky_base) for a, b, c in sf)
    sky_idx_count = len(sf) * 3

    bones = [("stage_root", "stage_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    materials = [
        ("room_mat", "room_mat", (0.42, 0.40, 0.38), 1.0, 0x0D, 0, room_idx_count),
        ("sky_mat", "sky_mat", (0.08, 0.10, 0.18), 1.0, 0x0D, 0, sky_idx_count),
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        textures=("white.bmp",),
        materials=materials,
        bones=bones,
    )


def build_pure_skybox_pmx() -> bytes:
    """Pure open 4000x1400x4000 skybox dome with NO interior room -> outdoor-skydome."""
    sv, sf = build_skybox_sphere_geometry(rx=2000.0, ymin=-600.0, ymax=800.0, rz=2000.0)
    bones = [("sky_root", "sky_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    materials = [("sky_mat", "sky_mat", (0.25, 0.35, 0.55), 1.0, 0x0D, 0, len(sf) * 3)]
    return build_pmx(
        name="PureSkybox",
        english_name="PureSkybox",
        vertices=sv,
        faces=sf,
        textures=("white.bmp",),
        materials=materials,
        bones=bones,
    )


def build_humanoid_hero_pmx(name: str = "HeroS2") -> bytes:
    """Compact humanoid character at origin (height 0..16) with medium-grey diffuse for brightness test."""
    body_v, body_f = box_geometry_uv(-1.6, 1.6, 0.0, 12.0, -0.9, 0.9, bone_idx=1)
    hb = len(body_v)
    head_v, head_fr = box_geometry_uv(-1.0, 1.0, 12.0, 16.0, -0.8, 0.8, bone_idx=4)
    head_f = [(a + hb, b + hb, c + hb) for a, b, c in head_fr]
    verts = body_v + head_v
    faces = body_f + head_f

    bones = [
        ("全ての親", "mother", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("センター", "center", (0.0, 8.0, 0.0), 0, 0, 0x1E, b""),
        ("上半身", "upper body", (0.0, 10.0, 0.0), 1, 0, 0x1A, b""),
        ("首", "neck", (0.0, 13.0, 0.0), 2, 0, 0x1A, b""),
        ("頭", "head", (0.0, 14.0, 0.0), 3, 0, 0x1A, b""),
        ("下半身", "lower body", (0.0, 9.5, 0.0), 1, 0, 0x1A, b""),
        ("左腕", "left arm", (1.2, 13.0, 0.0), 2, 0, 0x1A, b""),
        ("左ひじ", "left elbow", (1.2, 11.5, 0.0), 6, 0, 0x1A, b""),
        ("左手首", "left wrist", (1.2, 10.1, 0.0), 7, 0, 0x1A, b""),
        ("右腕", "right arm", (-1.2, 13.0, 0.0), 2, 0, 0x1A, b""),
        ("右ひじ", "right elbow", (-1.2, 11.5, 0.0), 9, 0, 0x1A, b""),
        ("右手首", "right wrist", (-1.2, 10.1, 0.0), 10, 0, 0x1A, b""),
        ("左足", "left leg", (0.6, 9.0, 0.0), 5, 0, 0x1A, b""),
        ("左ひざ", "left knee", (0.6, 4.5, -0.1), 12, 0, 0x1A, b""),
        ("左足首", "left ankle", (0.6, 0.5, 0.0), 13, 0, 0x1A, b""),
        ("右足", "right leg", (-0.6, 9.0, 0.0), 5, 0, 0x1A, b""),
        ("右ひざ", "right knee", (-0.6, 4.5, -0.1), 15, 0, 0x1A, b""),
        ("右足首", "right ankle", (-0.6, 0.5, 0.0), 16, 0, 0x1A, b""),
    ]
    materials = [("hero_mat", "hero_mat", (0.48, 0.46, 0.44), 1.0, 0x0D, 0, len(faces) * 3)]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=verts,
        faces=faces,
        textures=("white.bmp",),
        materials=materials,
        bones=bones,
    )


def suite_2_skybox_safe_indoor_lighting():
    d = out / "s2_indoor_skybox"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "hero_s2.pmx").write_bytes(build_humanoid_hero_pmx("HeroS2"))
    (d / "room_skybox.pmx").write_bytes(build_room_inside_skybox_pmx())
    (d / "pure_skybox.pmx").write_bytes(build_pure_skybox_pmx())

    # 2a: Enclosed 40x25x40 room wrapped inside 4000x1400x4000 skybox + character at origin
    pmm_room = d / "room_scene.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_room.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[
                    dict(path="hero_s2.pmx", position=[0.0, 0.0, 0.0]),
                    dict(path="room_skybox.pmx"),
                ],
                camera=dict(lookAt=[0.0, 9.0, 0.0], distance=-16.0, fov=40),
                light=dict(color=[0.18, 0.18, 0.20], direction=[-0.3, -0.8, 0.5]),
            ),
        ),
        pmm_room,
    )

    cls_room = cli("pma-classify", pmm_room, 932)
    assert cls_room["canExport"] is True, cls_room
    by_idx = {a["index"]: a for a in cls_room["actors"]}
    assert by_idx[0]["role"] == "Character", by_idx[0]
    assert (
        by_idx[1]["role"] == "Environment"
        and by_idx[1]["environmentIndoor"] is True
        and by_idx[1]["physicalStage"] is False
    ), by_idx[1]
    assert not any(s["kind"] == "outdoor-skydome" for s in by_idx[1]["signals"]), by_idx[1]["signals"]

    # Export PMA with --indoor-lights and verify actual stage lights sit strictly inside the 40x25x40 local room (NOT skybox 4000x1400x4000!)
    pma_room = d / "room_indoor.pma"
    exp_room = cli("export-pma", pmm_room, 932, pma_room, "--indoor-lights", "--verify")
    assert exp_room["indoorLightsAdded"] > 0, exp_room
    _, pma_scene = inspect_pma_scene(pma_room)
    lights = pma_scene["layout"]["lights"]
    assert len(lights) == exp_room["indoorLightsAdded"] and len(lights) > 0, lights
    for lt in lights:
        pos = lt["position"]
        if isinstance(pos, dict):
            lx, ly, lz = float(pos["x"]), float(pos["y"]), float(pos["z"])
        else:
            lx, ly, lz = float(pos[0]), float(pos[1]), float(pos[2])
        assert 10.0 < ly < 30.0, ("stage light Y must be inside local room (0..25), not skybox +800", ly, lt)
        assert abs(lx) < 25.0 and abs(lz) < 25.0, (
            "stage light X/Z must be inside 40x25x40 local room, not 4000x4000 skybox",
            (lx, ly, lz),
            lt,
        )

    # Render 1 frame inheriting caller environment (CI uses YDL_RENDERER=cpu; GPU runs use d3d12 Modern V2)
    out_off = d / "render_lights_off"
    out_on = d / "render_lights_on"
    res_off = cli(
        "render-frames",
        pmm_room,
        932,
        save_json(
            d / "rf_off.json",
            dict(frames=[0], width=160, height=120, physicsMode="off", style="star-rail", indoorLights=False),
        ),
        out_off,
    )
    res_on = cli(
        "render-frames",
        pmm_room,
        932,
        save_json(
            d / "rf_on.json",
            dict(frames=[0], width=160, height=120, physicsMode="off", style="star-rail", indoorLights=True),
        ),
        out_on,
    )
    assert res_off["indoorLightsAdded"] == 0, res_off
    assert res_on["indoorLightsAdded"] == len(lights), res_on
    png_off = out_off / res_off["frames"][0]["file"]
    png_on = out_on / res_on["frames"][0]["file"]
    assert png_off.is_file() and png_on.is_file(), (png_off, png_on)
    mean_off = mean_rgb_brightness(png_off)
    mean_on = mean_rgb_brightness(png_on)
    backend = res_on.get("backend")
    if backend == "d3d12":
        assert mean_on > mean_off + 1.0, (
            "indoorLights=true must measurably brighten D3D12 Modern V2 rendered frame",
            mean_off,
            mean_on,
        )

    # 2b: Negative control — pure open 4000x1400x4000 skybox dome with NO interior room -> environmentIndoor=false
    pmm_sky = d / "pure_sky.pmm"
    cli(
        "init-pmm",
        save_json(d / "r_sky.json", dict(codepage=932, endFrame=5, actors=[dict(path="pure_skybox.pmx")])),
        pmm_sky,
    )
    cls_sky = cli("pma-classify", pmm_sky, 932)
    sky_actor = cls_sky["actors"][0]
    assert sky_actor["role"] == "Environment" and sky_actor["environmentIndoor"] is False, sky_actor
    assert any(s["kind"] == "outdoor-skydome" for s in sky_actor["signals"]), sky_actor["signals"]

    def assert_lights_inside_local_room(
        pma_path: Path,
        expected_count: int,
        *,
        max_abs_x: float,
        max_abs_z: float,
        min_y: float = 10.0,
        max_y: float = 25.0,
        max_aim_dist: float = 35.0,
        max_range: float = 120.0,
    ):
        _, scene = inspect_pma_scene(pma_path)
        l_list = scene["layout"]["lights"]
        assert len(l_list) == expected_count and len(l_list) > 0, l_list
        for lt in l_list:
            pos = lt["position"]
            if isinstance(pos, dict):
                lx, ly, lz = float(pos["x"]), float(pos["y"]), float(pos["z"])
            else:
                lx, ly, lz = float(pos[0]), float(pos[1]), float(pos[2])
            assert abs(lx) < max_abs_x, ("light X escaped local room", lx, max_abs_x, lt)
            assert abs(lz) < max_abs_z, ("light Z escaped local room", lz, max_abs_z, lt)
            assert min_y < ly < max_y, ("light Y escaped local room", ly, (min_y, max_y), lt)
            aim_dist = float(lt["aimDistance"])
            rng = float(lt["range"])
            assert 0.0 < aim_dist < max_aim_dist, ("aimDistance polluted by skybox", aim_dist, max_aim_dist, lt)
            assert 0.0 < rng < max_range, ("range polluted by skybox", rng, max_range, lt)

    # 2c (Challenger BUG 1): 40x25x40 3-wall panoramic window room (+Z wall open) inside 4000x1400x4000 skybox,
    # BOTH with character AND without character -> environmentIndoor=true & all lights strictly inside local room!
    (d / "room_3wall_skybox.pmx").write_bytes(
        build_room_inside_skybox_pmx(half_span=20.0, height=25.0, open_plus_z=True, name="Room3WallSkybox")
    )
    for tag, actors_spec, room_actor_idx in (
        ("with_char", [dict(path="hero_s2.pmx", position=[0.0, 0.0, 0.0]), dict(path="room_3wall_skybox.pmx")], 1),
        ("no_char", [dict(path="room_3wall_skybox.pmx")], 0),
    ):
        pmm_3w = d / f"room_3wall_{tag}.pmm"
        cli(
            "init-pmm",
            save_json(d / f"r_3wall_{tag}.json", dict(codepage=932, endFrame=10, actors=actors_spec)),
            pmm_3w,
        )
        cls_3w = cli("pma-classify", pmm_3w, 932)
        assert cls_3w["canExport"] is True, cls_3w
        room_3w_cls = next(a for a in cls_3w["actors"] if a["index"] == room_actor_idx)
        assert room_3w_cls["role"] == "Environment" and room_3w_cls["environmentIndoor"] is True, room_3w_cls
        pma_3w = d / f"room_3wall_{tag}.pma"
        exp_3w = cli("export-pma", pmm_3w, 932, pma_3w, "--indoor-lights", "--verify")
        assert exp_3w["indoorLightsAdded"] > 0, exp_3w
        assert_lights_inside_local_room(
            pma_3w,
            exp_3w["indoorLightsAdded"],
            max_abs_x=20.0,
            max_abs_z=20.0,
            min_y=10.0,
            max_y=25.0,
            max_aim_dist=35.0,
            max_range=120.0,
        )

    # 2d (Challenger BUG 2): compact 28x25x28 4-wall inner room WITH character inside 4000x1400x4000 skybox
    # (Y in [-600, 800]) -> zero -600 skybox bottom pollution, all lights strictly inside 28x25x28 room!
    (d / "room_compact28_skybox.pmx").write_bytes(
        build_room_inside_skybox_pmx(half_span=14.0, height=25.0, open_plus_z=False, name="Room28Skybox")
    )
    pmm_28 = d / "room_compact28.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_compact28.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[
                    dict(path="hero_s2.pmx", position=[0.0, 0.0, 0.0]),
                    dict(path="room_compact28_skybox.pmx"),
                ],
            ),
        ),
        pmm_28,
    )
    cls_28 = cli("pma-classify", pmm_28, 932)
    assert cls_28["canExport"] is True, cls_28
    room_28_cls = next(a for a in cls_28["actors"] if a["index"] == 1)
    assert room_28_cls["role"] == "Environment" and room_28_cls["environmentIndoor"] is True, room_28_cls
    pma_28 = d / "room_compact28.pma"
    exp_28 = cli("export-pma", pmm_28, 932, pma_28, "--indoor-lights", "--verify")
    assert exp_28["indoorLightsAdded"] > 0, exp_28
    assert_lights_inside_local_room(
        pma_28,
        exp_28["indoorLightsAdded"],
        max_abs_x=14.0,
        max_abs_z=14.0,
        min_y=10.0,
        max_y=25.0,
        max_aim_dist=35.0,
        max_range=120.0,
    )

    # 2e (Critic R2 #2): elevated-floor room (40x25x40 at Y in [25, 50], NO character) wrapped inside
    # 4000x1400x4000 skybox (Y in [-600, 800]), exported with --role 0=environment:indoor --indoor-lights ->
    # effectiveFloorY must NOT be polluted by skybox -600 (aimDistance < 60, light Y in (25, 55), X/Z in (-25, 25))!
    (d / "room_elevated_skybox.pmx").write_bytes(
        build_room_inside_skybox_pmx(
            half_span=20.0,
            floor_y=25.0,
            height=25.0,
            open_plus_z=False,
            name="RoomElevatedSkybox",
        )
    )
    pmm_elev = d / "room_elevated.pmm"
    cli(
        "init-pmm",
        save_json(d / "r_elevated.json", dict(codepage=932, endFrame=10, actors=[dict(path="room_elevated_skybox.pmx")])),
        pmm_elev,
    )
    pma_elev = d / "room_elevated.pma"
    exp_elev = cli(
        "export-pma",
        pmm_elev,
        932,
        pma_elev,
        "--role",
        "0=environment:indoor",
        "--indoor-lights",
        "--verify",
    )
    assert exp_elev["indoorLightsAdded"] > 0, exp_elev
    assert_lights_inside_local_room(
        pma_elev,
        exp_elev["indoorLightsAdded"],
        max_abs_x=25.0,
        max_abs_z=25.0,
        min_y=25.0,
        max_y=55.0,
        max_aim_dist=60.0,
        max_range=120.0,
    )

    # No clear throw even at the shortest reach. Keep the overhead fallback.
    (d / "shaft.pmx").write_bytes(build_room_inside_skybox_pmx(half_span=2.0, name="Shaft"))
    shaft = d / "shaft.pmm"
    cli("init-pmm", save_json(d / "shaft.json", dict(
        codepage=932, endFrame=5, actors=[dict(path="shaft.pmx")],
    )), shaft)
    shaft_pma = d / "shaft.pma"
    fallback = cli("export-pma", shaft, 932, shaft_pma, "--role", "0=environment:indoor", "--indoor-lights", "--verify")
    assert fallback["indoorLightsAdded"] == 1, fallback
    assert_lights_inside_local_room(shaft_pma, 1, max_abs_x=2, max_abs_z=2)
    _, shaft_scene = inspect_pma_scene(shaft_pma)
    panel, = shaft_scene["layout"]["lights"]
    assert panel["kind"] == "Area" and panel["enabled"] and panel["castShadows"], panel

    outside = cli("export-pma", pmm_sky, 932, d / "outside.pma", "--indoor-lights", "--verify")
    assert outside["indoorLightsAdded"] == 0, outside

    render_note = (
        f"effective brightness ({mean_off:.1f} -> {mean_on:.1f})"
        if backend == "d3d12"
        else f"render verified ({mean_off:.1f}, cpu fallback)"
    )
    passed(
        f"Suite 2: skybox-safe indoor detection, local stage lights (40x25x40, 3-wall panoramic, 28x25x28 compact, elevated Y=[25,50]), {render_note} & outdoor-skydome control"
    )


# =====================================================================
# SUITE 3 — Prop Classification Fixes (Constant Keys & Ultra-Thin Small Slab)
# =====================================================================
def build_31_bone_compact_prop_pmx() -> bytes:
    """3.9 x 0.69 x 3.73 compact non-humanoid prop with 31 bones."""
    verts, faces = box_geometry_uv(-1.95, 1.95, 0.0, 0.69, -1.865, 1.865, bone_idx=0)
    bones = [("part_0", "part_0", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    for i in range(1, 31):
        bones.append((f"part_{i}", f"part_{i}", (0.1 * (i % 5), 0.1, 0.1 * (i // 5)), 0, 0, 0x1A, b""))
    return build_pmx(
        name="ScatterProp31",
        english_name="ScatterProp31",
        vertices=verts,
        faces=faces,
        bones=bones,
    )


def build_ultra_thin_slab_prop_pmx() -> bytes:
    """39.6 x 0.62 x 20.0 ultra-thin small slab with 4 bones & 7 morphs."""
    verts, faces = box_geometry_uv(-19.8, 19.8, 0.0, 0.62, -10.0, 10.0, bone_idx=0)
    bones = [
        ("trap_root", "trap_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("trap_bar", "trap_bar", (0.0, 0.4, 0.0), 0, 0, 0x1A, b""),
        ("trap_spring", "trap_spring", (0.0, 0.3, 0.0), 0, 0, 0x1A, b""),
        ("trap_latch", "trap_latch", (5.0, 0.5, 0.0), 0, 0, 0x1A, b""),
    ]
    morphs = [
        (f"morph_{k}", f"morph_{k}", 4, 1, [(k % len(verts), 0.0, 0.05, 0.0)])
        for k in range(7)
    ]
    return build_pmx(
        name="SmallTrapSlab",
        english_name="SmallTrapSlab",
        vertices=verts,
        faces=faces,
        bones=bones,
        morphs=morphs,
    )


def build_large_flat_ground_pmx() -> bytes:
    """60.0 x 0.5 x 60.0 large flat outdoor ground (1 bone, 0 morphs) -> outdoor-open-ground."""
    verts, faces = box_geometry_uv(-30.0, 30.0, 0.0, 0.5, -30.0, 30.0, bone_idx=0)
    bones = [("ground_root", "ground_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    return build_pmx(
        name="FlatGroundStage",
        english_name="FlatGroundStage",
        vertices=verts,
        faces=faces,
        bones=bones,
    )


def suite_3_prop_classification():
    d = out / "s3_props"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "scatter31.pmx").write_bytes(build_31_bone_compact_prop_pmx())
    (d / "slab_prop.pmx").write_bytes(build_ultra_thin_slab_prop_pmx())
    (d / "flat_ground.pmx").write_bytes(build_large_flat_ground_pmx())

    # 3a: 31-bone compact prop with init-pmm seedEndFrameKeys=true (constant keys) -> Prop, NO rich-bone-animation
    pmm_3a = d / "s3a.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r3a.json",
            dict(
                codepage=932,
                endFrame=60,
                seedEndFrameKeys=True,
                actors=[dict(path="scatter31.pmx")],
            ),
        ),
        pmm_3a,
    )
    cls_3a = cli("pma-classify", pmm_3a, 932)
    a3a = cls_3a["actors"][0]
    assert a3a["role"] == "Prop", a3a
    assert not any(s["kind"] == "rich-bone-animation" for s in a3a["signals"]), a3a["signals"]

    # 3b + 3c: ultra-thin small slab -> Prop; large flat outdoor ground -> Environment (outdoor-open-ground)
    pmm_3bc = d / "s3bc.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r3bc.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[dict(path="slab_prop.pmx"), dict(path="flat_ground.pmx")],
            ),
        ),
        pmm_3bc,
    )
    cls_3bc = cli("pma-classify", pmm_3bc, 932)
    by_idx = {a["index"]: a for a in cls_3bc["actors"]}
    assert by_idx[0]["role"] == "Prop", by_idx[0]
    assert by_idx[1]["role"] == "Environment" and by_idx[1]["environmentIndoor"] is False, by_idx[1]
    assert any(s["kind"] == "outdoor-open-ground" for s in by_idx[1]["signals"]), by_idx[1]["signals"]
    passed("Suite 3: prop classification (constant seeded keys 31-bone prop, ultra-thin slab prop, large flat ground control)")


# =====================================================================
# SUITE 4 — Declarative Morph Envelope (splice action: "envelope")
# =====================================================================
def make_envelope_actor_pmx() -> bytes:
    """Actor with 2 unique vertex morphs (f0 smile, f1 blink) + 2 unused duplicate morphs (f2, f3)."""
    verts, faces = box_geometry_uv(-1.0, 1.0, 0.0, 14.0, -0.8, 0.8, bone_idx=0)
    bones = [("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    morphs = [
        ("smile", "smile", 3, 1, [(4, 0.0, 0.12, 0.0), (5, 0.0, 0.12, 0.0)]),
        ("blink", "blink", 2, 1, [(6, 0.0, -0.08, 0.0), (7, 0.0, -0.08, 0.0)]),
        ("dup_m", "dup_m", 4, 1, [(0, 0.0, 0.05, 0.0)]),
        ("dup_m", "dup_m", 4, 1, [(1, 0.0, 0.05, 0.0)]),
    ]
    return build_pmx(
        name="EnvActor",
        english_name="EnvActor",
        vertices=verts,
        faces=faces,
        bones=bones,
        morphs=morphs,
    )


def suite_4_morph_envelope():
    d = out / "s4_envelope"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "env_actor.pmx").write_bytes(make_envelope_actor_pmx())

    pmm = d / "env.pmm"
    cli(
        "init-pmm",
        save_json(d / "r_env.json", dict(codepage=932, endFrame=40, actors=[dict(path="env_actor.pmx")])),
        pmm,
    )
    scope = save_json(
        d / "scope.json",
        dict(actor=0, start=0, end=41, tracks=["m0/b0", "m0/f0", "m0/f1", "camera"], locks=[]),
    )
    book0 = d / "env0.ydlp"
    cli("import", pmm, 932, scope, book0)
    fb0 = cli("feedback", "summary", book0)["data"]
    rev0 = fb0["revision"]
    sha0 = fb0["modelSha256"]

    def observe_morph_weights(book_path: Path, track: str, end_frame: int) -> dict[int, float]:
        obs = cli(
            "observe",
            book_path,
            save_json(
                d / f"obs_{book_path.stem}_{track.replace('/', '_')}.json",
                dict(actor=0, tracks=[track], start=0, end=end_frame, detail=True),
            ),
        )
        samples = next(t["samples"] for t in obs["traces"] if t["track"] == track)
        return {s["frame"]: float(s["pose"]["weight"]) for s in samples}

    # 4a: 4-point envelope (holdUntil=5 -> onset=10 -> peak=15 weight=0.85 -> release=22, omitting settle/settleWeight)
    req_4a = save_json(
        d / "env_4a.json",
        dict(
            revision=rev0,
            actor=0,
            modelSha256=sha0,
            sampleBudget=40000,
            operations=[
                dict(
                    track="m0/f0",
                    action="envelope",
                    holdUntil=5,
                    onset=10,
                    peak=15,
                    weight=0.85,
                    release=22,
                )
            ],
        ),
    )
    prev_4a = cli("splice-preview", book0, req_4a)
    book_4a = d / "env_4a.ydlp"
    cli("splice-apply", book0, req_4a, prev_4a["token"], book_4a)
    exp_4a = cli("export", book_4a, d / "env_4a.pmm")
    ks_4a = track_keys(exp_4a["timing"], "m0/f0")
    verify_linked_track(ks_4a)
    assert [k["frame"] for k in ks_4a] == [0, 5, 10, 15, 22], ks_4a
    w_4a = observe_morph_weights(book_4a, "m0/f0", 25)
    for f_zero in (0, 3, 5, 7, 10, 22, 24):
        close(w_4a[f_zero], 0.0, eps=1e-4)
    close(w_4a[15], 0.85, eps=1e-4)
    undo_4a = d / "env_4a_undo.ydlp"
    cli("undo", book_4a, prev_4a["token"], undo_4a)
    assert undo_4a.read_bytes() == book0.read_bytes()

    # 4b: 5-point envelope (settle + settleWeight) + plateau hold (settle omitting settleWeight)
    req_4b = save_json(
        d / "env_4b.json",
        dict(
            revision=rev0,
            actor=0,
            modelSha256=sha0,
            sampleBudget=40000,
            operations=[
                dict(
                    track="m0/f0",
                    action="envelope",
                    holdUntil=4,
                    onset=8,
                    peak=12,
                    weight=0.9,
                    settle=18,
                    settleWeight=0.5,
                    release=24,
                ),
                dict(
                    track="m0/f1",
                    action="envelope",
                    onset=6,
                    peak=10,
                    weight=0.75,
                    settle=16,
                    release=20,
                ),
            ],
        ),
    )
    prev_4b = cli("splice-preview", book0, req_4b)
    book_4b = d / "env_4b.ydlp"
    cli("splice-apply", book0, req_4b, prev_4b["token"], book_4b)
    exp_4b = cli("export", book_4b, d / "env_4b.pmm")
    ks_4b_f0 = track_keys(exp_4b["timing"], "m0/f0")
    ks_4b_f1 = track_keys(exp_4b["timing"], "m0/f1")
    verify_linked_track(ks_4b_f0)
    verify_linked_track(ks_4b_f1)
    assert [k["frame"] for k in ks_4b_f0] == [0, 4, 8, 12, 18, 24], ks_4b_f0
    assert {0, 6, 10, 16, 20}.issubset({k["frame"] for k in ks_4b_f1}), ks_4b_f1
    w_4b_f0 = observe_morph_weights(book_4b, "m0/f0", 26)
    for f, exp_w in ((0, 0.0), (4, 0.0), (8, 0.0), (12, 0.9), (18, 0.5), (24, 0.0), (25, 0.0)):
        close(w_4b_f0[f], exp_w, eps=1e-4)
    w_4b_f1 = observe_morph_weights(book_4b, "m0/f1", 24)
    for f, exp_w in ((0, 0.0), (5, 0.0), (6, 0.0), (10, 0.75), (13, 0.75), (16, 0.75), (20, 0.0)):
        close(w_4b_f1[f], exp_w, eps=1e-4)
    undo_4b = d / "env_4b_undo.ydlp"
    cli("undo", book_4b, prev_4b["token"], undo_4b)
    assert undo_4b.read_bytes() == book0.read_bytes()

    # 4c: Multi-envelope envelopes: [...] (2 chronological non-overlapping envelopes on m0/f0,
    #     second envelope also verifying optional releaseTo baseline weight = 0.1)
    req_4c = save_json(
        d / "env_4c.json",
        dict(
            revision=rev0,
            actor=0,
            modelSha256=sha0,
            sampleBudget=40000,
            operations=[
                dict(
                    track="m0/f0",
                    action="envelope",
                    envelopes=[
                        dict(holdUntil=2, onset=5, peak=9, weight=0.7, release=14),
                        dict(
                            holdUntil=18,
                            onset=20,
                            peak=25,
                            weight=1.0,
                            settle=29,
                            settleWeight=0.6,
                            release=35,
                            releaseTo=0.1,
                        ),
                    ],
                )
            ],
        ),
    )
    prev_4c = cli("splice-preview", book0, req_4c)
    book_4c = d / "env_4c.ydlp"
    cli("splice-apply", book0, req_4c, prev_4c["token"], book_4c)
    exp_4c = cli("export", book_4c, d / "env_4c.pmm")
    ks_4c = track_keys(exp_4c["timing"], "m0/f0")
    verify_linked_track(ks_4c)
    assert [k["frame"] for k in ks_4c] == [0, 2, 5, 9, 14, 18, 20, 25, 29, 35], ks_4c
    w_4c = observe_morph_weights(book_4c, "m0/f0", 38)
    for f, exp_w in (
        (0, 0.0), (2, 0.0), (5, 0.0), (9, 0.7), (14, 0.0),
        (18, 0.1), (20, 0.1), (25, 1.0), (29, 0.6), (35, 0.1),
    ):
        close(w_4c[f], exp_w, eps=1e-4)
    undo_4c = d / "env_4c_undo.ydlp"
    cli("undo", book_4c, prev_4c["token"], undo_4c)
    assert undo_4c.read_bytes() == book0.read_bytes()

    # 4d: Negatives
    def reject_envelope(tag: str, op: dict, book_target: Path = book0, rev_target: str = rev0, canaries=()):
        req = save_json(
            d / f"neg_env_{tag}.json",
            dict(revision=rev_target, actor=0, modelSha256=sha0, sampleBudget=40000, operations=[op]),
        )
        return cli("splice-preview", book_target, req, error="", canaries=canaries)

    # Overlapping envelopes
    reject_envelope(
        "overlap",
        dict(
            track="m0/f0",
            action="envelope",
            envelopes=[
                dict(onset=4, peak=8, weight=0.6, release=15),
                dict(holdUntil=15, onset=17, peak=21, weight=0.8, release=26),
            ],
        ),
    )
    # Non-monotonic frames: onset >= peak, settle >= release, holdUntil > onset
    reject_envelope("onset_ge_peak", dict(track="m0/f0", action="envelope", onset=12, peak=12, weight=0.8, release=20))
    reject_envelope(
        "settle_ge_release",
        dict(track="m0/f0", action="envelope", onset=5, peak=10, weight=0.8, settle=20, settleWeight=0.4, release=20),
    )
    reject_envelope(
        "hold_gt_onset",
        dict(track="m0/f0", action="envelope", holdUntil=11, onset=10, peak=15, weight=0.8, release=20),
    )
    # settleWeight without settle
    reject_envelope(
        "settle_weight_only",
        dict(track="m0/f0", action="envelope", onset=5, peak=10, weight=0.8, settleWeight=0.4, release=20),
    )
    # Wrong tracks: bone, camera, ambiguous morph
    reject_envelope("bone_track", dict(track="m0/b0", action="envelope", onset=5, peak=10, weight=0.8, release=20))
    reject_envelope("camera_track", dict(track="camera", action="envelope", onset=5, peak=10, weight=0.8, release=20))
    reject_envelope("ambig_morph", dict(track="m0/f2", action="envelope", onset=5, peak=10, weight=0.8, release=20))
    # Mixed envelopes + inline fields
    reject_envelope(
        "mixed_inline",
        dict(
            track="m0/f0",
            action="envelope",
            onset=5,
            peak=10,
            weight=0.8,
            release=15,
            envelopes=[dict(onset=20, peak=24, weight=0.7, release=30)],
        ),
    )
    # Lock boundary violation
    scope_locked = save_json(
        d / "scope_locked.json",
        dict(
            actor=0,
            start=0,
            end=41,
            tracks=["m0/b0", "m0/f0", "m0/f1"],
            locks=[dict(track="m0/f0", start=10, end=16)],
        ),
    )
    book_locked = d / "env_locked.ydlp"
    cli("import", pmm, 932, scope_locked, book_locked)
    rev_locked = cli("info", book_locked)["revision"]
    reject_envelope(
        "lock_violation",
        dict(track="m0/f0", action="envelope", holdUntil=5, onset=8, peak=12, weight=0.8, release=22),
        book_target=book_locked,
        rev_target=rev_locked,
    )
    # Unknown property on SpliceEnvelopeSpec with secret canary -> (allowed: ...) with zero canary echo
    env_canaries = (b"SecretEnvKeyM12", b"SecretOpKeyM12")
    err_env_prop = reject_envelope(
        "unknown_env_prop",
        dict(
            track="m0/f0",
            action="envelope",
            envelopes=[dict(onset=5, peak=10, weight=0.8, release=18, SecretEnvKeyM12=1)],
        ),
        canaries=env_canaries,
    )
    assert_unexpected_property_allowed(
        err_message(err_env_prop),
        expected_keys=("onset", "peak", "weight", "release"),
    )
    err_op_prop = reject_envelope(
        "unknown_op_prop",
        dict(track="m0/f0", action="envelope", onset=5, peak=10, weight=0.8, release=18, SecretOpKeyM12=1),
        canaries=env_canaries,
    )
    assert_unexpected_property_allowed(
        err_message(err_op_prop),
        expected_keys=("track", "action", "frame"),
    )
    passed("Suite 4: declarative morph envelope (4-pt, 5-pt, plateau, multi-envelope, export, undo & all negatives)")


# =====================================================================
# SUITE 5 — Atomic Transaction Pipeline (pipeline-preview & pipeline-apply)
#           + Zero-Leak JSON Audit
# =====================================================================
def make_pipeline_actor_pmx(name: str = "PipeHero") -> bytes:
    """Actor combining pure-FK arm (b0->b1->b2) and 2 facial vertex morphs (f0, f1) for pipeline + diagnostics."""
    v0, f0 = box_geometry_uv(-0.8, 0.8, 0.0, 12.0, -0.8, 0.8, bone_idx=0)
    b1 = len(v0)
    v1, f1r = box_geometry_uv(-0.3, 0.3, 6.0, 10.0, -0.3, 0.3, bone_idx=1)
    f1 = [(a + b1, b + b1, c + b1) for a, b, c in f1r]
    b2 = b1 + len(v1)
    v2, f2r = box_geometry_uv(-0.25, 0.25, 3.0, 6.0, -0.25, 0.25, bone_idx=2)
    f2 = [(a + b2, b + b2, c + b2) for a, b, c in f2r]
    verts = v0 + v1 + v2
    faces = f0 + f1 + f2
    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("upperArm", "upperArm", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
        ("elbow", "elbow", (0.0, 6.0, 0.0), 1, 0, 0x1A, b""),
    ]
    morphs = [
        ("smile", "smile", 3, 1, [(4, 0.0, 0.12, 0.0), (5, 0.0, 0.12, 0.0)]),
        ("blink", "blink", 2, 1, [(6, 0.0, -0.08, 0.0), (7, 0.0, -0.08, 0.0)]),
    ]
    return build_pmx(name=name, english_name=name, vertices=verts, faces=faces, bones=bones, morphs=morphs)


def suite_5_pipeline_and_zero_leak_audit():
    d = out / "s5_pipeline"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "pipe_hero.pmx").write_bytes(make_pipeline_actor_pmx("PipeHero"))

    pmm = d / "pipe.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_pipe.json",
            dict(
                codepage=932,
                endFrame=30,
                actors=[
                    dict(
                        path="pipe_hero.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (1, 2) for f in range(1, 11)],
                    )
                ],
                camera=dict(lookAt=[0.0, 8.0, 0.0], distance=-28.0, fov=35),
            ),
        ),
        pmm,
    )
    scope = save_json(
        d / "scope.json",
        dict(actor=0, start=0, end=31, tracks=["m0/b1", "m0/b2", "m0/f0", "m0/f1", "camera"], locks=[]),
    )
    book0 = d / "pipe0.ydlp"
    cli("import", pmm, 932, scope, book0)
    fb0 = cli("feedback", "summary", book0)["data"]
    rev0 = fb0["revision"]
    sha0 = fb0["modelSha256"]

    # 5a: Multi-step atomic pipeline (splice[envelope + declareCut], solve[contact + targetWorld])
    #     + 3 diagnostics (observe[morphSafety], camera, blend)
    def build_pipeline_payload(base_rev: str, model_sha: str) -> dict:
        return dict(
            revision=base_rev,
            modelSha256ByActor={"0": model_sha},
            steps=[
                dict(
                    kind="splice",
                    request=dict(
                        actor=0,
                        sampleBudget=40000,
                        operations=[
                            dict(
                                track="m0/f0",
                                action="envelope",
                                holdUntil=3,
                                onset=6,
                                peak=12,
                                weight=0.8,
                                settle=16,
                                settleWeight=0.5,
                                release=22,
                            ),
                            dict(
                                track="camera",
                                action="cut",
                                frame=14,
                                declareCut=True,
                                to=dict(lookAt=[0.0, 8.0, 0.0], distance=-22.0, fov=35, perspective=True),
                            ),
                        ],
                    ),
                ),
                dict(
                    kind="solve",
                    request=dict(
                        actor=0,
                        start=0,
                        end=5,
                        mode="contact",
                        goal=dict(
                            source="m0/b2",
                            point=[0.0, -3.0, 0.0],
                            axis=[0.0, -1.0, 0.0],
                            tolerance=0.05,
                            targetWorld=[2.5, 4.0, 0.0],
                        ),
                        joints=[
                            dict(track="m0/b2", pmxIndex=2, axis="Z", min=-90.0, max=90.0),
                            dict(track="m0/b1", pmxIndex=1, axis="Z", min=-90.0, max=90.0),
                        ],
                        iterations=48,
                        maxError=0.05,
                        maxStep=100.0,
                        maxAcceleration=200.0,
                    ),
                ),
            ],
            diagnostics=[
                dict(
                    kind="observe",
                    request=dict(
                        actor=0,
                        tracks=["m0/b2", "m0/f0"],
                        start=0,
                        end=25,
                        detail=True,
                        morphSafety=dict(),
                    ),
                ),
                dict(
                    kind="camera",
                    request=dict(
                        actor=0,
                        start=0,
                        end=20,
                        points=[dict(name="elbow", bone="m0/b2", local=[0.0, 0.0, 0.0])],
                    ),
                ),
                dict(
                    kind="blend",
                    request=dict(
                        actor=0,
                        modelSha256=model_sha,
                        start=10,
                        end=14,
                        weights=[
                            dict(track="m0/f0", pmxIndex=0, weight=0.8),
                            dict(track="m0/f1", pmxIndex=1, weight=0.5),
                        ],
                        maxVertices=10000,
                        maxPairs=10000,
                        faces=[0, 1, 2, 3],
                    ),
                ),
            ],
        )

    pipe_req = save_json(d / "pipeline.json", build_pipeline_payload(rev0, sha0))
    before_files = set(p.name for p in d.iterdir())
    prev_pipe = cli("pipeline-preview", book0, pipe_req)
    after_prev_files = set(p.name for p in d.iterdir())
    assert after_prev_files == before_files, ("pipeline-preview must write 0 files", after_prev_files - before_files)
    assert prev_pipe["ok"] is True, prev_pipe
    assert prev_pipe["baseRevision"] == rev0, prev_pipe
    assert prev_pipe["stepCount"] == 2 and len(prev_pipe["steps"]) == 2, prev_pipe
    assert prev_pipe["diagnosticCount"] == 3 and len(prev_pipe["diagnostics"]) == 3, prev_pipe
    pipe_token = prev_pipe["approvalToken"]
    assert isinstance(pipe_token, str) and len(pipe_token) == 64, prev_pipe

    book_pipe = d / "pipe_applied.ydlp"
    app_pipe = cli("pipeline-apply", book0, pipe_req, pipe_token, book_pipe)
    assert app_pipe["ok"] is True and app_pipe["stepCount"] == 2 and app_pipe["diagnosticCount"] == 3, app_pipe
    assert app_pipe["nextRevision"] == prev_pipe["nextRevision"], (app_pipe, prev_pipe)

    info_pipe = cli("info", book_pipe)
    assert info_pipe["revision"] == prev_pipe["nextRevision"], info_pipe
    assert 14 in (info_pipe["scope"].get("cuts") or []), info_pipe["scope"]

    # Export exact PMM 0002 & verify single-step atomic undo back to base revision
    exp_pipe = cli("export", book_pipe, d / "pipe_applied.pmm")
    assert [k["frame"] for k in track_keys(exp_pipe["timing"], "m0/f0")] == [0, 3, 6, 12, 16, 22]
    assert 14 in [k["frame"] for k in track_keys(exp_pipe["timing"], "camera")]
    assert 15 in [k["frame"] for k in track_keys(exp_pipe["timing"], "camera")]

    undo_pipe = d / "pipe_undone.ydlp"
    cli("undo", book_pipe, prev_pipe["nextRevision"], undo_pipe)
    assert undo_pipe.read_bytes() == book0.read_bytes()
    passed("Suite 5a: atomic multi-step pipeline-preview/apply (envelope + declareCut + solve + 3 diagnostics), export & 1-step undo")

    # 5b: Atomic rollback negative — step 0 succeeds, step 1 fails -> cites "pipeline step 1", 0 files written, book0 untouched
    book0_bytes = book0.read_bytes()
    bad_pipe_payload = build_pipeline_payload(rev0, sha0)
    bad_pipe_payload["steps"][1]["request"]["goal"]["targetWorld"] = [999.0, 999.0, 0.0]  # unreachable!
    bad_pipe_req = save_json(d / "pipeline_rollback.json", bad_pipe_payload)
    before_rb = set(p.name for p in d.iterdir())
    cli("pipeline-preview", book0, bad_pipe_req, error="pipeline step 1")
    blocked_rb = d / "pipe_rollback_blocked.ydlp"
    cli("pipeline-apply", book0, bad_pipe_req, pipe_token, blocked_rb, error="pipeline step 1")
    assert not blocked_rb.exists()
    assert set(p.name for p in d.iterdir()) == before_rb
    assert book0.read_bytes() == book0_bytes
    passed("Suite 5b: atomic rollback negative cites 'pipeline step 1', writes 0 files, leaves base .ydlp untouched")

    # 5c: Cross-token confusion negatives (pipeline token vs splice/solve/apply and vice versa)
    standalone_splice = save_json(
        d / "solo_splice.json",
        dict(
            revision=rev0,
            actor=0,
            modelSha256=sha0,
            sampleBudget=20000,
            operations=[dict(track="m0/f0", action="envelope", onset=6, peak=12, weight=0.8, release=22)],
        ),
    )
    tok_splice = cli("splice-preview", book0, standalone_splice)["token"]

    standalone_solve = save_json(
        d / "solo_solve.json",
        dict(
            revision=rev0,
            actor=0,
            start=0,
            end=5,
            mode="contact",
            goal=dict(source="m0/b2", point=[0.0, -3.0, 0.0], axis=[0.0, -1.0, 0.0], tolerance=0.05, targetWorld=[2.5, 4.0, 0.0]),
            joints=[
                dict(track="m0/b2", pmxIndex=2, axis="Z", min=-90.0, max=90.0),
                dict(track="m0/b1", pmxIndex=1, axis="Z", min=-90.0, max=90.0),
            ],
            iterations=48,
            maxError=0.05,
            maxStep=100.0,
            maxAcceleration=200.0,
        ),
    )
    tok_solve = cli("solve-preview", book0, standalone_solve)["token"]

    standalone_edit = save_json(d / "solo_edit.json", [dict(track="m0/b2", frame=2, action="hingeZ", values=[5.0])])
    tok_edit = cli("preview", book0, standalone_edit)["token"]

    # Pipeline token rejected by splice-apply, solve-apply, apply
    cli("splice-apply", book0, standalone_splice, pipe_token, d / "cross_sp.ydlp", error="")
    cli("solve-apply", book0, standalone_solve, pipe_token, d / "cross_sl.ydlp", error="")
    cli("apply", book0, standalone_edit, pipe_token, d / "cross_ed.ydlp", error="")
    # Standalone tokens rejected by pipeline-apply
    for tag, bad_tok in (("splice", tok_splice), ("solve", tok_solve), ("edit", tok_edit)):
        out_cross = d / f"cross_pipe_{tag}.ydlp"
        cli("pipeline-apply", book0, pipe_req, bad_tok, out_cross, error="")
        assert not out_cross.exists()
    assert not (d / "cross_sp.ydlp").exists() and not (d / "cross_sl.ydlp").exists() and not (d / "cross_ed.ydlp").exists()
    passed("Suite 5c: cross-token confusion strictly rejected in both directions")

    # 5d: --pmx-map + --report-v1 parity on pipeline-preview / pipeline-apply with zero canary/path leaks
    vault = d / "SecretVaultM12"
    vault.mkdir()
    (vault / "white.bmp").write_bytes(WHITE_BMP)
    ext_pmx = vault / "SecretModelFileM12.pmx"
    ext_pmx.write_bytes(make_pipeline_actor_pmx("PipeActor"))

    ext_dir = d / "ext_proj"
    ext_dir.mkdir()
    ext_pmm = ext_dir / "ext_pipe.pmm"
    ext_map = d / "SecretMapM12.json"
    cli(
        "init-pmm",
        save_json(
            d / "r_ext_pipe.json",
            dict(
                codepage=932,
                endFrame=30,
                actors=[
                    dict(
                        path=str(ext_pmx),
                        boneKeys=[dict(bone=b, frame=f) for b in (1, 2) for f in range(1, 11)],
                    )
                ],
                camera=dict(lookAt=[0.0, 8.0, 0.0], distance=-28.0, fov=35),
            ),
        ),
        ext_pmm,
        "--emit-pmx-map",
        ext_map,
    )
    path_canaries = (b"SecretVaultM12", b"SecretModelFileM12", b"SecretMapM12")
    ext_book0 = ext_dir / "ext_pipe0.ydlp"
    cli("--pmx-map", ext_map, "import", ext_pmm, 932, scope, ext_book0, canaries=path_canaries)
    ext_fb0 = cli("--pmx-map", ext_map, "feedback", "summary", ext_book0, canaries=path_canaries)["data"]
    ext_rev0 = ext_fb0["revision"]
    ext_sha0 = ext_fb0["modelSha256"]

    ext_pipe_req = save_json(ext_dir / "ext_pipeline.json", build_pipeline_payload(ext_rev0, ext_sha0))
    ext_prev = cli("--pmx-map", ext_map, "pipeline-preview", ext_book0, ext_pipe_req, canaries=path_canaries)
    ext_prev_v1 = report_cli(
        "--pmx-map",
        ext_map,
        "pipeline-preview",
        ext_book0,
        ext_pipe_req,
        command="pipeline-preview",
        canaries=path_canaries,
    )
    assert ext_prev_v1["approvalToken"] == ext_prev["approvalToken"], (ext_prev_v1, ext_prev)
    assert ext_prev_v1["nextRevision"] == ext_prev["nextRevision"], (ext_prev_v1, ext_prev)
    assert ext_prev_v1["stepCount"] == 2 and ext_prev_v1["diagnosticCount"] == 3, ext_prev_v1

    ext_book_norm = ext_dir / "ext_applied_norm.ydlp"
    ext_book_v1 = ext_dir / "ext_applied_v1.ydlp"
    cli("--pmx-map", ext_map, "pipeline-apply", ext_book0, ext_pipe_req, ext_prev["approvalToken"], ext_book_norm, canaries=path_canaries)
    ext_app_v1 = report_cli(
        "--pmx-map",
        ext_map,
        "pipeline-apply",
        ext_book0,
        ext_pipe_req,
        ext_prev["approvalToken"],
        ext_book_v1,
        command="pipeline-apply",
        canaries=path_canaries,
    )
    assert ext_app_v1["nextRevision"] == ext_prev["nextRevision"], ext_app_v1
    assert ext_book_norm.read_bytes() == ext_book_v1.read_bytes()
    passed("Suite 5d: --pmx-map + --report-v1 parity on pipeline-preview/apply with zero canary/path leaks")

    # 5e: Zero-leak "(allowed: ...)" JSON audit across pipeline, splice envelope, --pmx-map manifest, and scope.json locks[0]
    json_canaries = (
        *path_canaries,
        b"CanaryPipeRootM12",
        b"CanaryPipeStepM12",
        b"CanaryPipeDiagM12",
        b"CanaryEnvItemM12",
        b"CanaryMapRootM12",
        b"CanaryMapEntryM12",
        b"CanaryScopeLockM12",
    )

    # PipelineRequest root, steps[0], diagnostics[0] (external --pmx-map)
    p_root_bad = save_json(ext_dir / "p_bad_root.json", dict(build_pipeline_payload(ext_rev0, ext_sha0), CanaryPipeRootM12=1))
    e_pr = cli("--pmx-map", ext_map, "pipeline-preview", ext_book0, p_root_bad, error="unexpected property", canaries=json_canaries)
    assert_unexpected_property_allowed(err_message(e_pr), expected_keys=("revision", "steps", "diagnostics"))

    p_step_bad_data = build_pipeline_payload(ext_rev0, ext_sha0)
    p_step_bad_data["steps"][0]["CanaryPipeStepM12"] = 1
    p_step_bad = save_json(ext_dir / "p_bad_step.json", p_step_bad_data)
    e_ps = cli("--pmx-map", ext_map, "pipeline-preview", ext_book0, p_step_bad, error="unexpected property", canaries=json_canaries)
    assert_unexpected_property_allowed(err_message(e_ps), expected_keys=("kind", "request"))

    p_diag_bad_data = build_pipeline_payload(ext_rev0, ext_sha0)
    p_diag_bad_data["diagnostics"][0]["CanaryPipeDiagM12"] = 1
    p_diag_bad = save_json(ext_dir / "p_bad_diag.json", p_diag_bad_data)
    e_pd = cli("--pmx-map", ext_map, "pipeline-preview", ext_book0, p_diag_bad, error="unexpected property", canaries=json_canaries)
    assert_unexpected_property_allowed(err_message(e_pd), expected_keys=("kind", "request"))

    # Splice envelope nested item under --pmx-map
    sp_env_bad = save_json(
        ext_dir / "sp_env_bad.json",
        dict(
            revision=ext_rev0,
            actor=0,
            modelSha256=ext_sha0,
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/f0",
                    action="envelope",
                    envelopes=[dict(onset=5, peak=10, weight=0.8, release=18, CanaryEnvItemM12=1)],
                )
            ],
        ),
    )
    e_se = cli("--pmx-map", ext_map, "splice-preview", ext_book0, sp_env_bad, error="unexpected property", canaries=json_canaries)
    assert_unexpected_property_allowed(err_message(e_se), expected_keys=("onset", "peak", "weight", "release"))

    # --pmx-map manifest root (PmxMapManifest) & entry (PmxMapEntry)
    orig_map_data = json.loads(ext_map.read_text(encoding="utf-8"))
    bad_map_root = save_json(d / "bad_map_root.json", dict(orig_map_data, CanaryMapRootM12=1))
    e_mr = cli("--pmx-map", bad_map_root, "info", ext_book0, error="unexpected property", canaries=json_canaries)
    assert_unexpected_property_allowed(err_message(e_mr), expected_keys=("actors",))

    bad_map_entry_data = dict(actors=[dict(orig_map_data["actors"][0], CanaryMapEntryM12=1)])
    bad_map_entry = save_json(d / "bad_map_entry.json", bad_map_entry_data)
    e_me = cli("--pmx-map", bad_map_entry, "info", ext_book0, error="unexpected property", canaries=json_canaries)
    assert_unexpected_property_allowed(err_message(e_me), expected_keys=("actor", "record", "file"))

    # scope.json nested Guard object locks[0] (standalone & --pmx-map)
    bad_scope_lock = save_json(
        ext_dir / "bad_scope_lock.json",
        dict(
            actor=0,
            start=0,
            end=31,
            tracks=["m0/b1"],
            locks=[dict(track="m0/b1", start=0, end=5, CanaryScopeLockM12=1)],
        ),
    )
    e_sl_local = cli("import", pmm, 932, bad_scope_lock, d / "blocked_lock_local.ydlp", error="unexpected property", canaries=json_canaries)
    assert_unexpected_property_allowed(
        err_message(e_sl_local),
        expected_keys=("track", "start", "end", "pin"),
        expected_path="$.locks[0]",
    )
    assert not (d / "blocked_lock_local.ydlp").exists()

    e_sl_ext = cli(
        "--pmx-map",
        ext_map,
        "import",
        ext_pmm,
        932,
        bad_scope_lock,
        ext_dir / "blocked_lock_ext.ydlp",
        error="unexpected property",
        canaries=json_canaries,
    )
    assert_unexpected_property_allowed(
        err_message(e_sl_ext),
        expected_keys=("track", "start", "end", "pin"),
        expected_path="$.locks[0]",
    )
    assert not (ext_dir / "blocked_lock_ext.ydlp").exists()
    passed("Suite 5e: zero-leak '(allowed: ...)' JSON audit across pipeline, splice envelope, --pmx-map & scope.json locks[0]")


suite_1_solver_upgrades()
suite_2_skybox_safe_indoor_lighting()
suite_3_prop_classification()
suite_4_morph_envelope()
suite_5_pipeline_and_zero_leak_audit()
print(f"ALL M12 SUITES PASSED (renderer={RENDERER_MODE})", flush=True)
