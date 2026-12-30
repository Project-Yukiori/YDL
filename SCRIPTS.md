# .ydl 脚本兼容表

新脚本建议在第一行写 `ydl 1 用途`。版本号只描述脚本文法。工程格式、场景版本、模板和轨道授权仍由原命令核验。**无声明脚本沿用原入口**，无需改写。先用对应命令的 `info` 确认工程类型。

| 第一行 | 工程与资源 | 预览、确认另存 | 确认依据 |
| --- | --- | --- | --- |
| `ydl 1 shot` | [YDLP1](README.md#手动改戏)，内嵌资源、场景 v2 | Ydl 的 `preview`、`apply` | 原修订和目标修订。相同结果可以沿用确认，脚本原始字节另计容量。 |
| `ydl 1 layers` | [YDL-PMM/1 分层](Pmm/LAYERS.md)，原 PMM 0002 和相对依赖 | Ydl.Pmm 的 `layers-preview`、`layers-apply` | 当前修订、脚本计划（含完整解码文本的 UTF-8 摘要）和目标修订。增删声明、注释或改变换行均须重新预览。 |
| `ydl 1 handoff` | [YDL-PMM/1 交接](Pmm/HANDOFF.md)，另需同版镜头快照 | Ydl.Pmm 的 `handoff-preview`、`handoff-apply` | 当前修订、含快照摘要的解析计划和目标修订。声明和空白不改变同一计划的令牌。 |

统一使用 UTF-8，允许文件开头有一个 BOM，行尾用 LF 或 CRLF。按空白分词，大小写敏感。首行前不要留空行。只有分层脚本支持 `#` 注释。仅改变 UTF-8 BOM 不改变三个入口的确认值。根脚本的 4 MiB 上限计入声明、BOM、换行和空白。声明不增加任何文件访问权限。

## 三种最小示例

内嵌包使用 [before.ydlp 的自制场景](sample/check.py)。在 `sample/acting.ydl` 的原例中也可直接加声明。

~~~text
ydl 1 shot
shift smile +15
~~~

分层脚本使用 [studio 样例](sample/layers.py) 的底稿，替换 `REVISION` 为 `info` 返回的修订。

~~~text
ydl 1 layers
revision REVISION
shot 19 76 0.04
protect chin m7/b5 0 0 -0.35
layer smile on m7/f0 20 71 0.5
key 34 weight 1
~~~

交接脚本使用 [base 样例](sample/handoff.py)，将 `DIGEST` 替换为对应快照的摘要。

~~~text
ydl 1 handoff
snapshot DIGEST
give river 3 -0.2
receive cloud 3 0.2 -1.795
transfer 8 20
arrive 0 18 3
cut 19
release-op 6
meet 24
~~~

反例包括首行 `ydl 2 shot`、第 2 行才写声明、重复声明、在 `layers-preview` 使用交接声明。按报错行号核对原始用途和版本，使用匹配的工具及工程。不要靠改版本号强行执行未知语法。工程类型不匹配时先检查文件起始标识。声明不会转换正文或自动更换命令。

## 单位和保留范围

- 时间按 30 fps、从零开始的整数帧。作用窗、影响窗和锁使用左闭右开区间。邻键插值可能使影响超出被选键，切镜两态及锁仍受各入口原规则保护。
- 沿用 MMD 左手系、Y 向上、模型单位。骨骼局部四元数按 xyzw 存储。`rotate` 以度数给局部轴增量，右乘后归一化。分层的 hinge 使用 PMX 局部轴和目标角度，交接视线覆盖使用局部 Z 角度。镜头距离保留符号，屏幕框从左上角计。
- 骨骼四通道和镜头六通道使用贝塞尔控制点，表情线性。内嵌指令保留原曲线，分层可改指定镜头入段曲线，混合后取整。单精度舍入、交接求解和离散采样会影响表现，局部编辑不保证世界轨迹、物理或最终渲染一致。
- 保留底稿、脚本、模板和依赖。根编辑器撤销需要前一包和原脚本。PMM 工程撤销依靠编辑历史，原生 PMM 副本不保留层结构、交接脚本或工程锁。建议改动后重新预览并核对影响窗。

复验时按已有构建说明依次运行 `sample/check.py`、`sample/layers.py`、`sample/handoff.py`，然后执行 [兼容检查](sample/script_version.py)。参数依次为 Ydl.dll、Ydl.Pmm.dll、前三套输出目录和新的检查目录。
