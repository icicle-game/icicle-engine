# 物理契约与 ECS 同步：后端无关的 `physics` 包；Physics World 是派生数据，步进前写入、步进后写回

> **Note:** Backend 一段已由 [ADR-0078](0078-jolt-physics-dual-target-backend.md) 取代：`Icicle.Physics.Jolt` 经自建的 C ABI 调用 Jolt，提供 `icicle.physics.backend`。契约与同步规则仍以本文为准。

物理分成两层。`@icicle-engine/physics`（只依赖 `core`，没有第三方依赖）定义后端无关的契约：Rigid Body、Collider、速度、外力与冲量的 Component（3D 一套，2D 一套），重力和步进设置的 Resource，碰撞开始与结束的 Message，System Set `icicle.physics`，供 System 调用的 Physics Query 接口，以及 `physics.*` Inspection Method 的 schema。`@icicle-engine/physics-jolt`（依赖 `core`、`physics` 和 `jolt-physics`）是一个 Backend：它 `provides: "icicle.physics"`，在 `start` 里加载 Wasm，实现同步、步进和查询。Game、Scene、agent 和 Editor 只认 `physics` 里的注册名，所以换一个 Backend（例如 2D 专用的引擎）不用改 gameplay、Scene 或协议调用。Jolt 独有的能力（载具、布娃娃、软体、角色控制器的 Jolt 实现）由 `physics-jolt` 在自己的 Namespace 下另加 Component，或者通过一个只在 App Thread 上的对象 Resource 直接拿到 Jolt 对象，不进契约。

Physics World 是派生数据：它由 Rigid Body 与 Collider 组件建出来，不进 World Hash，也不进 Scene。读档时 Backend 按 Scene 的生成顺序重新创建刚体。同一份 Scene 起跑的两次运行仍然逐位一致；但"存档后读档再继续"和"不中断地继续"不保证一致，因为 Jolt 的接触缓存、暖启动冲量和睡眠计时不在 Scene 里。

每次 fixed update 迭代里，`icicle.physics` 依次做三件事：**写入**（ECS → Physics World）、**步进**（Physics Step，Exclusive System）、**写回**（Physics World → ECS）。谁是 Transform 的权威取决于 Rigid Body 的种类：static 与 kinematic 由 ECS 决定，写入阶段把 ECS 的 Transform 应用到 Physics World（kinematic 走"在一个步长内移动到目标"，所以会推开别人），写回阶段不碰它们的 Transform；dynamic 由模拟决定，写回阶段把位姿和速度写进 Transform 和 Velocity。dynamic 刚体上 gameplay 或 agent 的改写（Teleport、直接改速度）靠**与上次写回值逐位比较**来发现，而不是靠变更检测：变更检测是 Chunk 粒度的，带写访问的 Query 迭代到就算改过，用它判断会把同一 Chunk 里的其他刚体都当成被 Teleport，平白唤醒它们、清掉接触缓存。外力和冲量是普通 Component 字段：力一直生效直到被改掉，冲量在下一次步进时应用后清零，所以它们也在 World 里，跟着 Scene 和 World Hash 走。碰撞事件由 Backend 收集，按刚体对去重，再按（较小 Entity，较大 Entity）排序后写成 Message，不提供在步进中途回调 gameplay 的入口。

Collider 的尺寸跟随 Transform 的缩放（Unity 与 Unreal 的形状也是如此），缩放在描述交给 Backend 之前乘好，所以 Backend 只见到最终尺寸；写入阶段发现缩放变了就重建刚体。Joint 的锚点是所连刚体的局部坐标，同样乘以那个刚体的缩放；固定到世界的一端是世界坐标，不乘。"一个 Entity 有没有刚体、形状是什么"只在 `BodyRows` 里定一次，Physics World 与 NavMesh 都从那里读，球、胶囊和圆柱在 NavMesh 里按真实外形三角化（弦高至多 1 厘米）：有父级的 Entity 和关闭的 `BlockingVolume` 两边都没有。`BlockingVolume` 的形状与“静止”直接取自它的 `Volume`，不等同步 System 写进 Collider，所以刚生成时和 Edit Mode 里也能烘焙。

渲染用的 Physics Interpolation 只写 GlobalTransform：在 `icicle.transform` 传播之后，按 FixedTime 的剩余比例，在前后两次步进的位姿之间插值，并把同一个偏移施加到这个刚体的整棵子树上。Transform 永远是最近一次步进的真值，World Hash 不受显示帧率影响，写入阶段的逐位比较也不会把插值误判成 Teleport。

## Considered Options

- **契约组件放在 `physics-jolt` 里**：拒绝。换 Backend 时，新 Backend 要么依赖 `physics-jolt`（连带 `jolt-physics`），要么改注册名，Scene 和协议调用跟着失效；ADR-0015 也已经要求 2D 物理组件与后端无关。
- **用变更检测判断 Teleport**（ECS 那边只要改过就推给物理）：拒绝，原因见上。逐位比较只对 `changed` 命中的 Chunk 做，成本与写回同量级。
- **把插值结果写进 Transform**（bevy_transform_interpolation、Avian 的做法：fixed update 前恢复真值，之后再写插值）：拒绝。World Hash 会随显示帧率变化；两次 Step 之间 agent 读到的 Transform 不是状态；写入阶段要额外区分"插值写的"和"gameplay 写的"。
- **用 Jolt 的 `SaveState` 把 Physics World 存进 Scene 与 World Hash**：暂不采用。Scene 里会多一块不可 diff 的二进制，World Hash 也要依赖 Jolt 的内部格式。等出现"读档后必须与不中断运行逐位一致"的需求（回放、联机回滚）时，再作为 Backend 的可选 Resource 加入。
- **2D 用 3D 组件加锁轴标志**：ADR-0015 已拒绝。2D 用 `RigidBody2D`、`Collider2D` 等独立组件，由适配层翻译成 Jolt 的 Plane2D 刚体和沿 Z 挤出的形状。
- **在 Jolt 的 ContactListener 回调里直接写 ECS 或调用 gameplay**：拒绝。多线程构建里回调跑在 Jolt 的 pthread 上，那是另一个 JS realm；回调顺序也不确定（ADR-0003）。

## Consequences

- ADR-0008 的包表多一个 `physics`（依赖 `core`），`physics-jolt` 的允许依赖变成 `core`、`physics`。包图测试的允许边表要同时更新。
- 一次 Step 里 fixed update 跑了 0 次时，冲量和 kinematic 目标都留到下一次迭代，不会丢；但在 `icicle.update` 里移动 kinematic 刚体，会在多次迭代的帧里表现成"第一步走完、后面静止"，所以 kinematic 移动应放在 `icicle.fixedUpdate` 里、`icicle.physics` 之前。gameplay 与 `icicle.physics` 都写 Transform，没有显式先后时会作为 ambiguity 出现在 Schedule Report 里。
- 写回只写 Jolt 报告为活动的刚体和本步被 Teleport 的刚体；睡眠的刚体不产生写入，也就不会把它们所在的 Chunk 标脏、触发 GPU 上传。
- 刚体被销毁时，它仍在接触中的刚体对会立即产生碰撞结束 Message，其中的 Entity 可能已经失效，读者要用 `q.get(e)` 判空。
