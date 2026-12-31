"""End-to-end verification of --pmx-map and all external PMX workflow commands."""
from contextlib import contextmanager
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import subprocess
import sys
import wave
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")

dll, out = sys.argv[1], Path(sys.argv[2]).resolve()
out.mkdir()

SECRET_DIR = "ext_vault_secret"
SECRET_MAP = "secret_manifest_map.json"
vault = out / SECRET_DIR
vault.mkdir()

SECRETS = (SECRET_DIR.encode(), SECRET_MAP.encode())


def check_no_leak(raw: bytes, context):
    for secret in SECRETS:
        assert secret not in raw, (secret, context, raw[:600])


def cli(*args, error=None, code=1, raw_out=False):
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    check_no_leak(p.stdout + p.stderr, args[:4])
    if error is not None:
        assert p.returncode == code, (args[:4], p.returncode, p.stderr[:600])
        assert not p.stdout, (args[:4], p.stdout[:200])
        payload = json.loads(p.stderr)
        msg = payload["error"]["message"] if isinstance(payload.get("error"), dict) else payload["error"]
        assert error in msg, (args[:4], payload)
        return payload
    assert p.returncode == 0, (args[:4], p.returncode, p.stderr[:600])
    assert not p.stderr, (args[:4], p.stderr[:400])
    if raw_out:
        return p.stdout
    return json.loads(p.stdout) if p.stdout else None


def report_cli(*args, fail=None, code=None):
    p = subprocess.run(["dotnet", dll, "--report-v1", *map(str, args)], capture_output=True)
    check_no_leak(p.stdout + p.stderr, args[:4])
    assert p.returncode == int(bool(fail)), (args[:4], p.returncode, p.stderr[:400])
    assert not (p.stdout if fail else p.stderr)
    data = json.loads(p.stderr if fail else p.stdout)
    assert data["schema"] == "ydl-cli/1" and data["tool"] == "Ydl.Pmm"
    assert data["ok"] == (not fail) and data["exitCode"] == p.returncode
    assert data["stage"] == (fail or "complete"), data
    if fail:
        assert data["result"] is None
        if code is not None:
            assert data["error"]["code"] == code, data
        return data["error"]
    assert data["error"] is None
    return data


def save(path: Path, data):
    path.write_text(json.dumps(data, indent=2), encoding="utf-8")
    return path


def snapshot(folder: Path):
    return {p.name: p.read_bytes() for p in folder.iterdir() if p.is_file()}


def ok(label: str):
    print("PASS", label, flush=True)


def write_map(path: Path, actors):
    return save(path, {"actors": actors})


def records_for(pmm_path: Path):
    return {a["index"]: a["record"] for a in cli("assets", pmm_path, 932)["actors"]}


def make_map(path: Path, pmm_path: Path, actor_files: dict[int, Path]):
    recs = records_for(pmm_path)
    entries = [dict(actor=idx, record=recs[idx], file=str(fp)) for idx, fp in actor_files.items()]
    return write_map(path, entries), recs


# Populate external model vault once; it must stay byte-for-byte untouched.
white = bitmap((255, 255, 255))
(vault / "white.bmp").write_bytes(white)
timing_pmx = model(timing=True)
lead_pmx = vault / "lead.pmx"
support_pmx = vault / "support.pmx"
lead_pmx.write_bytes(timing_pmx)
support_pmx.write_bytes(timing_pmx.replace(b"shirt", b"cloth"))

std_pmx = vault / "std_actor.pmx"
std_pmx.write_bytes(model())
layers_pmx = vault / "layers_actor.pmx"
layers_pmx.write_bytes(model(layers=True))
cont_pmx = vault / "cont_actor.pmx"
cont_pmx.write_bytes(model(continuity=True))
detach_pmx = vault / "detach_actor.pmx"
detach_pmx.write_bytes(model(detach=True))
handoff_pmx = vault / "handoff_actor.pmx"
handoff_pmx.write_bytes(model(handoff=True))
reverse_pmx = vault / "reverse_actor.pmx"
reverse_pmx.write_bytes(model(retarget="reverse"))
feedback_pmx = vault / "feedback_actor.pmx"
feedback_pmx.write_bytes(model(support="standard"))

vault_before = snapshot(vault)


