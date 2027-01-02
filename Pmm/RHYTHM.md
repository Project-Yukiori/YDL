# 步态和拉扯节奏体检

用同一套模型对照原速、半速、碎步与脚滑。按 [PMM 入口](README.md) 构建，在仓库根目录使用全新输出目录运行。

```powershell
$cli = "Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll"
python -B sample/rhythm.py $cli rhythm-result
dotnet $cli observe rhythm-result/rig/natural.ydlp rhythm-result/summary-request.json
dotnet $cli observe rhythm-result/rig/slide.ydlp rhythm-result/slide-request.json
```

脚本自制一套左右腿长不同的 PMX 关节模型和 PMM。原速、碎步与滑步用 `rhythm-sample 新文件.pmm natural|shuffle|slide` 分别生成，半速工程由原速经 `retime-preview` 和 `retime-apply` 另存。镜头固定。样例以逐帧局部位移构造两节腿的屈伸，以躯干、肩、腕的局部后拉和眼、头转动等演示发力时序。使用原引擎求值，按关节位置复核，未做物理解算与画面评审。

## 先看哪些帧

| 对照文件 | 同脚两次落地间跨距 | 交替着地步频 | 可复查的片段 |
| --- | ---: | ---: | --- |
| natural.json | 3 | 150 步/分 | 第 0 至 3 帧双支撑，骨盆朝左髋侧移 0.48 |
| slow.json | 3 | 75 步/分 | 原帧 f 对齐到 2f，125 个原帧的双腿测量一致 |
| shuffle.json | 1.5 | 300 步/分 | 第 12 帧左脚再次落地，比原速早 12 帧 |
| slide.json | 3 | 150 步/分 | 右脚在 [12,28) 内第 18 帧漂移 0.5，往返路径长 1 |

原速和半速保留相同跨距，碎步的跨距变短。左、右腿静止链长分别为 5.1、5.5，原速归一化跨距约 0.588、0.545。样例给定漂移预算 0.01，脚回到原位仍会报告中间超限。预算和帧段由创作者决定。

原速第一次拉扯从第 65 帧起算，第二次从 95 帧起算。头比躯干晚 3 帧启动，腕比肩晚 2 帧，眼比头早 2 帧。手指与眼同期启动，手指、胸部的停顿在请求中声明。腕部第 76 帧到达目标，78 帧达 125%，81 帧回到目标。半速对应 152、156、162 帧。半速插入的新中间帧可能比原启动帧的两倍提前一帧出现运动。最大加速度出现在转向后的第一个采样步，原速 79 帧，半速 157 帧。

## 查询格式

在 [observe 请求](OBSERVE.md) 中加入 rhythm，结果分为 observation 原始观测和 rhythm 体检两部分。省略 rhythm 保留原有输出。命令只读，不改工程、锁和历史。例子只查询右脚异常与腕部拉扯。

```json
{
  "actor": 7,
  "tracks": ["m7/b0","m7/b1","m7/b2","m7/b3","m7/b4","m7/b5","m7/b6","m7/b9"],
  "start": 12,
  "end": 89,
  "rhythm": {
    "gait": {
      "pelvis": "m7/b0",
      "left": {"hip":"m7/b1","knee":"m7/b2","foot":"m7/b3"},
      "right": {"hip":"m7/b4","knee":"m7/b5","foot":"m7/b6"},
      "supports": [{"side":"right","start":12,"end":28}],
      "slideBudget": 0.01
    },
    "efforts": [{
      "label":"pull", "start":65, "end":89, "fractionTolerance":0.0001,
      "signals":[{"role":"wrist","track":"m7/b9","component":"z","target":-0.5}]
    }]
  }
}
```

至少选 gait 或一段 efforts。全部引用必须为同一角色已选骨骼，时间窗左闭右开且在请求范围内，30 帧/秒。默认摘要，顶层 `"detail":true` 追加逐帧关节姿态、步态 samples 和各发力通道的 progress。体检在内存中保留选定轨的窗口采样，长动作宜分段。可用 verifyFrames 对照独立跳帧。

