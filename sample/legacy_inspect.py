"""Author PMM 0001 directly, with no v2 conversion or model files."""
from copy import deepcopy
from hashlib import sha256
import json
from pathlib import Path
from struct import pack
import subprocess
import sys

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2]).resolve()
out.mkdir()
legacy = out / "twins.pmm"
header = b"Polygon Movie maker 0001".ljust(30, b"\0")
name = "双子".encode("cp932").ljust(20, b"\0")
tail = b"YDL\x00\xfe\x88"
curve = bytes([20, 20, 107, 107])
paths = [b"../private-library/alpha.pmd".ljust(256, b"\0"),
         b"private-library/beta.pmd".ljust(256, b"\0")]


def digest(data):
    return sha256(data).hexdigest().upper()


def actor(i, index):
    # Two initial bones, one sparse additional key on the second bone.
    data = bytes([index]) + name + paths[i] + pack("<BB5iB2i", i, 1, 1, 0, 0, 0, 0, 0, 0, 60)

    def pose(x):
        return curve*4 + pack("<7fB", x, 0, 0, 0, 0, 0, 1, 0)

    data += pack("<3i", 0, 0, 0) + pose(0) + pack("<3i", 0, 0, 33) + pose(0)
    data += pack("<5i", 1, 33, 30, 1, 0) + pose(2.5-i)
    # Morph and visibility roots, one IK switch, then v1-specific state words.
    data += pack("<3ifB", 0, 0, 17, 0, 0) + pack("<5ifB", 1, 17, 40, 0, 0, .75, 0)
    data += pack("<3i3Bi", 0, 0, 0, 1, 1, 0, 0)
    data += pack("<7fiBB", 0, 0, 0, 0, 0, 0, 1, 1234, 0, 0)*2 + pack("<fB", .5, 1)
    return data


def shot(distance):
    return pack("<7f", distance, 0, 10, 0, 0, 0, 0) + curve*6 + pack("<BiB", 0, 35, 0)


def fixture():
    data = header + pack("<3if6xBB", 640, 480, 240, 35, 7, 2) + name*2
    data += actor(0, 7) + actor(1, 19)
    data += pack("<3i", 0, 0, 42) + shot(-25) + pack("<5i", 1, 42, 50, 0, 0) + shot(-19)
    data += pack("<9fB", 0, 10, 0, 0, 0, -25, 0, 0, 0, 0)
    data += pack("<3i6fBi6f", 0, 0, 0, .6, .6, .6, 0, -1, 1, 0, 0, .6, .6, .6, 0, -1, 1)
    data += pack("<BiB", 0, 0, 0)  # no accessories
    data += pack("<4i4B2iB", 27, 0, 0, 0, 0, 0, 0, 0, 0, 60, 0) + bytes(256)
    data += pack("<2if", 0, 0, 1) + bytes(256) + pack("<3if", 0, 0, 0, 1) + bytes(256)
    return data + pack("<4Bf2if", 0, 1, 1, 1, 30, 0, 0, .5) + tail


def snapshot():
    return {f.name: digest(f.read_bytes()) if f.is_file() else None for f in out.iterdir()}


def cli(*args, error=None):
    before = snapshot()
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    assert snapshot() == before
    output = p.stdout + p.stderr
    for secret in (b"private-library", b"alpha.pmd", b"beta.pmd", str(out).encode(), json.dumps(str(out))[1:-1].encode()):
        assert secret not in output
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args, p.stderr)
    else:
        assert p.returncode == 0, p.stderr
        return json.loads(p.stdout)


def save(name, data):
    path = out / (name + ".json")
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


def inspect(path, *extra, error=None):
    return cli("legacy-inspect", path, 932, *extra, error=error)


def ok(text):
    print("PASS", text, flush=True)


raw = fixture()
legacy.write_bytes(raw)
refs = [dict(position=i, index=index, record=digest(bytes([index]) + paths[i])) for i, index in enumerate((7, 19))]
first = inspect(legacy)
assert first["status"] == "needs-metadata" and first["encountered"] == refs[:1]
assert not first["modelListComplete"] and "constraints" in first["requiredFields"]
assert first["sha256"] == digest(raw) and first["nextRequired"] == refs[0] and first["parsed"] is None
models = [dict(r, bones=[dict(index=0, name="根"), dict(index=1, name="腕")],
               morphs=[dict(index=0, name="笑い")], constraints=[1]) for r in refs]
manifest = dict(sha256=digest(raw), models=models)
partial = inspect(legacy, save("partial", dict(manifest, models=models[:1])))
assert partial["status"] == "needs-metadata" and partial["nextRequired"] == refs[1]
assert partial["encountered"] == refs and partial["parsed"] is None
ok("authored v1 requires an ordered prefix, never assumes all models were found")

