# 插入保持键，让笑容从第 113 帧开始

[查询原始键、邻键和同帧眼位](READBACK.md) 说明 `keys` 与 `observe` 的 `eyeLandmarks` 选项。

原来的笑容从第 0 帧缓慢升到第 120 帧。若这是刻意的渐变，可以保留原轨。若想推迟笑容，直接在第 112 帧插入权重为零的键，保留第 120 帧的峰值。第 113 帧权重为 0.125。下面的自制双角色镜头还演示了插入手臂键、重采样非线性曲线和删除末键。

## 跑一遍

从仓库根按 [构建说明](README.md) 准备 Ydl.Pmm。使用全新输出目录。样例会生成 PMX、PMM、贴图、占位附件和静音 WAV，包含两名同名角色、交错编号、IK、外部亲、硬切和未知尾段。

~~~powershell
$p = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/keys.py $p keys-result
$d = 'keys-result'
$b = "$d/original.ydlp"
dotnet $p feedback summary $b
$review = dotnet $p splice-preview $b "$d/hold.json" | ConvertFrom-Json
$review.report.impacts | Format-List
~~~

检查 impacts 中的左右邻域、before、after 和 measure。接受后，用相同的工程、请求与令牌另存。下面还会在新插入的键上继续手调，并分两次撤销。

~~~powershell
$next = "$d/accepted.ydlp"
dotnet $p splice-apply $b "$d/hold.json" $review.token $next
dotnet $p export $next "$d/accepted.pmm"
dotnet $p inspect "$d/accepted.pmm" 932
$manual = dotnet $p preview $next "$d/manual.json" | ConvertFrom-Json
dotnet $p apply $next "$d/manual.json" $manual.token "$d/fine.ydlp"
dotnet $p undo "$d/fine.ydlp" $manual.token "$d/returned.ydlp"
dotnet $p undo "$d/returned.ydlp" $review.token "$d/original-copy.ydlp"
~~~

换工程时先按 [原生导入](README.md) 指定作用域。`scope.json` 除单角色 `"actor": 7` 外，也可使用 `"actors": [7, 19]` 授权多名角色（若同时给出 `actor` 与 `actors`，`actor` 须位于 `actors` 内；仅给 `actors` 时默认以首项作为主角色），并在 `tracks` 中按需包含 `mN/b*`、`mN/f*`、`mN/state` 与 `camera`。

请求根对象的 `revision`、`actor`、`modelSha256`（多角色时可改用或补充 `modelSha256ByActor`，形如 `{"7":"<SHA256>","19":"<SHA256>"}`）复制自当前 `feedback summary`；仅编辑 `camera` 时可省略角色绑定字段。`sampleBudget` 为整批允许评估的整数和半帧位置总数（默认 `100000`，样例为 `4000`）。`operations` 是非空数组，每条轨道限一项。以下示例可分别替换数组内容。

~~~json
[
  {"track":"m7/f0","action":"insert","frame":112,"value":0},
  {"track":"m7/b1","action":"insert","frame":100,"value":18}
]
~~~

- **insert**：在已有两键之间的空帧插入（支持骨骼、表情、`camera` 与 `mN/state`）。骨骼旧式 `value` 为带符号局部 Z 轴绝对角度（度），要求两侧均为该单轴且相对新键角差小于 180°；也可用完整载荷字段（见下）。表情 `value` 要求 `[0, 1]` 内可单精度精确回读的权重（亦可用 `weight`）。省略载荷时采样原局部曲线或前态。新骨骼/镜头键默认使用线性入段，原有右键入段控制字节不变，因此插入原姿态也可能改变帧间表现。骨骼的旧式 `insert`/`delete`/`resample`（以及 `solve` 的 `bakeSparse: true` 稀疏烘焙）仍拒绝直接编辑 IK 约束骨、**处于激活挂载态（`ModelIndex != -1`）**的外部亲主体骨（含整模 `-1` 槽激活挂载时的任意骨轨；未挂载的 MMD 9.32 默认外部亲槽不阻塞编辑），或跨 `physicsDisabled` 切换区间。
- **delete**：例如 `{"track":"m7/f0","action":"delete","frame":500}`。可删除内部键或末键，不能删除第 0 帧初始键；骨骼与表情仍不能删除仅剩的一枚附加键（`camera` 与 `mN/state` 可删至仅保留初始键，但 `camera` 禁止删除 `scope.cuts` 中已声明的硬切帧及其次帧）。末键删除后由前键保持到工程末帧，见报告的 `tailHold`。原来恰好等于模型最后事件的 `LastFrame` 随删尾更新，显式尾留白保留；缩短工程总时长、截断外部亲时段或原模型末帧早于自身键时拒绝。
- **resample**：仅支持骨骼与表情轨，例如以下对象。`frame` 和 `end` 必须已有键，均保留。沿原稿每 `step` 帧采样一次，移除区间内不在网格上的键，末段可短于步长。落在网格上的旧键保留原值和入段曲线。若无需增删记录就拒绝。`limit` 的三项必须为非负有限数。

