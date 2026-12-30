# 手腕轴向不同，怎样把道具交到另一只手

在第 20 帧把附件 8 从角色 7 的手腕交给角色 19，第 23 帧交还。两人手腕朝向不同，原有局部位移和旋转不能直接沿用。工具按同帧仍在旧手的姿态反算新手局部变换，逐帧核对道具和接触点。只编辑已有 PMM 0002 附件键，模型外部亲和骨键均保持原值。需要同时编排走位和视线时可参考[双人交接](HANDOFF.md)。

## 先看半帧损失，再决定是否保存

按 [PMM 构建说明](README.md) 准备命令，用新目录生成两套自制样例。

~~~powershell
$p = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/grip.py $p grip-result
$d = 'grip-result/middle'
$b = "$d/take.ydlp"
$q = "$d/request.json"
$review = dotnet $p grip-preview $b $q | ConvertFrom-Json
$review.report.changes | Format-List
$review.report.evidence.halfFrames | Format-Table
$review.report.evidence.transfer
$review.report.evidence.handback
~~~

**只适合按整数帧播放和检查。** 当前播放适配器离散切换亲骨，却线性插值局部平移和欧拉角。即使保护键紧邻，19.5 帧仍在旧手上，局部变换已经变了。换回前也可能偏离。halfFrames 给出相对原件的位移和角度损失。需要慢放、运动模糊或连续接触时，请先判断这些损失是否可接受。未检查时刻没有连续性保证。确认后另存。

~~~powershell
dotnet $p grip-apply $b $q $review.token "$d/copy.ydlp"
dotnet $p export "$d/copy.ydlp" "$d/copy.pmm"
dotnet $p inspect "$d/copy.pmm" 932
dotnet $p undo "$d/copy.ydlp" $review.token "$d/restored.ydlp"
~~~

## 授权和取样

- 导入时 scope.actor 选接手者，tracks 包含接手骨，accessories 明确列入目标附件。用 info 的 revision 和 dependencies 摘要绑定工程与两份模型。from 和 to 各给 actor、bone、modelSha256、point 和 surface。bone 是 PMM 名称表编号。point 为相对该骨的接触点，surface 为 .x 网格局部接触点。两者都用三元数组。两人可抓住不同位置。
- accessory 是存储编号。frames 按顺序列出连续现有键，如 [20,21,22]。必须有紧邻的前一保护键。end 为下一个未改的原手附件键，必须紧邻最后一个改键，且后面还要有一帧供核对速度。若编辑到末键，end 为工程末帧加一，末键一直持有到片尾。参见 grip-result/tail，单改第 20 帧后复核到第 75 帧。
- 两端保护键及其间所有受影响帧须在选区内，附件锁与此区间相交即拒绝。maxFrames 至少覆盖完整工程整数帧数。integerFramesOnly 必须为 true。预览和应用都重新检查原件、依赖与绑定，输出仅写新文件。
- 计算方式遵循当前播放适配器的行向量约定。原世界变换乘新亲骨世界逆矩阵，去掉统一缩放后按 Z、X、Y 顺序反解弧度，选靠近前键的等价欧拉分支。奇异轴、无效尺度、需物理接管、隐藏、丢失接触、缺少保护键或超差均拒绝。每个获准的键只写亲角色、亲骨和六个局部通道。
- report.hold 是左闭右开的新手持有段，interpolationStart 和 interpolationEnd 是受影响的连续区间边界，changes 也逐键列出这两个边界。poses 对比原件和原生副本的整数帧姿态、速度和角速度，交接点两手都要对上指定抓点且靠近实际表面。transfer 和 handback 比较同帧姿态以及进出速度。距离和每帧位移差上限 0.0001，角差和每帧角速度差上限 0.001 度。不验证手指压力、最终遮挡或其他播放器的插值策略。
- 后续可用普通 preview 和 apply 手改接手骨，再按当前版本 undo。手改会改变接触关系，需重新观测。
