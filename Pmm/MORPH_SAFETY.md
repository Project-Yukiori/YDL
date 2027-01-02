# 表情安全分析与目录图谱（Morph Safety & Morph Sheet）

`Ydl.Pmm` 提供一套**纯几何、模型无关**的面部表情静态分析、时间线冲突审计与可视化目录图谱管线，**完全不包含任何硬编码表情名称黑名单或特定语言正则**。不同 PMX 模型的表情名可能使用 CP932 日文、CP936 简体中文、英文或作者自定义简写，甚至不同模型中的同名表情（如「笑い」）分别作用于嘴角与眼区；因此本管线严格依据 PMX 静止网格几何、头部骨架/顶点定位、顶点/材质/UV 变形拓扑以及时间线实际激活权重完成全部分类与风险判定。

整套能力贯穿三个协同入口：

1. **视觉与结构化目录（`render-morph-sheet` / MCP `render_morph_sheet`）**：在单次离线渲染会话中以强制关闭物理与自动正面肖像构图输出角色全部头部相关表情的缩略图网格（`sheet-01.png`、`sheet-02.png`…）及清单 `morph-sheet.json`，直接标注 `f<idx>` 轨道序号与风险角标；
2. **时间线表情安全审计（`observe` 的可选 `morphSafety`）**：在只读观测帧窗 `[start, end)` 时同步核查互斥冲突、叠权与眼部风险，默认采用摘要优先的连续区间 `[start, end)` + `peakFrame` + `peakWeights` 输出；
3. **静态组合表情复核（`blend` 的增量 `morphSafety` 摘要）**：在原有精确三角面相交检验基础上，于完整 JSON 报告中附加当前权重组合的纯几何安全摘要（`--report-v1` 的 17 键摘要保持完全兼容不变）。

---

## 一、`Group` 与 PMX 2.1 `Flip` 复合表情的双模式展开

PMX 表情不仅包含直接修改顶点、材质、UV 或骨骼的基础表情，还包含组合多个子表情的 **`Group`** 表情以及 PMX 2.1 的多槽切换 **`Flip`** 表情。为兼顾“目录不漏风险”与“时间线不误报冲突”，分析器对复合表情区分两种精确求值模式（均带环路保护）：

| 阶段 | `Group` 表情处理 | PMX 2.1 `Flip` 表情处理 | 目的 |
| --- | --- | --- | --- |
| **静态编目与聚类**（构建目录、计算几何聚类与图谱风险标记） | 递归展开全部可达子项的**静态并集**（合并受影响顶点、材质、UV 与风险属性） | 递归展开**全部 `Flip` 槽位的静态并集** | 确保目录图谱与静态画像完整反映复合表情在任意权重下可能触及的面部区域及 `[!PUPIL]` / `[WIDEN]` / `[EYE]` / `[DECAL]` 风险 |
| **时间线与权重审计**（`observe.morphSafety`、`blend`） | 按子项系数与父权重的乘积累积各基础分支的有效权重 | 逐帧按权调用 **`SelectFlipSlot(weight, optionCount)`** 精确选槽，仅激活当帧唯一命中的槽位分支 | 与 Yukiori / MMD 实际运行语义一致，避免未选中的 `Flip` 备选槽位产生虚假互斥或叠权告警 |

其中 **`SelectFlipSlot(weight, optionCount)`** 的精确选槽规则为：
- 当 `optionCount <= 0` 或 `weight <= 0` 时返回 `-1`（不激活任何槽位）；
- 当 `weight > 0` 时计算 `scaled = (optionCount + 1) * weight`：若 `scaled >= optionCount`（或非有限）选末槽 `optionCount - 1`，否则取 `max(0, floor(scaled) - 1)`。

---

## 二、纯几何头部定位与表情聚类

分析器优先从模型的头部/颈部/眼部骨架层级与头骨关联权重顶点确定局部头坐标系与头部顶点全集（无标准头骨时基于网格空间分布稳健回退），建立左/右、上/下与头部前向（head-forward）基准，再结合各表情移动顶点的空间分布、占比与重叠度将其划入以下聚类，**全程不依赖任何表情名称字符串**：

