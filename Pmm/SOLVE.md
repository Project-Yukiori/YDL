# 微调接触与视线

先按 [PMM 入口](README.md) 构建，在仓库根目录运行自制样本。输出目录必须全新。脚本会生成两名角色、桌面、跟随手腕的握持物和已编辑的 PMM，并逐份复核导出结果。可另用下面的文件名手工试一次。

```powershell
$cli = "Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll"
python -B sample/solve.py $cli solve-result
$book = "solve-result/rig/actor7.ydlp"
$request = "solve-result/desk-request.json"
dotnet $cli solve-preview $book $request
```

先看 changes 中每键的轨道、原帧、ObjectIndex、前后角度及影响窗，再看 audit 中拟合后的世界误差、点对面证据、角速度和加速度。确认后用本次 token 另存。若更换请求或原工程修订，重新预览。

```powershell
$token = Read-Host "输入已核对的 token"
$next = "solve-result/rig/my-take.ydlp"
dotnet $cli solve-apply $book $request $token $next
dotnet $cli info $next
dotnet $cli export $next solve-result/rig/my-take.pmm
$revision = Read-Host "输入 info 中的 revision"
dotnet $cli undo $next $revision solve-result/rig/restored.ydlp
```

求解和回读均只检查骨骼与几何。若保存的灯光方向恰为零，播放器启动时在内存中临时使用首光键方向。报告的 substitutedSavedLight 与 warning 会说明替代来源。若首光键方向也无效，预览和应用均拒绝。原始光照数据保留，未验证光照效果。

预览只读。确认时重算、核请求和版本，再按普通编辑历史记录一组旋转。token 绑定原修订、请求和新修订，撤销用新修订。导出的 PMM 无求解器依赖，可按原模板流程重导入。要继续手改，在普通 preview 和 apply 中按原轨道及帧指定 `hingeX`、`hingeY` 或 `hingeZ`，values 给一个绝对角度。普通编辑仍受原选区和局部键锁限制，不会自动重跑本次求解约束。

## 请求

下面是撑桌的精简请求。把 revision 替换为当前 info 的修订。完整样例还包括两个 protect 点。

```json
{
  "revision":"替换为当前修订", "actor":7, "start":3, "end":6,
  "mode":"contact",
  "goal":{
    "source":"m7/b3", "point":[0,-0.56,-0.19], "axis":[0,0,1],
    "accessory":2, "targetPoint":[0,0.5,0], "vertex":72, "tolerance":0.00005
  },
  "joints":[
    {"track":"m7/b3","pmxIndex":3,"axis":"Z","min":-45,"max":45},
    {"track":"m7/b2","pmxIndex":2,"axis":"Z","min":-45,"max":45},
    {"track":"m7/b1","pmxIndex":1,"axis":"Z","min":-45,"max":45}
  ],
  "iterations":48, "maxError":0.00005, "maxStep":30, "maxAcceleration":48
}
```

