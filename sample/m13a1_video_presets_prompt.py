"""End-to-end verification of Milestone M13A.1:
Video Quality Presets, Interactive ask/promptOnly Handshake, Passive videoExportPrompt Hooks,
and MCP Director video_presets / render_frames Integration (Suites 1..6).

100% self-authored synthetic PMX 2.0, PNG, & PMM 0002 fixtures ONLY (zero external/private assets).
Runs cleanly under YDL_RENDERER=cpu with 0 skips on Suites 1..5 in < 30s (CI Step 63),
and automatically executes Suite 6 (serial hardware D3D12 Modern V2 + FFmpeg render-video with
qualityPreset="draft" + explicit width/height override) when YDL_RENDERER != "cpu" and
YDL_FFMPEG/YDL_FFPROBE point to existing binaries:

1. Suite 1 — `video-presets` CLI:
   - Static no-arg catalog (`video-presets`), scene-aware `.pmm 932`, `.ydlp`, `.ydlp --pmx-map`,
     and `.pma` inputs.
   - Exact 4 presets (`draft`, `standard`, `high`, `master`) and 5-option `userPrompt`
     (`skip`, `draft`, `standard`, `high`, `master`).
   - `--report-v1` parity and recursive camelCase verification (no PascalCase keys anywhere).
   - Negative checks: `--pmx-map` rejected on no-arg and `.pma`, missing/invalid codepage on `.pmm`.

2. Suite 2 — `render-video` `ask` & `promptOnly` Handshake:
   - Succeeds under `YDL_RENDERER=cpu` with NO `YDL_FFMPEG`/`YDL_FFPROBE` env vars.
   - Writes ZERO files (even when destination dir does not exist OR destination file already exists).
   - Covers `qualityPreset: "ask"` (incl. case-insensitive `"ASK"`), `promptOnly: true` +
     `qualityPreset: "master"` (incl. `"MASTER"`), `promptOnly: true` + omitted preset,
     across `.ydlp`, `.pmm 932`, `.pma`, `--pmx-map`, and `--report-v1` camelCase parity.

3. Suite 3 — Preset Validation, Overrides & Negative Gates:
   - Rejects unknown `qualityPreset`, `"ask"` + `promptOnly: false`, `master` (`hevc` -> `.mp4`)
     targeting `.avi`, and `draft` + odd explicit `width: 63`.
   - Accepts `master` + explicit `encoder: "raw"` targeting `.avi` under `promptOnly: true`.
   - Verifies zero-leak `(allowed: ...)` canary diagnostics listing both `qualityPreset` and
     `promptOnly` in local & `--pmx-map` modes with zero canary/path disclosure.

4. Suite 4 — Passive `videoExportPrompt` Hooks & Backward Compatibility:
   - Verifies `render-frames` (CPU + `--report-v1`), `pipeline-apply` (NOT `pipeline-preview`),
     and `export-pma` (ordinary + `--report-v1`) all emit `videoExportPrompt` with exact
     `sceneDurationFrames`, 5 options (`skip`, `draft`, `standard`, `high`, `master`),
     recursive camelCase, and zero canary/path leakage.
   - Verifies `export` still matches `inspect` verbatim (ordinary & `--report-v1`, untouched).

5. Suite 5 — MCP Live Stdio (`video_presets` & `render_frames`):
   - Verifies Tier 1 (`--director`, 9 tools) `video_presets` default & explicit bounds, invalid
     range rejections, unknown canary property zero-leak rejection, and `--pmx-map` external parity.
   - Verifies Tier 2 (`--director --draft`, 14 tools) `render_frames` emits `render.videoExportPrompt`
     with zero canary leakage.

5B. Suite 5B — R1 Regressions (100% CPU, 0 skips):
   - Cross-surface duration agreement (`CurrentFrame=50, LastFrame=60, actual keyframes=0..30`):
     verifies `.pmm` (`video-presets`, `export-pma`, `render-frames`, `render-video promptOnly`),
     `.ydlp` (`video-presets`, `pipeline-apply`, MCP `video_presets`), and `.pma` (`video-presets`,
     `render-video promptOnly`) ALL agree on `sceneDurationFrames == 30`, and `endFrame: 50`
     rejects with `"frame range exceeds scene duration"`.
   - PMM 0001 header check: `video-presets v1.pmm 932` (and `render-video promptOnly`) rejects with
     `"requires PMM 0002, v1 needs external track metadata"`.
   - Corrupt `.pma` zero-leak: crafted ZIP `.pma` with conflicting entry path containing
     `CANARY_PMA_PATH_888` rejects with `"invalid or corrupt PMA project"` and ZERO canary leakage.

6. Suite 6 — Optional Serial Hardware GPU + FFmpeg `qualityPreset: "draft"` + Override:
   - Auto-runs ONLY when `YDL_RENDERER != "cpu"` and `YDL_FFMPEG` & `YDL_FFPROBE` exist.
   - Runs a real serial D3D12 Modern V2 `render-video` encode with `qualityPreset: "draft"` +
     `width: 640, height: 360`, verifying `qualityPreset == "draft"`,
     `presetOverrides == ["width", "height"]`, `validation.decoded == True`,
     `validation.width == 640`, `validation.height == 360`, and byte-exact SHA-256.
"""
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import zipfile
import zlib

from pmm.rig import integer, text

if not __debug__:
    raise RuntimeError("assertions required")


def parse_args(argv: list[str]) -> tuple[Path, Path]:
    if len(argv) < 3:
        raise SystemExit(
            "usage: python -B sample/m13a1_video_presets_prompt.py <Ydl.Pmm.dll> <new_out_dir>"
        )
    return Path(argv[1]).resolve(), Path(argv[2]).resolve()


dll, out = parse_args(sys.argv)
assert dll.is_file(), f"Ydl.Pmm.dll not found: {dll}"
out.mkdir(parents=True, exist_ok=False)

PNG_SIG = b"\x89PNG\r\n\x1a\n"
ZERO_V = (0.0, 0.0, 0.0)

ENV_CPU_NO_FF = {
    k: v for k, v in os.environ.items()
    if k.upper() not in ("YDL_FFMPEG", "YDL_FFPROBE", "YDL_RENDERER")
}
ENV_CPU_NO_FF["YDL_RENDERER"] = "cpu"

