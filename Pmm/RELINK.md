# 模型库不随工程搬迁时怎样重开

先按[构建说明](README.md)生成 Ydl.Pmm。保留模板、附件、音频和其他项目内引用的相对位置。把工程放在模型目录之外。以下 PowerShell 示例使用两个同名角色，编号为 7 和 19。实际编号和代码页按原工程调整。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
$take = 'scene/take.pmm'
$inventory = dotnet $dll assets $take auto | ConvertFrom-Json
if ($LASTEXITCODE) { throw '先按下文核对编码' }
$page = $inventory.encoding.codePage
$inventory.actors | Format-List index,name,file,native,record
$inventory.other
```

若 [编码诊断](READBACK.md) 返回 `ambiguous`，查明来源后把上面的 `auto` 改成明确的 `932` 或 `936` 再运行。下文沿用已核对的 `$page`。

`native` 说明原引用在当前工程中的状态。绝对引用和越界引用显示为 `outside project`。命令只检查记录指向的项目内文件，不会搜索相似名称。用显示的编号和记录指纹选择一个本地 PMX。指纹取自角色编号和 PMM 路径记录原始字节，与候选文件的 SHA-256 不同。

```powershell
$a = $inventory.actors | Where-Object index -eq 7
$b = $inventory.actors | Where-Object index -eq 19
$lead = (Get-Item -LiteralPath 'models/lead.pmx').FullName
$other = (Get-Item -LiteralPath 'models/support.pmx').FullName
$bind = @('--pmx', 7, $a.record, $lead, '--pmx', 19, $b.record, $other)
dotnet $dll @bind assets $take $page
dotnet $dll @bind inspect $take $page
```

角色较多时也可以把绑定写进本地 JSON 清单，用 `--pmx-map manifest.json` 一次性传入（可多次传入或与 `--pmx` 混用，角色号不能重复）：

```json
{
  "actors": [
    { "actor": 7, "record": "<64-hex>", "file": "<absolute-path-to-lead.pmx>" },
    { "actor": 19, "record": "<64-hex>", "file": "<absolute-path-to-support.pmx>" }
  ]
}
```

清单文件须为 `.json`、体积不超过 4 MiB、严格匹配 camelCase 字段（不允许未知字段或空 `actors`），且清单路径与每个 `file` 均拒绝重解析点、`..`、UNC 与 ADS；`actor` 为 `0..255`，`file` 必须为绝对 `.pmx` 路径。

核对每个 `candidate` 的模型名、摘要和贴图状态。预检只列候选，轨道是否唯一匹配由 `inspect` 检查。首次导入前需要人确认角色与模型的对应关系，兼容的同名模型也可能有不同的外观。缺件先补齐。项目内仍能解析的角色可以省去对应的参数。

```powershell
dotnet $dll @bind import $take $page scene/scope.json scene/take.ydlp
dotnet $dll @bind info scene/take.ydlp
dotnet $dll @bind observe scene/take.ydlp scene/query.json
dotnet $dll @bind preview scene/take.ydlp scene/edit.json
# 核对预览后，将返回的 token 填到下一行。
dotnet $dll @bind apply scene/take.ydlp scene/edit.json TOKEN scene/edited.ydlp
dotnet $dll @bind export scene/edited.ydlp scene/copy.pmm
dotnet $dll @bind inspect scene/copy.pmm $page
```

- 每次调用都要在子命令前显式给出 `--pmx` 或 `--pmx-map` 前缀。支持全部 50 条工作流命令：`assets`、`bindings`、`inspect`、`import`、`info`、`seam`、`diagnose`、`observe`、`blend`、`advise`、`retime-preview`、`retime-expression`、`retime-compare`、`retime-apply`、`splice-preview`、`splice-apply`、`preview`、`impact`、`compare`、`apply`、`undo`、`export`、`pma-classify`、`export-pma`、`render-frames`、`render-video`、`render-morph-sheet`、`camera`、`solve-preview`、`solve-apply`、`layers-preview`、`layers-apply`、`snapshot`、`continuity`、`shot-preview`、`shot-apply`、`vmd-draft`、`vmd-preview`、`vmd-copy`、`detach-preview`、`detach-apply`、`grip-preview`、`grip-apply`、`handoff-preview`、`handoff-apply`、`clip-extract`、`clip-preview`、`clip-apply`、`feedback` 与 `mcp`。其中 `render-frames` 与 `render-video` 在处理 `.pmm` / `.ydlp` 输入时支持外部 PMX 前缀，对自包含的 `.pma` 输入则拒绝外部前缀；`render-morph-sheet` 在处理 `.pmm` / `.ydlp` 输入时支持外部 PMX 前缀，对独立 `.pmx` 输入则拒绝外部前缀；`vmd-draft` 同样强制同目录安全（源 `.vmd`、请求 `.json` 与新草稿 `.json` 均须与 `.ydlp` 位于同一目录，拒绝重解析点且绝不覆盖既有文件）与全路径脱敏（回执、草稿 JSON、`--report-v1` 与错误文本均不回显外部库或清单路径）。`continuity` 会用同一份外部选择同时打开前后两个工程，因此两工程共享相同角色编号和原始 PMM 路径记录。插键、动作库、交接、反馈等请求中的 `revision` 来自带前缀的 `info` / `feedback summary`，`modelSha256` 取自 `observe` 的 `profile.modelSha256` 或 `info` 的 `:pmx/编号`。`init-pmm`（可用 `--emit-pmx-map` 为新建 PMM 生成外部清单）、`legacy-inspect`、`export-vmd`、`import-vmd`、`clip-list` 以及 `sample` / `*-sample` 生成命令仍拒绝外部 PMX 前缀。脚本、工程、请求 JSON 和 MCP 工具参数均不能自行授予读外部文件的权限。不要把含本地路径的命令行、清单文件或终端历史公开。
- 只读指定 PMX 及其目录内实际引用的本地贴图。拒绝网络路径、父级跳转、重解析点及非贴图扩展名。识别 png、bmp、jpg、jpeg、tga、gif、tif、tiff、sph、spa、dds。对于模型目录内**无扩展名且磁盘上不存在**的导模残留材质/贴图引用（例如 `"lambert2"`），`assets` 汇报为 `"missing"`（而非 `"unsafe external texture"`），默认 `inspect` 与 `import` 拒绝并提示 `"missing dependency"`；而磁盘上**真实存在**的无扩展名文件、同扩展名目录、任意非贴图扩展名（即使不存在，如 `"evil.txt"` / `.json`）以及任何指向模型目录外的贴图引用（包括 `"../outside.png"`、`"../lambert2"` 等父级跳转或绝对路径）在外部 `--pmx` / `--pmx-map` 模式下（含 `assets`、`inspect`、`import`、`pma-classify`、`export-pma`、`render-frames`、`render-video` 与 `render-morph-sheet`）一律严格拒绝并汇报 `"unsafe external texture"` / `"unsafe non-texture file"`，**无论是否传入 `--allow-missing-dependencies` / `allowMissingDependencies: true` 均不放行**（`export-pma` 中的 `outside-model` 跳过路径仅适用于未启用外部 PMX 绑定的本地模式下、良性父级相对且扩展名合法的目录外贴图引用）。
- **缺失贴图容忍（`--allow-missing-dependencies`）**：当模型缺失合法贴图或存在上述不存在的无扩展名残留引用时，可对 `inspect` 与 `import` 显式传入尾随开关：
  - `inspect <input.pmm> <auto|932|936> --allow-missing-dependencies`
  - `import <input.pmm> <auto|932|936> <scope.json> <new.ydlp> --allow-missing-dependencies`
  导入后 `.ydlp` 会记录缺失贴图的完整性占位摘要，后续 `info`、`feedback summary`、`splice-preview`/`splice-apply`、`observe`、`pma-classify` 与 `render-frames`（自动继承或显式 `allowMissingDependencies: true`）均可直接操作该 `.ydlp`；若此前缺失的贴图在导入后于磁盘上新增或变更，`info` 等重开检查会严格触发 `"changed dependency"`。能核对摘要不保证当前解码器可预览。外部模式下所有非业务错误（包括 I/O 与重解析点拒绝）均会脱敏，避免泄露外部库或清单路径。写出路径受工程目录约束：`advise`、`compare`、`retime-compare`、`clip-extract`、`export-pma`（目标 `.pma` 须直接保存在源 `.pmm` 或 `.ydlp` 所在模板目录内，拒绝重解析点且绝不覆盖既有文件，详见[Modern .pma 导出与角色分类](PMA.md)）、`render-frames` 与 `render-morph-sheet`（输出目录须直接位于源模板目录内）、`render-video`（输出视频及可选 `contactSheetPath` 均须直接位于源模板目录内，详见[场景创建与 Modern V2 渲染](RENDER.md)）与 `feedback preview ... --frames` 等输出均须直接保存在工程同目录。`pma-classify` 与 `export-pma` 的 JSON 输出、跳过贴图摘要（仅含 `model`/`slot`/`reason`，其中 `model` 为 PMM 角色号）及错误文本均严格去路径，零外部库路径或清单文件名泄露。
- 新工程用 `:pmx/编号` 和 `:pmx/编号/贴图序号` 记录摘要，不持久化外部路径或清单文件名。旧工程仍用原相对键，多个角色共用的资源须保持相同内容。搬迁后可重新选择相同内容的文件。模板、模型或贴图变化时停止，保留旧版。确需更换内容时请重新导入并复核。
- **原生 PMM 副本保留模板中的原引用**，包括原有的绝对路径。外部选择不会写进 `.ydlp`、`.ydlm` 或导出的 `.pmm`（`export-pma` 会将所需模型与贴图字节自包含打包进 `.pma`，同样不持久化外部路径或清单文件名）。独立打开原生 `.pmm` 时可能缺件或指向其他同名文件，请先核对原引用。在 Ydl.Pmm 中另读副本时再次传入前缀。

[自制双角色测试](../sample/relink.py) 与 [全命令及 `--pmx-map` 回归测试](../sample/external_workflow.py) 可在空闲目录运行。

```powershell
python -B sample/relink.py $dll relink-result
python -B sample/external_workflow.py $dll external-workflow-result
```

## 导入前检查角色绑定

用 `assets` 核对资源。用 `bindings` 只读检查 PMM 0002 的骨骼和表情名称。以下命令在仓库根运行，自制样例需要一个尚不存在的输出目录。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/bindings.py $dll bindings-result
$take = 'bindings-result/project/mixed.pmm'
$r = dotnet $dll bindings $take $page | ConvertFrom-Json
foreach ($a in $r.actors) {
    $a | Format-List index,name,record,status,modelName,sha256,unique
    ($a.bones + $a.morphs) | Where-Object { $_.issues.Count } | ConvertTo-Json -Depth 6
}
# 手工确认要用的文件后，按角色编号和原始记录做单次选择
$record = ($r.actors | Where-Object index -eq 7).record
$file = (Resolve-Path bindings-result/project/actor.pmx).Path
dotnet $dll --pmx 7 $record $file bindings $take $page
```

