"""Self-authored PMM carriage, character, accessory and camera probes."""
from pathlib import Path
from struct import pack, pack_into
import json
import math
import subprocess
import sys
from pmm.rig import model, bitmap

if not __debug__:
    raise RuntimeError("assertions required")
dll, root = sys.argv[1], Path(sys.argv[2])
root.mkdir()


def cli(*args, error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args,p.stderr)
    else:
        assert p.returncode == 0, (args,p.stderr)
        return json.loads(p.stdout) if p.stdout else None


def save(path, value):
    path.write_text(json.dumps(value,indent=2),encoding="utf-8")
    return path


def mesh(name, vertices, faces, alpha=1, texture="", uv=.5):
    xyz = ", ".join(f"{x};{y};{z};" for x,y,z in vertices)
    tris = ", ".join("3;"+",".join(map(str,t))+";" for t in faces)
    coords = ", ".join(f"{uv};0.5;" for _ in vertices)
    tex = 'TextureFilename { "'+texture+'"; }' if texture else ""
    return f"""Mesh {name} {{
{len(vertices)}; {xyz};
{len(faces)}; {tris};
MeshTextureCoords {{ {len(vertices)}; {coords}; }}
MeshMaterialList {{ 1; {len(faces)}; {",".join("0" for _ in faces)};;
 Material {name} {{ 1;1;1;{alpha};; 1; 0;0;0;; 0;0;0;; {tex} }}
}}
}}
"""


def panel(name, x, y, z, w=1, h=1, reverse=False, **kw):
    faces = [(0,2,1),(0,3,2)]
    return mesh(name,[(x-w,y-h,z),(x+w,y-h,z),(x+w,y+h,z),(x-w,y+h,z)],
                [t[::-1] for t in faces] if reverse else faces,**kw)


def box(name,x,y,z,w,h,d):
    points = [(x+a*w,y+b*h,z+c*d) for c in (-1,1) for a,b in ((-1,-1),(1,-1),(1,1),(-1,1))]
    quads = [(0,3,2,1),(4,5,6,7),(0,1,5,4),(1,2,6,5),(2,3,7,6),(3,0,4,7)]
    return mesh(name,points,[t for a,b,c,d in quads for t in ((a,b,c),(a,c,d))])


back = panel("Carriage",0,12,4,15,7)
header = "xof 0303txt 0032\n"
base = root/"camera.pmm"
cli("camera-sample",base)


def scene(name, stage=back, prop=back, edit=None, mask=False):
    folder = root/name
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(model())
    # Opaque at wrapped UV 0, a hole at UV .5.
    rgba = pack("<BBB9xHHBB",0,0,2,4,1,32,8)+b"".join(bytes([255,255,255,a]) for a in [255,0,0,255])
    (folder/"white.bmp").write_bytes(rgba if mask else bitmap((255,255,255)))
    (folder/"table.x").write_text(header+stage,encoding="ascii")
    (folder/"grip.x").write_text(header+prop,encoding="ascii")
    src = folder/"scene.pmm"
    src.write_bytes(base.read_bytes())
    tracks = cli("inspect",src,932)["timing"]["tracks"]
    offsets = {(t["track"],k["frame"]):k["offset"] for t in tracks for k in t["keys"]}
    data = bytearray(src.read_bytes())
    pack_into("<3f",data,offsets["accessory/2",0]+21,0,0,0)
    if edit:
        edit(data,offsets)
    src.write_bytes(data)
    scope = save(folder/"scope.json",dict(actor=7,start=0,end=76,tracks=["camera"],locks=[],cuts=[19]))
    book = folder/"take.ydlp"
    cli("import",src,932,scope,book)
    return book


def point(name,x=0,y=12.4,z=-.5):
    return dict(name=name,bone="m7/b0",local=[x+1,y,z])


def read(book, name="view", error=None, **options):
    query = dict(actor=7,start=0,end=1,points=[point("center")])
    query.update(options)
    src = save(book.parent/(name+".json"),query)
    before = {p:p.read_bytes() for p in book.parent.iterdir()}
    report = cli("camera",book,src,error=error)
    assert before == {p:p.read_bytes() for p in book.parent.iterdir()}
    if not error:
        save(book.parent/(name+"-result.json"),report)
        return report


