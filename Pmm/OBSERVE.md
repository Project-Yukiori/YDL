# 观测动作与模型

[查询原始键、邻键和同帧眼位](READBACK.md) 说明 `keys` 与 `observe` 的 `eyeLandmarks` 选项。

[步态与拉扯体检](RHYTHM.md) 用自制走路和发力片段对照原速、半速、碎步与支撑期漂移。

[角色与道具的空间关系](CONTACT.md) 从骨骼局部点和实际顶点测量到动态三角面的距离，核对接触、穿入与视线偏差。

[表情安全分析与目录图谱](MORPH_SAFETY.md) 用纯几何聚类与风险标记检查时间线互斥冲突、叠权与眼部异常，并渲染正面表情图谱。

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
- 默认运动学观测（未启用 `physics`）面向关闭物理的工程，不渲染画面，不评估实际像素可见性、音频同步或光照；需检查骨架解剖、脚底接地与脚滑、自穿模/道具穿模、纯 CPU 无头 `BepuMmd` 物理或曲线流畅度时，可按需启用下方 `anatomy`、`floor`、`selfCollision`、`physics` 与 `fluidity` 可选审计段。附属物和背景仍须可定位并通过摘要核对。模型状态中的 visible 只表示键值。
- 自制重定时样本保存态光向量为零，播放器在首次 Seek 前需初始化场景。仅遇到该零向量且首光键方向有效时，在内存中借用该方向初始化，报告 substitutedSavedLight 和 warning。保留时间线所有光键，首键也无效则拒绝。该处理只用于观测，原稿、导出与渲染比较保持原行为。

## 指定位置后复核姿态

可在 observe 的原有请求中添加 poseIntent。省略时沿用原报告。使用新目录生成同一场景的自制对照，逐帧结果在 poseIntent.samples，问题区间在 poseIntent.intervals。

~~~powershell
python -B sample/pose_intent.py $cli pose-intent-result
$take = 'pose-intent-result/front/take.ydlp'
dotnet $cli observe $take pose-intent-result/wave-request.json
dotnet $cli observe $take pose-intent-result/side-request.json
dotnet $cli observe $take pose-intent-result/support-request.json
dotnet $cli observe $take pose-intent-result/give-request.json
~~~

### 绑定与标定

- revision 取当前工程修订，modelSha256 取所选角色的模型摘要。source 为 tracks 中该角色的 PMM 骨轨，point 为骨局部作用点。三元向量按 X、Y、Z 排列。vertices 可另给绑定模型的零基顶点编号检查镜头。采样使用当前求值结果。
- target 指定位置目标，facing 独立指定朝向参照。两者各有 frame 和局部 point。frame 可用 world、camera、骨轨或附件存储号（例如 a8）。角色骨与附件须分别给出对应 PMX 或 X 文件的大写十六进制 sha256。摄像机原点在眼点，局部 +Z 为观察方向。targetFrame 和 facingFrame 保存世界原点和三根变换后的单位基，附件包含缩放。
- axis 是作者给出的有向局部作用轴。facing.axis 给出参照坐标中的期望方向，省略时取作用点指向参照点的方向。两点重合时方向未知。cameraDegrees 仅表示作用轴和朝镜头方向的夹角，正交机位取反向平行光线。工具不会从距离、无符号法线或骨名猜掌心。
- twistAxis 是作者在父骨坐标中给出的单位扭转轴，可输入非零向量归一化。按求值后的子骨世界矩阵乘父骨世界逆矩阵算相对旋转。bendDegrees 是该轴旋转前后的夹角，twistDegrees 将相对四元数向量部投影到该轴后取最短有符号扭转角，范围 (−180,180]。接近半转弯折时投影病态，扭转未知。无父骨绑定或缺标定时不从局部键补猜。
- intent 是作者声明，省略时仅列出观测与复看提示。仅在已声明时可给 limits。position 为距离上限，facingDegrees、bendDegrees、absoluteTwistDegrees 为角度上限，travel、worldStepDegrees、jointStepDegrees 为相邻整数帧位移、世界转角、相对转角上限。clearRays 可声明需要检查画面阻挡。各数值限值均由请求指定。区间左闭右开，帧间量记在后帧，声明的硬切处断开。verifyFrames 另做独立跳帧复核。

### 读图与复看

anchorFraming 只投影局部作用点，不向骨内原点发射遮挡射线。view.points 只列作者指定的表面顶点，同角色其他表面和前景物体均可遮挡。显式要求 clearRays 时，checks.clearRays 在任一顶点被挡时为 false，全部射线畅通时为 true。未选顶点、射线未投或信息不足且无已知遮挡时为 null，报告 rays unknown。未声明时仅提示复看，不判限值。

