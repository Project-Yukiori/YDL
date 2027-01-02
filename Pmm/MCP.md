# 用本地 MCP 审阅和返修动作

Ydl.Pmm 自带 stdio 入口。客户端启动一个子进程，通过标准输入输出交换 JSON，关闭输入即退出。无需安装服务、注册工具、改用户配置或联网。默认只读工程选区。

## 最短复跑

按 [构建说明](README.md) 准备 Release 程序。从仓库根运行下面的 PowerShell 命令，使用两个新目录。第二个脚本是 Python 标准库客户端。它用第一个脚本自制的 PMM、选区和候选模拟人工批准，实际启动 stdio 进程，仅用于这些样例。

~~~powershell
$p = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/feedback.py $p feedback-result
python -B sample/bridge.py $p feedback-result bridge-result
~~~

打开 feedback-result/normal/frames/index.html 看同帧图。bridge-result 中的 tools.json 和 approved-tools.json 是实际发现的工具模式，draft.json 是草稿，reviewed.ydlp 是确认件，changed.pmm 是原生导出，undone.ydlp 是逐字节恢复的底稿。

## 手工走一遍

先导入指定镜头。这组命令沿用上面的样例。换工程时重新指定编码、角色、轨道、锁和帧窗，替换策略中的 revision 和 modelSha256 为当前摘要值。

~~~powershell
$d = 'feedback-result/normal'
$b = "$d/selected.ydlp"
$policy = "$d/policy.json"
$patch = "$d/repair.json"
dotnet $p import "$d/scene.pmm" 932 "$d/scope.json" $b
dotnet $p feedback summary $b --scoped
dotnet $p feedback query-range $b "$d/short.json" --scoped --detail
dotnet $p feedback audit $b $policy
~~~

让本地 MCP 客户端以 dotnet 为程序，按下表提供参数，变量替换为实际值。每一行都是一次独立启动。

| 启动参数 | 工具 | 持久化权限 |
| --- | --- | --- |
| $p mcp $b | summary、query-range | 无 |
| $p mcp $b $policy | 上述及 audit | 无 |
| $p mcp $b $policy --draft | 上述及 preview | 仅内存 |
| $p mcp $b $policy --approve $token $next | 上述及 confirm | 一次另存指定候选到固定新文件 |

当模型位于项目外模型库时，由启动者在 `mcp` 之前显式加上 `--pmx ...` 或 `--pmx-map manifest.json`（见[外部 PMX 说明](RELINK.md)），例如 `dotnet $p --pmx-map $map mcp $b $policy --draft`。工具调用参数仍不接受任何文件路径，外部选择仅在当前进程内有效且不写入确认副本，也绝不出现在 JSON-RPC 响应或错误文本中。

在草稿进程中检查 preview 返回的原始键、每轮修正、支撑、接触、边距、保护帧和未知项。需要画面对照时，由创作者将补丁保存在本地，用 CLI 复算并生成新审片目录。

~~~powershell
$review = dotnet $p feedback preview $b $policy $patch --frames "$d/my-review" | ConvertFrom-Json
$review.data.report.rounds | Format-Table round, oldScore, score, gain
$token = $review.data.token
$next = "$d/accepted.ydlp"
~~~

预览令牌是候选指纹，单靠知道指纹无法赋权。MCP 的 --approve 参数和 confirm 的 token 都要求 64 位 ASCII 十六进制，大小写等价，不接受空格、前缀或截短。预览仍返回大写值。其他摘要和独立 CLI 的校验规则不变。仅在创作者接受整个候选后，才以该令牌和自选目标另启授权进程。不要让工具调用者控制启动参数或赋予它通用命令执行权限。

客户端用同一补丁和令牌调用 confirm。服务端重开工程，核对模板、依赖、历史和策略，重算全部轮次，令牌必须同时匹配启动授权和请求。只允许在原目录新建 .ydlp，不覆盖旧文件。每次调用仍以启动底稿为准。确认后关闭输入，另开新文件继续编辑。

~~~powershell
dotnet $p feedback summary $next --scoped
dotnet $p export $next "$d/accepted.pmm"
dotnet $p undo $next $review.data.report.nextRevision "$d/reverted.ydlp"
~~~

## 客户端格式

每行一个 UTF-8 JSON-RPC 2.0 对象，行尾 LF。输入每行最多 1 MiB，不接收批量数组。以下请求依次发送，等初始化成功后再通知，通知没有响应。