def view(book,**kw):
    return read(book,**kw)["current"][0]


def ok(name):
    print("PASS",name,flush=True)


car = scene("carriage",back+box("Sofa",0,9,-6,3,.5,.3)+box("Column",2,12,-10,.3,3,.3))
first = view(car,points=[point("center"),point("seat",0,8.065),point("right",3.2)])
assert first["eye"] == dict(x=0,y=12.399999618530273,z=-26)
center, seat, right = first["points"]
assert center["visibility"]=="clear" and max(abs(x-.5) for x in center["margins"])<1e-6
assert seat["hits"][0]["material"]=="Sofa" and seat["visibility"]=="blocked"
assert right["hits"][0]["material"]=="Column" and right["visibility"]=="blocked"
ok("carriage, sofa, column and clear central sight")

cut = read(car,"cut",start=18,end=22,verifyFrames=[18,19,20,21])
assert [m["frame"] for m in cut["midpoints"]]==[18.5,20.5]
assert cut["verified"]==[18,19,20,21] and cut["cuts"]==[19]
assert [(r["start"],r["end"]) for r in cut["ranges"]]==[(18,20),(20,22)]
assert [s["eye"]["z"] for s in cut["current"][1:3]]==[-26,-18]
ok("fresh Seek, continuous Advance and explicit cut split")

for name,kw,expected in [
    ("back",dict(reverse=True),"back"), ("partial",dict(alpha=.5),"unknown"),
    ("missing",dict(texture="absent.png"),"unknown"), ("hole",dict(texture="white.bmp"),"hole"),
    ("border",dict(texture="white.bmp",uv=0),"opaque")]:
    stage = scene(name,panel(name,0,12,-8,**kw),mask=True)
    sample = view(stage)
    sight = sample["points"][0]
    assert sight["hits"][0]["state"]==expected,(name,sight)
    assert sample["state"]==dict(opaque="blocked",unknown="unknown").get(expected,"available")
    ok(name)

pillar = scene("orbit",back+box("pillar",0,12.4,-26,.5,.5,.05))
result = read(
    pillar,orbit={"pivot":"center","from":-15,"to":15,"segments":6})
arc = result["orbits"][0]
assert [(r["from"],r["to"],r["state"]) for r in arc["ranges"]]==[
    (-15,-5,"available"),(0,0,"blocked"),(5,15,"available")]
assert arc["views"][3]["walls"][0]["kind"]=="inside"
assert all(v["points"][0]["visibility"]=="clear" for v in arc["views"])
ok("both ends clear, camera inside a solid midway")

near = view(scene("near",box("wall",.025,12.4,-25.9,.005,.05,.01)))
assert [w["kind"] for w in near["walls"]]==["near clearance"]*2+["near plane"]*4
assert near["points"][0]["visibility"]=="clear"
ok("finite near plane intersects away from central ray")


def push(data,offsets):
    pack_into("<4f",data,offsets["camera",0]+12,-3,-1,13,0)


close = scene("push",edit=push)
v = view(close,margin=.1,points=[point("eyes",-1,14.65),point("chin",-1,13.7),
    point("near",-1,13,-2.95),point("behind",-1,13,-4),point("far",0,13,11000)])
assert [s["framing"] for s in v["points"]]==["outside","margin","near","behind","far"]
assert not v["walls"] and v["points"][0]["margins"][1]<0
ok("push crops eyes; headroom, near, behind and far distinguished")


def ortho(data,offsets):
    data[offsets["camera",0]+72]=1


parallel = view(scene("ortho",panel("small",2,12.4,-13,.1,.2),edit=ortho),
    points=[point("one",2),point("two",2,12.4,-5)])
assert parallel["fov"] is None
assert parallel["points"][0]["margins"]==parallel["points"][1]["margins"]
assert all(p["visibility"]=="blocked" for p in parallel["points"])
ok("orthographic rays are parallel")


def motion(data,offsets):
    for f in range(12,18):
        pack_into("<3f",data,offsets["m19/b0",f]+32,0,0,-2)
    for f in (28,42):
        pack_into("<3f",data,offsets["accessory/8",f]+25,2.205,2.46,-2)