示例输出保存在测试生成的 `bindings-result/report.json`。角色 7 的 `m7/b1` 有两种读法，`m7/b0` 和 `m7/b5` 争用同一个目标，角色 19 仍可逐项查看。单独换回模型后，PMM 中重复的轨道仍须核对。

命令成功输出 JSON 时退出 0。先看总表和每个角色的 `unique`。只有所有登记轨道都有唯一目标且无争用时才为真。模型缺失、不可访问或损坏时该角色为假，查看 `status`。模板无效、记录不符或授权参数错误时整条命令失败，退出 1。检查只读 PMM 和相应 PMX，不检查贴图、媒体、关键帧链及动作适配，也不表示同名模型身份相同。继续用 `assets`、`inspect` 和正式导入核验。正式导入仍在首个错误处停止。

按编号和记录摘要排序，骨骼和表情分别按 PMM 序号排列。每行 `id` 是稳定轨道号，`name` 是指定代码页的名称，`rawHex` 保留原字段字节，`readings` 列严格解码有效的 CP932、CP936 读法。每种不同读法与 PMX 名称逐字比较，保留尾空格。相同读法只匹配一次。候选按零起始 PMX 索引排列，可查英文名、骨骼父索引及变形层级，或表情面板及类型。这些信息仅供核对。无冲突的 `binding` 与 `inspect` 一致，有问题时为 null。

| issues | 含义 |
| --- | --- |
| unchecked | 没有可安全读取的模型，该轨道尚未检查 |
| unmatched | 没有任何读法命中 |
| duplicate-name | 同一读法对应多个 PMX 索引 |
| ambiguous-encoding | 不同读法分别命中，可与重名并存 |
| shared-target | 多条单候选轨道争用同一索引，后续轨道的 previous 指向首条 |

命令不保存选择、不修复名称、不写入工程。仅向可信人员分享含角色和轨道名称的报告。
