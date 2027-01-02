# 变速时核对表情过渡

用 `retime-expression project.ydlp timing.json query.json` 在确认变速前核对权重。它调用正式变速候选和同一表情求值器，不写工程、临时副本或图片。局部和全局速度、切镜、锁与逐次外部 PMX 选择均沿用[变速规则](TIMING.md)。普通预览不变。

按[构建说明](README.md#从公开源码构建)编译后，在仓库根目录运行。自制样例脚本需要新目录，会另存副本用于交叉验证。

~~~powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/timing_expression.py $dll timing-expression-result
$p = 'timing-expression-result/private-eyes'
$r = dotnet $dll retime-expression "$p/book.ydlp" "$p/stretch.json" "$p/stretch-query.json" | ConvertFrom-Json
$r.expression.together.after
$r.expression.together.activeInserted
~~~

例如，作者想检查笑容权重落在 0.28 到 0.31 之间且单眼动作至少达到 0.4 的时刻。角色编号来自 PMM 记录，轨道按角色与表情槽定位。数值只适用于这次检查。

~~~json
{
  "actor": 7,
  "conditions": [
    {"track":"m7/f0","min":0.28,"max":0.31},
    {"track":"m7/f3","min":0.4,"max":1}
  ],
  "basis":"mapped",
  "before":{"start":18,"end":50},
  "after":{"start":90,"end":250},
  "detail":false
}
~~~

每秒 30 帧，两个窗口都包含 start、不含 end，必须在各自工程时长以内。每侧最多 2048 帧。为分辨窗外来源与真正的插入帧，原工程从第 0 帧到最后一帧最多共 100 万帧。每次可选同一角色 1 至 8 条不同轨道，显式给出 0 至 1 的闭区间。detail 为 true 时逐帧返回两侧权重数组，顺序对应 conditions，同时返回映射配对、来源数、舍入误差分数和切镜调整帧数。

## 如何读结果

- `revision`、`token`、`pmIn`、`pmOut` 与普通预览对应。另存仍用正式 retime-apply。两侧事件证据在 tracks 的 beforeKeys 和 afterKeys，含相邻键、记录编号与帧、权重。未移动的轨也照常采样。
- tracks 中 activity 分别报告单项，together 表示全部条件同时成立。before、after 的每段 [start,end) 为窗内连续命中，保持帧数是 end 减 start。first、last 是首末命中点，previous、next 是邻点。enter 是观察到的不满足转为满足的帧，leave 是首次退出的帧。若延伸到窗口外或工程边缘而没有足够证据，相应值为 null。即使只看摘要也会检查窗口内每个整数帧。
- `absolute` 要求窗口相同，比较相同帧号。两侧各仅一段且进入均有证据时，onsetShift 为候选进入帧减原进入帧，负值表示该窗口内更早进入。多段或无法确认时为 null。
- `mapped` 按正式映射配对两个窗口中的帧，不按下标对齐。每条轨的 peak 给出绝对权重差最大的配对及有符号差值。gained 和 lost 以原帧号列出配对中从不满足到满足及反方向的区间。firstGain 和 firstLoss 可回查首对证据。无配对时 paired 为 0，不能推断一致。
- coverage 独立描述变速映射。shared 是多个原帧共用的目标区间，reversals 记录原帧顺序中目标帧倒退的位置。unpaired 是无法映射的原帧，outsideTargetWindow 是落到目标窗外的原帧。outsideSourceWindow 的目标只有原窗外的来源。inserted 没有任何原整数帧来源。activeInserted 单列这些帧中的命中，不把插入当作对齐偏差。
- 自制五倍时长样例在第 203 帧同时命中，对应原时间 40.6 帧，两侧原整数帧均未命中。只能说明新增整数采样看到了重叠。权重不能证明画面可见、网格效果、帧间状态或创作意图，也不会自动判为冲突。
