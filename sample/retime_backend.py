"""Re-use authored retime_compare outputs and either the DXC-free test build or real hardware."""
import json
import os
from pathlib import Path
import subprocess
import sys

if not __debug__:
    raise RuntimeError("assertions required")
dll, root = (Path(x).resolve() for x in sys.argv[1:3])
hardware = sys.argv[3:]==["--hardware"]
assert hardware or (len(sys.argv)==3 and not (dll.parent/"dxc/manifest.json").exists())


def read(path):
    return json.loads(path.read_bytes())


def run(mode, *args, error=None):
    env = os.environ.copy()
    if mode is None:
        env.pop("YDL_RENDERER",None)
    else:
        env["YDL_RENDERER"] = mode
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True,env=env)
    assert b"review-library" not in p.stdout+p.stderr
    if error:
        assert p.returncode==1 and error in json.loads(p.stderr)["error"],p.stderr
        return
    assert p.returncode==0,p.stderr
    return json.loads(p.stdout)


def check(label, bound):
    folder = root/"bound" if bound else root
    base = folder/label
    book = folder/"take.ydlp"
    bind = []
    if bound:
        actors = run(None,"assets",folder/"twins.pmm",932)["actors"]
        bind = [v for a in actors for v in ("--pmx",a["index"],a["record"],root/"review-library/model.pmx")]
    request = root/(label+".json")
    pick = root/(label+"-frames.json")
    expected = read(base/"mapping.json")
    token = expected["token"]
    cpu = read(base/"renderer.json")
    assert cpu["requested"]==cpu["backend"]=="cpu" and not cpu["modernV2"] and cpu["reason"] is None
    mode = "modern-v2" if hardware and bound else None
    dest = folder/(label+("-device" if hardware else "-fallback"))
    args = [*bind,"retime-compare",book,request,token]
    if not hardware:
        strict = folder/(label+"-strict")
        assert not strict.exists()
        run("modern-v2",*args,strict,pick,error="modern-v2 required: missing DXC manifest")
        assert not strict.exists() and not list(folder.glob(strict.name+".*.tmp"))
        print("PASS",label,"strict DXC failure publishes no images or metadata",flush=True)
    result = run(mode,*args,dest,pick)
    assert result["token"]==token and result["pmOut"]==expected["pmOut"]
    assert not list(folder.glob(dest.name+".*.tmp"))
    assert {p.name for p in base.iterdir()}=={p.name for p in dest.iterdir()}
    report = read(dest/"renderer.json")
    assert report["requested"]==(mode or "auto") and report["modernV2"]==hardware
    for name in ["mapping.json","world.json","index.html"]:
        assert (base/name).read_bytes()==(dest/name).read_bytes()
    rows = read(dest/"compare.json")
    images = [item[side] for item in expected["samples"] for side in ("left","right")]
    assert [r[side] for r in rows for side in ("left","right")]==images
    if hardware:
        assert report["backend"]=="d3d12" and report["adapter"] and report["reason"] is None
        samples = report["samples"]
        assert [s["image"] for s in samples]==images and len({s["backend"] for s in samples})==1
        assert all(s["sceneDrawCalls"]>0 for s in samples)
        for a,b in zip(rows,read(base/"compare.json"),strict=True):
            assert dict(a,changed=b["changed"])==b
    else:
        assert report["backend"]=="cpu" and report["samples"]==[]
        assert report["reason"]=="missing DXC manifest"
        for name in [*images,"compare.json"]:
            assert (base/name).read_bytes()==(dest/name).read_bytes()
    print("PASS",label,report["requested"],report["backend"],len(images),"mapped images with one backend",flush=True)


check("stretch",True)
check("fast",False)
