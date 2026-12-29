# Yukiori Director Language

用四行文本调整一段自制动画。先审阅变化，再决定是否另存。样例包含程序生成的微笑模型与贴图，无需预置模型、GPU 或编辑器。

## 构建和复验

安装 .NET 10 SDK（global.json 指定 10.0.102，允许同功能带的更新补丁）和 Python 3.10+。在项目根目录运行，输出目录 result 必须未占用。

```powershell
dotnet build Ydl.csproj -c Release --disable-build-servers --configfile NuGet.Config
python -B sample/check.py bin/Release/net10.0/Ydl.dll result
```

检查 result/preview.json、before.ydlp、after.ydlp 和 undone.ydlp。测试用已有自制件的改前和改后全包摘要核对未改键、曲线、资源、锁和序列化字节。撤销必须恢复原包。hand.ydl 与 cut.ydl 各含一条合法编辑和一条锁冲突，要求整份拒绝。另查两端预览过期、覆盖原稿、撤销错配和资源损坏。CI 在 Windows 上为 main 推送和拉取请求执行这两条命令。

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

.ydl 沿用无版本头的 UTF-8 行脚本，空白分词，轨道 ID 区分大小写。未知指令拒绝。shift 按整轨所有键移动，set 只改已有表情键，rotate 只改已有骨骼键，distance 只改已有相机键。时间为零基整数帧，保护区间左闭右开，邻键之间的潜在插值影响也需避开保护区。

.ydlp 只接收 YDLP1 内嵌包，清单 v1、场景 v2、30 fps。小端长度、UTF-8 JSON、SHA-256 及按摘要去重的资源块，详见 [样例生成器](sample/create.py)。场景沿用 MMD 左手坐标、Y 向上、模型单位，骨骼为位移和局部四元数 xyzw，相机为目标、欧拉弧度、距离、垂直视角度数。原骨骼四通道和镜头六通道贝塞尔控制点原样保留，表情线性。此工具不求值、不渲染。资源仅校验清单、关联、长度和摘要，按原字节保留，不解析 PMX、贴图或外部引用。拒绝外部包和未知结构。未接入 PMM 或 VMD 转换。

## 依赖与升级

实测 Windows、SDK 10.0.102、Python 3.13.10。使用 [.NET 10](https://dotnet.microsoft.com/download/dotnet/10.0) 类库、Windows 文件句柄 API 和 [Python](https://www.python.org/downloads/) 标准库。输入硬链接检查仅在 Windows 启用。NuGet.Config 清空包源，无外部包、源码引用或随附依赖二进制。CI 使用 GitHub 官方 checkout、setup-dotnet 和 setup-python 操作，版本见 [工作流](.github/workflows/verify.yml)。

本版没有 Yukiori 构建或运行依赖。旧原型使用的 Yukiori.Formats 与 Yukiori.Application 可从 [原型对应源码](https://github.com/Project-Yukiori/miku-dance-advance/tree/89bb374de8ce54ef4c7777ec13263d131246f664/src) 核查，项目声明 MPL-2.0。该提交仅用于追溯，未确认独立 Yukiori 仓的等价发行版本或兼容区间。完整 Formats 项目另引用 Yukiori.Core 和 SharpZipLib 1.4.2，Application 还引用 Animation、Physics 等。

后续引入 PMM 前，核对独立 Yukiori 仓的确切提交、模块 API、依赖与许可证，保留来源声明，单独验证 PmmReader、PmmWriter 的模板、角色 ID、曲线、IK、物理、附件及未知数据回读，拒绝无法保真的导出。每次升级先在干净目录重跑上述兼容性测试，检查两份旧摘要、保护区与异常保档，再追加 PMM 正反例。
