# 调整 PMM 镜头节奏

[核对表情过渡](EXPRESSION.md) 可逐整数帧检查指定权重区间、保持和重叠，含未变轨与插入帧。

按 [构建说明](README.md#从公开源码构建) 生成 Ydl.Pmm。在仓库根目录执行以下命令，使用空闲的 timing-result 目录。[自制双人样例](../sample/timing.py) 还会生成一份逐帧烘焙的相机轨、一段固定同步脉冲、缩放前后工程和逐项预览。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/timing.py $dll timing-result
$book = 'timing-result/take.ydlp'
$plan = 'timing-result/slow.json'
$p = dotnet $dll retime-preview $book $plan | ConvertFrom-Json
$p.report.mapping
$p.report.changes | Format-Table track,objectIndex,frame,targetFrame,impact
$p.report.anchors
$p.report.morphSamples | ConvertTo-Json -Depth 6
```

预览不会写入工程。检查 report 中的取整、硬切修正、锁、连带影响和损失。接受后使用同一份请求与令牌另存，再导出 PMM 副本。

```powershell
$after = 'timing-result/accepted.ydlp'
dotnet $dll retime-apply $book $plan $p.token $after
dotnet $dll diagnose $after
dotnet $dll export $after timing-result/accepted.pmm
dotnet $dll inspect timing-result/accepted.pmm 932
dotnet $dll undo $after $p.token timing-result/reverted.ydlp
```

每次撤销回到前一个历史版本。继续编辑时按新帧和新选区定位，重新 preview。手写编辑仍使用旧版数组，重定时使用对象，二者可在同一份 YDL-PMM/1 历史中依次回放。旧版工具不能打开含新锁字段或重定时步骤的工程。保留原件、旧版本与全部依赖，不覆盖同名目标。

## 模型保留在外部目录

按[逐次选择 PMX](RELINK.md)核对编号、记录指纹、模型和贴图，构造 `$bind`。预览、事件审片和确认每次都需要同一组选择。重开、另导、撤销也要再次选择。请求、工程和历史记录都不能代替命令行授权。

```powershell
$p = dotnet $dll @bind retime-preview $book $plan | ConvertFrom-Json
$p.report.cuts
$p.report.locksAfter
# 确认计划后，在模板目录另存
$next = Join-Path (Split-Path $book) 'retimed.ydlp'
dotnet $dll @bind retime-apply $book $plan $p.token $next
dotnet $dll @bind info $next
```

运行 `python -B sample/retime_pmx.py $dll retime-pmx-result` 检查自制双人样例。将 [96,144) 的 48 帧拉至 72 帧，144 起顺延 24 帧。47/48 保持不变，119/120 变为 131/132。眨眼峰从 108 移到 114，原第 120 帧权重为零，变速后的第 120 帧仍在回落，对应原事件结束的是第 132 帧。样例核对骨骼、表情、附件、灯光等原生时间字段及其余全部字节。未重采样音频，未模拟物理或检测穿插。另导 PMM 保留原有模型引用，需在外部播放器中另行核实资源和播放效果。

## 时间映射

```json
{"start":420,"end":480,"speed":[1,4],"audioAnchors":[420,432,450,480,540]}
```

- [start,end) 是此次重定时的时间选区，作用于**所有角色及场景轨道**，包括普通手改选区外的角色。普通手改的 actor 和 tracks 约束继续生效，时间边界随动作换算。省略两个端点表示 [0,工程末帧+1)。工程末帧取各模型末帧和全轨关键帧的最大值，不按播放窗口裁剪。
- speed 为正整数分数 [分子,分母]，例如 1.8 倍写 [9,5]。也可用 "length":240 指定正整数目标长度。两者只能选一项。速度模式按分母除以分子缩放，长度模式按新旧帧数之比缩放。每个帧号独立计算相对起点的有理偏移，最近取整，恰好半帧向后。目标长度同样取整。区间之前不动，从 end 起整体平移长度差。绝不按逐帧累加的小数计算。
- report.mapping 给出原区间、目标区间、偏移与时长误差。changes 记录移动的键、原始对象编号、原帧、目标帧、可能受影响的半开区间和字节位置。error 的 numerator 除以 denominator 是相对理想位置的舍入误差，单位为帧。另加 cutAdjustment 才是硬切保真后的总偏差。画面修改没有增删键、烘焙或重新拟合曲线。
- 同一原帧的不同轨道共享同一个目标帧。每个原帧组成一个同步组，全轨键、外部亲保存区间起止、启用的播放起止、各模型末帧、当前帧与时间输入框都参加分组。两个游标字段按各自存储值定位，不强制互相覆盖。模型末帧保留作者存储的时间位置，不由最后一键重建。即使区间内只有游标或模型末帧，也不允许该组越过或并入另一组。禁用的播放端点保持原始字节，不参与排序。不同事件时间必须保持严格顺序，逐帧数据压缩后碰撞也会拒绝。遇到跨界、负数、整数溢出、空区间、失序链或不可保留的硬切时停止，不写半份工程。PMM 按稀疏 ObjectIndex 检查前后链接。写入时仅修改已核对的时间字段，重新解析并核对键身份、链接和标志位置。

## 锁与硬切

在 import 的选区文件中写入锁和已确认的硬切。先用 inspect 查看可选轨道。以下就是样例的约束。

```json
{
  "actor": 7, "start": 0, "end": 601,
  "tracks": ["m7/b1","m7/f0","m7/f1","camera"],
  "locks": [
    {"track":"camera","start":0,"end":421},
    {"track":"m7/f1","start":438,"end":456,"pin":"relative"}
  ],
  "cuts": [449]
}
```

- 默认 absolute，保留原绝对区间。旧、新相邻键之间的插值和首末保持都纳入冲突检查。即使锁内没有键，邻域变化也会拒绝整个请求。评估保守，未按内容相同自动解除锁。
- relative 将锁边界和事件按同一规则映射，保留锁内事件成员、严格顺序与同帧关系。区间塌缩或外部键挤入时拒绝。它不要求固定帧间距，也不保证空间接触。后续普通手改遵守重开后的位置。
- m7/state 同时保护显隐、IK、外部亲挂接和解除。保存的外部亲区间也按这条轨道的锁检查，绝对锁不允许区间边沿扫过，随动锁不允许边沿出入。骨骼轨的物理禁用位随原键保存。其余轨道包含 accessory/编号、light、gravity、shadow 和 camera。
- cuts 中的 449 表示相机 449 和 450 两个已有状态。先映射右态，再将左态放到紧邻的前一帧，所有与左态同步的事件同样修正。只框到一态时拒绝并指出两帧，需重新明确选区。没有声明的连续帧按普通键映射，工具不会从密度猜测切镜。

## 复核同一个事件

样例在 [420,480) 放慢至四分之一速后得到 [420,660)，之后后移 180 帧。1.8 倍得到 [420,453)，之后前移 27 帧。对照 original.json、slower-preview.json 和 slower-inventory.json，按轨道和 objectIndex 对齐。

| 事件 | 原帧 | 四分之一速 |
|---|---|---|
| 外部亲挂接、IK 关闭、附件出现、物理禁用 | 432 | 468 |
| 眨眼起、峰、收 | 438、444、450 | 492、516、540 |
| 相机两态及左态同步灯光 | 449、450 | 539、540 |
| 外部亲解除、IK 恢复、附件隐藏 | 456 | 564 |
| 播放范围与当前时间 | 432 至 540，当前 444 | 468 至 720，当前 516 |
| 两个模型及工程末帧 | 600 | 780 |

morphSamples 通过 Yukiori 的表情权重求值器，按同一条键比较前一帧、键值、后一帧及至下一个键的中点。样例笑容在第 421 帧首次出现正权重，保持段权重为 0.8。眨眼的首次正权重从 439 到 493，按新起点后的第一帧开始，不能把旧的首次正采样机械地乘四当成新的首次正采样。标量权重不能证明最终画面中的可见时刻。

音频始终保留原文件。audioAnchors 指定与动作原本同帧的固定音频锚点，必须对应已有轨道键，仅有时间标志的位置不能用作音频动作锚点。driftFrames 是新动作帧减去固定音频帧。样例用独立 WAV 脉冲核对，五点依次为 0、36、90、180、180 帧。工具不分析真实音轨或重采样。重算物理建议从静止状态覆盖 [0,新末帧+1)。未重演物理、未验证完整几何。未声明下方保护时，前后滑步、接触与选面穿插均未知。实际成片仍需另验。未知尾部、未启用的播放端点和非时间内容按原字节保留。

## 放慢后，脚还站稳吗？两只手还碰得到吗？

运行[公开自制样例](../sample/timing_contact.py)后，在同一个目录里比较 global-review.json 和 loss-review.json。前者保留了两人碰手和共同握住道具的动作。后者仅更改第二人根骨的插值，原整数帧仍对上，放慢后新增的帧却错开。预览会列出发生脱离的位置。

~~~powershell
python -B sample/timing_contact.py $dll timing-contact-result
$d = 'timing-contact-result'
$r = dotnet $dll retime-preview "$d/curved.ydlp" "$d/loss.json" | ConvertFrom-Json
$r.report.protection.windows[0].updated | Format-List firstDetached,firstUnknown,peakRange,peakRangeFrame
$r.report.protection.windows[0].updated.samples | Where-Object detached
~~~

在原重定时请求中追加 protection 即可。下面用 natural.ydlp 的右脚举例。支撑和接触可以分段写入 windows，或同时检查同一段。

~~~json
{"speed":[1,2],"protection":{"maxFrames":100,"windows":[
  {"actor":7,"foot":"m7/b6","start":12,"end":28,"slideBudget":0.01}
]}}
~~~

- 时间均按原工程的半开区间写入。links 列出原帧、目标帧和取整及切镜误差。original 和 updated 分别列出两侧世界读数。候选检查从映射起点至映射终点之前的每个整数帧，原段延至片尾时检查到实际新末帧。起止相撞、倒序或原段采样被挤出时拒绝。两侧各附最多一帧前后邻域，inside 为 false 的行只作上下文。maxFrames 是所有段两侧含邻域的总采样次数上限，重复段分别计费。
- foot 由创作者指定，按该骨世界原点相对于本段首帧的 XZ 距离检查，单位为模型单位。两侧均至少两帧，任一帧超出 slideBudget 就拒绝，firstSlip 和 peakDriftFrame 定位首次和最坏漂移。骨点不能证明脚底接地。
- contact 使用[接触测量](CONTACT.md)的同名请求。见 global.json 的两人掌缘和另一人握持 .x 的示例。要求指定的两个骨点或骨点与道具点之间的距离、来源骨点到目标有效三角面的最近距离均不超过 tolerance。指定 vertex 时还要求该蒙皮顶点到目标表面的距离合格。peakRange 是点距，peakSurfaceDistance 优先报告指定顶点，否则报告骨点到面的距离。contact 中保留两类命中、最近面、有效面数和退化面数。coveredFrames 为具有所需证据的段内帧数。隐藏或缺面等缺证据的帧用 firstUnknown 定位，不能当作接触成功。firstDetached 是有证据的首次脱离。开放表面的内外关系仍未知。
- 原稿和候选都须满足全部标注。失败预览的 token 为空，不能确认。请求、锁、预算或求值错误直接拒绝。成功时沿用上文的确认、另存、导出与撤销流程。重开会按历史重新验证。未请求保护时，报告不输出 protection 字段，旧历史和旧令牌保留原格式。加入保护后的工程需要支持该字段的新版本。
- 只读 Yukiori 求值的世界位置，包含父骨和 IK 影响。不改写局部通道，不自动补键或消除滑步。未检测连续时间、未指定的接触、物理或动作美感。

## 重定时后检查指定三角面

放慢动作会增加整数采样帧。即使原有关键时刻都没有穿插，新增的中间帧也可能出现交线。用下面的[自制样例](../sample/timing_surface.py)生成工程和请求，输出目录须尚未存在。

~~~powershell
python -B sample/timing_surface.py $dll timing-surface-result
$take = 'timing-surface-result/take.ydlp'
dotnet $dll retime-preview $take timing-surface-result/inserted.json
dotnet $dll retime-preview $take timing-surface-result/near.json
~~~

样例将速度减半。原稿第 17、18 帧对应新稿第 34、36 帧。检查 inserted.json 返回的 report.surface.updated.samples，找到新稿第 35 帧及其 pairs。交线两端在 hit.from 和 hit.to，单位为世界坐标。该帧没有原稿整数帧对应，differences 标为 inserted，不能据此断言原稿子帧一定没有穿插。mapping 中原第 19 帧因硬切修正映到第 39 帧。

在已有变速请求中加 surface，省略时沿用原有预览和工程格式。`protection` 和 `surface` 可以同时写入同一请求，任一未通过均不发放确认令牌且拒绝写出，联合复验见 [timing_combined.py](../sample/timing_combined.py)。

- start、end 给出原稿选区内左闭右开的帧窗。检查原稿和映射后窗口的每个整数帧，包括新增的中间帧。
- left 为所选角色，right 可选同角色、其他角色或附件。各组用 actor 或 accessory 指定一个存储编号，sha256 绑定对应 PMX 或 X 文件的 SHA-256 大写十六进制摘要，faces 列出从零开始的三角面编号，不可重复。附件编号与角色编号分开。
- maxPairs 限制两窗总帧数乘左右面数的积。maxVertices 限制两窗总帧数乘工程全部模型的顶点总数。超预算、摘要错误或无法绑定时终止。
- original 和 updated 分别记录两侧逐帧几何与面对应的判定。apart 为分离，cross 为内部相交。共用顶点、退化、边界接触、共面疑义或对象隐藏均不能证明分离。
- 只有一对一对应的帧才区分 existing、appeared、cleared。many-to-one 代表多个原帧压到同一帧，无法单独归因。只要发生这种合并，或任一侧任一面对应的判定并非分离，就不给确认令牌。near.json 演示近距离分离的可确认请求。应用和历史重放会重新检查。

这里只检查选定表面的整数帧几何，不推断实体内部、其他面、连续运动或物理重演结果。

## 重定时前后按动作事件审片

普通 compare 比较同一帧号。retime-compare 比较原帧与正式重定时映射得到的新帧。变速预览仍可独立使用，审片不写工程或确认动作。以下命令用[自制双人镜头](../sample/retime_compare.py)生成复核材料。两个输出目录都须尚未存在。

~~~powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/retime_compare.py $dll retime-compare-result
$book = 'retime-compare-result/take.ydlp'
$plan = 'retime-compare-result/stretch.json'
$pick = 'retime-compare-result/stretch-frames.json'
$p = dotnet $dll retime-preview $book $plan | ConvertFrom-Json
dotnet $dll retime-compare $book $plan $p.token event-review $pick
~~~

若工程依赖外部 PMX，每条命令都要按[逐次选择 PMX](RELINK.md)重新传入同一组 `$bind`。审片目录须为工程所在目录下的新目录。以下用已绑定的工程和对应请求替换上例的三个输入。

~~~powershell
$p = dotnet $dll @bind retime-preview $book $plan | ConvertFrom-Json
$review = Join-Path (Split-Path -Parent (Resolve-Path $book).Path) 'event-review'
dotnet $dll @bind retime-compare $book $plan $p.token $review $pick
~~~

令牌只确认候选，不能代替角色与记录指纹授权。两侧共用本次选择并核对模型与贴图摘要。缺失授权、依赖变化、输出已存在或绘制中断均不覆盖旧审片。图片可能呈现模型外观，请自行控制审片目录的访问范围。

每次审片按[后端选择](README.md)使用一个渲染器处理所有帧对的两侧。默认 auto 遇到设备或编译器不可用时丢弃本次暂存，整批用 CPU 重绘。modern-v2 要求全程硬件激活，否则失败且不发布目录。cpu 可显式固定。renderer.json 与 mapping.json、图像和网页一并发布。硬件报告的 samples 按帧对先左后右排列，CPU 报告的 samples 为空。后端不改变令牌或时序映射。内容错误不会因回退而被忽略。

自制 retime_compare.py 固定 CPU 生成参照。按 CI 运行 render_backend.py 后，用缺少 DXC 的副本核对全批回退和严格模式拒绝。真机复核使用完整构建并在第二个命令中指定 --hardware。两者均复用上述样例输出，输出子目录必须不存在。

~~~powershell
python -B sample/retime_backend.py pmm-result/without-dxc/Ydl.Pmm.dll retime-compare-result
python -B sample/retime_backend.py $dll retime-compare-result --hardware
~~~

打开 event-review/index.html 查看原帧和新帧。核对手势、表情、相机和切镜时机，确认后仍用 retime-apply 另存。审片重开同一工程，重算候选并校验预览令牌。选帧不参与工程令牌。同一候选可按不同选帧多次审片，每次指定已有父目录下的新目录。

- 选帧 JSON 示例为 `{"frames":[47,95,96,97,104,120,144,176],"maxSourceFrames":193}`。frames 是不重复的原整数帧，按时序显示。范围触及或跨过已声明的硬切时，自动补齐两侧，不跨切生成中间画面。maxSourceFrames 须覆盖原第 0 帧至工程末帧，供核查全部整数映射。
- mapping.json 记录工程版本、候选摘要、请求选帧、实际配对、同帧轨道键和标志、取整误差与硬切调整。配对按原帧递增显示。事件顺序仍须合法，硬切修正可以让相邻采样的新帧号倒序。merged 按全部有效原整数帧统计多对一，first、last 均含端点。同一 target 可以有多段，每段只含连续原帧，孤立帧的 first 等于 last。inserted 用左闭右开区间列出没有原整数对应的新帧。unpaired 列出因取整超出变速区间的原帧，不算作下一段的对应帧。选中这些帧会拒绝审片。
- [硬切压缩样例](../sample/retime_cut.py) 在 retime_compare.py 双人镜头上重排第二个硬切和相邻事件，用 [250,67] 压缩 [420,480)。448、449、450 依次映到 428、427、428。427 对应 445–447 和 449，428 对应 448 和 450–451。478、479 舍入到区间外的 436，只有 480 对应 436。
- compare.json 记录原帧 f、新帧 target、两张图、RGB 变化像素数、相机和表情权重。world.json 按帧对和角色骨号列出两侧世界位置与四元数。相同时间映射不保证画面一致，关键点之间的曲线取值可能因取整而改变。
- 样例把 [96,144) 拉到 72 帧。第 47、48 帧不动，119、120 映到 131、132，144 后移至 168。另一个 fast 样例将全局播放速度加倍，原 45、46、47 都映到 23，硬切右侧 48 映到 24。
- 支持项目内资源或逐次显式选择的本地 PMX，限 4:3 离屏审片。未模拟物理、连续播放或音频。不支持可见附件、背景媒体、需替代启动光照的工程或越过深度裁剪面的几何。审片失败不发布部分结果。

使用上述 `protection` 和/或 `surface` 保护时，`retime-compare` 与确认一样重新核验全部已声明保护。只有全部保护均通过的原请求及对应令牌才能审片。任一保护冲突时不发布目录，不能借用无保护或单保护预览的令牌。外部角色仍须逐次选择。
