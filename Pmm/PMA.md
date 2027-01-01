# 将 PMM / .ydlp 打包为 Modern .pma 工程

`Ydl.Pmm` 提供 `pma-classify` 与 `export-pma` 两个原生命令（以及便捷脚本 [`pmm-to-pma.ps1`](pmm-to-pma.ps1)），用于把原生 **PMM 0002** 工程或经 `Ydl.Pmm` 编辑后的 **YDL-PMM/1 (`.ydlp`)** 工程打包为 Yukiori Modern 可直接加载的 `.pma` 工程包，并在导出前提供可解释的四信号模型角色分类与完整兼容性预检。

## 架构与零额外依赖设计

- **复用现有上游管线与真实 BepuMmd 运行时校验**：直接调用已随 `Ydl.Pmm` 编译的上游 Yukiori 模块——`PmaProjectStore`、`SceneProjectSession`、`SceneCompositionEditor`、`SceneLightingEditor`、`ScenePmmControlState`、`PmmProjectImport`、`PmmMotionAdapter`、`PmmPhysicsSettings`、`PmmMediaImport`、`PcmWaveInfo` 与 `ProjectPhysicsRuntime`（纯托管 .NET `BepuPhysics 2.4.0`），不引入任何原生 C++ 动态库依赖。
- **物理后端与 `--verify` 分层验证**：打包构建会话阶段使用轻量无副作用的 `PmaNoOpPhysicsProvider`（`PoseInitializationSubsteps = 0`），而启用 `--verify` 回读校验时：
  - 当目标物理后端为 `BepuMmd` 或 `Bepu` 时，使用真实的 `ProjectPhysicsRuntime.CreateProjectProvider(120)` 完整装载并初始化刚体物理求解器，输出 `"physicsVerified": "bepu-runtime"`；
  - 当目标物理后端为 `Bullet` 时，使用 `PmaNoOpPhysicsProvider` 校验工程元数据（无需安装原生 Bullet 动态库），输出 `"physicsVerified": "metadata-only"`；
  - 未启用 `--verify` 时，`"physicsVerified"` 为 `null`。
  用户通过 `--physics` 指定的目标后端以及从 PMM 解析的重力向量与地面碰撞开关均按 `ProjectPhysicsSettings`（`DefaultRigidBackend = null`）如实校验并写入 `.pma`。
- **可选室内天棚面光源自动合成（`--indoor-lights`）**：当场景中包含被分类（或经 `--role` 指定）为室内环境（`Role = Environment` 且 `EnvironmentIndoor = true`）的模型且当前场景尚未配置原生灯光时，传入 `--indoor-lights` 会先围绕角色焦点（无角色时取局部室内中心区域，兼容外层包裹巨型星空/天空球壳的室内场景）执行 `7×7` 垂直射线投射，求得局部真实地坪与**最低内天花板高度**（越过角色头顶并忽略上方外屋顶/尖顶/巨型外天空球壳），随后在真实内天花板严格下方按局部房间尺寸与长宽比自动合成 `1..4` 盏暖色 `SceneLightKind.Area` 区域光（垂直照向地面，仅将离角色焦点最近的 1 盏主光源开启阴影投射；无焦点时取中间灯），并在 `EnvironmentStrength < 0.20` 时保守抬升至 `0.22`，在 D3D12 Modern V2 渲染中产生可测量的有效室内提亮（避免封闭室内全黑或被巨型外天空球误定位至高空）。若场景中无室内环境或已存在原生灯光，则不追加灯光（`indoorLightsAdded = 0`）。
- **只读源模板与精确元数据保留**：
  - 角色按 PMM 原 `(DrawOrderIndex, Index)` 顺序装配，保留 `ScenePmmControlState`（外部亲、IK 与显隐控制元数据）、全局场景相机/灯光轨（`pmm-scene.vmd`，CP932）以及受支持的音频、视频、背景图媒体轨。
  - 在 `PmmMotionAdapter.Convert` 生成角色动作后，会剥离骨骼与表情关键帧上长度 `> 15` 字节的 `OriginalName`，使 Yukiori 的 UTF-8 `ProjectMotionNames` 尾部能够透明编码 `16..20` 字节及 `>= 21` 字节的骨骼/表情轨道名，避免受旧版 VMD 15 字节槽位截断限制（此处理仅针对轨道名，模型头名仍受 VMD 20 字节上限约束并可通过 `--model-header` 覆盖）。
  - 若 PMM 中某角色关闭了自阴影（`SelfShadowEnabled = false`），仅在内存中通过 `PmxMaterialEditPatch` 清除其材质的 `CastSelfShadow | ReceiveSelfShadow` 标志，绝不修改磁盘上的原 `.pmm`、`.ydlp` 或 `.pmx`。

## 四信号可解释角色分类

