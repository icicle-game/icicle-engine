# 骨骼动画：Joint 是 Entity，动画在 CPU 上按目标 Entity 并行采样，形变由剔除前的 Deformer 写进实例专属顶点区并在 GPU 上重算包围体

骨架里的每个 Joint 都是一个普通 Entity：带 `icicle.Transform`、`icicle.GlobalTransform` 和 Hierarchy，另有定长的 `icicle.Joint { skeleton: entity, index: u32 }`。`index` 是它在所属 Skeleton（一个带 `icicle.Skeleton` 的 Entity）里的序号，一个 Joint 只属于一个 Skeleton。Skin 是 Mesh 的一部分：顶点带最多 4 个 Joint 影响（序号是这个 Mesh 自己的局部序号），Mesh 另外记录局部序号到 Skeleton 序号的映射和每个 Joint 的逆绑定矩阵。蒙皮网格的 Entity 带 `icicle.SkinnedMesh { skeleton: entity }`，Morph Target 的权重是同一个 Entity 上的定长 `icicle.MorphWeights`（最多 128 个）。动画涉及的全部状态都在定长 Component 里，没有可变长度的姿态缓冲区，所以 World Hash、Scene 和检查协议不需要为动画开任何例外。

动画在 CPU 上采样，结果写回 Component。Animation Clip 是 Asset Kind `icicle.animationClip`，里面的 Channel 按（Target Id，Property Path）排序。Target Id 是 Animation Target 在导入场景里的名字路径的 32 位 hash，由 Importer 写进 `icicle.AnimationTarget { player: entity, id: u32 }`；`player` 为空时，由一个 System 沿 Hierarchy 向上找到最近的 Animation Player 补上。`icicle.AnimationPlayer` 有 4 个固定的槽，每个槽是（Clip、时间、速度、权重、权重变化率、循环或单次），crossfade 就是两个槽的权重按变化率此消彼长。采样按 Animation Target 迭代，不按 Player 迭代：每个目标只读它的 Player 和 Clip，只写自己的 Component，所以可以按 Chunk 切片并行，也不需要随机写别的 Entity。插值支持 glTF 的 step、linear（旋转用 slerp）和 cubicSpline。Property Path 可以指向任何在 Component Schema 里声明为可动画的字段：f32 系字段按 Channel 的插值方式插值，整数和枚举字段只能 step。叠加层和 cubicSpline 会算出字段 Bounds 以外的值，写回时（包括 Edit Mode 的姿态预览）收到最近的边界。引擎为每个可动画 Component 生成一个带窄 Access 的 apply System，它们组成 System Set `icicle.animation`，放在 `postUpdate` 里、`icicle.transform` 传播之前。

需要世界空间姿态的 Pose Modifier（Look At、Spring Bone，以后的 IK）组成 System Set `icicle.pose`，排在 `icicle.transform` 之后、物理插值、`icicle.toon.instance` 和 Extract 之前。它们改写 Joint 的局部 Transform，同时重算受影响子树的 GlobalTransform。Spring Bone 是 ECS 原生的 System，不交给物理 Backend：每个 Joint 的尾端状态放在它自己的 `SpringJoint` Component 里，链与链之间并行，碰撞体先整体做一次世界空间快照，按不超过 1/60 秒的子步推进，所以结果与 Worker 数无关。

GPU 侧，Extract 把每个 Skeleton 的 Joint 世界变换上传到 Joint Pool。引擎自带的 Deformer `icicle.deform` 是每帧只构建一次的 Render Feature，排在所有 View 的剔除之前。它对每个形变实例的每个顶点先叠加 Morph Target（按顶点组织的稀疏增量），再做蒙皮，把位置、法线、切线和 Outline Normal 写进该实例在 Geometry Pool 里的专属区。输出仍然在实例的局部空间，所以 Instance Pool 里的世界变换、光栅 Pass 和剔除都不用区分这个实例有没有形变。专属区只放会变的数据流（位置，以及法线、切线、Outline Normal），UV 和顶点色仍然从源 Mesh 读。随后由 `icicle.deform.bounds` 从形变后的位置精确重算局部包围体，写回 Instance Pool 记录；剔除照常读这条记录。第三方 Deformer（布料、GPU 毛发、外部模拟的回读）只要排在 `icicle.deform` 和 `icicle.deform.bounds` 之间、写同一块专属区，就能自动得到正确的包围体。

## Considered Options

