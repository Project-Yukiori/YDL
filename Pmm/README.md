# 用已有 PMM 调整一段表演

[动手前先读原键、邻键和眼位](READBACK.md)。从 `assets scene.pmm auto` 开始，用 `keys` 核对局部旋转和曲线，用 `observe` 的 `eyeLandmarks` 区分眼中点与控制骨，再复查改稿。

[结构化命令结果](../CLI_REPORT.md) 介绍如何在显式 PMX 选择（`--pmx` / `--pmx-map`）前启用 `--report-v1`，现已覆盖37 条 `Ydl.Pmm` 命令，包括新建工程（`init-pmm`）、导入导出、原子事务流水线（`pipeline-preview` / `pipeline-apply`）、PMA 分类与导出、Modern V2 帧、视频与表情图谱渲染及预设查询（`render-frames` / `render-video` / `video-presets` / `render-morph-sheet`）、观测、构图、组合表情、曲线接缝、空间影响、重定时（含表情过渡）、FK 求解、VMD 往返、绑定审计与旧版 PMM 0001 检查。

[扩展骨骼与镜头通道](CHANNELS.md) 说明骨骼位移 `y`/`z`、曲线 `curveY`/`curveZ`/`curveRotation` 以及镜头旋转 `rotX`/`rotY`/`rotZ`、`fov`、`perspective`、`easeRotation`、`easeFov` 的原生字节编辑规则。

