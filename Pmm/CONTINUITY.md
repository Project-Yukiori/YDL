# 镜头快照与连续性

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
~~~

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
- replay 对首尾分别比较从头、直接 Seek、从 prerollStart 连续预滚三种实测状态的摘要，包含头发、裙摆对应的已绑定骨和道具变换。这里只复算运动轨，recoverableCheckpoint 为 false，physicsPreroll 未知。没有存储物理历史，不能恢复头发、布料或道具模拟。需要物理模拟的工程仍由原播放器门控拒绝。

## 镜间比较

ordinary-seam.json 的 from 与 to 必须等于两份报告的 digest。命令重开两份工程并重新计算报告，不同修订可比较。continue 和 jump 要求同场次、不同镜头。loop 使用同一个快照对照尾帧和首帧。jump 需填写 reason，所有测量与超限项照常保留。

position 和 angle 是接缝位移、旋转的预算。velocity 和 spin 分别约束接缝一步与前镜末步、后镜首步的差，取两侧较大值。weight 为表情权重差预算。相机镜头参数和绑定变动单列。review 表示有超限或绑定变化，unknown 表示缺少速度或复算不一致，within budgets 仅覆盖已列比较。接触、支撑声明、锁和意图随前后上下文提供，需人工核对。相邻样本按一步比较，跳切的差值不解释为连续运镜。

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
