"""Scalar PMM oracle and actual application readback. No render or image inputs."""
from fractions import Fraction
from pathlib import Path
from struct import unpack_from, pack
import json
import subprocess
import sys
import wave
from pmm.rig import model, bitmap

if not __debug__:
    raise RuntimeError("assertions required")
dll, name = sys.argv[1:]
root = Path(name).resolve()
root.mkdir()


def files():
    return {p:p.read_bytes() if p.is_file() else None for p in root.rglob("*")}


def cli(*args, reject=False):
    check = reject or "retime-expression" in args
    if check:
        previous = files()
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    if check:
        assert previous == files()
        assert b"private-" not in p.stdout+p.stderr
    assert p.returncode == int(reject), (args[0],p.stderr[:300])
    if reject:
        assert not p.stdout and json.loads(p.stderr)["error"]
    else:
        assert not p.stderr
        return json.loads(p.stdout) if p.stdout else None


def save(label, obj):
    path = folder/(label+".json")
    path.write_text(json.dumps(obj),encoding="utf8")
    return path


def f32(value):
    return unpack_from("<f",pack("<f",value))[0]


def evaluate(keys, f):
    for (left,x),(right,y) in zip(keys,keys[1:]):
        if f <= right:
            return f32(((right-f)*x+(f-left)*y)/(right-left))
    return keys[-1][1]


def prepare(timing):
    global folder, book, raw, original, lanes, scope, cut
    folder = root/("private-clock" if timing else "private-eyes")
    folder.mkdir()
    (folder/"actor.pmx").write_bytes(model(timing=timing,continuity=not timing))
    (folder/"white.bmp").write_bytes(bitmap((255,255,255)))
    (folder/("marker.x" if timing else "ribbon.x")).write_bytes(
        b"xof 0303txt 0032\nMesh Bar { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }")
    if timing:
        with wave.open(str(folder/"cues.wav"),"wb") as audio:
            audio.setparams((1,1,3000,0,"NONE","not compressed"))
            audio.writeframes(bytes([128])*61000)
    raw,book = folder/"scene.pmm",folder/"book.ydlp"
    cli("timing-sample" if timing else "continuity-sample",raw)
    original = raw.read_bytes()
    cut = 449 if timing else 19
    scope = dict(actor=7,start=0,end=601 if timing else 261,tracks=["m7/f0","m7/f1"],cuts=[cut],locks=[])
    data = cli("import",raw,932,save("scope",scope),book)
    lanes = {}
    for row in data["timing"]["tracks"]:
        if "/f" not in row["track"]:
            continue
        values = [(0,0.)]
        for key in row["keys"][1:]:
            ident,f,_,_,v = unpack_from("<iiiif",original,key["offset"])
            assert (ident,f)==(key["objectIndex"],key["frame"])
            values.append((f,v))
        lanes[row["track"]] = values


def window(a,b):
    return dict(start=a,end=b)


def band(i,low,high=1):
    return dict(track=f"m7/f{i}",min=low,max=high)


def query(label, timing, before, after, bands, basis="mapped", apply=False):
    plan = save(label,timing)
    spec = dict(actor=7,basis=basis,before=window(*before),after=window(*after),conditions=bands,detail=True)
    request = save(label+"-query",spec)
    args = ("retime-expression",book,plan,request)
    answer = cli(*args)
    assert answer == cli(*args)
    preview = cli("retime-preview",book,plan)
    assert all(answer[k]==preview[k] for k in ["revision","token","pmIn","pmOut"])
    report = answer["expression"]
    start,end = timing.get("start",0),timing.get("end",scope["end"])
    speed = timing.get("speed",[end-start,timing.get("length",end-start)])
    ratio = Fraction(speed[1],speed[0])
    def mapped(f):
        if f < start:
            return f
        if f >= end:
            return f+int((end-start)*ratio+Fraction(1,2))-(end-start)
        if f==cut:
            return mapped(f+1)-1
        return start+int((f-start)*ratio+Fraction(1,2))
    ids = [c["track"] for c in bands]
    for side,(lo,hi) in (("before",before),("after",after)):
        expected = [[(f if side=="before" else mapped(f),w) for f,w in lanes[i]] for i in ids]
        rows = report[side+"Samples"]
        assert [r["frame"] for r in rows]==list(range(lo,hi))
        for row in rows:
            assert len(row["weights"])==len(ids)
            for k,got in zip(expected,row["weights"]):
                assert abs(evaluate(k,row["frame"])-got)<1e-6
        hit = [r["frame"] for r in rows if all(c["min"]<=w<=c["max"] for c,w in zip(bands,r["weights"]))]
        runs = report["together"][side]
        assert hit==[f for r in runs for f in range(r["start"],r["end"])]
    if apply:
        target = folder/(label+".ydlp")
        cli("retime-apply",book,plan,answer["token"],target)
        for actor in (7,19):
            tracks = [i.replace("m7/",f"m{actor}/") for i in ids]
            watch = save(label+str(actor),dict(actor=actor,tracks=tracks,start=after[0],end=after[1],detail=True))
            traces = cli("observe",target,watch)["traces"]
            for i,t in enumerate(traces):
                for s,row in zip(t["samples"],report["afterSamples"],strict=True):
                    want = evaluate([(mapped(f),w) for f,w in lanes[tracks[i]]],s["frame"])
                    assert abs(s["pose"]["weight"]-want)<1e-6 and s["frame"]==row["frame"]
                    if actor==7:
                        assert s["pose"]["weight"]==row["weights"][i]
        restored = folder/(label+"-undo.ydlp")
        cli("undo",target,answer["token"],restored)
        assert restored.read_bytes()==book.read_bytes() and raw.read_bytes()==original
    print("PASS",label,"independent scalar samples, intersection, deterministic preview and protection",flush=True)
    return report


