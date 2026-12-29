import hashlib
import json
import math
from pathlib import Path
import struct
import subprocess
import sys
from rig import model,bitmap

if not __debug__:
    raise RuntimeError("assertions required")
here=Path(__file__).resolve().parent
out=Path(sys.argv[2])
out.mkdir()


def cli(*args,error=None):
    proc=subprocess.run(["dotnet",sys.argv[1],*map(str,args)],capture_output=True)
    if error:
        assert proc.returncode==1 and error in json.loads(proc.stderr)["error"],(args,proc)
        return json.loads(proc.stderr)["error"]
    if proc.returncode:
        raise ValueError(proc.stderr.decode())
    return json.loads(proc.stdout) if proc.stdout else None


def save(name,obj):
    path=out/(name+".json")
    path.write_text(json.dumps(obj,ensure_ascii=False,indent=2),encoding="utf-8")
    return path


def read(path):
    return json.loads(path.read_bytes())


def patch_oracle(src):
    expected=bytearray(src)
    for key,frame,deg in [(12,30,-11),(14,40,-13)]:
        anchor=struct.pack("<4i",key,frame,key-1,key+1)
        assert src.count(anchor)==2
        start=src.index(anchor)
        angle=math.radians(deg)/2
        struct.pack_into("<4f",expected,start+44,0,0,math.sin(angle),math.cos(angle))
    for key,frame in [(51,24),(52,34),(53,44)]:
        anchor=struct.pack("<4i",key,frame,key-1,key+1)
        assert src.count(anchor)==2
        struct.pack_into("<i",expected,src.index(anchor)+4,frame+15)
    camera=src.index(struct.pack("<4if",8,52,5,14,-17))
    struct.pack_into("<f",expected,camera+16,-16)
    return expected


def metrics(data):
    deltas=[b-a for a,b in zip(data,data[1:])]
    return dict(directionChanges=sum(a*b<0 for a,b in zip(deltas,deltas[1:])),
                travelDeg=sum(map(abs,deltas)),
                peakSecondDifferenceDegPerFrame2=max(abs(b-a) for a,b in zip(deltas,deltas[1:])))


template=out/"twins.pmm"
book=out/"take.ydlp"
proposal=out/"proposal.json"
new=out/"directed.ydlp"
export=out/"directed.pmm"
images=out/"frames"
scope=here/"scope.json"
(out/"actor.pmx").write_bytes(model())
(out/"white.bmp").write_bytes(bitmap((255,255,255)))
(out/"marker.x").write_text("xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n",encoding="ascii")
cli("sample",template)
original=template.read_bytes()
inventory=cli("import",template,932,scope,book)
save("inventory",inventory)
assert inventory==cli("inspect",template,932)
assert inventory["version"]==2 and inventory["ansiCodePage"]==932
assert inventory["unknownTail"]==4 and inventory["accessories"]==1
assert all(m["physicsOff"]==5 and m["ikKeys"]==1 for m in inventory["actors"])
assert set(inventory["dependencies"])=={"actor.pmx","white.bmp","marker.x"}
diagnosis=cli("diagnose",book)
assert diagnosis["info"]==inventory
save("diagnosis",diagnosis)
assert [(m["index"],m["name"]) for m in inventory["actors"]]==[(7,"Twin"),(19,"Twin")]
report=cli("advise",book,here/"intent.json",proposal)
save("advice",report)
assert read(proposal)==report["proposal"]
assert [(e["frame"],e["values"]) for e in report["proposal"]]==[
    (30,[-11]),(40,[-13]),(24,[39]),(34,[49]),(44,[59]),(52,[-16])]
flags={row["frame"]:row["reason"] for row in report["observations"]}
assert flags[54]==flags[58]=="hold" and flags[59]=="one-frame accent"
preview=cli("preview",book,proposal)
save("preview",preview)
token=preview["token"]
assert [c["impact"] for c in preview["changes"]]==[[26,35],[36,45],[21,49],[25,59],[35,70],[21,75]]
expected=patch_oracle(original)
assert hashlib.sha256(expected).hexdigest().upper()==preview["pmOut"]
print("advice, impact and byte oracle PASS",flush=True)