complete = save("metadata", manifest)
report = inspect(legacy, complete)
assert report["status"] == "parsed" and report["headerVersion"] == 1
assert report["readOnly"] and not report["originalModelsVerified"] and not report["referencedAssetsOpened"]
parsed = report["parsed"]
assert parsed["byteExact"] and parsed["currentFrame"] == 27
assert parsed["unknownTail"] == dict(length=len(tail), sha256=digest(tail), preserved=True)
assert len(parsed["actors"]) == 2 and report["modelListComplete"]
for i, a in enumerate(parsed["actors"]):
    assert a["record"] == refs[i]["record"] and a["constraints"] == [1]
    assert a["bones"][1]["nameSha256"] == digest("腕".encode())
    assert a["boneKeys"][1]["key"]["nextIndex"] == 33
    k = a["boneKeys"][2]
    assert k["translation"][0] == 2.5-i and k["key"]["objectIndex"] == 33 and k["key"]["frame"] == 30
    assert raw[k["key"]["offset"]:][:16] == pack("<4i", 33, 30, 1, 0)
    assert a["morphKeys"][1]["weight"] == .75 and a["modelKeys"][0]["constraintEnabled"] == [True]
assert [(k["key"]["frame"], k["distance"]) for k in parsed["camera"]] == [(0, -25), (50, -19)]
save("report", report)
ok("two actors, sparse links, IK state, camera and exact v1 round trip with opaque tail")

for field, wrong in [("position", 1), ("index", 19), ("record", refs[1]["record"])]:
    changed = deepcopy(manifest)
    changed["models"][0][field] = wrong
    inspect(legacy, save("wrong-" + field, changed), error="metadata model mismatch")
inspect(legacy, save("stale", dict(manifest, sha256="0"*64)), error="wrong PMM digest")
inspect(legacy, save("extra", dict(manifest, models=models+models[:1])), error="extra metadata")
for constraints in ([2], [1, 1], [-1]):
    changed = deepcopy(manifest)
    changed["models"][0]["constraints"] = constraints
    inspect(legacy, save("constraints", changed), error="constraint indices")
changed = deepcopy(manifest)
changed["models"][1]["bones"].reverse()
inspect(legacy, save("reordered", changed), error="ordered tracks")
changed = deepcopy(manifest)
changed["models"][1]["bones"] = [dict(index=i, name=str(i)) for i in range(200)]
assert inspect(legacy, save("wrong-count", changed))["status"] == "invalid-layout"
ok("file, record, position, actor, track order, count and constraint mismatches")

changed = deepcopy(manifest)
changed["models"][0]["bones"][1]["name"] = "private-library"
other = inspect(legacy, save("unverified", changed))
assert other["parsed"]["byteExact"] and not other["originalModelsVerified"]
assert other["parsed"]["actors"][0]["bones"] != parsed["actors"][0]["bones"]
ok("matching bytes cannot prove the original model names")

bad = out / "changed.pmm"
bad.write_bytes(header)
assert inspect(bad)["status"] == "header-only"
bad.write_bytes(b"not a PMM")
assert inspect(bad)["status"] == "unrecognized"
for offset in (46, 120, 410, len(raw)-70):
    bad.write_bytes(raw[:offset])
    result = inspect(bad, save("truncated", dict(manifest, sha256=digest(raw[:offset]))))
    assert result["status"] == "invalid-layout" and result["failure"]["offset"] <= offset
    assert result["parsed"] is None
ok("header, unknown signature and truncated sections")

noncanonical = bytearray(raw)
visible = 30 + 24 + 2*20 + 1 + 20 + 256 + 1
assert noncanonical[visible] == 1
noncanonical[visible] = 2
bad.write_bytes(noncanonical)
result = inspect(bad, save("normalized", dict(manifest, sha256=digest(noncanonical))))
assert result["status"] == "parsed" and not result["parsed"]["byteExact"]
assert result["parsed"]["unknownTail"]["preserved"]
ok("decoded noncanonical flag differs after in-memory writing")

modern = out / "modern.pmm"
subprocess.run(["dotnet", dll, "sample", str(modern)], check=True)
current = inspect(modern)
assert current["headerVersion"] == 2 and current["status"] == "parsed"
assert current["parsed"]["byteExact"] and current["trackSource"] == "embedded"
assert len(current["parsed"]["actors"]) == 2 and not current["referencedAssetsOpened"]
inspect(modern, complete, error="v1 metadata")
inspect(legacy, save("injected", dict(manifest, path="private-library/alpha.pmd")), error="invalid project")
inspect(legacy, out / "private-library" / "metadata.json", error="template directory")
bad.write_bytes(header + modern.read_bytes()[30:])
assert inspect(bad)["status"] in ("invalid-layout", "needs-metadata")
cli("inspect", legacy, 932, error="requires PMM 0002")
cli("import", legacy, 932, complete, out / "blocked.ydlp", error="requires PMM 0002")
cli("--pmx", 7, refs[0]["record"], out/"fake.pmx", "legacy-inspect", legacy, 932, error="not supported")
assert legacy.read_bytes() == raw
ok("v2 with no assets, forged signature, no legacy edit or external authority")
