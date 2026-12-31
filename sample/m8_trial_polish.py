"""End-to-end verification of Milestone M8 trial polish (Items 1..7).

100% self-authored synthetic PMX/PMM fixtures ONLY (zero external or private assets).
Runs cleanly under YDL_RENDERER=cpu with zero skips across all 7 suites:

1. Item 1: MMD 9.32 default outside-parent slots + custom outsideParentSubjects + active-OP
   enforcement in solve-preview, legacy splice insert, bakeSparse and detach (with inactive -1 slot).
2. Item 2: Orthogonal LocalAxis multi-axis FK solve, inspect/bindings/observe localAxis exposure,
   ergonomic gaze+targetWorld (omitting targetPoint & tolerance), safe external-mode JSON diagnostics
   (zero canary/path leaks), and single-axis allowMultiAxisNeighbors smoothness opt-in.
3. Item 3: splice action="cut" auto-sync to scope.cuts, declareCut=false opt-out, atomic multi-cut
   batching (5 cuts in one transaction), zero bleed, exact undo, and full negative matrix.
4. Item 4: camera self-occlusion vs environment-occlusion separation (selfBlocked / environmentBlocked),
   ignoreSelfActor / ignoreActors filters, step / frames subsampling with cut-aware range splitting,
   and full negative matrix.
5. Item 5: blend multi-actor scope authorization, actor-scoped vertex budget on secondary actor
   alongside a 12,000-vertex stage, diagnostic budget errors, and cross-actor track/actor guards.
6. Item 6: pma-classify animated-bone prop signal (shrunk & unshrunk articulated props vs static
   stage, large animated outdoor stage, and animated enclosed indoor room) with zero canary leaks.
7. Item 7: modelSha256ByActor in feedback summary for both legacy single-actor scope and multi-actor
   scope (--scoped and unscoped), strict exclusion of unauthorized actors, and direct reuse in splice.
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
            "usage: python -B sample/m8_trial_polish.py <Ydl.Pmm.dll> <new_out_dir>"
        )
    return Path(argv[1]).resolve(), Path(argv[2]).resolve()


dll, out = parse_args(sys.argv)
assert dll.is_file(), f"Ydl.Pmm.dll not found: {dll}"
out.mkdir(parents=True, exist_ok=False)

CPU_ENV = dict(os.environ, YDL_RENDERER="cpu")
WHITE_BMP = bitmap((255, 255, 255))


# =====================================================================
# Shared helpers: CLI, JSON, math, PMX 2.0 builder & PMM 0002 parser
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


def close(a: float, b: float, eps: float = 1e-3):
    assert abs(a - b) <= eps, (a, b, eps)


def vec_close(a, b, eps: float = 1e-4):
    assert len(a) == len(b) == 3, (a, b)
    for x, y in zip(a, b, strict=True):
        assert abs(x - y) <= eps, (a, b, eps)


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


def v_dot(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def v_cross(a, b):
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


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


def verify_linked_track(keys: list[dict]):
    assert len(keys) >= 1 and keys[0]["frame"] == 0, keys
    for i, k in enumerate(keys):
        if i > 0:
            assert keys[i - 1]["frame"] < k["frame"], keys
            assert k["previousIndex"] == keys[i - 1]["objectIndex"], (i, keys)
        expected_next = 0 if i + 1 == len(keys) else keys[i + 1]["objectIndex"]
        assert k["nextIndex"] == expected_next, (i, keys)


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
    materials: list[tuple[str, tuple[float, float, float], int, int, int]] | None = None,
    bones: list[tuple[str, str, tuple[float, float, float], int, int, int, bytes]],
    morphs: list[tuple] = (),
) -> bytes:
    """Build a valid PMX 2.0 binary (UTF-8, uint16 vertex indices, int8 bone/tex/mat/morph/rb indices).
    Supports both IndexedTailPosition (flag 0x0001 -> 1-byte tail bone index -1) and offset tail (3 floats)."""
    assert len(vertices) < 65535 and len(bones) < 127
    if materials is None:
        tex_idx = 0 if textures else -1
        materials = [("mat0", (0.75, 0.72, 0.68), 0x0D, tex_idx, len(faces) * 3)]

    data = bytearray()
    # globals: encoding=1 (UTF-8), addUV=0, vertIdx=2, texIdx=1, matIdx=1, boneIdx=1, morphIdx=1, rbIdx=1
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
        if flags & 0x0001:
            data += struct.pack("<3fbiHb", bx, by, bz, parent, layer, flags, -1) + extra
        else:
            data += struct.pack("<3fbiH3f", bx, by, bz, parent, layer, flags, 0.0, -0.5, 0.0) + extra

    data += integer(len(morphs))
    for morph_name, panel, morph_type, offsets in morphs:
        data += text(morph_name) + text("") + struct.pack("<BBi", panel, morph_type, len(offsets))
        if morph_type == 1:
            for vidx, dx, dy, dz in offsets:
                data += struct.pack("<H3f", vidx, dx, dy, dz)
        else:
            raise AssertionError(f"unsupported morph_type {morph_type}")

    # Display frames = 0, Rigid bodies = 0, Joints = 0
    data += integer(0) * 3
    return bytes(data)


def parse_pmm_model0_op_subjects(data: bytes) -> list[int]:
    """Independently parse Model 0's OutsideParentSubjectBoneIndices from raw PMM 0002 bytes."""
    assert data[:24] == b"Polygon Movie maker 0002", data[:24]
    pos = 30 + 16 + 7 + 1
    model_count = data[pos]
    pos += 1
    assert model_count >= 1
    pos += 1  # model index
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
    pos += 4
    return list(struct.unpack_from(f"<{op_count}i", data, pos))


