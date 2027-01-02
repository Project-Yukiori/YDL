"""Synthetic PMM 0002 authoring checks. The shared fixture module also takes DLL and new output directory."""
import json
from math import isclose
from struct import pack
import subprocess

from m11_cross_ecosystem_compat import build_pmm_v2, build_pmx, dll, out, save_json


def cli(*args, fail=False):
    p = subprocess.run(["dotnet", str(dll), *map(str, args)], capture_output=True)
    assert p.returncode == int(fail), (args[0], p.returncode, p.stderr[:300])
    assert not (p.stdout if fail else p.stderr), (args[0], p.stderr[:300])
    return json.loads(p.stderr if fail else p.stdout)


def request(data):
    return save_json(out / "request.json", data)


def native(name="Rig", page=932):
    # The parent's PMX slot is absent from the bone table. Preserve the negative quaternion sign.
    zero, unit = (0, 0, 0), (0, 0, 0, 1)
    tracks = {0: [(0, zero, unit), (10, (2, 3, 0), (0, 0, 1, 0)), (20, zero, unit)],
              1: [(0, zero, unit), (10, (1, 2, 3), (-.5, .5, -.5, -.5)), (20, zero, unit)]}
    actor = dict(index=7, name=name, pmx_path=name + ".pmx", bone_names=["Head", "Hand", "Eyes", "RightEye"],
                 morph_names=["Smile"], bone_tracks=tracks, morph_tracks={0: [(0, 0), (10, .75), (20, 0)]})
    data = build_pmm_v2([actor], code_page=page, camera_keys=[
        (0, -20, zero, zero, 30), (10, -16, (3, 4, 5), (.25, .5, -.25), 40), (20, -18, zero, zero, 35)])
    # Distinct control points expose channel order or normalization bugs.
    needle = bytes([20, 20, 107, 107] * 4) + pack("<7f", 1, 2, 3, -.5, .5, -.5, -.5)
    assert data.count(needle) == 1
    return data.replace(needle, bytes(range(16)) + needle[16:])


def rig(path, extra):
    bones = [("Head", "", (0, 10, 0), -1), ("Parent", "", (0, 9, 0), 0),
             ("Hand", "", (1, 8, 0), 1), ("Eyes", "", (0, 15, -1), 0),
             ("RightEye", "", (-1, 11, -1), 0)] + extra
    path.write_bytes(build_pmx(name="Rig", textures=(), faces=[(0, 1, 2)],
        vertices=[(x, y, 0, 0, 0, -1, 0, 0, 0) for x, y in [(0, 0), (1, 0), (0, 1)]],
        bones=[(*bone, 0, 0x1e, b"") for bone in bones],
        morphs=[("Smile", "", 3, 1, [(0, 0, .25, 0)])]))


