"""Independent VMD 0002 fixtures, field offsets and whole-file byte oracles."""
import base64
import json
import math
from pathlib import Path
import struct
import subprocess
import sys
from create import fixture as embedded, digest

if not __debug__:
    raise RuntimeError("assertions required")

editor, exchange = sys.argv[1:3]
out = Path(sys.argv[3])
out.mkdir()


def cli(dll, *args, error=None):
    proc = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        assert proc.returncode == 1 and error in json.loads(proc.stderr)["error"], (args, proc)
        print("PASS reject", error, flush=True)
    else:
        assert proc.returncode == 0, (args, proc.stderr)
        return json.loads(proc.stdout) if proc.stdout else None


def fixed(name, width=15):
    raw = name.encode("cp932")
    assert len(raw) <= width
    return raw.ljust(width, b"\0")


def section(records):
    return struct.pack("<I", len(records)) + b"".join(records)


def motion(kind):
    bones, morphs, cameras = [], [], []
    header = fixed("Vocaloid Motion Data 0002", 30)
    if kind != "scene":
        header += fixed("テスト ", 20)
        # Distinct trailing spaces and interleaved, descending record order.
        for i, (name, frame) in enumerate([("右手 ", 45), ("右手", 45), ("右手 ", 0)]):
            bones.append(fixed(name) + struct.pack("<I7f", frame, -0., i + .125, -2., 0, 0, 0, 1)
                         + bytes(range(i, i + 16)) + bytes(range(180 + i, 228 + i)))
        morphs = [fixed("笑い") + struct.pack("<If", f, w) for f, w in [(57, .45), (45, 0.), (74, 1.)]]
    else:
        header += fixed("カメラ・照明", 20)
    if kind != "model":
        for i in range(2):
            cameras.append(struct.pack("<I7f", 30*i, -35.-i, 2., 12., i, .125, -.25, .5)
                           + bytes(range(i, i + 24)) + struct.pack("<IB", 35+i, i))
    return header + b"".join(map(section, [bones, morphs, cameras, [], [], []]))


def write(name, data):
    path = out / name
    if isinstance(data, str):
        data = data.encode("utf-8")
    path.write_bytes(data)
    return path


def package(scene):
    # No resource records. Independent YDLP1 writer lets us exercise export validation.
    source = json.dumps(scene, ensure_ascii=False).encode()
    meta = dict(version=1, mode="embedded", sourceSha256=digest(source), resources=[])
    header = json.dumps(meta, separators=(",", ":")).encode()
    return (b"YDLP1" + struct.pack("<I", len(header)) + digest(header).encode() + header
            + struct.pack("<I", len(source)) + source)


for kind in ("model", "scene", "mixed"):
    raw = motion(kind)
    if kind == "model":
        raw = raw[:-16]  # optional trailing counts
    original = write(kind + ".vmd", raw)
    project = out / (kind + ".ydlp")
    report = cli(exchange, "import-vmd", original, project)
    assert report["source"] == kind and report["sha256"] == digest(raw)
    back = out / (kind + "-roundtrip.vmd")
    sent = cli(exchange, "export-vmd", project, back)
    assert sent["source"] == kind and back.read_bytes() == original.read_bytes() == raw
    print("PASS byte roundtrip", kind, flush=True)

scene = cli(editor, "show", project)
assert scene["vmd"] == dict(model="テスト ", codePage=932, omittedCounts=0)
assert [t["name"] for t in scene["tracks"]] == ["右手 ", "右手", "笑い", "camera"]
bone, wrist, face, camera = [w["keys"] for w in scene["beats"][0]["write"]]
assert [k["order"] for k in bone] == [0, 2]
assert bone[0]["curves"] == [[i, i+4, i+8, i+12] for i in range(4)]
assert base64.b64decode(bone[0]["tail"]) == bytes(range(180, 228))
assert camera[0]["curves"] == [[i, i+2, i+1, i+3] for i in range(0, 24, 4)]
assert [k["perspective"] for k in camera] == [True, False]
assert math.copysign(1, bone[0]["value"][0]) == -1
script = write("take.ydl", "rotate t0 @45 x 60\nset t2 @57 0.75\ndistance t3 @30 -32.5\n")
preview = cli(editor, "preview", project, script)
assert {k["id"] for k in preview["edits"]} == {"b0", "m0", "c1"}
changed = out / "changed.ydlp"
cli(editor, "apply", project, script, preview["revision"], preview["nextRevision"], changed)
assert cli(editor, "info", changed)["revision"] == preview["nextRevision"]
edited = out / "changed.vmd"
cli(exchange, "export-vmd", changed, edited)
expected = bytearray(raw)
struct.pack_into("<4f", expected, 54 + 15 + 4 + 12, .5, 0, 0, math.cos(math.pi/6))
struct.pack_into("<f", expected, 54 + 3*111 + 4 + 15 + 4, .75)
struct.pack_into("<f", expected, 54 + 3*111 + 4 + 3*23 + 4 + 61 + 4, -32.5)
assert edited.read_bytes() == expected
again = out / "again.ydlp"
cli(exchange, "import-vmd", edited, again)
assert cli(editor, "show", again) == cli(editor, "show", changed)
undo = out / "undo.ydlp"
cli(editor, "undo", changed, project, script, preview["revision"], undo)
assert undo.read_bytes() == project.read_bytes()
print("PASS local edits, export oracle, reopen and undo", flush=True)

