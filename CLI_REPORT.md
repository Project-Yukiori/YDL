# 普通 CLI 的结构化结果

把 `--report-v1` 放在第一个参数，早于任何 `--pmx` 或 `--pmx-map` 选择。其余参数、选区、审批和写出规则沿用原命令。省略选项时仍使用原协议，包括 `Ydl show` 的原始字节、撤销成功时的空输出及 `feedback`、`mcp` 各自的协议。下表之外的命令和选项组合在报告模式下会被拒绝。只认完整的 `--report-v1`，其他版本不协商。

| 工具 | 支持的命令 | 成功时 result 的主要字段 |
| --- | --- | --- |
| Ydl | info | format、revision、capacity |
| Ydl | preview、apply | revision、nextRevision、editCount |
| Ydl | undo | 恢复后的 revision |
| Ydl.Pmm | [keys](Pmm/READBACK.md) | 与普通模式相同的逐键数值和邻键，限规范轨道编号，不含名称与路径 |
| Ydl.Pmm | assets | encoding 和 actors 的 index、record、native、external，可用来核对显式选择 |
| Ydl.Pmm | bindings | encoding、codePage、unique，以及各 actor 的 index、record、external、status、sha256、unique、boneCount、boneIssueCount、morphCount、morphIssueCount |
| Ydl.Pmm | legacy-inspect | status、headerVersion、sha256、codePage、trackSource、modelListComplete、encounteredCount、nextRequired（仅 position/index/record）、actorCount、writerAccepted、byteExact、unknownTailLength、unknownTailPreserved、failureOffset |
| Ydl.Pmm | inspect、import、export | 原生 sha256、actorCount、trackCount、codePage |
| Ydl.Pmm | init-pmm | codepage、width、height、endFrame、fps、physicsMode、actorCount、cameraKeyCount、sha256、sizeBytes、pmxMapEmitted，以及各 actors 的 index、record、boneCount、morphCount、ikCount、outsideParentCount、placementBone、boneKeyCount、morphKeyCount、stateKeyCount |
| Ydl.Pmm | pma-classify | inputKind、codePage、actorCount、canExport、ordinaryAccessoryCount、hasBackgroundTransform、mediaCount、issueCount，以及各 roles 的 index、record、status、role、environmentIndoor、physicalStage、confidence、vmdHeaderFits20Bytes |
| Ydl.Pmm | export-pma | inputKind、sha256、sizeBytes、fileCount、actorCount、physics、style、modelStyles、verified、physicsVerified、indoorLightsAdded、allowMissingDependencies、skippedTextureCount、skippedTextures（仅 model/slot/reason，model 已映射回 PMM 角色号）、mediaCount、各 roles 的 index/record/role/environmentIndoor/physicalStage/confidence/overridden，以及递归 camelCase 被动询问提示 `videoExportPrompt`（含 `askUser`、`actionRequired`、`question`、`agentInstruction`、`recommendedPreset`、`defaultSelection`、`sceneDurationFrames`、`startFrame`、`endFrame` 与 5 项 `options`） |
| Ydl.Pmm | video-presets | 递归 camelCase 预设目录与询问提示：`actionRequired`（`"ask_user"`）、`defaultPreset`（`"standard"`）、`presetCount`（`4`）、4 档 `presets`（`draft`/`standard`/`high`/`master`）与 `userPrompt`（`askUser`、`actionRequired`、`question`、`agentInstruction`、`recommendedPreset`、`defaultSelection` 与 5 项 `options`：`skip`/`draft`/`standard`/`high`/`master`）；传入 `.pma`/`.ydlp`/`.pmm` 时额外包含 `sceneDurationFrames`、`startFrame`、`endFrame` |
| Ydl.Pmm | render-frames | backend、adapter、modernV2、physicsBackend、style、width、height、indoorLightsAdded、sceneDrawCalls、elapsedSeconds、frames（每项含 frame/seconds/file/sha256/sizeBytes）、contactSheet（file/width/height/frameCount/sha256/sizeBytes 或 null），以及递归 camelCase 被动询问提示 `videoExportPrompt` |
| Ydl.Pmm | render-video | 正常编码：backend、adapter、modernV2、physicsBackend、style、encoder、width、height、fps、quality、speed、antialiasing、shadowResolution、条件字段 qualityPreset/presetOverrides（省略 qualityPreset 或无覆盖时省略）、startFrame、endFrame、completedFrames、simulationTicks、indoorLightsAdded、elapsedSeconds、sha256、sizeBytes、validation（codec/pixelFormat/width/height/frames/frameRate/durationSeconds/decoded）、contactSheet（width/height/frameCount/sha256/sizeBytes 或 null）；询问握手模式（`qualityPreset: "ask"` 或 `promptOnly: true`，不要求 GPU/FFmpeg 且不写盘）：`exported: false`、`actionRequired: "ask_user"`、`requestedPreset`、`startFrame`、`endFrame`、`sceneDurationFrames`、`presets`、`userPrompt`（全部递归 camelCase） |
| Ydl.Pmm | render-morph-sheet | 隐私安全摘要负载：包含渲染后端、物理关闭状态、风格、网格/分页尺寸、分页 PNG（`sheet-01.png`…）及 `morph-sheet.json` 的文件摘要与数量/风险统计（含 `PUPIL_SCALE_RISK`、`EYE_WIDEN_RISK`、`EYE_OVERLAY_OR_SWAP`、`SPARSE_HEAD_OVERLAY`）；`--report-v1` stdout 严格省略本地路径、外部清单文件名与原始表情名称（完整逐格 `f<idx>` 映射与原始名称保留在输出目录的 `morph-sheet.json` 中） |
| Ydl.Pmm | info、diagnose | revision、actor，前者含依赖数和历史步数，后者含选区内可诊断的内部键数 |
| Ydl.Pmm | observe | revision、actor、start、end、frameCount、trackCount、verifiedCount、verifiedAllEqual、substitutedSavedLight、physicsSimulationMode、hasRhythm、hasContact、hasPoseIntent，以及按请求按需附加的 camelCase 条件字段：`hasMorphSafety`（`morphSafety`）、`hasAnatomy` + `anatomySummary`（`warningCount`/`errorCount`/`boundRoleCount`/`unknownRoleCount`）、`hasFloor` + `floorSummary`（`warningCount`/`penetrationIntervals`/`floatIntervals`/`slideIntervals`/`minFootY`）、`hasSelfCollision` + `selfCollisionSummary`（`warningCount`/`selfIntervals`/`propIntervals`/`peakDepth`）、`hasPhysics` + `physicsSummary`（`status`/`warningCount`/`dynamicBodyCount`/`velocityIntervals`/`stretchIntervals`/`floorPenetrationIntervals`/`bodyPenetrationIntervals`/`exemptFrameCount`）、`hasFluidity` + `fluiditySummary`（`warningCount`/`passThroughCount`/`doubleZeroCount`/`doubleZeroRatio`/`curveSeparationRatio`/`deadFreezeCount`/`slowBlinkCount`/`eyeLagCount`/`simultaneousLandingCount`）；省略上述可选审计段时摘要保持原有 13 键不变 |
| Ydl.Pmm | camera | revision、actor、start、end、width、height、pointCount、viewCount、availableViews、blockedViews、unknownViews、wallViews、rayCast、rayBlocked、rayUncertain、rayClipped、orbitFrameCount、verifiedCount、substitutedSavedLight，以及传入 `craft` 时的条件 camelCase 字段 `hasCraft` 与 `craftSummary`（`warningCount`/`shotCount`/`cutsPer1000Frames`/`outOfFrameIntervals`/`shortCutCount`/`excessiveOrbitCount`/`parentedManualDrift`）；省略 `craft` 时摘要保持上述稳定字段不变（自遮挡/环境遮挡细分见原模式顶层 `selfBlocked`/`environmentBlocked` 与 `pointRanges`） |
| Ydl.Pmm | blend | revision、actor、modelSha256、start、end、frameCount、morphCount、faceCount、vertexCount、complete、visitedPerFrame、totalPerFrame、combinedCrosses、permittedCrosses、uncertainPairs、combinationOnlyCrosses、substitutedSavedLight（17 键摘要保持稳定不变；增量 `morphSafety` 静态组合安全摘要见原模式完整 JSON 输出） |
| Ydl.Pmm | seam | revision、actor、start、end、camera、jointCount、adjustableJointCount、goalFrame、proposalStatus、proposalReason、proposedEditCount、pmOut |
| Ydl.Pmm | impact | revision、actor、token、editCount、pmIn、pmOut、start、end、trackCount、worldChangedTraces、localChangedTraces、worldChangedSamples、localChangedSamples、unknownLocalSamples、substitutedSavedLight |
| Ydl.Pmm | preview、compare、apply | revision、token、editCount、pmIn、pmOut |
| Ydl.Pmm | retime-preview、retime-apply | revision、allowed、token、pmIn、pmOut、last、newLast、shift、changeCount、markerCount、protectionPassed、surfacePassed |
| Ydl.Pmm | retime-expression | revision、allowed、token、pmIn、pmOut、actor、basis、last、newLast、conditionCount、pairedCount、insertedCount、reversalCount、unpairedCount 及多条件时的 togetherBeforeRuns、togetherAfterRuns、togetherGainedSpans、togetherLostSpans、togetherActiveInsertedSpans、togetherOnsetShift |
| Ydl.Pmm | solve-preview、solve-apply | revision、token、nextRevision、actor、mode、start、end、jointCount、editCount、addedKeys、peakError、changedWorldBoneCount、pmIn、pmOut、substitutedSavedLight |
| Ydl.Pmm | pipeline-preview、pipeline-apply | ok、baseRevision、nextRevision、approvalToken（仅 `pipeline-preview`）、stepCount、diagnosticCount、steps、diagnostics，以及 `pipeline-apply` 独占的递归 camelCase 被动询问提示 `videoExportPrompt`（`pipeline-preview` 不含）；执行 Step 0 前先执行 Pass 0 静态预检（含全部 `steps[]` 与 `diagnostics[]`，覆盖 `observe.anatomy`/`floor`/`selfCollision`/`physics`/`fluidity` 与 `camera.craft` 参数校验），`solve` 步骤摘要直接透传 `peakError`、`maxError` 与条件字段 `snappedTargetPoint`；单步原子写入 `PipelineStep`，支持 `--pmx`/`--pmx-map`、跨令牌域隔离与一次 `undo` 完整回退 |
| Ydl.Pmm | vmd-draft | revision、actor、sourceSha256、draftSha256、start、end、camera、extended、editCount、recordCount、adoptedFieldCount |
| Ydl.Pmm | vmd-preview、vmd-copy | revision、token、actor、camera、version、codePage（`932` 或 `936`）、fps、sha256、size、trackCount、keyCount、locks、accessories，以及条件字段 modelHeaderOverridden（覆盖模型头时为 `true`，否则省略）与 skippedTrackCount（跳过不可编码轨数 `> 0` 时输出，否则省略） |
| Ydl.Pmm | undo | 恢复后的 revision |
| Ydl.Pmm | import-vmd、export-vmd | VMD 的 sha256、版本、代码页、帧率和轨道数，以及工程锁数和资源数 |

