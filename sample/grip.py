"""Independent Z-X-Y and native byte checks for compensated PMM accessory transfers."""
import hashlib
import json
import math
import struct
import subprocess
import sys
from pathlib import Path
from pmm.rig import model,bitmap

if not __debug__:
    raise RuntimeError("assertions required")
dll,out=sys.argv[1],Path(sys.argv[2])
out.mkdir()
old=([.35,-.2,.1],[.25,-.35,.4])
new=([-.45,.3,-.15],[-.4,.2,-.3])


def cli(*args,error=None):
    p=subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"],(args,p.stderr[:500])
        print("PASS reject",error,flush=True)
        return
    assert p.returncode==0,(args,p.stderr[:500])
    return json.loads(p.stdout) if p.stdout else None


def save(path,value):
    path.write_text(json.dumps(value,indent=2),encoding="utf-8")
    return path


def near(actual,expected,tol=.0001):
    assert len(actual)==len(expected) and math.dist(actual,expected)<=tol,(actual,expected)


def rotate(v,angles):
    x,y,z=v
    a,b,c=angles
    x,y=x*math.cos(c)-y*math.sin(c),x*math.sin(c)+y*math.cos(c)
    y,z=y*math.cos(a)-z*math.sin(a),y*math.sin(a)+z*math.cos(a)
    return [x*math.cos(b)+z*math.sin(b),y,z*math.cos(b)-x*math.sin(b)]


def inventory(raw):
    return {(t["track"],k["frame"]):k for t in cli("inspect",raw,932)["timing"]["tracks"] for k in t["keys"]}


def prepare(name,mode="middle",modify=None,**overrides):
    folder=out/name
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(model())
    (folder/"white.bmp").write_bytes(bitmap((255,255,255)))
    for filename in ("grip","other"):
        (folder/(filename+".x")).write_text("""xof 0303txt 0032
Mesh Bar {4; -.4;-.1;0;, .4;-.1;0;, .4;.1;0;, -.4;.1;0;;
2; 3;0,2,1;, 3;0,3,2;; }
""",encoding="ascii")
    raw=folder/"take.pmm"
    cli("grip-sample",raw,mode)
    if modify:
        data=bytearray(raw.read_bytes())
        modify(data,inventory(raw))
        raw.write_bytes(data)
    book=folder/"take.ydlp"
    scope=dict(actor=19,start=19,end=76 if mode=="tail" else 24,tracks=["m19/b3"],locks=[],accessories=[8],cuts=[19])
    cli("import",raw,932,save(folder/"scope.json",scope|overrides),book)
    info=cli("info",book)

    def hand(actor,local,point):
        offset,angles=local
        anchor=[a+b for a,b in zip(offset,rotate([point*1.5,0,0],angles))]
        return dict(actor=actor,bone=3,modelSha256=info["dependencies"]["actor.pmx"],point=anchor,surface=[point,0,0])

    request=dict(revision=info["revision"],accessory=8,to=hand(19,new,.2),
                 frames=[20] if mode=="tail" else [20,21,22],end=76 if mode=="tail" else 23,
                 maxFrames=76,integerFramesOnly=True)
    request["from"]=hand(7,old,-.2)
    return book,request


def snapshot(folder):
    return {p:p.read_bytes() for p in folder.iterdir() if p.is_file()}


def check(mode):
    book,q=prepare(mode,mode)
    folder=book.parent
    raw=book.with_suffix(".pmm")
    req=save(folder/"request.json",q)
    original=snapshot(folder)
    result=cli("grip-preview",book,req)
    assert snapshot(folder)==original
    save(folder/"preview.json",result)
    output=folder/"held.ydlp"
    cli("grip-apply",book,req,"wrong",output,error="stale grip preview")
    assert not output.exists()
    assert cli("grip-apply",book,req,result["token"],output)==result
    assert cli("info",output)["revision"]==result["token"]
    exported=folder/"held.pmm"
    cli("export",output,exported)
    data=exported.read_bytes()
    assert hashlib.sha256(data).hexdigest().upper()==result["pmOut"]!=result["pmIn"]
    orig,changed=inventory(raw),inventory(exported)
    restored=bytearray(data)
    report=result["report"]
    assert report["hold"]==[20,q["end"]] and report["interpolationStart"]==19
    assert report["interpolationEnd"]==min(q["end"],75)
    assert [item["frame"] for item in report["changes"]]==q["frames"]
    for item in report["changes"]:
        assert item["interpolationStart"]==item["frame"]-1
        assert item["interpolationEnd"]==(75 if mode=="tail" else item["frame"]+1)
    for frame in q["frames"]:
        pos=orig["accessory/8",frame]["offset"]+17
        assert struct.unpack_from("<ii",data,pos)==(19,3)
        near(struct.unpack_from("<6f",data,pos+8),new[0]+new[1])
        restored[pos:pos+32]=original[raw][pos:pos+32]
    assert restored==original[raw] and changed["accessory/9",0]==orig["accessory/9",0]
    print("PASS",mode,"only parent and six native channels changed",flush=True)
    evidence=report["evidence"]
    assert (evidence["handback"] is None)==(mode=="tail")
    assert evidence["integerFramesOnly"] and evidence["halfFrames"][0]["time"]==19.5
    assert evidence["halfFrames"][0]["drift"]>.1 and evidence["halfFrames"][0]["angle"]>1
    frames=range(19,76 if mode=="tail" else 25)
    assert [row["frame"] for row in evidence["poses"]]==list(frames)
    for row in evidence["poses"]:
        f=row["frame"]
        t=min(f,26)-20
        angle=math.radians(3*t)
        center=[t*.125,11,1]
        assert row["parentModelIndex"]==(19 if 20<=f<q["end"] else 7)
        assert row["shadowEnabled"] and math.isclose(row["scale"],.15,abs_tol=1e-7)
        for key in ("actual","original"):
            near(row[key]["world"]["position"],center)
            near(row[key]["world"]["rotation"],[0,0,math.sin(angle/2),math.cos(angle/2)])
        if f>19:
            near(row["velocity"],[.125 if f<=26 else 0,0,0])
            near(row["spin"],[0,0,3 if f<=26 else 0],.001)
        for role,distance,expected in [("giver",-.3,f<=20 or f>=q["end"]),("receiver",.3,20<=f<=q["end"])]:
            hit=row[role]
            assert (hit is not None)==expected
            if expected:
                assert hit["anchorHit"]["nearSurface"] and hit["range"]<=.0001
                near([hit["anchor"][c] for c in "xyz"],[center[0]+distance*math.cos(angle),11+distance*math.sin(angle),1])
    print("PASS",mode,"analytic world motion, surface contacts, boundaries and half-frame loss",flush=True)

    plan=save(folder/"manual.json",[dict(track="m19/b3",frame=21,action="x",values=[1.25])])
    token=cli("preview",output,plan)["token"]
    hand=folder/"manual.ydlp"
    cli("apply",output,plan,token,hand)
    back=folder/"back.ydlp"
    cli("undo",hand,cli("info",hand)["revision"],back)
    assert back.read_bytes()==output.read_bytes()
    undo=folder/"undo.ydlp"
    cli("undo",back,result["token"],undo)
    assert undo.read_bytes()==book.read_bytes()
    cli("export",undo,folder/"undo.pmm")
    assert (folder/"undo.pmm").read_bytes()==original[raw]
    assert all(p.read_bytes()==value for p,value in original.items())
    print("PASS",mode,"manual continuation, two undos, original assets intact",flush=True)
    return book,q