- **每个 Skeleton 一段打包的姿态数组（Unity Animator、Unreal 的做法），Joint 不是 Entity**：拒绝。数组放在 Resource 持有的缓冲区里，挂武器要另做"骨骼插槽"，头部朝向（`icicle.ToonFace.head`）、Look At、Spring Bone、物理和 gameplay 都只能经由 Joint 下标访问，agent 也不能用 `world.query` 按名字读写骨骼。这些数据还必须为 World Hash 和 Scene 单独写序列化。代价是每个 Joint 占一行 ECS 存储，还要跑一次层级传播：100 个角色、每个 200 个 Joint，也就是 2 万个 Entity，ECS 承受得了。成千上万人的群体动画以后作为另一套组件和 Deformer 加入，不改 Mesh 和 Deformer 的契约。
- **在 GPU 上采样动画**：拒绝。采样结果要被 App Thread 上的头部朝向、挂点、Pose Modifier 和 gameplay 读到，放到 GPU 上就得回读，至少要延迟一帧。
- **按 Animation Player 迭代、随机写各个目标 Entity**：拒绝。两个 Player 有可能驱动同一个目标，Executor 无法证明各切片的写入互不重叠，并行就不安全。按目标迭代时每个切片只写自己的行。
- **一个通用的 apply System 写所有可动画 Component**：拒绝。它的 Access 会和所有可动画 Component 冲突，把整个 `postUpdate` 串行化，Schedule Report 也看不出谁写了什么。
- **保守包围体**（绑定姿态包围体加余量，或者用导入时算出的每个 Joint 的影响半径在 CPU 上合成）：拒绝。余量需要按模型调；Joint 半径覆盖不了 Morph Target 和第三方 Deformer；而且一旦算错，角色在画面边缘会被剔掉，排查起来很难。GPU 重算只多一个读位置的 Pass，结果精确，任何 Deformer 都适用。
- **形变输出写成世界空间**：拒绝。那样形变实例的世界变换要特殊处理，剔除、阴影、拾取都得区分两类实例，以后的上一帧变换和 velocity 也要分两套。
- **Morph Target 按目标组织、只处理权重非零的目标**：暂不采用。不同目标会写同一个顶点，WebGPU 没有浮点原子，只能每个目标单独一次 dispatch。按顶点组织时一次 dispatch、按固定顺序求和，结果确定，代价是权重为零的目标也要读一遍。面部网格如果实测太慢，就替换 `icicle.deform`。
- **Spring Bone 用 Jolt 软体或刚体链**：拒绝作为主路线。Jolt 的结果要等 Physics Step，并且受 MT/ST 构建差异这条确定性例外的影响（ADR-0023）；VRM 的 Spring Bone 本来就是一套很小的、与物理无关的规则，内容作者按它的参数调好了效果。需要与世界刚体互相作用的布料，以后由 `physics-jolt` 自己的软体组件提供。

## Consequences

- Render Graph 要支持"每帧只构建一次"的 Render Feature：不随 View 重复，也不带 View 命名空间，排在所有用到它的 View 之前。多个相机共享的数据（形变结果，以后可能还有共享的阴影图）都按这种方式构建。
- Geometry Pool 里法线和切线要从其余属性中拆出来单独一路，于是顶点数据按"会不会随形变变化"分成两组：位置、法线切线、Outline Normal（本来就是单独一路）会变；UV、顶点色不变。Instance Pool 记录要分别记两个顶点基址：形变实例的会变的那组指向它的专属区，不变的那组仍指向源 Mesh；非形变实例两者都指向源 Mesh。
- 每个形变实例都有一份会变的数据流的专属拷贝，显存随角色数线性增长。离屏实例跳过形变（用上一帧包围体判断）是以后的优化。
- Outline Normal 只跟着蒙皮旋转，不叠加 Morph Target，因为 glTF 没有它的增量；切线在叠加 Morph Target 后按法线重新正交化。法线用蒙皮矩阵的线性部分变换后再归一化，Joint 有明显的非均匀缩放时会有误差。
- 动画采样在 `postUpdate` 里，所以 `fixedUpdate` 里读 Joint 的系统（比如以后依赖蒙皮的 Jolt 软体）看到的是上一帧的姿态；需要同步时，以后把 `icicle.animation` 搬进 `fixedUpdate` 作为一项配置。
- Scene Instance 生成的子树是派生内容、不随 Scene 保存，所以子树里的运行时改动不入档。Animation Player 应挂在 Scene Instance 自己的 Entity 上：它的状态会入档，读档后的第一次 Step 会把姿态重新采样出来。Spring Bone 的尾端状态在子树里，读档后会从当前姿态重新起步，因此带 Spring Bone 的 World 在存档往返之后，World Hash 只在 Spring Bone 静止时才相等。
- `icicle.animation`、`icicle.pose` 和 Expression 求值虽然在 `postUpdate` 里，但都会改写状态，所以注册为 `edit: "skip"`：Edit Mode 下 Step 不改姿态，ADR-0027 的"Step 任意多次 World Hash 不变"仍然成立。编辑器里预览某一时刻的姿态，以后用一个显式的写方法完成。
- 骨骼过百的角色在 Hierarchy 里很深，Transform 传播的耗时要用基准测试盯住。
