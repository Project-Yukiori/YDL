"""Sparse PMM timing oracle. Compare time fields and all untouched bytes independently."""
from fractions import Fraction
from hashlib import sha256
import json
from pathlib import Path
import struct
import subprocess
import sys
import wave
from pmm.rig import model, bitmap

if not __debug__:
    raise RuntimeError("assertions required")

dll = sys.argv[1]
out = Path(sys.argv[2])
out.mkdir()
blocked = out / "rejected.ydlp"


def cli(*args, error=None):
    proc = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        assert proc.returncode == 1 and error in json.loads(proc.stderr)["error"], (args, proc)
        assert not blocked.exists()
        print("PASS reject", error, flush=True)
    else:
        assert proc.returncode == 0, (args, proc.stderr)
        return json.loads(proc.stdout) if proc.stdout else None


def save(name, obj):
    path = out / (name + ".json")
    path.write_text(json.dumps(obj, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


def round_later(value):
    return int(value + Fraction(1, 2))


def oracle(raw, inventory, start, end, ratio, cut=True):
    expected = bytearray(raw)

    def at(f):
        if f < start:
            return f
        if f >= end:
            return f + round_later((end-start)*ratio) - (end-start)
        if cut and f == 449:
            return at(450) - 1
        return start + round_later((f-start)*ratio)

    for row in inventory["tracks"]:
        keys = row["keys"]
        for i, k in enumerate(keys[1:], 1):
            offset = k["offset"]
            link = keys[i+1]["objectIndex"] if i+1 < len(keys) else 0
            assert struct.unpack_from("<4i", raw, offset) == (
                k["objectIndex"], k["frame"], keys[i-1]["objectIndex"], link)
            struct.pack_into("<i", expected, offset+4, at(k["frame"]))
    for m in inventory["markers"]:
        offset = m["offset"]
        assert struct.unpack_from("<i", raw, offset)[0] == m["frame"]
        if m["active"]:
            struct.pack_into("<i", expected, offset, at(m["frame"]))
    return expected


def track(timing, name):
    return next(t["keys"] for t in timing["tracks"] if t["track"] == name)


def frames(timing, name):
    return [k["frame"] for k in track(timing, name)]


(out/"actor.pmx").write_bytes(model(timing=True))
(out/"white.bmp").write_bytes(bitmap((255, 255, 255)))
(out/"marker.x").write_text("xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n", encoding="ascii")
# Synthetic sync pulses on fixed WAV frames. No media is resampled.
audio_frames = [420, 432, 450, 480, 540]
samples = bytearray([128]) * 800 * 100
for anchor in audio_frames:
    samples[anchor*100] = 255
with wave.open(str(out/"cues.wav"), "wb") as cues:
    cues.setparams((1, 1, 3000, 0, "NONE", "not compressed"))
    cues.writeframes(samples)
audio = (out/"cues.wav").read_bytes()
source = out/"twins.pmm"
cli("timing-sample", source)
original = source.read_bytes()
base = dict(actor=7, start=0, end=601, tracks=["m7/b1", "m7/f0", "m7/f1", "camera"], locks=[])
relative = dict(track="m7/f1", start=438, end=456, pin="relative")
absolute = dict(track="camera", start=0, end=421)
scope = dict(base, cuts=[449], locks=[absolute, relative])
project = out/"take.ydlp"
inventory = cli("import", source, 932, save("scope", scope), project)["timing"]
save("original", inventory)
old = project.read_bytes()
slow = save("slow", dict(start=420, end=480, speed=[1, 4], audioAnchors=audio_frames))
fast = save("fast", dict(start=420, end=480, speed=[9, 5], audioAnchors=[432, 450, 480]))


def retime(book, request, label, raw, timing, start, end, ratio, cut=True):
    preview = cli("retime-preview", book, request)
    # Reconstruct the original five-field history independently, including the writer's line endings.
    assert "protection" not in preview["report"]
    raw_book = book.read_bytes()
    legacy = json.loads(raw_book)
    plan = json.loads(request.read_bytes())
    fields = ("start", "end", "speed", "length", "audioAnchors")
    legacy["history"].append({key: plan.get(key) for key in fields})
    encoded = json.dumps(legacy, ensure_ascii=False, indent=2).encode()
    if b"\r\n" in raw_book:
        encoded = encoded.replace(b"\n", b"\r\n")
    assert preview["token"] == sha256(encoded).hexdigest().upper()
    save(label+"-preview", preview)
    result = out/(label+".ydlp")
    assert cli("retime-apply", book, request, preview["token"], result) == preview
    assert result.read_bytes() == encoded
    assert cli("info", result)["revision"] == preview["token"]
    copy = out/(label+".pmm")
    exported = cli("export", result, copy)
    assert exported == cli("inspect", copy, 932)
    assert copy.read_bytes() == oracle(raw, timing, start, end, ratio, cut)
    save(label+"-inventory", exported["timing"])
    return preview, result, exported["timing"]


preview, new, timed = retime(project, slow, "slower", original, inventory, 420, 480, Fraction(4))
report = preview["report"]
assert report["mapping"]["to"] == [420, 660] and report["mapping"]["shift"] == 180
assert report["cuts"] == [{"from": [449, 450], "to": [539, 540]}]
assert [a["driftFrames"] for a in report["anchors"]] == [0, 36, 90, 180, 180]
assert report["physicsRecompute"] == [0, 781] and "unknown" in report["limits"]
assert report["locksAfter"] == [absolute, dict(relative, start=492, end=564)]
assert timed["lastFrame"] == 780
markers = {m["track"]:m["frame"] for m in timed["markers"]}
assert markers["cursor"] == markers["cursorText"] == 516
assert markers["play/begin"] == 468 and markers["play/end"] == 720
for actor in ("m7", "m19"):
    assert markers[actor+"/last"] == 780
    assert markers[actor+"/op/3/begin"] == 468 and markers[actor+"/op/3/end"] == 564
    assert frames(timed, actor+"/state") == [0, 468, 564]
    assert frames(timed, actor+"/b1") == [0, 420, 468, 540, 564, 660, 780]
    assert frames(timed, actor+"/f0") == [0, 420, 468, 564, 660, 720]
    assert frames(timed, actor+"/f1") == [0, 492, 516, 540]
    assert [k["state"]["weight"] for k in track(timed, actor+"/f0")] == [0, 0, .8, .8, 0, 0]
    assert [k["state"]["ik"] for k in track(timed, actor+"/state")] == [[True], [False], [True]]
    assert [k["frame"] for k in track(timed, actor+"/b1") if k["state"]["physicsDisabled"]] == [468, 540]
assert [k["state"]["parents"][0]["modelIndex"] for k in track(timed, "m7/state")] == [-1, 19, -1]
assert frames(timed, "camera") == [0, 420, 539, 540, 660, 780]
assert frames(timed, "light") == [0, 468, 539, 564]
assert frames(timed, "accessory/0") == [0, 468, 564]
assert [k["state"]["parentModelIndex"] for k in track(timed, "accessory/0")] == [-1, 7, -1]
assert [k["state"]["visible"] for k in track(timed, "accessory/0")] == [False, True, False]
assert report["audio"]["enabled"] and not report["audio"]["resampled"]
assert all(m["constraintBoneIndices"] == [6] for m in timed["models"])
assert next(c for c in report["changes"] if c["track"] == "light" and c["frame"] == 449)["error"]["cutAdjustment"] == 3
for actor in ("m7", "m19"):
    smile = [x for x in report["morphSamples"] if x["track"] == actor+"/f0"]
    blink = [x for x in report["morphSamples"] if x["track"] == actor+"/f1"]
    for row in smile + blink:
        assert row["before"]["weight"] == row["after"]["weight"]
        assert row["before"]["middle"] == row["after"]["middle"]
    assert smile[1]["before"]["firstPositive"] == smile[1]["after"]["firstPositive"] == 421
    assert smile[2]["after"]["middle"] == .8 and smile[4]["after"]["weight"] == 0
    assert blink[1]["before"]["firstPositive"] == 439 and blink[1]["after"]["firstPositive"] == 493
    assert blink[1]["after"]["previous"] == 0 and blink[2]["after"]["weight"] == 1
    assert blink[3]["after"]["weight"] == 0 and blink[3]["after"]["following"] == 0
assert frames(timed, "shadow") == [0, 468] and frames(timed, "gravity") == [0, 564]
print("PASS quarter speed, synchronized events, hard cut and markers", flush=True)

reverse = save("reverse", dict(start=420, end=660, speed=[4, 1]))
roundtrip = cli("retime-preview", new, reverse)
assert roundtrip["scope"] == scope
cli("retime-apply", new, reverse, roundtrip["token"], out/"reverse.ydlp")
cli("export", out/"reverse.ydlp", out/"reverse.pmm")
assert (out/"reverse.pmm").read_bytes() == original
print("PASS second retime uses current cut and lock positions", flush=True)

quick, _, compressed = retime(project, fast, "quicker", original, inventory, 420, 480, Fraction(5, 9))
assert quick["report"]["mapping"]["to"] == [420, 453]
assert quick["report"]["mapping"]["durationError"] == dict(numerator=-3, denominator=9)
assert quick["report"]["anchors"][0]["error"]["numerator"] == 3
assert frames(compressed, "camera") == [0, 420, 436, 437, 453, 573]
print("PASS 1.8x compression with exact rounding errors", flush=True)

def variant(label, rules, template=source):
    path = out/(label+".ydlp")
    cli("import", template, 932, save(label, rules), path)
    return path


free = variant("free", dict(base, cuts=[449]))
whole = save("global", dict(length=1202))
full, _, expanded = retime(free, whole, "full", original, inventory, 0, 601, Fraction(2))
assert frames(expanded, "camera") == [0, 840, 899, 900, 960, 1200]
assert full["report"]["mapping"]["from"] == [0, 601]
assert cli("retime-preview", free, save("half", dict(speed=[1, 2])))["pmOut"] == full["pmOut"]
assert cli("retime-preview", project, save("local", dict(start=420, end=480, length=240)))["pmOut"] == preview["pmOut"]
ties = save("ties", dict(start=419, end=479, speed=[2, 1], audioAnchors=[432]))
tie = cli("retime-preview", free, ties)["report"]["anchors"][0]
assert tie["target"] == 426 and tie["error"]["numerator"] == 1 and tie["error"]["denominator"] == 2
print("PASS local/global target length, speed equivalence and half-frame rounding", flush=True)

baked = out/"baked.pmm"
cli("timing-sample", baked, "baked")
dense = variant("dense", base, baked)
dense_info = cli("inspect", baked, 932)["timing"]
bake, _, stretched = retime(dense, slow, "stretched", baked.read_bytes(), dense_info, 420, 480, Fraction(4), False)
assert bake["report"]["cuts"] == []
assert frames(stretched, "camera")[2:-2] == list(range(516, 549, 4))
print("PASS baked camera retains each key without guessing a cut", flush=True)

def weight(frame, value, track_id="m7/f0"):
    return [dict(track=track_id, frame=frame, action="weight", values=[value])]


manual = save("manual", weight(468, .75))
fine = out/"fine.ydlp"
edit = cli("preview", new, manual)
cli("apply", new, manual, edit["token"], fine)
cli("export", fine, out/"fine.pmm")
expected = bytearray((out/"slower.pmm").read_bytes())
struct.pack_into("<f", expected, track(timed, "m7/f0")[2]["offset"]+16, .75)
assert (out/"fine.pmm").read_bytes() == expected
back = out/"back.ydlp"
cli("undo", fine, edit["token"], back)
assert back.read_bytes() == new.read_bytes()
restored = out/"restored.ydlp"
cli("undo", back, preview["token"], restored)
assert restored.read_bytes() == old
cli("export", restored, out/"restored.pmm")
assert (out/"restored.pmm").read_bytes() == original
# Old array-only sidecar history must round-trip byte-for-byte after adding a timing step.
legacy = variant("legacy", base)
prior = save("prior", weight(432, .7))
prior_token = cli("preview", legacy, prior)["token"]
previous = out/"previous.ydlp"
cli("apply", legacy, prior, prior_token, previous)
assert isinstance(json.loads(previous.read_bytes())["history"][0], list)
revision = cli("retime-preview", previous, slow)["token"]
revised = out/"revised.ydlp"
cli("retime-apply", previous, slow, revision, revised)
cli("undo", revised, revision, out/"prior-back.ydlp")
assert previous.read_bytes() == (out/"prior-back.ydlp").read_bytes()
print("PASS mixed edits, history and stepwise restoration", flush=True)

conflict = variant("conflict", dict(scope, locks=[dict(track="m7/b1", start=421, end=422, pin="absolute")]))
op = variant("op", dict(scope, locks=[dict(track="m7/state", start=433, end=434)]))
ik = variant("ik", dict(scope, locks=[dict(track="m19/state", start=410, end=411)]))
collapse = variant("collapse", dict(scope, locks=[dict(relative, start=450, end=451)]))
outside = variant("outside", dict(scope, locks=[dict(relative, start=451)]))
for book, plan, reason in [
    (outside, fast, "relative lock membership changed m7/f1@450"),
    (free, save("order", dict(start=420, end=480, speed=[5, 1])), "event collision or reversal"),
    (op, slow, "absolute OP lock m7/state"),
    (ik, slow, "absolute lock m19/state"),
    (collapse, fast, "collapsed relative lock m7/f1"),
    (dense, fast, "camera collision"),
    (free, save("edge", dict(start=449, end=459, speed=[3, 1])), "mapped outside"),
    (free, save("unchanged", dict(start=420, end=480, length=60)), "no timing changes"),
    (project, save("partial", dict(start=450, end=480, length=60)), "camera 449/450"),
    (project, save("partial2", dict(start=420, end=450, length=60)), "camera 449/450"),
    (conflict, slow, "absolute lock m7/b1"),
    (project, whole, "absolute lock camera"),
    (project, save("invalid", dict(speed=[0, 1])), "positive speed"),
    (free, save("unknown", dict(length=900, audioAnchors=[43])), "missing action"),
    (project, fast, "stale preview"),
]:
    cli("retime-apply", book, plan, preview["token"], blocked, error=reason)
cli("apply", new, save("blink", weight(516, .25, "m7/f1")), edit["token"], blocked, error="manual lock m7/f1")
cli("undo", fine, preview["token"], blocked, error="undo mismatch")
cli("retime-apply", project, slow, preview["token"], project, error="destination exists")
assert project.read_bytes() == old and original == source.read_bytes()
assert (out/"cues.wav").read_bytes() == audio
with wave.open(str(out/"cues.wav"), "rb") as cues:
    fixed = [i//100 for i, x in enumerate(cues.readframes(cues.getnframes())) if x == 255]
assert [a["target"] - f for a, f in zip(report["anchors"], fixed, strict=True)] == [0, 36, 90, 180, 180]

# Compressed cut 449/450 becomes 427/428. Frame 448 maps to 428 and 447 to 427.
# Inject markers independently of key times to catch both inversions and collisions.
narrow = save("narrow", dict(start=420, end=480, speed=[250, 67]))
offsets = {m["track"]: m["offset"] for m in inventory["markers"]}


def marked(label, frames_by_track, disable_playback=False):
    data = bytearray(original)
    for name, frame in frames_by_track.items():
        struct.pack_into("<i", data, offsets[name], frame)
    if disable_playback:
        flags = offsets["play/begin"] - 2
        assert data[flags:flags+2] == b"\x01\x01"
        data[flags:flags+2] = b"\0\0"
    path = out/(label+".pmm")
    path.write_bytes(data)
    book = variant(label, dict(base, cuts=[449]), path)
    return path, book


for n, (name, frame) in enumerate([
    ("m7/op/3/begin", 448), ("m7/op/3/end", 448), ("m7/op/3/begin", 447),
    ("play/begin", 448), ("play/end", 448), ("cursor", 448), ("cursorText", 448),
    ("m7/last", 448),
]):
    path, book = marked("inversion-"+str(n), {name: frame})
    untouched = path.read_bytes(), book.read_bytes()
    reason = f"event collision or reversal {name}@{frame} and camera@449"
    cli("retime-preview", book, narrow, error=reason)
    cli("retime-apply", book, narrow, "unapproved", blocked, error=reason)
    assert (path.read_bytes(), book.read_bytes()) == untouched

same = {"m19/op/3/end": 449, "play/begin": 449, "cursor": 449, "cursorText": 450}
path, book = marked("aligned", same)
aligned = cli("inspect", path, 932)["timing"]
_, _, checked = retime(book, narrow, "aligned-copy", path.read_bytes(), aligned, 420, 480, Fraction(67, 250))
mapped = {m["track"]:m["frame"] for m in checked["markers"]}
assert frames(checked, "camera")[2:4] == [427, 428]
assert frames(checked, "light")[2] == 427
assert [mapped[name] for name in same] == [427, 427, 427, 428]
print("PASS coincident marker and key groups follow both cut states", flush=True)

path, book = marked("disabled", {"play/begin": 447, "play/end": 448}, disable_playback=True)
inactive = cli("inspect", path, 932)["timing"]
_, _, checked = retime(book, narrow, "disabled-copy", path.read_bytes(), inactive, 420, 480, Fraction(67, 250))
assert [(m["track"], m["frame"]) for m in checked["markers"] if not m["active"]] == [
    ("play/begin", 447), ("play/end", 448)]
print("PASS inactive playback markers preserved", flush=True)

path, book = marked("editor", {"cursor": 435})
anchor = save("cursor-anchor", dict(start=420, end=480, length=240, audioAnchors=[435]))
cli("retime-preview", book, anchor, error="missing action at audio anchor 435")
