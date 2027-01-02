# 镜头快照与连续性

混合码页工程的附件和绑定名按[逐字段解码](READBACK.md)显示。旧快照若含按原单一码页生成的标签，验证时会重算旧版完整快照和摘要。新快照使用修正后的标签，跨版本比较时请从两个工程重新生成配套快照和接缝请求。

在已有 PMM 工程上，把场次、角色身份、未完成动作、锁与实测状态放在一份只读 JSON 里。下一镜可以拿首帧和上一镜尾帧对照。需要改戏时，先核对这个版本，再在镜内已有键上重编，另存工程。

## 从双人样例开始

按 [PMM 构建说明](README.md) 准备命令，在仓库根运行。样例用新的输出目录，会生成自制 PMX、挂件、贴图、原始 PMM、工程、各镜头的请求与报告。

~~~powershell
$cli = "Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll"
$d = "continuity-result"
python -B sample/continuity.py $cli $d
$project = "$d/rig/native.ydlp"
dotnet $cli snapshot $project "$d/left-request.json"
dotnet $cli continuity $project "$d/left.json" $project "$d/right.json" "$d/ordinary-seam.json"
dotnet $cli continuity $project "$d/whole.json" $project "$d/whole.json" "$d/loop-seam.json"
python -B sample/snapshot_state.py $cli snapshot-state-result
~~~

`sample/snapshot_state.py` 额外构造纯运动学与带 PMX 2.0 刚体/弹簧关节/`DeformAfterPhysics` 骨骼的自制模型，覆盖下文全部可选 `audit`、物理分离、起跳/循环接缝、保持漂移归因、自动眨眼冲突、回放等价核对、`includeDiagnostics`、`--pmx-map` 外挂模型与 MCP `--director` `snapshot` 对齐测试。

snapshot 只向标准输出写 UTF-8 JSON。保存输出时使用 UTF-8。下例由 Python 保留原始字节，并拒绝覆盖已存在的报告。

~~~powershell
python -B -c "import subprocess,sys; data=subprocess.check_output(sys.argv[2:]); open(sys.argv[1],'xb').write(data)" "$d/captured.json" dotnet $cli snapshot $project "$d/left-request.json"
~~~

## 记录一镜

从生成的 left-request.json 复制请求。用 info 获取 revision 和 dependencies 中对应 PMX 的摘要。更换素材、角色映射、时间窗或编辑历史后重新生成。不要手改已生成的报告。

- scene 是场次，name 是镜头，summary 是创作摘要。pending 是留给下一镜的未完成意图数组。start、end 是整数帧的半开区间，采样 30 帧/秒，尾帧为 end 减一。prerollStart 为本次复核的预滚起点，从 0 到 start。
- cast 必须完整覆盖模型。每项 id 为创作者指定的稳定角色名，actor 为 PMM 模型编号，modelSha256 与实际 PMX 绑定。即使两人同模型同名也须给出不同 id。跨镜要求角色、编号、模型摘要、骨骼与表情绑定、道具编号与文件摘要匹配。目前不自动改映射。
- 可指定 center 骨作为重心代理、gaze 骨的局部 +Z 作为视线代理。contacts 按[接触观测](CONTACT.md)指定局部点与目标。未指定的代理为 null，空接触列表表示未观测。没有实际质量分布、地面反力或注意力证据。
- plants 是创作者声明的支撑区间，每项含 track、start、end 和 tolerance。区间须在镜内。每个整数帧测量世界骨点到落地起点的三维距离，超过容差的第一帧记作 firstDrift，另报峰值和累计路径。whole.json 的 [100,241) 在 240 帧仍保持，260 帧已抬脚。early.json 中 240 帧的保护键被提前到 200 帧，201 帧开始漂移。
- eyeTracks 列明本角色互斥的闭眼、眨眼、笑眼、左右单眼等表情轨。blinkTrack 指明允许自动眨眼的唯一轨，须包含在 eyeTracks 中。未声明的语义冲突无法推断。

## 读快照

最外层 format 为 YDL-Shot/1，digest 绑定整个 snapshot。scope 是工程当前选区、锁和切镜。identity 保留角色、轨道绑定和挂件身份。head、tail 为从第 0 帧连续求值的首尾实测。

- world 记录 PMM 绑定骨、挂件和相机的世界位置及 xyzw 四元数。bindings 记录角色可见性、IK、外部亲槽与对象、挂件亲骨和缩放以及相机挂载。proxies 以稳定角色名索引。expressions 按轨道给出权重、前一键（含当前帧）、后一键和连续等权保持段。holdFrom 与 holdThrough 均为空表示未确认保持，仅后者为空表示末键后保持。
- entryStep 是首帧到下一帧，exitStep 是倒数第二帧到尾帧。velocity 为每帧世界位移向量，spin 为每帧最短旋转角向量，单位度。单帧镜头没有速度证据。
- replay 对首尾分别比较从头、直接 Seek、从 prerollStart 连续预滚三种实测状态的摘要，包含头发、裙摆对应的已绑定骨和道具变换。这里只复算运动轨，recoverableCheckpoint 为 false，physicsPreroll 未知。没有存储物理历史，不能恢复头发、布料或道具模拟。未启用下方只读运动学回退时，需要物理模拟的工程仍由原播放器门控拒绝。

