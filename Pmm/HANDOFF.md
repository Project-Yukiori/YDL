# 双人交接

用一个已有双人 PMM 完成一组拍点。交出方递出道具，接收方走到预定位置、看向道具，切镜后双方共同抓握，换亲骨并抬眼对视。求解和检查仅覆盖下列授权范围。

根骨到位或腕部伸出已达到指定 X 时，仍核验轨道授权、插值影响范围、锁和输入精度。预览与历史只记录实际改动。如果视线及其过渡也已就绪，可单独切换附件亲骨。普通编辑仍拒绝重复写入相同值。

生成视线缓动时，以实际写入 PMM 的单精度四元数回读角为端点。已达目标的视线先校验原过渡。对于旧版用未舍入端点生成的过渡，仅在能找到一个端点逐帧精确复现整段四元数时保留该段。真正改变端点的人工覆盖会重新计算对应过渡并再次核锁。样例还验证第 24 帧换亲、第 26 帧对视时，原结果只恢复附件亲模型号后再次执行，不会重写眼轨。

## 复跑与人工覆盖

从仓库根按 [构建说明](README.md) 准备 Ydl.Pmm。自制样例不需要外部资产。

~~~powershell
$cli = "Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll"
python -B sample/handoff.py $cli handoff-result
$d = "handoff-result/base"
$book = "$d/source.ydlp"
$snap = "$d/snapshot.json"
dotnet $cli handoff-preview $book $snap "$d/give.ydl"
~~~

原始脚本使用 [镜头快照](CONTINUITY.md) 中的稳定角色名，可先写[用途声明](../SCRIPTS.md) `ydl 1 handoff`，正文第一行填该报告的 digest。handoff-preview 校验修订、角色与附件绑定并复算快照。样例生成的 give.ydl 形如

~~~text
snapshot <digest>
give river 3 -0.2
receive cloud 3 0.2 -1.795
transfer 8 20
arrive 0 18 3
cut 19
release-op 6
meet 24
~~~

逐一核对 changes 中的轨道、帧、值、字节偏移和半开影响窗口，以及 evidence 中的世界误差与遮挡。样例 manual.ydl 在末尾追加了 `override-gaze 18 46.3973`，将接收方第 18 帧的局部 Z 角从约 46.397179° 改成 46.3973°。同一轨的过渡随之重算。下列示例先显示新的变更，确认后使用本次 token 另存。

~~~powershell
$p = dotnet $cli handoff-preview $book $snap "$d/manual.ydl" | ConvertFrom-Json
$p.changes
$p.evidence
~~~

~~~powershell
dotnet $cli handoff-apply $book $snap "$d/manual.ydl" $p.token "$d/reviewed.ydlp"
dotnet $cli export "$d/reviewed.ydlp" "$d/reviewed.pmm"
dotnet $cli undo "$d/reviewed.ydlp" $p.nextRevision "$d/restore.ydlp"
~~~

输出路径须不存在。确认时重做相同核验。新工程保留一条原生交接历史，旧的编辑和重定时历史仍可读。撤销用新修订。应用后应重新生成快照。

## 拍型与局部授权

这是固定相对拍点的指令组，按上列顺序逐行解析，整数帧从零开始。T 为 transfer 指定的帧号，示例取 20。later 子目录把整组移到 T=21，输入键、切镜和解除键也须一起对齐。

| 行 | 含义 |
|---|---|
| give、receive | 角色名、PMM 腕骨槽号、握点 X。receive 最后一项为 T 帧腕骨局部 X 位移键值。两握点不同。 |
| transfer | 附件索引与 T。切换该附件最后一个已有键的亲骨，持续至工程末尾。 |
| arrive | 接收方根骨槽号、T−2、局部 X 位移键值。仅改已有键，报告前一步的世界位移。 |
| cut | T−1 为已确认硬切左态，T 为右态。两态必须已在工程的 cuts 里登记。 |
| release-op | 交出方外部亲子骨槽号。T 帧须已有从接收方解除的模型状态键。 |
| meet | 已有相互对视的帧号 M，至少 T+2。 |
| override-gaze | 可选，每个观察拍最多覆盖一次。依次填写 T−2 或 T−1 和绝对局部 Z 角度。 |

快照需覆盖 T−6 至工程末尾。原工程的 scope.actor 必须是接收方，tracks 授权根、腕、注视骨，另用 accessories 数组授权附件索引。没有该字段的旧工程没有换亲骨权限。接收方注视轨须从 T−6 至 M 逐帧有键。根骨和腕骨的原始插值邻域须落在选区及镜头内。局部键锁和 accessory/索引 的任一影响区锁均会阻止写入。父骨运动仍会影响局部锁定的手指世界位置。

## 实测与限制

- 两人注视骨来自 cast.gaze。使用侧面表演约定，交出方局部 +X、接收方局部 −X 表示视线，接收方按局部 Z 单轴求解，观察拍角度限 ±90°。T−2、T−1 看向道具原点，前后逐帧用三次缓入缓出连接原始 T−6 与 M 的角度。在 M 用两人的世界骨位置核对视。没有自动选眼骨或改交出方。
- T−1、T、T+1 三个整数帧核同帧双人接触。握点在各腕和道具局部采用相同坐标 (X,0,−0.3)，需与实际附件三角面接近。相机用道具局部 (0,0,−0.31) 的正面标记检查画幅及遮挡。适合样例的正面握把布局。手指压力、全程可见性、实际眼神与表演质量需人工判断。
- 附件亲骨使用 PMM 附件键。只写两项父索引，保留局部平移、旋转与缩放。固定非退化局部变换下，前后亲骨在 T 的世界刚体变换须在预算内一致，双手可以用不同接触点。若需补偿局部键，改动会影响前一附件键至 T 之间的插值，当前入口报告该区间并拒绝。尚不生成补偿键或中段二次换手。
- 模型 OP 使用独立的模型状态轨。只读核对已有解除，以内存副本在 T 保留旧父后的世界姿态作参考，原生 OP 记录保持不变。两种接缝都比较 T−1→T 与 T→T+1 的平移及角速度。位置、接触及每帧位移差预算为 0.0001 模型单位，角误差与每帧转角差预算为 0.001°。不外推采样间运动、物理或最终成片。
