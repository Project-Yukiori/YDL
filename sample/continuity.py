"""End-to-end shot reports, transition checks and guarded blink editing."""
from pathlib import Path
from struct import pack_into
import copy
import json
import subprocess
import sys
from pmm.rig import model, bitmap

if not __debug__:
    raise RuntimeError("assertions required")
dll, root = sys.argv[1], Path(sys.argv[2])
root.mkdir()
rig = root/"rig"
rig.mkdir()


def files():
    return {p:p.read_bytes() for p in rig.iterdir()}


def cli(*args,error=None):
    before = files() if error else None
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"], (args,p.stderr)
        assert files()==before
        print("PASS reject",error,flush=True)
    else:
        assert p.returncode==0,(args,p.stderr)
        return json.loads(p.stdout) if p.stdout else None


def save(name,value):
    path = root/(name+".json")
    path.write_text(json.dumps(value,indent=2),encoding="utf-8")
    return path


def ok(label):
    print("PASS",label,flush=True)


(rig/"actor.pmx").write_bytes(model(continuity=True))
(rig/"white.bmp").write_bytes(bitmap((255,255,255)))
(rig/"ribbon.x").write_text("""xof 0303txt 0032
Mesh Ribbon { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,2,1;; }
""",encoding="ascii")
source = rig/"native.pmm"
cli("continuity-sample",source)
raw = source.read_bytes()
tracks = cli("inspect",source,932)["timing"]["tracks"]
offsets = {(t["track"],k["frame"]):k["offset"] for t in tracks for k in t["keys"]}
scope = save("scope",dict(actor=7,actors=[7,19],start=0,end=261,tracks=["camera","m19/f1","m7/b1","m7/b4","m7/b6","m7/f0","m7/f1"],
    locks=[dict(track="m7/b4",start=0,end=261),dict(track="m7/f1",start=52,end=53)],cuts=[19]))


def project(src):
    book = src.with_suffix(".ydlp")
    cli("import",src,932,scope,book)
    return book


book = project(source)
info = cli("info",book)
sha = info["dependencies"]["actor.pmx"]
cast = [dict(id="river" if i==7 else "cloud",actor=i,modelSha256=sha,center=f"m{i}/b0",gaze=f"m{i}/b5",
             blinkTrack=f"m{i}/f1",eyeTracks=[f"m{i}/f{j}" for j in (1,2,3)]) for i in (7,19)]
cast[0]["contacts"]=[dict(source="m7/b7",point=[0,0,0],axis=[0,0,1],targetPoint=[0,0,0],accessory=2,tolerance=.001)]


def query(name,start,end,**kw):
    data = dict(revision=info["revision"],scene="train",name=name,summary="look up",start=start,end=end,
                prerollStart=max(0,start-4),cast=cast,pending=["release ribbon"],plants=[])
    return dict(data,**kw)


def snapshot(name,q,project=book):
    before = files()
    data = cli("snapshot",project,save(name+"-request",q))
    assert before==files()
    save(name,data)
    body = data["snapshot"]
    for key in ("head","tail"):
        r = body["replay"][key]
        assert r["directMatches"] and r["prerollMatches"] and r["fromZero"]==r["direct"]==r["preroll"]
    return data


whole = snapshot("whole",query("whole",0,261,plants=[dict(track="m7/b6",start=100,end=241,tolerance=0)]))
body = whole["snapshot"]
assert not body["evidence"]["recoverableCheckpoint"] and body["replay"]["physicsPreroll"] is None
assert body["entryStep"]["m7/b7"]["velocity"]==[0,0,.25]
assert body["entryStep"]["a2"]["velocity"]==[0,0,.25]
assert body["entryStep"]["m7/b8"]["velocity"]==[0,0,0]
assert body["tail"]["proxies"]["river"]["contacts"][0]["range"]==0
assert body["tail"]["proxies"]["river"]["contacts"][0]["anchorHit"]["nearSurface"]
assert body["tail"]["frame"]==260 and body["tail"]["world"]["m7/b6"]["position"][1]==1
assert body["holds"][0]["firstDrift"] is None and body["holds"][0]["peak"]==0
ok("0 to 1, tail, prop contact, direct, preroll, hold 100 through 240 then lift")

