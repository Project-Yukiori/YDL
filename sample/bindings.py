"""Read-only binding checks on authored twins."""
import _winapi
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys

from pmm.rig import bitmap, model, text

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2]).resolve()
project = out / "project"
library = out / "private-library"
project.mkdir(parents=True)
library.mkdir()
source = project / "scene.pmm"
local = project / "actor.pmx"
bad = project / "wrong.pmx"
selected = library / "private-model.pmx"


def snapshot():
    return {p.relative_to(out): p.read_bytes() for p in out.rglob("*") if p.is_file()}


def cli(*args, error=None):
    before = snapshot()
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    assert snapshot() == before
    assert all(s.encode() not in p.stdout + p.stderr for s in (library.name, selected.name))
    if error:
        assert p.returncode == 1 and not p.stdout and error in json.loads(p.stderr)["error"], p.stderr
        return json.loads(p.stderr)
    assert p.returncode == 0, p.stderr
    return json.loads(p.stdout)


def audit(*options, path=source):
    return cli(*options, "bindings", path, 932)


def ok(name):
    print("PASS", name, flush=True)


subprocess.run(["dotnet", dll, "timing-sample", str(source)], check=True)
raw = source.read_bytes()
assert raw.count(b"actor.pmx") == 2
mesh = model(timing=True)
local.write_bytes(mesh)
(project / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(project / "marker.x").write_bytes(b"xof 0303txt 0032")
(project / "cues.wav").write_bytes(b"audio")
clean = audit()
assert clean["unique"]
inspected = cli("inspect", source, 932)["actors"]
records = cli("assets", source, 932)["actors"]
for actor, normal, asset in zip(clean["actors"], inspected, records, strict=True):
    assert actor["record"] == asset["record"] and actor["name"] == "Twin"
    for kind in ("bones", "morphs"):
        assert [r["binding"] for r in actor[kind]] == normal[kind]
ik = clean["actors"][0]["bones"][6]
assert [v["page"] for v in ik["readings"]] == [932, 936] and len(ik["candidates"]) == 1
ok("inspect parity and identical page readings")

arm = "右腕"
encoded = arm.encode("cp932")
alternate = encoded.decode("gbk")
mixed = project / "mixed.pmm"
reordered = project / "reordered.pmm"
reordered.write_bytes(raw.replace(b"actor.pmx", b"wrong.pmx", 1))
mixed.write_bytes(reordered.read_bytes().replace("頭".encode("cp932"), "根".encode("cp932"), 1))
broken = mesh.replace(text("右ひじ"), text(alternate)).replace(text("右人指１"), text("右手首"))
broken = broken.replace(text("Blink"), text("笑い"))
partial = audit(path=mixed)
absent, neighbor = partial["actors"]
assert absent["status"] == "missing" and neighbor == clean["actors"][1]
assert [r["issues"] for r in absent["bones"]] == [["unchecked"]] * 7
assert absent["bones"][1]["rawHex"] == encoded.hex().upper()
assert absent["bones"][1]["readings"] == clean["actors"][0]["bones"][1]["readings"]
ok("missing relative model retains source bytes and readings")

bad.write_bytes(broken)
report = audit(path=mixed)
a, b = report["actors"]
assert not report["unique"] and not a["unique"] and b == clean["actors"][1]
bones = a["bones"]
assert [r["id"] for r in bones] == [f"m7/b{i}" for i in range(7)]
assert [r["issues"] for r in bones] == [["shared-target"], ["ambiguous-encoding"], ["unmatched"],
                                       ["duplicate-name"], ["unmatched"], ["shared-target"], []]
assert bones[5]["previous"] == "m7/b0" and all(r["binding"] is None for r in bones[:6])
assert bones[1]["rawHex"] == encoded.hex().upper()
assert bones[1]["readings"] == [dict(page=932, name=arm), dict(page=936, name=alternate)]
assert [(c["index"], c["name"]) for c in bones[1]["candidates"]] == [(1, arm), (2, alternate)]
assert [(c["index"], c["parentIndex"]) for c in bones[3]["candidates"]] == [(3, 2), (4, 3)]
smile, blink = a["morphs"]
assert smile["issues"] == ["duplicate-name"] and blink["issues"] == ["unmatched"]
assert [(c["index"], c["controlPanel"]) for c in smile["candidates"]] == [(0, 3), (1, 2)]
first = cli("import", mixed, 932, project / "unused.json", project / "blocked.ydlp",
            error="ambiguous PMX binding")["binding"]
assert first["id"] == "m7/b1" and first["readings"] == bones[1]["readings"]
(out / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
ok("simultaneous conflicts beside a correct twin, import still rejects first")

bad.write_bytes(broken.replace(text("頭"), text(arm)))
dual = audit(path=mixed)["actors"][0]["bones"][1]
assert dual["issues"] == ["duplicate-name", "ambiguous-encoding"]
assert [c["index"] for c in dual["candidates"]] == [1, 2, 5]
ok("one track can have duplicate PMX names and competing page readings")


def tag(i):
    return bytes([i, 4]) + b"Twin"


swapped = project / "swapped.pmm"
assert raw.count(tag(7)) == raw.count(tag(19)) == 1
swapped.write_bytes(raw.replace(tag(7), tag(8)).replace(tag(19), tag(7)).replace(tag(8), tag(19)))
assert audit(path=swapped) == clean
bad.write_bytes(mesh.replace(text(arm), text("TEMP")).replace(text("頭"), text(arm)).replace(text("TEMP"), text("頭")))
mapped = audit(path=reordered)["actors"][0]["bones"]
assert [mapped[i]["binding"]["pmxIndex"] for i in (1, 5)] == [5, 1]
assert [r["binding"] for r in mapped] == cli("inspect", reordered, 932)["actors"][0]["bones"]
ok("record order and swapped PMX indices")

padded = project / "padded.pmm"
padded.write_bytes(reordered.read_bytes().replace(encoded, "腕  ".encode("cp932"), 1))
bad.write_bytes(mesh.replace(text(arm), text("腕")))
assert audit(path=padded)["actors"][0]["bones"][1]["issues"] == ["unmatched"]
bad.write_bytes(mesh.replace(text(arm), text("腕  ")))
assert audit(path=padded)["actors"][0]["bones"][1]["binding"]["pmxName"] == "腕  "
ok("trailing spaces are significant")

record = clean["actors"][0]["record"]
opt = ["--pmx", 7, record, selected]
for token in ("0" * 64, clean["actors"][1]["record"]):
    cli("--pmx", 7, token, selected, "bindings", source, 932, error="stale PMM record")
cli(*opt, *opt, "bindings", source, 932, error="duplicate")
cli("--pmx", 7, record, selected.name, "bindings", source, 932, error="invalid external")
for state in ("missing", "invalid or unreadable PMX"):
    if state != "missing":
        selected.write_bytes(b"invalid")
    partial = audit(*opt)
    a, b = partial["actors"]
    assert not partial["unique"] and a["status"] == state and b == clean["actors"][1]
    assert all(r["issues"] == ["unchecked"] and not r["candidates"] for r in a["bones"] + a["morphs"])
ok("no fallback on absent or invalid selection, wrong records and duplicate authority rejected")

selected.write_bytes(broken)
assert audit(*opt)["actors"][0]["sha256"] == hashlib.sha256(broken).hexdigest().upper()
assert not audit(*opt)["unique"] and audit() == clean
outside = project / "outside.pmm"
private = str(selected).encode("cp932", errors="replace")
assert len(private) < 256
outside.write_bytes(raw.replace(b"actor.pmx".ljust(256, bytes(1)), private.ljust(256, bytes(1)), 1))
external = audit(path=outside)["actors"][0]
assert external["status"] == "outside project" and not external["unique"]
cli(*opt, "bindings", outside, 932, error="stale PMM record")
assert audit("--pmx", 7, external["record"], selected, path=outside)["actors"][0]["external"]
ok("opaque native absolute reference and one-command authority")

bad.write_bytes(broken)
moved = out / "relocated"
shutil.copytree(project, moved)
assert audit(path=moved / mixed.name) == report
assert source.read_bytes() == raw and local.read_bytes() == mesh and selected.read_bytes() == broken
ok("relocation, deterministic report and unchanged originals on every command")

# Windows junctions do not require symlink privileges. Only the fixture owns this link.
link = out / "alias"
_winapi.CreateJunction(str(library), str(link))
try:
    partial = audit("--pmx", 7, record, link / selected.name)
    a, b = partial["actors"]
    assert a["status"] == "unsafe or inaccessible" and not a["unique"] and b == clean["actors"][1]
    assert a["sha256"] is None and a["bones"][0]["issues"] == ["unchecked"]
finally:
    link.rmdir()
ok("reparse point does not grant model access")
