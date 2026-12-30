# 模型库不随工程搬迁时怎样重开

先按[构建说明](README.md)生成 Ydl.Pmm。保留模板、附件、音频和其他项目内引用的相对位置。把工程放在模型目录之外。以下 PowerShell 示例使用两个同名角色，编号为 7 和 19。实际编号和代码页按原工程调整。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
$take = 'scene/take.pmm'
$inventory = dotnet $dll assets $take 932 | ConvertFrom-Json
$inventory.actors | Format-List index,name,file,native,record
$inventory.other
```

`native` 说明原引用在当前工程中的状态。绝对引用和越界引用显示为 `outside project`。命令只检查记录指向的项目内文件，不会搜索相似名称。用显示的编号和记录指纹选择一个本地 PMX。指纹取自角色编号和 PMM 路径记录原始字节，与候选文件的 SHA-256 不同。

```powershell
$a = $inventory.actors | Where-Object index -eq 7
$b = $inventory.actors | Where-Object index -eq 19
$lead = (Get-Item -LiteralPath 'models/lead.pmx').FullName
$other = (Get-Item -LiteralPath 'models/support.pmx').FullName
$bind = @('--pmx', 7, $a.record, $lead, '--pmx', 19, $b.record, $other)
dotnet $dll @bind assets $take 932
dotnet $dll @bind inspect $take 932
```

核对每个 `candidate` 的模型名、摘要和贴图状态。预检只列候选，轨道是否唯一匹配由 `inspect` 检查。首次导入前需要人确认角色与模型的对应关系，兼容的同名模型也可能有不同的外观。缺件先补齐。项目内仍能解析的角色可以省去对应的参数。

```powershell
dotnet $dll @bind import $take 932 scene/scope.json scene/take.ydlp
dotnet $dll @bind info scene/take.ydlp
dotnet $dll @bind observe scene/take.ydlp scene/query.json
dotnet $dll @bind preview scene/take.ydlp scene/edit.json
# 核对预览后，将返回的 token 填到下一行。
dotnet $dll @bind apply scene/take.ydlp scene/edit.json TOKEN scene/edited.ydlp
dotnet $dll @bind export scene/edited.ydlp scene/copy.pmm
dotnet $dll @bind inspect scene/copy.pmm 932
```

- 每次调用都要显式给出前缀。支持上面的命令以及[只读组合表情检查](BLEND.md)的 `blend`、`diagnose`、`advise`、`compare`、`undo`、[变速](TIMING.md)的 `retime-preview`、`retime-compare`、`retime-apply` 和[插键](KEYS.md)的 `splice-preview`、`splice-apply`。插键请求的 `revision` 来自带前缀的 `info`，`modelSha256` 取自同一角色的 `observe` 返回值 `profile.modelSha256`。脚本、工程、请求 JSON 和 MCP 均不能自行授予读外部文件的权限。不要把含本地路径的命令行或终端历史公开。
- 只读指定 PMX 及其目录内实际引用的本地贴图。拒绝网络路径、父级跳转、重解析点及非贴图扩展名。识别 png、bmp、jpg、jpeg、tga、gif、tif、tiff、sph、spa、dds。能核对摘要不保证当前解码器可预览。建议和审片目录须直接放在工程旁。
- 新工程用 `:pmx/编号` 和 `:pmx/编号/贴图序号` 记录摘要。旧工程仍用原相对键，多个角色共用的资源须保持相同内容。搬迁后可重新选择相同内容的文件。模板、模型或贴图变化时停止，保留旧版。确需更换内容时请重新导入并复核。
- **原生 PMM 副本保留模板中的原引用**，包括原有的绝对路径。外部选择不会写进副本。独立打开时可能缺件或指向其他同名文件，请先核对原引用。在 Ydl.Pmm 中另读副本时再次传入前缀。

[自制双角色测试](../sample/relink.py) 可在空闲目录运行。

```powershell
python -B sample/relink.py $dll relink-result
```
