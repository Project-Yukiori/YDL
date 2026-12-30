"""Offline blend probes on generated PMX mouth, fold and articulated prop surfaces."""
import json
import math
import subprocess
import sys
import wave
from pathlib import Path
from struct import pack,pack_into
from pmm.rig import bitmap,integer,model,text

if not __debug__:
    raise RuntimeError("assertions required")
dll,out=sys.argv[1],Path(sys.argv[2])
out.mkdir()
groups={}


def geometry(vertices,materials,mouth):
    smile={i+mouth:(0,.32,0) for i in [0,3,5,6]}
    opening={i+mouth:(0,-.21,0) for i in [0,1,4,5]}

    def part(label,points,faces,bone=5):
        first=len(vertices)
        start=sum(len(m[2]) for m in materials)//3
        groups[label]=list(range(start,start+len(faces)))
        vertices.extend(pack("<8fBBf",x,y,z,0,0,-1,0,0,0,bone,1) for x,y,z in points)
        materials.append((label,(.8,.4,.2),[first+k for tri in faces for k in tri]))
        return first

    def panels(label,x,y,z,bone,scale=1):
        points=[(0,0,0),(2,0,0),(0,2,0),(.25,.25,.5),(.25,1,1),(1,.25,1)]
        first=part(label,[(x+a*scale,y+b*scale,z+c*scale) for a,b,c in points],[(0,1,2),(3,4,5)],bone)
        for i in range(first+3,first+6):
            smile[i]=opening[i]=(0,0,-.375*scale)

    panels("lip",-.5,13.5,-1,5,.5)
    panels("prop",-4,10,-2,3)
    first=part("smile-open",[(-.5,14,-2),(.5,14,-2),(0,14.1,-2),
                             (-.5,13.9,-2),(.5,13.9,-2),(0,13.8,-2)],[(0,1,2),(3,4,5)])
    smile[first]=smile[first+1]=(0,.04,0)
    opening[first+5]=(0,-.2,0)
    for label,x in [("old",5),("fold",8),("flat",11),("thin",14),("touch",17),("single",20),("clear",23),("coplanar",26)]:
        points=[(x,1,0),(x+2,1,0),(x,3,0),(x+.25,1.25,-.5),(x+.25,2,.5),(x+1,1.25,.5)]
        if label=="coplanar":
            points[3:]=points[:3]
        if label=="touch":
            points[3]=points[0]
        if label in ("flat","thin","fold"):
            points[3:]=[(x,1,2),(x+2,1,2),(x,3,2)]
        if label=="single":
            points[3]=(x+.25,1.25,.5)
        first=part(label,points,[(0,1,2),(3,4,5)])
        if label in ("flat","fold"):
            smile[first+5]=(0,-1,0)
            opening[first+5]=(0,-1 if label=="flat" else -2,0)
        if label=="clear":
            opening[first+3]=(0,0,1)
        if label=="thin":
            smile[first+5]=(0,-1.9999995,0)
        if label=="single":
            smile[first+3]=(0,0,-1)
    part("adjacent",[(0,0,0),(1,0,0),(0,1,0),(0,0,1)],[(0,1,2),(0,2,3)])
    # Both planes cut the other triangle and the boxes overlap. The two
    # intervals on x=31 are y=[1,2] and y=[2.25,2.5], so no common segment.
    part("gap",[(30,1,0),(32,1,0),(30,3,0),(31,2,-1),(31,2.5,1),(31,3,1)],
         [(0,1,2),(3,4,5)])
    for label,x,z in [("cancel",34,.5),("uncertain",37,.5)]:
        first=part(label,[(x,1,0),(x+2,1,0),(x,3,0),(x+.25,1.25,z),(x+.25,2,.5),(x+1,1.25,.5)],
                   [(0,1,2),(3,4,5)])
        smile[first+3]=(0,0,-1 if label=="cancel" else -.5)
        opening[first+3]=(0,0,1 if label=="cancel" else -.5)
    result=integer(2)
    for name,offsets in [("笑い",smile),("OpenM",opening)]:
        result+=text(name)+text("")+pack("<BBi",3,1,len(offsets))
        result+=b"".join(pack("<B3f",i,*delta) for i,delta in offsets.items())
    return result


def cli(*args,error=None):
    p=subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    assert b"external-rig" not in p.stdout+p.stderr
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"],(args,p.stderr[:600])
        return
    assert p.returncode==0,(args,p.stderr[:600])
    return json.loads(p.stdout) if p.stdout else None


