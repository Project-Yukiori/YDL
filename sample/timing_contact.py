"""Independent integer-time and world-space checks through the public PMM commands."""
import json
import math
from pathlib import Path
import struct
import subprocess
import sys
from pmm.box import box
from pmm.rig import bitmap, model
from pmm.walker import walker

if not __debug__:
    raise RuntimeError("assertions required")

dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()


def save(name, value):
    path = out / (name + ".json")
    path.write_text(json.dumps(value, indent=2), encoding="utf-8")
    return path


def cli(*args, error=None):
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args, p.stderr)
        print("PASS reject", error, flush=True)
        return
    assert p.returncode == 0, (args, p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def plan(*windows, **timing):
    return dict(speed=[1, 2], protection=dict(maxFrames=100, windows=windows), **timing)


def preview(book, name, request, allowed=True):
    path = save(name, request)
    review = cli("retime-preview", book, path)
    save(name+"-review", review)
    report = review["report"]["protection"]
    assert report["passed"] == bool(review["token"]) == allowed
    assert report["frames"] == sum(len(w[k]["samples"]) for w in report["windows"]
                                   for k in ("original", "updated"))
    if not allowed:
        reject(book, path, "timing protection failed")
    return review, report["windows"]


def reject(book, path, error, token="invalid"):
    before = {p: p.read_bytes() for p in out.iterdir()}
    cli("retime-apply", book, path, token, out/"blocked.ydlp", error=error)
    assert before == {p: p.read_bytes() for p in out.iterdir()}


def accept(name, review, at):
    changed = out/(name+".ydlp")
    token = review["token"]
    assert cli("retime-apply", book, out/(name+".json"), token, changed) == review
    cli("info", changed)
    native = changed.with_suffix(".pmm")
    assert cli("export", changed, native) == cli("inspect", native, 932)
    expected = bytearray(source.read_bytes())
    for lane in inventory["tracks"]:
        for key in lane["keys"][1:]:
            struct.pack_into("<i", expected, key["offset"]+4, at(key["frame"]))
    for marker in inventory["markers"]:
        if marker["active"]:
            struct.pack_into("<i", expected, marker["offset"], at(marker["frame"]))
    assert expected == native.read_bytes()
    undo = out/(name+"-undo.ydlp")
    cli("undo", changed, token, undo)
    assert undo.read_bytes() == book.read_bytes()
    print("PASS", name, "exact timing bytes, unselected channels, reopen, native readback and undo", flush=True)


def xyz(point):
    return [point[c] for c in "xyz"]


(out/"actor.pmx").write_bytes(model())
(out/"white.bmp").write_bytes(bitmap((255,255,255)))
for asset in ["table.x", "grip.x"]:
    (out/asset).write_text(box(), encoding="ascii")
source, book = out/"take.pmm", out/"take.ydlp"
cli("camera-sample", source)
lock = dict(track="m19/b3", start=16, end=21, pin="relative")
scope = dict(actor=7, tracks=["m7/b0"], start=0, end=76, cuts=[19], locks=[lock])
inventory = cli("import", source, 932, save("scope", scope), book)["timing"]
hands = dict(actor=7, start=16, end=20, contact=dict(
    source="m7/b3", point=[.34,-.16,-.19], axis=[1,0,0], targetBone="m19/b3",
    targetPoint=[-.34,-.16,-.19], tolerance=.00001, vertex=60))
prop = dict(actor=19, start=28, end=36, contact=dict(
    source="m19/b3", point=[-.34,-.16,-.19], axis=[-1,0,0], accessory=8,
    targetPoint=[1,0,0], tolerance=.00001, vertex=68))

for name, options, start in [("local", dict(start=16, end=36), 16), ("global", {}, 0)]:
    def at(f):
        if f == 19:
            return at(20)-1
        return f+max(0, min(f, options.get("end", 76))-start)
    review, (pair, grip) = preview(book, name, plan(hands, prop, **options))
    assert review["scope"]["locks"] == [dict(lock, start=at(16), end=at(21))]
    assert pair["links"][-1]["error"]["cutAdjustment"] == 1
    for w in (pair, grip):
        a, b = w["original"], w["updated"]
        assert [(l["frame"],l["target"]) for l in w["links"]] == [
            (f,at(f)) for f in range(a["start"], a["end"])]
        assert [s["frame"] for s in b["samples"]] == list(range(at(a["start"])-1, at(a["end"])+1))
        assert b["coveredFrames"] == b["end"]-b["start"]
        for s in b["samples"]:
            if not s["inside"]:
                continue
            c = s["contact"]
            assert math.dist(xyz(c["anchor"]),xyz(c["target"])) <= .00001
            assert math.dist(xyz(c["vertex"]),xyz(c["vertexHit"]["closest"])) <= .00001
            if w is grip:
                y = 9.94+(4-abs((s["frame"]-at(32))/2))/8
                assert abs(c["target"]["y"]-y) < .00001
    accept(name, review, at)
    reject(book, save(name+"-changed", plan(hands, **options)), "stale preview", review["token"])

rounded, (paired,) = preview(book, "rounded", dict(plan(hands), speed=[2,3]))
tie = paired["links"][1]
assert (tie["frame"], tie["target"], tie["error"]["numerator"], tie["error"]["denominator"]) == (17,26,1,2)
print("PASS exact half frame rounded later", flush=True)

# Force different vertical interpolation on the second root. All old samples still touch.
data = bytearray(source.read_bytes())
lane = next(t for t in inventory["tracks"] if t["track"] == "m19/b0")
for key in lane["keys"]:
    if key["frame"] in (29,30):
        offset = key["offset"]+20
        assert data[offset:offset+4] == bytes([20,20,107,107])
        data[offset:offset+4] = bytes([80,0,120,20])
(out/"curved.pmm").write_bytes(data)
curved = out/"curved.ydlp"
cli("import", out/"curved.pmm", 932, out/"scope.json", curved)
for name, bounds in [("loss", {}), ("local-loss", dict(start=28, end=36))]:
    _, (w,) = preview(curved, name, plan(prop, **bounds), False)
    a, b = w["original"], w["updated"]
    assert a["passed"] and b["firstDetached"] % 2 == 1
    assert all(not s["detached"] for s in b["samples"] if s["inside"] and s["frame"]%2 == 0)
    assert b["peakRange"] > .01
    print("PASS inserted frame breaks contact despite matching old samples", flush=True)

_, (hidden,) = preview(book, "hidden", plan(dict(prop, start=27)), False)
assert hidden["updated"]["firstUnknown"] == 54
assert hidden["updated"]["samples"][1]["detached"] is None
reject(book, save("budget", dict(speed=[1,2], protection=dict(maxFrames=27, windows=[prop]))),
       "timing protection frame budget")
tampered = json.loads((out/"global.ydlp").read_bytes())
tampered["history"][-1]["protection"]["windows"] = [dict(prop, start=27)]
(out/"uncovered.ydlp").write_text(json.dumps(tampered), encoding="utf-8")
cli("info", out/"uncovered.ydlp", error="timing protection failed")
absolute = out/"absolute.ydlp"
cli("import", source, 932, save("absolute", dict(scope, locks=[dict(lock,pin="absolute")])), absolute)
reject(absolute, out/"global.json", "absolute lock")
reject(book, save("partial", plan(hands, start=20, end=36)), "partial hard cut")
reject(book, save("wrong", plan(dict(prop, actor=7))), "invalid timing probe bone")

(out/"walker.pmx").write_bytes(walker())
(out/"marker.x").write_text("xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n", encoding="ascii")
support = dict(actor=7, foot="m7/b6", start=12, end=28, slideBudget=.01)
for variant in ("natural","slide"):
    path = out/(variant+".pmm")
    project = path.with_suffix(".ydlp")
    cli("rhythm-sample", path, variant)
    cli("import", path, 932, save("walk-scope",dict(actor=7, tracks=["m7/b0"], start=0, end=125, locks=[])), project)
    _, (w,) = preview(project, variant, plan(support), variant == "natural")
    for k, scale in [("original",1),("updated",2)]:
        rows = [s for s in w[k]["samples"] if s["inside"]]
        for s in rows:
            d = math.dist(xyz(rows[0]["foot"])[::2], xyz(s["foot"])[::2])
            assert abs(s["drift"]-d) < .00001
        if variant == "slide":
            assert abs(w[k]["peakDrift"]-.5) < .00001 and w[k]["peakDriftFrame"] == 18*scale
    print("PASS", variant, "support drift measured from world XZ", flush=True)
reject(project, save("short", plan(dict(support, end=13))), "insufficient support evidence")