| 聚类标识 | 纯几何划分依据 | 互斥与叠权规则 |
| --- | --- | --- |
| `mouth_primary` | 覆盖主口部/上下唇核心跨度的主要口型变形（如大张口、主要母音口型等全局口部开合形变） | **严格互斥**：同一帧存在 `>= 2` 个有效权重达到 `activeThreshold` 的 `mouth_primary` 表情时，触发 `MUTUAL_EXCLUSION_CONFLICT` |
| `mouth_modifier` | 局部唇缘、嘴角拉动或局部口部微调变形（影响范围明显局部化于主口型之内） | **允许与 1 个 `mouth_primary` 叠加**（不触发互斥冲突，仅当两条活跃轨的原始权重之和超过 `overstackLimit` 时触发 `MORPH_OVERSTACK`）；当 `>= 2` 个 `mouth_modifier` 存在顶点重叠（`>= 0.25`）且主导位移方向一致（`dot > 0.5`）时，触发 **`MUTUAL_EXCLUSION_CONFLICT`**（`cluster: "mouth_modifier"`） |
| `eyelid_*` | 眼睑变形表情按**空间顶点重叠度（spatial overlap）**自动聚类切分生成的子簇（如左眼睑与右眼睑分属独立子簇） | 左右单眼眨眼（Wink）因移动顶点集合在空间上互不重叠，**自然分离到不同 `eyelid_*` 簇，可同时组合且不误报冲突**；作用于同一重叠眼睑子簇的多个表情同时激活或叠权超限时，触发 `MUTUAL_EXCLUSION_CONFLICT` / `MORPH_OVERSTACK` |
| `eyebrow_*` | 眉部变形表情按**空间顶点重叠度**自动切分生成的子簇 | 空间分离的左右眉控制可独立叠加；同一重叠眉部子簇上的竞争表情或超限叠权触发 `MUTUAL_EXCLUSION_CONFLICT` / `MORPH_OVERSTACK` |
| `decal_or_sparse_overlay` | 稀疏头部贴片/装饰覆盖层：移动顶点数 **`<= 64`** **或** 占头部总顶点数 **`< 0.5%`** | 独立于口/眼/眉主互斥聚类，避免泪滴、汗珠、腮红片、局部高光贴片误触主面部互斥；同步标注 `SPARSE_HEAD_OVERLAY` 与粗粒度头部子区域 |

### 稀疏覆盖层的粗粒度头部子区域

归入 `decal_or_sparse_overlay`（且携带 `SPARSE_HEAD_OVERLAY`）的表情，会依据其移动顶点质心在头部局部坐标系中的相对位置，标注为以下 7 个粗粒度区域之一，便于在不依赖模型语言的情况下快速判别其位置：

- `forehead`（额头）
- `eye`（眼区）
- `cheek`（脸颊）
- `nose`（鼻部）
- `mouth`（口部）
- `chin`（下颌/下巴）
- `head_other`（头部其余区域）

---

## 三、眼部风险标记与稀疏覆盖标记

除聚类划分外，静态分析器还通过顶点位移矢量场、连通网格岛径向分析、巩膜纵向扩张、材质通道与 UV 变换几何特征独立检测四类高关注标记（零名称黑名单）：