def make_simple_box_pmx(name: str, bone_name: str = "root", xmin=-1.0, xmax=1.0, ymin=0.0, ymax=2.0, zmin=-1.0, zmax=1.0) -> bytes:
    verts, faces = box_geometry_uv(xmin, xmax, ymin, ymax, zmin, zmax, bone_idx=0)
    bones = [(bone_name, bone_name, (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")]
    return build_pmx(name=name, english_name=name, vertices=verts, faces=faces, bones=bones)


# =====================================================================
# SUITE 1 (Item 1): MMD 9.32 Outside-Parent Slots + Active-OP Enforcement
# =====================================================================
def suite_1_mmd932_outside_parents():
    d = out / "s1_op_slots"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # Synthetic PMX exercising every MMD 9.32 OP eligibility rule:
    # 0: root      (0x001f: IndexedTail|Rotate|Translate|Visible|Control)   -> IN OP slots
    # 1: movable   (0x001f: movable+operable pure-FK bone)                  -> IN OP slots
    # 2: hiddenMov (0x0016: Rotate|Translate|Control, NO Visible)           -> EXCLUDED
    # 3: fixedMov  (0x041e: Translate|Visible|Control|FixedAxis)            -> EXCLUDED
    # 4: ikLink    (0x001f: referenced in ikCtrl IK link list!)             -> EXCLUDED
    # 5: ikTarget  (0x001a: Rotate|Visible|Control, NO Translate)           -> EXCLUDED
    # 6: ikCtrl    (0x003e: Rotate|Translate|Visible|Control|Ik)            -> IN OP slots
    # 7: deformOp  (0x2002: Rotate|DeformOuterParent ONLY)                  -> IN OP slots
    verts_r, faces_r = box_geometry_uv(-0.8, 0.8, 0.0, 9.0, -0.5, 0.5, bone_idx=0)
    base_m = len(verts_r)
    verts_m, faces_m_raw = box_geometry_uv(-0.4, 0.4, 9.6, 10.4, -0.4, 0.4, bone_idx=1)
    faces_m = [(a + base_m, b + base_m, c + base_m) for a, b, c in faces_m_raw]
    bones = [
        ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001F, b""),
        ("movable", "movable", (0.0, 10.0, 0.0), 0, 0, 0x001F, b""),
        ("hiddenMov", "hidden", (0.0, 5.0, 0.0), 0, 0, 0x0016, b""),
        ("fixedMov", "fixed", (1.0, 5.0, 0.0), 0, 0, 0x041E, struct.pack("<3f", 0.0, 0.0, 1.0)),
        ("ikLink", "ikLink", (0.5, 4.0, 0.0), 0, 0, 0x001F, b""),
        ("ikTarget", "ikTarget", (0.5, 0.5, 0.0), 4, 0, 0x001A, b""),
        ("ikCtrl", "ikCtrl", (0.5, 0.5, 0.0), 0, 1, 0x003E, struct.pack("<bifibB", 5, 20, 1.0, 1, 4, 0)),
        ("deformOp", "deformOp", (-1.0, 8.0, 0.0), 0, 0, 0x2002, struct.pack("<i", 0)),
    ]
    (d / "rig.pmx").write_bytes(build_pmx(
        name="OpMatrixRig",
        english_name="OpMatrixRig",
        vertices=verts_r + verts_m,
        faces=faces_r + faces_m,
        bones=bones,
    ))
    (d / "host.pmx").write_bytes(make_simple_box_pmx("OpHost", "hostRoot"))

    # 1a. Default init-pmm -> exact MMD 9.32 slots [-1, 0, 1, 6, 7]
    pmm_def = d / "default_op.pmm"
    res_def = cli(
        "init-pmm",
        save_json(d / "rec_def.json", dict(
            codepage=932,
            endFrame=40,
            seedEndFrameKeys=True,
            actors=[dict(path="rig.pmx"), dict(path="host.pmx")],
        )),
        pmm_def,
    )
    assert res_def["actors"][0]["outsideParentCount"] == 5, res_def["actors"][0]
    assert parse_pmm_model0_op_subjects(pmm_def.read_bytes()) == [-1, 0, 1, 6, 7]

    # 1b. Explicit outsideParentSubjects: ["model", "movable", 0] and []
    pmm_custom = d / "custom_op.pmm"
    res_custom = cli(
        "init-pmm",
        save_json(d / "rec_custom.json", dict(
            codepage=932,
            endFrame=20,
            actors=[dict(path="rig.pmx", outsideParentSubjects=["model", "movable", 0])],
        )),
        pmm_custom,
    )
    assert res_custom["actors"][0]["outsideParentCount"] == 3, res_custom["actors"][0]
    assert parse_pmm_model0_op_subjects(pmm_custom.read_bytes()) == [-1, 1, 0]

    pmm_empty = d / "empty_op.pmm"
    res_empty = cli(
        "init-pmm",
        save_json(d / "rec_empty.json", dict(
            codepage=932,
            endFrame=20,
            actors=[dict(path="rig.pmx", outsideParentSubjects=[])],
        )),
        pmm_empty,
    )
    assert res_empty["actors"][0]["outsideParentCount"] == 0, res_empty["actors"][0]
    assert parse_pmm_model0_op_subjects(pmm_empty.read_bytes()) == []

    # 1c. Negative outsideParentSubjects rejections
    for label, subjects, expected_err in [
        ("dup_model", ["model", "-1"], "duplicate subject"),
        ("dup_bone", ["movable", 1], "duplicate subject"),
        ("oor_high", [99], "bone index out of range"),
        ("oor_low", [-2], "bone index out of range"),
        ("unknown_name", ["NoSuchBone"], "unknown bone"),
        ("non_int_float", [1.5], "must be an integer bone index or bone name"),
        ("non_int_bool", [True], "must be an integer bone index or bone name"),
    ]:
        cli(
            "init-pmm",
            save_json(d / f"rec_neg_{label}.json", dict(
                codepage=932,
                endFrame=10,
                actors=[dict(path="rig.pmx", outsideParentSubjects=subjects)],
            )),
            d / f"neg_{label}.pmm",
            error=expected_err,
        )

    # 1d. m0/state attaching & detaching standard 0x001f bone, "model", "-1", and ground (-2, -1)
    scope_st = save_json(
        d / "scope_st.json",
        dict(actor=0, start=0, end=50, tracks=["m0/b1", "m0/state"], locks=[]),
    )
    book0 = d / "st0.ydlp"
    cli("import", pmm_def, 932, scope_st, book0)
    fb0 = cli("feedback", "summary", book0)["data"]

    req_st1 = save_json(
        d / "req_st1.json",
        dict(
            revision=fb0["revision"],
            actor=0,
            modelSha256=fb0["modelSha256"],
            sampleBudget=10000,
            operations=[
                dict(
                    track="m0/state",
                    action="upsert",
                    keys=[
                        dict(frame=10, outsideParents={"movable": dict(model=1, bone=0), "model": dict(model=-2, bone=-1)}),
                        dict(frame=20, outsideParents={"-1": dict(model=1, bone=0), "movable": None}),
                        dict(frame=30, outsideParents={"-1": None, "movable": dict(model=-2, bone=-1)}),
                    ],
                )
            ],
        ),
    )
    prev_st1 = cli("splice-preview", book0, req_st1)
    book1 = d / "st1.ydlp"
    cli("splice-apply", book0, req_st1, prev_st1["token"], book1)
    exp_st1 = d / "st1.pmm"
    exp_st1_info = cli("export", book1, exp_st1)
    st_by_f = {k["frame"]: k["state"]["parents"] for k in track_keys(exp_st1_info["timing"], "m0/state")}
    u = dict(modelIndex=-1, boneIndex=-1)
    gnd = dict(modelIndex=-2, boneIndex=-1)
    h0 = dict(modelIndex=1, boneIndex=0)
    # Slots order: [0:-1, 1:root(0), 2:movable(1), 3:ikCtrl(6), 4:deformOp(7)]
    assert st_by_f[0] == [u, u, u, u, u], st_by_f[0]
    assert st_by_f[10] == [gnd, u, h0, u, u], st_by_f[10]
    assert st_by_f[20] == [h0, u, u, u, u], st_by_f[20]
    assert st_by_f[30] == [u, u, gnd, u, u], st_by_f[30]
    undo_st1 = d / "st1_undo.ydlp"
    cli("undo", book1, prev_st1["token"], undo_st1)
    assert undo_st1.read_bytes() == book0.read_bytes()

    # 1e. Unattached 0x001f bone (m0/b1) IS spliceable (insert/append/upsert/bakeSparse) AND FK-solvable
    # Splice insert at frame 10, upsert at frame 15, append at frame 42
    req_ins = save_json(
        d / "req_unattached_ins.json",
        dict(
            revision=fb0["revision"],
            actor=0,
            modelSha256=fb0["modelSha256"],
            sampleBudget=10000,
            operations=[dict(track="m0/b1", action="insert", frame=10, value=15.0)],
        ),
    )
    prev_ins = cli("splice-preview", book0, req_ins)
    book_ins = d / "unattached_ins.ydlp"
    cli("splice-apply", book0, req_ins, prev_ins["token"], book_ins)

    fb_ins = cli("feedback", "summary", book_ins)["data"]
    req_up = save_json(
        d / "req_unattached_up.json",
        dict(
            revision=fb_ins["revision"],
            actor=0,
            modelSha256=fb_ins["modelSha256"],
            sampleBudget=10000,
            operations=[dict(track="m0/b1", action="upsert", frame=15, position=[0.2, 0.0, 0.0])],
        ),
    )
    prev_up = cli("splice-preview", book_ins, req_up)
    book_up = d / "unattached_up.ydlp"
    cli("splice-apply", book_ins, req_up, prev_up["token"], book_up)

    fb_up = cli("feedback", "summary", book_up)["data"]
    req_app = save_json(
        d / "req_unattached_app.json",
        dict(
            revision=fb_up["revision"],
            actor=0,
            modelSha256=fb_up["modelSha256"],
            sampleBudget=10000,
            operations=[dict(track="m0/b1", action="append", frame=42, position=[0.0, 0.0, 0.0])],
        ),
    )
    prev_app = cli("splice-preview", book_up, req_app)
    book_app = d / "unattached_app.ydlp"
    cli("splice-apply", book_up, req_app, prev_app["token"], book_app)

    # FK solve + bakeSparse on unattached 0x001f bone m0/b1 (gaze toward targetWorld)
    gaze_dir = q_rot(q_axis_vec((0.0, 1.0, 0.0), 25.0), (0.0, 0.0, 1.0))
    gaze_target = list(v_add((0.0, 10.0, 0.0), v_scale(gaze_dir, 10.0)))
    solve_req_unattached = save_json(
        d / "solve_unattached.json",
        dict(
            revision=cli("info", book0)["revision"],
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
            bakeSparse=True,
        ),
    )
    prev_sol_un = cli("solve-preview", book0, solve_req_unattached)
    assert prev_sol_un["audit"]["peakError"] < 0.1, prev_sol_un["audit"]
    assert prev_sol_un["bake"]["addedKeys"] > 0, prev_sol_un["bake"]
    book_sol_un = d / "solved_unattached.ydlp"
    cli("solve-apply", book0, solve_req_unattached, prev_sol_un["token"], book_sol_un)

    # 1f. Actively attaching m0/b1 OR whole-model -1 in solve window rejects solve-preview AND legacy splice insert!
    for act_label, op_dict in [
        ("active_bone_op", {"movable": dict(model=1, bone=0)}),
        ("active_whole_model_op", {"model": dict(model=-2, bone=-1)}),
    ]:
        pmm_act = d / f"{act_label}.pmm"
        cli(
            "init-pmm",
            save_json(d / f"rec_{act_label}.json", dict(
                codepage=932,
                endFrame=20,
                seedEndFrameKeys=True,
                actors=[
                    dict(
                        path="rig.pmx",
                        boneKeys=[dict(bone="movable", frame=f) for f in (2, 3, 4, 5, 6)],
                        stateKeys=[dict(frame=1, outsideParents=op_dict)],
                    ),
                    dict(path="host.pmx"),
                ],
            )),
            pmm_act,
        )
        book_act = d / f"{act_label}.ydlp"
        scope_act = save_json(d / f"scope_{act_label}.json", dict(actor=0, start=0, end=21, tracks=["m0/b1"], locks=[]))
        cli("import", pmm_act, 932, scope_act, book_act)
        fb_act = cli("feedback", "summary", book_act)["data"]

        # solve-preview strictly rejects with "unsupported outside parents or physics"
        cli(
            "solve-preview",
            book_act,
            save_json(d / f"solve_{act_label}.json", dict(
                revision=fb_act["revision"],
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
            )),
            error="unsupported outside parents or physics",
        )
        # legacy splice insert strictly rejects with "outside-parent subject"
        cli(
            "splice-preview",
            book_act,
            save_json(d / f"splice_{act_label}.json", dict(
                revision=fb_act["revision"],
                actor=0,
                modelSha256=fb_act["modelSha256"],
                sampleBudget=10000,
                operations=[dict(track="m0/b1", action="insert", frame=10, value=15.0)],
            )),
            error="outside-parent subject",
        )

    # 1g. detach succeeds when PMM has inactive -1 whole-model slot (slot 0) alongside actively attached bone slot (slot 2)
    pmm_det = d / "detach_inactive_m1.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec_det.json", dict(
            codepage=932,
            endFrame=16,
            seedEndFrameKeys=True,
            actors=[
                dict(
                    path="rig.pmx",
                    boneKeys=[dict(bone="movable", frame=f) for f in range(9, 15)],
                    stateKeys=[
                        dict(frame=5, outsideParents={"movable": dict(model=1, bone=0)}),
                        dict(frame=10, outsideParents={"movable": dict(model=1, bone=0)}),
                        dict(frame=14, outsideParents={"movable": None}),
                    ],
                ),
                dict(
                    path="host.pmx",
                    boneKeys=[
                        dict(bone="hostRoot", frame=16, position=[3.2, 1.6, 0.0], rotationDeg=[0.0, 0.0, 32.0]),
                    ],
                ),
            ],
        )),
        pmm_det,
    )
    assert parse_pmm_model0_op_subjects(pmm_det.read_bytes()) == [-1, 0, 1, 6, 7]
    scope_det = save_json(
        d / "scope_det.json",
        dict(actor=0, start=0, end=20, tracks=["m0/b1"], outsideParentSlots=[2], locks=[]),
    )
    book_det = d / "det.ydlp"
    cli("import", pmm_det, 932, scope_det, book_det)
    info_det = cli("info", book_det)
    req_det = save_json(
        d / "req_det.json",
        dict(
            revision=info_det["revision"],
            actor=0,
            modelSha256=info_det["dependencies"]["rig.pmx"],
            slot=2,
            bone=1,
            parentActor=1,
            parentBone=0,
            frame=10,
            end=14,
            maxFrames=30,
        ),
    )
    prev_det = cli("detach-preview", book_det, req_det)
    book_det_out = d / "det_released.ydlp"
    assert cli("detach-apply", book_det, req_det, prev_det["token"], book_det_out) == prev_det
    exp_det = d / "det_released.pmm"
    exp_det_info = cli("export", book_det_out, exp_det)
    st_det = {k["frame"]: k["state"]["parents"] for k in track_keys(exp_det_info["timing"], "m0/state")}
    assert st_det[10][0] == u and st_det[10][2] == u, st_det[10]

    # Negative control for detach: actively attaching slot 0 (-1 whole-model) rejects detach-preview!
    pmm_det_bad = d / "detach_active_m1.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec_det_bad.json", dict(
            codepage=932,
            endFrame=16,
            seedEndFrameKeys=True,
            actors=[
                dict(
                    path="rig.pmx",
                    boneKeys=[dict(bone="movable", frame=f) for f in range(9, 15)],
                    stateKeys=[
                        dict(frame=5, outsideParents={"model": dict(model=-2, bone=-1), "movable": dict(model=1, bone=0)}),
                        dict(frame=10, outsideParents={"model": dict(model=-2, bone=-1), "movable": dict(model=1, bone=0)}),
                        dict(frame=14, outsideParents={"movable": None}),
                    ],
                ),
                dict(path="host.pmx"),
            ],
        )),
        pmm_det_bad,
    )
    book_det_bad = d / "det_bad.ydlp"
    cli("import", pmm_det_bad, 932, scope_det, book_det_bad)
    info_det_bad = cli("info", book_det_bad)
    cli(
        "detach-preview",
        book_det_bad,
        save_json(d / "req_det_bad.json", dict(
            revision=info_det_bad["revision"],
            actor=0,
            modelSha256=info_det_bad["dependencies"]["rig.pmx"],
            slot=2,
            bone=1,
            parentActor=1,
            parentBone=0,
            frame=10,
            end=14,
            maxFrames=30,
        )),
        error="invalid OP subject",
    )

    passed("Suite 1 (Item 1): MMD 9.32 OP slots, custom/negative init-pmm, m0/state model/-1/ground, active-OP enforcement & detach")