def ok(label):
    print("PASS",label,flush=True)


def save(name,value):
    path=out/(name+".json")
    path.write_text(json.dumps(value,indent=2),encoding="utf-8")
    return path


(out/"actor.pmx").write_bytes(model(timing=True,blend=geometry))
(out/"white.bmp").write_bytes(bitmap((255,255,255)))
(out/"marker.x").write_text("xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n",encoding="ascii")
with wave.open(str(out/"cues.wav"),"wb") as audio:
    audio.setparams((1,1,3000,0,"NONE","not compressed"))
    audio.writeframes(bytes([128])*100)
seed=out/"seed.pmm"
cli("timing-sample",seed)
raw=out/"scene.pmm"
raw.write_bytes(seed.read_bytes().replace(b"Blink",b"OpenM"))
book=out/"scene.ydlp"
scope=dict(actor=7,start=0,end=601,tracks=["m7/f0","m7/f1"],locks=[])
details=cli("import",raw,932,save("scope",scope),book)
groups_file=save("faces",groups)


def binding(project):
    summary=cli("feedback","summary",project)["data"]
    return {k:summary[k] for k in ("revision","actor","modelSha256")}


weights=[dict(track=t,pmxIndex=i,weight=1) for i,t in enumerate(scope["tracks"])]
base=dict(binding(book),weights=weights,start=0,end=1,maxVertices=20000,maxPairs=500)


def snapshot():
    return {p.name:p.read_bytes() for p in out.iterdir() if p.is_file()}


def probe(name,request,project=book,error=None):
    path=save(name,request)
    before=snapshot()
    data=cli("blend",project,path,error=error)
    assert snapshot()==before
    if data:
        save(name+"-report",data)
        return data
    ok("reject "+name+" and preserve project")


for name in ("lip","prop"):
    result=probe(name,dict(base,faces=groups[name]))
    row=result["frames"][0]
    pair=row["pairs"]["evidence"][0]
    assert pair["origin"]=="combination-only" and not pair["allowed"]
    assert all(hit["state"]=="apart" for hit in [pair["baseline"],*pair["singles"]])
    assert pair["combined"]["state"]=="cross" and pair["combined"]["from"]!=pair["combined"]["to"]
    assert row["combined"]["peak"]==2*row["singles"][0]["peak"]>0
    # The moving panel straddles the stationary plane at both edge midpoints.
    points=row["baseline"]["points"]
    for key,index in (("from",4),("to",5)):
        expected={c:(points[3][c]+points[index][c])/2 for c in "xy"}
        expected["z"]=points[0]["z"]
        assert all(math.isclose(pair["combined"][key][c],v,abs_tol=1e-6) for c,v in expected.items())
    ok(name+" published surface crosses only in combination")


lip=groups["lip"]
region=dict(label="lip",min=[-.5,13.5,-1],max=[.5,14.5,-.5])
selected=probe("region",dict(base,region=region))
assert [t["face"] for t in selected["topology"]]==lip
query=dict(actor=7,tracks=scope["tracks"],start=0,end=1,regions=[region])
assert selected["profile"]==cli("observe",book,save("query",query))["profile"]
ok("rest selection and unchanged observe profile")

normal=probe("normal",dict(base,faces=groups["smile-open"]))["frames"][0]
assert not normal["pairs"]["evidence"] and not normal["combined"]["anomalies"]
assert [s["moved"][0]["delta"]["y"]>0 for s in normal["singles"]]==[True,False]
ok("smile and open move opposite lips without crossing")

for name,origin in [("old","preexisting"),("clear","cleared"),("single","single-also-crosses")]:
    pair=probe(name,dict(base,faces=groups[name]))["frames"][0]["pairs"]["evidence"][0]
    assert pair["origin"]==origin
    assert (pair["baseline"]["state"]=="cross")==(name!="single")
    assert (pair["combined"]["state"]=="cross")==(name!="clear")
    ok(name+" "+origin)

allowed=[dict(a=lip[0],b=lip[1])]
pairs=probe("allowed",dict(base,faces=lip,allow=allowed))["frames"][0]["pairs"]
assert pairs["permitted"]==pairs["combinedCrosses"]==1
assert pairs["evidence"][0]["allowed"] and pairs["evidence"][0]["origin"]=="combination-only"
ok("permitted pair keeps evidence")

