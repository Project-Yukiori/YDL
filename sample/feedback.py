"""Local, deterministic review and repair. Two generated actors and one shared shot."""
import json
import math
import struct
import subprocess
import sys
from pathlib import Path
from pmm.rig import bitmap,model

if not __debug__:
    raise RuntimeError("assertions required")
dll,out = sys.argv[1],Path(sys.argv[2])
out.mkdir()


def cli(*args,error=None,code=1):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==code,(args,p.stderr[:500])
        report = json.loads(p.stderr)
        assert not report["ok"] and error in report["error"]["message"],report
        assert report["code"]==code and report["error"]["where"]
        return report["error"]
    assert p.returncode==0,(args,p.stderr[:800])
    data = json.loads(p.stdout) if p.stdout else None
    if args[0]=="feedback":
        assert data["protocol"]=="YDL-FEEDBACK/1" and data["ok"] and data["operation"]==args[1]
        return data["data"]
    return data


def save(path,data):
    path.write_text(json.dumps(data,indent=2),encoding="utf-8")
    return path


def ok(name):
    print("PASS",name,flush=True)


def edit(frame,value):
    return dict(track="m7/b1",frame=frame,action="hingeZ",values=[value])


def measure(book,operation,*args,**options):
    return cli("feedback",operation,book,*args,**options)


def request(book):
    info = measure(book,"summary")
    return {k:info[k] for k in ("actor","modelSha256","revision")} | dict(start=19,end=76,track="m7/b1")


def policy(book):
    return dict(range=request(book),targets=[30,40],keep=[65],maxRounds=2,maxEdits=4,maxDeltaDegrees=12,
        minGain=.1,margin=.04,points=[dict(name="face",bone="m7/b5",local=[0,1,-.6])],
        plants=[dict(track="m7/b6",start=25,end=46,tolerance=.0001)],
        contacts=[dict(frame=30,probe=dict(source="m7/b6",point=[0,0,0],axis=[0,1,0],
            targetPoint=[-3.2,0,0],tolerance=.0001,accessory=0))])


def station(y):
    return f"""Mesh Floor {{4; -8;{y};-1;, 0;{y};-1;, 0;{y};1;, -8;{y};1;;
2; 3;0,2,1;, 3;0,3,2;; }}
"""


def project(name,style="standard",locked=False):
    folder = out/name
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(model(support=style,timing=style=="ik"))
    (folder/"white.bmp").write_bytes(bitmap((255,255,255)))
    table = station(13-2.9*math.cos(math.radians(-21)) if style=="touch" else 8.4)
    (folder/"marker.x").write_text("xof 0303txt 0032\n"+station(0)+table,encoding="ascii")
    raw = folder/"scene.pmm"
    cli("feedback-sample",raw)
    tracks = cli("inspect",raw,932)["timing"]["tracks"]
    offsets = {(t["track"],k["frame"]):k["offset"] for t in tracks for k in t["keys"]}
    data = bytearray(raw.read_bytes())
    data[offsets["accessory/0",0]+12] = 1
    struct.pack_into("<f",data,offsets["accessory/0",0]+45,.1)
    if style=="crop":
        # Narrow the margin near the wrist reversal, clear the rest of the shot.
        for old,new,y in [(20,20,16),(52,30,12.4),(75,35,16)]:
            k = offsets["camera",old]
            struct.pack_into("<i",data,k+4,new)
            struct.pack_into("<f",data,k+24,y)
    if style=="slip":
        # Counter-rotate the support local translation at two successive beats.
        for f,degrees in [(29,-18.8),(30,-21)]:
            a = -math.radians(degrees)
            x,y = .705,-13
            struct.pack_into("<2f",data,offsets["m7/b6",f]+32,
                x*math.cos(a)-y*math.sin(a)-x,x*math.sin(a)+y*math.cos(a)-y)
    raw.write_bytes(data)
    locks = [dict(track="m7/b4",start=0,end=76)]
    if locked:
        locks.append(dict(track="m7/b1",start=27,end=28))
    selection = dict(actor=7,start=0,end=76,tracks=["m7/b1","m7/f0","camera"],locks=locks,cuts=[19])
    book = folder/"original.ydlp"
    cli("import",raw,932,save(folder/"scope.json",selection),book)
    return book,offsets