~~~json
[
  {"track":"m7/b1","action":"resample","frame":80,"end":120,"step":4,
   "limit":{"degrees":10,"position":1,"weight":0}}
]
~~~

- **append**：向轨道当前末键之后（严格满足 `frame > lastKey.Frame`，包括**仅含第 0 帧初始键的轨道**）追加一个或多个键，允许工程总时长与对应模型的 `LastFrame` 随新末键向后增长，并允许在显式 `append` 中直接编排 **IK 约束骨**、**外部亲主体骨**及 `physicsDisabled` 切换。支持单帧顶层写法，或在操作对象上改用 `keys` 数组（严格递增帧号，与顶层 `frame`/载荷字段互斥）一次写入多帧。
- **upsert**：按指定帧执行“存在则更新、缺失则插入”，同样支持仅含第 0 帧的轨道、IK/外部亲骨、`physicsDisabled`、允许增长工程末帧，以及可选的多帧 `keys` 批量数组（严格递增帧号，不可与顶层 `frame`/载荷混用）。更新已有键时仅覆盖显式给出的字段，未给出字段保持原值；新增键未给出字段由原局部曲线或前态继承，骨骼/镜头默认线性入段。若最终键集与原稿完全一致则拒绝。
- **完整载荷字段**（适用于 `insert`、`append`、`upsert` 及单帧 `keys[]` 项）：
  - **骨骼（`mN/bK`）**：位移支持 `position: [x, y, z]` 或分轴 `x`、`y`、`z`（二者互斥）；旋转支持 `value`（局部 Z 轴度）、`rotationDeg: [rx, ry, rz]`（度，按 Yaw-Pitch-Roll 复合）或 `rotationQuat: [x, y, z, w]`（有限非零四元数，自动归一化），三者互斥；入段曲线 `curves` 可传 16 整数数组（`0..127`）或分通道对象 `{"x":..,"y":..,"z":..,"rotation":..}`（每通道 4 个 `0..127` 整数）；另支持布尔值 `physicsDisabled`。
  - **表情（`mN/fK`）**：`weight`（有限 `[0, 1]`）或 `value`（二者互斥）。
  - **镜头（`camera`）**：`lookAt: [x, y, z]`、`angleDeg: [rx, ry, rz]` 或 `angleRad: [rx, ry, rz]`（互斥）、`distance`、`fov`（`1..179` 整数）、`perspective`（布尔）与 `curves`（24 整数数组或含 `x`/`y`/`z`/`rotation`/`distance`/`fov` 的对象）。
  - **镜头原子硬切（`track: "camera", action: "cut"`）**：在相邻两帧 `(frame, frame + 1)` 原子写入切镜对（每处硬切均要求 `frame >= scope.Start` 且 `frame + 1 < scope.End`）：
    - **单次硬切**：在操作对象上指定 `frame`、`from`（可选，指定前帧 `frame` 姿态；省略时前帧已有键则保留，无键则采样当前曲线）与 `to`（可选，指定后帧 `frame + 1` 姿态；省略时改用操作顶层镜头字段，二者互斥）。
    - **批量硬切（`cuts`）**：可在 `action: "cut"` 上改用非空数组 `cuts: [{ frame, from?, to?, lookAt?, angleDeg?, angleRad?, distance?, fov?, perspective?, curves? }, ...]` 在单步内原子写入多处硬切。`cuts` 与单次硬切的 `frame`、`from`、`to`、`keys` 及顶层镜头字段**互斥**（`conflicting camera cut fields`）；每项内 `to` 与顶层镜头字段仍互斥；数组不可为空（`invalid camera cuts`），帧号须互不重复（`duplicate camera cut frame`）且任意两处硬切至少相隔 `2` 帧（`adjacent camera cuts`），按帧号升序依次落盘（后续硬切省略字段时采样前序硬切更新后的镜头曲线）。多段不相邻影响区按合并后的各段累计扣除 `sampleBudget`（每段 `2 × (right − left) + 1`），`impacts[].measure` 汇总整体 `peak`、`limit`、分段 `intervals`、`tailHold` 与总 `samples`。
    - **自动同步 `scope.cuts`（`declareCut`，默认 `true`）**：省略 `declareCut` 或设为 `true` 时，本次写入的硬切帧号自动并入 `scope.cuts`，并与既有 `scope.cuts` 合并校验任意两处硬切非相邻（`>= 2` 帧，否则报 `adjacent camera cuts`）及 `Plan.Validate`。声明硬切时报告顶层附带 `cutsAdded`（本次新增的升序硬切帧数组）与 `scopeCuts`（更新后的完整升序 `scope.cuts`）；若显式传 `"declareCut": false`（或非硬切操作），则不修改 `scope.cuts` 且两字段省略。更新后的 `scope.cuts` 在历史重放时自动生效，立即反映在 `feedback summary`、`camera` 与 `observe` 中，并在 `undo` 该 `splice` 步骤时与镜头关键帧一并原子回退。
  - **模型状态（`mN/state`）**：支持 `insert`、`delete`、`append`、`upsert`（不支持 `resample` / `cut` / `envelope`），按阶跃常量求值。载荷支持 `visible`（布尔）、`ik`（对象 `{"<骨名|骨索引|slot:编号>": true|false}`）与 `outsideParents`（对象 `{"<主体骨名|骨索引|slot:编号|-1|model>": {"model": m, "bone": b} | null}`，其中 `"-1"` 与 `"model"`（不区分大小写）解析为整模外部亲 `-1` 槽；目标 `null` 或 `{"model":-1,"bone":-1}` 为解除，`{"model":-2,"bone":-1}` 为地面）。
  - **声明式表情包络（`action: "envelope"`，仅限唯一绑定表情轨 `mN/fK`）**：一次性按防慢渗零锚点与起峰收尾节奏写入整段表情关键帧，彻底避免长段线性缓慢漂移。支持单包络内联写法与多包络批量数组 `envelopes: [...]`（二者互斥；按时间严格递增且不重叠，要求 `prev.release < nextHoldFrame`）：
    - **4 点包络**（省略 `settle`/`settleWeight`）：`holdUntil?`（防慢渗前保基线帧，`holdUntil <= onset`）→ `onset`（起势基线帧）→ `peak`（峰值帧，`weight`）→ `release`（收尾基线帧）；`releaseTo`（可选，默认 `0.0`）设定 `holdUntil`/`onset`/`release` 的基线权重；
    - **5 点包络 / 平台保持**：提供 `settle`（`peak < settle < release`）与可选 `settleWeight`（省略 `settleWeight` 时自动按 `weight` 平台保持至 `settle` 帧）；单独传 `settleWeight` 而无 `settle`、非单调帧序、越过手工锁边界或用于骨骼/镜头/歧义表情轨一律拒绝；未知字段按零泄露 `unexpected property (allowed: ...)` 诊断。
    - 需要把 `splice`（如 `envelope` + `cut`）、`solve` 与 `retime` 合并为单步原子事务并同步运行 `observe`/`camera`/`blend` 诊断时，可使用 `pipeline-preview` / `pipeline-apply`（见 [PMM 入口](README.md) 与 [结构化命令结果](../CLI_REPORT.md)）。

