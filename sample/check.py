import json
from pathlib import Path
import subprocess
import sys
from create import digest, fixture


def cli(*args, reject=None):
    result = subprocess.run(["dotnet", sys.argv[1], *args], capture_output=True)
    if reject:
        assert result.returncode == 1 and reject in json.loads(result.stderr)["error"], result
    else:
        assert result.returncode == 0, result
        if result.stdout:
            return json.loads(result.stdout)


if not __debug__:
    raise RuntimeError("assertions required")

folder = Path(sys.argv[2])
folder.mkdir()
here = Path(__file__).resolve().parent
before, after, undone, failed = [folder / (n + ".ydlp") for n in ("before", "after", "undone", "failed")]
script = here / "acting.ydl"
source = fixture()
assert digest(source) == "d36d2e8aa34acb15e4a243e42494f4e170b633f1b5146b5c3a85255136eb5bad"
before.write_bytes(source)
report = cli("preview", before, script)
(folder / "preview.json").write_text(json.dumps(report, indent=2), encoding="utf8")
rev, next_rev = report["revision"], report["nextRevision"]
assert {e["id"]: e["possibleImpact"] for e in report["edits"]} == {
    "s0": [0, 45], "s1": [16, 65], "s2": [31, 2147483647], "n4": [25, 64], "c3": [46, 90]}
assert before.read_bytes() == source and not after.exists()
assert cli("apply", before, script, rev, next_rev, after) == report
# Whole-package oracles include both assets, unmodified keys, interpolation, and locks.
changed = after.read_bytes()
assert digest(changed) == "ba8158a42943b8b725c21af892e829a166fd7d2d376b22b4bca794df86008fe7"
scene = cli("show", after)
hand, smile, camera, head = [t["keys"] for t in scene["beats"][0]["write"]]
assert [k["frame"] for k in smile] == [30, 45, 65] and smile[1]["value"] == .85
assert camera[3]["value"][6] == -9 and head[1]["value"][3:] == [.052335955, 0, 0, .9986295]
second = folder / "second.ydl"
second.write_text("set smile @45 0.7", encoding="utf8")
again = cli("preview", after, second)
assert again["revision"] == next_rev and again["edits"][0]["previous"] == .85
cli("undo", after, before, script, rev, undone)
assert undone.read_bytes() == source
print("PASS fixture preview apply reopen continue undo")

broken = folder / "broken.ydlp"
broken.write_bytes(source[:-1] + bytes([source[-1] ^ 1]))
for reason, args in [
    ("protected timeline/wrist", ("apply", before, here/"hand.ydl", rev, next_rev, failed)),
    ("protected timeline/camera", ("apply", before, here/"cut.ydl", rev, next_rev, failed)),
    ("stale preview", ("apply", before, script, next_rev, next_rev, failed)),
    ("stale preview", ("apply", before, script, rev, rev, failed)),
    ("destination exists", ("apply", before, script, rev, next_rev, before)),
    ("undo history mismatch", ("undo", before, before, script, rev, failed)),
    ("resource digest mismatch", ("apply", broken, script, rev, next_rev, failed)),
]:
    cli(*args, reject=reason)
    assert not failed.exists() and before.read_bytes() == source and after.read_bytes() == changed
    print("PASS reject", reason)
