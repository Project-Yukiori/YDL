"""Verify simultaneous timing contact/support + surface protection on the same candidate."""
import hashlib
import json
from pathlib import Path
from struct import pack, pack_into
import subprocess
import sys
from pmm.box import box
from pmm.rig import bitmap, integer, model, text

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2]).resolve()
out.mkdir()
faces = {}


def geometry(vertices, materials, mouth):
    base = [(0, 0, 0), (2, 0, 0), (0, 2, 0)]
    blade = [(.25, .25, -.5), (.25, 1, .5), (1, .25, .5)]

    def triangle(name, points, bone=0):
        i = len(vertices)
        faces[name] = sum(len(m[2]) for m in materials) // 3
        vertices.extend(pack("<8fBBf", x, y, z, 0, 0, -1, 0, 0, 0, bone, 1) for x, y, z in points)
        materials.append((name, (.4, .5, .6), [i, i + 1, i + 2]))

    triangle("base", base)
    triangle("moving", blade, 1)
    triangle("near", [(x, y, .00001) for x, y, z in base])
    return integer(1) + text("笑い") + text("") + pack("<BBiB3f", 3, 1, 1, mouth, 0, .32, 0)


def snapshot(folder):
    return {p.relative_to(folder): p.read_bytes() for p in folder.rglob("*") if p.is_file()}


