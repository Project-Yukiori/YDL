"""Exercise product dispatch without probing the runner's display device."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

if not __debug__:
    raise RuntimeError("assertions required")

dll, root, reference = (Path(x).resolve() for x in sys.argv[1:])
bare = root / "without-dxc"
bare.mkdir()
for item in dll.parent.iterdir():
    if item.is_file():
        shutil.copyfile(item, bare / item.name)


def run(mode, *args, error=None):
    proc = subprocess.run(["dotnet", bare / dll.name, *args], capture_output=True,
                          env=dict(os.environ, YDL_RENDERER=mode))
    if error:
        assert proc.returncode == 1 and error in json.loads(proc.stderr)["error"], proc.stderr
        return
    assert proc.returncode == 0, proc.stderr
    return json.loads(proc.stdout)


def read(path):
    return json.loads(path.read_bytes())


inputs = [root / "take.ydlp", root / "proposal.json"]
preview = run("modern-v2", "preview", *inputs)
token = preview["token"]
assert read(root / "frames/renderer.json")["backend"] == "cpu"
print("PASS numeric preview needs no device and CPU is selectable")
for mode, key, error in [("auto", token, None), ("modern-v2", token, "missing DXC manifest"),
                         ("bad", token, "unknown YDL_RENDERER"), ("modern-v2", "stale", "stale preview")]:
    output = root / (mode + ("-stale" if key != token else ""))
    result = run(mode, "compare", *inputs, key, output, "0,34", error=error)
    assert not list(root.glob(output.name + ".*.tmp"))
    if error:
        assert not output.exists()
        print("PASS reject", error)
        continue
    assert result == preview
    info = read(output / "renderer.json")
    assert info["requested"] == mode and info["backend"] == "cpu" and info["modernV2"] is False
    assert info["reason"] == "missing DXC manifest" and info["samples"] == []
    for name in ["a0.png", "b0.png", "a34.png", "b34.png"]:
        assert (output / name).read_bytes() == (root / "frames" / name).read_bytes()
    print("PASS complete automatic CPU fallback agrees with explicit CPU")

# The same single-sided fixture must keep its material flags even after fallback.
fallback = root/"fallback-cull"
subprocess.run([sys.executable, "-B", Path(__file__).with_name("cull.py"), bare/dll.name, fallback],
               env=dict(os.environ, YDL_RENDERER="auto"), check=True)
images = {p.relative_to(reference) for p in reference.rglob("*.png")}
assert images and images == {p.relative_to(fallback) for p in fallback.rglob("*.png")}
for name in images:
    assert (reference/name).read_bytes() == (fallback/name).read_bytes(), name
for folder in {name.parent for name in images}:
    explicit = read(reference/folder/"renderer.json")
    automatic = read(fallback/folder/"renderer.json")
    assert explicit["requested"] == explicit["backend"] == "cpu"
    assert automatic["requested"] == "auto" and automatic["backend"] == "cpu"
    assert not automatic["modernV2"] and automatic["reason"] == "missing DXC manifest"
print("PASS CPU and automatic fallback agree on all single-sided compare and feedback images")