- actor 必须与工程授权选区一致。半开窗 [start,end) 含首末两个不动的保护键，默认求解第 start+1 至 end−2 帧；也可在顶层指定可选非负整数 `rampInFrames` 与 `rampOutFrames`（均默认 `0`），将 `[start+1 .. start+rampInFrames]` 与 `[end−1−rampOutFrames .. end−2]` 作为平滑过渡段，仅在核心帧 `[start+1+rampInFrames .. end−2−rampOutFrames]` 上施加目标达标（`MeetsGoal`），同时在含过渡帧在内的全部内部帧上继续严格执行 `maxStep`、`maxAcceleration`、`protect` 回归校验与世界隔离审计。既支持对称过渡（如 `rampInFrames: 10, rampOutFrames: 10`），也支持非对称过渡（如末保护键已预摆至目标保持姿态时设 `rampInFrames: 10, rampOutFrames: 0`，将手部平滑抬上目标并直接保持进入下一拍）。负数或 `rampInFrames + rampOutFrames >= end - start - 2`（导致核心帧数为 0）一律拒绝（`invalid ramp frames` / `invalid solve window`）。全部关节须在选区中；默认要求逐帧已有键，缺键时拒绝，也可显式开启 `bakeSparse: true` 在求解前安全烘焙稀疏轨。仍拒绝越界、内窗锁冲突、角色或 PMX 索引不符。
- goal 沿用 [接触观测](CONTACT.md)。`contact` 模式支持三选一互斥目标：
  1. 另一角色或**同角色自接触**的 `targetBone`（同角色自接触自动从目标 `ContactMesh` 排除求解关节及其后代蒙皮三角面，防止手部与自身三角面产生 0 距离假命中；若 `targetBone` 位于求解链或其后代内则拒绝并报 `self-contact target moves with solved chain`）；
  2. `.x` 附件的 `accessory`（仍不得以当前角色挂载的道具为目标）；
  3. 静态世界坐标 `targetWorld: [x, y, z]`（可省略 `targetPoint`，默认 `[0, 0, 0]`；跳过目标表面网格检查，直接按到 `targetWorld` 的欧氏距离评估，但仍要求显式提供非负有限 `tolerance` 且 `maxError <= tolerance`，缺省报 `missing contact tolerance`）。
  对网格目标（`targetBone`/`accessory`），目标逐帧采样，同时检查锚点对目标点的距离和目标面接触带，`maxError` 不得大于 `tolerance`；可在 `goal` 上指定可选 `"snapToSurface": true` 将省略或偏离表面的 `targetPoint` 种子吸附至最近有效目标三角面，并在 `solve-preview` 顶层报告 `snappedTargetPoint: [x, y, z]`（与 `targetWorld` 或 `mode: "gaze"` 同用时拒绝并报 `snapToSurface requires a contact mesh target`）。若目标网格含零面积/零法线退化三角面，`contact` 模式会自动跳过退化面并在其余有效三角面上求值，同时在报告顶层与 `audit` 中附带诊断字段 `degenerateTargetFaces` 与 `warnings`（提示此时内部穿入无法证明）；若不存在任何有效三角面（有效面数为 0），仍直接拒绝。提供 `vertex` 时额外要求实际源顶点同时靠近指定目标点和目标面。未标定时使用模型单位。