~~~jsonl
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"local-review","version":"1"}}}
{"jsonrpc":"2.0","method":"notifications/initialized"}
{"jsonrpc":"2.0","id":2,"method":"tools/list"}
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"summary","arguments":{}}}
~~~

工具名填入 params.name，参数对象填入 params.arguments。文件示例均传入解析后的 JSON 内容。不能追加路径、策略覆盖或权限参数。

| 工具 | arguments 内容 |
| --- | --- |
| summary | 空对象，可加布尔值 detail |
| query-range | range 取 short.json 对象，含 revision、actor、modelSha256、track、start、end。可加 detail |
| audit | 空对象。返回固定策略的 audit 摘要和基线 |
| preview | patch 取 repair.json 对象，含 audit 和 rounds。每轮为编辑数组，各项有 track、frame、action 和 values |
| confirm | 与 preview 相同的 patch，另加字符串 token |

支持 2025-11-25、2025-06-18、2025-03-26、2024-11-05。未识别版本时返回 2025-11-25，客户端不支持时应断开。成功结果在 content 的 text 中给出 JSON，与对应 CLI 的 data 相同。前两个版本另有 structuredContent。无效方法、格式、未授权工具等返回 JSON-RPC error。工具执行被拒返回 isError=true 和 where、message，省略路径和原始异常。启动失败退出 2，正常 EOF 退出 0。仅支持串行请求及 ping。

### 定位返修被拒的原因

先看 where。patch.rounds[0][1] 表示首轮第二项，patch.rounds[0] 表示整轮检查。preview 和 confirm 返回相同的修正诊断。

| message | 如何处理 |
| --- | --- |
| unapproved target | 选用 audit 列出的目标键 |
| unapproved track or channel | 核对授权骨轨、hingeZ 和单个角度值 |
| angle budget | 输入角度与底稿的差值超过限额，减小改动 |
| native angle budget | 原生四元数回读后越界，给编码误差留出余量 |
| no local improvement | 有改动的键没有向参考角靠近 |
| insufficient improvement | 单键改善但整轮分数降幅未达 minGain |
| invalid approval / stale approval | 检查令牌格式，复核底稿、策略、候选与启动授权 |

只返回预先列明的固定原因。参数解析错误用 invalid arguments，其他未公开原因用 request rejected，不转发含文件名的原始错误、证据或输入内容。

## 选区和边界

MCP 的 summary 和 query-range 对应 CLI 的 --scoped 视图，参数放在 --detail 前。按导入时的角色、轨道和 30 fps 半开帧窗筛选键，空轨计零，首尾帧为 null。只显示所选轨道与窗口相交的锁段。子查询邻键不越出工程选区。切镜仍提示碰到窗口的保护对。详细姿势可由范围外插值、先前状态与依赖骨共同决定。旧 CLI 不加参数时保留原有邻键、全轨统计和锁清单。裁剪不影响求值和实际审计。审片对若要求读取工程选区外的姿态，MCP 拒绝该策略，请重新选择完整保护对。

返修限于 [反馈入口](FEEDBACK.md) 的独立局部 Z 轴反转键。策略限定可改键和预算，也授权返回指定接触、支撑和构图探针。启动前检查这些探针和模型名称等元数据。无 shell、任意文件或网络工具。仅用可信本地工程，避免并发改写。复核不提供跨文件事务。

## 导演模式（--director）

在原有 `ydl-feedback` 返修桥接（`McpBridge`，2/3/4/5 工具接口保持不变）之外，`Ydl.Pmm` 提供独立的 `ydl-director` 本地 stdio 主机，覆盖全流程观测、诊断、PMA 角色分类预检、内存预演与单次确认另存，并保持与返修桥接相同的路径隔离与零泄露边界。

~~~powershell
$p = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/mcp_director.py $p mcp-director-result
~~~

`initialize` 返回 `serverInfo.name = "ydl-director"`，支持相同的四个协议版本（`2025-11-25`、`2025-06-18`、`2025-03-26`、`2024-11-05`）、`ping`、单行 1 MiB 上限、启动失败退出 `2` 与 EOF 退出 `0`。需要外部模型库时同样在 `mcp` 之前由启动者显式提供 `--pmx ...` 或 `--pmx-map manifest.json`，路径与清单名绝不出现在任何响应或错误信息中。

### 三级权限边界

