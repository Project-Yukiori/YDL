"""Authored VMD 0002 records and independent offsets for incoming channel edits."""
import base64
from hashlib import sha256
import json
from pathlib import Path
from struct import pack
import subprocess
import sys

if not __debug__:
    raise RuntimeError("assertions required")
editor, exchange, folder = sys.argv[1:]
out = Path(folder)
out.mkdir()


def snapshot():
    return {p:p.read_bytes() for p in out.iterdir()}


def run(dll,*args,error=None):
    if error:
        prior = snapshot()
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if error:
        assert p.returncode==1 and not p.stdout and error in json.loads(p.stderr)["error"],p.stderr
        assert prior==snapshot()
        return
    assert p.returncode==0 and not p.stderr,p.stderr
    return json.loads(p.stdout) if p.stdout else None


def write(name,data):
    p = out/name
    assert not p.exists()
    p.write_bytes(data.encode() if isinstance(data,str) else data)
    return p


def fixed(text,n=15):
    return text.encode("cp932").ljust(n,b"\0")


# Native offsets grouped by x1, y1, x2, y2. Slots 2 and 3 are reserved.
slots = [
    [[0],[4,19,34,49],[8,23,38,53],[12,27,42,57]],
    [[1,16],[5,20,35,50],[9,24,39,54],[13,28,43,58]],
    [[17,32],[6,21,36,51],[10,25,40,55],[14,29,44,59]],
    [[18,33,48],[7,22,37,52],[11,26,41,56],[15,30,45,60]],
]
old = [20,20,107,107]
table = bytearray(range(160,224))
for row in slots:
    for offsets,value in zip(row,old):
        for index in offsets:
            table[index] = value
table[2:4] = bytes([99,111])


def bone(name,f):
    return fixed(name)+pack("<I7f",f,f/20,-0.,f/10,0,0,0,1)+table


def camera(f):
    k = f/20
    return (pack("<I7f",f,-20-10*k,k,2*k,3*k,k,0,0)+bytes([20,107,20,107])*6
            +pack("<IB",30+f,0))


data = (fixed("Vocaloid Motion Data 0002",30)+fixed("Test",20)+pack("<I",4)
        +bone("Arm",20)+bone("Arm ",20)+bone("Arm",0)+bone("Arm",40)
        +pack("<I",1)+fixed("Smile")+pack("<If",10,.5)
        +pack("<I",3)+camera(20)+camera(0)+camera(21)+pack("<III",0,0,0))
bone0 = 54+47
cam0 = 54+4*111+4+23+4+32
source = write("source.vmd",data)
book = out/"source.ydlp"
run(exchange,"import-vmd",source,book)
scene = run(editor,"show",book)
key = scene["beats"][0]["write"][0]["keys"][0]
assert key["curves"][2][0]==99 and key["curves"][3][0]==111
assert base64.b64decode(key["tail"])==table[16:]


def export(project,name,expected):
    path = out/(name+".vmd")
    run(exchange,"export-vmd",project,path)
    assert path.read_bytes()==expected
    return path


export(book,"original",data)
channels = ["x","y","z","rotation","distance","fov"]
points = [[17+i,98-i,110-i,71-2*i] for i in range(6)]
commands = []
expected = bytearray(data)
for track,n in (("t0",4),("t3",6)):
    for i in range(n):
        commands.append(f"curve {track} @20 {channels[i]} "+" ".join(map(str,points[i])))
        if track=="t0":
            for indices,value in zip(slots[i],points[i]):
                for off in indices:
                    expected[bone0+off]=value
        else:
            a,b,c,d = points[i]
            expected[cam0+4*i:cam0+4*i+4]=bytes([a,c,b,d])
script = write("all.ydl","\n".join(commands))
plan = run(editor,"preview",book,script)
segments = {s["track"]:s for s in plan["segments"]}
for track,n in (("t0",4),("t3",6)):
    s = segments[track]
    assert s["order"]==0 and s["incoming"]==[1,20] and s["from"]==0 and s["to"]==20
    assert [e["controls"] for e in s["changes"]]==points[:n]
    assert all(e["previous"]==old for e in s["changes"])
    if track=="t0":
        for i in (2,3):
            e=s["changes"][i]
            assert e["storedBefore"][0]==e["storedAfter"][0]==table[i]
after = out/"after.ydlp"
run(editor,"apply",book,script,plan["revision"],plan["nextRevision"],after)
assert run(editor,"info",after)["revision"]==plan["nextRevision"]
vmd = export(after,"edited",expected)
opened = out/"again.ydlp"
run(exchange,"import-vmd",vmd,opened)
assert run(editor,"show",opened)==run(editor,"show",after)
export(opened,"second",expected)
print("PASS ten asymmetric channels, effective slices, reserved markers, opaque padding and record order")


def apply(project,script,name):
    result = out/(name+".ydlp")
    p = run(editor,"preview",project,script)
    run(editor,"apply",project,script,p["revision"],p["nextRevision"],result)
    return result,p


single = write("one.ydl","curve t0 @20 rotation 11 21 101 109")
other,receipt = apply(opened,single,"other")
reference = expected.copy()
for offsets,value in zip(slots[3],[11,21,101,109]):
    for off in offsets:
        reference[bone0+off]=value