for name in ("touch","coplanar","flat","thin","fold","adjacent"):
    row=probe(name,dict(base,faces=groups[name]))["frames"][0]
    pairs=row["pairs"]
    assert not pairs["combinedCrosses"]
    if name=="adjacent":
        assert pairs["adjacent"]==1 and not pairs["tested"] and not pairs["evidence"]
    elif name=="fold":
        assert row["combined"]["anomalies"][0]["flipSuspect"] and pairs["uncertain"]==1
        pair=pairs["evidence"][0]
        assert pair["singles"][1]["state"]=="degenerate-or-thin" and pair["combined"]["state"]=="apart"
    else:
        hit=pairs["evidence"][0]["combined"]
        assert pairs["uncertain"]==1 and not hit["known"]
        if name in ("touch","coplanar"):
            assert hit["state"]=="boundary-or-coplanar"
        else:
            anomaly=row["combined"]["anomalies"][0]
            assert anomaly["after"]==("thin" if name=="thin" else "degenerate")
            assert not anomaly["flipSuspect"]
    ok(name+" is not a confirmed crossing")

partial=probe("partial",dict(base,faces=groups["prop"]+lip,start=443,end=446,maxPairs=13))
coverage=partial["coverage"]
assert not coverage["complete"] and coverage["pairWork"]==coverage["evaluations"]==12
assert coverage["fraction"]==1/6 and coverage["omittedPerFrame"]==5
assert [r["frame"] for r in partial["frames"]]==[443,444,445]
assert partial["frames"][1]["sourceWeights"]==[.8,1]
for row in partial["frames"]:
    assert row["pairs"]["visited"]==1 and row["pairs"]["evidence"][0]["a"]==lip[0]
    assert row["pairs"]["evidence"][0]["origin"]=="combination-only"
ok("stable pair prefix and original animated weights")

light=[dict(w,weight=.25) for w in weights]
row=probe("light",dict(base,weights=light,faces=lip))["frames"][0]
assert not row["pairs"]["evidence"] and row["combined"]["peak"]==.09375
ok("lower weights stay apart")

other=out/"other.ydlp"
other_tracks=["m19/f0","m19/f1"]
cli("import",raw,932,save("other",dict(scope,actor=19,tracks=other_tracks)),other)
other_weights=[dict(w,track=t) for w,t in zip(weights,other_tracks)]
row=probe("second",dict(base,**binding(other),weights=other_weights,faces=lip),other)["frames"][0]
assert row["baseline"]["points"][0]["x"]>2 and row["pairs"]["combinedCrosses"]==1
ok("second actor uses its own surface slice")

tracks=cli("inspect",raw,932)["timing"]["tracks"]
root=next(t for t in tracks if t["track"]=="m7/b0")
data=bytearray(raw.read_bytes())
pack_into("<4f",data,root["keys"][0]["offset"]+40,0,1,0,0)
turn=out/"turn.pmm"
turn.write_bytes(data)
turned=out/"turn.ydlp"
cli("import",turn,932,out/"scope.json",turned)
row=probe("turn",dict(base,**binding(turned),faces=lip),turned)["frames"][0]
assert row["combined"]["moved"][0]["delta"]["z"]==.375
assert not row["combined"]["anomalies"] and row["pairs"]["combinedCrosses"]==1
ok("half turn rotates displacement without false flip")

for name,change,error in [
    ("revision",dict(revision="old"),"stale blend"),
    ("actor",dict(actor=19),"stale blend"),
    ("digest",dict(modelSha256="0"*64),"stale blend"),
    ("track",dict(weights=other_weights),"invalid blend weight"),
    ("index",dict(weights=[dict(weights[0],pmxIndex=1),weights[1]]),"invalid blend weight"),
    ("weight",dict(weights=[dict(weights[0],weight=0),weights[1]]),"invalid blend weight"),
    ("repeat",dict(weights=[weights[0]]*2),"distinct"),
    ("window",dict(end=602),"window"),
    ("empty",dict(start=1),"window"),
    ("bad-face",dict(faces=[-1,0]),"invalid blend faces"),
    ("duplicate",dict(faces=lip*2),"invalid blend faces"),
    ("ambiguous",dict(region=region),"select faces"),
    ("inverted",dict(faces=None,region=dict(region,min=[1,2,3])),"invalid semantic region"),
    ("wrong-allow",dict(faces=groups["prop"],allow=allowed),"invalid allowed"),
    ("vertices",dict(maxVertices=selected["coverage"]["vertexWork"]-1),"vertex budget"),
    ("faces-budget",dict(maxFaces=7),"face budget"),
    ("pairs",dict(maxPairs=3),"pair budget")]:
    probe(name,dict(base,faces=lip) | change,error=error)

