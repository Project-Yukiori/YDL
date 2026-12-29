"""Exercise the director and raw edit routes against the same two-actor PMM."""
from pathlib import Path
import json
import math
import struct
import subprocess
import sys
from pmm.rig import model, bitmap

if not __debug__:
    raise RuntimeError("assertions required")
dll,out = sys.argv[1],Path(sys.argv[2])
out.mkdir()


def cli(*args,error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"],(args,p.stderr[:500])
        return json.loads(p.stderr)
    assert p.returncode==0,(args,p.stderr[:500])
    return json.loads(p.stdout) if p.stdout else None


def save(path,data):
    path.write_text(json.dumps(data,indent=2),encoding="utf-8")
    return path


def ok(label):
    print("PASS",label,flush=True)


def panel(z=4,alpha=1):
    return f"""xof 0303txt 0032
Mesh Backdrop {{4; -8;4;{z};, 8;4;{z};, 8;20;{z};, -8;20;{z};;
2; 3;0,2,1;, 3;0,3,2;;
MeshMaterialList {{ 1; 2; 0,0;;
Material Board {{ 1;1;1;{alpha};; 1; 0;0;0;; 0;0;0;; }}
}}
}}
"""


def project(name,mesh=panel(),locks=(),shift=0,cuts=True,travel=False):
    folder = out/name
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(model(layers=True))
    (folder/"white.bmp").write_bytes(bitmap((255,255,255)))
    (folder/"marker.x").write_text(mesh,encoding="ascii")
    raw = folder/"source.pmm"
    cli("sample",raw)
    tracks = cli("inspect",raw,932)["timing"]["tracks"]
    offsets = {(t["track"],k["frame"]):k["offset"] for t in tracks for k in t["keys"]}
    b = bytearray(raw.read_bytes())
    b[offsets["accessory/0",0]+12] = 1
    struct.pack_into("<f",b,offsets["accessory/0",0]+45,.1)
    if shift:
        for (track,f),offset in offsets.items():
            if f and f<75:
                struct.pack_into("<i",b,offset+4,f+shift)
    if travel:
        struct.pack_into("<i",b,offsets["camera",19]+4,15)
        struct.pack_into("<i",b,offsets["camera",20]+4,28)
    raw.write_bytes(b)
    scope = dict(actor=7,start=0,end=76,tracks=["camera","m7/f0","m7/b1"],
                 locks=[dict(track="m7/b4",start=0,end=76),*locks],cuts=[19+shift] if cuts else [])
    book = folder/"take.ydlp"
    cli("import",raw,932,save(folder/"scope.json",scope),book)
    return book,offsets


def score(book,shift=0):
    def moved(*frames):
        return " ".join(str(f+shift) for f in frames)
    return f"""revision {cli("info",book)["revision"]}
shot {19+shift} 76 0.04
protect hairpin m7/b5 0 3.3 -0.35
protect chin m7/b5 0 0 -0.35
protect pinTL m7/b5 -0.35 3.3 -0.35
protect pinTR m7/b5 0.35 3.3 -0.35
protect pinBL m7/b5 -0.35 2.75 -0.35
protect pinBR m7/b5 0.35 2.75 -0.35
box {52+shift} hairpin 0.32 0.08 0.4 0.25

layer push on camera {20+shift} 76 0.75
key {52+shift} distance -15
key {52+shift} lookX -1
key {52+shift} lookY 13
key {52+shift} lookZ 0.2
key {52+shift} easeDistance 40 4 80 120
key {52+shift} easeX 32 8 92 120

layer smile on m7/f0 {20+shift} {71+shift} 0.5
delay 15 {moved(24,34,44)}
key {34+shift} weight 1

layer settle on m7/b1 {20+shift} {51+shift} 0.5
delay 2 {moved(30,40)}
key {30+shift} hingeZ -11
key {40+shift} hingeZ -10
override settle {40+shift} hingeZ -12.5
"""


def script(book,name,text):
    path = book.parent/(name+".ydl")
    path.write_text(text,encoding="utf-8")
    return path


book,offsets = project("studio")
text = score(book)
source = script(book,"direct",text)
plan = cli("layers-preview",book,source)
save(book.parent/"report.json",plan)
assert len(plan["edits"])==14 and not plan["before"]["boxes"][0]["inside"] and plan["after"]["boxes"][0]["inside"]
ok("weighted push, delayed smile and arm beats with a manual key")


folder = book.parent
before,after = plan["before"],plan["after"]
view = after["view"]
assert view["counts"]==dict(views=112,wallViews=0,cast=672,blocked=0,uncertain=0,clipped=0)
assert [v["frame"] for v in view["midpoints"]]==[f+.5 for f in range(20,75)]
assert view["current"][:2]==before["view"]["current"][:2]
assert view["current"][-1]==before["view"]["current"][-1]
assert [s["eye"]["z"] for s in view["current"][:2]]==[-26,-18]
ok("hairpin and chin clear at integer and half frames with both cut states unchanged")


def pose(report,track,frame):
    trace = next(t for t in report["motion"]["traces"] if t["track"]==track)
    return next(x["pose"] for x in trace["samples"] if x["frame"]==frame)


def cubic(t,p,q):
    return 3*(1-t)**2*t*p/127+3*(1-t)*t*t*q/127+t**3


def bezier(t,x1,y1,x2,y2):
    lo,hi = 0,1
    for _ in range(60):
        mid = (lo+hi)/2
        if cubic(mid,x1,x2)<t:
            lo = mid
        else:
            hi = mid
    return cubic(mid,y1,y2)


distance = pose(after,"camera",28)["distance"]
assert abs(distance-(-18+2.5*bezier(.25,35,8,87,117)))<.0001
assert abs(distance-(-18+2.5*.25))>.1
assert pose(after,"camera",52)["distance"]==-15.5
assert pose(after,"camera",52)["world"]["position"]==[-.75,12.85,-15.35]
assert [c["impact"] for c in plan["changes"] if c["action"].startswith("ease")]==[[21,52]]*2
ok("native arrival curves, quarter-way solve, look-at and impact")

for f in range(24,45):
    w = pose(before,"m7/f0",f)["weight"]
    v = pose(after,"m7/f0",f+15)["weight"]
    assert abs(w-.85*(1-abs(f-34)/10))<1e-6
    assert abs(v-.925*(1-abs(f-34)/10))<1e-6
for f in range(19,39):
    assert pose(after,"m7/f0",f)["weight"]==0
for f,angle in [(32,-16),(42,-12.5)]:
    _,_,z,w = pose(after,"m7/b1",f)["local"]["rotation"]
    assert abs(2*math.degrees(math.atan2(z,w))-angle)<.00001
ok("smile onset peak release delayed fifteen frames, weighted arm and override")

raw = (folder/"source.pmm").read_bytes()
expected = bytearray(raw)
cam = offsets["camera",52]
struct.pack_into("<4f",expected,cam+16,-15.5,-.75,12.85,.15)
expected[cam+52:cam+56] = bytes([29,11,96,117])
expected[cam+68:cam+72] = bytes([35,8,87,117])
for f in (24,34,44):
    struct.pack_into("<i",expected,offsets["m7/f0",f]+4,f+15)
struct.pack_into("<f",expected,offsets["m7/f0",34]+16,.925)
for f,deg in [(30,-16),(40,-12.5)]:
    k = offsets["m7/b1",f]
    struct.pack_into("<i",expected,k+4,f+2)
    a = math.radians(deg)/2
    # Hinge writes axis * sin(a), including signed zeros on X and Y.
    struct.pack_into("<4f",expected,k+44,0*math.sin(a),0*math.sin(a),math.sin(a),math.cos(a))

manual = save(folder/"keys.json",plan["edits"])
flat = cli("preview",book,manual)
assert flat["changes"]==plan["changes"] and flat["pmOut"]==plan["pmOut"]
layered = folder/"layered.ydlp"
direct = folder/"flat.ydlp"
assert cli("layers-apply",book,source,plan["token"],layered)==plan
cli("apply",book,manual,flat["token"],direct)
assert layered.read_bytes()==direct.read_bytes()
outp = folder/"layered.pmm"
cli("export",layered,outp)
cli("export",direct,folder/"flat.pmm")
assert outp.read_bytes()==(folder/"flat.pmm").read_bytes()==expected
assert raw==(folder/"source.pmm").read_bytes()
ok("flat and directed history and PMM exact; finger, other actor and window exterior byte-identical")

fresh = folder/"fresh.ydlp"
cli("import",outp,932,folder/"scope.json",fresh)
readback = cli("camera",fresh,save(folder/"query.json",view["request"]))
assert readback["current"]==view["current"] and readback["midpoints"]==view["midpoints"]
edit = save(folder/"fine.json",[dict(track="m7/b1",frame=42,action="hingeZ",values=[-12])])
fine = folder/"fine.ydlp"
cli("apply",layered,edit,cli("preview",layered,edit)["token"],fine)
first = folder/"first.ydlp"
cli("undo",fine,cli("info",fine)["revision"],first)
assert first.read_bytes()==layered.read_bytes()
original = folder/"original.ydlp"
cli("undo",first,plan["nextRevision"],original)
assert original.read_bytes()==book.read_bytes()
ok("reimport and view replay, fine edit on moved key and exact two-step undo")


muted = script(book,"no-smile",text.replace("smile on","smile off"))
subset = cli("layers-preview",book,muted)
assert subset["changes"]==[c for c in plan["changes"] if c["track"]!="m7/f0"]
assert subset["token"]!=plan["token"]
stale = folder/"blocked.ydlp"
cli("layers-apply",book,muted,plan["token"],stale,error="stale layer preview")
assert not stale.exists()
ok("mute expression only; stale approval refuses without output")

later,_ = project("later",shift=2,cuts=False)
later_script = script(later,"later",score(later,2))
moved = cli("layers-preview",later,later_script)
assert moved["after"]["view"]["cuts"]==[21]
assert [c["frame"]+2 for c in plan["changes"]]==[c["frame"] for c in moved["changes"]]
for a,b in zip(plan["changes"],moved["changes"],strict=True):
    assert b["after"]==([a["after"][0]+2] if a["action"]=="move" else a["after"])
    assert b["impact"]==[x+2 if x<75 else 75 for x in a["impact"]]
assert cli("layers-apply",later,later_script,moved["token"],later.parent/"done.ydlp")==moved
ok("whole shot shifted, implicit cut, identical values")

uncertain,_ = project("uncertain",panel(-5,.5))
partial = cli("layers-preview",uncertain,script(uncertain,"uncertain",score(uncertain)))
assert partial["after"]["view"]["counts"]["uncertain"]>0
assert partial["after"]["view"]["current"][0]["state"]=="unknown"
assert partial["after"]["unknownFrames"]==[19]+[f/2 for f in range(40,151)]
ok("partial opacity stays unknown")


def reject(label,content,reason,project=book):
    path = script(project,label,content)
    directory = project.parent
    saved = {p:p.read_bytes() for p in directory.iterdir()}
    a = cli("layers-preview",project,path,error=reason)
    b = cli("layers-apply",project,path,"bad",directory/"rejected.ydlp",error=reason)
    assert a==b and saved=={p:p.read_bytes() for p in directory.iterdir()}
    ok("reject preview and apply "+label)
    return a.get("evidence")


reject("stale",text,"stale layer revision",layered)
reject("conflict",text+"layer reframe on camera 20 76 1\nkey 52 distance -16\n","layer collision")
reject("double",text+"override settle 40 hingeZ -13\n","duplicate override")
reject("missing",text+"override settle 35 hingeZ -13\n","missing or duplicate override")
reject("arity",text.replace("40 4 80 120","40 4 80"),"invalid channel arity")
reject("curve",text.replace("40 4 80 120","100 4 80 120"),"invalid curve")
reject("unsupported",text.replace("easeX","easeRotation"),"unsupported camera channel")
reject("wrong",text.replace("weight 1","hingeZ 10"),"unsupported layer channel")
reject("foreign",text.replace("m7/b1","m19/b1"),"unauthorized layer")
reject("boundary",text.replace("m7/b1 20 51","m7/b1 26 51"),"interpolation outside layer")
reject("crossing",text.replace("delay 2 30","delay 5 30"),"duplicate key")
reject("cut",text+"layer cut on camera 19 76 1\nkey 20 distance -22\n","hard cut affected")
reject("cut-state",text+"layer cut on m7/b1 19 76 1\nkey 20 hingeZ -10\n","interpolation outside layer")
reject("goal",text.replace("0.32 0.08 0.4","0.4 0.08 0.5"),"missed composition box")
crop = reject("crop",text.replace("distance -15","distance -4"),"unsafe framing")
assert crop["points"][0]["framing"] in ("margin","outside")
locked,_ = project("locked",locks=[dict(track="m7/f0",start=58,end=59)])
reject("locked",score(locked),"manual lock",locked)
hidden,_ = project("occluded",panel(-5))
blocked = reject("occlusion",score(hidden),"unsafe framing",hidden)
assert blocked["points"][0]["visibility"]=="blocked" and blocked["points"][0]["hits"][0]["id"]=="a0"
wall,_ = project("wall",panel(-15.425).replace("0,2,1","0,1,2").replace("0,3,2","0,2,3"))
collision = reject("wall",score(wall),"unsafe framing",wall)
assert collision["walls"]


rail,_ = project("travel",travel=True,cuts=False)
sequence = f"""revision {cli("info",rail)["revision"]}
shot 0 76 0.03
protect pin m7/b5 0 3.3 -0.35
box 15 pin 0.1 0.08 0.45 0.35
box 28 pin 0.1 0.05 0.45 0.35
layer travel on camera 0 76 1
key 15 distance -21
key 28 distance -16
key 28 lookY 13
key 28 easeY 12 2 76 122
key 52 distance -18
key 52 lookZ -0.25
key 52 easeZ 24 10 95 120
"""
travel = cli("layers-preview",rail,script(rail,"travel",sequence))
assert [pose(travel["after"],"camera",f)["distance"] for f in (0,15,28,52,75)]==[-26,-21,-16,-18,-16]
assert all(v["inside"] for v in travel["after"]["boxes"])
ok("multi-segment push and pull, distinct arrival channels and two composition targets")

head = text[:text.index("box ")]
curve_only = head+"layer path on camera 20 53 1\nkey 52 easeDistance 40 4 80 120\n"
curve = cli("layers-preview",book,script(book,"curve-only",curve_only))
assert curve["changes"][0]["impact"]==[21,52]
for t in range(52,76):
    assert pose(curve["before"],"camera",t)==pose(curve["after"],"camera",t)
ok("curve-only layer ends at its arrival key")
for f in (20,52):
    stop,_ = project("edge"+str(f),locks=[dict(track="camera",start=f,end=f+1)])
    locked_text = curve_only.replace(plan["revision"],cli("info",stop)["revision"])
    reject("edge"+str(f),locked_text,"manual lock",stop)