# =====================================================================
# SUITE 2 (Item 2): LocalAxis Multi-Axis FK, localAxis Exposure, Ergonomic Gaze,
#                   Safe JSON Diagnostics & Single-Axis Multi-Axis Neighbors
# =====================================================================
def suite_2_local_axis_and_fk_ergonomics():
    d = out / "s2_local_axis"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    HEAD_PIVOT = (0.0, 13.0, 0.0)
    ARM_PIVOT = (-1.2, 11.5, 0.0)
    PLAIN_PIVOT = (1.2, 11.5, 0.0)

    PERM_LX = (0.0, 1.0, 0.0)
    PERM_LZ = (0.0, 0.0, 1.0)
    OBL_LX = (-0.7358, -0.6767, 0.0271)
    OBL_LZ = (0.0200, 0.0184, 0.9996)

    def expected_ortho_basis(lx_raw, lz_raw):
        lx = v_norm(lx_raw)
        lz_r = v_norm(lz_raw)
        ly = v_norm(v_cross(lz_r, lx))
        lz = v_norm(v_cross(lx, ly))
        return lx, ly, lz

    def make_local_axis_pmx(*, head_local=(PERM_LX, PERM_LZ), head_fixed=False):
        v0, f0 = box_geometry_uv(-0.8, 0.8, 0.0, 12.0, -0.5, 0.5, bone_idx=0)
        b1 = len(v0)
        v1, f1r = box_geometry_uv(-0.6, 0.6, 12.5, 13.8, -0.6, 0.6, bone_idx=1)
        f1 = [(a + b1, b + b1, c + b1) for a, b, c in f1r]
        b2 = b1 + len(v1)
        v2, f2r = box_geometry_uv(-1.6, -0.8, 10.5, 12.0, -0.3, 0.3, bone_idx=2)
        f2 = [(a + b2, b + b2, c + b2) for a, b, c in f2r]
        b3 = b2 + len(v2)
        v3, f3r = box_geometry_uv(0.8, 1.6, 10.5, 12.0, -0.3, 0.3, bone_idx=3)
        f3 = [(a + b3, b + b3, c + b3) for a, b, c in f3r]

        head_flags = 0x001A
        head_extra = b""
        if head_fixed:
            head_flags |= 0x0400
            head_extra += struct.pack("<3f", 0.0, 1.0, 0.0)
        if head_local is not None:
            head_flags |= 0x0800
            head_extra += struct.pack("<6f", *head_local[0], *head_local[1])

        bones = [
            ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
            ("head", "head", HEAD_PIVOT, 0, 0, head_flags, head_extra),
            ("arm", "arm", ARM_PIVOT, 0, 0, 0x081A, struct.pack("<6f", *OBL_LX, *OBL_LZ)),
            ("plain", "plain", PLAIN_PIVOT, 0, 0, 0x001A, b""),
        ]
        return build_pmx(
            name="LocalAxisRig",
            english_name="LocalAxisRig",
            vertices=v0 + v1 + v2 + v3,
            faces=f0 + f1 + f2 + f3,
            bones=bones,
        )

    pmx_path = d / "rig.pmx"
    pmx_path.write_bytes(make_local_axis_pmx())
    pmm_path = d / "scene.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec.json", dict(
            codepage=932,
            endFrame=12,
            seedEndFrameKeys=True,
            actors=[dict(
                path="rig.pmx",
                boneKeys=[dict(bone="head", frame=f) for f in range(1, 10)],
            )],
        )),
        pmm_path,
    )

    # 2a. inspect, bindings & observe expose localAxis ONLY on LocalAxis bones
    insp = cli("inspect", pmm_path, 932)
    bnds = cli("bindings", pmm_path, 932)
    insp_bones = insp["actors"][0]["bones"]
    assert [r["binding"] for r in bnds["actors"][0]["bones"]] == insp_bones

    assert "localAxis" not in insp_bones[0], insp_bones[0]
    assert "localAxis" not in insp_bones[3], insp_bones[3]

    perm_x, perm_y, perm_z = expected_ortho_basis(PERM_LX, PERM_LZ)
    assert "localAxis" in insp_bones[1], insp_bones[1]
    vec_close(insp_bones[1]["localAxis"]["x"], perm_x, 1e-5)
    vec_close(insp_bones[1]["localAxis"]["y"], perm_y, 1e-5)
    vec_close(insp_bones[1]["localAxis"]["z"], perm_z, 1e-5)

    obl_x, obl_y, obl_z = expected_ortho_basis(OBL_LX, OBL_LZ)
    assert "localAxis" in insp_bones[2], insp_bones[2]
    vec_close(insp_bones[2]["localAxis"]["x"], obl_x, 1e-4)
    vec_close(insp_bones[2]["localAxis"]["y"], obl_y, 1e-4)
    vec_close(insp_bones[2]["localAxis"]["z"], obl_z, 1e-4)

    scope = save_json(
        d / "scope.json",
        dict(actor=0, start=0, end=13, tracks=["m0/b0", "m0/b1", "m0/b2", "m0/b3"], locks=[]),
    )
    book = d / "rig.ydlp"
    cli("import", pmm_path, 932, scope, book)

    obs = cli(
        "observe",
        book,
        save_json(d / "obs.json", dict(actor=0, tracks=["m0/b0", "m0/b1", "m0/b2", "m0/b3"], start=0, end=6)),
    )
    prof_by_id = {b["binding"]["id"]: b for b in obs["profile"]["bones"]}
    assert "localAxis" not in prof_by_id["m0/b0"]
    assert "localAxis" not in prof_by_id["m0/b3"]
    assert prof_by_id["m0/b1"]["localAxis"] == insp_bones[1]["localAxis"]
    assert prof_by_id["m0/b2"]["localAxis"] == insp_bones[2]["localAxis"]

    # 2b. Multi-axis gaze + targetWorld (OMITTING targetPoint and tolerance!) on permuted LocalAxis head
    # Local X = (0,1,0) (world +Y yaw), Local Y = (-1,0,0) (world -X pitch).
    # Compose q = Q(ly, 18 deg) * Q(lx, 25 deg).
    target_a0, target_a1 = 25.0, 18.0
    q_expected = q_norm(q_mul(q_axis_vec(perm_y, target_a1), q_axis_vec(perm_x, target_a0)))
    gaze_dir = q_rot(q_expected, (0.0, 0.0, 1.0))
    target_world = list(v_add(HEAD_PIVOT, v_scale(gaze_dir, 12.0)))

    rev = cli("info", book)["revision"]
    gaze_req = save_json(
        d / "gaze_req.json",
        dict(
            revision=rev,
            actor=0,
            start=3,
            end=6,
            mode="gaze",
            goal=dict(source="m0/b1", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, 1.0], targetWorld=target_world),
            joints=[
                dict(track="m0/b1", pmxIndex=1, axis="X", min=-80, max=80),
                dict(track="m0/b1", pmxIndex=1, axis="Y", min=-80, max=80),
            ],
            iterations=64,
            maxError=0.1,
            maxStep=60,
            maxAcceleration=120,
        ),
    )
    prev_gaze = cli("solve-preview", book, gaze_req)
    assert prev_gaze["audit"]["peakError"] < 0.1, prev_gaze["audit"]
    assert len(prev_gaze["changes"]) == 1 and prev_gaze["changes"][0]["action"] == "localQuaternion"
    m_x, m_y = prev_gaze["audit"]["motion"]
    close(m_x["angles"][1], target_a0, eps=0.05)
    close(m_y["angles"][1], target_a1, eps=0.05)

    book_gaze = d / "gaze_solved.ydlp"
    assert cli("solve-apply", book, gaze_req, prev_gaze["token"], book_gaze) == prev_gaze
    exp_gaze = d / "gaze_solved.pmm"
    cli("export", book_gaze, exp_gaze)
    fresh_gaze = d / "gaze_fresh.ydlp"
    cli("import", exp_gaze, 932, scope, fresh_gaze)
    obs_gaze = cli(
        "observe",
        fresh_gaze,
        save_json(d / "obs_gaze.json", dict(
            actor=0,
            tracks=["m0/b1"],
            start=3,
            end=6,
            detail=True,
            contact=dict(source="m0/b1", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, 1.0], targetWorld=target_world),
        )),
    )
    assert obs_gaze["contact"]["samples"][1]["gazeDegrees"] < 0.1, obs_gaze["contact"]
    undo_gaze = d / "gaze_undo.ydlp"
    cli("undo", book_gaze, prev_gaze["nextRevision"], undo_gaze)
    assert undo_gaze.read_bytes() == book.read_bytes()

    # 2c. Skewed LocalAxis -> "nonorthogonal PMX axes"; FixedAxis -> "unsupported local rotation controls"
    for label, kw, expected_err in [
        ("skewed", dict(head_local=((1.0, 0.0, 0.0), (0.5, 0.866, 0.0))), "nonorthogonal PMX axes"),
        ("fixed", dict(head_local=None, head_fixed=True), "unsupported local rotation controls"),
    ]:
        sd = d / f"neg_{label}"
        sd.mkdir()
        (sd / "white.bmp").write_bytes(WHITE_BMP)
        (sd / "rig.pmx").write_bytes(make_local_axis_pmx(**kw))
        spmm = sd / "scene.pmm"
        spmm.write_bytes(pmm_path.read_bytes())
        sbook = sd / "rig.ydlp"
        cli("import", spmm, 932, scope, sbook)
        srev = cli("info", sbook)["revision"]
        cli(
            "solve-preview",
            sbook,
            save_json(sd / "req.json", dict(
                revision=srev,
                actor=0,
                start=3,
                end=6,
                mode="gaze",
                goal=dict(source="m0/b1", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, 1.0], targetWorld=target_world),
                joints=[
                    dict(track="m0/b1", pmxIndex=1, axis="X", min=-80, max=80),
                    dict(track="m0/b1", pmxIndex=1, axis="Y", min=-80, max=80),
                ],
                iterations=32,
                maxError=0.1,
                maxStep=60,
                maxAcceleration=120,
            )),
            error=expected_err,
        )

    # 2d. contact mode omitting tolerance -> "missing contact tolerance"
    cli(
        "solve-preview",
        book,
        save_json(d / "neg_contact_notol.json", dict(
            revision=rev,
            actor=0,
            start=3,
            end=6,
            mode="contact",
            goal=dict(source="m0/b1", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, 1.0], targetBone="m0/b3", targetPoint=[0.0, 0.0, 0.0]),
            joints=[dict(track="m0/b1", pmxIndex=1, axis="X", min=-80, max=80)],
            iterations=16,
            maxError=0.05,
            maxStep=60,
            maxAcceleration=120,
        )),
        error="missing contact tolerance",
    )

    # 2e. External-mode (--pmx-map) safe JSON diagnostics (missing required fields & unmapped canary)
    vault_secret = "SecretVaultDirM8"
    vault = d / vault_secret
    vault.mkdir()
    (vault / "white.bmp").write_bytes(WHITE_BMP)
    ext_pmx = vault / "ext_rig.pmx"
    ext_pmx.write_bytes(pmx_path.read_bytes())

    ext_dir = d / "ext_run"
    ext_dir.mkdir()
    ext_pmm = ext_dir / "scene.pmm"
    ext_pmm.write_bytes(pmm_path.read_bytes())
    recs = {a["index"]: a["record"] for a in cli("assets", ext_pmm, 932)["actors"]}
    pmx_map = save_json(
        d / "SecretMapFileM8.json",
        dict(actors=[dict(actor=0, record=recs[0], file=str(ext_pmx))]),
    )
    ext_book = ext_dir / "ext.ydlp"
    canaries = (vault_secret.encode(), b"SecretMapFileM8", b"SecretCanaryProp")
    cli("--pmx-map", pmx_map, "import", ext_pmm, 932, scope, ext_book, canaries=canaries)
    ext_rev = cli("--pmx-map", pmx_map, "info", ext_book, canaries=canaries)["revision"]

    err_missing = cli(
        "--pmx-map", pmx_map, "solve-preview", ext_book,
        save_json(ext_dir / "missing_fields.json", dict(revision=ext_rev, actor=0, start=3, end=6, mode="gaze")),
        error="invalid project or request JSON",
        canaries=canaries,
    )
    msg_missing = err_missing["error"]
    assert msg_missing.startswith("invalid project or request JSON"), msg_missing
    assert "missing required properties" in msg_missing and "goal" in msg_missing and "joints" in msg_missing, msg_missing

    err_unmapped = cli(
        "--pmx-map", pmx_map, "solve-preview", ext_book,
        save_json(ext_dir / "unmapped_canary.json", dict(
            revision=ext_rev,
            actor=0,
            start=3,
            end=6,
            mode="gaze",
            SecretCanaryProp=1,
            goal=dict(source="m0/b1", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, 1.0], targetWorld=target_world),
            joints=[dict(track="m0/b1", pmxIndex=1, axis="X", min=-80, max=80)],
            iterations=16,
            maxError=0.1,
            maxStep=60,
            maxAcceleration=120,
        )),
        error="invalid project or request JSON",
        canaries=canaries,
    )
    assert err_unmapped["error"].startswith("invalid project or request JSON"), err_unmapped

    # 2f. Single-axis FK solve with multi-axis neighbor keys at start-1 and end
    # Bone 3 ("plain") at (1.2, 11.5, 0): neighbors at frame 2 & 6 are multi-axis Q(Z, 20) * Q(Y, 15);
    # interior frames 3, 4, 5 are single-axis Q(Y, 10).
    q_multi_nb = list(q_norm(q_mul(q_axis_vec((0.0, 0.0, 1.0), 20.0), q_axis_vec((0.0, 1.0, 0.0), 15.0))))
    q_y10 = list(q_axis_vec((0.0, 1.0, 0.0), 10.0))
    plain_gaze_dir = q_rot(q_axis_vec((0.0, 1.0, 0.0), 22.0), (0.0, 0.0, 1.0))
    plain_target = list(v_add(PLAIN_PIVOT, v_scale(plain_gaze_dir, 10.0)))

    pmm_nb = d / "neighbors.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec_nb.json", dict(
            codepage=932,
            endFrame=10,
            seedEndFrameKeys=True,
            actors=[dict(
                path="rig.pmx",
                boneKeys=[
                    dict(bone="plain", frame=2, rotationQuat=q_multi_nb),
                    dict(bone="plain", frame=3, rotationQuat=q_y10),
                    dict(bone="plain", frame=4, rotationQuat=q_y10),
                    dict(bone="plain", frame=5, rotationQuat=q_y10),
                    dict(bone="plain", frame=6, rotationQuat=q_multi_nb),
                ],
            )],
        )),
        pmm_nb,
    )
    book_nb = d / "neighbors.ydlp"
    cli("import", pmm_nb, 932, scope, book_nb)
    rev_nb = cli("info", book_nb)["revision"]

    nb_req_base = dict(
        revision=rev_nb,
        actor=0,
        start=3,
        end=6,
        mode="gaze",
        goal=dict(source="m0/b3", point=[0.0, 0.0, 0.0], axis=[0.0, 0.0, 1.0], targetWorld=plain_target),
        joints=[dict(track="m0/b3", pmxIndex=3, axis="Y", min=-60, max=60)],
        iterations=32,
        maxError=0.1,
        maxStep=45,
        maxAcceleration=90,
    )
    # Default (allowMultiAxisNeighbors omitted) rejects!
    cli("solve-preview", book_nb, save_json(d / "nb_default.json", nb_req_base), error="requires normalized single-axis FK keys")

    # allowMultiAxisNeighbors=true succeeds!
    req_nb_allow = save_json(d / "nb_allow.json", dict(nb_req_base, allowMultiAxisNeighbors=True))
    prev_nb = cli("solve-preview", book_nb, req_nb_allow)
    assert prev_nb["audit"]["peakError"] < 0.1, prev_nb["audit"]
    book_nb_sol = d / "neighbors_solved.ydlp"
    assert cli("solve-apply", book_nb, req_nb_allow, prev_nb["token"], book_nb_sol) == prev_nb
    exp_nb = d / "neighbors_solved.pmm"
    cli("export", book_nb_sol, exp_nb)
    undo_nb = d / "neighbors_undo.ydlp"
    cli("undo", book_nb_sol, prev_nb["nextRevision"], undo_nb)
    assert undo_nb.read_bytes() == book_nb.read_bytes()

    # Negative 1: Off-axis key INSIDE [3, 6) (at frame 4) STILL rejects even with allowMultiAxisNeighbors=true!
    pmm_nb_in = d / "neighbors_interior_off.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec_nb_in.json", dict(
            codepage=932,
            endFrame=10,
            seedEndFrameKeys=True,
            actors=[dict(
                path="rig.pmx",
                boneKeys=[
                    dict(bone="plain", frame=2, rotationQuat=q_multi_nb),
                    dict(bone="plain", frame=3, rotationQuat=q_y10),
                    dict(bone="plain", frame=4, rotationQuat=q_multi_nb),
                    dict(bone="plain", frame=5, rotationQuat=q_y10),
                    dict(bone="plain", frame=6, rotationQuat=q_multi_nb),
                ],
            )],
        )),
        pmm_nb_in,
    )
    book_nb_in = d / "neighbors_interior_off.ydlp"
    cli("import", pmm_nb_in, 932, scope, book_nb_in)
    rev_nb_in = cli("info", book_nb_in)["revision"]
    cli(
        "solve-preview",
        book_nb_in,
        save_json(d / "nb_in_req.json", dict(nb_req_base, revision=rev_nb_in, allowMultiAxisNeighbors=True)),
        error="requires normalized single-axis FK keys",
    )

    # Negative 2: Non-unit neighbor quaternion at frame 2 STILL rejects even with allowMultiAxisNeighbors=true!
    insp_nb = cli("inspect", pmm_nb, 932)
    f2_off = next(k["offset"] for k in track_keys(insp_nb["timing"], "m0/b3") if k["frame"] == 2)
    bad_nb_bytes = bytearray(pmm_nb.read_bytes())
    # Extra bone keyframe: objectIndex(4) + frame(4) + prev(4) + next(4) + interp(16) + pos(12) = offset + 44
    struct.pack_into("<4f", bad_nb_bytes, f2_off + 44, 1.0, 1.0, 1.0, 1.0)
    pmm_nb_nonunit = d / "neighbors_nonunit.pmm"
    pmm_nb_nonunit.write_bytes(bad_nb_bytes)
    book_nb_nonunit = d / "neighbors_nonunit.ydlp"
    cli("import", pmm_nb_nonunit, 932, scope, book_nb_nonunit)
    rev_nb_nonunit = cli("info", book_nb_nonunit)["revision"]
    cli(
        "solve-preview",
        book_nb_nonunit,
        save_json(d / "nb_nonunit_req.json", dict(nb_req_base, revision=rev_nb_nonunit, allowMultiAxisNeighbors=True)),
        error="requires normalized single-axis FK keys",
    )

    passed("Suite 2 (Item 2): LocalAxis FK solve & exposure, ergonomic gaze+targetWorld, safe JSON diagnostics & allowMultiAxisNeighbors")


