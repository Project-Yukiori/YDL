"""Native two-actor handoff oracle."""
import json
import math
import struct
import subprocess
import sys
from pathlib import Path
from pmm.rig import model, bitmap

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()


def cli(*args,error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"], (args,p.stderr)
        return json.loads(p.stderr)
    assert p.returncode==0,(args,p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def save(path,value):
    path.write_text(json.dumps(value,indent=2),encoding="utf-8")
    return path


def ok(label):
    print("PASS",label,flush=True)


def scene(name,locked=None,panel=False,modify=None,authorized=True,shift=0,eye_lock=None):
    folder = out/name
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(model(handoff=True))
    (folder/"white.bmp").write_bytes(bitmap((255,255,255)))
    def plane(label,z):
        (folder/(label+".x")).write_text(f"""xof 0303txt 0032
Mesh Grip {{4; -.4;-.4;{z};, .4;-.4;{z};, .4;.4;{z};, -.4;.4;{z};;
2; 3;0,2,1;, 3;0,3,2;; }}
""",encoding="ascii")
    plane("case",-.3)
    z = -5 if panel else 5
    (folder/"panel.x").write_text(f"""xof 0303txt 0032
Mesh Panel {{4; -4;10.6;{z};, 4;10.6;{z};, 4;10.75;{z};, -4;10.75;{z};;
2; 3;0,2,1;, 3;0,3,2;; }}
""",encoding="ascii")
    raw = folder/"source.pmm"
    cli("handoff-sample",raw)
    tracks = cli("inspect",raw,932)["timing"]["tracks"]
    offsets = {(t["track"],k["frame"]):k["offset"] for t in tracks for k in t["keys"]}
    if shift:
        data = bytearray(raw.read_bytes())
        for (track,f),k in offsets.items():
            if 0<f<75:
                struct.pack_into("<i",data,k+4,f+shift)
        markers = cli("inspect",raw,932)["timing"]["markers"]
        for marker in markers:
            if marker["track"] in ("m7/op/6/end","m7/last","m19/last"):
                struct.pack_into("<i",data,marker["offset"],marker["frame"]+shift)
        raw.write_bytes(data)
    if modify:
        data = bytearray(raw.read_bytes())
        modify(data,offsets)
        raw.write_bytes(data)
    locks = [dict(track="m19/b4",start=0,end=76)]
    if eye_lock is not None:
        locks.append(dict(track="m19/b5",start=eye_lock,end=eye_lock+1,pin="absolute"))
    if locked:
        locks.append(dict(track=locked,start=20,end=21))
    scope = dict(actor=19,start=0,end=76,tracks=["m19/b0","m19/b3","m19/b5"],accessories=[8] if authorized else [],cuts=[19+shift],locks=locks)
    book = raw.with_suffix(".ydlp")
    cli("import",raw,932,save(folder/"scope.json",scope),book)
    info = cli("info",book)
    cast = [dict(id=role,actor=i,modelSha256=info["dependencies"]["actor.pmx"],gaze=f"m{i}/b5") for i,role in [(7,"river"),(19,"cloud")]]
    q = dict(scene="platform",name="case",summary="transfer",cast=cast,start=0,end=76,
             revision=info["revision"],prerollStart=0,pending=["carry"],plants=[])
    snap = cli("snapshot",book,save(folder/"shot.json",q))
    doc = save(folder/"snapshot.json",snap)
    script = folder/"give.ydl"
    script.write_text(f"""snapshot {snap['digest']}
give river 3 -0.2
receive cloud 3 0.2 -1.795
transfer 8 {20+shift}
arrive 0 {18+shift} 3
cut {19+shift}
release-op 6
meet {24+shift}
""",encoding="utf-8")
    return (book,doc,script),offsets


def ready(root=False,wrist=False,gaze=False):
    def set_keys(data,keys):
        if root:
            struct.pack_into("<f",data,keys["m19/b0",18]+32,3)
        if wrist:
            struct.pack_into("<f",data,keys["m19/b3",20]+32,-1.795)
        if gaze:
            for f in range(15,24):
                pos = keys["m19/b5",f]+44
                data[pos:pos+16] = expected[pos:pos+16]
    return set_keys


at_root,_ = scene("root",modify=ready(root=True))
root_plan = cli("handoff-preview",*at_root)
assert not any(c["track"]=="m19/b0" for c in root_plan["changes"])
ok("receiver already at arrival")

args,offsets = scene("base")
book,doc,script = args
folder = book.parent
preview = cli("handoff-preview",*args)
save(folder/"preview.json",preview)
ok("native plan")

e = preview["evidence"]
assert [r["parent"] for r in e["samples"][2:]]==[7,19,19]
for r in e["samples"][2:]:
    assert r["view"]["state"]=="available"
    for person in ("giver","receiver"):
        assert r[person]["anchorHit"]["nearSurface"] and r[person]["range"]<1e-6
assert all(r["watchDegrees"]<.00001 for r in e["samples"][:2])
assert e["walk"]["distance"]==.5
assert e["meet"]==dict(frame=24,giver=0,receiver=0)
ok("shared grip, watch then mutual gaze and cut")
for key,step in [("handoff",[0,.125,0]),("release",[.125,0,0])]:
    item = e[key]
    assert item["sameFrameAttached"]==item["released"]
    assert item["incoming"]==item["outgoing"]==step
    assert item["drift"]==item["angle"]==item["speedError"]==item["spinError"]==0
    ok(key+" same-frame attachment and velocity")

native = book.with_suffix(".pmm")
raw = native.read_bytes()
new = folder/"changed.ydlp"
assert cli("handoff-apply",*args,preview["token"],new)==preview
assert cli("info",new)["revision"]==preview["nextRevision"]
export = new.with_suffix(".pmm")
cli("export",new,export)
expected = bytearray(raw)
for track,f,x in [("m19/b0",18,3),("m19/b3",20,-1.795)]:
    struct.pack_into("<f",expected,offsets[track,f]+32,x)
struct.pack_into("<ii",expected,offsets["accessory/8",20]+17,19,3)
for f in range(15,24):
    k = offsets["m19/b5",f]+44
    x,y,z,w = struct.unpack_from("<4f",export.read_bytes(),k)
    assert x==y==0 and abs(z*z+w*w-1)<1e-6
    beat = 18 if f<=18 else 19
    t = (f-14)/4 if f<=18 else (24-f)/5
    expected_angle = math.atan2(13-(10.1+.125*(beat-20)),3)*t*t*(3-2*t)
    assert abs(2*math.atan2(z,w)-expected_angle)<1e-6
    expected[k:k+16]=struct.pack("<4f",x,y,z,w)
assert export.read_bytes()==expected and raw==native.read_bytes()
ok("byte oracle, handoff history and untouched source")

for label,triple,skip in [
    ("root",at_root,{"m19/b0"}),
    ("wrist",scene("wrist-ready",modify=ready(wrist=True))[0],{"m19/b3"}),
    ("both",scene("both",modify=ready(True,True))[0],{"m19/b0","m19/b3"}),
    ("all",scene("all",modify=ready(True,True,True))[0],{"m19/b0","m19/b3","m19/b5"})]:
    report = cli("handoff-preview",*triple)
    assert report["changes"]==[c for c in preview["changes"] if c["track"] not in skip],report["changes"]
    target = triple[0].parent/"applied.ydlp"
    assert cli("handoff-apply",*triple,report["token"],target)==report
    assert all(k["track"] not in skip for k in json.loads(target.read_bytes())["history"][-1]["edits"])
    cli("export",target,target.with_suffix(".pmm"))
    assert target.with_suffix(".pmm").read_bytes()==expected
    undo_path = target.parent/"undone.ydlp"
    cli("undo",target,report["nextRevision"],undo_path)
    assert undo_path.read_bytes()==triple[0].read_bytes()
    ok("ready "+label+" preview, history, native export and undo")

fresh = folder/"fresh.ydlp"
cli("import",export,932,folder/"scope.json",fresh)
q = json.loads((folder/"shot.json").read_bytes())
for frame in (19,20,21,24):
    q.update(start=frame,end=frame+1)
    def sample(project):
        q["revision"]=cli("info",project)["revision"]
        return cli("snapshot",project,save(folder/"readback.json",q))["snapshot"]["tail"]
    state = sample(fresh)
    assert state==sample(new)
    assert state["bindings"]["a8"]["parentModelIndex"]==(7 if frame==19 else 19)
    assert state["bindings"]["m7"]["state"]["parents"][0]["modelIndex"]==(19 if frame==19 else -1)
    assert abs(state["world"]["a8"]["position"][1]-10.1-(frame-20)*.125)<1e-6
    ok("native reimport frame "+str(frame))
undo = folder/"undo.ydlp"
cli("undo",new,preview["nextRevision"],undo)
assert undo.read_bytes()==book.read_bytes()
ok("one-step byte-exact undo")


def reject(triple,reason):
    directory = triple[0].parent
    before = {p:p.read_bytes() for p in directory.iterdir()}
    a = cli("handoff-preview",*triple,error=reason)
    b = cli("handoff-apply",*triple,"bad",directory/"blocked.ydlp",error=reason)
    assert a==b and before=={p:p.read_bytes() for p in directory.iterdir()}
    ok("reject both "+reason)
    return a


def variant(name,text):
    src = folder/(name+".ydl")
    src.write_text(text,encoding="utf-8")
    return book,doc,src


text = script.read_text(encoding="utf-8")
custom = variant("manual",text+"override-gaze 18 46.3973\n")
m = cli("handoff-preview",*custom)
assert m["token"]!=preview["token"] and m["evidence"]["samples"][0]["watchDegrees"]<.001
cli("handoff-apply",*custom,preview["token"],folder/"stale.ydlp",error="stale handoff preview")
assert not (folder/"stale.ydlp").exists()
ok("manual override rechecked, stale approval refused")
reject(variant("wrong",text+"override-gaze 18 0\n"),"gaze error")
reject(variant("double",text+"override-gaze 18 5\noverride-gaze 18 6\n"),"duplicate override")
reject(variant("foreign",text.replace("snapshot ","snapshot x")),"stale delivery")
reject((new,doc,script),"stale shot revision")
reject(variant("far",text.replace("3 0.2","3 1.2")),"unreachable grip")
reject(scene("unauthorized",authorized=False)[0],"accessory outside authorization")
reject(scene("locked","m19/b3")[0],"manual lock")
reject(scene("prop","accessory/8")[0],"accessory lock")
reject(scene("ready-lock","m19/b3",modify=ready(True,True,True))[0],"manual lock")
reject(scene("ready-prop","accessory/8",modify=ready(True,True,True))[0],"accessory lock")
reject(scene("ready-denied",modify=ready(True,True,True),authorized=False)[0],"accessory outside authorization")
loss = at_root[2].with_name("loss.ydl")
loss.write_text(at_root[2].read_text(encoding="utf-8").replace("arrive 0 18 3","arrive 0 18 3.00000000001"),encoding="utf-8")
reject((*at_root[:2],loss),"float32 loss")
blocked = reject(scene("cut",panel=True)[0],"handoff framing")
assert blocked["evidence"]["frame"]==20
assert blocked["evidence"]["points"][0]["hits"][0]["id"]=="a9"


def change(name,track,f,offset,values,reason):
    def mutate(data,keys):
        struct.pack_into("<"+"f"*len(values),data,keys[track,f]+offset,*values)
    return reject(scene(name,modify=mutate)[0],reason)["evidence"]


failure = "local compensation affects [0,20)"
assert change("wrist","m19/b3",20,36,[.5],failure)["drift"]==.5
assert change("turn","m19/b3",20,44,[0,0,math.sin(.1),math.cos(.1)],failure)["angle"]>10
assert change("op","m19/b6",20,32,[1],"OP discontinuity")["drift"]==1
assert change("speed","m7/b6",21,32,[1],"OP discontinuity")["speedError"]==.875

manual = folder/"manual.ydlp"
assert cli("handoff-apply",*custom,m["token"],manual)==m
assert cli("info",manual)["revision"]==m["nextRevision"]
ok("approved manual override reopens")

reject(variant("bad-beat",text.replace("arrive 0 18","arrive 0 17")),"arrive at transfer-2")
reject(variant("bad-cut",text.replace("cut 19","cut 20")),"cut at transfer-1")
reject(variant("outside",text+"override-gaze 20 40\n"),"override outside watch")
moved,_ = scene("later",shift=1)
later = cli("handoff-preview",*moved)
assert [c["frame"] for c in later["changes"]]==[c["frame"]+1 for c in preview["changes"]]
assert [c["after"] for c in later["changes"]]==[c["after"] for c in preview["changes"]]
assert later["evidence"]["meet"]["frame"]==25 and later["evidence"]["release"]==e["release"]
assert later["evidence"]["handoff"]==e["handoff"]
assert cli("handoff-apply",*moved,later["token"],moved[0].parent/"next.ydlp")==later
ok("whole sequence shifted by one frame")


# A shorter departure exposes the distinction between a solved double and
# its float32 PMM round trip. Build both the old and new curves from scratch.
def short(name,modify=None,lock=None):
    def prepare(data,keys):
        # Keep the actors' previously authored locator rotations intact.
        for actor,frame,degrees in [(7,17,5),(19,15,-5)]:
            k = keys[f"m{actor}/b6",frame]+44
            data[k:k+16] = z_rotation(degrees)
        if modify:
            modify(data,keys)
    triple,pos = scene(name,shift=4,modify=prepare,eye_lock=lock)
    ydl = triple[2]
    lines = ydl.read_text(encoding="utf-8").replace("meet 28","meet 26")
    ydl.write_text(lines.replace("3 -0.2","3 -0.15").replace("3 0.2","3 0.25"),encoding="utf-8")
    return triple,pos


def native_handoff(triple,name):
    plan = cli("handoff-preview",*triple)
    target = triple[0].parent/(name+".ydlp")
    assert cli("handoff-apply",*triple,plan["token"],target)==plan
    cli("export",target,target.with_suffix(".pmm"))
    original = target.with_name(name+"-undo.ydlp")
    cli("undo",target,plan["nextRevision"],original)
    assert original.read_bytes()==triple[0].read_bytes()
    return plan,json.loads(target.read_bytes())["history"][-1]["edits"],target.with_suffix(".pmm").read_bytes()


def quat(frame):
    return pos["m19/b5",frame-4]+44


def z_rotation(degrees):
    half = degrees*math.pi/360
    return struct.pack("<4f",0,0,math.sin(half),math.cos(half))


def departure(data,peak):
    for frame in (24,25):
        t = (frame-23)/3
        k = quat(frame)
        data[k:k+16] = z_rotation(peak+(0-peak)*t*t*(3-2*t))


initial,pos = short("compact")
resolved,_,canonical = native_handoff(initial,"resolved")
parent = pos["accessory/8",20]+17
legacy = bytearray(canonical)
previous = 45.237736531459554
assert legacy[quat(23):quat(23)+16]==z_rotation(previous)
departure(legacy,previous)
z,w = struct.unpack_from("<ff",canonical,quat(23)+8)
current = bytearray(legacy)
departure(current,math.atan2(z,w)*360/math.pi)
assert canonical==current and legacy[quat(24)+8]==203 and current[quat(24)+8]==204
ok("short departure uses the stored PMM angle")


def preposed(data):
    def populate(raw,keys):
        assert keys==pos
        raw[:] = data
        struct.pack_into("<i",raw,parent,7)
    return populate


for lock in (None,24,25):
    triple,_ = short("old-"+str(lock),preposed(legacy),lock)
    for manual in (False,True):
        if manual:
            script = triple[2].with_name("explicit.ydl")
            script.write_text(triple[2].read_text(encoding="utf-8")+f"override-gaze 23 {previous}\n",encoding="utf-8")
            triple = (*triple[:2],script)
        plan,edits,data = native_handoff(triple,"explicit" if manual else "auto")
        assert len(plan["changes"])==1 and plan["changes"][0]["action"]=="parent"
        assert edits==[] and data==legacy
        assert plan["evidence"]==resolved["evidence"]
        ok(f"old short ramp, lock={lock}, manual={manual}, only parent changes")


again,_ = short("canonical",preposed(canonical),24)
plan,edits,data = native_handoff(again,"again")
assert edits==[] and data==canonical and plan["evidence"]==resolved["evidence"]
ok("canonical ramp replays without gaze edits")
damaged = bytearray(legacy)
damaged[quat(24)+8] -= 1
reject(short("damaged",preposed(damaged),24)[0],"manual lock m19/b5")
override = again[2].with_name("changed.ydl")
override.write_text(again[2].read_text(encoding="utf-8")+"override-gaze 23 45.2378\n",encoding="utf-8")
reject((*again[:2],override),"manual lock m19/b5")
