"""Native OP release with analytic wrist and fingertip world poses."""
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


def cli(*args,error=None):
    p=subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"],(args,p.stderr[:600])
        print("PASS reject",error,flush=True)
        return
    assert p.returncode==0,(args,p.stderr[:600])
    return json.loads(p.stdout) if p.stdout else None


def save(path,data):
    path.write_text(json.dumps(data,indent=2),encoding="utf-8")
    return path


def near(a,b):
    assert len(a)==len(b) and math.dist(a,b)<1e-5,(a,b)


def inventory(raw):
    return {(t["track"],k["frame"]):k for t in cli("inspect",raw,932)["timing"]["tracks"] for k in t["keys"]}


def make(name,order="child-first",modify=None,movable=True,**changes):
    folder=out/name
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(model(detach=movable,timing=not movable))
    (folder/"white.bmp").write_bytes(bitmap((255,255,255)))
    (folder/"case.x").write_text("xof 0303txt 0032\nMesh Case { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n",encoding="ascii")
    raw=folder/"source.pmm"
    cli("detach-sample",raw,order)
    if modify:
        data=bytearray(raw.read_bytes())
        modify(data,inventory(raw))
        raw.write_bytes(data)
    scope=dict(actor=7,start=19,end=25,tracks=["m7/b3"],outsideParentSlots=[0],locks=[],cuts=[19])
    book=folder/"source.ydlp"
    cli("import",raw,932,save(folder/"scope.json",scope|changes),book)
    info=cli("info",book)
    request=dict(revision=info["revision"],actor=7,modelSha256=info["dependencies"]["actor.pmx"],
                 slot=0,bone=3,parentActor=19,parentBone=0,frame=20,end=24,maxFrames=76)
    return book,request


def tilt(data,keys):
    for f in range(27):
        offset=keys["m7/b0",f]["offset"]+(40 if f==0 else 44)
        struct.pack_into("<4f",data,offset,.5,0,0,math.sqrt(3)/2)


def verify(order):
    book,q=make(order,modify=tilt) if order=="tilt" else make(order,order)
    folder=book.parent
    raw=book.with_suffix(".pmm")
    original=raw.read_bytes()
    req=save(folder/"request.json",q)
    inputs={p:p.read_bytes() for p in folder.iterdir()}
    preview=cli("detach-preview",book,req)
    assert inputs=={p:p.read_bytes() for p in folder.iterdir()}
    save(folder/"preview.json",preview)
    dest=folder/"released.ydlp"
    cli("detach-apply",book,req,"old",dest,error="stale detach preview")
    assert not dest.exists()
    assert cli("detach-apply",book,req,preview["token"],dest)==preview
    assert cli("info",dest)["revision"]==preview["nextRevision"]
    exported=folder/"released.pmm"
    cli("export",dest,exported)
    result=exported.read_bytes()
    assert hashlib.sha256(result).hexdigest().upper()==preview["pmOut"]!=preview["pmIn"]
    before,after=inventory(raw),inventory(exported)
    state=before["m7/state",20]
    assert state["state"]["parents"][0]==dict(modelIndex=19,boneIndex=0)
    assert after["m7/state",20]["state"]["parents"][0]==dict(modelIndex=-1,boneIndex=-1)
    assert after["m7/state",20]["state"]["ik"]==[False]
    assert after["m19/state",20]["state"]["ik"]==[True]
    assert before["accessory/8",0]==after["accessory/8",0]
    # PMM 0002 model keys have a 16-byte header followed by visibility, IK and OP.
    restored=bytearray(result)
    pos=state["offset"]+17+len(state["state"]["ik"])
    assert struct.unpack_from("<ii",result,pos)==(-1,-1)
    restored[pos:pos+8]=original[pos:pos+8]
    assert len(preview["changes"])==5
    for f in range(20,24):
        k=before["m7/b3",f]["offset"]+32
        local=struct.unpack_from("<7f",result,k)
        angle=math.radians(30+5*(f-20))
        if order=="parent-first":
            # Inverse of the ordinary root's quarter turn, then subtract wrist rest position.
            angle-=math.pi/2
            delta=[12.205,-15.1-.125*(f-20),1]
        else:
            delta=[6.205+.125*(f-20),.9,1]
        z,w=math.sin(angle/2),math.cos(angle/2)
        rotation=[0,0,z,w]
        if order=="tilt":
            # Inverse 60-degree X rotation times the target Z rotation.
            c=math.sqrt(3)/2
            delta=[delta[0],5.5+c-10.1,.5-11*c]
            rotation=[-.5*w,.5*z,c*z,c*w]
        near(local,[*delta,*rotation])
        restored[k:k+28]=original[k:k+28]
    assert restored==original
    print("PASS",order,"only OP and existing wrist payloads changed",flush=True)
    report=preview["evidence"]
    assert report["frames"]==76 and report["checkedHalfFrames"]==71
    assert [s["frame"] for s in report["samples"]]==[0,19,20,21,22,23,24,75]
    assert report["cuts"][0]["left"]==19
    for row in report["samples"][1:-1]:
        f=row["frame"]
        angle=math.radians(30+5*(f-20))
        wrist=[2+.125*(f-20),11,1]
        finger=[wrist[0]+.195*math.cos(angle)+.3*math.sin(angle),11+.195*math.sin(angle)-.3*math.cos(angle),1]
        for which in ("before","after"):
            near(row["poses"][3][which]["world"]["position"],wrist)
            near(row["poses"][4][which]["world"]["position"],finger)
            near(row["poses"][3][which]["world"]["rotation"],[0,0,math.sin(angle/2),math.cos(angle/2)])
        near(row["poses"][3]["velocity"],[.125,0,0])
        near(row["poses"][3]["angularVelocity"],[0,0,5])
    print("PASS",order,"same-frame world pose, child, velocities and cut",flush=True)
    edit=save(folder/"edit.json",[dict(track="m7/b3",frame=21,action="x",values=[6.5])])
    token=cli("preview",dest,edit)["token"]
    manual=folder/"manual.ydlp"
    cli("apply",dest,edit,token,manual)
    back=folder/"back.ydlp"
    cli("undo",manual,cli("info",manual)["revision"],back)
    assert back.read_bytes()==dest.read_bytes()
    undo=folder/"undo.ydlp"
    cli("undo",back,preview["nextRevision"],undo)
    assert undo.read_bytes()==book.read_bytes()
    cli("export",undo,folder/"undo.pmm")
    assert (folder/"undo.pmm").read_bytes()==original
    assert all(p.read_bytes()==data for p,data in inputs.items())
    print("PASS",order,"reopen, manual edit, two undos and original bytes",flush=True)
    return book,q


