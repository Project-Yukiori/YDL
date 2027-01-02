"""End-to-end verification of Milestone M12.1 polish upgrades (Suites 1..3).

100% self-authored synthetic PMX 2.0 & PMM 0002 fixtures ONLY (zero external or private assets).
Fast, 100% CPU-safe execution with zero skips:

1. Suite 1 — Zero-Leak "(allowed: ...)" JSON Diagnostics:
   - 1a: Unknown root key in scope.json fails in local import, external --pmx import, and external
         --pmx-map import with exact
         "unknown scope property (allowed: actor, actors, start, end, tracks, locks, cuts, accessories, outsideParentSlots)"
         and ZERO canary key / path / manifest echo.
   - 1b: Unknown curve key in SpliceCurvesConverter fails in local (bone & camera) and external
         --pmx-map splice-preview with exact
         "unknown curve property (allowed: x, y, z, rotation, distance, fov)"
         and ZERO canary key / path / manifest echo.
   - 1c: Unknown curve channel in init-pmm boneKeys[].curves and camera.keys[].curves fails with
         "(allowed: ...)" and ZERO canary key echo.

2. Suite 2 — pipeline-preview Pass 0 Upfront Static Validation + solve Summary Passthrough:
   - 2a: Pass 0 upfront static validation:
         - Control: Step 0 valid-DTO solve with unreachable targetWorld fails at runtime with
           "pipeline step 0 (solve) failed".
         - Pass 0 fast-fail: same Step 0 + trailing diagnostics[0] (camera missing required "points",
           camera with unknown canary key in both local & --pmx-map, or observe missing required "tracks")
           fails BEFORE Step 0 executes with "pipeline diagnostic 0 (<kind>) failed: ..." and zero canary echo!
         - Valid Step 0 splice + bad diagnostics[0] (camera missing "points") fails on Pass 0 in both
           pipeline-preview and pipeline-apply and writes 0 files.
   - 2b: solve summary passthrough (contact + targetWorld):
         pipeline-preview & pipeline-apply (and --report-v1 parity) surface peakError and maxError
         directly inside steps[i] (omitting snappedTargetPoint), export cleanly, and undo atomically.
   - 2c: solve summary passthrough (contact + targetBone + snapToSurface: true):
         pipeline-preview & pipeline-apply (and --report-v1 + --pmx-map parity) surface peakError,
         maxError, and snappedTargetPoint directly inside steps[i], export cleanly, and undo atomically.

3. Suite 3 — splice -> solve Boundary Projection & Asymmetric rampInFrames / rampOutFrames:
   - 3a: Multi-axis solve ([Y, X] 2-axis and [Z, X, Y] 3-axis) after splice writes rotationDeg (XYZ)
         transition keys on boundary/guard frames:
         - Default (allowMultiAxisNeighbors omitted and explicit false) on 2-axis [Y, X] solve with
           off-plane rotationDeg boundary key rejects with
           "requires normalized multi-axis FK keys (pass allowMultiAxisNeighbors: true to project boundary keys)".
         - With allowMultiAxisNeighbors: true, both 2-axis [Y, X] and 3-axis [Z, X, Y] succeed cleanly
           (solve-preview + solve-apply + export + undo) and preserve exact boundary guard poses!
   - 3b: Symmetric & Asymmetric rampInFrames / rampOutFrames:
         Starting from a 0 deg rest pose needing a large ~70 deg arm reach with strict
         maxStep: 15.0, maxAcceleration: 15.0:
         - Without ramp (0/0 and omitted): fails "FK range or continuity budget".
         - Symmetric rampInFrames: 10, rampOutFrames: 10 on [0, 26): succeeds cleanly
           (solve-preview + solve-apply + export + undo) with maxStep <= 15.0, maxAcceleration <= 15.0,
           core frames [11..14] hitting MeetsGoal, and ramp frames smoothly interpolating.
         - Asymmetric rampInFrames: 10, rampOutFrames: 0 on [0, 16) (end guard & outer hold frames
           pre-posed at target hold pose): succeeds cleanly (solve-preview + solve-apply + export + undo)
           with maxStep <= 15.0, maxAcceleration <= 15.0, core frames [11..14] hitting MeetsGoal, and
           end guard preserved.
         - Negatives: rampInFrames: -1, rampOutFrames: -1, and rampInFrames + rampOutFrames >= end - start - 2
           (exact equality and overflow) strictly reject ("invalid ramp frames" / "invalid solve window"),
           and a Protect regression during a ramp frame (verified clear at rest 0 deg and core 70 deg!)
           STILL rejects with "protected point regression".
"""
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


def parse_args(argv: list[str]) -> tuple[Path, Path]:
    if len(argv) < 3:
        raise SystemExit(
            "usage: python -B sample/m12_1_polish.py <Ydl.Pmm.dll> <new_out_dir>"
        )
    return Path(argv[1]).resolve(), Path(argv[2]).resolve()


dll, out = parse_args(sys.argv)
assert dll.is_file(), f"Ydl.Pmm.dll not found: {dll}"
out.mkdir(parents=True, exist_ok=False)

WHITE_BMP = bitmap((255, 255, 255))

EXACT_SCOPE_ALLOWED = (
    "unknown scope property (allowed: actor, actors, start, end, tracks, locks, cuts, accessories, outsideParentSlots)"
)
EXACT_SPLICE_CURVE_ALLOWED = (
    "unknown curve property (allowed: x, y, z, rotation, distance, fov)"
)
EXACT_MULTI_AXIS_BOUNDARY_ERR = (
    "requires normalized multi-axis FK keys (pass allowMultiAxisNeighbors: true to project boundary keys)"
)


# =====================================================================
# Shared helpers: CLI, --report-v1, JSON/leak checks & synthetic PMX 2.0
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


def assert_allowed_keys(msg: str, expected_keys: tuple[str, ...]):
    assert "(allowed: " in msg, msg
    tail = msg.split("(allowed: ", 1)[1]
    assert ")" in tail, msg
    allowed_part = tail.split(")", 1)[0]
    tokens = {t.strip() for t in allowed_part.split(",") if t.strip()}
    for k in expected_keys:
        assert k in tokens, (k, tokens, msg)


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


def build_pmx(
    *,
    name: str,
    english_name: str = "",
    vertices: list[tuple[float, float, float, float, float, float, float, float, int]],
    faces: list[tuple[int, int, int]],
    textures: tuple[str, ...] = ("white.bmp",),
    bones: list[tuple[str, str, tuple[float, float, float], int, int, int, bytes]],
    morphs: list[tuple[str, str, int, int, list]] = (),
) -> bytes:
    """Build a valid PMX 2.0 binary (UTF-8, uint16 vertIdx, int8 tex/mat/bone/rb, int16 morphIdx)."""
    assert len(vertices) < 65535 and len(bones) < 127 and len(morphs) < 32767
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

    # Display frames = 0, Rigid bodies = 0, Joints = 0
    data += integer(0) * 3
    return bytes(data)


def make_arm_with_morph_pmx(name: str = "ArmHero") -> bytes:
    """3-bone pure FK arm (b0 root, b1 upperArm @(0,10,0), b2 elbow @(0,6,0)) + 1 vertex morph (f0)."""
    v0, f0 = box_geometry_uv(-0.6, 0.6, 0.0, 10.5, -0.6, 0.6, bone_idx=0)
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
    morphs = [
        ("smile", "smile", 3, 1, [(4, 0.0, 0.12, 0.0), (5, 0.0, 0.12, 0.0)]),
        ("blink", "blink", 2, 1, [(6, 0.0, -0.08, 0.0), (7, 0.0, -0.08, 0.0)]),
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=v0 + v1 + v2,
        faces=f0 + f1 + f2,
        bones=bones,
        morphs=morphs,
    )


def make_single_joint_arm_pmx(name: str = "RampArm") -> bytes:
    """2-bone pure FK arm: b0 root (0,0,0), b1 upperArm (0,10,0), hand tip local [0,-5,0] -> rest world (0,5,0)."""
    v0, f0 = box_geometry_uv(-0.5, 0.5, 0.0, 10.5, -0.5, 0.5, bone_idx=0)
    b1 = len(v0)
    v1, f1r = box_geometry_uv(-0.25, 0.25, 5.0, 10.0, -0.25, 0.25, bone_idx=1)
    f1 = [(a + b1, b + b1, c + b1) for a, b, c in f1r]
    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("upperArm", "upperArm", (0.0, 10.0, 0.0), 0, 0, 0x1A, b""),
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=v0 + v1,
        faces=f0 + f1,
        bones=bones,
    )


def make_head_gaze_pmx(name: str = "GazeHero") -> bytes:
    """2-bone pure FK head rig: b0 root (0,0,0), b1 head (0,14,0)."""
    v0, f0 = box_geometry_uv(-0.8, 0.8, 0.0, 13.0, -0.6, 0.6, bone_idx=0)
    b1 = len(v0)
    v1, f1r = box_geometry_uv(-0.7, 0.7, 13.0, 15.5, -0.7, 0.7, bone_idx=1)
    f1 = [(a + b1, b + b1, c + b1) for a, b, c in f1r]
    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("head", "head", (0.0, 14.0, 0.0), 0, 0, 0x1A, b""),
    ]
    return build_pmx(
        name=name,
        english_name=name,
        vertices=v0 + v1,
        faces=f0 + f1,
        bones=bones,
    )


def make_box_actor_pmx(
    name: str,
    xmin: float,
    xmax: float,
    ymin: float,
    ymax: float,
    zmin: float,
    zmax: float,
) -> bytes:
    """Single-bone closed convex box actor for contact/snapToSurface/Protect tests."""
    verts, faces = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=0)
    bones = [("box_root", "box_root", (0.0, 0.0, 0.0), -1, 0, 0x1E, b"")]
    return build_pmx(name=name, english_name=name, vertices=verts, faces=faces, bones=bones)


def observe_track_poses(
    book_path: Path,
    work_dir: Path,
    tag: str,
    track: str,
    start: int,
    end: int,
) -> dict[int, dict]:
    obs = cli(
        "observe",
        book_path,
        save_json(
            work_dir / f"obs_{tag}.json",
            dict(actor=0, tracks=[track], start=start, end=end, detail=True),
        ),
    )
    samples = next(t["samples"] for t in obs["traces"] if t["track"] == track)
    return {s["frame"]: s["pose"] for s in samples}


