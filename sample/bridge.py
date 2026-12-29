"""Real local pipes and the generated sample/feedback.py fixtures. No client SDK required."""
import json
import shutil
import subprocess
import sys
from contextlib import contextmanager
from pathlib import Path

if not __debug__:
    raise RuntimeError("assertions required")
dll,fixtures,out = sys.argv[1],Path(sys.argv[2]),Path(sys.argv[3])
out.mkdir()


def read(path):
    return json.loads(path.read_bytes())


def save(name,value):
    path = out/name
    path.write_text(json.dumps(value,indent=2),encoding="utf-8")
    return path


def cli(*args):
    p = subprocess.run(["dotnet",dll,*map(str,args)],capture_output=True)
    assert p.returncode==0,(args,p.stderr[:400])
    if p.stdout:
        result = json.loads(p.stdout)
        return result["data"] if args[0]=="feedback" else result


def passed(label):
    print("PASS",label,flush=True)


def send(raw):
    proc.stdin.write(raw+b"\n")
    proc.stdin.flush()


def receive():
    line = proc.stdout.readline()
    assert line.endswith(b"\n"),line[:100]
    assert all(secret not in line for secret in [b"scene.pmm",b"actor.pmx",b"original.ydlp",b"marker.x",
        b"policy.json",b"reviewed.ydlp",str(out.resolve()).encode().replace(b"\\",b"\\\\")])
    item = json.loads(line)
    assert item["jsonrpc"]=="2.0" and ("result" in item)!=("error" in item)
    return item


serial = 0


def rpc(method,params=None,error=None,notify=False):
    global serial
    serial+=1
    message = dict(jsonrpc="2.0",method=method)
    if not notify:
        message["id"]=serial if serial%2 else str(serial)
    if params is not None:
        message["params"]=params
    send(json.dumps(message).encode())
    if not notify:
        result = receive()
        assert result["id"]==message["id"]
        if error:
            assert result["error"]["code"]==error,result
        else:
            return result["result"]


def tool(name,arguments=None,fail=False,disabled=False,legacy=False):
    p = dict(name=name)
    if arguments is not None:
        p["arguments"]=arguments
    result = rpc("tools/call",p,error=-32602 if disabled else None)
    if disabled:
        return
    assert result["isError"]==fail,str(result)[:300]
    body = json.loads(result["content"][0]["text"])
    if not legacy:
        assert body==result["structuredContent"]
    if fail:
        assert set(body)=={"message","where"} and body["where"]
    return body


@contextmanager
def session(*args,version="2025-11-25"):
    global proc
    with subprocess.Popen(["dotnet",dll,"mcp",*map(str,args)],stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE,stderr=subprocess.PIPE) as proc:
        try:
            rpc("tools/list",error=-32002)
            assert rpc("ping")=={}
            init = dict(protocolVersion=version,capabilities={},clientInfo=dict(name="sample",version="1"))
            result = rpc("initialize",init)
            assert result["protocolVersion"]==("2025-11-25" if version=="unknown" else version)
            assert result["capabilities"]=={"tools":{"listChanged":False}}
            rpc("initialize",init,error=-32600)
            rpc("tools/list",error=-32002)
            rpc("notifications/initialized",notify=True)
            tools = rpc("tools/list")["tools"]
            for spec in tools:
                schema = spec["inputSchema"]
                assert schema["type"]=="object" and schema["additionalProperties"] is False,schema
                assert spec["annotations"]["readOnlyHint"]==(spec["name"]!="confirm")
            yield {t["name"]:t for t in tools}
        finally:
            proc.stdin.close()
            err = proc.stderr.read()
            assert proc.wait()==0 and err==b"" and proc.stdout.read()==b"",err[:200]


source = fixtures/"normal"
for name in ("scene.pmm","actor.pmx","white.bmp","marker.x","scope.json","policy.json","repair.json"):
    shutil.copyfile(source/name,out/name)
