"""Native FK patch oracle. Generate the source from the existing two-actor contact scene."""
import json
import math
from pathlib import Path
import struct
import subprocess
import sys
from pmm.rig import model, bitmap, text

if not __debug__:
    raise RuntimeError("assertions required")

dll, out = sys.argv[1], Path(sys.argv[2])
out.mkdir()
rig = out / "rig"
rig.mkdir()


def save(name, obj):
    path = out / (name+".json")
    path.write_text(json.dumps(obj, indent=2), encoding="utf-8")
    return path


def cli(*args, error=None):
    p = subprocess.run(["dotnet", dll, *map(str,args)], capture_output=True)
    if error:
        assert p.returncode == 1 and error in json.loads(p.stderr)["error"], (args,p.stderr)
        return json.loads(p.stderr)
    assert p.returncode == 0, (args,p.stderr)
    return json.loads(p.stdout) if p.stdout else None


def bone(actor, i):
    return f"m{actor}/b{i}"


def chain(actor, ids, axis="Z", radius=45):
    return [dict(track=bone(actor,i), pmxIndex=i, axis=axis, min=-radius, max=radius) for i in ids]


def probe(actor, i, point, accessory=2, target=(0,.5,0), vertex=None):
    return dict(source=bone(actor,i), point=point, axis=[0,0,1], targetPoint=target,
                tolerance=.00005, vertex=vertex, accessory=accessory)


def fixture():
    (rig/"actor.pmx").write_bytes(model())
    (rig/"white.bmp").write_bytes(bitmap((255,255,255)))
    prism = """xof 0303txt 0032
Mesh Box {
8;
-1;-.5;-1;,1;-.5;-1;,1;.5;-1;,-1;.5;-1;,
-1;-.5;1;,1;-.5;1;,1;.5;1;,-1;.5;1;;
6;
4;0,3,2,1;,4;4,5,6,7;,4;0,1,5,4;,4;0,4,7,3;,4;1,2,6,5;,4;3,7,6,2;;
}
"""
    for name in ("table","grip","marker"):
        (rig/(name+".x")).write_text(prism,encoding="ascii")
    raw = rig/"source.pmm"
    cli("contact-sample",raw)
    tracks = cli("inspect",raw,932)["timing"]["tracks"]
    keys = {(t["track"],k["frame"]):k for t in tracks for k in t["keys"]}
    data = bytearray(raw.read_bytes())

    def turn(actor, i, f, deg):
        a = math.radians(deg)/2
        offset = keys[bone(actor,i),f]["offset"]+44
        struct.pack_into("<4f",data,offset,0,0,math.sin(a),math.cos(a))

    turn(7,3,4,12)
    turn(7,2,12,-10)
    yaw = math.radians(70)/2
    struct.pack_into("<4f",data,keys["m7/b5",40]["offset"]+44,0,math.sin(yaw),0,math.cos(yaw))
    for f in range(29,36):
        turn(19,3,f,3*(4-abs(f-32)))
    # Leaning partner's left rim traces an arc about actor 7's upper arm.
    # Position is constructed independently from the proposed solution and the FK engine.
    for f in range(21,25):
        a = math.radians((f-20)*4)
        x = -2.205 + .34*math.cos(a) + 3.06*math.sin(a)
        y = 13 + .34*math.sin(a) - 3.06*math.cos(a)
        lean = math.radians(-2.5*(f-20))
        tx = x - (-1.545*math.cos(lean) - 9.94*math.sin(lean))
        ty = y - (-1.545*math.sin(lean) + 9.94*math.cos(lean))
        struct.pack_into("<2f",data,keys["m19/b0",f]["offset"]+32,tx,ty)
    path = rig/"edited.pmm"
    path.write_bytes(data)
    return path,keys


source, records = fixture()
original = source.read_bytes()


def project(label, actor=7, extra=(), path=source):
    selection = dict(actor=actor, start=0, end=49, tracks=[bone(actor,i) for i in (1,2,3,5)],
                     locks=[dict(track=bone(actor,4),start=0,end=49), *extra])
    book = rig/(label+".ydlp")
    scope = save(label+"-scope",selection)
    cli("import", path, 932, scope, book)
    return book,scope


def request(book, start, end, joints, goal, mode="contact"):
    info = cli("info",book)
    actor = info["scope"]["actor"]
    # Planted lower-body and shirt vertices are protected proxies, not foot IK.
    watch = [probe(actor,0,[0,0,0],vertex=v) for v in (0,8)]
    return dict(revision=info["revision"], actor=actor, start=start, end=end, joints=joints, goal=goal, mode=mode,
                iterations=48, maxError=.00005 if mode=="contact" else .001, maxStep=30, maxAcceleration=48,
                protect=watch)


