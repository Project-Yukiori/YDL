"""End-to-end parity, staging, UTF-8 JSON location and privacy checks for the 15 extended Ydl.Pmm --report-v1 commands."""
from copy import deepcopy
import hashlib
import json
import math
from pathlib import Path
from struct import pack, pack_into
import subprocess
import sys
from pmm.box import box
from pmm.rig import bitmap, integer, model, text

if not __debug__:
    raise RuntimeError("assertions required")

dll, output = sys.argv[1:]
out = Path(output).resolve()
out.mkdir()

MALFORMED_UTF8 = '{\n  "雪":!\n}'.encode("utf-8")
MALFORMED_UTF8_ARRAY = '[\n {"雪":!}\n]'.encode("utf-8")
MALFORMED_LINE = 2
MALFORMED_BYTE = 8

CANARIES = (
    "SecretActor",
    "SecretBone",
    "SecretMorph",
    "SecretLandmark",
    "SecretRegion",
    "SecretCorrection",
    "SecretHeaderCanary",
    "secret_vault",
    "secret_map.json",
    "System.",
    "StackTrace",
    str(out.name) + "/",
    str(out.name) + "\\",
)


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def sha256_file(path: Path) -> str:
    return sha256_bytes(path.read_bytes())


def snapshot(folder: Path) -> dict[Path, bytes]:
    return {p.relative_to(folder): p.read_bytes() for p in folder.rglob("*") if p.is_file()}


def write_json(path: Path, value) -> Path:
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


def check_canaries(raw: bytes, context):
    text_out = raw.decode("utf-8", errors="replace")
    for canary in CANARIES:
        assert canary not in text_out, (canary, context, text_out[:500])


def ordinary(*args, fail=False, watch: Path | None = None):
    if fail and watch is not None:
        before = snapshot(watch)
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if fail:
        assert p.returncode == 1 and not p.stdout, (args[:4], p.returncode, p.stdout[:200], p.stderr[:400])
        assert "error" in json.loads(p.stderr), p.stderr
        if watch is not None:
            assert snapshot(watch) == before, (args[:4], "mutated on failure")
        return json.loads(p.stderr)
    assert p.returncode == 0 and not p.stderr, (args[:4], p.returncode, p.stderr[:400])
    return json.loads(p.stdout) if p.stdout else None


def reported(*args, fail: str | None = None, code: str | None = None,
             arg: int | None = None, line: int | None = None, byte: int | None = None,
             watch: Path | None = None):
    if fail and watch is not None:
        before = snapshot(watch)
    p = subprocess.run(["dotnet", dll, "--report-v1", *map(str, args)], capture_output=True)
    check_canaries(p.stdout + p.stderr, args[:5])
    assert p.returncode == int(bool(fail)), (args[:5], p.returncode, p.stdout[:300], p.stderr[:400])
    assert not (p.stdout if fail else p.stderr), (args[:5], p.stdout[:200], p.stderr[:200])
    if fail and watch is not None:
        assert snapshot(watch) == before, (args[:5], "mutated on failure")
    payload = json.loads(p.stderr if fail else p.stdout)
    assert payload["schema"] == "ydl-cli/1" and payload["tool"] == "Ydl.Pmm", payload
    assert payload["ok"] == (not fail) and payload["exitCode"] == p.returncode, payload
    assert payload["stage"] == (fail or "complete"), (args[:5], payload)
    if fail:
        assert payload["result"] is None and payload["error"] is not None, payload
        err = payload["error"]
        assert set(err.keys()) == {"code", "argument", "line", "byteInLine"}, payload
        if code is not None:
            assert err["code"] == code, (args[:5], payload)
        if arg is not None:
            assert err["argument"] == arg, (args[:5], payload)
        if line is not None or byte is not None:
            assert (err["line"], err["byteInLine"]) == (line, byte), (args[:5], payload)
        return err
    assert payload["error"] is None, payload
    # Compute expected command name after --pmx / --pmx-map prefixes.
    i = 0
    while i < len(args) and args[i] in ("--pmx", "--pmx-map"):
        i += 4 if args[i] == "--pmx" else 2
    assert payload["command"] == args[i], (args[:i + 2], payload)
    return payload["result"]


def ok(name: str):
    print("PASS", name, flush=True)


def make_secret_pmx(**kwargs) -> bytes:
    raw = model(**kwargs)
    replaced = raw.replace(text("Twin"), text("SecretActor"), 1)
    assert replaced != raw
    return replaced


def make_map(folder: Path, pmm_path: Path, pmx_by_actor: dict[int, Path], page: int = 932) -> tuple[Path, list[str]]:
    actors = ordinary("assets", pmm_path, page)["actors"]
    recs = {a["index"]: a["record"] for a in actors}
    entries = [dict(actor=idx, record=recs[idx], file=str(path.resolve())) for idx, path in pmx_by_actor.items()]
    map_path = write_json(folder / "secret_map.json", dict(actors=entries))
    return map_path, ["--pmx-map", str(map_path)]


def build_v1_pmm() -> tuple[bytes, list[dict], bytes]:
    header = b"Polygon Movie maker 0001".ljust(30, b"\0")
    name = "双子".encode("cp932").ljust(20, b"\0")
    tail = b"YDL\x00\xfe\x88"
    curve = bytes([20, 20, 107, 107])
    paths = [
        b"../secret_vault/SecretActorA.pmd".ljust(256, b"\0"),
        b"secret_vault/SecretActorB.pmd".ljust(256, b"\0"),
    ]

    def actor_bytes(i: int, index: int) -> bytes:
        data = bytes([index]) + name + paths[i] + pack("<BB5iB2i", i, 1, 1, 0, 0, 0, 0, 0, 0, 60)

        def pose(x: float) -> bytes:
            return curve * 4 + pack("<7fB", x, 0, 0, 0, 0, 0, 1, 0)

        data += pack("<3i", 0, 0, 0) + pose(0) + pack("<3i", 0, 0, 33) + pose(0)
        data += pack("<5i", 1, 33, 30, 1, 0) + pose(2.5 - i)
        data += pack("<3ifB", 0, 0, 17, 0, 0) + pack("<5ifB", 1, 17, 40, 0, 0, 0.75, 0)
        data += pack("<3i3Bi", 0, 0, 0, 1, 1, 0, 0)
        data += pack("<7fiBB", 0, 0, 0, 0, 0, 0, 1, 1234, 0, 0) * 2 + pack("<fB", 0.5, 1)
        return data

    def shot(distance: float) -> bytes:
        return pack("<7f", distance, 0, 10, 0, 0, 0, 0) + curve * 6 + pack("<BiB", 0, 35, 0)

    data = header + pack("<3if6xBB", 640, 480, 240, 35, 7, 2) + name * 2
    data += actor_bytes(0, 7) + actor_bytes(1, 19)
    data += pack("<3i", 0, 0, 42) + shot(-25) + pack("<5i", 1, 42, 50, 0, 0) + shot(-19)
    data += pack("<9fB", 0, 10, 0, 0, 0, -25, 0, 0, 0, 0)
    data += pack("<3i6fBi6f", 0, 0, 0, 0.6, 0.6, 0.6, 0, -1, 1, 0, 0, 0.6, 0.6, 0.6, 0, -1, 1)
    data += pack("<BiB", 0, 0, 0)
    data += pack("<4i4B2iB", 27, 0, 0, 0, 0, 0, 0, 0, 0, 60, 0) + bytes(256)
    data += pack("<2if", 0, 0, 1) + bytes(256) + pack("<3if", 0, 0, 0, 1) + bytes(256)
    data += pack("<4Bf2if", 0, 1, 1, 1, 30, 0, 0, 0.5) + tail
    refs = [dict(position=i, index=idx, record=sha256_bytes(bytes([idx]) + paths[i]))
            for i, idx in enumerate((7, 19))]
    return data, refs, tail