EXPECTED_PRESETS = {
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
PRESET_ORDER = ["draft", "standard", "high", "master"]
OPTION_ORDER = ["skip", "draft", "standard", "high", "master"]

TIER1_TOOLS = {
    "info", "diagnose", "observe", "camera", "seam", "impact", "snapshot", "pma_classify", "video_presets"
}
TIER2_TOOLS = TIER1_TOOLS | {
    "patch_preview", "retime_preview", "solve_preview", "render_frames", "render_morph_sheet"
}


# =====================================================================
# Shared helpers: CLI, --report-v1, camelCase, zero-leak, preset checks
# =====================================================================

def passed(label: str):
    print("PASS:", label, flush=True)


def skipped(label: str):
    print("SKIP:", label, flush=True)


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def sha256_file(path: Path) -> str:
    return sha256_bytes(path.read_bytes())


def save_json(path: Path, value) -> Path:
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


def check_no_leak(raw: bytes, context, canaries: tuple[bytes, ...] = ()):
    for token in canaries:
        assert token not in raw, (token, context, raw[:800])


def err_message(payload: dict) -> str:
    err = payload.get("error")
    return err["message"] if isinstance(err, dict) else str(err)


def assert_recursive_camel_case(node, path: str = "$", allow_numeric_keys: bool = False):
    """Verify no JSON key starts with an uppercase letter (strict camelCase, zero PascalCase)."""
    if isinstance(node, dict):
        for k, v in node.items():
            assert isinstance(k, str) and len(k) > 0, (path, k)
            if allow_numeric_keys and k.isdigit():
                pass
            else:
                assert k[0].islower(), f"non-camelCase key at {path}.{k}"
            assert_recursive_camel_case(v, f"{path}.{k}", allow_numeric_keys=allow_numeric_keys)
    elif isinstance(node, list):
        for i, item in enumerate(node):
            assert_recursive_camel_case(item, f"{path}[{i}]", allow_numeric_keys=allow_numeric_keys)


def assert_allowed_keys(msg: str, expected_keys: tuple[str, ...]):
    assert "(allowed: " in msg, msg
    tail = msg.split("(allowed: ", 1)[1]
    assert ")" in tail, msg
    tokens = {t.strip() for t in tail.split(")", 1)[0].split(",") if t.strip()}
    for k in expected_keys:
        assert k in tokens, (k, tokens, msg)


def cli(
    *args,
    env: dict[str, str] | None = None,
    error: str | None = None,
    code: int = 1,
    canaries: tuple[bytes, ...] = (),
):
    p = subprocess.run(["dotnet", str(dll), *map(str, args)], capture_output=True, env=env)
    check_no_leak(p.stdout + p.stderr, args[:6], canaries)
    if error is not None:
        assert p.returncode == code, (args[:6], p.returncode, p.stdout[:300], p.stderr[:500])
        assert not p.stdout, (args[:6], p.stdout[:300])
        payload = json.loads(p.stderr)
        msg = err_message(payload)
        if error:
            assert error in msg, (args[:6], error, payload)
        return payload
    assert p.returncode == 0, (args[:6], p.returncode, p.stderr[:600])
    assert not p.stderr, (args[:6], p.stderr[:400])
    return json.loads(p.stdout) if p.stdout else None


def report_cli(
    *args,
    env: dict[str, str] | None = None,
    fail: str | None = None,
    code: str | None = None,
    codes: tuple[str, ...] | None = None,
    command: str | None = None,
    canaries: tuple[bytes, ...] = (),
):
    p = subprocess.run(["dotnet", str(dll), "--report-v1", *map(str, args)], capture_output=True, env=env)
    check_no_leak(p.stdout + p.stderr, ("--report-v1", *args[:6]), canaries)
    expect_fail = (fail is not None) or (code is not None) or (codes is not None)
    assert p.returncode == int(expect_fail), (args[:6], p.returncode, p.stdout[:300], p.stderr[:500])
    assert not (p.stdout if expect_fail else p.stderr), (args[:6], p.stdout[:300], p.stderr[:300])
    payload = json.loads(p.stderr if expect_fail else p.stdout)
    assert payload["schema"] == "ydl-cli/1" and payload["tool"] == "Ydl.Pmm", payload
    assert payload["ok"] is (not expect_fail) and payload["exitCode"] == p.returncode, payload
    if command is not None:
        assert payload["command"] == command, (command, payload)
    if expect_fail:
        assert payload["result"] is None and payload["error"] is not None, payload
        if fail is not None:
            assert payload["stage"] == fail, (fail, payload)
        if code is not None:
            assert payload["error"]["code"] == code, (code, payload)
        if codes is not None:
            assert payload["error"]["code"] in codes, (codes, payload)
        return payload
    assert payload["stage"] == "complete" and payload["error"] is None, payload
    return payload["result"]


def assert_presets_list(presets: list, expected_start: int | None = None, expected_end: int | None = None):
    assert isinstance(presets, list) and len(presets) == 4, presets
    ids = []
    span = None if (expected_start is None or expected_end is None) else (expected_end - expected_start)
    for p in presets:
        assert isinstance(p, dict), p
        pid = p["id"]
        ids.append(pid)
        assert isinstance(p["label"], str) and p["label"].strip(), p
        assert isinstance(p["summary"], str) and p["summary"].strip(), p
        spec = EXPECTED_PRESETS[pid]
        for field, expected_val in spec.items():
            assert p[field] == expected_val, (pid, field, p[field], expected_val)
        if span is not None:
            est_f = p["estimatedFrames"]
            est_s = p["estimatedDurationSeconds"]
            assert isinstance(est_f, int) and est_f > 0, (pid, p)
            assert isinstance(est_s, (int, float)) and est_s > 0, (pid, p)
            if spec["fps"] == 30:
                assert est_f == span + 1, (pid, est_f, span)
            else:
                assert est_f >= span + 1 and est_f <= 2 * (span + 1), (pid, est_f, span)
            assert abs(est_s - round(est_f / spec["fps"], 3)) <= 0.0011, (pid, est_s, est_f, spec["fps"])
        else:
            assert "estimatedFrames" not in p and "estimatedDurationSeconds" not in p, (pid, p)
    assert ids == PRESET_ORDER, ids


def assert_user_prompt(
    prompt: dict,
    expected_duration: int | None = None,
    expected_start: int | None = None,
    expected_end: int | None = None,
    canaries: tuple[bytes, ...] = (),
):
    assert isinstance(prompt, dict), prompt
    assert_recursive_camel_case(prompt, "$.userPrompt")
    if canaries:
        check_no_leak(json.dumps(prompt, ensure_ascii=False).encode("utf-8"), "userPrompt", canaries)
    assert prompt["askUser"] is True, prompt
    assert prompt["actionRequired"] == "ask_user", prompt
    assert isinstance(prompt["question"], str) and prompt["question"].strip(), prompt
    assert isinstance(prompt["agentInstruction"], str) and prompt["agentInstruction"].strip(), prompt
    assert prompt["recommendedPreset"] == "standard", prompt
    assert prompt["defaultSelection"] == "standard", prompt

    opts = prompt["options"]
    assert isinstance(opts, list) and len(opts) == 5, opts
    assert [o["id"] for o in opts] == OPTION_ORDER, opts
    for o in opts:
        assert isinstance(o["label"], str) and o["label"].strip(), o
        assert isinstance(o["summary"], str) and o["summary"].strip(), o
        assert o["recommended"] is (o["id"] == "standard"), o
        if o["id"] == "skip":
            assert "qualityPreset" not in o, o
        else:
            assert o["qualityPreset"] == o["id"], o

    if expected_duration is not None:
        assert prompt["sceneDurationFrames"] == expected_duration, (prompt, expected_duration)
        assert prompt["startFrame"] == (0 if expected_start is None else expected_start), prompt
        assert prompt["endFrame"] == (expected_duration if expected_end is None else expected_end), prompt
    else:
        assert "sceneDurationFrames" not in prompt, prompt
        assert "startFrame" not in prompt and "endFrame" not in prompt, prompt


def assert_catalog(
    cat: dict,
    expected_duration: int | None = None,
    expected_start: int | None = None,
    expected_end: int | None = None,
    canaries: tuple[bytes, ...] = (),
):
    assert_recursive_camel_case(cat, "$.catalog")
    if canaries:
        check_no_leak(json.dumps(cat, ensure_ascii=False).encode("utf-8"), "catalog", canaries)
    assert cat["actionRequired"] == "ask_user", cat
    assert cat["defaultPreset"] == "standard", cat
    assert cat["presetCount"] == 4, cat
    if expected_duration is not None:
        eff_start = 0 if expected_start is None else expected_start
        eff_end = expected_duration if expected_end is None else expected_end
        assert cat["sceneDurationFrames"] == expected_duration, cat
        assert cat["startFrame"] == eff_start and cat["endFrame"] == eff_end, cat
        assert_presets_list(cat["presets"], eff_start, eff_end)
        assert_user_prompt(cat["userPrompt"], expected_duration, eff_start, eff_end, canaries=canaries)
    else:
        assert "sceneDurationFrames" not in cat and "startFrame" not in cat and "endFrame" not in cat, cat
        assert_presets_list(cat["presets"])
        assert_user_prompt(cat["userPrompt"], canaries=canaries)


# =====================================================================
# Pure-stdlib Synthetic PNG & PMX 2.0 Builders
# =====================================================================

def make_png_rgba(width: int, height: int, rgba: tuple[int, int, int, int]) -> bytes:
    def chunk(tag: bytes, payload: bytes) -> bytes:
        return struct.pack(">I", len(payload)) + tag + payload + struct.pack(">I", zlib.crc32(tag + payload) & 0xFFFFFFFF)

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    row = b"\x00" + bytes(rgba) * width
    idat = zlib.compress(row * height, level=6)
    return PNG_SIG + chunk(b"IHDR", ihdr) + chunk(b"IDAT", idat) + chunk(b"IEND", b"")


def box_geometry_uv(
    xmin: float, xmax: float, ymin: float, ymax: float, zmin: float, zmax: float, bone_idx: int = 0
):
    verts = [
        (xmin, ymin, zmin, 0.0, 0.0, -1.0, 0.0, 1.0, bone_idx),
        (xmax, ymin, zmin, 0.0, 0.0, -1.0, 1.0, 1.0, bone_idx),
        (xmax, ymin, zmax, 0.0, 0.0,  1.0, 1.0, 0.0, bone_idx),
        (xmin, ymin, zmax, 0.0, 0.0,  1.0, 0.0, 0.0, bone_idx),
        (xmin, ymax, zmin, 0.0, 1.0, -1.0, 0.0, 0.0, bone_idx),
        (xmax, ymax, zmin, 0.0, 1.0, -1.0, 1.0, 0.0, bone_idx),
        (xmax, ymax, zmax, 0.0, 1.0,  1.0, 1.0, 1.0, bone_idx),
        (xmin, ymax, zmax, 0.0, 1.0,  1.0, 0.0, 1.0, bone_idx),
    ]
    faces = [
        (4, 6, 5), (4, 7, 6),
        (0, 1, 2), (0, 2, 3),
        (0, 5, 1), (0, 4, 5),
        (2, 7, 3), (2, 6, 7),
        (3, 4, 0), (3, 7, 4),
        (1, 6, 2), (1, 5, 6),
    ]
    return verts, faces


def build_synthetic_hero_pmx(name: str, tex_name: str = "hero_tex.png") -> bytes:
    """Self-authored minimal humanoid PMX 2.0 with standard CP932 bones, 1 morph, 1 PNG texture,
    1 kinematic rigid body, 1 dynamic rigid body, and 1 spring joint (BepuMmd-ready)."""
    body_v, body_f = box_geometry_uv(-1.5, 1.5, 0.0, 11.5, -0.9, 0.9, bone_idx=1)
    head_base = len(body_v)
    head_v, head_f_raw = box_geometry_uv(-1.0, 1.0, 11.5, 15.5, -0.8, 0.8, bone_idx=3)
    head_f = [(a + head_base, b + head_base, c + head_base) for a, b, c in head_f_raw]
    tassel_base = head_base + len(head_v)
    tassel_v, tassel_f_raw = box_geometry_uv(-0.3, 0.3, 10.0, 11.6, 0.5, 1.0, bone_idx=5)
    tassel_f = [(a + tassel_base, b + tassel_base, c + tassel_base) for a, b, c in tassel_f_raw]

    verts = body_v + head_v + tassel_v
    faces = body_f + head_f + tassel_f

    bones = [
        ("全ての親", "mother",     (0.0,  0.0, 0.0), -1, 0, 0x1E, b""),
        ("センター", "center",     (0.0,  8.0, 0.0),  0, 0, 0x1E, b""),
        ("上半身",   "upper body", (0.0, 10.0, 0.0),  1, 0, 0x1A, b""),
        ("頭",       "head",       (0.0, 13.5, 0.0),  2, 0, 0x1A, b""),
        ("右腕",     "right arm",  (-1.2, 12.0, 0.0), 2, 0, 0x1A, b""),
        ("揺れ骨",   "tassel",     (0.0, 11.5, 0.6),  2, 1, 0x1A, b""),
    ]
    morphs = [
        ("笑い", 3, 1, [(head_base + 4, 0.0, 0.12, 0.0), (head_base + 5, 0.0, 0.12, 0.0)]),
    ]
    rigid_bodies = [
        ("TorsoKin", 2, 0, 0xFFFF, 1, (1.0, 1.8, 0.7), (0.0, 10.0, 0.0), ZERO_V,
         1.0, 0.5, 0.5, 0.0, 0.5, 0),
        ("TasselDyn", 5, 1, 0xFFFF, 0, (0.35, 0.35, 0.35), (0.0, 10.8, 0.75), ZERO_V,
         1.0, 0.5, 0.5, 0.1, 0.5, 1),
    ]
    joints = [
        ("TasselJoint", 0, 1, (0.0, 11.5, 0.6), ZERO_V,
         ZERO_V, ZERO_V, (-0.4, -0.4, -0.4), (0.4, 0.4, 0.4), (10.0, 10.0, 10.0), (5.0, 5.0, 5.0)),
    ]

    data = bytearray()
    data += struct.pack("<4sf9B", b"PMX ", 2.0, 8, 1, 0, 2, 1, 1, 1, 1, 1)
    data += text(name) + text(name) + text("") + text("")

    data += integer(len(verts))
    for vx, vy, vz, nx, ny, nz, u, v, bidx in verts:
        inv_n = (nx * nx + ny * ny + nz * nz) ** 0.5
        nx, ny, nz = (nx / inv_n, ny / inv_n, nz / inv_n) if inv_n > 1e-6 else (0.0, 0.0, -1.0)
        data += struct.pack("<8fBbf", vx, vy, vz, nx, ny, nz, u, v, 0, bidx, 1.0)

    data += integer(len(faces) * 3)
    for a, b, c in faces:
        data += struct.pack("<3H", a, b, c)

    data += integer(1) + text(tex_name)
    data += integer(1) + text("hero_mat") + text("")
    data += struct.pack(
        "<11fB5f",
        0.86, 0.72, 0.64, 1.0,
        0.2, 0.2, 0.2, 5.0,
        0.4, 0.35, 0.3,
        0x0D,
        0.0, 0.0, 0.0, 1.0, 0.0,
    )
    data += struct.pack("<bbBBB", 0, -1, 0, 1, 0) + text("") + integer(len(faces) * 3)

    data += integer(len(bones))
    for bname, bename, (bx, by, bz), parent, layer, flags, extra in bones:
        data += text(bname) + text(bename)
        data += struct.pack("<3fbiH3f", bx, by, bz, parent, layer, flags, 0.0, -0.5, 0.0) + extra

    data += integer(len(morphs))
    for mname, panel, mtype, offsets in morphs:
        data += text(mname) + text("") + struct.pack("<BBi", panel, mtype, len(offsets))
        for vidx, dx, dy, dz in offsets:
            data += struct.pack("<H3f", vidx, dx, dy, dz)

    data += integer(0)  # display frames

    data += integer(len(rigid_bodies))
    for rb_name, bidx, grp, mask, shape, size, pos, rot, mass, ld, ad, rep, fric, op in rigid_bodies:
        data += text(rb_name) + text("")
        data += struct.pack("<bBHB3f3f3f5fB", bidx, grp, mask, shape, *size, *pos, *rot, mass, ld, ad, rep, fric, op)

    data += integer(len(joints))
    for j_name, rb_a, rb_b, jpos, jrot, t_low, t_hi, r_low, r_hi, s_trans, s_rot in joints:
        data += text(j_name) + text("")
        data += struct.pack("<Bbb24f", 0, rb_a, rb_b, *jpos, *jrot, *t_low, *t_hi, *r_low, *r_hi, *s_trans, *s_rot)

    return bytes(data)


# =====================================================================
# Live JSON-RPC 2.0 Stdio MCP Client (Python stdlib only)
# =====================================================================

class DirectorClient:
    def __init__(self, proc: subprocess.Popen, canaries: tuple[bytes, ...]):
        self.proc = proc
        self.canaries = canaries
        self.serial = 0

    def send_raw(self, raw: bytes):
        self.proc.stdin.write(raw + b"\n")
        self.proc.stdin.flush()

    def receive(self):
        line = self.proc.stdout.readline()
        assert line.endswith(b"\n"), line[:200]
        check_no_leak(line, "mcp stdout", self.canaries)
        item = json.loads(line)
        assert item["jsonrpc"] == "2.0" and ("result" in item) != ("error" in item), item
        return item

    def rpc(self, method: str, params=None, error=None, notify: bool = False):
        self.serial += 1
        msg = dict(jsonrpc="2.0", method=method)
        if not notify:
            msg["id"] = self.serial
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

    def call(self, name: str, arguments=None, fail: bool = False):
        params = dict(name=name)
        if arguments is not None:
            params["arguments"] = arguments
        res = self.rpc("tools/call", params)
        assert res["isError"] is fail, (name, str(res)[:400])
        body = json.loads(res["content"][0]["text"])
        assert res["structuredContent"] == body, (name, res)
        if fail:
            assert set(body.keys()) == {"where", "message"} and body["where"] and body["message"], (name, body)
        return body


@contextmanager
def director_session(*args, prefix=(), expected_tools=None, env=None, canaries: tuple[bytes, ...] = ()):
    cmd = ["dotnet", str(dll), *map(str, prefix), "mcp", *map(str, args)]
    with subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env) as proc:
        client = DirectorClient(proc, canaries)
        try:
            init = client.rpc("initialize", dict(
                protocolVersion="2025-11-25",
                capabilities={},
                clientInfo=dict(name="m13a1-test", version="1"),
            ))
            assert init["serverInfo"] == {"name": "ydl-director", "version": "1.0.0"}, init
            client.rpc("notifications/initialized", notify=True)
            tools = {t["name"]: t for t in client.rpc("tools/list")["tools"]}
            if expected_tools is not None:
                assert set(tools.keys()) == expected_tools, (set(tools.keys()), expected_tools)
            yield client, tools
        finally:
            proc.stdin.close()
            err = proc.stderr.read()
            rem = proc.stdout.read()
            check_no_leak(err + rem, "mcp shutdown", canaries)
            rc = proc.wait()
            assert rc == 0 and err == b"" and rem == b"", (rc, err[:300], rem[:200])


