# 观察后再修正一段手臂动作

已有 PMM 中有两个可疑的来回摆动，后面还有一记刻意的甩臂。先看原稿，再限定只许动哪几个键、能改多少、最多几轮、哪些动作和接触必须保留。每轮都给出原生键和关节姿态的证据，过不了保护检查就停。默认只用数值，也可输出成对的同帧图。

## 本地复跑

从仓库根按 [构建说明](README.md) 准备 Ydl.Pmm。下面的 PowerShell 命令从自制件开始。运行时不需要网络、账号、代理或 MCP 服务。

~~~powershell
$p = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/feedback.py $p feedback-result
$d = 'feedback-result/normal'
$b = "$d/original.ydlp"
dotnet $p feedback summary $b
dotnet $p feedback query-range $b "$d/short.json"
dotnet $p feedback query-range $b "$d/short.json" --detail
dotnet $p feedback audit $b "$d/policy.json"
dotnet $p feedback preview $b "$d/policy.json" "$d/first.json"
$review = dotnet $p feedback preview $b "$d/policy.json" "$d/repair.json" --frames "$d/review" | ConvertFrom-Json
$review.data.report.rounds | Format-Table round, oldScore, score, gain
~~~

打开新建的 review/index.html 对照前后画面。检查报告中的 targets、keep、changes、safety 和 unknown。接受完整候选后，使用同一底稿、策略、补丁和确认令牌另存到原目录下的新文件。

~~~powershell
$next = "$d/reviewed.ydlp"
dotnet $p feedback confirm $b "$d/policy.json" "$d/repair.json" $review.data.token $next
dotnet $p feedback summary $next
dotnet $p export $next "$d/reviewed.pmm"
dotnet $p undo $next $review.data.report.nextRevision "$d/undone.ydlp"
~~~

以上每个命令都是独立本地调用。由客户端检查进程退出码及 ok，前一步失败就停止。保留原 PMM 与其资源相对位置。审片目录和另存目的地必须尚不存在。模型库独立存放时，可在 `feedback` 前显式传入 `--pmx` 或 `--pmx-map manifest.json`（见[外部 PMX 说明](RELINK.md)）；此时 `--frames` 审片目录须直接位于工程同目录，外部 I/O、重解析点或 JSON 错误均自动脱敏，不泄露外部模型库或清单路径。

## 请求和结果

协议标识 YDL-FEEDBACK/1。成功时标准输出是一份 UTF-8 JSON，包含 protocol、operation、mode、ok 和 data。失败时标准错误是一份同版本 JSON，包含 code、error.where、message、可用的 evidence。JSON 格式错误还提供 path、从零开始的 line 和 byteInLine。退出 0 表示成功，2 表示参数或 JSON 解析错误，1 表示执行拒绝或资源错误。

| 操作 | 模式和参数 | 结果 |
|---|---|---|
| summary | 只读，工程，可加 --detail | revision、actor、modelSha256、modelSha256ByActor（始终按 `scope.EffectiveActors()` 严格列出全部授权角色摘要，单角色与多角色选区均填充）、授权范围、轨道绑定（有效正交 `LocalAxis` 骨轨附带 `binding.localAxis: { x, y, z }`）、锁和切镜。默认各列表最多 12 项。 |
| query-range | 只读，工程和范围 JSON，可加 --detail | 区间内的反转和单帧变化，左右邻键及越界影响单列。默认至多 12 处提示。展开查看键和逐帧结构化观测。 |
| audit | 只读，工程与策略 JSON | 固定的邻键参考、可修目标、保护拍、审片帧、原稿安全证据和 audit 摘要。 |
| preview | 草稿，工程、策略与补丁，可加 --frames 新目录 | 在内存按序重放，返回每轮键、分数与保护结果，最终合并方案和 token。只有显式指定目录才输出图。 |
| confirm | 写副本，工程、策略、补丁、token、新 .ydlp | 重做完整校验，令牌一致后写一个可撤销步骤。确认结果中 confirmed 为 true。 |

客户端可直接传同一组结构化文件和参数。协议没有远端、登录、自动确认或后台轮询。摘要绑定内容，不能证明身份。由创作者控制策略文件和确认动作。一次 preview 或 confirm 对完整补丁校验轮次和总编辑数。调用之间没有全局调用次数配额。不要把新开一份策略视为继续旧审片。

## 编写自己的请求