book,q=verify("child-first")
verify("parent-first")
verify("tilt")


def reject(project,request,error):
    path=save(project.parent/"invalid.json",request)
    before={p:p.read_bytes() for p in project.parent.iterdir()}
    cli("detach-preview",project,path,error=error)
    assert before=={p:p.read_bytes() for p in project.parent.iterdir()}


for change,error in [
        (dict(actor=19),"stale detach binding"),(dict(revision="old"),"stale detach request"),
        (dict(modelSha256="other"),"stale detach binding"),(dict(slot=1),"unauthorized"),
        (dict(bone=4),"unauthorized"),(dict(parentActor=7),"wrong OP"),(dict(parentBone=3),"wrong OP"),
        (dict(frame=21),"existing bounded"),(dict(end=23),"existing bounded"),(dict(maxFrames=75),"guards")]:
    reject(book,q|change,error)
reject(*make("fixed",movable=False),"unsupported local bone controls")
for name,overrides,error in [
        ("left",dict(start=20),"guards"),("right",dict(end=24),"guards"),
        ("slot",dict(outsideParentSlots=[]),"unauthorized"),("track",dict(tracks=["m7/b4"]),"unauthorized"),
        ("state",dict(locks=[dict(track="m7/state",start=22,end=23)]),"manual lock"),
        ("child",dict(locks=[dict(track="m7/b4",start=21,end=22)]),"manual lock"),
        ("prior",dict(locks=[dict(track="m7/b3",start=19,end=20)]),"manual lock"),
        ("tail",dict(locks=[dict(track="m7/b3",start=24,end=25)]),"manual lock")]:
    reject(*make(name,**overrides),error)


def cycle(data,keys):
    struct.pack_into("<ii",data,keys["m19/state",20]["offset"]+18,7,3)


def jump(data,keys):
    struct.pack_into("<f",data,keys["m19/b0",20]["offset"]+32,4)


def prior_drift(data,keys):
    # The newly split OP window stops interpolation towards frame 20.
    struct.pack_into("<f",data,keys["m7/b3",19]["offset"]+32,.25)


def invisible(data,keys):
    data[keys["m7/state",20]["offset"]+16]=0


def missing(data,keys):
    # Keep the linked list intact, move the final guard and its successors forward.
    for frame in (24,25,26):
        struct.pack_into("<i",data,keys["m7/b3",frame]["offset"]+4,frame+1)


for modify,error in [(cycle,"cycle"),(prior_drift,"world mismatch"),(jump,"OP discontinuity"),(invisible,"hidden OP"),(missing,"consecutive")]:
    reject(*make(modify.__name__,modify=modify),error)

tampered=json.loads((book.parent/"released.ydlp").read_bytes())
tampered["history"][0]["output"]="0"*64
cli("info",save(book.parent/"changed.ydlp",tampered),error="detach replay mismatch")
