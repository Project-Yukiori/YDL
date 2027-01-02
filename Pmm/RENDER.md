# 场景创建与 Modern V2 离线渲染

`Ydl.Pmm` 集成 Yukiori Modern V2 渲染管线、内置风格插件、纯托管 `BepuMmd` 物理运行时与离线视频编码链路，提供五条面向脚本与智能体的原生命令：

- **`init-pmm`**：从 JSON 配方原子生成可逐字节往返的原生 **PMM 0002** 工程，并可选同步输出 `--emit-pmx-map` 外部模型绑定清单；
- **`render-frames`**：从 `.pma`、`.ydlp` 或原生 `.pmm` 渲染静帧 PNG 与可选接触表（`contact_sheet.png`），支持硬件 D3D12 Modern V2 + `BepuMmd` 物理模拟或显式 CPU 运动学回退，并在输出中附带被动 `videoExportPrompt` 询问提示；
- **`video-presets`**：返回去路径的 4 档视频质量预设目录（`draft`/`standard`/`high`/`master`）与面向用户的交互式询问提示对象（`userPrompt`），支持无参静态查询或针对 `.pma`/`.ydlp`/`.pmm` 的场景帧长感知查询；
- **`render-video`**：在硬件 D3D12 Modern V2 上以单遍管线连续模拟物理、渲染帧、通过显式指定的 `ffmpeg` / `ffprobe` 编码与解码验片，支持 `qualityPreset`（4 档预设 + 显式字段覆盖）、交互式握手（`qualityPreset: "ask"` 或 `promptOnly: true`）与单遍多帧接触表；
- **`render-morph-sheet`**：从独立 `.pmx`、`.ydlp` 或原生 `.pmm` 在单次渲染会话中以强制关闭物理（`physicsMode: "off"`）与自动正面肖像构图输出全 4 面板头部相关表情图谱（`sheet-01.png`、`sheet-02.png`…）及 `morph-sheet.json`（详见[表情安全分析与目录图谱](MORPH_SAFETY.md)）。

五条命令均支持顶层 `--report-v1` 结构化报告（见[结构化命令结果](../CLI_REPORT.md)），并严格遵守原子发布、不覆盖既有目标、拒绝重解析点与零路径/零金丝雀泄露约束。

---

## 环境变量与后端控制

所有外部可执行文件与渲染后端均由显式环境变量或请求字段控制，**绝不隐式扫描系统 `PATH`**，也不持久化任何本机路径。

| 环境变量 | 取值 / 说明 |
| --- | --- |
| `YDL_RENDERER` | 控制 `render-frames`、`render-video` 与 `render-morph-sheet` 的渲染后端（失败封闭，绝不静默降级）：<br>• `auto`（默认）与 `modern-v2`：三者均严格要求硬件 D3D12 Modern V2；遇到无硬件 GPU、WARP 适配器、缺失 DXC 或管线回退时直接返回非零退出码且不发布产物，**不会静默回退至 CPU**。<br>• `cpu`：显式选择 CPU 运动学光栅，不初始化显卡。支持 `render-frames`（必须同时设置 `physicsMode: "off"`，`physicsMode: "bepu"` 会被明确拒绝）以及 `render-morph-sheet`（内部强制 `physicsMode: "off"`）；`render-video` 在 `cpu` 模式下拒绝真正编码导出，但允许无副作用的交互式询问握手（`qualityPreset: "ask"` 或 `promptOnly: true`）。 |
| `YDL_FFMPEG` | `render-video` 正常编码时使用的 `ffmpeg` 可执行文件绝对路径（当请求 JSON 省略 `ffmpegPath` 时回退读取此变量）。未设置且未在请求中提供时直接拒绝（`qualityPreset: "ask"` / `promptOnly: true` 握手模式不要求此变量）。 |
| `YDL_FFPROBE` | `render-video` 正常编码时使用的 `ffprobe` 可执行文件绝对路径（当请求 JSON 省略 `ffprobePath` 时回退读取此变量），用于成片解码校验。未设置且未在请求中提供时直接拒绝（`qualityPreset: "ask"` / `promptOnly: true` 握手模式不要求此变量）。 |

---

## 内置渲染风格、物理模式与室内自动补光

### 1. 内置渲染风格（`style` / `modelStyles`）

`Ydl.Pmm` 直接内置 Yukiori 的四套渲染风格插件与着色器，既可作为场景全局默认（`style`），也可按 PMM 角色编号单独覆盖（`modelStyles`）。带有 PMM 控制数据的 `.pma` 沿用原始角色编号，绘制顺序不影响编号。没有此数据时使用从零开始的场景对象序号。

| 风格 ID | 说明 |
| --- | --- |
| `mmd` | 默认标准 MMD Modern V2 渲染风格 |
| `star-rail` | 崩坏：星穹铁道风格着色预设（`Mda.StylePlugin.StarRail`） |
| `wuthering-waves` | 鸣潮风格着色预设（`Mda.StylePlugin.WutheringWaves`） |
| `endfield` | 终末地风格着色预设（`Mda.StylePlugin.Endfield`） |

### 2. 物理模式（`physicsMode` 与 `preRollFrames`）

- **`"bepu"`**（默认）：启用纯托管 .NET `BepuPhysics 2.4.0` 的 **`BepuMmd`** 刚体模拟运行时，不需要任何原生 C++ 动态库。`render-frames` 与 `render-video` 在输出中汇报 `"physicsBackend": "BepuMmd"`。仅支持硬件 D3D12 路径；在 `YDL_RENDERER=cpu` 下会被明确拒绝。
- **`"off"`**：纯运动学求值，不启动刚体物理，输出中汇报 `"physicsBackend": "off"`。
- **`preRollFrames`**（整数，默认 `0`，范围 `0..300`）：按源时间轴每秒 30 帧预跑，视频从首个输出帧回推，单帧渲染从各目标帧分别回推。早于第 0 帧的部分保持第 0 帧姿态，每帧额外进行 4 个物理步，不移动镜头或输出时间戳。视频的 `simulationTicks` 包括这些步数；当 `physicsMode == "off"` 且 `preRollFrames > 0` 时直接拒绝。

