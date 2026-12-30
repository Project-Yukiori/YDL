"""Compare PMM seam proposals with independent Bezier inversion and a byte oracle."""
import json
from pathlib import Path
import struct
import subprocess
import sys
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()
bone = "m7/b1"
linear = [20,20,107,107]
left = [20,20,95,111]
right = [32,48,107,107]


def ok(label):
    print("PASS", label, flush=True)


def cli(*args, error=None):
    process = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert process.returncode == 1 and error in json.loads(process.stderr)["error"], (args,process.stderr)
        ok("reject "+error)
        return
    assert process.returncode == 0, (args,process.stderr)
    return json.loads(process.stdout) if process.stdout else None


def save(name, data):
    path = out/(name+".json")
    path.write_text(json.dumps(data,indent=2),encoding="utf-8")
    return path


(out/"actor.pmx").write_bytes(model())
(out/"white.bmp").write_bytes(bitmap((255,255,255)))
(out/"marker.x").write_text("xof 0303txt 0032\nMesh M { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n",encoding="ascii")
source = out/"source.pmm"
cli("sample",source)
inventory = cli("inspect",source,932)["timing"]
offset = {(t["track"],k["frame"]):k["offset"] for t in inventory["tracks"] for k in t["keys"]}
scope = dict(actor=7,start=0,end=76,tracks=[bone,"camera","m7/f0"],
             locks=[dict(track="m7/b4",start=0,end=76),dict(track="m19/b1",start=0,end=76)])
target = dict(frame=30,velocity=.125,tolerance=.00001,maxSpeed=.4,maxDeviation=.5,maxEdgeChange=.25,maxSamples=100)


def project(name, incoming=left, outgoing=right, values=(0,.625,1.25), cut=False, rules=scope):
    data = bytearray(source.read_bytes())
    for frame,x,curve in zip([25,30,35],values,[linear,incoming,outgoing]):
        pos = offset[bone,frame]
        struct.pack_into("<f", data,pos+32,x)
        data[pos+16:pos+20] = bytes(curve)
    if not cut:
        for old,frame,value,curve in [(19,8,-20,linear),(20,20,-21.5,left),(52,36,-23.5,right)]:
            pos = offset["camera",old]
            struct.pack_into("<i",data,pos+4,frame)
            struct.pack_into("<f",data,pos+16,value)
            data[pos+68:pos+72] = bytes(curve)
    if name=="edge-cut":
        struct.pack_into("<i",data,offset["camera",75]+4,37)
    if name=="parented":
        struct.pack_into("<ii",data,offset["camera",20]+44,7,1)
    path = out/(name+".pmm")
    path.write_bytes(data)
    book = path.with_suffix(".ydlp")
    cli("import",path,932,save(name+"-scope",rules),book)
    return book


def ask(book, label, track=bone, goal=target, error=None, **change):
    q = dict(actor=7,track=track,start=0,end=76,revision=cli("info",book)["revision"],goal=goal)
    q.update(change)
    path = save(label+"-request",q)
    before = {p:p.read_bytes() for p in out.iterdir()}
    r = cli("seam",book,path,error=error)
    assert before == {p:p.read_bytes() for p in out.iterdir()}
    if r:
        save(label+"-review",r)
    return r


def joint(report, frame):
    return next(j for j in report["joints"] if j["frame"]==frame)


def at(side, f):
    x,y,u,v = [n/127 for n in side["controls"]]
    ratio = (f-side["start"])/side["frames"]
    def cubic(a,b,t):
        return ((1+3*a-3*b)*t*t+3*(b-2*a)*t+3*a)*t
    lo,hi = 0.,1.
    for _ in range(60):
        t = (lo+hi)/2
        if cubic(x,u,t)<ratio:
            lo = t
        else:
            hi = t
    return side["from"]+(side["to"]-side["from"])*cubic(y,v,t)


def verify(report, name, frame, track, positions):
    j = joint(report,frame)
    assert j["left"]["controls"]==left and j["right"]["controls"]==right
    mean = j["left"]["mean"]
    assert mean == j["right"]["mean"] == (.125 if track==bone else -.125)
    assert j["left"]["tangent"]==.5*mean and j["right"]["tangent"]==1.5*mean
    assert j["tangentJump"]==mean and abs(j["stepJump"])>.01
    proposal = report["proposal"]
    assert len(proposal["edits"])==2
    assert proposal["next"]["tangentJump"]==0 and abs(proposal["next"]["stepJump"])<.00001
    for row in proposal["rows"]:
        f = row["frame"]
        side = j["left" if f<=frame else "right"]
        assert abs(row["before"]-at(side,f)) < .00001
        assert abs(row["after"]-(side["from"]+(f-side["start"])*mean)) < .00001
    edits = save(name+"-edits",proposal["edits"])
    review = cli("preview",book,edits)
    assert review["pmOut"]==proposal["pmOut"] and review["changes"]==proposal["changes"]
    copy = out/(name+"-copy.ydlp")
    cli("apply",book,edits,"stale",copy,error="stale preview")
    assert not copy.exists()
    assert cli("apply",book,edits,review["token"],copy)==review
    assert cli("info",copy)["revision"]==review["token"]
    native = copy.with_suffix(".pmm")
    assert cli("export",copy,native)==cli("inspect",native,932)
    expected = bytearray(book.with_suffix(".pmm").read_bytes())
    expected[positions[0]]=95
    expected[positions[1]]=32
    assert native.read_bytes()==expected
    after = ask(copy,name+"-after",track,None)
    assert joint(after,frame)==proposal["next"]
    restored = out/(name+"-restored.ydlp")
    cli("undo",copy,review["token"],restored)
    assert restored.read_bytes()==book.read_bytes()
    ok(name+" tangents, half-frame inversion, ordinary preview, byte-exact native export and undo")