Yukiori Modern 的光照与渲染管线需要为每个模型指定 `ModelPurpose`（角色类别 `Role` 及互斥的舞台子提示 `EnvironmentIndoor` / `PhysicalStage`）。分类器对每个模型综合评估 4 组正交信号并给出可审计的逐项得分与证据；当 PMX 不可用（`status != "present"`）时，直接返回 `Unspecified`（`confidence: "low"`，三类得分均为 `0`，附注提示提供 `--pmx` 或 `--pmx-map`）。

### 信号 1：PMX 解剖结构、骨骼层级、面部变形与物理拓扑（`source: "anatomy"`）

1. **人形骨架层级验证**：对所有骨骼的日文名（`Name`）与英文名（`EnglishName`）执行 Unicode NFKC 归一化、空白折叠与小写化，映射到 19 个人形骨骼分组（`Center`、`UpperBody`、`LowerBody`、`Neck`、`Head`、左右 `Arm`/`Elbow`/`Wrist`、左右 `Leg`/`Knee`/`Ankle`、左右 `LegIk`；腿部 IK 同时结合 `PmxBoneFlags.Ik` 与 `IkTargetBoneIndex`/`IkLinks` 拓扑识别）。分类器**严格核验父子祖先链**（共 11 类有效解剖链及带环路保护的最大层级深度），而非仅匹配孤立骨名：
   - **强人形骨架（`humanoid-skeleton`）**：满足躯干-头部链完整、具备对称双臂或双腿且验证链数 `>= 3` → `Character` **`+7.5`**（双臂对称、双腿对称且具备双侧腿部 IK 或双踝），否则 **`+6.5`**。
   - **部分人形骨架（`partial-humanoid-skeleton`）**：不满足强条件但验证链数 `>= 2` 且包含躯干-头部链、对称双臂或对称双腿之一 → `Character` **`+3.5`**。
2. **面部顶点变形（`facial-morphs`）**：仅当骨架解剖具备合理人形结构（强人形骨架、验证链数 `>= 2`，或具备躯干-头部链且骨骼数 `>= 5`）时才计分，避免带有形变/缩放变形的紧凑非人形道具被误判为角色。统计眉（Panel 1）、眼（Panel 2）、口（Panel 3）面板中由顶点位移驱动的 Morph（直接 `Position` 类型或递归展开的 `Group` 类型，带环保护）：
   - `>= 4` 个 → `Character` **`+2.0`**；
   - `1..3` 个 → `Character` **`+0.8`**。
3. **动态物理拓扑（`dynamic-physics`）**：`Dynamic` / `DynamicAndBoneMerge` 刚体数 `>= 6`、关节数 `>= 4`，且骨骼数 `>= 15` 或具人形骨架链 → `Character` **`+1.5`**。同时统计静态刚体（`Static`）数量及是否存在任一轴尺寸 `>= 8` 的大型静态碰撞体，供环境与物理舞台判定使用。

### 信号 2：第 0 帧预变形 3D 几何与包围盒结构（`source: "geometry"`）

仅在模型存在有限顶点且**不具备强人形骨架**时参与主角色评分（避免长裙、拖尾或大型手持挂件干扰人形角色识别）。评估包围盒与室内/室外子提示前，分类器会先对第 0 帧非零有限权重的初始表情（`InitialMorphKeyframes`）执行预变形求值：按拓扑序展开 `Group`/`Flip` 变形图（带环保护），叠加顶点位移（`Position`）表情与骨骼变形（`Bone`）表情的层级 FK 及蒙皮偏移，再基于变形后的有限顶点计算 `Width`、`Height`、`Depth`、`HorizontalSpan = max(Width, Depth)`、`MaxExtent = max(HorizontalSpan, Height)` 与原点包围标记 `EnclosesOrigin`（`min.X < -2 && max.X > 2 && min.Z < -2 && max.Z > 2`）；若无有效第 0 帧几何表情或变形结果非有限则直接回退至静止姿态顶点。

| 几何条件 | 信号 `kind` | 目标与加分 |
| --- | --- | --- |
| `HorizontalSpan >= 60` 或 `MaxExtent >= 70` | `large-stage-aabb` | `Environment +5.0` |
| `HorizontalSpan >= 35` 或 `MaxExtent >= 40` 或（非活动道具条件且 `HorizontalSpan >= 28` 且 `EnclosesOrigin`） | `large-stage-aabb` | `Environment +4.0` |
| 非活动道具条件且 `HorizontalSpan >= 24` 且 `EnclosesOrigin` 且骨骼数 `<= 25` | `enclosing-stage-aabb` | `Environment +2.5` |
| 命中上述任一舞台几何且骨骼数 `<= 12` | `minimal-stage-rig` | `Environment +1.0` |
| 命中上述任一舞台几何且静态刚体数 `>= 1` | `static-collision-bodies` | `Environment +1.0` |
| 未命中舞台几何，非合理人形骨架，`0.001 < MaxExtent < 10.0`，骨骼数 `<= 15` | `compact-prop-aabb` | `Prop +3.5` |
| 未命中舞台几何，第 0 帧表情缩放使 `MaxExtent <= 0.85 * restMaxExtent`，非合理人形骨架，`0.001 < MaxExtent < 24.0`（满足 `animated-prop-bones` 活动道具条件时放宽至 `< 35.0`），骨骼数 `<= 25` | `pre-morph-scaled-prop` | `Prop +3.0` |
| 未命中舞台几何，非合理人形骨架，`10.0 <= MaxExtent < 35.0`，不包围原点，骨骼数 `<= 15` | `midsize-aabb` | `Prop +1.0` 且 `Environment +0.6` |

