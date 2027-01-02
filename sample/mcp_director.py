"""End-to-end verification of the Ydl.Pmm Director MCP host (--director / --draft / --approve).

Covers all 3 permission tiers, all 18 tools (incl. video_presets, render_frames, render_morph_sheet & init_pmm), strict schemas,
domain-separated single-use tokens, cross-tool & cross-extension isolation, M1 extended channels,
M2 scoped multi-axis sparse FK solving, retime protection/surface gates, --pmx-map external
bindings, confined ydl-renders output, mid-session mutation guards, protocol negotiation across
all 4 MCP versions, and strict zero-leak canary enforcement."""
from contextlib import contextmanager
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import subprocess
import sys
from pmm.box import box
from pmm.rig import bitmap, integer, model, text

if not __debug__:
    raise RuntimeError("assertions required")

dll, out = Path(sys.argv[1]), Path(sys.argv[2]).resolve()
out.mkdir()

SECRET_VAULT = "secret_director_vault"
SECRET_MAP = "secret_director_manifest.json"

# Canary tokens that must NEVER appear on ANY MCP stdout or stderr line.
FORBIDDEN_FRAGMENTS = [
    SECRET_VAULT.encode(),
    SECRET_MAP.encode(),
    b"scene.pmm",
    b"core.pmm",
    b"retime.pmm",
    b"solve.pmm",
    b"actor.pmx",
    b"ext_rig.pmx",
    b"original.ydlp",
    b"core.ydlp",
    b"retime.ydlp",
    b"solve.ydlp",
    b"ext_solve.ydlp",
    b"patched.ydlp",
    b"retimed.ydlp",
    b"solved.ydlp",
    b"ext_solved.ydlp",
    b"lower-launch.ydlp",
    b"lower-request.ydlp",
    b"blocked.ydlp",
    b"marker.x",
    b"target.x",
    b"floor.x",
    b"table.x",
    b"grip.x",
    b"white.bmp",
    b"outside_secret.ydlp",
    b"wrong_secret.txt",
    b"missing_secret.ydlp",
    b"junction_secret",
    b"render.ydlp",
    b"multi_sheet.ydlp",
    b"mcp_cross.ydlp",
    b"mcp_cross.pmm",
    b"mcp_init.pmm",
    b"secret_escape.pmx",
    b"secret_video_preset_canary",
    b"secret_render_prompt_canary",
    out.name.encode(),
    str(out).encode(),
    str(out).encode().replace(b"\\", b"\\\\"),
]

TIER1_TOOLS = {"info", "diagnose", "observe", "camera", "seam", "impact", "snapshot", "pma_classify", "video_presets"}
TIER2_TOOLS = TIER1_TOOLS | {"patch_preview", "retime_preview", "solve_preview", "render_frames", "render_morph_sheet"}
TIER3_TOOLS = TIER2_TOOLS | {"patch_apply", "retime_apply", "solve_apply", "init_pmm"}
APPLY_TOOLS = {"patch_apply", "retime_apply", "solve_apply", "init_pmm"}
WRITE_TOOLS = APPLY_TOOLS | {"render_frames", "render_morph_sheet"}
assert len(TIER1_TOOLS) == 9 and len(TIER2_TOOLS) == 14 and len(TIER3_TOOLS) == 18
assert len(APPLY_TOOLS) == 4 and len(WRITE_TOOLS) == 6

VIDEO_PRESET_SPECS = {
    "draft": dict(
        width=1280, height=720, fps=30, encoder="h264", container="mp4",
        quality=24, speed="fast", antialiasing="fxaa", shadowResolution=1024, recommended=False,
    ),
    "standard": dict(
        width=1920, height=1080, fps=30, encoder="h264", container="mp4",
        quality=18, speed="balanced", antialiasing="smaa", shadowResolution=2048, recommended=True,
    ),
    "high": dict(
        width=1920, height=1080, fps=60, encoder="h264", container="mp4",
        quality=15, speed="slow", antialiasing="smaa", shadowResolution=4096, recommended=False,
    ),
    "master": dict(
        width=3840, height=2160, fps=60, encoder="hevc", container="mp4",
        quality=14, speed="slow", antialiasing="smaa", shadowResolution=4096, recommended=False,
    ),
}
VIDEO_PRESET_ORDER = ["draft", "standard", "high", "master"]
VIDEO_OPTION_ORDER = ["skip", "draft", "standard", "high", "master"]


def _entry_id(item: dict) -> str:
    for key in ("id", "preset", "value", "selection", "name"):
        val = item.get(key)
        if isinstance(val, str) and val:
            return val
    raise AssertionError(f"missing identifier key in {item!r}")


def check_video_presets_list(presets: list):
    assert isinstance(presets, list) and len(presets) == 4, presets
    ids = []
    for p in presets:
        assert isinstance(p, dict), p
        pid = _entry_id(p)
        ids.append(pid)
        spec = VIDEO_PRESET_SPECS[pid]
        for field in ("width", "height", "fps", "encoder", "quality", "speed", "antialiasing", "shadowResolution", "recommended"):
            assert p[field] == spec[field], (pid, field, p[field], spec[field])
        if "container" in p:
            assert p["container"] == spec["container"], (pid, p)
        elif "extension" in p:
            assert p["extension"].lstrip(".") == spec["container"], (pid, p)
        else:
            raise AssertionError(f"missing container/extension in preset {p!r}")
    assert ids == VIDEO_PRESET_ORDER, ids


def check_video_user_prompt(prompt: dict, expected_duration: int | None = None,
                            expected_start: int | None = None, expected_end: int | None = None):
    assert isinstance(prompt, dict), prompt
    assert prompt["askUser"] is True, prompt
    assert prompt["actionRequired"] == "ask_user", prompt
    assert isinstance(prompt["question"], str) and prompt["question"].strip(), prompt
    assert isinstance(prompt["agentInstruction"], str) and prompt["agentInstruction"].strip(), prompt
    assert prompt["recommendedPreset"] == "standard", prompt
    assert prompt["defaultSelection"] == "standard", prompt
    opts = prompt["options"]
    assert isinstance(opts, list) and len(opts) == 5, opts
    assert [_entry_id(o) for o in opts] == VIDEO_OPTION_ORDER, opts
    if expected_duration is not None:
        assert prompt["sceneDurationFrames"] == expected_duration, (prompt, expected_duration)
        if expected_start is not None:
            assert prompt["startFrame"] == expected_start, (prompt, expected_start)
        if expected_end is not None:
            assert prompt["endFrame"] == expected_end, (prompt, expected_end)


def check_no_leak(raw: bytes, context):
    for secret in FORBIDDEN_FRAGMENTS:
        assert secret not in raw, (secret, context, raw[:600])


def save(path: Path, value) -> Path:
    path.write_text(json.dumps(value, indent=2), encoding="utf-8")
    return path


def sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def snapshot_dir(folder: Path) -> dict[Path, bytes]:
    return {p.relative_to(folder): p.read_bytes() for p in folder.rglob("*") if p.is_file()}


def cli(*args):
    p = subprocess.run(["dotnet", str(dll), *map(str, args)], capture_output=True)
    assert p.returncode == 0, (args[:5], p.returncode, p.stderr[:500])
    return json.loads(p.stdout) if p.stdout else None


def passed(label: str):
    print("PASS", label, flush=True)


def check_strict_schema(node, path="root"):
    """Recursively verify every object schema declares additionalProperties: false."""
    assert isinstance(node, dict), (path, node)
    t = node.get("type")
    is_obj = t == "object" or (isinstance(t, list) and "object" in t)
    if is_obj:
        assert node.get("additionalProperties") is False, (path, node)
    for key, prop in node.get("properties", {}).items():
        check_strict_schema(prop, f"{path}.{key}")
    if "items" in node and isinstance(node["items"], dict):
        check_strict_schema(node["items"], f"{path}[]")
    for sub_key in ("$defs", "definitions"):
        for dname, dval in node.get(sub_key, {}).items():
            check_strict_schema(dval, f"{path}.{sub_key}.{dname}")
    for comb in ("anyOf", "oneOf", "allOf"):
        for i, item in enumerate(node.get(comb, [])):
            check_strict_schema(item, f"{path}.{comb}[{i}]")


# =====================================================================
# JSON-RPC 2.0 stdio MCP client (Python stdlib only)
# =====================================================================

class DirectorClient:
    def __init__(self, proc: subprocess.Popen, version: str):
        self.proc = proc
        self.version = version
        self.serial = 0

    def send_raw(self, raw: bytes):
        self.proc.stdin.write(raw + b"\n")
        self.proc.stdin.flush()

    def receive(self):
        line = self.proc.stdout.readline()
        assert line.endswith(b"\n"), line[:200]
        check_no_leak(line, "mcp stdout")
        item = json.loads(line)
        assert item["jsonrpc"] == "2.0" and ("result" in item) != ("error" in item), item
        return item

    def rpc(self, method: str, params=None, error=None, notify: bool = False):
        self.serial += 1
        msg = dict(jsonrpc="2.0", method=method)
        if not notify:
            msg["id"] = self.serial if self.serial % 2 else str(self.serial)
        if params is not None:
            msg["params"] = params
        self.send_raw(json.dumps(msg).encode("utf-8"))
        if notify:
            return None
        resp = self.receive()
        assert resp["id"] == msg["id"], (msg, resp)
        if error is not None:
            assert "error" in resp and resp["error"]["code"] == error, resp
            return resp["error"]
        assert "result" in resp, resp
        return resp["result"]

    def call(self, name: str, arguments=None, fail: bool = False, disabled: bool = False, legacy: bool = False):
        params = dict(name=name)
        if arguments is not None:
            params["arguments"] = arguments
        res = self.rpc("tools/call", params, error=-32602 if disabled else None)
        if disabled:
            return None
        assert res["isError"] is fail, (name, str(res)[:400])
        body = json.loads(res["content"][0]["text"])
        if legacy:
            assert "structuredContent" not in res, (name, res)
        else:
            assert res["structuredContent"] == body, (name, res)
        if fail:
            assert set(body.keys()) == {"where", "message"} and body["where"] and body["message"], (name, body)
        return body


@contextmanager
def director_session(*args, prefix=(), version="2025-11-25", expected_tools=None, env=None):
    cmd = ["dotnet", str(dll), *map(str, prefix), "mcp", *map(str, args)]
    with subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env) as proc:
        client = DirectorClient(proc, version)
        try:
            client.rpc("tools/list", error=-32002)
            assert client.rpc("ping") == {}
            init_req = dict(protocolVersion=version, capabilities={}, clientInfo=dict(name="director-test", version="1"))
            init = client.rpc("initialize", init_req)
            expected_ver = "2025-11-25" if version == "unknown" else version
            assert init["protocolVersion"] == expected_ver, init
            assert init["capabilities"] == {"tools": {"listChanged": False}}, init
            assert init["serverInfo"] == {"name": "ydl-director", "version": "1.0.0"}, init
            client.rpc("initialize", init_req, error=-32600)
            client.rpc("tools/list", error=-32002)
            client.rpc("notifications/initialized", notify=True)
            tools_list = client.rpc("tools/list")["tools"]
            tools = {t["name"]: t for t in tools_list}
            if expected_tools is not None:
                assert set(tools.keys()) == expected_tools, (set(tools.keys()), expected_tools)
            for name, spec in tools.items():
                schema = spec["inputSchema"]
                assert schema["type"] == "object" and schema["additionalProperties"] is False, (name, schema)
                check_strict_schema(schema, name)
                ann = spec["annotations"]
                assert ann["destructiveHint"] is False and ann["openWorldHint"] is False, (name, ann)
                assert ann["readOnlyHint"] is (name not in WRITE_TOOLS), (name, ann)
            yield client, tools
        finally:
            proc.stdin.close()
            err = proc.stderr.read()
            rem = proc.stdout.read()
            check_no_leak(err + rem, "mcp shutdown")
            rc = proc.wait()
            assert rc == 0 and err == b"" and rem == b"", (rc, err[:300], rem[:200])