book = project("twins")
original = cli("diagnose",book)
arm = ask(book,"arm")
verify(arm,"arm",30,bone,[offset[bone,30]+19,offset[bone,35]+17])
camera = ask(book,"push","camera",dict(target,frame=20,velocity=-.125))
verify(camera,"push",20,"camera",[offset["camera",20]+71,offset["camera",52]+69])
assert joint(camera,20)["left"]["frames"]==12 and joint(camera,20)["right"]["frames"]==16
assert cli("diagnose",book)==original
ok("unequal time scale, signed camera push and legacy diagnose")
scan = ask(book,"scan",goal=None,start=30,end=31)
assert scan["proposal"] is None and scan["joints"]==[joint(arm,30)]
assert joint(arm,51)["keep"]=="adjacent keys"
ok("diagnostic window alone never authorizes smoothing")

for name,inc,outgoing,values,reason in [
    ("linear",linear,linear,(0,.625,1.25),"already matched"),
    ("ease",[20,20,95,127],[32,0,107,107],(0,.625,1.25),"stop or start"),
    ("hold",left,right,(0,.625,.625),"hold"),
    ("flick",left,right,(0,.625,0),"reversal"),
    ("repeat",[20,10,127,127],right,(0,.625,1.25),"singular endpoint"),
    ("vertical",[20,10,127,126],right,(0,.625,1.25),"singular endpoint")]:
    r = ask(project(name,inc,outgoing,values),name)
    j = joint(r,30)
    assert r["proposal"] is None and j["keep"]==reason
    if name=="repeat":
        assert j["left"]["tangent"]==.125*117/107
    if name=="vertical":
        assert j["left"]["tangent"] is None
    ok(name+" remains untouched")

cuts = ask(project("cut",cut=True,rules=dict(scope,cuts=[19])),"cut","camera",dict(target,frame=20))
assert cuts["proposal"] is None and all(joint(cuts,f)["keep"]=="camera cut" for f in (19,20))
assert joint(cuts,20)["left"]["tangent"] is None
ok("both sides of adjacent camera cut")
for name,rules,reason in [("edge-cut",dict(scope,cuts=[36]),"declared cut"),
                          ("parented",scope,"parented camera distance unused")]:
    r = ask(project(name,rules=rules),name,"camera",dict(target,frame=20,velocity=-.125))
    assert r["proposal"] is None and joint(r,20)["keep"]==reason
    ok(name+" protected")
for name,change,reason in [
    ("fast",dict(maxSpeed=.15),"speed guard"),("protect",dict(maxDeviation=0),"deviation guard"),
    ("edge",dict(maxEdgeChange=0),"deviation guard"),("reverse",dict(velocity=-.125),"direction change"),
    ("quantized",dict(velocity=.124),"insufficient improvement")]:
    r = ask(book,name,goal=dict(target,**change))
    assert r["proposal"]==dict(reason=reason,edits=[]),r["proposal"]
    ok(name+" retains original")
locked = project("locked",rules=dict(scope,locks=[dict(track=bone,start=28,end=29)]))
ask(locked,"locked",error="manual lock")
ask(book,"outside",start=26,error="seam segments outside window")
ask(book,"other",track="m19/b1",error="outside seam selection")
ask(book,"wrong",actor=19,error="outside seam selection")
ask(book,"stale",revision="old",error="stale seam revision")
ask(book,"budget",goal=dict(target,maxSamples=20),error="seam sample budget")
ask(book,"morph",track="m7/f0",error="expected bone or camera distance")

# Verify explicit external PMX selection works with seam and refuses unbound calls.
lib = out/"external-lib"
lib.mkdir()
ext_pmx = (lib/"twin.pmx").resolve()
ext_pmx.write_bytes(model())
(lib/"white.bmp").write_bytes(bitmap((255,255,255)))
ext_dir = out/"external-proj"
ext_dir.mkdir()
ext_pmm = ext_dir/"twins.pmm"
ext_pmm.write_bytes((out/"twins.pmm").read_bytes())
(ext_dir/"marker.x").write_bytes((out/"marker.x").read_bytes())
records = [a["record"] for a in cli("assets",ext_pmm,932)["actors"]]
bind = ["--pmx",7,records[0],ext_pmx,"--pmx",19,records[1],ext_pmx]
ext_book = ext_dir/"twins.ydlp"
cli(*bind,"import",ext_pmm,932,out/"twins-scope.json",ext_book)
ext_req = save("ext-arm-request",dict(actor=7,track=bone,start=0,end=76,
                                      revision=cli(*bind,"info",ext_book)["revision"],goal=target))
ext_report = cli(*bind,"seam",ext_book,ext_req)
assert ext_report["joints"] == arm["joints"] and ext_report["proposal"]["edits"] == arm["proposal"]["edits"]
cli("seam",ext_book,ext_req,error="explicit PMX")
ok("external PMX seam parity and missing selection refusal")
