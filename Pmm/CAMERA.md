# 摄影机与舞台

用当前 PMM 工程的相机、角色和挂件查询指定关键点。命令只把 JSON 写到标准输出。可用范围仅覆盖已采样帧、角度和点，不能由两端可见推断整段安全。

## 复跑

从仓库根按 [PMM 说明](README.md) 构建。用新的输出目录运行自制场景。

~~~powershell
$cli = "Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll"
python -B sample/camera.py $cli camera-result
dotnet $cli camera camera-result/carriage/take.ydlp camera-result/carriage/view.json
dotnet $cli camera camera-result/orbit/take.ydlp camera-result/orbit/view.json
~~~

第一条查询在车厢内检查中点、座位和右侧。座位射线先遇到沙发，右侧先遇到立柱。第二条查询绕主体从 −15° 到 +15°，每隔 5° 采样，两端可见，0° 机位落在柱内。还可检查 push、ortho、motion、gap、parent、hole、missing 等同级目录。样例的 PMM 来自 camera-sample 和脚本内的局部改键，所用 PMX、纹理和 .x 由脚本生成。

## 输入

~~~json
{
  "actor": 7,
  "start": 18,
  "end": 22,
  "points": [
    {"name":"center","bone":"m7/b0","local":[1,12.4,-0.5]},
    {"name":"eye","bone":"m7/b5","local":[0.52,1.65,-0.2]}
  ],
  "margin": 0.04,
  "verifyFrames": [19,20],
  "orbit": {"pivot":"center","from":-15,"to":15,"segments":6,"radius":25.5}
}
~~~

- actor 为 PMM 模型编号，bone 使用该角色的 PMM 骨轨，local 为骨骼局部 XYZ 偏移，单位同模型。点名必须唯一。关键点由使用者指定，是空间代理。要检查头饰外缘或身体轮廓，请把这些点也列入查询。眼睛出框不代表整张脸出框。
- 时间为 30 帧/秒的整数帧窗 [start,end)。默认（省略 `step`/`frames` 或 `step: 1`）用 Seek 定位首帧，随后逐帧 Advance；连续段另用 Advance 求值相邻整数帧的中点，已声明硬切两态之间不插样。可选的**子采样参数** `step`（整数 `>= 1`，非法报 `invalid step`）与 `frames`（非空不重复整数数组，均位于 `[start, end)`，按升序采样，非法报 `invalid frames`）**互斥**（`step and frames are mutually exclusive`）：当 `step > 1` 或提供 `frames` 时，对每个采样帧直接调用 `Seek`，`midpoints` 返回空数组 `[]`，`sampling.midpointStep` 为 `null`（`sampling.frameStep` 为 `step` 或 `frames` 模式下的 `null`），`ranges` 仍按 `scope.cuts` 断段（任意 `c ∈ scope.cuts` 落在 `[floor(last.Frame), ceil(next.Frame))` 即切段）。`verifyFrames` 可选，另建播放器跳到指定帧，逐字节比较 JSON 编码的机位、关键点、射线和碰撞数据；启用子采样时 `verifyFrames` 必须是实际采样帧的子集（否则报 `invalid verification frame`）。帧段在工程 scope.cuts 的左态结束后断开。相邻相机键不会自动认定为硬切。引擎按其原规则保持相邻相机键的左态到下一帧。
- 可选的视线射线忽略参数 `ignoreActors: int[]`（不重复且须为场景中存在的角色编号，非法报 `invalid ignored actor`）与 `ignoreSelfActor: bool`（默认 `false`，等价于将当前 `actor` 纳入忽略集合）：仅在关键点视线射线投射阶段跳过所列角色（`m{id}`）的网格面，**不影响 `walls` 的眼点、近裁面与内部碰撞检查**。
- margin 是可选的最小留白比例，范围 [0,0.5)，默认 0。使用工程输出画幅和 Yukiori 已求值的相机，包含父骨变换。挂载机位的原始 Distance 不用于定位，当前 radius 为 null。透视沿眼点至关键点取射线，正交用平行射线。左手坐标系，相机前方为局部 +Z。
- orbit 可省略。逐整数帧以 pivot 指定的当前关键点为中心，先取当前眼点相对中心的向量，可用正数 radius 重设长度，再绕世界 Y 轴按左手矩阵旋转。候选相机朝向中心，上方向同步旋转，沿用画幅、视场角或正交高度。0° 候选不保证等同原构图。from、to 各在 −360° 至 360°，可倒序，必须不同。segments 为 2 到 3600 的整数，含两端共 segments + 1 个样本。步距由请求决定，粗采样可能漏掉薄墙。
- 无效窗、隐藏主体、无效点名、轨道或轨迹、退化相机、物理模式、模板依赖缺失或摘要冲突均拒绝查询。沿用骨骼观测的零保存灯光启动替代和警告，原件保持不变。