# =====================================================================
# SUITE 3 (Item 3): splice action="cut" Auto-Sync to scope.cuts + Multi-Cut Batching
# =====================================================================
def suite_3_camera_cut_autosync_and_batch():
    d = out / "s3_cut_sync"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)
    (d / "actor.pmx").write_bytes(make_simple_box_pmx("CutActor", "root", -1.0, 1.0, 0.0, 12.0, -0.5, 0.5))

    pmm = d / "scene.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec.json", dict(
            codepage=932,
            endFrame=90,
            seedEndFrameKeys=True,
            actors=[dict(path="actor.pmx")],
            camera=dict(
                lookAt=[0.0, 6.0, 0.0],
                angleDeg=[0.0, 0.0, 0.0],
                distance=-30.0,
                fov=35,
                perspective=True,
                keys=[
                    dict(frame=0, distance=-30.0, fov=35),
                    dict(frame=5, distance=-30.0, fov=35),
                    dict(frame=6, distance=-24.0, fov=40),
                    dict(frame=90, distance=-36.0, fov=32),
                ],
            ),
        )),
        pmm,
    )
    # Pre-existing declared cut at frame 5
    scope = save_json(
        d / "scope.json",
        dict(actor=0, start=0, end=91, tracks=["m0/b0", "camera"], locks=[], cuts=[5]),
    )
    book0 = d / "c0.ydlp"
    cli("import", pmm, 932, scope, book0)

    def rev_of(proj: Path) -> str:
        return cli("info", proj)["revision"]

    # 3a. Single action="cut" at frame 30 -> auto-declares into scope.cuts
    req_single = save_json(
        d / "req_single_cut.json",
        dict(
            revision=rev_of(book0),
            sampleBudget=10000,
            operations=[
                dict(
                    track="camera",
                    action="cut",
                    frame=30,
                    **{
                        "from": dict(lookAt=[0.0, 6.0, 0.0], distance=-34.0, fov=36),
                        "to": dict(lookAt=[0.0, 6.0, 0.0], distance=-18.0, fov=24),
                    },
                )
            ],
        ),
    )
    p_single = cli("splice-preview", book0, req_single)
    assert p_single["report"]["cutsAdded"] == [30], p_single["report"]
    assert p_single["report"]["scopeCuts"] == [5, 30], p_single["report"]
    book1 = d / "c1.ydlp"
    app_single = cli("splice-apply", book0, req_single, p_single["token"], book1)
    assert app_single["report"]["cutsAdded"] == [30] and app_single["report"]["scopeCuts"] == [5, 30]

    fb1 = cli("feedback", "summary", book1)["data"]
    pair_by_left = {cp["left"]: cp["source"] for cp in fb1["cutPairs"]}
    assert pair_by_left[5] == "declared" and pair_by_left[30] == "declared", fb1["cutPairs"]

    cam1 = cli(
        "camera",
        book1,
        save_json(d / "cam1.json", dict(
            actor=0,
            start=29,
            end=33,
            points=[dict(name="center", bone="m0/b0", local=[0.0, 6.0, 0.0])],
            verifyFrames=[30, 31],
        )),
    )
    assert cam1["cuts"] == [5, 30], cam1["cuts"]
    mids1 = {s["frame"] for s in cam1["midpoints"]}
    assert 30.5 not in mids1 and 29.5 in mids1 and 31.5 in mids1, mids1

    # Undo removes cut 30 while preserving pre-existing scope.cuts == [5]
    book0_undo = d / "c0_undo.ydlp"
    cli("undo", book1, p_single["token"], book0_undo)
    assert book0_undo.read_bytes() == book0.read_bytes()
    fb0_undo = cli("feedback", "summary", book0_undo)["data"]
    assert fb0_undo["cuts"] == [5], fb0_undo

    # 3a-ii. Chain splice cut -> retime-apply -> undo -> undo (Workspace.Open remaps auto-declared cut cleanly)
    # Stretch [20, 40) from 20 -> 40 frames (2x slower): cut (30, 31) stays welded and remaps to (41, 42)!
    req_rt = save_json(d / "req_cut_retime.json", dict(start=20, end=40, length=40))
    p_rt = cli("retime-preview", book1, req_rt)
    assert p_rt["scope"]["cuts"] == [5, 41], p_rt["scope"]
    assert p_rt["report"]["cuts"] == [
        {"from": [5, 6], "to": [5, 6]},
        {"from": [30, 31], "to": [41, 42]},
    ], p_rt["report"]["cuts"]
    book1_rt = d / "c1_retimed.ydlp"
    assert cli("retime-apply", book1, req_rt, p_rt["token"], book1_rt) == p_rt

    fb_rt = cli("feedback", "summary", book1_rt)["data"]
    pair_rt = {cp["left"]: cp["source"] for cp in fb_rt["cutPairs"]}
    assert fb_rt["cuts"] == [5, 41] and pair_rt[5] == "declared" and pair_rt[41] == "declared", fb_rt
    cam_rt = cli(
        "camera",
        book1_rt,
        save_json(d / "cam_rt.json", dict(
            actor=0,
            start=40,
            end=44,
            points=[dict(name="center", bone="m0/b0", local=[0.0, 6.0, 0.0])],
            verifyFrames=[41, 42],
        )),
    )
    assert cam_rt["cuts"] == [5, 41], cam_rt["cuts"]
    mids_rt = {s["frame"] for s in cam_rt["midpoints"]}
    assert 41.5 not in mids_rt and 40.5 in mids_rt and 42.5 in mids_rt, mids_rt

    # First undo reverts retime back to book1 (cuts == [5, 30]); second undo reverts cut back to book0 (cuts == [5])
    book1_rt_undo1 = d / "c1_rt_undo1.ydlp"
    cli("undo", book1_rt, p_rt["token"], book1_rt_undo1)
    assert book1_rt_undo1.read_bytes() == book1.read_bytes()
    assert cli("feedback", "summary", book1_rt_undo1)["data"]["cuts"] == [5, 30]
    book1_rt_undo2 = d / "c1_rt_undo2.ydlp"
    cli("undo", book1_rt_undo1, p_single["token"], book1_rt_undo2)
    assert book1_rt_undo2.read_bytes() == book0.read_bytes()
    assert cli("feedback", "summary", book1_rt_undo2)["data"]["cuts"] == [5]

    # 3b. declareCut=false writes (30, 31) WITHOUT modifying scope.cuts
    req_nodel = save_json(
        d / "req_no_declare.json",
        dict(
            revision=rev_of(book0),
            sampleBudget=10000,
            operations=[
                dict(
                    track="camera",
                    action="cut",
                    frame=30,
                    declareCut=False,
                    **{
                        "from": dict(lookAt=[0.0, 6.0, 0.0], distance=-34.0, fov=36),
                        "to": dict(lookAt=[0.0, 6.0, 0.0], distance=-18.0, fov=24),
                    },
                )
            ],
        ),
    )
    p_nodel = cli("splice-preview", book0, req_nodel)
    assert "cutsAdded" not in p_nodel["report"] and "scopeCuts" not in p_nodel["report"], p_nodel["report"]
    book_nodel = d / "c_nodel.ydlp"
    cli("splice-apply", book0, req_nodel, p_nodel["token"], book_nodel)
    exp_nodel = d / "c_nodel.pmm"
    exp_nodel_info = cli("export", book_nodel, exp_nodel)
    assert {30, 31}.issubset({k["frame"] for k in track_keys(exp_nodel_info["timing"], "camera")})
    fb_nodel = cli("feedback", "summary", book_nodel)["data"]
    pair_nodel = {cp["left"]: cp["source"] for cp in fb_nodel["cutPairs"]}
    assert pair_nodel[5] == "declared" and pair_nodel[30] == "inferred", pair_nodel
    cam_nodel = cli(
        "camera",
        book_nodel,
        save_json(d / "cam_nodel.json", dict(
            actor=0,
            start=29,
            end=33,
            points=[dict(name="center", bone="m0/b0", local=[0.0, 6.0, 0.0])],
        )),
    )
    assert cam_nodel["cuts"] == [5] and 30.5 in {s["frame"] for s in cam_nodel["midpoints"]}, cam_nodel

    # 3c. Batch multi-cut: 5 cuts at [10, 25, 40, 55, 70] (supplied unsorted!) in ONE atomic transaction
    batch_cuts = [
        dict(frame=40, **{"from": dict(distance=-40.0, fov=40), "to": dict(distance=-20.0, fov=26)}),
        dict(frame=10, **{"from": dict(distance=-28.0, fov=34), "to": dict(distance=-16.0, fov=22)}),
        dict(frame=70, distance=-46.0, fov=48),
        dict(frame=25, **{"from": dict(distance=-32.0, fov=38), "to": dict(distance=-19.0, fov=25)}),
        dict(frame=55, **{"from": dict(distance=-38.0, fov=42), "to": dict(distance=-22.0, fov=28)}),
    ]
    req_batch = save_json(
        d / "req_batch_cuts.json",
        dict(
            revision=rev_of(book0),
            sampleBudget=30000,
            operations=[dict(track="camera", action="cut", cuts=batch_cuts)],
        ),
    )
    p_batch = cli("splice-preview", book0, req_batch)
    assert p_batch["report"]["cutsAdded"] == [10, 25, 40, 55, 70], p_batch["report"]
    assert p_batch["report"]["scopeCuts"] == [5, 10, 25, 40, 55, 70], p_batch["report"]
    book_batch = d / "c_batch.ydlp"
    app_batch = cli("splice-apply", book0, req_batch, p_batch["token"], book_batch)
    assert app_batch == p_batch

    exp_batch = d / "c_batch.pmm"
    exp_batch_info = cli("export", book_batch, exp_batch)
    cam_keys = track_keys(exp_batch_info["timing"], "camera")
    verify_linked_track(cam_keys)
    assert [k["frame"] for k in cam_keys] == [0, 5, 6, 10, 11, 25, 26, 40, 41, 55, 56, 70, 71, 90], cam_keys

    obs_batch = cli(
        "observe",
        book_batch,
        save_json(d / "obs_batch.json", dict(actor=0, tracks=["camera"], start=0, end=75, detail=True)),
    )
    cs = {s["frame"]: s["pose"] for s in obs_batch["traces"][0]["samples"]}
    for f, d0, fv0, d1, fv1 in [
        (10, -28.0, 34.0, -16.0, 22.0),
        (25, -32.0, 38.0, -19.0, 25.0),
        (40, -40.0, 40.0, -20.0, 26.0),
        (55, -38.0, 42.0, -22.0, 28.0),
    ]:
        close(cs[f]["distance"], d0)
        close(cs[f]["fov"], fv0)
        close(cs[f + 1]["distance"], d1)
        close(cs[f + 1]["fov"], fv1)
    # Cut at 70 had no explicit `from`, so frame 70 stays interpolated from 56..90 while 71 jumps to (-46, 48)
    close(cs[71]["distance"], -46.0)
    close(cs[71]["fov"], 48.0)
    assert abs(cs[70]["distance"] - (-46.0)) > 5.0, (cs[70], cs[71])

    fb_batch = cli("feedback", "summary", book_batch)["data"]
    assert fb_batch["cuts"] == [5, 10, 25, 40, 55, 70], fb_batch
    assert all(cp["source"] == "declared" for cp in fb_batch["cutPairs"]), fb_batch["cutPairs"]

    # ONE undo reverts all 5 cuts + scope.cuts byte-exact!
    undo_batch = d / "c_batch_undo.ydlp"
    cli("undo", book_batch, p_batch["token"], undo_batch)
    assert undo_batch.read_bytes() == book0.read_bytes()

    # 3d. Negative tests
    fb0 = cli("feedback", "summary", book0)["data"]
    for label, op, expected_err in [
        ("cuts_plus_frame", dict(track="camera", action="cut", frame=20, cuts=[dict(frame=20, distance=-20.0)]), "conflicting camera cut fields"),
        ("empty_cuts", dict(track="camera", action="cut", cuts=[]), "invalid camera cuts"),
        ("dup_cut", dict(track="camera", action="cut", cuts=[dict(frame=20, distance=-20.0), dict(frame=20, distance=-25.0)]), "duplicate camera cut frame"),
        ("adj_cuts", dict(track="camera", action="cut", cuts=[dict(frame=20, distance=-20.0), dict(frame=21, distance=-25.0)]), "adjacent camera cuts"),
        ("adj_existing_hi", dict(track="camera", action="cut", frame=6, distance=-22.0), "adjacent camera cuts"),
        ("adj_existing_lo", dict(track="camera", action="cut", frame=4, distance=-22.0), "adjacent camera cuts"),
        ("cuts_on_upsert", dict(track="camera", action="upsert", frame=20, distance=-22.0, cuts=[dict(frame=20, distance=-22.0)]), "unexpected cut options"),
        ("declare_on_append", dict(track="camera", action="append", frame=95, distance=-22.0, declareCut=False), "unexpected cut options"),
        ("declare_on_bone", dict(track="m0/b0", action="upsert", frame=20, position=[0.1, 0.0, 0.0], declareCut=False), "unexpected cut options"),
        ("cuts_on_bone", dict(track="m0/b0", action="upsert", frame=20, position=[0.1, 0.0, 0.0], cuts=[dict(frame=20, distance=-22.0)]), "unexpected cut options"),
    ]:
        cli(
            "splice-preview",
            book0,
            save_json(d / f"neg_{label}.json", dict(
                revision=fb0["revision"],
                actor=0,
                modelSha256=fb0["modelSha256"],
                sampleBudget=10000,
                operations=[op],
            )),
            error=expected_err,
        )

    passed("Suite 3 (Item 3): splice cut auto-sync, declareCut=false, 5-cut atomic batch, undo & negative matrix")


