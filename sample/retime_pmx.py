"""Two authored actors. The model library is never part of the project."""
import json
from pathlib import Path
import struct
import subprocess
import sys
import wave
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")
dll, out = sys.argv[1], Path(sys.argv[2]).resolve()
out.mkdir()
library = out / "private-library"
library.mkdir()
project = out / "original"
project.mkdir()
source = project / "take.pmm"
lead = library / "lead.pmx"
other = library / "support.pmx"
pixels = library / "white.bmp"
pmx = model(timing=True)
white = bitmap((255, 255, 255))
lead.write_bytes(pmx)
other.write_bytes(pmx.replace(b"shirt", b"cloth"))


def cli(*args, error=None):
    p = subprocess.run(["dotnet", dll, *map(str, args)], capture_output=True)
    assert library.name.encode() not in p.stdout + p.stderr
    context = ("bound operation" if args[0] == "--pmx" else args[0], p.stderr)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], context
        assert not (project / "blocked.ydlp").exists()
    else:
        assert p.returncode == 0, context
        return json.loads(p.stdout) if p.stdout else None


def save(name, data):
    path = project / (name + ".json")
    path.write_text(json.dumps(data), encoding="utf-8")
    return path


def snapshot(folder):
    return {p.name: p.read_bytes() for p in folder.iterdir() if p.is_file()}


def ok(name):
    print("PASS", name, flush=True)


cli("timing-sample", source)
raw = source.read_bytes()
actors = cli("assets", source, 932)["actors"]
assert [(m["index"], m["name"], m["native"]) for m in actors] == [(7, "Twin", "missing"), (19, "Twin", "missing")]
a, b = [m["record"] for m in actors]
assert a != b
bind = ["--pmx", 7, a, lead, "--pmx", 19, b, other]
pixels.write_bytes(white)
(project/"marker.x").write_text("xof 0303txt 0032", encoding="ascii")
with wave.open(str(project/"cues.wav"), "wb") as audio:
    audio.setparams((1,1,3000,0,"NONE","not compressed"))
    audio.writeframes(bytes([128])*30000)
assets = snapshot(library)


def rewrite(data, timing, remap, camera=None):
    image = bytearray(data)
    for row in timing["tracks"]:
        for key in row["keys"][1:]:
            offset = key["offset"] + 4
            frame = key["frame"]
            assert struct.unpack_from("<i", data, offset)[0] == frame
            mapping = camera if camera and row["track"] == "camera" else remap
            struct.pack_into("<i", image, offset, mapping[frame])
    for item in timing["markers"]:
        if item["active"]:
            assert struct.unpack_from("<i", data, item["offset"])[0] == item["frame"]
            struct.pack_into("<i", image, item["offset"], remap[item["frame"]])
    return bytes(image)


initial = cli(*bind, "inspect", source, 932)["timing"]
original = rewrite(raw, initial, {420:47,432:48,438:96,444:108,449:119,450:120,456:132,480:144,540:180,600:240},
                   {420:47,449:48,450:119,480:120,600:240})
source.write_bytes(original)
absolute = dict(track="camera",start=0,end=47)
relative = dict(track="m7/f1",start=96,end=120,pin="relative")
scope = dict(actor=7,start=0,end=241,tracks=["m7/b1","m7/f0","m7/f1","camera"],cuts=[47,119],locks=[absolute,relative])
book = project/"take.ydlp"
timing = cli(*bind,"import",source,932,save("scope",scope),book)["timing"]
free = project/"free.ydlp"
cli(*bind,"import",source,932,save("free",dict(scope,locks=[])),free)
local = save("local",dict(start=96,end=144,length=72,audioAnchors=[47,48,96,108,119,120,132,144,180]))
whole = save("whole",dict(speed=[1,2]))
before = snapshot(project)


def stretch(label, base, request, target):
    preview = cli(*bind,"retime-preview",base,request)
    expected = rewrite(original,timing,target)
    result = project/(label+".ydlp")
    assert cli(*bind,"retime-apply",base,request,preview["token"],result) == preview
    assert cli(*bind,"info",result)["revision"] == preview["token"]
    native = project/(label+".pmm")
    assert cli(*bind,"export",result,native) == cli(*bind,"inspect",native,932)
    assert native.read_bytes() == expected
    save(label+"-preview",preview)
    return preview,result