## 可选快照审计（`audit`）

在 `snapshot` 请求或 MCP `--director` `snapshot` 工具参数中省略 `audit` 时，输出键集合与 `digest` 与旧版完全一致。传入 `audit` 对象后，可按需附带以下只读诊断节（未开启或为 `null` 的字段不写入 JSON，全部字段纳入 `digest` 校验）：

- **确定性状态与物理参考分离**：`includeStateSummary`（默认 `true`）输出 `deterministicState`，汇总 `headFrame`/`tailFrame`、`fps`（30）、各角色世界位姿、首尾线速度/角速度与尾帧峰值、重心代理（`centerOfMassProxy.kind` 固定为 `bone-point-proxy`，`isTrueMassCenter` 恒为 `false`，未声明 `center` 时 `status` 为 `unknown`）、支撑足与接触状态（`supportFeet`）、视线（`gaze`）、表情权重与最近键/前后键/保持区间（`morphs`）、模型外部亲挂载与挂件绑定（`opMounts`）、相机位姿/镜头/硬切边界（`hardCutBoundaries` 含 `headIsHardCut`、`tailIsHardCut`、`cutsInShot`、`adjacentCuts`、`cameraCutKeyFrames`；其中 `cutsInShot` 覆盖 `[headFrame, tailFrame]` 内声明的切镜——含同时出现在 `adjacentCuts` 的尾边界切镜 `tail -> tail+1`，而 `cameraCutKeyFrames` 仅报 `[headFrame, tailFrame]` 内部的连续相邻相机键对 `(f, f+1)`）以及未完成意图与锁（`unfinishedMotionIntent`）。
- **`physicsSummary` 与 `allowKinematicWithoutPhysics`**：`includePhysicsSummary`（默认 `true`）只读统计 PMX 刚体（静态/动态）、`SpringDof6` 关节、软体、`DeformAfterPhysics` 骨骼、物理驱动骨、PMM `PhysicsDisabled` 键与重力设置，并给出 `recommendedPrerollFrames`（无物理元素为 `0`，常规刚体/关节为 `60`，大规模动态刚体/关节/软体为 `90`）和 `recommendedPrerollRange`（标注 `sufficientForRequestedPreroll` 与 `truncatedAtFrameZero`）。`referenceOnly` 恒为 `true`、`recoverableCheckpoint` 与 `physicsSimulated` 恒为 `false`，并明确列出未模拟物理项（`unknown`）。当 PMM 的 `PhysicsSimulationMode != 0` 时，仅当显式设置 `audit.allowKinematicWithoutPhysics: true` 才允许只读 `snapshot`（以及复用该快照的 `continuity` 与 MCP `snapshot`）在内存中以运动学模式求值，同时在 `evidence.warning` 标注未执行刚体模拟；`shot-preview` 与 `shot-apply` 仍严格以 `preview does not simulate physics` 拒绝。
- **起跳 / 0→1 突变与循环接缝**：`startupPop` 检查首帧到下一帧（`isFrameZeroToOne` 标明是否为 0→1，含第三帧时提供加速度参考 `hasAccelerationReference`），返回 `clean`、`pop`、`intentional jump` 或 `unknown`（2 帧镜头缺少第二步加速度参考时，若显式指定了 `velocityBudget` 或 `spinBudget` 且未触发位置/旋转超限，返回 `incomplete: true` 与 `result: "unknown"`；单帧镜头默认 `incomplete: true`、`result: "unknown"`，声明 `intentionalJump: true` 时返回 `result: "intentional jump"`）；`loopSeam` 检查尾帧回接首帧，返回 `clean`、`discontinuous`、`intentional jump` 或单帧 `unknown`。`weightBudget` 在 `startupPop` 与 `loopSeam` 上对称生效：省略（`null`）时仅记录实测 `peakWeightJump` 不判表情超限，显式设为 `0` 时强制零表情跳变。预算字段必须为有限非负数（否则拒收 `invalid budgets`）；设置 `intentionalJump: true` 时必须给出非空 `reason`（否则拒收 `declare seam intent`），并照常保留所有实测 `violations` 与 `offendingTracks`。
- **长保持早期漂移归因**：`includeHoldDiagnostics`（默认 `true`）输出 `holdAudits`，逐项给出 `earlyDrift`、`firstDriftFrame`、`peakDrift`、`peakDriftFrame`、`peakRotationDriftDeg`（可捕获原地纯旋转滑移）、`hasEndGuardKey`、`nonLinearBezier` 与 `cause`（`none`、`missing-pre-hold-key`、`bezier-curve-drift`、`interior-key-change`、`ancestor-or-constraint-motion`）。
- **自动眨眼冲突守卫**：`blinkCandidates` 为 `{track, start, end}` 列表，目标轨须为已声明 `blinkTrack`（否则拒收 `undeclared blink`）且 `shot.start <= start < end <= shot.end - 1`（否则拒收 `invalid blink candidate`）。输出 `blinkAudit`，列出所有声明 `eyeTracks` 的 `busySpans` 以及每个候选的 `blinkOverlap`、`candidateOverlap`、`overlappingCandidates`、`conflicts`（区分 `incoming-transition`、`hold`、`outgoing-transition`、`pulse`）和 `nearestClearMargin`（触及零值锚点且不冲突时为 `0`，该角色镜内无眼部活动时为 `null`）。
- **回放等价审计**：`includePlaybackAudit`（默认 `true`）输出 `playbackAudit`，在首尾帧按 `bones`、`morphs`、`accessories`、`camera` 四个域分别核对从第 0 帧推进（`fromStart`）、直接 `Seek`（`directSeek`）与从 `prerollStart` 预滚（`prerollSeek`）的一致性及最大误差；`physicsChannels` 在纯运动学工程中为 `none`，在含物理元素或开启物理模式的工程中明确报 `unknown (unsimulated physics; preroll required)` 并给出受影响角色、域与建议预滚帧数。
- **外挂 PMX 与 MCP 兼容**：上述 `snapshot` / `continuity` 选项完全支持 `--pmx-map` 外挂模型与 `Ydl.Pmm mcp <project> --director` 的 `snapshot` 工具（零参数 `{}` 保持旧版行为，传入 `audit` 与 CLI 结果一致，错误经严格白名单脱敏且不泄露文件路径）。