# =====================================================================
# Build Self-Authored Synthetic Fixtures (Local 60f + External 45f)
# =====================================================================

CANARIES = (
    b"vault_canary_v9x3",
    b"ext_hero_k4m8",
    b"proj_canary_p2r6",
    b"hero_local_z5n1",
    b"recipe_local_t8w4",
    b"local_scene_b3j9",
    b"ext_proj_canary_e7c5",
    b"recipe_ext_h6q2",
    b"ext_scene_w9y4",
    b"ext_manifest_f1d7",
    b"HeroCanaryLocal",
    b"HeroCanaryExt",
    b"secret_unknown_canary_u4z9",
    b"secret_mcp_canary_m8p2",
    out.name.encode(),
    str(out).encode(),
    str(out).encode().replace(b"\\", b"\\\\"),
)

hero_png = make_png_rgba(4, 4, (210, 185, 165, 255))

# Local scene: duration = 60 frames
proj_dir = out / "proj_canary_p2r6"
proj_dir.mkdir()
(proj_dir / "hero_tex.png").write_bytes(hero_png)
local_pmx = proj_dir / "hero_local_z5n1.pmx"
local_pmx.write_bytes(build_synthetic_hero_pmx("HeroCanaryLocal"))
local_pmx_sha = sha256_file(local_pmx)