drift = bytearray(raw)
pack_into("<i",drift,offsets["m7/b6",240]+4,200)
bad = rig/"early.pmm"
bad.write_bytes(drift)
early = project(bad)
moved = snapshot("early",dict(body["request"],revision=cli("info",early)["revision"]),early)
hold = moved["snapshot"]["holds"][0]
assert hold["firstDrift"]==201 and hold["peakFrame"]==240 and abs(hold["peak"]-2/3)<1e-6
ok("missing 240 guard causes early drift at 201")

left = snapshot("left",query("A",0,33))
right = snapshot("right",query("B",33,61))
tail = left["snapshot"]["tail"]
assert tail["bindings"]["m7"]["state"]["parents"]==[dict(modelIndex=19,boneIndex=3)]
assert tail["expressions"]["m7/f2"]==dict(weight=1,previous=28,next=36,holdFrom=28,holdThrough=36)
assert tail["proxies"]["cloud"]["gaze"]==[0,0,1]
assert len(tail["world"])==20 and tail["bindings"]["a2"]["parentBoneIndex"]==7
assert left["snapshot"]["scope"]["locks"]==info["scope"]["locks"]
ok("stable dual cast, OP target, blink holds, world and gaze")


def seam(a,b,mode="continue"):
    return dict({"from":a["digest"]},to=b["digest"],mode=mode,reason="turn away" if mode=="jump" else "",
                position=0,angle=0,velocity=0,spin=0,weight=0)


def join(name,a,b,rule,error=None):
    result = cli("continuity",book,root/(a+".json"),book,root/(b+".json"),save(name+"-seam",rule),error=error)
    if not error:
        save(name+"-comparison",result)
        return result


ordinary = join("ordinary","left","right",seam(left,right))
jump = join("jump","left","right",seam(left,right,"jump"))
assert ordinary["result"]=="review" and jump["result"]=="intentional jump"
assert ordinary["violations"]==jump["violations"] and "m7/f0" in ordinary["violations"]
assert ordinary["previous"]["pending"]==["release ribbon"]
ok("jump records reason and retains measured discontinuities")

loop = join("loop","whole","whole",seam(whole,whole,"loop"))
assert loop["result"]=="review" and {"m7/b7","a2","camera"}<=set(loop["violations"])
assert next(c for c in loop["changes"] if c["track"]=="m7/b7")["position"]==.25
ok("hair and prop loop seam measured")

still = snapshot("still",query("steady",110,121,plants=[dict(track="m7/b6",start=110,end=121,tolerance=0)]))
assert still["snapshot"]["tail"]["proxies"]["river"]["supports"]==["m7/b6"]
assert join("steady","still","still",seam(still,still,"loop"))["result"]=="within budgets"
single = snapshot("single",query("single",120,121))
assert join("single","single","single",seam(single,single,"loop"))["result"]=="unknown"
ok("held pose matches and missing velocity stays unknown")

join("wrong","left","right",seam(right,left),"stale seam")
join("silent","left","right",dict(seam(left,right,"jump"),reason=""),"intent")
swap = [dict(c,id=cast[1-i]["id"]) for i,c in enumerate(cast)]
mistaken = snapshot("swap",query("B",33,61,cast=swap))
join("swap","left","swap",seam(left,mistaken),"identity mismatch")
cli("snapshot",book,save("changed",query("bad",0,3,cast=[dict(cast[0],modelSha256="bad"),cast[1]])),error="stale role model")
cli("snapshot",book,save("duplicate",query("bad",0,3,cast=[cast[0],cast[0]])),error="duplicate cast")
cli("snapshot",book,save("invalid",query("bad",0,3,prerollStart=4)),error="invalid shot window")
fake = copy.deepcopy(left)
fake["snapshot"]["tail"]["world"]["m7/b0"]["position"][0]+=1
save("fake",fake)
join("fake","fake","right",seam(left,right),"modified snapshot")