locks = write("locks.json", '[{"id":"wrist","track":"t0","pin":"timeline","frames":[30,31]}]')
locked = out / "locked.ydlp"
cli(exchange, "import-vmd", original, locked, locks)
blocked = out / "blocked.ydlp"
failed = out / "blocked.vmd"
cli(editor, "apply", locked, script, preview["revision"], preview["nextRevision"], blocked,
    error="protected timeline/wrist")
cli(exchange, "export-vmd", locked, failed, error="locks cannot")
projection = out / "projected.vmd"
summary = cli(exchange, "export-vmd", locked, projection, "--motion-only")
assert summary["projectLocks"] == 1 and projection.read_bytes() == raw
authored = write("authored.ydlp", embedded())
summary = cli(exchange, "export-vmd", authored, out / "authored.vmd", "--motion-only")
assert summary["projectResources"] == 2 and summary["projectLocks"] == 2
assert authored.read_bytes() == embedded()
print("PASS explicit motion-only projection", flush=True)

for idx, (variant, reason) in enumerate([
    (raw.replace(b"0002", b"0001", 1), "0002"),
    (raw[:54] + b"\x81\0" + raw[56:], "CP932"),
    (raw[:54] + b"\x87\x90".ljust(15, b"\0") + raw[69:], "noncanonical"),
    (raw[:54] + b"A\0B".ljust(15, b"\0") + raw[69:], "noncanonical"),
    (raw[:165] + raw[54:165] + raw[276:], "duplicate"),
    (raw[:73] + struct.pack("<f", math.inf) + raw[77:], "finite"),
    (raw[:101] + b"\x80" + raw[102:], "control points"),
    (raw[:-12] + section([bytes(28)]) + bytes(8), "unsupported light=1"),
    (raw[:-8] + section([bytes(9)]) + bytes(4), "shadow=1"),
    (raw[:-4] + section([bytes(9)]), "IK/visibility=1"),
    # CP932 8790 and 81E0 encode the same character. They cannot identify two tracks.
    (raw[:54] + b"\x87\x90".ljust(15, b"\0") + raw[69:165]
     + b"\x81\xe0".ljust(15, b"\0") + raw[180:], "duplicate"),
    (raw + b"x", "trailing"),
]):
    bad = write(f"bad-{idx}.vmd", variant)
    cli(exchange, "import-vmd", bad, blocked, error=reason)
    assert bad.read_bytes() == variant and not blocked.exists()

for idx, (name, message) in enumerate([("名"*8, "15 bytes"), ("😀", "unencodable"), ("右手", "collision")]):
    scene["tracks"][0]["name"] = name
    bad = write(f"name-{idx}.ydlp", package(scene))
    cli(exchange, "export-vmd", bad, failed, error=message)
    assert not failed.exists()

scene["tracks"][0]["name"] = "名"*7 + "a"
scene["vmd"]["model"] = "名"*10
boundary = write("boundary.ydlp", package(scene))
cli(exchange, "export-vmd", boundary, out / "boundary.vmd")
print("PASS exact 15 and 20 byte CP932 names", flush=True)
scene["vmd"]["model"] += "a"
cli(exchange, "export-vmd", write("wide.ydlp", package(scene)), failed, error="20 bytes")
scene["vmd"]["model"] = "model"
face[0]["value"] = .123456789
cli(exchange, "export-vmd", write("precision.ydlp", package(scene)), failed, error="float32 precision loss")
face[0]["value"] = .45
camera[1]["order"] = camera[0]["order"]
cli(exchange, "export-vmd", write("order.ydlp", package(scene)), failed, error="duplicate section order")
camera[1]["order"] = 1
camera[0]["value"][7] = 30.5
cli(exchange, "export-vmd", write("fov.ydlp", package(scene)), failed, error="integer degrees")
camera[0]["value"][7] = 35
bone[0]["curves"] = []
cli(exchange, "export-vmd", write("curve.ydlp", package(scene)), failed, error="explicit VMD curves")
cli(exchange, "export-vmd", project, original, error="destination exists")
assert not failed.exists() and not blocked.exists() and original.read_bytes() == raw
