"""Exercise byte boundaries via the public embedded editor, with independent package bytes."""
import json
from pathlib import Path
import struct
import subprocess
import sys
from create import digest
from head_rig import rig, bitmap

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()
limit = 4 << 20
count_limit = 4096
resource_limit = (1 << 31) - 1
bom = bytes.fromhex("efbbbf")


def encode(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode()


def write(name, data):
    path = out / name
    with path.open("xb") as f:
        f.write(data)
    return path


def cli(*args, error=None):
    if error:
        before = {p.name: digest(p.read_bytes()) for p in out.iterdir()}
    proc = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        assert proc.returncode == 1 and error in json.loads(proc.stderr)["error"], (args, proc.stderr[:500])
        assert not proc.stdout and before == {p.name: digest(p.read_bytes()) for p in out.iterdir()}
        return
    assert proc.returncode == 0, (args, proc.stderr[:500])
    return json.loads(proc.stdout) if proc.stdout else None


def usage(used, maximum=limit):
    return dict(used=used, limit=maximum, remaining=maximum-used)


def exceeded(field, maximum=limit):
    return f"{field}: used={maximum+1}, limit={maximum}"


def pack(scene, assets, payloads):
    blocks, entries = {}, []
    hashes = {data: digest(data) for data in set(payloads)}
    for asset, data in zip(assets, payloads, strict=True):
        sha = hashes[data]
        entries.append(dict(asset=asset, size=len(data), sha256=sha))
        blocks[sha] = data
    header = encode(dict(version=1, mode="embedded", sourceSha256=digest(scene), resources=entries))
    data = (b"YDLP1" + struct.pack("<i", len(header)) + digest(header).encode() + header
            + struct.pack("<i", len(scene)) + scene + b"".join(blocks.values()))
    expected = dict(sceneBytes=usage(len(scene)), manifestBytes=usage(len(header)), scriptLimitBytes=limit,
                    resourceCount=usage(len(assets), count_limit), resourceBytes=usage(sum(map(len, payloads)), resource_limit),
                    storedResourceBytes=sum(map(len, blocks.values())), packageBytes=len(data))
    return data, expected


def ok(name):
    print("PASS", name, flush=True)


# Keep the original wrist and camera locks. Add a second actor with a long bone take.
scene = json.loads(Path(__file__).with_name("scene.json").read_bytes())
scene["id"] = "雪の舞台"
scene["actors"].append(dict(id="twin", model="face"))
scene["tracks"].append(dict(id="second", actor="twin", kind="bone", name="右手首", index=1))
beat = scene["beats"][0]
wrist = beat["write"][0]["keys"]
keys = [dict(wrist[f % len(wrist)], id=f"t{f}", order=f+len(wrist), frame=f) for f in range(16000)]
beat["frames"][1] = len(keys)
beat["write"].append(dict(track="second", time="timeline", keys=keys))
raw = bom + encode(scene)
assert len(raw) <= limit
raw += b" " * (limit-len(raw))
assets = scene["resources"]
blobs = [rig(), bitmap((243, 184, 130))]
image, expected = pack(raw, assets, blobs)
before = write("before.ydlp", image)
info = cli("info", before)
assert info["capacity"] == expected and len(image) > limit
assert len(raw.decode()) < limit
revision = info["revision"]
blocked = out / "blocked.ydlp"
over = write("over.ydlp", pack(raw+b" ", assets, blobs)[0])
cli("info", over, error=exceeded("sceneBytes"))
ok("two actors, long bone track, BOM and UTF-8 scene at limit and one byte over")

grow = write("grow.ydl", b"set smile @30 0.65")
cli("preview", before, grow, error=exceeded("result.sceneBytes"))
cli("apply", before, grow, revision, revision, blocked, error=exceeded("result.sceneBytes"))
locked = write("locked.ydl", b"shift hand +1")
cli("preview", before, locked, error="protected timeline/wrist")
ok("post-edit overflow and locked track reject without publishing")

shorten = bom + "set smile @30 0　".encode()
shorten += b" " * (limit-len(shorten))
script = write("shorten.ydl", shorten)
too_long = write("over.ydl", shorten+b" ")
cli("preview", before, too_long, error=exceeded("scriptBytes"))
cli("apply", before, too_long, revision, revision, blocked, error=exceeded("scriptBytes"))
preview = cli("preview", before, script)
assert raw.count(b'"value":0.6,') == 1
short = raw.replace(b'"value":0.6,', b'"value":0,')
target, capacity = pack(short, assets, blobs)
assert preview["capacity"] == dict(before=expected, after=capacity, scriptBytes=usage(limit))
ok("independent script limit includes BOM and multibyte whitespace")

after = out / "short.ydlp"
token = preview["nextRevision"]
cli("apply", before, script, revision, revision, blocked, error="stale preview")
cli("apply", before, script, token, token, blocked, error="stale preview")
cli("apply", before, script, revision, token, before, error="destination exists")
assert cli("apply", before, script, revision, token, after) == preview
assert after.read_bytes() == target and before.read_bytes() == image
again = cli("info", after)
assert again["revision"] == token and again["capacity"] == capacity
ok("both approvals, exact shortened package, unchanged locks and curves")

restore = write("restore.ydl", b"set smile @30 0.6")
full = out / "full.ydlp"
next_edit = cli("preview", after, restore)
assert next_edit["capacity"]["after"] == expected
cli("apply", after, restore, token, revision, full)
assert full.read_bytes() == image
cli("undo", after, before, too_long, revision, blocked, error=exceeded("scriptBytes"))
cli("undo", after, before, grow, revision, blocked, error=exceeded("result.sceneBytes"))
cli("undo", before, before, script, revision, blocked, error="undo history mismatch")
undone = out / "undone.ydlp"
cli("undo", after, before, script, revision, undone)
assert undone.read_bytes() == image
ok("save exactly at limit and recover original bytes through undo")


def minimal(resources, payloads):
    doc = dict(scene, resources=resources, actors=[], tracks=[], beats=[], locks=[])
    return pack(encode(doc), resources, payloads)


def repeated(n, full=False):
    resources = [dict(id=f"a{i}", path=f"{i}.bin", requires=[]) for i in range(n)]
    block = bytes((resource_limit+1)//n)
    return minimal(resources, [block]*(n-1) + [block if full else block[:-1]])


data, expected = repeated(count_limit)
assert expected["resourceBytes"]["used"] == resource_limit
assert expected["storedResourceBytes"] < limit
assert cli("info", write("shared.ydlp", data))["capacity"] == expected
cli("info", write("shared-over.ydlp", repeated(count_limit, full=True)[0]), error=exceeded("resourceBytes", resource_limit))
too_many, info = repeated(count_limit+1)
assert info["resourceBytes"]["remaining"] >= 0
cli("info", write("too-many.ydlp", too_many), error=exceeded("resourceCount", count_limit))
ok("entry count and logical resource total are independent of stored blobs")

# The canonical manifest repeats the resource descriptors and adds digests.
resources = [dict(id=str(i), path=f"雪{i}", requires=[]) for i in range(8)]
payloads = [b"x"] * len(resources)
padding = limit - minimal(resources, payloads)[1]["manifestBytes"]["used"]
resources[0]["path"] += "a" * padding
data, expected = minimal(resources, payloads)
assert expected["manifestBytes"] == usage(limit) and expected["sceneBytes"]["remaining"] > 0
assert cli("info", write("manifest.ydlp", data))["capacity"] == expected
resources[0]["path"] += "b"
cli("info", write("manifest-over.ydlp", minimal(resources, payloads)[0]), error=exceeded("manifestBytes"))
ok("canonical manifest limit independent of scene size")