## 读报告

- revision 和 request 标识输入。current 为原镜头整数帧，midpoints 单列连续段的半帧实测结果，ranges 汇总整数帧与中点，不外推样本间状态，orbits 按帧列出候选。ranges 只合并相邻同状态样本，帧段右端不含，角度区间两端均含。pointRanges 逐点列出原镜头整数帧构图与可见性变化。available 表示此次采样中所有点均符合留白且射线畅通，未发现机位限制。blocked 表示至少有一条确定阻断，unknown 表示无确定阻断但有证据缺口。即使已有阻断，仍需看 missing 和各点 hits。
- points 中 depth 是前向深度。margins 依次是左、上、右、下到边缘的距离占相应画幅尺寸的比例，负值表示越界。framing 区分 behind、near、far、outside、margin、inside。前四者不投射遮挡射线，visibility 记作 not cast。`counts` 对整数帧、中点与候选合计，严格保留原有 6 个字段（`views`、`wallViews`、`cast`、`blocked`（任意不透明遮挡射线数）、`uncertain`、`clipped`（未投射数），与 `layers-preview` 完全向后兼容）；报告顶层另无条件附带自遮挡与环境遮挡细分：`selfBlocked`（存在至少一次 `state == "opaque"` 且 `id == "m{actor}"` 命中的射线数）与 `environmentBlocked`（存在至少一次 `state == "opaque"` 且 `id != "m{actor}"` 命中的射线数，涵盖场景环境、其他角色与附件）。同一射线若同时命中自身与外部不透明面，两项均计入；未设置 `ignoreActors` / `ignoreSelfActor` 时，默认 `visibility` 与机位 `state`（`available`/`blocked`/`unknown`）完全保持不变。`pointRanges[]` 每项除 `name` 与 `ranges` 外，同样逐点汇报原镜头整数采样帧（`current`）上的 `blocked`、`selfBlocked` 与 `environmentBlocked` 计数。启用 `--report-v1` 时，`camera` 摘要继续保持原有稳定字段不变（见 [CLI_REPORT.md](../CLI_REPORT.md)）。
- hits 按距近裁面射线起点的模型单位排序，止于关键点之前。m7 指模型 7，a2 指挂件 2，face 是从零开始的物件内三角形号。共享边可能记录两面。角色使用引擎按可见性和绘制顺序发布的变形后网格。附件用 PMM 当前可见性、透明度、缩放与亲骨世界变换。支持引擎可读的静态 .x 网格。缺少可解析附件几何时标记未知。
- 根据材质双面标记、面朝向、漫反射透明度、UV、纹理采样和 AlphaCutoff 记录 back、hole、unknown、opaque。半透明、加法混合、无法证明的纹理因子和顶点透明度记未知。附件纹理限已绑定在工程资源清单的本地文件，缺少绑定时相应命中记未知。背面剔除和镂空不阻断视线。另有确定实心遮挡时仍判该射线被挡。
- walls 检查启用表面的几何，按实体网格处理背面与贴图孔洞。eye 为眼点接触，near plane 为有限近裁矩形与三角形相交，near clearance 为眼点到近裁面间保守矩形盒的其余接触。此盒包含部分透视视锥外空间。附件逐连通片核闭合与凸性，确认眼点在内部时记 inside。位于包围盒内且无法证明内部时记未知。PMX 仅核表面相交。透明度为零或被材质阈值整体剔除的面不参与。近裁盒检查与射线可见性分别报告。
- 使用引擎单精度姿态和投影，碰撞及交点使用双精度几何运算。贴边、共面与极小尺度应回看画面。未覆盖像素级混合、轮廓、屏幕特效、外部媒体、真实物理与未采样位置。没有 GPU 成片或实时播放验证。