def cli(*args, error=None, watch=None):
    if error and watch is not None:
        before = snapshot(watch)
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args, p.stderr)
        if watch is not None:
            assert snapshot(watch) == before
        return json.loads(p.stderr)
    assert p.returncode == 0, (args, p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def save(folder, name, data):
    path = folder / (name + ".json")
    path.write_text(json.dumps(data, indent=2), encoding="utf-8")
    return path


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def run_case(mode):
    proj = out / mode
    proj.mkdir()
    pmx_bytes = model(blend=geometry)
    if mode == "external":
        lib = out / "external-lib"
        lib.mkdir(exist_ok=True)
        pmx_path = (lib / "actor.pmx").resolve()
        pmx_path.write_bytes(pmx_bytes)
        (lib / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    else:
        pmx_path = proj / "actor.pmx"
        pmx_path.write_bytes(pmx_bytes)
        (proj / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    for asset in ["table.x", "grip.x"]:
        (proj / asset).write_text(box(), encoding="ascii")

    seed = proj / "seed.pmm"
    cli("camera-sample", seed)
    if mode == "external":
        records = [a["record"] for a in cli("assets", seed, 932)["actors"]]
        bind = ["--pmx", 7, records[0], pmx_path, "--pmx", 19, records[1], pmx_path]
    else:
        bind = []

    inventory = cli(*bind, "inspect", seed, 932)["timing"]
    raw = bytearray(seed.read_bytes())
    arm_lane = next(t for t in inventory["tracks"] if t["track"] == "m7/b1")
    for k in arm_lane["keys"]:
        if k["frame"] in (16, 17, 18, 19, 20, 21):
            pack_into("<5f", raw, k["offset"] + 40, -1 if k["frame"] <= 17 else 1, 0, 0, 0, 1)
    source = proj / "take.pmm"
    source.write_bytes(raw)
    book = proj / "take.ydlp"
    rel_lock = dict(track="m19/b1", start=16, end=21, pin="relative")
    scope = dict(actor=7, start=0, end=76, tracks=["m7/b0", "m7/b1"], cuts=[19], locks=[rel_lock])
    cli(*bind, "import", source, 932, save(proj, "scope", scope), book)

    actor_sha = digest(pmx_path)
    def grp(face_name):
        return dict(actor=7, sha256=actor_sha, faces=[faces[face_name]])

    foot_ok = dict(maxFrames=100, windows=[dict(actor=7, start=16, end=21, foot="m7/b0", slideBudget=0.0)])
    foot_bad = dict(maxFrames=100, windows=[dict(actor=7, start=16, end=21, foot="m7/b3", slideBudget=0.0)])
    surf_ok = dict(start=16, end=21, left=grp("base"), right=grp("near"), maxPairs=100, maxVertices=100000)
    surf_bad = dict(start=16, end=21, left=grp("base"), right=grp("moving"), maxPairs=100, maxVertices=100000)

    plain = cli(*bind, "retime-preview", book, save(proj, "plain", dict(speed=[1, 2])))
    only_p = cli(*bind, "retime-preview", book, save(proj, "only-p", dict(speed=[1, 2], protection=foot_ok)))
    only_s = cli(*bind, "retime-preview", book, save(proj, "only-s", dict(speed=[1, 2], surface=surf_ok)))
    both_req = save(proj, "both-ok", dict(speed=[1, 2], protection=foot_ok, surface=surf_ok))
    both = cli(*bind, "retime-preview", book, both_req)

    assert "protection" not in plain["report"] and "surface" not in plain["report"]
    assert both["token"] and both["report"]["protection"]["passed"] and both["report"]["surface"]["passed"]
    assert len({plain["token"], only_p["token"], only_s["token"], both["token"]}) == 4
    assert both["report"]["cuts"] == [{"from": [19, 20], "to": [39, 40]}]
    assert both["scope"]["locks"] == [dict(rel_lock, start=32, end=42)]

    # Reject stale or single-protection tokens for the combined request.
    for old_token in (plain["token"], only_p["token"], only_s["token"]):
        cli(*bind, "retime-apply", book, both_req, old_token, proj / "blocked.ydlp", error="stale preview", watch=proj)

    # Reject partial failures and dual failure without emitting a token or any file.
    for name, req, err, p_pass, s_pass in [
        ("p-fail-s-ok", dict(speed=[1, 2], protection=foot_bad, surface=surf_ok), "timing protection failed", False, True),
        ("p-ok-s-fail", dict(speed=[1, 2], protection=foot_ok, surface=surf_bad), "timing surface protection failed", True, False),
        ("both-fail", dict(speed=[1, 2], protection=foot_bad, surface=surf_bad), "timing protection failed", False, False),
    ]:
        path = save(proj, name, req)
        preview = cli(*bind, "retime-preview", book, path)
        assert preview["token"] is None
        assert preview["report"]["protection"]["passed"] is p_pass
        assert preview["report"]["surface"]["passed"] is s_pass
        cli(*bind, "retime-apply", book, path, both["token"], proj / "blocked.ydlp", error=err, watch=proj)

    # Partial hard cut and outside scope must reject.
    cli(*bind, "retime-preview", book,
        save(proj, "partial-cut", dict(start=20, end=36, speed=[1, 2], protection=foot_ok, surface=surf_ok)),
        error="partial hard cut", watch=proj)

    if mode == "external":
        cli("retime-preview", book, both_req, error="explicit PMX", watch=proj)
        cli("retime-apply", book, both_req, both["token"], proj / "blocked.ydlp", error="explicit PMX", watch=proj)

    # Apply combined request, export native PMM, reopen and verify exact undo.
    applied = proj / "applied.ydlp"
    assert cli(*bind, "retime-apply", book, both_req, both["token"], applied) == both
    assert cli(*bind, "info", applied)["revision"] == both["token"]
    native = proj / "applied.pmm"
    assert cli(*bind, "export", applied, native) == cli(*bind, "inspect", native, 932)
    undone = proj / "undone.ydlp"
    cli(*bind, "undo", applied, both["token"], undone)
    assert undone.read_bytes() == book.read_bytes() and source.read_bytes() == raw

    # Tampering with either protection clause in saved history must fail on reopen.
    for field, bad_val, err in [
        ("protection", foot_bad, "timing protection failed"),
        ("surface", surf_bad, "timing surface protection failed"),
    ]:
        tampered = json.loads(applied.read_bytes())
        tampered["history"][-1][field] = bad_val
        tpath = proj / f"tampered-{field}.ydlp"
        tpath.write_text(json.dumps(tampered), encoding="utf-8")
        cli(*bind, "info", tpath, error=err)

    print("PASS combined contact+surface protection", mode, flush=True)


run_case("local")
run_case("external")