# =====================================================================
# Self-authored realistic rig builder (for M2 scoped multi-axis sparse FK)
# =====================================================================

AXIS_VEC = {"X": (1.0, 0.0, 0.0), "Y": (0.0, 1.0, 0.0), "Z": (0.0, 0.0, 1.0)}
BONE_NAMES = [
    "根", "右腕", "右ひじ", "右手首", "右人指１", "頭",
    "下半身", "左足", "左ひざ", "左足首", "左足ＩＫ",
    "髪揺れ", "装飾元", "装飾従", "表情骨",
]
MORPH_NAMES = ["笑い", "装飾動"]
WRIST_PIVOT = (-1.2, 10.1, 0.0)
WRIST_LOCAL_PT = (0.0, -0.5, -0.2)
PROTECT_ROOT_PT = (-0.8, 9.5, 0.2)
WRIST_TIP_VERTEX = 12
LINEAR_4 = bytes([20, 20, 107, 107] * 4)
LINEAR_6 = bytes([20, 20, 107, 107] * 6)
TARGET_BOX_X = """xof 0303txt 0032
Mesh TargetBox {
8;
-0.5;-1.0;-0.5;,0.5;-1.0;-0.5;,0.5;0.0;-0.5;,-0.5;0.0;-0.5;,
-0.5;-1.0;0.5;,0.5;-1.0;0.5;,0.5;0.0;0.5;,-0.5;0.0;0.5;;
6;
4;0,3,2,1;,4;4,5,6,7;,4;0,1,5,4;,4;0,4,7,3;,4;1,2,6,5;,4;3,7,6,2;;
}
"""


def v_add(a, b):
    return (a[0] + b[0], a[1] + b[1], a[2] + b[2])


def q_mul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return (
        aw * bx + ax * bw + ay * bz - az * by,
        aw * by - ax * bz + ay * bw + az * bx,
        aw * bz + ax * by - ay * bx + az * bw,
        aw * bw - ax * bx - ay * by - az * bz,
    )


def q_conj(q):
    return (-q[0], -q[1], -q[2], q[3])


def q_dot(a, b):
    return sum(x * y for x, y in zip(a, b))


def q_norm(q):
    n = math.sqrt(q_dot(q, q))
    return tuple(c / n for c in q)


def q_rot(q, v):
    qn = q_norm(q)
    return q_mul(q_mul(qn, (*v, 0.0)), q_conj(qn))[:3]


def q_axis(axis_name, deg):
    u = AXIS_VEC[axis_name]
    half = math.radians(deg) / 2.0
    s, c = math.sin(half), math.cos(half)
    return (u[0] * s, u[1] * s, u[2] * s, c)


def q_compose(axis_names, degs):
    acc = (0.0, 0.0, 0.0, 1.0)
    for name, deg in reversed(list(zip(axis_names, degs, strict=True))):
        acc = q_mul(acc, q_axis(name, deg))
    acc = q_norm(acc)
    if acc[3] < 0.0:
        acc = tuple(-c for c in acc)
    return acc


def pmm_str(value: str) -> bytes:
    raw = value.encode("cp932")
    return bytes([len(raw)]) + raw


def pmm_fixed(value: str, width: int) -> bytes:
    raw = value.encode("cp932")
    return raw + bytes(width - len(raw))


def build_realistic_pmx() -> bytes:
    vertices = []
    materials = []

    def paint(name, rgb):
        materials.append((name, rgb, []))

    def quad(pts, bone_idx):
        start = len(vertices)
        for px, py, pz in pts:
            vertices.append(struct.pack("<8fBBf", px, py, pz, 0.0, 0.0, -1.0, 0.0, 0.0, 0, bone_idx, 1.0))
        materials[-1][2].extend((start, start + 2, start + 1, start, start + 3, start + 2))

    paint("torso", (0.15, 0.45, 0.55))
    quad([(-0.8, 9.5, 0.2), (0.8, 9.5, 0.2), (0.8, 13.0, 0.2), (-0.8, 13.0, 0.2)], 0)
    paint("arm", (0.88, 0.42, 0.22))
    quad([(-1.45, 11.5, -0.1), (-0.95, 11.5, -0.1), (-0.95, 13.0, -0.1), (-1.45, 13.0, -0.1)], 1)
    quad([(-1.42, 10.1, -0.15), (-0.98, 10.1, -0.15), (-0.98, 11.5, -0.15), (-1.42, 11.5, -0.15)], 2)
    wx, wy, wz = v_add(WRIST_PIVOT, WRIST_LOCAL_PT)
    assert len(vertices) == WRIST_TIP_VERTEX
    quad([(wx, wy, wz), (wx + 0.35, wy, wz), (wx + 0.35, wy + 0.45, wz), (wx, wy + 0.45, wz)], 3)
    quad([(-1.1, 9.1, -0.22), (-0.9, 9.1, -0.22), (-0.9, 9.8, -0.22), (-1.1, 9.8, -0.22)], 4)
    paint("head", (0.95, 0.78, 0.62))
    quad([(-0.9, 13.2, -0.1), (0.9, 13.2, -0.1), (0.9, 15.0, -0.1), (-0.9, 15.0, -0.1)], 5)
    mouth_start = len(vertices)
    quad([(-0.4, 13.6, -0.12), (0.4, 13.6, -0.12), (0.4, 13.75, -0.12), (-0.4, 13.75, -0.12)], 5)
    paint("leg", (0.2, 0.25, 0.42))
    quad([(0.2, 4.5, 0.1), (0.8, 4.5, 0.1), (0.8, 9.0, 0.1), (0.2, 9.0, 0.1)], 7)
    quad([(0.25, 0.5, 0.1), (0.75, 0.5, 0.1), (0.75, 4.5, 0.1), (0.25, 4.5, 0.1)], 8)
    quad([(0.25, 0.0, -0.2), (0.75, 0.0, -0.2), (0.75, 0.5, 0.1), (0.25, 0.5, 0.1)], 9)
    paint("extras", (0.35, 0.22, 0.52))
    quad([(-0.6, 14.8, 0.2), (0.6, 14.8, 0.2), (0.6, 15.6, 0.2), (-0.6, 15.6, 0.2)], 11)
    quad([(0.7, 10.6, 0.0), (1.1, 10.6, 0.0), (1.1, 11.4, 0.0), (0.7, 11.4, 0.0)], 13)
    quad([(-0.2, 13.3, -0.3), (0.2, 13.3, -0.3), (0.2, 13.7, -0.3), (-0.2, 13.7, -0.3)], 14)

    data = bytearray()
    data += struct.pack("<4sf9B", b"PMX ", 2.0, 8, 1, 0, 1, 1, 1, 1, 1, 1)
    data += text("DirectorRig") + text("DirectorRig") + text("") + text("")
    data += integer(len(vertices)) + b"".join(vertices)
    faces = bytes(i for _, _, tris in materials for i in tris)
    data += integer(len(faces)) + faces
    data += integer(1) + text("white.bmp")
    data += integer(len(materials))
    for name, rgb, tris in materials:
        data += text(name) + text("")
        data += struct.pack("<11fB5f", *rgb, 1.0, 0, 0, 0, 1.0, *(c * 0.4 for c in rgb), 1, 0, 0, 0, 0, 0)
        data += struct.pack("<bbBBB", 0, -1, 0, 1, 0) + text("") + integer(len(tris))

    bone_defs = [
        ("根", (0.0, 0.0, 0.0), -1, 0, 0x1E, b""),
        ("右腕", (-1.2, 13.0, 0.0), 0, 0, 0x1A, b""),
        ("右ひじ", (-1.2, 11.5, 0.0), 1, 0, 0x1A, b""),
        ("右手首", WRIST_PIVOT, 2, 0, 0x1A, b""),
        ("右人指１", (-1.0, 9.8, 0.0), 3, 0, 0x1A, b""),
        ("頭", (0.0, 13.0, 0.0), 0, 0, 0x1A, b""),
        ("下半身", (0.0, 9.5, 0.0), 0, 0, 0x1A, b""),
        ("左足", (0.5, 9.0, 0.0), 6, 0, 0x1A, b""),
        ("左ひざ", (0.5, 4.5, -0.1), 7, 0, 0x1A, b""),
        ("左足首", (0.5, 0.5, 0.0), 8, 0, 0x1A, b""),
        ("左足ＩＫ", (0.5, 0.5, 0.0), 0, 1, 0x3E, struct.pack("<bifibBbB", 9, 40, 1.0, 2, 8, 0, 7, 0)),
        ("髪揺れ", (0.0, 15.0, 0.2), 0, 1, 0x1A | 0x1000, b""),
        ("装飾元", (0.9, 12.0, 0.0), 0, 0, 0x1A, b""),
        ("装飾従", (0.9, 11.0, 0.0), 0, 0, 0x1A | 0x0100, struct.pack("<bf", 12, 0.5)),
        ("表情骨", (0.0, 13.5, -0.3), 0, 0, 0x1A, b""),
    ]
    data += integer(len(bone_defs))
    for name, (bx, by, bz), parent, depth, flags, extra in bone_defs:
        data += text(name) + text("")
        data += struct.pack("<3fbiH3f", bx, by, bz, parent, depth, flags, 0.0, -0.5, 0.0) + extra

    data += integer(2)
    data += text("笑い") + text("") + struct.pack("<BBi", 3, 1, 4)
    for vi in range(mouth_start, mouth_start + 4):
        data += struct.pack("<B3f", vi, 0.0, 0.15, 0.0)
    bm_q = q_axis("Z", 10.0)
    data += text("装飾動") + text("") + struct.pack("<BBi", 4, 2, 1)
    data += struct.pack("<b3f4f", 14, 0.0, 0.2, 0.0, *bm_q)
    data += integer(0) * 3
    return bytes(data)