### 3. 室内面光源自动合成（`--indoor-lights` / `indoorLights`）

在 `export-pma` 中传入 `--indoor-lights`，或在 `render-frames` / `render-video` 请求 JSON 中设置 `"indoorLights": true` 时：

1. 扫描场景中所有分类为室内环境（`Role == Environment` 且 `EnvironmentIndoor == true`，包括自动分类或 `roles` 覆盖）的模型，计算室内世界包围盒，并收集角色（优先 `Character`）的世界焦点位置；
2. 若当前场景尚无任何原生灯光，围绕角色焦点（无角色时取室内中心 `50% × 50%` 区域）对室内网格执行 `5×5` 垂直射线投射，求得实际地坪与**最低内天花板高度**（忽略上方外屋顶/尖顶壳层），随后在内天花板严格下方按房间长宽比与焦点分布自动合成 **`1..4` 盏暖色 `SceneLightKind.Area` 区域光**（垂直照向地面，仅将离角色焦点最近的主光开启阴影投射，无焦点时取中间灯）；
3. 若场景环境光强度 `environmentStrength < 0.20`，保守抬升至 `0.22`，避免封闭室内画面全黑或过曝；
4. 若场景中无室内模型或已存在手工灯光，则不做修改，返回 `"indoorLightsAdded": 0`。

### 4. Modern V2 渲染管线对齐与安全校验

硬件 D3D12 路径下的 `render-frames`、`render-video` 与 `render-morph-sheet` 与 Yukiori Modern V2 渲染器保持完整对齐：

- **风格插件与骨骼索引映射**：初始化 `D3D12ViewRenderer` 时始终启用 `enableStylizedPolish: true`，注册内置风格目录并传入逐模型 `boneIndicesByObject`（将各角色对象 `Guid` 映射到精确骨名索引表），使 `star-rail`、`wuthering-waves`、`endfield` 等风格插件正确定位头部、面部与角色骨骼；
- **Modern V2 质量配置与 GI Toon 调色板保护**：质量配置固定使用 `RenderPipelineMode.ModernV2` 与 `ViewModernV2Options.Default`。当场景中存在启用 `RayGiToonResponse.PreservePaletteBands` 的有效材质且 GI 为启用的 `Additive` 混合时，自动将 GI 切换为 `RayGiComposition.ToonPalette`（且 `PreviewAcceleration = false`），避免破坏卡通色阶调色板；
- **损坏 PMX `.pma` 包拒绝**：加载 `.pma` 工程包时，若内置 PMX 模型损坏或截断（`PmxFormatException` / `EndOfStreamException`），显式按业务校验拒绝（`invalid scene asset or texture`；`--report-v1` 下于 `stage: "open"` 返回 `code: "rejected"`），不输出内部路径，不发布半成品。

### 5. TGA 贴图内置解码

内置贴图解码器直接解析无压缩与 RLE 压缩的 24/32 位、灰度及调色板 TGA 文件，并对常见的 **32 位 `descriptor=0` 全零 Alpha 贴图**自动触发保护（整张贴图存在非零 RGB 但所有像素 Alpha 均为 0 时按不透明 Alpha = 255 还原），无需外部转码工具。

---

## 一、从 JSON 配方创建原生 PMM（`init-pmm`）

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'

# 基础生成
dotnet $dll init-pmm scene/recipe.json scene/new_scene.pmm

# 同时生成可供 --pmx-map 使用的外部模型绑定清单
dotnet $dll init-pmm scene/recipe.json scene/new_scene.pmm --emit-pmx-map scene/pmx-map.json