def draft(book,rules,audit,name,rounds,*options):
    path = save(book.parent/(name+".json"),dict(audit=audit["audit"],rounds=rounds))
    result = measure(book,"preview",rules,path,*options)
    return path,result


def cuts(book):
    folder = book.parent
    selection = json.loads((folder/"scope.json").read_bytes())
    for source,declared in [("declared",[19]),("inferred",[])]:
        case = folder/source
        case.mkdir()
        project_file = folder/(source+".ydlp")
        cli("import",folder/"scene.pmm",932,save(case/"scope.json",dict(selection,cuts=declared)),project_file)
        pair = [dict(left=19,right=20,source=source)]
        summary = measure(project_file,"summary")
        assert summary["cuts"]==[19] and summary["cutPairs"]==pair
        rules = policy(project_file)
        audit = measure(project_file,"audit",save(case/"policy.json",rules))
        assert audit["cutPairs"]==pair and {19,20}<=set(audit["keep"])
        query = dict(rules["range"],start=17,end=22,track="camera")
        path = save(case/"range.json",query)
        short = measure(project_file,"query-range",path)
        result = measure(project_file,"query-range",path,"--detail")
        save(case/"detail.json",result)
        assert short["cutPairs"]==result["cutPairs"]==pair and result["cutCount"]==1
        assert short["flags"]==result["flags"]==[] and [k["value"] for k in result["keys"]]==[-26,-18]
        assert [i["frame"] for i in result["boundaryImpacts"]]==[19,20]
        trace = result["observation"]["traces"][0]
        assert trace["transitions"]==3 and [(c["left"],c["right"]) for c in trace["cuts"]]==[(19,20)]
        after,next_frame = trace["samples"][3:]
        assert after["frame"]==20 and after["cut"] and all(after[k] is None for k in
            ("velocity","angularVelocity","acceleration","angularAcceleration"))
        assert next_frame["velocity"] is not None and next_frame["acceleration"] is None
        legacy = dict(actor=7,start=17,end=22,tracks=["camera"],detail=True)
        old = cli("observe",project_file,save(case/"legacy.json",legacy))["traces"][0]["samples"][3]
        assert old["cut"]==bool(declared) and old["velocity"]==(None if declared else [0,0,8])
        ok(source+" camera cut, isolated derivatives, protected endpoints and independent observe")
        for start,end in [(17,20),(20,22)]:
            path = save(case/f"{start}.json",dict(query,start=start,end=end))
            part = measure(project_file,"query-range",path,"--detail")
            assert part["cutPairs"]==pair and part["observation"]["partialCuts"]==[19]
            assert part["observation"]["traces"][0]["cuts"]==[] and part["flagCount"]==0
        ok(source+" cut touching either boundary of a half-open window")


initial = [edit(30,-14),edit(40,-16)]
book,offsets = project("normal")
cuts(book)
folder = book.parent
contract = policy(book)
rules = save(folder/"policy.json",contract)
short = save(folder/"short.json",dict(contract["range"],start=27,end=44))
query = measure(book,"query-range",short)
assert query["leftNeighbor"]["frame"]==25 and query["rightNeighbor"]["frame"]==45
assert [i["frame"] for i in query["boundaryImpacts"]]==[30,40]
assert query["flagCount"]==3 and query["observation"] is None
detail = measure(book,"query-range",short,"--detail")
assert [k["frame"] for k in detail["keys"]]==[30,35,40]
assert detail["observation"]["traces"][0]["samples"][3]["frame"]==30
ok("compact bound query, anomalies, neighbors, impacts and optional detail")
audit = measure(book,"audit",rules)
save(folder/"audit.json",audit)
assert audit["frames"]==[19,20,30,40,58,59,65]
assert audit["baseline"]["supports"][0]["peak"]==0 and audit["baseline"]["contacts"][0]["anchorHit"]["nearSurface"]
assert abs(audit["original"]-math.sqrt((10**2+11**2)/2))<.00001
ok("audit contact and support, chosen beats and paired cut")
first,result = draft(book,rules,audit,"first",[initial])
assert abs(result["report"]["score"]-3)<.00001 and not result["confirmed"]
ok("one numeric draft")