| 启动参数 | 注册工具数 | 新增工具 | 持久化权限 |
| --- | --- | --- | --- |
| `$p mcp $b --director` | 9（全部 `readOnlyHint=true`） | `info`、`diagnose`、`observe`、`camera`、`seam`、`impact`、`snapshot`、`pma_classify`、`video_presets` | 无 |
| `$p mcp $b --director --draft` | 14（12 个 `readOnlyHint=true`，`render_frames` 与 `render_morph_sheet` 为 `readOnlyHint=false`） | `patch_preview`、`retime_preview`、`solve_preview`、`render_frames`、`render_morph_sheet` | 预演仅内存；`render_frames` 与 `render_morph_sheet` 仅允许在工程同目录 `ydl-renders/<outputName>` 下新建输出目录，不覆盖既有目录 |
| `$p mcp $b --director --approve $token $next` | 18（12 个 `readOnlyHint=true`，`render_frames`、`render_morph_sheet` 与 4 个写入工具为 `readOnlyHint=false`） | `patch_apply`、`retime_apply`、`solve_apply`、`init_pmm` | 当 `$next` 为同目录新 `.ydlp` 时允许单次另存编辑副本（拒绝 `init_pmm`）；当 `$next` 为同目录新 `.pmm` 时允许单次调用 `init_pmm` 创建场景（拒绝 3 个 `*_apply`）；同时保留受限的 `render_frames` 与 `render_morph_sheet` |

### 18 个工具说明

所有工具模式均严格禁用附加字段（`additionalProperties: false`），不接受任意本地绝对路径、输出文件路径或权限参数（`init_pmm` 的角色 `file` 亦严格限定为工程目录内的安全相对 `.pmx` 路径）。