# 启用 --report-v1 结构化报告
dotnet $dll --report-v1 init-pmm scene/recipe.json scene/new_scene.pmm --emit-pmx-map scene/pmx-map.json
```

> `init-pmm` **不接受**前置 `--pmx` / `--pmx-map` 选项；需要外部模型库绑定时请使用 `--emit-pmx-map <new.json>` 在创建时生成清单，再传给后续命令。

### 配方 JSON 结构（严格 camelCase，禁止未知字段，体积上限 4 MiB）

```json
{
  "codepage": 936,
  "width": 1280,
  "height": 720,
  "endFrame": 60,
  "physicsMode": 0,
  "fps": 30,
  "actors": [
    {
      "path": "models/hero.pmx",
      "name": "Hero",
      "englishName": "Hero",
      "position": [0.0, 0.0, 0.0],
      "rotationDeg": [0.0, 15.0, 0.0],
      "visible": true,
      "ikEnabled": true,
      "initialMorphs": { "あ": 0.4, "笑い": 0.25 },
      "edgeWidth": 1.0,
      "selfShadow": true
    },
    {
      "path": "models/room.pmx",
      "position": [0.0, 0.0, 0.0]
    }
  ],
  "camera": {
    "lookAt": [0.0, 10.0, 0.0],
    "angleDeg": [0.0, 0.0, 0.0],
    "distance": -45.0,
    "fov": 30,
    "perspective": true
  },
  "light": {
    "color": [0.602, 0.602, 0.602],
    "direction": [-0.5, -1.0, 0.5]
  },
  "gravity": {
    "acceleration": 9.8,
    "direction": [0.0, -1.0, 0.0],
    "noise": 0,
    "noiseEnabled": false
  },
  "selfShadow": {
    "enabled": true,
    "mode": 1,
    "distance": 0.0113
  }
}
```

关键字段与约束：

- `codepage`：默认 `936`，仅允许 `932` 或 `936`。写入骨骼名、表情名与模型名时优先按主代码页严格编码，无法编码的字符（例如 CP936 工程里的日文半角片假名，或 CP932 工程里的简体中文）自动回退到另一代码页并保留原始字节，确保后续 `bindings` / `inspect` / `import` 100% 唯一绑定。
- `width` / `height`：默认 `1280` × `720`，各允许 `64..4096`。
- `endFrame`：默认 `0`，允许 `0..1000000`；大于 `0` 时启用终帧设置，且当未提供额外 `camera.keys` 时在镜头轨道末帧自动补齐保持键。
- `seedEndFrameKeys`：布尔，默认 `false`。设为 `true` 且 `endFrame > 0` 时，自动为每个角色的全部骨骼轨、表情轨、模型状态轨（末键 `< endFrame` 时）以及镜头轨（即使已提供 `camera.keys` 且末帧 `< endFrame`）在 `endFrame` 处补齐保持键。
- `physicsMode`：默认 `0`，允许 `0..3`（对应 PMM 物理开关模式）。
- `fps`：默认 `30`，有限实数 `(0, 240]`。
- `actors`：必填数组（`1..255` 个角色），每项包含：
  - `path`：必填，以 `.pmx` 结尾（相对路径按配方文件所在目录解析；若位于输出 `.pmm` 目录内则以相对路径写入 PMM，否则按完整路径写入并可配合 `--emit-pmx-map` 使用）。写入 PMM 的模型路径必须能按所选代码页原样读回（包括同时生成绑定清单时），否则创建前会拒绝，请换用适合的代码页或重命名文件。
  - `position`：`[x, y, z]`，默认 `[0, 0, 0]`；写入名为 `"全ての親"` 的骨骼（不存在时回退至 `0` 号骨骼）。
  - `rotationDeg`（`[rx, ry, rz]` 度数）与 `rotationQuat`（`[x, y, z, w]` 非零四元数）**互斥**，不可同时提供。
  - `initialMorphs`：`{ "<morphName>": weight }` 字典；要求权重有限且表情名在 PMX 中唯一存在（未知或重名即拒绝）。
  - `initialBonePoses`：可选，用于覆盖第 0 帧任意骨骼的初始位姿，支持**对象写法** `{"<骨名或0基索引>": {"position": [x,y,z], "rotationDeg": [rx,ry,rz] | "rotationQuat": [x,y,z,w]}}` 或**数组写法** `[{"bone": "<骨名>" | <索引>, "position": ..., "rotationDeg": ... | "rotationQuat": ...}]`（重复目标骨或混用 `rotationDeg`/`rotationQuat` 即拒绝）。
  - `boneKeys`：可选数组，每项 `{ "bone": "<骨名>" | <索引>, "frame": 1..1000000, "position"?: [x,y,z], "rotationDeg"?: [rx,ry,rz], "rotationQuat"?: [x,y,z,w], "curves"?: int[16] | {"x"?, "y"?, "z"?, "rotation"?} }`；省略位移/旋转按 MMD 默认值 `[0,0,0]` / 单位四元数，省略曲线按线性 `[20,20,107,107]`（通道值 `0..127`），同一 `(bone, frame)` 不可重复。
  - `morphKeys`：可选数组，每项 `{ "morph": "<表情名>" | <索引>, "frame": 1..1000000, "weight": 0..1 }`；同一 `(morph, frame)` 不可重复。
  - `stateKeys`：可选数组，每项 `{ "frame": 1..1000000, "visible"?: bool, "ik"?: {"<IK骨名或索引>": bool}, "outsideParents"?: {"<slot:N | -1 | model | 主体骨名或索引>": {"model": int, "bone": int} | null} }`；帧号不可重复，省略字段继承前一状态键（起点为第 0 帧初始态）。`outsideParents` 的主体键支持 `"slot:N"`（`0 <= N < outsideParentCount`）、`"-1"` / `"model"`（不区分大小写，解析为整模 `-1` 槽）、骨骼 0 基索引或唯一骨名；目标支持 `null` 或 `{"model": -1, "bone": -1}`（解除挂载）、`{"model": -2, "bone": -1}`（地面）以及 `{"model": 0..actorCount-1, "bone": 0..targetBoneCount-1}`（挂接到指定角色骨骼）。模型 `LastFrame` 自动取 `max(endFrame, maxActorKeyFrame)`。
  - `outsideParentSubjects`：可选数组，用于显式覆盖角色的 `OutsideParentSubjectBoneIndices` 外部亲主体槽列表。省略时自动按 **MMD 9.32 默认规则**构建：槽 `0` 固定为 `-1`（整模外部亲），随后按 PMX 骨骼升序收录全部同时具备 `AllowTranslate | Visible | AllowControl`（`0x001C`）、不含 `FixedAxis`（`0x0400`）且非任一 IK 链节的骨骼，并与携带 `DeformOuterParent`（`0x2000`）标志的骨骼取并集。显式传入时每项可为整数骨骼索引（`-1..boneCount-1`）、`"-1"` / `"model"`（不区分大小写）、唯一骨名或规范十进制索引字符串；允许空数组 `[]`（0 个槽）；重复项、越界索引、未知或重名骨骼均拒绝。
  - `visible`（默认 `true`）、`ikEnabled`（默认 `true`）、`edgeWidth`（默认 `1.0`，`>= 0`）、`selfShadow`（默认 `true`）。
- `camera`：`angleDeg` 与 `angleRad` **互斥**；`fov` 为 `1..120`；另支持可选 `keys` 数组，每项 `{ "frame": 0..1000000, "lookAt"?: [x,y,z], "angleDeg"?: [rx,ry,rz], "angleRad"?: [rx,ry,rz], "distance"?: number, "fov"?: (0,180), "perspective"?: bool, "curves"?: int[24] | {"x"?, "y"?, "z"?, "rotation"?, "distance"?, "fov"?} }`（帧号不可重复；含 `frame: 0` 时覆盖初始镜头键；后续帧省略字段承接前一镜头键；所有镜头键均校验 `ViewProjection(1, 1)` 合法性）。
- **往返与原子发布**：写出前在内存执行 `PmmWriter` → `PmmReader` → `PmmWriter` 逐字节往返校验与全轨道链表完整性检查，随后通过同目录临时文件原子发布，绝不覆盖已存在的 `.pmm` 或 `.json` 清单；任一步骤失败均自动清理暂存文件。

### 输出 JSON 结构

```json
{
  "codepage": 936,
  "width": 1280,
  "height": 720,
  "endFrame": 60,
  "fps": 30,
  "physicsMode": 0,
  "actorCount": 2,
  "cameraKeyCount": 1,
  "sha256": "<64-HEX>",
  "sizeBytes": 4096,
  "pmxMapEmitted": true,
  "actors": [
    {
      "index": 0,
      "record": "<64-HEX>",
      "boneCount": 6,
      "morphCount": 3,
      "ikCount": 1,
      "outsideParentCount": 2,
      "placementBone": "全ての親",
      "boneKeyCount": 0,
      "morphKeyCount": 0,
      "stateKeyCount": 0
    }
  ]
}
```

其中 `outsideParentCount` 报告该角色写入的外部亲主体槽总数（`OutsideParentSubjectBoneIndices.Count`），`cameraKeyCount` 与各角色的 `boneKeyCount`、`morphKeyCount`、`stateKeyCount` 分别报告不含第 0 帧初始键的附加关键帧数量。

---

## 二、静帧与接触表渲染（`render-frames`）

支持三种输入形态：自包含 `.pma`、编辑工程 `.ydlp` 以及原生 `.pmm`（需附带代码页 `932` 或 `936`）。对 `.pmm` 与 `.ydlp` 支持前置 `--pmx` / `--pmx-map`；对自包含 `.pma` 传入外部 PMX 前缀将被拒绝。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'

# 1. 从 .pma 渲染
dotnet $dll render-frames scene/take.pma scene/render_req.json scene/frames-out

# 2. 从 .ydlp + 外部 PMX 清单渲染
dotnet $dll --pmx-map scene/pmx-map.json render-frames scene/take.ydlp scene/render_req.json scene/frames-out

# 3. 从原生 .pmm + 外部 PMX 清单渲染（带 --report-v1）
dotnet $dll --report-v1 --pmx-map scene/pmx-map.json render-frames scene/take.pmm 932 scene/render_req.json scene/frames-out
```

