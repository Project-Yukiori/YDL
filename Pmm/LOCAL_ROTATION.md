# 替换已有键的局部旋转

在 PMM 0002 工程中，对已选角色的普通可控骨骼，用 `localQuaternion` 指定一个绝对局部姿态。支持从复合旋转改到另一复合旋转。它不会求解目标、叠加角度、转换轴系、增删键或修改插值曲线。

以下补丁把角色 7 的 PMM 骨骼槽 1 在第 30 帧的旋转设为原生 **X、Y、Z、W** 四元数。使用父骨骼空间和 PMM 原有坐标约定。不要传世界旋转、欧拉角或 W 在前的数据。

```json
[{"track":"m7/b1","frame":30,"action":"localQuaternion","values":[0.5,-0.5,-0.5,0.5]}]
```

1. 用 `info` 和 `observe` 核对当前修订、轨道、父子关系及邻帧姿态。把上面的数组保存为 `edit.json`，按工程调整轨道和帧。
2. 执行 `preview take.ydlp edit.json`。检查 `changes` 中的原生 `before`、实际写入的 `after`、键偏移和半开区间 `impact`。例如相邻键在 25 和 35 帧，影响为 [26,35)。若同时移动邻键，按移动前后区间并集保护。锁定的是原生轨道，父骨骼的改变仍会传到子骨骼的世界姿态。
3. 使用本次预览的令牌执行 `apply take.ydlp edit.json TOKEN next.ydlp`。对新工程用 `observe` 复查局部旋转和子骨骼世界位置，按需 `export next.ydlp copy.pmm`。撤销使用 `undo next.ydlp REVISION prior.ydlp`，修订从新工程的 `info` 读取。使用[外部 PMX](RELINK.md) 时每条命令均须重新给出相应前缀。

## 写入边界

- 只改已存在的内部键，选择区内必须覆盖两侧插值影响，避开手工锁。每键只能指定一次旋转，包括与 `turnZ`、`hingeX/Y/Z` 的组合。
- 四个有限值转为 float32 后，长度平方与 1 的差须小于 0.000001。计算时归一化，选择与原键同半球的符号。反号等价，归一化后分量欧氏距离不超过 0.000001 的请求拒绝写入。不同补丁的令牌不可互换。
- 目标 W、原键与目标的点积、受影响邻键间改前和改后的点积，绝对值均须大于 0.00001。相邻键点积不得跨零。接近半转或会改变最短插值弧的请求需重新设计姿态。整批按最终相邻值复核。
- 支持携带正交自定义局部轴（`PmxBoneFlags.LocalAxis` / `0x0800`）的自由骨：要求 `|Dot(LocalXAxis, LocalZAxis)| <= 1e-3` 且可通过 Gram-Schmidt 正交归一化为 `Y = Normalize(Cross(Z, X))`、`Z = Normalize(Cross(X, Y))`（非正交或退化轴仍拒绝）；`inspect`、`bindings`、`observe`（`profile.bones`）与 `feedback summary` 均会为有效 `LocalAxis` 骨输出 `localAxis: { x, y, z }`（否则省略）。
- 不支持启用物理的工程、不可控或不能旋转的骨骼、固定轴（`FixedAxis` `0x0400`）、非正交或退化自定义局部轴、IK 控制器及其目标和链节、附加变换、物理后变形、外部亲骨骼标志和受骨骼变形影响的目标。单轴或带关节范围的求解请沿用相应专用入口。普通补丁不会推测人体活动范围。

自制双角色例见 [local_quaternion.py](../sample/local_quaternion.py)。在仓库根目录执行 `python -B sample/local_quaternion.py Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll quaternion-result`，使用新的输出目录。