local_recipe = save_json(proj_dir / "recipe_local_t8w4.json", dict(
    codepage=932,
    width=1280,
    height=720,
    endFrame=60,
    seedEndFrameKeys=True,
    fps=30,
    actors=[
        dict(
            path="hero_local_z5n1.pmx",
            name="HeroCanaryLocal",
            englishName="HeroCanaryLocal",
            position=[0.0, 0.0, 0.0],
            boneKeys=[dict(bone="右腕", frame=30, rotationDeg=[0.0, 0.0, 15.0])],
        )
    ],
    camera=dict(lookAt=[0.0, 9.0, 0.0], distance=-28.0, fov=35),
))
local_pmm = proj_dir / "local_scene_b3j9.pmm"
cli("init-pmm", local_recipe, local_pmm, env=ENV_CPU_NO_FF, canaries=CANARIES)

# A name encodable only in the other code page must not silently point to a different file.
cross_name = "汉.pmx"
(proj_dir / cross_name).write_bytes(local_pmx.read_bytes())
bad_recipe = save_json(proj_dir / "cross.json", dict(codepage=932, actors=[dict(path=cross_name)]))
cli("init-pmm", bad_recipe, proj_dir / "cross.pmm", error="model path", env=ENV_CPU_NO_FF)
assert not (proj_dir / "cross.pmm").exists()

# An external selection cannot repair the path stored in a standalone PMM.
bad_dir = out / "mapped-cross"
bad_dir.mkdir()
bad_output = bad_dir / "cross.pmm"
bad_map = bad_dir / "cross-map.json"
cli("init-pmm", bad_recipe, bad_output, "--emit-pmx-map", bad_map, error="model path", env=ENV_CPU_NO_FF)
assert not bad_output.exists() and not bad_map.exists()
passed("init-pmm rejects lossy local and mapped model paths before publication")

local_scope = save_json(proj_dir / "scope.json", dict(
    actor=0,
    start=0,
    end=61,
    tracks=["m0/b0", "m0/b4", "m0/f0", "camera"],
    locks=[],
))
local_ydlp = proj_dir / "local_scene_b3j9.ydlp"
cli("import", local_pmm, 932, local_scope, local_ydlp, env=ENV_CPU_NO_FF)
local_rev = cli("info", local_ydlp, env=ENV_CPU_NO_FF)["revision"]

local_pma = proj_dir / "local_scene_b3j9.pma"
pma_export_ord = cli("export-pma", local_ydlp, local_pma, "--physics", "BepuMmd", env=ENV_CPU_NO_FF, canaries=CANARIES)
assert local_pma.is_file(), local_pma

# External --pmx-map scene: duration = 45 frames
vault_dir = out / "vault_canary_v9x3"
vault_dir.mkdir()
(vault_dir / "hero_tex.png").write_bytes(hero_png)
ext_pmx = vault_dir / "ext_hero_k4m8.pmx"
ext_pmx.write_bytes(build_synthetic_hero_pmx("HeroCanaryExt"))

ext_dir = out / "ext_proj_canary_e7c5"
ext_dir.mkdir()
ext_recipe = save_json(ext_dir / "recipe_ext_h6q2.json", dict(
    codepage=932,
    width=1280,
    height=720,
    endFrame=45,
    seedEndFrameKeys=True,
    fps=30,
    actors=[dict(path=str(ext_pmx), name="HeroCanaryExt", englishName="HeroCanaryExt")],
    camera=dict(lookAt=[0.0, 9.0, 0.0], distance=-28.0, fov=35),
))
ext_pmm = ext_dir / "ext_scene_w9y4.pmm"
ext_map = ext_dir / "ext_manifest_f1d7.json"
cli("init-pmm", ext_recipe, ext_pmm, "--emit-pmx-map", ext_map, env=ENV_CPU_NO_FF, canaries=CANARIES)

ext_scope = save_json(ext_dir / "scope.json", dict(
    actor=0,
    start=0,
    end=46,
    tracks=["m0/b0", "m0/b4", "m0/f0", "camera"],
    locks=[],
))
ext_ydlp = ext_dir / "ext_scene_w9y4.ydlp"
cli("--pmx-map", ext_map, "import", ext_pmm, 932, ext_scope, ext_ydlp, env=ENV_CPU_NO_FF)


# =====================================================================
# SUITE 1: `video-presets` CLI (static, .pmm, .ydlp, --pmx-map, .pma, --report-v1, negatives)
# =====================================================================

vp_static = cli("video-presets", env=ENV_CPU_NO_FF, canaries=CANARIES)
assert_catalog(vp_static, expected_duration=None, canaries=CANARIES)
vp_static_rep = report_cli("video-presets", env=ENV_CPU_NO_FF, command="video-presets", canaries=CANARIES)
assert vp_static_rep == vp_static, (vp_static_rep, vp_static)
assert_recursive_camel_case(vp_static_rep)

