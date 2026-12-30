# 只读检查 PMM 0001

先按[构建说明](README.md)生成 Ydl.Pmm。用 `legacy-inspect` 查看旧档的标头、缺失信息和记录。命令只读点名的本地 PMM 及可选的同目录 JSON，不打开模型、贴图、媒体或附件，不搜索原始路径，也不接受 `--pmx`。不会创建工程或写回磁盘。原有 `inspect`、`import`、编辑和导出仍仅支持 0002 模板。

以下命令在仓库根目录执行。[自制样例](../sample/legacy_inspect.py) 用独立字节布局构造两位同名角色和一个镜头，无需安装模型。输出目录须未占用。

```powershell
$io = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
$d = 'legacy-inspect-result'
python -B sample/legacy_inspect.py $io $d
dotnet $io legacy-inspect "$d/twins.pmm" 932
dotnet $io legacy-inspect "$d/twins.pmm" 932 "$d/partial.json"
dotnet $io legacy-inspect "$d/twins.pmm" 932 "$d/metadata.json"
dotnet $io legacy-inspect "$d/modern.pmm" 932
```

## 按顺序补充元数据

PMM 没有 ANSI 代码页标记。显式选择 932 或 936。0001 缺少模型轨道表，某个角色的轨道数会改变后续记录的读取位置。首次调用不传清单，拿到文件 `sha256` 和首个 `nextRequired` 后，从原模型的可靠记录核实清单。没有这些资料就停在当前步骤。不要按角色显示名、文件名或数量猜测。

以下是样例第一位角色的清单格式。两处占位值使用首次报告返回的大写十六进制摘要。完整样例可看生成的 `metadata.json`。

```json
{
  "sha256": "整个 PMM 的 SHA256",
  "models": [
    {
      "position": 0,
      "index": 7,
      "record": "nextRequired.record",
      "bones": [{"index":0,"name":"根"},{"index":1,"name":"腕"}],
      "morphs": [{"index":0,"name":"笑い"}],
      "constraints": [1]
    }
  ]
}
```

- `position` 是文件内从零开始的顺位。`index` 是该位置存储的编号，可以不连续。`record` 是编号单字节拼接路径记录原始 256 字节后的 SHA256，含填充字节。它不授予读取权限，也不是模型内容摘要。
- 按原模型顺序列全骨骼和表情。每项 `index` 须等于数组下标，名称非空。按原约束状态顺序填写 `constraints`，只接受互不重复且有效的骨骼下标。没有某类记录时给空数组。
- 清单必须从首个角色连续填写。每次以同一份 PMM 和更新后的清单复查。样例中的第二位角色是顺位 1、编号 19。读取器到达下一位角色之前，无法核实其位置。清单有误时可能在后面才发现错位。

## 如何判断结果

检查返回 JSON 时退出 0，先读 `status`。参数、身份摘要、清单结构或文件访问错误时退出 1。文件损坏与错误的外部数量有时表现相同，需同时核实原件和清单。

| status | 判读 |
| --- | --- |
| unrecognized | 未命中支持的标识 |
| header-only | 仅见标头，无法确认正文布局 |
| needs-metadata | `encountered` 只列已读到的记录，`nextRequired` 指向当前缺项，尚未确认后续角色 |
| invalid-layout | 按当前资料无法完整解码，可按 `failure.field` 和字节偏移复核 |
| parsed | 读取器已完成，查看 `parsed` 里的模型和相机记录，再核对内存写回结果 |

`headerVersion` 只来自标识。修改文件头不能转换布局。`modelListComplete` 仅表示按当前资料完成解析。`trackSource` 标明清单或内嵌来源。角色编号、轨道顺序、初始与追加键的物理偏移、对象号、前后链接、帧、局部位移、表情权重、约束状态和镜头距离可用于复核。名称以 UTF-8 的 SHA256 展示，报告不回显原始文本及本机路径。

`writerAccepted` 表示固定写入器接受这份文档，`byteExact` 比较内存中的全部字节。例如非标准真值可能被归一化。`unknownTail` 单列尾部长度、摘要和是否保留。即使字节完全一致，错误的外部名称或相同数量的顺序变化仍可能无法发现。原模型身份、轨道语义及未知尾部含义未验证。检查结果不证明可编辑性、视觉一致性或第三方兼容性。