a, scope_a = project("actor7")
b, scope_b = project("actor19",19)
table = request(a,3,6,chain(7,[3,2,1]),probe(7,3,[0,-.56,-.19],vertex=72))
hands = request(a,20,26,chain(7,[3,2],radius=1)+chain(7,[1]),dict(
    probe(7,3,[.34,-.16,-.19],None,[-.34,-.16,-.19],60),targetBone="m19/b3"))
grip = request(b,28,37,chain(19,[3,2]),probe(19,3,[-.34,-.16,-.19],8,[1,0,0],68))
gaze = request(a,39,42,chain(7,[5],"Y",120),dict(
    probe(7,5,[0,0,0],None,[0,0,0]),targetBone="m19/b5"),"gaze")


def solve(label, book, scope, options):
    plan = save(label+"-request",options)
    before = {p:p.read_bytes() for p in rig.iterdir()}
    preview = cli("solve-preview",book,plan)
    assert before == {p:p.read_bytes() for p in rig.iterdir()}
    save(label+"-preview",preview)
    dest = rig/(label+"-solved.ydlp")
    assert cli("solve-apply",book,plan,preview["token"],dest) == preview
    info = cli("info",dest)
    assert info["revision"] == preview["nextRevision"]
    assert list(json.loads(dest.read_bytes())["history"][-1][0]) == ["track","frame","action","values"]
    copy = rig/(label+".pmm")
    cli("export",dest,copy)
    updated = copy.read_bytes()
    expected = bytearray(original)
    start,end = options["start"],options["end"]
    for change in preview["changes"]:
        track,f = change["track"],change["frame"]
        assert start < f < end-1 and change["impact"] == [f,f+1]
        record = records[track,f]
        assert change["objectIndex"] == record["objectIndex"]
        pos = record["offset"]+44
        assert change["offset"] == pos and track in [j["track"] for j in options["joints"]]
        axis = change["action"][-1]
        angle = math.radians(change["after"][0])/2
        xyz = [math.sin(angle) if c==axis else 0 for c in "XYZ"]
        q = struct.unpack_from("<4f",updated,pos)
        assert math.dist(q,xyz+[math.cos(angle)]) < 1e-6
        expected[pos:pos+16] = updated[pos:pos+16]
    assert expected == updated != original
    audit = preview["audit"]
    assert audit["unchangedGuards"] == [start-.5,start,end-1,end-.5]
    assert audit["peakError"] <= options["maxError"]
    for item in audit["review"]:
        assert all(p["drift"] == 0 and p["before"] == p["after"] for p in item["protectedPoints"])
    fresh = rig/(label+"-fresh.ydlp")
    cli("import",copy,932,scope,fresh)
    assert json.loads(fresh.read_bytes())["history"] == []
    query = dict(actor=options["actor"],tracks=[options["goal"]["source"],bone(options["actor"],4)],
                 start=0,end=49,detail=True,contact=options["goal"],verifyFrames=[start,start+1,end-1])
    obs = save(label+"-observe",query)
    report = cli("observe",fresh,obs)
    old = cli("observe",book,obs)
    assert all(k["equal"] for k in report["observation"]["verified"])
    after = report["contact"]["samples"]
    assert after[:start+1] == old["contact"]["samples"][:start+1]
    assert after[end-1:] == old["contact"]["samples"][end-1:]
    for item in audit["review"]:
        f = item["frame"]
        assert item["after"] == after[f] and item["before"] == old["contact"]["samples"][f]
        if options["mode"]=="gaze":
            assert after[f]["gazeDegrees"] <= options["maxError"]
        else:
            assert after[f]["range"] <= options["maxError"] and after[f]["vertexHit"]["nearSurface"]
    restored = rig/(label+"-undo.ydlp")
    cli("undo",dest,preview["nextRevision"],restored)
    assert restored.read_bytes() == book.read_bytes()
    assert source.read_bytes() == original
    print("PASS native FK, readback, guards and undo",label,flush=True)
    return preview,dest