| 风险标记 | 图谱右上角胶囊角标 | 纯几何 / 材质 / UV 检测机制 | 风险说明与对应审计码 |
| --- | --- | --- | --- |
| `PUPIL_SCALE_RISK` | **`[!PUPIL]`**（`#C62828`） | 基于**去均值连通岛（demeaned connected-island）径向缩放**检测眼部/虹膜/瞳孔关联顶点的一致径向内缩/外扩位移，或眼部材质上的径向 UV 缩放；即便同一表情同时混合周边眼睑顶点、与眼睑/高光共享眼部材质或附带轻微刚性平移，仍可准确识别虹膜岛的径向缩放。同时针对跨生态模型完成校准：<br>• **合并 `Face` 材质（无独立眼部材质）**：区分弯曲弧形眨眼/微笑闭眼（纵向主导眼睑闭合如 `rX ≈ 0.80, rY ≈ 0.45` 及 1D 纵向眼睑闭合岛）与真实开眼瞳孔缩放（各向同性缩瞳/扩瞳及强 2D 塌陷如 `rX ≈ 0.45, rY ≈ 0.25`），并排除由极小塌缩点（如 `bR ≈ 0.015`）向上大幅展开的头顶漫画贴片图标（归入 `SPARSE_HEAD_OVERLAY` 而非 `PUPIL_SCALE_RISK`）；<br>• **独立虹膜材质（如 `目` + `白目` + `脸`）**：当主导动作为纵向眼睑闭合且仅顺带牵动极小比例的虹膜边缘顶点时抑制误报，而整片虹膜的真实各向同性缩放仍稳定触发 | 高权重或叠加此类表情易造成缩瞳失真、虹膜翻转或眼神异常；时间线/组合激活时产出 `PUPIL_SCALE_CAUTION`（`severity: "caution"`，`counts.pupilScale`） |
| `EYE_WIDEN_RISK` | **`[WIDEN]`**（琥珀橙色胶囊角标） | 检测零虹膜位移、以巩膜（`CharacterMaterialPart.EyeWhite`）纯几何纵向扩张为主的睁大/瞪眼表情：配合眼睑同步撑开时纵向扩张比 **`ratioY >= 1.068`**，或独立巩膜纵向扩张 **`ratioY >= 1.12`**（与 `PUPIL_SCALE_RISK` 严格区分） | 动漫惊愕/瞪大眼眶表情易与眨眼或半睁眼冲突、过度暴露眼白；时间线/组合激活时产出 `EYE_WIDEN_CAUTION`（`severity: "caution"`，`counts.eyeWiden`） |
| `EYE_OVERLAY_OR_SWAP` | **`[EYE]`**（`#00838F`） | 检测眼部/眼区几何沿 **Z 轴 / 头部前向（head-forward）**的显著前后置换（如把隐藏在头内的星形/心形/高光覆盖面片推至眼表），或通过 **Material 表情修改眼部材质 Alpha/显隐**、**UV 平移/切换**实现的眼部替换 | 叠加多个眼部替换或与常规瞳孔表情混用时易导致 Z-fighting、双瞳重影或浮空眼片；激活时产出 `EYE_OVERLAY_CAUTION` |
| `SPARSE_HEAD_OVERLAY` | **`[DECAL]`**（`#6D4C41`，并记录于 `morph-sheet.json` 与分类明细） | 移动顶点数 `<= 64` 或占头部总顶点数 `< 0.5%`，并附带粗粒度头部区域（`forehead`/`eye`/`cheek`/`nose`/`mouth`/`chin`/`head_other`） | 明确标识低顶点数面部贴片/饰物覆盖层，便于区分主面部骨骼/网格形变与局部贴片开关 |

---

## 四、审计发现码（Finding Codes）与洁净交叉淡变降级

时间线审计（`observe.morphSafety`）与静态组合审计（`blend.morphSafety`）统一使用以下 5 个机器可读发现码：

| Finding Code | 触发条件 | 建议复核动作 |
| --- | --- | --- |
| `MUTUAL_EXCLUSION_CONFLICT` | 同一严格互斥聚类（`mouth_primary` 或同一空间重叠 `eyelid_*` / `eyebrow_*` 子簇）同帧存在 `>= 2` 个有效权重 `>= activeThreshold` 的表情；**或** `>= 2` 个 `mouth_modifier` 存在顶点重叠（`>= 0.25`）且主导位移方向一致（`dot > 0.5`，报告 `cluster: "mouth_modifier"`） | 错开相邻表情的淡入/淡出关键帧，避免同向重叠修饰叠加，或改用单个 `mouth_primary` 搭配 1 个 `mouth_modifier`；若符合下方**洁净短交叉淡变**条件，则自动降级为 `severity: "info"`（`isCrossfade: true`）并计入 `counts.crossfadeTransitions` |
| `MORPH_OVERSTACK` | 空间重叠连通组（顶点重叠 `>= 0.20`）、同属口部区域（如 `1 mouth_primary + 1 mouth_modifier` 组合）或同一严格互斥聚类中的活跃表情轨的原始权重之和超过 `overstackLimit`（默认 `1.05`） | 调低次要通道权重，必要时用 `blend` 复核三角面是否自交 |
| `PUPIL_SCALE_CAUTION` | 至少一个携带 `PUPIL_SCALE_RISK` 标记的表情在审计帧/组合中处于激活状态（`>= activeThreshold`），`severity: "caution"`，计入 `counts.pupilScale` | 对照 `render-morph-sheet` 的 `[!PUPIL]` 缩略图与实际帧渲染，确认瞳孔尺寸符合预期 |
| `EYE_WIDEN_CAUTION` | 至少一个携带 `EYE_WIDEN_RISK` 标记的表情在审计帧/组合中处于激活状态（`>= activeThreshold`），`severity: "caution"`，计入 `counts.eyeWiden` | 对照 `render-morph-sheet` 的 `[WIDEN]` 缩略图，确认眼白暴露比例与睁大眼幅符合表演意图，避免与闭眼/眯眼表情混叠 |
| `EYE_OVERLAY_CAUTION` | 至少一个携带 `EYE_OVERLAY_OR_SWAP` 标记的表情在审计帧/组合中处于激活状态（`>= activeThreshold`），计入 `counts.eyeOverlay` | 对照 `render-morph-sheet` 的 `[EYE]` 缩略图，确认无重叠眼片、透明穿帮或双层高光冲突 |

