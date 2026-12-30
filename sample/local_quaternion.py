"""Local PMM 0002 rotation, independent byte, interpolation and FK oracles."""
import json
import math
from pathlib import Path
from struct import pack, pack_into, unpack_from
import subprocess
import sys
from pmm.rig import bitmap, model, text

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2]).resolve()
out.mkdir()
lib = out/"library"
lib.mkdir()
pmx = lib/"actor.pmx"
pmx.write_bytes(model())
(lib/"white.bmp").write_bytes(bitmap((255, 255, 255)))
(out/"marker.x").write_text("xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n", "ascii")
bind = []


def cli(*args, error=None, selected=True):
    prefix = bind if selected else []
    if error:
        before = {p:p.read_bytes() for p in out.rglob("*") if p.is_file()}
    p = subprocess.run(["dotnet", dll, *map(str, [*prefix, *args])], capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args, p.stderr[:300])
        assert before == {p:p.read_bytes() for p in out.rglob("*") if p.is_file()}
    else:
        assert p.returncode == 0, (args, p.stderr[:300])
        return json.loads(p.stdout) if p.stdout else None


def save(name, value):
    path = out/(name+".json")
    path.write_text(json.dumps(value), "utf-8")
    return path


def mul(a, b):
    x,y,z,w = a
    i,j,k,r = b
    return (w*i+x*r+y*k-z*j, w*j-x*k+y*r+z*i, w*k+x*j-y*i+z*r, w*r-x*i-y*j-z*k)


def rotate(q, xyz):
    return mul(mul(q, (*xyz, 0)), (-q[0],-q[1],-q[2],q[3]))[:3]


def slerp(a, b, t):
    angle = math.acos(sum(x*y for x,y in zip(a,b)))
    return [(math.sin((1-t)*angle)*x + math.sin(t*angle)*y)/math.sin(angle) for x,y in zip(a,b)]


def close(actual, expected):
    assert math.dist(actual, expected) < 2e-5, (actual, expected)


def orientation(actual, expected):
    if sum(x*y for x,y in zip(actual, expected)) < 0:
        expected = [-x for x in expected]
    close(actual, expected)


source = out/"scene.pmm"
cli("sample", source)
raw = bytearray(source.read_bytes())
# First actor, six 58-byte initial keys followed by count and 62-byte extra keys.
first = raw.index(pack("<4i",10,20,1,11))
assert unpack_from("<i",raw,first-4)[0] == 23
root = first-4-6*58
assert unpack_from("<3i",raw,root) == (0,0,0)
parent = (math.sin(math.pi/12),0,0,math.cos(math.pi/12))
pack_into("<4f",raw,root+40,*parent)
offset = first+2*62+44
assert unpack_from("<4i",raw,offset-44) == (12,30,11,13)
old = [.5,.5,-.5,.5]
goal = [.5,-.5,-.5,.5]
pack_into("<4f",raw,offset,*old)
source.write_bytes(raw)
for actor in cli("assets",source,932)["actors"]:
    bind.extend(["--pmx", actor["index"], actor["record"], pmx])
track = "m7/b1"
scope = dict(actor=7, start=26, end=35, tracks=[track], locks=[])
book = out/"base.ydlp"
cli("import",source,932,save("scope",scope),book)
edit = dict(track=track,frame=30,action="localQuaternion",values=goal)
patch = save("edit",[edit])
report = cli("preview",book,patch)
change, = report["changes"]
assert change["impact"] == [26,35] and change["offset"] == offset
assert change["targetFrame"] == 30 and change["objectIndex"] == 12
assert change["before"] == old and change["after"] == goal
approved = report["token"]
edited = out/"edited.ydlp"
cli("apply",book,patch,approved,edited)
assert str(lib).encode() not in edited.read_bytes()
assert cli("info",edited)["revision"] == approved
expected = raw[:offset]+pack("<4f",*goal)+raw[offset+16:]
native = out/"edited.pmm"
cli("export",edited,native)
assert native.read_bytes() == expected and source.read_bytes() == raw
copy = out/"copy.ydlp"
cli("import",native,932,out/"scope.json",copy)
print("PASS native XYZW offset, scope, exact PMM bytes and reimport",flush=True)


def poses(project, actor):
    tracks = [f"m{actor}/b{i}" for i in (0,1,2)]
    query = dict(actor=actor,tracks=tracks,start=25,end=36,detail=True,verifyFrames=[25,28,30,32,35])
    result = cli("observe",project,save("request",query))
    assert result["verified"] == [dict(frame=f,equal=True) for f in query["verifyFrames"]]
    return {row["track"]:[p["pose"] for p in row["samples"]] for row in result["traces"]}


before = poses(book,7)
after = poses(edited,7)
assert after == poses(copy,7) and poses(book,19) == poses(edited,19)
assert before["m7/b0"] == after["m7/b0"]
for rows, key in [(before, old), (after, goal)]:
    for i in range(11):
        left = (0,0,math.sin(math.radians(-5)),math.cos(math.radians(-5)))
        right = (0,0,math.sin(math.radians(-6)),math.cos(math.radians(-6)))
        local = slerp(left,key,i/5) if i<=5 else slerp(key,right,(i-5)/5)
        world = mul(parent,local)
        arm = rows[track][i]
        elbow = rows["m7/b2"][i]
        orientation(arm["local"]["rotation"],local)
        orientation(arm["world"]["rotation"],world)
        orientation(elbow["world"]["rotation"],world)
        pivot = [x+y for x,y in zip((-2.7,0,0), rotate(parent,(-1.205,13,0)))]
        close(arm["world"]["position"],pivot)
        close(elbow["world"]["position"],[x+y for x,y in zip(pivot,rotate(world,(0,-1.5,0)))])
        assert (before[track][i] == after[track][i]) == (i in (0,10))