def startup_light(baseline):
    # The fixture contains one 37-byte initial light key and no extra keys,
    # then the saved color and direction. Only zero the latter for the replay.
    light = records["light",0]["offset"]
    assert struct.unpack_from("<i",original,light+37) == (0,)
    saved = light+37+4+12
    assert original[saved:saved+12] == original[light+24:light+36] != bytes(12)
    data = bytearray(original)
    data[saved:saved+12] = bytes(12)
    source = rig/"zero.pmm"
    source.write_bytes(data)
    book,_ = project("zero",path=source)
    plan = save("zero-request",dict(table,revision=cli("info",book)["revision"]))
    preview = cli("solve-preview",book,plan)
    assert preview["substitutedSavedLight"] and "initial light key" in preview["warning"]
    assert not baseline["substitutedSavedLight"] and baseline["warning"] is None
    assert preview["changes"] == baseline["changes"] and preview["audit"] == baseline["audit"]
    dest = rig/"zero-solved.ydlp"
    assert cli("solve-apply",book,plan,preview["token"],dest) == preview
    exported = rig/"zero-edited.pmm"
    cli("export",dest,exported)
    expected = bytearray((rig/"desk.pmm").read_bytes())
    expected[saved:saved+12] = bytes(12)
    assert exported.read_bytes() == expected and source.read_bytes() == data
    print("PASS zero saved light, unchanged FK and byte-exact lighting",flush=True)

    data[light+24:light+36] = bytes(12)
    dark = rig/"dark.pmm"
    dark.write_bytes(data)
    book,_ = project("dark",path=dark)
    plan = save("dark-request",dict(table,revision=cli("info",book)["revision"]))
    before = {p:p.read_bytes() for p in rig.iterdir()}
    cli("solve-preview",book,plan,error="invalid initial light direction")
    cli("solve-apply",book,plan,"invalid",rig/"blocked-light.ydlp",error="invalid initial light direction")
    assert before == {p:p.read_bytes() for p in rig.iterdir()}
    print("PASS invalid initial light refuses preview and apply",flush=True)


desk,solved = solve("desk",a,scope_a,table)
startup_light(desk)
bend,_ = solve("elbow",a,scope_a,dict(table,start=11,end=14))
assert [c["track"] for c in bend["changes"]] == ["m7/b2"]
assert bend["trials"][0]["result"]["depth"] == 2
pair,_ = solve("pair",a,scope_a,hands)
lift,_ = solve("lift",b,scope_b,grip)
look,_ = solve("look",a,scope_a,gaze)

assert [c["track"] for c in desk["changes"]] == ["m7/b3"]
assert desk["audit"]["changedWorldBones"] == ["m7/b3","m7/b4"]
assert all(c["track"]=="m7/b1" and abs(c["after"][0]-4*(c["frame"]-20)) < .0001 for c in pair["changes"])
assert all(t["result"]["depth"] == 3 for t in pair["trials"])
assert all(c["track"]=="m19/b3" for c in lift["changes"])
assert all(c["action"]=="hingeY" for c in look["changes"])
assert look["audit"]["peakError"] <= .001
assert len(look["audit"]["motion"][0]["accelerationSeries"]) == 3
print("PASS distal priority, constrained chain expansion, finger world motion and gaze",flush=True)

manual = save("manual",[dict(track="m7/b3",frame=4,action="hingeZ",values=[2])])
step = cli("preview",solved,manual)
fine = rig/"manual.ydlp"
cli("apply",solved,manual,step["token"],fine)
back = rig/"manual-undo.ydlp"
cli("undo",fine,step["token"],back)
assert back.read_bytes() == solved.read_bytes()
print("PASS continued ordinary hand editing and undo after FK save",flush=True)


def reject(book, name, req, reason, token="unapproved"):
    folder = book.parent
    before = {p:p.read_bytes() for p in folder.iterdir()}
    plan = save(name+"-request",req)
    if reason != "stale solve preview":
        cli("solve-preview",book,plan,error=reason)
    refusal = cli("solve-apply",book,plan,token,folder/"blocked.ydlp",error=reason)
    assert before == {p:p.read_bytes() for p in folder.iterdir()}
    save(name+"-rejection",refusal)
    print("PASS reject",name,flush=True)
    return refusal.get("evidence")