### 请求 JSON 字段（严格 camelCase，禁止未知字段）

| 字段 | 类型 | 默认值 | 约束与说明 |
| --- | --- | --- | --- |
| `frames` | `int[]` | 无 | `1..64` 个非负整数帧号（自动去重并升序排列），与 `startFrame`/`endFrame`/`count` **互斥** |
| `startFrame` / `endFrame` / `count` | `int` | 无 | 区间等距采样 `count` 帧（`1..64`），与 `frames` 互斥 |
| `width` / `height` | `int` | `1280` / `720` | 必须为 `64..3840` 范围内的**偶数** |
| `physicsMode` | `string` | `"bepu"` | `"bepu"`（托管 `BepuMmd`，需硬件 D3D12）或 `"off"`（运动学，允许 `YDL_RENDERER=cpu`） |
| `preRollFrames` | `int` | `0` | `0..300`；当 `physicsMode == "off"` 时必须为 `0` |
| `antialiasing` | `string` | `"smaa"` | `"smaa"`、`"msaa4x"`、`"taa"`、`"fxaa"` 或 `"off"` |
| `shadowResolution` | `int` | `2048` | `0`、`1024`、`2048` 或 `4096` |
| `style` | `string` | 工程默认 / `"mmd"` | `"mmd"`、`"star-rail"`、`"wuthering-waves"` 或 `"endfield"` |
| `modelStyles` | `object` | 无 | `{ "<actorIndex>": "<styleId>" }` 逐角色风格覆盖 |
| `roles` | `object` | 无 | `{ "<actorIndex>": "<roleSpec>" }` 逐角色分类覆盖（同 `export-pma --role`） |
| `modelHeaders` | `object` | 自动合成短头 | `{ "<actorIndex>": "<shortName>" }` 逐角色 VMD 20 字节头覆盖（适用于 `.pmm`/`.ydlp`）。省略或未覆盖某角色且原模型名超 20 字节/不可编码时，自动为内部临时 `.pma` 合成安全短 VMD 头名；若显式传入无效或超长值则拒绝并在错误中指明 `modelHeaders`（而非 `--model-header`） |
| `indoorLights` | `bool` | `false` | 为室内环境自动合成 `1..4` 盏天棚 `Area` 区域光 |
| `allowMissingDependencies` | `bool` | `false` | 允许缺失/越界贴图（含不存在的无扩展名残留名如 `"lambert2"`）留空（适用于 `.pmm`/`.ydlp`；由 `import ... --allow-missing-dependencies` 生成的 `.ydlp` 亦可直接配合渲染） |
| `contactSheet` | `bool` | `false` | 为所有渲染帧额外拼接输出 `contact_sheet.png` |

### 输出目录与 JSON 响应

输出目录必须为**尚不存在的新目录**（绝不覆盖既有目录，拒绝 `..` 与重解析点）；启用 `--pmx` / `--pmx-map` 时，输出目录须直接位于源 `.pmm` 或 `.ydlp` 所在的模板目录内。渲染产物命名为 `frame-00000000.png`（8 位零填充帧号）及可选的 `contact_sheet.png`。普通模式 stdout 与 `--report-v1` 的 `result` 返回相同的去路径对象：