edit = snapshot("edit",query("edit",0,61))
patch = dict(snapshot=edit["digest"],edits=[dict(track="m7/f0",frame=34,action="weight",values=[.5])],
             blinks=[dict(track="m7/f1",frame=12)])
intent = save("patch",patch)
preview = cli("shot-preview",book,root/"edit.json",intent)
dest = rig/"revised.ydlp"
result = cli("shot-apply",book,root/"edit.json",intent,preview["token"],dest)
assert result==preview and result["result"]["snapshot"]["scope"]==info["scope"]
assert result["result"]==snapshot("edited",dict(edit["snapshot"]["request"],revision=result["revision"]),dest)
assert snapshot("unrelated",dict(still["snapshot"]["request"],revision=result["revision"]),dest)["snapshot"]["tail"]==still["snapshot"]["tail"]
copy_out = rig/"new.pmm"
cli("export",dest,copy_out)
expected = bytearray(raw)
for track,f,weight in [("m7/f1",12,1),("m7/f0",34,.5)]:
    pack_into("<f",expected,offsets[track,f]+16,weight)
assert copy_out.read_bytes()==expected and source.read_bytes()==raw
restored = rig/"restored.ydlp"
cli("undo",dest,result["revision"],restored)
assert restored.read_bytes()==book.read_bytes()
ok("local blink and smile, reopen, later shot, exact export and undo")
cli("shot-apply",book,root/"edit.json",intent,"bad",rig/"stale.ydlp",error="stale shot preview")
cli("shot-preview",dest,root/"edit.json",intent,error="stale shot revision")


def refuse(label,reason,proposal,which="edit"):
    request = save("bad-"+label,proposal)
    snapshot_path = root/(which+".json")
    cli("shot-preview",book,snapshot_path,request,error=reason)
    cli("shot-apply",book,snapshot_path,request,"bad",rig/"blocked.ydlp",error=reason)


for f,reason in [(22,"eye conflict m7/f1"),(32,"eye conflict m7/f2"),(42,"eye conflict m7/f3"),(52,"manual lock")]:
    refuse(str(f),reason,dict(patch,blinks=[dict(track="m7/f1",frame=f)]))
refuse("double","overlapping blinks",dict(patch,blinks=patch["blinks"]*2))
refuse("out","interpolation outside",dict(patch,snapshot=left["digest"]),"left")
refuse("stale","stale shot patch",dict(patch,snapshot="prior"))
refuse("finger","manual lock",dict(patch,edits=[dict(track="m7/b4",frame=32,action="turnZ",values=[15])]))
refuse("cut","hard cut guard",dict(patch,edits=[dict(track="camera",frame=19,action="distance",values=[-12])]))
refuse("foot","plant regression",dict(patch,snapshot=whole["digest"],edits=[
    dict(track="m7/b6",frame=240,action="x",values=[.125])]),"whole")


refuse("speed","shot boundary velocity changed",dict(patch,edits=[
    dict(track="m7/b1",frame=20,action="turnZ",values=[10])]))
refuse("other-eye","undeclared blink",dict(patch,blinks=[dict(track="m7/f2",frame=28)]))
refuse("second-eye","use blink",dict(patch,edits=[dict(track="m19/f1",frame=12,action="weight",values=[1])]))
refuse("manual-eye","use blink",dict(patch,edits=[dict(track="m7/f1",frame=12,action="weight",values=[1])]))
refuse("transition","eye conflict m7/f1",dict(patch,blinks=[dict(track="m7/f1",frame=20)]))

# A shot can continue in a different revision. Recompute the right side there.
newshot = snapshot("newshot",dict(right["snapshot"]["request"],revision=result["revision"]),dest)
joined = cli("continuity",book,root/"left.json",dest,root/"newshot.json",save("next-seam",seam(left,newshot)))
assert joined["expressions"]!=ordinary["expressions"]
assert source.read_bytes()==raw
ok("independent revisions and unchanged source")