## 摄影机运镜与剪辑工艺审计（`craft`）

可在 `CameraQuery` 中加入可选对象 `craft`，对同一采样窗口 `[start, end)` 同步执行导演镜头工艺体检（出框、过小构图、高频碎切、过短镜头、无目的微缩放/微抖动、连续超限环绕旋转以及外部亲挂载相机的手工键漂移）。**省略 `craft` 时，`camera` 的普通 JSON 输出与 `--report-v1` 原有摘要保持零变更。**未知属性触发零泄露 `(allowed: ...)` 诊断，且在 `pipeline-preview` Pass 0 阶段即可前置拦截非法参数。

```json
{
  "actor": 0,
  "start": 0,
  "end": 200,
  "points": [
    {"name": "head", "bone": "m0/b8", "local": [0.0, 0.5, 0.0]},
    {"name": "chest", "bone": "m0/b6", "local": [0.0, 0.5, 0.0]}
  ],
  "craft": {
    "minShotFrames": 60,
    "maxCutsPer1000Frames": 6.0,
    "minOutOfFrameFrames": 5,
    "microZoomMaxDelta": 4.0,
    "microJitterMaxDeg": 2.5,
    "maxContinuousOrbitDeg": 180.0,
    "parentedManualKeyWarning": 3,
    "detail": false
  }
}
```

- **请求参数**：
  - `minShotFrames`（默认 `60`）：单镜最短帧数下限，低于该值触发 `SHORT_CUT`；
  - `maxCutsPer1000Frames`（默认 `6.0`）：每千帧允许的最大切镜密度，超限触发 `HIGH_CUT_DENSITY`；
  - `minOutOfFrameFrames`（默认 `5`）：角色世界包围盒连续出框触发 `ACTOR_OUT_OF_FRAME` 的最小帧数；出框与过小构图均只统计同镜头内帧号连续的实际样本，未采样帧会中断计数；
  - `microZoomMaxDelta`（默认 `4.0`）：同镜内小幅往返或无目的微缩放的距离变动阈值（触发 `MICRO_ZOOM`）；
  - `microJitterMaxDeg`（默认 `2.5`）：同镜内小幅抖动转角阈值（触发 `MICRO_JITTER`）；
  - `maxContinuousOrbitDeg`（默认 `180.0`）：单镜内连续绕主体旋转角度上限，超限触发 `EXCESSIVE_ORBIT_SPIN`；
  - `parentedManualKeyWarning`（默认 `3`）：挂载外部亲的相机上连续手工关键帧数达到或超过该阈值时触发 `PARENTED_CAMERA_MANUAL_DRIFT`；
  - `detail`（默认 `false`）：是否附加逐镜头/逐区间详细采样信息。
- **输出结构（`report["craft"]`）**：
  - `summary`：`{ warningCount, shotCount, cutsPer1000Frames, outOfFrameIntervals, shortCutCount, excessiveOrbitCount, parentedManualDrift }`；
  - `warnings`：`[{ code, ... }]`。
- **发现码（8 项）**：`ACTOR_OUT_OF_FRAME`、`ACTOR_TINY_IN_FRAME`、`HIGH_CUT_DENSITY`、`SHORT_CUT`、`MICRO_ZOOM`、`MICRO_JITTER`、`EXCESSIVE_ORBIT_SPIN`、`PARENTED_CAMERA_MANUAL_DRIFT`。

```powershell
python -B sample/m13a_director_audits.py $cli m13a-director-audits-result
```