book = out/"original.ydlp"
rules = out/"policy.json"
patch = read(out/"repair.json")
dest = out/"reviewed.ydlp"
cli("import",out/"scene.pmm",932,out/"scope.json",book)
original = book.read_bytes()
assert original==(source/"original.ydlp").read_bytes()
short = read(source/"short.json")
query = dict(range=short,detail=True)

with session(book) as tools:
    assert set(tools)=={"summary","query-range"}
    for name in ("audit","preview","confirm","export","run","read_file"):
        tool(name,disabled=True)
    rpc("resources/read",error=-32601)
    rpc("tools/call",dict(name="summary",output="private"),error=-32602)
    rpc("tools/call",dict(name="summary",arguments=[]),error=-32602)
    for args in [dict(detail=1),dict(project="private"),dict(approve=True)]:
        tool("summary",args,fail=True)
    passed("initialize, ping, discovery and fail-closed read-only surface")
    for raw,code in [(b"{",-32700),(b"[]",-32600),(b'{"id":0,"id":2}',-32700),(b"x"*1048577,-32600)]:
        send(raw)
        bad = receive()
        assert bad["id"] is None and bad["error"]["code"]==code,bad
    assert rpc("ping")=={}
    passed("malformed, duplicate and oversized lines recover on the next message")
    summary = tool("summary")
    assert summary==cli("feedback","summary",book,"--scoped")
    assert tool("query-range",query)==cli("feedback","query-range",book,source/"short.json","--scoped","--detail")
    for change in [dict(start=-1),dict(end=77),dict(actor=19),dict(track="m7/b4"),dict(track="m19/b1"),
                   dict(modelSha256="other"),dict(revision="other")]:
        assert tool("query-range",dict(range=dict(short,**change)),fail=True)["where"]=="range"
    passed("same scoped CLI values, detail and actor, track, frame and revision boundaries")


for version in ("2024-11-05","2025-03-26","2025-06-18","unknown"):
    with session(book,version=version):
        assert tool("summary",legacy=version in ("2024-11-05","2025-03-26"))==summary
passed("supported protocols, fallback negotiation, text compatibility and EOF exit")

selection = dict(read(out/"scope.json"),start=30,end=41,tracks=["m7/b1","camera"],
    locks=[dict(track="m19/b1",start=0,end=76),dict(track="m7/b1",start=27,end=31)])
narrow = out/"narrow.ydlp"
cli("import",out/"scene.pmm",932,save("narrow.json",selection),narrow)
with session(narrow) as tools:
    data = tool("summary",dict(detail=True))
    assert data==cli("feedback","summary",narrow,"--scoped","--detail")
    assert data["locks"]==[dict(track="m7/b1",start=30,end=31)] and not data["cuts"]
    assert [i["count"] for i in data["tracks"]]==[3,0] and data["tracks"][1]["first"] is None
    request = dict(short,revision=data["revision"],start=30,end=41)
    result = tool("query-range",dict(range=request,detail=True))
    assert result==cli("feedback","query-range",narrow,save("narrow-range.json",request),"--scoped","--detail")
    assert result["leftNeighbor"] is None and result["rightNeighbor"] is None
    assert result["observation"]["locks"]==data["locks"] and "m19/" not in json.dumps(result)
    full = cli("feedback","query-range",narrow,out/"narrow-range.json","--detail")
    assert full["leftNeighbor"]["frame"]==25 and full["rightNeighbor"]["frame"]==45
    assert full["observation"]["locks"]==selection["locks"]
    passed("narrow selection with empty camera keys, no outside key values or unrelated locks, unchanged CLI default")

with session(book,rules) as tools:
    assert set(tools)=={"summary","query-range","audit"}
    tool("preview",dict(patch=patch),disabled=True)
    tool("confirm",disabled=True)
    audit = tool("audit")
    assert audit==cli("feedback","audit",book,rules)==read(source/"audit.json")
    assert audit["audit"]==patch["audit"]
    tool("audit",dict(policy={}),fail=True)
    passed("fixed read policy, CLI-equivalent audit and no caller overrides")