**Environment 子提示与互斥不变量**（仅在最终角色为 `Environment` 时计算，权重为 `0` 仅作解释记录，底层统一由 `SceneLightingEditor.ValidatePurpose` 强制校验）：

- **`PhysicalStage = true` 与 `EnvironmentIndoor` 严格互斥**：一旦满足物理舞台条件（静态刚体数 `>= 3`，或静态刚体数 `>= 1` 且存在轴尺寸 `>= 8` 的大型静态碰撞体），设置 `PhysicalStage = true` 且强制 `EnvironmentIndoor = null`（信号 `physical-stage-colliders`）。
- 否则尝试保守判定 `EnvironmentIndoor`（`true` / `false` / `null`）：
  - **天空球安全局部室内封闭空间（`indoor-enclosure` → `true`）**：优先在原点/活动局部窗口与整体包围盒中分别执行垂直射线与四壁围合检测，防止外层包裹巨型星空/天空球壳（例如 `4000×1400×4000` 天空球内嵌 `40×25×40` 封闭房间）把室内模型误判为 `outdoor-skydome` 或 `null`；同时兼容紧凑房间与大型大厅（要求局部或整体满足 `Height >= 15`、存在三角面，活动区 `5×5` 网格多数格在参考地坪上方 `>= 12` 单位处命中朝下内天花板面、下沿地坪带命中地面，且四周至少 `3/4` 面存在中段墙体顶点或竖直/缓斜墙面）。
  - **室外天空球（`outdoor-skydome` → `false`）**：未检测到局部封闭室内房间，且满足 `MaxExtent >= 250`、`min(Width, Depth) >= 0.70 * HorizontalSpan`、`Height >= 0.35 * HorizontalSpan`，且至少 `70%` 有限顶点位于球壳（或半球壳）半径 `[0.75R, 1.15R]` 区间内。
  - **室外开放平坦地面（`outdoor-open-ground` → `false`）**：`Height < 5` 且 `HorizontalSpan >= 40`（同时对 `HorizontalSpan < 45`、超薄小尺寸且含多骨/表情的桌面小道具如 `39.6×0.62×20.0` 薄板模型在信号 2 中识别为 `Prop`，大型平地如 `60×0.5×60` 仍稳定归为 `Environment` + `outdoor-open-ground`）。
  - 证据不足时保持 `EnvironmentIndoor = null`，不做无依据猜测。

### 信号 3：PMM 场景上下文、外部亲挂载与动画活跃度（`source: "context"`）

- **外部亲（Outside Parent）挂载图**：扫描全部模型的 `OutsideParentStates`、初始模型关键帧与模型关键帧中的外部亲记录（自动跳过未挂载 `-1`、地面 `-2`、自挂载及无效模型索引）：
  - **被挂载子模型（`op-child-mount`）**：无强人形骨架时 `Prop +3.0`；若自身具强人形骨架则仅 `Prop +0.4`（避免双人抱持等互动被误判为道具）。
  - **挂载宿主（`op-parent-host`）**：若宿主挂载骨匹配躯干、手、腕、臂、肩、头、颈等人体部位骨（同时检验 CP932/CP936 解码候选与英文骨名），`Character +2.0`；否则 `Character +1.5`。
- **动画活跃度**：仅统计**真正发生位姿变化**（平移或旋转相对初帧有实际变动）的骨骼轨道与关键帧，自动忽略常量重复键（例如 `init-pmm` 的 `seedEndFrameKeys: true` 生成的首尾相同占位键，避免多骨紧凑静态道具触发 `rich-bone-animation`）：
  - 存在有效位姿变化关键帧的独立骨骼轨 `>= 4` 且变动骨骼关键帧总数 `>= 8` → `rich-bone-animation`（`Character +1.8`）。
  - **可动骨骼道具（`animated-prop-bones` → `Prop +3.0`）**：与上项互斥，满足具备有限顶点、非合理人形骨架（`!skeletallyPlausibleHumanoid`）、PMX 骨骼数 `1..25`、存在额外关键帧的独立骨骼轨 `1..3`、额外骨骼关键帧总数 `>= 2`、`HorizontalSpan < 40`、`MaxExtent < 45` 且预检室内围合判定 `environmentIndoor != true`（避免封闭室内房间因含动画门窗被误判为道具）。满足该活动道具条件时，同时在信号 2 中屏蔽临界 `24..35` 跨度的原点包围舞台启发（`enclosing-stage-aabb` 的 `HorizontalSpan >= 24` 及 `large-stage-aabb` 中 `HorizontalSpan >= 28 && EnclosesOrigin` 分支），并将 `pre-morph-scaled-prop` 的 `MaxExtent` 上限由 `24.0` 放宽至 `35.0`。
  - 骨架具备合理人形结构且表情关键帧数 `>= 4` → `morph-animation`（`Character +1.2`；非人形道具上的形变/缩放变形动画不计入角色加分）。
  - 非强人形骨架、骨骼与表情关键帧均为 `0` 且具备大尺度几何（`HorizontalSpan >= 35` 或 `MaxExtent >= 40`）→ `static-unanimated`（`Environment +1.0`）。

