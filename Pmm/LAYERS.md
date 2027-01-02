# 把镜头、表情和手臂分层编排

在原生 PMM 已有拍点上推近，保护发饰，笑容晚半秒，再把手臂收一点。每层可单独开关。导演预览会给出实际要写的键、曲线、影响区间、运动观测和构图证据。选定后才另存。保留 .ydl 方便回到底稿重编，生成的 .ydlp 保存具体键，可继续手改。

## 先试一遍

从仓库根按 [构建说明](README.md) 准备 Ydl.Pmm。下面用 PowerShell 生成双人自制工程和多组正反例，输出目录需为新目录。

~~~powershell
$p = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/layers.py $p layers-result
$d = 'layers-result/studio'
$take = "$d/take.ydlp"
$script = "$d/direct.ydl"
$view = dotnet $p layers-preview $take $script | ConvertFrom-Json
$view.changes | Format-Table track, frame, targetFrame, action, before, after, impact
$view.after.boxes
$view.after.view.ranges
$view.after.unknownFrames
~~~

核对变化、被推迟的峰值和镜头安全后，用同一脚本、底稿与令牌另存。任何文本修改都应重新预览。

~~~powershell
$out = "$d/reviewed.ydlp"
dotnet $p layers-apply $take $script $view.token $out
dotnet $p info $out
dotnet $p export $out "$d/reviewed.pmm"
dotnet $p undo $out $view.nextRevision "$d/restored.ydlp"
~~~

## 改写成自己的版本

先用 import 划定角色、轨道、锁、作用窗和已知硬切。info 给出当前 revision，diagnose 列已有键，observe 和 camera 可用于标定骨骼与屏幕位置。每个关键点都是指定骨骼上的局部代理点，请按模型调整。下例使用 studio/direct.ydl 的主干，可先写[用途声明](../SCRIPTS.md) `ydl 1 layers`，正文首行需填底稿修订摘要。

~~~text
revision YOUR_REVISION
shot 19 76 0.04
protect hairpin m7/b5 0 3.3 -0.35
protect chin m7/b5 0 0 -0.35
protect pinTL m7/b5 -0.35 3.3 -0.35
protect pinTR m7/b5 0.35 3.3 -0.35
protect pinBL m7/b5 -0.35 2.75 -0.35
protect pinBR m7/b5 0.35 2.75 -0.35
box 52 hairpin 0.32 0.08 0.4 0.25

layer push on camera 20 76 0.75
key 52 distance -15
key 52 lookX -1
key 52 lookY 13
key 52 lookZ 0.2
key 52 easeDistance 40 4 80 120
key 52 easeX 32 8 92 120

layer smile on m7/f0 20 71 0.5
delay 15 24 34 44
key 34 weight 1

layer settle on m7/b1 20 51 0.5
delay 2 30 40
key 30 hingeZ -11
key 40 hingeZ -10
override settle 40 hingeZ -12.5
~~~

- UTF-8 文本，每行一条，可用 # 写注释。时间单位是 30 帧每秒。shot 给出检查窗 [起帧,止帧) 和四边最小留白比例，范围 [0,0.5)。至少一个 protect，依次填写唯一标签、角色骨轨和局部 XYZ。box 指定帧、标签、左、上、右、下，画面左上角为 (0,0)，右下角为 (1,1)。可以分段添加多组目标，必须同时达成。
- layer 依次填写唯一名称、on 或 off、轨道、开始、结束、权重。层窗包含在检查窗内，权重大于 0 且不超过 1。off 层保留定义但不参与写入，仍核对授权、键和通道。禁用镜头层后原 box 可能不再满足，需重新核对构图。
- key 用**底稿帧**指定已有内键，随后是通道与目标。按原值加上目标差乘权重混合。镜距、视点和表情输出到 PMM 单精度，手写全权重值须能用该浮点数的最短十进制表示。角度用度数，曲线控制点加权后四舍五入到整数。
- delay 写整数帧差和一个或多个底稿帧，正值延后，负值提前。也可写 key 30 move 32。时移始终按指定整数作用于整键，权重只混合幅度与曲线。多个键同时移动，不能相撞或交叉。表情原峰值 34 帧移动到 49 帧，权重从 0.85 调到 0.925。手臂原 40 帧移到 42 帧。
- override 给出已定义的层名、底稿帧、通道和替换值。按全权重覆盖该指令一次，仍走授权及安全检查。例中的 −12.5° 落在新 42 帧。不同层不能隐式覆盖同一轨同一键同一通道，同一旋转键不能混用多个轴。允许同一键同时改时刻和幅度。空计划、相同值重复写入均拒绝。

## 支持的原生通道

| 轨道 | 可写通道 | 约束 |
|---|---|---|
| camera | distance、lookX、lookY、lookZ | 无亲骨、透视、负镜距。视点为模型空间坐标。−17 向 −15 混合 75% 得 −15.5。 |
| camera | easeDistance、easeX、easeY、easeZ | 依次给 X1 Y1 X2 Y2，均为 0 至 127 的整数且 X1 ≤ X2。控制前键至此键的入段，保留其余曲线。 |
| 选中表情 | weight、move | 权重 0 至 1，沿用原生表情插值。 |
| 选中骨骼 | hingeX、hingeY、hingeZ、move | 沿 PMX 指定局部轴，原旋转须符合单轴，目标和相对变化均小于半圈。move 改整键时刻，保留其余通道字节。 |

相机角度、FOV、正交切换、亲骨、相机时移、任意多轴、骨骼曲线编辑、添加或删除键均不在这套指令内。层内须留出实际相邻键作为插值边界，入段曲线只需前键和到达键。changes 中 impact 是整数采样的半开影响窗，offset 是原生字段字节位置。分层检查还保护与窗外及锁相交的分数帧。原生相邻镜头键和项目声明的硬切都保留两侧状态，不能把调整穿过切点。可参考 travel/travel.ydl 的多段推拉和两个目标框。

## 审阅和后续手改

- before、after 均包括 view 与 motion。前者沿用 [摄影机检查](CAMERA.md)，逐整数帧及非切镜半帧核对边距、射线和近裁面几何。确认裁切、遮挡、穿墙或目标框未达成时拒绝候选，错误给出证据。半透明等不确定情况在 unknownFrames 和逐点记录中保留，确认前需人工查看。
- motion.traces 按整数帧记录实际镜头、表情、局部与世界姿态。锁住的手指局部键仍可能随手臂改变世界位置。未检的帧间轨迹、代理点以外的发饰轮廓、材质效果、物理、成片像素和表演质量需另验。
- studio/keys.json 是这次预览的 edits 数组，普通 preview 和 apply 可直接使用。样例逐字节核对两条路径产生的历史与原生 PMM。普通编辑不会运行导演的构图检查，改镜头时建议回到 .ydl 写 override 并重新预览。studio/fine.json 展示如何在已应用的工程中用新帧号继续改键。分层预览和普通编辑的令牌不可混用。