blocked=out/"rejected.ydlp"
errors={}
for name,change,reason in [
    ("nonselected",dict(track="m19/b1",frame=30,action="turnZ",values=[-20]),"outside selection"),
    ("finger",dict(track="m7/b4",frame=32,action="turnZ",values=[-20]),"outside selection"),
    ("accent",dict(track="m7/b1",frame=59,action="turnZ",values=[-20]),"manual lock"),
    ("hold",dict(track="m7/b1",frame=54,action="turnZ",values=[-19]),"manual lock"),
    ("cut",dict(track="camera",frame=20,action="distance",values=[-21]),"interpolation outside selection"),
    ("collision",dict(track="m7/f0",frame=24,action="move",values=[34]),"duplicate key")]:
    invalid=save(name,[report["proposal"][0],change])
    errors[name]=cli("apply",book,invalid,token,blocked,error=reason)
    assert not blocked.exists()
for name,track,start in [("fingerLock","m7/b4",32),("interpolationLock","m7/b1",27),("cutLock","camera",20)]:
    policy=read(scope)
    policy["start"]=0
    if name=="fingerLock":
        policy["tracks"].append(track)
    if name=="interpolationLock":
        policy["locks"].append(dict(track=track,start=start,end=start+1))
    other=out/(name+".ydlp")
    cli("import",template,932,save(name,policy),other)
    path=out/"finger.json" if name=="fingerLock" else out/"cut.json" if name=="cutLock" else proposal
    errors[name]=cli("apply",other,path,token,blocked,error="manual lock")
    assert not blocked.exists()
errors["stale"]=cli("apply",book,proposal,"wrong",blocked,error="stale preview")
assert not blocked.exists() and template.read_bytes()==original
v1=out/"old.pmm"
v1.write_bytes(original.replace(b"maker 0002",b"maker 0001",1))
errors["version"]=cli("import",v1,932,scope,blocked,error="requires PMM 0002")
policy=read(scope)
policy["actor"]=9
errors["actor"]=cli("import",template,932,save("wrong",policy),blocked,error="unknown actor")
for asset in inventory["dependencies"]:
    path=out/asset
    stash=path.with_suffix(".saved")
    path.rename(stash)
    try:
        errors[asset]=cli("import",template,932,scope,blocked,error="missing dependency "+asset)
    finally:
        stash.rename(path)
tex=out/"white.bmp"
backup=tex.read_bytes()
try:
    tex.write_bytes(bitmap((0,255,255)))
    errors["asset"]=cli("apply",book,proposal,token,blocked,error="changed dependency")
finally:
    tex.write_bytes(backup)
try:
    template.write_bytes(original[:-1]+b"?")
    errors["source"]=cli("apply",book,proposal,token,blocked,error="changed template")
finally:
    template.write_bytes(original)
errors["overwrite"]=cli("export",book,template,error="destination exists")
errors["empty"]=cli("undo",book,preview["revision"],blocked,error="undo mismatch")
alternative=read(proposal)
alternative[0]["values"]=[-10]
errors["updated"]=cli("apply",book,save("different",alternative),token,blocked,error="stale preview")
assert not blocked.exists() and template.read_bytes()==original
# PMM stores distances as float32. Advice must also survive its own JSON round trip.
fractional=out/"fractional.pmm"
fractional_book=out/"fractional.ydlp"
fractional_plan=out/"fractional.json"
fractional_new=out/"fractional-new.ydlp"
offset=original.index(struct.pack("<4if",8,52,5,14,-17))+16
source=bytearray(original)
struct.pack_into("<f",source,offset,-17.1)
fractional.write_bytes(source)
cli("import",fractional,932,scope,fractional_book)
suggestion=cli("advise",fractional_book,here/"intent.json",fractional_plan)
assert suggestion["proposal"]==read(fractional_plan)
assert suggestion["proposal"][-1]==dict(track="camera",frame=52,action="distance",values=[-16.1])
fractional_preview=cli("preview",fractional_book,fractional_plan)
cli("apply",fractional_book,fractional_plan,fractional_preview["token"],fractional_new)
cli("export",fractional_new,out/"fractional-new.pmm")
fractional_expected=patch_oracle(original)
struct.pack_into("<f",fractional_expected,offset,-16.1)
assert (out/"fractional-new.pmm").read_bytes()==fractional_expected
assert fractional.read_bytes()==source
print("fractional camera advice and export PASS",flush=True)