def native(folder,book,records,name):
    target = folder/(name+".pmm")
    cli("export",book,target)
    original = (folder/"scene.pmm").read_bytes()
    actual = target.read_bytes()
    same = bytearray(actual)
    angles = []
    for f in (30,40):
        k = records["m7/b1",f]+44
        x,y,z,w = struct.unpack_from("<4f",actual,k)
        assert x==y==0 and w>0
        angles.append(2*math.degrees(math.atan2(z,w)))
        same[k:k+16] = original[k:k+16]
    assert same==original
    return angles,actual


def compare(project,records,rules,audit,preview):
    folder = project.parent
    raw = project.read_bytes()
    direct = folder/"direct.ydlp"
    edits = save(folder/"direct.json",[edit(30,-17),edit(40,-18)])
    cli("apply",project,edits,cli("preview",project,edits)["token"],direct)
    layer = folder/"once.ydl"
    layer.write_text(f"""revision {audit["policy"]["range"]["revision"]}
shot 19 76 0.04
protect face m7/b5 0 1 -0.6
layer ease on m7/b1 25 46 1
key 30 hingeZ -14
key 40 hingeZ -16
""",encoding="utf-8")
    single = folder/"single.ydlp"
    one = cli("layers-preview",project,layer)
    cli("layers-apply",project,layer,one["token"],single)
    assert one["pmOut"]==preview["report"]["pmOut"]
    residuals = preview["report"]["rounds"][0]["errors"]
    fix = [edit(e["frame"],round(e["values"][0]-residual,4)) for e,residual in zip(initial,residuals,strict=True)]
    rounds = [initial,fix]
    patch,candidate = draft(project,rules,audit,"repair",rounds,"--frames",folder/"frames")
    save(folder/"proposal.json",candidate)
    assert project.read_bytes()==raw
    rows = json.loads((folder/"frames"/"compare.json").read_bytes())
    assert [i["f"] for i in rows]==[19,20,30,40,58,59,65]
    assert all((row["changed"]>0)==(row["f"] in (30,40)) for row in rows)
    assert all(not row["worldChanges"] for row in rows if row["f"] not in (30,40))
    assert len(list((folder/"frames").glob("*.png")))==14
    assert (folder/"frames"/"index.html").exists()
    ok(folder.name+" seven paired CPU frames, changed pixels only on selected samples")
    confirmed = folder/"confirmed.ydlp"
    final = measure(project,"confirm",rules,patch,candidate["token"],confirmed)
    assert final["confirmed"] and final["report"]==candidate["report"] and project.read_bytes()==raw
    assert [round(i["score"],5) for i in final["report"]["rounds"]]==[3,0]
    original = audit["baseline"]["motion"]
    for item in final["report"]["rounds"]:
        assert [a["frame"] for a,b in zip(original,item["safety"]["motion"],strict=True) if a!=b]==[30,40]
    assert measure(confirmed,"summary")["revision"]==final["report"]["nextRevision"]
    comparison = []
    for label,sidecar,expected,count in [
        ("direct",direct,[-17,-18],0),("single",single,[-14,-16],1),("confirmed",confirmed,[-11,-13],2)]:
        angles,actual = native(folder,sidecar,records,label)
        assert max(abs(a-b) for a,b in zip(angles,expected))<.00001
        score = math.sqrt(sum((a-b)**2 for a,b in zip(angles,[-11,-13]))/2)
        comparison.append(dict(method=label,score=score,rounds=count,protectedBytesChanged=0,
            usable=score<.01,humanMinutes=None,humanRework=None,runtime=None))
    assert [row["usable"] for row in comparison]==[False,False,True]
    ok(folder.name+" independent native comparison, no protected byte changes")
    fresh = folder/"readback.ydlp"
    cli("import",folder/"confirmed.pmm",932,folder/"scope.json",fresh)
    read = measure(fresh,"query-range",save(folder/"readback.json",request(fresh)),"--detail")
    assert all(abs(k["value"]-expected)<.00001 for k,expected in zip(
        [k for k in read["keys"] if k["frame"] in (30,40,58,59,65)],[-11,-13,-16,-32,-32],strict=True))
    fine = save(folder/"fine.json",[edit(30,-11.5)])
    again = folder/"fine.ydlp"
    cli("apply",confirmed,fine,cli("preview",confirmed,fine)["token"],again)
    back = folder/"back.ydlp"
    cli("undo",again,cli("info",again)["revision"],back)
    assert back.read_bytes()==confirmed.read_bytes()
    baseline = folder/"restored.ydlp"
    cli("undo",back,final["report"]["nextRevision"],baseline)
    assert baseline.read_bytes()==raw
    ok(folder.name+" reimport, preserved throw, manual revision and two exact undos")
    return comparison