### 信号 4：通用路径词元决胜启发（`source: "path"`，隐私与安全不变量）

仅作轻量级决胜信号（每类至多 **`+1.0`**，无法单独达到 `2.2` 的角色认定门槛）。扫描 PMM 路径严格解码候选的末 4 段及已解析路径的末 3 段（跳过盘符与末段扩展名），经 NFKC 与小写归一化后仅比对通用英文/中日文类别词元：

- **Environment**：`stage`、`stages`、`scene`、`scenes`、`room`、`world`、`env`、`environment`、`background`、`bg`、`skydome`、`sky`、`map`、`venue`、`hall`、`street`、`舞台`、`场景`、`背景`、`部屋`、`ステージ` → `path-token:stage`（`Environment +1.0`）。
- **Prop**：`prop`、`props`、`item`、`items`、`weapon`、`weapons`、`tool`、`object`、`acc`、`accessory`、`accessories`、`furniture`、`小道具`、`道具`、`武器`、`物件`、`アクセサリ` → `path-token:prop`（`Prop +1.0`）。
- **Character**：`char`、`chars`、`character`、`characters`、`actor`、`actors`、`avatar`、`avatars`、`girl`、`boy`、`hero`、`角色`、`人物`、`キャラ` → `path-token:character`（`Character +1.0`）。

**隐私与零泄露不变量**：分类器不内置任何私有模型或作品名；输出中仅写入固定信号类型（`path-token:stage` / `path-token:prop` / `path-token:character`）与静态说明文字，绝不在 `signals`、`note` 或任何日志中回显目录名、文件名或本地路径。

### 综合决策、置信度与诚实回退（`Unspecified`）

三类总分四舍五入至小数点后 2 位，按确定性平局顺序 `Character > Environment > Prop` 取最高分 `topScore` 与次高分 `secondScore`，计算差值 `margin = round(topScore - secondScore, 2)`：

- **诚实回退**：若 `topScore < 2.2` 或 `margin < 0.8`，判定为 **`Unspecified`**，`confidence = "low"`，`note = "ambiguous signals; review or override with --role"`，不强行归类。
- **确定归类与置信度**：
  - `high`：`topScore >= 4.5` 且 `margin >= 2.0`；
  - `medium`：`topScore >= 2.8` 且 `margin >= 1.2`；
  - `low`：其余满足最低门槛的情况，附 `note = "low confidence; review or override with --role"` 提醒人工复核或使用 `--role` 覆盖。

## 分类与导出前预检（`pma-classify`）

`pma-classify` 为纯只读命令，不写出任何文件，支持原生 `.pmm` 与已导入 `.ydlp` 两种入口，并支持在命令前添加 `--report-v1` 与 `--pmx` / `--pmx-map`（见[外部 PMX 说明](RELINK.md)与[结构化命令结果](../CLI_REPORT.md)）。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'

# 1. 原生 PMM 0002（需指定编码页 932 或 936）
dotnet $dll pma-classify scene/take.pmm 932

# 2. YDL-PMM/1 工程（编码页从 .ydlp 读取）
dotnet $dll pma-classify scene/take.ydlp

