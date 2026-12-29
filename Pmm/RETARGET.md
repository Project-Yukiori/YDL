# 把一次轻点桌面的表演带到另一角色

选一段已有的手腕和肘部动作，在目标工程预览逐键变化，确认接触误差和手指跟随，再决定是否应用。片段采用 YDL-MOTION/1，本地使用，禁止据此推断再分发许可。确认自己已有相应权限后才设置 localReuse。来源标识与用途用不含个人信息的短标签，不填路径。

## 从自制件开始

在仓库根按 [构建说明](README.md) 准备 Ydl.Pmm，再运行下列 PowerShell。样例生成两个独立的外部模板工程、动作库、输入 JSON、已应用副本和逐次撤销结果。输出目录须为新目录。

~~~powershell
$p = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
$d = 'retarget-result'
python -B sample/retarget.py $p $d
dotnet $p info "$d/original/performance.ydlp"
dotnet $p clip-extract "$d/original/performance.ydlp" "$d/capture.json" "$d/library/repeat.ydlm"
dotnet $p clip-list "$d/library"
$project = "$d/other/performance.ydlp"
$clip = "$d/library/repeat.ydlm"
$request = "$d/placement.json"
$view = dotnet $p clip-preview $project $clip $request | ConvertFrom-Json
$view.map
$view.changes
$view.provisional.range
$view.after.range
$view.audit.motion
~~~

核对 digest、source、限位、变化键、受影响的世界骨和 losses。确认后用同份指令与本次令牌另存。下面的输出名避开样例已生成的副本。

~~~powershell
$next = "$d/other/repeated.ydlp"
dotnet $p clip-apply $project $clip $request $view.token $next
dotnet $p info $next
dotnet $p export $next "$d/other/repeated.pmm"
dotnet $p undo $next $view.nextRevision "$d/other/restored.ydlp"
~~~

## 选择自己的片段

1. 先用 import 创建源与目标各自的 .ydlp，分别授权选定角色、帧窗和轨道。可参考 original-scope.json 和 other-scope.json。用 info 取当前 revision 和 PMX 文件的 SHA-256。用 [observe](OBSERVE.md) 核实骨骼绑定、解剖对应、比例和方向。PMM 槽号与 PMX 骨序分别核对。
2. 按 capture.json 填 origin、purpose、localReuse、touch 和 motion。标签只接受 1 至 64 个字母、数字、短横线或下划线。motion 沿用 [单轴求解](SOLVE.md) 的 contact 请求，窗口为左闭右开，joints 从远端到近端列出 1 至 4 根直接相邻的子骨。每项给 track、pmxIndex、axis、min 和 max。touch 指向窗内一个非边界的已接触帧。goal.point 为末端骨局部点，targetPoint 为可见 .x 附件局部点，axis 是用于观测的方向。先实测距离及网格表面，达标才提取。提取仅读源工程。
3. 将单个 .ydlm 拷入自己的本地库即可脱离源工程。clip-list 只列指定目录下的片段，输出文件名、来源、用途、绑定、帧数、接触偏移和摘要。核对提取时的可信摘要，显式选择文件及 digest。摘要用于发现变化，不能证明作者身份或授予许可。保留原始编码，手改或重新排版会导致校验失败。
4. 按 placement.json 填目标 modelSha256、相同 purpose、digest、源轨数组 from 和目标 motion。from 与片段的远端到近端顺序一致，每项逐一对应目标 joints。目标 goal.point 用空数组明确请求按最远端骨段长度比换算。另给目标 accessory 和 targetPoint，单位与该附件的本地坐标一致。手动标定迭代次数、距离、角速度与角加速度预算。源与目标工程的 revision 独立，修改任一待应用参数后重新预览。
5. 新历史保存片段摘要、来源、用途、使用范围和实际编辑。重开或二次编辑无需片段文件。info 的 clips 可追溯应用记录。目标 .ydlp 仍依赖本身原模板与资源，导出 PMM 不携带 YDL 来源历史，保留旁档。

## 读懂本例

| 项 | 来源 | 目标 |
|---|---|---|
| 帧窗与接触拍 | [1,8) 的 4 | [13,20) 的 16 |
| 手腕和肘 PMX 序号 | 3、2 | 4、3 |
| 腕段长度 | 约 1.4 | 约 1.68，肘段另行缩短 |
| 选定局部 Z | 模型 +Z | 模型 −Z，角度换号 |
| 掌心代理点 | (0,−0.56,0) | 约 (0,−0.672,0) |

只提取选中轨的单轴角、绑定、必要的父子静止偏移和接触代理点。记录坐标约定、单位、版本和源修订摘要，不打包原模型、文件路径、曲线、未选轨或附件。按 MMD 模型单位、30 帧每秒和角度制工作。目标用自己的静止骨架与关键帧曲线，接触拍再按目标世界中的真实表面和显式标定点做受限 FK 修正。样例映射后误差约 0.347853，腕部局部角修到约 −30° 后约 0.000000119。before 为目标原稿，provisional 为映射后，after 为修正后原生回读。正例的 9 个改动均是已有的旋转键。

## 边界与损失

- 只支持双方唯一且同名、解剖对应经人工核对、静止父子方向归一化后相等、选定单轴同向或反向的独立 FK 链。逐段报告 rest、basis、scale 和 sign。重名或缺失先按绑定诊断修复。方向不符时检查错误信息中的两侧基向量和静止偏移，改选可对齐的轴或先在原工程重新标定。不猜测左右镜像、扭转、任意朝向、异名或未知尺度。
- 双方窗口等长，逐帧已有键，选中骨无局部平移且首尾角为零。保留两端和窗外插值，核边界外半帧、邻步、相机、受影响的骨和可见附着物。内窗选中骨与手动锁交叠即拒绝。子骨局部键受保护仍可能随父级改变世界位置。
- 仅保证指定帧的末端代理点与目标附件表面和目标点的几何关系。目标不可依赖受调角色。未承诺实际指尖、连续滑移、多点接触、IK、附加变形、外部亲、物理、遮挡或成片效果。无有效方向的保存灯光沿用骨骼观测的只读替代标记，不作光照结论。
