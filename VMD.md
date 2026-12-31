# 用 VMD 交换动作与镜头

用 Ydl.Pmm 读写 VMD 0002，用 Ydl 编辑导入的 YDLP1 单包。若已有 PMM，按 [模板流程](Pmm/README.md) 保留原始工程和依赖。`import-vmd` 和 `export-vmd` 面向独立单包。要从 YDL-PMM/1 工程导出当前修订的选定轨道，请使用下面的两步复制命令；要采用部分局部值回填，见[从 VMD 提取普通 PMM 补丁](#从-vmd-提取普通-pmm-补丁)。

## 从当前 PMM 工程另导副本

先保留原始 PMM、相对路径依赖和记录编辑历史的 .ydlp。用 `info` 取得当前修订、角色编号和选区内的轨道。下例从自制双角色工程取 7 号角色的右腕和笑容。使用自己的工程时请按 `scope` 和 `diagnose` 的绑定表更换编号。同名角色以编号区分。

```powershell
$io = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
$book = 'motion-copy-result/spliced.ydlp'
$info = dotnet $io info $book | ConvertFrom-Json
$info.scope
@{ revision=$info.revision; actor=7; tracks=@('m7/b1','m7/f0') } |
    ConvertTo-Json | Out-File -Encoding utf8 -NoClobber actor-request.json
$preview = dotnet $io vmd-preview $book actor-request.json | ConvertFrom-Json
$preview.report | ConvertTo-Json -Depth 8
```

也可只选一条轨道。独立镜头单独一份请求，指定 `"actor": null` 和 `"tracks": ["camera"]`。只接受当前选区授权的轨道，复制其完整注册键，包括编辑时间窗之外的键。先核对报告中的起止帧、数量、目标编码、模型摘要和损失。确认接受后另存到工程同目录的空闲文件名。

```powershell
dotnet $io vmd-copy $book actor-request.json $preview.token --accept-loss motion-copy-result/take.vmd
dotnet $io import-vmd motion-copy-result/take.vmd motion-copy-result/check.ydlp
```

确认时重开工程、核对依赖、重放全部历史并复算预检。令牌绑定修订、选择、编码页、可选头覆盖、跳过轨道清单、损失报告和副本摘要。发布前按对应代码页（CP932 走完整导入往返，CP936 走 `VmdReader`/`VmdWriter` 严格逐字节往返）解码并重写核对。模板、历史、依赖、所选轨道或导出选项有变化时需重新预检。缺件、过期、已有目标和不可表达的内容均不覆盖原件。

### 可选编码、模型头覆盖与跳过不可编码轨道

`vmd-preview` 与 `vmd-copy` 支持三项可选导出参数，既可作为 CLI 选项传入，也可写入请求 JSON 的同名 camelCase 字段（同一参数同时由 CLI 与 JSON 提供且取值冲突时直接拒绝；重复 CLI 选项同样拒绝）：

| CLI 选项 | 请求 JSON 字段 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `--model-header <shortName>` | `modelHeader` | 原 PMX 模型名 | 仅覆盖写入 VMD 20 字节模型头的名称（非空、不含 NUL，须在目标代码页下 `<= 20` 字节且严格往返），不改原 PMX/PMM |
| `--codepage 932\|936` | `codePage` | `932` | 指定导出角色 VMD 的 ANSI 代码页（`932` 或 `936`）；`report.names[]` 相应输出 `cp932` 或 `cp936` 十六进制字节 |
| `--skip-unencodable-tracks` | `skipUnencodableTracks` | `false` | 遇到空白、含 NUL、无法在目标代码页编码、超过 15 字节或往返冲突的骨骼/表情轨道时跳过该轨而非直接报错；模型头绝不跳过；若全部所选轨道均被跳过（剩余 0 条）仍拒绝，保留轨道间的归一化别名冲突仍拒绝 |

- **镜头 VMD 约束**：独立镜头请求（`"actor": null`、`"tracks": ["camera"]`）强制要求 `codePage == 932`，且禁止覆盖 `modelHeader` 或启用 `skipUnencodableTracks`（误传即拒绝）。
- **显式损失与跳过报告**：覆盖 `modelHeader` 时，`report.modelHeader` 记录覆盖值，`report.losses` 显式追加说明（原 PMX 模型名未保留于 VMD 头）；跳过轨道时，`report.skippedTracks` 列出每条被跳过轨道的 `{ "id", "kind", "reason" }`，且 `report.losses` 为每条被跳过轨道逐项追加明确损失说明（如 `Skipped unencodable bone track m7/b5: unencodable in CP932.`）。预检令牌绑定整份 `report`，执行 `vmd-copy` 时须携带一致的选项（另附 `--accept-loss`）。

```powershell
# 示例：CP936 导出并覆盖超长模型头；或按 CP932 导出并显式跳过不可编码轨道
dotnet $io vmd-preview $book actor-request.json --model-header ShortName --codepage 936
dotnet $io vmd-preview $book actor-request.json --model-header ShortName --skip-unencodable-tracks
```

- 角色副本默认采用 PMX 模型名（或 `--model-header` / `modelHeader` 覆盖值）和精确绑定的 PMX 骨骼、表情名。头名最多 20 字节，骨骼和表情各 15 字节。按所选代码页（默认 CP932，可选 CP936）严格往返，不截断或替换。保留单独名称的尾空格。保留轨道的同类名称经 Unicode NFKC 归一化和去尾空白后重合时，列出冲突轨道并拒绝写入。归一化只用于查重。可改用 `export` 导出原生 PMM。
- 骨骼写局部位移和 xyzw 四元数，表情写权重。不烘焙世界运动，IK 开关、显隐、物理、外部亲、保存姿势、角色身份和资源绑定均无法随这份副本恢复。镜头保留有符号距离、目标、欧拉弧度、整数视角和透视状态。带父级的镜头拒绝复制。硬切相邻键保留，切镜标记、锁和编辑历史留在母版。
- 逐原帧写出 float32 数值，按 VMD 通道顺序重新排列控制点。采用 30 fps，不按工程首选输出帧率重采样。外部播放器的插值可能不同。附件、灯光、阴影、重力、音频及背景不随副本传递。需要完整工程时继续使用原生流程。`import-vmd` / `export-vmd`（YDLP1 独立单包）仍仅支持 CP932。

复验时使用下方构建步骤和新目录。[自制测试](sample/motion_copy.py) 会生成以上命令所用的双角色工程。

```powershell
python -B sample/motion_copy.py bin/Release/net10.0/Ydl.dll Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll motion-copy-result
```

## 复验

在 Windows 上依次按 [Ydl](README.md#内嵌包构建和复验) 和 [Ydl.Pmm](Pmm/README.md#从公开源码构建) 的说明构建。沿用固定版 Yukiori.Formats 的 VmdReader、VmdWriter 与 CP932 编码表。下面的 [独立测试](sample/exchange.py) 使用 Python 标准库生成模型、镜头和混合三份 VMD。输出目录须未占用。

```powershell
$editor = 'bin/Release/net10.0/Ydl.dll'
$io = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/exchange.py $editor $io vmd-result
```

测试对原件做逐字节往返，再按独立的 VMD 记录偏移核对编辑后的完整字节，含未改字段、原始顺序、负零和曲线尾部。还会试验同名、编码冲突、宽度越界、精度损失、未支持段、锁与覆盖保护。

## 手动改一段

以下操作保留自制原件 mixed.vmd。命令的 JSON 回执按实际记录区分 model（骨骼或表情）、scene（镜头）和 mixed，列出 VMD 摘要、原头名称及轨道。头名称不作为角色绑定依据。对自己的 VMD，请先用 show 查找轨道 ID、帧号和原值。

```powershell
$master = 'vmd-result/manual.ydlp'
$script = 'vmd-result/take.ydl'
dotnet $io import-vmd vmd-result/mixed.vmd $master
dotnet $editor show $master
$p = dotnet $editor preview $master $script | ConvertFrom-Json
$p.edits | ConvertTo-Json -Depth 8
```

样例脚本把 t0 的第 45 帧局部绕 X 旋转 60 度，将 t2 的第 57 帧表情权重设为 0.75，并将 t3 的第 30 帧镜头距离改为 −32.5。核对影响范围后再执行。

```powershell
$after = 'vmd-result/accepted.ydlp'
dotnet $editor apply $master $script $p.revision $p.nextRevision $after
dotnet $editor info $after
dotnet $io export-vmd $after vmd-result/accepted.vmd
dotnet $io import-vmd vmd-result/accepted.vmd vmd-result/reopened.ydlp
dotnet $editor undo $after $master $script $p.revision vmd-result/restored.ydlp
```

## 锁和损失

第四个参数可传锁数组，例如自制的 vmd-result/locks.json 用时间线半开区间 [30,31) 保护 t0。第 45 帧的旋转会影响该区间的插值，整份修改会被拒绝。轨道编号按该文件首次出现的顺序分配，只在当前工程内使用。导入前应核对要保护的轨道。

```powershell
dotnet $io import-vmd vmd-result/mixed.vmd vmd-result/guarded.ydlp vmd-result/locks.json
```

VMD 不携带锁、资源、模型绑定、PMX 下标、角色身份、节拍结构及轨道或键的 ID。导入的单包不含 PMX，模型实体保持未绑定。始终保管工程、脚本及撤销所需的旧版本。带锁或资源的单包默认拒绝导出。确认只需复制可表示的动作与镜头时，可显式执行下列命令。工程内的保护和资源仍保留，回执列出锁数与资源数。

```powershell
dotnet $io export-vmd vmd-result/guarded.ydlp vmd-result/motion-only.vmd --motion-only
```

## 精修已有键的入段曲线

在已导入的 YDLP1 v2 中，以轨道 ID、目标键的绝对帧和通道为准。使用前请用 `show` 核实轨道与相邻键。示例基于下面自制的 source.ydlp。

~~~text
curve t0 @20 rotation 11 21 101 109
curve t3 @20 distance 17 98 110 71
~~~

四个数依次为 x1、y1、x2、y2，均为 0 到 127 的无符号十进制整数。骨骼可选 x、y、z、rotation。镜头另有 distance、fov，前三个通道作用于观察目标。指令顺序有效，shift 后要写移动后的帧号。仍通过 preview 核对，再用 apply 携带两端修订另存，undo 需保留旧包与脚本。修改不同通道可合在同一批。重复改同一键同一通道、无变化、无显式曲线、首键、相邻帧无内部整数采样、跨拍点、表情或不存在的键均拒绝，不自动插入。

预览的 segments 按键列出原记录 order、左键 left、原端点 from/to 和新端点 newFrom/newTo。incoming 是新入段内可能变化的整数帧区间，含起点不含终点。纯曲线还保护存储控制点的右键本身，edits.possibleImpact 包含该键。合并姿态修改或时移时仍检查原有的较宽邻域。锁、keep、solve 和容量约束照常生效。

changes 的 previous、controls 是固定版 Yukiori 读取的有效值。storedBefore、storedAfter 对应 show 的 curves 表。骨骼 64 字节表中，通道 c 的有效值在 16c 加 0、4、8、12。第 s 个分片包含从平坦表第 s 个字节开始的副本，可能跨过通道行边界。只同步所选通道可核对的副本。首表偏移 2、3 可能承载物理标记，无条件保留，因此 Z 和 rotation 的首表 x1 可与有效值不同。选中通道的非保留副本冲突则拒绝该项。其余通道、填充和未知字节保留。镜头每组线格式为 x1、x2、y1、y2。

以下命令从仓库根运行，前两项要求已构建编辑器和交换工具，第三项需要先由 Pmm/Checks/run.ps1 构建检查程序。输出目录必须未占用。

~~~powershell
python -B sample/vmd_curves.py $editor $io vmd-curves-result
dotnet $editor preview vmd-curves-result/source.ydlp vmd-curves-result/one.ydl
dotnet Pmm/Checks/bin/Release/net10.0-windows/Ydl.RasterChecks.dll --vmd-curves vmd-curves-result/edited.vmd
~~~

样例按独立字节偏移检查十个通道，再用固定版的骨骼曲线解码和镜头采样检查第 10 帧。只读首表的程序可能得到不同结果。未验证外部播放器的物理、显示或插值。

## 支持边界

- 仅 VMD 0002，固定 CP932、30 fps。头名称最多 20 字节，骨骼与表情名各 15 字节。保留尾空格、原始段内记录顺序和省略的尾部空段计数。同类同名不同帧属于同一轨道。同名同帧、两个轨道导出同名、不可编码、非规范重复字节拼法、非零填充或其他不能逐字节回写的数据拒绝处理。
- 采用 MMD 左手坐标，Y 向上。骨骼为模型单位位移与局部 xyzw 四元数，表情为标量权重，镜头为目标、欧拉弧度、有符号距离、1 至 179 度整数视角和透视标志。存储使用有限 float32，导出时按最短往返十进制核对。零四元数拒绝。非零四元数在未编辑时原样保留，旋转指令会归一化目标键。
- YDLP1 场景 v2 的 curves 统一为各通道 [x1,y1,x2,y2]，控制点 0 至 127。骨骼前 16 字节按四通道交织，余下 48 字节用 tail 原样保存。镜头六通道各按 x1、x2、y1、y2 保存。表情无曲线。导入和未改曲线的导出仍保存原表。编辑入段时见上文的分片约定。
- 帧号范围 [0,2147483647)。VMD 与场景 JSON 各限 4 MiB，合计最多 41943 条动作和镜头记录。拒绝空文件、非空灯光、自阴影、IK 或显隐段，以及多角色、solve 或 keep 烘焙。输出写新文件，发布前再次解码并校验。未验证其他创作软件的实际播放。

## 从 VMD 提取普通 PMM 补丁

`vmd-draft` 从一份 VMD 0002 的指定记录取值，为已重开的 YDL-PMM/1 工程生成一份新的普通 JSON 补丁。适合把修改过的手臂局部 X、X 曲线、表情权重或独立镜头距离带回原模板。支持本地相对依赖工程，也支持在 `vmd-draft` 前显式传入 `--pmx` 或 `--pmx-map`（见[外部 PMX 说明](Pmm/RELINK.md)）以重开引用外部模型库的工程；不解析 VMD 里的路径，也不会从同名角色中自动选择目标。无论是否启用外部 PMX，源 VMD、请求和新草稿均须放在工程同一目录（拒绝父级跳转、重解析点及覆盖既有文件），且输出草稿、回执与报错均严格脱敏，绝不泄露外部模型库或清单路径。

先构建 Ydl.Pmm。下面用[自制样例](sample/motion_return.py)生成同名双角色、工程和请求，再用新文件名手动走一遍确认流程。测试目录须未占用。

```powershell
$io = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
$d = 'motion-return-result'
python -B sample/motion_return.py $io $d
$project = "$d/base.ydlp"
$patch = "$d/reviewed.json"
dotnet $io info $project
dotnet $io vmd-draft $project "$d/local.vmd" "$d/actor-request.json" $patch
# 若工程使用外部模型库，在 vmd-draft 前传入 --pmx 或 --pmx-map：
# dotnet $io --pmx-map "$d/pmx-map.json" vmd-draft $project "$d/local.vmd" "$d/actor-request.json" $patch
Get-Content -Encoding UTF8 $patch
$preview = dotnet $io preview $project $patch | ConvertFrom-Json
$preview.changes | ConvertTo-Json -Depth 5
dotnet $io compare $project $patch $preview.token "$d/manual-review" 25,27,30,34,40
```

打开生成的 `manual-review/index.html` 对照。确认差异、目标和影响帧后才执行以下命令。

```powershell
$next = "$d/reviewed.ydlp"
dotnet $io apply $project $patch $preview.token $next
$check = dotnet $io info $next | ConvertFrom-Json
dotnet $io export $next "$d/reviewed.pmm"
dotnet $io undo $next $check.revision "$d/restored.ydlp"
```

### 请求与核对

在 `info` 里取当前 `revision`、`scope.actor` 和对应 PMX 的依赖摘要。也可用 `Get-FileHash -Algorithm SHA256` 核对模型和 VMD 原件。所有摘要均用大写十六进制。轨道 ID 和内部键见 `diagnose`。示例请求如下，替换其中三处摘要。

```json
{
  "revision": "当前工程修订",
  "sourceSha256": "VMD 文件摘要",
  "actor": 7,
  "modelSha256": "角色 7 的 PMX 摘要",
  "start": 0,
  "end": 76,
  "take": [
    {"track":"m7/b1","frame":30,"action":"x"},
    {"track":"m7/b1","frame":30,"action":"curveX"},
    {"track":"m7/f0","frame":34,"action":"weight"}
  ]
}
```

- 只接受现有内部键。帧窗左闭右开，须在授权选区内，覆盖整个插值影响区间并避开手工锁。一次选择中的缺键、冲突、重复、原值未变或不可表示字段都会阻止整份草稿发布。
- 角色 VMD 头须精确匹配目标 PMX 模型名。按稳定轨道对应的 PMX 名称、种类和帧号精确匹配。严格检查整份 VMD 的 CP932 和字节往返，同类不同名称在兼容归一化并去尾空白后重合则拒绝。保留原拼写和尾空格。VMD 不含可靠的角色身份，请手动核对来源。
- 局部 X 原符号、原单位，`curveX` 使用该键的入段控制点 x1、y1、x2、y2。表情 `weight` 范围 0 到 1。默认模式（省略 `extended` 或为 `false`）仅采用上述通道，不迁移其余位移、旋转、曲线或镜头参数。
- 镜头单独生成草稿，头名须为 `カメラ・照明`，目标轨道不得有父级。沿用工程的角色与模型校验。默认模式仅取 `camera` 的 `distance` 有符号值。相邻帧切镜必须同时选取前后两态，示例见 `camera-request.json` 与 `shot.vmd`，对应完成角色修改后的 `actor.ydlp`。
- 在请求中显式指定 `"extended": true` 时，可按需提取全通道普通补丁（各动作偏移与约束见 [PMM 通道说明](Pmm/CHANNELS.md)，自制复验见 [channels.py](sample/channels.py)）：
  - **骨骼**：`x`、`y`、`z`、`localQuaternion`（原生 XYZW 四元数，执行与 [局部四元数精修](Pmm/LOCAL_ROTATION.md) 相同的单位长度、半转、弧符号、控制标志及 IK/物理限制）、`curveX`、`curveY`、`curveZ`、`curveRotation`。此时 `unsupported.bone` 为 `["tail"]`（仍拒绝未映射字段名如 `rotation`）。
  - **表情**：`weight`。
  - **镜头**：`distance`、`lookX`、`lookY`、`lookZ`、`rotX`、`rotY`、`rotZ`、`fov`（1 至 179 整数）、`perspective`（VMD 字节 `0` 转为 `[1]` 透视，字节 `1` 转为 `[0]` 正交）、`easeX`、`easeY`、`easeZ`、`easeRotation`、`easeDistance`、`easeFov`。此时 `unsupported.camera` 为空数组 `[]`。
  - **骨骼 64 字节曲线读取**：按固定版 Yukiori 的有效分片偏移 `16*ch + {0, 4, 8, 12}` 取值（`curveX`：`0,4,8,12`；`curveY`：`16,20,24,28`；`curveZ`：`32,36,40,44`；`curveRotation`：`48,52,56,60`），忽略首分片保留物理字节 `c[2]`/`c[3]`，不要求跨分片副本一致。所选曲线仍须满足 `[0, 127]` 整数且 `x1 <= x2`。
  - **镜头 24 字节曲线重排**：VMD 各镜头通道按 `(x1, x2, y1, y2)` 存储，`vmd-draft` 转为 PMM 的 `(x1, y1, x2, y2)`（即 `[c[4*ch], c[4*ch+2], c[4*ch+1], c[4*ch+3]]`）。
- 回执的 `records` 列出采纳字段、目标及排除字段，`unsupported` 列出不转入的通道，`changes` 列出前后值、偏移及影响区间。只有所选值写进草稿。草稿脱离来源后可以手改。普通预览令牌绑定当前工程和补丁，后续应用不会重读 VMD 或原请求。来源或映射变化时重新生成，工程或补丁变化时重新预览。保留母版与回执以便复核。
