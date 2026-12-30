# 手臂转了，锁住的手指和道具会跟着动吗？

普通已有键补丁可用 `impact project.ydlp edits.json selection.json` 查询局部与世界变化。它复用 `preview` 的选区、邻键、锁、依赖校验和候选字节，只在内存中重建候选。不生成图像、临时工程或保存副本。需要按次[指定外部 PMX](RELINK.md) 的工程仍须在本次命令前逐个给出授权。

从仓库根按 [PMM 构建步骤](README.md) 编译后，用全新的输出目录运行自制样例。样例脚本会生成工程、请求和验证用的另存副本。

~~~powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/patch_impact.py $dll patch-impact-result
$p = 'patch-impact-result/private-take'
$r = dotnet $dll impact "$p/original.ydlp" "$p/patch.json" "$p/window.json" | ConvertFrom-Json
$r.impact.traces | ForEach-Object {
    [pscustomobject]@{ Track=$_.track; Local=$_.local.changed; World=$_.world.changed; PeakFrame=$_.world.distance.frame }
}
~~~

窗口文件示例

~~~json
{"start":25,"end":36,"tracks":["m7/b1","m7/b4","m19/b1","accessory/8"],"detail":false}
~~~

- 每秒 30 帧，逐整数帧独立定位，含 start 不含 end。起点非负，末次采样不能超过任一版本的播放时长。最多 300 帧、64 个不重复目标、4096 个目标帧组合。窗口可延伸到编辑选区以外以核对边界。
- 骨使用 PMM 角色记录编号和骨槽，附件使用 PMM 附件记录编号。同名的 7 和 19 互不代替。查询目标不增加可编辑轨道。直接补丁可包含表情或镜头，但空间查询只接受骨和附件。
- 根级 revision、token、pmIn、pmOut 和 changes 沿用普通预览。changes 标出直接键及插值可能影响的半开区间。确认后仍须显式调用原 apply 命令并给出新文件名。
- traces 中 locks 列原轨道锁。local 是相对 PMX 父骨或当前挂点的求值姿态，根骨和已解除的附件使用世界坐标。父骨无可用绑定或无法求逆时 local 计入 unknown。world 是世界姿态。bindings 列出窗口首帧及父级切换帧，null 表示无可用父槽。骨的父槽描述 PMX 层级，不能据此推断全部求值依赖。
- changed 统计位移超过 0.00001 PMX 单位或旋转超过 0.0001 度的帧数，用以区分浮点求逆残差。distance 和 angle 各自保留未截断的最大值、首次达到的帧及前后证据，零值也保留。detail 为 true 时附逐帧 samples。坐标为 MMD 左手系，Y 向上，旋转为单位四元数 xyzw。附件比较原点和方向，不量测网格表面。
- 样例第 30 帧改动角色 7 的手臂。肩原地转向，手指局部锁仍生效，世界位置随父骨移动。附件在 32 帧换到角色 19，34 帧解除。世界位移本身不能证明改写过局部键。
- 结果只覆盖列出的目标和采样帧。沿用播放求值，物理模拟工程拒绝。未分析帧间运动、遮挡、可见性、碰撞、画面或创作意图。失败时检查工程依赖、授权、普通 preview 与窗口参数。
