"""Read PMM 0002 sections independently of the editor's reordering map."""
import json
import math
import struct
import subprocess
import sys
import wave
from pathlib import Path
from pmm.rig import bitmap,model

if not __debug__:
    raise RuntimeError("assertions required")
dll,out = sys.argv[1],Path(sys.argv[2])
out.mkdir()
blocked = out/"blocked.ydlp"


def cli(*args,error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"],(args,p.stderr[:500],p.stdout[:300])
        assert not blocked.exists()
        return json.loads(p.stderr)
    assert p.returncode==0,(args,p.stderr[:500])
    return json.loads(p.stdout) if p.stdout else None


def save(name,data):
    path = out/(name+".json")
    path.write_text(json.dumps(data,indent=2),encoding="utf-8")
    return path


def ok(name):
    print("PASS",name,flush=True)


def track(inventory,name):
    return next(t["keys"] for t in inventory["tracks"] if t["track"]==name)


def before(data,start,size,number):
    count = start+(size-4)*number
    total = struct.unpack_from("<i",data,count)[0]
    return count+4,total


def partition(data,start,size,number):
    extra,count = before(data,start,size,number)
    records = {}
    for i in range(number):
        pos = start+i*(size-4)
        records[i]=struct.pack("<i",i)+data[pos:pos+size-4]
    for i in range(count):
        pos = extra+i*size
        address = struct.unpack_from("<i",data,pos)[0]
        assert address not in records and address>=number
        records[address]=data[pos:pos+size]
    reached = set()
    for i in range(number):
        address,prev,time = i,0,-1
        while True:
            assert address not in reached
            reached.add(address)
            frame,link,nxt = struct.unpack_from("<iii",records[address],4)
            assert link==prev and time<frame and (frame==0)==(address==i)
            if not nxt:
                break
            prev,address,time = address,nxt,frame
    assert reached==set(records)
    return records,extra+count*size


def sections(data):
    bones,morph_start = partition(data,start,62,7)
    morphs,end = partition(data,morph_start,21,2)
    return bones,morphs,data[end:]


def check(data,report):
    assert data[:start-4]==original[:start-4] and data.endswith(b"YDL!")
    assert struct.unpack_from("<i",data,start-4)[0]==report["newModelEnd"]
    new_b,new_f,rest = sections(data)
    assert rest==tail  # state keys, OP and IK, other actor, camera, accessories, settings and tail
    for name,old,new in [("bone",bones,new_b),("morph",faces,new_f)]:
        changes = next((p for p in report["partitions"] if p["partition"]==name),None)
        if changes is None:
            assert list(old.items())==list(new.items())
            continue
        assert changes["oldCount"]==len(old) and changes["newCount"]==len(new)
        assert [k for k in old if k in new]==[k for k in new if k in old]
        for mapping in changes["mapping"]:
            obj = mapping["objectIndex"]
            for key,rows in [("from",old),("to",new)]:
                assert mapping[key]==(list(rows).index(obj) if obj in rows else None)
        for k in old.keys() & new.keys():
            assert old[k][:8]==new[k][:8] and old[k][16:]==new[k][16:]
        assert all(k>max(old) for k in new.keys()-old.keys())


(out/"actor.pmx").write_bytes(model(timing=True))
(out/"white.bmp").write_bytes(bitmap((255,255,255)))
(out/"marker.x").write_text("xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n",encoding="ascii")
with wave.open(str(out/"cues.wav"),"wb") as audio:
    audio.setparams((1,1,3000,0,"NONE","not compressed"))
    audio.writeframes(bytes([128])*100)
seed = out/"seed.pmm"
cli("timing-sample",seed)
inventory = cli("inspect",seed,932)["timing"]
start = track(inventory,"m7/b0")[0]["offset"]
data = bytearray(seed.read_bytes())
offsets = {(t["track"],k["frame"]):k["offset"] for t in inventory["tracks"] for k in t["keys"]}
# Split the lead's six extra bones into two physically interleaved, reverse-indexed lanes.
struct.pack_into("<i",data,offsets["m7/b4",0]+8,80)
extra,count = before(data,start,62,7)
assert count==6
for i,(obj,f,prev,nxt) in enumerate([(82,130,80,0),(14,160,12,16),(10,80,1,12),
                                      (80,90,4,82),(16,600,14,0),(12,120,10,14)]):
    pos = extra+62*i
    struct.pack_into("<iiii",data,pos,obj,f,prev,nxt)
    if f==120:
        data[pos+16:pos+20]=bytes([18,5,42,121])
        data[pos+28:pos+32]=bytes([60,2,105,125])
    a = math.radians(48 if f==120 else -12)/2
    struct.pack_into("<7fBB",data,pos+32,(f%70)/20,0,0,0,0,math.sin(a),math.cos(a),int(obj>70),0)
for actor in (7,19):
    for k,f in zip(track(inventory,f"m{actor}/f0")[1:],[120,180,360,440,500],strict=True):
        pos=k["offset"]
        struct.pack_into("<i",data,pos+4,f)
        struct.pack_into("<f",data,pos+16,1 if f==120 else .5 if f==440 else 0)
morphs,count = before(data,extra+6*62,21,2)
assert count==8
rows=[data[morphs+i*21:morphs+(i+1)*21] for i in range(count)]
data[morphs:morphs+count*21]=b"".join(rows[i] for i in [6,3,2,7,0,4,5,1])
raw = out/"sparse.pmm"
raw.write_bytes(data)
original=bytes(data)
bones,faces,tail = sections(original)
scope=dict(actor=7,start=0,end=601,tracks=["m7/f0","m7/f1","m7/b1","m7/b3","m7/b4","m7/b6"],
           locks=[dict(track="m7/b4",start=0,end=601)],cuts=[449])
book = out/"original.ydlp"
cli("import",raw,932,save("scope",scope),book)
initial=book.read_bytes()


def request(project,ops):
    info=cli("feedback","summary",project)["data"]
    return {k:info[k] for k in ("actor","modelSha256","revision")} | dict(sampleBudget=4000,operations=ops)


def apply(project,plan,name,verify=True):
    path=save(name,plan)
    preview=cli("splice-preview",project,path)
    save(name+"-report",preview)
    target=out/(name+".ydlp")
    assert cli("splice-apply",project,path,preview["token"],target)==preview
    assert cli("info",target)["revision"]==preview["token"]
    native=out/(name+".pmm")
    cli("export",target,native)
    detail=cli("inspect",native,932)
    assert detail["sha256"]==preview["pmOut"]
    if verify:
        check(native.read_bytes(),preview["report"])
    return target,preview,detail["timing"]


smile=dict(track="m7/f0",action="insert",frame=112,value=0)
arm=dict(track="m7/b1",action="insert",frame=100,value=18)
plan=request(book,[smile,arm])
# These initial previous words are valid ids, but never edges in the forward traversal.
def root_case(name,roots):
    source=out/(name+"-source.pmm")
    image=bytearray(original)
    for lane,value in roots.items():
        struct.pack_into("<i",image,track(inventory,lane)[0]["offset"]+4,value)
    source.write_bytes(image)
    project=out/(name+"-source.ydlp")
    details=cli("import",source,932,out/"scope.json",project)["timing"]
    assert all(track(details,lane)[0]["previousIndex"]==value for lane,value in roots.items())
    return project,source


def check_roots(name,roots):
    project,source=root_case(name,roots)
    updated,result,actual=apply(project,request(project,[smile,arm]),name,False)
    data=(out/(name+".pmm")).read_bytes()
    for lane in roots:
        old=track(inventory,lane)[0]["offset"]
        new=track(actual,lane)[0]["offset"]
        assert data[new+4:new+8]==source.read_bytes()[old+4:old+8]
    for lane in ("m7/f0","m7/b1"):
        keys=track(actual,lane)
        assert all(a["nextIndex"]==b["objectIndex"] and b["previousIndex"]==a["objectIndex"]
                   for a,b in zip(keys,keys[1:]))
        assert keys[-1]["nextIndex"]==0
    restored=out/(name+"-undo.ydlp")
    cli("undo",updated,result["token"],restored)
    assert restored.read_bytes()==project.read_bytes()
    ok(name+" preserved initial previous words with strict additional links and undo")


check_roots("other-roots",{"m19/b1":1,"camera":2})
check_roots("edited-roots",{"m7/b1":1,"m7/b4":82,"m7/f0":50,"m7/f1":1})
first,review,after=apply(book,plan,"hold")
assert track(after,"m7/f0")[1]["frame"]==112 and track(after,"m7/b1")[2]["frame"]==100
assert next(i for i in review["report"]["impacts"] if i["track"]=="m7/f0")["before"]["weight"]>.9
assert all(bones[k]==sections((out/"hold.pmm").read_bytes())[0][k] for k in [4,80,82])
ok("mixed insert with interleaved sparse ids, preserved fingers, state, second model and all later bytes")


def observe(project,name):
    args=dict(actor=7,start=78,end=164,tracks=["m7/f0","m7/b1"],detail=True)
    return cli("observe",project,save(name+"-observe",args))["traces"]


def at(trace,f):
    return next(k["pose"] for k in trace["samples"] if k["frame"]==f)


old=observe(book,"before")
new=observe(first,"after")
assert at(old[0],112)["weight"]>.9
assert [at(new[0],f)["weight"] for f in [111,112,113,120]]==[0,0,.125,1]
assert all(at(old[0],f)==at(new[0],f) for f in range(120,164))
assert all(at(old[1],f)==at(new[1],f) for f in [78,79,80,120,121,162,163])
ok("engine samples delayed smile 112/113/120 against intentional fade and outside bone poses")

grid=dict(track="m7/b1",action="resample",frame=80,end=120,step=4,
          limit=dict(degrees=10,position=1,weight=0))
dense,resampled,tracks=apply(book,request(book,[grid]),"grid")
assert [k["frame"] for k in track(tracks,"m7/b1") if 80<=k["frame"]<=120]==list(range(80,121,4))
peak=resampled["report"]["impacts"][0]["measure"]["peak"]
assert 0<peak["degrees"]<10 and 0<peak["position"]<1
ok("nonlinear local arm curve sampled every four frames with explicit deviation budget")


def read(project):
    return json.loads(project.read_bytes())


def reject(name,project,proposal,error):
    path=save("reject-"+name,proposal)
    old=project.read_bytes()
    a=cli("splice-preview",project,path,error=error)
    assert cli("splice-apply",project,path,review["token"],blocked,error=error)==a
    assert project.read_bytes()==old and raw.read_bytes()==original
    ok("reject "+name+" before save")
    return a


def branch(name,selection=scope,template=raw):
    project=out/(name+".ydlp")
    cli("import",template,932,save(name+"-scope",selection),project)
    return project


# Replace a non-grid interior key as well as adding exact samples on a second lane.
morph=dict(track="m7/f0",action="resample",frame=120,end=360,step=40,
           limit=dict(degrees=0,position=0,weight=.25))
other=dict(track="m7/f1",action="insert",frame=441)
combo,changed,inventory2=apply(book,request(book,[morph,other]),"faces")
assert [k["frame"] for k in track(inventory2,"m7/f0")]==[0,120,160,200,240,280,320,360,440,500]
assert track(inventory2,"m7/f1")[2]["state"]["weight"]==.5
assert .16<changed["report"]["impacts"][0]["measure"]["peak"]["weight"]<.17
ok("two interleaved face lanes, off-grid removal and original interpolation")

drop=[dict(track="m7/b1",action="delete",frame=600),dict(track="m7/f0",action="delete",frame=500)]
ended,trimmed,inventory3=apply(book,request(book,drop),"last")
assert trimmed["report"]["newModelEnd"]==456 and trimmed["report"]["last"]==600
assert next(m["frame"] for m in inventory3["markers"] if m["track"]=="m7/last")==456
assert track(inventory3,"m7/b1")[-1]["frame"]==160 and track(inventory3,"m7/f0")[-1]["frame"]==440
assert all(i["tail"] for i in trimmed["report"]["impacts"])
hold=trimmed["report"]["impacts"][1]["measure"]["tailHold"]
assert hold["frame"]==600 and hold["before"]["weight"]==0 and hold["after"]["weight"]==.5
assert cli("observe",ended,save("end-control",dict(actor=7,start=598,end=601,tracks=["m7/f0"],detail=True)))["traces"][0]["last"]["weight"]==.5
ok("terminal deletions update derived model end, preserve other actor duration and hold through 600")

# A saved single-step deletion from the previous editor can have a lock
# strictly beyond the project end. New edits still protect the held tail.
prior=branch("future",dict(scope,locks=[dict(track="m7/f0",start=601,end=602)]))
reject("future-tail",prior,request(prior,drop),"manual lock")
legacy=read(ended)
legacy["scope"]=read(prior)["scope"]
legacy["history"][0]["splice"]["revision"]=cli("info",prior)["revision"]
saved=out/"old-tail.ydlp"
saved.write_text(json.dumps(legacy),encoding="utf-8")
old_revision=cli("info",saved)["revision"]
cli("export",saved,out/"old-tail.pmm")
assert (out/"old-tail.pmm").read_bytes()==(out/"last.pmm").read_bytes()
cli("undo",saved,old_revision,out/"old-original.ydlp")
assert (out/"old-original.ydlp").read_bytes()==prior.read_bytes()
ok("legacy deletion beyond-end lock reopens, exports and undoes exactly")

# Original outgoing interpolation remains untouched when removal reconnects the anchors.
erase=[dict(track=action["track"],frame=action["frame"],action="delete") for action in (smile,arm)]
restored,_,_=apply(first,request(first,erase),"remove",False)
assert (out/"remove.pmm").read_bytes()==original
ok("delete both inserted keys reconstructs exact PMM")

edits=[dict(track="m7/f0",frame=112,action="weight",values=[.125]),
       dict(track="m7/b1",frame=100,action="hingeZ",values=[20])]
manual=out/"manual.ydlp"
file=save("manual",edits)
token=cli("preview",first,file)["token"]
cli("apply",first,file,token,manual)
assert at(observe(manual,"manual")[0],112)["weight"]==.125
back=out/"back.ydlp"
cli("undo",manual,token,back)
assert back.read_bytes()==first.read_bytes()
undo=out/"undo.ydlp"
cli("undo",back,review["token"],undo)
cli("export",undo,out/"undo.pmm")
assert undo.read_bytes()==initial and (out/"undo.pmm").read_bytes()==original
ok("replay, normal hand edits and two undos restore exact sidecar and PMM")

# Apply a splice after old-style edit history, then validate replay input and output stamps.
ordinary=out/"prior.ydlp"
change=save("prior",[dict(track="m7/f0",frame=120,action="weight",values=[.75])])
cli("apply",book,change,cli("preview",book,change)["token"],ordinary)
later,_,_=apply(ordinary,request(ordinary,[smile]),"later",False)
assert at(observe(later,"later")[0],113)["weight"]==.09375
bad=read(later)
bad["history"][-1]["output"]="bad"
cli("export",save("tamper",bad),out/"tamper.pmm",error="splice replay differs")
assert not (out/"tamper.pmm").exists()
ok("typed splice after legacy edits and fail-closed output stamp")

strict=dict(grid,limit=dict(degrees=1,position=1,weight=0))
bad=reject("curve-rotation",book,request(book,[strict]),"resample error budget")
assert bad["evidence"]["peak"]==peak
reject("curve-position",book,request(book,[dict(grid,limit=dict(degrees=10,position=.01,weight=0))]),"resample error budget")
reject("curve-weight",book,request(book,[dict(morph,limit=dict(degrees=0,position=0,weight=.1))]),"resample error budget")
reject("second-lane-error",book,request(book,[smile,strict]),"resample error budget")
reject("missing-anchor",book,request(book,[dict(grid,end=119)]),"two keyed anchors")
reject("sample-cap",book,dict(plan,sampleBudget=50),"sample budget")
reject("initial",book,request(book,[dict(drop[1],frame=0)]),"missing or initial")
reject("duplicate",book,request(book,[dict(smile,frame=120)]),"empty interior frame")
reject("after-last",book,request(book,[dict(smile,frame=501)]),"empty interior frame")
reject("duplicate-lane",book,request(book,[smile,drop[1]]),"one splice operation")
reject("locked-mixed",book,request(book,[smile,dict(arm,track="m7/b4")]),"manual lock")
reject("foreign",book,request(book,[dict(smile,track="m19/f0")]),"outside splice selection")
reject("op",book,request(book,[dict(arm,track="m7/b3")]),"outside-parent subject")
reject("ik",book,request(book,[dict(arm,track="m7/b6")]),"constraint")
reject("stale",first,plan,"stale splice")
reject("stale-model",book,dict(plan,modelSha256="other"),"stale splice")
cli("splice-apply",book,out/"hold.json",resampled["token"],blocked,error="stale preview")
cli("splice-apply",book,out/"hold.json",review["token"],first,error="destination exists")
assert book.read_bytes()==initial and cli("info",first)["revision"]==review["token"]
ok("wrong confirmation token and occupied destination do not write")
for name,key,selection,error in [
    ("new-neighbor-lock",smile,dict(scope,locks=[dict(track="m7/f0",start=71,end=72)]),"manual lock"),
    ("after-deletion-lock",drop[1],dict(scope,locks=[dict(track="m7/f0",start=550,end=551)]),"manual lock"),
    ("narrow-left",smile,dict(scope,start=95),"outside splice selection"),
    ("narrow-right",smile,dict(scope,end=118),"outside splice selection"),
    ("missing-last",drop[1],dict(scope,end=600),"outside splice selection")]:
    limited=branch(name,selection)
    reject(name,limited,request(limited,[key]),error)
finger=branch("finger",dict(scope,locks=[]))
one,_,_=apply(finger,request(finger,[dict(track="m7/b4",action="delete",frame=130)]),"one")
reject("only",one,request(one,[dict(track="m7/b4",action="delete",frame=90)]),"only additional")
corrupt=bytearray(original)
struct.pack_into("<i",corrupt,start+58+8,987654)
broken=out/"broken.pmm"
broken.write_bytes(corrupt)
cli("import",broken,932,out/"scope.json",blocked,error="invalid link")
assert raw.read_bytes()==original and book.read_bytes()==initial
ok("bad native reference stops import before any project file is published")
for name,pos,value,error in [
    ("dangling-root",start+4,987654,"invalid link"),
    ("inconsistent-back",extra+2*62+8,4,"next/previous links disagree"),
    ("inconsistent-forward",start+58+8,80,"next/previous links disagree")]:
    corrupted=bytearray(original)
    struct.pack_into("<i",corrupted,pos,value)
    file=out/(name+".pmm")
    file.write_bytes(corrupted)
    cli("import",file,932,out/"scope.json",blocked,error=error)
    assert file.read_bytes()==corrupted
    ok("reject "+name+" before import")
for name,lane,obj,op in [("orphan-target","m7/f0",58,drop[1]),("orphan-other","m7/f1",52,morph)]:
    special,_=root_case(name,{lane:obj})
    reject(name,special,request(special,[arm,op]),"splice would orphan initial previous id")


def variant(name,last,latest=False):
    modified=bytearray(original)
    struct.pack_into("<i",modified,start-4,last)
    if latest:
        struct.pack_into("<i",modified,extra+4*62+4,last)
    path=out/(name+".pmm")
    path.write_bytes(modified)
    return branch(name,dict(scope,end=max(601,last+1)),path)


padded=variant("padding",615)
_,retained,_=apply(padded,request(padded,drop),"kept")
assert retained["report"]["oldModelEnd"]==retained["report"]["newModelEnd"]==615
ok("author padding is not a derived end")
late=variant("sole-latest",610,True)
reject("truncate-project",late,request(late,[dict(drop[0],frame=610)]),"project end would change")
short=variant("stale-last",599)
reject("invalid-model-end",short,request(short,[smile]),"model last frame before keys")
physics=branch("physics",template=seed)
reject("transition",physics,request(physics,[dict(arm,frame=426)]),"physics transition")
opaque=out/"selection.pmm"
opaque.write_bytes(original[:-5]+struct.pack("<BBiBi",1,7,1,19,1)+original[-4:])
trailer=branch("selection",template=opaque)
reject("unmapped-selection",trailer,request(trailer,[smile]),"unsupported selection trailer")
sampled,_,_=apply(book,request(book,[dict(track="m7/b1",action="insert",frame=99)]),"sampled")
at99=at(observe(sampled,"sampled")[1],99)["local"]
prior99=at(old[1],99)["local"]
assert math.dist(at99["position"],prior99["position"])<1e-5
assert math.dist(at99["rotation"],prior99["rotation"])<1e-5
ok("sampled nonlinear PMM arm key matches engine playback at the new frame")