### 洁净短交叉淡变自动降级（`crossfadeTransitions`）

在时间线审计（`observe.morphSafety`）中，两个口型或眼睑表情之间的正常短过渡（例如前一母音淡出、后一母音淡入）不应与真正的持续双表情穿帮混为一谈。当一个 `MUTUAL_EXCLUSION_CONFLICT` 连续区间 `[ivStart, ivEnd)` 同时满足以下全部条件时：

1. **短时长**：重叠长度 `frameCount` 为 **`1..6` 帧**；
2. **双轨交替**：参与轨道数**恰好为 `2`**；
3. **严格反向单调**：在扩展过渡窗 **`[ivStart - 1, ivEnd]`** 上，一条轨道严格单调递减（淡出）、另一条轨道严格单调递增（淡入）；
4. **未超叠权上限**：`peakWeightSum <= overstackLimit`。

该区间会自动降级为 **`severity: "info"`** 并附加 **`isCrossfade: true`**，计数归入 **`counts.crossfadeTransitions`** 而**不再计入 `counts.mutualExclusion`**（因此仅包含洁净短交叉淡变的动画可实现 `counts.mutualExclusion == 0` / 零冲突警告）。反之，平叠保持（如 `0.5 + 0.5` 恒定重叠）、**`>= 7` 帧**的过长重叠、峰值权重和超过 `overstackLimit` 的超限过渡，或 `>= 3` 条轨道同时重叠，仍严格保持 **`severity: "warning"`** 并计入 `counts.mutualExclusion`。

---

## 五、`observe.morphSafety` 请求模式与摘要优先输出

在 [`observe`](OBSERVE.md) 的 `ObservationRequest` 中加入可选的 `morphSafety` 对象即可开启时间线表情安全审计。**省略 `morphSafety` 时，`observe` 输出保持零变更，完全向后兼容。**

```json
{
  "actor": 0,
  "tracks": ["m0/f0", "m0/f1", "m0/f4"],
  "start": 0,
  "end": 180,
  "morphSafety": {
    "activeThreshold": 0.05,
    "overstackLimit": 1.05,
    "detail": false,
    "includeOtherPanel": true
  }
}
```

### 请求字段（严格 camelCase）

| 字段 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `activeThreshold` | `number` | `0.05` | 判定表情处于活跃状态的最小有效权重阈值（过滤极小插值尾迹） |
| `overstackLimit` | `number` | `1.05` | 同簇/重叠叠权触发 `MORPH_OVERSTACK` 的活跃轨原始权重和上限 |
| `detail` | `bool` | `false` | 控制输出粒度：默认 `false` 仅输出**摘要优先（Summary-first）**的连续区间列表；设为 `true` 时额外包含逐帧明细 |
| `includeOtherPanel` | `bool` | `true` | 是否纳入经头部相关性筛选的 PMX Panel 4（其他/その他）表情；设为 `false` 时仅审计 Panel 1–3（眉/眼/口） |

### 摘要优先（Summary-First）连续区间归并

长镜头中逐帧倾倒表情权重会导致报告体积剧增，因此 `detail: false`（默认）将连续满足同一发现条件的帧自动合并为左闭右开区间 **`[start, end)`**，并为每个区间汇报：
- **`start` / `end`**：左闭右开连续帧区间 `[start, end)`；
- **`peakFrame`**：该区间内冲突/叠权/风险权重最显著的峰值帧号；
- **`peakWeights`**：峰值帧上触发该发现的各表情轨道及其原始权重。展开结果用于判断活跃状态和聚类（其中 PMX 2.1 `Flip` 表情按 `SelectFlipSlot` 精确展开）。

需要排查单帧过渡细节或逐帧曲线时，将 `morphSafety.detail` 设为 `true` 即可同时取得逐帧记录。

---

## 六、`blend` 中的增量 `morphSafety` 摘要

在执行 [`blend`](BLEND.md) 检查同一姿态下的组合表情三角面自交时，工具会同步基于纯几何分析器评估请求中 `weights` 组合的静态安全性，并在**完整 JSON 输出**顶层附加增量字段 **`morphSafety`**（涵盖所选表情的聚类/风险标记以及针对该静态组合产生的 `MUTUAL_EXCLUSION_CONFLICT`、`MORPH_OVERSTACK`、`PUPIL_SCALE_CAUTION`、`EYE_WIDEN_CAUTION`、`EYE_OVERLAY_CAUTION` 发现及对应 `counts`）。

