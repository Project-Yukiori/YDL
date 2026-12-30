# 检查经过关键帧时的速度变化

两个相邻区间都在每帧移动 0.125 个模型单位，为什么经过第 30 帧时仍有顿挫？[自制双人样例](../sample/seam.py)的左段在末端减速，右段在起点加速。两边平均速度相同，端点速度分别是 0.0625 和 0.1875。先比较原曲线和实际读数，再决定是否有必要改动。

按[构建说明](README.md)准备命令。用空目录运行样例。以下检查只读原工程。

~~~powershell
$p = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/seam.py $p seam-result
$d = 'seam-result'
$b = "$d/twins.ydlp"
$r = dotnet $p seam $b "$d/arm-request.json" | ConvertFrom-Json
$r.joints | Format-Table frame,tangentJump,stepJump,keep
$r.proposal.changes
$r.proposal.rows | Format-Table
~~~

在自己的工程上，用 info 的 revision 和导入时选定的角色编号、轨道填写请求。省略 goal 时只检查，不生成建议。参数值是示例，按原动作和创作意图设置。

~~~json
{
  "revision":"替换为当前工程版本",
  "actor":7, "track":"m7/b1", "start":25, "end":36,
  "goal":{
    "frame":30, "velocity":0.125, "tolerance":0.00001,
    "maxSpeed":0.4, "maxDeviation":0.5, "maxEdgeChange":0.25, "maxSamples":100
  }
}
~~~

## 读数与范围

- [start,end) 选取要检查的已有内部键。诊断可以引用窗口外的相邻键。申请建议时，目标键与两端邻键都必须在窗口内。仅支持 PMM 0002 的骨骼局部 X 位移 curveX 和独立相机的带符号距离 easeDistance。镜头示例见 push-request.json。跟随亲骨的原始距离不代表实际推拉。未推断世界运动、IK、外部亲、物理、遮挡、画面或意图。使用[外部 PMX](RELINK.md) 时每次调用仍须显式提供 `--pmx` 前缀。
- left 和 right 给出起止帧、时长 frames、端值、平均速度 mean 和右端键保存的原生 controls，顺序为 X1、Y1、X2、Y2。tangent 是端点数学切线，step 是 Yukiori 在接缝前后各一帧的实际差分。两者单位均为模型单位每帧，保留方向。tangentJump 和 stepJump 均为右减左。旧 diagnose 的平均斜率与线性残差仍可使用。
- 左切线为段均速乘 (127−Y2)/(127−X2)，右切线为段均速乘 Y1/X1。控制点与端点重合时，取下一个不重合点的方向。竖直且非恒值时切线记为 null。相邻相机键按切镜处理，保留离散差值，不计算跨切镜切线。相邻骨键只有一步证据。keep 提示原样保留的原因，空值不表示应该修改。
- 保持、反转、急起或停顿、奇异端点、相邻帧、跨越或触及已声明的硬切两态和不独立的镜头都不生成建议。即使数值不连续，也可能是刻意动作。只有确定要匹配速度的键才填写 goal。需要保护其他动作时请在导入选区设置锁。

## 审阅和确认

建议保留时间控制点与远端控制点，只按目标带符号速度反求两侧近端纵坐标。四舍五入到 0 至 127 的整数后，按正式补丁规则检查锁、键身份和影响范围，重读候选 PMM。只允许两侧切线和逐帧速度都在 tolerance 内，两种速度差和最坏目标误差均须严格减小。对已匹配的接缝不作微调。无法表达、无改善或超预算时保留原件。

检查两个区间的所有整数帧及半帧，含两端，每个采样时刻计一次 maxSamples。maxSpeed 约束原稿与候选的半帧差分速度绝对值以及接缝两侧切线。maxDeviation 约束最大位置偏移。maxEdgeChange 约束两段最外侧各一个整帧步长的变化。三个键的数值均须保持。未采样时刻不保证连续速度上限。

建议本身不会保存。核对 edits、changes、next、rows 及影响范围后，把 edits 数组送入原有 preview。只在工程版本和候选摘要均与所审建议相同时使用正式令牌。以下文件名需空闲。

~~~powershell
if (-not $r.proposal.edits) { throw '没有可应用的建议' }
$plan = "$d/reviewed.json"
ConvertTo-Json -InputObject @($r.proposal.edits) -Depth 8 | Out-File $plan -Encoding utf8 -NoClobber
$v = dotnet $p preview $b $plan | ConvertFrom-Json
if ($v.revision -ne $r.revision -or $v.pmOut -ne $r.proposal.pmOut) { throw '请重新检查建议' }
$v.changes
~~~

确认后另存并回读，或撤销这一步。

~~~powershell
dotnet $p apply $b $plan $v.token "$d/accepted.ydlp"
dotnet $p export "$d/accepted.ydlp" "$d/accepted.pmm"
dotnet $p inspect "$d/accepted.pmm" 932
dotnet $p undo "$d/accepted.ydlp" $v.token "$d/reverted.ydlp"
~~~