# =====================================================================
# SUITE 4 (Item 4): camera Self-Occlusion Separation, ignoreActors/ignoreSelfActor & Subsampling
# =====================================================================
def suite_4_camera_occlusion_and_subsampling():
    d = out / "s4_camera"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # Subject m0: bone 0 (root), bone 1 (target at (0,10,0)), bone 2 (self-occluding flap at Z=-5)
    # Closed thin box guarantees opaque hit regardless of face winding.
    v_body, f_body = box_geometry_uv(-0.5, 0.5, 0.0, 4.0, 2.0, 3.0, bone_idx=0)
    b_flap = len(v_body)
    v_flap, f_flap_raw = box_geometry_uv(-2.0, 2.0, 8.0, 12.0, -5.2, -4.8, bone_idx=2)
    f_flap = [(a + b_flap, b + b_flap, c + b_flap) for a, b, c in f_flap_raw]
    (d / "subject.pmx").write_bytes(build_pmx(
        name="CamSubject",
        english_name="CamSubject",
        vertices=v_body + v_flap,
        faces=f_body + f_flap,
        bones=[
            ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
            ("target", "target", (0.0, 10.0, 0.0), 0, 0, 0x001E, b""),
            ("flap", "flap", (0.0, 10.0, -5.0), 0, 0, 0x001E, b""),
        ],
    ))
    # External obstacle m1: closed thin box at Z=-10
    v_obs, f_obs = box_geometry_uv(-2.0, 2.0, 8.0, 12.0, -10.2, -9.8, bone_idx=0)
    (d / "obstacle.pmx").write_bytes(build_pmx(
        name="CamObstacle",
        english_name="CamObstacle",
        vertices=v_obs,
        faces=f_obs,
        bones=[("blocker", "blocker", (0.0, 10.0, -10.0), -1, 0, 0x001E, b"")],
    ))

    # Frames 0..14: m0 flap at X=0 (self-occluded), m1 blocker at X=20 (clear).
    # Frames 15..29: m0 flap at X=20 (clear), m1 blocker at X=0 (environment-occluded).
    # Declared hard cut at frame 15.
    pmm = d / "scene.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec.json", dict(
            codepage=932,
            endFrame=29,
            seedEndFrameKeys=True,
            actors=[
                dict(
                    path="subject.pmx",
                    boneKeys=[
                        dict(bone="flap", frame=14, position=[0.0, 0.0, 0.0]),
                        dict(bone="flap", frame=15, position=[20.0, 0.0, 0.0]),
                        dict(bone="flap", frame=29, position=[20.0, 0.0, 0.0]),
                    ],
                ),
                dict(
                    path="obstacle.pmx",
                    initialBonePoses={"blocker": dict(position=[20.0, 0.0, 0.0])},
                    boneKeys=[
                        dict(bone="blocker", frame=14, position=[20.0, 0.0, 0.0]),
                        dict(bone="blocker", frame=15, position=[0.0, 0.0, 0.0]),
                        dict(bone="blocker", frame=29, position=[0.0, 0.0, 0.0]),
                    ],
                ),
            ],
            camera=dict(
                lookAt=[0.0, 10.0, 0.0],
                angleDeg=[0.0, 0.0, 0.0],
                distance=-25.0,
                fov=35,
                perspective=True,
                keys=[
                    dict(frame=0, lookAt=[0.0, 10.0, 0.0], distance=-25.0, fov=35),
                    dict(frame=15, lookAt=[0.0, 10.0, 0.0], distance=-25.0, fov=35),
                    dict(frame=16, lookAt=[0.0, 10.0, 0.0], distance=-22.0, fov=35),
                    dict(frame=29, lookAt=[0.0, 10.0, 0.0], distance=-22.0, fov=35),
                ],
            ),
        )),
        pmm,
    )
    scope = save_json(d / "scope.json", dict(actor=0, start=0, end=30, tracks=["camera"], locks=[], cuts=[15]))
    book = d / "cam.ydlp"
    cli("import", pmm, 932, scope, book)

    pts = [dict(name="target", bone="m0/b1", local=[0.0, 0.0, 0.0])]

    def cam_query(label: str, error: str | None = None, **kw):
        req = dict(actor=0, start=0, end=30, points=pts)
        req.update(kw)
        return cli("camera", book, save_json(d / f"q_{label}.json", req), error=error)

    LEGACY_COUNT_KEYS = {"views", "wallViews", "cast", "blocked", "uncertain", "clipped"}

    # 4a. Self-only window [0, 15) -> selfBlocked > 0, environmentBlocked == 0 (top-level; counts stays 6 legacy keys)
    r_self = cam_query("self_win", start=0, end=15)
    assert set(r_self["counts"].keys()) == LEGACY_COUNT_KEYS, r_self["counts"]
    assert r_self["selfBlocked"] > 0 and r_self["environmentBlocked"] == 0, (r_self["selfBlocked"], r_self["environmentBlocked"])
    assert r_self["counts"]["blocked"] == r_self["selfBlocked"], (r_self["counts"], r_self["selfBlocked"])
    pr_self = r_self["pointRanges"][0]
    assert pr_self["blocked"] == 15 and pr_self["selfBlocked"] == 15 and pr_self["environmentBlocked"] == 0, pr_self

    # 4b. External-obstacle window [15, 30) -> environmentBlocked > 0, selfBlocked == 0
    r_env = cam_query("env_win", start=15, end=30)
    assert set(r_env["counts"].keys()) == LEGACY_COUNT_KEYS, r_env["counts"]
    assert r_env["environmentBlocked"] > 0 and r_env["selfBlocked"] == 0, (r_env["selfBlocked"], r_env["environmentBlocked"])
    pr_env = r_env["pointRanges"][0]
    assert pr_env["blocked"] == 15 and pr_env["selfBlocked"] == 0 and pr_env["environmentBlocked"] == 15, pr_env

    # 4c. ignoreSelfActor=true -> selfBlocked == 0, [0..14] clear/available, [15..29] STILL environmentBlocked
    r_ig_self = cam_query("ignore_self", ignoreSelfActor=True)
    assert set(r_ig_self["counts"].keys()) == LEGACY_COUNT_KEYS, r_ig_self["counts"]
    assert r_ig_self["selfBlocked"] == 0 and r_ig_self["environmentBlocked"] > 0, (r_ig_self["selfBlocked"], r_ig_self["environmentBlocked"])
    pr_igs = r_ig_self["pointRanges"][0]
    assert pr_igs["selfBlocked"] == 0 and pr_igs["environmentBlocked"] == 15 and pr_igs["blocked"] == 15, pr_igs
    by_f_igs = {s["frame"]: s for s in r_ig_self["current"]}
    for f in range(0, 15):
        assert by_f_igs[f]["state"] == "available" and by_f_igs[f]["points"][0]["visibility"] == "clear", (f, by_f_igs[f])
    for f in range(15, 30):
        assert by_f_igs[f]["state"] == "blocked" and by_f_igs[f]["points"][0]["visibility"] == "blocked", (f, by_f_igs[f])

    # 4d. ignoreActors=[1] excludes obstacle while self-occlusion still counts; [0, 1] clears everything
    r_ig1 = cam_query("ignore_a1", ignoreActors=[1])
    assert set(r_ig1["counts"].keys()) == LEGACY_COUNT_KEYS, r_ig1["counts"]
    assert r_ig1["environmentBlocked"] == 0 and r_ig1["selfBlocked"] > 0, (r_ig1["selfBlocked"], r_ig1["environmentBlocked"])
    assert r_ig1["pointRanges"][0]["selfBlocked"] == 15 and r_ig1["pointRanges"][0]["environmentBlocked"] == 0
    r_ig01 = cam_query("ignore_a01", ignoreActors=[0, 1])
    assert set(r_ig01["counts"].keys()) == LEGACY_COUNT_KEYS, r_ig01["counts"]
    assert r_ig01["counts"]["blocked"] == 0 and r_ig01["selfBlocked"] == 0 and r_ig01["environmentBlocked"] == 0

    # 4e. Subsampling: step=5 across [0, 30) with cut at 15 (ignoreActors=[0,1] proves cut splits same-state ranges!)
    r_step = cam_query("step5", step=5, ignoreActors=[0, 1], verifyFrames=[0, 15])
    assert [s["frame"] for s in r_step["current"]] == [0, 5, 10, 15, 20, 25], r_step["current"]
    assert r_step["midpoints"] == [], r_step["midpoints"]
    assert r_step["sampling"]["frameStep"] == 5 and r_step["sampling"]["midpointStep"] is None, r_step["sampling"]
    assert r_step["verified"] == [0, 15], r_step["verified"]
    # Even though all 6 samples are "available", declared cut 15 splits [0,5,10,15] and [20,25] into 2 ranges!
    assert len(r_step["ranges"]) == 2, r_step["ranges"]
    assert (r_step["ranges"][0]["start"], r_step["ranges"][0]["samples"]) == (0, 4), r_step["ranges"]
    assert (r_step["ranges"][1]["start"], r_step["ranges"][1]["samples"]) == (20, 2), r_step["ranges"]

    # 4f. Subsampling: frames=[0, 12, 24]
    r_frames = cam_query("frames3", frames=[24, 0, 12], verifyFrames=[12])
    assert [s["frame"] for s in r_frames["current"]] == [0, 12, 24], r_frames["current"]
    assert r_frames["midpoints"] == [], r_frames["midpoints"]
    assert r_frames["sampling"]["frameStep"] is None and r_frames["sampling"]["midpointStep"] is None, r_frames["sampling"]
    assert r_frames["verified"] == [12], r_frames["verified"]

    # 4g. Negative tests
    cam_query("neg_both", error="mutually exclusive", step=5, frames=[0, 5])
    cam_query("neg_step0", error="invalid step", step=0)
    cam_query("neg_step_neg", error="invalid step", step=-1)
    cam_query("neg_frames_empty", error="invalid frames", frames=[])
    cam_query("neg_frames_dup", error="invalid frames", frames=[0, 0])
    cam_query("neg_frames_oor", error="invalid frames", frames=[0, 30])
    cam_query("neg_frames_neg", error="invalid frames", frames=[-1])
    cam_query("neg_ignore_bad", error="invalid ignored actor", ignoreActors=[99])
    cam_query("neg_ignore_dup", error="invalid ignored actor", ignoreActors=[0, 0])
    cam_query("neg_verify_step", error="invalid verification frame", step=5, verifyFrames=[3])
    cam_query("neg_verify_frames", error="invalid verification frame", frames=[0, 12, 24], verifyFrames=[5])

    passed("Suite 4 (Item 4): camera selfBlocked/environmentBlocked, ignoreSelfActor/ignoreActors, step/frames & negative matrix")


