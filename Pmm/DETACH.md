# 在指定帧段解除模型外部亲

第 20 帧，角色 7 的手腕挂在角色 19 的根骨上。根骨每帧平移 0.125 个 PMX 单位、旋转 5 度。如果直接清空挂载，手腕会跳回自己肘部下的原始位置。用同一帧挂载时的世界变换反求局部位移和旋转，可以让手腕离开父角色后仍沿原路径运动，并能继续手改。

## 在自制样例上操作

按 [PMM 构建说明](README.md) 准备命令，从仓库根目录运行。使用新的输出目录。

~~~powershell
$p = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/detach.py $p detach-result
$d = 'detach-result/child-first'
$b = "$d/source.ydlp"
$q = "$d/request.json"
$review = dotnet $p detach-preview $b $q | ConvertFrom-Json
$review.changes | Format-List
$review.evidence.release
~~~

核对第一行模型状态变更和后面四个骨键。第 20 帧手腕应在世界坐标 (2, 11, 1)，朝向为绕 Z 轴 30 度，解绑后局部位移约为 (6.205, 0.9, 1)。第 24 帧恢复原有挂载。tilt 样例让普通根骨绕 X 轴转 60 度，目标仍绕 Z 轴转动。另一组 parent-first 样例把普通根骨转过 90 度，手腕局部旋转变成 −60 度，世界朝向仍为 30 度。第二个外部亲槽和跟随手腕的附件 8 保留原绑定。确认后另存。

~~~powershell
dotnet $p detach-apply $b $q $review.token "$d/copy.ydlp"
dotnet $p export "$d/copy.ydlp" "$d/copy.pmm"
dotnet $p inspect "$d/copy.pmm" 932
dotnet $p undo "$d/copy.ydlp" $review.nextRevision "$d/restored.ydlp"
~~~

## 输入与影响

- 在 import 的选区中同时授权骨轨和角色的 PMM 外部亲槽位，例如 `"tracks":["m7/b3"],"outsideParentSlots":[0]`。槽位从 0 起。只有附件授权时不能改模型状态。需要换附件亲骨时使用[双人交接](HANDOFF.md)。
- 从 info 取当前 revision 和目标 PMX 的 modelSha256，从 inspect 的 timing.models 和 timing.tracks 取 actor、slot、bone、parentActor 和 parentBone。骨号均用 PMM 名称表编号。frame 和 end 分别是现有的相邻两个非初始模型状态键。修改区间是左闭右开的 [frame, end)，末端仍执行原状态键。开始帧和前一帧必须挂在同一个指定目标上。
- 在 frame 前一帧到 end 帧之间，目标骨每帧都必须有键。两端保护键也要落在选区内。模型状态轨、目标骨或其子孙骨在这段闭区间上有锁即拒绝。保留原插值、可见性、IK 开关、其他槽、附件、编辑器保存姿态和未知尾段。maxFrames 至少要覆盖整个工程含首尾的整数帧数，预算不足时不截断。
- 支持可位移和旋转的普通骨，角色需完整映射骨名。拒绝模型整体挂载、物理接管、循环、参与者在操作段隐藏、目标骨受骨形变或特殊轴等不支持的控制，以及不能复现世界姿态的解。重开时从原件和历史重新计算，核对前后摘要。

## 判断结果

每个补偿帧以原挂载世界矩阵右乘普通父骨世界逆矩阵，减去静止骨偏移，写入 PMM 既有骨键的位移和四元数。求旋转前用局部前向和上向恢复正交基。四元数各非零分量只取当前单精度值及其两个相邻值，按原生键归一化后重建世界朝向，取角差最小的组合。再对原生字节重新解析和回放。evidence.samples 收录首尾、切点两侧、保护键和操作段各骨位姿。velocity 是每帧世界位移，angularVelocity 是每帧轴角向量，单位为度。比较工程全段每个整数帧所有 PMM 骨骼的位置、朝向及两种速度，操作段外另比较半帧姿态。release 还按交接检查的同一标准核对解除点的入速和出速，距离限 0.0001，角度限 0.001 度。原来就有突变时也会拒绝。

这些采样无法证明帧间任意时刻连续。尤其在下一状态键重新挂载时，原生播放器会截断跨挂载的插值。结果不涵盖最终渲染、物理和主观表演质量。后续手改可按普通 preview、apply、undo 流程处理，修改后的连续性需重新观测。