```json
{
  "backend": "d3d12",
  "adapter": "Hardware GPU Name",
  "modernV2": true,
  "physicsBackend": "BepuMmd",
  "style": "star-rail",
  "width": 1280,
  "height": 720,
  "indoorLightsAdded": 1,
  "sceneDrawCalls": 42,
  "elapsedSeconds": 1.25,
  "frames": [
    { "frame": 0, "seconds": 0.0, "file": "frame-00000000.png", "sha256": "<64-HEX>", "sizeBytes": 12345 },
    { "frame": 30, "seconds": 1.0, "file": "frame-00000030.png", "sha256": "<64-HEX>", "sizeBytes": 12345 }
  ],
  "contactSheet": {
    "file": "contact_sheet.png",
    "width": 1280,
    "height": 720,
    "frameCount": 2,
    "sha256": "<64-HEX>",
    "sizeBytes": 23456
  },
  "videoExportPrompt": {
    "askUser": true,
    "actionRequired": "ask_user",
    "question": "...",
    "agentInstruction": "...",
    "recommendedPreset": "standard",
    "defaultSelection": "standard",
    "sceneDurationFrames": 60,
    "startFrame": 0,
    "endFrame": 60,
    "options": [ ... ]
  }
}
```

在 `YDL_RENDERER=cpu` + `physicsMode: "off"` 下，`backend` 为 `"cpu"`、`modernV2` 为 `false`、`physicsBackend` 为 `"off"`。响应中的 `videoExportPrompt` 为被动交互提示（含 `skip`、`draft`、`standard`、`high`、`master` 五个选项），用于引导智能体在用户审片后询问是否导出视频及所选质量档位（同样出现在 MCP `render_frames` 的 `render.videoExportPrompt` 中）。

---

## 三、离线视频渲染、质量预设与交互式询问（`video-presets` / `render-video`）

### 1. 视频质量预设目录与查询命令（`video-presets`）

`Ydl.Pmm` 内置 4 档可复现的视频导出质量预设（推荐档位为 `standard`）：

| 预设 (`qualityPreset`) | 分辨率 (`width × height`) | 帧率 (`fps`) | 编码器 (`encoder`) | 容器 | 质量 (`quality`) | 速度 (`speed`) | 抗锯齿 (`antialiasing`) | 阴影 (`shadowResolution`) | 推荐 (`recommended`) |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `draft` | `1280 × 720` | `30` | `h264` | `mp4` | `24` | `fast` | `fxaa` | `1024` | `false` |
| `standard` | `1920 × 1080` | `30` | `h264` | `mp4` | `18` | `balanced` | `smaa` | `2048` | `true`（默认推荐） |
| `high` | `1920 × 1080` | `60` | `h264` | `mp4` | `15` | `slow` | `smaa` | `4096` | `false` |
| `master` | `3840 × 2160` | `60` | `hevc` | `mp4` | `14` | `slow` | `smaa` | `4096` | `false` |

使用 `video-presets` 可直接获取去路径的预设目录与面向用户的 `userPrompt` 对象（支持 `--report-v1`，全部字段递归为 camelCase）：

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'

# 1. 无参静态预设目录（拒绝 --pmx / --pmx-map）
dotnet $dll video-presets

# 2. 场景感知查询（.pma 或 .ydlp；对 .pma 拒绝 --pmx / --pmx-map）
dotnet $dll video-presets scene/take.pma
dotnet $dll --pmx-map scene/pmx-map.json video-presets scene/take.ydlp

# 3. 原生 .pmm 场景感知查询（须提供代码页 932 或 936，支持 --report-v1）
dotnet $dll --report-v1 --pmx-map scene/pmx-map.json video-presets scene/take.pmm 932
```

输出结构包含：
- `actionRequired`: `"ask_user"`、`defaultPreset`: `"standard"`、`presetCount`: `4`；
- 场景感知形态额外提供 `sceneDurationFrames`、`startFrame`、`endFrame`；
- `presets`: 4 档完整预设明细数组；
- `userPrompt`: `{ askUser: true, actionRequired: "ask_user", question, agentInstruction, recommendedPreset: "standard", defaultSelection: "standard", [sceneDurationFrames, startFrame, endFrame], options: [skip, draft, standard, high, master] }`。

### 2. 预设覆盖优先级与交互式握手（`qualityPreset` / `promptOnly`）

- **覆盖优先级**：
  1. 请求 JSON 中显式传入的字段（`width`、`height`、`fps`、`encoder`、`quality`、`speed`、`antialiasing`、`shadowResolution`）优先级最高；
  2. 未显式传入的字段回落到 `qualityPreset`（`"draft"` / `"standard"` / `"high"` / `"master"`，大小写不敏感）的预设值；正常编码完成后，若存在任何显式覆盖字段，响应将附带可选数组 `presetOverrides`（列出被覆盖的 camelCase 字段名）；
  3. 省略 `qualityPreset` 时保持完全向后兼容的历史默认值（`1280×720`、`30 fps`、`h264`、`quality: 18`、`speed: "fast"`、`antialiasing: "smaa"`、`shadowResolution: 2048`），响应省略 `qualityPreset` 与 `presetOverrides`。
  4. 扩展名与参数校验均作用于**最终生效值**：例如 `master` 默认 `encoder: "hevc"`（要求 `.mp4`，传 `.avi` 会被拒绝），但显式覆盖 `"encoder": "raw"` 时即合法接受 `.avi`；任何显式覆盖仍须满足字段合法性约束（如 `width`/`height` 须为 `64..3840` 偶数）。
- **交互式询问握手（`qualityPreset: "ask"` 或 `promptOnly: true`）**：
  - 当请求设置 `qualityPreset: "ask"` 或 `promptOnly: true` 时，`render-video` 仅校验请求/场景帧窗并返回询问握手对象 `{ exported: false, actionRequired: "ask_user", requestedPreset, startFrame, endFrame, sceneDurationFrames, presets, userPrompt }`；
  - 此握手路径**无需硬件 GPU**（`YDL_RENDERER=cpu` 下可直接成功）、**无需 `YDL_FFMPEG`/`YDL_FFPROBE`**，读取 `.pma` 时只在内存中校验包和读取时间线，不解包到临时目录。模型和贴图的可渲染性在实际渲染时检查。握手**绝不写入或改动任何输出文件**（即使目标目录尚不存在或目标路径已存在）；
  - 矛盾组合 `qualityPreset: "ask"` 且显式 `promptOnly: false`，以及未知 `qualityPreset` 值，均直接拒绝。
- **被动 `videoExportPrompt` 挂钩范围**：
  - `render-frames`（CLI、CLI `--report-v1` 及 MCP `render_frames` 的 `render.videoExportPrompt`）、`pipeline-apply`（仅实际应用时返回，`pipeline-preview` 不返回）以及 `export-pma` 均在成功响应中附带 `videoExportPrompt`；
  - 原生 `export`（保持与 `inspect` 严格等价）及 MCP 的 `patch_apply`/`retime_apply`/`solve_apply` **不添加** `videoExportPrompt`。

### 3. 正式离线视频渲染与自动验片（`render-video`）

正常视频编码（非 `ask`/`promptOnly` 模式）始终要求硬件 **D3D12 Modern V2** 管线与显式指定的 `ffmpeg` / `ffprobe` 可执行文件；遇到 `YDL_RENDERER=cpu`、缺失 `ffmpeg`/`ffprobe`、目标文件已存在或编码器与扩展名不匹配时均直接拒绝且不发布任何文件。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'

# 通过环境变量显式提供工具绝对路径（不扫描 PATH）
$env:YDL_FFMPEG  = '<absolute-path-to-ffmpeg.exe>'
$env:YDL_FFPROBE = '<absolute-path-to-ffprobe.exe>'

# 1. 从 .pma 渲染 MP4
dotnet $dll render-video scene/take.pma scene/video_req.json scene/take.mp4

# 2. 从原生 .pmm + 外部 PMX 清单渲染 MP4（带 --report-v1）
dotnet $dll --report-v1 --pmx-map scene/pmx-map.json render-video scene/take.pmm 932 scene/video_req.json scene/take.mp4
```

