"""Two cuts and two actors. Validate rendered event pairs against independent time and pose oracles."""
import hashlib
import json
import math
import os
from pathlib import Path
from struct import pack_into
import subprocess
import sys
from pmm.pixels import png
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()


def cli(*args, error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True,
                       env=dict(os.environ,YDL_RENDERER="cpu"))
    assert b"review-library" not in p.stdout+p.stderr
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"],(args,p.stderr)
        print("PASS reject",error,flush=True)
        return
    assert p.returncode == 0,(args,p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def read(path):
    return json.loads(path.read_bytes())


def save(name,data):
    path = out/(name+".json")
    path.write_text(json.dumps(data,indent=2),encoding="utf-8")
    return path


def files():
    return {p.relative_to(out):hashlib.sha256(p.read_bytes()).digest()
            for p in out.rglob("*") if p.is_file()}


def keys(timing):
    return {(lane["track"],k["objectIndex"]):k for lane in timing["tracks"] for k in lane["keys"]}


(out/"actor.pmx").write_bytes(model())
(out/"white.bmp").write_bytes(bitmap((255,255,255)))
(out/"marker.x").write_text("xof 0303txt 0032\nMesh M { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n",encoding="ascii")
raw,book = out/"twins.pmm",out/"take.ydlp"
cli("sample",raw)
original = cli("inspect",raw,932)["timing"]
data = bytearray(raw.read_bytes())
schedule = {20:48,24:60,25:64,30:96,32:100,34:104,35:104,40:112,42:116,44:120,
            45:120,50:128,51:132,52:136,53:140,54:144,55:148,56:152,57:156,
            58:160,59:164,65:176,70:184,75:192}
for (track,_),k in keys(original).items():
    f = k["frame"]
    if f:
        new = ({19:47,20:48,52:119,75:120} if track=="camera" else schedule)[f]
        pack_into("<i",data,k["offset"]+4,new)
for marker in original["markers"]:
    if marker["active"] and marker["frame"]:
        pack_into("<i",data,marker["offset"],schedule[marker["frame"]])
raw.write_bytes(data)
scope = dict(actor=7,tracks=["m7/b1","m7/f0","camera"],start=0,end=193,cuts=[47,119],
    locks=[dict(track="m7/b0",start=0,end=49),dict(track="m7/f0",start=96,end=121,pin="relative")])
policy = save("scope",scope)
inventory = cli("import",raw,932,policy,book)["timing"]
assert inventory["lastFrame"]==192
before = files()


def local(f):
    if f < 96:
        return f
    if f >= 144:
        return f+24
    return 96+((f-96)*3+1)//2


def fast(f):
    return (f+1)//2 - int(f in (47,119))


def review(label,req,wanted,at):
    request = save(label,req)
    selection = save(label+"-frames",dict(frames=wanted,maxSourceFrames=193))
    preview = cli("retime-preview",book,request)
    token = preview["token"]
    root = out/label
    assert cli("retime-compare",book,request,token,root,selection)==preview
    current = files()
    assert all(current[p]==v for p,v in before.items())
    timeline = read(root/"mapping.json")
    assert timeline["token"]==token and timeline["pmOut"]==preview["pmOut"]
    rows = read(root/"compare.json")
    world = read(root/"world.json")
    page = (root/"index.html").read_text(encoding="utf-8")
    expected = sorted(set(wanted)|{47,48,119,120})
    assert [r["f"] for r in rows]==expected
    assert [(r["source"],r["target"]) for r in timeline["samples"]]==[(f,at(f)) for f in expected]
    owners = {}
    for f in range(193):
        owners.setdefault(at(f),[]).append(f)
    assert timeline["merged"]==[dict(first=g[0],last=g[-1],target=t) for t,g in owners.items() if len(g)>1]
    assert {f for g in timeline["inserted"] for f in range(g["start"],g["end"])}==set(range(at(192)+1))-owners.keys()
    for sample,r in zip(timeline["samples"],rows,strict=True):
        f,t = r["f"],r["target"]
        assert t==at(f) and sample["shared"]==(len(owners[t])>1)
        assert sample["cutSide"]==("left" if f in (47,119) else "right" if f in (48,120) else None)
        assert sample["error"]["cutAdjustment"]==(-1 if at is fast and f in (47,119) else 0)
        assert {(k["track"],k["objectIndex"]) for k in sample["keys"]}=={id for id,key in keys(inventory).items() if key["frame"]==f}
        for side in ("left","right"):
            assert sample[side]==r[side] and r[side] in page and (root/r[side]).is_file()
        assert f"{f} F" in page and f"{t} F" in page
        if f in (47,48,119,120):
            distance = {47:-26,48:-18,119:-17,120:-16}[f]
            assert r["cameraA"]["distance"]==r["cameraB"]["distance"]==distance
    print("PASS",label,"two cuts, rounding, event identity, inserted gaps and shared targets",flush=True)

    # At this key both characters have an authored arm angle. Rotate the elbow
    # and wrist offset from shoulder to wrist directly about world Z.
    for actor,x,angle in [(7,-2.7,-14),(19,2.7,-14)]:
        row = next(r for r in world if r["f"]==120 and r["track"]==f"m{actor}/b3")
        theta = math.radians(angle)
        wrist = [x-1.205+2.9*math.sin(theta),13-2.9*math.cos(theta),0]
        for name in ("before","after"):
            assert math.dist(row[name]["world"]["position"],wrist)<1e-5,row
        assert row["target"]==at(120)
    print("PASS",label,"independent world wrist coordinates",flush=True)

    target = out/(label+".ydlp")
    assert cli("retime-apply",book,request,token,target)==preview
    opened = cli("info",target)
    assert opened["revision"]==token and opened["scope"]["cuts"]==[at(47),at(119)]
    assert opened["scope"]["locks"][0]==scope["locks"][0]
    assert opened["scope"]["locks"][1]==dict(scope["locks"][1],start=at(96),end=at(121))
    native = out/(label+".pmm")
    cli("export",target,native)
    expected_bytes = bytearray(data)
    after = keys(cli("inspect",native,932)["timing"])
    for id,k in keys(inventory).items():
        assert after[id]["frame"]==at(k["frame"])
        if k["frame"]:
            pack_into("<i",expected_bytes,k["offset"]+4,at(k["frame"]))
    for m in inventory["markers"]:
        if m["active"]:
            pack_into("<i",expected_bytes,m["offset"],at(m["frame"]))
    assert native.read_bytes()==expected_bytes
    # Legacy compare's left image is the just-reopened candidate before a manual edit.
    edit = save(label+"-manual",[dict(track="m7/b1",frame=at(176),action="hingeZ",values=[-17])])
    patch = cli("preview",target,edit)
    reopened = out/(label+"-reopened")
    times = sorted({at(f) for f in expected})
    cli("compare",target,edit,patch["token"],reopened,",".join(map(str,times)))
    for row in rows:
        assert (root/row["right"]).read_bytes()==(reopened/f"a{row['target']}.png").read_bytes()
    undo = out/(label+"-undo.ydlp")
    cli("undo",target,token,undo)
    assert undo.read_bytes()==book.read_bytes()
    print("PASS",label,"matching reopened PNGs, locks, native key oracle and exact undo",flush=True)
    return rows,token,request,selection


rows,token,plan,selection = review("stretch",dict(start=96,end=144,length=72),[47,95,96,97,104,120,144,176],local)
assert local(119)==131 and local(120)==132 and local(144)==168
assert next(r for r in rows if r["f"]==47)["changed"]==0
assert next(r for r in rows if r["f"]==104)["morphs"][0]["left"]["0"]>.8
row = next(r for r in rows if r["f"]==97)
assert row["changed"]>0 and row["worldChanges"]
a,b = [png(out/"stretch"/row[side]) for side in ("left","right")]
assert sum(a(x,y)!=b(x,y) for y in range(600) for x in range(800))==row["changed"]
assert a(0,0)==b(0,0)==(227,235,240)
print("PASS different integer-phase poses and independent RGB count",flush=True)
compressed,_,other,_ = review("fast",dict(speed=[2,1]),[45,46,104,120,192],fast)
assert compressed[0]["target"]==compressed[1]["target"]==compressed[2]["target"]==23
assert len({r["right"] for r in compressed[:3]})==3
print("PASS compressed frames retain separate left sides",flush=True)


def reject(error,project=book,request=plan,approval=token,destination=out/"rejected",select=selection,prefix=()):
    prior = files()
    dirs = {p for p in out.rglob("*") if p.is_dir()}
    cli(*prefix,"retime-compare",project,request,approval,destination,select,error=error)
    assert prior==files() and dirs=={p for p in out.rglob("*") if p.is_dir()}


reject("stale preview",approval="bad")
reject("stale preview",request=other)
reject("need new review directory",destination=out/"stretch")
for name,chosen in [("duplicate",[96,96]),("empty",[]),("overflow",[193]),("negative",[-1])]:
    reject("invalid original review frames",select=save(name,dict(frames=chosen,maxSourceFrames=193)))
reject("review source frame budget",select=save("budget",dict(frames=[96],maxSourceFrames=192)))
locked = out/"locked.ydlp"
cli("import",raw,932,save("pinned",dict(scope,locks=[dict(track="m7/b1",start=96,end=120)])),locked)
reject("absolute lock",project=locked)

# Force the last camera key through the mesh. The first pair is valid, but
# neither a partial destination nor a temporary review may survive a later failure.
bad = bytearray(data)
last_camera = next(k for (track,_),k in keys(inventory).items() if track=="camera" and k["frame"]==120)
pack_into("<f",bad,last_camera["offset"]+16,-.01)
broken = out/"clip.pmm"
broken.write_bytes(bad)
clip = out/"clip.ydlp"
cli("import",broken,932,policy,clip)
candidate = cli("retime-preview",clip,plan)
reject("mesh crosses depth clip plane",project=clip,approval=candidate["token"],
       select=save("clip-frames",dict(frames=[119,120],maxSourceFrames=193)))
reject("stale preview",project=clip)
stale = out/"stale.ydlp"
stale.write_text(json.dumps(dict(read(book),templateName=broken.name)),encoding="utf-8")
reject("changed template",project=stale)
final = files()
assert all(final[p]==v for p,v in before.items())
print("PASS stale template, wrong token, occupied directory and interrupted review leave no output",flush=True)


# The authored PMMs have the same references as before, but no local PMX fallback.
def external_review():
    project, library = out/"bound", (out/"review-library").resolve()
    project.mkdir()
    library.mkdir()
    pmx, paint = library/"model.pmx", library/"white.bmp"
    pmx.write_bytes(model())
    paint.write_bytes(bitmap((255,255,255)))
    (project/"marker.x").write_bytes((out/"marker.x").read_bytes())
    source, base = project/raw.name, project/book.name
    source.write_bytes(data)
    actors = cli("assets",source,932)["actors"]
    assert [(m["index"],m["native"]) for m in actors]==[(7,"missing"),(19,"missing")]
    a,b = [m["record"] for m in actors]
    bind = ["--pmx",7,a,pmx,"--pmx",19,b,pmx]
    cli(*bind,"import",source,932,policy,base)
    proposal = cli(*bind,"retime-preview",base,plan)
    approval = proposal["token"]
    assert approval!=token
    result = project/"stretch"
    initial = files()
    assert cli(*bind,"retime-compare",base,plan,approval,result,selection)==proposal
    current = files()
    assert all(current[k]==v for k,v in initial.items())
    for path in (out/"stretch").iterdir():
        other = result/path.name
        if path.name=="mapping.json":
            expected = dict(read(path),revision=proposal["revision"],token=approval)
            assert read(other)==expected
        else:
            assert other.read_bytes()==path.read_bytes(),path.name
    print("PASS bound review matches local pixels, world poses, event map and page",flush=True)

    def denied(error, prefix=bind, dest=project/"blocked", pick=selection, ticket=approval):
        reject(error,project=base,approval=ticket,destination=dest,select=pick,prefix=prefix)

    denied("explicit PMX",[])
    denied("explicit PMX",bind[:4])
    denied("stale PMM record",["--pmx",7,b,pmx,*bind[4:]])
    denied("stale preview",ticket=token)
    denied("save review in template directory",dest=library/"blocked")
    denied("need new review directory",dest=result)
    denied("invalid project or request JSON",pick=save("authority",dict(read(selection),pmx=True)))
    for path,changed in [(pmx,model(timing=True)),(paint,bitmap((1,2,3)))]:
        saved = path.read_bytes()
        assert saved!=changed
        path.write_bytes(changed)
        try:
            denied("changed dependency")
        finally:
            path.write_bytes(saved)
    clipped = project/"clip.ydlp"
    (project/broken.name).write_bytes(bad)
    cli(*bind,"import",project/broken.name,932,policy,clipped)
    clip_token = cli(*bind,"retime-preview",clipped,plan)["token"]
    reject("mesh crosses depth clip plane",project=clipped,approval=clip_token,
           destination=project/"interrupted",select=out/"clip-frames.json",prefix=bind)
    changed = project/"accepted.ydlp"
    cli("retime-apply",base,plan,approval,changed,error="explicit PMX")
    assert not changed.exists()
    assert cli(*bind,"retime-apply",base,plan,approval,changed)==proposal
    cli("info",changed,error="explicit PMX")
    assert cli(*bind,"info",changed)["revision"]==approval
    assert all(library.name.encode() not in path.read_bytes() for path in project.rglob("*") if path.is_file())
    final = files()
    assert all(final[k]==v for k,v in current.items())
    print("PASS fresh binding for approval and reopen, protected prior review and dependencies",flush=True)

    # The review must recompute protected candidates (contact/support, surface, and both together) with fresh bindings.
    def guarded_foot(bone):
        return dict(maxFrames=100,windows=[dict(actor=7,start=96,end=113,foot=bone,slideBudget=0)])

    group = dict(actor=7,faces=[0],sha256=hashlib.sha256(pmx.read_bytes()).hexdigest().upper())
    def guarded_surface(other):
        return dict(start=116,end=121,left=group,right=dict(group,actor=other),
                    maxPairs=100,maxVertices=100000)

    def check_protected(tag, extra, fail_error=None):
        req = dict(read(plan), **extra)
        path = save(tag, req)
        accepted = cli(*bind,"retime-preview",base,path)
        if fail_error:
            assert accepted["token"] is None
            reject(fail_error,project=base,request=path,approval=approval,
                   destination=project/"invalid",prefix=bind)
            return accepted
        ticket = accepted["token"]
        assert ticket and ticket!=approval
        reject("stale preview",project=base,request=path,approval=approval,
               destination=project/"invalid",prefix=bind)
        dest = project/tag
        assert cli(*bind,"retime-compare",base,path,ticket,dest,selection)==accepted
        assert read(dest/"mapping.json")==dict(read(result/"mapping.json"),token=ticket)
        for item in result.iterdir():
            if item.name!="mapping.json":
                assert item.read_bytes()==(dest/item.name).read_bytes()
        return accepted

    foot_ok = check_protected("guarded-foot", dict(protection=guarded_foot("m7/b0")))
    assert foot_ok["report"]["protection"]["passed"] and "surface" not in foot_ok["report"]
    check_protected("conflict-foot", dict(protection=guarded_foot("m7/b3")), "timing protection failed")

    surf_ok = check_protected("guarded-surface", dict(surface=guarded_surface(19)))
    assert surf_ok["report"]["surface"]["passed"] and "protection" not in surf_ok["report"]
    check_protected("conflict-surface", dict(surface=guarded_surface(7)), "timing surface protection failed")

    both_ok = check_protected("guarded-both", dict(protection=guarded_foot("m7/b0"), surface=guarded_surface(19)))
    assert both_ok["report"]["protection"]["passed"] and both_ok["report"]["surface"]["passed"]
    assert len({approval, foot_ok["token"], surf_ok["token"], both_ok["token"]}) == 4
    reject("stale preview",project=base,request=out/"guarded-both.json",approval=foot_ok["token"],
           destination=project/"invalid",prefix=bind)
    reject("stale preview",project=base,request=out/"guarded-both.json",approval=surf_ok["token"],
           destination=project/"invalid",prefix=bind)
    check_protected("conflict-both-foot", dict(protection=guarded_foot("m7/b3"), surface=guarded_surface(19)),
                    "timing protection failed")
    check_protected("conflict-both-surface", dict(protection=guarded_foot("m7/b0"), surface=guarded_surface(7)),
                    "timing surface protection failed")
    check_protected("conflict-both-all", dict(protection=guarded_foot("m7/b3"), surface=guarded_surface(7)),
                    "timing protection failed")
    print("PASS protected external event review (foot, surface and combined) preserves pairs and blocks failures",flush=True)


external_review()