# 3. 结合外部 PMX 清单与 --report-v1 结构化摘要
dotnet $dll --pmx-map scene/pmx-map.json pma-classify scene/take.pmm 932
dotnet $dll --report-v1 --pmx-map scene/pmx-map.json pma-classify scene/take.ydlp
```

### JSON 输出结构

原模式 stdout 输出单个去路径 UTF-8 JSON 对象：

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `inputKind` | `string` | `"pmm"` 或 `"ydlp"` |
| `codePage` | `int` | `932` 或 `936` |
| `revision` | `string`（可选） | 仅 `.ydlp` 输入存在，当前修订的 64 位十六进制摘要；`.pmm` 输入省略 |
| `canExport` | `bool` | `issues` 为空时为 `true` |
| `ordinaryAccessoryCount` | `int` | 非 MME 辅助的普通 `.x` 附件数量（大于 `0` 将阻止导出） |
| `hasBackgroundTransform` | `bool` | 背景视频或背景图片存在非零偏移或非 `0`/`1` 缩放时为 `true` |
| `mediaCount` | `int` | PMM 中非空的音频、视频与背景图引用总数（`0..3`） |
| `issues` | `string[]` | 阻塞导出的预检问题列表（无文件名、无本地路径） |
| `actors` | `object[]` | 逐角色分类详情数组 |

`actors[]` 每项包含：

- `index`（`int`）：PMM 角色编号；
- `record`（`string`）：64 位十六进制记录指纹（与 `assets`、`bindings`、`--pmx` / `--pmx-map` 一致）；
- `status`（`string`）：`"present"`、`"missing"`、`"outside project"`、`"unsafe or inaccessible"`、`"requires PMX"` 或 `"invalid or unreadable PMX"`；
- `role`（`string`）：`"Character"`、`"Environment"`、`"Prop"` 或 `"Unspecified"`；
- `environmentIndoor`（`bool | null`）：`true`（室内）、`false`（室外）或 `null`；
- `physicalStage`（`bool`）：是否为物理碰撞舞台（与非空 `environmentIndoor` 互斥）；
- `confidence`（`string`）：`"high"`、`"medium"` 或 `"low"`；
- `scores`（`object`）：`{ "character": number, "environment": number, "prop": number }`；
- `signals`（`object[]`）：逐条证据 `{ "source", "kind", "target", "weight", "detail" }`；
- `vmdHeaderFits20Bytes`（`bool`）：模型名在当前代码页下是否满足内置 VMD 20 字节上限；
- `selfShadowEnabled`（`bool`）：PMM 中该角色的自阴影开关；
- `note`（`string`，可选）：低置信度、信号歧义或 PMX 不可用时出现，其余情况省略。

启用 `--report-v1` 时，`result` 输出紧凑摘要投影（`inputKind`、`codePage`、`actorCount`、`canExport`、`ordinaryAccessoryCount`、`hasBackgroundTransform`、`mediaCount`、`issueCount` 及 `roles[]` 精简列表），详见[结构化命令结果](../CLI_REPORT.md)。

### 预检规则（`issues`）

`pma-classify` 与 `export-pma` 共享同一套兼容性预检：

1. **PMM 版本、模型数、帧与画幅**：必须为 PMM 0002、至少包含 1 个模型，当前帧 `CurrentFrame >= 0`，且输出分辨率 `OutputWidth > 0`、`OutputHeight > 0`。
2. **普通 `.x` 附件拦截**：除以下 5 个已知 MME 辅助 `.x` 外，任何普通 `.x` 附件均记入 `ordinaryAccessoryCount` 并阻止导出：
   - `ExcellentShadow2/ExcellentShadow.x`
   - `SvSSAO/SvSSAO.x`
   - `Diffusion7/Diffusion.x`
   - `LightBloom/LightBloom.x`
   - `AutoLuminous4/AutoLuminous.x`
3. **背景变换拦截**：背景视频或背景图片存在偏移（`Offset != 0`）或缩放（`Scale` 非 `0` 且非 `1`）时拒绝转换。
4. **帧率与相机有效性**：验证 PMM 输出帧率（`PreferredFps`）为有限且严格大于 `0m`（排除十进制下溢为零）的受支持正有理数，并验证保存相机可构建有效 `ViewProjection(1, 1)`。
5. **PMX 完整性、几何、骨架与绑定校验**：每个角色的 PMX 必须可读、无重解析点，满足以下全部结构性预检：
   - 具备非空顶点、三角面与材质（可渲染几何）；
   - 不含空白骨名或重名骨（按精确区分大小写 `Ordinal` 比较）；
   - 骨骼父子层级有效无环（父索引须为 `-1` 或有效他骨索引，不允许越界、自父级或环路）；
   - 骨骼附加变换（`AppendRotate` / `AppendTranslate`）与 MMD 9.32 行为对齐：允许指向自身（`AppendBoneIndex == i`）或未指定目标（`AppendBoneIndex == -1`）作为无副作用空操作放行；其余越界目标索引、非有限或 `|weight| > 1000` 的权重，以及多骨环路（如 `b1 <-> b2`）仍严格拒绝；
   - PMM 表情表与 PMX 表情间对已使用（存在非零权重关键帧）的轨道不允许重名或编码歧义绑定；全程未激活（所有关键帧权重均为 `0`）的重复表情槽位允许通过预检并导出（重名骨骼仍一律严格拒绝）。
6. **VMD 20 字节模型名与 IK 开关骨名检查**：
   - 若模型名在当前代码页（CP932/CP936）下超过 20 字节、包含 NUL 或无法严格编码，`vmdHeaderFits20Bytes` 为 `false` 并记录 issue；`export-pma` 仍严格要求为该角色显式传入 `--model-header <actor>=<shortName>`（而离线渲染命令 `render-frames` / `render-video` 在省略 `modelHeaders` 时会自动合成安全短 VMD 头名，详见[场景创建与 Modern V2 渲染](RENDER.md)）；
   - 若 PMM IK 开关引用的约束骨名超过 20 字节或无法在当前代码页编码（且无有效 `<= 20` 字节原始字节记录可保留），同样记入 `issues`。
7. **外部 PMX 贴图扩展名与越界预检**：启用 `--pmx` 或 `--pmx-map` 时，外部绑定角色引用的任意贴图若指向模型目录外（包括 `../outside.png` 等父级跳转或绝对路径）、指向非贴图扩展名文件（即使磁盘上不存在，如 `.txt`/`.json`）、指向磁盘上**真实存在**的无扩展名文件或同扩展名目录（违反 `ExternalPmx.Texture` 安全白名单），均记入 `issues` 并在导出时**无论是否传入 `--allow-missing-dependencies` 一律严格拒绝**；仅模型目录内缺失的合法贴图与不存在的无扩展名残留引用（如 `"lambert2"`）按常规缺失贴图处理（未开启 `--allow-missing-dependencies` 时拒绝，开启后记为 `missing` 留空）。
8. **媒体容器预检**：PMM 中非空的音频、视频、背景图引用必须位于模板目录内、无重解析点、文件存在且通过 Yukiori `PmmMediaImport` 真实容器字节头检查：
   - 音频：`.wav`（RIFF WAVE，且必须通过 `PcmWaveInfo.Read` 校验为有效 PCM WAV）；
   - 视频：`.avi`、`.mp4`、`.mov`、`.mkv`、`.webm`、`.wmv`、`.mpg`、`.mpeg`；
   - 背景图：`.bmp`、`.png`、`.jpg`、`.jpeg`、`.gif`、`.tga`。

## 导出 Modern `.pma` 包（`export-pma`）

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'

# 从原生 PMM 0002 直接导出并校验
dotnet $dll export-pma scene/take.pmm 932 scene/take.pma --verify

# 从 .ydlp 与外部 PMX 清单导出，覆盖角色、样式与超长模型头
dotnet $dll --pmx-map scene/pmx-map.json export-pma scene/take.ydlp scene/take.pma `
    --physics BepuMmd `
    --style star-rail `
    --model-style 0=mmd `
    --role 1=Environment:physical `
    --model-header 0=Actor0 `
    --verify

# 启用 --report-v1 结构化报告模式
dotnet $dll --report-v1 --pmx-map scene/pmx-map.json export-pma scene/take.pmm 932 scene/take.pma --verify
```