| 工具 | 权限等级 | arguments 内容与说明 |
| --- | --- | --- |
| `info` | 只读 | 空对象。返回去路径的工程概览（`format = "YDL-Project/1"`、`mode = "director"`、`revision`、`original`、`scope`、`historyCount`、`dependencyCount`、`external`、`actors`、`accessories`、`clips`），不输出 `templateName`、依赖文件名或本地路径 |
| `diagnose` | 只读 | 空对象。返回 `revision`、`scope`、`tracks` 及去路径的 `info` 诊断投影（仅含 `dependencyCount`，不含本地路径） |
| `observe` | 只读 | `ObservationRequest`，支持 `poseIntent`、`contact`（`targetWorld` 下可省略 `targetPoint` 与 `tolerance`）、`rhythm`、`morphSafety`（校验 `activeThreshold`、`overstackLimit`、`detail`、`includeOtherPanel` 合法性；省略时输出零变更，默认返回摘要优先连续区间 `[start, end)` + `peakFrame` + `peakWeights`，详见 [表情安全分析与目录图谱](MORPH_SAFETY.md)）、M13A 导演综合审计（`anatomy`、`floor`、`selfCollision`、`physics` 纯 CPU 无头 `BepuMmd` 物理与 `fluidity` 曲线流畅度，支持共享可选 `rig`/`autoBind`，详见 [观测动作与模型](OBSERVE.md)）、`regions`、`corrections` 与 `verifyFrames`；`profile.bones` 对有效正交 `LocalAxis` 骨输出 `localAxis: { x, y, z }` |
| `camera` | 只读 | `CameraQuery`，评估舞台几何、关键点构图、射线可见性与环绕安全；支持可选 `ignoreActors`、`ignoreSelfActor`、互斥的 `step`/`frames` 子采样与可选 `craft` 运镜剪辑工艺审计（`ACTOR_OUT_OF_FRAME`、`ACTOR_TINY_IN_FRAME`、`HIGH_CUT_DENSITY`、`SHORT_CUT`、`MICRO_ZOOM`、`MICRO_JITTER`、`EXCESSIVE_ORBIT_SPIN`、`PARENTED_CAMERA_MANUAL_DRIFT`），在报告顶层（保留原 6 键 `counts` 兼容）与 `pointRanges` 中无条件附带 `selfBlocked`/`environmentBlocked`（`pointRanges` 另含 `blocked`），详见 [摄影机与舞台](CAMERA.md) |
| `seam` | 只读 | `SeamRequest`，检查骨骼 X 位移或独立镜头距离接缝及可选控制点提案 |
| `impact` | 只读 | `{ edits, request, revision? }`。在内存计算补丁的局部/世界空间影响，返回 `nextRevision` 与 `impact`，**不签发确认令牌** |
| `snapshot` | 只读 | 可选字段 `{ revision?, scene?, name?, summary?, start?, end?, prerollStart?, cast?, pending?, plants? }`；省略项按工程选区与全角色自动补全，完整传入时与 CLI `snapshot` 一致 |
| `pma_classify` | 只读 | 空对象 `{}`。对当前工程模型运行四信号可解释角色分类（`Character`/`Environment`/`Prop`/`Unspecified` 及互斥的 `physicalStage`/`environmentIndoor` 提示，含天空球安全局部室内围合判定、忽略常量重复键与超薄小薄板道具识别）与 `.pma` 导出前预检，返回去路径的 `PmaClassifyResult`（`inputKind`、`codePage`、`revision`、`canExport`、`ordinaryAccessoryCount`、`hasBackgroundTransform`、`mediaCount`、`issues`、`actors`），详见 [Modern .pma 导出与角色分类](PMA.md) |
| `video_presets` | 只读 | 可选 `{ startFrame?: int, endFrame?: int }`（严格禁止未知字段；省略时使用 `[0, sceneDurationFrames]`，拒绝负数、`startFrame > endFrame` 或 `endFrame > sceneDurationFrames`）。返回去路径的视频质量预设目录与交互式询问提示（`actionRequired: "ask_user"`、`defaultPreset: "standard"`、`presetCount: 4`、`sceneDurationFrames`、`startFrame`、`endFrame`、4 档 `presets`：`draft`/`standard`/`high`/`master` 与含 `skip`/`draft`/`standard`/`high`/`master` 5 项的 `userPrompt`），详见 [场景创建与 Modern V2 渲染](RENDER.md) |
| `patch_preview` | 草稿 | `{ edits, revision? }`。支持全部原生骨骼与镜头通道，返回 `confirmed = false` 及域隔离令牌 |
| `retime_preview` | 草稿 | `{ request }`。在内存检查时间映射与可选 `protection`/`surface`；任一保护未通过时返回 `allowed = false`、`token = null` |
| `solve_preview` | 草稿 | `{ request }`。支持依赖作用域 FK（外部亲仅按窗内激活槽检查）、`contact + targetWorld`、同角色自接触（自动排除求解链蒙皮三角面）、`contact` 模式被动中间辅助骨自动跳过、可选 `allowAppendFollowers` 显式外部追加跟随骨授权、可选 `allowSubordinateIk: true` 从属跟随 IK 授权、可选 `snapToSurface: true` 目标表面吸附（顶层输出 `snappedTargetPoint`）、正交 `LocalAxis`（`0x0800`）同骨多轴联合求解与零权重骨表情容忍、`gaze` + `targetWorld` 省略 `targetPoint`/`tolerance`、`poseIntent`、`bakeSparse`、`allowMultiAxisNeighbors`（含 `splice` 写入 `rotationDeg` 边界键后的多轴边界投影）与对称/非对称过渡帧 `rampInFrames` / `rampOutFrames`，返回域隔离令牌 |
| `render_frames` | 草稿（`readOnlyHint=false`） | `{ outputName, frames?, startFrame?, endFrame?, count?, width?, height?, physicsMode?, preRollFrames?, antialiasing?, shadowResolution?, style?, modelStyles?: [{actor, value}], roles?: [{actor, value}], modelHeaders?: [{actor, value}], indoorLights?, allowMissingDependencies?, contactSheet? }`。严格把输出限定到 `<工程目录>/ydl-renders/<outputName>`（拒绝 `..`、路径分隔符与既有目录覆盖），遵守 `YDL_RENDERER` 后端策略（`cpu` 下拒绝 `physicsMode: "bepu"`），返回 `{ revision, outputName, render }`（`render.videoExportPrompt` 附带去路径被动视频导出询问提示），详见 [场景创建与 Modern V2 渲染](RENDER.md) |
| `render_morph_sheet` | 草稿（`readOnlyHint=false`） | `{ outputName, actor?, tileSize?, maxCols?, maxTilesPerPage?, style?, antialiasing?, shadowResolution?, includeOtherPanel?, allowMissingDependencies?, morphIndices? }`。单会话强制无物理（`physicsMode: "off"`）并以自动正面肖像构图渲染目标角色全 4 面板头部相关表情图谱（默认 `tileSize: 256`、`maxCols: 8`、`maxTilesPerPage: 64`，超过 `64` 格自动分页输出 `sheet-01.png`、`sheet-02.png`… 与 `morph-sheet.json`，含 WPF DirectWrite `f<idx>` 标签及 `[!PUPIL]`/`[WIDEN]`/`[EYE]`/`[DECAL]` 风险胶囊角标）。严格把输出限定到 `<工程目录>/ydl-renders/<outputName>`（拒绝 `..`、路径分隔符、重解析点与既有目录覆盖），遵守 `YDL_RENDERER` 后端策略（支持硬件 Modern V2 与显式 `cpu`），返回去路径对象 `{ revision, outputName, outputDir, render }`（`outputDir` 为相对目录 `"ydl-renders/<outputName>"`），详见 [场景创建与 Modern V2 渲染](RENDER.md) 与 [表情安全分析与目录图谱](MORPH_SAFETY.md) |
| `patch_apply` | 授权（`.ydlp`） | `{ edits, token, revision? }`。复核令牌与底稿后原子写入新 `.ydlp`（不附加 `videoExportPrompt`） |
| `retime_apply` | 授权（`.ydlp`） | `{ request, token }`。强制执行 `protection`/`surface` 检查（`preview = false`），复核令牌后原子写入（不附加 `videoExportPrompt`） |
| `solve_apply` | 授权（`.ydlp`） | `{ request, token }`。复算 FK 候选并复核域隔离令牌后原子写入（不附加 `videoExportPrompt`） |
| `init_pmm` | 授权（`.pmm`） | `{ token, actors: [{ file, name?, englishName?, position?, rotationDeg?, rotationQuat?, visible?, ikEnabled?, initialMorphs?: [{name, weight}], edgeWidth?, selfShadow?, outsideParentSubjects? }], codepage?, width?, height?, endFrame?, physicsMode?, fps?, camera?, light?, gravity?, selfShadow?, revision? }`。仅在以 `--approve <token> <new.pmm>` 启动时可用。该令牌授权在指定位置新建一次 PMM，不绑定具体配方。角色 `file` 必须为工程目录内的安全相对 `.pmx` 路径；`outsideParentSubjects` 省略时按 MMD 9.32 默认规则生成外部亲槽（并在 `pmm.actors[].outsideParentCount` 报告槽数）；原子写入可逐字节往返的新 `.pmm` 并返回 `{ revision, confirmed: true, pmm }`，详见 [场景创建与 Modern V2 渲染](RENDER.md) |

