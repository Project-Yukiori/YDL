"""Synthetic point-matched, opposite wrist axes. Run after sample/solve.py."""
import hashlib
import json
import math
from pathlib import Path
import struct
import subprocess
import sys

if not __debug__:
    raise RuntimeError("assertions required")
dll, fixture, out = map(Path,sys.argv[1:])
out.mkdir()
rig = fixture/"rig"
for asset in ["actor.pmx","white.bmp","marker.x","table.x","grip.x"]:
    (out/asset).write_bytes((rig/asset).read_bytes())


def save(name,data):
    p = out/(name+".json")
    p.write_text(json.dumps(data,indent=2),encoding="utf8")
    return p


def cli(*args, error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"],(args,p.stderr)
        return json.loads(p.stderr)
    assert p.returncode==0,(args,p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def snapshot():
    return {p.relative_to(out):p.read_bytes() if p.is_file() else None for p in out.rglob("*")}


def xyz(v):
    return tuple(v[k] for k in "xyz")


raw = rig/"source.pmm"
keys = {(t["track"],k["frame"]): k["offset"] for t in cli("inspect",raw,932)["timing"]["tracks"] for k in t["keys"]}
track = "m7/b3"
policy = save("scope",dict(actor=7,start=0,end=49,tracks=["m7/b1","m7/b2",track],locks=[]))
goal = dict(source=track,point=[0,0,0],axis=[0,0,1],accessory=2,targetPoint=[0,.5,0],tolerance=.00005)
query = save("probe",dict(actor=7,tracks=[track],start=3,end=6,detail=True,contact=goal,verifyFrames=[3,4,5]))
joint = dict(track=track,pmxIndex=3,axis="Y",min=-135,max=135)
for label,angle in [("right",90),("left",-90),("side",0)]:
    data = bytearray(raw.read_bytes())
    # Both actors start at identity in this window. Place the wrist pivot
    # on the authored table top, so wrist rotation cannot affect its position.
    rad = math.radians(angle)
    struct.pack_into("<7f",data,keys[track,4]+32,0,-.56,-.19,0,math.sin(rad/2),0,math.cos(rad/2))
    source = out/(label+".pmm")
    source.write_bytes(data)
    book = out/(label+".ydlp")
    cli("import",source,932,policy,book)
    info = cli("info",book)
    request = dict(actor=7,start=3,end=6,revision=info["revision"],mode="contact",goal=goal,
                   joints=[joint],iterations=32,maxError=.00005,maxStep=110,maxAcceleration=200)
    path = save(label+"-position",request)
    prior = snapshot()
    sample = cli("observe",book,query)["contact"]["samples"][1]
    assert sample["frame"]==4 and sample["anchorHit"]["nearSurface"]
    assert sample["range"]<=request["maxError"]
    assert math.dist(xyz(sample["anchor"]),(-2.205,9.54,-.19))<1e-5
    assert math.dist(xyz(sample["axis"]),(math.sin(rad),0,math.cos(rad)))<1e-6
    refusal = cli("solve-preview",book,path,error="no FK change")
    cli("solve-apply",book,path,"none",out/"rejected.ydlp",error="no FK change")
    assert prior==snapshot()
    save(label+"-before",dict(sample=sample,refusal=refusal))
    print("PASS position only",label,"anchor",xyz(sample["anchor"]),"axis",xyz(sample["axis"]),flush=True)

data = bytearray(raw.read_bytes())
for trackId,frame in [("accessory/2",0),("accessory/8",28)]:
    flag=keys[trackId,frame]+(12 if frame==0 else 16)
    assert data[flag]==1, (trackId,flag,data[flag])
    data[flag]=0
for f in range(16,21):
    rad = math.radians(90 if f==18 else 0)
    struct.pack_into("<7f",data,keys[track,f]+32,.34,-.16,-.19,0,math.sin(rad/2),0,math.cos(rad/2))
source = out/"pair.pmm"
source.write_bytes(data)
book = out/"pair.ydlp"
cli("import",source,932,policy,book)
contact = dict(source=track,point=[0,0,0],axis=[0,0,1],targetBone="m19/b3",targetPoint=[-.34,-.16,-.19],tolerance=.00005)
query = save("pair-observe",dict(actor=7,tracks=[track],start=16,end=21,detail=True,contact=contact,verifyFrames=[17,18,19]))
samples = cli("observe",book,query)["contact"]["samples"]
assert all(s["range"]<=contact["tolerance"] and s["anchorHit"]["nearSurface"] for s in samples)
assert math.dist(xyz(samples[2]["axis"]),(1,0,0))<1e-6


def digest(p):
    return hashlib.sha256(p.read_bytes()).hexdigest().upper()


sha = digest(out/"actor.pmx")
revision = cli("info",book)["revision"]
intent = dict(revision=revision,modelSha256=sha,source=track,point=[0,0,0],axis=[0,0,1],twistAxis=[0,1,0],
              target=dict(frame="m19/b3",sha256=sha,point=contact["targetPoint"]),
              facing=dict(frame="world",point=[0,0,0],axis=[-1,0,0]),vertices=[60,64,68],
              intent="present sideways",limits=dict(position=.00005,facingDegrees=.001,
                  bendDegrees=.001,absoluteTwistDegrees=91,jointStepDegrees=91))
options = dict(revision=revision,actor=7,start=17,end=20,mode="contact",goal=contact,joints=[joint],
               iterations=32,maxError=.00005,maxStep=91,maxAcceleration=181,poseIntent=intent)
plan = save("directed",options)
before = snapshot()
preview = cli("solve-preview",book,plan)
assert before==snapshot()
save("solution",preview)
assert len(preview["changes"])==1
change = preview["changes"][0]
assert change["frame"]==18 and change["track"]==track and change["action"]=="hingeY"
assert abs(change["after"][0]+90)<.001
assert preview["audit"]["peakError"]<=.00005
assert preview["audit"]["unchangedGuards"]==[16.5,17,19,19.5]
report = preview["trials"][-1]["poseIntent"]
center = report["samples"][1]
assert center["checks"]["facing"] and center["checks"]["twist"]
assert center["anchorFraming"]["visibility"]=="not cast"
assert len(center["view"]["points"])==3
assert math.dist(xyz(center["axis"]),(-1,0,0))<1e-5
assert math.dist(xyz(center["anchor"]),xyz(samples[2]["anchor"]))<1e-5
print("PASS opposite directions at identical contact, calibrated side facing and fixed guards")


def reject(label,spec,error,project=book):
    path = save(label,spec)
    prior = snapshot()
    cli("solve-apply",project,path,preview["token"],out/"rejected.ydlp",error=error)
    assert snapshot()==prior
    print("PASS refused",label)


reject("stale",dict(options,maxAcceleration=182),"stale solve preview")
reject("unbound",dict(options,poseIntent=dict(intent,axis=None)),"calibrated axis")
reject("revision",dict(options,revision="old"),"stale solve revision")
reject("digest",dict(options,poseIntent=dict(intent,modelSha256="old")),"stale pose binding")
reject("step",dict(options,maxStep=45),"no continuous path")
reject("protected",dict(options,protect=[dict(contact,point=[.2,0,0])]),"no verified pose")
reject("vertex",dict(options,goal=dict(contact,vertex=0)),"no verified pose")
for label,adjust in [("unknown-view",dict(vertices=[],limits=dict(intent["limits"],clearRays=True))),
                     ("unknown-twist",dict(twistAxis=None)),
                     ("limited",dict(limits=dict(intent["limits"],absoluteTwistDegrees=30)))]:
    reject(label,dict(options,poseIntent=dict(intent,**adjust)),"no verified pose")
locked = out/"locked.ydlp"
lockedScope = save("locked",dict(json.loads(policy.read_bytes()),locks=[dict(track=track,start=18,end=19)]))
cli("import",source,932,lockedScope,locked)
rev = cli("info",locked)["revision"]
reject("manual-lock",dict(options,revision=rev,poseIntent=dict(intent,revision=rev)),"manual lock",locked)

after = out/"after.ydlp"
assert cli("solve-apply",book,plan,preview["token"],after)==preview
assert cli("info",after)["revision"]==preview["nextRevision"]
obs = dict(actor=7,tracks=[track],start=17,end=20,detail=True,verifyFrames=[17,18,19],
           poseIntent=dict(intent,revision=preview["nextRevision"]))
result = cli("observe",after,save("readback",obs))
assert result["poseIntent"]==report and all(v["equal"] for v in result["observation"]["verified"])
native = out/"solved.pmm"
assert cli("export",after,native)==cli("inspect",native,932)
offset = keys[track,18]+44
updated = native.read_bytes()
assert updated[:offset]==data[:offset] and updated[offset+16:]==data[offset+16:]
assert math.dist(struct.unpack_from("<4f",updated,offset),(0,-math.sqrt(.5),0,math.sqrt(.5)))<1e-6
fresh = out/"fresh.ydlp"
cli("import",native,932,policy,fresh)
again = dict(obs,poseIntent=dict(intent,revision=cli("info",fresh)["revision"]))
assert cli("observe",fresh,save("native-readback",again))["poseIntent"]==report
undo = out/"undo.ydlp"
cli("undo",after,preview["nextRevision"],undo)
assert undo.read_bytes()==book.read_bytes() and source.read_bytes()==data
print("PASS approved native rotation only, reimport, observe and exact undo")

edit = save("edit",[dict(track=track,frame=18,action="hingeY",values=change["after"])])
patch = cli("preview",book,edit)
assert patch["token"]==preview["nextRevision"]
cli("compare",book,edit,patch["token"],out/"review","17,18,19")
rows=json.loads((out/"review/compare.json").read_bytes())
assert [r["f"] for r in rows]==[17,18,19] and [r["changed"]>0 for r in rows]==[False,True,False]
print("PASS public key review matches solved revision and both neighboring images")

# Require actual surface rays, not a ray to the wrist inside the hand.
assert [p["visibility"] for p in center["view"]["points"]]==["blocked","blocked","clear"]
rays = dict(intent,limits=dict(intent["limits"],clearRays=True))
reject("real-obstruction",dict(options,poseIntent=rays),"no verified pose")
clear = save("clear",dict(options,poseIntent=dict(rays,vertices=[68])))
assert cli("solve-preview",book,clear)["trials"][-1]["poseIntent"]["samples"][1]["checks"]["clearRays"]
print("PASS selected surface rays only, real occluder and clear endpoint")

# A moving target on actor 19. Its wrist turns around Z and the other
# wrist follows the rotated rim. Use the independent 2D rotation equation.
def variant(name,blob,spec):
    src = out/(name+".pmm")
    src.write_bytes(blob)
    take = out/(name+".ydlp")
    cli("import",src,932,policy,take)
    rev = cli("info",take)["revision"]
    spec = dict(spec,revision=rev,poseIntent=dict(spec["poseIntent"],revision=rev))
    path = save(name+"-solve",spec)
    proposal = cli("solve-preview",take,path)
    assert src.read_bytes()==blob and proposal["audit"]["peakError"]<=spec["maxError"]
    save(name+"-proposal",proposal)
    return proposal


zjoint = dict(joint,axis="Z")
moving = bytearray(data)
for f,deg in [(17,10),(18,20),(19,30)]:
    a = math.radians(deg)
    struct.pack_into("<4f",moving,keys["m19/b3",f]+44,0,0,math.sin(a/2),math.cos(a/2))
    dx = .68-.34*math.cos(a)+.16*math.sin(a)
    dy = -.34*math.sin(a)-.16*math.cos(a)
    struct.pack_into("<7f",moving,keys[track,f]+32,dx,dy,-.19,0,0,0,1)
follow = dict(intent,axis=[1,0,0],twistAxis=[0,0,1],
              facing=dict(intent["target"],axis=[1,0,0]))
motion = variant("moving",moving,dict(options,start=16,end=21,joints=[zjoint],poseIntent=follow))
assert [c["frame"] for c in motion["changes"]]==[17,18,19]
assert all(abs(c["after"][0]-10*(c["frame"]-16))<.001 for c in motion["changes"])
print("PASS moving reference on partner and locally calibrated X")

# The contact point is the origin for this independent construction.
# A 90 degree wrist turn about Z at (1,-1,0) moves it to (0,-2,0).
# The elbow about X at (0,-1,1) restores the point, sending +Y to +Z.
two = bytearray(data)
struct.pack_into("<3f",two,keys["m7/b2",18]+32,.34,-2.56,.81)
struct.pack_into("<7f",two,keys[track,18]+32,1,1.4,-1,0,0,0,1)
offset = [-1,1,0]
pose = dict(intent,point=offset,axis=[1,0,0],twistAxis=[0,0,1],
            facing=dict(intent["facing"],axis=[0,0,1]))
elbow = dict(joint,track="m7/b2",pmxIndex=2,axis="X")
pair = variant("compensation",two,dict(options,joints=[zjoint,elbow],goal=dict(contact,point=offset),poseIntent=pose))
assert {c["track"] for c in pair["changes"]}=={track,"m7/b2"}
assert all(abs(c["after"][0]-90)<.001 for c in pair["changes"])
assert pair["trials"][0]["before"]>89
print("PASS two non-coaxial joints restore the same contact while changing direction")

# Regression: outside neighbor velocity makes the distal single-joint candidate violate
# entry/exit acceleration while the proximal coaxial single-joint candidate passes.
bound = bytearray(data)
for f, wrist_deg, elbow_deg in [(16, 40, -40), (17, 0, 0), (18, 0, 0), (19, 0, 0), (20, 40, -40)]:
    wr, er = math.radians(wrist_deg), math.radians(elbow_deg)
    struct.pack_into("<7f", bound, keys[track, f]+32, 0, 0, 0, 0, math.sin(wr/2), 0, math.cos(wr/2))
    struct.pack_into("<7f", bound, keys["m7/b2", f]+32, .34, -.16, -.19, 0, math.sin(er/2), 0, math.cos(er/2))
rad30 = math.radians(30)
boundary_pose = dict(intent, point=[0,0,0], axis=[0,0,1], twistAxis=None,
                     facing=dict(frame="world", point=[0,0,0], axis=[math.sin(rad30), 0, math.cos(rad30)]),
                     vertices=[], limits=dict(position=.00005, facingDegrees=.001))
elbow_y = dict(joint, track="m7/b2", pmxIndex=2, axis="Y")
smooth = variant("boundary-acc", bound, dict(options, joints=[joint, elbow_y],
                                             maxStep=35, maxAcceleration=65, poseIntent=boundary_pose))
assert len(smooth["changes"]) == 1 and smooth["changes"][0]["track"] == "m7/b2"
assert abs(smooth["changes"][0]["after"][0] - 30) < .001
assert max(m["acceleration"] for m in smooth["audit"]["motion"]) <= 65
print("PASS boundary neighbor velocities guide DP candidate selection away from distal acceleration breach")
