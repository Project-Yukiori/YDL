"""Run the ordinary and versioned CLIs in separate folders. Only authored inputs."""
import hashlib
import json
from pathlib import Path
from struct import pack
import subprocess
import sys
from create import fixture
from pmm.rig import bitmap, model

if not __debug__:
    raise RuntimeError("assertions required")
ydl, pmm, output = sys.argv[1:]
out = Path(output).resolve()
out.mkdir()
assets = Path(__file__).resolve().parent


def snapshot():
    return {p.relative_to(out):p.read_bytes() for p in out.rglob("*") if p.is_file()}


def run(dll, *args, fail=None, raw=False):
    if fail:
        before = snapshot()
    opt = ["--report-v1"] if structured and not raw else []
    p = subprocess.run(["dotnet", dll, *opt, *map(str, args)], capture_output=True)
    assert p.returncode == int(bool(fail)), (args[0], p.returncode, p.stderr[:200])
    assert not (p.stdout if fail else p.stderr)
    if fail:
        assert before == snapshot()
    data = p.stderr if fail else p.stdout
    if raw:
        return data
    if not opt:
        if fail:
            assert "error" in json.loads(data)
            return
        return json.loads(data) if data else None
    report = json.loads(data)
    assert report["schema"] == "ydl-cli/1" and report["ok"] == (not fail)
    assert report["tool"] == ("Ydl" if dll==ydl else "Ydl.Pmm")
    assert report["exitCode"] == p.returncode
    assert report["stage"] == (fail or "complete"),report
    public = json.dumps(report,ensure_ascii=False)
    for forbidden in ("secret", "actor.pmx", "Twin", "marker.x", str(out.name)+"/", "System.", "StackTrace"):
        assert forbidden not in public, forbidden
    if fail:
        assert report["result"] is None and report["error"]["code"]
        return report["error"]
    assert report["command"] == args[8 if args[0]=="--pmx" else 0]
    assert report["error"] is None
    return report["result"]


def position(error, arg, line=None, byte=None):
    if structured:
        assert (error["argument"],error["line"],error["byteInLine"]) == (arg,line,byte),error