### 域隔离令牌、目录约束与安全不变量

- **域隔离令牌与跨扩展名隔离**：三个编辑预演工具的导演令牌按 `{ mode: "director", op, revision, payload, nextRevision }` 计算 64 位大写十六进制 SHA-256。`patch_preview`、`retime_preview`、`solve_preview` 互相不可混用，也不能接受 CLI 原始令牌或 `ydl-feedback` 令牌。输入支持大小写等价，拒绝空格、前缀、截短与非十六进制字符（返回 `{ where: "approval", message: "invalid approval" }`）。此外，`--approve <token> <new.ydlp>` 与 `--approve <token> <new.pmm>` 严格跨工具隔离：在 `.ydlp` 授权进程中调用 `init_pmm`，或在 `.pmm` 授权进程中调用 `patch_apply`/`retime_apply`/`solve_apply`，均直接返回 `{ where: "approval", message: "stale approval" }` 且不写文件。
- **渲染目录隔离（`render_frames` 与 `render_morph_sheet`）**：`render_frames` 与 `render_morph_sheet` 均不接受任意路径，只接受单个安全目录名 `outputName`（拒绝 `..`、斜杠、反斜杠、盘符或非法字符），并仅在 `<工程目录>/ydl-renders/<outputName>` 下创建全新目录；若同名目录已存在，返回 `{ where: "destination", message: "destination already exists" }` 且不改动既有文件。
- **单次写入与不覆盖**：每次工具调用均重新打开工程并核对启动 `revision`；每个写入工具（`patch_apply`、`retime_apply`、`solve_apply`、`init_pmm`）在写盘前再次重开核对版本，拒绝已存在目标（`{ where: "destination", message: "destination already exists" }`）及重解析点。同进程内任一授权写入工具成功写入一次后，任何后续 `*_apply` 或 `init_pmm` 调用均返回 `{ where: "approval", message: "stale approval" }`。
- **失败封闭消毒**：所有失败返回 `isError = true` 与固定双键 `{ where, message }`，且 `message` 仅取静态编译期常量白名单或经严格正则校验的纯轨道 ID 诊断（如 `requires independent FK rig (external append dependent: m0/b3, ...)`、`requires independent FK rig (ik coupled: m0/b5, ...)`），绝不转发原始异常、`SolveFailure.Evidence`、`BindingFailure.Detail`、堆栈、骨骼/表情名或任何本机路径/文件名。