anchorFraming 与 view.points 的 margins 依次为距左、上、右、下边界的归一化距离。framing 只表示构图。visibility 与 hits 来自近裁剪面到目标点的有限射线，计入已发布模型、道具、单面、透明孔与缺失信息。画外不发射，缺场景信息时不能仅凭入框判定可见。射线畅通也不证明整片掌面可读。结合 cameraDegrees 和选中的多个掌面顶点复看。未验证连续时间、物理、最终渲染或表演效果。

- 挥手对照第 16 至 20 帧。腕心不动，第 17、18 帧绕 Y 轴分别转正负 90 度。side 用同一帧改为作者声明的侧手方向。reverse 改为反向机位，occluded 增加前景挡板。mirror 和 other-axis 更换接收方向或局部标定轴。
- 递物对照第 31 至 33 帧。道具随另一角色移动，接手腕心跟随目标，第 32 帧刻意改变方向。支撑对照第 4、5 帧，同时请求 contact 判断桌面距离。两帧作用点相同，局部作用轴朝向相反。uncalibrated 省略轴时距离证据仍在，正反未知。

## 表情安全时间线审计（morphSafety）

可在 `ObservationRequest` 中加入可选对象 `morphSafety`，对同一窗口 `[start, end)` 运行纯几何、模型无关的面部表情安全审计（无任何硬编码表情名黑名单）。**省略 `morphSafety` 时，`observe` 的普通 JSON 输出与 `--report-v1` 摘要均保持零变更。**

```json
{
  "actor": 7,
  "tracks": ["m7/f0", "m7/f1"],
  "start": 17,
  "end": 65,
  "morphSafety": {
    "activeThreshold": 0.05,
    "overstackLimit": 1.05,
    "detail": false,
    "includeOtherPanel": true
  }
}
```

- **请求参数**：
  - `activeThreshold`（默认 `0.05`）：表情有效权重激活阈值；
  - `overstackLimit`（默认 `1.05`）：同聚类或重叠区域有效权重叠加触发 `MORPH_OVERSTACK` 的上限；
  - `detail`（默认 `false`）：默认以**摘要优先**方式将连续发现帧归并为左闭右开区间 `[start, end)`，仅汇报各区间的 `peakFrame` 与 `peakWeights`；设为 `true` 时额外输出逐帧详细记录；
  - `includeOtherPanel`（默认 `true`）：是否将通过头部相关性筛选的 PMX Panel 4（其他）表情纳入审计（设为 `false` 时仅审计眉/眼/口 Panel 1–3）。
- **求值与输出结构**：静态编目对 `Group` 与 PMX 2.1 `Flip` 槽位取递归并集，时间线逐帧审计对 `Flip` 表情按 `SelectFlipSlot` 精确选槽求值；检测 `MUTUAL_EXCLUSION_CONFLICT`、`MORPH_OVERSTACK`、`PUPIL_SCALE_CAUTION`（含去均值连通岛混合虹膜缩瞳检测）、`EYE_WIDEN_CAUTION`（`severity: "caution"`，`counts.eyeWiden`，对应巩膜 `EyeWhite` 纵向扩张的 `EYE_WIDEN_RISK`）与 `EYE_OVERLAY_CAUTION`。对于洁净短交叉淡变（`1..6` 帧、恰好 2 轨、在 `[ivStart - 1, ivEnd]` 上严格反向单调淡出/淡入且 `peakWeightSum <= overstackLimit`），`MUTUAL_EXCLUSION_CONFLICT` 自动降级为 `severity: "info"` 并标注 `isCrossfade: true`，计入 `counts.crossfadeTransitions` 而非 `counts.mutualExclusion`（平叠、`>= 7` 帧、超限或 `>= 3` 轨重叠仍保持 `severity: "warning"` 计入 `counts.mutualExclusion`）。传入 `morphSafety` 时，普通模式以 `{ observation, ..., morphSafety }` 顶层封装返回（可与 `poseIntent`、`contact`、`rhythm` 及下方 M13A 导演审计并存），`--report-v1` 摘要附加 `hasMorphSafety: true`。完整聚类规则（`mouth_primary` / `mouth_modifier` / 空间重叠切分 `eyelid_*` 与 `eyebrow_*` / `decal_or_sparse_overlay`）与风险标记定义见[表情安全分析与目录图谱](MORPH_SAFETY.md)。

## 导演综合体检审计（`anatomy`、`floor`、`selfCollision`、`physics`、`fluidity`）

