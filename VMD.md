# 用 VMD 交换动作与镜头

用 Ydl.Pmm 读写 VMD 0002，用 Ydl 编辑导入的 YDLP1 单包。若已有 PMM，按 [模板流程](Pmm/README.md) 保留原始工程和依赖。交换命令不接受 YDL-PMM/1 外部模板工程，也不改变 PMM 的导入导出方式。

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
