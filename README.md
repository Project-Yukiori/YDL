# Yukiori Director Language

[创作前后核对原始键与眼位](Pmm/READBACK.md) 从 PMM 编码诊断开始，直接查邻键、局部四元数和入段曲线，再用同帧眼中点复查动作。

[普通命令的结构化结果](CLI_REPORT.md) 可选 `--report-v1`，统一读取执行状态、确认值与错误位置。

[延后笑容和重采样手臂](Pmm/KEYS.md) 直接增删 PMM 的局部骨骼和表情记录。

[本机 MCP 接入](Pmm/MCP.md) 支持按选区观测、预览返修和经人工授权另存。

用四行文本调整一段自制动画。先审阅变化，再决定是否另存。样例包含程序生成的微笑模型与贴图，无需预置模型、GPU 或编辑器。

[已有 PMM 工程调优](Pmm/README.md) 使用独立的 Ydl.Pmm 命令与公开的 Yukiori 固定版本。可先在自制双角色样例上查看同帧动画对照、逐键提案和原工程副本回读。

[VMD 0002 双向交换](VMD.md) 可把动作、表情和镜头导入 YDLP1，继续用 .ydl 局部编辑。Ydl.Pmm 也能从[当前 PMM 工程另导角色或镜头](VMD.md#从当前-pmm-工程另导副本)，原生工程仍使用模板副本流程。

[PMM 重定时](Pmm/TIMING.md) 按速度或目标帧数调整整段表演，检查角色、切镜、附件和音频锚点的时间差，确认后再另存。

[组合表情检查](Pmm/BLEND.md) 在同一姿态下比较单项与叠加位移，定位新增交线和退化面。

[观测动作与模型](Pmm/OBSERVE.md) 按帧窗核对指锁、外部亲跟动和成对切镜，从顶点变形区分同名表情。

[步态与拉扯体检](Pmm/RHYTHM.md) 用自制走路和发力片段对照原速、半速、碎步与支撑期漂移。

[角色与道具的空间关系](Pmm/CONTACT.md) 从骨骼局部点和实际顶点测量到动态三角面的距离，核对接触、穿入与视线偏差。

[摄影机与舞台](Pmm/CAMERA.md) 检查逐帧构图、遮挡射线和机位相交，按关键点试取环绕角度。

[微调接触与视线](Pmm/SOLVE.md) 按授权的局部轴、关节限位和帧窗生成可逐键核对的原生 FK 旋转。

[局部动作库](Pmm/RETARGET.md) 在不同臂长、骨序和单轴方向的角色间复用接触动作，并保留片段来源与用途。

[局部返修与审片](Pmm/FEEDBACK.md) 查询异常、限制候选和轮数，比较同帧动作，再决定是否另存。

[分层导演](Pmm/LAYERS.md) 用 .ydl 编排推拉、表情与骨骼拍点，检查受保护构图，导出可逐键手改的计划。

[双人交接](Pmm/HANDOFF.md) 用一组 .ydl 指令核对走位、握持、切镜和解除，另存后可导出原生 PMM。

[解除模型外部亲](Pmm/DETACH.md) 在已有状态键之间保留世界姿态，逐键检查手腕、子骨和切点。

[附件换手补偿](Pmm/GRIP.md) 在手腕坐标轴不同的情况下保持整数帧世界姿态，标出半帧损失和换回边界。

[跨镜头快照与连续性](Pmm/CONTINUITY.md) 比较前镜尾帧、下一镜起点与循环接缝，再按原锁重编局部表演。

## 搬迁与重开

两种工程都使用 .ydlp 扩展名。打开前先用对应入口的 info 核对类型、版本摘要和资源。误用入口时命令返回错误及另一入口提示，不自动转换格式。

| 格式 | 从仓库根目录执行 | 搬迁范围 |
|---|---|---|
| YDLP1 内嵌包 | `dotnet bin/Release/net10.0/Ydl.dll info result/after.ydlp` | 单包包含资源，重开可用新的 .ydl 脚本继续编辑。若需撤销，另带前版及原脚本 |
| YDL-PMM/1 外部引用 | `dotnet Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll info pmm-result/take.ydlp` | 保留工程、原始 PMM 和项目内依赖的相对位置。外部模型需重新指定。已应用的操作随工程保存 |

两入口都先验证完整性。外部引用缺模板、贴图或文件摘要改变时拒绝使用，不搜索其他目录。原始 PMM 的资源清单可用 [inspect](Pmm/README.md) 读取。模型缺失时用 [assets 和 --pmx](Pmm/RELINK.md) 排查并显式重绑定。两个入口都构建后，可运行下列 [跨入口检查](sample/reopen.py)，使用空闲的输出目录。

```powershell
python -B sample/reopen.py bin/Release/net10.0/Ydl.dll Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll reopen-result
```

## 内嵌包构建和复验

安装 .NET 10 SDK（global.json 指定 10.0.102，允许同功能带的更新补丁）和 Python 3.10+。在项目根目录运行，输出目录 result 必须未占用。

```powershell
dotnet build Ydl.csproj -c Release --disable-build-servers --configfile NuGet.Config
python -B sample/check.py bin/Release/net10.0/Ydl.dll result
```

检查 result/preview.json、before.ydlp、after.ydlp 和 undone.ydlp。测试用已有自制件的改前和改后全包摘要核对未改键、曲线、资源、锁和序列化字节。撤销必须恢复原包。hand.ydl 与 cut.ydl 各含一条合法编辑和一条锁冲突，要求整份拒绝。另查两端预览过期、覆盖原稿、撤销错配和资源损坏。CI 在 Windows 上为 main 推送和拉取请求执行这两条命令。

## 预览内嵌包容量

用 `dotnet $dll info before.ydlp` 查看 `capacity`。预览与确认时，`capacity.before` 和 `capacity.after` 分别给出原包和候选包的占用，`capacity.scriptBytes` 单列本次脚本。每项预算都列出已用量 `used`、上限 `limit` 和余量 `remaining`。以下规则只适用于 YDLP1 内嵌包，YDL-PMM/1 使用单独的工程与模板。

| 字段 | 计算方式 | 上限 |
| --- | --- | --- |
| `sceneBytes` | 场景 JSON 的 UTF-8 字节，包含已有 BOM、空白和换行 | 4,194,304 |
| `manifestBytes` | 规范清单 JSON 的 UTF-8 字节 | 4,194,304 |
| `scriptBytes` | 本次编辑脚本的原始 UTF-8 字节，包含 BOM。未载入脚本时只显示 `scriptLimitBytes` | 4,194,304 |
| `resourceCount` | 清单中的资源条目数 | 4,096 |
| `resourceBytes` | 每条引用的大小之和，相同内容重复计入 | 2,147,483,647 |

`storedResourceBytes` 是按摘要去重后实际写入的资源字节数。`packageBytes` 为去重资源、场景、清单和 77 字节格式开销的合计。脚本单独保存。整包可以超过 4 MiB，各段的剩余空间不能互借。

恰好到上限仍可保存。若预览返回 `result.sceneBytes: used=4194305, limit=4194304`，本次改写后的场景多了一个字节。请缩短改写内容并重新预览。容量通过后仍需通过锁、摘要、版本和新文件名检查。

[双角色长轨示例](sample/capacity.py) 使用独立的整包字节对照，覆盖上限、超一字节、改短后保存重开和逐字节撤销。构建后可用空闲目录复验。

```powershell
$dll = 'bin/Release/net10.0/Ydl.dll'
python -B sample/capacity.py $dll capacity-result
(dotnet $dll info capacity-result/before.ydlp | ConvertFrom-Json).capacity
(dotnet $dll preview capacity-result/before.ydlp capacity-result/shorten.ydl | ConvertFrom-Json).capacity
```

## 手动改戏

[样例脚本](sample/acting.ydl) 先整体延后笑容 15 帧，再把移动后的第 45 帧权重调到 0.85，同帧头部局部 X 轴后乘 6 度，第 75 帧相机有符号距离改为 -9。请在可信本地目录使用空闲文件名。

```powershell
python -B sample/create.py
$dll = 'bin/Release/net10.0/Ydl.dll'
$p = dotnet $dll preview before.ydlp sample/acting.ydl | ConvertFrom-Json
$p.edits | ConvertTo-Json -Depth 8
```

检查每个键的前后值和 possibleImpact。确认后再运行下列命令。apply 重算改前和改后版本，两端都吻合才写新文件。保留旧包和脚本供撤销。CLI 失败返回 1 并在标准错误输出 JSON。

```powershell
dotnet $dll apply before.ydlp sample/acting.ydl $p.revision $p.nextRevision after.ydlp
dotnet $dll show after.ydlp
dotnet $dll undo after.ydlp before.ydlp sample/acting.ydl $p.revision restored.ydlp
```

## 支持范围

[.ydl 版本与用途](SCRIPTS.md) 可在首行声明 `ydl 1 shot`，旧脚本可省略。根编辑器读取 UTF-8 行脚本，空白分词，轨道 ID 区分大小写。未知指令拒绝。shift 按整轨所有键移动，set 只改已有表情键，rotate 只改已有骨骼键，distance 只改已有相机键。时间为零基整数帧，保护区间左闭右开，邻键之间的潜在插值影响也需避开保护区。

根目录的 Ydl 命令对 .ydlp 只接收 YDLP1 内嵌包，清单 v1、场景 v2、30 fps。小端长度、UTF-8 JSON、SHA-256 及按摘要去重的资源块，详见 [样例生成器](sample/create.py)。场景沿用 MMD 左手坐标、Y 向上、模型单位，骨骼为位移和局部四元数 xyzw，相机为目标、欧拉弧度、距离、垂直视角度数。原骨骼四通道和镜头六通道贝塞尔控制点原样保留，表情线性。此工具不求值、不渲染。资源仅校验清单、关联、长度和摘要，按原字节保留，不解析 PMX、贴图或外部引用。拒绝外部包和未知结构。未接入 PMM 或 VMD 转换。

## 内嵌包依赖与升级

实测 Windows、SDK 10.0.102、Python 3.13.10。使用 [.NET 10](https://dotnet.microsoft.com/download/dotnet/10.0) 类库、Windows 文件句柄 API 和 [Python](https://www.python.org/downloads/) 标准库。输入硬链接检查仅在 Windows 启用。NuGet.Config 清空包源，无外部包、源码引用或随附依赖二进制。CI 使用 GitHub 官方 checkout、setup-dotnet 和 setup-python 操作，版本见 [工作流](.github/workflows/verify.yml)。

内嵌包入口可以独立离线构建。PMM 入口另用 [公开依赖与复验说明](Pmm/README.md)，CI 对两个入口分别构建和测试。