除 `poseIntent`、`contact`、`rhythm`、`morphSafety` 之外，`ObservationRequest` 支持 5 个可选的导演审计段。全部采用严格 camelCase DTO 校验（未知字段触发零泄露 `(allowed: ...)` 诊断，且在 `pipeline-preview` Pass 0 前置校验阶段即拦截非法参数）；**全部省略时，`observe` 的普通 JSON 输出与 `--report-v1` 原有 13 键摘要保持零变更。**启用任意一项或多项时，普通模式将各段输出置于顶层键 `report["anatomy"]`、`report["floor"]`、`report["selfCollision"]`、`report["physics"]`、`report["fluidity"]`（连同 `observation` 一起返回），可在 CPU-only 环境下直接运行：

```powershell
$cli = "Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll"
python -B sample/m13a_director_audits.py $cli m13a-director-audits-result
```

### 通用骨架角色覆盖（`rig` / `RigRoleOverrides`）

`anatomy`、`floor`、`selfCollision` 与 `fluidity` 共用可选的 `autoBind`（默认 `true`）与 `rig`（`RigRoleOverrides`）对象。默认开启 `autoBind` 时自动识别标准 MMD A-pose、T-pose 与斜轴 `LocalAxis`（`0x0800`）人型骨架，并将缺失骨骼如实记入 `unknownRoles`；对非标准命名或局部骨架可通过 `rig` 显式覆盖以下 27 个角色键：

`center`、`groove`、`pelvis`、`lowerBody`、`spine`、`upperBody2`、`neck`、`head`、`eyes`、`leftEye`、`rightEye`、`leftShoulder`、`leftUpperArm`、`leftElbow`、`leftWrist`、`rightShoulder`、`rightUpperArm`、`rightElbow`、`rightWrist`、`leftHip`、`leftKnee`、`leftAnkle`、`leftToe`、`rightHip`、`rightKnee`、`rightAnkle`、`rightToe`。

### 1. 解剖学与骨架合理性审计（`observe.anatomy`）

检测骨盆塌陷/重心水平偏移、脊柱过弯、颈部过仰/过俯、肘/膝非铰链扭转、万向锁翻转、过伸以及上臂相对静止姿态的极端角度（全面兼容 A-pose、T-pose 与 `LocalAxis 0x0800` 斜轴骨）。

```json
{
  "actor": 0,
  "tracks": ["m0/b0", "m0/b1"],
  "start": 0,
  "end": 60,
  "anatomy": {
    "autoBind": true,
    "pelvisDropRatio": 3.5,
    "pelvisOffsetRatio": 3.8,
    "spineFlexMaxDeg": 52.0,
    "neckPitchMaxDeg": 32.0,
    "elbowNonHingeMaxDeg": 25.0,
    "kneeNonHingeMaxDeg": 20.0,
    "upperArmRestDeltaMaxDeg": 130.0,
    "gimbalFlipMinDeg": 155.0,
    "detail": false
  }
}
```

- **请求参数**：`rig`（可选 `RigRoleOverrides`）、`autoBind`（默认 `true`）、`pelvisDropRatio`（`3.5`）、`pelvisOffsetRatio`（`3.8`）、`spineFlexMaxDeg`（`52.0`）、`neckPitchMaxDeg`（`32.0`）、`elbowNonHingeMaxDeg`（`25.0`）、`kneeNonHingeMaxDeg`（`20.0`）、`upperArmRestDeltaMaxDeg`（`130.0`）、`gimbalFlipMinDeg`（`155.0`）、`detail`（默认 `false`）。
- **输出结构（`report["anatomy"]`）**：
  - `rig`：`{ scale, legLength, torsoLength, boundRoles, unknownRoles }`；
  - `summary`：`{ warningCount, errorCount, boundRoleCount, unknownRoleCount }`；
  - `intervals`：`[{ code, severity, role, track, start, end, frameCount, peakFrame, peakValue, limit, ... }]`；
  - `samples`：仅 `detail: true` 时输出逐帧明细。
- **发现码（11 项）**：`PELVIS_COLLAPSE`、`PELVIS_HORIZONTAL_OFFSET`、`SPINE_OVERFLEX`、`NECK_OVEREXTEND`、`ELBOW_NON_HINGE`、`ELBOW_GIMBAL_FLIP`、`ELBOW_HYPEREXTENSION`、`KNEE_NON_HINGE`、`KNEE_GIMBAL_FLIP`、`KNEE_HYPEREXTENSION`、`UPPER_ARM_EXTREME_ANGLE`。

### 2. 地面接触与脚滑审计（`observe.floor`）

针对显式地坪高度 `floorY` 或指定地坪角色 `floorActor` 检查足底穿地、持续悬空与接地滑步。

