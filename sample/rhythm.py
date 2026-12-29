"""Original unequal-leg rig and independently timed observation checks."""
from copy import deepcopy
import json
import math
from pathlib import Path
from struct import pack
import subprocess
import sys
from head_rig import integer, text

if not __debug__:
    raise RuntimeError("assertions required")

dll = sys.argv[1]
out = Path(sys.argv[2])
out.mkdir()
rig = out / "rig"
rig.mkdir()


def walker():
    joints = [
        ("Pelvis", 0, 4.7, -1),
        ("HipL", -.65, 4.7, 0), ("KneeL", -.65, 2.15, 1), ("FootL", -.65, -.4, 2),
        ("HipR", .65, 4.7, 0), ("KneeR", .65, 1.95, 4), ("FootR", .65, -.8, 5),
        ("Trunk", 0, 6, 0), ("Shoulder", 1, 7, 7), ("Wrist", 2, 7, 8),
        ("Finger", 2.2, 7, 9), ("Head", 0, 8, 7), ("Eyes", 0, 8.2, 11), ("Chest", 0, 6.7, 7)]
    vertices, indices = [], []
    for i, (_, x, y, parent) in enumerate(joints):
        first = len(vertices)
        horizontal = parent >= 0 and joints[parent][2] == y
        for end, j in enumerate([max(parent, 0), i]):
            for side in [-.08, .08]:
                px = joints[j][1] + (0 if horizontal else side)
                py = joints[j][2] + (side if horizontal else 0) + (.15*end if i == 0 else 0)
                vertices.append(pack("<8fBBf", px, py, 0, 0, 0, -1, 0, 0, 0, j, 1))
        indices.extend(first+n for n in (0, 2, 1, 1, 2, 3))
    data = pack("<4sf9B", b"PMX ", 2., 8, 1, 0, 1, 1, 1, 1, 1, 1)
    data += text("Walker") + text("")*3 + integer(len(vertices)) + b"".join(vertices)
    data += integer(len(indices)) + bytes(indices) + integer(0) + integer(1)
    data += text("rig") + text("") + pack("<11fB5f", .4,.6,.8,1,0,0,0,1,.1,.2,.3,1,0,0,0,0,0)
    data += pack("<bbBBB", -1,-1,0,1,0) + text("") + integer(len(indices))
    data += integer(len(joints))
    for name, x, y, parent in joints:
        data += text(name) + text("") + pack("<3fbiH3f", x, y, 0, parent, 0, 30, 0, 1, 0)
    return data + integer(0)*4


def cli(*args, error=None):
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args, p.stderr)
        print("PASS reject", error, flush=True)
    else:
        assert p.returncode == 0, (args, p.stderr)
        return json.loads(p.stdout) if p.stdout else None


def save(name, value):
    path = out / (name + ".json")
    path.write_text(json.dumps(value, indent=2), encoding="utf-8")
    return path


def bone(i):
    return f"m7/b{i}"


def fixture(version):
    pmm = rig / (version + ".pmm")
    project = pmm.with_suffix(".ydlp")
    cli("rhythm-sample", pmm, version)
    cli("import", pmm, 932, out / "scope.json", project)
    return project