lossy=[dict(track="camera",frame=52,action="distance",values=[-16.100000381469727])]
errors["lossy"]=cli("preview",fractional_book,save("lossy",lossy),error="float32 loss")
overflow=dict(read(here/"intent.json"),distanceDelta=1e100)
overflow_plan=out/"overflow-plan.json"
errors["overflow"]=cli("advise",fractional_book,save("overflow",overflow),overflow_plan,error="float32 loss")
assert not overflow_plan.exists()
print(len(errors),"negative cases PASS",flush=True)
assert cli("compare",book,proposal,token,images,",".join(map(str,range(76))))==preview
rows=read(images/"compare.json")
assert len(rows)==76 and [r["f"] for r in rows if not r["changed"]]==[*range(21),75]
assert all(r["a"]==r["b"] for r in rows[:21]) and (rows[19]["a"],rows[20]["a"])==(-26,-18)
assert (rows[52]["a"],rows[52]["b"])==(-17,-16)
def weights(actor,side):
    return [next(m for m in r["morphs"] if m["actor"]==actor)[side]["0"] for r in rows]
aa=weights(7,"left")
ab=weights(7,"right")
assert aa.index(max(aa))==34 and ab.index(max(ab))==49
assert aa[:-15]==ab[15:] and not any(ab[:15])
assert weights(19,"left")==weights(19,"right")
assert len(list(images.glob("*.png")))==152
world=read(images/"world.json")
assert all(r["equal"] for r in world if r["track"].startswith("m19/") or r["f"]<21 or r["f"]>=75)
def track(id):
    return [r for r in world if r["track"]==id]
arm=track("m7/b1")
wrist=track("m7/b3")
finger=track("m7/b4")
assert len(arm)==len(wrist)==len(finger)==76
before=metrics([r["zA"] for r in arm[20:51]])
after=metrics([r["zB"] for r in arm[20:51]])
assert before["directionChanges"]==4 and after["directionChanges"]==0
assert after["peakSecondDifferenceDegPerFrame2"]<before["peakSecondDifferenceDegPerFrame2"]
assert all(r["equal"] for r in arm[50:])
assert abs(arm[58]["zA"]-arm[59]["zA"])>15
assert max(r["zA"] for r in arm[50:59])==min(r["zA"] for r in arm[50:59])
relative=[(k["zA"]-w["zA"],k["zB"]-w["zB"]) for k,w in zip(finger,wrist)]
max_error=max(abs(a-b) for a,b in relative)
assert max_error<.0001 and max(a for a,b in relative)-min(a for a,b in relative)>35
world_shift=max(math.dist(k["positionA"],k["positionB"]) for k in finger)
assert world_shift>0
print("76 frame pairs and local/world checks PASS",flush=True)

assert cli("apply",book,proposal,token,new)==preview
cli("export",new,export)
assert expected==export.read_bytes()
assert len(original)==len(expected) and sum(a!=b for a,b in zip(original,expected))==18
assert cli("diagnose",new)["revision"]==token
cli("import",export,932,scope,out/"again.ydlp")
cli("export",out/"again.ydlp",out/"again.pmm")
assert expected==(out/"again.pmm").read_bytes()
step=save("step",[dict(track="m7/f0",frame=49,action="weight",values=[.75])])
second=cli("preview",new,step)
fine=out/"fine.ydlp"
cli("apply",new,step,second["token"],fine)
cli("export",fine,out/"fine.pmm")
adjusted=bytearray(expected)
struct.pack_into("<f",adjusted,adjusted.index(struct.pack("<4i",52,49,51,53))+16,.75)
assert adjusted==(out/"fine.pmm").read_bytes()
cli("undo",fine,second["token"],out/"back1.ydlp")
assert new.read_bytes()==(out/"back1.ydlp").read_bytes()
cli("undo",out/"back1.ydlp",token,out/"back0.ydlp")
assert book.read_bytes()==(out/"back0.ydlp").read_bytes()
cli("export",out/"back0.ydlp",out/"undo.pmm")
assert (out/"undo.pmm").read_bytes()==template.read_bytes()==original
save("result",dict(before=before,after=after,peakFingerWorldShift=world_shift,
     maxLocalFingerErrorDegrees=max_error,errors=errors,pairs=len(rows),
     changedBytes=[i for i,(a,b) in enumerate(zip(original,expected)) if a!=b]))
print("export, reimport, second edit and two undos PASS")