## 步态读数

- pelvis、左右 hip、knee、foot 是七根不同骨骼。两侧按祖先链校验层级关系（`pelvis -> ... -> hip -> ... -> knee -> ... -> foot`），允许各段之间存在中间消扭/辅助骨（例如腰部/髋部取消骨或跟随骨），同时要求任意中间骨不得与其他选定步态关节重合；环路、倒置顺序、跨腿嵌套或无祖先关系的骨骼层级仍直接拒绝。左右由用户指定，分别用静止髋膝和膝足距离之和作为腿长。reach 是求值后的髋足直线距离，ratio 是距离除以腿长，reserve 是腿长减距离，负数原样保留。kneeDegrees 是膝处两段夹角，伸直约 180 度，零长段为空。pelvisY 为世界高度。模型单位未换算到毫米。
- supports 是人工标记的支撑窗，side 为 left 或 right。同侧接续区间应合并。每窗起点默认记为落地，窗口截断了前一次落地时填 `"landing":false`。step 为相邻异侧落地点的 XZ 平面距离，包含横向间距。stride 为同侧前后落地点水平距离。分别按当前落地腿长归一化。步频按 1800 除以相邻交替落地帧差，首次或同时落地不估计步频。
- support 给出支撑期足骨水平累计路程及相对首帧的最大水平漂移。仅两帧以上且给出 slideBudget 时才标记是否超过预算。复看 review 为 true 的支撑窗及 frame 峰帧。没有支撑锚点时输出空列表。
- doubleSupport 给出重叠段首末、骨盆最高和各腿最伸展的帧及双腿读数。若一脚先离开支撑，pelvisTowardSupport 将该段骨盆位移投影到首帧从离开侧髋指向留地侧髋的水平单位轴。正值表示朝支撑侧移动。单帧、同时结束或轴退化时未知。这是重心转移的代理，足骨漂移也是代理。没有测量质量分布、地板高度或脚底网格接触。

## 拉扯和停顿

- efforts 按起点递增，不重叠，标签唯一，至少两帧。periodFrames 是相邻显式发力起点的间距，首段为空。窗口与目标是人工锚点，未测肌肉力或地面反力。
- signals 的 role 单段内唯一。component 取局部 x、y、z 位移，或相对首帧姿态绕父空间 Y 轴的有符号扭转 yaw（度）。只支持小于半圈的扭转目标，扭转未定义及相邻角差达到 180 度时拒绝。target 为相对段首的非零目标改变量。方向用正负号表达。progress 为当前改变量除以目标，目标值对应 1。
- fractionTolerance 是用户给定的进度容差，范围 [0,0.5)。onset 为绝对进度首次超过容差的帧，arrival 为进度首次达到 1 减容差的帧，starts 和 arrivals 同帧并列。headAfterTrunk、wristAfterShoulder、gazeAfterHead 用对应英文角色的启动帧相减。缺通道或未启动时留空。gaze 与 breath 由眼骨、胸骨代理，无法据此判断实际注视对象或呼吸意图。
- peak 为最大进度。到达后 overshoot 报进度超过 1 的量，rebound 报峰后最大回落和帧，缺少后续帧时为空。speed 和 acceleration 是局部通道原单位的一阶和二阶差分绝对峰值，每帧和每帧平方，记在最后采样帧。review 列出未到达或过冲、回落超过容差的片段。复看时需区分有意回收与意外回弹。
- holds 从当前样本向后收集与起点进度差不超过容差的连续帧，至少两帧。可在单个 effort 中加入 `"pauses":[{"role":"finger","start":72,"end":89}]` 标注计划停顿，须同时选择相应通道。observed 表示该区间被实测停顿完整覆盖，intended 表示实测段含有一段完整人工标注。未标注时不推断意图。观测不会自动平滑、移动键或给出审美判定。