def build_realistic_pmm(*, last_frame: int, bone_tracks: dict, accessories: list, pmx_path="actor.pmx") -> bytes:
    morph_tracks = {0: [(0, 0.0)], 1: [(0, 0.6)]}
    actor_idx = 7
    constraint_bones = (10,)
    out_bytes = bytearray()
    out_bytes += b"Polygon Movie maker 0002" + bytes(6)
    out_bytes += struct.pack("<3if7BBB", 800, 600, 400, 35.0, 0, 0, 0, 0, 0, 0, 0, actor_idx, 1)
    out_bytes += bytes([actor_idx])
    out_bytes += pmm_str("RigA") + pmm_str("RigA") + pmm_fixed(pmx_path, 256) + bytes([0])
    out_bytes += struct.pack("<i", len(BONE_NAMES))
    for bname in BONE_NAMES:
        out_bytes += pmm_str(bname)
    out_bytes += struct.pack("<i", len(MORPH_NAMES))
    for mname in MORPH_NAMES:
        out_bytes += pmm_str(mname)
    out_bytes += struct.pack("<i", len(constraint_bones))
    for cb in constraint_bones:
        out_bytes += struct.pack("<i", cb)
    out_bytes += struct.pack("<i", 0)
    out_bytes += struct.pack("<BBi4iBii", 0, 1, 0, -1, -1, -1, -1, 0, 0, last_frame)

    n_bones = len(BONE_NAMES)
    next_obj = n_bones + 10
    initial_bones, extra_bones, bone_states = [], [], []
    for bi in range(n_bones):
        entries = sorted(bone_tracks.get(bi, [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0))]), key=lambda r: r[0])
        ids = [bi] + [next_obj + k for k in range(len(entries) - 1)]
        next_obj += max(0, len(entries) - 1)
        for k, (frame, pos, rot) in enumerate(entries):
            prev_id = 0 if k == 0 else ids[k - 1]
            nxt_id = 0 if k + 1 == len(entries) else ids[k + 1]
            body = struct.pack("<3i", frame, prev_id, nxt_id) + LINEAR_4 + struct.pack("<7fBB", *pos, *rot, 0, 0)
            if k == 0:
                initial_bones.append(body)
                bone_states.append(struct.pack("<7f3B", *pos, *rot, 0, 0, 0))
            else:
                extra_bones.append(struct.pack("<i", ids[k]) + body)

    out_bytes += b"".join(initial_bones)
    out_bytes += struct.pack("<i", len(extra_bones)) + b"".join(extra_bones)

    n_morphs = len(MORPH_NAMES)
    next_mobj = n_morphs + 10
    initial_morphs, extra_morphs, morph_states = [], [], []
    for mi in range(n_morphs):
        entries = sorted(morph_tracks.get(mi, [(0, 0.0)]), key=lambda r: r[0])
        ids = [mi] + [next_mobj + k for k in range(len(entries) - 1)]
        next_mobj += max(0, len(entries) - 1)
        for k, (frame, weight) in enumerate(entries):
            prev_id = 0 if k == 0 else ids[k - 1]
            nxt_id = 0 if k + 1 == len(entries) else ids[k + 1]
            body = struct.pack("<3ifB", frame, prev_id, nxt_id, weight, 0)
            if k == 0:
                initial_morphs.append(body)
                morph_states.append(struct.pack("<f", weight))
            else:
                extra_morphs.append(struct.pack("<i", ids[k]) + body)

    out_bytes += b"".join(initial_morphs)
    out_bytes += struct.pack("<i", len(extra_morphs)) + b"".join(extra_morphs)
    out_bytes += struct.pack("<3iB", 0, 0, 0, 1) + bytes([1] * len(constraint_bones)) + bytes([0]) + struct.pack("<i", 0)
    out_bytes += b"".join(bone_states) + b"".join(morph_states) + bytes([1] * len(constraint_bones))
    out_bytes += struct.pack("<BfBB", 0, 1.0, 1, 0)

    out_bytes += struct.pack("<3if6f2i", 0, 0, 2, -26.0, 0.0, 12.0, 0.0, 0.0, 0.0, 0.0, -1, -1)
    out_bytes += LINEAR_6 + struct.pack("<BiB", 0, 35, 0)
    out_bytes += struct.pack("<i", 1)
    out_bytes += struct.pack("<4if6f2i", 2, last_frame, 0, 0, -26.0, 0.0, 12.0, 0.0, 0.0, 0.0, 0.0, -1, -1)
    out_bytes += LINEAR_6 + struct.pack("<BiB", 0, 35, 0)
    out_bytes += struct.pack("<9fB", 0.0, 12.0, 0.0, 0.0, 12.0, -26.0, 0.0, 0.0, 0.0, 0)

    out_bytes += struct.pack("<3i6fB", 0, 0, 0, 0.6, 0.6, 0.6, 0.5, -1.0, 1.0, 0)
    out_bytes += struct.pack("<i6f", 0, 0.6, 0.6, 0.6, 0.5, -1.0, 1.0)

    out_bytes += struct.pack("<BiB", 0, 0, len(accessories))
    for _, name, _, _, _ in accessories:
        out_bytes += pmm_fixed(name, 100)
    for draw_idx, (acc_idx, name, x_file, pos, scale) in enumerate(accessories):
        out_bytes += bytes([acc_idx]) + pmm_fixed(name, 100) + pmm_fixed(x_file, 256) + bytes([draw_idx])
        out_bytes += struct.pack("<3iB2i7fBB", 0, 0, 0, 1, -1, -1, *pos, 0.0, 0.0, 0.0, scale, 0, 0)
        out_bytes += struct.pack("<i", 0)
        out_bytes += struct.pack("<B2i7fBB", 1, -1, -1, *pos, scale, 0.0, 0.0, 0.0, 0, 0)

    out_bytes += struct.pack("<4iB3B2i", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
    out_bytes += bytes([0]) + pmm_fixed("", 256)
    out_bytes += struct.pack("<2if", 0, 0, 0.0) + pmm_fixed("", 256) + struct.pack("<i", 0)
    out_bytes += struct.pack("<2if", 0, 0, 0.0) + pmm_fixed("", 256) + struct.pack("<4B", 0, 0, 0, 0)
    out_bytes += struct.pack("<f2ifBB", 30.0, 0, 0, 0.0, 0, 0)
    out_bytes += struct.pack("<fi3fB", 9.8, 0, 0.0, -1.0, 0.0, 0)
    out_bytes += struct.pack("<3iBif3fB", 0, 0, 0, 0, 0, 9.8, 0.0, -1.0, 0.0, 0)
    out_bytes += struct.pack("<i", 0)
    out_bytes += struct.pack("<Bf", 1, 0.01)
    out_bytes += struct.pack("<3iBfB", 0, 0, 0, 1, 0.01, 0)
    out_bytes += struct.pack("<i", 0)
    out_bytes += struct.pack("<3iB2i", 0, 0, 0, 0, -1, -1) + bytes(64)
    out_bytes += struct.pack("<3BiB", 0, 0, 1, 0, 0) + b"YDL!"
    return bytes(out_bytes)


# =====================================================================
# SCENARIO 1: Core Read-Only 7 Tools + M1 Extended Patch + Protocol Checks
# =====================================================================
core_dir = out / "core"
core_dir.mkdir()
core_pmx = core_dir / "actor.pmx"
core_pmx.write_bytes(model())
(core_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
(core_dir / "marker.x").write_text(TARGET_BOX_X, encoding="ascii")

seed_pmm = core_dir / "seed.pmm"
cli("sample", seed_pmm)
seed_inv = cli("inspect", seed_pmm, 932)["timing"]
seed_offs = {(t["track"], k["frame"]): k["offset"] for t in seed_inv["tracks"] for k in t["keys"]}
core_bytes = bytearray(seed_pmm.read_bytes())
# Add an adjustable X curve seam at frame 30 on m7/b1 while preserving interior keys at 30 and camera 52.
for f, x, curve in zip([25, 30, 35], [0.0, 0.625, 1.25], [[20, 20, 107, 107], [20, 20, 95, 111], [32, 48, 107, 107]]):
    pos = seed_offs["m7/b1", f]
    struct.pack_into("<f", core_bytes, pos + 32, x)
    core_bytes[pos + 16 : pos + 20] = bytes(curve)
core_pmm = core_dir / "core.pmm"
core_pmm.write_bytes(core_bytes)
seed_pmm.unlink()

core_scope = save(core_dir / "scope.json", dict(
    actor=7, start=0, end=76, tracks=["m7/b1", "m7/f0", "camera"],
    locks=[dict(track="m7/b4", start=0, end=76)], cuts=[19],
))
core_book = core_dir / "core.ydlp"
cli("import", core_pmm, 932, core_scope, core_book)
core_orig = core_book.read_bytes()
core_cli_info = cli("info", core_book)
core_rev = core_cli_info["revision"]
core_pmx_sha = sha256_file(core_pmx)
core_marker_sha = sha256_file(core_dir / "marker.x")

# Build requests for all 7 read-only tools + M1 extended patch
obs_req_obj = dict(
    actor=7, tracks=["m7/b1", "m7/b3", "m7/f0", "camera"], start=25, end=36,
    verifyFrames=[25, 30, 35],
    regions=[dict(label="upper_band", min=[-5, 10, -5], max=[5, 18, 5])],
    corrections=[dict(track="m7/f0", modelSha256=core_pmx_sha, label="smile_label")],
    contact=dict(source="m7/b3", point=[0, 0, 0], axis=[0, 0, 1], targetPoint=[0, 0, 0], tolerance=0.5, accessory=0),
    rhythm=dict(efforts=[dict(
        label="reach_x", start=25, end=36,
        signals=[dict(role="shoulder", track="m7/b1", component="x", target=1.25)],
        fractionTolerance=0.1,
    )]),
    poseIntent=dict(
        revision=core_rev, modelSha256=core_pmx_sha, source="m7/b1",
        point=[0, 0, 0], axis=[0, 0, 1], twistAxis=[0, 1, 0],
        target=dict(frame="world", point=[0, 12, 0]),
        facing=dict(frame="camera", point=[0, 0, 0]),
        vertices=[0], intent="arm reach facing camera",
    ),
)
cam_req_obj = dict(
    actor=7, start=20, end=23,
    points=[dict(name="torso", bone="m7/b0", local=[0, 12.4, -0.5])],
    orbit=dict(pivot="torso", **{"from": -20, "to": 20, "segments": 4}),
    verifyFrames=[20, 22],
)
seam_goal = dict(frame=30, velocity=0.125, tolerance=1e-5, maxSpeed=0.4, maxDeviation=0.5, maxEdgeChange=0.25, maxSamples=100)
seam_req_obj = dict(revision=core_rev, actor=7, track="m7/b1", start=0, end=76, goal=seam_goal)
m1_edits = [
    dict(track="m7/b1", frame=30, action="y", values=[1.5]),
    dict(track="m7/b1", frame=30, action="z", values=[-0.75]),
    dict(track="m7/b1", frame=30, action="localQuaternion", values=[0.0, 0.0, -0.25881904, 0.9659258]),
    dict(track="m7/b1", frame=30, action="curveY", values=[15, 90, 70, 120]),
    dict(track="m7/b1", frame=30, action="curveZ", values=[10, 110, 80, 125]),
    dict(track="m7/b1", frame=30, action="curveRotation", values=[30, 5, 110, 15]),
    dict(track="camera", frame=52, action="rotX", values=[0.25]),
    dict(track="camera", frame=52, action="fov", values=[50]),
    dict(track="camera", frame=52, action="perspective", values=[0]),
]
impact_req_obj = dict(start=25, end=36, tracks=["m7/b1", "m7/b3", "m7/b4", "m19/b1"], detail=False)
full_shot_obj = dict(
    revision=core_rev, scene="stage_a", name="take_1", summary="explicit shot check",
    start=20, end=36, prerollStart=18,
    cast=[
        dict(id="lead", actor=7, modelSha256=core_pmx_sha, center="m7/b0", gaze="m7/b5"),
        dict(id="partner", actor=19, modelSha256=core_pmx_sha, center="m19/b0", gaze="m19/b5"),
    ],
    pending=["check_arm"],
    plants=[dict(track="m7/b0", start=20, end=36, tolerance=0.01)],
)

# Compute CLI reference baselines for exact parity checks
cli_diag = cli("diagnose", core_book)
cli_obs = cli("observe", core_book, save(core_dir / "obs_req.json", obs_req_obj))
obs_ms_req_obj = dict(obs_req_obj, morphSafety=dict(activeThreshold=0.05, overstackLimit=1.05))
cli_obs_ms = cli("observe", core_book, save(core_dir / "obs_ms_req.json", obs_ms_req_obj))
cli_cam = cli("camera", core_book, save(core_dir / "cam_req.json", cam_req_obj))
cli_seam = cli("seam", core_book, save(core_dir / "seam_req.json", seam_req_obj))
cli_patch_path = save(core_dir / "m1_edits.json", m1_edits)
cli_impact = cli("impact", core_book, cli_patch_path, save(core_dir / "imp_req.json", impact_req_obj))
cli_prev = cli("preview", core_book, cli_patch_path)
cli_snap = cli("snapshot", core_book, save(core_dir / "shot_req.json", full_shot_obj))
cli_pma = cli("pma-classify", core_book)

# --- Tier 1 (--director): 8 read-only tools, strict schemas, CLI parity, protocol recovery ---
snap_before_ro = snapshot_dir(core_dir)
with director_session(core_book, "--director", expected_tools=TIER1_TOOLS) as (mc, tools):
    for blocked in ("patch_preview", "retime_preview", "solve_preview", "render_frames", "render_morph_sheet",
                    "patch_apply", "retime_apply", "solve_apply", "init_pmm",
                    "summary", "confirm", "export", "read_file"):
        mc.call(blocked, disabled=True)
    mc.rpc("resources/read", error=-32601)
    mc.rpc("tools/call", dict(name="info", output="private"), error=-32602)
    mc.rpc("tools/call", dict(name="info", arguments=[]), error=-32602)

    # Malformed / duplicate / oversized 1 MiB+1 line recovery
    for raw, code in [(b"{", -32700), (b"[]", -32600), (b'{"id":0,"id":2}', -32700), (b"x" * 1048577, -32600)]:
        mc.send_raw(raw)
        bad = mc.receive()
        assert bad["id"] is None and bad["error"]["code"] == code, bad
    assert mc.rpc("ping") == {}

    # 1. info (path-free)
    info = mc.call("info", {})
    assert info["format"] == "YDL-Project/1" and info["mode"] == "director"
    assert info["revision"] == core_rev and info["original"] == core_cli_info["original"]
    assert info["scope"] == core_cli_info["scope"]
    assert info["historyCount"] == 0 and info["dependencyCount"] == len(core_cli_info["dependencies"])
    assert info["external"] is False and info["clips"] == []
    assert "templateName" not in info and "dependencies" not in info and "files" not in info
    assert [a["index"] for a in info["actors"]] == [7, 19]
    for a in info["actors"]:
        assert set(a.keys()) == {"index", "name", "pmxName", "modelSha256", "boneCount", "morphCount"}
        assert a["modelSha256"] == core_pmx_sha
    assert info["accessories"] == [dict(index=0, name="marker", sha256=core_marker_sha)]

    # 2. diagnose (path-free projection)
    diag = mc.call("diagnose", {})
    assert diag["revision"] == cli_diag["revision"] and diag["scope"] == cli_diag["scope"]
    assert diag["tracks"] == cli_diag["tracks"]
    assert diag["info"]["dependencyCount"] == len(core_cli_info["dependencies"])
    assert "dependencies" not in diag["info"] and "files" not in diag["info"]
    assert diag["info"]["sha256"] == cli_diag["info"]["sha256"]

    # 3. observe (poseIntent + contact + rhythm + regions + corrections + verifyFrames + morphSafety)
    obs = mc.call("observe", obs_req_obj)
    assert obs == cli_obs
    assert "morphSafety" in tools["observe"]["inputSchema"]["properties"]
    obs_ms = mc.call("observe", obs_ms_req_obj)
    assert obs_ms == cli_obs_ms and "morphSafety" in obs_ms
    for bad_ms in [
        dict(activeThreshold=0.0),
        dict(activeThreshold=1.5),
        dict(overstackLimit=0.1),
        dict(overstackLimit=10.0),
        dict(unknownProp=1),
    ]:
        assert mc.call("observe", dict(obs_req_obj, morphSafety=bad_ms), fail=True) == dict(
            where="arguments", message="invalid arguments"
        ), bad_ms

    # 4. camera
    cam = mc.call("camera", cam_req_obj)
    assert cam == cli_cam

    # 5. seam
    seam = mc.call("seam", seam_req_obj)
    assert seam == cli_seam
    assert seam["proposal"]["edits"]

    # 6. impact (NO approval token emitted!)
    imp = mc.call("impact", dict(edits=m1_edits, request=impact_req_obj, revision=core_rev))
    assert "token" not in imp
    assert imp["revision"] == core_rev and imp["nextRevision"] == cli_prev["token"]
    assert imp["actor"] == 7 and imp["changes"] == cli_impact["changes"]
    assert imp["pmIn"] == cli_impact["pmIn"] and imp["pmOut"] == cli_impact["pmOut"]
    assert imp["impact"] == cli_impact["impact"]
    assert mc.call("impact", dict(edits=m1_edits, request=impact_req_obj, revision="0" * 64), fail=True) == dict(
        where="patch", message="stale revision"
    )

    # 7. snapshot (defaulted minimal {} AND full explicit Shot parity)
    snap_min = mc.call("snapshot", {})
    assert snap_min["format"] == "YDL-Shot/1" and len(snap_min["digest"]) == 64
    sreq = snap_min["snapshot"]["request"]
    assert (sreq["revision"], sreq["scene"], sreq["name"], sreq["summary"]) == (core_rev, "scene", "shot", "snapshot")
    assert (sreq["start"], sreq["end"], sreq["prerollStart"]) == (0, 76, 0)
    assert [c["actor"] for c in sreq["cast"]] == [7, 19]
    assert snap_min["snapshot"]["replay"]["consistent"] is True

    snap_full = mc.call("snapshot", full_shot_obj)
    assert snap_full == cli_snap

    # 8. pma_classify (strict empty schema, actors/canExport/roles/signals, CLI parity, zero canary leak)
    pma_schema = tools["pma_classify"]["inputSchema"]
    assert pma_schema["type"] == "object" and pma_schema["additionalProperties"] is False, pma_schema
    assert pma_schema.get("properties", {}) == {}, pma_schema
    pma_cls = mc.call("pma_classify", {})
    assert pma_cls == cli_pma
    assert pma_cls["inputKind"] == "ydlp" and pma_cls["codePage"] == 932 and pma_cls["revision"] == core_rev
    assert isinstance(pma_cls["canExport"], bool) and pma_cls["canExport"] is False
    assert pma_cls["ordinaryAccessoryCount"] == 1 and pma_cls["issues"]
    assert [a["index"] for a in pma_cls["actors"]] == [7, 19]
    for a in pma_cls["actors"]:
        assert a["status"] == "present" and len(a["record"]) == 64
        assert a["role"] in ("Character", "Environment", "Prop", "Unspecified")
        assert a["confidence"] in ("high", "medium", "low")
        assert set(a["scores"].keys()) == {"character", "environment", "prop"}
        assert isinstance(a["signals"], list)
        assert isinstance(a["vmdHeaderFits20Bytes"], bool) and isinstance(a["selfShadowEnabled"], bool)
        assert isinstance(a["physicalStage"], bool)

    # 9. video_presets (strict schema, default scene bounds, explicit bounds, invalid ranges, unknown canary property)
    vp_schema = tools["video_presets"]["inputSchema"]
    assert vp_schema["type"] == "object" and vp_schema["additionalProperties"] is False, vp_schema
    assert set(vp_schema.get("properties", {}).keys()) == {"startFrame", "endFrame"}, vp_schema
    vp_def = mc.call("video_presets", {})
    assert vp_def["actionRequired"] == "ask_user", vp_def
    assert vp_def["defaultPreset"] == "standard" and vp_def["presetCount"] == 4, vp_def
    core_duration = vp_def["sceneDurationFrames"]
    assert isinstance(core_duration, int) and core_duration >= 52, vp_def
    assert vp_def["startFrame"] == 0 and vp_def["endFrame"] == core_duration, vp_def
    check_video_presets_list(vp_def["presets"])
    check_video_user_prompt(vp_def["userPrompt"], expected_duration=core_duration, expected_start=0, expected_end=core_duration)

    # Explicit {startFrame, endFrame} bounds (both, start-only, end-only)
    vp_sub = mc.call("video_presets", dict(startFrame=5, endFrame=20))
    assert vp_sub["sceneDurationFrames"] == core_duration, vp_sub
    assert vp_sub["startFrame"] == 5 and vp_sub["endFrame"] == 20, vp_sub
    check_video_presets_list(vp_sub["presets"])
    check_video_user_prompt(vp_sub["userPrompt"], expected_duration=core_duration, expected_start=5, expected_end=20)
    vp_start_only = mc.call("video_presets", dict(startFrame=10))
    assert vp_start_only["startFrame"] == 10 and vp_start_only["endFrame"] == core_duration, vp_start_only
    vp_end_only = mc.call("video_presets", dict(endFrame=15))
    assert vp_end_only["startFrame"] == 0 and vp_end_only["endFrame"] == 15, vp_end_only

    # Invalid range rejections (startFrame > endFrame, endFrame > duration, negative)
    for bad_vp_range in [
        dict(startFrame=20, endFrame=10),
        dict(startFrame=0, endFrame=core_duration + 1),
        dict(startFrame=-1, endFrame=10),
        dict(startFrame=0, endFrame=-1),
    ]:
        assert mc.call("video_presets", bad_vp_range, fail=True) == dict(
            where="video_presets", message="invalid frame range"
        ), bad_vp_range

    # Unknown property / path injection & null array element guards on read-only tools
    for tool_name, bad_args in [
        ("info", dict(path="secret")),
        ("info", dict(output="secret")),
        ("diagnose", dict(project="secret")),
        ("observe", dict(obs_req_obj, path="secret")),
        ("observe", dict(obs_req_obj, tracks=[None])),
        ("observe", dict(obs_req_obj, regions=[None])),
        ("observe", dict(obs_req_obj, corrections=[None])),
        ("camera", dict(cam_req_obj, destination="secret")),
        ("camera", dict(cam_req_obj, points=[None])),
        ("seam", dict(seam_req_obj, extra=1)),
        ("impact", dict(edits=[None], request=impact_req_obj)),
        ("impact", dict(edits=m1_edits, request=dict(impact_req_obj, tracks=[None]))),
        ("impact", dict(edits=m1_edits, request=impact_req_obj, output="secret")),
        ("snapshot", dict(cast=[None])),
        ("snapshot", dict(pending=[None])),
        ("snapshot", dict(plants=[None])),
        ("snapshot", dict(output="secret")),
        ("pma_classify", dict(extra=1)),
        ("pma_classify", dict(path="secret")),
        ("video_presets", dict(secret_video_preset_canary="leaked")),
        ("video_presets", dict(path="secret")),
    ]:
        err = mc.call(tool_name, bad_args, fail=True)
        assert err == dict(where="arguments", message="invalid arguments"), (tool_name, bad_args, err)

assert snapshot_dir(core_dir) == snap_before_ro
passed("Tier 1 (--director): 9 read-only tools (incl. pma_classify & video_presets), strict schemas, CLI parity, leak guard & protocol recovery")

# Protocol version negotiation across all 4 versions + unknown fallback
for ver in ("2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25", "unknown"):
    with director_session(core_book, "--director", version=ver, expected_tools=TIER1_TOOLS) as (mc, _):
        is_legacy = ver in ("2024-11-05", "2025-03-26")
        assert mc.call("info", {}, legacy=is_legacy)["revision"] == core_rev
passed("Protocol negotiation across all 4 MCP versions + unknown fallback + structuredContent gating")

# --- Tier 2 (--director --draft): M1 extended patch_preview + zero disk writes ---
snap_before_draft = snapshot_dir(core_dir)
with director_session(core_book, "--director", "--draft", expected_tools=TIER2_TOOLS) as (mc, _):
    for blocked in APPLY_TOOLS:
        mc.call(blocked, disabled=True)
    patch_prev = mc.call("patch_preview", dict(edits=m1_edits, revision=core_rev))
    assert patch_prev["confirmed"] is False
    assert patch_prev["revision"] == core_rev and patch_prev["nextRevision"] == cli_prev["token"]
    assert patch_prev["changes"] == cli_prev["changes"]
    assert patch_prev["pmIn"] == cli_prev["pmIn"] and patch_prev["pmOut"] == cli_prev["pmOut"]
    patch_token = patch_prev["token"]
    assert len(patch_token) == 64 and patch_token != cli_prev["token"]
    # Unknown keys & null elements rejected
    assert mc.call("patch_preview", dict(edits=m1_edits, output="x"), fail=True) == dict(
        where="arguments", message="invalid arguments"
    )
    assert mc.call("patch_preview", dict(edits=[None]), fail=True) == dict(
        where="arguments", message="invalid arguments"
    )
assert snapshot_dir(core_dir) == snap_before_draft
passed("Tier 2 (--director --draft): 14 tools, M1 extended patch_preview, zero disk writes")

# --- Tier 3 (--director --approve): M1 extended patch_apply + byte-exact export/undo + overwrite + case hex ---
patched_ydlp = core_dir / "patched.ydlp"
cli_patched_ydlp = core_dir / "cli_patched.ydlp"
cli("apply", core_book, cli_patch_path, cli_prev["token"], cli_patched_ydlp)

with director_session(core_book, "--director", "--approve", patch_token, patched_ydlp, expected_tools=TIER3_TOOLS) as (mc, _):
    # Notification, unpaired surrogate, extra envelope key and invalid UTF-8 cannot save
    mc.rpc("tools/call", dict(name="patch_apply", arguments=dict(edits=m1_edits, token=patch_token)), notify=True)
    assert mc.rpc("ping") == {} and not patched_ydlp.exists()
    bad_env = dict(jsonrpc="2.0", id="\ud800", method="tools/call",
                   params=dict(name="patch_apply", arguments=dict(edits=m1_edits, token=patch_token)))
    mc.send_raw(json.dumps(bad_env).encode())
    assert mc.receive()["error"]["code"] == -32600 and not patched_ydlp.exists()
    mc.send_raw(json.dumps(dict(bad_env, id=9, extra=True)).encode())
    assert mc.receive()["error"]["code"] == -32600 and not patched_ydlp.exists()
    mc.send_raw(json.dumps(dict(bad_env, id="bad-utf8")).encode().replace(b"bad-utf8", b"\xff"))
    assert mc.receive()["error"]["code"] == -32700 and not patched_ydlp.exists()

    # Path injection on apply
    assert mc.call("patch_apply", dict(edits=m1_edits, token=patch_token, path="x"), fail=True) == dict(
        where="arguments", message="invalid arguments"
    )
    # Apply succeeds
    patch_applied = mc.call("patch_apply", dict(edits=m1_edits, token=patch_token, revision=core_rev))
    assert patch_applied == dict(patch_prev, confirmed=True)
    assert "videoExportPrompt" not in patch_applied, patch_applied
    assert patched_ydlp.read_bytes() == cli_patched_ydlp.read_bytes()
    assert core_book.read_bytes() == core_orig

    # Single-use enforcement: second call to SAME or DIFFERENT *_apply fails with stale approval!
    assert mc.call("patch_apply", dict(edits=m1_edits, token=patch_token), fail=True) == dict(
        where="approval", message="stale approval"
    )
    assert mc.call("retime_apply", dict(request=dict(speed=[1, 2]), token=patch_token), fail=True) == dict(
        where="approval", message="stale approval"
    )

# Overwrite protection in fresh process
with director_session(core_book, "--director", "--approve", patch_token, patched_ydlp, expected_tools=TIER3_TOOLS) as (mc, _):
    assert mc.call("patch_apply", dict(edits=m1_edits, token=patch_token), fail=True) == dict(
        where="destination", message="destination already exists"
    )
    assert patched_ydlp.read_bytes() == cli_patched_ydlp.read_bytes()

# Case-insensitive 64-hex token + malformed / wrong token checks
lower_tok = patch_token.lower()
assert lower_tok != patch_token
for fname, launch_tok, req_tok in [("lower-launch.ydlp", lower_tok, patch_token), ("lower-request.ydlp", patch_token, lower_tok)]:
    target_ydlp = core_dir / fname
    with director_session(core_book, "--director", "--approve", launch_tok, target_ydlp, expected_tools=TIER3_TOOLS) as (mc, _):
        for bad_tok in ["", "0" * 63, "0" * 65, lower_tok + " ", "0x" + lower_tok[2:], "g" + lower_tok[1:]]:
            assert mc.call("patch_apply", dict(edits=m1_edits, token=bad_tok), fail=True) == dict(
                where="approval", message="invalid approval"
            )
            assert not target_ydlp.exists()
        wrong_tok = ("f" if patch_token[0] != "F" else "0") * 64
        assert mc.call("patch_apply", dict(edits=m1_edits, token=wrong_tok), fail=True) == dict(
            where="approval", message="stale approval"
        )
        assert not target_ydlp.exists()
        assert mc.call("patch_apply", dict(edits=m1_edits, token=req_tok)) == patch_applied
        assert target_ydlp.read_bytes() == cli_patched_ydlp.read_bytes()

# Byte-exact export + undo + reopen parity
cli("export", patched_ydlp, core_dir / "patched.pmm")
cli("export", cli_patched_ydlp, core_dir / "cli_patched.pmm")
assert (core_dir / "patched.pmm").read_bytes() == (core_dir / "cli_patched.pmm").read_bytes()
cli("undo", patched_ydlp, patch_prev["nextRevision"], core_dir / "undone.ydlp")
assert (core_dir / "undone.ydlp").read_bytes() == core_orig
with director_session(patched_ydlp, "--director", expected_tools=TIER1_TOOLS) as (mc, _):
    reopened = mc.call("info", {})
    assert reopened["revision"] == patch_prev["nextRevision"] and reopened["historyCount"] == 1
passed("Tier 3 (--director --approve): M1 extended patch_apply, single-use, overwrite, case hex, export & undo")


# =====================================================================
# SCENARIO 2: Retime Preview & Apply (Failing & Passing Protection + Surface)
# =====================================================================
rt_dir = out / "retime"
rt_dir.mkdir()
rt_faces = {}


def rt_geometry(vertices, materials, mouth):
    base = [(0, 0, 0), (2, 0, 0), (0, 2, 0)]
    blade = [(0.25, 0.25, -0.5), (0.25, 1, 0.5), (1, 0.25, 0.5)]

    def tri(name, pts, bone=0):
        i = len(vertices)
        rt_faces[name] = sum(len(m[2]) for m in materials) // 3
        vertices.extend(struct.pack("<8fBBf", x, y, z, 0, 0, -1, 0, 0, 0, bone, 1) for x, y, z in pts)
        materials.append((name, (0.4, 0.5, 0.6), [i, i + 1, i + 2]))

    tri("base", base)
    tri("moving", blade, 1)
    tri("near", [(x, y, 0.00001) for x, y, z in base])
    return integer(1) + text("笑い") + text("") + struct.pack("<BBiB3f", 3, 1, 1, mouth, 0, 0.32, 0)


rt_pmx = rt_dir / "actor.pmx"
rt_pmx.write_bytes(model(blend=rt_geometry))
(rt_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
for prop in ("table.x", "grip.x"):
    (rt_dir / prop).write_text(box(), encoding="ascii")

rt_seed = rt_dir / "seed.pmm"
cli("camera-sample", rt_seed)
rt_inv = cli("inspect", rt_seed, 932)["timing"]
rt_raw = bytearray(rt_seed.read_bytes())
arm_lane = next(t for t in rt_inv["tracks"] if t["track"] == "m7/b1")
for k in arm_lane["keys"]:
    if k["frame"] in (16, 17, 18, 19, 20, 21):
        struct.pack_into("<5f", rt_raw, k["offset"] + 40, -1 if k["frame"] <= 17 else 1, 0, 0, 0, 1)
rt_pmm = rt_dir / "retime.pmm"
rt_pmm.write_bytes(rt_raw)
rt_seed.unlink()

rt_scope = save(rt_dir / "scope.json", dict(
    actor=7, start=0, end=76, tracks=["m7/b0", "m7/b1"], cuts=[19],
    locks=[dict(track="m19/b1", start=16, end=21, pin="relative")],
))
rt_book = rt_dir / "retime.ydlp"
cli("import", rt_pmm, 932, rt_scope, rt_book)
rt_orig = rt_book.read_bytes()
rt_sha = sha256_file(rt_pmx)


def rt_grp(name):
    return dict(actor=7, sha256=rt_sha, faces=[rt_faces[name]])


foot_ok = dict(maxFrames=100, windows=[dict(actor=7, start=16, end=21, foot="m7/b0", slideBudget=0.0)])
foot_bad = dict(maxFrames=100, windows=[dict(actor=7, start=16, end=21, foot="m7/b3", slideBudget=0.0)])
surf_ok = dict(start=16, end=21, left=rt_grp("base"), right=rt_grp("near"), maxPairs=100, maxVertices=100000)
surf_bad = dict(start=16, end=21, left=rt_grp("base"), right=rt_grp("moving"), maxPairs=100, maxVertices=100000)

rt_req_ok = dict(speed=[1, 2], protection=foot_ok, surface=surf_ok)
rt_req_pfail = dict(speed=[1, 2], protection=foot_bad, surface=surf_ok)
rt_req_sfail = dict(speed=[1, 2], protection=foot_ok, surface=surf_bad)

rt_snap_before = snapshot_dir(rt_dir)
with director_session(rt_book, "--director", "--draft", expected_tools=TIER2_TOOLS) as (mc, _):
    pf = mc.call("retime_preview", dict(request=rt_req_pfail))
    assert pf["allowed"] is False and pf["token"] is None and pf["nextRevision"] is None and pf["confirmed"] is False
    assert pf["report"]["protection"]["passed"] is False and pf["report"]["surface"]["passed"] is True

    sf = mc.call("retime_preview", dict(request=rt_req_sfail))
    assert sf["allowed"] is False and sf["token"] is None and sf["nextRevision"] is None and sf["confirmed"] is False
    assert sf["report"]["protection"]["passed"] is True and sf["report"]["surface"]["passed"] is False

    rt_prev = mc.call("retime_preview", dict(request=rt_req_ok))
    assert rt_prev["allowed"] is True and rt_prev["confirmed"] is False
    assert rt_prev["report"]["protection"]["passed"] is True and rt_prev["report"]["surface"]["passed"] is True
    rt_token = rt_prev["token"]
    assert len(rt_token) == 64 and rt_token != rt_prev["nextRevision"]

    # Null element guard on retime protection windows
    assert mc.call("retime_preview", dict(request=dict(speed=[1, 2], protection=dict(maxFrames=10, windows=[None]))), fail=True) == dict(
        where="arguments", message="invalid arguments"
    )
assert snapshot_dir(rt_dir) == rt_snap_before

retimed_ydlp = rt_dir / "retimed.ydlp"
with director_session(rt_book, "--director", "--approve", rt_token, retimed_ydlp, expected_tools=TIER3_TOOLS) as (mc, _):
    # Failing protection & failing surface rejected cleanly by retime_apply without writing file
    assert mc.call("retime_apply", dict(request=rt_req_pfail, token=rt_token), fail=True) == dict(
        where="retime", message="timing protection failed"
    )
    assert not retimed_ydlp.exists()
    assert mc.call("retime_apply", dict(request=rt_req_sfail, token=rt_token), fail=True) == dict(
        where="retime", message="timing surface protection failed"
    )
    assert not retimed_ydlp.exists()

    # Passing protection + surface succeeds
    rt_applied = mc.call("retime_apply", dict(request=rt_req_ok, token=rt_token))
    assert rt_applied == dict(rt_prev, confirmed=True)
    assert "videoExportPrompt" not in rt_applied, rt_applied
    assert retimed_ydlp.is_file() and rt_book.read_bytes() == rt_orig

# CLI parity + byte-exact export + undo + mapped scope reopen
cli_rt_req = save(rt_dir / "rt_ok.json", rt_req_ok)
cli_rt_prev = cli("retime-preview", rt_book, cli_rt_req)
cli_rt_ydlp = rt_dir / "cli_retimed.ydlp"
cli("retime-apply", rt_book, cli_rt_req, cli_rt_prev["token"], cli_rt_ydlp)
assert retimed_ydlp.read_bytes() == cli_rt_ydlp.read_bytes()
cli("export", retimed_ydlp, rt_dir / "retimed.pmm")
cli("export", cli_rt_ydlp, rt_dir / "cli_retimed.pmm")
assert (rt_dir / "retimed.pmm").read_bytes() == (rt_dir / "cli_retimed.pmm").read_bytes()
cli("undo", retimed_ydlp, rt_prev["nextRevision"], rt_dir / "undone.ydlp")
assert (rt_dir / "undone.ydlp").read_bytes() == rt_orig
with director_session(retimed_ydlp, "--director", expected_tools=TIER1_TOOLS) as (mc, _):
    rt_info = mc.call("info", {})
    assert rt_info["revision"] == rt_prev["nextRevision"]
    assert rt_info["scope"]["cuts"] == [39]
    assert rt_info["scope"]["locks"] == [dict(track="m19/b1", start=32, end=42, pin="relative")]
    # Regression (BUG-1): stretched scope.End (152) exceeds playable lastFrame+1 (151).
    # Omitted default snapshot {} clamps end to playable duration+1; explicit out-of-range end still fails.
    expected_playable_end = rt_prev["report"]["newLast"] + 1
    assert rt_info["scope"]["end"] > expected_playable_end, (rt_info["scope"], expected_playable_end)
    rt_snap_default = mc.call("snapshot", {})
    assert rt_snap_default["format"] == "YDL-Shot/1"
    assert rt_snap_default["snapshot"]["request"]["start"] == rt_info["scope"]["start"]
    assert rt_snap_default["snapshot"]["request"]["end"] == expected_playable_end
    assert rt_snap_default["snapshot"]["request"]["prerollStart"] == rt_info["scope"]["start"]
    assert rt_snap_default["snapshot"]["replay"]["consistent"] is True
    assert mc.call("snapshot", dict(end=rt_info["scope"]["end"]), fail=True) == dict(
        where="snapshot", message="shot exceeds playback"
    )
passed("Retime preview & apply: failing/passing protection+surface, byte-exact export, undo, mapped scope & default snapshot clamping")


# =====================================================================
# SCENARIO 3: M2 Scoped Multi-Axis Sparse FK Solve (Local + External --pmx-map)
#             + Cross-Tool Token Confusion + Mid-Session Mutation Guards
# =====================================================================
vault = out / SECRET_VAULT
vault.mkdir()
(vault / "white.bmp").write_bytes(bitmap((255, 255, 255)))
ext_rig_pmx = vault / "ext_rig.pmx"
rig_pmx_bytes = build_realistic_pmx()
ext_rig_pmx.write_bytes(rig_pmx_bytes)

q_3a = q_compose(["X", "Y", "Z"], [25.0, -32.0, 40.0])
pos_3a = v_add(WRIST_PIVOT, q_rot(q_3a, WRIST_LOCAL_PT))
dir_3a = q_rot(q_3a, (0.0, 0.0, 1.0))


def make_m2_tracks():
    # Active leg IK on b10, active AppendRotate on b12->b13, hair b11, bone-morph b14,
    # interior key on b1 at frame 2 (so patch_preview also has an interior key!),
    # and SPARSE wrist b3 (frame 0 only -> requires bakeSparse: true for [3, 6)!).
    tracks = {}
    for bi in range(len(BONE_NAMES)):
        if bi == 0:
            tracks[bi] = [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (10, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
            ]
        elif bi == 1:
            tracks[bi] = [
                (0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (2, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
                (10, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0)),
            ]
        elif bi == 10:
            tracks[bi] = [(0, (0.0, 0.6, -0.4), (0.0, 0.0, 0.0, 1.0))]
        elif bi == 12:
            tracks[bi] = [(0, (0.0, 0.0, 0.0), q_axis("Z", 20.0))]
        else:
            tracks[bi] = [(0, (0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0))]
    return tracks


solve_pmm_bytes = build_realistic_pmm(
    last_frame=10,
    bone_tracks=make_m2_tracks(),
    accessories=[
        (0, "Target3A", "target.x", pos_3a, 1.0),
        (1, "Floor", "floor.x", PROTECT_ROOT_PT, 1.0),
    ],
)


def run_m2_solve_case(mode: str):
    sdir = out / f"solve_{mode}"
    sdir.mkdir()
    (sdir / "target.x").write_text(TARGET_BOX_X, encoding="ascii")
    (sdir / "floor.x").write_text(TARGET_BOX_X, encoding="ascii")
    if mode == "local":
        (sdir / "actor.pmx").write_bytes(rig_pmx_bytes)
        (sdir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
    spmm = sdir / "solve.pmm"
    spmm.write_bytes(solve_pmm_bytes)

    if mode == "external":
        recs = {a["index"]: a["record"] for a in cli("assets", spmm, 932)["actors"]}
        manifest = save(sdir / SECRET_MAP, dict(actors=[dict(actor=7, record=recs[7], file=str(ext_rig_pmx))]))
        prefix = ("--pmx-map", manifest)
    else:
        prefix = ()

    sscope = save(sdir / "scope.json", dict(
        actor=7, start=0, end=11,
        tracks=["m7/b1", "m7/b2", "m7/b3", "m7/b5"],
        locks=[dict(track="m7/b4", start=0, end=11)],
    ))
    sbook = sdir / ("ext_solve.ydlp" if mode == "external" else "solve.ydlp")
    cli(*prefix, "import", spmm, 932, sscope, sbook)
    sorig = sbook.read_bytes()
    srev = cli(*prefix, "info", sbook)["revision"]
    pmx_sha = hashlib.sha256(rig_pmx_bytes).hexdigest().upper()
    target_sha = sha256_file(sdir / "target.x")

    solve_req_obj = dict(
        revision=srev, actor=7, start=3, end=6, mode="contact",
        goal=dict(
            source="m7/b3", point=list(WRIST_LOCAL_PT), axis=[0, 0, 1],
            accessory=0, targetPoint=[0, 0, 0], vertex=WRIST_TIP_VERTEX, tolerance=0.00005,
        ),
        joints=[
            dict(track="m7/b3", pmxIndex=3, axis="X", min=-85, max=85),
            dict(track="m7/b3", pmxIndex=3, axis="Y", min=-85, max=85),
            dict(track="m7/b3", pmxIndex=3, axis="Z", min=-85, max=85),
        ],
        iterations=64, maxError=0.00005, maxStep=60, maxAcceleration=120,
        protect=[dict(source="m7/b0", point=[0, 0, 0], axis=[0, 0, 1],
                      accessory=1, targetPoint=[0, 0, 0], vertex=0, tolerance=0.00005)],
        poseIntent=dict(
            revision=srev, modelSha256=pmx_sha, source="m7/b3",
            point=list(WRIST_LOCAL_PT), axis=[0, 0, 1], twistAxis=[0, 1, 0],
            target=dict(frame="a0", sha256=target_sha, point=[0, 0, 0]),
            facing=dict(frame="world", point=[0, 0, 0], axis=list(dir_3a)),
            vertices=[WRIST_TIP_VERTEX],
            intent="3-axis sparse wrist contact with facing",
            limits=dict(position=0.00005, facingDegrees=0.001, bendDegrees=180,
                        absoluteTwistDegrees=120, jointStepDegrees=120),
        ),
        bakeSparse=True,
    )
    small_edits = [dict(track="m7/b1", frame=2, action="y", values=[0.5])]
    small_retime = dict(speed=[1, 2])

    # Draft preview for ALL THREE ops on the same project (gives tokens for cross-tool confusion!)
    before_draft = snapshot_dir(sdir)
    with director_session(sbook, "--director", "--draft", prefix=prefix, expected_tools=TIER2_TOOLS) as (mc, _):
        info = mc.call("info", {})
        assert info["external"] is (mode == "external") and info["revision"] == srev

        pma_s = mc.call("pma_classify", {})
        assert pma_s == cli(*prefix, "pma-classify", sbook)
        assert pma_s["inputKind"] == "ydlp" and pma_s["revision"] == srev
        assert [a["index"] for a in pma_s["actors"]] == [7]
        assert pma_s["actors"][0]["status"] == "present" and pma_s["actors"][0]["signals"]
        assert mc.call("pma_classify", dict(extra=1), fail=True) == dict(
            where="arguments", message="invalid arguments"
        )

        p_prev = mc.call("patch_preview", dict(edits=small_edits))
        r_prev = mc.call("retime_preview", dict(request=small_retime))
        s_prev = mc.call("solve_preview", dict(request=solve_req_obj))

        assert s_prev["confirmed"] is False
        assert s_prev["report"]["bake"]["addedKeys"] == 3
        assert s_prev["report"]["bake"]["tracks"][0]["insertedFrames"] == [3, 4, 5]
        assert s_prev["report"]["audit"]["peakError"] <= 0.00005
        assert s_prev["token"] != s_prev["report"]["token"]  # Director token != CLI solve token!
        assert len({p_prev["token"], r_prev["token"], s_prev["token"], p_prev["nextRevision"], s_prev["report"]["token"]}) == 5

        # Null element guard on solve joints & coupled IK bone rejection (zero SolveFailure.Evidence leak)
        assert mc.call("solve_preview", dict(request=dict(solve_req_obj, joints=[None])), fail=True) == dict(
            where="arguments", message="invalid arguments"
        )
        ik_req = dict(
            solve_req_obj,
            goal=dict(solve_req_obj["goal"], source="m7/b8", vertex=None),
            joints=[dict(track="m7/b8", pmxIndex=8, axis="Z", min=-45, max=45)],
            poseIntent=None,
        )
        ik_err = mc.call("solve_preview", dict(request=ik_req), fail=True)
        assert ik_err["where"] == "solve" and set(ik_err.keys()) == {"where", "message"}
    assert snapshot_dir(sdir) == before_draft

    # Cross-tool token confusion matrix (all 6 cross pairs + CLI raw nextRevision + CLI solve token!)
    if mode == "local":
        blocked_ydlp = sdir / "blocked.ydlp"
        cross_cases = [
            (p_prev["token"], "retime_apply", dict(request=small_retime, token=p_prev["token"])),
            (p_prev["token"], "solve_apply", dict(request=solve_req_obj, token=p_prev["token"])),
            (r_prev["token"], "patch_apply", dict(edits=small_edits, token=r_prev["token"])),
            (r_prev["token"], "solve_apply", dict(request=solve_req_obj, token=r_prev["token"])),
            (s_prev["token"], "patch_apply", dict(edits=small_edits, token=s_prev["token"])),
            (s_prev["token"], "retime_apply", dict(request=small_retime, token=s_prev["token"])),
            (p_prev["nextRevision"], "patch_apply", dict(edits=small_edits, token=p_prev["nextRevision"])),
            (s_prev["report"]["token"], "solve_apply", dict(request=solve_req_obj, token=s_prev["report"]["token"])),
        ]
        for launch_tok, op_name, op_args in cross_cases:
            with director_session(sbook, "--director", "--approve", launch_tok, blocked_ydlp,
                                  prefix=prefix, expected_tools=TIER3_TOOLS) as (mc, _):
                assert mc.call(op_name, op_args, fail=True) == dict(
                    where="approval", message="stale approval"
                ), (op_name, launch_tok)
                assert not blocked_ydlp.exists()
        passed("Cross-tool token confusion (all 6 cross pairs + CLI raw nextRevision + CLI solve token) rejected")

    # Apply M2 solve via Director MCP
    solved_ydlp = sdir / ("ext_solved.ydlp" if mode == "external" else "solved.ydlp")
    with director_session(sbook, "--director", "--approve", s_prev["token"], solved_ydlp,
                          prefix=prefix, expected_tools=TIER3_TOOLS) as (mc, _):
        s_applied = mc.call("solve_apply", dict(request=solve_req_obj, token=s_prev["token"]))
        assert s_applied == dict(s_prev, confirmed=True)
        assert "videoExportPrompt" not in s_applied, s_applied
        assert solved_ydlp.is_file() and sbook.read_bytes() == sorig
        # Single-use cross-tool check after solve_apply
        assert mc.call("solve_apply", dict(request=solve_req_obj, token=s_prev["token"]), fail=True) == dict(
            where="approval", message="stale approval"
        )
        assert mc.call("patch_apply", dict(edits=small_edits, token=s_prev["token"]), fail=True) == dict(
            where="approval", message="stale approval"
        )

    # CLI solve-apply parity + byte-exact export + undo
    cli_sreq = save(sdir / "solve_req.json", solve_req_obj)
    cli_sprev = cli(*prefix, "solve-preview", sbook, cli_sreq)
    assert cli_sprev == s_prev["report"]
    cli_solved_ydlp = sdir / "cli_solved.ydlp"
    cli(*prefix, "solve-apply", sbook, cli_sreq, cli_sprev["token"], cli_solved_ydlp)
    assert solved_ydlp.read_bytes() == cli_solved_ydlp.read_bytes()
    cli(*prefix, "export", solved_ydlp, sdir / "solved.pmm")
    cli(*prefix, "export", cli_solved_ydlp, sdir / "cli_solved.pmm")
    assert (sdir / "solved.pmm").read_bytes() == (sdir / "cli_solved.pmm").read_bytes()
    cli(*prefix, "undo", solved_ydlp, s_prev["nextRevision"], sdir / "undone.ydlp")
    assert (sdir / "undone.ydlp").read_bytes() == sorig

    # Mid-session mutation guards (external PMX mutation & .ydlp swap)
    if mode == "external":
        with director_session(sbook, "--director", prefix=prefix, expected_tools=TIER1_TOOLS) as (mc, _):
            assert mc.call("info", {})["revision"] == srev
            # Mutate external PMX mid-session -> { where: "project", message: "request rejected" }
            ext_rig_pmx.write_bytes(rig_pmx_bytes + b"\x00")
            try:
                assert mc.call("info", {}, fail=True) == dict(where="project", message="request rejected")
            finally:
                ext_rig_pmx.write_bytes(rig_pmx_bytes)
            assert mc.call("info", {})["revision"] == srev
            # Swap .ydlp to another valid .ydlp mid-session -> { where: "project", message: "stale project" }
            sbook.write_bytes(solved_ydlp.read_bytes())
            try:
                assert mc.call("info", {}, fail=True) == dict(where="project", message="stale project")
            finally:
                sbook.write_bytes(sorig)
        passed("External --pmx-map mid-session PMX mutation & .ydlp swap guards with zero leak")

    passed(f"M2 solve_preview & solve_apply ({mode}): scoped leg IK + 3-axis poseIntent + bakeSparse + export/undo parity")


run_m2_solve_case("local")
run_m2_solve_case("external")


# =====================================================================
# SCENARIO 4: Startup Refusals (exit 2, empty stdout, generic stderr, zero leak)
# =====================================================================
bad_launches = [
    (core_book, "--director", "--unknown"),
    (core_book, "--director", "--draft", "extra"),
    (core_book, "--director", "--approve", "bad", core_dir / "blocked.ydlp"),
    (core_book, "--director", "--approve", "0x" + "a" * 62, core_dir / "blocked.ydlp"),
    (core_book, "--director", "--approve", "g" + "0" * 63, core_dir / "blocked.ydlp"),
    (core_book, "--director", "--approve", patch_token),
    (core_book, "--director", "--approve", patch_token, out.parent / "outside_secret.ydlp"),
    (core_book, "--director", "--approve", patch_token, core_dir / "wrong_secret.txt"),
    (core_book, "--director", "--approve", patch_token, r"\\localhost\c$\outside_secret.ydlp"),
    (core_book, "--director", "--approve", patch_token, str(core_dir / "blocked.ydlp") + ":ads"),
    (core_dir / "missing_secret.ydlp", "--director"),
]
for launch_args in bad_launches:
    p = subprocess.run(["dotnet", str(dll), "mcp", *map(str, launch_args)], input=b"", capture_output=True)
    assert p.returncode == 2 and p.stdout == b"", (launch_args, p.returncode, p.stdout[:200], p.stderr[:200])
    assert p.stderr.startswith(b"YDL MCP unavailable."), (launch_args, p.stderr[:200])
    check_no_leak(p.stderr, ("startup refusal", launch_args))

if os.name == "nt":
    import _winapi

    junc_dir = out / "junction_secret"
    _winapi.CreateJunction(str(core_dir), str(junc_dir))
    try:
        for launch_args in [
            (junc_dir / "core.ydlp", "--director"),
            (junc_dir / "core.ydlp", "--director", "--approve", patch_token, junc_dir / "blocked.ydlp"),
        ]:
            p = subprocess.run(["dotnet", str(dll), "mcp", *map(str, launch_args)], input=b"", capture_output=True)
            assert p.returncode == 2 and p.stdout == b"", (launch_args, p.returncode, p.stdout[:200], p.stderr[:200])
            assert p.stderr.startswith(b"YDL MCP unavailable."), (launch_args, p.stderr[:200])
            check_no_leak(p.stderr, ("junction startup refusal", launch_args))
    finally:
        junc_dir.rmdir()
passed("Startup refusals (incl. NTFS junction) exit 2 with generic stderr and zero filename/path disclosure")


# =====================================================================
# SCENARIO 5: Director MCP render_frames (Tier 2 --draft) & init_pmm (Tier 3 --approve)
# =====================================================================
rmcp_dir = out / "render_mcp"
rmcp_dir.mkdir()
(rmcp_dir / "actor.pmx").write_bytes(rig_pmx_bytes)
(rmcp_dir / "white.bmp").write_bytes(bitmap((255, 255, 255)))
rmcp_pmm = rmcp_dir / "scene.pmm"
rmcp_pmm.write_bytes(build_realistic_pmm(last_frame=30, bone_tracks=make_m2_tracks(), accessories=[]))
rmcp_scope = save(rmcp_dir / "scope.json", dict(
    actor=7, start=0, end=31, tracks=["m7/b1", "m7/b2", "m7/b3"], locks=[],
))
rmcp_book = rmcp_dir / "render.ydlp"
cli("import", rmcp_pmm, 932, rmcp_scope, rmcp_book)
rmcp_orig = rmcp_book.read_bytes()
rmcp_rev = cli("info", rmcp_book)["revision"]

# --- 5A. render_frames under Tier 2 (--director --draft) with YDL_RENDERER=cpu ---
cpu_env = dict(os.environ, YDL_RENDERER="cpu")
with director_session(rmcp_book, "--director", "--draft", expected_tools=TIER2_TOOLS, env=cpu_env) as (mc, _):
    rf_res = mc.call("render_frames", dict(
        outputName="mcp_cpu_preview",
        frames=[0, 30],
        physicsMode="off",
        contactSheet=True,
        width=320,
        height=240,
    ))
    assert rf_res["revision"] == rmcp_rev, rf_res
    assert rf_res["outputName"] == "mcp_cpu_preview", rf_res
    r = rf_res["render"]
    assert r["backend"] == "cpu" and r["modernV2"] is False, r
    assert r["physicsBackend"] == "off", r
    assert r["width"] == 320 and r["height"] == 240, r
    assert [f["frame"] for f in r["frames"]] == [0, 30], r
    assert [f["file"] for f in r["frames"]] == ["frame-00000000.png", "frame-00000030.png"], r
    rf_out_dir = rmcp_dir / "ydl-renders" / "mcp_cpu_preview"
    assert rf_out_dir.is_dir(), rf_out_dir
    for entry in r["frames"]:
        fp = rf_out_dir / entry["file"]
        assert fp.is_file(), fp
        raw_png = fp.read_bytes()
        assert raw_png[:8] == b"\x89PNG\r\n\x1a\n", fp
        assert hashlib.sha256(raw_png).hexdigest().upper() == entry["sha256"], entry
    cs = r["contactSheet"]
    assert cs is not None and cs["file"] == "contact_sheet.png" and cs["frameCount"] == 2, cs
    cs_path = rf_out_dir / cs["file"]
    assert cs_path.is_file(), cs_path
    cs_bytes = cs_path.read_bytes()
    assert cs_bytes[:8] == b"\x89PNG\r\n\x1a\n" and hashlib.sha256(cs_bytes).hexdigest().upper() == cs["sha256"], cs
    assert "videoExportPrompt" in r, r
    check_video_user_prompt(r["videoExportPrompt"], expected_duration=30, expected_start=0, expected_end=30)
    check_no_leak(json.dumps(r["videoExportPrompt"]).encode("utf-8"), "render_frames videoExportPrompt")

    # Snapshot rendered directory to verify overwrite refusal preserves all bytes.
    rf_snap = snapshot_dir(rf_out_dir)

    # Negative: overwrite same outputName refused
    assert mc.call("render_frames", dict(
        outputName="mcp_cpu_preview", frames=[0], physicsMode="off", width=320, height=240
    ), fail=True) == dict(where="destination", message="destination already exists")
    assert snapshot_dir(rf_out_dir) == rf_snap

    # Negative: path traversal / separator / trailing-dot outputName refused
    for bad_name in ("../escape", "sub/dir", "sub\\dir", ".", "", "take1."):
        assert mc.call("render_frames", dict(
            outputName=bad_name, frames=[0], physicsMode="off", width=320, height=240
        ), fail=True) == dict(where="arguments", message="invalid arguments"), bad_name

    # Negative: physicsMode="bepu" under YDL_RENDERER=cpu refused cleanly
    assert mc.call("render_frames", dict(
        outputName="mcp_cpu_bepu_fail", frames=[0], physicsMode="bepu", width=320, height=240
    ), fail=True) == dict(where="render", message="CPU renderer cannot simulate physics")
    assert not (rmcp_dir / "ydl-renders" / "mcp_cpu_bepu_fail").exists()

    # Negative: unknown property refused (zero canary leak)
    assert mc.call("render_frames", dict(
        outputName="mcp_extra_fail", frames=[0], physicsMode="off", width=320, height=240,
        secret_render_prompt_canary=1,
    ), fail=True) == dict(where="arguments", message="invalid arguments")
    assert not (rmcp_dir / "ydl-renders" / "mcp_extra_fail").exists()

    # --- 5A2. render_morph_sheet under Tier 2 (--director --draft) with YDL_RENDERER=cpu ---
    ms_res = mc.call("render_morph_sheet", dict(
        outputName="mcp_morph_sheet",
        actor=7,
        tileSize=128,
        maxCols=4,
        maxTilesPerPage=16,
    ))
    assert ms_res["revision"] == rmcp_rev, ms_res
    assert ms_res["outputName"] == "mcp_morph_sheet", ms_res
    assert ms_res["outputDir"] == "ydl-renders/mcp_morph_sheet", ms_res
    ms = ms_res["render"]
    assert ms["backend"] == "cpu" and ms["modernV2"] is False, ms
    assert ms["physicsBackend"] == "off", ms
    assert ms["tileSize"] == 128 and ms["pageCount"] == 1 and ms["tileCount"] >= 2, ms
    ms_out_dir = rmcp_dir / "ydl-renders" / "mcp_morph_sheet"
    assert ms_out_dir.is_dir(), ms_out_dir
    for page in ms["pages"]:
        pp = ms_out_dir / page["file"]
        assert pp.is_file(), pp
        raw_png = pp.read_bytes()
        assert raw_png[:8] == b"\x89PNG\r\n\x1a\n", pp
        assert hashlib.sha256(raw_png).hexdigest().upper() == page["sha256"], page
    mf_path = ms_out_dir / ms["manifest"]["file"]
    assert mf_path.is_file(), mf_path
    assert hashlib.sha256(mf_path.read_bytes()).hexdigest().upper() == ms["manifest"]["sha256"], ms["manifest"]

    ms_snap = snapshot_dir(ms_out_dir)

    # Negative: overwrite same outputName refused
    assert mc.call("render_morph_sheet", dict(
        outputName="mcp_morph_sheet", actor=7, tileSize=128
    ), fail=True) == dict(where="destination", message="destination already exists")
    assert snapshot_dir(ms_out_dir) == ms_snap

    # Negative: path traversal / separator / trailing-dot / empty / oversized slug refused
    for bad_slug in ("../escape", "sub/dir", "sub\\dir", ".", "", "sheet1.", "a" * 49):
        assert mc.call("render_morph_sheet", dict(
            outputName=bad_slug, actor=7, tileSize=128
        ), fail=True) == dict(where="arguments", message="invalid arguments"), bad_slug

    # Negative: invalid tileSize, maxCols, maxTilesPerPage, actor bounds, out-of-range morphIndices, unknown prop
    for bad_args, exp_err in [
        (dict(outputName="ms_bad_tile_odd", actor=7, tileSize=63), dict(where="render", message="invalid arguments")),
        (dict(outputName="ms_bad_tile_big", actor=7, tileSize=600), dict(where="render", message="invalid arguments")),
        (dict(outputName="ms_bad_cols", actor=7, maxCols=0), dict(where="render", message="invalid arguments")),
        (dict(outputName="ms_bad_page", actor=7, maxTilesPerPage=129), dict(where="render", message="invalid arguments")),
        (dict(outputName="ms_bad_actor_neg", actor=-1, tileSize=128), dict(where="render", message="invalid actor index")),
        (dict(outputName="ms_bad_actor_256", actor=256, tileSize=128), dict(where="render", message="invalid actor index")),
        (dict(outputName="ms_bad_actor_unknown", actor=99, tileSize=128), dict(where="render", message="unknown actor")),
        (dict(outputName="ms_bad_idx", actor=7, morphIndices=[999]), dict(where="render", message="morph index out of range")),
        (dict(outputName="ms_bad_extra", actor=7, unknownProp=1), dict(where="arguments", message="invalid arguments")),
    ]:
        assert mc.call("render_morph_sheet", bad_args, fail=True) == exp_err, (bad_args, exp_err)
        assert not (rmcp_dir / "ydl-renders" / bad_args["outputName"]).exists()

assert rmcp_book.read_bytes() == rmcp_orig

# Negative: multi-actor scope requires explicit actor on render_morph_sheet
multi_sheet_scope = save(core_dir / "multi_sheet_scope.json", dict(
    actor=7, actors=[7, 19], start=0, end=76, tracks=["m7/b1", "m19/b1"], locks=[],
))
multi_sheet_book = core_dir / "multi_sheet.ydlp"
cli("import", core_pmm, 932, multi_sheet_scope, multi_sheet_book)
with director_session(multi_sheet_book, "--director", "--draft", expected_tools=TIER2_TOOLS, env=cpu_env) as (mc, _):
    assert mc.call("render_morph_sheet", dict(
        outputName="ms_multi_missing_actor", tileSize=128
    ), fail=True) == dict(where="render", message="actor is required when project scope has multiple actors")
    assert not (core_dir / "ydl-renders" / "ms_multi_missing_actor").exists()
passed("Tier 2 (--director --draft): render_frames & render_morph_sheet CPU preview, confinement, actor/multi-actor/overwrite/traversal/bepu/schema guards")

# --- 5B. init_pmm under Tier 3 (--director --approve <token> <new.pmm>) + cross-tool isolation ---
init_token = "A1B2C3D4" * 8
mcp_cross_ydlp = rmcp_dir / "mcp_cross.ydlp"
mcp_cross_pmm = rmcp_dir / "mcp_cross.pmm"
mcp_init_pmm = rmcp_dir / "mcp_init.pmm"

# Cross-tool isolation 1: calling init_pmm when launched with <new.ydlp> fails with stale approval
with director_session(rmcp_book, "--director", "--approve", init_token, mcp_cross_ydlp, expected_tools=TIER3_TOOLS) as (mc, _):
    assert mc.call("init_pmm", dict(token=init_token, actors=[dict(file="actor.pmx")]), fail=True) == dict(
        where="approval", message="stale approval"
    )
    assert not mcp_cross_ydlp.exists()

# Cross-tool isolation 2: calling patch_apply when launched with <new.pmm> fails with stale approval
with director_session(rmcp_book, "--director", "--approve", init_token, mcp_cross_pmm, expected_tools=TIER3_TOOLS) as (mc, _):
    assert mc.call("patch_apply", dict(
        edits=[dict(track="m7/b1", frame=2, action="y", values=[0.5])], token=init_token
    ), fail=True) == dict(where="approval", message="stale approval")
    assert not mcp_cross_pmm.exists()

# Positive init_pmm + traversal guard + single-use enforcement
with director_session(rmcp_book, "--director", "--approve", init_token, mcp_init_pmm, expected_tools=TIER3_TOOLS) as (mc, _):
    # Negative: unknown property rejected
    assert mc.call("init_pmm", dict(
        token=init_token, actors=[dict(file="actor.pmx")], unknownField=True
    ), fail=True) == dict(where="arguments", message="invalid arguments")
    assert not mcp_init_pmm.exists()

    # Negative: traversal actor file rejected without leaking path
    trav_err = mc.call("init_pmm", dict(
        token=init_token, actors=[dict(file="../secret_escape.pmx")]
    ), fail=True)
    assert trav_err["message"] in ("invalid arguments", "request rejected", "actor outside project directory"), trav_err
    assert not mcp_init_pmm.exists()

    # Negative: wrong approval token rejected
    assert mc.call("init_pmm", dict(
        token="0" * 64, actors=[dict(file="actor.pmx")]
    ), fail=True) == dict(where="approval", message="stale approval")
    assert not mcp_init_pmm.exists()

    # Positive: create valid new PMM inside project dir
    init_res = mc.call("init_pmm", dict(
        token=init_token,
        codepage=932,
        endFrame=30,
        actors=[dict(
            file="actor.pmx",
            name="McpHero",
            position=[0.0, 0.0, 0.0],
            rotationDeg=[0.0, 15.0, 0.0],
            initialMorphs=[dict(name="笑い", weight=0.5)],
        )],
        camera=dict(lookAt=[0.0, 10.0, 0.0], distance=-30.0, fov=35),
    ))
    assert init_res["revision"] == rmcp_rev and init_res["confirmed"] is True, init_res
    pmm_meta = init_res["pmm"]
    assert pmm_meta["actorCount"] == 1 and pmm_meta["codepage"] == 932 and pmm_meta["endFrame"] == 30, pmm_meta
    assert mcp_init_pmm.is_file()
    mcp_init_bytes = mcp_init_pmm.read_bytes()
    assert pmm_meta["sha256"] == hashlib.sha256(mcp_init_bytes).hexdigest().upper(), pmm_meta

    # Single-use enforcement: second call in same process fails with stale approval
    assert mc.call("init_pmm", dict(token=init_token, actors=[dict(file="actor.pmx")]), fail=True) == dict(
        where="approval", message="stale approval"
    )

# Verify generated PMM is genuinely valid via CLI inspect
inspected_init = cli("inspect", mcp_init_pmm, 932)
assert inspected_init["version"] == 2 and len(inspected_init["actors"]) == 1, inspected_init

# Overwrite protection in fresh process
with director_session(rmcp_book, "--director", "--approve", init_token, mcp_init_pmm, expected_tools=TIER3_TOOLS) as (mc, _):
    assert mc.call("init_pmm", dict(token=init_token, actors=[dict(file="actor.pmx")]), fail=True) == dict(
        where="destination", message="destination already exists"
    )
    assert mcp_init_pmm.read_bytes() == mcp_init_bytes

assert rmcp_book.read_bytes() == rmcp_orig
passed("Tier 3 (--director --approve): init_pmm creation, cross-tool isolation, traversal/single-use/overwrite guards")
