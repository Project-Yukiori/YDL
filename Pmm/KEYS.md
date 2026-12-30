# 插入保持键，让笑容从第 113 帧开始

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

换工程时先按 [原生导入](README.md) 指定作用域。请求根对象的 revision、actor、modelSha256 复制自当前 feedback summary。sampleBudget 为整批允许评估的整数和半帧位置总数，样例为 4000。operations 是非空数组，每条轨道限一项。以下示例可分别替换数组内容。

~~~json
[
  {"track":"m7/f0","action":"insert","frame":112,"value":0},
  {"track":"m7/b1","action":"insert","frame":100,"value":18}
]
~~~

- insert 在已有两键之间的空帧插入。表情 value 为 0 到 1 的单精度可回读权重，骨骼为带符号局部 Z 轴绝对角度，单位度。显式角度需要两侧都是该单轴且相对新键角差小于 180°。平移取原曲线。省略 value 时直接采样原局部姿态或表情。新骨骼键使用线性入段，原有右键的入段控制字节不变。因此插入原姿态也可能改变帧间表现。
- delete 例如 {"track":"m7/f0","action":"delete","frame":500}。可以删除内部键或末键，不能删除初始键或仅剩的一枚附加键。末键删除后由前键保持到工程末帧，见 last-report.json 的 tailHold。原来恰好等于模型最后事件的 LastFrame 随删尾更新。显式尾留白保留。缩短工程总时长、截断外部亲时段或原模型末帧早于自身键时拒绝。
- resample 例如以下对象。frame 和 end 必须已有键，均保留。沿原稿每 step 帧采样一次，移除区间内不在网格上的键，末段可短于步长。落在网格上的旧键保留原值和入段曲线。若无需增删记录就拒绝。limit 的三项必须为非负有限数。

~~~json
[
  {"track":"m7/b1","action":"resample","frame":80,"end":120,"step":4,
   "limit":{"degrees":10,"position":1,"weight":0}}
]
~~~

自制件 grid-report.json 中，这段手臂的局部角度峰值偏差约 1.5052°，平移偏差约 0.03787 个 PMX 单位。将角度限额改为 1 会拒绝整个提案。旋转按最短四元数角差，位置按欧氏距离，权重按绝对差。measure.peak 取影响区内每帧和每半帧最大值。每轨计 2 × (right − left) + 1 个位置。插入、删除属于主动修改，只报告偏差。重采样同时执行三个限额。离散局部证据不保证连续时间上界、世界 IK 解算、物理、接触和最终画面。

## 作用域和保留规则

- 作用域为 30 fps 半开窗。插键从原左邻到右邻，删键从新左邻到新右邻或工程末，重采样从首锚到末锚。左邻不能早于授权起点。保留的右锚可恰在授权终点，删末键时工程末帧必须在窗内。人工锁覆盖同轨任意受影响区段或两侧链端点即拒绝。outside 给出可用边界和窗外邻接半帧的原稿与候选，其他区段保留原键值和入段曲线。
- 只支持可精确回读的 PMM 0002。仅重建所选角色的骨骼或表情表，直接使用原生控制字节和局部引擎曲线求值。没有 VMD 中转。初始键保持原帧、有效载荷和 PreviousIndex 原字节，只在必要时更新 NextIndex。初始前链可以指向自身或同表已有记录，不参与向前遍历。若删除或重采样会让初始前链悬空，整批拒绝。所有正向链和附加键的反向链必须一致。存活记录保持 ObjectIndex 和物理相对顺序，删除后压紧，新增按请求顺序从该分区原最大编号加一追加。partitions.mapping 的 from 和 to 是含初始键的物理序号，null 表示该侧没有记录。不同分区可使用相同编号。删过的编号在后续版本可能再次使用，请用 revision、角色和轨道配合编号追踪，不能跨版本仅凭偏移或编号认定同一键。
- 整批重读编号、数量、前后链、帧序、末帧和保留键有效载荷，按移位后的分区比对其他字节。附件、相机、模型状态、IK 开关、外部亲引用及未知尾段不重排。未知尾段只承诺字节保留，不解释私有扩展。拒绝带未映射选择记录的尾表、损坏或含糊的链、直接编辑外部亲主体或约束骨、跨骨骼物理开关的操作。
- 所有项通过才可用预览令牌写新文件。步骤以 splice 请求与输出 PMM 摘要写入 YDL-PMM/1 历史，每次打开核对前序版本和重放结果。旧式编辑仍可读取，含新步骤的文件需使用支持 splice 的版本。继续保管原始模板和全部依赖。
