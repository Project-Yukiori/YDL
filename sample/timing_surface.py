"""Compare exact PMM surface evidence against simple authored world-space triangles."""
import hashlib
import json
import math
from pathlib import Path
from struct import pack, pack_into
import subprocess
import sys
from pmm.rig import bitmap, integer, model, text

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()
faces = {}


def geometry(vertices, materials, mouth):
    base = [(0,0,0),(2,0,0),(0,2,0)]
    blade = [(.25,.25,-.5),(.25,1,.5),(1,.25,.5)]

    def triangle(name, points, bone=0, adjacent=False):
        i = len(vertices)
        faces[name] = sum(len(m[2]) for m in materials)//3
        vertices.extend(pack("<8fBBf",x,y,z,0,0,-1,0,0,0,bone,1) for x,y,z in points)
        materials.append((name,(.4,.5,.6),[i-3 if adjacent else i,i+1,i+2]))

    triangle("base",base)
    triangle("neighbor",blade,adjacent=True)
    triangle("moving",blade,1)
    triangle("old",blade)
    triangle("flat",[(0,0,0),(1,0,0),(2,0,0)])
    triangle("invisible",blade)
    triangle("coincident",base)
    triangle("touch",[(0,0,0),(.25,1,.5),(1,.25,.5)])
    triangle("near",[(x,y,.00001) for x,y,z in base])
    triangle("other",[(x-.68,y,z) for x,y,z in blade])
    return integer(1)+text("笑い")+text("")+pack("<BBiB3f",3,1,1,mouth,0,.32,0)


