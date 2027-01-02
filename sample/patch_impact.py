"""Independent geometry, public readback and protection checks for ordinary patch impact."""
import json
import math
from pathlib import Path
import subprocess
import sys
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")
dll, output = sys.argv[1:]
root = Path(output).resolve()
folder = root/"private-take"
folder.mkdir(parents=True)


def save(name, value):
    p = folder/name
    p.write_text(json.dumps(value), encoding="utf-8")
    return p


def snapshot():
    return {p: p.read_bytes() if p.is_file() else None for p in root.rglob("*")}


def run(*args, reject=False, read=False):
    if reject or read:
        prior = snapshot()
    p = subprocess.run(["dotnet", dll, *map(str,args)], capture_output=True)
    assert p.returncode == int(reject), (args[0],p.stderr[:250])
    if reject or read:
        assert prior == snapshot()
        assert b"private-take" not in p.stdout+p.stderr and b"private-library" not in p.stdout+p.stderr
    if reject:
        assert not p.stdout and json.loads(p.stderr)["error"]
        return
    assert not p.stderr
    return json.loads(p.stdout) if p.stdout else None


def near(x,y):
    assert math.dist(x,y) < .0001, (x,y)


raw = folder/"take.pmm"
book = folder/"original.ydlp"
run("impact-sample",raw)
(folder/"actor.pmx").write_bytes(model())
(folder/"white.bmp").write_bytes(bitmap((255,255,255)))
(folder/"marker.x").write_bytes(b"xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }")
arm, finger, prop = "m7/b1","m7/b4","accessory/8"
scope = save("scope.json",dict(actor=7,start=21,end=75,tracks=[arm,finger],
                               locks=[dict(track=finger,start=0,end=76)]))
run("import",raw,932,scope,book)
edit = dict(track=arm,frame=30,action="turnZ",values=[-15])
patch = save("patch.json",[edit])
tracks = [arm,"m7/b3",finger,"m7/b5","m19/b1",prop]
query = dict(tracks=tracks,start=25,end=36,detail=True)
request = save("window.json",query)
preview = run("preview",book,patch)
args = ("impact",book,patch,request)
report = run(*args,read=True)
assert report == run(*args,read=True)
for k in ("revision","token","changes","pmIn","pmOut"):
    assert report[k] == preview[k]
assert report["changes"][0]["impact"] == [26,35]
traces = {t["track"]:t for t in report["impact"]["traces"]}
assert list(traces) == tracks
assert [t["world"]["changed"] for t in traces.values()] == [9,9,9,0,0,6]
assert [t["local"]["changed"] for t in traces.values()] == [9,0,0,0,0,0]
assert traces[finger]["locks"][0]["track"] == finger
assert traces[prop]["bindings"] == [dict(frame=25,parent="m7/b3"),dict(frame=32,parent="m19/b3"),
                                    dict(frame=34,parent=None)]
assert traces[arm]["world"]["distance"]["value"] < 1e-5
assert abs(traces[arm]["world"]["angle"]["value"]-6) < .0001
print("PASS preview identity, locked finger follows, stationary shoulder, twin, branch and mount intervals")

for side, degrees in (("before",-21),("after",-15)):
    angle = math.radians(degrees)
    c,s = math.cos(angle),math.sin(angle)
    for track,x,y in [(arm,0,0),("m7/b3",0,-2.9),(finger,.195,-3.2),(prop,1,-2.9)]:
        point = traces[track]["samples"][5]["world"][side]["position"]
        near(point,[-3.905+c*x-s*y,13+s*x+c*y,0])
near(traces[prop]["samples"][9]["world"]["after"]["position"],[1,0,0])
print("PASS independent rotation and offset geometry, detached world position")

other = folder/"other.ydlp"
run("import",raw,932,save("other-scope.json",dict(actor=19,start=21,end=75,tracks=["m19/b1"],locks=[])),other)
patch19 = save("other-patch.json",[edit|dict(track="m19/b1")])
second = run("impact",other,patch19,request,read=True)["impact"]["traces"]
assert [t["world"]["changed"] for t in second] == [0,0,0,0,9,2]
assert [s["frame"] for s in second[-1]["samples"] if s["world"]["units"]>1e-5] == [32,33]
# The attachment offset is one unit on the second wrist's local X axis.
read19 = save("wrist.json",dict(actor=19,tracks=["m19/b3"],start=32,end=34,detail=True))
wrist = run("observe",other,read19)["traces"][0]["samples"]
for sample in wrist:
    world = sample["pose"]["world"]
    x,y,z = world["position"]
    _,_,q,w = world["rotation"]
    mounted = second[-1]["samples"][sample["frame"]-25]["world"]["before"]
    near(mounted["position"],[x+1-2*q*q,y+2*q*w,z])
print("PASS transferred prop follows the second wrist only until release")

summary = run("impact",book,patch,save("short.json",dict(tracks=tracks,start=35,end=37)),read=True)
assert all(t["samples"] is None and t["world"]["changed"]==0 for t in summary["impact"]["traces"])
for delta in [dict(start=-1),dict(end=25),dict(end=77),dict(end=326),dict(tracks=[]),
              dict(tracks=[arm,arm]),dict(tracks=["m7/f0"]),dict(tracks=["accessory/0"]),
              dict(tracks=["m99/b3"]),dict(path="private-take")]:
    run("impact",book,patch,save("invalid.json",query|delta),reject=True)
run("impact",book,patch,folder/"missing.json",reject=True)
run("impact",book,patch,request,folder/"forbidden.ydlp",reject=True)
run("impact",book,patch,save("bad-track.json",query|dict(tracks=["private-take/file"])),reject=True)
run("impact",book,save("locked.json",[edit|dict(track=finger,frame=32)]),request,reject=True)
print("PASS adjacent window, bounds, invalid requests and locked local edit leave files unchanged")

copy = folder/"copy.ydlp"
run("apply",book,patch,"stale",copy,reject=True)
run("apply",book,patch,report["token"],copy)
rev = run("info",copy)["revision"]
assert rev == report["token"]
observation = save("observe.json",query|dict(actor=7,tracks=tracks[:4]))
for path,side in [(book,"before"),(copy,"after")]:
    for t in run("observe",path,observation)["traces"]:
        for p,q in zip(t["samples"],traces[t["track"]]["samples"],strict=True):
            assert p["frame"] == q["frame"]
            near(p["pose"]["world"]["position"],q["world"][side]["position"])
            near(p["pose"]["world"]["rotation"],q["world"][side]["rotation"])
restored = folder/"undo.ydlp"
run("undo",copy,rev,restored)
assert restored.read_bytes()==book.read_bytes()
assert run("impact",restored,patch,request,read=True)==report
print("PASS approved copy reopened and observed at every bone sample, exact undo")

library = root/"private-library"
library.mkdir()
pmx = library/"twin.pmx"
pmx.write_bytes(model())
(library/"white.bmp").write_bytes(bitmap((255,255,255)))
a,b = [v["record"] for v in run("assets",raw,932)["actors"]]
bind = ["--pmx",7,a,pmx,"--pmx",19,b,pmx]
external = folder/"external.ydlp"
run(*bind,"import",raw,932,scope,external)
bound = ("impact",external,patch,request)
assert run(*bind,*bound,read=True)["impact"] == report["impact"]
run(*bound,reject=True)
run(*bind[:4],*bound,reject=True)
run("--pmx",7,b,pmx,*bind[4:],*bound,reject=True)
print("PASS fresh explicit authority, stale record and partial selection rejected")