# =====================================================================
# 1. bindings (local + --pmx-map, clean + broken, invalid page 933)
# =====================================================================
def test_bindings():
    folder = out / "s1_bindings"
    vault = folder / "secret_vault"
    proj = folder / "proj"
    vault.mkdir(parents=True)
    proj.mkdir()

    src = proj / "scene.pmm"
    ordinary("timing-sample", src)
    clean_pmx = make_secret_pmx(timing=True)
    (proj / "actor.pmx").write_bytes(clean_pmx)
    (proj / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (proj / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
    (proj / "cues.wav").write_bytes(b"audio")

    ord_clean = ordinary("bindings", src, 932)
    rep_clean = reported("bindings", src, 932)
    assert rep_clean["codePage"] == ord_clean["ansiCodePage"] == 932
    assert rep_clean["unique"] is ord_clean["unique"] is True
    assert len(rep_clean["actors"]) == len(ord_clean["actors"]) == 2
    for ra, oa in zip(rep_clean["actors"], ord_clean["actors"], strict=True):
        assert ra == {
            "index": oa["index"],
            "record": oa["record"],
            "external": oa["external"],
            "status": oa["status"],
            "sha256": oa["sha256"],
            "unique": oa["unique"],
            "boneCount": len(oa["bones"]),
            "boneIssueCount": sum(1 for b in oa["bones"] if b["issues"]),
            "morphCount": len(oa["morphs"]),
            "morphIssueCount": sum(1 for m in oa["morphs"] if m["issues"]),
        }
        assert ra["boneIssueCount"] == 0 and ra["morphIssueCount"] == 0

    broken_pmx = clean_pmx.replace(text("右ひじ"), text("SecretBone")).replace(text("Blink"), text("SecretMorph"))
    ext_pmx = vault / "SecretActor.pmx"
    ext_pmx.write_bytes(broken_pmx)
    (vault / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    _, prefix = make_map(folder, src, {7: ext_pmx})

    ord_broken = ordinary(*prefix, "bindings", src, 932)
    rep_broken = reported(*prefix, "bindings", src, 932)
    assert rep_broken["unique"] is False and ord_broken["unique"] is False
    a0, a1 = rep_broken["actors"]
    assert a0["external"] is True and a0["unique"] is False
    assert a0["boneIssueCount"] == 1 and a0["morphIssueCount"] == 1
    assert a0["sha256"] == sha256_bytes(broken_pmx)
    assert a1["external"] is False and a1["unique"] is True
    assert a1["boneIssueCount"] == 0 and a1["morphIssueCount"] == 0

    # Invalid numeric page 933 and non-numeric page both report arguments at prefix + 4.
    reported("bindings", src, 933, fail="arguments", code="invalidArguments", arg=4, watch=folder)
    reported("bindings", src, "bad", fail="arguments", code="invalidArguments", arg=4, watch=folder)
    reported(*prefix, "bindings", src, 933, fail="arguments", code="invalidArguments", arg=6, watch=folder)
    ok("bindings parity, broken external map counts, invalid page 933 and zero canary leaks")


# =====================================================================
# 2. legacy-inspect (v1, v2, unrecognized canary, invalid page, metadata JSON, --pmx/--pmx-map rejection)
# =====================================================================
def test_legacy_inspect():
    folder = out / "s2_legacy"
    vault = folder / "secret_vault"
    folder.mkdir()
    vault.mkdir()

    raw_v1, refs, tail = build_v1_pmm()
    v1_path = folder / "v1.pmm"
    v1_path.write_bytes(raw_v1)

    # Unrecognized file with canary header bytes must NEVER echo raw bytes.
    unrec = folder / "unrec.pmm"
    unrec.write_bytes(b"SecretHeaderCanary\x00\x01\x02\x03\x04\x05\x06\x07\x08\x09\x0a\x0b")
    ord_unrec = ordinary("legacy-inspect", unrec, 932)
    rep_unrec = reported("legacy-inspect", unrec, 932)
    assert rep_unrec == {
        "status": "unrecognized",
        "headerVersion": 0,
        "sha256": ord_unrec["sha256"],
        "codePage": 932,
        "trackSource": "none",
        "modelListComplete": False,
        "encounteredCount": 0,
        "nextRequired": None,
        "actorCount": None,
        "writerAccepted": None,
        "byteExact": None,
        "unknownTailLength": None,
        "unknownTailPreserved": None,
        "failureOffset": None,
    }

    # Header-only v1
    hdr_only = folder / "hdr.pmm"
    hdr_only.write_bytes(b"Polygon Movie maker 0001".ljust(30, b"\0"))
    rep_hdr = reported("legacy-inspect", hdr_only, 932)
    assert rep_hdr["status"] == "header-only" and rep_hdr["headerVersion"] == 1 and rep_hdr["actorCount"] is None

    # v1 needs-metadata (0 models supplied)
    ord_need0 = ordinary("legacy-inspect", v1_path, 932)
    rep_need0 = reported("legacy-inspect", v1_path, 932)
    assert rep_need0["status"] == "needs-metadata"
    assert rep_need0["encounteredCount"] == 1
    assert rep_need0["nextRequired"] == refs[0]
    assert set(rep_need0["nextRequired"].keys()) == {"position", "index", "record"}
    assert rep_need0["sha256"] == ord_need0["sha256"]
    assert rep_need0["failureOffset"] is None

    # v1 partial metadata (1 of 2 models)
    models = [
        dict(r, bones=[dict(index=0, name="SecretBone"), dict(index=1, name="腕")],
             morphs=[dict(index=0, name="SecretMorph")], constraints=[1])
        for r in refs
    ]
    manifest = dict(sha256=sha256_bytes(raw_v1), models=models)
    partial_meta = write_json(folder / "partial.json", dict(manifest, models=models[:1]))
    rep_partial = reported("legacy-inspect", v1_path, 932, partial_meta)
    assert rep_partial["status"] == "needs-metadata" and rep_partial["encounteredCount"] == 2
    assert rep_partial["nextRequired"] == refs[1] and rep_partial["trackSource"] == "explicit manifest"

    # v1 complete metadata -> parsed
    full_meta = write_json(folder / "full.json", manifest)
    ord_parsed = ordinary("legacy-inspect", v1_path, 932, full_meta)
    rep_parsed = reported("legacy-inspect", v1_path, 932, full_meta)
    assert rep_parsed == {
        "status": "parsed",
        "headerVersion": 1,
        "sha256": ord_parsed["sha256"],
        "codePage": 932,
        "trackSource": "explicit manifest",
        "modelListComplete": True,
        "encounteredCount": 2,
        "nextRequired": None,
        "actorCount": 2,
        "writerAccepted": True,
        "byteExact": True,
        "unknownTailLength": len(tail),
        "unknownTailPreserved": True,
        "failureOffset": None,
    }

    # v1 truncated -> invalid-layout with failureOffset only (no failure.field)
    trunc = folder / "trunc.pmm"
    trunc_bytes = raw_v1[:410]
    trunc.write_bytes(trunc_bytes)
    trunc_meta = write_json(folder / "trunc.json", dict(manifest, sha256=sha256_bytes(trunc_bytes)))
    ord_trunc = ordinary("legacy-inspect", trunc, 932, trunc_meta)
    rep_trunc = reported("legacy-inspect", trunc, 932, trunc_meta)
    assert rep_trunc["status"] == "invalid-layout"
    assert rep_trunc["failureOffset"] == ord_trunc["failure"]["offset"]
    assert rep_trunc["actorCount"] is None and "field" not in json.dumps(rep_trunc)

    # v2 parsed without metadata
    v2_path = folder / "v2.pmm"
    ordinary("sample", v2_path)
    ord_v2 = ordinary("legacy-inspect", v2_path, 932)
    rep_v2 = reported("legacy-inspect", v2_path, 932)
    assert rep_v2["status"] == "parsed" and rep_v2["headerVersion"] == 2
    assert rep_v2["trackSource"] == "embedded" and rep_v2["actorCount"] == len(ord_v2["parsed"]["actors"])
    assert rep_v2["byteExact"] is True and rep_v2["writerAccepted"] is True

    # Malformed UTF-8 metadata JSON -> stage=metadata, code=invalidJson, arg=5, line=2, byteInLine=8
    bad_json = folder / "bad.json"
    bad_json.write_bytes(MALFORMED_UTF8)
    reported("legacy-inspect", v1_path, 932, bad_json,
             fail="metadata", code="invalidJson", arg=5, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=folder)

    # Semantic metadata error -> stage=metadata, code=rejected, arg=5 (NOT invalidJson!)
    wrong_sha = write_json(folder / "wrong_sha.json", dict(manifest, sha256="0" * 64))
    reported("legacy-inspect", v1_path, 932, wrong_sha,
             fail="metadata", code="rejected", arg=5, watch=folder)

    # Invalid page 933 -> stage=arguments, code=invalidArguments, arg=4
    reported("legacy-inspect", v1_path, 933,
             fail="arguments", code="invalidArguments", arg=4, watch=folder)

    # Reject --pmx and --pmx-map under --report-v1
    dummy_pmx = vault / "SecretActor.pmx"
    dummy_pmx.write_bytes(make_secret_pmx())
    dummy_map = write_json(folder / "secret_map.json", dict(actors=[dict(actor=7, record=refs[0]["record"], file=str(dummy_pmx))]))
    reported("--pmx", 7, refs[0]["record"], dummy_pmx, "legacy-inspect", v1_path, 932,
             fail="arguments", code="invalidArguments", watch=folder)
    reported("--pmx-map", dummy_map, "legacy-inspect", v1_path, 932,
             fail="arguments", code="invalidArguments", watch=folder)
    ok("legacy-inspect parity, canary header suppression, UTF-8 metadata error, page 933 and --pmx/--pmx-map rejection")


# =====================================================================
# 3. observe, camera, seam, impact (parity + --pmx-map + malformed UTF-8 JSON)
# =====================================================================
def test_diagnostics():
    folder = out / "s3_diag"
    vault = folder / "secret_vault"
    proj = folder / "proj"
    vault.mkdir(parents=True)
    proj.mkdir()

    ext_pmx = vault / "SecretActor.pmx"
    ext_pmx.write_bytes(make_secret_pmx())
    (vault / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (proj / "actor.pmx").write_bytes(make_secret_pmx())
    (proj / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (proj / "marker.x").write_text("xof 0303txt 0032\nMesh M { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n", encoding="ascii")
    (proj / "table.x").write_text(box(), encoding="ascii")
    (proj / "grip.x").write_text(box(), encoding="ascii")

    # 3a. impact + observe on impact-sample (local + --pmx-map)
    imp_src = proj / "impact.pmm"
    ordinary("impact-sample", imp_src)
    _, imp_prefix = make_map(folder, imp_src, {7: ext_pmx, 19: ext_pmx})
    imp_scope = write_json(proj / "imp_scope.json", dict(
        actor=7, start=21, end=75, tracks=["m7/b1", "m7/b4"],
        locks=[dict(track="m7/b4", start=0, end=76)]))
    imp_book = proj / "imp.ydlp"
    ordinary(*imp_prefix, "import", imp_src, 932, imp_scope, imp_book)
    imp_local_book = proj / "imp_local.ydlp"
    ordinary("import", imp_src, 932, imp_scope, imp_local_book)

    bad_json = proj / "bad_utf8.json"
    bad_json.write_bytes(MALFORMED_UTF8)
    bad_array_json = proj / "bad_utf8_array.json"
    bad_array_json.write_bytes(MALFORMED_UTF8_ARRAY)

    # observe (with verifyFrames, SecretRegion and SecretCorrection!)
    obs_req = write_json(proj / "obs_req.json", dict(
        actor=7, tracks=["m7/b1", "m7/b3", "m7/f0", "camera"], start=25, end=33,
        verifyFrames=[25, 30],
        regions=[dict(label="SecretRegion", min=[-5, 0, -5], max=[5, 20, 5])],
        corrections=[dict(track="m7/f0", modelSha256=sha256_file(ext_pmx), label="SecretCorrection")]))
    for prefix, book in (([], imp_local_book), (imp_prefix, imp_book)):
        ord_obs = ordinary(*prefix, "observe", book, obs_req)
        rep_obs = reported(*prefix, "observe", book, obs_req)
        assert rep_obs == {
            "revision": ord_obs["revision"],
            "actor": 7,
            "start": 25,
            "end": 33,
            "frameCount": 8,
            "trackCount": 4,
            "verifiedCount": 2,
            "verifiedAllEqual": True,
            "substitutedSavedLight": ord_obs["substitutedSavedLight"],
            "physicsSimulationMode": ord_obs["physicsSimulationMode"],
            "hasRhythm": False,
            "hasContact": False,
            "hasPoseIntent": False,
        }
        p_len = len(prefix)
        reported(*prefix, "observe", book, bad_json,
                 fail="request", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=folder)

    # impact
    patch = write_json(proj / "patch.json", [dict(track="m7/b1", frame=30, action="turnZ", values=[-15])])
    imp_query = write_json(proj / "imp_query.json", dict(
        tracks=["m7/b1", "m7/b3", "m7/b4", "m7/b5", "m19/b1", "accessory/8"],
        start=25, end=36, detail=False))
    for prefix, book in (([], imp_local_book), (imp_prefix, imp_book)):
        ord_imp = ordinary(*prefix, "impact", book, patch, imp_query)
        rep_imp = reported(*prefix, "impact", book, patch, imp_query)
        traces = ord_imp["impact"]["traces"]
        assert rep_imp == {
            "revision": ord_imp["revision"],
            "actor": 7,
            "token": ord_imp["token"],
            "editCount": len(ord_imp["changes"]),
            "pmIn": ord_imp["pmIn"],
            "pmOut": ord_imp["pmOut"],
            "start": 25,
            "end": 36,
            "trackCount": len(traces),
            "worldChangedTraces": sum(1 for t in traces if t["world"]["changed"] > 0),
            "localChangedTraces": sum(1 for t in traces if t["local"]["changed"] > 0),
            "worldChangedSamples": sum(t["world"]["changed"] for t in traces),
            "localChangedSamples": sum(t["local"]["changed"] for t in traces),
            "unknownLocalSamples": sum(t["local"]["unknown"] for t in traces),
            "substitutedSavedLight": ord_imp["impact"]["substitutedSavedLight"],
        }
        assert rep_imp["worldChangedTraces"] == 4 and rep_imp["localChangedTraces"] == 1
        p_len = len(prefix)
        reported(*prefix, "impact", book, bad_array_json, imp_query,
                 fail="patch", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=folder)
        reported(*prefix, "impact", book, patch, bad_json,
                 fail="query", code="invalidJson", arg=p_len + 5, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=folder)

    # 3b. camera (with SecretLandmark + orbit + verifyFrames + --pmx-map)
    cam_src = proj / "cam.pmm"
    ordinary("camera-sample", cam_src)
    _, cam_prefix = make_map(folder, cam_src, {7: ext_pmx, 19: ext_pmx})
    cam_scope = write_json(proj / "cam_scope.json", dict(actor=7, start=0, end=76, tracks=["camera"], locks=[], cuts=[19]))
    cam_book = proj / "cam.ydlp"
    ordinary(*cam_prefix, "import", cam_src, 932, cam_scope, cam_book)
    cam_local = proj / "cam_local.ydlp"
    ordinary("import", cam_src, 932, cam_scope, cam_local)
    cam_req = write_json(proj / "cam_req.json", dict(
        actor=7, start=0, end=3,
        points=[dict(name="SecretLandmark", bone="m7/b0", local=[1, 12.4, -0.5])],
        orbit=dict(pivot="SecretLandmark", **{"from": -20, "to": 20, "segments": 4}),
        verifyFrames=[0, 2]))
    for prefix, book in (([], cam_local), (cam_prefix, cam_book)):
        ord_cam = ordinary(*prefix, "camera", book, cam_req)
        rep_cam = reported(*prefix, "camera", book, cam_req)
        all_views = ord_cam["current"] + ord_cam["midpoints"] + [v for o in ord_cam["orbits"] for v in o["views"]]
        assert rep_cam == {
            "revision": ord_cam["revision"],
            "actor": 7,
            "start": 0,
            "end": 3,
            "width": ord_cam["width"],
            "height": ord_cam["height"],
            "pointCount": 1,
            "viewCount": ord_cam["counts"]["views"],
            "availableViews": sum(1 for v in all_views if v["state"] == "available"),
            "blockedViews": sum(1 for v in all_views if v["state"] == "blocked"),
            "unknownViews": sum(1 for v in all_views if v["state"] == "unknown"),
            "wallViews": ord_cam["counts"]["wallViews"],
            "rayCast": ord_cam["counts"]["cast"],
            "rayBlocked": ord_cam["counts"]["blocked"],
            "rayUncertain": ord_cam["counts"]["uncertain"],
            "rayClipped": ord_cam["counts"]["clipped"],
            "orbitFrameCount": len(ord_cam["orbits"]),
            "verifiedCount": 2,
            "substitutedSavedLight": ord_cam["substitutedSavedLight"],
        }
        assert rep_cam["availableViews"] + rep_cam["blockedViews"] + rep_cam["unknownViews"] == rep_cam["viewCount"]
        p_len = len(prefix)
        reported(*prefix, "camera", book, bad_json,
                 fail="request", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=folder)

    # 3c. seam (none, proposed, kept + --pmx-map + malformed UTF-8 JSON)
    seam_seed = proj / "seam_seed.pmm"
    ordinary("sample", seam_seed)
    inv = ordinary("inspect", seam_seed, 932)["timing"]
    offs = {(t["track"], k["frame"]): k["offset"] for t in inv["tracks"] for k in t["keys"]}
    seam_bytes = bytearray(seam_seed.read_bytes())
    for f, x, curve in zip([25, 30, 35], [0, 0.625, 1.25], [[20, 20, 107, 107], [20, 20, 95, 111], [32, 48, 107, 107]]):
        pos = offs["m7/b1", f]
        pack_into("<f", seam_bytes, pos + 32, x)
        seam_bytes[pos + 16:pos + 20] = bytes(curve)
    seam_src = proj / "seam.pmm"
    seam_src.write_bytes(seam_bytes)
    _, seam_prefix = make_map(folder, seam_src, {7: ext_pmx, 19: ext_pmx})
    seam_scope = write_json(proj / "seam_scope.json", dict(actor=7, start=0, end=76, tracks=["m7/b1", "camera"], locks=[]))
    seam_book = proj / "seam.ydlp"
    ordinary(*seam_prefix, "import", seam_src, 932, seam_scope, seam_book)
    seam_rev = ordinary(*seam_prefix, "info", seam_book)["revision"]

    req_none = write_json(proj / "seam_none.json", dict(revision=seam_rev, actor=7, track="m7/b1", start=0, end=76))
    ord_none = ordinary(*seam_prefix, "seam", seam_book, req_none)
    rep_none = reported(*seam_prefix, "seam", seam_book, req_none)
    assert rep_none == {
        "revision": seam_rev, "actor": 7, "start": 0, "end": 76, "camera": False,
        "jointCount": len(ord_none["joints"]),
        "adjustableJointCount": sum(1 for j in ord_none["joints"] if j["keep"] is None),
        "goalFrame": None, "proposalStatus": "none", "proposalReason": None,
        "proposedEditCount": 0, "pmOut": None,
    }

    goal_ok = dict(frame=30, velocity=0.125, tolerance=1e-5, maxSpeed=0.4, maxDeviation=0.5, maxEdgeChange=0.25, maxSamples=100)
    req_prop = write_json(proj / "seam_prop.json", dict(revision=seam_rev, actor=7, track="m7/b1", start=0, end=76, goal=goal_ok))
    ord_prop = ordinary(*seam_prefix, "seam", seam_book, req_prop)
    rep_prop = reported(*seam_prefix, "seam", seam_book, req_prop)
    assert rep_prop["proposalStatus"] == "proposed" and rep_prop["proposalReason"] is None
    assert rep_prop["proposedEditCount"] == len(ord_prop["proposal"]["edits"]) > 0
    assert rep_prop["pmOut"] == ord_prop["proposal"]["pmOut"] and rep_prop["goalFrame"] == 30

    goal_keep = dict(goal_ok, velocity=-0.125)
    req_keep = write_json(proj / "seam_keep.json", dict(revision=seam_rev, actor=7, track="m7/b1", start=0, end=76, goal=goal_keep))
    ord_keep = ordinary(*seam_prefix, "seam", seam_book, req_keep)
    rep_keep = reported(*seam_prefix, "seam", seam_book, req_keep)
    assert rep_keep["proposalStatus"] == "kept" and rep_keep["proposalReason"] == ord_keep["proposal"]["reason"] == "direction change"
    assert rep_keep["proposedEditCount"] == 0 and rep_keep["pmOut"] is None

    reported(*seam_prefix, "seam", seam_book, bad_json,
             fail="request", code="invalidJson", arg=6, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=folder)
    ok("observe, camera, seam and impact parity, --pmx-map prefix and UTF-8 JSON locations")


# =====================================================================
# 4. blend (combination-only + uncertain + allowed + SecretRegion + --pmx-map + UTF-8 JSON)
# =====================================================================
def test_blend():
    folder = out / "s4_blend"
    vault = folder / "secret_vault"
    proj = folder / "proj"
    vault.mkdir(parents=True)
    proj.mkdir()

    groups = {}

    def geometry(vertices, materials, mouth):
        smile = {i + mouth: (0, 0.32, 0) for i in [0, 3, 5, 6]}
        opening = {i + mouth: (0, -0.21, 0) for i in [0, 1, 4, 5]}

        def part(label, points, faces, bone=5):
            first = len(vertices)
            start = sum(len(m[2]) for m in materials) // 3
            groups[label] = list(range(start, start + len(faces)))
            vertices.extend(pack("<8fBBf", x, y, z, 0, 0, -1, 0, 0, 0, bone, 1) for x, y, z in points)
            materials.append((label, (0.8, 0.4, 0.2), [first + k for tri in faces for k in tri]))
            return first

        # combination-only cross
        pts_combo = [(0, 0, 0), (2, 0, 0), (0, 2, 0), (0.25, 0.25, 0.5), (0.25, 1, 1), (1, 0.25, 1)]
        first = part("combo", [(-0.5 + a * 0.5, 13.5 + b * 0.5, -1 + c * 0.5) for a, b, c in pts_combo], [(0, 1, 2), (3, 4, 5)])
        for i in range(first + 3, first + 6):
            smile[i] = opening[i] = (0, 0, -0.375 * 0.5)

        # uncertain pair
        pts_unc = [(37, 1, 0), (39, 1, 0), (37, 3, 0), (37.25, 1.25, 0.5), (37.25, 2, 0.5), (38, 1.25, 0.5)]
        f_unc = part("uncertain", pts_unc, [(0, 1, 2), (3, 4, 5)])
        smile[f_unc + 3] = (0, 0, -0.5)
        opening[f_unc + 3] = (0, 0, -0.5)

        res = integer(2)
        for name, offsets in [("笑い", smile), ("OpenM", opening)]:
            res += text(name) + text("") + pack("<BBi", 3, 1, len(offsets))
            res += b"".join(pack("<B3f", i, *delta) for i, delta in offsets.items())
        return res

    pmx_bytes = make_secret_pmx(timing=True, blend=geometry)
    ext_pmx = vault / "SecretActor.pmx"
    ext_pmx.write_bytes(pmx_bytes)
    (vault / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (proj / "actor.pmx").write_bytes(pmx_bytes)
    (proj / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (proj / "marker.x").write_text("xof 0303txt 0032\nMesh M { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n", encoding="ascii")
    (proj / "cues.wav").write_bytes(b"RIFF" + bytes(40))

    seed = proj / "seed.pmm"
    ordinary("timing-sample", seed)
    src = proj / "scene.pmm"
    src.write_bytes(seed.read_bytes().replace(b"Blink", b"OpenM"))
    _, prefix = make_map(folder, src, {7: ext_pmx, 19: ext_pmx})
    scope = write_json(proj / "scope.json", dict(actor=7, start=0, end=601, tracks=["m7/f0", "m7/f1"], locks=[]))
    book = proj / "scene.ydlp"
    ordinary(*prefix, "import", src, 932, scope, book)
    rev = ordinary(*prefix, "info", book)["revision"]

    faces = sorted(groups["combo"] + groups["uncertain"])
    req = write_json(proj / "blend_req.json", dict(
        revision=rev, actor=7, modelSha256=sha256_bytes(pmx_bytes),
        start=0, end=2,
        weights=[dict(track="m7/f0", pmxIndex=0, weight=1.0), dict(track="m7/f1", pmxIndex=1, weight=1.0)],
        faces=faces,
        allow=[dict(a=groups["combo"][0], b=groups["combo"][1])],
        maxVertices=50000, maxPairs=5000))
    ord_b = ordinary(*prefix, "blend", book, req)
    rep_b = reported(*prefix, "blend", book, req)
    assert rep_b == {
        "revision": rev,
        "actor": 7,
        "modelSha256": sha256_bytes(pmx_bytes),
        "start": 0,
        "end": 2,
        "frameCount": 2,
        "morphCount": 2,
        "faceCount": len(faces),
        "vertexCount": len(ord_b["vertices"]),
        "complete": ord_b["coverage"]["complete"],
        "visitedPerFrame": ord_b["coverage"]["visitedPerFrame"],
        "totalPerFrame": ord_b["coverage"]["totalPerFrame"],
        "combinedCrosses": sum(f["pairs"]["combinedCrosses"] for f in ord_b["frames"]),
        "permittedCrosses": sum(f["pairs"]["permitted"] for f in ord_b["frames"]),
        "uncertainPairs": sum(f["pairs"]["uncertain"] for f in ord_b["frames"]),
        "combinationOnlyCrosses": sum(
            1 for f in ord_b["frames"] for e in f["pairs"]["evidence"]
            if e["combined"]["state"] == "cross" and e["origin"] == "combination-only"),
        "substitutedSavedLight": ord_b["substitutedSavedLight"],
    }
    assert rep_b["combinationOnlyCrosses"] == 2 and rep_b["permittedCrosses"] == 2 and rep_b["uncertainPairs"] == 2

    # Region variant carrying SecretRegion canary name
    reg_req = write_json(proj / "blend_region.json", dict(
        revision=rev, actor=7, modelSha256=sha256_bytes(pmx_bytes),
        start=0, end=1,
        weights=[dict(track="m7/f0", pmxIndex=0, weight=1.0), dict(track="m7/f1", pmxIndex=1, weight=1.0)],
        region=dict(label="SecretRegion", min=[-2, 12, -3], max=[2, 16, 1]),
        maxVertices=50000, maxPairs=5000))
    rep_reg = reported(*prefix, "blend", book, reg_req)
    assert rep_reg["faceCount"] >= 2

    bad_json = proj / "bad.json"
    bad_json.write_bytes(MALFORMED_UTF8)
    reported(*prefix, "blend", book, bad_json,
             fail="request", code="invalidJson", arg=6, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=folder)
    ok("blend parity, combination-only/permitted/uncertain counts, SecretRegion canary and UTF-8 JSON error")


# =====================================================================
# 5. retime-preview, retime-apply, retime-expression (parity + protection/surface + stale token + save)
# =====================================================================
def test_retime():
    folder = out / "s5_retime"
    vault = folder / "secret_vault"
    vault.mkdir(parents=True)

    faces = {}

    def geometry(vertices, materials, mouth):
        base = [(0, 0, 0), (2, 0, 0), (0, 2, 0)]
        blade = [(0.25, 0.25, -0.5), (0.25, 1, 0.5), (1, 0.25, 0.5)]

        def tri(name, pts, bone=0):
            i = len(vertices)
            faces[name] = sum(len(m[2]) for m in materials) // 3
            vertices.extend(pack("<8fBBf", x, y, z, 0, 0, -1, 0, 0, 0, bone, 1) for x, y, z in pts)
            materials.append((name, (0.4, 0.5, 0.6), [i, i + 1, i + 2]))

        tri("base", base)
        tri("moving", blade, 1)
        tri("near", [(x, y, 0.00001) for x, y, z in base])
        return integer(1) + text("笑い") + text("") + pack("<BBiB3f", 3, 1, 1, mouth, 0, 0.32, 0)

    pmx_bytes = make_secret_pmx(blend=geometry)
    ext_pmx = vault / "SecretActor.pmx"
    ext_pmx.write_bytes(pmx_bytes)
    (vault / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    actor_sha = sha256_bytes(pmx_bytes)

    def setup_env(label: str, use_map: bool):
        proj = folder / label
        proj.mkdir()
        if not use_map:
            (proj / "actor.pmx").write_bytes(pmx_bytes)
            (proj / "white.bmp").write_bytes(bitmap((255, 255, 255)))
        for asset in ("table.x", "grip.x"):
            (proj / asset).write_text(box(), encoding="ascii")
        seed = proj / "seed.pmm"
        ordinary("camera-sample", seed)
        prefix = make_map(proj, seed, {7: ext_pmx, 19: ext_pmx})[1] if use_map else []
        inv = ordinary(*prefix, "inspect", seed, 932)["timing"]
        raw = bytearray(seed.read_bytes())
        arm = next(t for t in inv["tracks"] if t["track"] == "m7/b1")
        for k in arm["keys"]:
            if k["frame"] in (16, 17, 18, 19, 20, 21):
                pack_into("<5f", raw, k["offset"] + 40, -1 if k["frame"] <= 17 else 1, 0, 0, 0, 1)
        src = proj / "take.pmm"
        src.write_bytes(raw)
        if use_map:
            prefix = make_map(proj, src, {7: ext_pmx, 19: ext_pmx})[1]
        scope = write_json(proj / "scope.json", dict(
            actor=7, start=0, end=76, tracks=["m7/b0", "m7/b1", "m7/f0"], cuts=[19],
            locks=[dict(track="m19/b1", start=16, end=21, pin="relative")]))
        book = proj / "take.ydlp"
        ordinary(*prefix, "import", src, 932, scope, book)
        return proj, prefix, book

    def grp(face_name):
        return dict(actor=7, sha256=actor_sha, faces=[faces[face_name]])

    foot_ok = dict(maxFrames=100, windows=[dict(actor=7, start=16, end=21, foot="m7/b0", slideBudget=0.0)])
    foot_bad = dict(maxFrames=100, windows=[dict(actor=7, start=16, end=21, foot="m7/b3", slideBudget=0.0)])
    surf_ok = dict(start=16, end=21, left=grp("base"), right=grp("near"), maxPairs=100, maxVertices=100000)
    surf_bad = dict(start=16, end=21, left=grp("base"), right=grp("moving"), maxPairs=100, maxVertices=100000)

    # Twin local folders for byte-exact parity, plus --pmx-map folder
    ord_dir, _, ord_book = setup_env("ord_local", False)
    rep_dir, _, rep_book = setup_env("rep_local", False)
    ext_dir, ext_prefix, ext_book = setup_env("rep_ext", True)

    for proj, prefix, book, mode in ((ord_dir, [], ord_book, "ord"), (rep_dir, [], rep_book, "rep"), (ext_dir, ext_prefix, ext_book, "ext")):
        plain_req = write_json(proj / "plain.json", dict(speed=[1, 2]))
        ok_req = write_json(proj / "both_ok.json", dict(speed=[1, 2], protection=foot_ok, surface=surf_ok))
        p_fail_req = write_json(proj / "p_fail.json", dict(speed=[1, 2], protection=foot_bad, surface=surf_ok))
        s_fail_req = write_json(proj / "s_fail.json", dict(speed=[1, 2], protection=foot_ok, surface=surf_bad))
        expr_q = write_json(proj / "expr_q.json", dict(
            actor=7, basis="mapped", before=dict(start=0, end=20), after=dict(start=0, end=40),
            conditions=[dict(track="m7/f0", min=0.0, max=1.0)]))

        if mode == "ord":
            o_plain = ordinary("retime-preview", book, plain_req)
            o_ok = ordinary("retime-preview", book, ok_req)
            o_pfail = ordinary("retime-preview", book, p_fail_req)
            o_sfail = ordinary("retime-preview", book, s_fail_req)
            o_expr = ordinary("retime-expression", book, ok_req, expr_q)
            o_expr_fail = ordinary("retime-expression", book, p_fail_req, expr_q)
            o_applied = ordinary("retime-apply", book, ok_req, o_ok["token"], proj / "applied.ydlp")
            assert o_applied == o_ok
            baseline = (o_plain, o_ok, o_pfail, o_sfail, o_expr, o_expr_fail, (proj / "applied.ydlp").read_bytes())
            continue

        o_plain, o_ok, o_pfail, o_sfail, o_expr, o_expr_fail, o_applied_bytes = baseline
        p_len = len(prefix)

        r_plain = reported(*prefix, "retime-preview", book, plain_req)
        assert r_plain["allowed"] is True and r_plain["protectionPassed"] is None and r_plain["surfacePassed"] is None
        assert r_plain["pmIn"] == o_plain["pmIn"] and r_plain["pmOut"] == o_plain["pmOut"]
        assert r_plain["changeCount"] == len(o_plain["report"]["changes"])
        assert r_plain["markerCount"] == len(o_plain["report"]["markers"])
        assert r_plain["last"] == o_plain["report"]["last"] and r_plain["newLast"] == o_plain["report"]["newLast"]
        assert r_plain["shift"] == o_plain["report"]["mapping"]["shift"]
        if mode == "rep":
            assert r_plain["token"] == o_plain["token"]

        r_ok = reported(*prefix, "retime-preview", book, ok_req)
        assert r_ok["allowed"] is True and r_ok["protectionPassed"] is True and r_ok["surfacePassed"] is True
        if mode == "rep":
            assert r_ok["token"] == o_ok["token"]

        # Failing protection / surface on preview & expression -> exit 0, allowed=False, token=None!
        r_pfail = reported(*prefix, "retime-preview", book, p_fail_req)
        assert r_pfail["allowed"] is False and r_pfail["token"] is None
        assert r_pfail["protectionPassed"] is False and r_pfail["surfacePassed"] is True

        r_sfail = reported(*prefix, "retime-preview", book, s_fail_req)
        assert r_sfail["allowed"] is False and r_sfail["token"] is None
        assert r_sfail["protectionPassed"] is True and r_sfail["surfacePassed"] is False

        r_expr = reported(*prefix, "retime-expression", book, ok_req, expr_q)
        assert r_expr["allowed"] is True and r_expr["token"] == r_ok["token"]
        assert r_expr["basis"] == "mapped" and r_expr["conditionCount"] == 1
        assert r_expr["togetherBeforeRuns"] is None and r_expr["togetherOnsetShift"] is None
        assert r_expr["pairedCount"] == o_expr["expression"]["tracks"][0]["activity"]["paired"]

        r_expr_fail = reported(*prefix, "retime-expression", book, p_fail_req, expr_q)
        assert r_expr_fail["allowed"] is False and r_expr_fail["token"] is None

        # retime-apply with failing protection / surface -> stage=plan, code=rejected, arg=prefix+4, NO file written!
        blocked = proj / "blocked.ydlp"
        reported(*prefix, "retime-apply", book, p_fail_req, "bogus-token", blocked,
                 fail="plan", code="rejected", arg=p_len + 4, watch=proj)
        reported(*prefix, "retime-apply", book, s_fail_req, "bogus-token", blocked,
                 fail="plan", code="rejected", arg=p_len + 4, watch=proj)

        # retime-apply with stale/wrong token -> stage=approval, code=approvalRejected, arg=prefix+5, NO file written!
        reported(*prefix, "retime-apply", book, ok_req, r_plain["token"], blocked,
                 fail="approval", code="approvalRejected", arg=p_len + 5, watch=proj)

        # retime-apply valid -> byte-exact parity with ordinary (local mode)
        applied = proj / "applied.ydlp"
        r_app = reported(*prefix, "retime-apply", book, ok_req, r_ok["token"], applied)
        assert r_app == r_ok
        if mode == "rep":
            assert applied.read_bytes() == o_applied_bytes

        # retime-apply existing destination -> stage=save, code=rejected, arg=prefix+6, untouched!
        reported(*prefix, "retime-apply", book, ok_req, r_ok["token"], applied,
                 fail="save", code="rejected", arg=p_len + 6, watch=proj)

        # Malformed UTF-8 JSON on timing and query
        bad_json = proj / "bad.json"
        bad_json.write_bytes(MALFORMED_UTF8)
        reported(*prefix, "retime-preview", book, bad_json,
                 fail="timing", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=proj)
        reported(*prefix, "retime-apply", book, bad_json, r_ok["token"], blocked,
                 fail="timing", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=proj)
        reported(*prefix, "retime-expression", book, bad_json, expr_q,
                 fail="timing", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=proj)
        reported(*prefix, "retime-expression", book, ok_req, bad_json,
                 fail="query", code="invalidJson", arg=p_len + 5, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=proj)

    # Multi-condition retime-expression (together* fields on both mapped & absolute)
    multi_dir = folder / "multi_expr"
    multi_dir.mkdir()
    (multi_dir / "actor.pmx").write_bytes(make_secret_pmx(continuity=True))
    (multi_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (multi_dir / "ribbon.x").write_text("xof 0303txt 0032\nMesh R { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n", encoding="ascii")
    msrc = multi_dir / "scene.pmm"
    ordinary("continuity-sample", msrc)
    mscope = write_json(multi_dir / "scope.json", dict(actor=7, start=0, end=261, tracks=["m7/f0", "m7/f1"], cuts=[19], locks=[]))
    mbook = multi_dir / "book.ydlp"
    ordinary("import", msrc, 932, mscope, mbook)
    mtiming = write_json(multi_dir / "stretch.json", dict(speed=[1, 5]))
    mq_mapped = write_json(multi_dir / "mq_mapped.json", dict(
        actor=7, basis="mapped", before=dict(start=18, end=50), after=dict(start=90, end=250),
        conditions=[dict(track="m7/f0", min=0.28, max=0.31), dict(track="m7/f3", min=0.4, max=1.0)]))
    o_mm = ordinary("retime-expression", mbook, mtiming, mq_mapped)
    r_mm = reported("retime-expression", mbook, mtiming, mq_mapped)
    assert r_mm["conditionCount"] == 2 and r_mm["basis"] == "mapped"
    assert r_mm["togetherBeforeRuns"] == len(o_mm["expression"]["together"]["before"]) == 0
    assert r_mm["togetherAfterRuns"] == len(o_mm["expression"]["together"]["after"]) == 1
    assert r_mm["togetherActiveInsertedSpans"] == len(o_mm["expression"]["together"]["activeInserted"]) == 1
    assert r_mm["togetherGainedSpans"] == 0 and r_mm["togetherLostSpans"] == 0 and r_mm["togetherOnsetShift"] is None

    mtiming2 = write_json(multi_dir / "slow.json", dict(speed=[1, 2]))
    mq_abs = write_json(multi_dir / "mq_abs.json", dict(
        actor=7, basis="absolute", before=dict(start=18, end=120), after=dict(start=18, end=120),
        conditions=[dict(track="m7/f0", min=0.5, max=1.0), dict(track="m7/f3", min=0.3, max=1.0)]))
    o_ma = ordinary("retime-expression", mbook, mtiming2, mq_abs)
    r_ma = reported("retime-expression", mbook, mtiming2, mq_abs)
    assert r_ma["basis"] == "absolute" and r_ma["togetherOnsetShift"] == o_ma["expression"]["together"]["onsetShift"]
    ok("retime-preview, retime-apply, retime-expression parity, protection/surface refusal, approval, save and UTF-8 JSON")


# =====================================================================
# 6. vmd-draft, vmd-preview, vmd-copy (parity + conflict + --pmx-map + stale token + save)
# =====================================================================
def test_vmd_commands():
    folder = out / "s6_vmd"
    vault = folder / "secret_vault"
    vault.mkdir(parents=True)

    pmx_bytes = make_secret_pmx()
    ext_pmx = vault / "SecretActor.pmx"
    ext_pmx.write_bytes(pmx_bytes)
    (vault / "white.bmp").write_bytes(bitmap((255, 255, 255)))

    def fixed(name: str, width: int = 15) -> bytes:
        return name.encode("cp932").ljust(width, b"\0")

    def build_vmd(header: str, bones=(), morphs=(), cameras=()) -> bytes:
        sections = [bones, morphs, cameras, [], [], []]
        return fixed("Vocaloid Motion Data 0002", 30) + fixed(header, 20) + b"".join(
            pack("<I", len(rows)) + b"".join(rows) for rows in sections)

    curve = [16, 95, 66, 119]
    c64 = bytearray(64)
    c64[:16:4] = bytes(curve)
    actor_vmd_bytes = build_vmd(
        "SecretActor",
        bones=[fixed("右腕") + pack("<I7f", 30, -1.25, 81, -5, 0, 0, 0, 1) + c64,
               fixed("右腕") + pack("<I7f", 40, -1.25, 81, -5, 0, 0, 0, 1) + c64],
        morphs=[fixed("笑い") + pack("<If", 34, 0.375)])
    cam_vmd_bytes = build_vmd(
        "カメラ・照明",
        cameras=[pack("<I7f", 19, -31, 9, 8, 7, 0.1, 0.2, 0.3) + bytes(24) + pack("<IB", 45, 0),
                 pack("<I7f", 20, -22, 9, 8, 7, 0.1, 0.2, 0.3) + bytes(24) + pack("<IB", 45, 0)])

    def setup(name: str, use_map: bool):
        proj = folder / name
        proj.mkdir()
        if not use_map:
            (proj / "actor.pmx").write_bytes(pmx_bytes)
            (proj / "white.bmp").write_bytes(bitmap((255, 255, 255)))
        (proj / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
        src = proj / "scene.pmm"
        ordinary("sample", src)
        prefix = make_map(proj, src, {7: ext_pmx, 19: ext_pmx})[1] if use_map else []
        scope = write_json(proj / "scope.json", dict(
            actor=7, start=0, end=76, tracks=["m7/b1", "m7/f0", "camera"], locks=[], cuts=[19]))
        book = proj / "book.ydlp"
        ordinary(*prefix, "import", src, 932, scope, book)
        rev = ordinary(*prefix, "info", book)["revision"]
        return proj, prefix, src, book, rev

    ord_dir, _, _, ord_book, ord_rev = setup("ord_local", False)
    rep_dir, _, rep_src, rep_book, rep_rev = setup("rep_local", False)
    ext_dir, ext_prefix, ext_src, ext_book, ext_rev = setup("rep_ext", True)
    assert ord_rev == rep_rev

    # 6a. vmd-draft parity (actor + camera extended) + errors + --pmx/--pmx-map support & guards
    for proj, mode in ((ord_dir, "ord"), (rep_dir, "rep")):
        avmd = proj / "actor.vmd"
        cvmd = proj / "cam.vmd"
        avmd.write_bytes(actor_vmd_bytes)
        cvmd.write_bytes(cam_vmd_bytes)
        req_a = write_json(proj / "draft_a_req.json", dict(
            revision=ord_rev, sourceSha256=sha256_bytes(actor_vmd_bytes),
            actor=7, modelSha256=sha256_bytes(pmx_bytes), start=0, end=76,
            take=[dict(track="m7/b1", frame=30, action="x"),
                  dict(track="m7/b1", frame=30, action="curveX"),
                  dict(track="m7/f0", frame=34, action="weight")]))
        req_c = write_json(proj / "draft_c_req.json", dict(
            revision=ord_rev, sourceSha256=sha256_bytes(cam_vmd_bytes),
            actor=7, modelSha256=sha256_bytes(pmx_bytes), start=0, end=76, extended=True,
            take=[dict(track="camera", frame=19, action="distance"),
                  dict(track="camera", frame=20, action="distance")]))
        out_a = proj / "draft_a.json"
        out_c = proj / "draft_c.json"
        if mode == "ord":
            o_da = ordinary("vmd-draft", ord_book, avmd, req_a, out_a)
            o_dc = ordinary("vmd-draft", ord_book, cvmd, req_c, out_c)
            o_da_bytes, o_dc_bytes = out_a.read_bytes(), out_c.read_bytes()
        else:
            r_da = reported("vmd-draft", rep_book, avmd, req_a, out_a)
            r_dc = reported("vmd-draft", rep_book, cvmd, req_c, out_c)
            assert out_a.read_bytes() == o_da_bytes and out_c.read_bytes() == o_dc_bytes
            assert r_da == {
                "revision": rep_rev, "actor": 7,
                "sourceSha256": sha256_bytes(actor_vmd_bytes),
                "draftSha256": o_da["draftSha256"],
                "start": 0, "end": 76, "camera": False, "extended": False,
                "editCount": 3, "recordCount": len(o_da["records"]), "adoptedFieldCount": 3,
            }
            assert r_dc == {
                "revision": rep_rev, "actor": 7,
                "sourceSha256": sha256_bytes(cam_vmd_bytes),
                "draftSha256": o_dc["draftSha256"],
                "start": 0, "end": 76, "camera": True, "extended": True,
                "editCount": 2, "recordCount": len(o_dc["records"]), "adoptedFieldCount": 2,
            }
            # Existing output -> stage=save, code=rejected, arg=6
            reported("vmd-draft", rep_book, avmd, req_a, out_a,
                     fail="save", code="rejected", arg=6, watch=proj)
            # Malformed UTF-8 JSON request -> stage=request, code=invalidJson, arg=5
            bad_json = proj / "bad.json"
            bad_json.write_bytes(MALFORMED_UTF8)
            reported("vmd-draft", rep_book, avmd, bad_json, proj / "blocked.json",
                     fail="request", code="invalidJson", arg=5, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=proj)
            # Corrupt VMD -> stage=decode, code=rejected, arg=4
            corrupt_vmd = proj / "corrupt.vmd"
            corrupt_vmd.write_bytes(b"not a vmd")
            req_bad_vmd = write_json(proj / "bad_vmd_req.json", dict(
                revision=rep_rev, sourceSha256=sha256_bytes(b"not a vmd"),
                actor=7, modelSha256=sha256_bytes(pmx_bytes), start=0, end=76,
                take=[dict(track="m7/b1", frame=30, action="x")]))
            reported("vmd-draft", rep_book, corrupt_vmd, req_bad_vmd, proj / "blocked.json",
                     fail="decode", code="rejected", arg=4, watch=proj)
            # External --pmx and --pmx-map on vmd-draft succeed with zero canary leaks and strict guards
            ext_avmd = ext_dir / "actor.vmd"
            ext_cvmd = ext_dir / "cam.vmd"
            ext_avmd.write_bytes(actor_vmd_bytes)
            ext_cvmd.write_bytes(cam_vmd_bytes)
            ext_req_a = write_json(ext_dir / "draft_a_req.json", dict(
                revision=ext_rev, sourceSha256=sha256_bytes(actor_vmd_bytes),
                actor=7, modelSha256=sha256_bytes(pmx_bytes), start=0, end=76,
                take=[dict(track="m7/b1", frame=30, action="x"),
                      dict(track="m7/b1", frame=30, action="curveX"),
                      dict(track="m7/f0", frame=34, action="weight")]))
            ext_req_c = write_json(ext_dir / "draft_c_req.json", dict(
                revision=ext_rev, sourceSha256=sha256_bytes(cam_vmd_bytes),
                actor=7, modelSha256=sha256_bytes(pmx_bytes), start=0, end=76, extended=True,
                take=[dict(track="camera", frame=19, action="distance"),
                      dict(track="camera", frame=20, action="distance")]))
            ext_out_a = ext_dir / "draft_a.json"
            ext_out_c = ext_dir / "draft_c.json"
            r_ext_da = reported(*ext_prefix, "vmd-draft", ext_book, ext_avmd, ext_req_a, ext_out_a)
            r_ext_dc = reported(*ext_prefix, "vmd-draft", ext_book, ext_cvmd, ext_req_c, ext_out_c)
            assert ext_out_a.read_bytes() == o_da_bytes and ext_out_c.read_bytes() == o_dc_bytes
            check_canaries(ext_out_a.read_bytes(), "ext_out_a")
            check_canaries(ext_out_c.read_bytes(), "ext_out_c")
            assert r_ext_da == {
                "revision": ext_rev, "actor": 7,
                "sourceSha256": sha256_bytes(actor_vmd_bytes),
                "draftSha256": o_da["draftSha256"],
                "start": 0, "end": 76, "camera": False, "extended": False,
                "editCount": 3, "recordCount": len(o_da["records"]), "adoptedFieldCount": 3,
            }
            assert r_ext_dc == {
                "revision": ext_rev, "actor": 7,
                "sourceSha256": sha256_bytes(cam_vmd_bytes),
                "draftSha256": o_dc["draftSha256"],
                "start": 0, "end": 76, "camera": True, "extended": True,
                "editCount": 2, "recordCount": len(o_dc["records"]), "adoptedFieldCount": 2,
            }
            ext_recs = {a["index"]: a["record"] for a in ordinary("assets", ext_src, 932)["actors"]}
            ext_pmx_prefix = ["--pmx", 7, ext_recs[7], ext_pmx, "--pmx", 19, ext_recs[19], ext_pmx]
            ext_out_pmx = ext_dir / "draft_pmx.json"
            assert reported(*ext_pmx_prefix, "vmd-draft", ext_book, ext_avmd, ext_req_a, ext_out_pmx) == r_ext_da
            assert ext_out_pmx.read_bytes() == o_da_bytes

            # Negative guards: missing selection, stale record, wrong PMX file, out-of-folder .vmd and output
            reported("vmd-draft", ext_book, ext_avmd, ext_req_a, ext_dir / "blocked.json",
                     fail="open", code="rejected", arg=3, watch=ext_dir)
            reported("--pmx", 7, ext_recs[19], ext_pmx, "--pmx", 19, ext_recs[19], ext_pmx,
                     "vmd-draft", ext_book, ext_avmd, ext_req_a, ext_dir / "blocked.json",
                     fail="binding", code="rejected", arg=4, watch=ext_dir)
            wrong_pmx = vault / "SecretActor_wrong.pmx"
            wrong_pmx.write_bytes(pmx_bytes.replace(text("SecretActor"), text("OtherSecret"), 1))
            reported("--pmx", 7, ext_recs[7], wrong_pmx, "--pmx", 19, ext_recs[19], ext_pmx,
                     "vmd-draft", ext_book, ext_avmd, ext_req_a, ext_dir / "blocked.json",
                     fail="open", code="rejected", arg=11, watch=ext_dir)
            reported(*ext_prefix, "vmd-draft", ext_book, avmd, ext_req_a, ext_dir / "blocked.json",
                     fail="decode", code="rejected", arg=len(ext_prefix) + 4, watch=ext_dir)
            reported(*ext_prefix, "vmd-draft", ext_book, ext_avmd, ext_req_a, folder / "outside_draft.json",
                     fail="save", code="rejected", arg=len(ext_prefix) + 6, watch=ext_dir)

    # 6b. vmd-preview & vmd-copy (actor + camera, local + --pmx-map, stale token, save arg=prefix+7, Conflict)
    for proj, prefix, book, rev, mode in (
        (ord_dir, [], ord_book, ord_rev, "ord"),
        (rep_dir, [], rep_book, rep_rev, "rep"),
        (ext_dir, ext_prefix, ext_book, ext_rev, "ext"),
    ):
        req_act = write_json(proj / "copy_act.json", dict(revision=rev, actor=7, tracks=["m7/b1", "m7/f0"]))
        req_cam = write_json(proj / "copy_cam.json", dict(revision=rev, actor=None, tracks=["camera"]))
        out_act = proj / "copy_act.vmd"
        out_cam = proj / "copy_cam.vmd"
        if mode == "ord":
            o_pa = ordinary("vmd-preview", book, req_act)
            o_ca = ordinary("vmd-copy", book, req_act, o_pa["token"], "--accept-loss", out_act)
            assert o_ca == o_pa
            o_pc = ordinary("vmd-preview", book, req_cam)
            o_cc = ordinary("vmd-copy", book, req_cam, o_pc["token"], "--accept-loss", out_cam)
            assert o_cc == o_pc
            o_copy_base = (o_pa, o_pc, out_act.read_bytes(), out_cam.read_bytes())
            continue

        o_pa, o_pc, o_act_bytes, o_cam_bytes = o_copy_base
        p_len = len(prefix)
        r_pa = reported(*prefix, "vmd-preview", book, req_act)
        r_pc = reported(*prefix, "vmd-preview", book, req_cam)
        if mode == "rep":
            assert r_pa["token"] == o_pa["token"] and r_pc["token"] == o_pc["token"]
        assert r_pa == {
            "revision": rev, "token": r_pa["token"], "actor": 7, "camera": False,
            "version": "0002", "codePage": 932, "fps": 30,
            "sha256": o_pa["report"]["sha256"], "size": o_pa["report"]["size"],
            "trackCount": 2, "keyCount": sum(t["count"] for t in o_pa["report"]["tracks"]),
            "locks": o_pa["report"]["locks"], "accessories": o_pa["report"]["accessories"],
        }
        assert r_pc["camera"] is True and r_pc["actor"] is None and r_pc["sha256"] == o_pc["report"]["sha256"]

        # Stale token -> stage=approval, code=approvalRejected, arg=prefix+5, NO file written
        reported(*prefix, "vmd-copy", book, req_act, "wrong-token", "--accept-loss", proj / "blocked.vmd",
                 fail="approval", code="approvalRejected", arg=p_len + 5, watch=proj)

        # Valid copy -> byte-identical .vmd
        r_ca = reported(*prefix, "vmd-copy", book, req_act, r_pa["token"], "--accept-loss", out_act)
        r_cc = reported(*prefix, "vmd-copy", book, req_cam, r_pc["token"], "--accept-loss", out_cam)
        assert r_ca == r_pa and r_cc == r_pc
        assert out_act.read_bytes() == o_act_bytes and out_cam.read_bytes() == o_cam_bytes

        # Existing output -> stage=save, code=rejected, arg=prefix+7!
        reported(*prefix, "vmd-copy", book, req_act, r_pa["token"], "--accept-loss", out_act,
                 fail="save", code="rejected", arg=p_len + 7, watch=proj)

        # Malformed UTF-8 JSON on vmd-preview & vmd-copy -> stage=request, code=invalidJson, arg=prefix+4
        bad_json = proj / "bad_copy.json"
        bad_json.write_bytes(MALFORMED_UTF8)
        reported(*prefix, "vmd-preview", book, bad_json,
                 fail="request", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=proj)
        reported(*prefix, "vmd-copy", book, bad_json, r_pa["token"], "--accept-loss", proj / "blocked.vmd",
                 fail="request", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=proj)

    # 6c. MotionCopy.Conflict -> stage=encode, code=rejected, arg=prefix+4, ZERO conflict names leaked!
    conf_dir = folder / "conflict"
    conf_dir.mkdir()
    bad_name_pmx = model().replace(text("Twin"), text("SecretActor_\u2603"), 1)
    conf_pmx = vault / "SecretActor_conflict.pmx"
    conf_pmx.write_bytes(bad_name_pmx)
    (conf_dir / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
    csrc = conf_dir / "scene.pmm"
    ordinary("sample", csrc)
    _, cprefix = make_map(conf_dir, csrc, {7: conf_pmx, 19: ext_pmx})
    cscope = write_json(conf_dir / "scope.json", dict(actor=7, start=0, end=76, tracks=["m7/b1"], locks=[]))
    cbook = conf_dir / "book.ydlp"
    ordinary(*cprefix, "import", csrc, 932, cscope, cbook)
    crev = ordinary(*cprefix, "info", cbook)["revision"]
    creq = write_json(conf_dir / "req.json", dict(revision=crev, actor=7, tracks=["m7/b1"]))
    ordinary(*cprefix, "vmd-preview", cbook, creq, fail=True, watch=conf_dir)
    reported(*cprefix, "vmd-preview", cbook, creq, fail="encode", code="rejected", arg=6, watch=conf_dir)
    reported(*cprefix, "vmd-copy", cbook, creq, "0" * 64, "--accept-loss", conf_dir / "blocked.vmd",
             fail="encode", code="rejected", arg=6, watch=conf_dir)

    # 6d. vmd-preview / vmd-copy GAP-06 options: --model-header, --codepage 936, --skip-unencodable-tracks
    # Header override (canary header value must never leak in --report-v1!)
    r_hdr = reported(*cprefix, "vmd-preview", cbook, creq, "--model-header", "SecretHeaderCanary")
    assert r_hdr["codePage"] == 932 and r_hdr["modelHeaderOverridden"] is True and r_hdr["trackCount"] == 1
    out_hdr = conf_dir / "hdr_override.vmd"
    assert reported(*cprefix, "vmd-copy", cbook, creq, r_hdr["token"], "--accept-loss", out_hdr,
                    "--model-header", "SecretHeaderCanary") == r_hdr
    assert out_hdr.read_bytes()[30:50] == b"SecretHeaderCanary\0\0"
    reported(*cprefix, "vmd-copy", cbook, creq, r_hdr["token"], "--accept-loss", conf_dir / "blocked.vmd",
             "--model-header", "OtherHeader", fail="approval", code="approvalRejected", arg=len(cprefix) + 5, watch=conf_dir)

    # CP936 export via CLI flags and via JSON request fields
    r_cp936 = reported(*cprefix, "vmd-preview", cbook, creq, "--model-header", "测试模型", "--codepage", "936")
    assert r_cp936["codePage"] == 936 and r_cp936["modelHeaderOverridden"] is True
    out_cp936 = conf_dir / "cp936.vmd"
    assert reported(*cprefix, "vmd-copy", cbook, creq, r_cp936["token"], "--accept-loss", out_cp936,
                    "--model-header", "测试模型", "--codepage", "936") == r_cp936
    assert out_cp936.read_bytes()[30:50] == "测试模型".encode("cp936").ljust(20, b"\0")
    assert out_cp936.read_bytes()[54:69] == "右腕".encode("cp936").ljust(15, b"\0")
    json_936_req = write_json(conf_dir / "req_936.json", dict(
        revision=crev, actor=7, tracks=["m7/b1"], modelHeader="测试模型", codePage=936))
    assert reported(*cprefix, "vmd-preview", cbook, json_936_req) == r_cp936

    # Skip unencodable/oversized tracks (CP936 PMM with CP932-unencodable Chinese bone + canary oversized bone)
    skip_dir = folder / "skip_tracks"
    skip_dir.mkdir()
    (skip_dir / "marker.x").write_text("xof 0303txt 0032", encoding="ascii")
    raw_seed_pmm = skip_dir / "seed.pmm"
    ordinary("sample", raw_seed_pmm)
    cp936_pmm_bytes = raw_seed_pmm.read_bytes()
    for src_name, dst_name in [
        ("根", "根"), ("右腕", "右腕"), ("右ひじ", "右ひじ"),
        ("右手首", "右手首"), ("右人指１", "右人指１"), ("頭", "头发"), ("笑い", "笑い"),
    ]:
        old_raw = src_name.encode("cp932")
        new_raw = dst_name.encode("cp936")
        old_tok = bytes([len(old_raw)]) + old_raw
        new_tok = bytes([len(new_raw)]) + new_raw
        assert cp936_pmm_bytes.count(old_tok) == 2, src_name
        cp936_pmm_bytes = cp936_pmm_bytes.replace(old_tok, new_tok)
    cp936_pmm = skip_dir / "cp936_scene.pmm"
    cp936_pmm.write_bytes(cp936_pmm_bytes)
    cp936_pmx_bytes = model().replace(text("Twin"), text("SecretActor_\u2603"), 1).replace(text("頭"), text("头发"), 1)
    cp936_pmx = vault / "SecretActor_cp936.pmx"
    cp936_pmx.write_bytes(cp936_pmx_bytes)
    _, sprefix = make_map(skip_dir, cp936_pmm, {7: cp936_pmx, 19: cp936_pmx}, page=936)
    sscope = write_json(skip_dir / "scope.json", dict(actor=7, start=0, end=76, tracks=["m7/b1", "m7/b5", "camera"], locks=[], cuts=[19]))
    sbook = skip_dir / "book.ydlp"
    ordinary(*sprefix, "import", cp936_pmm, 936, sscope, sbook)
    srev = ordinary(*sprefix, "info", sbook)["revision"]
    sreq_both = write_json(skip_dir / "req_both.json", dict(revision=srev, actor=7, tracks=["m7/b1", "m7/b5"]))
    sreq_only_bad = write_json(skip_dir / "req_bad.json", dict(revision=srev, actor=7, tracks=["m7/b5"]))
    sreq_cam = write_json(skip_dir / "req_cam.json", dict(revision=srev, actor=None, tracks=["camera"]))

    # CP932 without skip fails Conflict; CP932 with --skip-unencodable-tracks skips m7/b5 and records explicit loss
    reported(*sprefix, "vmd-preview", sbook, sreq_both, "--model-header", "Short",
             fail="encode", code="rejected", arg=len(sprefix) + 4, watch=skip_dir)
    o_skip = ordinary(*sprefix, "vmd-preview", sbook, sreq_both, "--model-header", "Short", "--skip-unencodable-tracks")
    assert o_skip["report"]["modelHeader"] == "Short"
    assert [t["id"] for t in o_skip["report"]["tracks"]] == ["m7/b1"]
    assert o_skip["report"]["skippedTracks"] == [{"id": "m7/b5", "kind": "bone", "reason": "unencodable in CP932"}]
    assert any("m7/b5" in line for line in o_skip["report"]["losses"])
    r_skip = reported(*sprefix, "vmd-preview", sbook, sreq_both, "--model-header", "Short", "--skip-unencodable-tracks")
    assert r_skip["token"] == o_skip["token"] and r_skip["trackCount"] == 1 and r_skip["skippedTrackCount"] == 1
    out_skip = skip_dir / "skipped.vmd"
    assert reported(*sprefix, "vmd-copy", sbook, sreq_both, r_skip["token"], "--accept-loss", out_skip,
                    "--model-header", "Short", "--skip-unencodable-tracks") == r_skip

    # CP936 keeps BOTH m7/b1 ("右腕") and m7/b5 ("头发") without skipping
    r_both_936 = reported(*sprefix, "vmd-preview", sbook, sreq_both, "--model-header", "测试模型", "--codepage", "936")
    assert r_both_936["codePage"] == 936 and r_both_936["trackCount"] == 2 and "skippedTrackCount" not in r_both_936
    out_both_936 = skip_dir / "both_936.vmd"
    assert reported(*sprefix, "vmd-copy", sbook, sreq_both, r_both_936["token"], "--accept-loss", out_both_936,
                    "--model-header", "测试模型", "--codepage", "936") == r_both_936
    assert "头发".encode("cp936") in out_both_936.read_bytes()

    # All tracks skipped -> clean rejection
    reported(*sprefix, "vmd-preview", sbook, sreq_only_bad, "--model-header", "Short", "--skip-unencodable-tracks",
             fail="encode", code="rejected", arg=len(sprefix) + 4, watch=skip_dir)

    # Invalid flags, CLI-vs-JSON conflicts, and camera option rejections
    reported(*sprefix, "vmd-preview", sbook, sreq_both, "--codepage", "933",
             fail="arguments", code="invalidArguments", arg=len(sprefix) + 6, watch=skip_dir)
    reported(*sprefix, "vmd-preview", sbook, sreq_both, "--bogus",
             fail="arguments", code="invalidArguments", arg=len(sprefix) + 5, watch=skip_dir)
    reported(*sprefix, "vmd-preview", sbook, sreq_both, "--codepage", "936", "--codepage", "936",
             fail="arguments", code="invalidArguments", arg=len(sprefix) + 7, watch=skip_dir)
    reported(*cprefix, "vmd-preview", cbook, json_936_req, "--codepage", "932",
             fail="request", code="rejected", arg=len(cprefix) + 4, watch=conf_dir)
    reported(*sprefix, "vmd-preview", sbook, sreq_cam, "--model-header", "Cam",
             fail="request", code="rejected", arg=len(sprefix) + 4, watch=skip_dir)
    reported(*sprefix, "vmd-preview", sbook, sreq_cam, "--codepage", "936",
             fail="request", code="rejected", arg=len(sprefix) + 4, watch=skip_dir)
    reported(*sprefix, "vmd-preview", sbook, sreq_cam, "--skip-unencodable-tracks",
             fail="request", code="rejected", arg=len(sprefix) + 4, watch=skip_dir)

    # Leading options before project path still report the exact 1-based argument index of project.ydlp
    reported("vmd-preview", "--codepage", "936", skip_dir / "missing.ydlp", sreq_both,
             fail="open", code="ioFailure", arg=5, watch=skip_dir)
    reported(*sprefix, "vmd-preview", "--codepage", "936", skip_dir / "missing.ydlp", sreq_both,
             fail="open", code="ioFailure", arg=len(sprefix) + 5, watch=skip_dir)
    ok("vmd-draft, vmd-preview, vmd-copy parity, GAP-06 options, Conflict leak-free, approval, save (prefix+7) and --pmx-map checks")


# =====================================================================
# 7. solve-preview, solve-apply (parity + gaze + SolveFailure leak-free + --pmx-map + approval + save)
# =====================================================================
def test_solve():
    folder = out / "s7_solve"
    vault = folder / "secret_vault"
    vault.mkdir(parents=True)

    pmx_bytes = make_secret_pmx()
    ext_pmx = vault / "SecretActor.pmx"
    ext_pmx.write_bytes(pmx_bytes)
    (vault / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    prism = """xof 0303txt 0032
Mesh Box {
8;
-1;-.5;-1;,1;-.5;-1;,1;.5;-1;,-1;.5;-1;,
-1;-.5;1;,1;-.5;1;,1;.5;1;,-1;.5;1;;
6;
4;0,3,2,1;,4;4,5,6,7;,4;0,1,5,4;,4;0,4,7,3;,4;1,2,6,5;,4;3,7,6,2;;
}
"""

    def setup(name: str, use_map: bool):
        proj = folder / name
        proj.mkdir()
        if not use_map:
            (proj / "actor.pmx").write_bytes(pmx_bytes)
            (proj / "white.bmp").write_bytes(bitmap((255, 255, 255)))
        for asset in ("table", "grip", "marker"):
            (proj / (asset + ".x")).write_text(prism, encoding="ascii")
        raw_src = proj / "raw.pmm"
        ordinary("contact-sample", raw_src)
        prefix = make_map(proj, raw_src, {7: ext_pmx, 19: ext_pmx})[1] if use_map else []
        tracks = ordinary(*prefix, "inspect", raw_src, 932)["timing"]["tracks"]
        keys = {(t["track"], k["frame"]): k for t in tracks for k in t["keys"]}
        data = bytearray(raw_src.read_bytes())

        def turn(actor, idx, f, deg):
            a = math.radians(deg) / 2
            pack_into("<4f", data, keys[f"m{actor}/b{idx}", f]["offset"] + 44, 0, 0, math.sin(a), math.cos(a))

        turn(7, 3, 4, 12)
        turn(7, 2, 12, -10)
        yaw = math.radians(70) / 2
        pack_into("<4f", data, keys["m7/b5", 40]["offset"] + 44, 0, math.sin(yaw), 0, math.cos(yaw))
        src = proj / "edited.pmm"
        src.write_bytes(data)
        if use_map:
            prefix = make_map(proj, src, {7: ext_pmx, 19: ext_pmx})[1]
        scope = write_json(proj / "scope.json", dict(
            actor=7, start=0, end=49,
            tracks=["m7/b1", "m7/b2", "m7/b3", "m7/b5"],
            locks=[dict(track="m7/b4", start=0, end=49)]))
        book = proj / "take.ydlp"
        ordinary(*prefix, "import", src, 932, scope, book)
        rev = ordinary(*prefix, "info", book)["revision"]
        return proj, prefix, book, rev

    def make_contact_req(rev: str, max_err: float = 0.00005, radius: float = 45, max_step: float = 30):
        watch = [dict(source="m7/b0", point=[0, 0, 0], axis=[0, 0, 1], targetPoint=[0, 0.5, 0],
                      tolerance=0.00005, vertex=v, accessory=2) for v in (0, 8)]
        return dict(
            revision=rev, actor=7, start=3, end=6, mode="contact",
            joints=[dict(track=f"m7/b{i}", pmxIndex=i, axis="Z", min=-radius, max=radius) for i in (3, 2, 1)],
            goal=dict(source="m7/b3", point=[0, -0.56, -0.19], axis=[0, 0, 1], targetPoint=[0, 0.5, 0],
                      tolerance=0.00005, vertex=72, accessory=2),
            iterations=48, maxError=max_err, maxStep=max_step, maxAcceleration=48, protect=watch)

    def make_gaze_req(rev: str):
        watch = [dict(source="m7/b0", point=[0, 0, 0], axis=[0, 0, 1], targetPoint=[0, 0.5, 0],
                      tolerance=0.00005, vertex=v, accessory=2) for v in (0, 8)]
        return dict(
            revision=rev, actor=7, start=39, end=42, mode="gaze",
            joints=[dict(track="m7/b5", pmxIndex=5, axis="Y", min=-120, max=120)],
            goal=dict(source="m7/b5", point=[0, 0, 0], axis=[0, 0, 1], targetPoint=[0, 0, 0],
                      tolerance=0.00005, targetBone="m19/b5"),
            iterations=48, maxError=0.001, maxStep=30, maxAcceleration=48, protect=watch)

    ord_dir, _, ord_book, ord_rev = setup("ord_local", False)
    rep_dir, _, rep_book, rep_rev = setup("rep_local", False)
    ext_dir, ext_prefix, ext_book, ext_rev = setup("rep_ext", True)
    assert ord_rev == rep_rev

    for proj, prefix, book, rev, mode in (
        (ord_dir, [], ord_book, ord_rev, "ord"),
        (rep_dir, [], rep_book, rep_rev, "rep"),
        (ext_dir, ext_prefix, ext_book, ext_rev, "ext"),
    ):
        req_c = write_json(proj / "contact.json", make_contact_req(rev))
        req_g = write_json(proj / "gaze.json", make_gaze_req(rev))
        fail_obj = make_contact_req(rev)
        fail_obj["goal"]["targetPoint"] = [0, 50, 0]
        req_fail = write_json(proj / "unreach.json", fail_obj)
        out_c = proj / "solved_c.ydlp"
        out_g = proj / "solved_g.ydlp"

        if mode == "ord":
            o_pc = ordinary("solve-preview", book, req_c)
            o_ac = ordinary("solve-apply", book, req_c, o_pc["token"], out_c)
            assert o_ac == o_pc
            o_pg = ordinary("solve-preview", book, req_g)
            o_ag = ordinary("solve-apply", book, req_g, o_pg["token"], out_g)
            assert o_ag == o_pg
            o_fail = ordinary("solve-preview", book, req_fail, fail=True, watch=proj)
            assert "evidence" in o_fail
            solve_base = (o_pc, o_pg, out_c.read_bytes(), out_g.read_bytes())
            continue

        o_pc, o_pg, o_c_bytes, o_g_bytes = solve_base
        p_len = len(prefix)
        r_pc = reported(*prefix, "solve-preview", book, req_c)
        r_pg = reported(*prefix, "solve-preview", book, req_g)
        assert r_pc == {
            "revision": rev,
            "token": o_pc["token"] if mode == "rep" else r_pc["token"],
            "nextRevision": o_pc["nextRevision"] if mode == "rep" else r_pc["nextRevision"],
            "actor": 7,
            "mode": "contact",
            "start": 3,
            "end": 6,
            "jointCount": 3,
            "editCount": len(o_pc["changes"]),
            "addedKeys": 0,
            "peakError": o_pc["audit"]["peakError"],
            "changedWorldBoneCount": len(o_pc["audit"]["changedWorldBones"]),
            "pmIn": o_pc["pmIn"],
            "pmOut": o_pc["pmOut"],
            "substitutedSavedLight": o_pc["substitutedSavedLight"],
        }
        assert r_pg["mode"] == "gaze" and r_pg["jointCount"] == 1 and r_pg["pmOut"] == o_pg["pmOut"]
        if mode == "rep":
            assert r_pg["token"] == o_pg["token"] and r_pg["nextRevision"] == o_pg["nextRevision"]

        # SolveFailure -> stage=solve, code=rejected, arg=prefix+4, ZERO SolveFailure.Evidence leaked!
        reported(*prefix, "solve-preview", book, req_fail, fail="solve", code="rejected", arg=p_len + 4, watch=proj)
        reported(*prefix, "solve-apply", book, req_fail, "0" * 64, proj / "blocked.ydlp",
                 fail="solve", code="rejected", arg=p_len + 4, watch=proj)

        # Stale token -> stage=approval, code=approvalRejected, arg=prefix+5, NO file written
        reported(*prefix, "solve-apply", book, req_c, "stale-token", proj / "blocked.ydlp",
                 fail="approval", code="approvalRejected", arg=p_len + 5, watch=proj)

        # Valid apply -> byte-identical .ydlp and revision matches nextRevision
        r_ac = reported(*prefix, "solve-apply", book, req_c, r_pc["token"], out_c)
        r_ag = reported(*prefix, "solve-apply", book, req_g, r_pg["token"], out_g)
        assert r_ac == r_pc and r_ag == r_pg
        assert reported(*prefix, "info", out_c)["revision"] == r_pc["nextRevision"]
        if mode == "rep":
            assert out_c.read_bytes() == o_c_bytes and out_g.read_bytes() == o_g_bytes

        # Existing destination -> stage=save, code=rejected, arg=prefix+6, untouched
        reported(*prefix, "solve-apply", book, req_c, r_pc["token"], out_c,
                 fail="save", code="rejected", arg=p_len + 6, watch=proj)

        # Malformed UTF-8 JSON -> stage=request, code=invalidJson, arg=prefix+4
        bad_json = proj / "bad_solve.json"
        bad_json.write_bytes(MALFORMED_UTF8)
        reported(*prefix, "solve-preview", book, bad_json,
                 fail="request", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=proj)
        reported(*prefix, "solve-apply", book, bad_json, r_pc["token"], proj / "blocked.ydlp",
                 fail="request", code="invalidJson", arg=p_len + 4, line=MALFORMED_LINE, byte=MALFORMED_BYTE, watch=proj)
    ok("solve-preview and solve-apply parity (contact + gaze), SolveFailure suppression, approval, save and UTF-8 JSON")


# =====================================================================
# 8. Rejected commands still fail cleanly under --report-v1
# =====================================================================
def test_rejected_commands():
    folder = out / "s8_rejected"
    folder.mkdir()
    for args in (
        ("feedback", "summary", folder / "nope.ydlp"),
        ("mcp", folder / "nope.ydlp"),
        ("sample", folder / "blocked.pmm"),
        ("retime-compare", folder / "a.ydlp", folder / "t.json", "tok", folder / "blocked_dir", folder / "s.json"),
        ("unknown-command", folder / "nope"),
    ):
        reported(*args, fail="arguments", code="invalidArguments", watch=folder)
    ok("rejected commands (feedback, mcp, sample, retime-compare, unknown) remain rejected with zero mutation")


test_bindings()
test_legacy_inspect()
test_diagnostics()
test_blend()
test_retime()
test_vmd_commands()
test_solve()
test_rejected_commands()
print("ALL EXTENDED CLI REPORT CHECKS PASSED (15/15 new commands)", flush=True)
