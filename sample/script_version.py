"""Compare the three public script routes on the existing authored fixtures."""
from hashlib import sha256
import json
from pathlib import Path
import subprocess
import sys

if not __debug__:
    raise RuntimeError("assertions required")
editor, pmm = sys.argv[1:3]
root, layers, handoff, out = map(Path, sys.argv[3:])
out.mkdir()
guide = (Path(__file__).resolve().parents[1]/"SCRIPTS.md").read_text(encoding="utf-8")
examples = [part.split("~~~")[0] for part in guide.split("~~~text\n")[1:]]


def snapshot(folder):
    return {p.relative_to(folder): sha256(p.read_bytes()).digest() for p in folder.rglob("*") if p.is_file()}


def cli(args, error=None):
    if error:
        before = snapshot(out)
    p = subprocess.run(["dotnet", *map(str, args)], capture_output=True)
    if error:
        assert p.returncode == 1 and not p.stdout and snapshot(out) == before, (args, p.stderr)
        message = json.loads(p.stderr)["error"]
        assert error in message, (error, message)
        return message
    assert p.returncode == 0, (args, p.stderr[:500])
    return json.loads(p.stdout) if p.stdout else None


def ok(label):
    print("PASS", label, flush=True)


def script(label, text):
    path = out / (label + ".ydl")
    path.write_bytes(text.encode("utf-8"))
    return path