locked,_ = project("locked",extra=[dict(track="m7/b3",start=4,end=5)])
blocked = reject(locked,"wrist-lock",dict(table,revision=cli("info",locked)["revision"]),"manual lock")
assert blocked["bestMeasured"] > 0 and blocked["blocked"]["track"] == "m7/b3"
unreachable = dict(table,goal=dict(table["goal"],targetPoint=[100,.5,0]))
blocked = reject(a,"beyond-reach",unreachable,"target not reached")
assert blocked["bestMeasured"] > 90 and len(blocked["limits"]) == 3
restricted = dict(hands,joints=hands["joints"][:2])
blocked = reject(a,"restricted",restricted,"target not reached")
assert blocked["bestMeasured"] > .01 and len(blocked["limits"]) == 2
reject(a,"snap",dict(gaze,start=37,end=41),"continuity budget")
reject(a,"boundary",dict(gaze,maxAcceleration=40),"continuity budget")
reject(a,"stale-token",dict(table,maxStep=29),"stale solve preview",desk["token"])
reject(solved,"stale-request",table,"stale solve revision")
reject(a,"wrong-actor",dict(table,actor=19),"invalid solve window or actor")
reject(a,"too-small",dict(table,end=5),"invalid solve window or actor")
reject(a,"outside",dict(table,end=50),"invalid solve window or actor")
reject(a,"unknown-index",dict(table,joints=[dict(table["joints"][0],pmxIndex=2)]),"unauthorized or stale joint")
reject(a,"wrong-chain",dict(table,joints=[table["joints"][0],table["joints"][2],table["joints"][1]]),"invalid joint order")
reject(a,"bad-limit",dict(table,joints=[dict(table["joints"][0],min=1,max=-1)]),"invalid limits")
reject(a,"wrong-axis",dict(table,joints=chain(7,[3],"X")),"normalized single-axis")
reject(a,"negative",dict(table,maxError=-1),"invalid solve budget")
reject(a,"invalid-axis",dict(gaze,goal=dict(gaze["goal"],axis=[0,0,0])),"invalid gaze axis")
reject(a,"coincident",dict(gaze,goal=dict(gaze["goal"],targetPoint=[-2,0,0])),"coincident gaze target")
reject(a,"self-dependency",dict(table,start=28,end=31,goal=dict(table["goal"],accessory=8)),"depends on solving actor")
reject(a,"guard-regression",dict(table,protect=[probe(7,0,[0,0,0],vertex=72)]),"protected point regression")
sparse = rig/"sparse.pmm"
cli("sample",sparse)
sparse_book,_ = project("sparse",path=sparse)
reject(sparse_book,"missing",dict(table,revision=cli("info",sparse_book)["revision"]),"missing FK key")

# Isolate the acceleration across the unchanged entry guard: the solved window itself is flat.
outer = bytearray(original)
pos = records["m7/b3",2]["offset"]+44
struct.pack_into("<4f",outer,pos,0,0,math.sin(math.radians(20)),math.cos(math.radians(20)))
entry = rig/"neighbor.pmm"
entry.write_bytes(outer)
neighbor,_ = project("neighbor",path=entry)
boundary = reject(neighbor,"outer-step",dict(table,revision=cli("info",neighbor)["revision"],maxAcceleration=35),
                  "continuity budget")
assert boundary["step"] == 0 and abs(boundary["acceleration"]-40) < .001
reject(a,"vertex-mismatch",dict(table,goal=dict(table["goal"],vertex=0)),"target not reached")

# The authored wrist's local X is model Z, also the sole allowed fixed axis.
axis_dir = out/"axes"
axis_dir.mkdir()
for asset in ("white.bmp","table.x","grip.x","edited.pmm"):
    (axis_dir/asset).write_bytes((rig/asset).read_bytes())
data = model()
tag = text("右手首")+text("")
start = data.index(tag)+len(tag)
assert struct.unpack_from("<H",data,start+17)[0] == 26
rotated = data[:start+17]+struct.pack("<H",26|0x400|0x800)+data[start+19:start+31]
rotated += struct.pack("<9f",0,0,1, 0,0,1, 1,0,0)+data[start+31:]
(axis_dir/"actor.pmx").write_bytes(rotated)
axes = axis_dir/"axes.ydlp"
cli("import",axis_dir/"edited.pmm",932,scope_a,axes)
local = dict(table,revision=cli("info",axes)["revision"],joints=chain(7,[3],"X"))
resolved = cli("solve-preview",axes,save("local",local))
assert resolved["changes"][0]["action"] == "hingeX" and resolved["audit"]["motion"][0]["basis"] == [0,0,1]
assert resolved["audit"]["peakError"] == 0
print("PASS model-local X on fixed model Z",flush=True)
reject(axes,"fixed-conflict",dict(local,joints=chain(7,[3],"Z")),"fixed axis conflict")
