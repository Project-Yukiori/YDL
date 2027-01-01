# 同一姿态下检查组合表情

先按 [PMM 入口](README.md) 构建。在仓库根目录用自制双角色场景生成请求和报告。

```powershell
$cli = "Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll"
python -B sample/blend.py $cli blend-result
dotnet $cli blend blend-result/scene.ydlp blend-result/lip.json
dotnet $cli blend blend-result/scene.ydlp blend-result/region.json
```

在 lip 例中，两项分别把同一块表面沿世界 Z 轴移动 −0.1875。单项都保持分离，合用时位移为 −0.375，两面内部出现交线。查看 `frames[0].pairs.evidence[0]` 的四个状态和 `combined.from`、`combined.to`。对照 normal 例，微笑和张嘴分别拉动上下唇，组合后仍分离。prop 例使用绑在手腕上的可形变 PMX 部件。

## 使用工程外的 PMX

按[模型绑定说明](RELINK.md)核对角色编号和原生路径记录指纹，准备本次命令的 `$bind`。对外部工程，使用同一组前缀分别取得当前版本、模型摘要与轨道编号。以下命令中的 query.json 和 request.json 分别使用 observe 和 blend 的请求格式。

~~~powershell
dotnet $cli @bind info scene/take.ydlp
dotnet $cli @bind observe scene/take.ydlp scene/query.json
dotnet $cli @bind blend scene/take.ydlp scene/request.json
~~~

取 info 的 revision、scope.actor 和 observe 的 profile.modelSha256。每次调用都要重选，不能把路径或授权写入请求、脚本或 MCP。旧工程也能使用相同内容的显式绑定。只读检查不刷新编辑预览令牌，原有令牌仍绑定原版本与编辑内容。模型、贴图或版本变化时请重新核对。

## 换用自己的选区

- 从 `feedback summary` 的 `data` 取当前 `revision`、`actor` 和 `modelSha256`（多角色选区支持 `scope.AllowsActor(actor)` 授权的任意角色，对应模型摘要见 `modelSha256ByActor["<actor>"]`）。参考 [observe](OBSERVE.md) 的 `profile.morphs[].binding`，把至少两个不同的选区内、且严格属于目标角色（`m{actor}/f*`）的 Position 表情填入 `weights`。每项给出 `track`、`pmxIndex` 和大于 0 且不超过 1 的 `weight`。索引从 0 起。指定选区内整数帧窗 `[start,end)`。
- 选至少两面。用 `faces` 列出不重复的 PMX 三角面序号，或给出 `region`，例如 `{"label":"lip","min":[-0.5,13.5,-1],"max":[0.5,14.5,-0.5]}`。取静止模型中包围盒与该闭区间相交的所有面，随后固定面号。区域外的面不会加入比较。可用 `allow` 标记允许的非邻接面对，例如 `[{"a":94,"b":95}]`，要求 a 小于 b。允许标记保留几何证据。
- `evaluations` 等于帧数乘以表情数加二后的值。顶点工作量仅按**目标角色自身顶点数**计费（`vertexWork = evaluations * model.Vertices.Count`，不再累加场景其余模型顶点数），面工作量按所选面数计费（`faceWork = evaluations * faces.Length`）。总量分别受 `maxVertices` 和 `maxFaces` 限制，后者省略时沿用前者；超限时拒绝请求并附带实测需求与上限诊断（`blend vertex budget (required ..., max ...)` / `blend face budget (required ..., max ...)`）。另给 `maxPairs`，每帧按面号升序的二元组取相同前缀，最多检查 `floor(maxPairs/evaluations)` 对，至少一对。包含共享顶点而跳过的邻面。查看 `coverage` 的总量、遗漏和比例，结合每帧 `adjacent`、`tested`、`uncertain` 读结果。即使 `complete` 为真，也可能有跳过或未证实的面。

## 读报告

`sourceWeights` 保留原动画采样。工具只在内存副本替换指定轨道权重，按归零基线、请求顺序的各单项、完整组合重放。其他通道保持原样。每帧检查角色可见、发布面索引一致，且世界变换和 PMM 骨骼矩阵摘要 `pose` 相同。沿用观测命令的灯光替代标记。原工程、锁和历史均保持不变。

`profile` 是静止模型单位权重画像。实际测量使用发布网格的世界坐标。`topology` 给出面和顶点编号，`baseline.points` 与 `vertices` 顺序对应。加上 `moved` 的逐顶点增量即可复算位置，未列的顶点增量为零。`peak` 为最大位移长度。法线夹角超过直角只标记 `flipSuspect`。零面积和极薄面单列，后者按两倍面积不超过最长边平方乘以 8 个单精度单位间距判定。

仅当非邻接两面内部有正长度公共线段时报告 `cross`。在发布的单精度坐标上精确判定异侧和区间次序，端点按双精度近似输出。边界、共面及病态三角形保留为未证实。全部状态均分离的面对省略。按 `origin` 区分原有、单项也出现、仅组合出现、已解除、仅单项出现或来源未定。对照各状态的交线可判断原有交线是否移动。帧间运动、物理、最终遮挡和艺术意图均未判定。

普通模式的完整 JSON 报告现会在顶层附加增量字段 `morphSafety`，基于纯几何分析（零硬编码表情名黑名单）对本次请求 `weights` 中的静态组合给出聚类归属（`mouth_primary`、`mouth_modifier`、空间重叠切分的 `eyelid_*`/`eyebrow_*`、`decal_or_sparse_overlay`）、风险标记（`PUPIL_SCALE_RISK`、`EYE_WIDEN_RISK`、`EYE_OVERLAY_OR_SWAP`、`SPARSE_HEAD_OVERLAY`）以及静态组合发现（`MUTUAL_EXCLUSION_CONFLICT`、`MORPH_OVERSTACK`、`PUPIL_SCALE_CAUTION`、`EYE_WIDEN_CAUTION`（`counts.eyeWiden`）、`EYE_OVERLAY_CAUTION`），详见[表情安全分析与目录图谱](MORPH_SAFETY.md)。在 `--report-v1` 结构化报告模式下，`blend` 严格维持原有的 17 键摘要字段不变（见[结构化命令结果](../CLI_REPORT.md)），不破坏既有自动化解析脚本。