### 选项说明

所有单值选项（`--physics`、`--style`、`--allow-missing-dependencies`、`--verify`、`--indoor-lights`）均不可重复出现；按角色指定的选项（`--model-style`、`--role`、`--model-header`）可重复多次，但同一角色编号不可重复，且必须是当前 PMM 中真实存在的角色编号。

| 选项 | 默认值 | 说明 |
| --- | --- | --- |
| `--physics <Bullet\|BepuMmd\|Bepu>` | `BepuMmd` | 写入 `.pma` 工程设置的物理后端标识，严格区分大小写 |
| `--style <id>` | `mmd` | 全局默认渲染预设稳定 ID（`1..128` 个 ASCII 字符 `[A-Za-z0-9._-]`；Yukiori 内置 ID 包括 `mmd`、`star-rail`、`wuthering-waves`、`endfield`，亦支持任意合法自定义 ID） |
| `--model-style <actor>=<id>` | 无 | 可重复，按角色编号覆盖单个模型的渲染预设 ID |
| `--role <actor>=<spec>` | 自动分类 | 可重复，人工覆盖该角色的自动分类结果（见下表 7 种规格） |
| `--model-header <actor>=<shortName>` | 原模型名 | 可重复，仅覆盖该角色写入内置 VMD 动作头部的 20 字节模型名（不改变场景显示名）；值须非空、不含 NUL 且在当前代码页下 `<= 20` 字节 |
| `--allow-missing-dependencies` | 关闭 | 允许缺失或指向模型目录外的贴图留空打包，并在返回 JSON 中列出全部 `skippedTextures`；未启用时遇到缺失或越界贴图直接拒绝导出 |
| `--indoor-lights` | 关闭 | 检测到室内环境（`Environment` 且 `environmentIndoor = true`）且场景尚无原生灯光时，通过 `7×7` 垂直射线定位真实内天花板高度（忽略外屋顶壳层），在其严格下方自动合成 `1..4` 盏暖色 `Area` 区域光（仅离角色焦点最近的主光投射阴影），并在 `EnvironmentStrength < 0.20` 时保守抬升至 `0.22` |
| `--verify` | 关闭 | 原子发布前对同目录暂存 `.pma` 执行完整 `PmaProjectStore.Load` 回读校验：对 `BepuMmd`/`Bepu` 使用真实 `ProjectPhysicsRuntime` 刚体运行时（`physicsVerified: "bepu-runtime"`），对 `Bullet` 执行元数据校验（`physicsVerified: "metadata-only"`）；同时核验音频 PCM WAV、角色数量、`Physics.EffectiveBackend`、`DefaultRigidBackend == null`、默认/逐角色渲染预设、逐角色 `ModelPurpose` 以及已添加的室内灯光数量 |

`--role` 支持全部 **7 种规格**（`<spec>` 不区分大小写）：