def case(kind, folder, book, src, expected, files):
    local = out / kind
    local.mkdir()
    for item in files:
        (local/item).write_bytes((folder/item).read_bytes())
    original = local/book
    body = src.read_bytes().decode("utf-8-sig")
    target = local/"new.ydlp"
    blocked = local/"blocked.ydlp"
    args = [original, local/"snapshot.json"] if kind == "handoff" else [original]
    base = [editor, ""] if kind == "shot" else [pmm, kind+"-"]

    def cmd(verb, path, *tail):
        return [base[0], base[1]+verb, *args, path, *tail]

    def approval(report):
        return [report["revision"], report["nextRevision"]] if kind == "shot" else [report["token"]]

    plan = cli(cmd("preview", src))
    changed = script(kind+"-space", "\ufeff\n" + body)
    alt = cli(cmd("preview", changed))
    assert plan["nextRevision"] == alt["nextRevision"]
    assert (approval(plan) != approval(alt)) == (kind == "layers")
    wrong = ["0"*64 for _ in approval(plan)]
    cli(cmd("apply", src, *wrong, blocked), "stale")
    if kind == "layers":
        cli(cmd("apply", changed, *approval(plan), blocked), "stale layer preview")
    result = cli(cmd("apply", changed, *approval(alt), local/"old.ydlp"))
    assert result == alt and (local/"old.ydlp").read_bytes() == (folder/expected).read_bytes()
    ok(kind + " old scripts, blank line, BOM, equivalent results and stale approval")

    header = "ydl 1 " + kind
    example = next(s for s in examples if s.startswith(header + "\n"))
    if kind == "layers":
        example = example.replace("REVISION", plan["revision"])
    if kind == "handoff":
        example = example.replace("DIGEST", json.loads((local/"snapshot.json").read_bytes())["digest"])
    assert cli(cmd("preview", script(kind+"-example", example)))["revision"] == plan["revision"]
    full = script(kind+"-v1", "\ufeff" + header + "\r\n" + body)
    preview = cli(cmd("preview", full))
    lf = script(kind+"-lf", header+"\n"+body.replace("\r\n","\n"))
    plain = cli(cmd("preview", lf))
    assert plain["nextRevision"] == preview["nextRevision"]
    assert (approval(plain) != approval(preview)) == (kind == "layers")
    bom = script(kind+"-bom", "\ufeff"+body)
    assert approval(cli(cmd("preview", bom))) == approval(plan)
    assert plan["revision"] == preview["revision"] and plan["nextRevision"] == preview["nextRevision"]
    if kind == "shot":
        assert plan["edits"] == preview["edits"] and approval(plan) == approval(preview)
        assert preview["capacity"]["scriptBytes"]["used"] == full.stat().st_size
    else:
        assert plan["changes"] == preview["changes"] and plan["pmOut"] == preview["pmOut"]
        if kind == "layers":
            assert preview["script"]["textDigest"] == sha256(full.read_bytes()[3:]).hexdigest().upper()
            assert preview["token"] != plan["token"]
            cli(cmd("apply", full, *approval(plan), blocked), "stale layer preview")
        else:
            assert plan == preview
    cli(cmd("apply", full, *wrong, blocked), "stale")
    accepted = approval(preview) if kind == "layers" else approval(plan)
    assert cli(cmd("apply", full, *accepted, target)) == preview
    assert target.read_bytes() == (folder/expected).read_bytes()
    assert cli([base[0], "info", target])["revision"] == preview["nextRevision"]
    restored = local/"restored.ydlp"
    if kind == "shot":
        cli([editor, "undo", target, original, full, plan["revision"], restored])
    else:
        native = local/"native.pmm"
        cli([pmm, "export", target, native])
        assert native.read_bytes() == (folder/expected).with_suffix(".pmm").read_bytes()
        cli([pmm, "undo", target, preview["nextRevision"], restored])
    assert restored.read_bytes() == original.read_bytes()
    ok(kind + " v1 same key edits, project, native bytes, reopen, undo and approval policy")

    for index, (bad, message) in enumerate([
        ("ydl 2 "+kind+"\n"+body, "line 1: unsupported version"),
        ("ydl 1\n"+body, "line 1: expected version"),
        (header+"\n\n"+header+"\n"+body, "line 3: duplicate"),
        ("\n"+header+"\n"+body, "line 2: misplaced"),
        (body.rstrip()+"\n"+header, "misplaced"),
        (header+"\n", "line 2: add"),
        *[("ydl 1 "+other+"\n"+body, "line 1: wrong purpose") for other in ("shot", "layers", "handoff", "unknown")
          if other != kind],
    ]):
        path = script(kind+"-bad-"+str(index), bad)
        detail = cli(cmd("apply", path, *approval(plan), blocked), message)
        assert kind in detail
    old_invalid = script(kind+"-invalid", "bogus directive\n" + body.split("\n", 1)[1])
    syntax = {"shot": "unknown track or syntax", "layers": "expected revision", "handoff": "expected snapshot"}
    legacy_error = cli(cmd("preview", old_invalid), syntax[kind])
    declared_invalid = script(kind+"-invalid-v1", header+"\nbogus directive\n"+body.split("\n", 1)[1])
    cli(cmd("preview", declared_invalid), legacy_error)
    other_project = layers/"studio/take.ydlp" if kind == "shot" else root/"before.ydlp"
    conflict = cmd("preview", full)
    conflict[2] = other_project
    cli(conflict, "byte 0")
    ok(kind + " rejects unknown, duplicate, misplaced, empty, wrong purpose and project without output")

    if kind == "shot":
        size = 4*1024*1024
        path = script("full", header+"\n"+body)
        path.write_bytes(path.read_bytes().ljust(size, b" "))
        assert cli(cmd("preview", path))["capacity"]["scriptBytes"]["used"] == size
        path.write_bytes(path.read_bytes()+b" ")
        cli(cmd("apply", path, *approval(plan), blocked), "scriptBytes")
        cli([editor, "undo", target, original, path, plan["revision"], blocked], "scriptBytes")
        ok("declaration charged in original script byte budget")


case("shot", root, "before.ydlp", Path(__file__).with_name("acting.ydl"), "after.ydlp", ["before.ydlp"])
case("layers", layers/"studio", "take.ydlp", layers/"studio/direct.ydl", "layered.ydlp",
     ["source.pmm", "take.ydlp", "actor.pmx", "white.bmp", "marker.x"])
case("handoff", handoff/"base", "source.ydlp", handoff/"base/give.ydl", "changed.ydlp",
     ["source.pmm", "source.ydlp", "actor.pmx", "white.bmp", "case.x", "panel.x", "snapshot.json"])
