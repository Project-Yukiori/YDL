# 用已有 PMM 调整一段表演

Ydl.Pmm 在原工程旁新建 .ydlp 记录选区、依赖摘要及逐次编辑。此文件采用 YDL-PMM/1 外部模板格式，保管时需同时保留原 PMM 和素材的相对位置。根目录 Ydl 命令使用的 YDLP1 是独立的内嵌格式。两个入口不能互换。

## 从公开源码构建

Windows、.NET 10 SDK（见 global.json）、Git、Python 3.10+。在仓库根目录执行，使用空闲的 upstream 和 pmm-result 路径。首次需要访问 GitHub 及 NuGet。

```powershell
git init upstream
git -C upstream remote add origin https://github.com/Project-Yukiori/Yukiori.git
git -C upstream fetch --no-tags --depth=1 --filter=blob:none origin 086996059c6784acc15ce3f3b404fac3ac403a06
git -C upstream sparse-checkout set src/Yukiori.Core src/Yukiori.Formats src/Yukiori.Animation src/Yukiori.Application src/Yukiori.Physics
git -C upstream checkout --detach FETCH_HEAD
./Pmm/build.ps1 -YukioriRoot upstream
python -B sample/pmm/verify.py Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll pmm-result
```

[构建脚本](build.ps1) 核对 [Yukiori 固定提交](https://github.com/Project-Yukiori/Yukiori/tree/086996059c6784acc15ce3f3b404fac3ac403a06) 和干净的 src。为访问内部轨道解析、导入及路径检查接口，直接把上述五个模块的 C# 文件与 CP932 资源编入同一程序集。源码仅在构建时读取。请保留上游 [MPL-2.0 与第三方许可说明](https://github.com/Project-Yukiori/Yukiori/blob/086996059c6784acc15ce3f3b404fac3ac403a06/LICENSING.md) 及模块内声明。其 Formats 模块使用 [SharpZipLib 1.4.2](https://www.nuget.org/packages/SharpZipLib/1.4.2)（MIT）。已有相同版本的本地 NuGet 源可通过 -Source 指定。WPF 用于读贴图和编码 PNG。升级时同步核对构建脚本与 CI 版本、许可和内部接口，并复验原包摘要、PMM 字节预言和保护区间。

## 先看自制工程

浏览生成的 pmm-result/frames/index.html，对比第 19、20 帧的切镜，第 30、40 帧的右上臂，第 34、49 帧的笑容和第 52 帧的推近。两人都叫 Twin，使用同一自制 PMX。左侧角色的工程编号是 7，另一人为 19。原工程 twins.pmm 与副本 directed.pmm 的 6 个调整仅有 18 个不同字节，测试用独立偏移和四元数计算核对整个文件，包含原有物理标记、附件、插值和未知尾部。生成结果保存在 result.json，逐帧数据见 frames/world.json 和 frames/compare.json。

[选区](../sample/pmm/scope.json) 按 PMM 模型号与原骨骼、表情名表的零基下标指定轨道，camera 是全局镜头。范围 [21,75) 左闭右开。锁住食指局部轨道、镜头 [0,21) 及右臂 [50,76)。模型 19 的动作保持原样，推近会同时影响两人的构图。

[创作者意图](../sample/pmm/intent.json) 指定第 20 至 50 帧为单向动作。局部 Z 角偏离端点连线至少 6 度且运动反向时，建议按前后邻键的时间距离线性修正。单帧突变和停顿另做标记。样例上臂在该区间的世界 Z 角相邻差反向次数从 4 降到 0，二阶差分绝对峰值约从 4.4 降到 0.2 度/帧²。停顿和第 59 帧甩臂保持原样。手指随父级移动，局部角保持，空间接触点仍须检查。笑容起峰收三键平移 15 帧，按 30 fps 晚半秒。镜头有符号距离从 −17 调到 −16。

## 手动审阅和另存

以下使用已生成的样例目录。自己的工程先按实际编码页运行 inspect，核对模型号、轨道、依赖与帧号，再另写 scope 和 intent。缺件或无法精确回写时停止。仅处理可信本地目录，操作期间保持工程和素材不变，使用新文件名。

```powershell
$dll = 'Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll'
$src = 'pmm-result/twins.pmm'
$take = 'pmm-result/manual.ydlp'
$plan = 'pmm-result/review.json'
dotnet $dll inspect $src 932
dotnet $dll import $src 932 sample/pmm/scope.json $take
dotnet $dll diagnose $take
dotnet $dll advise $take sample/pmm/intent.json $plan
$p = dotnet $dll preview $take $plan | ConvertFrom-Json
$p.changes | ConvertTo-Json -Depth 8
dotnet $dll compare $take $plan $p.token pmm-result/manual-frames '19,20,30,34,40,49,52,59,75'
```

diagnose 给出骨骼 X 位移、表情权重或镜头距离的相邻斜率与线性残差。advise 单独评估平面旋转，生成可编辑的 JSON 动作数组。也可手写动作，使用 track、frame、action 和 values 数组。只改已有内部键。turnZ 指定绝对角度（单位四元数，纯 Z，W 正，角度在 −180 至 180 之间），x 指定位移，curveX 指定四个 0 至 127 的整数，move 指定表情目标帧，weight 指定 0 至 1 的权重，distance 指定镜头距离。整批按改前帧定位，重排或碰撞拒绝。改前和改后相邻键间的潜在插值影响都须在选区内并避开手动锁。

检查 manual-frames/index.html 和逐键影响后再决定是否执行以下命令。修改方案后重新 preview。命令失败返回 1，标准错误输出 JSON。撤销时使用当前项目版本，可通过 diagnose 获取，每次移除最后一次应用。继续编辑时从新文件重新 preview。

```powershell
$after = 'pmm-result/accepted.ydlp'
dotnet $dll apply $take $plan $p.token $after
dotnet $dll diagnose $after
dotnet $dll export $after pmm-result/copy.pmm
dotnet $dll inspect pmm-result/copy.pmm 932
dotnet $dll undo $after $p.token pmm-result/reverted.ydlp
```

## 范围

仅支持可逐字节往返的 PMM 0002、可完整绑定的 PMX、相对路径和本地素材。原始工程只读，导出直接按模板修改并回读，未经过 VMD。模型贴图须位于模型目录内。附件和媒体只检查直接引用，不展开附件依赖，不播放声音。保留保存姿势、IK 和物理标志，不编辑这些信息。未验证外部创作软件的实际播放。

同帧对照使用 Yukiori 求值和 CPU 离屏网格光栅，固定 800×600、2 倍线性超采样，使用深度和贴图。适合本例透视镜头，不保证其他画幅、透明排序、描边、阴影或效果器与实际成片一致。遇到已启用的物理模拟、可见附件、背景图片或视频，以及越过深度裁剪面的网格时拒绝对照。调优规则仅针对指定趋势段的平面旋转，不自动判断表演意图。
