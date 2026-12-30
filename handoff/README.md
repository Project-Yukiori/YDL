# YDL 源码交接

仓库根目录保留 [#27 的已验源码](https://github.com/Project-Yukiori/YDL/commit/c163e44fb28d0497d3829e2733bb2aab9b990aca)。本目录收录 14 份独立的 Git 补丁，包含各自的源码、说明、自制样例和工作流改动。它们尚未合并到一起。[主线验证](https://github.com/Project-Yukiori/YDL/actions/runs/52740605208) 的 767 项通过只覆盖根目录基线。

## 从一项改动开始

先用 Git 完整克隆交接分支。下面使用 PowerShell，以姿态求解为例。在仓库根目录执行。每次换目标请选一个空闲工作树路径。

```powershell
git clone --branch codex/ydl-handoff-20261230 https://github.com/Project-Yukiori/YDL.git YDL-handoff
Set-Location YDL-handoff
$name = 'pose-solve'
$manifest = Get-Content -Raw -Encoding UTF8 ./handoff/manifest.json | ConvertFrom-Json
$item = $manifest.changes | Where-Object name -eq $name
if (!$item) { throw 'Unknown patch' }
$patch = (Resolve-Path -LiteralPath (Join-Path ./handoff $item.patch)).Path
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $patch).Hash -ne $item.sha256) { throw 'Patch checksum mismatch' }
$dest = "../YDL-$name"
git worktree add --detach $dest $item.base
if ($LASTEXITCODE) { throw 'Cannot create worktree' }
git -C $dest apply --check --index $patch
if ($LASTEXITCODE) { throw 'Patch does not apply' }
git -C $dest apply --index $patch
if ($LASTEXITCODE) { throw 'Patch failed' }
$tree = git -C $dest write-tree
if ($LASTEXITCODE -or $tree -ne $item.tree) { throw 'Tree mismatch' }
git -C $dest diff --cached --stat
```

在新工作树中查看 README.md、Pmm/README.md 和 .github/workflows/verify.yml。继续开发前可用 `git switch -c` 创建自己的分支。例中的改动已暂存。若使用 ZIP，仍需另取包含清单中基线的 Git 仓库才能核对树对象。

## 选择补丁

[清单](manifest.json) 中的 `base` 是可用的起始提交，`head` 记录来源提交，部分来源仅存在于开发者本地。还原只需基线和补丁。用 `tree` 核对完整文件树，`sha256` 核对补丁原字节。请保留原有换行。

| 补丁 | 用途 | 基线 | 交接时状态 |
| --- | --- | --- | --- |
| [motion-return](motion-return.patch) | 把已有 VMD 的局部键值提取成待审批的 PMM 草稿 | c163e44 | 已独验，见草稿 [#28](https://github.com/Project-Yukiori/YDL/pull/28) |
| [motion-copy](motion-copy.patch) | 从 PMM 导出角色与独立镜头的 VMD 副本，明确列出损失 | c163e44 | 当前提交待完整复验 |
| [vmd-curves](vmd-curves.patch) | 编辑已有 VMD 骨骼与镜头曲线，保留物理标记和填充 | c163e44 | 已定向自测，独验未完成 |
| [binding-audit](binding-audit.patch) | 只读核对外部 PMX 绑定和资源引用 | c163e44 | 当前提交待完整复验 |
| [cli-report](cli-report.patch) | 为两个 CLI 入口提供可选的版本化报告 | c163e44 | 当前提交待完整复验 |
| [legacy-inspect](legacy-inspect.patch) | 只读检查旧版 VMD 0001 的记录和往返边界 | c163e44 | 当前提交待完整复验 |
| [local-quaternion](local-quaternion.patch) | 给已有 PMM 旋转键指定局部四元数 | c163e44 | 当前提交待完整复验 |
| [patch-impact](patch-impact.patch) | 核对补丁对局部轨道、世界姿态及挂接物的影响 | c163e44 | 当前提交待完整复验 |
| [script-version](script-version.patch) | 脚本版本声明与旧版脚本兼容 | c163e44 | 当前提交待完整复验 |
| [timing-expression](timing-expression.patch) | 检查变速后表情保持、插值与切镜时序 | c163e44 | 当前提交待完整复验 |
| [timing-contact](timing-contact.patch) | 变速后复核选定接触点 | c163e44 | 当前提交待完整复验 |
| [timing-surface](timing-surface.patch) | 变速后复核选定三角面的相交情况 | c163e44 | 当前提交待完整复验 |
| [pose-solve](pose-solve.patch) | 按位置与已标定的朝向约束生成可编辑的 FK 候选 | c163e44 | 已定向自测，待独验 |
| [curve-seam](curve-seam.patch) | 检查骨骼局部 X 和镜头距离曲线的接缝并提出建议 | f0234a7 | 仅在 #25 基线上独验 |

## 合并时重点核对

- 每份补丁从各自基线单独还原。曲线接缝基于 #25，其余基于 #27。按表格次序叠加会有冲突。
- 动作副本与回填共用 VMD 导入校验，命令分派、导入及文档有重叠。保留记录大小限制、审批、损失提示、未知字段和原件。已有 [草稿 #28](https://github.com/Project-Yukiori/YDL/pull/28) 对应 motion-return。
- 接触点与选面保护都调整重定时预览。合并后需在同一候选上验证两者同时启用、任一失败均不写出，并复核切镜、旧令牌、范围和外部模型授权。
- 姿态观测区分锚点构图与所选表面点的遮挡。证据不足时保留未知。求解仅覆盖已有稠密独立 FK 键，每个关节一个轴，仍需核对原生导出重开、边界和锁。
- 合并工作流、命令和说明时保留各项检查。逐项还原成功只证明文件树一致，无法替代合并后的构建、独立测试与审查。