- `gaze` 模式从单个骨的原点转动局部 `axis`（`point` 为零向量，省略 `vertex`，`maxError` 单位为度且 `< 180`），可在同一根骨上联合 1 到 3 个正交轴，不判断遮挡，且**不依赖目标表面网格**（仅求目标点世界位置，允许 `.x` 解析受限或无发布网格时照常求解，但仍检查附件篡改与路径合法性）。除 `targetBone` 或 `accessory` 外，`gaze` 模式同样支持静态世界坐标目标 `targetWorld: [x, y, z]`（三选一互斥；`protect` 探针中一律拒绝 `targetWorld` 并报 `targetWorld is only supported in gaze mode`）。使用 `gaze` + `targetWorld` 时，`goal.targetPoint` 与 `goal.tolerance` 均可省略（省略时分别默认 `[0, 0, 0]` 与 `0.0`；使用 `targetBone`/`accessory` 的 `gaze` 仍须提供 `targetPoint`，`tolerance` 仍可选默认 `0.0`；`contact` 模式始终要求显式提供非负有限 `tolerance`，省略 `targetPoint` 仅允许搭配 `targetWorld` 或 `snapToSurface: true`）。
- joints 从源骨向祖先骨依次列出 1 到 6 个自由度（1 到 4 根骨），止于根骨之前。同一根骨的多个正交轴必须相邻列出且轴名不重复。在 `contact` 模式下，`goal.source` 可以是 `joints[0]` **或其严格后代**，后续骨组亦可以是前一组骨的**任意严格祖先**（不限于直接 `ParentIndex`），自动跳过被动中间辅助骨（如 `FixedAxis` 捩骨 `左手捩`/`左腕捩`，或追加源位于求解链之上的上游锚定 `AppendRotate` 反扭骨 `左肩C`）且**不修改它们的局部变换**；若中间骨动态耦合到本次已求解关节（例如 `左肩` 在 `joints` 中而 `左肩C` 追加自 `左肩`），直接拒绝并报 `requires independent FK rig (coupled intermediate append)`；非祖先顺序或重复骨/重复轴报 `invalid joint order`（`gaze` 模式仍要求单枢轴 `joints[i].track == goal.source`）。单轴与同骨多轴均支持正交的 PMX 自定义局部轴（`PmxBoneFlags.LocalAxis` / `0x0800`）：要求 `|Dot(LocalXAxis, LocalZAxis)| <= 1e-3`，并按 Gram-Schmidt 正交归一化 `Y = Normalize(Cross(Z, X))`、`Z = Normalize(Cross(X, Y))`（叉乘长度平方须 `> 1e-12`；非正交报 `nonorthogonal PMX axes`，零/非有限轴报 `degenerate PMX axis`），未启用 `LocalAxis` 时沿用单位坐标轴。`inspect`、`bindings`、`observe`（`profile.bones`）与 `feedback summary` 均会为有效 `LocalAxis` 骨骼附带正交归一化后的 `localAxis: { x, y, z }`（非有效 `LocalAxis` 骨省略）。单轴骨检查可旋转标志与固定轴，写回 `hingeX`/`hingeY`/`hingeZ`；同骨多轴须满足自由骨局部旋转控制约束（仍拒绝 `FixedAxis` `0x0400`），按声明顺序复合写回 `localQuaternion`。范围单位为度，严格位于 −180 到 180 之间。没有活动度资料时，不自动赋予生理范围。
- iterations 为每次扩链每个初始姿态的最大迭代次数。先尝试末端单关节，达不到才允许扩到下一层。对当前目标和末端点在转轴法平面投影，试算校正角及限位，再做受限逐关节迭代。整段中每帧可使用不同深度。trials 报预测误差与试算次数，审查以候选 PMM 实际回读为准。无法满足时不写工程。bestMeasured 是该失败帧原稿与已回读候选中的较小实测残差，锁冲突时只测原稿，未求值的无效输入无残差。有限搜索失败不能证明所有姿态都不可达。
- maxStep 和 maxAcceleration 为局部角度相邻差与二阶差分的绝对峰值上限，单位是度每帧和度每帧平方。30 帧/秒。二阶差分含保护键与外侧邻步的交界。对连续键逐一核对 PMM 原生旋转，原曲线和两端保护键保持不变，所以窗外插值段的输入不变。另回读保护键以及可用的外侧半帧位姿，核相机、可见挂件亲骨、其他角色及非后代骨的世界姿态。
- protect 可列出本角色的其他 ContactRequest，与 goal 字段相同。指定顶点优先，否则用骨骼局部代理。以 tolerance 为位移预算，额外拒绝原接触丢失、确认穿入加深、已有内外证据丢失及保护几何缺失。锁保护局部键，父骨会带动未改键的手指，世界点另用 protect 约束。

## 样例与边界

