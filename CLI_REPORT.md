# 普通 CLI 的结构化结果

把 `--report-v1` 放在第一个参数，早于任何 `--pmx` 或 `--pmx-map` 选择。其余参数、选区、审批和写出规则沿用原命令。省略选项时仍使用原协议，包括 `Ydl show` 的原始字节、撤销成功时的空输出及 `feedback`、`mcp` 各自的协议。下表之外的命令和选项组合在报告模式下会被拒绝。只认完整的 `--report-v1`，其他版本不协商。

| 工具 | 支持的命令 | 成功时 result 的主要字段 |
| --- | --- | --- |
| Ydl | info | format、revision、capacity |
| Ydl | preview、apply | revision、nextRevision、editCount |
| Ydl | undo | 恢复后的 revision |
| Ydl.Pmm | assets | actors 的 index、record、native、external，可用来核对显式选择 |
| Ydl.Pmm | inspect、import、export | 原生 sha256、actorCount、trackCount、codePage |
| Ydl.Pmm | info、diagnose | revision、actor，前者含依赖数和历史步数，后者含选区内可诊断的内部键数 |
| Ydl.Pmm | preview、compare、apply | revision、token、editCount、pmIn、pmOut |
| Ydl.Pmm | undo | 恢复后的 revision |
| Ydl.Pmm | import-vmd、export-vmd | VMD 的 sha256、版本、代码页、帧率和轨道数，以及工程锁数和资源数 |

成功退出码 0，仅 stdout 输出一个 UTF-8 JSON 对象。失败退出码 1，仅 stderr 输出一个对象。字段 `schema` 为 `ydl-cli/1`，`tool` 为 `Ydl` 或 `Ydl.Pmm`，`command` 为已识别的命令，命令尚未识别时为 null。核对 `exitCode` 和 `ok` 后读取 `result`。成功时 `stage` 为 `complete`、`error` 为 null。失败时 `result` 为 null。

```json
{"schema":"ydl-cli/1","tool":"Ydl.Pmm","command":"preview","ok":false,"exitCode":1,"stage":"patch","result":null,"error":{"code":"invalidJson","argument":4,"line":2,"byteInLine":2}}
```

此例对应 `Ydl.Pmm --report-v1 preview take.ydlp edit.json`，第四个参数的第二行在 UTF-8 字节偏移 2 处无法解析。

- `stage` 表示当前步骤，例如 arguments、binding、open、script、scope、patch、locks、plan、approval、history、compare、encode、decode、save、readback。先按步骤核对输入。遇到 approval 时重新预览并人工复核，遇到写出或回读失败先检查目标，勿直接重试覆盖。
- `error.code` 为 invalidArguments、invalidJson、approvalRejected、ioFailure 或 rejected。不会输出原始异常、脚本、路径或参数值。报告中的摘要和令牌也应随工程在本地保管。
- `argument` 从 1 起计，包含报告开关和所有绑定参数（每组 `--pmx` 占 4 个词，每组 `--pmx-map` 占 2 个词），不计程序名、dotnet 或 DLL。它标明本步骤处理的输入或目标，底层错误也可能来自该输入引用的资源。清单文件 JSON 语法错误在 `stage` 为 `binding`、`code` 为 `invalidJson` 时报告，并给出对应的 `argument`、`line` 与 `byteInLine`。脚本物理行和 JSON 行 `line` 从 1 起计。JSON 的 `byteInLine` 从 0 起计，按解析器读取的 UTF-8 文本计算，不是字符列号。位置未知时返回 null。跨行约束只报告失败环节。
- 结果是摘要。需要原有详细通道和逐键差异时，在确认前用原模式预览。报告不会提供额外授权，调用外部 PMX 时每次仍须显式提供 `--pmx` 或 `--pmx-map` 前缀。VMD 导出仍需按原条件提供 `--motion-only`。

## Python 调用

```python
import json
import subprocess

def report(dll, *args):
    p = subprocess.run(["dotnet", dll, "--report-v1", *args], capture_output=True)
    r = json.loads(p.stdout if p.returncode == 0 else p.stderr)
    if r["schema"] != "ydl-cli/1" or r["exitCode"] != p.returncode or r["ok"] != (p.returncode == 0):
        raise ValueError("unexpected CLI response")
    return r

r = report("Ydl.Pmm.dll", "preview", "take.ydlp", "edit.json")
if r["ok"]:
    print(r["result"]["editCount"])
else:
    print(r["stage"], r["error"])
```

[自制双工程样例](sample/cli_report.py) 在两个新目录对照原模式与报告模式，逐字节核对工程、角色动作、审片和撤销结果。
