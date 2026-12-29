# 观测动作与模型

[步态与拉扯体检](RHYTHM.md) 用自制走路和发力片段对照原速、半速、碎步与支撑期漂移。

[角色与道具的空间关系](CONTACT.md) 从骨骼局部点和实际顶点测量到动态三角面的距离，核对接触、穿入与视线偏差。

先按 [PMM 入口](README.md) 构建命令。可从仓库根目录生成一套自制样本。

```powershell
$cli = "Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll"
python -B sample/observe.py $cli observe-result
dotnet $cli observe observe-result/twins/take.ydlp observe-result/summary-request.json
dotnet $cli observe observe-result/timed/edit.ydlp observe-result/follow-request.json
```

测试需要全新的输出目录。单独运行 `observe 工程.ydlp 请求.json` 时只将 JSON 写到标准输出。它按当前 YDL-PMM/1 修订重新核对原稿、模型、依赖和编辑历史，不改工程和编辑选区。下例用于样本中的双人镜头。

```json
{
  "actor": 7,
  "tracks": ["m7/b1", "m7/b4", "m7/f0", "camera"],
  "start": 17,
  "end": 65,
  "relativeTo": "m7/b3",
  "rapidDegreesPerFrame": 10,
  "verifyFrames": [19, 20, 30, 59],
  "regions": [
    {"label":"mouth", "min":[-0.8,13.8,-0.2], "max":[0.8,14,0]},
    {"label":"eyes", "min":[-0.8,14.4,-0.2], "max":[0.8,14.9,0]}
  ]
}
```

## 请求与证据

必填项为 PMM 存储的角色编号、非空且不重复的轨道列表、起止帧。轨道 ID 见 `inspect`，b 和 f 后是 PMM 名字表索引。可选本角色骨骼、表情及全局摄影机。允许只读观察编辑范围外的角色和帧。每秒 30 帧，采样从 start 到 end 前一帧，超出播放器有效帧拒绝。

默认每轨提供首末姿态、峰值与所在帧、停顿和快速段、切镜对。设 `"detail":true` 可取得 samples 逐帧姿态、速度、加速度和画像中的顶点索引。用 revision 和 request 复查版本与查询参数。长窗或高顶点数模型优先缩小查询范围。

- 从 start 执行 Yukiori 播放器 Seek，再逐帧 Advance。骨骼包含 IK 和外部亲求值，表情权重单独取动画曲线值。states 列出起点有效的模型键及后续变更，ik 与 parents 分别按约束骨和外部亲主体索引表排列。锁声明来自工程，保护局部键时仍可被父骨带动。
- verifyFrames 中每个帧另开播放器独立 Seek，逐一严格比较本次查询的世界矩阵、可求的局部矩阵、镜头参数、表情权重及参考骨。verified 的 equal 为 false 表示这两条路径给出了不同结果，需复查。
- MMD 左手坐标，Y 向上，长度用模型单位。世界姿态为 xyz 位置和 xyzw 四元数。骨骼相对 PMX 父骨的变换为世界矩阵右乘父骨世界矩阵的逆，根骨沿用世界矩阵，父骨没有 PMM 绑定或不可逆时局部量为空。该值含求解影响。摄影机报告眼位和 +Z 视向，distance 为有符号镜距，fov 用度。relativeTo 可给另一角色的骨，range 和 direction 为从参考骨到目标的距离与世界单位方向，重合时方向为空。
- 一阶差分归入后帧，速度用模型单位每帧。角速度取相邻姿态最短旋转的世界轴角向量，单位度每帧，整圈和半圈方向无法仅从端点还原。加速度取对应向量的差，每帧平方。峰值比较向量长度，并列取首帧，证据不足为空。weightChange 为相邻权重差绝对值峰值。
- holds 和 rapid 的 first、last 是连续变化步的后帧，含两端。完全相同的世界姿态及相关镜头参数或相同表情权重记录为停顿。只有指定正的 rapidDegreesPerFrame 才记录超过阈值的角运动。阈值由请求者决定，停顿和快速段的创作意图未知。
- 只按工程已确认的 cuts 将相邻摄影机两态配对。窗口只含一侧时 partialCuts 给出切镜左帧。跨切镜步跳过，速度和加速度重新积累。逐帧烘焙的相邻摄影机键仍计入普通运镜，除非声明切镜。

## 表情画像与人工校正

profile 保留角色原名、轨道原名、实际绑定的 PMX 名称和索引、静止网格包围盒、三角形数、骨位置及父子间距。位置型表情在蒙皮前以单位权重单独求值。moved 统计非零位移顶点，maxDelta 为最大位移长度，restBounds 为这些顶点在静止网格中的范围。其他类型的 supported 为 false，效果未知。

regions 是当前模型静止空间中含边界的长方体。hits 统计移动顶点落入各区域的个数。仅当全部移动顶点命中同一区域且无其他命中，才给出 inferred。未指定区域或区域有歧义时保留未知。人工校正可在请求中加入下列字段，把摘要替换为 profile.modelSha256 原值。

```json
{"corrections":[{"track":"m7/f0","modelSha256":"复制当前模型摘要","label":"嘴角上提"}]}
```

人工标签只覆盖本次报告的 label，同时保留 inferred、manual 和原始测量。摘要不匹配、重复校正或轨道不在本次表情列表内均拒绝。

## 样本复核与限制

- 比较 original.json 和 adjusted.json 的第 30 帧。手指局部姿态在浮点误差内相同，世界位置随手臂改变。第 50 至 58 帧手臂停顿，第 59 帧转动 16 度。第 19、20 帧切镜两态与后续平滑推镜分开统计。对照 other.json 的同名「笑い」，一个模型移动嘴角，另一个移动眼区。
- 比较 linked.json 与 follow.json。导出的 PMM 字节只变动 19 号角色第 450 帧手臂旋转。7 号角色手腕从第 432 帧挂到对方手臂，第 456 帧解除。期间手腕朝向与手指世界位置随之变化。aligned.json 将片段速度减为四分之一，眨眼峰从 444 移到 516 帧，切镜从 449/450 移到 539/540 帧。逐个对齐事件复核。
- 只支持关闭物理的工程。查询不渲染画面，不测接触、穿插、脚滑、道具关系、遮挡、实际可见性、音频同步或光照。附属物和背景仍须可定位并通过摘要核对。模型状态中的 visible 只表示键值。
- 自制重定时样本保存态光向量为零，播放器在首次 Seek 前需初始化场景。仅遇到该零向量且首光键方向有效时，在内存中借用该方向初始化，报告 substitutedSavedLight 和 warning。保留时间线所有光键，首键也无效则拒绝。该处理只用于观测，原稿、导出与渲染比较保持原行为。