## 镜间比较

ordinary-seam.json 的 from 与 to 必须等于两份报告的 digest。命令重开两份工程并重新计算报告，不同修订可比较；篡改含 `audit` 节的快照同样会被 `stale or modified snapshot` 拒绝。continue 和 jump 要求同场次、不同镜头。loop 使用同一个快照对照尾帧和首帧。jump 需填写 reason，所有测量与超限项照常保留。

position 和 angle 是接缝位移、旋转的预算。velocity 和 spin 分别约束接缝一步与前镜末步、后镜首步的差，取两侧较大值。weight 为表情权重差预算。相机镜头参数和绑定变动单列。review 表示有超限或绑定变化，unknown 表示缺少速度或复算不一致，within budgets 仅覆盖已列比较。接触、支撑声明、锁和意图随前后上下文提供，需人工核对。相邻样本按一步比较，跳切的差值不解释为连续运镜。

在接缝请求中设置 `"includeDiagnostics": true` 时，`continuity` 会额外返回 `diagnostics`，包含 `mode`、`intentionalJump`、`isLoop`、`cameraHardCut`、各项峰值跳变、`physicsBoundary`（两侧 `physicsSummary` 且 `recoverableCheckpoint: false`）与 `holdDriftCount`；省略该字段时输出结构与旧版一致。

## 局部重编

patch.json 的 snapshot 字段为目标 digest，edits 使用已有 PMM 编辑数组，blinks 是眨眼峰值列表。示例调整 34 帧笑容，并在 12 帧眨眼。先读预览中的 changes 和 result，再使用同版 token。输出文件必须是工程旁尚不存在的路径。

~~~powershell
$preview = dotnet $cli shot-preview $project "$d/edit.json" "$d/patch.json" | ConvertFrom-Json
$preview.changes
dotnet $cli shot-apply $project "$d/edit.json" "$d/patch.json" $preview.token "$d/rig/local.ydlp"
dotnet $cli undo "$d/rig/local.ydlp" $preview.revision "$d/rig/local-undo.ydlp"
~~~

- 只使用既有内部键，保留首尾姿态与骨骼、道具、相机的首末步，检查插值范围、原有锁、硬切相机键、支撑漂移与复算一致性。眨眼在已有零值键上设峰值 1，前后邻键界定完整作用区间。所有声明的眼部轨在区间端点和内部键都须为零，借助 PMM 表情线性插值覆盖闭眼保持与过渡。拒绝交叠眨眼和从 edits 直接写入声明的眼部轨。
- 预览与确认重算相同输入。成功时把一组编辑追加到普通历史，输出 result 包含新快照。原稿与其他镜头文件保持不变。重开、导出和撤销沿用原命令。摘要用于检查同版输入，不能证明作者身份。