def assert_poses_equal(pose_a: dict, pose_b: dict, eps: float = 1e-5):
    def walk(x, y):
        if isinstance(x, dict):
            assert isinstance(y, dict) and set(x.keys()) == set(y.keys()), (x, y)
            for k in x:
                walk(x[k], y[k])
        elif isinstance(x, list):
            assert isinstance(y, list) and len(x) == len(y), (x, y)
            for xi, yi in zip(x, y, strict=True):
                walk(xi, yi)
        elif isinstance(x, (int, float)) and not isinstance(x, bool):
            assert isinstance(y, (int, float)) and not isinstance(y, bool), (x, y)
            close(float(x), float(y), eps=eps)
        else:
            assert x == y, (x, y)

    walk(pose_a, pose_b)


# =====================================================================
# SUITE 1 — Zero-Leak "(allowed: ...)" JSON Diagnostics
# =====================================================================
def suite_1_zero_leak_allowed():
    d = out / "s1_allowed"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "hero.pmx").write_bytes(make_arm_with_morph_pmx("S1Hero"))

    # Local project
    pmm = d / "local.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_local.json",
            dict(
                codepage=932,
                endFrame=20,
                actors=[
                    dict(
                        path="hero.pmx",
                        boneKeys=[
                            dict(bone=1, frame=5, rotationDeg=[0.0, 0.0, 10.0], curves=dict(rotation=[20, 20, 107, 107])),
                        ],
                    )
                ],
                camera=dict(
                    lookAt=[0.0, 8.0, 0.0],
                    distance=-28.0,
                    fov=35,
                    keys=[
                        dict(frame=10, lookAt=[0.0, 8.0, 0.0], distance=-24.0, fov=35, curves=dict(distance=[20, 20, 107, 107])),
                    ],
                ),
            ),
        ),
        pmm,
    )
    good_scope = save_json(
        d / "good_scope.json",
        dict(actor=0, start=0, end=21, tracks=["m0/b1", "m0/b2", "m0/f0", "camera"], locks=[]),
    )
    book0 = d / "local0.ydlp"
    cli("import", pmm, 932, good_scope, book0)
    fb0 = cli("feedback", "summary", book0)["data"]
    rev0 = fb0["revision"]
    sha0 = fb0["modelSha256"]

    # External vault & --pmx / --pmx-map project
    vault = d / "SecretVaultM121"
    vault.mkdir()
    (vault / "white.bmp").write_bytes(WHITE_BMP)
    ext_pmx = vault / "SecretRigFileM121.pmx"
    ext_pmx.write_bytes(make_arm_with_morph_pmx("S1ExtHero"))

    ext_dir = d / "ext_proj"
    ext_dir.mkdir()
    ext_pmm = ext_dir / "ext.pmm"
    ext_map = d / "SecretManifestM121.json"
    init_ext = cli(
        "init-pmm",
        save_json(
            d / "r_ext.json",
            dict(codepage=932, endFrame=20, actors=[dict(path=str(ext_pmx))]),
        ),
        ext_pmm,
        "--emit-pmx-map",
        ext_map,
    )
    ext_record = init_ext["actors"][0]["record"]
    path_canaries = (b"SecretVaultM121", b"SecretRigFileM121", b"SecretManifestM121")

    ext_book0 = ext_dir / "ext0.ydlp"
    cli("--pmx-map", ext_map, "import", ext_pmm, 932, good_scope, ext_book0, canaries=path_canaries)
    ext_fb0 = cli("--pmx-map", ext_map, "feedback", "summary", ext_book0, canaries=path_canaries)["data"]
    ext_rev0 = ext_fb0["revision"]
    ext_sha0 = ext_fb0["modelSha256"]

    # 1a: scope.json unknown root key in local import, --pmx import, and --pmx-map import
    scope_canary = b"SecretScopeRootCanaryM121"
    bad_scope = save_json(
        d / "bad_scope_root.json",
        dict(
            actor=0,
            start=0,
            end=21,
            tracks=["m0/b1"],
            locks=[],
            SecretScopeRootCanaryM121=True,
        ),
    )

    blocked_local = d / "blocked_scope_local.ydlp"
    cli(
        "import",
        pmm,
        932,
        bad_scope,
        blocked_local,
        error=EXACT_SCOPE_ALLOWED,
        canaries=(scope_canary,),
    )
    assert not blocked_local.exists()

    blocked_pmx = ext_dir / "blocked_scope_pmx.ydlp"
    cli(
        "--pmx",
        0,
        ext_record,
        ext_pmx,
        "import",
        ext_pmm,
        932,
        bad_scope,
        blocked_pmx,
        error=EXACT_SCOPE_ALLOWED,
        canaries=(scope_canary, *path_canaries),
    )
    assert not blocked_pmx.exists()

    blocked_map = ext_dir / "blocked_scope_map.ydlp"
    cli(
        "--pmx-map",
        ext_map,
        "import",
        ext_pmm,
        932,
        bad_scope,
        blocked_map,
        error=EXACT_SCOPE_ALLOWED,
        canaries=(scope_canary, *path_canaries),
    )
    assert not blocked_map.exists()
    passed("Suite 1a: scope.json unknown root key zero-leak (allowed: ...) in local, --pmx & --pmx-map import")

    # 1b: SpliceCurvesConverter unknown curve key in local (bone & camera) & external --pmx-map
    curve_canary = b"SecretSpliceCurveCanaryM121"
    bad_bone_curve_local = save_json(
        d / "bad_splice_bone_curve.json",
        dict(
            revision=rev0,
            actor=0,
            modelSha256=sha0,
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    frame=8,
                    rotationDeg=[0.0, 0.0, 12.0],
                    curves=dict(SecretSpliceCurveCanaryM121=[20, 20, 107, 107]),
                )
            ],
        ),
    )
    cli(
        "splice-preview",
        book0,
        bad_bone_curve_local,
        error=EXACT_SPLICE_CURVE_ALLOWED,
        canaries=(curve_canary,),
    )

    bad_cam_curve_local = save_json(
        d / "bad_splice_cam_curve.json",
        dict(
            revision=rev0,
            sampleBudget=20000,
            operations=[
                dict(
                    track="camera",
                    action="upsert",
                    frame=8,
                    distance=-24.0,
                    curves=dict(SecretSpliceCurveCanaryM121=[20, 20, 107, 107]),
                )
            ],
        ),
    )
    cli(
        "splice-preview",
        book0,
        bad_cam_curve_local,
        error=EXACT_SPLICE_CURVE_ALLOWED,
        canaries=(curve_canary,),
    )

    bad_bone_curve_ext = save_json(
        ext_dir / "bad_splice_bone_curve_ext.json",
        dict(
            revision=ext_rev0,
            actor=0,
            modelSha256=ext_sha0,
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    frame=8,
                    rotationDeg=[0.0, 0.0, 12.0],
                    curves=dict(SecretSpliceCurveCanaryM121=[20, 20, 107, 107]),
                )
            ],
        ),
    )
    cli(
        "--pmx-map",
        ext_map,
        "splice-preview",
        ext_book0,
        bad_bone_curve_ext,
        error=EXACT_SPLICE_CURVE_ALLOWED,
        canaries=(curve_canary, *path_canaries),
    )
    passed("Suite 1b: SpliceCurvesConverter unknown curve key zero-leak (allowed: ...) in local & --pmx-map")

    # 1c: init-pmm bone & camera curves unknown curve channel
    init_bone_canary = b"SecretInitBoneCurveCanaryM121"
    bad_init_bone_pmm = d / "blocked_init_bone_curve.pmm"
    err_ib = cli(
        "init-pmm",
        save_json(
            d / "r_bad_bone_curve.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[
                    dict(
                        path="hero.pmx",
                        boneKeys=[
                            dict(
                                bone=1,
                                frame=4,
                                rotationDeg=[0.0, 0.0, 10.0],
                                curves=dict(SecretInitBoneCurveCanaryM121=[20, 20, 107, 107]),
                            )
                        ],
                    )
                ],
            ),
        ),
        bad_init_bone_pmm,
        error="(allowed: ",
        canaries=(init_bone_canary,),
    )
    assert_allowed_keys(err_message(err_ib), ("x", "y", "z", "rotation"))
    assert not bad_init_bone_pmm.exists()

    init_cam_canary = b"SecretInitCamCurveCanaryM121"
    bad_init_cam_pmm = d / "blocked_init_cam_curve.pmm"
    err_ic = cli(
        "init-pmm",
        save_json(
            d / "r_bad_cam_curve.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[dict(path="hero.pmx")],
                camera=dict(
                    lookAt=[0.0, 8.0, 0.0],
                    distance=-28.0,
                    fov=35,
                    keys=[
                        dict(
                            frame=5,
                            lookAt=[0.0, 8.0, 0.0],
                            distance=-24.0,
                            fov=35,
                            curves=dict(SecretInitCamCurveCanaryM121=[20, 20, 107, 107]),
                        )
                    ],
                ),
            ),
        ),
        bad_init_cam_pmm,
        error="(allowed: ",
        canaries=(init_cam_canary,),
    )
    assert_allowed_keys(err_message(err_ic), ("x", "y", "z", "rotation", "distance", "fov"))
    assert not bad_init_cam_pmm.exists()
    passed("Suite 1c: init-pmm bone & camera curve unknown channel zero-leak (allowed: ...)")


