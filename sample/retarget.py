"""Self-authored, detached clip and native cross-rig byte checks."""
import hashlib
import json
import math
import struct
import subprocess
import sys
from pathlib import Path
from pmm.rig import model, bitmap

if not __debug__:
    raise RuntimeError("assertions required")
dll,out = sys.argv[1],Path(sys.argv[2])
out.mkdir()
library = out/"library"
library.mkdir()


def cli(*args,error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"],(args,p.stderr)
        return json.loads(p.stderr)
    assert p.returncode==0,(args,p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def save(name,value):
    path = out/(name+".json")
    path.write_text(json.dumps(value,indent=2),encoding="utf-8")
    return path


def ok(label):
    print("PASS",label,flush=True)


tracks = ["m7/b3","m7/b2"]
def project(name,style=None,locks=(),selected=tracks):
    folder = out/name
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(model(retarget=style))
    (folder/"white.bmp").write_bytes(bitmap((255,255,255)))
    for prop in ("table","marker","grip"):
        (folder/(prop+".x")).write_text("""xof 0303txt 0032
Mesh Desk {4; -1;.5;-1;, 1;.5;-1;, 1;.5;1;, -1;.5;1;;
2; 3;0,2,1;, 3;0,3,2;; }
""",encoding="ascii")
    pmm = folder/"performance.pmm"
    cli("contact-sample",pmm)
    if style=="duplicate":
        diagnostic = cli("inspect",pmm,932,error="ambiguous PMX binding")
    else:
        timing = cli("inspect",pmm,932)["timing"]
        keys = {(t["track"],k["frame"]):k["offset"] for t in timing["tracks"] for k in t["keys"]}
    data = bytearray(pmm.read_bytes())
    if not style:
        for track,angles in zip(tracks,([0,8,14,0,-10,-6,0],[0,-4,-6,0,6,2,0])):
            for f,degrees in enumerate(angles,1):
                k = keys[track,f]
                a = math.radians(degrees)/2
                struct.pack_into("<7f",data,k+32,0,0,0,0,0,math.sin(a),math.cos(a))
    pmm.write_bytes(data)
    scope = dict(actor=7,start=13 if style else 1,end=20 if style else 8,tracks=selected,
                 locks=[dict(track="m7/b4",start=0,end=49),*locks])
    book = pmm.with_suffix(".ydlp")
    manifest = save(name+"-scope",scope)
    if style=="duplicate":
        report = cli("import",pmm,932,manifest,book,error="ambiguous PMX binding")
        assert report==diagnostic and not book.exists() and len(report["binding"]["candidates"])==2
        return
    cli("import",pmm,932,manifest,book)
    return book,keys


def motion(book,target):
    info = cli("info",book)
    joints = [dict(track=t,pmxIndex=i,axis="Z",min=-50,max=50)
              for t,i in zip(tracks,[4,3] if target else [3,2])]
    goal = dict(source=tracks[0],point=[] if target else [0,-.56,0],axis=[0,0,1],
                targetPoint=[.336 if target else 0,.5,.19],tolerance=.00005,accessory=2)
    return dict(revision=info["revision"],actor=7,start=info["scope"]["start"],end=info["scope"]["end"],
                mode="contact",goal=goal,joints=joints,iterations=16,maxError=.00005,maxStep=45,maxAcceleration=90)


source,_ = project("original")
capture = dict(origin="StudioA_take3",purpose="table-tap",localReuse=True,touch=4,motion=motion(source,False))
file = out/"tap.ydlm"
origin = cli("clip-extract",source,save("capture",capture),file)
assert origin["sample"]["range"]<.00005
clip = library/file.name
clip.write_bytes(file.read_bytes())
record = json.loads(clip.read_bytes())
assert record["source"]["origin"]==capture["origin"] and record["source"]["rights"]=="local-only/no-redistribution"
assert all(s not in clip.read_text(encoding="utf-8") for s in ("performance.pmm","actor.pmx","white.bmp","m19/","m7/b4"))
assert record["frames"]==7 and record["contactOffset"]==3
assert [p["segment"]["track"] for p in record["tracks"]]==tracks
assert cli("clip-list",library)==[dict(file=clip.name,entry=origin["entry"])]
ok("extract selected local gesture, inventory and provenance")


def placement(book):
    return {"digest":origin["entry"]["digest"],"purpose":capture["purpose"],"from":tracks,
            "modelSha256":cli("info",book)["dependencies"]["actor.pmx"],"motion":motion(book,True)}


book,keys = project("other","reverse")
options = placement(book)
request = save("placement",options)
plan = cli("clip-preview",book,clip,request)
save("preview",plan)
assert plan["touch"]==16 and plan["provisional"]["range"]>.3 and plan["after"]["range"]<.00005
assert [m["sign"] for m in plan["map"]]==[-1,-1]
assert abs(plan["map"][0]["scale"]-1.2)<1e-6 and plan["map"][1]["scale"]<1
assert plan["audit"]["unchangedGuards"]==[12.5,13,19,19.5]
assert abs(plan["correction"]["angles"][0]+30)<.0001
ok("different proportions, order and reversed Z; measured surface correction")


target = book.with_name("tap.ydlp")
assert cli("clip-apply",book,clip,request,plan["token"],target)==plan
info = cli("info",target)
assert info["revision"]==plan["nextRevision"]
assert info["clips"]==[dict(digest=options["digest"],source=record["source"])]
assert plan["audit"]["changedWorldBones"]==["m7/b2","m7/b3","m7/b4"]
native = target.with_suffix(".pmm")
cli("export",target,native)
expected = bytearray(book.with_suffix(".pmm").read_bytes())
angles = {tracks[0]:[8,14,30,-10,-6],tracks[1]:[-4,-6,0,6,2]}
assert len(plan["changes"])==9
for track,values in angles.items():
    for f,deg in enumerate(values,14):
        k = keys[track,f]+44
        x,y,z,w = struct.unpack_from("<4f",native.read_bytes(),k)
        assert x==y==0 and abs(z*z+w*w-1)<1e-6 and abs(2*math.degrees(math.atan2(z,w))-deg)<.0001
        if deg:
            expected[k:k+16] = struct.pack("<4f",x,y,z,w)
assert native.read_bytes()==expected and hashlib.sha256(expected).hexdigest().upper()==plan["pmOut"]
ok("nine native rotation keys; all other bytes including finger and camera unchanged")

fresh = target.with_name("fresh.ydlp")
cli("import",native,932,out/"other-scope.json",fresh)
probe = dict(actor=7,start=15,end=18,tracks=tracks,contact=plan["request"]["goal"],detail=True)
measured = cli("observe",fresh,save("readback",probe))
assert measured["contact"]["samples"][1]==plan["after"]
ok("native reimport and independently replayed world contact")

patch = save("manual",[dict(track=tracks[0],frame=14,action="hingeZ",values=[-7])])
token = cli("preview",target,patch)["token"]
again = target.with_name("manual.ydlp")
cli("apply",target,patch,token,again)
second = cli("info",again)
assert second["clips"]==info["clips"]
back = target.with_name("back.ydlp")
cli("undo",again,second["revision"],back)
assert back.read_bytes()==target.read_bytes()
baseline = target.with_name("undo.ydlp")
cli("undo",back,info["revision"],baseline)
assert baseline.read_bytes()==book.read_bytes()
ok("continued edit, persistent source credits, two exact undos")


def reject(label,reason,option=options,project=book,asset=clip):
    req = save(label,option)
    folder = project.parent
    before = {p:p.read_bytes() for p in folder.iterdir()}
    a = cli("clip-preview",project,asset,req,error=reason)
    b = cli("clip-apply",project,asset,req,plan["token"],folder/"refused.ydlp",error=reason)
    assert a==b and before=={p:p.read_bytes() for p in folder.iterdir()}
    ok("reject preview and apply "+label)
    return a


def altered(**changes):
    return dict(options,motion=dict(options["motion"],**changes))


def first(**changes):
    wrist,arm = options["motion"]["joints"]
    return altered(joints=[dict(wrist,**changes),arm])


reject("purpose","clip digest or purpose",dict(options,purpose="other"))
reject("digest","clip digest or purpose",dict(options,digest="bad"))
reject("revision","stale destination",project=target)
reject("model","stale destination",dict(options,modelSha256="bad"))
reject("unordered","explicit mapping",{**options,"from":tracks[::-1]})
reject("wrong","wrong PMX bone",first(pmxIndex=3))
reject("missing","missing or foreign bone",first(track="m7/b999"))
reject("limits","mapped angle outside",first(min=-10))
reject("speed","FK range or continuity",altered(maxStep=20))
reject("unreachable","target not reached",altered(goal=dict(options["motion"]["goal"],targetPoint=[10,.5,.19])))
damaged = out/"changed.ydlm"
damaged.write_bytes(clip.read_bytes().replace(b"StudioA",b"StudioB"))
reject("tampered","clip digest or purpose",asset=damaged)
for label,style,locks,selection,reason in [
    ("locked","reverse",[dict(track=tracks[0],start=16,end=17)],tracks,"manual lock"),
    ("unauthorized","reverse",[],tracks[:1],"unauthorized"),
    ("scale","zero",[],tracks,"unknown bone scale"),
    ("direction","tilted",[],tracks,"incompatible joint"),
    ("basis","axis",[],tracks,"incompatible joint")]:
    other,_ = project(label,style,locks,selection)
    refused = reject(label,reason,placement(other),other)
    if label=="basis":
        detail = refused["evidence"]
        assert detail["source"]["basis"]==[0,0,1] and detail["target"]["basis"]==[0,1,0]


project("ambiguous","duplicate")
ok("ambiguous PMX refuses import, both candidates reported")
blocked = out/"blocked.ydlm"
for label,changes,reason in [
    ("no-rights",dict(localReuse=False),"local reuse permission"),
    ("path",dict(origin="private/path"),"source labels"),
    ("miss",dict(touch=3),"source contact unverified"),
    ("old",dict(motion=dict(capture["motion"],revision="old")),"stale source")]:
    cli("clip-extract",source,save(label,dict(capture,**changes)),blocked,error=reason)
    assert not blocked.exists()
    ok("reject extraction "+label)
stale = target.with_name("stale.ydlp")
cli("clip-apply",book,clip,save("revised",altered(maxStep=46)),plan["token"],stale,error="stale retarget preview")
assert not stale.exists()
ok("changed budgets invalidate token")