### 请求 JSON 字段（严格 camelCase，禁止未知字段）

| 字段 | 类型 | 默认值 | 约束与说明 |
| --- | --- | --- | --- |
| `qualityPreset` | `string` | 无（使用历史默认） | `"draft"`、`"standard"`、`"high"`、`"master"` 或 `"ask"`（大小写不敏感）；`"ask"` 触发无副作用询问握手（不可与 `promptOnly: false` 同时使用） |
| `promptOnly` | `bool` | `false` | 设为 `true` 时执行无副作用询问握手（无需 GPU 与 FFmpeg，不写盘），返回 `exported: false` 及 `presets`/`userPrompt` |
| `startFrame` | `int` | `0` | 起始帧（`>= 0`） |
| `endFrame` | `int` | 工程末帧 | 结束帧（含），不得小于 `startFrame` |
| `fps` | `int` | 预设值 / `30` | 输出帧率（`1..120`），显式传入时覆盖 `qualityPreset` |
| `width` / `height` | `int` | 预设值 / `1280` / `720` | `64..3840` 范围内的**偶数**，显式传入时覆盖 `qualityPreset` |
| `ffmpegPath` / `ffprobePath` | `string` | 环境变量 `YDL_FFMPEG` / `YDL_FFPROBE` | 显式绝对路径，拒绝重解析点，绝不搜索 `PATH`（握手模式不要求） |
| `encoder` | `string` | 预设值 / `"h264"` | `"h264"`（须配 `.mp4`）、`"hevc"`（须配 `.mp4`）或 `"raw"`（须配 `.avi`），显式传入时覆盖 `qualityPreset` |
| `quality` | `int` | 预设值 / `18` | 质量参数（`0..51`），显式传入时覆盖 `qualityPreset` |
| `speed` | `string` | 预设值 / `"fast"` | `"fast"`、`"balanced"` 或 `"slow"`，显式传入时覆盖 `qualityPreset` |
| `threads` | `int` | 可用处理器数，上限 64 | 编码线程数（`1..64`） |
| `antialiasing` | `string` | 预设值 / `"smaa"` | `"smaa"`、`"msaa4x"`、`"taa"`、`"fxaa"` 或 `"off"`，显式传入时覆盖 `qualityPreset` |
| `shadowResolution` | `int` | 预设值 / `2048` | `0`、`1024`、`2048` 或 `4096`，显式传入时覆盖 `qualityPreset` |
| `physicsMode` | `string` | `"bepu"` | `"bepu"` 或 `"off"` |
| `preRollFrames` | `int` | `0` | `0..300`；`physicsMode == "off"` 时必须为 `0` |
| `style` / `modelStyles` / `roles` / `modelHeaders` / `indoorLights` / `allowMissingDependencies` | 同 `render-frames` | 同 `render-frames` | 风格、角色、自动短 VMD 头（省略 `modelHeaders` 时自动合成）、缺失贴图容忍与室内自动补光选项 |
| `contactSheetPath` | `string` | 无 | 可选的新 `.png` 输出路径（不覆盖既有文件），在同一次视频渲染中单遍抽取代表帧合成接触表 |
| `contactSheetFrames` | `int[]` | 无 | `1..64` 个显式抽帧编号，与 `contactSheetCount` 互斥 |
| `contactSheetCount` | `int` | `16`（启用 `contactSheetPath` 且未传 `contactSheetFrames` 时） | `1..64` 个均匀抽取帧数 |

### 输出 JSON 响应

