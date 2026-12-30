"""Independent signed-axis, projected point and same-position PMM observations."""
from pathlib import Path
from struct import pack_into
import hashlib
import json
import math
import subprocess
import sys
from pmm.rig import model, bitmap

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()


def cli(*args, error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args,p.stderr)
        print("PASS reject",error,flush=True)
        return
    assert p.returncode == 0, (args,p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def save(name,value):
    path = out/(name+".json")
    path.write_text(json.dumps(value,indent=2),encoding="utf-8")
    return path


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def close(a,b):
    assert math.isclose(a,b,abs_tol=1e-5), (a,b)


origin, x, y, front = [0,0,0],[1,0,0],[0,1,0],[0,0,-1]
panel = """xof 0303txt 0032
Mesh Plane { 4; -2;.5;-2;, -2;.5;2;, 2;.5;2;, 2;.5;-2;; 2; 3;0,1,2;,3;0,2,3;; }
"""
wall = """xof 0303txt 0032
Mesh Panel { 4; -2;-2;-3;, -2;4;-3;, 2;4;-3;, 2;-2;-3;; 2; 3;0,1,2;,3;0,2,3;; }
"""


def scene(name,rear=False,blocked=False):
    folder = out/name
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(model())
    (folder/"white.bmp").write_bytes(bitmap((255,255,255)))
    (folder/"table.x").write_text(wall if blocked else panel,encoding="ascii")
    (folder/"grip.x").write_text(panel,encoding="ascii")
    take = folder/"scene.pmm"
    cli("contact-sample",take)
    tracks = cli("inspect",take,932)["timing"]["tracks"]
    offset = {(t["track"],k["frame"]):k["offset"] for t in tracks for k in t["keys"]}
    data = bytearray(take.read_bytes())
    def turn(actor,frame,axis,degrees):
        a = math.radians(degrees)/2
        pack_into("<4f",data,offset[f"m{actor}/b3",frame]+44,
                  *(math.sin(a)*v for v in axis),math.cos(a))
    for f,axis,angle in [(17,y,90),(18,y,-90),(19,x,180),(20,y,180)]:
        turn(7,f,axis,angle)
    # Two identical support points with opposite local down directions.
    for f in (4,5):
        pack_into("<f",data,offset["m7/b3",f]+36,-.56)
    turn(7,5,[0,0,1],180)
    turn(19,32,y,90)
    turn(7,22,x,.001)
    turn(7,23,x,60)
    turn(7,24,y,60)
    if rear:
        pack_into("<f",data,offset["camera",0]+32,math.pi)
    take.write_bytes(data)
    book = folder/"take.ydlp"
    cli("import",take,932,save(name+"-scope",dict(actor=7,start=0,end=49,tracks=["m7/b3"],
        locks=[dict(track="m7/b3",start=16,end=21)])),book)
    return book


book = scene("front")
sha = digest(book.parent/"actor.pmx")
goal = dict(frame="world",point=[-2.205,10.1,0])
aim = dict(frame="world",point=origin,axis=front)
base = dict(modelSha256=sha,source="m7/b3",point=origin,target=goal,facing=aim,
            axis=front,twistAxis=y,vertices=[60,64,68])


def observe(name,query,start=16,end=21,project=book,actor=7,contact=None,error=None):
    files = {p:p.read_bytes() for p in project.parent.iterdir()}
    spec = dict(actor=actor,tracks=[f"m{actor}/b3"],start=start,end=end,
                verifyFrames=list(range(start,end)),detail=True,
                poseIntent=dict({"revision":digest(project)},**query))
    if contact:
        spec["contact"] = contact
    data = cli("observe",project,save(name+"-request",spec),error=error)
    assert files == {p:p.read_bytes() for p in project.parent.iterdir()}
    if not error:
        save(name,data)
        assert all(v["equal"] for v in data["observation"]["verified"])
        assert data["observation"]["locks"]==json.loads(project.read_bytes())["scope"]["locks"]
        return data["poseIntent"]


wave = observe("wave",dict(base,intent="present surface",limits=dict(position=.00001,
    facingDegrees=30,jointStepDegrees=120,clearRays=True)))
rows = wave["samples"]
for row,angle in zip(rows,[0,90,90,180,180],strict=True):
    close(row["positionError"],0)
    close(row["facingDegrees"],angle)
    assert row["checks"]["position"] and row["checks"]["facing"]==(angle==0)
close(rows[1]["twistDegrees"],90)
close(rows[2]["twistDegrees"],-90)
close(rows[2]["jointStep"],180)
close(rows[3]["bendDegrees"],180)
assert rows[3]["twistDegrees"] is None
assert wave["intervals"]["facing exceeds limit"]==[dict(start=17,end=21)]
assert wave["parentSlot"]==2
print("PASS wave position, signed twist, half-turn singularity and issue span",flush=True)

# The identity to X step is tiny. At the X to Y transition the dot product
# of the two unit quaternions is cos(30 degrees) squared.
turns = observe("turns",base,21,25)["samples"]
for key in ("jointStep","worldStep"):
    close(turns[1][key],.001)
    close(turns[2][key],59.999)
    close(turns[3][key],math.degrees(2*math.acos(.75)))
    close(rows[2][key],180)
print("PASS near-zero, mixed axes and half-turn by quaternion oracle",flush=True)

side = observe("side",dict(base,intent="deliberately edge-on",facing=dict(aim,axis=[-1,0,0]),
                          limits=dict(facingDegrees=1)),17,18)
assert side["samples"][0]["checks"]=={"facing":True}
assert "facing exceeds limit" not in side["intervals"]
close(side["samples"][0]["facingDegrees"],0)
other = observe("other-axis",dict(base,axis=x),17,18)
close(other["samples"][0]["facingDegrees"],0)
assert "undeclared" in other["judgement"] and not other["samples"][0]["checks"]
print("PASS intentional side pose and alternate calibrated axis",flush=True)

toward = dict(base,facing=dict(frame="camera",point=origin))
a = observe("toward",toward,16,17)["samples"][0]
b = observe("reverse",toward,16,17,scene("rear",rear=True))["samples"][0]
assert a["facingDegrees"] < 10 and b["facingDegrees"] > 170
close(a["cameraDegrees"],a["facingDegrees"])
center = a["anchorFraming"]
assert center["name"]=="anchor" and center["framing"]=="inside"
assert center["visibility"]=="not cast" and not center["hits"]
close(center["margins"][0],.5-.5*2.205/(26*math.tan(math.radians(35)/2)*4/3))
for clear in [rows[0],a]:
    assert clear["view"]["state"]=="available"
    assert [p["name"] for p in clear["view"]["points"]]==["v60","v64","v68"]
    assert all(p["visibility"]=="clear" for p in clear["view"]["points"])
    assert not clear["issues"]
assert rows[0]["checks"]["clearRays"] is True and "clearRays" not in a["checks"]
assert wave["intervals"]["required view blocked"]==[dict(start=17,end=21)]
assert rows[1]["checks"]["clearRays"] is False
assert any(p["visibility"]=="blocked" and any(h["id"]=="m7" and h["state"]=="opaque" for h in p["hits"])
           for p in rows[1]["view"]["points"])
print("PASS internal anchor only frames, clear surface and true self-occlusion",flush=True)

required = dict(toward,intent="read surface",limits=dict(clearRays=True))
for label,spec in [("no-points",required),("no-points-advice",toward)]:
    unselected = dict(spec)
    del unselected["vertices"]
    empty = observe(label,unselected,16,17)["samples"][0]
    assert empty["anchorFraming"]==center and empty["view"]["points"]==[]
    assert empty["view"]["state"]=="unknown" and empty["issues"]==["rays unknown"]
    assert empty["checks"]==({"clearRays":None} if spec is required else {})
print("PASS no selected surface remains unknown with or without a limit",flush=True)

wall = scene("wall",blocked=True)
occluded = observe("occluded",toward,16,17,wall)["samples"][0]
assert len(occluded["view"]["points"])==3
assert occluded["issues"]==["review framing or obstruction"] and not occluded["checks"]
declared = observe("wall-required",required,16,17,wall)["samples"][0]
assert declared["view"]==occluded["view"] and declared["checks"]["clearRays"] is False
assert declared["issues"]==["required view blocked"]
off = observe("offset-anchor",dict(required,point=[100,0,0]),16,17)["samples"][0]
assert off["anchorFraming"]["framing"]=="outside" and off["checks"]["clearRays"] is True
assert off["issues"]==["review anchor framing"]
print("PASS foreground limit and independent anchor framing",flush=True)
for p in occluded["view"]["points"]:
    assert p["framing"]=="inside" and p["visibility"]=="blocked"
    assert any(h["id"]=="a2" and h["state"]=="opaque" for h in p["hits"])
print("PASS reverse camera, independent projection and foreground blocked rays",flush=True)

receiver = dict(frame="m19/b3",sha256=sha,point=origin)
paired = observe("receiver",dict(base,axis=x,facing=receiver),16,17)
close(paired["samples"][0]["facingDegrees"],0)
reverse = observe("mirror",dict(base,source="m19/b3",axis=[-1,0,0],
    facing=dict(receiver,frame="m7/b3"),target=dict(goal,point=[-1.525,10.1,0])),16,17,actor=19)
close(reverse["samples"][0]["facingDegrees"],0)
close(reverse["samples"][0]["positionError"],0)
hidden = observe("hidden",dict(base,facing=receiver),13,16)
assert all(s["facingDegrees"] is None for s in hidden["samples"])
lean = observe("parent",dict(base,source="m19/b3"),20,25,actor=19)["samples"]
close(lean[-1]["jointStep"],0)
close(lean[-1]["worldStep"],2.5)
assert lean[-1]["travel"]>0
print("PASS mirror, receiver hidden and inherited world turn despite fixed joint",flush=True)

# The prop follows the other wrist. Scale .066 in PMM means .66 in world units.
prop = dict(frame="a8",sha256=digest(book.parent/"grip.x"),point=origin)
give = observe("give",dict(base,source="m19/b3",axis=[-1,0,0],intent="receive",
    target=dict(prop,point=[1/.66,.16/.66,.19/.66]),facing=dict(prop,axis=[-1,0,0]),
    limits=dict(position=.00001,facingDegrees=15)),31,34,actor=19)
for s,expected in zip(give["samples"],[0,90,0],strict=True):
    close(s["positionError"],0)
    close(s["facingDegrees"],expected)
close(give["samples"][1]["target"]["y"]-give["samples"][0]["target"]["y"],.125)
assert give["intervals"]["facing exceeds limit"]==[dict(start=32,end=33)]
print("PASS handoff follows moving object, one misaligned frame",flush=True)

plane = dict(frame="a2",sha256=digest(book.parent/"table.x"),point=[0,.5,0])
support = dict(base,axis=[0,-1,0],point=[0,0,-.19],target=plane,
               facing=dict(plane,axis=[0,-1,0]),intent="press down",limits=dict(facingDegrees=5))
probe = dict(source="m7/b3",point=support["point"],axis=support["axis"],targetPoint=plane["point"],
             accessory=2,tolerance=.00001)
rest = observe("support",support,4,6,contact=probe)
for s,expected in zip(rest["samples"],[0,180],strict=True):
    close(s["positionError"],0)
    close(s["facingDegrees"],expected)
hits = json.loads((out/"support.json").read_bytes())["contact"]["samples"]
assert all(s["anchorHit"]["nearSurface"] for s in hits)
no_axis = observe("uncalibrated",dict(support,axis=None,twistAxis=None),4,6,contact=probe)
assert all(s["facingDegrees"] is None and s["twistDegrees"] is None for s in no_axis["samples"])
assert "facing unknown" in no_axis["intervals"]
assert all(s["checks"]["facing"] is None for s in no_axis["samples"])
print("PASS same support point and surface distance, opposite or unknown axis",flush=True)

coincident = observe("coincident",dict(base,facing=dict(receiver,frame="m7/b3")),16,17)
assert coincident["samples"][0]["facingDegrees"] is None
for name,change,error in [
    ("zero",dict(axis=origin),"invalid pose axis"),
    ("wrong",dict(source="m19/b3"),"select pose source bone"),
    ("digest",dict(modelSha256="bad"),"stale pose binding"),
    ("revision",dict(revision="bad"),"stale pose binding"),
    ("reference",dict(facing=dict(receiver,sha256="bad")),"stale reference model"),
    ("accessory",dict(target=dict(prop,sha256="bad")),"stale reference accessory"),
    ("vertices",dict(vertices=[60,60]),"invalid pose vertices"),
    ("implicit",dict(limits=dict(position=1)),"pose limits require declared intent"),
    ("negative",dict(intent="hold",limits=dict(travel=-1)),"invalid pose limit")]:
    observe(name,dict(base,**change),error=error)