with session(fixtures/"lock"/"original.ydlp",fixtures/"lock"/"policy.json","--draft"):
    assert tool("audit",fail=True)["message"]=="manual lock"
    assert tool("preview",dict(patch=patch),fail=True)["message"]=="manual lock"
    passed("manual lock remains active during full audit and draft")

with session(book,rules,"--draft") as tools:
    assert set(tools)=={"summary","query-range","audit","preview"}
    save("tools.json",tools)
    draft = tool("preview",dict(patch=patch))
    assert draft==cli("feedback","preview",book,rules,out/"repair.json")
    save("draft.json",draft)
    assert not draft["confirmed"] and not draft["images"]
    token = draft["token"]
    approval = dict(patch=patch,token=token)
    tool("confirm",approval,disabled=True)
    tool("preview",dict(patch=patch,output=str(dest)),fail=True)
    tool("preview",dict(patch=patch,token=token),fail=True)
    tool("preview",dict(patch=dict(patch,audit="other")),fail=True)
    tool("preview",dict(patch=dict(patch,rounds=patch["rounds"]*2)),fail=True)
    assert not dest.exists() and book.read_bytes()==original
    passed("in-memory CLI-equivalent draft, stale audit, edit limits, preview token grants no authority")

def grant(target=dest,stamp=token):
    return session(book,rules,"--approve",stamp,target)


with grant(stamp="0"*64):
    assert tool("confirm",approval,fail=True)["where"]=="approval"
    assert not dest.exists()
    passed("creator launch token must match the recomputed candidate")

with grant() as tools:
    assert set(tools)=={"summary","query-range","audit","preview","confirm"}
    save("approved-tools.json",tools)
    rpc("tools/call",dict(name="confirm",arguments=approval),notify=True)
    assert rpc("ping")=={} and not dest.exists()
    malformed = dict(jsonrpc="2.0",id="\ud800",method="tools/call",params=dict(name="confirm",arguments=approval))
    send(json.dumps(malformed).encode())
    assert receive()["error"]["code"]==-32600 and not dest.exists()
    send(json.dumps(dict(malformed,id=3,extra=True)).encode())
    assert receive()["error"]["code"]==-32600 and not dest.exists()
    send(json.dumps(dict(malformed,id="bad-id")).encode().replace(b"bad-id",b"\xff"))
    assert receive()["error"]["code"]==-32700 and not dest.exists()
    passed("invalid request envelope, unpaired surrogate and invalid UTF-8 cannot publish")

    # The authored angle fits, but float32 quaternion round-trip exceeds the native budget.
    key = next(t for t in audit["targets"] if t["frame"]==40)
    edge = key["value"]+audit["policy"]["maxDeltaDegrees"]-1e-9
    native = dict(patch,rounds=[[dict(patch["rounds"][0][1],values=[edge])]])
    repeated = patch["rounds"][0][0]
    refused = [
        (read(source/"low-gain.json"),"insufficient improvement","patch.rounds[0]"),
        (read(source/"wrong-track.json"),"unapproved track or channel","patch.rounds[0][0]"),
        (read(source/"out-of-plan.json"),"unapproved target","patch.rounds[0][0]"),
        (read(source/"delta.json"),"angle budget","patch.rounds[0][0]"),
        (native,"native angle budget","patch.rounds[0]"),
        (dict(patch,rounds=[[]]),"empty round","patch.rounds[0]"),
        (dict(patch,rounds=[[repeated,repeated]]),"duplicate edit","patch.rounds[0]"),
        (read(source/"stagnant.json"),"no local improvement","patch.rounds[1]"),
    ]
    for candidate,reason,where in refused:
        for method,args in [("preview",dict(patch=candidate)),("confirm",dict(approval,patch=candidate))]:
            error = tool(method,args,fail=True)
            assert error==dict(message=reason,where=where),(reason,error)
            assert not dest.exists() and book.read_bytes()==original
    passed("precise patch rejection reasons for preview and confirmation, no evidence or file disclosure")

    tool("confirm",dict(approval,path="elsewhere"),fail=True)
    tool("confirm",dict(approval,token="old"),fail=True)
    tool("confirm",dict(approval,patch=read(source/"first.json")),fail=True)
    assert not dest.exists()
    passed("notification, additional keys, wrong request token and alternate round cannot write")
    policy = rules.read_bytes()
    rules.write_bytes(json.dumps(dict(read(rules),margin=0)).encode())
    assert tool("confirm",approval,fail=True)["where"]=="policy"
    rules.write_bytes(policy)
    book.write_bytes(narrow.read_bytes())
    assert tool("confirm",approval,fail=True)["where"]=="project"
    book.write_bytes(original)
    asset = out/"white.bmp"
    bitmap = asset.read_bytes()
    asset.write_bytes(bitmap+b"x")
    assert tool("confirm",approval,fail=True)["where"]=="project"
    asset.write_bytes(bitmap)
    private = out/"private-asset.bmp"
    asset.rename(private)
    try:
        assert tool("confirm",approval,fail=True)==dict(where="project",message="request rejected")
    finally:
        private.rename(asset)
    assert not dest.exists()
    passed("reopen and recheck policy, project and dependencies before confirmation")
    confirmed = tool("confirm",approval)
    assert confirmed==dict(draft,confirmed=True)
    assert dest.read_bytes()==(source/"confirmed.ydlp").read_bytes() and book.read_bytes()==original
    assert tool("confirm",approval,fail=True)["where"]=="approval"
    passed("authorized new output is byte-identical to CLI, original intact, single use")