启用 `--pmx` / `--pmx-map` 时，输出视频与可选的 `contactSheetPath` 均须直接位于源 `.pmm` 或 `.ydlp` 所在的模板目录内。普通模式 stdout 与 `--report-v1` 的 `result` 返回相同的去路径对象；正常编码响应在保留全部 19 项原有字段的基础上新增实际生效的 `quality`、`speed`、`antialiasing`、`shadowResolution`，并在使用预设时附带条件字段 `qualityPreset`（及存在覆盖时的 `presetOverrides`）：

```json
{
  "backend": "d3d12",
  "adapter": "Hardware GPU Name",
  "modernV2": true,
  "physicsBackend": "BepuMmd",
  "style": "star-rail",
  "encoder": "h264",
  "width": 640,
  "height": 360,
  "fps": 30,
  "quality": 24,
  "speed": "fast",
  "antialiasing": "fxaa",
  "shadowResolution": 1024,
  "qualityPreset": "draft",
  "presetOverrides": ["width", "height"],
  "startFrame": 0,
  "endFrame": 15,
  "completedFrames": 16,
  "simulationTicks": 64,
  "indoorLightsAdded": 1,
  "elapsedSeconds": 2.4,
  "sha256": "<64-HEX>",
  "sizeBytes": 65536,
  "validation": {
    "codec": "h264",
    "pixelFormat": "yuv420p",
    "width": 640,
    "height": 360,
    "frames": 16,
    "frameRate": "30/1",
    "durationSeconds": 0.533,
    "decoded": true
  },
  "contactSheet": {
    "width": 1280,
    "height": 720,
    "frameCount": 4,
    "sha256": "<64-HEX>",
    "sizeBytes": 24576
  }
}
```

---

## 四、表情目录图谱渲染（`render-morph-sheet`）

`render-morph-sheet` 在单次渲染会话中为指定角色生成全部头部相关面部表情的正面特写目录图谱与机器可读清单 `morph-sheet.json`（完整纯几何聚类、双模式 `Group`/`Flip` 展开与 `[!PUPIL]`/`[WIDEN]`/`[EYE]`/`[DECAL]` 风险检测机制见[表情安全分析与目录图谱](MORPH_SAFETY.md)）。

### 支持的输入形态与 `--pmx` / `--pmx-map` 规则

| 输入形态 | CLI 语法 | 外部 PMX 前缀规则 |
| --- | --- | --- |
| 独立 `.pmx` 模型 | `render-morph-sheet <model.pmx> <request.json> <new-out-dir>` | **拒绝**前置 `--pmx` / `--pmx-map`（直接读取该 `.pmx` 及其同目录内合法贴图） |
| 编辑工程 `.ydlp` | `[--pmx ... \| --pmx-map <map.json>] render-morph-sheet <project.ydlp> <request.json> <new-out-dir>` | 支持 `--pmx` / `--pmx-map`；启用外部绑定时，`<new-out-dir>` 须直接位于源 `.ydlp` 所在模板目录内 |
| 原生 `.pmm` + 编码页 | `[--pmx ... \| --pmx-map <map.json>] render-morph-sheet <input.pmm> <932\|936> <request.json> <new-out-dir>` | 支持 `--pmx` / `--pmx-map`；启用外部绑定时，`<new-out-dir>` 须直接位于源 `.pmm` 所在模板目录内 |

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'

# 1. 从独立 .pmx 渲染表情目录图谱
dotnet $dll render-morph-sheet models/hero.pmx scene/morph_sheet_req.json scene/morph-sheet-out

# 2. 从 .ydlp + 外部 PMX 清单渲染指定角色表情图谱
dotnet $dll --pmx-map scene/pmx-map.json render-morph-sheet scene/take.ydlp scene/morph_sheet_req.json scene/morph-sheet-out

# 3. 从原生 .pmm + 外部 PMX 清单渲染（带 --report-v1 隐私安全摘要）
dotnet $dll --report-v1 --pmx-map scene/pmx-map.json render-morph-sheet scene/take.pmm 932 scene/morph_sheet_req.json scene/morph-sheet-out

