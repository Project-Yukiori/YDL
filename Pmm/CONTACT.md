# 角色与道具的空间关系

[微调接触与视线](SOLVE.md) 按授权的局部轴、关节限位和帧窗生成可逐键核对的原生 FK 旋转。

按 [PMM 入口](README.md) 构建，使用新输出目录运行自制样本。包含两位同名角色、一张桌面和一件跟随手腕的握持物。

```powershell
$cli = "Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll"
python -B sample/contact.py $cli contact-result
dotnet $cli observe contact-result/rig/scene.ydlp contact-result/summary-request.json
dotnet $cli observe contact-result/rig/scene.ydlp contact-result/hands-request.json
```

脚本用 `contact-sample 新文件.pmm` 生成 PMM，复用自制 Twin 的 PMX 与白贴图，另生成两个 .x。命令独立生成的 PMM 需配套这些文件。观测只读，未传 contact 时保留 [原有输出](OBSERVE.md)。

## 从一个探测点开始

```json
{
  "actor":7, "tracks":["m7/b3"], "start":0, "end":13,
  "verifyFrames":[0,4,8,12], "detail":true,
  "contact":{
    "source":"m7/b3", "point":[0,-0.56,-0.19], "axis":[0,-1,0],
    "accessory":2, "targetPoint":[0,0,0], "vertex":72, "tolerance":0.00001
  }
}
```

- source 必须是当前角色已选骨轨。point 为其局部位置，axis 为从此点出发的非零局部方向。用于视线时应自行选取眼或头的适当轴。vertex 是可选的当前角色 PMX 顶点编号，从 0 开始。独立采样该顶点，不假定它恰好在锚点，也不要求它只受该骨控制。
- accessory 选 PMM 存储的附件编号。也可删去该项，改用 `"targetBone":"m19/b3"` 指定另一角色。两者只选一个。targetPoint 在所选骨或 .x 道具的模型空间中，用于方向和两锚点误差。最近面搜索覆盖整个目标网格，未限定到某个骨、材质或身体部位，需核实命中面。
- 时间窗左闭右开，每秒 30 帧。tolerance 是创作者在模型单位下设置的非负接触带。未换算实际长度。可和 rhythm 一起请求，结果中 observation 保留原观测、版本、锁与时间坐标，contact 给出本次探测，rhythm 为可选节奏分析。

## 读报告

先查 contact.anchor 和 contact.vertex 的统计。measured 是取得有效三角面距离的帧数，near 是落入接触带的帧数，penetrating 是确认深入内部且超过接触带的帧数，unknownInterior 是不能判定内外的帧数。查看 nearest、farthest、deepest 和视线最接近目标的 aligned 帧。selected 保留 verifyFrames 选定的观测，observation.verified 逐帧核对连续推进与新建播放器独立 Seek，包括命中三角形和距离。detail 启用后 samples 输出每一帧。

- anchor、target 和 axis 分别为世界锚点、目标点和世界单位方向。offset 是目标减源，localOffset 是这项差值在源骨局部空间的表达。range 表示两锚点间距。gazeDegrees 是指定轴与目标方向间夹角，重合时为空。视线角不能确认遮挡情况或实际注视。
- anchorHit 属于锚点代理。vertexHit 从当前帧已蒙皮的源顶点求到目标面的最近点，属于采样几何证据。face 给出目标内的三角序号、三个索引及世界坐标，closest 为最近点。距离用三角形内部投影或三条线段的最近点计算。distance 为非负值，nearSurface 表示不大于指定容差。
- 仅对可确认的闭合凸体给出 signedDistance 和 penetrating。内部距离为负，外部为正，接触带内不计穿入。检查全部有向边成对、面朝向一致、各面支撑全部顶点及非零厚度。模型三角形沿用发布索引，.x 读取器会展开顶点，按变换前完全相同的位置重新连接。几何判定使用与模型范围成比例的浮点保护。开口、非凸、退化或方向不一致时保守留空。退化面不参与最近点计算，未发布或无有效面时命中为空。穿入帧数为零时仍需核对未知数。
- 角色目标从 Yukiori 当前发布的变形表面按显示状态和绘制顺序提取。道具使用公开 .x 读取器和 PMM 附件采样，应用模型文件框架变换、附件比例乘 10、Z/X/Y 旋转、平移与父骨当帧世界矩阵。遇到读取器忽略的 .x 数据块会拒绝。可见开关关闭的目标仍可算锚点方向，表面留空。

## 样本对照

- table.json 第 0、4、8 帧，探测距桌面分别为 +0.25、0、−0.25。proxy.json 的腕骨原点与掌缘顶点给出不同结果。
- hands.json 与 lean.json 对照双方手腕。第 16 至 20 帧掌缘相接，第 24 帧一方后仰，锁定的手腕局部姿态保持，但手部世界点分离。Twin 网格开口，不能据此判断握紧程度。
- left.json 和 right.json 在第 28 至 36 帧对照共同握持。道具跟随角色 7 的腕骨，两名角色的指定顶点分别位于相反两侧。look.json 在第 36 至 40 帧逐步转向另一角色。mouth.json 固定双方骨骼锚点，用笑容变形改变最近三角面。
- hole.json 删去桌面顶盖，broken.json 让一个角色面退化。两者都保留可测的最近面，内部状态未知。

当前仅做离散帧的点对面测量。未覆盖全网格对撞、帧间连续碰撞、材质透明度、镜头可见性、物理反力或外部播放器一致性。凸性检查在最坏情况下逐面检查所有顶点，复杂模型宜先缩小时间窗。