~~~json
[
  {
    "track": "m7/b1",
    "action": "upsert",
    "keys": [
      {"frame": 10, "position": [0, 1.5, 0], "rotationDeg": [0, 0, 15], "curves": {"rotation": [20, 20, 107, 107]}, "physicsDisabled": false},
      {"frame": 30, "rotationQuat": [0, 0, 0.258819, 0.965926]}
    ]
  },
  {
    "track": "m7/state",
    "action": "upsert",
    "frame": 20,
    "visible": true,
    "ik": {"slot:0": false},
    "outsideParents": {"slot:0": null}
  },
  {
    "track": "camera",
    "action": "cut",
    "frame": 40,
    "from": {"distance": -32, "fov": 30},
    "to": {"lookAt": [0, 12, 0], "angleDeg": [5, 180, 0], "distance": -18, "fov": 35, "perspective": true}
  }
]
~~~

### 普通 `preview` / `apply` 边界键 opt-in（`allowBoundary`）

普通补丁（`preview` / `apply`）默认严格只允许编辑**已有内部键**（`0 < index < keys.Length - 1`），拒绝第 0 帧初始键与末键（以及仅含单键的轨道）。若确需原地修改首键、末键或单键轨上的骨骼、表情或镜头载荷，可在单条编辑对象中显式加入 `"allowBoundary": true`：