def suite(folder):
    folder.mkdir()
    def file(name, data):
        path = folder/name
        path.write_bytes(data)
        return path

    scene = file("secret.ydlp",fixture())
    script = assets/"acting.ydl"
    edited = folder/"edited.ydlp"
    undone = folder/"undone.ydlp"
    blocked = folder/"blocked.ydlp"
    assert run(ydl,"show",scene,raw=True) == (assets/"scene.json").read_bytes()
    info = run(ydl,"info",scene)
    preview = run(ydl,"preview",scene,script)
    a,b = preview["revision"],preview["nextRevision"]
    assert info["revision"] == a
    assert run(ydl,"apply",scene,script,a,b,edited) == preview
    assert run(ydl,"info",edited)["revision"] == b
    run(ydl,"undo",edited,scene,script,a,undone)
    assert undone.read_bytes()==scene.read_bytes()
    bad = file("secret.ydl", b"\xef\xbb\xbf\r\nshift smile +15\r\nsecret nope\r\n")
    position(run(ydl,"preview",scene,bad,fail="script"),4,3)
    declared_bad = file("declared-bad.ydl", b"ydl 1 shot\r\nshift smile +15\r\nsecret nope\r\n")
    position(run(ydl,"preview",scene,declared_bad,fail="script"),4,3)
    bad_ver = file("bad-ver.ydl", b"ydl 2 shot\r\nshift smile +15\r\n")
    position(run(ydl,"preview",scene,bad_ver,fail="script"),4,1)
    dup_decl = file("dup-decl.ydl", b"ydl 1 shot\r\nshift smile +15\r\nydl 1 shot\r\n")
    position(run(ydl,"preview",scene,dup_decl,fail="script"),4,3)
    empty_decl = file("empty-decl.ydl", b"ydl 1 shot\r\n   \r\n")
    position(run(ydl,"preview",scene,empty_decl,fail="script"),4,2)
    position(run(ydl,"apply",scene,script,a,"secret",blocked,fail="approval"),6)
    position(run(ydl,"apply",scene,script,a,b,edited,fail="save"),7)
    run(ydl,"secret",fail="arguments")
    run(ydl,"preview",scene,fail="arguments")
    if structured:
        run(ydl,"show",scene,fail="arguments")
        run(pmm,"feedback","secret",fail="arguments")
        run(pmm,"mcp",fail="arguments")
        run(pmm,"sample",folder/"blocked.pmm",fail="arguments")
    print("PASS embedded revisions, raw scene bytes, protected output, script line and command dispatch",flush=True)

    vmd = file("secret.vmd", b"Vocaloid Motion Data 0002".ljust(30,b"\0")+b"secret".ljust(20,b"\0")
               +pack("<II",0,1)+b"secret".ljust(15,b"\0")+pack("<If4I",12,.5,0,0,0,0))
    package = folder/"motion.ydlp"
    digest = run(pmm,"import-vmd",vmd,package)["sha256"]
    copy = folder/"copy.vmd"
    assert run(pmm,"export-vmd",package,copy)["sha256"] == digest
    assert vmd.read_bytes()==copy.read_bytes()
    malformed = file("secret.json", '[\n  "雪",!\n]'.encode())
    position(run(pmm,"import-vmd",vmd,blocked,malformed,fail="locks"),5,2,8)
    run(pmm,"import-vmd",bad,blocked,fail="decode")
    run(pmm,"export-vmd",package,copy,fail="save")
    print("PASS VMD identity, malformed UTF-8 JSON location and refusal without mutation",flush=True)

    source = folder/"secret.pmm"
    run(pmm,"sample",source,raw=True)
    library = folder/"secret"
    library.mkdir()
    pmx = file("secret/actor.pmx",model())
    file("secret/white.bmp",bitmap((255,255,255)))
    file("marker.x",b"xof 0303txt 0032\nMesh Marker { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; }\n")
    actors = run(pmm,"assets",source,932)["actors"]
    bind = [item for m in actors for item in ("--pmx",m["index"],m["record"],pmx)]
    def command(*args,**kwargs):
        return run(pmm,*bind,*args,**kwargs)

    policy = assets/"pmm/scope.json"
    patch = file("patch.json",b'[{"track":"m7/b1","frame":30,"action":"turnZ","values":[-15]}]')
    book = folder/"take.ydlp"
    original = command("inspect",source,932)["sha256"]
    assert command("import",source,932,policy,book)["sha256"] == original
    rev = command("info",book)["revision"]
    assert command("diagnose",book)["revision"]==rev
    plan = command("preview",book,patch)
    token = plan["token"]
    assert plan["pmIn"] == original and plan["revision"] == rev
    new = folder/"new.ydlp"
    assert command("compare",book,patch,token,folder/"review","30")==plan
    assert command("apply",book,patch,token,new)==plan
    assert command("info",new)["revision"]==token
    native = folder/"new.pmm"
    assert command("export",new,native)["sha256"]==plan["pmOut"]
    assert command("inspect",native,932)["sha256"]==plan["pmOut"]
    prior = folder/"prior.ydlp"
    command("undo",new,token,prior)
    assert prior.read_bytes()==book.read_bytes()
    run(pmm,"info",new,fail="open")
    wrong = list(bind)
    wrong[2] = wrong[6]
    position(run(pmm,*wrong,"apply",book,patch,token,blocked,fail="binding"),4)
    position(command("apply",book,patch,"secret",blocked,fail="approval"),13)
    position(command("apply",book,patch,token,new,fail="save"),14)
    position(command("inspect",source,"secret",fail="arguments"),12)
    position(command("compare",book,patch,token,folder/"blocked","x",fail="arguments"),15)
    invalid = file("bad.json",b"[\r\n  !]")
    position(command("preview",book,invalid,fail="patch"),12,2,2)
    position(command("compare",book,patch,token,folder/"review","30",fail="save"),14)
    if structured:
        for prefix in ([], bind):
            target = folder/"blocked"
            run(pmm,*prefix,"retime-compare",book,patch,token,target,invalid,fail="arguments")
            assert not target.exists() and not list(folder.glob("blocked.*.tmp"))
    position(command("import",source,932,invalid,blocked,fail="scope"),13,1,1)
    invalid_scope = file("invalid-scope.json",b"{\r\n  !}")
    position(command("import",source,932,invalid_scope,blocked,fail="scope"),13,2,2)
    position(run(pmm,"--pmx",7,"secret","relative.pmx","info",new,fail="binding"),5)
    run(pmm,*bind,"export-vmd",package,folder/"blocked.vmd",fail="arguments")
    print("PASS twin explicit PMX selection, preview, confirmation, review, re-read, undo and rejected writes",flush=True)
    return a,b,digest,original,rev,token,plan["pmOut"]


structured = False
reference = suite(out/"ordinary")
structured = True
assert suite(out/"reported")==reference
for base in (out/"ordinary",out/"reported"):
    files = {p.relative_to(base):hashlib.sha256(p.read_bytes()).digest() for p in base.rglob("*") if p.is_file()}
    if base.name=="ordinary":
        baseline = files
    else:
        assert files==baseline
print("PASS identical revisions, tokens and every output byte",len(files))