assert not probe("gap",dict(base,faces=groups["gap"]))["frames"][0]["pairs"]["evidence"]
ok("disjoint intervals on common line")
for name,origin in [("cancel","single-only"),("uncertain","origin-unknown")]:
    pair=probe(name,dict(base,faces=groups[name]))["frames"][0]["pairs"]["evidence"][0]
    assert pair["origin"]==origin
    if name=="cancel":
        assert pair["singles"][0]["state"]=="cross" and pair["combined"]["state"]=="apart"
    else:
        assert all(not h["known"] for h in pair["singles"]) and pair["combined"]["state"]=="cross"
    ok(origin)

asset=out/"actor.pmx"
original=asset.read_bytes()
try:
    asset.write_bytes(original.replace(b"Twin",b"TWIN"))
    probe("changed",dict(base,faces=lip),error="changed dependency")
finally:
    asset.write_bytes(original)


# Same authored bytes, two native actors, one command-scoped selection.
library=(out/"external-rig").resolve()
library.mkdir()
external=library/"face.pmx"
external.write_bytes(original)
pixels=library/"white.bmp"
pixels.write_bytes((out/"white.bmp").read_bytes())
records={a["index"]:a["record"] for a in cli("assets",raw,932)["actors"]}
bind=["--pmx",7,records[7],external,"--pmx",19,records[19],external]
legacy=cli("blend",book,out/"lip.json")
edit=save("old-edit",[dict(track="m7/f0",frame=432,action="weight",values=[.5])])
approval=cli("preview",book,edit)
bound=out/"bound.ydlp"
cli(*bind,"import",raw,932,out/"scope.json",bound)
info=cli(*bind,"info",bound)
bound_request=dict(base,faces=lip,revision=info["revision"])
bound_path=save("bound-request",bound_request)
assert info["dependencies"][":pmx/7"]==base["modelSha256"]
assert info["revision"]!=base["revision"]
forged=save("forged-selection",dict(bound_request,pmx="face.pmx"))
before=snapshot()
library_before={p:p.read_bytes() for p in library.iterdir()}
assert cli(*bind,"blend",book,out/"lip.json")==legacy
report=cli(*bind,"blend",bound,bound_path)
assert report==dict(legacy,revision=info["revision"],request=dict(legacy["request"],revision=info["revision"]))
assert snapshot()==before
ok("local, legacy reselected and externally imported blend results agree")

cli("blend",bound,bound_path,error="explicit PMX")
cli("blend",bound,forged,error="explicit PMX")
cli(*bind,"blend",bound,forged,error="invalid project or request JSON")
cli(*bind[:4],"blend",bound,bound_path,error="explicit PMX")
cli("--pmx",7,records[19],external,"blend",bound,bound_path,error="stale PMM record")
cli(*bind,"blend",bound,out/"lip.json",error="stale blend")
for command in ("vmd-draft","legacy-inspect","export-vmd","clip-list"):
    cli(*bind,command,bound,bound_path,error="not supported")
assert snapshot()==before
ok("no retained authority, swapped records, stale versions or delegated selection")

for path,replacement in [(external,original.replace(b"Twin",b"TWIN")),(pixels,bitmap((1,2,3)))]:
    try:
        path.write_bytes(replacement)
        cli(*bind,"blend",bound,bound_path,error="changed dependency")
        cli(*bind,"apply",book,edit,approval["token"],out/"blocked.ydlp",error="changed dependency")
    finally:
        path.write_bytes(library_before[path])
assert snapshot()==before and {p:p.read_bytes() for p in library.iterdir()}==library_before
ok("model and texture changes invalidate both blend and existing preview")

blocked=out/"blocked.ydlp"
cli(*bind,"apply",bound,edit,approval["token"],blocked,error="stale preview")
cli(*bind,"apply",book,edit,report["revision"],blocked,error="stale preview")
assert not blocked.exists()
assert cli(*bind,"preview",book,edit)==approval
updated=out/"updated.ydlp"
assert cli(*bind,"apply",book,edit,approval["token"],updated)==approval
cli(*bind,"blend",updated,out/"lip.json",error="stale blend")
assert all((out/n).read_bytes()==data for n,data in before.items())
assert all(b"external-rig" not in data for data in snapshot().values())
assert {p:p.read_bytes() for p in library.iterdir()}==library_before
ok("old approval remains valid only on original revision and blend cannot authorize edits")