| `<spec>` | `Role` | `EnvironmentIndoor` | `PhysicalStage` |
| --- | --- | --- | --- |
| `Character` | `Character` | `null` | `false` |
| `Environment` | `Environment` | `null` | `false` |
| `Environment:indoor` | `Environment` | `true` | `false` |
| `Environment:outdoor` | `Environment` | `false` | `false` |
| `Environment:physical` | `Environment` | `null` | `true` |
| `Prop` | `Prop` | `null` | `false` |
| `Unspecified` | `Unspecified` | `null` | `false` |

> **互斥约束**：`Environment:physical`（`PhysicalStage = true`）与 `Environment:indoor` / `Environment:outdoor`（`EnvironmentIndoor = true | false`）严格互斥，不能同时生效。

### 导出 JSON 输出

原模式 stdout 与 `--report-v1` 的 `result` 输出相同的去路径 JSON 结构：

- `inputKind`：`"pmm"` 或 `"ydlp"`；
- `sha256`：已发布 `.pma` 的 64 位大写十六进制 SHA-256；
- `sizeBytes`：文件字节数；
- `fileCount`：`.pma` 包内文件总数；
- `actorCount`：导出的模型数量；
- `physics`：实际写入的物理后端（`"Bullet"` / `"BepuMmd"` / `"Bepu"`）；
- `style`：全局默认渲染预设稳定 ID；
- `modelStyles`：按角色号升序排列的单模型样式映射对象（如 `{"0": "mmd"}`）；
- `verified`：是否执行并通过了 `--verify` 回读验证；
- `physicsVerified`：物理校验级别——启用 `--verify` 且物理后端为 `BepuMmd`/`Bepu` 时为 `"bepu-runtime"`，为 `Bullet` 时为 `"metadata-only"`，未启用 `--verify` 时为 `null`；
- `indoorLightsAdded`：通过 `--indoor-lights` 合成并写入场景的室内天花板 `Area` 区域光数量（整数，未启用或无室内环境或已有原生灯光时为 `0`）；
- `allowMissingDependencies`：是否开启了缺失贴图留空；
- `skippedTextureCount` 与 `skippedTextures`：跳过贴图计数及明细数组，每项仅含 `{ "model", "slot", "reason" }`（`reason` 仅为固定枚举 `"missing"`、`"outside-model"` 或 `"skipped"`，不输出贴图文件名）；其中 `model` 已从 Yukiori 内部按绘制顺序排列的零基布局下标映射回 **PMM 角色编号（`PmmModel.Index`）**，与 `roles[].index`、`--role`、`--model-style` 及 `--model-header` 保持完全一致；
- `mediaCount`：打包进入 `.pma` 的媒体轨数量；
- `roles`：逐角色最终生效分类 `{ "index", "record", "role", "environmentIndoor", "physicalStage", "confidence", "overridden" }`。

### 原子发布、输出约束、隐私与不兼容拦截

- **原子发布与永不覆盖**：在加载重资产前即校验输出路径（拒绝 `..`、非 `.pma` 扩展名、不存在的父目录、父目录或目标路径上的重解析点以及已存在目标）。实际写出时先在目标同目录写入临时文件 `.ydl-stage-<guid>.pma`，在独立临时缓存目录完成快照封装、元数据核查与可选 `--verify` 回读；全部通过后再次检查重解析点与目标不存在，最后通过 `File.Move(..., overwrite: false)` 原子发布。任意阶段失败均自动删除暂存文件与临时缓存，不遗留半成品。
- **外部 PMX 输出目录约束与贴图安全白名单**：启用 `--pmx` 或 `--pmx-map` 时，`export-pma` 强制输出 `.pma` 必须直接位于源 `.pmm` 或 `.ydlp` 所在的模板目录内（详见[外部 PMX 说明](RELINK.md)）；在 `--report-v1` 模式下，非法 `.pma` 扩展名或越界输出目录均精确汇报 `command: "export-pma"`、`stage: "save"` 与 1-based `argument`（计入 `--report-v1` 与所有 `--pmx`/`--pmx-map` 前缀词）。同时，外部 `--pmx` / `--pmx-map` 模式会对外部绑定角色的每一条被引用贴图严格执行 `ExternalPmx.Texture` 安全校验（仅允许位于模型目录内的 `png`/`bmp`/`jpg`/`jpeg`/`tga`/`gif`/`tif`/`tiff`/`sph`/`spa`/`dds` 常规文件）——**所有指向模型目录外的贴图引用（包括 `../outside.png` 等父级跳转或绝对路径）、非贴图扩展名引用（即使不存在，如 `.txt`/`.json`）、磁盘上既有无扩展名文件或同扩展名目录，无论是否传入 `--allow-missing-dependencies` 都会在 `validate` 阶段直接拒绝**；仅模型目录内缺失且扩展名合法或不存在的无扩展名残留引用（如 `"lambert2"`，`missing`）按 `--allow-missing-dependencies` 开关决定拒绝或留空。`skippedTextures` 中的 `outside-model` 跳过路径仅适用于未启用外部 PMX 绑定的本地模式下、良性父级相对且扩展名合法的目录外贴图。未启用外部绑定时可输出到任意已存在的本地目录（仍禁止重解析点与覆盖既有文件）。
- **零路径泄露**：标准输出 JSON、`--report-v1` 报告、错误消息与跳过贴图清单均不回显外部模型路径、清单路径、本机绝对路径或贴图文件名；当 `.ydlp` 关联的原模板 `.pmm` 或项目依赖文件缺失（或触发重解析点/I/O 异常）时，`pma-classify` 与 `export-pma` 均会将底层错误脱敏为固定静态去路径提示（如 `missing template PMM referenced by project`、`missing project dependency file`），绝不泄露模板文件名或依赖路径。
- **不兼容拦截汇总**：除上述 `pma-classify` 预检项外，`export-pma` 还会拒绝无法绑定至 PMX 的角色动作、非法 PMM 重力或控制元数据，以及（未传 `--allow-missing-dependencies` 时的）任意缺失或指向模型目录外的贴图。

