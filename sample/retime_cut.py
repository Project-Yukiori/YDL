"""Run after retime_compare.py. Verify hard-cut compression by independent rational arithmetic."""
from fractions import Fraction
import json
import os
from pathlib import Path
import subprocess
import sys
from struct import pack_into

if not __debug__:
    raise RuntimeError("assertions required")
dll, fixture, out = map(Path, sys.argv[1:])
book = fixture/"take.ydlp"

out.mkdir()


def cli(*args, error=None):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True,
                       env=dict(os.environ,YDL_RENDERER="cpu"))
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"],p.stderr
        return
    assert p.returncode == 0,p.stderr
    return json.loads(p.stdout)


def save(name, **kw):
    path = out/(name+".json")
    path.write_text(json.dumps(kw),encoding="utf8")
    return path


def read(path):
    return json.loads(path.read_bytes())


# The timing fixture needs substituted lighting. Reuse the renderable two-cut
# scene and place its second cut and neighboring events on that same clock.
raw = bytearray((fixture/"twins.pmm").read_bytes())
inventory = cli("inspect",fixture/"twins.pmm",932)["timing"]
def at(f):
    return {104:420,112:432,116:444,119:449,120:450,128:456,132:480,192:600}.get(f,
        f+348 if f>132 else f)
for lane in inventory["tracks"]:
    for key in lane["keys"]:
        if key["frame"]:
            pack_into("<i",raw,key["offset"]+4,at(key["frame"]))
for marker in inventory["markers"]:
    if marker["active"]:
        pack_into("<i",raw,marker["offset"],at(marker["frame"]))
for name in ["actor.pmx","white.bmp","marker.x"]:
    (out/name).write_bytes((fixture/name).read_bytes())
(out/"twins.pmm").write_bytes(raw)
scope = save("scope",actor=7,tracks=["m7/b1","m7/f0","camera"],start=0,end=601,cuts=[47,449],locks=[])
book = out/"take.ydlp"
cli("import",out/"twins.pmm",932,scope,book)
original = book.read_bytes()
plan = save("compress",start=420,end=480,speed=[250,67])
preview = cli("retime-preview",book,plan)
args = ["retime-compare",book,plan,preview["token"]]
owners = {}
for f in range(601):
    if 420 <= f < 480:
        t = 427 if f == 449 else 420+int(Fraction(f-420)*Fraction(67,250)+Fraction(1,2))
        if t >= 436:
            assert f in (478,479)
            continue
    else:
        t = f if f < 420 else f-44
    owners.setdefault(t,[]).append(f)
assert owners[427]==[445,446,447,449] and owners[428]==[448,450,451]
assert owners[436]==[480] and set(owners)==set(range(557))
expected = {t:g for t,g in owners.items() if len(g)>1}

for label,pick in [("compress",[480,448,449,444]),("away",[420])]:
    root = out/label
    selection = save(label+"-frames",frames=pick,maxSourceFrames=601)
    assert cli(*args,root,selection)==preview
    mapping = read(root/"mapping.json")
    assert mapping["inserted"]==[] and mapping["unpaired"]==[478,479]
    actual = {}
    for row in mapping["merged"]:
        actual.setdefault(row["target"],[]).extend(range(row["first"],row["last"]+1))
    assert actual==expected
    rows = read(root/"compare.json")
    pairs = [(444,426),(448,428),(449,427),(450,428),(480,436)] if label=="compress" else [(420,420)]
    assert [(r["f"],r["target"]) for r in rows]==pairs
    assert [(r["source"],r["target"]) for r in mapping["samples"]]==pairs
    for r,s in zip(rows,mapping["samples"],strict=True):
        assert s["shared"]==(s["target"] in expected)
        assert s["cutSide"]=={449:"left",450:"right"}.get(s["source"])
        assert s["error"]["cutAdjustment"]==(-1 if s["source"]==449 else 0)
        assert all(s[k]==r[k] and (root/r[k]).exists() for k in ("left","right"))
    if label=="compress":
        assert rows[1]["right"]!=rows[3]["right"]
        assert (root/rows[1]["right"]).read_bytes()==(root/rows[3]["right"]).read_bytes()
    print("PASS",label,"complete disjoint source ranges, cut order and unpaired tail")

for f in [478,479]:
    dest = out/f"bad-{f}"
    selection = save(dest.name,frames=[f],maxSourceFrames=601)
    cli(*args,dest,selection,error=f"frame {f} mapped outside [420,436)")
    assert not dest.exists() and not list(out.glob(dest.name+".*.tmp"))
    print("PASS reject selected out-of-range sample",f)
assert book.read_bytes()==original