# =====================================================================
# SUITE 2 — pipeline-preview Pass 0 Upfront Static Validation
#           + solve Summary Passthrough
# =====================================================================
def suite_2_pipeline_pass0_and_solve_summary():
    d = out / "s2_pipeline"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "hero.pmx").write_bytes(make_arm_with_morph_pmx("S2Hero"))
    (d / "target_box.pmx").write_bytes(make_box_actor_pmx("S2Box", 1.8, 3.0, 2.5, 5.5, -0.8, 0.8))

    pmm = d / "pipe2.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_pipe2.json",
            dict(
                codepage=932,
                endFrame=25,
                actors=[
                    dict(
                        path="hero.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (1, 2) for f in range(1, 10)],
                    ),
                    dict(path="target_box.pmx"),
                ],
                camera=dict(lookAt=[0.0, 7.0, 0.0], distance=-28.0, fov=35),
            ),
        ),
        pmm,
    )
    scope = save_json(
        d / "scope.json",
        dict(actor=0, start=0, end=26, tracks=["m0/b1", "m0/b2", "m0/f0", "m0/f1", "camera"], locks=[]),
    )
    book0 = d / "pipe2_0.ydlp"
    cli("import", pmm, 932, scope, book0)
    fb0 = cli("feedback", "summary", book0)["data"]
    rev0 = fb0["revision"]
    sha0 = fb0["modelSha256"]

    # External --pmx-map twin for Pass 0 + snapToSurface parity
    vault = d / "SecretPipeVaultM121"
    vault.mkdir()
    (vault / "white.bmp").write_bytes(WHITE_BMP)
    ext_hero = vault / "SecretPipeHeroM121.pmx"
    ext_box = vault / "SecretPipeBoxM121.pmx"
    ext_hero.write_bytes(make_arm_with_morph_pmx("S2ExtHero"))
    ext_box.write_bytes(make_box_actor_pmx("S2ExtBox", 1.8, 3.0, 2.5, 5.5, -0.8, 0.8))

    ext_dir = d / "ext_pipe"
    ext_dir.mkdir()
    ext_pmm = ext_dir / "ext_pipe2.pmm"
    ext_map = d / "SecretPipeMapM121.json"
    cli(
        "init-pmm",
        save_json(
            d / "r_ext_pipe2.json",
            dict(
                codepage=932,
                endFrame=25,
                actors=[
                    dict(
                        path=str(ext_hero),
                        boneKeys=[dict(bone=b, frame=f) for b in (1, 2) for f in range(1, 10)],
                    ),
                    dict(path=str(ext_box)),
                ],
                camera=dict(lookAt=[0.0, 7.0, 0.0], distance=-28.0, fov=35),
            ),
        ),
        ext_pmm,
        "--emit-pmx-map",
        ext_map,
    )
    ext_canaries = (b"SecretPipeVaultM121", b"SecretPipeHeroM121", b"SecretPipeBoxM121", b"SecretPipeMapM121")
    ext_book0 = ext_dir / "ext_pipe2_0.ydlp"
    cli("--pmx-map", ext_map, "import", ext_pmm, 932, scope, ext_book0, canaries=ext_canaries)
    ext_fb0 = cli("--pmx-map", ext_map, "feedback", "summary", ext_book0, canaries=ext_canaries)["data"]
    ext_rev0 = ext_fb0["revision"]
    ext_sha0 = ext_fb0["modelSha256"]

    def unreachable_solve_step() -> dict:
        return dict(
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
                    targetWorld=[999.0, 999.0, 0.0],
                ),
                joints=[
                    dict(track="m0/b2", pmxIndex=2, axis="Z", min=-90.0, max=90.0),
                    dict(track="m0/b1", pmxIndex=1, axis="Z", min=-90.0, max=90.0),
                ],
                iterations=24,
                maxError=0.05,
                maxStep=100.0,
                maxAcceleration=200.0,
            ),
        )

    def valid_splice_step() -> dict:
        return dict(
            kind="splice",
            request=dict(
                actor=0,
                sampleBudget=20000,
                operations=[
                    dict(
                        track="m0/f0",
                        action="envelope",
                        holdUntil=2,
                        onset=5,
                        peak=10,
                        weight=0.8,
                        release=18,
                    )
                ],
            ),
        )

    # 2a-Control: Step 0 unreachable solve ALONE fails at runtime with "pipeline step 0 (solve) failed"
    ctrl_req = save_json(
        d / "p2a_ctrl.json",
        dict(revision=rev0, modelSha256ByActor={"0": sha0}, steps=[unreachable_solve_step()]),
    )
    cli("pipeline-preview", book0, ctrl_req, error="pipeline step 0 (solve) failed")

    # 2a-1: Same runtime-failing Step 0 + trailing diagnostics[0] (camera missing required "points")
    #       MUST fail FAST on Pass 0 BEFORE Step 0 executes!
    p0_missing_pts = save_json(
        d / "p2a_cam_missing_points.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[unreachable_solve_step()],
            diagnostics=[
                dict(kind="camera", request=dict(actor=0, start=0, end=10)),
            ],
        ),
    )
    before_p0 = set(p.name for p in d.iterdir())
    err_pts = cli("pipeline-preview", book0, p0_missing_pts, error="pipeline diagnostic 0 (camera) failed:")
    assert "pipeline step 0" not in err_message(err_pts), err_pts
    assert set(p.name for p in d.iterdir()) == before_p0

    # 2a-2: Same Step 0 + trailing diagnostics[0] (camera with unknown canary key) in local & --pmx-map
    cam_canary = b"SecretPipeCamCanaryM121"
    p0_cam_canary = save_json(
        d / "p2a_cam_canary.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[unreachable_solve_step()],
            diagnostics=[
                dict(
                    kind="camera",
                    request=dict(
                        actor=0,
                        start=0,
                        end=10,
                        points=[dict(name="elbow", bone="m0/b2", local=[0.0, 0.0, 0.0])],
                        SecretPipeCamCanaryM121=1,
                    ),
                ),
            ],
        ),
    )
    err_cam_can = cli(
        "pipeline-preview",
        book0,
        p0_cam_canary,
        error="pipeline diagnostic 0 (camera) failed:",
        canaries=(cam_canary,),
    )
    assert "pipeline step 0" not in err_message(err_cam_can), err_cam_can

    p0_cam_canary_ext = save_json(
        ext_dir / "p2a_cam_canary_ext.json",
        dict(
            revision=ext_rev0,
            modelSha256ByActor={"0": ext_sha0},
            steps=[unreachable_solve_step()],
            diagnostics=[
                dict(
                    kind="camera",
                    request=dict(
                        actor=0,
                        start=0,
                        end=10,
                        points=[dict(name="elbow", bone="m0/b2", local=[0.0, 0.0, 0.0])],
                        SecretPipeCamCanaryM121=1,
                    ),
                ),
            ],
        ),
    )
    err_cam_can_ext = cli(
        "--pmx-map",
        ext_map,
        "pipeline-preview",
        ext_book0,
        p0_cam_canary_ext,
        error="pipeline diagnostic 0 (camera) failed:",
        canaries=(cam_canary, *ext_canaries),
    )
    assert "pipeline step 0" not in err_message(err_cam_can_ext), err_cam_can_ext

    # 2a-3: Same Step 0 + trailing diagnostics[0] (observe missing required "tracks")
    p0_obs_missing = save_json(
        d / "p2a_obs_missing_tracks.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[unreachable_solve_step()],
            diagnostics=[
                dict(kind="observe", request=dict(actor=0, start=0, end=10)),
            ],
        ),
    )
    err_obs = cli("pipeline-preview", book0, p0_obs_missing, error="pipeline diagnostic 0 (observe) failed:")
    assert "pipeline step 0" not in err_message(err_obs), err_obs

    # 2a-4: Valid splice Step 0 + camera diagnostic missing "points" -> Pass 0 rejects on preview & apply, 0 files written
    p0_splice_cam = save_json(
        d / "p2a_splice_cam_missing.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[valid_splice_step()],
            diagnostics=[dict(kind="camera", request=dict(actor=0, start=0, end=10))],
        ),
    )
    cli("pipeline-preview", book0, p0_splice_cam, error="pipeline diagnostic 0 (camera) failed:")
    blocked_p0_apply = d / "blocked_p0_apply.ydlp"
    cli(
        "pipeline-apply",
        book0,
        p0_splice_cam,
        "0" * 64,
        blocked_p0_apply,
        error="pipeline diagnostic 0 (camera) failed:",
    )
    assert not blocked_p0_apply.exists()

    # 2a-5 (R1): Pass 0 fast-fail BEFORE Step 0 executes on invalid solve/splice/blend static fields
    def valid_solve_step(**overrides) -> dict:
        req = dict(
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
            iterations=24,
            maxError=0.05,
            maxStep=100.0,
            maxAcceleration=200.0,
        )
        req.update(overrides)
        return dict(kind="solve", request=req)

    # solve with rampInFrames: -1
    p0_neg_ramp = save_json(
        d / "p2a_solve_neg_ramp.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[unreachable_solve_step(), valid_solve_step(rampInFrames=-1)],
        ),
    )
    err_nr = cli("pipeline-preview", book0, p0_neg_ramp, error="pipeline step 1 (solve) failed:")
    assert "pipeline step 0" not in err_message(err_nr), err_nr

    # solve with end - start < 3
    p0_short_win = save_json(
        d / "p2a_solve_short_win.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[unreachable_solve_step(), valid_solve_step(start=0, end=2)],
        ),
    )
    err_sw = cli("pipeline-preview", book0, p0_short_win, error="pipeline step 1 (solve) failed:")
    assert "pipeline step 0" not in err_message(err_sw), err_sw

    # contact solve missing tolerance
    no_tol_step = valid_solve_step()
    del no_tol_step["request"]["goal"]["tolerance"]
    p0_no_tol = save_json(
        d / "p2a_solve_missing_tol.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[unreachable_solve_step(), no_tol_step],
        ),
    )
    err_nt = cli("pipeline-preview", book0, p0_no_tol, error="pipeline step 1 (solve) failed:")
    assert "pipeline step 0" not in err_message(err_nt), err_nt

    # splice with unknown action: "bogus_action"
    p0_bogus_splice = save_json(
        d / "p2a_splice_bogus_action.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[
                unreachable_solve_step(),
                dict(
                    kind="splice",
                    request=dict(
                        actor=0,
                        sampleBudget=20000,
                        operations=[dict(track="m0/f0", action="bogus_action", frame=5, value=0.5)],
                    ),
                ),
            ],
        ),
    )
    err_bs = cli("pipeline-preview", book0, p0_bogus_splice, error="pipeline step 1 (splice) failed:")
    assert "pipeline step 0" not in err_message(err_bs), err_bs

    # blend diagnostic with maxVertices: 0
    p0_blend_zero = save_json(
        d / "p2a_blend_maxverts0.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[unreachable_solve_step()],
            diagnostics=[
                dict(
                    kind="blend",
                    request=dict(
                        actor=0,
                        modelSha256=sha0,
                        start=0,
                        end=5,
                        weights=[
                            dict(track="m0/f0", pmxIndex=0, weight=0.5),
                            dict(track="m0/f1", pmxIndex=1, weight=0.5),
                        ],
                        maxVertices=0,
                        maxPairs=1000,
                        faces=[0, 1],
                    ),
                )
            ],
        ),
    )
    err_bz = cli("pipeline-preview", book0, p0_blend_zero, error="pipeline diagnostic 0 (blend) failed:")
    assert "pipeline step 0" not in err_message(err_bz), err_bz
    passed("Suite 2a: pipeline-preview/apply Pass 0 upfront static validation (camera/observe/solve/splice/blend before Step 0, zero canary leak)")

    # 2b: solve summary passthrough (contact + targetWorld) in pipeline-preview & pipeline-apply (+ --report-v1)
    req_2b = save_json(
        d / "p2b_target_world.json",
        dict(
            revision=rev0,
            modelSha256ByActor={"0": sha0},
            steps=[
                valid_splice_step(),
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
        ),
    )
    prev_2b = cli("pipeline-preview", book0, req_2b)
    prev_2b_v1 = report_cli("pipeline-preview", book0, req_2b, command="pipeline-preview")
    for label, res in (("preview", prev_2b), ("preview-v1", prev_2b_v1)):
        s1 = res["steps"][1]
        assert s1["kind"] == "solve", (label, s1)
        assert isinstance(s1.get("peakError"), (int, float)) and 0.0 <= s1["peakError"] <= 0.05, (label, s1)
        assert isinstance(s1.get("maxError"), (int, float)), (label, s1)
        close(s1["maxError"], 0.05, eps=1e-6)
        assert s1.get("snappedTargetPoint") is None, (label, s1)
    assert prev_2b_v1["approvalToken"] == prev_2b["approvalToken"]

    book_2b = d / "pipe2b_applied.ydlp"
    app_2b = cli("pipeline-apply", book0, req_2b, prev_2b["approvalToken"], book_2b)
    book_2b_v1 = d / "pipe2b_applied_v1.ydlp"
    app_2b_v1 = report_cli("pipeline-apply", book0, req_2b, prev_2b["approvalToken"], book_2b_v1, command="pipeline-apply")
    assert book_2b.read_bytes() == book_2b_v1.read_bytes()
    for label, res in (("apply", app_2b), ("apply-v1", app_2b_v1)):
        s1 = res["steps"][1]
        assert s1["kind"] == "solve", (label, s1)
        close(s1["peakError"], prev_2b["steps"][1]["peakError"], eps=1e-6)
        close(s1["maxError"], 0.05, eps=1e-6)
        assert s1.get("snappedTargetPoint") is None, (label, s1)

    cli("export", book_2b, d / "pipe2b.pmm")
    undo_2b = d / "pipe2b_undo.ydlp"
    cli("undo", book_2b, prev_2b["nextRevision"], undo_2b)
    assert undo_2b.read_bytes() == book0.read_bytes()
    passed("Suite 2b: pipeline solve summary passthrough (contact + targetWorld: peakError & maxError on preview/apply/report-v1)")

    # 2c: solve summary passthrough (contact + targetBone + snapToSurface: true) in local, --pmx-map & --report-v1
    def build_snap_pipeline(base_rev: str, model_sha: str) -> dict:
        return dict(
            revision=base_rev,
            modelSha256ByActor={"0": model_sha},
            steps=[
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
            ],
        )

    def assert_snap_step_summary(s0: dict, label: str):
        assert s0["kind"] == "solve", (label, s0)
        assert isinstance(s0.get("peakError"), (int, float)) and 0.0 <= s0["peakError"] <= 0.08, (label, s0)
        assert isinstance(s0.get("maxError"), (int, float)), (label, s0)
        close(s0["maxError"], 0.08, eps=1e-6)
        snapped = s0.get("snappedTargetPoint")
        assert isinstance(snapped, list) and len(snapped) == 3, (label, s0)
        close(snapped[0], 1.8, eps=2e-2)
        close(snapped[1], 4.8, eps=2e-2)
        close(snapped[2], 0.0, eps=2e-2)

    req_2c = save_json(d / "p2c_snap.json", build_snap_pipeline(rev0, sha0))
    prev_2c = cli("pipeline-preview", book0, req_2c)
    assert_snap_step_summary(prev_2c["steps"][0], "local-preview")
    book_2c = d / "pipe2c_applied.ydlp"
    app_2c = cli("pipeline-apply", book0, req_2c, prev_2c["approvalToken"], book_2c)
    assert_snap_step_summary(app_2c["steps"][0], "local-apply")
    close(app_2c["steps"][0]["peakError"], prev_2c["steps"][0]["peakError"], eps=1e-6)
    cli("export", book_2c, d / "pipe2c.pmm")
    undo_2c = d / "pipe2c_undo.ydlp"
    cli("undo", book_2c, prev_2c["nextRevision"], undo_2c)
    assert undo_2c.read_bytes() == book0.read_bytes()

    # --pmx-map + --report-v1 parity on snapToSurface pipeline
    req_2c_ext = save_json(ext_dir / "p2c_snap_ext.json", build_snap_pipeline(ext_rev0, ext_sha0))
    prev_2c_ext = cli("--pmx-map", ext_map, "pipeline-preview", ext_book0, req_2c_ext, canaries=ext_canaries)
    prev_2c_ext_v1 = report_cli(
        "--pmx-map",
        ext_map,
        "pipeline-preview",
        ext_book0,
        req_2c_ext,
        command="pipeline-preview",
        canaries=ext_canaries,
    )
    assert_snap_step_summary(prev_2c_ext["steps"][0], "ext-preview")
    assert_snap_step_summary(prev_2c_ext_v1["steps"][0], "ext-preview-v1")
    book_2c_ext = ext_dir / "pipe2c_ext_applied.ydlp"
    app_2c_ext_v1 = report_cli(
        "--pmx-map",
        ext_map,
        "pipeline-apply",
        ext_book0,
        req_2c_ext,
        prev_2c_ext["approvalToken"],
        book_2c_ext,
        command="pipeline-apply",
        canaries=ext_canaries,
    )
    assert_snap_step_summary(app_2c_ext_v1["steps"][0], "ext-apply-v1")
    passed("Suite 2c: pipeline solve summary passthrough (snapToSurface: peakError, maxError & snappedTargetPoint in local, --pmx-map & --report-v1)")


# =====================================================================
# SUITE 3 — splice -> solve Boundary Projection & Asymmetric Ramps
# =====================================================================
def suite_3_splice_solve_boundary_and_ramps():
    d = out / "s3_solve"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # -----------------------------------------------------------------
    # 3a-1: 2-axis [Y, X] gaze solve after splice writes rotationDeg (XYZ)
    #       transition keys on boundary/guard frames [1, 2, 7, 8]
    # -----------------------------------------------------------------
    (d / "gaze_hero.pmx").write_bytes(make_head_gaze_pmx("GazeHero"))
    pmm_2ax = d / "s3a_2axis.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_s3a_2ax.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[
                    dict(
                        path="gaze_hero.pmx",
                        boneKeys=[dict(bone=1, frame=f) for f in range(1, 11)],
                    )
                ],
            ),
        ),
        pmm_2ax,
    )
    scope_2ax = save_json(d / "sc_2ax.json", dict(actor=0, start=0, end=11, tracks=["m0/b1"], locks=[]))
    book_2ax_0 = d / "s3a_2ax_0.ydlp"
    cli("import", pmm_2ax, 932, scope_2ax, book_2ax_0)
    fb_2ax = cli("feedback", "summary", book_2ax_0)["data"]

    # Splice writes off-plane XYZ rotationDeg (non-zero Z = 18 deg!) onto guard frames 2 & 7 and neighbors 1 & 8
    sp_2ax_req = save_json(
        d / "sp_2ax.json",
        dict(
            revision=fb_2ax["revision"],
            actor=0,
            modelSha256=fb_2ax["modelSha256"],
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    keys=[
                        dict(frame=1, rotationDeg=[6.0, 10.0, 14.0]),
                        dict(frame=2, rotationDeg=[8.0, 12.0, 18.0]),
                        dict(frame=7, rotationDeg=[8.0, 12.0, 18.0]),
                        dict(frame=8, rotationDeg=[6.0, 10.0, 14.0]),
                    ],
                )
            ],
        ),
    )
    sp_2ax_prev = cli("splice-preview", book_2ax_0, sp_2ax_req)
    book_2ax_sp = d / "s3a_2ax_spliced.ydlp"
    cli("splice-apply", book_2ax_0, sp_2ax_req, sp_2ax_prev["token"], book_2ax_sp)
    rev_2ax_sp = cli("info", book_2ax_sp)["revision"]
    guard_poses_2ax_before = observe_track_poses(book_2ax_sp, d, "2ax_before", "m0/b1", 0, 11)

    base_2ax_solve = dict(
        revision=rev_2ax_sp,
        actor=0,
        start=2,
        end=8,
        mode="gaze",
        goal=dict(
            source="m0/b1",
            point=[0.0, 0.0, 0.0],
            axis=[0.0, 0.0, -1.0],
            targetWorld=[3.0, 16.0, -10.0],
        ),
        joints=[
            dict(track="m0/b1", pmxIndex=1, axis="Y", min=-60.0, max=60.0),
            dict(track="m0/b1", pmxIndex=1, axis="X", min=-60.0, max=60.0),
        ],
        iterations=48,
        maxError=0.5,
        maxStep=60.0,
        maxAcceleration=120.0,
    )

    # Default (omitted) AND explicit false MUST reject with exact boundary-projection message!
    cli(
        "solve-preview",
        book_2ax_sp,
        save_json(d / "solve_2ax_default.json", base_2ax_solve),
        error=EXACT_MULTI_AXIS_BOUNDARY_ERR,
    )
    cli(
        "solve-preview",
        book_2ax_sp,
        save_json(d / "solve_2ax_false.json", dict(base_2ax_solve, allowMultiAxisNeighbors=False)),
        error=EXACT_MULTI_AXIS_BOUNDARY_ERR,
    )

    # With allowMultiAxisNeighbors: true -> succeeds cleanly & preserves exact boundary guard poses!
    req_2ax_ok = save_json(d / "solve_2ax_true.json", dict(base_2ax_solve, allowMultiAxisNeighbors=True))
    prev_2ax = cli("solve-preview", book_2ax_sp, req_2ax_ok)
    assert prev_2ax["audit"]["peakError"] <= 0.5, prev_2ax["audit"]
    changed_frames_2ax = {c["frame"] for c in prev_2ax["changes"]}
    assert changed_frames_2ax.issubset({3, 4, 5, 6}) and len(changed_frames_2ax) > 0, prev_2ax["changes"]
    assert any(c.get("action") == "localQuaternion" for c in prev_2ax["changes"]), prev_2ax["changes"]

    book_2ax_solved = d / "s3a_2ax_solved.ydlp"
    cli("solve-apply", book_2ax_sp, req_2ax_ok, prev_2ax["token"], book_2ax_solved)
    exp_2ax = d / "s3a_2ax_solved.pmm"
    exp_2ax_info = cli("export", book_2ax_solved, exp_2ax)
    assert exp_2ax_info["sha256"] == prev_2ax["pmOut"] == sha256_file(exp_2ax)

    guard_poses_2ax_after = observe_track_poses(book_2ax_solved, d, "2ax_after", "m0/b1", 0, 11)
    for gf in (0, 1, 2, 7, 8, 9, 10):
        assert_poses_equal(guard_poses_2ax_before[gf], guard_poses_2ax_after[gf], eps=1e-5)

    undo_2ax = d / "s3a_2ax_undo.ydlp"
    cli("undo", book_2ax_solved, prev_2ax["nextRevision"], undo_2ax)
    assert undo_2ax.read_bytes() == book_2ax_sp.read_bytes()
    passed("Suite 3a-1: 2-axis [Y, X] splice -> solve boundary projection (default reject, allowMultiAxisNeighbors=true pass, exact guards & undo)")

    # -----------------------------------------------------------------
    # 3a-2: 3-axis [Z, X, Y] arm contact solve after splice writes
    #       rotationDeg (XYZ) transition keys on boundary/guard frames
    # -----------------------------------------------------------------
    (d / "arm_3ax.pmx").write_bytes(make_arm_with_morph_pmx("Arm3Ax"))
    pmm_3ax = d / "s3a_3axis.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_s3a_3ax.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[
                    dict(
                        path="arm_3ax.pmx",
                        boneKeys=[dict(bone=b, frame=f) for b in (1, 2) for f in range(1, 11)],
                    )
                ],
            ),
        ),
        pmm_3ax,
    )
    scope_3ax = save_json(d / "sc_3ax.json", dict(actor=0, start=0, end=11, tracks=["m0/b1", "m0/b2"], locks=[]))
    book_3ax_0 = d / "s3a_3ax_0.ydlp"
    cli("import", pmm_3ax, 932, scope_3ax, book_3ax_0)
    fb_3ax = cli("feedback", "summary", book_3ax_0)["data"]

    sp_3ax_req = save_json(
        d / "sp_3ax.json",
        dict(
            revision=fb_3ax["revision"],
            actor=0,
            modelSha256=fb_3ax["modelSha256"],
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    keys=[
                        dict(frame=1, rotationDeg=[6.0, 10.0, 14.0]),
                        dict(frame=2, rotationDeg=[8.0, 12.0, 18.0]),
                        dict(frame=7, rotationDeg=[8.0, 12.0, 18.0]),
                        dict(frame=8, rotationDeg=[6.0, 10.0, 14.0]),
                    ],
                )
            ],
        ),
    )
    sp_3ax_prev = cli("splice-preview", book_3ax_0, sp_3ax_req)
    book_3ax_sp = d / "s3a_3ax_spliced.ydlp"
    cli("splice-apply", book_3ax_0, sp_3ax_req, sp_3ax_prev["token"], book_3ax_sp)
    rev_3ax_sp = cli("info", book_3ax_sp)["revision"]
    guard_poses_3ax_before = observe_track_poses(book_3ax_sp, d, "3ax_before", "m0/b1", 0, 11)

    req_3ax = save_json(
        d / "solve_3ax_true.json",
        dict(
            revision=rev_3ax_sp,
            actor=0,
            start=2,
            end=8,
            mode="contact",
            goal=dict(
                source="m0/b2",
                point=[0.0, -3.0, 0.0],
                axis=[0.0, -1.0, 0.0],
                tolerance=0.08,
                targetWorld=[2.0, 4.5, -1.5],
            ),
            joints=[
                dict(track="m0/b2", pmxIndex=2, axis="Z", min=-110.0, max=110.0),
                dict(track="m0/b1", pmxIndex=1, axis="Z", min=-85.0, max=85.0),
                dict(track="m0/b1", pmxIndex=1, axis="X", min=-85.0, max=85.0),
                dict(track="m0/b1", pmxIndex=1, axis="Y", min=-85.0, max=85.0),
            ],
            iterations=64,
            maxError=0.08,
            maxStep=100.0,
            maxAcceleration=200.0,
            allowMultiAxisNeighbors=True,
        ),
    )
    prev_3ax = cli("solve-preview", book_3ax_sp, req_3ax)
    assert prev_3ax["audit"]["peakError"] <= 0.08, prev_3ax["audit"]
    assert {c["frame"] for c in prev_3ax["changes"]}.issubset({3, 4, 5, 6}), prev_3ax["changes"]
    book_3ax_solved = d / "s3a_3ax_solved.ydlp"
    cli("solve-apply", book_3ax_sp, req_3ax, prev_3ax["token"], book_3ax_solved)
    exp_3ax = d / "s3a_3ax_solved.pmm"
    exp_3ax_info = cli("export", book_3ax_solved, exp_3ax)
    assert exp_3ax_info["sha256"] == prev_3ax["pmOut"] == sha256_file(exp_3ax)

    guard_poses_3ax_after = observe_track_poses(book_3ax_solved, d, "3ax_after", "m0/b1", 0, 11)
    for gf in (0, 1, 2, 7, 8, 9, 10):
        assert_poses_equal(guard_poses_3ax_before[gf], guard_poses_3ax_after[gf], eps=1e-5)

    undo_3ax = d / "s3a_3ax_undo.ydlp"
    cli("undo", book_3ax_solved, prev_3ax["nextRevision"], undo_3ax)
    assert undo_3ax.read_bytes() == book_3ax_sp.read_bytes()
    passed("Suite 3a-2: 3-axis [Z, X, Y] splice -> solve with rotationDeg boundary keys, exact guards, export & undo")

    # -----------------------------------------------------------------
    # 3a-3 (R1): 1-axis solve with multi-axis boundary guard (start/end-1)
    # -----------------------------------------------------------------
    base_1ax_solve = dict(
        revision=rev_2ax_sp,
        actor=0,
        start=2,
        end=8,
        mode="gaze",
        goal=dict(
            source="m0/b1",
            point=[0.0, 0.0, 0.0],
            axis=[0.0, 0.0, -1.0],
            targetWorld=[3.0, 14.0, -10.0],
        ),
        joints=[dict(track="m0/b1", pmxIndex=1, axis="Y", min=-60.0, max=60.0)],
        iterations=48,
        maxError=0.5,
        maxStep=60.0,
        maxAcceleration=120.0,
    )
    # Default & explicit false reject with boundary projection hint
    err_1ax_def = cli(
        "solve-preview",
        book_2ax_sp,
        save_json(d / "solve_1ax_default.json", base_1ax_solve),
        error="(pass allowMultiAxisNeighbors: true to project boundary keys)",
    )
    assert "requires normalized single-axis FK keys" in err_message(err_1ax_def), err_1ax_def
    err_1ax_false = cli(
        "solve-preview",
        book_2ax_sp,
        save_json(d / "solve_1ax_false.json", dict(base_1ax_solve, allowMultiAxisNeighbors=False)),
        error="(pass allowMultiAxisNeighbors: true to project boundary keys)",
    )
    assert "requires normalized single-axis FK keys" in err_message(err_1ax_false), err_1ax_false

    # With allowMultiAxisNeighbors: true -> succeeds cleanly & preserves exact boundary guard poses
    req_1ax_ok = save_json(d / "solve_1ax_true.json", dict(base_1ax_solve, allowMultiAxisNeighbors=True))
    prev_1ax = cli("solve-preview", book_2ax_sp, req_1ax_ok)
    assert prev_1ax["audit"]["peakError"] <= 0.5, prev_1ax["audit"]
    assert {c["frame"] for c in prev_1ax["changes"]}.issubset({3, 4, 5, 6}), prev_1ax["changes"]
    book_1ax_solved = d / "s3a_1ax_solved.ydlp"
    cli("solve-apply", book_2ax_sp, req_1ax_ok, prev_1ax["token"], book_1ax_solved)
    exp_1ax = d / "s3a_1ax_solved.pmm"
    exp_1ax_info = cli("export", book_1ax_solved, exp_1ax)
    assert exp_1ax_info["sha256"] == prev_1ax["pmOut"] == sha256_file(exp_1ax)
    guard_poses_1ax_after = observe_track_poses(book_1ax_solved, d, "1ax_after", "m0/b1", 0, 11)
    for gf in (0, 1, 2, 7, 8, 9, 10):
        assert_poses_equal(guard_poses_2ax_before[gf], guard_poses_1ax_after[gf], eps=1e-5)
    undo_1ax = d / "s3a_1ax_undo.ydlp"
    cli("undo", book_1ax_solved, prev_1ax["nextRevision"], undo_1ax)
    assert undo_1ax.read_bytes() == book_2ax_sp.read_bytes()
    passed("Suite 3a-3: 1-axis multi-axis guard (default reject with hint, allowMultiAxisNeighbors=true pass, exact guards & undo)")

    # -----------------------------------------------------------------
    # 3a-4 (R1): Huge 90 deg off-plane twist at guard frames with allowMultiAxisNeighbors=true
    #            and maxStep=15.0 MUST reject with "FK range or continuity budget" (1-axis & 2-axis)
    # -----------------------------------------------------------------
    sp_90_req = save_json(
        d / "sp_90_twist.json",
        dict(
            revision=fb_2ax["revision"],
            actor=0,
            modelSha256=fb_2ax["modelSha256"],
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    keys=[dict(frame=f, rotationDeg=[0.0, 0.0, 90.0]) for f in (1, 2, 7, 8)],
                )
            ],
        ),
    )
    sp_90_prev = cli("splice-preview", book_2ax_0, sp_90_req)
    book_90 = d / "s3a_90_twist.ydlp"
    cli("splice-apply", book_2ax_0, sp_90_req, sp_90_prev["token"], book_90)
    rev_90 = cli("info", book_90)["revision"]

    # Target requires tiny ~5.7 deg Y yaw, so projected step is 5.7 deg <= 15 deg,
    # while true 3D geodesic step from guard (Z=90 deg) to interior (Y=5.7 deg) is ~90.2 deg > 15 deg!
    req_90_1ax = save_json(
        d / "solve_90_1ax.json",
        dict(
            revision=rev_90,
            actor=0,
            start=2,
            end=8,
            mode="gaze",
            goal=dict(
                source="m0/b1",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, -1.0],
                targetWorld=[1.0, 14.0, -10.0],
            ),
            joints=[dict(track="m0/b1", pmxIndex=1, axis="Y", min=-60.0, max=60.0)],
            iterations=48,
            maxError=0.5,
            maxStep=15.0,
            maxAcceleration=30.0,
            allowMultiAxisNeighbors=True,
        ),
    )
    cli("solve-preview", book_90, req_90_1ax, error="FK range or continuity budget")

    req_90_2ax = save_json(
        d / "solve_90_2ax.json",
        dict(
            revision=rev_90,
            actor=0,
            start=2,
            end=8,
            mode="gaze",
            goal=dict(
                source="m0/b1",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, -1.0],
                targetWorld=[1.0, 14.0, -10.0],
            ),
            joints=[
                dict(track="m0/b1", pmxIndex=1, axis="Y", min=-60.0, max=60.0),
                dict(track="m0/b1", pmxIndex=1, axis="X", min=-60.0, max=60.0),
            ],
            iterations=48,
            maxError=0.5,
            maxStep=15.0,
            maxAcceleration=30.0,
            allowMultiAxisNeighbors=True,
        ),
    )
    cli("solve-preview", book_90, req_90_2ax, error="FK range or continuity budget")
    passed("Suite 3a-4: 90 deg off-plane guard twist rejected under maxStep=15.0 for both 1-axis & 2-axis")

    # -----------------------------------------------------------------
    # 3a-5 (R1): 3-axis gimbal boundaries:
    #            (A) [40, 90, -40] inside Z/Y [-45, 45]
    #            (B) 89.95 deg inside X [-89.98, 89.98]
    # -----------------------------------------------------------------
    # Case A: guard/outer frames at [Z=40, X=90, Y=-40] (rotationDeg=[90, -40, 40]); interior at [30, 75, -30]
    sp_gimbal_a_req = save_json(
        d / "sp_gimbal_a.json",
        dict(
            revision=fb_2ax["revision"],
            actor=0,
            modelSha256=fb_2ax["modelSha256"],
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    keys=[
                        dict(
                            frame=f,
                            rotationDeg=[90.0, -40.0, 40.0] if f in (1, 2, 7, 8) else [75.0, -30.0, 30.0],
                        )
                        for f in range(1, 9)
                    ],
                )
            ],
        ),
    )
    sp_gimbal_a_prev = cli("splice-preview", book_2ax_0, sp_gimbal_a_req)
    book_gimbal_a = d / "s3a_gimbal_a.ydlp"
    cli("splice-apply", book_2ax_0, sp_gimbal_a_req, sp_gimbal_a_prev["token"], book_gimbal_a)
    rev_gimbal_a = cli("info", book_gimbal_a)["revision"]
    ga_before = observe_track_poses(book_gimbal_a, d, "gimbal_a_before", "m0/b1", 0, 11)

    req_gimbal_a = save_json(
        d / "solve_gimbal_a.json",
        dict(
            revision=rev_gimbal_a,
            actor=0,
            start=2,
            end=8,
            mode="gaze",
            goal=dict(
                source="m0/b1",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, -1.0],
                targetWorld=[0.9960, 23.8481, -1.4224],
            ),
            joints=[
                dict(track="m0/b1", pmxIndex=1, axis="Z", min=-45.0, max=45.0),
                dict(track="m0/b1", pmxIndex=1, axis="X", min=-100.0, max=100.0),
                dict(track="m0/b1", pmxIndex=1, axis="Y", min=-45.0, max=45.0),
            ],
            iterations=48,
            maxError=0.5,
            maxStep=45.0,
            maxAcceleration=90.0,
            allowMultiAxisNeighbors=True,
        ),
    )
    prev_ga = cli("solve-preview", book_gimbal_a, req_gimbal_a)
    assert prev_ga["audit"]["peakError"] <= 0.5, prev_ga["audit"]
    book_ga_solved = d / "s3a_gimbal_a_solved.ydlp"
    cli("solve-apply", book_gimbal_a, req_gimbal_a, prev_ga["token"], book_ga_solved)
    cli("export", book_ga_solved, d / "s3a_gimbal_a_solved.pmm")
    ga_after = observe_track_poses(book_ga_solved, d, "gimbal_a_after", "m0/b1", 0, 11)
    for gf in (0, 1, 2, 7, 8, 9, 10):
        assert_poses_equal(ga_before[gf], ga_after[gf], eps=1e-5)
    undo_ga = d / "s3a_gimbal_a_undo.ydlp"
    cli("undo", book_ga_solved, prev_ga["nextRevision"], undo_ga)
    assert undo_ga.read_bytes() == book_gimbal_a.read_bytes()

    # Case B: guard/outer frames at X=89.95 deg (cos1 < 1e-3) strictly inside X [-89.98, 89.98]
    sp_gimbal_b_req = save_json(
        d / "sp_gimbal_b.json",
        dict(
            revision=fb_2ax["revision"],
            actor=0,
            modelSha256=fb_2ax["modelSha256"],
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    keys=[
                        dict(
                            frame=f,
                            rotationDeg=[89.95, 10.0, 15.0] if f in (1, 2, 7, 8) else [78.0, 10.0, 15.0],
                        )
                        for f in range(1, 9)
                    ],
                )
            ],
        ),
    )
    sp_gimbal_b_prev = cli("splice-preview", book_2ax_0, sp_gimbal_b_req)
    book_gimbal_b = d / "s3a_gimbal_b.ydlp"
    cli("splice-apply", book_2ax_0, sp_gimbal_b_req, sp_gimbal_b_prev["token"], book_gimbal_b)
    rev_gimbal_b = cli("info", book_gimbal_b)["revision"]
    gb_before = observe_track_poses(book_gimbal_b, d, "gimbal_b_before", "m0/b1", 0, 11)

    req_gimbal_b = save_json(
        d / "solve_gimbal_b.json",
        dict(
            revision=rev_gimbal_b,
            actor=0,
            start=2,
            end=8,
            mode="gaze",
            goal=dict(
                source="m0/b1",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, -1.0],
                targetWorld=[-0.3015, 23.8481, -1.7101],
            ),
            joints=[
                dict(track="m0/b1", pmxIndex=1, axis="Z", min=-60.0, max=60.0),
                dict(track="m0/b1", pmxIndex=1, axis="X", min=-89.98, max=89.98),
                dict(track="m0/b1", pmxIndex=1, axis="Y", min=-60.0, max=60.0),
            ],
            iterations=48,
            maxError=0.5,
            maxStep=45.0,
            maxAcceleration=90.0,
            allowMultiAxisNeighbors=True,
        ),
    )
    prev_gb = cli("solve-preview", book_gimbal_b, req_gimbal_b)
    assert prev_gb["audit"]["peakError"] <= 0.5, prev_gb["audit"]
    book_gb_solved = d / "s3a_gimbal_b_solved.ydlp"
    cli("solve-apply", book_gimbal_b, req_gimbal_b, prev_gb["token"], book_gb_solved)
    cli("export", book_gb_solved, d / "s3a_gimbal_b_solved.pmm")
    gb_after = observe_track_poses(book_gb_solved, d, "gimbal_b_after", "m0/b1", 0, 11)
    for gf in (0, 1, 2, 7, 8, 9, 10):
        assert_poses_equal(gb_before[gf], gb_after[gf], eps=1e-5)
    undo_gb = d / "s3a_gimbal_b_undo.ydlp"
    cli("undo", book_gb_solved, prev_gb["nextRevision"], undo_gb)
    assert undo_gb.read_bytes() == book_gimbal_b.read_bytes()
    passed("Suite 3a-5: 3-axis gimbal boundaries ([40, 90, -40] inside [-45, 45] & 89.95 deg inside [-89.98, 89.98])")

    # -----------------------------------------------------------------
    # 3a-6 (R2): Near-gimbal dual-branch check (pitch = 90.05 deg inside X: [90.0, 170.0],
    #            interior [12, 95, 12], allowMultiAxisNeighbors=true) — prevents (90.00, 90.0573] dead zone
    # -----------------------------------------------------------------
    sp_gimbal_dual_req = save_json(
        d / "sp_gimbal_dual.json",
        dict(
            revision=fb_2ax["revision"],
            actor=0,
            modelSha256=fb_2ax["modelSha256"],
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    keys=[
                        dict(
                            frame=f,
                            rotationDeg=[90.05, 12.0, 12.0] if f in (1, 2, 7, 8) else [95.0, 12.0, 12.0],
                        )
                        for f in range(1, 9)
                    ],
                )
            ],
        ),
    )
    sp_gimbal_dual_prev = cli("splice-preview", book_2ax_0, sp_gimbal_dual_req)
    book_gimbal_dual = d / "s3a_gimbal_dual.ydlp"
    cli("splice-apply", book_2ax_0, sp_gimbal_dual_req, sp_gimbal_dual_prev["token"], book_gimbal_dual)
    rev_gimbal_dual = cli("info", book_gimbal_dual)["revision"]
    gd_before = observe_track_poses(book_gimbal_dual, d, "gimbal_dual_before", "m0/b1", 0, 11)

    # Target corresponds to [Z=12, X=96, Y=12] -> Q(Y,12)*Q(X,96)*Q(Z,12)*(0,0,-1) from (0,14,0)
    req_gimbal_dual = save_json(
        d / "solve_gimbal_dual.json",
        dict(
            revision=rev_gimbal_dual,
            actor=0,
            start=2,
            end=8,
            mode="gaze",
            goal=dict(
                source="m0/b1",
                point=[0.0, 0.0, 0.0],
                axis=[0.0, 0.0, -1.0],
                targetWorld=[0.2173, 23.9452, 1.0224],
            ),
            joints=[
                dict(track="m0/b1", pmxIndex=1, axis="Z", min=-60.0, max=60.0),
                dict(track="m0/b1", pmxIndex=1, axis="X", min=90.0, max=170.0),
                dict(track="m0/b1", pmxIndex=1, axis="Y", min=-60.0, max=60.0),
            ],
            iterations=48,
            maxError=0.5,
            maxStep=45.0,
            maxAcceleration=90.0,
            allowMultiAxisNeighbors=True,
        ),
    )
    prev_gd = cli("solve-preview", book_gimbal_dual, req_gimbal_dual)
    assert prev_gd["audit"]["peakError"] <= 0.5, prev_gd["audit"]
    book_gd_solved = d / "s3a_gimbal_dual_solved.ydlp"
    cli("solve-apply", book_gimbal_dual, req_gimbal_dual, prev_gd["token"], book_gd_solved)
    cli("export", book_gd_solved, d / "s3a_gimbal_dual_solved.pmm")
    gd_after = observe_track_poses(book_gd_solved, d, "gimbal_dual_after", "m0/b1", 0, 11)
    for gf in (0, 1, 2, 7, 8, 9, 10):
        assert_poses_equal(gd_before[gf], gd_after[gf], eps=1e-5)
    undo_gd = d / "s3a_gimbal_dual_undo.ydlp"
    cli("undo", book_gd_solved, prev_gd["nextRevision"], undo_gd)
    assert undo_gd.read_bytes() == book_gimbal_dual.read_bytes()
    passed("Suite 3a-6: near-gimbal dual-branch (pitch=90.05 deg inside X [90, 170], interior [12, 95, 12])")

    # -----------------------------------------------------------------
    # 3a-7 (R2): Pure on-manifold 2-axis [X, Z] solve ([0, 0] -> [12, 12], maxStep=15.0, zero off-plane twist)
    #            passes under BOTH allowMultiAxisNeighbors=false AND allowMultiAxisNeighbors=true
    #            (3D geodesic angle is ~16.97 deg > 15.0, per-axis step is 12.0 deg <= 15.0!)
    # -----------------------------------------------------------------
    (d / "arm_xz.pmx").write_bytes(make_single_joint_arm_pmx("ArmXZ"))
    pmm_xz = d / "s3a_xz.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_s3a_xz.json",
            dict(
                codepage=932,
                endFrame=10,
                actors=[
                    dict(
                        path="arm_xz.pmx",
                        boneKeys=[dict(bone=1, frame=f) for f in range(1, 11)],
                    )
                ],
            ),
        ),
        pmm_xz,
    )
    scope_xz = save_json(d / "sc_xz.json", dict(actor=0, start=0, end=11, tracks=["m0/b1"], locks=[]))
    book_xz = d / "s3a_xz.ydlp"
    cli("import", pmm_xz, 932, scope_xz, book_xz)
    rev_xz = cli("info", book_xz)["revision"]

    # Unique [X, Z] solution for targetWorld = (0,10,0) + Q(Z,12)*Q(X,12)*(0,-5,0) is exactly X=12 deg, Z=12 deg.
    a12 = math.radians(12.0)
    target_xz_12 = [
        round(5.0 * math.cos(a12) * math.sin(a12), 6),
        round(10.0 - 5.0 * math.cos(a12) * math.cos(a12), 6),
        round(-5.0 * math.sin(a12), 6),
    ]
    base_xz_solve = dict(
        revision=rev_xz,
        actor=0,
        start=2,
        end=8,
        mode="contact",
        goal=dict(
            source="m0/b1",
            point=[0.0, -5.0, 0.0],
            axis=[0.0, -1.0, 0.0],
            tolerance=0.05,
            targetWorld=target_xz_12,
        ),
        joints=[
            dict(track="m0/b1", pmxIndex=1, axis="X", min=-60.0, max=60.0),
            dict(track="m0/b1", pmxIndex=1, axis="Z", min=-60.0, max=60.0),
        ],
        iterations=48,
        maxError=0.05,
        maxStep=15.0,
        maxAcceleration=15.0,
    )
    prev_xz_false = cli(
        "solve-preview",
        book_xz,
        save_json(d / "solve_xz_false.json", dict(base_xz_solve, allowMultiAxisNeighbors=False)),
    )
    assert prev_xz_false["audit"]["peakError"] <= 0.05, prev_xz_false["audit"]
    for mot in prev_xz_false["audit"]["motion"]:
        assert mot["step"] <= 15.0 + 1e-6 and mot["acceleration"] <= 15.0 + 1e-6, mot
        close(abs(mot["angles"][1]), 12.0, eps=0.5)

    req_xz_true = save_json(d / "solve_xz_true.json", dict(base_xz_solve, allowMultiAxisNeighbors=True))
    prev_xz_true = cli("solve-preview", book_xz, req_xz_true)
    assert prev_xz_true["audit"]["peakError"] <= 0.05, prev_xz_true["audit"]
    for mot in prev_xz_true["audit"]["motion"]:
        assert mot["step"] <= 15.0 + 1e-6 and mot["acceleration"] <= 15.0 + 1e-6, mot
        close(abs(mot["angles"][1]), 12.0, eps=0.5)

    book_xz_solved = d / "s3a_xz_solved.ydlp"
    cli("solve-apply", book_xz, req_xz_true, prev_xz_true["token"], book_xz_solved)
    cli("export", book_xz_solved, d / "s3a_xz_solved.pmm")
    undo_xz = d / "s3a_xz_undo.ydlp"
    cli("undo", book_xz_solved, prev_xz_true["nextRevision"], undo_xz)
    assert undo_xz.read_bytes() == book_xz.read_bytes()
    passed("Suite 3a-7: pure on-manifold 2-axis [X, Z] ([0, 0] -> [12, 12], maxStep=15.0) passes under allowMultiAxisNeighbors=false & true")

    # -----------------------------------------------------------------
    # 3b: Symmetric & Asymmetric rampInFrames / rampOutFrames
    # -----------------------------------------------------------------
    # Arm: b1 @(0,10,0), tip local [0,-5,0], rest world (0,5,0).
    # 70 deg reach -> targetWorld = (5*sin(70 deg), 10 - 5*cos(70 deg), 0.0).
    reach_rad = math.radians(70.0)
    target_70 = [round(5.0 * math.sin(reach_rad), 6), round(10.0 - 5.0 * math.cos(reach_rad), 6), 0.0]

    (d / "ramp_arm.pmx").write_bytes(make_single_joint_arm_pmx("RampArm"))
    # Closed convex obstacle box placed strictly across the ramp sweep arc (alpha in [26 deg, 44 deg]),
    # completely clear of BOTH rest 0 deg (0, 5, 0) AND core 70 deg (4.698, 8.290, 0.0)!
    (d / "ramp_obstacle.pmx").write_bytes(
        make_box_actor_pmx("RampObstacle", 2.2, 3.5, 5.2, 6.6, -0.6, 0.6)
    )

    pmm_ramp = d / "s3b_ramp.pmm"
    cli(
        "init-pmm",
        save_json(
            d / "r_s3b_ramp.json",
            dict(
                codepage=932,
                endFrame=28,
                actors=[
                    dict(
                        path="ramp_arm.pmx",
                        boneKeys=[dict(bone=1, frame=f) for f in range(1, 29)],
                    ),
                    dict(path="ramp_obstacle.pmx"),
                ],
            ),
        ),
        pmm_ramp,
    )
    scope_ramp = save_json(d / "sc_ramp.json", dict(actor=0, start=0, end=29, tracks=["m0/b1"], locks=[]))
    book_ramp0 = d / "s3b_ramp0.ydlp"
    cli("import", pmm_ramp, 932, scope_ramp, book_ramp0)
    fb_ramp = cli("feedback", "summary", book_ramp0)["data"]
    rev_ramp0 = fb_ramp["revision"]
    sha_ramp0 = fb_ramp["modelSha256"]

    def make_ramp_solve_req(
        rev: str,
        *,
        start: int = 0,
        end: int = 26,
        ramp_in: int | None = None,
        ramp_out: int | None = None,
        max_step: float = 15.0,
        max_accel: float = 15.0,
        protect: list[dict] | None = None,
    ) -> dict:
        req = dict(
            revision=rev,
            actor=0,
            start=start,
            end=end,
            mode="contact",
            goal=dict(
                source="m0/b1",
                point=[0.0, -5.0, 0.0],
                axis=[0.0, -1.0, 0.0],
                tolerance=0.05,
                targetWorld=target_70,
            ),
            joints=[dict(track="m0/b1", pmxIndex=1, axis="Z", min=-120.0, max=120.0)],
            iterations=48,
            maxError=0.05,
            maxStep=max_step,
            maxAcceleration=max_accel,
        )
        if ramp_in is not None:
            req["rampInFrames"] = ramp_in
        if ramp_out is not None:
            req["rampOutFrames"] = ramp_out
        if protect is not None:
            req["protect"] = protect
        return req

    # 3b-0: Without ramp (0/0 and omitted) -> fails "FK range or continuity budget"
    cli(
        "solve-preview",
        book_ramp0,
        save_json(d / "ramp_zero.json", make_ramp_solve_req(rev_ramp0, ramp_in=0, ramp_out=0)),
        error="FK range or continuity budget",
    )
    cli(
        "solve-preview",
        book_ramp0,
        save_json(d / "ramp_omitted.json", make_ramp_solve_req(rev_ramp0)),
        error="FK range or continuity budget",
    )

    # 3b-1: Symmetric rampInFrames=10, rampOutFrames=10 on [0, 26) -> succeeds cleanly!
    req_sym = save_json(d / "ramp_sym.json", make_ramp_solve_req(rev_ramp0, start=0, end=26, ramp_in=10, ramp_out=10))
    prev_sym = cli("solve-preview", book_ramp0, req_sym)
    assert prev_sym["audit"]["peakError"] <= 0.05, prev_sym["audit"]
    mot_sym = prev_sym["audit"]["motion"][0]
    assert mot_sym["step"] <= 15.0 + 1e-6, mot_sym
    assert mot_sym["acceleration"] <= 15.0 + 1e-6, mot_sym
    angles_sym = mot_sym["angles"]
    assert len(angles_sym) == 26, len(angles_sym)
    close(angles_sym[0], 0.0, eps=1e-3)
    close(angles_sym[25], 0.0, eps=1e-3)

    # Core frames [11..14] reach ~70 deg
    core_angle = float(angles_sym[11])
    assert abs(abs(core_angle) - 70.0) <= 0.5, angles_sym
    for cf in (11, 12, 13, 14):
        close(angles_sym[cf], core_angle, eps=0.5)
    # Ramp-in frames [1..10] smoothly move from 0 toward core_angle
    for f in range(1, 11):
        assert abs(angles_sym[f] - angles_sym[f - 1]) <= 15.0 + 1e-6, (f, angles_sym)
        assert abs(angles_sym[f]) > abs(angles_sym[f - 1]) - 1e-3, (f, angles_sym)
        assert abs(angles_sym[f]) < abs(core_angle) + 1e-3, (f, angles_sym)
    assert 0.1 * abs(core_angle) < abs(angles_sym[5]) < 0.9 * abs(core_angle), angles_sym
    # Ramp-out frames [15..24] smoothly return from core_angle back to 0
    for f in range(15, 25):
        assert abs(angles_sym[f] - angles_sym[f - 1]) <= 15.0 + 1e-6, (f, angles_sym)
        assert abs(angles_sym[f]) < abs(angles_sym[f - 1]) + 1e-3, (f, angles_sym)
    assert 0.1 * abs(core_angle) < abs(angles_sym[20]) < 0.9 * abs(core_angle), angles_sym

    book_sym = d / "s3b_sym_solved.ydlp"
    cli("solve-apply", book_ramp0, req_sym, prev_sym["token"], book_sym)
    exp_sym = d / "s3b_sym_solved.pmm"
    exp_sym_info = cli("export", book_sym, exp_sym)
    assert exp_sym_info["sha256"] == prev_sym["pmOut"] == sha256_file(exp_sym)

    # Independently verify core frames [11..14] hit MeetsGoal via observe
    obs_sym = cli(
        "observe",
        book_sym,
        save_json(
            d / "obs_sym_core.json",
            dict(
                actor=0,
                tracks=["m0/b1"],
                start=11,
                end=15,
                detail=True,
                contact=dict(
                    source="m0/b1",
                    point=[0.0, -5.0, 0.0],
                    axis=[0.0, -1.0, 0.0],
                    tolerance=0.05,
                    targetWorld=target_70,
                ),
            ),
        ),
    )
    for sample in obs_sym["contact"]["samples"]:
        assert sample["range"] <= 0.05, sample

    undo_sym = d / "s3b_sym_undo.ydlp"
    cli("undo", book_sym, prev_sym["nextRevision"], undo_sym)
    assert undo_sym.read_bytes() == book_ramp0.read_bytes()
    passed("Suite 3b-1: symmetric rampInFrames=10, rampOutFrames=10 on [0, 26) (step/accel <= 15, core [11..14] MeetsGoal, export & undo)")

    # 3b-2: Asymmetric rampInFrames=10, rampOutFrames=0 on [0, 16)
    #       Pre-pose end guard frame 15 and subsequent hold frames 16..18 at target hold pose (~70 deg)!
    sp_hold_req = save_json(
        d / "sp_hold.json",
        dict(
            revision=rev_ramp0,
            actor=0,
            modelSha256=sha_ramp0,
            sampleBudget=20000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    keys=[dict(frame=f, value=round(core_angle, 5)) for f in (15, 16, 17, 18)],
                )
            ],
        ),
    )
    sp_hold_prev = cli("splice-preview", book_ramp0, sp_hold_req)
    book_hold = d / "s3b_hold_base.ydlp"
    cli("splice-apply", book_ramp0, sp_hold_req, sp_hold_prev["token"], book_hold)
    rev_hold = cli("info", book_hold)["revision"]

    req_asym = save_json(d / "ramp_asym.json", make_ramp_solve_req(rev_hold, start=0, end=16, ramp_in=10, ramp_out=0))
    prev_asym = cli("solve-preview", book_hold, req_asym)
    assert prev_asym["audit"]["peakError"] <= 0.05, prev_asym["audit"]
    mot_asym = prev_asym["audit"]["motion"][0]
    assert mot_asym["step"] <= 15.0 + 1e-6, mot_asym
    assert mot_asym["acceleration"] <= 15.0 + 1e-6, mot_asym
    angles_asym = mot_asym["angles"]
    assert len(angles_asym) == 16, len(angles_asym)
    close(angles_asym[0], 0.0, eps=1e-3)
    close(angles_asym[15], core_angle, eps=0.5)
    for cf in (11, 12, 13, 14):
        close(angles_asym[cf], core_angle, eps=0.5)
    for f in range(1, 11):
        assert abs(angles_asym[f] - angles_asym[f - 1]) <= 15.0 + 1e-6, (f, angles_asym)
        assert abs(angles_asym[f]) > abs(angles_asym[f - 1]) - 1e-3, (f, angles_asym)

    book_asym = d / "s3b_asym_solved.ydlp"
    cli("solve-apply", book_hold, req_asym, prev_asym["token"], book_asym)
    exp_asym = d / "s3b_asym_solved.pmm"
    exp_asym_info = cli("export", book_asym, exp_asym)
    assert exp_asym_info["sha256"] == prev_asym["pmOut"] == sha256_file(exp_asym)

    obs_asym = cli(
        "observe",
        book_asym,
        save_json(
            d / "obs_asym_core.json",
            dict(
                actor=0,
                tracks=["m0/b1"],
                start=11,
                end=15,
                detail=True,
                contact=dict(
                    source="m0/b1",
                    point=[0.0, -5.0, 0.0],
                    axis=[0.0, -1.0, 0.0],
                    tolerance=0.05,
                    targetWorld=target_70,
                ),
            ),
        ),
    )
    for sample in obs_asym["contact"]["samples"]:
        assert sample["range"] <= 0.05, sample

    undo_asym = d / "s3b_asym_undo.ydlp"
    cli("undo", book_asym, prev_asym["nextRevision"], undo_asym)
    assert undo_asym.read_bytes() == book_hold.read_bytes()
    passed("Suite 3b-2: asymmetric rampInFrames=10, rampOutFrames=0 (lift onto target & hold into next beat, export & undo)")

    # 3b-3: Negatives: rampInFrames=-1, rampOutFrames=-1, rampInFrames+rampOutFrames >= end-start-2
    def assert_ramp_rejected(tag: str, ramp_in: int, ramp_out: int):
        payload = cli(
            "solve-preview",
            book_ramp0,
            save_json(d / f"neg_ramp_{tag}.json", make_ramp_solve_req(rev_ramp0, start=0, end=26, ramp_in=ramp_in, ramp_out=ramp_out)),
            error="",
        )
        msg = err_message(payload)
        assert any(tok in msg for tok in ("invalid ramp frames", "invalid solve window")), (tag, payload)

    assert_ramp_rejected("neg_in", -1, 0)
    assert_ramp_rejected("neg_out", 0, -1)
    assert_ramp_rejected("zero_core_exact", 12, 12)   # 12 + 12 == 26 - 0 - 2 == 24 (0 core frames)
    assert_ramp_rejected("zero_core_over", 15, 12)    # 15 + 12 == 27 > 24

    # 3b-4: Protect regression during a ramp frame STILL rejects!
    # Build book_ramp_prot where m0/b1 has 0 deg at f=0,25..28 and 69 deg (near target) across f=1..24.
    # Obstacle box (m1/b0) sits across alpha in [26..44 deg], strictly clear of 0 deg, 69 deg & 70 deg.
    near_angle = round(math.copysign(69.0, core_angle), 5)
    sp_prot_req = save_json(
        d / "sp_prot.json",
        dict(
            revision=rev_ramp0,
            actor=0,
            modelSha256=sha_ramp0,
            sampleBudget=40000,
            operations=[
                dict(
                    track="m0/b1",
                    action="upsert",
                    keys=[dict(frame=f, value=near_angle) for f in range(1, 25)],
                )
            ],
        ),
    )
    sp_prot_prev = cli("splice-preview", book_ramp0, sp_prot_req)
    book_ramp_prot = d / "s3b_prot_base.ydlp"
    cli("splice-apply", book_ramp0, sp_prot_req, sp_prot_prev["token"], book_ramp_prot)
    rev_ramp_prot = cli("info", book_ramp_prot)["revision"]

    ramp_protect = [
        dict(
            source="m0/b1",
            point=[0.0, -5.0, 0.0],
            axis=[0.0, -1.0, 0.0],
            targetBone="m1/b0",
            targetPoint=[2.85, 5.9, 0.0],
            tolerance=0.25,
        )
    ]
    # Control: 0/0 ramp moves every interior frame only 69 -> 70 deg (drift ~0.09 <= 0.25, outside box) -> PASSES!
    ctrl_protect_req = save_json(
        d / "ramp_protect_ctrl_pass.json",
        make_ramp_solve_req(
            rev_ramp_prot,
            start=0,
            end=26,
            ramp_in=0,
            ramp_out=0,
            max_step=100.0,
            max_accel=200.0,
            protect=ramp_protect,
        ),
    )
    cli("solve-preview", book_ramp_prot, ctrl_protect_req)

    # With rampInFrames=10, rampOutFrames=10, ramp frames swing from 0 -> 70 deg through obstacle box -> REJECTS!
    neg_protect_req = save_json(
        d / "ramp_protect_fail.json",
        make_ramp_solve_req(
            rev_ramp_prot,
            start=0,
            end=26,
            ramp_in=10,
            ramp_out=10,
            max_step=15.0,
            max_accel=15.0,
            protect=ramp_protect,
        ),
    )
    cli("solve-preview", book_ramp_prot, neg_protect_req, error="protected point regression")
    passed("Suite 3b-3/4: ramp negatives (-1, zero core frames & Protect regression during ramp frame)")


suite_1_zero_leak_allowed()
suite_2_pipeline_pass0_and_solve_summary()
suite_3_splice_solve_boundary_and_ramps()
print("ALL M12.1 POLISH CHECKS PASSED", flush=True)