> **向后兼容约束**：在 `--report-v1` 结构化报告模式下，`blend` 严格维持原有的 **17 键摘要结构**不变，不会增删或重命名任何字段（详见 [组合表情检查](BLEND.md) 与 [结构化命令结果](../CLI_REPORT.md)）。

---

## 七、表情目录图谱工作流（`render-morph-sheet`）

纯几何分析可以准确识别结构互斥与风险类别，而 **`render-morph-sheet`** 则为创作者与多模态智能体提供可直接目视核对的正面表情图谱，彻底消除“只看表情名猜效果”导致的错绑与穿帮：

- **单会话渲染后端**：复用单次渲染会话批量生成全部缩略图；默认及 `YDL_RENDERER=modern-v2` 使用硬件 D3D12 **Modern V2**，也可通过 `YDL_RENDERER=cpu` 显式使用 CPU 运动学光栅（失败封闭，绝不静默回退）。
- **强制关闭物理（`physicsMode: "off"`）**：始终禁用刚体物理，确保发丝、裙摆与饰品在所有缩略图中处于一致的静止状态，专注呈现面部形变。
- **自动正面肖像构图**：根据角色头部骨骼与头部顶点包围盒自动定位正面特写镜头，无需手工摆放相机。
- **全 4 面板头部相关性筛选**：扫描全部 4 个 PMX 表情面板（眉 Panel 1、眼 Panel 2、口 Panel 3、其他 Panel 4），并按几何头部相关性自动剔除与头部无关的身体/服装/道具表情，同时保留位于 Panel 4 的头部贴片、腮红、泪光与眼部切换表情。
- **网格排布与自动分页**：默认单格 **`tileSize: 256`**、每行最大列数 **`maxCols: 8`**；当总格数 **`> 64`**（超过单页 `8 × 8`）时，自动分页生成 **`sheet-01.png`**、**`sheet-02.png`**、……
- **WPF DirectWrite Unicode 标签与风险角标**：每格使用 WPF DirectWrite 绘制支持完整 Unicode **CJK（日文/中文）+ 拉丁字符**的清晰标签，突出高亮 **`f<idx>`**（对应 PMX/PMM 表情序号），并在命中风险标记的格子右上角绘制胶囊角标：**`[!PUPIL]`**（`#C62828`，`PUPIL_SCALE_RISK`）、**`[WIDEN]`**（琥珀橙色，`EYE_WIDEN_RISK`）、**`[EYE]`**（`#00838F`，`EYE_OVERLAY_OR_SWAP`）与 **`[DECAL]`**（`#6D4C41`，`SPARSE_HEAD_OVERLAY`）。
- **机器可读清单 `morph-sheet.json`**：同输出目录同步写出 `morph-sheet.json`，包含分页图片列表、布局参数以及每格对应的 `f<idx>`、所属面板、几何聚类、粗粒度头部区域与风险标记。

详细 CLI 语法、`.pmx` / `.ydlp` / `.pmm <page>` 输入规则、`--pmx-map` 约束与输出目录结构见 [场景创建与 Modern V2 渲染](RENDER.md#四表情目录图谱渲染render-morph-sheet)；导演模式受限工具 `render_morph_sheet` 见 [本地 stdio MCP](MCP.md#导演模式--director)。

---

## 八、推荐联合工作流

1. **生成图谱并定标**：对目标角色运行 `render-morph-sheet`（或导演 MCP `render_morph_sheet`），浏览 `sheet-01.png`… 与 `morph-sheet.json`，按 **`f<idx>`** 确认每个目标表情的实际视觉效果，并提前留意右上角带 **`[!PUPIL]`**、**`[WIDEN]`**、**`[EYE]`** 与 **`[DECAL]`** 胶囊角标的表情。
2. **编写或调整表情轨道**：通过 `init-pmm`、`splice` 或补丁工具编写表情关键帧，尽量避免在同一帧叠放两个 `mouth_primary` 或同一 `eyelid_*` 簇内的竞争表情。
3. **时间线批量审计**：在 `observe` 请求中启用 `morphSafety`（默认 `detail: false`），快速扫描全段 `[start, end)` 的连续问题区间、峰值帧 `peakFrame` 与 `peakWeights`。
4. **局部几何精验**：对仍需组合叠加的复杂口眼表情，调用 `blend` 同时核对精确三角面交线与增量 `morphSafety` 摘要，并在需要时用 `render-frames` 验收最终成帧画面。