def query(scale=1, interval=12):
    def support(side, start, end, landing=True):
        return dict(side=side, start=start*scale, end=end*scale, landing=landing)

    supports = [support("right", 0, interval//3, False)]
    for i, f in enumerate(range(0, 61, interval)):
        end = f + interval + interval//3
        item = support("left" if i % 2 == 0 else "right", f, end)
        if end > 60:
            item["end"] = 124*scale+1
        supports.append(item)
    gait = dict(pelvis=bone(0), left=dict(hip=bone(1), knee=bone(2), foot=bone(3)),
                right=dict(hip=bone(4), knee=bone(5), foot=bone(6)), supports=supports, slideBudget=.01)

    def effort(start):
        channels = [("trunk", 7, "z", -.25), ("shoulder", 8, "z", -.125), ("wrist", 9, "z", -.5),
                    ("finger", 10, "y", -.0625), ("head", 11, "yaw", math.degrees(.3)),
                    ("gaze", 12, "yaw", math.degrees(.2)), ("breath", 13, "y", .125)]
        signals = [dict(role=r, track=bone(i), component=c, target=t) for r,i,c,t in channels]
        pauses = [dict(role=r, start=(start+7)*scale, end=(start+24)*scale) for r in ["breath", "finger"]]
        return dict(label=f"pull-{start}", start=start*scale, end=(start+24)*scale, signals=signals,
                    pauses=pauses, fractionTolerance=.0001)
    return dict(actor=7, start=0, end=124*scale+1, detail=True, tracks=[bone(i) for i in range(14)],
                verifyFrames=[12*scale, 60*scale, 78*scale], rhythm=dict(gait=gait, efforts=[effort(65), effort(95)]))


def observe(project, name, request, error=None):
    original = {p:p.read_bytes() for p in rig.iterdir()}
    result = cli("observe", project, save(name+"-request", request), error=error)
    assert original == {p:p.read_bytes() for p in rig.iterdir()}
    if not error:
        save(name, result)
        assert result["observation"]["verified"] == [dict(frame=f, equal=True) for f in request["verifyFrames"]]
        return result["rhythm"]


(rig/"walker.pmx").write_bytes(walker())
(rig/"marker.x").write_text("xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n", encoding="ascii")
save("scope", dict(actor=7, tracks=[bone(0)], start=0, end=125,
                   locks=[dict(track=bone(10), start=65, end=95, pin="relative")]))
book = fixture("natural")
natural = observe(book, "natural", query())
slow_book = rig / "slow.ydlp"
plan = save("half-speed", dict(speed=[1, 2]))
preview = cli("retime-preview", book, plan)
cli("retime-apply", book, plan, preview["token"], slow_book)
slow = observe(slow_book, "slow", query(2))
shuffle = observe(fixture("shuffle"), "shuffle", query(interval=6))
slide = observe(fixture("slide"), "slide", query())

def close(a, b, eps=1e-5):
    assert abs(a-b) < eps, (a, b)


normal = natural["gait"]
close(normal["leftLength"], 5.1)
close(normal["rightLength"], 5.5)
first = normal["doubleSupport"][0]
assert first["nextSupport"] == "left"
close(first["pelvisTowardSupport"], .48)
assert normal["doubleSupport"][1]["nextSupport"] == "right"
close(normal["doubleSupport"][1]["pelvisTowardSupport"], .48)
assert normal["doubleSupport"][-1]["pelvisTowardSupport"] is None
close(first["first"]["pelvisY"], 4.55)
close(first["last"]["pelvisY"], 4.7)
for side, length in [("left", 5.1), ("right", 5.5)]:
    joint = first["first"][side]
    distance = math.hypot(.24, 4.55, .75)
    close(joint["reach"], distance)
    close(joint["reserve"], length - distance)
    close(joint["ratio"], distance / length)
    close(joint["kneeDegrees"], 2*math.degrees(math.asin(distance/length)), .0001)
    assert first["last"][side]["kneeDegrees"] > joint["kneeDegrees"]
print("PASS asymmetric rest lengths, extension, knee trend and lateral pelvic shift", flush=True)

for run, scale, step, rate in [(natural, 1, 1.5, 150), (slow, 2, 1.5, 75), (shuffle, 1, .75, 300)]:
    gait = run["gait"]
    assert all(s["review"] is False and s["maxDrift"] < .00001 for s in gait["support"])
    for i, item in enumerate(gait["steps"]):
        length = 5.1 if i % 2 == 0 else 5.5
        assert item["frame"] == i*1800/rate
        assert item["stepsPerMinute"] == (rate if i else None)
        if i:
            close(item["step"], math.hypot(1.3, step))
            close(item["normalizedStep"], math.hypot(1.3, step)/length)
        if i >= 2:
            close(item["stride"], 2*step)
            close(item["normalizedStride"], 2*step/length)
    assert gait["steps"][-1]["frame"] == 60*scale
print("PASS same-foot stride, alternating step and cadence distinguish shuffle from half speed", flush=True)

for frame, a in enumerate(normal["samples"]):
    b = slow["gait"]["samples"][2*frame]
    assert b == dict(a, frame=2*frame)
assert natural["efforts"] == shuffle["efforts"] == slide["efforts"]
print("PASS every integer gait pose aligned through actual retime and unchanged pull events", flush=True)

bad_support, = [s for s in slide["gait"]["support"] if s["review"]]
assert (bad_support["side"], bad_support["start"], bad_support["end"], bad_support["frame"]) == ("right",12,28,18)
close(bad_support["maxDrift"], .5)
close(bad_support["horizontalPath"], 1)
print("PASS return to origin does not conceal support slide", flush=True)


def signal(e, role):
    return next(s for s in e["signals"] if s["role"] == role)


for run, scale in [(natural, 1), (slow, 2)]:
    assert [e["periodFrames"] for e in run["efforts"]] == [None, 30*scale]
    for i, effort in enumerate(run["efforts"]):
        start = 65 + 30*i
        assert (effort["headAfterTrunk"], effort["wristAfterShoulder"], effort["gazeAfterHead"]) == (3*scale, 2*scale, -2*scale)
        for role, onset, arrival in [("trunk", 1, 7), ("shoulder", 3, 8), ("wrist", 5, 11),
                                     ("head", 4, 9), ("gaze", 2, 6), ("finger", 2, 6), ("breath", 0, 6)]:
            channel = signal(effort, role)
            assert channel["onset"] == (start+onset)*scale+1
            assert channel["arrival"] == (start+arrival)*scale
        assert [g["roles"] for g in effort["starts"] if len(g["roles"]) > 1] == [["finger", "gaze"]]
        wrist = signal(effort, "wrist")
        assert wrist["peak"] == dict(frame=(start+13)*scale, value=1.25)
        assert wrist["overshoot"] == .25 and wrist["rebound"] == dict(frame=(start+16)*scale, value=.25)
        close(wrist["speed"]["value"], .5/(6*scale))
        # Largest discrete slope change occurs one frame after reversal at the overshoot.
        assert wrist["acceleration"]["frame"] == (start+13)*scale+1
        close(wrist["acceleration"]["value"], (.125/2 + .125/3)/scale)
        assert [s["role"] for s in effort["review"]] == ["wrist"]
        assert all(p["observed"] for p in effort["pauses"])
        for role in ("finger", "breath"):
            assert dict(start=(start+6)*scale, end=(start+24)*scale, intended=True) in signal(effort, role)["holds"]
print("PASS onset, simultaneous roles, arrival, gaze lead and intentional finger and chest pauses", flush=True)
print("PASS pull period, peak speed and acceleration, overshoot and rebound under retime", flush=True)

summary = observe(book, "summary", dict(query(), detail=False))
assert summary["gait"] == dict(normal, samples=None)
expected = deepcopy(natural["efforts"])
for e in expected:
    for c in e["signals"]:
        c["progress"] = None
assert summary["efforts"] == expected
print("PASS summary agrees with detail", flush=True)

partial = query()
partial["rhythm"] = dict(efforts=[dict(label="still", start=65, end=68, fractionTolerance=.001,
                                       signals=[dict(role="wrist", track=bone(9), component="z", target=-.5)])])
missing = observe(book, "still", partial)
e = missing["efforts"][0]
assert e["review"][0]["missingArrival"] and e["gazeAfterHead"] is None and missing["gait"] is None
assert all(signal(e,"wrist")[k] is None for k in ["onset","arrival","overshoot","rebound"])
print("PASS unobserved roles and stationary target remain unresolved", flush=True)

few = query()
few["rhythm"].pop("efforts")
few["rhythm"]["gait"]["supports"] = [dict(start=2, end=3, side=s) for s in ("left","right")]
sparse = observe(book, "sparse", few)
assert sparse["efforts"] is None and all(s["review"] is None for s in sparse["gait"]["support"])
assert all(s["stepsPerMinute"] is None for s in sparse["gait"]["steps"])
print("PASS simultaneous landings and one-frame supports give no rate or drift decision", flush=True)

for i, (path, value, reason) in enumerate([
    (["gait","pelvis"], "m19/b0", "select actor bone"),
    (["gait","left","hip"], bone(0), "duplicate gait joint"),
    (["gait","right","foot"], bone(8), "expected pelvis-hip-knee-foot hierarchy"),
    (["gait","slideBudget"], -1, "invalid slide budget"),
    (["gait","supports",0,"start"], -1, "event outside observation window"),
    (["gait","supports",0,"end"], 13, "invalid or overlapping support"),
    (["efforts",1,"start"], 75, "duplicate or overlapping effort"),
    (["efforts",1,"end"], 126, "event outside observation window"),
    (["efforts",0,"pauses",0,"start"], 60, "invalid pause"),
    (["efforts",0,"pauses",0,"end"], -2147483648, "invalid pause"),
    (["efforts",0,"signals",0,"target"], 0, "invalid effort signal"),
    (["efforts",0,"signals",0,"track"], "camera", "select actor bone"),
    (["efforts",0,"fractionTolerance"], -.1, "invalid effort"),
]):
    invalid = query()
    here = invalid["rhythm"]
    for key in path[:-1]:
        here = here[key]
    here[path[-1]] = value
    observe(book, f"invalid-{i}", invalid, error=reason)

legacy = query()
del legacy["rhythm"]
old = cli("observe", book, save("legacy", legacy))
assert "rhythm" not in old and "rhythm" not in old["request"]
assert old["locks"] == [dict(track=bone(10), start=65, end=95, pin="relative")]
print("PASS ordinary observe shape and original lock unchanged", flush=True)