with grant():
    assert tool("confirm",approval,fail=True)["where"]=="destination"
    assert dest.read_bytes()==(source/"confirmed.ydlp").read_bytes()
    passed("fresh process cannot overwrite existing destination")

lower = token.lower()
assert lower!=token
for name,launch,request_token in [("lower-launch",lower,token),("lower-request",token,lower)]:
    target = out/(name+".ydlp")
    with grant(target,launch):
        for bad in ["0"*64,lower+" ",lower[:-1],"g"+lower[1:]]:
            reason = "stale approval" if bad=="0"*64 else "invalid approval"
            assert tool("confirm",dict(approval,token=bad),fail=True)==dict(where="approval",message=reason)
            assert not target.exists()
        assert tool("confirm",dict(approval,token=request_token))==confirmed
        assert target.read_bytes()==dest.read_bytes() and book.read_bytes()==original
    passed(name+" accepts equivalent hex and rejects changed or malformed approval")

with session(dest) as tools:
    revision = tool("summary")["revision"]
    assert revision==draft["report"]["nextRevision"]
    tool("query-range",query,fail=True)
    current = tool("query-range",dict(range=dict(short,revision=revision),detail=True))
    assert [k["frame"] for k in current["keys"]]==[30,35,40]
cli("export",dest,out/"changed.pmm")
assert (out/"changed.pmm").read_bytes()==(source/"confirmed.pmm").read_bytes()
cli("undo",dest,revision,out/"undone.ydlp")
assert (out/"undone.ydlp").read_bytes()==original
passed("reopen, reject old revision, export native PMM and exact one-step undo")

for args in [(book,"--draft"),(book,rules,"--approve","g"+lower[1:],out/"bad.ydlp"),
             (book,rules,"--approve",token,out.parent/"wrong.ydlp"),
             (book,rules,"--approve",token,out/"wrong.pmm"),(out/"private.ydlp",)]:
    p = subprocess.run(["dotnet",dll,"mcp",*map(str,args)],input=b"",capture_output=True)
    assert p.returncode==2 and not p.stdout and p.stderr.startswith(b"YDL MCP unavailable.")
    assert b"private" not in p.stderr and b"wrong." not in p.stderr
passed("invalid launches exit on stderr with no local path disclosure")