book,q=check("middle")
check("tail")


def reject(project,request,error):
    path=save(project.parent/"bad.json",request)
    before=snapshot(project.parent)
    cli("grip-preview",project,path,error=error)
    assert before==snapshot(project.parent)


for changes,error in [
    (dict(revision="stale"),"stale grip"),(dict(integerFramesOnly=False),"acknowledgement"),
    (dict(maxFrames=75),"budget"),(dict(accessory=9),"unauthorized"),
    (dict(to=dict(q["to"],bone=2)),"unauthorized"),(dict(to=dict(q["to"],actor=7)),"unauthorized"),
    (dict(to=dict(q["to"],modelSha256="other")),"binding"),
    ({"from":dict(q["from"],bone=2)},"old hand"),
    (dict(frames=[]),"missing grip"),(dict(frames=[20,20,22]),"consecutive"),
    (dict(frames=[21,22,23]),"exact hold end"),(dict(end=24),"exact hold end"),
    (dict(to=dict(q["to"],point=[0,0,0])),"contact lost"),
    ({"from":dict(q["from"],surface=[0,0,0])},"contact lost")]:
    reject(book,q|changes,error)

for name,change,error in [
    ("unauthorized",dict(accessories=[]),"unauthorized"),
    ("bone",dict(tracks=["m19/b2"]),"unauthorized"),
    ("late",dict(start=20),"outside scope"),("early",dict(end=23),"outside scope"),
    ("prior",dict(locks=[dict(track="accessory/8",start=19,end=20)]),"interpolation lock"),
    ("hold",dict(locks=[dict(track="accessory/8",start=21,end=22)]),"interpolation lock"),
    ("return",dict(locks=[dict(track="accessory/8",start=23,end=24)]),"interpolation lock")]:
    reject(*prepare(name,**change),error)


def gap(data,keys):
    struct.pack_into("<i",data,keys["accessory/8",19]["offset"]+4,18)


def hidden(data,keys):
    data[keys["accessory/8",21]["offset"]+16]=20


def jump(data,keys):
    struct.pack_into("<f",data,keys["m7/b3",24]["offset"]+32,8)


def drift(data,keys):
    struct.pack_into("<f",data,keys["m7/b3",19]["offset"]+32,8)


def wrong_return(data,keys):
    struct.pack_into("<i",data,keys["accessory/8",23]["offset"]+17,19)


def singular(data,keys):
    # At frame 20 the object has identity world rotation. A receiving
    # wrist at -90 degrees X would require a singular +90 degree X chart.
    half=math.sqrt(.5)
    struct.pack_into("<4f",data,keys["m19/b3",20]["offset"]+44,-half,0,0,half)


def tail_slip(data,keys):
    struct.pack_into("<f",data,keys["m19/b3",25]["offset"]+32,8)


for fn,error in [(gap,"adjacent prior"),(singular,"ambiguous grip Euler"),(hidden,"hidden grip"),(jump,"return grip discontinuity"),
                 (drift,"incoming grip discontinuity"),(wrong_return,"old hand")]:
    reject(*prepare(fn.__name__,modify=fn),error)
reject(*prepare("slip","tail",tail_slip),"world mismatch")

# Both anchors coincide, but the declared point is beyond the edge of the .x surface.
outside=[a+b for a,b in zip(new[0],rotate([1.5,0,0],new[1]))]
reject(book,dict(q,to=dict(q["to"],point=outside,surface=[1,0,0])),"contact lost")
changed=json.loads((book.parent/"held.ydlp").read_bytes())
changed["history"][0]["output"]="0"*64
cli("info",save(book.parent/"changed.ydlp",changed),error="grip replay differs")