- desk 和 elbow 分别修正第 4 帧腕部和第 12 帧肘部。pair 在第 21 至 24 帧追随后仰伙伴的掌缘。腕肘限于 ±1 度，获准后扩至上臂。lift 在第 29 至 35 帧让另一只手追随挂接道具，look 在第 40 帧校正转头。
- 样本按独立偏移核对导出 PMM 全部字节，检查指键、未选轨道、姿态与观测窗外数据，重导入无求解历史的副本再读世界误差，另测手改和逐步撤销。负例包含够不到、手腕被锁、固定轴冲突、缺键、目标重合和保护点漂移。
- 求解按依赖作用域检查独立 FK 子集：要求全局关闭物理，允许与本次求解无关的腿部 IK、无关追加变换、未激活（全零权重）的骨表情、被动上游/下游追加辅助骨及无关外部亲槽并存。具体约束见下方[依赖作用域、同骨多轴与稀疏轨安全烘焙](#依赖作用域同骨多轴与稀疏轨安全烘焙)。测试以腿部和衣身顶点对桌面的观测及世界位移检查保护。足底滑动、完整躯干穿插、指尖以外的接触、帧间碰撞及外部播放器兼容未全面验证。默认不自动补键，亦不改躯干或平滑整段。

## 限位与邻帧

对原生键，单轴旋转的 XYZ 必须能按写入器的规则逐分量精确重现，即归一化后的 PMX 轴乘同一个单精度标量。正负坐标轴的其他分量必须为零。斜轴也不接受固定误差带，其他工具生成的近似共线键可能被拒绝。稀疏邻帧先核两侧存在的原生键，再用引擎插值估计角度，插值结果只用于连续性检查，不写回。

若单轴求解的边界保护帧（`start`、`end - 1`）或窗外紧邻参考帧（`start - 1`、`end`）带有复合多轴旋转，或同骨多轴（如 2 轴 `[Y, X]` / 3 轴 `[Z, X, Y]`）求解紧接 `splice` 写入 `rotationDeg`（XYZ）过渡键的边界/保护帧，默认（`allowMultiAxisNeighbors: false`）会按严格流形校验直接拒绝（单轴报 `requires normalized single-axis FK keys (pass allowMultiAxisNeighbors: true to project boundary keys)`，2 轴离面边界键报 `requires normalized multi-axis FK keys (pass allowMultiAxisNeighbors: true to project boundary keys)`）；可在 `SolveRequest` 顶层显式开启可选字段 `"allowMultiAxisNeighbors": true`：

- 单轴求解中，起止保护帧（`start` 与 `end - 1`）及其窗外邻帧（`start - 1` 与 `end`）均在有限单位四元数上执行 **swing-twist 投影**至当前求解轴用于连续性校验（对未打键的窗外邻帧同时核验其两侧原生键为有限单位四元数），同时**原样保留起止保护帧的存储字节不变**，而内部求解帧 `[start + 1, end - 2]` 仍严格保持单轴；此外，起止边界 `start -> start + 1` 与 `end - 2 -> end - 1` 的真实 3D 四元数测地步长仍受 `maxStep` 严格约束，避免离面大幅跳变被投影掩盖；
- 同骨多轴求解中开启 `allowMultiAxisNeighbors: true` 时，在保持起止保护键字节不变的前提下，对 2 轴执行最近测地投影并校验边界真实 3D 步长不超过 `maxStep`，对 3 轴在万向锁附近连续求值并满足关节限位。内部键按时间顺序解码，首个内部键投影时没有参考角，后续投影只参考前一内部键；
- 默认 `false` 时与原严格校验 100% 一致；非单位/非有限四元数仍拒绝，半圈或纯 180° 摆动歧义仍拒绝（`ambiguous rotation arc`）。标准 FK 求解与 `poseIntent` 求解均支持该开关。

角度范围含两端。PMM 用单精度四元数存储旋转。仅当读回角度越过端点且四元数与该端点写入的值逐分量相等时，按端点角度检查。相邻的其他可表示值仍按实测角度检查。连续性检查对窗外邻帧优先读取原生键，没有键时直接采样同一局部轨道和插值曲线，避免父骨旋转影响单轴判断。

从仓库根运行 `python -B sample/fk_limits.py $cli limits-result`，用新目录复验正负限位、单精度相邻值、旋转父级下的稀疏与逐帧键及非单轴拒绝。

## 同时约束作用位置与方向

在已有 contact 求解请求中加入可选的 poseIntent，字段和单位沿用[姿态观测](OBSERVE.md)。省略时仍走原求解。先用自制样例生成请求，再核对编辑结果。

~~~powershell
python -B sample/solve.py $cli solve-result
python -B sample/pose_solve.py $cli solve-result pose-solve-result
$book = 'pose-solve-result/pair.ydlp'
$plan = 'pose-solve-result/directed.json'
$p = dotnet $cli solve-preview $book $plan | ConvertFrom-Json
$p.trials | ConvertTo-Json -Depth 60
~~~

- poseIntent.revision 与外层 revision 都取当前工程修订。modelSha256 绑定求解角色。source 和 point 必须与 goal 的骨轨及局部点一致，target 必须逐帧与 contact 的世界目标一致。按骨或附件引用时附上对应模型或附件摘要。不能用随修正一起移动的参照制造达标。
- intent 说明作者意图，axis 为有方向的局部作用轴，facing 给出参考系和局部方向或瞄准点。limits.facingDegrees 是必填的角度上限。位置误差同时受 maxError、接触带和已声明的 limits.position 约束。需要弯折或扭转检查时标定 twistAxis。需要 clearRays 时给出表面 vertices。腕心投影只说明构图。必要测量未知时不给确认令牌。
- 窗口起止保护键不动，位置、朝向、弯折、扭转和射线要求施加在内部帧。帧间量包括与两端保护键的连接，观测的帧间量按已声明的硬切分段，关节运动预算仍按原规则检查。报告也列出保护键观测，便于比较边界。支持单轴与同骨多轴（总自由度最多 6，最多 4 根骨）。
- trials 列出每帧参与比较的候选、距离和方向误差、关节余量及读回检查。选择时先少改键，再少改角度，最后比较最低关节余量。整段仍须通过接触、保护点、连续性、实际回读和独立跳帧验证。有限搜索或最终复核失败只说明本次未得到可确认的结果，不能证明全局不可达。
- 审核 changes 和 trials 后再用 solve-apply 以同一请求和 token 另存。工程保存普通可编辑的 FK 键。需要再次 observe 时更新 poseIntent.revision 为新工程修订。样例用普通 preview 和 compare 重现相同修订并核对第 17 至 19 帧，另含跟随另一角色、非共轴补偿和真实掌面遮挡对照。几何通过不等于作者认可表演。

## 依赖作用域、同骨多轴与稀疏轨安全烘焙

- **依赖作用域 FK 独立性**：仍要求全局关闭物理（`physicsSimulationMode == 0`），并计算求解关节集 `Solved`、求解后代子树 `D`、受求解关节传递影响的追加变换集 `LocalChanged` 与受影响子树 `Affected`，以及本次求解的祖先闭包 `C`（涵盖全部求解关节、`goal`/`protect`/`poseIntent` 涉及的本角色骨轨及所有引用顶点的蒙皮权重骨，含零权重顶点按运行期回退到首有效骨或 0 号骨）：
  - **求解关节严格独立**：`Solved` 中的任意骨骼若带 `Ik`、`AppendRotate`、`AppendTranslate`、`DeformOuterParent` 或 `DeformAfterPhysics` 标志，一律拒绝；
  - **允许被动中间辅助骨、显式外部追加跟随骨（`allowAppendFollowers`）与纯轨道 ID 诊断**：
    - `contact` 模式下允许跳过 `goal.source` 与 `joints[0]` 之间以及相邻 `joints` 骨组之间的被动中间辅助骨（如 `FixedAxis` 捩骨或追加源位于求解链之上的上游锚定 `AppendRotate` 骨），跳过时不修改其局部关键帧；若中间骨动态追加自某个已求解关节（属于 `LocalChanged`），拒绝并报 `requires independent FK rig (coupled intermediate append)`。
    - 默认仍对 `D` 之外的外部追加依赖保持严格隔离：当存在位于 `D` 之外且依赖 `LocalChanged` 的 `AppendRotate`/`AppendTranslate` 骨骼，且未被列入可选字段 `allowAppendFollowers?: string[]`（同角色骨骼轨道 ID 数组，例如 `["m0/b3", "m0/b4"]`）时，`solve-preview` / `solve-apply` 直接拒绝并报 `requires independent FK rig (external append dependent: m<actor>/b<slot>, ...)`（仅输出纯轨道 ID，绝不泄露骨骼名或本机路径）。
    - 在 `SolveRequest` 顶层显式声明 `allowAppendFollowers` 授权后，已授权跟随骨及其后代允许在 `FkAudit` 内部求解帧随动，而起止保护帧（`start`、`end - 1` 及外侧半帧）与无关骨骼仍严格保持不变；跟随骨仍禁止耦合进 IK、`DeformAfterPhysics`、`DeformOuterParent`、活跃外部亲、活跃骨表情、`protect` 或反向馈入 `evalClosure`。`allowAppendFollowers` 中包含非法/越界轨道、非当前角色轨道、重复项、已求解关节或受手工锁保护的轨道时，一律拒绝并报 `invalid append follower`。
    - 位于 `C` 内的非求解骨骼允许携带 `AppendRotate`/`AppendTranslate`（被动上游辅助骨或下游跟随辅助骨），但要求其追加源索引合法、权重有限且无环，上游辅助骨不得反向依赖 `LocalChanged` 或 `Affected`；同时将闭包经由这些追加源链及其父链扩展为完整求值闭包 `EvalC`，并在整个 `EvalC` 上严格拒绝 `Ik`/`DeformOuterParent`/`DeformAfterPhysics`；
  - **IK 链、从属跟随 IK（`allowSubordinateIk`）与外部亲隔离**：默认（省略或 `"allowSubordinateIk": false`）下，任意 IK 链（控制骨、目标骨与连杆）与 `EvalC ∪ D ∪ Affected` 相交即拒绝，并仅以纯轨道 ID 诊断 `requires independent FK rig (ik coupled: m<actor>/b<slot>, ...)`（零骨名/路径泄露）。在 `SolveRequest` 顶层显式声明 `"allowSubordinateIk": true` 后，允许纯粹由求解关节带动的从属跟随 IK（例如位于头部后代内的眼部限位 IK，或控制骨挂在求解关节下而连杆/目标位于旁系死胡同分支上的衣袖跟随 IK），并由 `FkAudit` 仅放行该从属 IK 分支在内部求解帧随动、同时继续确保无关骨骼严格不变；若任意 IK 连杆/目标触及 `EvalC`（含求解关节与 `protect`）或 `scope.locks`，即便开启 `allowSubordinateIk: true` 仍一律以 `requires independent FK rig (ik coupled: ...)` 严格拒绝。外部亲独立性仅检查扩展窗 `[max(0, start - 1), end]` 内**实际处于激活挂载态（`ModelIndex != -1`，含地面 `-2`）**的外部亲槽（涵盖进入该窗的最近有效状态键、窗内所有状态键，或在无附加状态键时的 `OutsideParentStates`）：本角色若存在激活的整模槽（`-1`）或与 `EvalC ∪ D ∪ Affected` 相交的激活骨骼外部亲槽，或任意其他模型在该窗内的外部亲指向 `Affected` 即拒绝；未挂载的 MMD 9.32 默认外部亲槽（`ModelIndex == -1`，含未挂载的整模 `-1` 槽）不再阻塞 FK 求解；
  - **容忍未激活的零权重骨表情（含 `LocalAxis` 单轴与同骨多轴）**：针对 `EvalC` 内骨骼（包括携带正交 `LocalAxis` `0x0800` 的眼部等骨骼，无论单轴还是写回 `localQuaternion` 的同骨多轴求解）的 `PmxMorphType.Bone` 表情仅在求解扩展窗口 `[max(0, start - 1), end]` 内处于激活状态（含经由 `PmxMorphType.Group`（`GroupOffsets`）及 PMX 2.1 `PmxMorphType.Flip`（`FlipOffsets`）传递激活的非零或非有限权重）时拒绝并报 `requires independent FK rig (bone morph coupled)`；窗口内权重恒为 `0` 的静态/未激活骨表情允许共存。
  - `feedback` 修复路径仍保持整角色独立性校验（同样仅对活跃挂载的外部亲槽拒绝）。
- **同骨多轴联合求解**：同一自由骨上可声明 2 或 3 个不同的正交局部轴 `[u0, ... , u_{m-1}]`（`joints` 中由内/远端到外/近端相邻列出），按 `q = Q(u_{m-1}, θ_{m-1}) * ... * Q(u0, θ0)` 复合与分解，并以单条 `localQuaternion` 写回每帧原生键。多轴骨必须启用旋转与操作且不含 `FixedAxis`、`Ik`、`AppendRotate`、`AppendTranslate`、`DeformOuterParent` 或 `DeformAfterPhysics` 标志；支持正交的 `PmxBoneFlags.LocalAxis`（`0x0800`，要求 `|Dot(LocalXAxis, LocalZAxis)| <= 1e-3`，按 Gram-Schmidt 正交归一化出 `(X, Y, Z)`，非正交或退化轴仍拒绝）。二轴键校验正交二轴流形，三轴键对万向节奇异（`cos1 <= 1e-3`）直接拒绝，同时校验半圈歧义与相邻插值弧。搜索优先满足目标，其次按更少改骨数、更少改轴数、更小总角位移、更大限位余量排序。动作库 `clip-extract` / `clip-preview` / `clip-apply` 仍限定每骨单轴且不支持烘焙。
- **可选稀疏轨安全烘焙（`bakeSparse: true`）**：省略或为 `false` 时完全沿用原行为与报告结构。设为 `true` 且求解窗 `[start, end)` 内存在缺键时，求解前先通过 `Splice.Bake` 仅对涉及的关节轨道补齐窗口内缺失键，严格受选区边界、手工锁及窗外曲线保真校验约束（同样仅拒绝激活挂载态外部亲主体骨，未挂载的 MMD 9.32 外部亲槽可正常烘焙）；求解成功后在历史中记录为单条原子 `BakeStep`（同时包含烘焙参数、求解编辑与输出摘要），一次 `undo` 即可完整还原到烘焙前的原始工程，报告额外附带 `bake` 字段说明补键与窗外偏差。若轨道在窗口内已逐帧完整，则不触发烘焙，仍写入普通编辑步。
- **外部模式与离线渲染 JSON 结构化错误诊断**：在外部 PMX 模式（`--pmx` / `--pmx-map`）下，请求或工程 JSON 反序列化失败时保留 `"invalid project or request JSON"` 前缀（`init-pmm`/`render-frames`/`render-video`/`render-morph-sheet` 保留 `"invalid JSON input"` 前缀），并附带零泄露的结构诊断：缺失必填 DTO 字段（`: missing required properties (...) [at $.path]`）、未知/未映射字段（根级 `: unexpected property (allowed: ...)` 或嵌套对象 `: unexpected property at $.parentPath (allowed: ...)`，绝不回显用户未知键名，仅附加静态 C# DTO 允许字段名列表）、已知模式路径下的非法值（`: invalid value at $.path`，遇用户自定义字典键自动截断），或语法/根级行列偏移（`(line L, byte B)`）。此外，`scope.json` 未知根字段（`unknown scope property (allowed: actor, actors, start, end, tracks, locks, cuts, accessories, outsideParentSlots)`）、`splice` 曲线对象未知字段（`unknown curve property (allowed: x, y, z, rotation, distance, fov)`）以及 `init-pmm` 骨骼/镜头曲线未知通道在本地与外部 `--pmx`/`--pmx-map` 模式下均输出零泄露 `(allowed: ...)` 诊断。