成功退出码 0，仅 stdout 输出一个 UTF-8 JSON 对象。失败退出码 1，仅 stderr 输出一个对象。字段 `schema` 为 `ydl-cli/1`，`tool` 为 `Ydl` 或 `Ydl.Pmm`，`command` 为已识别的命令，命令尚未识别时为 null。核对 `exitCode` 和 `ok` 后读取 `result`。成功时 `stage` 为 `complete`、`error` 为 null。失败时 `result` 为 null。

```json
{"schema":"ydl-cli/1","tool":"Ydl.Pmm","command":"preview","ok":false,"exitCode":1,"stage":"patch","result":null,"error":{"code":"invalidJson","argument":4,"line":2,"byteInLine":2}}
```

此例对应 `Ydl.Pmm --report-v1 preview take.ydlp edit.json`，第四个参数的第二行在 UTF-8 字节偏移 2 处无法解析。

- `stage` 表示当前步骤：
  - 参数与绑定：`arguments`（含非法命令、`bindings`/`legacy-inspect`/`pma-classify`/`export-pma`/`video-presets`/`render-frames`/`render-video`/`render-morph-sheet` 的非法代码页、`video-presets` 无参数或 `.pma` 输入与 `--pmx`/`--pmx-map` 的非法组合、`export-pma` 的非法或重复选项 `--physics`/`--style`/`--model-style`/`--role`/`--model-header`/`--allow-missing-dependencies`/`--indoor-lights`/`--verify`、`vmd-preview`/`vmd-copy` 的非法或重复选项 `--model-header`/`--codepage`/`--skip-unencodable-tracks`/`--accept-loss`、`init-pmm` 的非法参数或不支持 `--pmx`/`--pmx-map` 的命令组合等）、`binding`（`--pmx`/`--pmx-map` 校验与清单 JSON 解析）。
  - 工程与输入解析：`open`、`script`、`scope`、`recipe`（`init-pmm` 配方 JSON）、`metadata`（`legacy-inspect` 的 v1 清单）、`request`（`observe`/`camera`/`blend`/`seam`/`vmd-draft`/`vmd-preview`/`vmd-copy`/`solve-preview`/`solve-apply`/`pipeline-preview`/`pipeline-apply`/`render-frames`/`render-video`/`render-morph-sheet` 的 JSON 请求）、`timing`（`retime-preview`/`retime-apply`/`retime-expression` 的重定时请求）、`patch`（`preview`/`apply`/`compare`/`impact` 的补丁）、`query`（`impact`/`retime-expression` 的查询 JSON）、`locks`（`import-vmd` 的锁文件）。
  - 诊断、构建、渲染与执行：`load`、`build`、`diagnose`、`observe`、`camera`、`blend`、`seam`、`impact`、`expression`、`classify`、`validate`、`plan`、`solve`、`pipeline`、`approval`、`history`、`compare`、`render`、`encode`、`decode`、`save`、`verify`、`readback`。
  - 先按步骤核对输入。`Ydl.Pmm` 现共支持 37 条 `--report-v1` 命令（含 `video-presets` 与原子事务流水线 `pipeline-preview`/`pipeline-apply`，支持 `--pmx`/`--pmx-map` 前缀，任一步失败整体回滚不写盘，令牌与 `splice`/`solve`/`apply` 严格域隔离）。`init-pmm` 按 `arguments`、`recipe`、`save`、`load`、`build`、`save` 顺序校验配方与输出路径，原子写入 `.pmm` 与可选 `--emit-pmx-map` 清单，不支持 `--pmx`/`--pmx-map` 前缀。`pma-classify` 使用 `arguments`、`binding`、`open`、`classify` 四个步骤，其 `result` 为严格去路径的摘要投影（不含 `issues` 原文、信号明细、模型名或本地路径）。`export-pma` 按顺序经过 `arguments`、`binding`、`save`（早期输出路径校验：非法 `.pma` 扩展名、外部 PMX 模式下越出源模板目录的 `.pma` 目标、不存在的父目录、重解析点或已存在目标，即便带 `--pmx`/`--pmx-map` 前缀也精确汇报 `command: "export-pma"`、`stage: "save"`、`code: "rejected"` 与 1-based `argument`）、`open`、`validate`（PMM 0002、普通 `.x` 附件、背景变换、外部 PMX 目录内贴图扩展名白名单、角色选项及 `--model-header` 20 字节预检）、`encode`（重名骨、几何与骨架层级、动作绑定、VMD 20 字节头编码、媒体装载与会话构建）、`save`（暂存打包、默认缺失/越界贴图拦截与原子发布）与可选的 `verify`（`--verify` 完整 `.pma` 回读校验，对 `BepuMmd`/`Bepu` 启用真实托管物理运行时）；任一阶段失败均返回去路径错误对象并自动清理暂存文件，不发布半成品 `.pma`。`video-presets`、`render-frames` 与 `render-video` 直接输出与原模式一致的递归 camelCase 去路径结果对象，对 `.pmm`/`.ydlp` 支持 `--pmx`/`--pmx-map` 前缀，对 `.pma` 输入与无参 `video-presets` 拒绝外部前缀；`render-video` 的 `qualityPreset: "ask"` 或 `promptOnly: true` 握手路径在 `YDL_RENDERER=cpu` 且未配置 FFmpeg/FFprobe 时亦可直接完成且不写入任何文件；`export` 仍保持与 `inspect` 一致（不添加 `videoExportPrompt`）；`render-morph-sheet` 对 `.pmm`/`.ydlp` 支持 `--pmx`/`--pmx-map` 前缀（并限定输出目录位于源模板目录内），对独立 `.pmx` 输入拒绝外部前缀，并在 `--report-v1` stdout 返回严格省略本地路径与原始表情名的隐私安全摘要负载；所有错误报告均严格遵守零路径与零金丝雀泄露约束。`retime-preview` 与 `retime-expression` 在 `protection` 或 `surface` 未通过时仍返回退出码 0（`ok: true`、`stage: "complete"`），此时 `result.allowed` 为 `false`、`result.token` 为 `null`；而 `retime-apply` 会在核对审批令牌和写出之前先于 `stage: "plan"` 拒绝未通过的保护/穿模校验（`code: "rejected"`，不写出文件）。`retime-apply`、`solve-apply`、`vmd-copy`、`apply`、`compare`、`undo` 遇到过期或不匹配的审批令牌时在 `stage: "approval"` 返回 `code: "approvalRejected"`，不写出文件，此时需重新预览并人工复核。写出目标已存在或目录/扩展名非法时在 `stage: "save"` 返回 `code: "rejected"`，不覆盖既有文件；遇到写出或回读失败先检查目标，勿直接重试覆盖。