- **请求参数**：`floorY`（默认 `0.0`）、`floorActor`（可选整数角色号）、`rig`（可选 `RigRoleOverrides`）、`autoBind`（默认 `true`）、`penetrationThreshold`（`0.08`）、`floatThreshold`（`0.35`）、`minFloatFrames`（`12`）、`slideThreshold`（`0.15`）、`step`（`1`）、`detail`（默认 `false`）。
- **输出结构（`report["floor"]`）**：`summary: { warningCount, penetrationIntervals, floatIntervals, slideIntervals, minFootY }` 与 `intervals: [{ code, ... }]`。
- **发现码（3 项）**：`FOOT_FLOOR_PENETRATION`、`SUSTAINED_FLOAT`、`GROUNDED_FOOT_SLIDE`。

### 3. 自穿模与道具穿模审计（`observe.selfCollision`）

基于变形后网格检查同角色肢体与躯干/头部之间的深度穿插，以及与指定道具角色（`targetProps`）之间的网格穿模。

- **请求参数**：`rig`（可选 `RigRoleOverrides`）、`autoBind`（默认 `true`）、`step`（默认 `2`）、`penetrationDepth`（`0.15`）、`targetProps`（可选 `int[]` 目标道具角色号列表）、`maxTriangles`（`120000`）、`detail`（默认 `false`）。
- **输出结构（`report["selfCollision"]`）**：`summary: { warningCount, selfIntervals, propIntervals, peakDepth }` 与 `intervals: [{ code, ... }]`。
- **发现码（2 项）**：`SELF_COLLISION_PENETRATION`、`PROP_PENETRATION`。

### 4. 纯 CPU 无头 `BepuMmd` 物理审计（`observe.physics`）

在纯 CPU 环境下无需 D3D12 设备即可驱动纯托管 **`BepuMmd`** 刚体与关节模拟（完整支持 `YDL_RENDERER=cpu` 与无头 CI），在 `[start, end)` 前先执行 `preRollFrames` 安定预跑，并自动对工程 `scope.cuts` 切镜相邻帧（`exemptFrames`）豁免瞬移速度尖峰误报。无动态刚体的模型直接返回 `status: "no_dynamic_bodies"` 且零告警。

- **请求参数**：`preRollFrames`（默认 `15`）、`step`（`1`）、`floorY`（`0.0`）、`maxVertexSpeed`（`3.5`）、`maxStretchRatio`（`2.5`）、`floorPenetrationDepth`（`0.15`）、`bodyPenetrationDepth`（`0.18`）、`sharedPhysicsWorld`（默认 `false`）、`detail`（默认 `false`）。
- **输出结构（`report["physics"]`）**：`status`（`"simulated"` 或 `"no_dynamic_bodies"`）、`backend`（`"BepuMmd"`）、`dynamicBodyCount`、`exemptFrames`、`summary: { status, warningCount, dynamicBodyCount, velocityIntervals, stretchIntervals, floorPenetrationIntervals, bodyPenetrationIntervals, exemptFrameCount }` 与 `intervals: [{ code, ... }]`。
- **发现码（4 项）**：`PHYSICS_VELOCITY_SPIKE`、`PHYSICS_EDGE_STRETCH`、`PHYSICS_FLOOR_PENETRATION`、`PHYSICS_BODY_PENETRATION`。

### 5. 曲线流畅度与表演自然度审计（`observe.fluidity`）

从原生 PMM 贝塞尔插值曲线与多轨道时序检测 AI 常见僵硬缺陷：单调路径上的双零斜率 S 曲线顿挫、跨轴曲线雷同刚性、长时间全骨死停、慢速不自然眨眼、眼神滞后于转头以及多轨道同帧机械齐落。

- **请求参数**：`rig`（可选 `RigRoleOverrides`）、`autoBind`（默认 `true`）、`stutterSlopeThreshold`（`0.55`）、`stutterWarningRatio`（`0.25`）、`deadFreezeFrames`（`24`）、`maxBlinkFrames`（`8`）、`eyeLeadWindowFrames`（`10`）、`simultaneousLandingMinTracks`（`5`）、`detail`（默认 `false`）。
- **输出结构（`report["fluidity"]`）**：`summary: { warningCount, passThroughCount, doubleZeroCount, doubleZeroRatio, curveSeparationRatio, deadFreezeCount, slowBlinkCount, eyeLagCount, simultaneousLandingCount }` 与 `warnings: [{ code, ... }]`。
- **发现码（6 项）**：`HIGH_DOUBLE_ZERO_STUTTER`、`UNIFORM_CURVE_RIGIDITY`、`DEAD_FREEZE`、`SLOW_BLINK`、`EYE_LEAD_LAG`、`SIMULTANEOUS_LANDING`。