preview, timed = stretch("slow",book,local,{47:47,48:48,96:96,108:114,119:131,120:132,132:150,144:168,180:204,240:264})
report = preview["report"]
assert report["mapping"]["shift"] == 24 and report["mapping"]["to"] == [96,168]
assert report["locksAfter"] == [absolute,dict(relative,end=132)]
assert report["cuts"] == [{"from":[47,48],"to":[47,48]},{"from":[119,120],"to":[131,132]}]
assert [x["target"] for x in report["anchors"]] == [47,48,96,114,131,132,150,168,204]
assert report["physicsRecompute"] == [0,265] and not report["audio"]["resampled"]
ok("local mapping, absolute and relative locks, cuts, anchors and complete PMM bytes")
full, expanded = stretch("double",free,whole,{47:95,48:96,96:192,108:216,119:239,120:240,132:264,144:288,180:360,240:480})
assert full["scope"]["cuts"] == [95,239]
ok("whole project speed, adjacent cuts, export and reopen")


def observe(path):
    frames = [96,108,114,120,132]
    query = save("observe",dict(actor=7,tracks=["m7/f1"],start=95,end=134,detail=True,verifyFrames=frames))
    result = cli(*bind,"observe",path,query)
    assert result["verified"] == [dict(frame=f,equal=True) for f in frames]
    return {x["frame"]:x["pose"]["weight"] for x in result["traces"][0]["samples"]}


old, new = observe(book), observe(timed)
assert old[108] == new[114] == 1 and old[120] == new[132] == 0
assert old[96] == new[96] == 0 and old[114] == .5 and abs(new[120]-2/3)<1e-6
ok("same-frame and event-time blink weights including interpolated samples")

edit = save("edit",[dict(track="m7/f0",frame=150,action="weight",values=[.5])])
token = cli(*bind,"preview",timed,edit)["token"]
edited = project/"edited.ydlp"
cli(*bind,"apply",timed,edit,token,edited)
cli(*bind,"undo",edited,token,project/"again.ydlp")
assert (project/"again.ydlp").read_bytes() == timed.read_bytes()
for path, approval, base in [(timed,preview,book),(expanded,full,free)]:
    restored = project/("undo-"+path.name)
    cli(*bind,"undo",path,approval["token"],restored)
    assert restored.read_bytes() == base.read_bytes()
    native = restored.with_suffix(".pmm")
    cli(*bind,"export",restored,native)
    assert native.read_bytes() == original
ok("edit after retime, stepwise undo and byte-exact restoration")

blocked = project/"blocked.ydlp"
approval = preview["token"]


def reject(reason, selection=bind, request=local):
    state = snapshot(project)
    cli(*selection,"retime-preview",book,request,error=reason)
    cli(*selection,"retime-apply",book,request,approval,blocked,error=reason)
    assert state == snapshot(project)


reject("explicit PMX",[])
reject("explicit PMX",bind[:4])
reject("stale PMM record",["--pmx",7,b,lead,*bind[4:]])
reject("changed dependency",[*bind[:3],other,*bind[4:]])
for path, replacement in [(lead,other.read_bytes()),(pixels,bitmap((1,2,3)))]:
    path.write_bytes(replacement)
    try:
        reject("changed dependency")
    finally:
        path.write_bytes(assets[path.name])
cli("info",timed,error="explicit PMX")
ok("both commands require fresh record, model and texture validation")

reject("invalid project or request JSON",request=save("authority",dict(length=482,pmx=str(lead))))
reject("absolute lock camera",request=whole)
reject("camera 119/120",request=save("partial",dict(start=120,end=144,length=36)))
other_plan = save("changed",dict(start=96,end=144,length=96))
cli(*bind,"retime-apply",book,other_plan,approval,blocked,error="stale preview")
cli(*bind,"retime-apply",book,local,full["token"],blocked,error="stale preview")
cli(*bind,"retime-apply",book,local,approval,library/"outside.ydlp",error="save in template")
cli(*bind,"retime-apply",book,local,approval,book,error="destination exists")
for command in ("vmd-draft","legacy-inspect","export-vmd","clip-list"):
    cli(*bind,command,book,error="not supported")
assert all((project/name).read_bytes() == data for name,data in before.items())
assert snapshot(library) == assets
assert all(library.name.encode() not in file.read_bytes() for file in project.glob("*.ydlp"))
ok("authority, absolute lock, partial cut, changed plan, stale token and destinations")