normal = compare(book,offsets,rules,audit,result)
tall,other = project("tall","tall")
tall_rules = save(tall.parent/"policy.json",policy(tall))
review = measure(tall,"audit",tall_rules)
assert review["policy"]["range"]["modelSha256"]!=audit["policy"]["range"]["modelSha256"]
save(tall.parent/"audit.json",review)
_,draft_one = draft(tall,tall_rules,review,"first",[initial])
second = compare(tall,other,tall_rules,review,draft_one)
save(out/"evaluation.json",dict(normal=normal,tall=second,
    criterion="native RMS < 0.01 deg and all non-target bytes unchanged",
    usableFraction={row["method"]:sum(scene[i]["usable"] for scene in (normal,second))/2 for i,row in enumerate(normal)},
    unknown=["human acceptance","human effort","continuous rendering","performance"]))


def snapshot(project):
    return {p:p.read_bytes() for p in project.parent.iterdir() if p.is_file() and p.suffix in (".pmm",".ydlp")}


def invalid(name,rounds,reason,project=book,options=contract,stamp=audit["audit"]):
    config = save(project.parent/(name+"-policy.json"),options)
    file = save(project.parent/(name+".json"),dict(audit=stamp,rounds=rounds))
    old = snapshot(project)
    destination = project.parent/"blocked.ydlp"
    a = measure(project,"preview",config,file,error=reason)
    b = measure(project,"confirm",config,file,"bad",destination,error=reason)
    assert a==b and old==snapshot(project) and not destination.exists()
    ok("refuse draft and confirm "+name)
    return a


invalid("rounds",[initial]*3,"round budget")
invalid("count",[initial*3],"edit budget")
invalid("delta",[[edit(30,-6)]],"angle budget")
invalid("stagnant",[initial,[edit(30,-17)]],"no local improvement")
invalid("low-gain",[[edit(30,-20.99)]],"insufficient improvement")
invalid("wrong-track",[[dict(edit(30,-11),track="m19/b1")]],"unapproved track")
invalid("out-of-plan",[[edit(35,-8)]],"unapproved target")
invalid("changed-contract",[initial],"stale audit",options=dict(contract,maxRounds=3))
# Flattening the two noise keys and the fast lift would reduce angular motion, but erases intent.
flatten = [edit(30,-11),edit(40,-13),edit(59,-16)]
accent = invalid("flatten",[flatten],"protected beat")
assert accent["where"]=="patch.rounds[0][2]"
poses = measure(book,"query-range",save(folder/"whole.json",contract["range"]),"--detail")
original = {k["frame"]:k["value"] for k in poses["keys"]}
smoothed = original | {e["frame"]:e["values"][0] for e in flatten}
times = sorted(original)
def energy(curve):
    return sum((curve[b]-curve[a])**2/(b-a) for a,b in zip(times,times[1:]))
