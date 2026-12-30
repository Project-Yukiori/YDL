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

- actor 必须与工程授权选区一致。半开窗 [start,end) 含首末两个不动的保护键，求解第 start+1 至 end−2 帧。例中只改第 4 帧。全部关节须在选区中并逐帧已有键。拒绝缺键、越界、内窗锁冲突、角色或 PMX 索引不符。
- goal 沿用 [接触观测](CONTACT.md)。指定另一角色的 targetBone 或 .x 的 accessory 及其局部 targetPoint。目标逐帧采样，不允许以当前角色挂载的道具为目标。contact 模式同时检查锚点对目标点的距离和目标面接触带，maxError 不得大于 tolerance。提供 vertex 时额外要求实际源顶点同时靠近指定目标点和目标面。未标定时使用模型单位。gaze 模式从单个骨的原点转动局部 axis，point 为零向量，省略 vertex，maxError 用度。视线不判断遮挡。
- joints 从源骨向直接父骨依次列出 1 到 4 个关节，止于根骨之前。腕、肘、上臂、肩的对应由创作者指定。每关节一个局部轴和显式绝对角度范围，单位为度，严格位于 −180 到 180 之间。按 PMX 局部 X/Z 及其叉乘得到的 Y 轴求解，缺省轴为单位坐标轴。检查可旋转标志与固定轴。拒绝非单轴键、不正交轴、超限原姿态、半圈歧义。没有活动度资料时，不自动赋予生理范围。
- iterations 为每次扩链每个初始姿态的最大迭代次数。先尝试末端单关节，达不到才允许扩到下一层。对当前目标和末端点在转轴法平面投影，试算校正角及限位，再做受限逐关节迭代。整段中每帧可使用不同深度。trials 报预测误差与试算次数，审查以候选 PMM 实际回读为准。无法满足时不写工程。bestMeasured 是该失败帧原稿与已回读候选中的较小实测残差，锁冲突时只测原稿，未求值的无效输入无残差。有限搜索失败不能证明所有姿态都不可达。
- maxStep 和 maxAcceleration 为局部角度相邻差与二阶差分的绝对峰值上限，单位是度每帧和度每帧平方。30 帧/秒。二阶差分含保护键与外侧邻步的交界。对连续键逐一核对 PMM 原生旋转，原曲线和两端保护键保持不变，所以窗外插值段的输入不变。另回读保护键以及可用的外侧半帧位姿，核相机、可见挂件亲骨、其他角色及非后代骨的世界姿态。
- protect 可列出本角色的其他 ContactRequest，与 goal 字段相同。指定顶点优先，否则用骨骼局部代理。以 tolerance 为位移预算，额外拒绝原接触丢失、确认穿入加深、已有内外证据丢失及保护几何缺失。锁保护局部键，父骨会带动未改键的手指，世界点另用 protect 约束。

## 样例与边界

- desk 和 elbow 分别修正第 4 帧腕部和第 12 帧肘部。pair 在第 21 至 24 帧追随后仰伙伴的掌缘。腕肘限于 ±1 度，获准后扩至上臂。lift 在第 29 至 35 帧让另一只手追随挂接道具，look 在第 40 帧校正转头。
- 样本按独立偏移核对导出 PMM 全部字节，检查指键、未选轨道、姿态与观测窗外数据，重导入无求解历史的副本再读世界误差，另测手改和逐步撤销。负例包含够不到、手腕被锁、固定轴冲突、缺键、目标重合和保护点漂移。
- 当前只支持无物理、无外部亲槽的独立 FK 子集。求解角色不支持 IK、追加变换、骨表情、外部变形或物理后变形。测试以腿部和衣身顶点对桌面的观测及世界位移检查保护。足底滑动、完整躯干穿插、指尖以外的接触、帧间碰撞及外部播放器兼容未全面验证。不会自动补键、改躯干或平滑整段。

## 限位与邻帧

对原生键，单轴旋转的 XYZ 必须能按写入器的规则逐分量精确重现，即归一化后的 PMX 轴乘同一个单精度标量。正负坐标轴的其他分量必须为零。斜轴也不接受固定误差带，其他工具生成的近似共线键可能被拒绝。稀疏邻帧先核两侧存在的原生键，再用引擎插值估计角度，插值结果只用于连续性检查，不写回。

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
- 窗口起止保护键不动，位置、朝向、弯折、扭转和射线要求施加在内部帧。帧间量包括与两端保护键的连接，观测的帧间量按已声明的硬切分段，关节运动预算仍按原规则检查。报告也列出保护键观测，便于比较边界。每个关节仍为一个标定轴，不同关节可使用不同轴。
- trials 列出每帧参与比较的候选、距离和方向误差、关节余量及读回检查。选择时先少改键，再少改角度，最后比较最低关节余量。整段仍须通过接触、保护点、连续性、实际回读和独立跳帧验证。有限搜索或最终复核失败只说明本次未得到可确认的结果，不能证明全局不可达。
- 审核 changes 和 trials 后再用 solve-apply 以同一请求和 token 另存。工程保存普通可编辑的 FK 键。需要再次 observe 时更新 poseIntent.revision 为新工程修订。样例用普通 preview 和 compare 重现相同修订并核对第 17 至 19 帧，另含跟随另一角色、非共轴补偿和真实掌面遮挡对照。几何通过不等于作者认可表演。