# 4. 在无 GPU 环境下显式使用 CPU 后端渲染（physicsMode 始终强制为 "off"）
$env:YDL_RENDERER = 'cpu'
dotnet $dll render-morph-sheet models/hero.pmx scene/morph_sheet_req.json scene/morph-sheet-cpu
```

### 后端与物理约束

- **单会话与 `YDL_RENDERER`**：默认（`auto`）与 `modern-v2` 严格使用单会话硬件 D3D12 Modern V2 渲染，失败即拒绝且不静默回退；显式设置 `YDL_RENDERER=cpu` 时使用 CPU 运动学光栅。
- **强制 `physicsMode: "off"`**：`render-morph-sheet` 内部始终关闭刚体物理，防止发丝与配饰在各表情格子间漂移，保证全部缩略图具有严格一致的静止基准姿态。
- **自动正面肖像构图与全 4 面板筛选**：自动依据角色头骨与头部顶点包围盒定位正面特写机位，扫描全部 4 个 PMX 面板（眉/眼/口/其他）并按纯几何头部相关性过滤（剔除与头部无关的体型或服装开关）。

### 请求 JSON 字段（严格 camelCase，禁止未知字段，体积上限 4 MiB）

| 字段 | 类型 | 默认值 | 约束与说明 |
| --- | --- | --- | --- |
| `actor` | `int` | 见右侧规则 | 范围 `0..255`：`.pmm` 输入**必填**；`.ydlp` 单角色选区可省略（多角色选区**必填**）；独立 `.pmx` 输入仅允许省略（`null`）或 `0` |
| `tileSize` | `int` | `256` | `64..512` 范围内的**偶数**像素边长（正方形正面肖像） |
| `maxCols` | `int` | `8` | 单页网格最大列数（`1..16`） |
| `maxTilesPerPage` | `int` | `64` | 单页最大格数（`1..128`）；总格数超过此上限时自动分页递增输出 `sheet-01.png`、`sheet-02.png`… |
| `includeOtherPanel` | `bool` | `true` | 是否纳入经头部相关性筛选的 PMX Panel 4（其他/その他）表情 |
| `morphIndices` | `int[]` | 无（自动全选） | 可选显式指定非空、不重复、非负的 0 基 PMX 表情索引子集，长度 **`1..512`**（不可越界） |
| `style` | `string` | `"mmd"` | 内置风格 `"mmd"`、`"star-rail"`、`"wuthering-waves"` 或 `"endfield"`（省略时默认 `"mmd"`） |
| `antialiasing` | `string` | `"smaa"` | `"smaa"`、`"msaa4x"`、`"taa"`、`"fxaa"` 或 `"off"` |
| `shadowResolution` | `int` | `1024` | `0`、`1024`、`2048` 或 `4096`（默认 `1024`） |
| `allowMissingDependencies` | `bool` | `false` | 允许缺失或越界贴图留空（适用于 `.pmx`、`.pmm` 与 `.ydlp`） |

### 分页命名与输出目录布局

输出目录 `<new-out-dir>` 必须为**尚不存在的新目录**（拒绝覆盖、父目录跳转与重解析点），所有文件先在暂存目录生成并通过校验后原子发布：

```text
<new-out-dir>/
├── sheet-01.png        # 第 1 页（最多 64 格，默认 tileSize=256、maxCols=8）
├── sheet-02.png        # 超过 64 格时自动分页递增：sheet-02.png、sheet-03.png ...
└── morph-sheet.json    # 机器可读表情图谱清单（页表、f<idx> 映射、聚类、头区与风险标记）
```

- **WPF DirectWrite Unicode 标签与风险角标**：每格标签通过 WPF DirectWrite 渲染完整 Unicode **CJK（日文/中文）+ 拉丁**字符，醒目高亮 **`f<idx>`**（表情序号），并在命中风险标记的格子右上角自动绘制胶囊角标：**`[!PUPIL]`**（`#C62828`，`PUPIL_SCALE_RISK`）、**`[WIDEN]`**（琥珀橙色，`EYE_WIDEN_RISK`）、**`[EYE]`**（`#00838F`，`EYE_OVERLAY_OR_SWAP`）与 **`[DECAL]`**（`#6D4C41`，`SPARSE_HEAD_OVERLAY`）。
- **普通 stdout 与 `--report-v1`**：`morph-sheet.json` 在输出目录中保存完整图谱元数据；在顶层启用 `--report-v1` 时，stdout 仅返回**隐私安全的摘要负载**（不含本地路径与原始表情名，详见[结构化命令结果](../CLI_REPORT.md)）。

---

## 五、原子发布、安全边界与导演 MCP 集成

- **绝不覆盖与原子暂存**：`init-pmm`、`render-frames`、`render-video` 与 `render-morph-sheet` 均在加载资产前校验目标不存在、父目录存在且全路径无重解析点；写出至临时路径/暂存目录并通过校验后再原子发布，任意错误自动清理临时产物且保证原输入文件逐字节不变。
- **零路径与金丝雀防泄露（含允许字段诊断）**：所有 stdout JSON、`--report-v1` 报告及错误输出均不回显本机绝对路径、外部模型库目录或清单文件名；`render-morph-sheet` 在 `--report-v1` 下亦省略原始表情名。对于请求或配方中的未映射/未知 JSON 字段，错误消息绝不回显用户未知键名，而是在 `invalid JSON input`（外部 `--pmx`/`--pmx-map` 模式下为 `invalid project or request JSON`）前缀后附加静态 C# DTO 允许字段名列表：根级输出 `unexpected property (allowed: ...)`，嵌套对象输出 `unexpected property at $.path (allowed: ...)`（如 `$.camera`、`$.goal`）。
- **导演 MCP 集成**：本地 stdio 导演主机（`ydl-director`，详见[本地 stdio MCP](MCP.md#导演模式--director)）在 Tier 1 只读模式暴露 `video_presets`（9 个只读工具之一），在 Tier 2（`--draft`）及 Tier 3（`--approve`）暴露 `render_frames`（响应内 `render.videoExportPrompt` 附带被动视频询问提示）与 `render_morph_sheet`（输出均严格限定在 `<工程目录>/ydl-renders/<outputName>`），并在 Tier 3（`--approve <token> <new.pmm>`）暴露 `init_pmm`（角色 `file` 限定在工程目录内相对 `.pmx`，与 `.ydlp` 授权目标严格跨工具隔离）。

---

## 六、端到端自测套件

使用完全自制的合成 PMX / TGA（含 24 位无压缩、32 位 RLE 与 32 位零 Alpha 保护样例）/ PNG 固件复验全部基础渲染测试（`init-pmm`、`export-pma --verify --physics BepuMmd --indoor-lights`、`render-frames`、`render-video` 与 `--report-v1` 零泄露检查）以及视频质量预设与交互式询问握手测试（`video-presets`、`qualityPreset`/`promptOnly`、`videoExportPrompt` 被动挂钩与 MCP `video_presets`）：

```powershell
# CPU CI 路径（不依赖 GPU 或 FFmpeg）
$env:YDL_RENDERER = 'cpu'
python -B sample/yukiori_render.py yukiori-render-result
python -B sample/m13a1_video_presets_prompt.py Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll m13a1-video-presets-result

# 硬件 D3D12 Modern V2 完整路径（设置 YDL_FFMPEG / YDL_FFPROBE 后同时验证 MP4 编码、draft 预设覆盖与 ffprobe 解码）
Remove-Item Env:YDL_RENDERER -ErrorAction SilentlyContinue
python -B sample/yukiori_render.py yukiori-render-result-gpu
python -B sample/m13a1_video_presets_prompt.py Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll m13a1-video-presets-result-gpu
```
