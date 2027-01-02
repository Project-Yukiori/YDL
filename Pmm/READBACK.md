# 修改前后核对表演

先按[入口](README.md)构建 Ydl.Pmm。在可信本地目录使用新文件名。下例用[合成练习](../sample/authoring_readback.py)生成两个可复查的版本。练习只改变第 10 帧手部局部旋转，保留邻键、表情和相机。换自己的工程时用实际轨道编号，跳过生成步骤。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
python -B sample/authoring_readback.py $dll study
Set-Location study
$dll = '../Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
dotnet $dll assets scene.pmm auto
dotnet $dll inspect scene.pmm auto
```

## 先看编码和轨道

`assets`、`bindings`、`inspect`、`import` 和原生 `keys` 的 PMM 0002 码页可以是 `auto`、`932` 或 `936`。检查模型名、骨骼、表情、附件及资源引用各字段至首个 NUL 的字节，不用文件是否存在或字形猜测。保留原始字节和指纹。输出 `encoding.codePage` 是所用页，失败时可指示唯一有效候选。

| encoding.status | 怎样处理 |
|---|---|
| unique | 只有一种明确读法。资源路径要求统一码页，不能用轨道名猜路径。 |
| equivalent | 两页文字相同。自动模式以 932 记录当前读取，无法据此推断来源。 |
| ambiguous | 路径无法定页，某个字段有两种不同读法。即使别的名称只能用一页读出，也可能是单独回退。自动模式失败，核对原编辑器区域设置、可信文件名和 `bindings` 的候选后显式指定。指定页仍会标记歧义。 |
| mixed | 名称按字段使用了不同码页。若无法确定主码页，自动模式停止。只有资源路径会限制显式选择。模型、附件、骨骼、表情的名称可以单独回退。按来源显式指定并用 `bindings` 核对唯一匹配。`nameFallbacks` 统计选定页下需另一页解读的名称数。 |
| invalid | 单字段在两页都无效，或资源引用无法统一解码。检查损坏或混用编码，向来源索取完整副本。 |

普通模式失败时读 stderr 的 JSON。即使显式指定后命令成功，也先看 `encoding.warning`。例如路径有两种读法而只有 936 能读通所有名称时，`singlePageCandidate` 是 936。先向来源核对文件名，轨道证据不能保证资源路径正确。非空 `invalid932`、`invalid936`、`firstDifference` 是出错或解读不同的字段字节偏移（优先报告资源引用）。结构损坏也会拒绝。仅凭字节不能排除损坏碰巧构成合法文字的情况。导入前检查 `assets` 的文件名和 `inspect.actors` 的轨道。外部模型按[重绑定](RELINK.md)在每次工程命令前传 `--pmx` 或 `--pmx-map`。旧工程重开沿用记录的码页。

## 先问哪一段改变了

假设手在第 10 帧突然翻转。先看这个姿势是否来自已有键，再查它前后的插值。在没有 PMX 的机器上也能运行第一条 `keys`。它只读 PMM 和请求文件。工程版校验依赖并重放历史，读当前版本。两者都不要求预览、可编辑选区或已绑定的父骨。

```powershell
'{"actor":7,"tracks":["m7/b1","m7/f0","camera"],"frame":10,"neighbors":true}' | Set-Content query.json -Encoding utf8
dotnet $dll keys scene.pmm auto query.json
$before = dotnet $dll keys base.ydlp query.json | ConvertFrom-Json
$after = dotnet $dll keys edited.ydlp query.json | ConvertFrom-Json
$before.tracks[0], $after.tracks[0] | ConvertTo-Json -Depth 10
```

- `frame` 只查精确键。可换成 `"start":9,"end":12` 查询 30 fps 的 [9,12)。空数组说明没有键，帧间姿态见 [observe](OBSERVE.md)。省略时间限制取全轨。开启 `neighbors` 时，`previous`、`next` 分别是窗口外最近的两键，缺侧为 null。
- 只给 `actor` 取该角色全部轨道，指定 `tracks` 时允许同时列全局轨。省略角色时可跨角色。轨道与 `inspect.timing.tracks` 一致，含 `m7/b1` 骨骼、`m7/f0` 表情、`m7/state` 可见性、IK 和外亲，以及 `camera`、`light`、`gravity`、`shadow` 和 `accessory/编号`。键保留对象号、原生偏移、链和选中标记。
- `value.translation` 为局部位移，`localQuaternion` 为原始 xyzw，不归一化或翻转符号。比较姿态需考虑 q 和 −q 等价。表情 `weight` 为线性权重。相机 `lookAt` 和带符号 `distance` 用模型单位，`angle` 为 xyz 弧度，`fov` 为度，另看透视开关与父骨。
- 每个 `interpolation` 子数组按 [x1,y1,x2,y2] 保留 0–127 原值。骨骼依次是位移 X、Y、Z 和旋转，相机依次是目标 X、Y、Z、旋转、距离和 FOV。当前键决定进入它的曲线，下一键决定离开它的曲线。练习里第 10 帧的旋转控制点为 [12,13,14,15]，下一键为 [20,20,107,107]。两稿曲线和相邻键相同，先检查四元数的改变。

## 同帧看手和眼睛

```powershell
'{"actor":7,"tracks":["m7/b1","m7/b2"],"start":9,"end":11,"eyeLandmarks":true,"detail":true,"verifyFrames":[10]}' | Set-Content eyes.json -Encoding utf8
foreach ($take in 'base.ydlp','edited.ydlp') {
    $r = dotnet $dll observe $take eyes.json | ConvertFrom-Json
    $r.eyeLandmarks | ConvertTo-Json -Depth 8
    $r.observation.traces | ConvertTo-Json -Depth 10
}
```

按帧对齐手的世界姿态和 `eyeLandmarks.frames`。第 10 帧眼中点 Y 为 12，双眼控制点 Y 为 8。若手要停在视线附近，用两眼中点作高度参考。改稿只旋转手骨时，手骨中心可能完全没动，应再看朝向、指尖或[同帧画面对照](README.md)。`verifyFrames` 也复核眼位的独立跳帧。

角色以 `actor` 和 `modelSha256` 定位。按 PMX 本名和英文名的规范化别名分别找 `leftEye`、`rightEye` 和 `eyeControl`。看 `candidates` 中的 PMX 索引、父索引与 PMM 轨道，别名不能证明模型作者的真实意图。坐标为 MMD 左手系、Y 向上、世界 xyz 模型单位。

- `bound` 直接读同帧运动学骨心。`estimated` 用最近已绑定祖先的世界变换作用于静止偏移，见 `anchorTrack`、`anchorIndex` 和 `restOffset`。中间骨的独立动作、附加变形和 IK 可能造成偏差。
- `missing` 无匹配，`ambiguous` 多候选或名称冲突，`unanchored` 缺少可用祖先。均返回 null。眼中点仅由左右眼求平均，双侧直接读取时为 `derived`，一侧估算即为 `estimated`，缺侧为 `unavailable`。控制骨单列。
- 骨心只作构图参照。眼睑闭合、遮挡、透视与物理后位置仍需查画面。复查可用 [impact](IMPACT.md) 和同帧对照，再决定是否保留改稿。

普通模式输出 UTF-8 JSON。`--report-v1` 下 `keys` 返回逐键值，`observe` 仅返回状态摘要，详见[报告格式](../CLI_REPORT.md)。