- `error.code` 为 `invalidArguments`、`invalidJson`、`approvalRejected`、`ioFailure` 或 `rejected`。不会输出原始异常、脚本、路径、文件名、模型/骨骼/表情/轨道名、原始未识别二进制头字节、`SolveFailure.Evidence`、`MotionCopy.Conflict` 冲突名、绑定详情或参数值。报告中的摘要和令牌也应随工程在本地保管。作为对照，在普通模式（非 `--report-v1`）下遇到未映射 JSON 字段时，外部 PMX 模式（含 `--pmx-map` 清单根对象 `PmxMapManifest` 与条目 `PmxMapEntry`、`pipeline-preview`/`pipeline-apply` 及其 `steps[]`/`diagnostics[]`、`splice-preview` 及其 `envelopes[]`、`scope.json` 嵌套 `locks[]`、`observe` 的 `anatomy`/`floor`/`selfCollision`/`physics`/`fluidity` 与 `rig` 覆盖、`camera` 的 `craft`）与 `init-pmm`/`render-frames`/`render-video`（允许列表包含 `qualityPreset` 与 `promptOnly`）/`render-morph-sheet` 同样遵循零泄露原则（绝不回显未知用户键名或路径），并在错误文本末尾附加静态 C# DTO 允许字段名列表：`unexpected property (allowed: ...)`（根级）或 `unexpected property at $.goal (allowed: ...)`（嵌套对象）；同时 `scope.json` 未知根字段（`unknown scope property (allowed: actor, actors, start, end, tracks, locks, cuts, accessories, outsideParentSlots)`）、`splice` 曲线对象未知字段（`unknown curve property (allowed: x, y, z, rotation, distance, fov)`）及 `init-pmm` 骨骼/镜头曲线未知通道在本地与外部 `--pmx`/`--pmx-map` 模式下亦统一提供零泄露 `(allowed: ...)` 诊断。
- `argument` 从 1 起计，包含报告开关和所有绑定参数（每组 `--pmx` 占 4 个词，每组 `--pmx-map` 占 2 个词），不计程序名、dotnet 或 DLL。例如无前缀时 `vmd-copy` 的输出目标位于第 7 个词，带一个 `--pmx-map` 前缀（2 个词）时位于第 9 个词。它标明本步骤处理的输入或目标，底层错误也可能来自该输入引用的资源。清单文件 JSON 语法错误在 `stage` 为 `binding`、`code` 为 `invalidJson` 时报告，并给出对应的 `argument`、`line` 与 `byteInLine`。脚本物理行和 JSON 行 `line` 从 1 起计。JSON 的 `byteInLine` 从 0 起计，按解析器读取的 UTF-8 文本计算，不是字符列号。位置未知时返回 null。跨行约束只报告失败环节。
- [PMM 读回](Pmm/READBACK.md) 的 `assets`、`bindings`、`inspect`、`import` 和原生 `keys` 接受 `auto`，编码拒绝返回 `stage: "encoding"`。普通模式错误另含字段偏移和候选判定。开启 `eyeLandmarks` 时 `observe` 摘要只列定位状态。
- 多数结果是摘要。需要原有详细通道和逐键差异时，在确认前用原模式预览。报告不会提供额外授权，调用外部 PMX 时每次仍须显式提供 `--pmx` 或 `--pmx-map` 前缀。`vmd-draft` 现已支持 `--pmx` / `--pmx-map` 前缀（强制同目录与零路径泄露：缺选或错选模型在 `stage: "open"` 或 `"binding"` 返回 `code: "rejected"`，越出模板目录的源 `.vmd` 与输出 `.json` 分别在 `stage: "decode"` 与 `"save"` 返回 `code: "rejected"`，且 `argument` 计入 `--report-v1` 与全部绑定前缀词）。`vmd-preview` 与 `vmd-copy` 支持可选的 `--model-header <shortName>`、`--codepage 932|936`、`--skip-unencodable-tracks`（或请求 JSON 中的 `modelHeader`/`codePage`/`skipUnencodableTracks`）：非法或重复 CLI 选项于 `stage: "arguments"` 返回 `code: "invalidArguments"`，CLI 与 JSON 字段冲突或对镜头使用禁用选项于 `stage: "request"` 返回 `code: "rejected"`，名称冲突或跳过后无剩余可编码轨道于 `stage: "encode"` 返回 `code: "rejected"`；成功时 `result` 严格去原名，仅以 `codePage` 与条件字段 `modelHeaderOverridden`、`skippedTrackCount` 汇报，绝不回显覆盖头名或被跳过轨道名。`init-pmm`、`legacy-inspect`、`import-vmd` 与 `export-vmd` 仍不支持 `--pmx`/`--pmx-map`（在报告模式下于 `stage: "arguments"` 返回 `code: "invalidArguments"`，不写出任何文件）。`vmd-copy` 仍须显式提供 `--accept-loss`，VMD 导出仍需按原条件提供 `--motion-only`。`feedback`、`mcp`、`sample`、`retime-compare` 及未列入上表的命令在 `--report-v1` 模式下继续于 `stage: "arguments"` 返回 `code: "invalidArguments"`。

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

[自制双工程样例](sample/cli_report.py) 在两个新目录对照原模式与报告模式，逐字节核对工程、角色动作、审片和撤销结果。[扩展命令样例](sample/cli_report_extended.py) 覆盖全部 15 个新增 `Ydl.Pmm --report-v1` 命令的同源一致性、保护拒绝、审批令牌、多字节 UTF-8 JSON 错误定位、外部绑定前缀计数与隐私防泄漏检查。