# =====================================================================
# 1. Multi-actor --pmx-map workflow + --report-v1 parity & arg positions
# =====================================================================
def run_core_suite(folder: Path, use_report: bool):
    folder.mkdir()
    src = folder / "take.pmm"
    cli("timing-sample", src)
    (folder / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
    with wave.open(str(folder / "cues.wav"), "wb") as audio:
        audio.setparams((1, 1, 3000, 0, "NONE", "not compressed"))
        audio.writeframes(bytes([128]) * 100)
    manifest = folder / SECRET_MAP
    _, recs = make_map(manifest, src, {7: lead_pmx, 19: support_pmx})
    prefix = ["--pmx-map", manifest]
    scope = save(folder / "scope.json", dict(
        actor=7, start=0, end=601, tracks=["m7/f0"],
        locks=[dict(track="m7/b4", start=0, end=601)], cuts=[449]))
    edit = save(folder / "edit.json", [dict(track="m7/f0", frame=432, action="weight", values=[0.5])])
    book = folder / "take.ydlp"
    edited = folder / "edited.ydlp"
    undone = folder / "undone.ydlp"
    exported = folder / "copy.pmm"

    if not use_report:
        inv = cli(*prefix, "assets", src, 932)
        assert all(a["external"] and a["candidate"]["status"] == "present" for a in inv["actors"])
        bindings = cli(*prefix, "bindings", src, 932)
        assert all(a["unique"] for a in bindings["actors"])
        insp = cli(*prefix, "inspect", src, 932)
        imp = cli(*prefix, "import", src, 932, scope, book)
        assert imp["sha256"] == insp["sha256"]
        assert imp["dependencies"][":pmx/7"] == hashlib.sha256(timing_pmx).hexdigest().upper()
        assert imp["dependencies"][":pmx/19"] != imp["dependencies"][":pmx/7"]
        info = cli(*prefix, "info", book)
        diag = cli(*prefix, "diagnose", book)
        assert diag["revision"] == info["revision"]
        prev = cli(*prefix, "preview", book, edit)
        app = cli(*prefix, "apply", book, edit, prev["token"], edited)
        assert app == prev
        cli(*prefix, "undo", edited, prev["token"], undone)
        assert undone.read_bytes() == book.read_bytes()
        exp = cli(*prefix, "export", edited, exported)
        assert exp["sha256"] == prev["pmOut"]
        assert cli(*prefix, "inspect", exported, 932) == exp
        cli("inspect", exported, 932, error="missing dependency")
        return {
            "book": book.read_bytes(),
            "edited": edited.read_bytes(),
            "undone": undone.read_bytes(),
            "exported": exported.read_bytes(),
            "sha256": insp["sha256"],
            "rev": info["revision"],
            "token": prev["token"],
            "pmOut": prev["pmOut"],
            "recs": recs,
            "manifest": manifest,
        }

    # --report-v1 mode
    a_res = report_cli(*prefix, "assets", src, 932)
    assert a_res["command"] == "assets" and all(a["external"] for a in a_res["result"]["actors"])
    i_res = report_cli(*prefix, "inspect", src, 932)
    assert i_res["command"] == "inspect"
    imp_res = report_cli(*prefix, "import", src, 932, scope, book)
    assert imp_res["command"] == "import" and imp_res["result"] == i_res["result"]
    info_res = report_cli(*prefix, "info", book)
    assert info_res["command"] == "info" and info_res["result"]["actor"] == 7
    diag_res = report_cli(*prefix, "diagnose", book)
    assert diag_res["command"] == "diagnose" and diag_res["result"]["revision"] == info_res["result"]["revision"]
    prev_res = report_cli(*prefix, "preview", book, edit)
    assert prev_res["command"] == "preview"
    tok = prev_res["result"]["token"]
    app_res = report_cli(*prefix, "apply", book, edit, tok, edited)
    assert app_res["command"] == "apply" and app_res["result"] == prev_res["result"]
    undo_res = report_cli(*prefix, "undo", edited, tok, undone)
    assert undo_res["command"] == "undo" and undo_res["result"]["revision"] == info_res["result"]["revision"]
    assert undone.read_bytes() == book.read_bytes()
    exp_res = report_cli(*prefix, "export", edited, exported)
    assert exp_res["command"] == "export" and exp_res["result"]["sha256"] == prev_res["result"]["pmOut"]
    assert report_cli(*prefix, "inspect", exported, 932)["result"] == exp_res["result"]

    # Exact 1-based argument numbering under --report-v1 --pmx-map <manifest>
    # 1:--report-v1  2:--pmx-map  3:<map>  4:<cmd>  5:<arg1>  6:<arg2>  7:<arg3>  8:<arg4>
    assert report_cli(*prefix, "inspect", src, "badpage", fail="arguments", code="invalidArguments")["argument"] == 6
    assert report_cli(*prefix, "apply", book, edit, "stale", folder / "blocked.ydlp",
                      fail="approval", code="approvalRejected")["argument"] == 7
    assert report_cli(*prefix, "apply", book, edit, tok, edited,
                      fail="save", code="rejected")["argument"] == 8
    # Bad manifest positions
    bad_rec_map = write_map(folder / "bad_rec.json", [
        dict(actor=7, record=recs[19], file=str(lead_pmx)),
        dict(actor=19, record=recs[19], file=str(support_pmx)),
    ])
    err = report_cli("--pmx-map", bad_rec_map, "inspect", src, 932, fail="binding", code="rejected")
    assert err["argument"] == 3 and err["line"] is None
    unknown_actor_map = write_map(folder / "bad_actor.json", [
        dict(actor=99, record=recs[7], file=str(lead_pmx)),
    ])
    err = report_cli("--pmx-map", unknown_actor_map, "inspect", src, 932, fail="binding", code="rejected")
    assert err["argument"] == 3
    bad_json_map = folder / "bad_syntax.json"
    bad_json_map.write_bytes(b'{\n  "actors": !}')
    err = report_cli("--pmx-map", bad_json_map, "inspect", src, 932, fail="binding", code="invalidJson")
    assert (err["argument"], err["line"], err["byteInLine"]) == (3, 2, 12), err
    missing_map = folder / "does_not_exist.json"
    err = report_cli("--pmx-map", missing_map, "inspect", src, 932, fail="binding", code="ioFailure")
    assert err["argument"] == 3
    # Mixed --pmx-map (2 words) + --pmx (4 words):
    # 1:--report-v1 2:--pmx-map 3:map7 4:--pmx 5:19 6:wrong_rec 7:support.pmx 8:inspect ...
    map7 = write_map(folder / "map7.json", [dict(actor=7, record=recs[7], file=str(lead_pmx))])
    err = report_cli("--pmx-map", map7, "--pmx", 19, recs[7], support_pmx, "inspect", src, 932,
                     fail="binding", code="rejected")
    assert err["argument"] == 6
    # Valid mixed --pmx-map + --pmx succeeds cleanly
    mixed = report_cli("--pmx-map", map7, "--pmx", 19, recs[19], support_pmx, "inspect", src, 932)
    assert mixed["result"]["sha256"] == i_res["result"]["sha256"]
    # --report-v1 rejects mcp and feedback even with --pmx-map
    report_cli(*prefix, "mcp", book, fail="arguments", code="invalidArguments")
    report_cli(*prefix, "feedback", "summary", book, fail="arguments", code="invalidArguments")
    return {
        "book": book.read_bytes(),
        "edited": edited.read_bytes(),
        "undone": undone.read_bytes(),
        "exported": exported.read_bytes(),
        "sha256": i_res["result"]["sha256"],
        "rev": info_res["result"]["revision"],
        "token": tok,
        "pmOut": prev_res["result"]["pmOut"],
    }


core_ord = run_core_suite(out / "core_ordinary", False)
core_rep = run_core_suite(out / "core_reported", True)
for k in ("book", "edited", "undone", "exported", "sha256", "rev", "token", "pmOut"):
    assert core_ord[k] == core_rep[k], k
ok("multi-actor --pmx-map workflow, mixed prefix and byte-identical --report-v1 parity")


# =====================================================================
# 2. All 11 newly-enabled external PMX command families (22 commands)
# =====================================================================

# --- 2.1 camera ---
cam_dir = out / "wf_camera"
cam_dir.mkdir()
panel_x = """xof 0303txt 0032
Mesh Carriage {
4; -15;5;4;, 15;5;4;, 15;19;4;, -15;19;4;;
2; 3;0,2,1;, 3;0,3,2;;
MeshTextureCoords { 4; 0.5;0.5;, 0.5;0.5;, 0.5;0.5;, 0.5;0.5;; }
MeshMaterialList { 1; 2; 0,0;;
 Material Carriage { 1;1;1;1;; 1; 0;0;0;; 0;0;0;; }
}
}
"""
(cam_dir / "table.x").write_text(panel_x, encoding="ascii")
(cam_dir / "grip.x").write_text(panel_x, encoding="ascii")
cam_pmm = cam_dir / "scene.pmm"
cli("camera-sample", cam_pmm)
cam_map, cam_recs = make_map(cam_dir / SECRET_MAP, cam_pmm, {7: std_pmx, 19: std_pmx})
cam_scope = save(cam_dir / "scope.json", dict(actor=7, start=0, end=76, tracks=["camera"], locks=[], cuts=[19]))
cam_book = cam_dir / "take.ydlp"
cli("--pmx-map", cam_map, "import", cam_pmm, 932, cam_scope, cam_book)
cam_req = save(cam_dir / "query.json", dict(
    actor=7, start=0, end=1, points=[dict(name="center", bone="m7/b0", local=[1, 12.4, -0.5])]))
cam_res = cli("--pmx-map", cam_map, "camera", cam_book, cam_req)
assert cam_res["current"][0]["state"] == "available"
cam_res_pmx = cli("--pmx", 7, cam_recs[7], std_pmx, "--pmx", 19, cam_recs[19], std_pmx, "camera", cam_book, cam_req)
assert cam_res == cam_res_pmx
cli("camera", cam_book, cam_req, error="explicit PMX")
ok("external camera via --pmx-map and --pmx")


# --- 2.2 solve-preview & solve-apply ---
solve_dir = out / "wf_solve"
solve_dir.mkdir()
prism_x = """xof 0303txt 0032
Mesh Box {
8;
-1;-.5;-1;,1;-.5;-1;,1;.5;-1;,-1;.5;-1;,
-1;-.5;1;,1;-.5;1;,1;.5;1;,-1;.5;1;;
6;
4;0,3,2,1;,4;4,5,6,7;,4;0,1,5,4;,4;0,4,7,3;,4;1,2,6,5;,4;3,7,6,2;;
}
"""
for prop in ("table", "grip", "marker"):
    (solve_dir / f"{prop}.x").write_text(prism_x, encoding="ascii")
solve_pmm = solve_dir / "source.pmm"
cli("contact-sample", solve_pmm)
solve_map, _ = make_map(solve_dir / SECRET_MAP, solve_pmm, {7: std_pmx, 19: std_pmx})
solve_tracks = cli("--pmx-map", solve_map, "inspect", solve_pmm, 932)["timing"]["tracks"]
solve_keys = {(t["track"], k["frame"]): k for t in solve_tracks for k in t["keys"]}
solve_data = bytearray(solve_pmm.read_bytes())
a12 = math.radians(12) / 2
struct.pack_into("<4f", solve_data, solve_keys["m7/b3", 4]["offset"] + 44, 0, 0, math.sin(a12), math.cos(a12))
solve_pmm.write_bytes(solve_data)
solve_scope = save(solve_dir / "scope.json", dict(
    actor=7, start=0, end=49, tracks=["m7/b1", "m7/b2", "m7/b3", "m7/b5"],
    locks=[dict(track="m7/b4", start=0, end=49)]))
solve_book = solve_dir / "actor7.ydlp"
cli("--pmx-map", solve_map, "import", solve_pmm, 932, solve_scope, solve_book)
solve_rev = cli("--pmx-map", solve_map, "info", solve_book)["revision"]
solve_req = save(solve_dir / "solve.json", dict(
    revision=solve_rev, actor=7, start=3, end=6, mode="contact",
    joints=[dict(track=f"m7/b{i}", pmxIndex=i, axis="Z", min=-45, max=45) for i in (3, 2, 1)],
    goal=dict(source="m7/b3", point=[0, -0.56, -0.19], axis=[0, 0, 1],
              targetPoint=[0, 0.5, 0], tolerance=0.00005, vertex=72, accessory=2),
    iterations=48, maxError=0.00005, maxStep=30, maxAcceleration=48,
    protect=[dict(source="m7/b0", point=[0, 0, 0], axis=[0, 0, 1],
                  targetPoint=[0, 0.5, 0], tolerance=0.00005, vertex=v, accessory=2) for v in (0, 8)]))
solve_prev = cli("--pmx-map", solve_map, "solve-preview", solve_book, solve_req)
assert solve_prev["audit"]["peakError"] <= 0.00005
solve_out = solve_dir / "solved.ydlp"
assert cli("--pmx-map", solve_map, "solve-apply", solve_book, solve_req, solve_prev["token"], solve_out) == solve_prev
cli("--pmx-map", solve_map, "export", solve_out, solve_dir / "solved.pmm")
cli("--pmx-map", solve_map, "undo", solve_out, solve_prev["nextRevision"], solve_dir / "undo.ydlp")
assert (solve_dir / "undo.ydlp").read_bytes() == solve_book.read_bytes()
cli("solve-preview", solve_book, solve_req, error="explicit PMX")
ok("external solve-preview and solve-apply")


# --- 2.3 layers-preview & layers-apply ---
lay_dir = out / "wf_layers"
lay_dir.mkdir()
(lay_dir / "marker.x").write_text("""xof 0303txt 0032
Mesh Backdrop {4; -8;4;4;, 8;4;4;, 8;20;4;, -8;20;4;;
2; 3;0,2,1;, 3;0,3,2;;
MeshMaterialList { 1; 2; 0,0;;
Material Board { 1;1;1;1;; 1; 0;0;0;; 0;0;0;; }
}
}
""", encoding="ascii")
lay_pmm = lay_dir / "source.pmm"
cli("sample", lay_pmm)
lay_map, _ = make_map(lay_dir / SECRET_MAP, lay_pmm, {7: layers_pmx, 19: layers_pmx})
lay_tracks = cli("--pmx-map", lay_map, "inspect", lay_pmm, 932)["timing"]["tracks"]
lay_off = {(t["track"], k["frame"]): k["offset"] for t in lay_tracks for k in t["keys"]}
lay_bytes = bytearray(lay_pmm.read_bytes())
lay_bytes[lay_off["accessory/0", 0] + 12] = 1
struct.pack_into("<f", lay_bytes, lay_off["accessory/0", 0] + 45, 0.1)
lay_pmm.write_bytes(lay_bytes)
lay_scope = save(lay_dir / "scope.json", dict(
    actor=7, start=0, end=76, tracks=["camera", "m7/f0", "m7/b1"],
    locks=[dict(track="m7/b4", start=0, end=76)], cuts=[19]))
lay_book = lay_dir / "take.ydlp"
cli("--pmx-map", lay_map, "import", lay_pmm, 932, lay_scope, lay_book)
lay_rev = cli("--pmx-map", lay_map, "info", lay_book)["revision"]
lay_script = lay_dir / "direct.ydl"
lay_script.write_text(f"""revision {lay_rev}
shot 19 76 0.04
protect hairpin m7/b5 0 3.3 -0.35
protect chin m7/b5 0 0 -0.35
box 52 hairpin 0.32 0.08 0.4 0.25

layer push on camera 20 76 0.75
key 52 distance -15
key 52 lookX -1
key 52 lookY 13
key 52 lookZ 0.2
key 52 easeDistance 40 4 80 120
key 52 easeX 32 8 92 120

layer smile on m7/f0 20 71 0.5
delay 15 24 34 44
key 34 weight 1
""", encoding="utf-8")
lay_prev = cli("--pmx-map", lay_map, "layers-preview", lay_book, lay_script)
assert lay_prev["after"]["boxes"][0]["inside"]
lay_out = lay_dir / "layered.ydlp"
assert cli("--pmx-map", lay_map, "layers-apply", lay_book, lay_script, lay_prev["token"], lay_out) == lay_prev
cli("--pmx-map", lay_map, "export", lay_out, lay_dir / "layered.pmm")
cli("--pmx-map", lay_map, "undo", lay_out, lay_prev["nextRevision"], lay_dir / "undo.ydlp")
assert (lay_dir / "undo.ydlp").read_bytes() == lay_book.read_bytes()
ok("external layers-preview and layers-apply")


# --- 2.4 snapshot, continuity (2 externally-bound projects), shot-preview, shot-apply ---
cont_dir = out / "wf_continuity"
cont_dir.mkdir()
(cont_dir / "ribbon.x").write_text(
    "xof 0303txt 0032\nMesh Ribbon { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,2,1;; }\n", encoding="ascii")
cont_pmm = cont_dir / "native.pmm"
cli("continuity-sample", cont_pmm)
cont_map, _ = make_map(cont_dir / SECRET_MAP, cont_pmm, {7: cont_pmx, 19: cont_pmx})
cont_scope = save(cont_dir / "scope.json", dict(
    actor=7, start=0, end=261, tracks=["camera", "m7/b1", "m7/b4", "m7/b6", "m7/f0", "m7/f1"],
    locks=[dict(track="m7/b4", start=0, end=261), dict(track="m7/f1", start=52, end=53)], cuts=[19]))
cont_book = cont_dir / "native.ydlp"
cli("--pmx-map", cont_map, "import", cont_pmm, 932, cont_scope, cont_book)
cont_info = cli("--pmx-map", cont_map, "info", cont_book)
cont_sha = cont_info["dependencies"][":pmx/7"]
cont_cast = [dict(
    id="river" if i == 7 else "cloud", actor=i, modelSha256=cont_sha,
    center=f"m{i}/b0", gaze=f"m{i}/b5", blinkTrack=f"m{i}/f1",
    eyeTracks=[f"m{i}/f{j}" for j in (1, 2, 3)]) for i in (7, 19)]
cont_cast[0]["contacts"] = [dict(
    source="m7/b7", point=[0, 0, 0], axis=[0, 0, 1], targetPoint=[0, 0, 0], accessory=2, tolerance=0.001)]

def take_snap(label, book_path, rev, name, start, end):
    req = save(cont_dir / f"{label}_req.json", dict(
        revision=rev, scene="train", name=name, summary="look up",
        start=start, end=end, prerollStart=max(0, start - 4),
        cast=cont_cast, pending=["release ribbon"], plants=[]))
    data = cli("--pmx-map", cont_map, "snapshot", book_path, req)
    snap_path = save(cont_dir / f"{label}.json", data)
    return data, snap_path

snap_left, snap_left_p = take_snap("left", cont_book, cont_info["revision"], "A", 0, 33)
snap_edit, snap_edit_p = take_snap("edit", cont_book, cont_info["revision"], "edit", 0, 61)
shot_patch = save(cont_dir / "patch.json", dict(
    snapshot=snap_edit["digest"],
    edits=[dict(track="m7/f0", frame=34, action="weight", values=[0.5])],
    blinks=[dict(track="m7/f1", frame=12)]))
shot_prev = cli("--pmx-map", cont_map, "shot-preview", cont_book, snap_edit_p, shot_patch)
cont_book2 = cont_dir / "revised.ydlp"
assert cli("--pmx-map", cont_map, "shot-apply", cont_book, snap_edit_p, shot_patch,
           shot_prev["token"], cont_book2) == shot_prev
snap_right2, snap_right2_p = take_snap("right2", cont_book2, shot_prev["revision"], "B", 33, 61)
seam_req = save(cont_dir / "seam.json", {
    "from": snap_left["digest"], "to": snap_right2["digest"], "mode": "continue",
    "reason": "", "position": 0, "angle": 0, "velocity": 0, "spin": 0, "weight": 0})
cont_join = cli("--pmx-map", cont_map, "continuity", cont_book, snap_left_p, cont_book2, snap_right2_p, seam_req)
assert cont_join["result"] == "review" and "m7/f0" in cont_join["violations"]
cli("--pmx-map", cont_map, "export", cont_book2, cont_dir / "revised.pmm")
cli("--pmx-map", cont_map, "undo", cont_book2, shot_prev["revision"], cont_dir / "undo.ydlp")
assert (cont_dir / "undo.ydlp").read_bytes() == cont_book.read_bytes()
ok("external snapshot, shot-preview, shot-apply and cross-project continuity")


# --- 2.5 vmd-preview, vmd-copy & vmd-draft ---
vmd_dir = out / "wf_vmd"
vmd_dir.mkdir()
(vmd_dir / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
vmd_pmm = vmd_dir / "take.pmm"
cli("sample", vmd_pmm)
vmd_map, vmd_recs = make_map(vmd_dir / SECRET_MAP, vmd_pmm, {7: std_pmx, 19: std_pmx})
vmd_scope = save(vmd_dir / "scope.json", dict(
    actor=7, start=0, end=76, tracks=["m7/b1", "m7/f0", "camera"],
    locks=[dict(track="m7/b4", start=0, end=76)], cuts=[19]))
vmd_book = vmd_dir / "take.ydlp"
cli("--pmx-map", vmd_map, "import", vmd_pmm, 932, vmd_scope, vmd_book)
vmd_rev = cli("--pmx-map", vmd_map, "info", vmd_book)["revision"]
vmd_req = save(vmd_dir / "actor_vmd.json", dict(revision=vmd_rev, actor=7, tracks=["m7/b1", "m7/f0"]))
vmd_prev = cli("--pmx-map", vmd_map, "vmd-preview", vmd_book, vmd_req)
vmd_file = vmd_dir / "actor.vmd"
assert cli("--pmx-map", vmd_map, "vmd-copy", vmd_book, vmd_req, vmd_prev["token"], "--accept-loss", vmd_file) == vmd_prev
assert hashlib.sha256(vmd_file.read_bytes()).hexdigest() == vmd_prev["report"]["sha256"]
cli("--pmx-map", vmd_map, "vmd-copy", vmd_book, vmd_req, vmd_prev["token"], "--accept-loss",
    out / "outside.vmd", error="save in template")

# External vmd-draft via both --pmx-map and --pmx, with containment & zero-leak checks
def _vmd_fixed(name: str, width: int = 15) -> bytes:
    return name.encode("cp932").ljust(width, b"\0")

_c64 = bytearray(64)
_c64[:16:4] = bytes([16, 95, 66, 119])
_draft_vmd_bytes = (
    _vmd_fixed("Vocaloid Motion Data 0002", 30)
    + _vmd_fixed("Twin", 20)
    + struct.pack("<I", 1) + _vmd_fixed("右腕") + struct.pack("<I7f", 30, -1.25, 81, -5, 0, 0, 0, 1) + _c64
    + struct.pack("<I", 1) + _vmd_fixed("笑い") + struct.pack("<If", 34, 0.375)
    + bytes(16)
)
vmd_draft_src = vmd_dir / "draft_src.vmd"
vmd_draft_src.write_bytes(_draft_vmd_bytes)
vmd_draft_req = save(vmd_dir / "draft_req.json", dict(
    revision=vmd_rev,
    sourceSha256=hashlib.sha256(_draft_vmd_bytes).hexdigest().upper(),
    actor=7,
    modelSha256=hashlib.sha256(std_pmx.read_bytes()).hexdigest().upper(),
    start=0, end=76,
    take=[dict(track="m7/b1", frame=30, action="x"), dict(track="m7/f0", frame=34, action="weight")]))
vmd_draft_out = vmd_dir / "draft_map.json"
vmd_draft_rep = cli("--pmx-map", vmd_map, "vmd-draft", vmd_book, vmd_draft_src, vmd_draft_req, vmd_draft_out)
check_no_leak(vmd_draft_out.read_bytes(), "draft_map.json")
assert vmd_draft_rep["changes"] == cli("--pmx-map", vmd_map, "preview", vmd_book, vmd_draft_out)["changes"]
vmd_draft_pmx_out = vmd_dir / "draft_pmx.json"
assert cli("--pmx", 7, vmd_recs[7], std_pmx, "--pmx", 19, vmd_recs[19], std_pmx,
           "vmd-draft", vmd_book, vmd_draft_src, vmd_draft_req, vmd_draft_pmx_out) == vmd_draft_rep
assert vmd_draft_pmx_out.read_bytes() == vmd_draft_out.read_bytes()
cli("vmd-draft", vmd_book, vmd_draft_src, vmd_draft_req, vmd_dir / "blocked_draft.json", error="explicit PMX")
cli("--pmx-map", vmd_map, "vmd-draft", vmd_book, vmd_draft_src, vmd_draft_req, out / "outside_draft.json",
    error="save in template")
outside_draft_src = out / "outside_draft_src.vmd"
outside_draft_src.write_bytes(_draft_vmd_bytes)
try:
    cli("--pmx-map", vmd_map, "vmd-draft", vmd_book, outside_draft_src, vmd_draft_req, vmd_dir / "blocked_draft.json",
        error="save in template")
finally:
    outside_draft_src.unlink()
ok("external vmd-preview, vmd-copy and vmd-draft")


# --- 2.6 detach-preview & detach-apply ---
det_dir = out / "wf_detach"
det_dir.mkdir()
(det_dir / "case.x").write_text(
    "xof 0303txt 0032\nMesh Case { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n", encoding="ascii")
det_pmm = det_dir / "source.pmm"
cli("detach-sample", det_pmm, "child-first")
det_map, _ = make_map(det_dir / SECRET_MAP, det_pmm, {7: detach_pmx, 19: detach_pmx})
det_scope = save(det_dir / "scope.json", dict(
    actor=7, start=19, end=25, tracks=["m7/b3"], outsideParentSlots=[0], locks=[], cuts=[19]))
det_book = det_dir / "source.ydlp"
cli("--pmx-map", det_map, "import", det_pmm, 932, det_scope, det_book)
det_info = cli("--pmx-map", det_map, "info", det_book)
det_req = save(det_dir / "detach.json", dict(
    revision=det_info["revision"], actor=7, modelSha256=det_info["dependencies"][":pmx/7"],
    slot=0, bone=3, parentActor=19, parentBone=0, frame=20, end=24, maxFrames=76))
det_prev = cli("--pmx-map", det_map, "detach-preview", det_book, det_req)
det_out = det_dir / "released.ydlp"
assert cli("--pmx-map", det_map, "detach-apply", det_book, det_req, det_prev["token"], det_out) == det_prev
assert cli("--pmx-map", det_map, "info", det_out)["revision"] == det_prev["nextRevision"]
cli("--pmx-map", det_map, "export", det_out, det_dir / "released.pmm")
cli("--pmx-map", det_map, "undo", det_out, det_prev["nextRevision"], det_dir / "undo.ydlp")
assert (det_dir / "undo.ydlp").read_bytes() == det_book.read_bytes()
ok("external detach-preview and detach-apply")


# --- 2.7 grip-preview & grip-apply ---
grip_dir = out / "wf_grip"
grip_dir.mkdir()
bar_x = """xof 0303txt 0032
Mesh Bar {4; -.4;-.1;0;, .4;-.1;0;, .4;.1;0;, -.4;.1;0;;
2; 3;0,2,1;, 3;0,3,2;; }
"""
(grip_dir / "grip.x").write_text(bar_x, encoding="ascii")
(grip_dir / "other.x").write_text(bar_x, encoding="ascii")
grip_pmm = grip_dir / "take.pmm"
cli("grip-sample", grip_pmm, "middle")
grip_map, _ = make_map(grip_dir / SECRET_MAP, grip_pmm, {7: std_pmx, 19: std_pmx})
grip_scope = save(grip_dir / "scope.json", dict(
    actor=19, start=19, end=24, tracks=["m19/b3"], locks=[], accessories=[8], cuts=[19]))
grip_book = grip_dir / "take.ydlp"
cli("--pmx-map", grip_map, "import", grip_pmm, 932, grip_scope, grip_book)
grip_info = cli("--pmx-map", grip_map, "info", grip_book)

def rot_zxy(v, angles):
    x, y, z = v
    a, b, c = angles
    x, y = x * math.cos(c) - y * math.sin(c), x * math.sin(c) + y * math.cos(c)
    y, z = y * math.cos(a) - z * math.sin(a), y * math.sin(a) + z * math.cos(a)
    return [x * math.cos(b) + z * math.sin(b), y, z * math.cos(b) - x * math.sin(b)]

def grip_hand(actor, local, point):
    offset, angles = local
    anchor = [a + b for a, b in zip(offset, rot_zxy([point * 1.5, 0, 0], angles))]
    return dict(actor=actor, bone=3, modelSha256=grip_info["dependencies"][f":pmx/{actor}"],
                point=anchor, surface=[point, 0, 0])

grip_req_obj = dict(
    revision=grip_info["revision"], accessory=8,
    to=grip_hand(19, ([-0.45, 0.3, -0.15], [-0.4, 0.2, -0.3]), 0.2),
    frames=[20, 21, 22], end=23, maxFrames=76, integerFramesOnly=True)
grip_req_obj["from"] = grip_hand(7, ([0.35, -0.2, 0.1], [0.25, -0.35, 0.4]), -0.2)
grip_req = save(grip_dir / "grip.json", grip_req_obj)
grip_prev = cli("--pmx-map", grip_map, "grip-preview", grip_book, grip_req)
grip_out = grip_dir / "held.ydlp"
assert cli("--pmx-map", grip_map, "grip-apply", grip_book, grip_req, grip_prev["token"], grip_out) == grip_prev
assert cli("--pmx-map", grip_map, "info", grip_out)["revision"] == grip_prev["token"]
cli("--pmx-map", grip_map, "export", grip_out, grip_dir / "held.pmm")
cli("--pmx-map", grip_map, "undo", grip_out, grip_prev["token"], grip_dir / "undo.ydlp")
assert (grip_dir / "undo.ydlp").read_bytes() == grip_book.read_bytes()
ok("external grip-preview and grip-apply")


# --- 2.8 handoff-preview & handoff-apply ---
ho_dir = out / "wf_handoff"
ho_dir.mkdir()
(ho_dir / "case.x").write_text("""xof 0303txt 0032
Mesh Grip {4; -.4;-.4;-.3;, .4;-.4;-.3;, .4;.4;-.3;, -.4;.4;-.3;;
2; 3;0,2,1;, 3;0,3,2;; }
""", encoding="ascii")
(ho_dir / "panel.x").write_text("""xof 0303txt 0032
Mesh Panel {4; -4;10.6;5;, 4;10.6;5;, 4;10.75;5;, -4;10.75;5;;
2; 3;0,2,1;, 3;0,3,2;; }
""", encoding="ascii")
ho_pmm = ho_dir / "source.pmm"
cli("handoff-sample", ho_pmm)
ho_map, _ = make_map(ho_dir / SECRET_MAP, ho_pmm, {7: handoff_pmx, 19: handoff_pmx})
ho_scope = save(ho_dir / "scope.json", dict(
    actor=19, start=0, end=76, tracks=["m19/b0", "m19/b3", "m19/b5"],
    accessories=[8], cuts=[19], locks=[dict(track="m19/b4", start=0, end=76)]))
ho_book = ho_dir / "source.ydlp"
cli("--pmx-map", ho_map, "import", ho_pmm, 932, ho_scope, ho_book)
ho_info = cli("--pmx-map", ho_map, "info", ho_book)
ho_cast = [dict(id=role, actor=i, modelSha256=ho_info["dependencies"][f":pmx/{i}"], gaze=f"m{i}/b5")
           for i, role in [(7, "river"), (19, "cloud")]]
ho_shot = save(ho_dir / "shot.json", dict(
    scene="platform", name="case", summary="transfer", cast=ho_cast,
    start=0, end=76, revision=ho_info["revision"], prerollStart=0, pending=["carry"], plants=[]))
ho_snap = cli("--pmx-map", ho_map, "snapshot", ho_book, ho_shot)
ho_snap_p = save(ho_dir / "snapshot.json", ho_snap)
ho_ydl = ho_dir / "give.ydl"
ho_ydl.write_text(f"""snapshot {ho_snap['digest']}
give river 3 -0.2
receive cloud 3 0.2 -1.795
transfer 8 20
arrive 0 18 3
cut 19
release-op 6
meet 24
""", encoding="utf-8")
ho_prev = cli("--pmx-map", ho_map, "handoff-preview", ho_book, ho_snap_p, ho_ydl)
ho_out = ho_dir / "changed.ydlp"
assert cli("--pmx-map", ho_map, "handoff-apply", ho_book, ho_snap_p, ho_ydl, ho_prev["token"], ho_out) == ho_prev
assert cli("--pmx-map", ho_map, "info", ho_out)["revision"] == ho_prev["nextRevision"]
cli("--pmx-map", ho_map, "export", ho_out, ho_dir / "changed.pmm")
cli("--pmx-map", ho_map, "undo", ho_out, ho_prev["nextRevision"], ho_dir / "undo.ydlp")
assert (ho_dir / "undo.ydlp").read_bytes() == ho_book.read_bytes()
ok("external handoff-preview and handoff-apply")


# --- 2.9 clip-extract, clip-preview, clip-apply ---
clip_src_dir = out / "wf_clip_src"
clip_dst_dir = out / "wf_clip_dst"
desk_x = """xof 0303txt 0032
Mesh Desk {4; -1;.5;-1;, 1;.5;-1;, 1;.5;1;, -1;.5;1;;
2; 3;0,2,1;, 3;0,3,2;; }
"""
clip_tracks = ["m7/b3", "m7/b2"]

def setup_clip_project(folder: Path, pmx_file: Path, is_target: bool):
    folder.mkdir()
    for prop in ("table", "marker", "grip"):
        (folder / f"{prop}.x").write_text(desk_x, encoding="ascii")
    pmm = folder / "performance.pmm"
    cli("contact-sample", pmm)
    cmap, _ = make_map(folder / SECRET_MAP, pmm, {7: pmx_file, 19: pmx_file})
    if not is_target:
        timing = cli("--pmx-map", cmap, "inspect", pmm, 932)["timing"]
        kmap = {(t["track"], k["frame"]): k["offset"] for t in timing["tracks"] for k in t["keys"]}
        data = bytearray(pmm.read_bytes())
        for track, angles in zip(clip_tracks, ([0, 8, 14, 0, -10, -6, 0], [0, -4, -6, 0, 6, 2, 0])):
            for f, deg in enumerate(angles, 1):
                a = math.radians(deg) / 2
                struct.pack_into("<7f", data, kmap[track, f] + 32, 0, 0, 0, 0, 0, math.sin(a), math.cos(a))
        pmm.write_bytes(data)
    scope = save(folder / "scope.json", dict(
        actor=7, start=13 if is_target else 1, end=20 if is_target else 8,
        tracks=clip_tracks, locks=[dict(track="m7/b4", start=0, end=49)]))
    book = folder / "performance.ydlp"
    cli("--pmx-map", cmap, "import", pmm, 932, scope, book)
    return book, cmap

def clip_motion(book: Path, cmap: Path, target: bool):
    info = cli("--pmx-map", cmap, "info", book)
    joints = [dict(track=t, pmxIndex=i, axis="Z", min=-50, max=50)
              for t, i in zip(clip_tracks, [4, 3] if target else [3, 2])]
    goal = dict(source=clip_tracks[0], point=[] if target else [0, -0.56, 0], axis=[0, 0, 1],
                targetPoint=[0.336 if target else 0, 0.5, 0.19], tolerance=0.00005, accessory=2)
    return dict(revision=info["revision"], actor=7, start=info["scope"]["start"], end=info["scope"]["end"],
                mode="contact", goal=goal, joints=joints, iterations=16, maxError=0.00005,
                maxStep=45, maxAcceleration=90), info

clip_src_book, clip_src_map = setup_clip_project(clip_src_dir, std_pmx, False)
src_motion, _ = clip_motion(clip_src_book, clip_src_map, False)
capture_req = save(clip_src_dir / "capture.json", dict(
    origin="ExtWorkflow_take1", purpose="table-tap", localReuse=True, touch=4, motion=src_motion))
# Output containment: clip-extract outside template dir must fail under external PMX
cli("--pmx-map", clip_src_map, "clip-extract", clip_src_book, capture_req,
    out / "outside.ydlm", error="save in template directory with .ydlm")
assert not (out / "outside.ydlm").exists()
clip_file = clip_src_dir / "tap.ydlm"
extracted = cli("--pmx-map", clip_src_map, "clip-extract", clip_src_book, capture_req, clip_file)
assert extracted["sample"]["range"] < 0.00005
check_no_leak(clip_file.read_bytes(), "tap.ydlm")

clip_dst_book, clip_dst_map = setup_clip_project(clip_dst_dir, reverse_pmx, True)
dst_motion, dst_info = clip_motion(clip_dst_book, clip_dst_map, True)
place_req = save(clip_dst_dir / "placement.json", {
    "digest": extracted["entry"]["digest"], "purpose": "table-tap", "from": clip_tracks,
    "modelSha256": dst_info["dependencies"][":pmx/7"], "motion": dst_motion})
clip_prev = cli("--pmx-map", clip_dst_map, "clip-preview", clip_dst_book, clip_file, place_req)
assert clip_prev["after"]["range"] < 0.00005
clip_out = clip_dst_dir / "retargeted.ydlp"
assert cli("--pmx-map", clip_dst_map, "clip-apply", clip_dst_book, clip_file, place_req,
           clip_prev["token"], clip_out) == clip_prev
cli("--pmx-map", clip_dst_map, "export", clip_out, clip_dst_dir / "retargeted.pmm")
cli("--pmx-map", clip_dst_map, "undo", clip_out, clip_prev["nextRevision"], clip_dst_dir / "undo.ydlp")
assert (clip_dst_dir / "undo.ydlp").read_bytes() == clip_dst_book.read_bytes()
ok("external clip-extract, clip-preview, clip-apply and output containment")


# --- 2.10 feedback (summary, query-range, audit, preview, preview --frames, confirm) ---
fb_dir = out / "wf_feedback"
fb_dir.mkdir()
def floor_mesh(y):
    return f"Mesh Floor {{4; -8;{y};-1;, 0;{y};-1;, 0;{y};1;, -8;{y};1;;\n2; 3;0,2,1;, 3;0,3,2;; }}\n"
(fb_dir / "marker.x").write_text("xof 0303txt 0032\n" + floor_mesh(0) + floor_mesh(8.4), encoding="ascii")
fb_pmm = fb_dir / "scene.pmm"
cli("feedback-sample", fb_pmm)
fb_map, fb_recs = make_map(fb_dir / SECRET_MAP, fb_pmm, {7: feedback_pmx, 19: feedback_pmx})
fb_tracks = cli("--pmx-map", fb_map, "inspect", fb_pmm, 932)["timing"]["tracks"]
fb_off = {(t["track"], k["frame"]): k["offset"] for t in fb_tracks for k in t["keys"]}
fb_bytes = bytearray(fb_pmm.read_bytes())
fb_bytes[fb_off["accessory/0", 0] + 12] = 1
struct.pack_into("<f", fb_bytes, fb_off["accessory/0", 0] + 45, 0.1)
fb_pmm.write_bytes(fb_bytes)
fb_scope = save(fb_dir / "scope.json", dict(
    actor=7, start=0, end=76, tracks=["m7/b1", "m7/f0", "camera"],
    locks=[dict(track="m7/b4", start=0, end=76)], cuts=[19]))
fb_book = fb_dir / "original.ydlp"
cli("--pmx-map", fb_map, "import", fb_pmm, 932, fb_scope, fb_book)

def fb_cli(*args, error=None, code=1, prefix=None):
    pref = ["--pmx-map", fb_map] if prefix is None else prefix
    res = cli(*pref, "feedback", *args, error=error, code=code)
    if error is None:
        assert res["protocol"] == "YDL-FEEDBACK/1" and res["ok"]
        return res["data"]
    return res

fb_sum = fb_cli("summary", fb_book)
fb_sum_scoped = fb_cli("summary", fb_book, "--scoped")
assert fb_sum["modelSha256"] == hashlib.sha256(feedback_pmx.read_bytes()).hexdigest().upper()
fb_range = {k: fb_sum[k] for k in ("actor", "modelSha256", "revision")} | dict(start=19, end=76, track="m7/b1")
fb_short = save(fb_dir / "short.json", dict(fb_range, start=27, end=44))
fb_q = fb_cli("query-range", fb_book, fb_short, "--scoped", "--detail")
assert [k["frame"] for k in fb_q["keys"]] == [30, 35, 40]
fb_policy_obj = dict(
    range=fb_range, targets=[30, 40], keep=[65], maxRounds=2, maxEdits=4, maxDeltaDegrees=12,
    minGain=0.1, margin=0.04, points=[dict(name="face", bone="m7/b5", local=[0, 1, -0.6])],
    plants=[dict(track="m7/b6", start=25, end=46, tolerance=0.0001)],
    contacts=[dict(frame=30, probe=dict(source="m7/b6", point=[0, 0, 0], axis=[0, 1, 0],
                                        targetPoint=[-3.2, 0, 0], tolerance=0.0001, accessory=0))])
fb_policy = save(fb_dir / "policy.json", fb_policy_obj)
fb_audit = fb_cli("audit", fb_book, fb_policy)
initial_round = [dict(track="m7/b1", frame=30, action="hingeZ", values=[-14]),
                 dict(track="m7/b1", frame=40, action="hingeZ", values=[-16])]
fb_first = save(fb_dir / "first.json", dict(audit=fb_audit["audit"], rounds=[initial_round]))
fb_draft1 = fb_cli("preview", fb_book, fb_policy, fb_first)
residuals = fb_draft1["report"]["rounds"][0]["errors"]
fix_round = [dict(track="m7/b1", frame=e["frame"], action="hingeZ", values=[round(e["values"][0] - err, 4)])
             for e, err in zip(initial_round, residuals, strict=True)]
fb_repair = save(fb_dir / "repair.json", dict(audit=fb_audit["audit"], rounds=[initial_round, fix_round]))

# Output containment for feedback preview --frames outside template directory
cli("--pmx-map", fb_map, "feedback", "preview", fb_book, fb_policy, fb_repair, "--frames",
    out / "outside_frames", error="save review in template directory")
assert not (out / "outside_frames").exists()

fb_frames = fb_dir / "frames"
fb_draft2 = fb_cli("preview", fb_book, fb_policy, fb_repair, "--frames", fb_frames)
assert fb_draft2["images"] and len(list(fb_frames.glob("*.png"))) == 14
assert (fb_frames / "index.html").is_file() and (fb_frames / "compare.json").is_file()
fb_confirmed = fb_dir / "confirmed.ydlp"
fb_final = fb_cli("confirm", fb_book, fb_policy, fb_repair, fb_draft2["token"], fb_confirmed)
assert fb_final["confirmed"] and fb_final["report"] == fb_draft2["report"]
cli("--pmx-map", fb_map, "export", fb_confirmed, fb_dir / "confirmed.pmm")
cli("--pmx-map", fb_map, "undo", fb_confirmed, fb_final["report"]["nextRevision"], fb_dir / "undo.ydlp")
assert (fb_dir / "undo.ydlp").read_bytes() == fb_book.read_bytes()

# Feedback redaction under external PMX: malformed JSON, missing file & non-argument ArgumentException
bad_fb_json = fb_dir / "broken.json"
bad_fb_json.write_text('{"range":\n???}', encoding="utf-8")
err_json = fb_cli("audit", fb_book, bad_fb_json, error="invalid project or request JSON", code=2)
assert err_json["error"]["path"] is None and err_json["error"]["line"] == 1 and err_json["error"]["byteInLine"] == 0
err_io = fb_cli("audit", fb_book, fb_dir / "absent_policy.json", error="external binding or command failed", code=1)
assert err_io["error"]["where"] == "policy"
err_empty_proj = fb_cli("summary", "", error="external binding or command failed", code=1)
assert err_empty_proj["error"]["where"] == "project"
err_empty_pol = fb_cli("audit", fb_book, "", error="external binding or command failed", code=1)
assert err_empty_pol["error"]["where"] == "policy"
err_bad_op = fb_cli("nope", fb_book, error="summary book", code=2)
assert err_bad_op["error"]["where"] == "arguments"
# Also check feedback with --pmx prefix
assert fb_cli("summary", fb_book, "--scoped",
              prefix=["--pmx", 7, fb_recs[7], feedback_pmx, "--pmx", 19, fb_recs[19], feedback_pmx]) == fb_sum_scoped
ok("external feedback (summary, query-range, audit, preview, --frames, confirm, containment & redaction)")


# --- 2.11 mcp (stdio JSON-RPC launched with --pmx-map and --pmx) ---
mcp_serial = 0

@contextmanager
def mcp_session(prefix, *args):
    global mcp_serial
    with subprocess.Popen(["dotnet", dll, *map(str, prefix), "mcp", *map(str, args)],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as proc:
        def send(obj):
            proc.stdin.write(json.dumps(obj).encode("utf-8") + b"\n")
            proc.stdin.flush()

        def recv():
            line = proc.stdout.readline()
            assert line.endswith(b"\n"), line[:200]
            check_no_leak(line, "mcp stdout")
            item = json.loads(line)
            assert item["jsonrpc"] == "2.0" and ("result" in item) != ("error" in item)
            return item

        def rpc(method, params=None, notify=False):
            nonlocal send, recv
            global mcp_serial
            mcp_serial += 1
            msg = dict(jsonrpc="2.0", method=method)
            if not notify:
                msg["id"] = mcp_serial
            if params is not None:
                msg["params"] = params
            send(msg)
            if not notify:
                resp = recv()
                assert resp["id"] == msg["id"] and "result" in resp, resp
                return resp["result"]

        def call(name, arguments=None, fail=False):
            p = dict(name=name)
            if arguments is not None:
                p["arguments"] = arguments
            res = rpc("tools/call", p)
            assert res["isError"] == fail, res
            body = json.loads(res["content"][0]["text"])
            assert body == res["structuredContent"]
            return body

        try:
            init = rpc("initialize", dict(
                protocolVersion="2025-11-25", capabilities={},
                clientInfo=dict(name="ext-workflow", version="1")))
            assert init["protocolVersion"] == "2025-11-25"
            rpc("notifications/initialized", notify=True)
            tools = {t["name"]: t for t in rpc("tools/list")["tools"]}
            yield tools, call
        finally:
            proc.stdin.close()
            err = proc.stderr.read()
            check_no_leak(err, "mcp stderr")
            assert proc.wait() == 0 and err == b"" and proc.stdout.read() == b"", err[:200]

fb_repair_obj = json.loads(fb_repair.read_bytes())
fb_short_obj = json.loads(fb_short.read_bytes())
mcp_prefix = ["--pmx-map", fb_map]

with mcp_session(mcp_prefix, fb_book, fb_policy, "--draft") as (tools, call):
    assert set(tools) == {"summary", "query-range", "audit", "preview"}
    assert call("summary") == fb_sum_scoped
    assert call("query-range", dict(range=fb_short_obj, detail=True)) == fb_q
    assert call("audit") == fb_audit
    mcp_draft = call("preview", dict(patch=fb_repair_obj))
    assert mcp_draft == dict(fb_draft2, images=False)
    mcp_token = mcp_draft["token"]

mcp_confirmed = fb_dir / "mcp_confirmed.ydlp"
with mcp_session(mcp_prefix, fb_book, fb_policy, "--approve", mcp_token, mcp_confirmed) as (tools, call):
    assert set(tools) == {"summary", "query-range", "audit", "preview", "confirm"}
    # Mutating external PMX mid-session must fail closed without leaking paths
    orig_fb_pmx = feedback_pmx.read_bytes()
    try:
        feedback_pmx.write_bytes(orig_fb_pmx.replace(b"Twin", b"TWIN"))
        err_mut = call("summary", fail=True)
        assert err_mut == dict(where="project", message="request rejected"), err_mut
    finally:
        feedback_pmx.write_bytes(orig_fb_pmx)
    res_conf = call("confirm", dict(patch=fb_repair_obj, token=mcp_token))
    assert res_conf == dict(mcp_draft, confirmed=True)
    assert mcp_confirmed.read_bytes() == fb_confirmed.read_bytes()

# Also verify mcp launched with --pmx prefix
pmx_prefix = ["--pmx", 7, fb_recs[7], feedback_pmx, "--pmx", 19, fb_recs[19], feedback_pmx]
with mcp_session(pmx_prefix, fb_book) as (tools, call):
    assert set(tools) == {"summary", "query-range"}
    assert call("summary") == fb_sum_scoped

# Launching mcp without external selection fails closed with exit 2 and no leak
p_no_ext = subprocess.run(["dotnet", dll, "mcp", str(fb_book)], input=b"", capture_output=True)
check_no_leak(p_no_ext.stdout + p_no_ext.stderr, "mcp without external")
assert p_no_ext.returncode == 2 and not p_no_ext.stdout and p_no_ext.stderr.startswith(b"YDL MCP unavailable.")
ok("external mcp stdio JSON-RPC (initialize, tools/list, summary, query-range, audit, preview, confirm, mutation guard)")


# =====================================================================
# 3. Security & Negative Matrix (all verified for zero path leaks)
# =====================================================================
neg = out / "neg"
neg.mkdir()
core_dir = out / "core_ordinary"
core_src = core_dir / "take.pmm"
core_book = core_dir / "take.ydlp"
core_recs = core_ord["recs"]
core_map = core_ord["manifest"]

# Manifest schema & content rejections
empty_map = write_map(neg / "empty.json", [])
cli("--pmx-map", empty_map, "inspect", core_src, 932, error="empty external PMX map")

null_map = neg / "null.json"
null_map.write_text("null", encoding="utf-8")
cli("--pmx-map", null_map, "inspect", core_src, 932, error="empty external PMX map")

null_actors = neg / "null_actors.json"
null_actors.write_text('{"actors":null}', encoding="utf-8")
cli("--pmx-map", null_actors, "inspect", core_src, 932, error="invalid project or request JSON")

null_entry = neg / "null_entry.json"
null_entry.write_text('{"actors":[null]}', encoding="utf-8")
cli("--pmx-map", null_entry, "inspect", core_src, 932, error="invalid external PMX record")

empty_obj = neg / "empty_obj.json"
empty_obj.write_text("{}", encoding="utf-8")
cli("--pmx-map", empty_obj, "inspect", core_src, 932, error="invalid project or request JSON")
assert report_cli("--pmx-map", empty_obj, "inspect", core_src, 932, fail="binding", code="invalidJson")["argument"] == 3

missing_actor = save(neg / "missing_actor.json", dict(
    actors=[dict(record=core_recs[7], file=str(lead_pmx))]))
cli("--pmx-map", missing_actor, "inspect", core_src, 932, error="invalid project or request JSON")
assert report_cli("--pmx-map", missing_actor, "inspect", core_src, 932, fail="binding", code="invalidJson")["argument"] == 3

dup_key_map = neg / "dup_key.json"
dup_key_map.write_text(
    '{"actors":[],"actors":' + json.dumps([dict(actor=7, record=core_recs[7], file=str(lead_pmx))]) + '}',
    encoding="utf-8")
cli("--pmx-map", dup_key_map, "inspect", core_src, 932, error="invalid project or request JSON")
assert report_cli("--pmx-map", dup_key_map, "inspect", core_src, 932, fail="binding", code="invalidJson")["argument"] == 3

# Compare output containment with trailing directory separator (cannot target project dir itself or external dir)
cli("--pmx-map", core_map, "compare", core_book, core_dir / "edit.json", core_ord["token"],
    str(core_dir) + os.sep, "432", error="save review in template directory")
cli("--pmx-map", core_map, "compare", core_book, core_dir / "edit.json", core_ord["token"],
    str(out / "outside_cmp") + os.sep, "432", error="save review in template directory")

extra_root = save(neg / "extra_root.json", dict(
    actors=[dict(actor=7, record=core_recs[7], file=str(lead_pmx))], extra=1))
cli("--pmx-map", extra_root, "inspect", core_src, 932, error="invalid project or request JSON")
report_cli("--pmx-map", extra_root, "inspect", core_src, 932, fail="binding", code="invalidJson")

extra_entry = save(neg / "extra_entry.json", dict(
    actors=[dict(actor=7, record=core_recs[7], file=str(lead_pmx), extra=True)]))
cli("--pmx-map", extra_entry, "inspect", core_src, 932, error="invalid project or request JSON")

bad_json = neg / "malformed.json"
bad_json.write_bytes(b'{\n  "actors": [!] }')
cli("--pmx-map", bad_json, "inspect", core_src, 932, error="invalid project or request JSON")
err_mal = report_cli("--pmx-map", bad_json, "inspect", core_src, 932, fail="binding", code="invalidJson")
assert (err_mal["argument"], err_mal["line"], err_mal["byteInLine"]) == (3, 2, 13), err_mal

cli("--pmx-map", neg / "missing_manifest.json", "inspect", core_src, 932, error="external binding or command failed")
cli("--pmx-map", error="expected --pmx-map manifest.json")

# Oversized manifest (> 4 MiB)
huge_map = neg / "huge.json"
try:
    huge_map.write_bytes(b" " * ((4 << 20) + 16))
    cli("--pmx-map", huge_map, "inspect", core_src, 932, error="external PMX map exceeds 4 MiB")
finally:
    if huge_map.exists():
        huge_map.unlink()

# Invalid map paths
for bad_map_path in [neg / "bad.txt", neg / ".." / "bad.json", str(core_map) + ":ads.json", "//host/share/map.json"]:
    cli("--pmx-map", bad_map_path, "inspect", core_src, 932, error="invalid external PMX map path")

# Blank record
blank_rec = write_map(neg / "blank_rec.json", [dict(actor=7, record="   ", file=str(lead_pmx))])
cli("--pmx-map", blank_rec, "inspect", core_src, 932, error="invalid external PMX record")

# Duplicate actors: inside one manifest, across two --pmx-map flags, across --pmx + --pmx-map
dup_in = write_map(neg / "dup_in.json", [
    dict(actor=7, record=core_recs[7], file=str(lead_pmx)),
    dict(actor=7, record=core_recs[7], file=str(support_pmx)),
])
cli("--pmx-map", dup_in, "inspect", core_src, 932, error="invalid or duplicate external PMX actor")
cli("--pmx-map", core_map, "--pmx-map", core_map, "inspect", core_src, 932,
    error="invalid or duplicate external PMX actor")
cli("--pmx", 7, core_recs[7], lead_pmx, "--pmx-map", core_map, "inspect", core_src, 932,
    error="invalid or duplicate external PMX actor")

# Actor out of byte range (-1, 256)
for bad_actor in (-1, 256):
    m = write_map(neg / f"actor_{bad_actor}.json", [dict(actor=bad_actor, record=core_recs[7], file=str(lead_pmx))])
    cli("--pmx-map", m, "inspect", core_src, 932, error="invalid or duplicate external PMX actor")

# Invalid PMX paths inside manifest (relative, traversal, non-.pmx, ADS, UNC)
for idx, bad_pmx in enumerate([
    "lead.pmx",
    str(vault / ".." / "lead.pmx"),
    str(vault / "white.bmp"),
    str(lead_pmx) + ":stream.pmx",
    "//host/share/file.pmx",
]):
    m = write_map(neg / f"bad_pmx_{idx}.json", [dict(actor=7, record=core_recs[7], file=bad_pmx)])
    cli("--pmx-map", m, "inspect", core_src, 932, error="invalid external PMX path")

# Stale record & unknown actor
stale_map = write_map(neg / "stale.json", [
    dict(actor=7, record=core_recs[19], file=str(lead_pmx)),
    dict(actor=19, record=core_recs[19], file=str(support_pmx)),
])
cli("--pmx-map", stale_map, "inspect", core_src, 932, error="unknown actor or stale PMM record")
unknown_map = write_map(neg / "unknown.json", [dict(actor=99, record=core_recs[7], file=str(lead_pmx))])
cli("--pmx-map", unknown_map, "inspect", core_src, 932, error="unknown actor or stale PMM record")

# Project inside model directory
inside_dir = neg / "model_and_proj"
inside_dir.mkdir()
inside_pmx = inside_dir / "a.pmx"
inside_pmx.write_bytes(timing_pmx)
inside_pmm = inside_dir / "inside.pmm"
inside_pmm.write_bytes(core_src.read_bytes())
inside_map, _ = make_map(neg / "inside_map.json", inside_pmm, {7: inside_pmx, 19: inside_pmx})
cli("--pmx-map", inside_map, "inspect", inside_pmm, 932, error="outside the model directory")

# Unsupported commands remain rejected for both --pmx-map and --pmx
for cmd in ("legacy-inspect", "export-vmd", "import-vmd", "clip-list", "sample", "timing-sample"):
    cli("--pmx-map", core_map, cmd, core_src, error="not supported")
    cli("--pmx", 7, core_recs[7], lead_pmx, cmd, core_src, error="not supported")

# Windows junction checks (on manifest dir AND on PMX dir inside manifest)
if os.name == "nt":
    import _winapi

    alias_map_dir = neg / "junc_map"
    _winapi.CreateJunction(str(fb_dir), str(alias_map_dir))
    try:
        junc_map = alias_map_dir / SECRET_MAP
        cli("--pmx-map", junc_map, "inspect", fb_pmm, 932, error="external binding or command failed")
        cli("--pmx-map", junc_map, "feedback", "summary", fb_book, error="external binding or command failed")
        p_junc_mcp = subprocess.run(["dotnet", dll, "--pmx-map", str(junc_map), "mcp", str(fb_book)],
                                    input=b"", capture_output=True)
        check_no_leak(p_junc_mcp.stdout + p_junc_mcp.stderr, "mcp junction map")
        assert p_junc_mcp.returncode == 1 and not p_junc_mcp.stdout
        assert "external binding or command failed" in json.loads(p_junc_mcp.stderr)["error"]
    finally:
        alias_map_dir.rmdir()

    alias_lib_dir = neg / "junc_lib"
    _winapi.CreateJunction(str(vault), str(alias_lib_dir))
    try:
        junc_pmx_map = write_map(neg / "junc_pmx_map.json", [
            dict(actor=7, record=fb_recs[7], file=str(alias_lib_dir / feedback_pmx.name)),
            dict(actor=19, record=fb_recs[19], file=str(alias_lib_dir / feedback_pmx.name)),
        ])
        cli("--pmx-map", junc_pmx_map, "inspect", fb_pmm, 932, error="external binding or command failed")
        fb_err = cli("--pmx-map", junc_pmx_map, "feedback", "summary", fb_book,
                     error="external binding or command failed", code=1)
        assert fb_err["protocol"] == "YDL-FEEDBACK/1"
        p_junc_pmx_mcp = subprocess.run(["dotnet", dll, "--pmx-map", str(junc_pmx_map), "mcp", str(fb_book)],
                                        input=b"", capture_output=True)
        check_no_leak(p_junc_pmx_mcp.stdout + p_junc_pmx_mcp.stderr, "mcp junction pmx")
        assert p_junc_pmx_mcp.returncode == 2 and not p_junc_pmx_mcp.stdout
        assert p_junc_pmx_mcp.stderr.startswith(b"YDL MCP unavailable.")
        inv_junc = cli("--pmx-map", junc_pmx_map, "assets", fb_pmm, 932)
        assert all(a["candidate"]["status"] == "unsafe or inaccessible" for a in inv_junc["actors"])
    finally:
        alias_lib_dir.rmdir()

ok("full security, schema, path, duplicate, unsupported-command and junction matrix")


# =====================================================================
# 4. Global zero-persistence & untouched external library verification
# =====================================================================
persisted_count = 0
for ext in ("*.ydlp", "*.ydlm", "*.pmm"):
    for artifact in out.rglob(ext):
        check_no_leak(artifact.read_bytes(), artifact.relative_to(out))
        persisted_count += 1
assert persisted_count >= 30, persisted_count
assert snapshot(vault) == vault_before and len(list(vault.iterdir())) == len(vault_before)
ok(f"zero external path persistence across {persisted_count} output artifacts and untouched vault")