moving = scene("motion",prop=panel("Headdress",0,0,0,.5,.5),edit=motion)
cast = read(moving,"partner",start=12,end=17,verifyFrames=[13,16])
assert [s["state"] for s in cast["current"]]==["blocked","available","available","available","blocked"]
assert cast["current"][-1]["points"][0]["hits"][0]["id"]=="m19"
ok("moving partner disappears and returns in draw order")
hat = read(moving,"hat",start=27,end=30,verifyFrames=[28,29])
assert hat["current"][0]["state"]=="available"
assert hat["current"][1]["points"][0]["hits"][0]["material"]=="Headdress"
ok("bone-attached accessory")

for name,reason,options in [
    ("empty","window",dict(end=0)),("missing","landmark",dict(points=[dict(point("x"),bone="m19/b0")])),
    ("bad","orbit",dict(orbit={"pivot":"center","from":0,"to":30,"segments":0})),
    ("endpoints","orbit",dict(orbit={"pivot":"center","from":-15,"to":15,"segments":1})),
    ("check","verification",dict(verifyFrames=[1])),("duration","playback",dict(end=1000))]:
    read(car,name,error=reason,**options)
    ok("reject "+name)


def mount(data, offsets):
    k = offsets["camera",0]
    pack_into("<3f",data,k+16,0,12.4,-26)
    pack_into("<2i",data,k+40,7,0)


attached = view(scene("parent",edit=mount),points=[point("center",-1)])
assert attached["eye"]["x"]==-1 and attached["eye"]["z"]==-26 and attached["radius"] is None
assert attached["points"][0]["margins"]==[.5]*4
ok("parented camera uses evaluated eye, not raw distance")

gap = view(scene("gap",panel("wall",0,12,-25.95)))
assert gap["walls"][0]["kind"]=="near clearance" and gap["points"][0]["visibility"]=="clear"
ok("wall inside camera clearance but clipped from visible ray")

unknown = scene("unsupported","NotAMesh { }")
unsure = read(unknown,orbit={"pivot":"center","from":30,"to":-30,"segments":2,"radius":10})
assert unsure["current"][0]["missing"]==["a2 geometry"] and unsure["current"][0]["state"]=="unknown"
assert unsure["orbits"][0]["ranges"][0]["state"]=="unknown"
assert all(s["radius"]==10 for s in unsure["orbits"][0]["views"])
ok("unsupported geometry and reversed orbit stay unknown")

after = car.parent/"unchanged.pmm"
cli("export",car,after)
assert after.read_bytes()==(car.parent/"scene.pmm").read_bytes()
ok("existing package export byte-exact after queries")


morph = read(car,"smile",start=44,end=49,points=[point("lip",1.5,13.905,-.125)],verifyFrames=[44,48])
assert [(r["start"],r["end"],r["state"]) for r in morph["pointRanges"][0]["ranges"]]==[
    (44,45,"inside/blocked"),(45,49,"inside/clear")]
assert morph["current"][0]["points"][0]["hits"][0]["material"]=="ink"
assert morph["current"][0]["state"]=="blocked" and morph["current"][-1]["state"]=="available"
ok("facial morph moves a foreground triangle off the ray")

# No hit beyond the keypoint even when the panel is still in the camera frustum.
behind = view(scene("beyond",panel("rear",0,12,-.25)))
assert not behind["points"][0]["hits"] and behind["state"]=="available"
ok("surface behind sampled keypoint excluded")


touch = view(scene("touch",panel("limb",.5,12,-.5)),points=[point("surface",.5)])
assert touch["state"]=="available" and not touch["points"][0]["hits"]
ok("on-surface endpoint excludes itself")


def slide(data,offsets):
    pack_into("<f",data,offsets["camera",0]+16,-19)
    pack_into("<f",data,offsets["camera",19]+20,19)


between = scene("cross",box("post",0,12.4,-26,.15,.5,.05),edit=slide)
path = read(between,start=9,end=11,verifyFrames=[9,10])
assert all(s["state"]=="available" for s in path["current"])
assert path["midpoints"][0]["walls"][0]["kind"]=="inside"
assert path["counts"]["wallViews"]==1 and path["counts"]["views"]==3
assert [(r["start"],r["end"],r["state"]) for r in path["ranges"]]==[
    (9,9.5,"available"),(9.5,10,"blocked"),(10,11,"available")]
ok("continuous traveling camera crosses a post between two clear frames")