# =====================================================================
# SUITE 5 (Item 5): blend Multi-Actor Scope & Actor-Scoped Vertex Budget
# =====================================================================
def suite_5_blend_multi_actor_budget():
    d = out / "s5_blend"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    # Actor 0: Huge 12,000-vertex stage (4,000 disjoint triangles) with 1 Position morph
    stage_verts = []
    stage_faces = []
    for i in range(4000):
        x = (i % 100) * 0.5 - 25.0
        z = (i // 100) * 0.5 - 10.0
        v0 = len(stage_verts)
        stage_verts.append((x, 0.0, z, 0.0, 1.0, 0.0, 0.0, 0.0, 0))
        stage_verts.append((x + 0.2, 0.0, z, 0.0, 1.0, 0.0, 1.0, 0.0, 0))
        stage_verts.append((x, 0.0, z + 0.2, 0.0, 1.0, 0.0, 0.0, 1.0, 0))
        stage_faces.append((v0, v0 + 1, v0 + 2))
    assert len(stage_verts) == 12000
    (d / "stage.pmx").write_bytes(build_pmx(
        name="HugeStage",
        english_name="HugeStage",
        vertices=stage_verts,
        faces=stage_faces,
        bones=[("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")],
        morphs=[("StageShift", 3, 1, [(0, 0.0, 0.1, 0.0)])],
    ))

    # Actor 1: Compact 40-vertex morphable character (5 boxes x 8 verts = 40 verts) with 2 Position morphs
    char_verts = []
    char_faces = []
    for b in range(5):
        base = len(char_verts)
        bv, bf = box_geometry_uv(-0.5, 0.5, b * 2.0, b * 2.0 + 1.5, -0.5, 0.5, bone_idx=0)
        char_verts.extend(bv)
        char_faces.extend((x + base, y + base, z + base) for x, y, z in bf)
    assert len(char_verts) == 40
    (d / "char.pmx").write_bytes(build_pmx(
        name="CompactChar",
        english_name="CompactChar",
        vertices=char_verts,
        faces=char_faces,
        bones=[("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")],
        morphs=[
            ("Smile", 3, 1, [(0, 0.0, 0.1, 0.0), (1, 0.0, 0.1, 0.0)]),
            ("OpenM", 3, 1, [(2, 0.0, -0.1, 0.0), (3, 0.0, -0.1, 0.0)]),
        ],
    ))

    # Actor 2: Unauthorized 8-vertex actor with 2 Position morphs
    unauth_v, unauth_f = box_geometry_uv(5.0, 6.0, 0.0, 2.0, -0.5, 0.5, bone_idx=0)
    (d / "unauth.pmx").write_bytes(build_pmx(
        name="UnauthActor",
        english_name="UnauthActor",
        vertices=unauth_v,
        faces=unauth_f,
        bones=[("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")],
        morphs=[
            ("M0", 3, 1, [(0, 0.0, 0.1, 0.0)]),
            ("M1", 3, 1, [(1, 0.0, -0.1, 0.0)]),
        ],
    ))

    pmm = d / "scene.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec.json", dict(
            codepage=932,
            endFrame=10,
            seedEndFrameKeys=True,
            actors=[dict(path="stage.pmx"), dict(path="char.pmx"), dict(path="unauth.pmx")],
        )),
        pmm,
    )
    scope = save_json(
        d / "scope.json",
        dict(actors=[0, 1], start=0, end=11, tracks=["m0/f0", "m1/f0", "m1/f1"], locks=[]),
    )
    book = d / "blend.ydlp"
    cli("import", pmm, 932, scope, book)
    fb = cli("feedback", "summary", book)["data"]
    sha_a1 = fb["modelSha256ByActor"]["1"]
    sha_a2 = sha256_file(d / "unauth.pmx")

    # 2 frames [0, 2) x (2 weights + 2 variants) = 8 evaluations; Actor 1 has 40 vertices -> vertexWork == 320!
    # maxVertices=500 is far below Actor 0's 12,000 vertices (scene-wide would have needed 96,384).
    req_ok = save_json(
        d / "blend_ok.json",
        dict(
            revision=fb["revision"],
            actor=1,
            modelSha256=sha_a1,
            start=0,
            end=2,
            weights=[
                dict(track="m1/f0", pmxIndex=0, weight=0.8),
                dict(track="m1/f1", pmxIndex=1, weight=0.6),
            ],
            faces=[0, 12],
            maxVertices=500,
            maxPairs=500,
        ),
    )
    rep_ok = cli("blend", book, req_ok)
    expected_evals = 2 * 4
    expected_vwork = expected_evals * 40
    assert rep_ok["coverage"]["evaluations"] == expected_evals, rep_ok["coverage"]
    assert rep_ok["coverage"]["vertexWork"] == expected_vwork, rep_ok["coverage"]

    # Tight budget vertexWork - 1 fails with diagnostic "(required 320, max 319)"
    err_tight = cli(
        "blend",
        book,
        save_json(d / "blend_tight.json", dict(
            revision=fb["revision"],
            actor=1,
            modelSha256=sha_a1,
            start=0,
            end=2,
            weights=[
                dict(track="m1/f0", pmxIndex=0, weight=0.8),
                dict(track="m1/f1", pmxIndex=1, weight=0.6),
            ],
            faces=[0, 12],
            maxVertices=expected_vwork - 1,
            maxPairs=500,
        )),
        error="blend vertex budget",
    )
    assert f"(required {expected_vwork}, max {expected_vwork - 1})" in err_tight["error"], err_tight

    # Cross-actor morph track guard: passing Actor 0's morph track (in scope.tracks!) when blending Actor 1
    cli(
        "blend",
        book,
        save_json(d / "blend_cross_track.json", dict(
            revision=fb["revision"],
            actor=1,
            modelSha256=sha_a1,
            start=0,
            end=2,
            weights=[
                dict(track="m0/f0", pmxIndex=0, weight=0.8),
                dict(track="m1/f1", pmxIndex=1, weight=0.6),
            ],
            faces=[0, 12],
            maxVertices=500,
            maxPairs=500,
        )),
        error="invalid blend weight, type or track binding",
    )

    # Unauthorized actor 2 rejected with "stale blend binding"
    cli(
        "blend",
        book,
        save_json(d / "blend_unauth_actor.json", dict(
            revision=fb["revision"],
            actor=2,
            modelSha256=sha_a2,
            start=0,
            end=2,
            weights=[
                dict(track="m2/f0", pmxIndex=0, weight=0.8),
                dict(track="m2/f1", pmxIndex=1, weight=0.6),
            ],
            faces=[0, 1],
            maxVertices=500,
            maxPairs=500,
        )),
        error="stale blend binding",
    )

    passed("Suite 5 (Item 5): blend multi-actor scope, actor-scoped vertex budget (40 vs 12000), budget diagnostics & guards")