- 省略或为 `false` 时完全保持原有严格内部键约束；
- 设为 `true` 时，仍要求目标帧已存在键，且 `move` 仍禁止移动第 0 帧初始键；对骨骼或表情末键执行 `move` 时，目标帧不得超过该模型的 `model.LastFrame`（以保持 `model.LastFrame >= maxKeyFrame` 不变量，需延长时请改用 `splice` 的 `append`/`upsert`）；
- 选区窗口 `[start, end)` 与人工锁校验照常生效：对仅含第 0 帧的单键轨或轨道末键修改非曲线通道会触发 `tailHold`，要求工程末帧 `projectLast < scope.End`（`impact` 延展至 `projectLast`），且同轨上任意满足 `lock.end > start` 的人工锁（包括位于 `projectLast` 处或其后的锁）均会阻止修改；`mN/state` 轨不支持普通 `preview`/`apply`，请使用 `splice`。

自制件 grid-report.json 中，这段手臂的局部角度峰值偏差约 1.5052°，平移偏差约 0.03787 个 PMX 单位。将角度限额改为 1 会拒绝整个提案。旋转按最短四元数角差，位置按欧氏距离，权重按绝对差。measure.peak 取影响区内每帧和每半帧最大值。每轨计 2 × (right − left) + 1 个位置。插入、删除属于主动修改，只报告偏差。重采样同时执行三个限额。离散局部证据不保证连续时间上界、世界 IK 解算、物理、接触和最终画面。

## 作用域和保留规则

- 作用域为 30 fps 半开窗。插键从原左邻到右邻，删键从新左邻到新右邻或工程末，重采样从首锚到末锚，`append`/`upsert`/`cut` 按受影响左邻到右邻（无右邻时至 `max(工程末, 新末键)`；阶跃型 `mN/state` 轨以 `minF` 为左边界）。左邻不能早于授权起点。保留的右锚可恰在授权终点，尾段操作（删末键、`append`、无后继的 `upsert`/`cut`）的新末帧或工程末帧必须在窗内。人工锁覆盖同轨任意受影响区段或两侧链端点即拒绝。`outside` 给出可用边界和窗外邻接半帧的原稿与候选，其他区段保留原键值和入段曲线。多角色同时编辑时报告另附 `actorEnds` 按角色编号列出各自的 `oldModelEnd` 与 `newModelEnd`。
- 只支持可精确回读的 PMM 0002。按需重建被编辑角色或场景的骨骼、表情、模型状态（`mN/state`）或镜头（`camera`）分区，直接使用原生控制字节和局部引擎曲线求值，没有 VMD 中转。初始键保持原帧与 `PreviousIndex` 原字节，仅在显式 `upsert` 改写第 0 帧时更新其有效载荷，并在必要时更新 `NextIndex`。初始前链可以指向自身或同表已有记录，不参与向前遍历。若删除或重采样会让初始前链悬空，整批拒绝。所有正向链和附加键的反向链必须一致。存活记录保持 `ObjectIndex` 和物理相对顺序，删除后压紧，新增按请求顺序从该分区原最大编号加一追加。`partitions[].mapping` 的 `from` 和 `to` 是含初始键的物理序号，`null` 表示该侧没有记录。不同分区可使用相同编号。删过的编号在后续版本可能再次使用，请用 `revision`、角色和轨道配合编号追踪，不能跨版本仅凭偏移或编号认定同一键。
- 整批重读编号、数量、前后链、帧序、末帧和保留键有效载荷，按移位后的分区比对其他字节。未被编辑的分区以及附件、灯光、重力、自阴影和未知尾段原样保留不重排。未知尾段只承诺字节保留，不解释私有扩展。拒绝带未映射选择记录的尾表、损坏或含糊的链，以及在 `insert`/`delete`/`resample` 中直接编辑激活挂载态外部亲主体骨、IK 约束骨或跨骨骼物理开关的操作。
- 所有项通过才可用预览令牌写新文件。步骤以 splice 请求与输出 PMM 摘要写入 YDL-PMM/1 历史，每次打开核对前序版本和重放结果。旧式编辑仍可读取，含新步骤的文件需使用支持 splice 的版本。继续保管原始模板和全部依赖。
