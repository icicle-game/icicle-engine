# GPU 驱动粒子与特效系统：数据驱动固定内核、`.vfx` TOML 资产、确定性 PRNG 与零拷贝软粒子

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

粒子与特效系统采用"纯数据 `.vfx` TOML 资产 + 固定 GPU Compute 超级内核 + 极少量静态渲染管线变体"的架构，兼顾 AI agent 可读写性、零编译热重载、ADR-0003 确定性以及核心 WebGPU（T0/T1/T2 与 Dawn lavapipe）的绑定预算。

特效作者资产使用 `.vfx` 扩展名（Asset Kind `icicle.vfx`，`format = "icicle.vfx@1"`），单文件内以 `[[emitters]]` 声明多个有序 Emitter，每个 Emitter 包含 `spawn`、`shape`、`init`、`update`、`render` 五段纯数据；`sizeOverLife` 与 `colorOverLife` 采用最多 8 停靠点的关键帧元组直接进 GPU storage buffer，改参数无需重建管线或烘焙 LUT 纹理。子发射器仅允许沿同一文件内序号递增的有向无环方向触发（死亡/碰撞写入 GPU 事件缓冲，同帧按拓扑深度消费），绝不回读 CPU。

ECS 侧由 `icicle.ParticleSystem`（控制播放、循环、倍速、发射倍率、确定性时钟 `time`/`stepCount`、`seed` 与 `resetNonce`）与 `icicle.ParticleForceField`（全局或球/盒范围的风、吸引、排斥、旋涡、湍流力场）驱动。确定性通过"CPU 闭式区间计数 + GPU 无状态 PCG 计数器 PRNG"保证：CPU 每个 Step 只推进 Component 里的时刻；模拟器被告知特效现在是第几秒，从上次模拟到的那一秒算起，得出精确发射数、起始序号 `spawnSeqBase` 和要走的时间。所以没画出来的 Step 不会少发，也不会重发。按需的一次性发射是只属于这台机器的 Message `icicle.EmitParticles`。GPU 按 `(emitterSeed, spawnSeqId, channel)` 生成粒子属性，结果与 `DeadList` 弹出槽位及原子分配次序无关。Edit Mode 自动冻结模拟，另由渲染侧 `VfxPreview` 承担无状态预览。

GPU 模拟以 `scope: "frame"` 的 `icicle.particles.simulate` 统一运行在池化 Arena（64 字节 `Particle`、三合一 `lists`（DeadList/AliveA/AliveB）、兼作 Indirect Args 的 64 字节 `counters`、`events`、`emitterConfigs`、`forceFields`），Compute 阶段仅占 6 个 storage buffer（≤ 8 上限），全部按 `dispatchWorkgroupsIndirect` 与 `drawIndirect` 驱动，支持 `none` / `plane` / `depthBuffer` / `globalSdf` 四档碰撞以及无 `subgroups` 依赖的 Bitonic 排序。渲染阶段在 `icicle.opaque`/`icicle.outline` 之后、`icicle.tonemap` 之前运行；`RenderGraph` 为 `RasterPassDeclaration` 增补可选 `depthReadOnly`，允许同一 Raster Pass 同时用 `icicle.sceneDepth` 做只读硬件深度测试并 `textureLoad` 计算零拷贝软粒子淡出。

深度缓冲历史碰撞（`collision.mode = "depthBuffer"`）按需由 `icicle.particles.simulate` 声明 Frame 级历史纹理 `graph.history("icicle.particleDepthHistory", { format: "depth32float", size: [w, h] })`，并仅在存在活跃 `depthBuffer` 发射器与主 3D View（优先 `window = "main"` 的 Forward+ 或 Visibility Buffer View）时发布；主 3D View 在 `icicle.particles.render` 中通过 `copyPass` 将 `icicle.sceneDepth` 拷贝至 `current`，无 `depthBuffer` 发射器时零额外 Pass 与显存。模拟着色器在 `@group(3)` 只读绑定上一帧深度图与投影/反投影矩阵（不增加 storage buffer），通过 Reversed-Z 反投影、薄壳与步长扫掠厚度容差（避免高速穿透与误撞前景遮挡物）及保边 4 邻域有限差分重建世界法线，直接复用反弹、摩擦、`killOnHit` 与 `onCollision` 子发射器逻辑；首帧、缩放、无主 3D View、设备丢失或非模拟重绘（`render.screenshot` / `render.pick`）均安全降级；上一帧相机随 history 的 `state` 保存，重画不改动它。

半透明粒子深度排序（`render.sortMode = "byDistance" | "byAge"`）在 Per-View 阶段运行于 `particles.render` 之前，只读消费 `lists`/`particles`/`counters` 并写入每 View 瞬态 `SortEntry`（16 字节：`key/slot/emitter/pad`）与 `drawIndirect` 缓冲，确保多相机互不干扰且模拟结果完全确定。排序内核以 `WORKGROUP_SIZE = 256`、`LOCAL_BLOCK = 512`（6 KiB 共享内存 ≪ 16 KiB 上限，零 `subgroups` 依赖，严格满足 WGSL uniformity 规则）执行块内排序，并在容量超过 512 时按 2 的幂填充执行全局步进 + 块内合并；键编码按由远及近（透视距离平方或正交沿前向深度）或由老到新生成确定性降序 `u32` 键，平局按 `(emitter, slot)` 破平，越界槽位填 `0xffffffffu`。`billboard`/`stretchedBillboard`/`horizontalBillboard` 的 `alpha` 与 `premultiplied` 发射器统一复用预乘混合管线（`one / one-minus-src-alpha`），按 `sortMode` 合并为跨发射器全局交错排序与单次 `drawIndirect`；`mesh` 与 `additive` 需排序发射器走单发射器排序，`sortMode = "none"` 与 `ribbon` 零排序开销。

## Considered Options

- **节点图字节码 VM 或运行时拼接 WGSL JIT（Niagara / VFX Graph / Bevy Hanabi 路线）**：拒绝。在零构建 TypeScript/WebGPU 引擎中复杂度过高，且每次改表达式都会触发着色器重编译与管线卡顿，不利于 agent 迭代与热重载。
- **每帧遍历完整 `capacity` 环形槽位（Godot 路线）**：拒绝。空闲或低频爆发发射器在 Dawn lavapipe 与集显上白白消耗大量模拟与绘制线程；`DeadList` + Ping-Pong `AliveList` + 间接调度让空闲发射器零开销。
- **拷贝整张 `sceneDepth` 纹理来实现软粒子**：拒绝。每帧额外分配并拷贝全分辨率 `depth32float` 纹理浪费带宽与显存；WebGPU 原生支持 `depthReadOnly: true` 下的只读深度附件并发采样。

## Consequences

- `packages/gpu/src/render-graph.ts` 新增 `RasterPassDeclaration.depthReadOnly?: boolean`，当为 `true` 时深度附件登记为只读访问且不输出 `depthLoadOp`/`depthStoreOp`，允许同一 Pass 并发 `sampled` 读取。
- 全部 GPU 粒子池与管线归属 Session Setup 管理，设备丢失后自动重建而不影响 World 状态。
- 粒子受光模式直接复用 `icicle::gi::irradiance` 与太阳阴影，2D 粒子共享同一套 Compute 模拟内核。