[导入前检查角色绑定](RELINK.md#导入前检查角色绑定) 一次查看所有角色的未匹配、重名、编码歧义和目标争用。

[只读检查旧版 PMM 0001](LEGACY.md) 可按顺序补充外部轨道清单，核对记录及内存写回结果。

[普通补丁的空间影响](IMPACT.md) 查询父子骨、局部锁及挂载附件的逐帧变化。

[曲线接缝检查](SEAM.md) 对照骨骼 X 位移和独立镜头距离的端点切线、实际逐帧速度，并按指定目标生成可预览的控制点建议。

[局部四元数精修](LOCAL_ROTATION.md) 可用普通补丁替换自由骨骼（含正交 `LocalAxis` 骨）内部键的完整局部旋转。

[原生稀疏键编辑](KEYS.md) 支持骨骼、表情、`camera` 与 `mN/state` 状态轨（`outsideParents` 支持 `"-1"`/`"model"` 整模槽）的 `insert`/`delete`/`resample`/`append`/`upsert`（含多帧批量、激活态外部亲精确校验与仅含首帧轨道）、**声明式表情包络**（`action: "envelope"`，支持 4 点/5 点/平台保持与 `envelopes: [...]` 批量非重叠包络及防慢渗前保零锚点）、镜头单次与批量原子 `cut`（自动同步 `scope.cuts`，支持 `declareCut: false` 退出）、多角色 `scope.json`（`actors`）以及普通 `preview`/`apply` 的 `allowBoundary: true` 边界键 opt-in。

**原子事务流水线（`pipeline-preview` / `pipeline-apply`）** 支持在单次原子事务中顺序编排多个写步骤（`steps: [{ kind: "splice"|"solve"|"retime", request }]`，自动串联修订与模型摘要）并附带只读诊断（`diagnostics: [{ kind: "observe"|"camera"|"blend", request }]`，完整支持 `observe.anatomy`/`floor`/`selfCollision`/`physics`/`fluidity` 与 `camera.craft` 等 M13A 导演审计段）：执行 Step 0 前先执行 **Pass 0 前置静态校验**，一次性核对全部 `steps[]` 与 `diagnostics[]` 的必填字段、参数边界与合法属性（任一尾部诊断缺必填项、参数越界或带未知键即快速失败并报 `pipeline diagnostic N (<kind>) failed: ...`，零金丝雀回显）；`pipeline-preview` 零写盘返回 `baseRevision`、`nextRevision`、域隔离 `approvalToken`、`stepCount`、`diagnosticCount` 与各步/诊断结果（`solve` 步骤在 `steps[i]` 摘要中直接透传 `peakError`、`maxError` 及开启 `snapToSurface: true` 时的 `snappedTargetPoint`）；任意步骤失败立即整体回滚并定位 `pipeline step N`；`pipeline-apply <project.ydlp> <pipeline.json> <approvalToken> <output.ydlp>` 同样透传上述 `steps[i]` 摘要并将整批提交为单条 `PipelineStep` 历史记录，支持一次 `undo` 完整回退到基线版本，且全面支持 `--pmx` / `--pmx-map` 与 `--report-v1`。

[微调接触与视线](SOLVE.md) 支持 `contact + targetWorld`、同角色自接触（自动排除求解链蒙皮三角面）、`LocalAxis` 骨零权重骨表情（单轴与同骨多轴）、可选 `allowSubordinateIk: true`（从属跟随 IK，默认以纯轨道 ID `ik coupled: m<actor>/b<slot>` 拒绝）、`snapToSurface: true`（自动吸附目标表面并返回顶层 `snappedTargetPoint`）、`allowMultiAxisNeighbors: true`（支持 `splice` 写入 `rotationDeg` 边界键后的 2/3 轴边界投影并原样保留保护帧姿态）以及对称/非对称过渡帧 `rampInFrames` / `rampOutFrames`（在过渡帧继续严格执行连续性与 `protect` 审计）。

[本地 stdio MCP](MCP.md) 同时提供局部返修桥接（`ydl-feedback`）与全流程导演主机（`--director` / `--draft` / `--approve`，18 个工具、三级权限、域隔离令牌、受限渲染目录与严格去路径防泄露）。

[Modern .pma 导出与角色分类](PMA.md) 提供只读 `pma-classify`（四信号可解释角色分类，含天空球安全局部室内围合判定、忽略常量重复键与超薄小薄板道具识别、以及 `animated-prop-bones` 可动道具信号与导出预检）、支持真实托管 `BepuMmd` 运行时校验与局部房间有效 `--indoor-lights` 室内面光源合成的 `export-pma`（含 `--physics`、`--style`、`--model-style`、`--role`、`--model-header`、`--allow-missing-dependencies`、`--indoor-lights`、`--verify` 原子发布）以及一键脚本 [pmm-to-pma.ps1](pmm-to-pma.ps1)，直接承接原生 PMM 0002 或 `.ydlp` 工程。

[场景创建与 Modern V2 渲染](RENDER.md) 说明原生 `init-pmm`（从 JSON 配方原子生成可逐字节往返的 PMM 0002、MMD 9.32 默认外部亲槽与可选 `outsideParentSubjects`、初帧姿态与骨骼/表情/状态/镜头关键帧预设及可选 `--emit-pmx-map` 清单）、`video-presets`（只读查询四档视频质量预设元数据与编解码参数）、`render-frames`（硬件 D3D12 Modern V2 + `BepuMmd` 物理 / 显式 CPU 运动学静帧与接触表输出）、`render-video`（单遍 D3D12 Modern V2 + FFmpeg 编码 + `ffprobe` 解码验证与同步接触表，支持 `qualityPreset`：`draft`/`standard`/`high`/`master`/`ask` 与 `promptOnly` 预设确认）和 `render-morph-sheet`（单会话强制无物理正面肖像表情图谱自动分页 `sheet-01.png`… 与 `morph-sheet.json`），内置 `mmd`、`star-rail`、`wuthering-waves`、`endfield` 四套渲染风格、骨骼映射与 GI Toon 调色板保护及室内垂直射线自动补光。

[表情安全分析与目录图谱](MORPH_SAFETY.md) 说明纯几何、模型无关的面部表情聚类与风险审计（零表情名黑名单：`Group` / PMX 2.1 `Flip` 静态并集编目 + `SelectFlipSlot` 精确时间线求值、`mouth_primary` / `mouth_modifier` / 空间重叠切分 `eyelid_*` 与 `eyebrow_*` / `decal_or_sparse_overlay`、去均值连通岛混合虹膜 `PUPIL_SCALE_RISK` / 巩膜纵向扩张 `EYE_WIDEN_RISK`（`[WIDEN]` / `EYE_WIDEN_CAUTION`） / `EYE_OVERLAY_OR_SWAP` / `SPARSE_HEAD_OVERLAY`、洁净短交叉淡变 `crossfadeTransitions` 自动降级、`observe.morphSafety`、`blend` 增量摘要与 `render-morph-sheet` 的 `morph-sheet.json` 图谱工作流）。

Ydl.Pmm 在原工程旁新建 .ydlp 记录选区、依赖摘要及逐次编辑。此文件采用 YDL-PMM/1 外部模板格式，保管时需同时保留原 PMM 和项目内素材的相对位置。模型库独立存放时可用 `--pmx` 或 `--pmx-map` [逐角色或按清单指定外部 PMX](RELINK.md)，覆盖导入、原子流水线（`pipeline-preview` / `pipeline-apply`）、PMA 分类与导出、帧/视频/表情图谱渲染与预设查询（`render-frames` / `render-video` / `video-presets` / `render-morph-sheet`）、观测、相机、求解、分层、连续性、VMD 复制与草稿回填（`vmd-draft`）、解绑、换手、交接、动作库、返修反馈与本地 MCP 及 `keys` 工程查询等工作流命令。根目录 Ydl 命令使用的 YDLP1 是独立的内嵌格式。两个入口不能互换。

[从 VMD 提取普通补丁](../VMD.md#从-vmd-提取普通-pmm-补丁) 支持本地与 `--pmx`/`--pmx-map` 外部 PMX 工程，可预览并采用选定内部键的局部值。

同一程序集还提供 [VMD 交换命令](../VMD.md)。VMD 导入生成 YDLP1，使用根目录 Ydl 命令编辑。从当前工程复制所选局部键或独立镜头时，先[核对预检和损失](../VMD.md#从当前-pmm-工程另导副本)（支持可选 `--model-header`、`--codepage 932|936` 与 `--skip-unencodable-tracks`）。PMM 的 import 和 export 仍然只读原模板、直接回写新副本。

[组合表情检查](BLEND.md) 在同一姿态下比较单项与叠加位移，支持多角色选区与按目标角色顶点数计费，定位新增交线、退化面并在完整 JSON 中附带增量 `morphSafety` 安全摘要。

[按速度或目标长度重定时](TIMING.md) 使用同一模板和历史。它统一调整各角色与场景事件的时间，普通手动方案仍只编辑已选角色及轨道。

[观测动作与模型](OBSERVE.md) 按帧窗核对指锁、外部亲跟动、成对切镜，从顶点变形区分同名表情，并支持可选 `morphSafety` 表情安全审计以及 M13A 导演体检审计（`anatomy` 解剖学合理性、`floor` 穿地/浮空/脚滑、`selfCollision` 自穿模与道具穿模、`physics` 纯 CPU 无头 `BepuMmd` 物理审计与切镜豁免、`fluidity` 曲线流畅度/眨眼/眼先头后/齐落检测）。

[摄影机与舞台](CAMERA.md) 从同一工程只读查询构图、自遮挡与环境遮挡细分（`selfBlocked`/`environmentBlocked`）、穿墙、可选角色忽略（`ignoreActors`/`ignoreSelfActor`）、`step`/`frames` 子采样、候选环绕角度以及可选 `craft` 摄影机运镜与剪辑工艺审计（出框、过小构图、碎切/高切镜密度、微缩放/微抖动、超限环绕与外部亲手工键漂移）。

[局部动作库与跨骨架复用](RETARGET.md) 把已验证的单轴动作另存为本地片段，按目标骨架比例换算接触点并核验世界误差。

[局部返修与审片](FEEDBACK.md) 查询异常、限制候选和轮数，比较同帧动作，再决定是否另存。

[分层导演](LAYERS.md) 用 .ydl 编排推拉、表情与骨骼拍点，检查受保护构图，导出可逐键手改的计划。

[双人交接](HANDOFF.md) 用一组 .ydl 指令核对走位、握持、切镜和解除，另存后可导出原生 PMM。

[解除模型外部亲](DETACH.md) 在已有状态键之间保留世界姿态，逐键检查手腕、子骨和切点。

[附件换手补偿](GRIP.md) 在手腕坐标轴不同的情况下保持整数帧世界姿态，标出半帧损失和换回边界。

[跨镜头快照与连续性](CONTINUITY.md) 按场次记录首尾实测状态、未完成动作和锁，核接缝并重编局部表演。

## 从公开源码构建

Windows、.NET 10 SDK（见 global.json）、Git、Python 3.10+。在仓库根目录执行，使用空闲的 upstream 和 pmm-result 路径。首次需要访问 GitHub 及 NuGet。

```powershell
git init upstream
git -C upstream remote add origin https://github.com/Project-Yukiori/miku-dance-advance.git
git -C upstream fetch --no-tags --depth=1 --filter=blob:none origin 421c57122f624c871b03fb3bf56f29713f5b7e11
git -C upstream sparse-checkout set src/Yukiori.Core src/Yukiori.Formats src/Yukiori.Animation src/Yukiori.Application src/Yukiori.Physics src/Yukiori.Physics.Bepu src/Yukiori.Physics.Bullet src/Yukiori.Physics.Runtime src/Yukiori.Plugins.Contracts src/Yukiori.Rendering.D3D12 src/Yukiori.ViewOutput src/Yukiori.ViewOutput.D3D12 src/Yukiori.ViewOutput.FFmpeg src/Mda.StylePlugin.Shared src/Mda.StylePlugin.StarRail src/Mda.StylePlugin.WutheringWaves src/Mda.StylePlugin.Endfield native/Mmd.Modern.Mikktspace third_party/fsr1 third_party/smaa third_party/fsr-api third_party/xess-api tools/dxc
git -C upstream checkout --detach FETCH_HEAD
./Pmm/build.ps1 -YukioriRoot upstream
python -B sample/pmm/verify.py Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll pmm-result
python -B sample/yukiori_render.py yukiori-render-result
```

[构建脚本](build.ps1) 核对 [Yukiori 固定提交](https://github.com/Project-Yukiori/miku-dance-advance/tree/421c57122f624c871b03fb3bf56f29713f5b7e11) 及其源码、着色器、第三方资源和 DXC 清单。为访问内部轨道解析、导入、物理运行时、风格插件、离线输出及路径检查接口，直接把上述 17 个模块（`Yukiori.Core`、`Yukiori.Formats`、`Yukiori.Animation`、`Yukiori.Application`、`Yukiori.Physics`、`Yukiori.Physics.Bepu`、`Yukiori.Physics.Bullet`、`Yukiori.Physics.Runtime`、`Yukiori.Plugins.Contracts`、`Yukiori.Rendering.D3D12`、`Yukiori.ViewOutput`、`Yukiori.ViewOutput.D3D12`、`Yukiori.ViewOutput.FFmpeg`、`Mda.StylePlugin.Shared`、`Mda.StylePlugin.StarRail`、`Mda.StylePlugin.WutheringWaves`、`Mda.StylePlugin.Endfield`）的 C# 文件、着色器与 CP932 资源编入同一程序集。源码仅在构建时读取。请保留上游 [MPL-2.0 与第三方许可说明](https://github.com/Project-Yukiori/miku-dance-advance/blob/421c57122f624c871b03fb3bf56f29713f5b7e11/LICENSING.md) 及输出目录中的各组件许可声明。其 Formats 模块使用 [SharpZipLib 1.4.2](https://www.nuget.org/packages/SharpZipLib/1.4.2)（MIT），托管刚体物理运行时使用 [BepuPhysics 2.4.0](https://www.nuget.org/packages/BepuPhysics/2.4.0)（Apache-2.0），渲染器使用 Vortice.Direct3D12 和 Vortice.D3DCompiler 2.3.0。已有相同版本的本地 NuGet 源可通过 -Source 指定。首次构建需联网获取微软 DXC v1.8.2505.1 的 x64 压缩包。脚本使用上游 tools/dxc/manifest.json 校验压缩包、三个运行文件与许可的 SHA-256，缓存到构建目录。保留输出中的 dxc 目录及第三方声明。WPF 用于读常规贴图和编码 PNG，TGA 贴图由内置解码器直接解析（支持 24/32 位无压缩与 RLE，并兼容零 Alpha 保护）。升级时同步核对构建脚本与 CI 版本、许可和内部接口，并复验原包摘要、PMM 字节预言和保护区间。

## 先看自制工程

浏览生成的 pmm-result/frames/index.html，对比第 19、20 帧的切镜，第 30、40 帧的右上臂，第 34、49 帧的笑容和第 52 帧的推近。两人都叫 Twin，使用同一自制 PMX。左侧角色的工程编号是 7，另一人为 19。原工程 twins.pmm 与副本 directed.pmm 的 6 个调整仅有 18 个不同字节，测试用独立偏移和四元数计算核对整个文件，包含原有物理标记、附件、插值和未知尾部。生成结果保存在 result.json，逐帧数据见 frames/world.json 和 frames/compare.json。

[选区](../sample/pmm/scope.json) 按 PMM 模型号与原骨骼、表情名表的零基下标指定轨道（亦支持 `"actors": [...]` 授权多角色及 `mN/state` 模型状态轨），camera 是全局镜头。范围 [21,75) 左闭右开。锁住食指局部轨道、镜头 [0,21) 及右臂 [50,76)。模型 19 的动作保持原样，推近会同时影响两人的构图。

[创作者意图](../sample/pmm/intent.json) 指定第 20 至 50 帧为单向动作。局部 Z 角偏离端点连线至少 6 度且运动反向时，建议按前后邻键的时间距离线性修正。单帧突变和停顿另做标记。样例上臂在该区间的世界 Z 角相邻差反向次数从 4 降到 0，二阶差分绝对峰值约从 4.4 降到 0.2 度/帧²。停顿和第 59 帧甩臂保持原样。手指随父级移动，局部角保持，空间接触点仍须检查。笑容起峰收三键平移 15 帧，按 30 fps 晚半秒。镜头有符号距离从 −17 调到 −16。

## 手动审阅和另存

以下使用已生成的样例目录。自己的工程先用 `assets scene.pmm auto` 核对编码，再按实际编码页运行 inspect，核对模型号、轨道、依赖与帧号，再另写 scope 和 intent。缺件或无法精确回写时停止。仅处理可信本地目录，操作期间保持工程和素材不变，使用新文件名。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
$src = 'pmm-result/twins.pmm'
$take = 'pmm-result/manual.ydlp'
$plan = 'pmm-result/review.json'
dotnet $dll inspect $src 932
dotnet $dll import $src 932 sample/pmm/scope.json $take
dotnet $dll info $take
dotnet $dll diagnose $take
dotnet $dll advise $take sample/pmm/intent.json $plan
$p = dotnet $dll preview $take $plan | ConvertFrom-Json
$p.changes | ConvertTo-Json -Depth 8
dotnet $dll compare $take $plan $p.token pmm-result/manual-frames '19,20,30,34,40,49,52,59,75'
```

diagnose 给出骨骼 X 位移、表情权重或镜头距离的相邻斜率与线性残差。advise 单独评估平面旋转，生成可编辑的 JSON 动作数组。也可手写动作，使用 track、frame、action 和 values 数组。默认只改已有内部键（确需修改首末边界键时，可在单条编辑上显式指定 `"allowBoundary": true`，详见[原生稀疏键编辑](KEYS.md)）。turnZ 指定绝对角度（单位四元数，纯 Z，W 正，角度在 −180 至 180 之间），x 指定位移，curveX 指定四个 0 至 127 的整数，move 指定表情目标帧，weight 指定 0 至 1 的权重，distance 指定镜头距离。整批按改前帧定位，重排或碰撞拒绝。改前和改后相邻键间的潜在插值影响都须在选区内并避开手动锁。

检查 manual-frames/index.html 和逐键影响后再决定是否执行以下命令。修改方案后重新 preview。命令失败返回 1，标准错误输出 JSON。撤销时使用当前项目版本，可通过 diagnose 获取，每次移除最后一次应用。继续编辑时从新文件重新 preview。

```powershell
$after = 'pmm-result/accepted.ydlp'
dotnet $dll apply $take $plan $p.token $after
dotnet $dll diagnose $after
dotnet $dll export $after pmm-result/copy.pmm
dotnet $dll inspect pmm-result/copy.pmm 932
dotnet $dll undo $after $p.token pmm-result/reverted.ydlp
```

## 搬迁、名称与键身份

[跨入口搬迁复验](../README.md#搬迁与重开) 会移走自制工程原目录，再从新位置重开。info 校验历史和依赖，输出外部引用格式、原模板摘要、当前版本与依赖清单。手写 JSON 和 advise 方案使用相同的 preview 和 apply。完整检查结果应显示建议与手写的同一组编辑产生相同的工程字节。

inspect 中的 actor index 是 PMM 角色号。每个轨道保留原名 name 和确切的 PMX 零基序号 pmxIndex、模型名表文本 pmxName；携带有效正交 `PmxBoneFlags.LocalAxis`（`0x0800`）的骨骼绑定额外附带正交归一化后的 `localAxis: { x, y, z }`（非有效 `LocalAxis` 骨省略，同见 `bindings`、`observe` 与 `feedback summary`）。名称逐字匹配，尾空格不删除。对原始名称字节同时检查 CP932 和 CP936 的严格解码结果。重名骨骼、无法匹配项、不同解码歧义及目标争用仍严格拒绝导入；对于 PMX 中的重复表情名，若对应 PMM 槽位全程未使用（所有关键帧权重均为 `0`），`inspect` 会放行并在该槽位标注 `ambiguous: true` 与 `candidates`（唯一匹配槽位保持原有 `{ id, name, pmxIndex, pmxName }`），`import`（仅授权唯一轨道）、`feedback`、`splice`、`observe`、`pma-classify`、`export-pma` 与 `render-frames` 均可正常推进；一旦将重复表情槽位写入 `scope.tracks`、在 PMM 中赋予非零权重或在 `observe`/`blend` 中显式引用，仍以 `ambiguous PMX binding` / `duplicate morph` 严格拒绝。模型缺少合法贴图（含导模工具遗留的不存在无扩展名贴图名如 `lambert2`）时，可在 `inspect <pmm> <page> --allow-missing-dependencies` 与 `import <pmm> <page> <scope.json> <new.ydlp> --allow-missing-dependencies` 显式放行（详见 [外部 PMX 说明](RELINK.md)）。错误中的 binding 给出角色号、源轨道、原名、原始字节、各编码读法与候选 PMX 编号。previous 非空表示已占用该项的轨道。先核对素材和轨道表，不能直接用第一个候选替换。外部 PMX 模式与离线渲染/创建命令下的 JSON 解析失败在保留 `"invalid project or request JSON"`（或 `"invalid JSON input"`）前缀的同时附带零泄露的结构诊断：缺失必填字段、未知字段及静态 C# DTO 允许字段名列表（根级 `unexpected property (allowed: ...)` 或嵌套对象 `unexpected property at $.path (allowed: ...)`，绝不回显用户未知键名）、已知模式非法值路径或行列字节偏移；`scope.json` 未知根字段（`unknown scope property (allowed: ...)`）、`splice` 曲线对象未知字段（`unknown curve property (allowed: x, y, z, rotation, distance, fov)`）与 `init-pmm` 骨骼/镜头曲线未知通道在本地与外部 `--pmx`/`--pmx-map` 模式下亦统一提供零泄露 `(allowed: ...)` 提示。

用 original 模板摘要、track 和 objectIndex 追踪同一条记录。revision 指定本次编辑的起点。changes 里的 frame 是该版本的原帧，targetFrame 是整批生效后的帧。第 34 帧笑容峰值在角色 7 的 m7/f0 轨道，记录号 52。要在延后笑容的同批改峰值，向完整提案追加以下对象。

```json
{"track":"m7/f0","frame":34,"action":"weight","values":[0.75]}
```

应用后重开，新提案改用第 49 帧，仍是记录 52。另一角色也使用记录号 52，轨道为 m19/f0。查看 reopen-result/review.json 的两条原帧 34 记录，影响范围均为 [25,59)，因此第 57 帧的手动锁也能阻止修改。撤销每次回到前一版，旧预览令牌不能用在其他方案或版本上。

## 范围

仅支持可逐字节往返的 PMM 0002、可完整绑定的 PMX 和本地素材。默认仅解析项目内的相对引用。原始工程只读，导出直接按模板修改并回读，未经过 VMD。模型贴图须位于模型目录内。附件和媒体只检查直接引用，不展开附件依赖，不播放声音。保留保存姿势、IK 和物理标志，不编辑这些信息。未验证外部创作软件的实际播放。

数值 preview 不启动设备。compare、[retime-compare](TIMING.md) 和反馈审片使用相同的 800×600 离屏入口。通过进程环境变量 `YDL_RENDERER` 选择后端，选择不写入工程或确认令牌。

- `auto` 为默认值，优先使用真实 D3D12 设备上的 Yukiori Modern V2，4× MSAA。遇到 WARP、缺失编译器、设备能力不足或渲染管线回退，整套改用 CPU 重绘。
- `modern-v2` 要求每张图都在硬件上激活 Modern V2，失败返回非零且不发布对照目录。
- `cpu` 使用 CPU 网格光栅、深度、贴图和 2 倍线性超采样，无需初始化显卡。

运行 `python -B sample/portraits.py Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll portraits-result` 可复核自制角色单人、同模、异模、反排、显隐和保存重开。改用新目录并追加 `--hardware` 可在支持的设备验证真实渲染。同模双人使用默认 auto，要求实际激活 Modern V2，其他布局强制硬件。发丝和眉睫分属不同角色时不应共同激活眼部模板。

打开对照目录的 `renderer.json` 查看请求、实际后端、设备、激活状态和回退原因。GPU 逐图记录阴影、发影预处理和绘制统计。

compare 和 feedback 的 CPU 审片均按当前帧材质开关和双面规则处理。单面材质只画朝向相机的三角形，同位置反绕序的内衬不会覆盖正面。投影后屏幕 Y 朝下，左手相机保留正有符号面积，右手相机保留负有符号面积，零面积始终跳过。PMM 入口使用左手相机，右手相机仅在光栅层测试。适合本例透视镜头，不保证其他画幅、透明排序、描边、阴影或效果器与实际成片一致。遇到已启用的物理模拟、可见附件、背景图片或视频，以及越过深度裁剪面的网格时拒绝对照。调优规则仅针对指定趋势段的平面旋转，不自动判断表演意图。

每个 PMM 播放实例的脸、头发和眉睫使用 Yukiori 发布的同一角色组。多个实例即使使用相同模型或共享灯光接收器也分别分组。组标识只在本次播放内有效。保存重开后，按对象类型和 PMM 存储编号重新核对材质归属，灯光接收选择仍由原场景决定。

用两个新目录复验 CPU 预览。第一条复用上述 portraits-result，检查角色分组、共享接收器和两个相机手性下的深度、单双面、透明孔和半透明混合。第二条在自制双人 PMM 中交换正反面材质顺序和机位，解码 PNG 核对两位角色的可见区域，并比较同一补丁在两种审片入口的图像。

~~~powershell
$env:YDL_RENDERER = 'cpu'
./Pmm/Checks/run.ps1 -PmmDll $dll -Output cull-matrix -Portraits portraits-result
python -B sample/cull.py $dll cull-result
~~~