def cli(*args,error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"],(args,p.stderr)
        print("PASS reject",error,flush=True)
        return
    assert p.returncode==0,(args,p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def save(name,data):
    path = out/(name+".json")
    path.write_text(json.dumps(data,indent=2),encoding="utf-8")
    return path


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


pmx = model(blend=geometry)
transparent = text("invisible")+text("")+pack("<3f",.4,.5,.6)
assert pmx.count(transparent)==1
(out/"actor.pmx").write_bytes(pmx.replace(transparent+pack("<f",1),transparent+pack("<f",0)))
(out/"white.bmp").write_bytes(bitmap((255,255,255)))
for asset in ["table.x","grip.x","marker.x"]:
    (out/asset).write_text("xof 0303txt 0032\nMesh Blade { 3; 1.455;-8.79;-0.31;, 1.455;-8.04;0.69;, 2.205;-8.79;0.69;; 1; 3;0,1,2;; }\n",encoding="ascii")
scope = dict(actor=7,start=0,end=76,tracks=["m7/b1"],cuts=[19],
             locks=[dict(track="m19/b1",start=16,end=21,pin="relative")])
policy = save("scope",scope)


def fixture(name,command,keys):
    seed = out/(name+"-seed.pmm")
    cli(command,seed)
    inventory = cli("inspect",seed,932)["timing"]
    data = bytearray(seed.read_bytes())
    lane = next(t for t in inventory["tracks"] if t["track"]=="m7/b1")
    for k in lane["keys"]:
        if k["frame"] in keys:
            pack_into("<5f",data,k["offset"]+40,keys[k["frame"]],0,0,0,1)
    file = out/(name+".pmm")
    file.write_bytes(data)
    book = file.with_suffix(".ydlp")
    cli("import",file,932,policy,book)
    return book,inventory


book,inventory = fixture("take","camera-sample",{16:-1,17:-1,18:1,19:1,20:1,21:1})
actor = digest(out/"actor.pmx")


def group(name,who=7):
    return dict(actor=who,sha256=actor,faces=[faces[name]])


def plan(right,start=16,end=21,**extra):
    surface = dict(start=start,end=end,left=group("base"),right=right,maxPairs=100,maxVertices=100000)
    surface.update(extra)
    return dict(speed=[1,2],surface=surface)


def reject(project,request,error,token="bad"):
    before = {p:p.read_bytes() for p in out.iterdir()}
    cli("retime-apply",project,request,token,out/"blocked.ydlp",error=error)
    assert before=={p:p.read_bytes() for p in out.iterdir()}


def review(name,request,project=book,allowed=False):
    path = save(name,request)
    result = cli("retime-preview",project,path)
    save(name+"-review",result)
    surface = result["report"]["surface"]
    assert bool(result["token"])==surface["passed"]==allowed
    assert surface["pairCount"]==sum(surface[k]["tested"]+surface[k]["unknown"] for k in ("original","updated"))
    if not allowed:
        reject(project,path,"timing surface protection failed")
    return result,surface


def point(v):
    return [v[k] for k in "xyz"]


def segment(hit):
    # The base is in Z=0. The crossing edges meet that plane at their midpoints.
    assert hit["state"]=="cross"
    ends = sorted([point(hit["from"]),point(hit["to"])])
    for actual,want in zip(ends,[[-.75,.625,0],[-.375,.25,0]]):
        assert math.dist(actual,want)<.00001,(actual,want)


_,s = review("inserted",plan(group("moving")))
assert s["original"]["apart"]==5 and s["updated"]["apart"]==9
assert s["updated"]["cross"]==1
assert [(r["frame"],r["target"]) for r in s["mapping"]]==[(16,32),(17,34),(18,36),(19,39),(20,40)]
assert s["mapping"][3]["error"]["cutAdjustment"]==1
row = next(r for r in s["updated"]["samples"] if r["frame"]==35)
segment(row["pairs"][0]["hit"])
assert s["differences"][3]["change"]=="inserted" and s["differences"][3]["frame"] is None
print("PASS only the added integer frame crosses, exact segment and hard cut",flush=True)

for name,state in [("invisible","hidden"),("neighbor","adjacent"),("coincident","boundary-or-coplanar"),
                   ("touch","boundary-or-coplanar"),("flat","degenerate-or-thin")]:
    _,s = review(name,plan(group(name)))
    for key in ["original","updated"]:
        assert all(r["pairs"][0]["hit"]["state"]==state for r in s[key]["samples"])
    assert s["differences"][0]["change"]=="unknown"
    print("PASS unknown",name,flush=True)

# Mixed coverage must not turn into a pass on the strength of a separated pair.
mixed = dict(group("near"),faces=[faces[n] for n in ("near","moving","base")])
_,multi = review("mixed",plan(mixed))
assert multi["pairCount"]==45
assert (multi["original"]["apart"],multi["original"]["unknown"])==(10,5)
assert (multi["updated"]["apart"],multi["updated"]["cross"],multi["updated"]["unknown"])==(19,1,10)
hits = next(r for r in multi["updated"]["samples"] if r["frame"]==35)["pairs"]
assert [p["b"] for p in hits]==mixed["faces"]
assert [p["hit"]["state"] for p in hits]==["apart","cross","adjacent"]
segment(hits[1]["hit"])
print("PASS ordered pairs retain separated, intersecting and identical faces",flush=True)

_,old = review("existing",plan(group("old")))
assert old["differences"][0]["change"]=="existing"
segment(old["original"]["samples"][0]["pairs"][0]["hit"])
_,other = review("second",plan(group("other",19),16,18))
segment(other["updated"]["samples"][0]["pairs"][0]["hit"])
_,hidden = review("hidden",plan(group("other",19),13,16))
assert hidden["original"]["unknown"]==3 and hidden["updated"]["unknown"]==6
prop = dict(accessory=2,sha256=digest(out/"table.x"),faces=[0])
_,table = review("table",plan(prop))
segment(table["updated"]["samples"][0]["pairs"][0]["hit"])
_,gap = review("prop-hidden",plan(dict(prop,accessory=8),27,28))
assert gap["original"]["unknown"]==1 and gap["updated"]["unknown"]==2
print("PASS existing, second actor, accessory and missing geometry on both timelines",flush=True)

# Sparse segment [20,25] stretches to [20,28]. At frame 22 the interpolation fraction
# changes from 2/5 to 2/8. Each offset isolates one direction of the change.
for label,z in [("appeared",-1),("cleared",-2)]:
    project,_ = fixture(label,"sample",{20:z,25:z+5})
    local = dict(plan(group("moving"),21,25),start=22,end=26)
    _,s = review(label,local,project)
    assert any(d["frame"]==22 and d["target"]==22 and d["change"]==label for d in s["differences"])
    print("PASS comparable mapped pair",label,flush=True)

compressed = dict(plan(group("near"),25,30),speed=[2,1],start=25,end=30)
_,s = review("merged",compressed,project)
assert any(d["change"]=="many-to-one" for d in s["differences"])

near = plan(group("near"))
result,s = review("near",near,allowed=True)
assert s["original"]["apart"]==5 and s["updated"]["apart"]==10
plain = cli("retime-preview",book,save("plain",dict(speed=[1,2])))
assert "surface" not in plain["report"] and plain["pmOut"]==result["pmOut"]
reject(book,out/"near.json","stale preview",plain["token"])
copy = out/"accepted.ydlp"
assert cli("retime-apply",book,out/"near.json",result["token"],copy)==result
assert cli("info",copy)["revision"]==result["token"]
native = out/"copy.pmm"
assert cli("export",copy,native)==cli("inspect",native,932)
expected = bytearray(book.with_suffix(".pmm").read_bytes())
for lane in inventory["tracks"]:
    for key in lane["keys"][1:]:
        f = key["frame"]
        pack_into("<i",expected,key["offset"]+4,39 if f==19 else 2*f)
for m in inventory["markers"]:
    if m["active"]:
        f = m["frame"]
        pack_into("<i",expected,m["offset"],39 if f==19 else 2*f)
assert native.read_bytes()==expected
undo = out/"undo.ydlp"
cli("undo",copy,result["token"],undo)
assert undo.read_bytes()==book.read_bytes()
print("PASS close but apart, protected approval, exact native changes and undo",flush=True)
changed = json.loads(copy.read_bytes())
changed["history"][-1]["surface"]["right"] = group("moving")
(out/"changed.ydlp").write_text(json.dumps(changed),encoding="utf-8")
cli("info",out/"changed.ydlp",error="timing surface protection failed")
for name,q,error in [
    ("object",plan(group("near",44)),"stale surface actor"),
    ("digest",plan(dict(group("near"),sha256="bad")),"stale surface actor"),
    ("prop",plan(dict(prop,sha256="bad")),"stale surface accessory"),
    ("scope-invalid",plan(group("near"),left=group("base",19)),"outside selected actor"),
    ("face",plan(dict(group("near"),faces=[99999])),"invalid PMX surface face"),
    ("duplicate",plan(dict(group("near"),faces=[0,0])),"duplicate surface faces"),
    ("pairs",plan(group("near"),maxPairs=14),"surface pair budget"),
    ("vertices",plan(group("near"),maxVertices=1),"surface vertex budget")]:
    reject(book,save(name,q),error)