assert energy(smoothed)<energy(original)
assert abs(original[59]-original[58])>15 and abs(smoothed[59]-smoothed[58])<.00001
save(folder/"refusal.json",dict(original=energy(original),wouldBe=energy(smoothed),reason=accent))
ok("smoother but destroys the authored one-frame throw")
wrong = dict(contract,range=dict(contract["range"],revision="not-current"))
measure(book,"audit",save(folder/"stale.json",wrong),error="stale revision")
measure(tall,"audit",rules,error="stale revision")
measure(book,"audit",save(folder/"range.json",dict(contract,range=dict(contract["range"],start=28),
        plants=[])),error="impact outside")
measure(book,"audit",save(folder/"protected.json",dict(contract,keep=[31])),error="protected beat")
ok("stale model or revision, partial impact and authored guard")
bad_json = folder/"broken.json"
bad_json.write_text('{"range":\n???}',encoding="utf-8")
err = measure(book,"audit",bad_json,error="$.range",code=2)
assert err["where"]=="policy" and err["line"]==1 and err["byteInLine"]==0
ok("versioned syntax location and status")
measure(book,"confirm",rules,folder/"repair.json",result["token"],folder/"blocked.ydlp",error="stale approval")
assert not (folder/"blocked.ydlp").exists()
ok("one-round token cannot apply a second draft")
for name,reason in [("lock","manual lock"),("ik","independent FK")]:
    other,_ = project(name,name,name=="lock")
    old = snapshot(other)
    measure(other,"audit",save(other.parent/"policy.json",policy(other)),error=reason)
    assert snapshot(other)==old
    ok("reject "+name+" before any correction")

touch,_ = project("touch","touch")
rules_touch = policy(touch)
angle = math.radians(-21)
spot = [-3.905+2.9*math.sin(angle),13-2.9*math.cos(angle),0]
rules_touch["contacts"] = [dict(frame=30,probe=dict(source="m7/b3",point=[0,0,0],axis=[0,1,0],
    targetPoint=spot,tolerance=.0001,accessory=0))]
verified = measure(touch,"audit",save(touch.parent/"policy.json",rules_touch))
assert verified["baseline"]["contacts"][0]["range"]<.0001
invalid("contact",[initial],"contact regression",touch,rules_touch,verified["audit"])

slip,_ = project("slip","slip")
rules_slip = dict(policy(slip),contacts=[],plants=[dict(track="m7/b6",start=29,end=31,tolerance=.0001)])
planted = measure(slip,"audit",save(slip.parent/"policy.json",rules_slip))
assert planted["baseline"]["supports"][0]["peak"]<.0001
blocked = invalid("slide",[initial],"support slide regression",slip,rules_slip,planted["audit"])
assert blocked["evidence"]["current"]["peak"]>.1


crop,_ = project("crop","crop")
rules_crop = dict(policy(crop),points=[dict(name="tip",bone="m7/b1",local=[0,4.5,-.35])],margin=.035)
frame = measure(crop,"audit",save(crop.parent/"policy.json",rules_crop))
assert frame["baseline"]["blockedSamples"]==0
blocked = invalid("crop",[initial],"unsafe framing",crop,rules_crop,frame["audit"])
assert blocked["evidence"]["points"][0]["framing"]=="margin" and 29<=blocked["evidence"]["frame"]<=31


stored = folder/"frames"/"index.html"
prior = stored.read_bytes()
measure(book,"preview",rules,first,"--frames",stored.parent,error="need new review directory")
assert stored.read_bytes()==prior
ok("existing review directory preserved")

for track,channel in [("camera","distance"),("m7/f0","weight")]:
    request_file = save(folder/(channel+".json"),dict(contract["range"],track=track))
    compact = measure(book,"query-range",request_file)
    assert compact["channel"]==channel and compact["keys"] is None
ok("compact camera and expression query")