# =====================================================================
# SUITE 6 (Item 6): pma-classify Animated-Bone Prop Signal
# =====================================================================
def suite_6_pma_classify_animated_prop():
    d = out / "s6_classify"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    def four_bones(hinge_name: str):
        return [
            ("root", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b""),
            ("base", "base", (0.0, 0.5, 0.0), 0, 0, 0x001A, b""),
            (hinge_name, hinge_name, (0.0, 0.5, 0.0), 1, 0, 0x001A, b""),
            ("tip", "tip", (0.0, 1.0, 0.0), 2, 0, 0x001A, b""),
        ]

    # 1. Shrunk articulated prop: 40x1x20 rest -> 29x0.5x15 at weight=1.0, encloses origin, 4 bones, 10 extra keys
    v1, f1 = box_geometry_uv(-20.0, 20.0, 0.0, 1.0, -10.0, 10.0, bone_idx=2)
    shrink_offsets = [
        (idx, -0.275 * vx, -0.5 * vy, -0.25 * vz)
        for idx, (vx, vy, vz, *_rest) in enumerate(v1)
    ]
    (d / "a0_shrunk_prop.pmx").write_bytes(build_pmx(
        name="CanaryShrunkModel",
        english_name="CanaryShrunkModel",
        vertices=v1,
        faces=f1,
        bones=four_bones("CanaryHingeShrunk"),
        morphs=[("ShrinkTo29", 3, 1, shrink_offsets)],
    ))

    # 2. Un-shrunk articulated prop: 29x0.5x15 rest, encloses origin, 4 bones, 10 extra keys
    v2, f2 = box_geometry_uv(-14.5, 14.5, 0.0, 0.5, -7.5, 7.5, bone_idx=2)
    (d / "a1_unshrunk_prop.pmx").write_bytes(build_pmx(
        name="CanaryUnshrunkModel",
        english_name="CanaryUnshrunkModel",
        vertices=v2,
        faces=f2,
        bones=four_bones("CanaryHingeUnshrunk"),
    ))

    # 3. Static medium-large enclosing stage: 29x10x29, 1 bone, 0 bone keyframes
    v3, f3 = box_geometry_uv(-14.5, 14.5, 0.0, 10.0, -14.5, 14.5, bone_idx=0)
    (d / "a2_static_stage.pmx").write_bytes(build_pmx(
        name="CanaryStaticStage",
        english_name="CanaryStaticStage",
        vertices=v3,
        faces=f3,
        bones=[("CanaryStaticRoot", "root", (0.0, 0.0, 0.0), -1, 0, 0x001E, b"")],
    ))

    # 4. Large animated outdoor stage: 65x20x65, 4 bones, 15 extra bone keyframes on 1 bone
    v4, f4 = box_geometry_uv(-32.5, 32.5, 0.0, 20.0, -32.5, 32.5, bone_idx=2)
    (d / "a3_large_stage.pmx").write_bytes(build_pmx(
        name="CanaryLargeStage",
        english_name="CanaryLargeStage",
        vertices=v4,
        faces=f4,
        bones=four_bones("CanaryLargeHinge"),
    ))

    # 5. Animated enclosed indoor room: 32x16x32 inward box (floor + ceiling + 4 walls), 4 bones, 15 extra keys
    v5, f5 = box_geometry_uv(-16.0, 16.0, 0.0, 16.0, -16.0, 16.0, bone_idx=2, inward=True)
    (d / "a4_indoor_room.pmx").write_bytes(build_pmx(
        name="CanaryIndoorRoom",
        english_name="CanaryIndoorRoom",
        vertices=v5,
        faces=f5,
        bones=four_bones("CanaryRoomHinge"),
    ))

    pmm = d / "classify.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec.json", dict(
            codepage=932,
            endFrame=60,
            actors=[
                dict(
                    path="a0_shrunk_prop.pmx",
                    initialMorphs={"ShrinkTo29": 1.0},
                    boneKeys=[dict(bone="CanaryHingeShrunk", frame=f * 5, rotationDeg=[0.0, 0.0, float(f * 3)]) for f in range(1, 11)],
                ),
                dict(
                    path="a1_unshrunk_prop.pmx",
                    boneKeys=[dict(bone="CanaryHingeUnshrunk", frame=f * 5, rotationDeg=[0.0, 0.0, float(f * 3)]) for f in range(1, 11)],
                ),
                dict(path="a2_static_stage.pmx"),
                dict(
                    path="a3_large_stage.pmx",
                    boneKeys=[dict(bone="CanaryLargeHinge", frame=f * 3, rotationDeg=[0.0, float(f * 2), 0.0]) for f in range(1, 16)],
                ),
                dict(
                    path="a4_indoor_room.pmx",
                    boneKeys=[dict(bone="CanaryRoomHinge", frame=f * 3, rotationDeg=[0.0, float(f * 2), 0.0]) for f in range(1, 16)],
                ),
            ],
        )),
        pmm,
    )

    cls = cli("pma-classify", pmm, 932)
    actors = {a["index"]: a for a in cls["actors"]}

    # 1. Shrunk articulated prop -> Prop with animated-prop-bones + pre-morph-scaled-prop
    s0_kinds = {s["kind"] for s in actors[0]["signals"]}
    assert actors[0]["role"] == "Prop", actors[0]
    assert "animated-prop-bones" in s0_kinds and "pre-morph-scaled-prop" in s0_kinds, actors[0]

    # 2. Unshrunk articulated prop -> Prop with animated-prop-bones
    s1_kinds = {s["kind"] for s in actors[1]["signals"]}
    assert actors[1]["role"] == "Prop", actors[1]
    assert "animated-prop-bones" in s1_kinds and "pre-morph-scaled-prop" not in s1_kinds, actors[1]

    # 3. Static medium-large enclosing stage -> Environment
    assert actors[2]["role"] == "Environment", actors[2]

    # 4. Large animated outdoor stage -> Environment
    assert actors[3]["role"] == "Environment", actors[3]

    # 5. Animated enclosed indoor room -> Environment with environmentIndoor == True
    assert actors[4]["role"] == "Environment" and actors[4]["environmentIndoor"] is True, actors[4]

    # Zero bone/model/canary names leak in any signals[].detail
    canary_tokens = [
        "Canary", "Hinge", "ShrinkTo29", "ShrunkModel", "UnshrunkModel",
        "StaticStage", "LargeStage", "IndoorRoom", "a0_", "a1_", "a2_", "a3_", "a4_",
    ]
    for a in cls["actors"]:
        for sig in a["signals"]:
            detail = sig["detail"]
            for tok in canary_tokens:
                assert tok not in detail, (tok, sig)

    passed("Suite 6 (Item 6): pma-classify animated-prop-bones (shrunk & unshrunk) vs static/large/indoor stages & zero detail leaks")