print("PASS noncommuting parent, arm and elbow FK, both interpolation segments and untouched twin",flush=True)


negative = save("negative",[dict(edit,values=[-x for x in goal])])
opposite = cli("preview",book,negative)
assert opposite["pmOut"] == report["pmOut"] and opposite["changes"] == report["changes"]
blocked = out/"blocked.ydlp"
cli("apply",book,negative,approved,blocked,error="stale preview")
cli("apply",book,patch,"wrong",blocked,error="stale preview")
cli("preview",book,patch,selected=False,error="explicit PMX")
cli("apply",book,patch,approved,blocked,selected=False,error="explicit PMX")
cli("export",edited,out/"blocked.pmm",selected=False,error="explicit PMX")
cli("apply",book,patch,approved,edited,error="exists")
second = save("second",[dict(edit,values=[.5,-.5,.5,.5])])
token2 = cli("preview",edited,second)["token"]
cli("apply",edited,second,approved,blocked,error="stale preview")
twice = out/"twice.ydlp"
cli("apply",edited,second,token2,twice)
one = out/"one.ydlp"
zero = out/"zero.ydlp"
cli("undo",twice,token2,one)
cli("undo",one,approved,zero)
assert one.read_bytes() == edited.read_bytes() and zero.read_bytes() == book.read_bytes()
cli("export",zero,out/"original.pmm")
assert (out/"original.pmm").read_bytes() == raw
print("PASS double cover, exact approval, external selection on each command, reopen and two undos",flush=True)


def reject(edits, message, project=book):
    path = save("invalid",edits)
    cli("preview",project,path,error=message)
    cli("apply",project,path,approved,blocked,error=message)


for values, error in [([0]*4,"unit quaternion"), ([0,0,0,2],"unit quaternion"),
                      ([1e100,0,0,1],"unit quaternion"), ([0,0,1],"arity"),
                      (old,"unchanged"), ([-x for x in old],"unchanged"),
                      ([1,0,0,1e-7],"half turn"), ([-.5,-.5,-.5,.5],"half turn"),
                      ([0,0,1,0],"half turn")]:
    reject([dict(edit,values=values)],error)
bad = out/"invalid.json"
bad.write_text(patch.read_text("utf-8").replace("0.5","1e999",1),"utf-8")
cli("preview",book,bad,error="unit quaternion")
for action in ("turnZ","hingeX","hingeY","hingeZ","localQuaternion"):
    reject([edit,dict(edit,action=action,values=[5])],"duplicate edit")
reject([dict(edit,track="m19/b1")],"outside selection")
for f in (0,31,75):
    reject([dict(edit,frame=f)],"interior key")
print("PASS invalid magnitude, half turns, sign-only changes, channel conflicts and unselected keys",flush=True)


def branch(name, **changes):
    dest = out/(name+".ydlp")
    cli("import",source,932,save(name,dict(scope,**changes)),dest)
    return dest


for start,end in ((27,35),(26,34)):
    reject([edit],"interpolation outside selection",branch("window"+str(start),start=start,end=end))
for f in (26,34):
    reject([edit],"manual lock",branch("lock"+str(f),locks=[dict(track=track,start=f,end=f+1)]))
wide = branch("wide",end=40)
adjacent = dict(edit,frame=35,values=[-.5,.5,-.5,.5])
cli("preview",wide,save("alone",[adjacent]))
reject([edit,adjacent],"ambiguous rotation arc",wide)
reject([adjacent,edit],"ambiguous rotation arc",wide)
print("PASS both lock edges, both scope edges and final adjacent arc in either edit order",flush=True)

# Replace only the self-authored library entry, then create matching fresh projects.
base = model()
arm = text("右腕")+text("")+pack("<3fbiH3f",-1.205,13,0,0,0,26,0,-1,0)
assert base.count(arm)==1
for label,flags,axis in [("fixed",26+1024,pack("<3f",0,0,1)), ("disabled",24,b"")]:
    pmx.write_bytes(base.replace(arm,arm[:-14]+pack("<H",flags)+arm[-12:]+axis))
    cli("apply",book,patch,approved,blocked,error="dependency")
    reject([edit],"unsupported local rotation controls",branch(label))
ik = model(timing=True)
link = pack("<bifibB",3,8,.25,1,2,0)
assert ik.count(link) == 1
limited = pack("<bifibB6f",3,8,.25,1,1,1,-.1,-.1,-.1,.1,.1,.1)
pmx.write_bytes(ik.replace(link,limited))
reject([edit],"IK controlled bone",branch("limited"))
pmx.write_bytes(base)
assert cli("info",edited)["revision"] == approved
print("PASS fixed axis, IK limits, disabled rotation, replaced binding and original data retained",flush=True)
