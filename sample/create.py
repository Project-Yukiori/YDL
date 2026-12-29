"""Create only the authored smile example. No external asset paths are resolved."""
import hashlib
import json
from pathlib import Path
import struct
from head_rig import bitmap, rig


def digest(data):
    return hashlib.sha256(data).hexdigest()


def fixture():
    scene = Path(__file__).with_name("scene.json").read_bytes()
    model, texture = rig(), bitmap((243, 184, 130))
    entries = [dict(asset=a, size=len(data), sha256=digest(data))
               for a, data in zip(json.loads(scene)["resources"], (model, texture), strict=True)]
    header = dict(version=1, mode="embedded", sourceSha256=digest(scene), resources=entries)
    metadata = json.dumps(header, separators=(",", ":")).encode()
    return (b"YDLP1" + struct.pack("<I", len(metadata)) + digest(metadata).encode() + metadata
            + struct.pack("<I", len(scene)) + scene + model + texture)


if __name__ == "__main__":
    with open("before.ydlp", "xb") as f:
        f.write(fixture())