# =====================================================================
# SUITE 7 (Item 7): modelSha256ByActor in feedback summary
# =====================================================================
def suite_7_feedback_summary_hashes():
    d = out / "s7_hashes"
    d.mkdir()
    (d / "white.bmp").write_bytes(WHITE_BMP)

    p0 = d / "a0.pmx"
    p1 = d / "a1.pmx"
    p2 = d / "a2.pmx"
    p0.write_bytes(make_simple_box_pmx("HashActorZero", "root", -1.0, 1.0, 0.0, 2.0, -1.0, 1.0))
    p1.write_bytes(make_simple_box_pmx("HashActorOne", "root", -1.5, 1.5, 0.0, 2.5, -1.0, 1.0))
    p2.write_bytes(make_simple_box_pmx("HashActorTwo", "root", -2.0, 2.0, 0.0, 3.0, -1.0, 1.0))
    h0, h1, h2 = sha256_file(p0), sha256_file(p1), sha256_file(p2)
    assert len({h0, h1, h2}) == 3

    pmm = d / "scene.pmm"
    cli(
        "init-pmm",
        save_json(d / "rec.json", dict(
            codepage=932,
            endFrame=30,
            seedEndFrameKeys=True,
            actors=[dict(path="a0.pmx"), dict(path="a1.pmx"), dict(path="a2.pmx")],
        )),
        pmm,
    )

    # 7a. Legacy single-actor scope (actor: 0, NO actors field)
    scope_single = save_json(d / "scope_single.json", dict(actor=0, start=0, end=31, tracks=["m0/b0"], locks=[]))
    book_single = d / "single.ydlp"
    cli("import", pmm, 932, scope_single, book_single)
    for extra in ((), ("--scoped",)):
        fb_s = cli("feedback", "summary", book_single, *extra)["data"]
        assert fb_s["modelSha256"] == h0, fb_s
        assert fb_s["modelSha256ByActor"] == {"0": h0}, fb_s
        assert "1" not in fb_s["modelSha256ByActor"] and "2" not in fb_s["modelSha256ByActor"]
        assert h1.encode() not in json.dumps(fb_s).encode()
        assert h2.encode() not in json.dumps(fb_s).encode()

    # 7b. Multi-actor scope (actors: [0, 1], Actor 2 unauthorized)
    scope_multi = save_json(d / "scope_multi.json", dict(actors=[0, 1], start=0, end=31, tracks=["m0/b0", "m1/b0"], locks=[]))
    book_multi = d / "multi.ydlp"
    cli("import", pmm, 932, scope_multi, book_multi)

    fb_m_unscoped = cli("feedback", "summary", book_multi)["data"]
    fb_m_scoped = cli("feedback", "summary", book_multi, "--scoped")["data"]
    for fb_m in (fb_m_unscoped, fb_m_scoped):
        assert fb_m["modelSha256"] == h0, fb_m
        assert fb_m["modelSha256ByActor"] == {"0": h0, "1": h1}, fb_m
        assert "2" not in fb_m["modelSha256ByActor"], fb_m
        assert h2.encode() not in json.dumps(fb_m).encode()

    # 7c. Feed modelSha256ByActor directly into multi-actor splice-preview + splice-apply!
    req_multi = save_json(
        d / "splice_multi.json",
        dict(
            revision=fb_m_scoped["revision"],
            modelSha256ByActor=fb_m_scoped["modelSha256ByActor"],
            sampleBudget=10000,
            operations=[
                dict(track="m0/b0", action="upsert", frame=15, position=[0.5, 0.0, 0.0]),
                dict(track="m1/b0", action="upsert", frame=15, position=[-0.5, 0.0, 0.0]),
            ],
        ),
    )
    prev_multi = cli("splice-preview", book_multi, req_multi)
    assert set(prev_multi["report"]["actorEnds"].keys()) == {"0", "1"}, prev_multi["report"]
    book_multi_out = d / "multi_out.ydlp"
    assert cli("splice-apply", book_multi, req_multi, prev_multi["token"], book_multi_out) == prev_multi
    exp_multi = d / "multi_out.pmm"
    exp_multi_info = cli("export", book_multi_out, exp_multi)
    assert [k["frame"] for k in track_keys(exp_multi_info["timing"], "m0/b0")] == [0, 15, 30]
    assert [k["frame"] for k in track_keys(exp_multi_info["timing"], "m1/b0")] == [0, 15, 30]
    undo_multi = d / "multi_undo.ydlp"
    cli("undo", book_multi_out, prev_multi["token"], undo_multi)
    assert undo_multi.read_bytes() == book_multi.read_bytes()

    passed("Suite 7 (Item 7): modelSha256ByActor in single-actor & multi-actor feedback summary (scoped/unscoped) + direct splice reuse")


def main():
    suite_1_mmd932_outside_parents()
    suite_2_local_axis_and_fk_ergonomics()
    suite_3_camera_cut_autosync_and_batch()
    suite_4_camera_occlusion_and_subsampling()
    suite_5_blend_multi_actor_budget()
    suite_6_pma_classify_animated_prop()
    suite_7_feedback_summary_hashes()
    passed("ALL 7 M8 TRIAL POLISH SUITES PASSED")


if __name__ == "__main__":
    main()