prepare(False)
eyes = [band(0,.28,.31),band(3,.4)]
# 40.6 source frames: smile .289, wink .4. Neither neighboring integer qualifies.
r = query("stretch",dict(speed=[1,5]),(18,50),(90,250),eyes,apply=True)
assert not r["together"]["before"] and r["together"]["activeInserted"]==[window(203,204)]
assert not r["together"]["gained"]
blink = query("blink",dict(speed=[1,2]),(18,39),(36,78),[band(1,.24,.26),band(0,0,.01)])
assert blink["together"]["activeInserted"]
print("PASS inserted overlaps between clear endpoints for wink and blink",flush=True)

prepare(True)
smile = [band(0,.79),band(1,.49)]
slow = dict(start=420,end=480,length=120)
held = query("hold",slow,(419,481),(419,541),smile,apply=True)
assert held["tracks"][0]["activity"]["before"][0]["leave"]==457
assert held["tracks"][0]["activity"]["after"][0]["leave"]==493
assert any(p["source"]==449 and p["error"]["cutAdjustment"]==1 for p in held["coverage"]["pairs"])
fast = dict(start=420,end=480,speed=[250,67])
r = query("compress",fast,(420,481),(420,437),smile,apply=True)
assert r["coverage"]["unpaired"]==[window(478,480)]
assert r["coverage"]["reversals"]==[dict(source=449,previousTarget=428,target=427)]
assert [p["source"] for p in r["coverage"]["pairs"] if p["target"]==427]==[445,446,447,449]
early = query("early",fast,(419,461),(419,461),smile,"absolute")
assert early["together"]["onsetShift"]<0
partial = query("partial",slow,(440,445),(440,445),smile,"absolute")
assert partial["tracks"][0]["activity"]["before"][0]["enter"] is None
assert partial["tracks"][0]["activity"]["before"][0]["leave"] is None
assert partial["tracks"][0]["activity"]["onsetShift"] is None
unchanged = query("unchanged",dict(start=451,end=480,length=58),(430,451),(430,451),smile,"absolute")
assert unchanged["tracks"][1]["peak"]["delta"]==0 and not unchanged["together"]["gained"]
print("PASS clipped holds, earlier absolute entry, unchanged track, cut reversal, shared and absent frames",flush=True)

spec = dict(actor=7,conditions=smile,basis="absolute",before=window(419,461),after=window(419,461))
plan = save("slow",slow)
for bad in [dict(actor=19),dict(basis="guess"),dict(conditions=[]),dict(conditions=smile*2),
            dict(conditions=[band(0,.8,.2)]),dict(conditions=[band(90,0)]),dict(before=window(0,0)),
            dict(after=window(419,462)),dict(after=window(0,9000)),dict(path="private-name")]:
    cli("retime-expression",book,plan,save("bad",spec|bad),reject=True)
fixed = folder/"lock.ydlp"
cli("import",raw,932,save("lock",scope|dict(locks=[dict(track="m7/f0",start=430,end=433)])),fixed)
request = save("query",spec)
cli("retime-expression",fixed,plan,request,reject=True)
cli("retime-expression",book,plan,request,folder/"forbidden",reject=True)
print("PASS invalid selection, lock and output refusal preserve files",flush=True)

library = root/"private-library"
library.mkdir()
pmx = library/"outside.pmx"
pmx.write_bytes(model(timing=True))
(library/"white.bmp").write_bytes(bitmap((255,255,255)))
a,b = [m["record"] for m in cli("assets",raw,932)["actors"]]
bind = ["--pmx",7,a,pmx,"--pmx",19,b,pmx]
external = folder/"external.ydlp"
cli(*bind,"import",raw,932,save("scope",scope),external)
cmd = ("retime-expression",external,plan,request)
assert cli(*bind,*cmd)["expression"]==cli("retime-expression",book,plan,request)["expression"]
cli(*cmd,reject=True)
cli(*bind[:4],*cmd,reject=True)
cli("--pmx",7,b,pmx,*bind[4:],*cmd,reject=True)
print("PASS external parity and fresh explicit selection")
