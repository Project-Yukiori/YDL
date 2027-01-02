# PMM 0002 普通补丁通道与偏移

普通 JSON 补丁通过 `preview`、`apply`、`export` 和 `undo` 就地修改已有内部附加键（`RecordIndex > 0`），不增删记录、不修改链表结构，也不改变未选字节与未知尾段。

以下示例同时修改骨骼的局部 Y/Z 位移与入段曲线，以及镜头的欧拉角、视角、投影模式和入段曲线。

```json
[
  {"track":"m7/b1","frame":30,"action":"y","values":[1.5]},
  {"track":"m7/b1","frame":30,"action":"curveY","values":[15,90,70,120]},
  {"track":"camera","frame":52,"action":"rotX","values":[0.25]},
  {"track":"camera","frame":52,"action":"fov","values":[50]},
  {"track":"camera","frame":52,"action":"perspective","values":[0]},
  {"track":"camera","frame":52,"action":"easeFov","values":[18,96,64,124]}
]
```

## 骨骼通道（62 字节附加记录，16 字节链表头）

| 偏移 | 长度与格式 | 动作 `action` | 说明 |
| --- | --- | --- | --- |
| `+4` | 4B `int32` LE | `move` | 目标帧号，整数，须落在邻键之间且不与同批移动交叉 |
| `+16` | 4B `uint8[4]` | `curveX` | `Interpolation[0..4]`，X 位移入段控制点 `[x1,y1,x2,y2]` |
| `+20` | 4B `uint8[4]` | `curveY` | `Interpolation[4..8]`，Y 位移入段控制点 |
| `+24` | 4B `uint8[4]` | `curveZ` | `Interpolation[8..12]`，Z 位移入段控制点 |
| `+28` | 4B `uint8[4]` | `curveRotation` | `Interpolation[12..16]`，旋转入段控制点 |
| `+32` | 4B `float32` LE | `x` | `Translation.X`，局部 X 位移 |
| `+36` | 4B `float32` LE | `y` | `Translation.Y`，局部 Y 位移 |
| `+40` | 4B `float32` LE | `z` | `Translation.Z`，局部 Z 位移 |
| `+44` | 16B `float32[4]` LE | `turnZ` / `hingeX` / `hingeY` / `hingeZ` / `localQuaternion` | 原生 XYZW 局部旋转，同键互斥，详见 [局部四元数精修](LOCAL_ROTATION.md) |

## 表情通道（21 字节附加记录，16 字节链表头）

| 偏移 | 长度与格式 | 动作 `action` | 说明 |
| --- | --- | --- | --- |
| `+4` | 4B `int32` LE | `move` | 目标帧号 |
| `+16` | 4B `float32` LE | `weight` | 表情权重，范围 `[0, 1]` |

## 镜头通道（82 字节附加记录，16 字节链表头）

| 偏移 | 长度与格式 | 动作 `action` | 说明 |
| --- | --- | --- | --- |
| `+16` | 4B `float32` LE | `distance` | 有符号相机距离 |
| `+20` | 4B `float32` LE | `lookX` | `LookAt.X` |
| `+24` | 4B `float32` LE | `lookY` | `LookAt.Y` |
| `+28` | 4B `float32` LE | `lookZ` | `LookAt.Z` |
| `+32` | 4B `float32` LE | `rotX` | `Angle.X`（弧度） |
| `+36` | 4B `float32` LE | `rotY` | `Angle.Y`（弧度） |
| `+40` | 4B `float32` LE | `rotZ` | `Angle.Z`（弧度） |
| `+52` | 4B `uint8[4]` | `easeX` | `Interpolation[0..4]`，目标 X 入段控制点 `[x1,y1,x2,y2]` |
| `+56` | 4B `uint8[4]` | `easeY` | `Interpolation[4..8]`，目标 Y 入段控制点 |
| `+60` | 4B `uint8[4]` | `easeZ` | `Interpolation[8..12]`，目标 Z 入段控制点 |
| `+64` | 4B `uint8[4]` | `easeRotation` | `Interpolation[12..16]`，旋转入段控制点 |
| `+68` | 4B `uint8[4]` | `easeDistance` | `Interpolation[16..20]`，距离入段控制点 |
| `+72` | 4B `uint8[4]` | `easeFov` | `Interpolation[20..24]`，视角入段控制点 |
| `+76` | 1B `uint8` | `perspective` | 投影标志，位于 `fov` 之前：JSON `[1]` 为透视（PMM 字节 `0`），`[0]` 为正交（PMM 字节 `1`） |
| `+77` | 4B `int32` LE | `fov` | 整数视角，范围 `1..179` 度 |

偏移 `+44` 与 `+48` 为镜头亲骨索引（`ParentModelIndex`、`ParentBoneIndex`），普通补丁不修改。

## 数值约束与影响区间

- **标量浮点**（`x`、`y`、`z`、`weight`、`distance`、`look*`、`rot*`）：须为有限数，且与单精度最短往返十进制一致（否则报 `float32 loss`）。
- **入段曲线**（`curveX/Y/Z/Rotation` 与 `easeX/Y/Z/Rotation/Distance/Fov`）：4 个 `[0, 127]` 整数 `[x1, y1, x2, y2]`，且 `x1 <= x2`。写入前核对 PMM 原记录对应 4 字节一致。
- **离散镜头字段**：`fov` 须为 `[1, 179]` 整数；`perspective` 仅接受非负 `0` 或 `1`（拒绝 `-0.0` 及其他值），写入前核对原记录字节为 `0` 或 `1` 且与解析结果一致。
- **键身份与无变更**：只改已有内部附加键，拒绝初始键、首尾键、同键同通道重复及写入字节无变化的编辑。
- **影响区间 `impact`**：
  - 骨骼与表情全部通道（含 `curveX/Y/Z/Rotation`）以及镜头非曲线通道（`distance`、`look*`、`rot*`、`fov`、`perspective`）的影响区间为 `[prev + 1, next]`（含同批 `move` 前后邻域并集）。
  - 镜头入段曲线（`easeX/Y/Z/Rotation/Distance/Fov`）的影响区间为 `[prev + 1, key.Frame]`。
  - 所有编辑均须满足 `start >= scope.Start`、`end <= scope.End`、`key.Frame < scope.End`，并避开同轨手工锁（镜头曲线亦受所在帧 `key.Frame` 上手工锁保护）。

## 自制复验

在仓库根目录执行（使用新输出目录），可核对全通道手动补丁、逐字节 PMM 0002 偏移、播放观测、`vmd-draft` 扩展模式及边界拒绝：

```powershell
python -B sample/channels.py Pmm/bin/Release/net10.0-windows/Ydl.Pmm.dll channels-result
```
