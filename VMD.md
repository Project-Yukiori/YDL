# 用 VMD 交换动作与镜头

用 Ydl.Pmm 读写 VMD 0002，用 Ydl 编辑导入的 YDLP1 单包。若已有 PMM，按 [模板流程](Pmm/README.md) 保留原始工程和依赖。`import-vmd` 和 `export-vmd` 面向独立单包。要采用部分局部值，见[从 VMD 提取普通 PMM 补丁](#从-vmd-提取普通-pmm-补丁)。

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

## 支持边界

- 仅 VMD 0002，固定 CP932、30 fps。头名称最多 20 字节，骨骼与表情名各 15 字节。保留尾空格、原始段内记录顺序和省略的尾部空段计数。同类同名不同帧属于同一轨道。同名同帧、两个轨道导出同名、不可编码、非规范重复字节拼法、非零填充或其他不能逐字节回写的数据拒绝处理。
- 采用 MMD 左手坐标，Y 向上。骨骼为模型单位位移与局部 xyzw 四元数，表情为标量权重，镜头为目标、欧拉弧度、有符号距离、1 至 179 度整数视角和透视标志。存储使用有限 float32，导出时按最短往返十进制核对。零四元数拒绝。非零四元数在未编辑时原样保留，旋转指令会归一化目标键。
- YDLP1 场景 v2 的 curves 统一为各通道 [x1,y1,x2,y2]，控制点 0 至 127。骨骼前 16 字节按四通道交织，余下 48 字节用 tail 原样保存。镜头六通道各按 x1、x2、y1、y2 保存。表情无曲线。导入后可查看控制点，当前编辑指令不直接改写曲线。
- 帧号范围 [0,2147483647)。VMD 与场景 JSON 各限 4 MiB，合计最多 41943 条动作和镜头记录。拒绝空文件、非空灯光、自阴影、IK 或显隐段，以及多角色、solve 或 keep 烘焙。输出写新文件，发布前再次解码并校验。未验证其他创作软件的实际播放。

## 从 VMD 提取普通 PMM 补丁

`vmd-draft` 从一份 VMD 0002 的指定记录取值，为已重开的 YDL-PMM/1 工程生成一份新的普通 JSON 补丁。适合把修改过的手臂局部 X、X 曲线、表情权重或独立镜头距离带回原模板。工程必须能用本地相对依赖重开。命令不接受 `--pmx`，不解析 VMD 里的路径，也不会从同名角色中选择目标。源 VMD、请求和新草稿放在工程同一目录。

先构建 Ydl.Pmm。下面用[自制样例](sample/motion_return.py)生成同名双角色、工程和请求，再用新文件名手动走一遍确认流程。测试目录须未占用。

```powershell
$io = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
$d = 'motion-return-result'
python -B sample/motion_return.py $io $d
$project = "$d/base.ydlp"
$patch = "$d/reviewed.json"
dotnet $io info $project
dotnet $io vmd-draft $project "$d/local.vmd" "$d/actor-request.json" $patch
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
- 局部 X 原符号、原单位，`curveX` 使用该键的入段控制点 x1、y1、x2、y2。表情 `weight` 范围 0 到 1。只采用指定通道，不烘焙世界运动，不迁移骨骼旋转、物理或 IK。
- 镜头单独生成草稿，头名须为 `カメラ・照明`，目标轨道不得有父级。沿用工程的角色与模型校验。取 `camera` 的 `distance` 有符号值。相邻帧切镜必须同时选取前后两态，示例见 `camera-request.json` 与 `shot.vmd`，对应完成角色修改后的 `actor.ydlp`。
- 回执的 `records` 列出采纳字段、目标及排除字段，`unsupported` 列出不转入的通道，`changes` 列出前后值、偏移及影响区间。只有所选值写进草稿。草稿脱离来源后可以手改。普通预览令牌绑定当前工程和补丁，后续应用不会重读 VMD 或原请求。来源或映射变化时重新生成，工程或补丁变化时重新预览。保留母版与回执以便复核。