- 范围 JSON 参考 short.json。先从 summary 取得 revision、actor、modelSha256（单角色与多角色选区下 `summary` 始终填充严格限域于 `scope.EffectiveActors()` 的 `modelSha256ByActor` 映射），再指定 track、start、end。使用 PMM 原生轨道标识和 30 帧每秒半开窗口。支持查询镜距、表情权重和可表示的单轴 Z 角。不可表示的数值用 null，详细姿态仍按原引擎求值。斜率反转只作线索，不能自动判断表演意图。
- 反馈的 summary、query-range 和 audit 都用 cutPairs 给出切镜左右帧。source 为 declared 表示明确指定，inferred 表示未指定但相邻两帧均有相机键。明确指定优先，同一对只计一次。使用 `splice` 的镜头 `action: "cut"`（默认 `declareCut != false`）写入单次或批量硬切时，切镜帧号会自动同步到 `scope.cuts`，在 `summary`/`query-range`/`audit` 中立即显示为 `source: "declared"`，并在 `undo` 该步骤时原子撤销。summary 的 cuts 仍列左帧。区间只列至少一侧落在窗口内的切镜，摘要和查询默认最多列 12 对，cutCount 给出总数。仅有一侧时，详细相机观测的 partialCuts 标出左帧号。两态均受保护。
- 相机切镜不参与跨切斜率判断。右帧速度与加速度为 null，下一帧也不借用切前速度计算加速度。boundaryImpacts 仍列编辑端点可能波及的邻段。骨骼和表情继续沿各自轨道采样。独立 observe 命令只按显式切镜计算。
- 策略参考 policy.json。range 固定单根骨，不含镜头或表情。targets 只允许不相邻、有前后实体邻键的反转键，前后邻键都须在授权窗内。keep 指定绝对保护帧，跨帧动作可列出整段。单帧突变与切镜两态自动保护。重叠锁或保护帧、IK 或附加变形、物理、外部亲、含复合旋转的骨轨会拒绝。遇到有意的长动作请主动列入 keep。
- maxRounds、maxEdits 分别限制补丁轮数与全部轮次的写键总数，maxDeltaDegrees 相对底稿逐键限制，minGain 要求每轮最小改善量。固定每个目标原有前后键，按时间线性插出参考角。评分为指定目标到该参考的均方根误差，单位度。每个本轮改动键的绝对误差都必须下降。该分数只描述偏离参考的大小。
- points 和 margin 参考 [摄影机](CAMERA.md)。每帧与非切镜半帧检查保护点，候选出现已知遮挡、越过边距或穿墙即拒绝。unknownFrames 列出证据不全的时刻。contacts 每项为 frame 和 [contact 探针](CONTACT.md) probe，原稿先证实接近表面和目标点，再检查脱离、漂移和穿透。plants 每项为 track、start、end 和 tolerance，验证原稿的支撑成立，并检查世界位移、路径和水平滑移。未提供的接触和支撑不作结论。
- 补丁参考 first.json 和 repair.json。audit 填策略审计给出的摘要，rounds 是编辑数组的有序列表。每一项用已有的 track、frame、action 和 values。本版本仅接受 hingeZ 和一个角度值。例如 [{"track":"m7/b1","frame":30,"action":"hingeZ","values":[-14]}] 是一轮。基于首轮的 errors 补第二轮，保留首轮输入，重新预览。即使最终键相同，换策略、换轮次或换底稿也需重新确认。
- 返回的 report.final 为合并后的可手改键。可在已另存工程上用普通 preview 和 apply 继续编辑。普通编辑不执行返修保护检查，若希望沿用保护条件，请回到底稿重新提交完整补丁。对于无改善、超预算、锁冲突、过期或保护退化的补丁，不提交部分轮次。

## 读懂样例证据

normal 和 tall 在相同机位与动作下改变身高和骨长。比较直接手改两个键、单次 [分层编译](LAYERS.md)、按观测修正两轮。三者故意给出不同的角度输入，不能据此推断哪种方法普遍更好。evaluation.json 采用固定的自制件门槛，原生回读均方根误差小于 0.01° 且非目标字节零损伤。人工接受度、返工次数与分钟、运行开销都没有实测，保留为空。负例还要求拒绝把第 59 帧的甩臂抹平。

审片按目标异常、成对切镜、单帧动作、显式保留帧及接触拍选帧。frames 中的 a 和 b 对应同一输入、机位与时间下的底稿和候选，附 compare.json、world.json 和 index.html。同 [compare](README.md) 共用离屏后端和 renderer.json，固定 800 × 600，使用原模型网格、相机、深度和支持的纹理。仅支持同宽高比和可合成的不透明普通附件。外部背景、替代保存灯光、透明或加算附件等情况改用数值。锁定骨的局部字节不变仍可能随父骨发生世界位移。离散证据不保证所有帧间、未标定接触、材质效果、照明、物理或艺术质量。