vp_pmm = cli("video-presets", local_pmm, 932, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert_catalog(vp_pmm, expected_duration=60, expected_start=0, expected_end=60, canaries=CANARIES)
vp_pmm_rep = report_cli("video-presets", local_pmm, 932, env=ENV_CPU_NO_FF, command="video-presets", canaries=CANARIES)
assert vp_pmm_rep == vp_pmm
assert_recursive_camel_case(vp_pmm_rep)

vp_ydlp = cli("video-presets", local_ydlp, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert vp_ydlp == vp_pmm
vp_ydlp_rep = report_cli("video-presets", local_ydlp, env=ENV_CPU_NO_FF, command="video-presets", canaries=CANARIES)
assert vp_ydlp_rep == vp_ydlp
assert_recursive_camel_case(vp_ydlp_rep)

vp_ext = cli("--pmx-map", ext_map, "video-presets", ext_ydlp, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert_catalog(vp_ext, expected_duration=45, expected_start=0, expected_end=45, canaries=CANARIES)
vp_ext_rep = report_cli(
    "--pmx-map", ext_map, "video-presets", ext_ydlp,
    env=ENV_CPU_NO_FF, command="video-presets", canaries=CANARIES,
)
assert vp_ext_rep == vp_ext
assert_recursive_camel_case(vp_ext_rep)

# A regular file in place of TEMP makes attempts to unpack the PMA fail.
no_temp = dict(ENV_CPU_NO_FF, TEMP=str(local_pma.resolve()), TMP=str(local_pma.resolve()))
vp_pma = cli("video-presets", local_pma, env=no_temp, canaries=CANARIES)
assert_catalog(vp_pma, expected_duration=60, expected_start=0, expected_end=60, canaries=CANARIES)
vp_pma_rep = report_cli("video-presets", local_pma, env=ENV_CPU_NO_FF, command="video-presets", canaries=CANARIES)
assert vp_pma_rep == vp_pma
assert_recursive_camel_case(vp_pma_rep)

# Negative checks for video-presets
cli("--pmx-map", ext_map, "video-presets", env=ENV_CPU_NO_FF, error="", canaries=CANARIES)
report_cli(
    "--pmx-map", ext_map, "video-presets",
    env=ENV_CPU_NO_FF, command="video-presets", fail="arguments", code="invalidArguments", canaries=CANARIES,
)
cli("--pmx-map", ext_map, "video-presets", local_pma, env=ENV_CPU_NO_FF, error="", canaries=CANARIES)
report_cli(
    "--pmx-map", ext_map, "video-presets", local_pma,
    env=ENV_CPU_NO_FF, command="video-presets", fail="arguments", code="invalidArguments", canaries=CANARIES,
)
cli("video-presets", local_pmm, env=ENV_CPU_NO_FF, error="", canaries=CANARIES)
report_cli(
    "video-presets", local_pmm,
    env=ENV_CPU_NO_FF, command="video-presets", fail="arguments", code="invalidArguments", canaries=CANARIES,
)
cli("video-presets", local_pmm, 1252, env=ENV_CPU_NO_FF, error="932 or 936", canaries=CANARIES)
report_cli(
    "video-presets", local_pmm, 1252,
    env=ENV_CPU_NO_FF, command="video-presets", fail="arguments", code="invalidArguments", canaries=CANARIES,
)
passed("Suite 1: video-presets CLI (static, .pmm, .ydlp, --pmx-map, .pma, --report-v1 camelCase & negatives)")


# =====================================================================
# SUITE 2: `render-video` `ask` & `promptOnly` Handshake (CPU, no FFmpeg, 0 disk writes)
# =====================================================================

s2_dir = out / "s2_handshake"
s2_dir.mkdir()

req_ask = save_json(s2_dir / "req_ask.json", dict(qualityPreset="ask"))
req_ask_upper_sub = save_json(s2_dir / "req_ask_upper.json", dict(qualityPreset="ASK", startFrame=10, endFrame=35))
req_prompt_master = save_json(s2_dir / "req_prompt_master.json", dict(qualityPreset="MASTER", promptOnly=True))
req_prompt_omitted = save_json(s2_dir / "req_prompt_omitted.json", dict(promptOnly=True))

# 2A: Nonexistent destination directory must NOT be created; zero files written
missing_dir_out = out / "nonexistent_parent_m13a1" / "never_created.mp4"
assert not missing_dir_out.parent.exists()
rv_ask_missing = cli("render-video", local_ydlp, req_ask, missing_dir_out, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert not missing_dir_out.parent.exists() and not missing_dir_out.exists()
assert_recursive_camel_case(rv_ask_missing)
assert rv_ask_missing["exported"] is False and rv_ask_missing["actionRequired"] == "ask_user", rv_ask_missing
assert rv_ask_missing["requestedPreset"] == "ask", rv_ask_missing
assert (rv_ask_missing["startFrame"], rv_ask_missing["endFrame"], rv_ask_missing["sceneDurationFrames"]) == (0, 60, 60)
assert_presets_list(rv_ask_missing["presets"], 0, 60)
assert_user_prompt(rv_ask_missing["userPrompt"], 60, 0, 60, canaries=CANARIES)

# 2B: Already-existing destination file must succeed AND remain byte-identical!
existing_mp4 = s2_dir / "existing_sentinel.mp4"
existing_mp4.write_bytes(b"EXISTING_MP4_SENTINEL_UNTOUCHED")
rv_ask_existing = cli("render-video", local_ydlp, req_ask, existing_mp4, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert rv_ask_existing == rv_ask_missing
assert existing_mp4.read_bytes() == b"EXISTING_MP4_SENTINEL_UNTOUCHED"

# 2C: Case-insensitive "ASK" with explicit subrange [10, 35]
rv_ask_sub = cli("render-video", local_ydlp, req_ask_upper_sub, missing_dir_out, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert not missing_dir_out.parent.exists()
assert rv_ask_sub["exported"] is False and rv_ask_sub["requestedPreset"] == "ask", rv_ask_sub
assert (rv_ask_sub["startFrame"], rv_ask_sub["endFrame"], rv_ask_sub["sceneDurationFrames"]) == (10, 35, 60)
assert_presets_list(rv_ask_sub["presets"], 10, 35)
assert_user_prompt(rv_ask_sub["userPrompt"], 60, 10, 35, canaries=CANARIES)

# 2D: promptOnly=true + qualityPreset="MASTER" (normalized to "master")
rv_po_master = cli("render-video", local_ydlp, req_prompt_master, missing_dir_out, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert not missing_dir_out.parent.exists()
assert_recursive_camel_case(rv_po_master)
assert rv_po_master["exported"] is False and rv_po_master["actionRequired"] == "ask_user", rv_po_master
assert rv_po_master["requestedPreset"] == "master", rv_po_master
assert (rv_po_master["startFrame"], rv_po_master["endFrame"], rv_po_master["sceneDurationFrames"]) == (0, 60, 60)
assert_presets_list(rv_po_master["presets"], 0, 60)
assert_user_prompt(rv_po_master["userPrompt"], 60, 0, 60, canaries=CANARIES)

# 2E: promptOnly=true + omitted qualityPreset (requestedPreset omitted!)
rv_po_omit = cli("render-video", local_ydlp, req_prompt_omitted, missing_dir_out, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert not missing_dir_out.parent.exists()
assert_recursive_camel_case(rv_po_omit)
assert rv_po_omit["exported"] is False and rv_po_omit["actionRequired"] == "ask_user", rv_po_omit
assert "requestedPreset" not in rv_po_omit, rv_po_omit
assert (rv_po_omit["startFrame"], rv_po_omit["endFrame"], rv_po_omit["sceneDurationFrames"]) == (0, 60, 60)
assert_presets_list(rv_po_omit["presets"], 0, 60)
assert_user_prompt(rv_po_omit["userPrompt"], 60, 0, 60, canaries=CANARIES)

# 2F: Cover .pmm 932, .pma, and .ydlp --pmx-map + --report-v1 camelCase parity
rv_pmm = cli("render-video", local_pmm, 932, req_ask, missing_dir_out, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert rv_pmm == rv_ask_missing
assert not missing_dir_out.parent.exists()

rv_pma = cli("render-video", local_pma, req_prompt_master, missing_dir_out, env=no_temp, canaries=CANARIES)
assert rv_pma == rv_po_master
assert not missing_dir_out.parent.exists()

ext_never_mp4 = ext_dir / "never_created_ext.mp4"
assert not ext_never_mp4.exists()
rv_ext = cli(
    "--pmx-map", ext_map, "render-video", ext_ydlp, req_ask, ext_never_mp4,
    env=ENV_CPU_NO_FF, canaries=CANARIES,
)
assert not ext_never_mp4.exists()
assert_recursive_camel_case(rv_ext)
assert rv_ext["exported"] is False and rv_ext["requestedPreset"] == "ask", rv_ext
assert (rv_ext["startFrame"], rv_ext["endFrame"], rv_ext["sceneDurationFrames"]) == (0, 45, 45)
assert_presets_list(rv_ext["presets"], 0, 45)
assert_user_prompt(rv_ext["userPrompt"], 45, 0, 45, canaries=CANARIES)

for label, args, expected in [
    ("ask-ydlp", ("render-video", local_ydlp, req_ask, missing_dir_out), rv_ask_missing),
    ("po-master-pma", ("render-video", local_pma, req_prompt_master, missing_dir_out), rv_po_master),
    ("po-omitted-pmm", ("render-video", local_pmm, 932, req_prompt_omitted, missing_dir_out), rv_po_omit),
    ("ask-ext", ("--pmx-map", ext_map, "render-video", ext_ydlp, req_ask, ext_never_mp4), rv_ext),
]:
    rep = report_cli(*args, env=ENV_CPU_NO_FF, command="render-video", canaries=CANARIES)
    assert rep == expected, (label, rep, expected)
    assert_recursive_camel_case(rep)
assert not missing_dir_out.parent.exists() and not ext_never_mp4.exists()
passed("Suite 2: render-video ask/promptOnly handshake on CPU without FFmpeg, 0 disk writes, all inputs & --report-v1")


# =====================================================================
# SUITE 3: Preset Validation, Overrides & Zero-Leak (allowed: ...) Gates
# =====================================================================

s3_dir = out / "s3_validation"
s3_dir.mkdir()
s3_mp4 = s3_dir / "never_written.mp4"
s3_avi = s3_dir / "never_written.avi"

# 3A: Unknown qualityPreset rejected (incl. whitespace & empty string)
for idx, bad_preset in enumerate(("ultra", "", " standard ")):
    req_bad_p = save_json(s3_dir / f"bad_preset_{idx}.json", dict(
        qualityPreset=bad_preset, promptOnly=True
    ))
    cli(
        "render-video", local_ydlp, req_bad_p, s3_mp4,
        env=ENV_CPU_NO_FF, error="qualityPreset must be draft, standard, high, master or ask", canaries=CANARIES,
    )
    report_cli(
        "render-video", local_ydlp, req_bad_p, s3_mp4,
        env=ENV_CPU_NO_FF, command="render-video", fail="request", code="rejected", canaries=CANARIES,
    )
    assert not s3_mp4.exists()

# 3B: qualityPreset="ask" + promptOnly=false rejected
req_ask_false = save_json(s3_dir / "ask_prompt_false.json", dict(qualityPreset="ask", promptOnly=False))
cli(
    "render-video", local_ydlp, req_ask_false, s3_mp4,
    env=ENV_CPU_NO_FF, error="qualityPreset ask cannot be combined with promptOnly false", canaries=CANARIES,
)
report_cli(
    "render-video", local_ydlp, req_ask_false, s3_mp4,
    env=ENV_CPU_NO_FF, command="render-video", fail="request", code="rejected", canaries=CANARIES,
)
assert not s3_mp4.exists()

# 3C: master (hevc -> .mp4) rejects .avi output, while master + encoder="raw" ACCEPTS .avi under promptOnly=true
req_master_avi_bad = save_json(s3_dir / "master_avi_bad.json", dict(qualityPreset="master", promptOnly=True))
cli(
    "render-video", local_ydlp, req_master_avi_bad, s3_avi,
    env=ENV_CPU_NO_FF, error="output must be a .mp4 file for encoder hevc", canaries=CANARIES,
)
assert not s3_avi.exists()

req_master_raw_avi = save_json(s3_dir / "master_raw_avi.json", dict(
    qualityPreset="master", encoder="raw", promptOnly=True
))
rv_raw_avi = cli("render-video", local_ydlp, req_master_raw_avi, s3_avi, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert not s3_avi.exists()
assert rv_raw_avi["exported"] is False and rv_raw_avi["requestedPreset"] == "master", rv_raw_avi
assert_recursive_camel_case(rv_raw_avi)

# 3D: draft + invalid explicit width=63 (odd) rejected even under promptOnly=true
req_draft_odd = save_json(s3_dir / "draft_odd_width.json", dict(
    qualityPreset="draft", width=63, promptOnly=True
))
cli(
    "render-video", local_ydlp, req_draft_odd, s3_mp4,
    env=ENV_CPU_NO_FF, error="invalid dimensions", canaries=CANARIES,
)
assert not s3_mp4.exists()

# 3E: Zero-leak (allowed: ...) canary on RenderVideoRequest (local & --pmx-map)
req_unknown_canary = save_json(s3_dir / "unknown_canary.json", dict(
    qualityPreset="draft",
    promptOnly=True,
    secret_unknown_canary_u4z9=42,
))
err_local = cli(
    "render-video", local_ydlp, req_unknown_canary, s3_mp4,
    env=ENV_CPU_NO_FF, error="unexpected property (allowed: ", canaries=CANARIES,
)
assert_allowed_keys(err_message(err_local), ("qualityPreset", "promptOnly", "width", "height", "encoder"))

err_ext = cli(
    "--pmx-map", ext_map, "render-video", ext_ydlp, req_unknown_canary, ext_dir / "blocked_canary.mp4",
    env=ENV_CPU_NO_FF, error="unexpected property (allowed: ", canaries=CANARIES,
)
assert_allowed_keys(err_message(err_ext), ("qualityPreset", "promptOnly", "width", "height", "encoder"))
assert not s3_mp4.exists() and not (ext_dir / "blocked_canary.mp4").exists()
passed("Suite 3: preset validation, extension/raw override, odd-width rejection & zero-leak (allowed: ...) canary")


# =====================================================================
# SUITE 4: Passive `videoExportPrompt` Hooks & `export` Backward Compat
# =====================================================================

s4_dir = out / "s4_hooks"
s4_dir.mkdir()

# 4A: render-frames (CPU ordinary & --report-v1) emits videoExportPrompt
rf_req = save_json(s4_dir / "rf_req.json", dict(
    frames=[0, 30], width=320, height=240, physicsMode="off", contactSheet=True
))
rf_ord = cli("render-frames", local_ydlp, rf_req, s4_dir / "rf_ord", env=ENV_CPU_NO_FF, canaries=CANARIES)
assert "videoExportPrompt" in rf_ord, rf_ord
assert_user_prompt(rf_ord["videoExportPrompt"], 60, 0, 60, canaries=CANARIES)

rf_rep = report_cli(
    "render-frames", local_ydlp, rf_req, s4_dir / "rf_rep",
    env=ENV_CPU_NO_FF, command="render-frames", canaries=CANARIES,
)
assert "videoExportPrompt" in rf_rep, rf_rep
assert rf_rep["videoExportPrompt"] == rf_ord["videoExportPrompt"]
assert_recursive_camel_case(rf_rep)

# 4B: pipeline-preview (NO videoExportPrompt) vs pipeline-apply (HAS videoExportPrompt, ordinary & --report-v1)
pipe_req = save_json(s4_dir / "pipe_req.json", dict(
    revision=local_rev,
    modelSha256ByActor={"0": local_pmx_sha},
    steps=[
        dict(
            kind="splice",
            request=dict(
                actor=0,
                sampleBudget=20000,
                operations=[
                    dict(
                        track="m0/f0",
                        action="envelope",
                        holdUntil=2,
                        onset=5,
                        peak=10,
                        weight=0.75,
                        release=18,
                    )
                ],
            ),
        )
    ],
))
pp_ord = cli("pipeline-preview", local_ydlp, pipe_req, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert "videoExportPrompt" not in pp_ord, pp_ord
pp_rep = report_cli(
    "pipeline-preview", local_ydlp, pipe_req,
    env=ENV_CPU_NO_FF, command="pipeline-preview", canaries=CANARIES,
)
assert "videoExportPrompt" not in pp_rep, pp_rep
pipe_token = pp_ord["approvalToken"]
assert len(pipe_token) == 64 and pipe_token == pp_rep["approvalToken"]

pipe_out_ord = proj_dir / "pipelined_ord.ydlp"
pipe_out_rep = proj_dir / "pipelined_rep.ydlp"
pa_ord = cli(
    "pipeline-apply", local_ydlp, pipe_req, pipe_token, pipe_out_ord,
    env=ENV_CPU_NO_FF, canaries=CANARIES,
)
assert "videoExportPrompt" in pa_ord, pa_ord
assert_user_prompt(pa_ord["videoExportPrompt"], 60, 0, 60, canaries=CANARIES)

pa_rep = report_cli(
    "pipeline-apply", local_ydlp, pipe_req, pipe_token, pipe_out_rep,
    env=ENV_CPU_NO_FF, command="pipeline-apply", canaries=CANARIES,
)
assert "videoExportPrompt" in pa_rep, pa_rep
assert pa_rep["videoExportPrompt"] == pa_ord["videoExportPrompt"]
assert_recursive_camel_case(pa_rep)
assert pipe_out_ord.read_bytes() == pipe_out_rep.read_bytes()

# 4C: export-pma (ordinary & --report-v1) emits videoExportPrompt
assert "videoExportPrompt" in pma_export_ord, pma_export_ord
assert_user_prompt(pma_export_ord["videoExportPrompt"], 60, 0, 60, canaries=CANARIES)
assert_recursive_camel_case(pma_export_ord, allow_numeric_keys=True)

pma_rep_out = s4_dir / "report_check.pma"
pma_export_rep = report_cli(
    "export-pma", local_ydlp, pma_rep_out, "--physics", "BepuMmd",
    env=ENV_CPU_NO_FF, command="export-pma", canaries=CANARIES,
)
assert "videoExportPrompt" in pma_export_rep, pma_export_rep
assert pma_export_rep["videoExportPrompt"] == pma_export_ord["videoExportPrompt"]
assert_recursive_camel_case(pma_export_rep, allow_numeric_keys=True)

# 4D: `export` backward compatibility — untouched, matches `inspect` verbatim (ordinary & --report-v1)
exported_pmm = proj_dir / "exported_compat.pmm"
exp_ord = cli("export", local_ydlp, exported_pmm, env=ENV_CPU_NO_FF)
insp_ord = cli("inspect", exported_pmm, 932, env=ENV_CPU_NO_FF)
assert "videoExportPrompt" not in exp_ord, exp_ord
assert exp_ord == insp_ord, (exp_ord, insp_ord)

exported_pmm_rep = proj_dir / "exported_compat_rep.pmm"
exp_rep = report_cli("export", local_ydlp, exported_pmm_rep, env=ENV_CPU_NO_FF, command="export", canaries=CANARIES)
insp_rep = report_cli("inspect", exported_pmm_rep, 932, env=ENV_CPU_NO_FF, command="inspect", canaries=CANARIES)
assert "videoExportPrompt" not in exp_rep, exp_rep
assert exp_rep == insp_rep, (exp_rep, insp_rep)
passed("Suite 4: passive videoExportPrompt hooks (render-frames, pipeline-apply, export-pma) & untouched export==inspect")


# =====================================================================
# SUITE 5: MCP Live Stdio (`video_presets` Tier 1 & `render_frames` Tier 2)
# =====================================================================

with director_session(local_ydlp, "--director", expected_tools=TIER1_TOOLS, env=ENV_CPU_NO_FF, canaries=CANARIES) as (mc, tools):
    vp_spec = tools["video_presets"]
    assert vp_spec["annotations"]["readOnlyHint"] is True, vp_spec
    assert vp_spec["inputSchema"]["additionalProperties"] is False, vp_spec
    assert set(vp_spec["inputSchema"]["properties"].keys()) == {"startFrame", "endFrame"}, vp_spec

    mcp_vp = mc.call("video_presets", {})
    assert_catalog(mcp_vp, expected_duration=60, expected_start=0, expected_end=60, canaries=CANARIES)
    assert mcp_vp == vp_ydlp

    mcp_vp_sub = mc.call("video_presets", dict(startFrame=10, endFrame=30))
    assert_catalog(mcp_vp_sub, expected_duration=60, expected_start=10, expected_end=30, canaries=CANARIES)

    for bad_range in [
        dict(startFrame=30, endFrame=10),
        dict(startFrame=0, endFrame=61),
        dict(startFrame=-1, endFrame=10),
        dict(startFrame=0, endFrame=-1),
    ]:
        assert mc.call("video_presets", bad_range, fail=True) == dict(
            where="video_presets", message="invalid frame range"
        ), bad_range

    assert mc.call("video_presets", dict(secret_mcp_canary_m8p2="leak"), fail=True) == dict(
        where="arguments", message="invalid arguments"
    )

# External --pmx-map MCP Tier 1 video_presets
with director_session(
    ext_ydlp, "--director", prefix=("--pmx-map", ext_map),
    expected_tools=TIER1_TOOLS, env=ENV_CPU_NO_FF, canaries=CANARIES,
) as (mc, _):
    mcp_vp_ext = mc.call("video_presets", {})
    assert_catalog(mcp_vp_ext, expected_duration=45, expected_start=0, expected_end=45, canaries=CANARIES)
    assert mcp_vp_ext == vp_ext

# Tier 2 MCP render_frames emits render.videoExportPrompt with zero canary leaks
with director_session(local_ydlp, "--director", "--draft", expected_tools=TIER2_TOOLS, env=ENV_CPU_NO_FF, canaries=CANARIES) as (mc, _):
    mcp_rf = mc.call("render_frames", dict(
        outputName="m13a1_mcp_preview",
        frames=[0, 30],
        physicsMode="off",
        width=320,
        height=240,
        contactSheet=True,
    ))
    render_obj = mcp_rf["render"]
    assert "videoExportPrompt" in render_obj, render_obj
    assert_user_prompt(render_obj["videoExportPrompt"], 60, 0, 60, canaries=CANARIES)
    assert render_obj["videoExportPrompt"] == rf_ord["videoExportPrompt"]
passed("Suite 5: MCP live stdio video_presets (Tier 1 local & --pmx-map) & render_frames videoExportPrompt (Tier 2)")


# =====================================================================
# SUITE 5B: R1 Regressions (Duration Agreement, PMM 0001, Corrupt PMA Zero-Leak)
# =====================================================================

r1_dir = out / "r1_regressions"
r1_dir.mkdir()

# --- R1-a: Cross-surface duration agreement (CurrentFrame=50, LastFrame=60, keyframes=0..30) ---
(r1_dir / "hero_tex.png").write_bytes(hero_png)
r1_hero_pmx = r1_dir / "r1_hero.pmx"
r1_hero_pmx.write_bytes(build_synthetic_hero_pmx("R1DurationHero"))
r1_hero_sha = sha256_file(r1_hero_pmx)

r1_base_recipe = save_json(r1_dir / "r1_base_recipe.json", dict(
    codepage=932,
    width=1280,
    height=720,
    endFrame=30,
    seedEndFrameKeys=True,
    fps=30,
    actors=[
        dict(
            path="r1_hero.pmx",
            name="R1DurationHero",
            englishName="R1DurationHero",
            position=[0.0, 0.0, 0.0],
            boneKeys=[dict(bone="右腕", frame=15, rotationDeg=[0.0, 0.0, 12.0])],
        )
    ],
    camera=dict(lookAt=[0.0, 9.0, 0.0], distance=-28.0, fov=35),
))
r1_base_pmm = r1_dir / "r1_base.pmm"
cli("init-pmm", r1_base_recipe, r1_base_pmm, env=ENV_CPU_NO_FF)

# Patch CurrentFrame=50 and model[0].LastFrame=60 while actual keyframes stay strictly in 0..30.
r1_base_insp = cli("inspect", r1_base_pmm, 932, env=ENV_CPU_NO_FF)
r1_markers = {m["track"]: m["offset"] for m in r1_base_insp["timing"]["markers"]}
assert "cursor" in r1_markers and "m0/last" in r1_markers, r1_markers
r1_raw = bytearray(r1_base_pmm.read_bytes())
struct.pack_into("<i", r1_raw, r1_markers["cursor"], 50)
struct.pack_into("<i", r1_raw, r1_markers["m0/last"], 60)
r1_pmm = r1_dir / "r1_drift.pmm"
r1_pmm.write_bytes(r1_raw)

r1_drift_insp = cli("inspect", r1_pmm, 932, env=ENV_CPU_NO_FF)
r1_drift_frames = {m["track"]: m["frame"] for m in r1_drift_insp["timing"]["markers"]}
assert r1_drift_frames["cursor"] == 50 and r1_drift_frames["m0/last"] == 60, r1_drift_frames
r1_max_kf = max(k["frame"] for t in r1_drift_insp["timing"]["tracks"] for k in t["keys"])
assert r1_max_kf == 30, r1_max_kf

r1_scope = save_json(r1_dir / "r1_scope.json", dict(
    actor=0,
    start=0,
    end=31,
    tracks=["m0/b0", "m0/b4", "m0/f0", "camera"],
    locks=[],
))
r1_ydlp = r1_dir / "r1_drift.ydlp"
cli("import", r1_pmm, 932, r1_scope, r1_ydlp, env=ENV_CPU_NO_FF)
r1_rev = cli("info", r1_ydlp, env=ENV_CPU_NO_FF)["revision"]

r1_pma = r1_dir / "r1_drift.pma"
r1_pmm_pma_exp = cli("export-pma", r1_pmm, 932, r1_pma, "--physics", "BepuMmd", env=ENV_CPU_NO_FF, canaries=CANARIES)
assert_user_prompt(r1_pmm_pma_exp["videoExportPrompt"], 30, 0, 30, canaries=CANARIES)

# 1) .pmm surfaces: video-presets, export-pma (above), render-frames, render-video promptOnly
r1_vp_pmm = cli("video-presets", r1_pmm, 932, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert_catalog(r1_vp_pmm, expected_duration=30, expected_start=0, expected_end=30, canaries=CANARIES)

r1_rf_req = save_json(r1_dir / "r1_rf_req.json", dict(frames=[0, 30], width=320, height=240, physicsMode="off"))
r1_rf_pmm = cli("render-frames", r1_pmm, 932, r1_rf_req, r1_dir / "r1_rf_out", env=ENV_CPU_NO_FF, canaries=CANARIES)
assert_user_prompt(r1_rf_pmm["videoExportPrompt"], 30, 0, 30, canaries=CANARIES)

r1_po_req = save_json(r1_dir / "r1_po_req.json", dict(promptOnly=True))
r1_po_oob_req = save_json(r1_dir / "r1_po_oob_req.json", dict(promptOnly=True, endFrame=50))
r1_never_mp4 = r1_dir / "never_written_r1.mp4"

r1_rv_pmm = cli("render-video", r1_pmm, 932, r1_po_req, r1_never_mp4, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert not r1_never_mp4.exists()
assert (r1_rv_pmm["startFrame"], r1_rv_pmm["endFrame"], r1_rv_pmm["sceneDurationFrames"]) == (0, 30, 30)
assert_user_prompt(r1_rv_pmm["userPrompt"], 30, 0, 30, canaries=CANARIES)
cli(
    "render-video", r1_pmm, 932, r1_po_oob_req, r1_never_mp4,
    env=ENV_CPU_NO_FF, error="frame range exceeds scene duration", canaries=CANARIES,
)
assert not r1_never_mp4.exists()

# 2) .ydlp surfaces: video-presets, pipeline-apply, MCP video_presets, render-video promptOnly OOB
r1_vp_ydlp = cli("video-presets", r1_ydlp, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert r1_vp_ydlp == r1_vp_pmm

r1_pipe_req = save_json(r1_dir / "r1_pipe_req.json", dict(
    revision=r1_rev,
    modelSha256ByActor={"0": r1_hero_sha},
    steps=[
        dict(
            kind="splice",
            request=dict(
                actor=0,
                sampleBudget=20000,
                operations=[
                    dict(
                        track="m0/f0",
                        action="envelope",
                        holdUntil=2,
                        onset=5,
                        peak=10,
                        weight=0.75,
                        release=18,
                    )
                ],
            ),
        )
    ],
))
r1_pp = cli("pipeline-preview", r1_ydlp, r1_pipe_req, env=ENV_CPU_NO_FF, canaries=CANARIES)
r1_pa = cli(
    "pipeline-apply", r1_ydlp, r1_pipe_req, r1_pp["approvalToken"], r1_dir / "r1_pipelined.ydlp",
    env=ENV_CPU_NO_FF, canaries=CANARIES,
)
assert_user_prompt(r1_pa["videoExportPrompt"], 30, 0, 30, canaries=CANARIES)

cli(
    "render-video", r1_ydlp, r1_po_oob_req, r1_never_mp4,
    env=ENV_CPU_NO_FF, error="frame range exceeds scene duration", canaries=CANARIES,
)
assert not r1_never_mp4.exists()

with director_session(r1_ydlp, "--director", expected_tools=TIER1_TOOLS, env=ENV_CPU_NO_FF, canaries=CANARIES) as (mc, _):
    r1_mcp_vp = mc.call("video_presets", {})
    assert_catalog(r1_mcp_vp, expected_duration=30, expected_start=0, expected_end=30, canaries=CANARIES)
    assert r1_mcp_vp == r1_vp_pmm
    assert mc.call("video_presets", dict(startFrame=0, endFrame=50), fail=True) == dict(
        where="video_presets", message="invalid frame range"
    )

# 3) .pma surfaces: video-presets, render-video promptOnly, render-video promptOnly OOB
r1_vp_pma = cli("video-presets", r1_pma, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert r1_vp_pma == r1_vp_pmm

r1_rv_pma = cli("render-video", r1_pma, r1_po_req, r1_never_mp4, env=ENV_CPU_NO_FF, canaries=CANARIES)
assert not r1_never_mp4.exists()
assert r1_rv_pma == r1_rv_pmm
cli(
    "render-video", r1_pma, r1_po_oob_req, r1_never_mp4,
    env=ENV_CPU_NO_FF, error="frame range exceeds scene duration", canaries=CANARIES,
)
assert not r1_never_mp4.exists()
passed("Suite 5B-a: cross-surface duration agreement (CurrentFrame=50, LastFrame=60, keyframes=0..30 -> 30 everywhere)")

# --- R1-b: PMM 0001 header check ---
v1_pmm = r1_dir / "v1.pmm"
v1_pmm.write_bytes(b"Polygon Movie maker 0001".ljust(30, b"\0") + bytes(32))
cli(
    "video-presets", v1_pmm, 932,
    env=ENV_CPU_NO_FF, error="requires PMM 0002, v1 needs external track metadata", canaries=CANARIES,
)
report_cli(
    "video-presets", v1_pmm, 932,
    env=ENV_CPU_NO_FF, command="video-presets", fail="open", code="rejected", canaries=CANARIES,
)
cli(
    "render-video", v1_pmm, 932, r1_po_req, r1_never_mp4,
    env=ENV_CPU_NO_FF, error="requires PMM 0002, v1 needs external track metadata", canaries=CANARIES,
)
assert not r1_never_mp4.exists()
passed("Suite 5B-b: PMM 0001 header check rejects with exact v1 message")

# --- R1-c: Corrupt .pma ZIP with conflicting entry path containing canary string (zero leak) ---
corrupt_pma = r1_dir / "corrupt_conflict.pma"
with zipfile.ZipFile(corrupt_pma, "w", compression=zipfile.ZIP_STORED) as zf:
    zf.writestr("blobs/CANARY_PMA_PATH_888", b"payload-a")
    zf.writestr("blobs\\CANARY_PMA_PATH_888", b"payload-b")
    zf.writestr("blobs/canary_pma_path_888", b"payload-c")

pma_canaries = CANARIES + (b"CANARY_PMA_PATH_888", b"canary_pma_path_888")
cli(
    "video-presets", corrupt_pma,
    env=ENV_CPU_NO_FF, error="invalid or corrupt PMA project", canaries=pma_canaries,
)
report_cli(
    "video-presets", corrupt_pma,
    env=ENV_CPU_NO_FF, command="video-presets", fail="open", code="rejected", canaries=pma_canaries,
)
cli(
    "render-video", corrupt_pma, r1_po_req, r1_never_mp4,
    env=ENV_CPU_NO_FF, error="invalid or corrupt PMA project", canaries=pma_canaries,
)
report_cli(
    "render-video", corrupt_pma, r1_po_req, r1_never_mp4,
    env=ENV_CPU_NO_FF, command="render-video", fail="open", code="rejected", canaries=pma_canaries,
)
assert not r1_never_mp4.exists()
passed("Suite 5B-c: corrupt .pma ZIP conflicting entry rejects with 'invalid or corrupt PMA project' and zero CANARY_PMA_PATH_888 leak")


# =====================================================================
# SUITE 6: Optional Serial Hardware GPU + FFmpeg `qualityPreset: "draft"` + Override
# =====================================================================

renderer_mode = os.environ.get("YDL_RENDERER", "").strip().lower()
ffmpeg_env = os.environ.get("YDL_FFMPEG", "").strip()
ffprobe_env = os.environ.get("YDL_FFPROBE", "").strip()
have_ff = bool(ffmpeg_env and ffprobe_env and Path(ffmpeg_env).is_file() and Path(ffprobe_env).is_file())

if renderer_mode != "cpu" and have_ff:
    s6_dir = out / "s6_hw_video"
    s6_dir.mkdir()
    hw_out_mp4 = s6_dir / "draft_override_640x360.mp4"
    hw_req = save_json(s6_dir / "hw_draft_override.json", dict(
        qualityPreset="draft",
        width=640,
        height=360,
        startFrame=0,
        endFrame=5,
        physicsMode="bepu",
    ))
    rv_hw = cli("render-video", local_pma, hw_req, hw_out_mp4, canaries=CANARIES)
    assert_recursive_camel_case(rv_hw)
    assert rv_hw["backend"] == "d3d12" and rv_hw["modernV2"] is True, rv_hw
    assert rv_hw["physicsBackend"] == "BepuMmd", rv_hw
    assert rv_hw["qualityPreset"] == "draft", rv_hw
    assert rv_hw["presetOverrides"] == ["width", "height"], rv_hw
    assert rv_hw["width"] == 640 and rv_hw["height"] == 360, rv_hw
    assert rv_hw["fps"] == 30 and rv_hw["encoder"] == "h264", rv_hw
    assert rv_hw["quality"] == 24 and rv_hw["speed"] == "fast", rv_hw
    assert rv_hw["antialiasing"] == "fxaa" and rv_hw["shadowResolution"] == 1024, rv_hw
    assert rv_hw["completedFrames"] == 6, rv_hw
    val = rv_hw["validation"]
    assert val["decoded"] is True and val["codec"] == "h264", val
    assert val["width"] == 640 and val["height"] == 360 and val["frames"] == 6, val
    assert hw_out_mp4.is_file() and rv_hw["sha256"] == sha256_file(hw_out_mp4), rv_hw
    assert rv_hw["sizeBytes"] == hw_out_mp4.stat().st_size and rv_hw["sizeBytes"] > 0, rv_hw
    passed("Suite 6: serial hardware D3D12 Modern V2 render-video qualityPreset=draft + width/height override & ffprobe decode")
else:
    reason = "YDL_RENDERER=cpu" if renderer_mode == "cpu" else "YDL_FFMPEG/YDL_FFPROBE not configured"
    skipped(f"Suite 6: hardware GPU + FFmpeg render-video draft+override ({reason})")