export(other,"one",reference)
restored = out/"undo.ydlp"
run(editor,"undo",other,opened,single,receipt["revision"],restored)
assert restored.read_bytes()==opened.read_bytes()
run(editor,"undo",after,book,script,plan["revision"],out/"base.ydlp")
assert (out/"base.ydlp").read_bytes()==book.read_bytes()
for first,last in [("stale",plan["nextRevision"]),(plan["revision"],"stale")]:
    run(editor,"apply",book,script,first,last,out/"refused.ydlp",error="stale preview")
run(editor,"apply",book,single,plan["revision"],plan["nextRevision"],out/"refused.ydlp",error="stale preview")
print("PASS subsequent single channel, independent reimport, stale approvals and both undos")

pre = write("pre.ydl",commands[0]+"\nshift t0 3")
post = write("post.ydl","shift t0 3\n"+commands[0].replace("@20","@23"))
a,p = apply(book,pre,"pre")
b,q = apply(book,post,"post")
assert a.read_bytes()==b.read_bytes() and p["segments"]==q["segments"]
assert q["segments"][0]["incoming"]==[4,23]
assert run(editor,"preview",book,write("old.ydl","distance t3 @20 -25")).get("segments") is None
print("PASS ordered shift, identity and old preview shape")

bad = [
    ("t0 @0 x 1 2 3 4","incoming segment"), ("t3 @21 fov 1 2 3 4","incoming segment"),
    ("t0 @19 x 1 2 3 4","missing key"), ("t2 @10 x 1 2 3 4","bone or camera"),
    ("t0 @20 fov 1 2 3 4","invalid bone"), ("t3 @20 lens 1 2 3 4","invalid camera"),
    ("t0 @20 x 1 2 3 128","integer"), ("t0 @20 x 1 2 3 -1","integer"),
    ("t0 @20 x 1 2 3 4.0","integer"), ("t0 @20 x 1 2 3","syntax"),
    ("t0 @20 x 20 20 107 107","unchanged"), ("t3 @20 x 1 2 3 4 extra","syntax"),
    ("t0 @20 x 1 2 3 4\n"+commands[0],"duplicate curve"),
]
for i,(line,reason) in enumerate(bad):
    patch = write(f"bad{i}.ydl","distance t3 @20 -25\ncurve "+line)
    run(editor,"apply",book,patch,"a","b",out/"refused.ydlp",error=reason)
print("PASS invalid batches reject without writes",len(bad))

for start in (0,9,20,21):
    locked = out/f"locked{start}.ydlp"
    locks = write(f"locks{start}.json",json.dumps([dict(id="lock",track="t0",pin="timeline",frames=[start,start+1])]))
    run(exchange,"import-vmd",source,locked,locks)
    run(editor,"preview",locked,single,error="protected" if start in (9,20) else None)
    if start==21:
        run(editor,"preview",locked,write("mixed.ydl",commands[0]+"\nrotate t0 @20 x 10"),error="protected")
print("PASS protected interior, endpoint and wider combined pose impact")

ambiguous = bytearray(data)
ambiguous[bone0+16]=42
conflict = out/"conflict.ydlp"
run(exchange,"import-vmd",write("conflict.vmd",ambiguous),conflict)
export(conflict,"preserved",ambiguous)
run(editor,"preview",conflict,write("clash.ydl",commands[1]),error="inconsistent")
isolated,_ = apply(conflict,single,"isolated")
for offsets,value in zip(slots[3],[11,21,101,109]):
    for off in offsets:
        ambiguous[bone0+off]=value
export(isolated,"isolated",ambiguous)
print("PASS reject only ambiguous channel and preserve unrelated discrepancies")


def package(obj):
    src = json.dumps(obj).encode()
    manifest = dict(version=1,mode="embedded",sourceSha256=sha256(src).hexdigest(),resources=[])
    header = json.dumps(manifest,separators=(",",":")).encode()
    return b"YDLP1"+pack("<I",len(header))+sha256(header).hexdigest().encode()+header+pack("<I",len(src))+src


# The rotation x1 lives entirely outside the first table. The first
# 16 bytes alone cannot establish that this edit happened.
tail_only = write("tail.ydl","curve t0 @20 rotation 9 20 107 107")
tail_book,tail_plan = apply(book,tail_only,"tail")
tail_expected = bytearray(data)
for index in (18,33,48):
    tail_expected[bone0+index]=9
export(tail_book,"tail",tail_expected)
change = tail_plan["segments"][0]["changes"][0]
assert change["storedBefore"]==change["storedAfter"] and change["controls"][0]==9
print("PASS effective change despite unchanged first table")

beat = scene["beats"][0]
write_track = beat["write"][0]
left = next(k for k in write_track["keys"] if k["frame"]==0)
write_track["keys"].remove(left)
# Other tracks still have frame-zero keys. Move only the destination track
# into the later beat; keep the original beat for all other records.
beat["frames"]=[0,100]
beat["write"].remove(write_track)
beat["write"].append(dict(track="t0",time="timeline",keys=[left]))
scene["beats"].append(dict(id="next",frames=[1,100],write=[write_track],solve=[],keep=[]))
run(editor,"preview",write("boundary.ydlp",package(scene)),single,error="incoming segment")
print("PASS no curve edit across beat ownership")
scene = run(editor,"show",book)
key = scene["beats"][0]["write"][0]["keys"][0]
key["curves"]=[]
run(editor,"preview",write("empty.ydlp",package(scene)),single,error="missing explicit curves")
assert source.read_bytes()==data
print("PASS missing curve and source preservation")
