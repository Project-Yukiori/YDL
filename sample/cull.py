"""Self-authored red front and blue lining. Check decoded public compare frames."""
import json
import math
from pathlib import Path
from struct import pack, pack_into, unpack_from
import subprocess
import sys
import zlib
from pmm.rig import bitmap, integer, model, text

if not __debug__:
    raise RuntimeError("assertions required")
dll,out = sys.argv[1],Path(sys.argv[2])
out.mkdir()


def cli(*args):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    assert p.returncode==0,(args,p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def png(path):
    data = path.read_bytes()
    width,height,bits,mode,_,_,interlace = unpack_from(">IIBBBBB",data,16)
    assert (width,height,bits,interlace)==(800,600,8,0) and mode in (2,6)
    step = 4 if mode==6 else 3
    size = width*step
    pos = 8
    chunks = []
    while pos<len(data):
        n,kind = unpack_from(">I4s",data,pos)
        if kind==b"IDAT":
            chunks.append(data[pos+8:pos+8+n])
        pos += n+12
    raw = zlib.decompress(b"".join(chunks))
    rows = [bytearray(size)]
    for y in range(height):
        start = y*(size+1)
        kind = raw[start]
        row = bytearray(raw[start+1:start+size+1])
        prior = rows[-1]
        assert kind<=4
        if kind:
            for i in range(size):
                a = row[i-step] if i>=step else 0
                b = prior[i]
                c = prior[i-step] if i>=step else 0
                if kind==4:
                    p = a+b-c
                    da,db,dc = abs(p-a),abs(p-b),abs(p-c)
                    v = a if da<=db and da<=dc else b if db<=dc else c
                else:
                    v = a if kind==1 else b if kind==2 else (a+b)//2
                row[i] = (row[i]+v)&255
        rows.append(row)
    return lambda x,y: tuple(rows[y+1][step*x:step*x+3])


red,blue = (1,0,0),(0,0,1)
front = [0,1,2]
back = [2,1,0]


def rig(reverse,animated):
    def panels(vertices,materials,mouth):
        vertices.clear()
        materials.clear()
        # Cross product -Z points at the camera at (0,12.4,-26).
        for x,y in [(-2,-2),(0,2),(2,-2)]:
            vertices.append(pack("<8fBBf",x,y+12.4,0,0,0,-1,.5,.5,0,int(animated),1))
        layers = [("outer",red,front),("lining",blue,back)]
        materials.extend(reversed(layers) if reverse else layers)
        return integer(1)+text("笑い")+text("")+pack("<BBiB3f",3,1,1,1,0,.3,0)
    data = model(blend=panels)
    for color in (red,blue):
        old = pack("<11fB5f",*color,1,0,0,0,1,*[c*.4 for c in color],1,0,0,0,0,0)
        assert data.count(old)==1
        data = data.replace(old,pack("<11fB5f",*color,1,0,0,0,1,*color,0,0,0,0,0,0))
    return data


def parity(book):
    folder = book.parent
    def save(name,data):
        path = folder/(name+".json")
        path.write_text(json.dumps(data),encoding="utf-8")
        return path

    summary = cli("feedback","summary",book)["data"]
    selection = {k:summary[k] for k in ("actor","modelSha256","revision")}
    rules = save("policy",dict(range=dict(selection,start=19,end=76,track="m7/b1"),targets=[30],keep=[65],
        maxRounds=1,maxEdits=1,maxDeltaDegrees=12,minGain=.1,margin=.04,plants=[],contacts=[],
        points=[dict(name="head",bone="m7/b5",local=[0,1,-.6])]))
    audit = cli("feedback","audit",book,rules)["data"]
    edits = [dict(track="m7/b1",frame=30,action="hingeZ",values=[-14])]
    patch = save("patch",dict(audit=audit["audit"],rounds=[edits]))
    a,b = folder/"feedback",folder/"direct"
    preview = cli("feedback","preview",book,rules,patch,"--frames",a)["data"]
    ordinary = save("ordinary",edits)
    direct = cli("preview",book,ordinary)
    assert preview["report"]["pmOut"]==direct["pmOut"]
    frames = audit["frames"]
    cli("compare",book,ordinary,direct["token"],b,",".join(map(str,frames)))
    for f in frames:
        for side in "ab":
            name = f"{side}{f}.png"
            assert (a/name).read_bytes()==(b/name).read_bytes()
    assert (a/"compare.json").read_bytes()==(b/"compare.json").read_bytes()
    assert [row["f"] for row in json.loads((a/"compare.json").read_bytes()) if row["changed"]]==[30]
    print("PASS feedback and compare agree on all paired frames",len(frames),flush=True)


def test(reverse,behind,animated=False):
    folder = out/("arm" if animated else f"order-{int(reverse)}-rear-{int(behind)}")
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(rig(reverse,animated))
    (folder/"white.bmp").write_bytes(bitmap((255,255,255)))
    (folder/"marker.x").write_text("xof 0303txt 0032\nMesh M { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n",encoding="ascii")
    raw = folder/"take.pmm"
    cli("sample",raw)
    if behind:
        inventory = cli("inspect",raw,932)["timing"]
        initial = next(t for t in inventory["tracks"] if t["track"]=="camera")["keys"][0]
        data = bytearray(raw.read_bytes())
        pack_into("<f",data,initial["offset"]+32,math.pi)
        raw.write_bytes(data)
    book = folder/"original.ydlp"
    scope = folder/"scope.json"
    scope.write_text(json.dumps(dict(actor=7,start=0,end=76,tracks=["m7/f0","m7/b1"] if animated else ["m7/f0"],locks=[])),encoding="ascii")
    cli("import",raw,932,scope,book)
    edits = folder/"edit.json"
    edits.write_text(json.dumps([dict(track="m7/f0",frame=34,action="weight",values=[.25])]),encoding="ascii")
    before = {p:p.read_bytes() for p in folder.iterdir()}
    proposal = cli("preview",book,edits)
    frames = folder/"frames"
    assert cli("compare",book,edits,proposal["token"],frames,"0,34")==proposal
    assert all(p.read_bytes()==data for p,data in before.items())
    rows = json.loads((frames/"compare.json").read_bytes())
    pixel = png(frames/"a0.png")
    want = (0,0,255) if behind else (255,0,0)
    # Check both actor centers and an interior grid well clear of antialiased edges.
    for center in [301,499]:
        for y in range(294,329,4):
            for x in range(center-16,center+17,4):
                actual = pixel(x,y)
                assert actual==want,(folder.name,x,y,actual,want)
    assert pixel(400,300)==(227,235,240)
    assert rows[0]["changed"]==0 and rows[1]["changed"]>0
    if animated:
        parity(book)
        assert all(p.read_bytes()==data for p,data in before.items())
    print("PASS visible panels, unchanged input and same-frame edit",folder.name,flush=True)


for behind in [False,True]:
    for reverse in [False,True]:
        test(reverse,behind)
test(False,False,animated=True)