def encoding():
    path = out / "text.pmm"
    for page, name in [(932, "ｱ"), (936, "测")]:
        original = native(name, page)
        path.write_bytes(original)
        auto = cli("assets", path, "auto")
        assert auto["encoding"]["status"] == "unique" and auto["encoding"]["codePage"] == page
        assert auto["actors"][0]["file"] == name + ".pmx"
        assert cli("assets", path, page) == auto
        assert cli("--report-v1", "assets", path, "auto")["result"]["encoding"] == auto["encoding"]
        wrong = 936 if page == 932 else 932
        assert cli("assets", path, wrong, fail=True)["encoding"]["codePage"] == page
        assert cli("--report-v1", "assets", path, wrong, fail=True)["stage"] == "encoding"
        assert cli("bindings", path, "auto")["ansiCodePage"] == page
        assert path.read_bytes() == original
    path.write_bytes(native("腕"))
    assert cli("assets", path, "auto", fail=True)["encoding"]["status"] == "ambiguous"
    for page in (932, 936):
        assert cli("assets", path, page)["encoding"]["status"] == "ambiguous"
    blocked = out / "blocked.ydlp"
    assert cli("import", path, "auto", "no.json", blocked, fail=True)["encoding"]["status"] == "ambiguous"
    assert not blocked.exists()
    # Both filenames decode, but only one page can also read every track. No path guessing.
    ambiguous = native("腕").replace(b"\x04Hand", b"\x02" + "测".encode("gbk"), 1)
    path.write_bytes(ambiguous)
    evidence = cli("assets", path, "auto", fail=True)["encoding"]
    assert evidence["status"] == "ambiguous" and evidence["singlePageCandidate"] == 936
    warning = cli("--report-v1", "assets", path, 932)["result"]["encoding"]
    assert warning["nameFallbacks"] == 1 and "936" in warning["warning"]
    broken = native().replace(b"Rig.pmx", b"Rig.pm"+bytes([0x81]))
    path.write_bytes(broken)
    for page in ("auto", 932, 936):
        assert cli("assets", path, page, fail=True)["encoding"]["status"] == "invalid"
    assert path.read_bytes() == broken
    path.write_bytes(broken[:-300])
    cli("assets", path, "auto", fail=True)
    rig(out / "Mixed.pmx", [("测", "", (1, 1, 0), 0), ("ｱ", "", (2, 1, 0), 0)])
    mixed = out / "mixed.pmm"
    recipe = dict(codepage=936, actors=[dict(path="Mixed.pmx")], endFrame=20)
    cli("init-pmm", request(recipe), mixed)
    source = mixed.read_bytes()
    assert cli("assets", mixed, "auto", fail=True)["encoding"]["status"] == "mixed"
    bindings = cli("bindings", mixed, 936)
    assert bindings["unique"] and bindings["encoding"]["nameFallbacks"] == 1
    assert [b["name"] for b in bindings["actors"][0]["bones"][-2:]] == ["测", "ｱ"]
    assert cli("inspect", mixed, 936)["encoding"]["status"] == "mixed"
    scope = dict(actor=0, tracks=["m0/b0"], start=0, end=21, locks=[])
    cli("import", mixed, 936, request(scope), out / "mixed.ydlp")
    cli("export", out / "mixed.ydlp", out / "mixed-copy.pmm")
    assert mixed.read_bytes() == source == (out / "mixed-copy.pmm").read_bytes()
    # A fallback model alias must not override an explicit page, even with an ASCII path.
    for page, alias, bone in [(936, "ｱ", "测"), (932, "测", "ｱ")]:
        rig(out / "Alias.pmx", [(bone, "", (2, 1, 0), 0)])
        scene = out / f"alias-{page}.pmm"
        book = scene.with_suffix(".ydlp")
        recipe = dict(codepage=page, actors=[dict(path="Alias.pmx", name=alias)], endFrame=20)
        cli("init-pmm", request(recipe), scene)
        before = scene.read_bytes()
        for cmd in ("assets", "bindings", "inspect"):
            result = cli(cmd, scene, page)
            assert result["actors"][0]["name"] == alias
            proof = result["encoding"]
            assert proof["status"] == "mixed" and proof["warning"]
            assert proof["codePage"] == page and proof["nameFallbacks"] == 1
        assert cli("assets", scene, "auto", fail=True)["encoding"]["status"] == "mixed"
        cli("import", scene, page, request(scope), book)
        observe = dict(actor=0, tracks=["m0/b0"], start=0, end=1, eyeLandmarks=True)
        assert cli("observe", book, request(observe))["observation"]["profile"]["originalName"] == alias
        copy = out / f"alias-{page}-copy.pmm"
        cli("export", book, copy)
        assert scene.read_bytes() == copy.read_bytes() == before
    # A fallback alias is not evidence for interpreting a different dual-readable name.
    rig(out / "Dual.pmx", [("头", "", (1, 2, 0), 0)])
    dual = out / "dual.pmm"
    recipe = dict(codepage=936, actors=[dict(path="Dual.pmx", name="ｱ")], endFrame=20)
    cli("init-pmm", request(recipe), dual)
    evidence = cli("assets", dual, "auto", fail=True)["encoding"]
    assert evidence["status"] == "ambiguous" and evidence["singlePageCandidate"] == 932
    assert cli("inspect", dual, 936)["actors"][0]["bones"][-1]["name"] == "头"
    cli("import", dual, "auto", request(scope), blocked, fail=True)
    assert not blocked.exists()
    # Accessory names occur twice. Neither table is a path or a reason to reject mixed text.
    prop = out / "props.pmm"
    subprocess.run(["dotnet", str(dll), "contact-sample", str(prop)], check=True, capture_output=True)
    data = prop.read_bytes()
    for label, replacement in [(b"Table", "测".encode("gbk")), (b"Grip", "ｱ".encode("cp932"))]:
        assert data.count(label.ljust(100, b"\0")) == 2
        data = data.replace(label.ljust(100, b"\0"), replacement.ljust(100, b"\0"))
    prop.write_bytes(data)
    for page in (932, 936):
        proof = cli("assets", prop, page)["encoding"]
        assert proof["codePage"] == page and proof["nameFallbacks"] >= 2 and proof["warning"]
    assert prop.read_bytes() == data
    # Independently check both shot boundaries as well as the snapshot identity.
    from pmm.rig import bitmap, model
    (out / "actor.pmx").write_bytes(model(continuity=True))
    (out / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    (out / "ribbon.x").write_bytes(b"xof 0303txt 0032")
    shot = out / "shot.pmm"
    subprocess.run(["dotnet", str(dll), "continuity-sample", str(shot)], check=True, capture_output=True)
    raw = shot.read_bytes()
    shot.write_bytes(raw.replace(b"Ribbon" + bytes(94), "测".encode("gbk") + bytes(98)))
    book = out / "shot.ydlp"
    cli("import", shot, 932, request(dict(actor=7, tracks=["m7/b1"], start=0, end=21, locks=[])), book)
    info = cli("info", book)
    cast = [dict(id=str(i), actor=i, modelSha256=info["dependencies"]["actor.pmx"]) for i in (7, 19)]
    q = dict(revision=info["revision"], scene="test", name="one", summary="start", start=0, end=2,
             prerollStart=0, cast=cast, pending=[], plants=[])
    snap = cli("snapshot", book, request(q))["snapshot"]
    assert snap["identity"]["props"][0]["value"] == "测"
    for edge in ["head", "tail"]:
        assert snap[edge]["bindings"]["a2"]["value"] == "测"
    damaged = out / "broken-track.pmm"
    damaged.write_bytes(source.replace(bytes([1, 0xb1]), bytes([1, 0x81]), 1))
    assert cli("bindings", damaged, 936, fail=True)["encoding"]["status"] == "invalid"
    print("PASS readback encoding, ambiguous and damaged fields, mixed-name round trip")


def readback():
    path = out / "scene.pmm"
    original = native()
    path.write_bytes(original)
    track = "m7/b1"
    query = dict(actor=7, tracks=[track, "m7/f0", "camera"], frame=10, neighbors=True)
    result = cli("keys", path, "auto", request(query))
    assert result["encoding"]["status"] == "equivalent"
    row, face, cam = result["tracks"]
    assert [row["previous"]["frame"], row["next"]["frame"]] == [0, 20]
    key, = row["keys"]
    assert key["value"] == dict(translation=[1, 2, 3], localQuaternion=[-.5, .5, -.5, -.5],
                                physicsDisabled=False, interpolation=[list(range(i, i+4)) for i in range(0, 16, 4)])
    assert face["keys"][0]["value"]["weight"] == .75
    assert cam["keys"][0]["value"] == dict(angle=[.25, .5, -.25], distance=-16, fov=40, lookAt=[3, 4, 5],
        perspective=True, parentModelIndex=-1, parentBoneIndex=-1, interpolation=[[20, 20, 107, 107]]*6)
    gap = cli("--report-v1", "keys", path, 932, request(dict(query, frame=9)))["result"]["tracks"][0]
    assert gap["keys"] == [] and gap["next"] == key
    actor = cli("keys", path, 932, request(dict(actor=7, start=0, end=10)))["tracks"]
    assert len(actor) == 6 and all(t["keys"][0]["frame"] == 0 and len(t["keys"]) == 1 for t in actor)
    for bad in [dict(actor=9), dict(tracks=["m7/b99"]), dict(query, start=3), dict(start=2, end=2)]:
        cli("keys", path, 932, request(bad), fail=True)
    print("PASS raw native keys without PMX, gaps and neighbors")

    model = out / "Rig.pmx"
    scope = dict(actor=7, tracks=[track], start=0, end=21, locks=[])
    observe = dict(actor=7, tracks=[track, "m7/b2"], start=9, end=11, detail=True, verifyFrames=[10], eyeLandmarks=True)
    left = ("左目", "", (1, 11, -1), 0)
    for name, extra, status in [
        ("missing", [], "missing"),
        ("ambiguous", [left, ("another", "Left Eye", (1, 12, -1), 0)], "ambiguous"),
        ("collision", [("左眼", "Eyes", (1, 11, -1), 0)], "ambiguous"),
        ("unanchored", [("左目", "", (1, 11, -1), -1)], "unanchored"),
        ("base", [left], "estimated")]:
        rig(model, extra)
        book = out / (name + ".ydlp")
        cli("import", path, "auto", request(scope), book)
        report = cli("observe", book, request(observe))
        eyes = report["eyeLandmarks"]
        assert eyes["leftEye"]["status"] == status
        assert report["observation"]["verified"] == [{"frame": 10, "equal": True}]
        sample = eyes["frames"][1]
        if name != "base":
            assert sample["eyeMidpoint"] is sample["leftEye"] is None and sample["rightEye"] is not None
    assert eyes["leftEye"]["anchorTrack"] == "m7/b0" and eyes["leftEye"]["candidates"][0]["pmxIndex"] == 5
    assert eyes["rightEye"]["status"] == "bound" and eyes["eyeMidpoint"]["status"] == "estimated"
    # Head center (2,13,0) rotates 180 degrees around Z. Control is four units below eye height.
    for k, xyz in dict(leftEye=[1,12,-1], rightEye=[3,12,-1], eyeMidpoint=[2,12,-1], eyeControl=[2,8,-1]).items():
        assert all(isclose(x,y,abs_tol=1e-6) for x,y in zip(sample[k], xyz, strict=True)), sample
    summary = cli("--report-v1", "observe", book, request(observe))["result"]["eyeLandmarks"]
    assert summary["eyeMidpoint"] == "estimated" and summary["eyeControl"] == "bound"
    print("PASS same-frame control, rotated eye centers, missing and ambiguous evidence")

    assert cli("keys", book, request(query))["tracks"] == result["tracks"]
    goal = [.5, .5, -.5, -.5]
    patch = request([dict(track=track, frame=10, action="localQuaternion", values=goal)])
    edited, restored = out / "edited.ydlp", out / "restored.ydlp"
    token = cli("preview", book, patch)["token"]
    cli("apply", book, patch, token, edited)
    after = cli("keys", edited, request(query))["tracks"][0]
    assert after["keys"][0]["value"]["localQuaternion"] == goal
    assert after["previous"] == row["previous"] and after["next"] == row["next"]
    cli("--report-v1", "undo", edited, token, restored)
    cli("export", restored, out / "undo.pmm")
    assert path.read_bytes() == original == (out / "undo.pmm").read_bytes()
    cli("export", edited, out / "changed.pmm")
    expected = bytearray(original)
    # Extra bone record starts with objectIndex, frame, previous, next, then curves and translation.
    offset = key["offset"] + 4 * 4 + 16 + 12
    expected[offset:offset+16] = pack("<4f", *goal)
    assert (out / "changed.pmm").read_bytes() == expected
    print("PASS edit readback and byte-exact undo")


encoding()
readback()