## 独立快捷脚本（`Pmm/pmm-to-pma.ps1`）

[`Pmm/pmm-to-pma.ps1`](pmm-to-pma.ps1) 同时兼容 Windows PowerShell 5.1+ 与 PowerShell 7+，自动查找 `Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll`（缺失时回退 `Debug`，亦可用 `-PmmDll` 显式指定）。脚本每次都会先执行 `pma-classify` 打印易读的分类与预检表（含得分、20 字节头部检查与按权重绝对值排序的前 3 条关键信号）；除非传入 `-ClassifyOnly`，随后自动执行 `export-pma` 并打印去路径导出摘要。

| 脚本参数 | 默认值 | 说明 |
| --- | --- | --- |
| `-InputPath`（位置 0，必填） | 无 | `.pmm` 或 `.ydlp` 路径 |
| `-OutputPath`（位置 1，可选） | 输入同目录同名 `.pma` | 目标 `.pma` 路径；省略时自动落在输入模板同目录，天然满足外部 PMX 输出目录约束 |
| `-Page` | `932` | `.pmm` 输入代码页（`932` 或 `936`）；`.ydlp` 输入自动忽略 |
| `-PmxMap` | 无 | 推荐方式，透传为 `--pmx-map <manifest.json>` |
| `-Pmx` | 无 | 可重复，支持 `"actor=record=absolute-file.pmx"` 紧凑格式或三元组 `actor, record, file.pmx` |
| `-Physics` | `BepuMmd` | `BepuMmd`、`Bepu` 或 `Bullet` |
| `-Style` | `mmd` | 全局默认样式 ID |
| `-ModelStyle` | 无 | 字符串数组，透传多个 `--model-style <actor>=<id>` |
| `-Role` | 无 | 字符串数组，透传多个 `--role <actor>=<spec>` |
| `-ModelHeader` | 无 | 字符串数组，透传多个 `--model-header <actor>=<shortName>` |
| `-AllowMissingDependencies` | 关 | 透传 `--allow-missing-dependencies` |
| `-ClassifyOnly` | 关 | 仅运行分类与预检表格，不导出 `.pma` |
| `-Verify` | **`$true`** | 默认启用 `--verify`；传 `-Verify:$false` 可跳过回读校验 |
| `-PmmDll` | 自动定位 | 手动指定 `Ydl.Pmm.dll` 路径 |

### 常用示例

```powershell
# 1. 仅查看分类与导出前预检（不写文件）
./Pmm/pmm-to-pma.ps1 scene/take.pmm -ClassifyOnly

# 2. 结合外部 PMX 清单导出，指定物理舞台覆盖与全局样式（默认开启 -Verify）
./Pmm/pmm-to-pma.ps1 scene/take.pmm scene/take.pma `
    -PmxMap scene/pmx-map.json `
    -Role '1=Environment:physical' `
    -Style star-rail

# 3. 处理超 20 字节模型名与缺失贴图
./Pmm/pmm-to-pma.ps1 scene/take.pmm -Page 936 `
    -PmxMap scene/pmx-map.json `
    -ModelHeader '0=LeadActor' `
    -AllowMissingDependencies

# 4. 从 .ydlp 导出并切换 Bullet 物理后端、跳过回读验证
./Pmm/pmm-to-pma.ps1 scene/take.ydlp -Physics Bullet -Verify:$false
```

## 导演 MCP 中的只读分类工具（`pma_classify`）

本地 stdio 导演主机（`ydl-director`，见[本地 stdio MCP](MCP.md#导演模式--director)）在最低权限的只读层级即注册了 `pma_classify` 工具（`readOnlyHint = true`），无须进入 `--draft` 或 `--approve` 模式：

- **入参模式**：空对象 `{}`（严格 `additionalProperties: false`，不接收任何文件路径或覆盖参数）。
- **外部模型库支持**：沿用启动者在 `mcp` 之前传入的 `--pmx` / `--pmx-map`，不持久化、不回显任何路径。
- **返回内容**：与 `pma-classify <project.ydlp>` 相同的去路径 `PmaClassifyResult`（含 `revision`、`canExport`、`issues` 与逐角色四信号证据），供导演客户端在调用 CLI `export-pma` 前核对分类结果与预检问题。
