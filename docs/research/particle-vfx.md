# 研究：GPU 驱动粒子与特效系统（Niagara / VFX Graph / Bevy Hanabi / Godot 对比与 Icicle 集成）

- Ticket：#562
- 调研日期：2026-11-27
- 方法：对照一手来源（Unreal Engine Niagara 官方文档 [S1]–[S4]、Unity Visual Effect Graph 官方文档 [S5]–[S8]、`bevy_hanabi` 源码与文档 [S9]–[S10]、Godot 4 `GPUParticles3D`/`ParticleProcessMaterial` 官方文档 [S11]–[S12]、W3C WebGPU 规范 [S13]–[S14]）与 `icicle-engine` 现行 ADR（ADR-0003/0004/0005/0011/0014/0016/0025/0029/0041/0046/0051）及 `packages/core`、`packages/gpu`、`packages/render` 源码，产出一份可直接落地的架构与实现规格。

---

## TL;DR

1. **不做节点图字节码 VM，也不做运行时字符串拼 WGSL 的 JIT**：Niagara（HLSL VM + Simulation Stages）与 Unity VFX Graph（图编译为 Compute Shader）在无构建 WebGPU/TypeScript 引擎里复杂度过高；`bevy_hanabi` 的 `ExprWriter` 依赖 Rust DSL 且每改一次表达式就要重新编译管线。对 AI agent 友好、热重载零编译卡顿、且覆盖 95% 3A/二次元游戏特效的最佳方案是 **Godot 4 `ParticleProcessMaterial` 式的纯数据声明 + Unity VFX Graph / Hanabi 式的 GPU 间接管线与子发射器事件队列**——用固定的超级内核（ubershader）+ 极少量按渲染模式/混合模式划分的静态管线变体（约 12–18 个），把参数与烘焙曲线放进 GPU storage buffer，改参数零管线重编译。
2. **作者资产采用 `.ivfx` TOML（Asset Kind `icicle.vfx`）**：一个特效文件包含多个有序 Emitter（如火星 + 烟雾 + 辉光 + 拖尾），每个 Emitter 声明 `spawn` / `shape` / `init` / `update` / `render` 五段纯数据；自动接入 ADR-0041/0046 的 `asset.write`、`asset.move`、`asset.broken_refs`、`Asset Preview`、热重载与 `icicle bake`，零额外基础设施。
3. **严格满足确定性契约（ADR-0003）**：CPU 在 `Update` 阶段仅用 `Time.dt` 维护确定性发射累加器、爆发状态与全局递增的 `spawnSeqId`，不读墙钟、不回读 GPU；GPU 使用无状态计数器型 PRNG（`pcg_hash(emitterSeed, spawnSeqId, channel)` 与 `pcg_hash(particle.seed, stepIndex, channel)`），保证 Headless run 与 Golden Image 可复现且与 GPU 线程原子分配顺序无关。Edit Mode 自动暂停模拟，另提供不污染 World 的渲染侧 `VfxPreview` 供 Editor/agent 拖动预览。
4. **核心 WebGPU（T0/T1/T2 + Dawn lavapipe）内存与绑定预算**：每个粒子严格 64 字节对齐；所有活动发射器共享统一池化缓冲区（`particles` + 合并的 `lists`（DeadList/AliveA/AliveB）+ 合并的 `counters`（原子计数兼 Indirect Args）+ `events` 子发射器队列 + `emitterConfigs` + `forceFields`），**Compute 阶段仅用 6 个 storage buffer**（低于 WebGPU 默认上限 8），单 buffer 上限 128 MiB 可承载约 200 万并发粒子。
5. **Render Graph 关键发现（软粒子零拷贝）**：`icicle.particles.simulate` 作为 `FrameFeature`（`scope: "frame"`）每帧先于所有 View 执行一次；`icicle.particles.render` 作为 `ViewFeature` 锚定在 `after: ["icicle.opaque", "icicle.outline"]`、`before: ["icicle.tonemap"]`。**实查 `packages/gpu/src/render-graph.ts` 发现当前 `RasterPassDeclaration.depth` 总是标记为 `write: true` 且不输出 `depthReadOnly`**；按 WebGPU 规范 §13.2.1 [S13][S14]，仅需给 `RasterPassDeclaration` 增补可选的 `depthReadOnly?: boolean`（约 15 行代码），即可在同一 Raster Pass 内一边用 `icicle.sceneDepth` 做只读硬件深度测试（Reversed-Z `greater-equal`），一边 `textureLoad` 采样 `icicle.sceneDepth` 实现**零拷贝、零额外显存的软粒子**。
6. **设备丢失与 2D 融合**：全部 GPU 粒子池与管线在 `Renderer.onSession`（Session Setup，ADR-0029）中创建，设备丢失后自动重建、World 无感知；2D 粒子共享同一套 Compute 模拟内核，通过 `icicle.particles.render2d`（基线）及后续 `Sorted Draw` 切段（ADR-0016）无缝融入 `icicle.2d`。

---

## 1. 四大引擎粒子与特效系统对比分析

### 1.1 核心架构横向对比

| 维度 | Unreal Engine Niagara [S1]–[S4] | Unity VFX Graph [S5]–[S8] | Bevy Hanabi [S9]–[S10] | Godot 4 GPUParticles [S11]–[S12] | **Icicle 推荐取舍** |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **层级模型** | `Niagara System` → 多个 `Emitter` → `Spawn / Update / Render` 模块栈 + `Simulation Stages` | `VisualEffectAsset` → 多个独立 Context 链（`Spawn → Init → Update → Output`） | `EffectAsset`（单发射器）+ 父子 Entity 组合（Child Effects） | `GPUParticles3D/2D` 节点 + `ParticleProcessMaterial` + 最多 4 个 `draw_passes` | **单一 `.ivfx` 文件内含多 Emitter**（Niagara/VFX Graph 语义）+ 扁平声明段（Godot 风格） |
| **行为表达与着色器编译** | 可视化模块图 + HLSL 节点编译为 CPU VM 字节码或 GPU Compute | 节点图编译为定制 HLSL Compute + Draw Shader | Rust `ExprWriter` AST → JIT 拼接 WGSL 模板（naga-oil/WESL） | 固定 `ParticleProcessMaterial`（参数驱动 + 少量 define 变体）或自定义 `.gdshader` | **固定数据驱动 Compute 内核 + 静态渲染管线变体**；参数/曲线进 storage buffer，零运行时编译卡顿 |
| **GPU 内存与生命周期管理** | 每 Emitter 分配固定/增长 SoA Buffer，支持 CPU 与 GPU 双后端 | 固定 `Capacity` 预分配 Attribute Buffer + Alive/Dead/Indirect 列表；Strip 额外分配链索引 | 统一/分批 Effect Buffer + Indirect Dispatch/Draw + Ping-Pong Alive 列表 | 固定 `amount` 环形粒子缓冲区（每帧遍历全部槽位，无紧凑 Alive 列表） | **Pooled Arena + DeadList + Ping-Pong AliveList + `dispatchWorkgroupsIndirect`**（避免遍历死粒子，适配 lavapipe/集显） |
| **子发射器（GPU 事件）** | 标准 Event Handler **仅限 CPU** [S1]；GPU 需绕道 Simulation Stages / Data Interface 采样 | 原生 **GPU Events**（`Trigger Event On Die/Rate`），直接携带位置/速度/颜色负载到子 Context | 原生 GPU `EmitSpawnEventModifier` 写入 GPU Event Buffer，子 Effect 消费 [S10] | 原生 GPU `sub_emitter`（死亡/碰撞/定频触发目标 `GPUParticles3D`）[S11] | **同 `.ivfx` 内按拓扑序执行的 GPU Event Queue**（死亡/碰撞直接写事件，子发射器同帧消费，零 CPU 回读） |
| **碰撞** | 深度缓冲（Depth Buffer）、Distance Field（Global SDF）、解析平面、CPU 射线 | 深度缓冲、SDF Texture、解析形状（平面/球/盒） | 仅解析形状/自定义表达式（无内置场景深度或 SDF） | `GPUParticlesCollision3D`（Box/Sphere/SDF3D/HeightField3D 节点）[S11] | **四档统一接口**：`none` / `plane` / `depthBuffer`（上一帧深度）/ `globalSdf`（与 GI 共享） |
| **Ribbon / Trail** | 独立 `Ribbon Renderer`，按 `Ribbon ID` + `Ribbon Link Order` 排序连接 [S3][S4] | `ParticleStrip` 专用拓扑与 `stripIndex` / `particleIndexInStrip` 索引 [S6] | `Ribbon` 渲染器 + GPU 排序 Pass + Indirect 缓冲 [S10] | `trail_enabled` + `RibbonTrailMesh` / `TubeTrailMesh`（存历史段）[S11] | **单条 Ribbon 走无排序环形索引，多条 Ribbon 走 `(ribbonId, spawnSeqId)` GPU Bitonic 排序**，单次 `drawIndirect` |
| **Mesh 粒子** | `Mesh Renderer`（支持多 Mesh、LOD、材质覆盖） | `Mesh Output` + `DrawMeshInstancedIndirect` | 支持自定义 Mesh 实例化 | `draw_passes`（最多 4 个 Mesh 共享模拟数据）[S11] | **直接复用 `GeometryPool` Cluster Vertex Pulling + `drawIndirect`**，无需独立顶点缓冲 |
| **AI Agent 可读/可写性** | 差（二进制 `.uasset` 节点图） | 差（YAML 序列化图节点连线） | 中（需写 Rust 代码编译） | 良（`.tres` 文本属性，但子发射器依赖场景树节点路径） | **极佳**：规范 TOML（`.ivfx`），JSON Schema 驱动校验，单文件自包含多发射器与子发射器索引 |

### 1.2 从四家引擎提炼的 Icicle 设计原则

1. **取 Niagara / VFX Graph 之"复合特效资产边界"**：一个火球或受击特效通常包含"核心闪光 + 飞溅火星 + 滞留烟雾 + 拖尾 Ribbon"，它们应当住在**同一个 `.ivfx` 文件**中（`[[emitters]]` 数组），作为一个 `Asset Handle` 挂在单个 `ParticleSystem` Entity 上，而不是像 Godot 或早期 Hanabi 那样拆成 4 个子 Entity 拼装。
2. **取 Godot 4 `ParticleProcessMaterial` 之"数据驱动固定内核"**：放弃节点图与 JIT WGSL 拼接。Icicle 的目标是面向 AI agent 与零构建开发循环（ADR-0009/0051），如果改一条颜色曲线或切一个力场就要触发 WGSL 重编译与 `PipelineCache` 异步挂起，热重载和 agent 迭代体验都会受损。把发射形状、力场、曲线采样、碰撞全部编码进定长 GPU 参数结构，所有仿真逻辑由一套静态 WESL Compute Shader 驱动。
3. **取 VFX Graph / Hanabi 之"全 GPU 间接流水线 + GPU 子发射器"**：在 WebGPU（尤其 Dawn lavapipe 和集成显卡）上，像 Godot 那样每帧遍历全部 `capacity` 槽位会在发射器空闲或低频爆发时白白消耗 ALU 和顶点着色器。用 `DeadList + Ping-Pong AliveList + dispatchWorkgroupsIndirect + drawIndirect`，空闲发射器只需 0 个模拟 workgroup 和 0 个绘制实例；子发射器事件在 GPU 内部闭环流转，绝不回读 CPU。
4. **避开 Niagara GPU Events 的坑**：Niagara 的传统事件系统因为绑定了 CPU 拦截而无法直接服务 GPU 发射器 [S1]。Icicle 从第一天就把所有模拟固定在 GPU Compute，子发射器事件只允许按有向无环图（DAG）指向同一 `.ivfx` 内序号靠后的 Emitter，确保单次帧内模拟 pass 即可闭环完成。

---

## 2. 作者资产模型（`.ivfx` TOML，`icicle.vfx` Asset Kind）

### 2.1 文件格式与 ADR-0041 / ADR-0046 集成

按照 ADR-0041 与 ADR-0046 的约定：
- **Asset Kind**：`icicle.vfx`（版本通过文件顶层 `format = "icicle.vfx@1"` 标识）。
- **扩展名**：`.ivfx`，由 `VfxAssetKind`（`defineAssetKind`）认领，不走 Importer，直接解析 TOML/JSON 文本。
- **规范 TOML 发射**：`VfxAssetKind.author(json)` 直接调用 `tomlText(json, vfxJsonSchema)`（`packages/core/src/toml.ts`）。
  - 实查 `packages/core/src/toml.ts` 第 156–163 行：`tomlText` 会自动把 JSON Schema 中 `items.type === "object"` 的数组写成 `[[...]]` 表数组（如 `[[emitters]]`、`[[emitters.spawn.bursts]]`），而把嵌套数值元组数组（如曲线关键帧 `[[0.0, 1.0], [1.0, 0.0]]`）紧凑内联输出。
  - 因此，`emitters` 和 `bursts` 采用对象数组（可读性高、git diff 颗粒度细），而 `sizeOverLife`、`colorOverLife` 等采样曲线采用**元组关键帧数组**（`[t, value]` / `[t, r, g, b, a]`），既避免每个关键帧占 4 行表头，又与 GPU 打包布局一一对应。
- **零额外改造即可获得的资产管线能力**：
  - `asset.write`：经 `VfxAssetKind.author` 按 `vfxJsonSchema` 键序与浮点/整数规则写出确定字节。
  - `asset.move` / `asset.broken_refs` / `asset.referrers`：`packages/core/src/asset-authoring.ts` 的 `documentRefs` 递归扫描所有作者资产里的字符串值，只要 `.ivfx` 中纹理、网格引用写作 `"icicle.texture:<path>"`、`"icicle.mesh:<path>"`，移动重命名、断引用检查与反向引用查询自动生效。
  - 依赖级联加载：`VfxAssetKind.decode(bytes, ctx)` 遍历所有 emitter 的 `render.texture` 与 `render.mesh`，调用 `ctx.load(ref)`，并在解码期校验：Emitter 数量上限（默认 ≤ 16）、子发射器 `sourceEmitter < currentEmitter`（静态无环 DAG，避免运行时死循环）、单发射器 `capacity` 上限（默认 ≤ 262,144）。
  - `Asset Preview` 与热重载：支持 `asset.preview` 不落盘预览与 dev server 文件监听热重载；热重载在 `First` 阶段生效，渲染侧检测资产 `generation` 变化后，原地更新该发射器的 GPU Config（若 `capacity` 或 `render.mode` 变化则平滑重分配其槽位段）。
  - `icicle bake`：与 `.iscene` / `.imaterial` 一致，先做 `asset.broken_refs` 检查，再将 `.ivfx` 原文按内容 hash 写入 `<out>/baked/` 并登记到 `manifest.json`。
  - 匿名资产内联：`VfxAssetKind.inline` 返回规范 JSON 对象，允许代码创建的匿名特效随 `.iscene` 保存。

### 2.2 完整 `.ivfx` TOML 结构规范

```toml
format = "icicle.vfx@1"

# 可选：特效级元信息（供 Editor 与裁剪用）
boundsHalfExtent = [3.0, 3.0, 3.0]

[[emitters]]
name = "sparks"
capacity = 2048
simulationSpace = "world"   # "world" | "local"
duration = 2.0              # 秒；单次循环时长
looping = true
startDelay = 0.0
prewarm = false             # true 时首次激活按固定步长（1/60s）预模拟一个 duration

[emitters.spawn]
rate = 120.0                # 粒子/秒
# 可选：子发射器触发配置（仅当由同文件前序 emitter 触发时填写）
# subEmitter = { source = 0, trigger = "onDeath", count = 8, inheritVelocity = 0.35, inheritColor = true }

[[emitters.spawn.bursts]]
time = 0.0
count = 64
cycles = 1                  # 0 表示无限循环
interval = 0.5

[emitters.shape]
kind = "cone"               # "point" | "sphere" | "hemisphere" | "box" | "cone" | "circle" | "ring"
radius = 0.25
angle = 0.45                # 弧度（cone 半顶角 / circle 扇角）
thickness = 1.0             # 0.0 = 仅表面/边缘，1.0 = 充满体积
halfExtents = [0.5, 0.5, 0.5]  # 仅 box 使用
offset = [0.0, 0.0, 0.0]

[emitters.init]
lifetime = [0.4, 0.9]       # [min, max] 秒
speed = [3.0, 7.5]          # [min, max] 米/秒（沿 shape 外法线或随机方向）
velocityBias = [0.0, 1.5, 0.0]
size = [0.06, 0.14]         # [min, max] 米
rotation = [0.0, 6.283185]  # [min, max] 弧度（2D 平面/Billboard 自旋或 Mesh 初始偏航）
angularVelocity = [-3.0, 3.0]
color = [1.0, 0.85, 0.4, 1.0]         # 线性 RGBA（或 colorB 构成双色随机插值）
colorB = [1.0, 0.45, 0.1, 1.0]
flipbookFrame = [0, 0]      # [minFrame, maxFrame] 随机初始帧

[emitters.update]
gravity = [0.0, -9.8, 0.0]
drag = 1.2                  # 线性速度阻尼（1/s）
alignToVelocity = true
# 曲线关键帧（最多 8 个停靠点，按 t ∈ [0, 1] 升序，GPU 线性插值）
sizeOverLife = [
  [0.0, 1.0],
  [0.7, 0.6],
  [1.0, 0.0],
]
colorOverLife = [
  [0.0, 2.5, 1.8, 0.6, 1.0],   # HDR 线性 RGB（>1.0 可触发 Bloom）+ Alpha
  [0.5, 1.5, 0.5, 0.1, 0.9],
  [1.0, 0.3, 0.05, 0.0, 0.0],
]
flipbookFps = 0.0           # >0 按帧率播；<=0 且 flipbookCycles>0 按生命周期播完
flipbookCycles = 0.0

[emitters.update.turbulence]
strength = 2.0              # 3D Curl Noise 强度（m/s²）
frequency = 1.5             # 空间频率（1/m）
scrollSpeed = 0.8           # 噪声场时间滚动速度

[emitters.update.localForce]
kind = "none"               # "none" | "attractor" | "vortex"
center = [0.0, 0.0, 0.0]    # 相对发射器局部空间
axis = [0.0, 1.0, 0.0]      # vortex 旋转轴
strength = 0.0
falloff = 1.0               # 距离衰减幂次

[emitters.update.collision]
mode = "plane"              # "none" | "plane" | "depthBuffer" | "globalSdf"
planeNormal = [0.0, 1.0, 0.0]
planeDistance = 0.0         # dot(p, n) = d
bounce = 0.45               # 恢复系数 [0, 1]
friction = 0.2              # 切向摩擦 [0, 1]
killOnHit = false
thickness = 0.05            # depthBuffer 碰撞厚度阈值（米）

[emitters.render]
mode = "stretchedBillboard" # "billboard" | "stretchedBillboard" | "horizontalBillboard" | "ribbon" | "mesh"
blend = "additive"          # "alpha" | "additive" | "premultiplied"
texture = "icicle.texture:vfx/spark.png"
flipbook = [1, 1]           # [cols, rows]
# mesh = "icicle.mesh:vfx/shard.glb#Shard"   # mode = "mesh" 时必填
softParticleFade = 0.35     # 深度软化距离（米），0 表示禁用
lit = "unlit"               # "unlit" | "lit"（采样太阳光+阴影 + icicle::gi::irradiance）
sortMode = "none"           # "none" | "byDistance" | "byAge"
velocityStretch = 0.12      # stretchedBillboard 沿速度拉伸系数（秒）
minStretchLength = 0.05
# ribbon = { width = 0.15, uvMode = "stretch", uvTileLength = 1.0, minVertexDistance = 0.05 }
castShadow = false          # 预留字段（仅 mesh 模式未来可选）

[[emitters]]
name = "impact_smoke"
capacity = 512
simulationSpace = "world"
duration = 2.0
looping = true

[emitters.spawn]
rate = 0.0
subEmitter = { source = 0, trigger = "onCollision", count = 2, inheritVelocity = 0.15, inheritColor = false }

[emitters.shape]
kind = "sphere"
radius = 0.05
thickness = 1.0

[emitters.init]
lifetime = [0.6, 1.2]
speed = [0.2, 0.8]
size = [0.2, 0.4]
rotation = [0.0, 6.283185]
angularVelocity = [-0.8, 0.8]
color = [0.35, 0.35, 0.38, 0.65]

[emitters.update]
gravity = [0.0, 0.6, 0.0]
drag = 2.0
sizeOverLife = [[0.0, 0.4], [0.4, 1.0], [1.0, 1.6]]
colorOverLife = [[0.0, 0.35, 0.35, 0.38, 0.0], [0.15, 0.35, 0.35, 0.38, 0.55], [1.0, 0.2, 0.2, 0.22, 0.0]]

[emitters.render]
mode = "billboard"
blend = "premultiplied"
texture = "icicle.texture:vfx/smoke_4x4.png"
flipbook = [4, 4]
softParticleFade = 0.6
lit = "lit"
sortMode = "byDistance"
```

### 2.3 曲线烘焙与 GPU 存储布局

不在 GPU 上做动态长度数组指针追踪。每个 Emitter 的 `sizeOverLife`（最多 8 个 `[t, v]`）与 `colorOverLife`（最多 8 个 `[t, r, g, b, a]`）在加载/热重载时于 CPU 侧预处理：
- 若用户写了 $K \le 8$ 个关键帧，按 `t` 升序补齐到 8 槽（末尾重复最后一帧，记录 `count`）；
- GPU 端 `sample_curve_f32` / `sample_curve_vec4` 用最多 7 次线性比较（分支极少、常量级寄存器）即可在任意归一化年龄 $u = \text{clamp}(\text{age}/\text{lifetime}, 0, 1)$ 处精确线性插值；
- 相比烘焙 1D LUT 纹理，**8-stop 解析关键帧省去了动态纹理页分配、避免了过滤边缘误差，且修改 `.ivfx` 仅需 `writeBuffer` 几百字节即可即时生效**。

---

## 3. ECS 组件设计与确定性契约（ADR-0003 / ADR-0011 / ADR-0051）

### 3.1 ECS Component 定义

遵循 ADR-0011（固定 WGSL 兼容列布局、注册名+版本号）与 ADR-0051（`defineComponent` 链式修饰符、无装饰器）：

1. **`icicle.ParticleSystem`（v1）** — 挂在场景 Entity 上实例化一个 `.ivfx` 特效：
   - `effect: asset("icicle.vfx")` — 引用的特效资产；
   - `playing: u32`（bool 标志位，默认 `1`）— 是否推进模拟与发射；
   - `loop: enumOf("asset", "on", "off")`（默认 `"asset"`）— 覆盖或沿用 `.ivfx` 内的 `looping`；
   - `playbackSpeed: f32.default(1.0).bounds(0, 10)` — 播放倍速；
   - `seed: u32.default(0)` — 实例确定性种子；`0` 表示由 Entity 首次激活时从 `Rng` Resource 或稳定 `SceneId` hash 派生（若要跨场景编辑绝对固定，作者/agent 显式写非零种子）；
   - `emissionScale: f32.default(1.0).bounds(0, 100)` — 运行时发射率倍率（例如按角色速度或引擎油门动态调火花密度）；
   - `time: f32.default(0.0)` — 当前确定性播放时间（秒），属于状态，进入 Scene 与 World Hash；
   - `stepCount: u32.default(0)` — 自启动/重置以来的模拟步数，供 GPU PRNG 消费，属于状态，进入 World Hash；
   - `resetNonce: u32.default(0)` — 递增即通知渲染侧清空粒子池并重新 `prewarm`（支持脚本/agent 确定性重启特效）；
   - `requires: [Transform, InheritedVisibility]`，`track: true`（产生 `Lifecycle Message` 供 Extract 分配/回收 GPU 粒子池槽位）。
   - *注*：若 Entity 在 2D 场景中需要按层穿插排序，额外挂现有的 `Sorting` Component（`packages/render/src/extract/sprites.ts`），不污染 `ParticleSystem` Schema。

2. **`icicle.ParticleForceField`（v1）** — 场景级或局部力场 Entity，让物理、风场、黑洞、爆炸冲击波实时驱动 GPU 粒子：
   - `kind: enumOf("wind", "attractor", "repulsor", "vortex", "turbulence")`
   - `shape: enumOf("global", "sphere", "box")` — 作用范围（`global` 影响全场景，`sphere`/`box` 由 `radius`/`halfExtents` 与 `GlobalTransform` 限定）；
   - `strength: f32.default(5.0)` — 力/加速度大小（m/s²）；
   - `radius: f32.default(5.0).bounds(0.001, 10000)` — 衰减半径；
   - `falloff: f32.default(1.0).bounds(0, 4)` — 衰减指数；
   - `direction: vec3f.default([1, 0, 0])` — `wind` 方向或 `vortex` 旋转轴（经 `GlobalTransform` 旋转至世界空间）；
   - `halfExtents: vec3f.default([1, 1, 1])` — `box` 形状半尺寸；
   - `frequency: f32.default(1.0)` — `turbulence` 空间频率；
   - `enabled: u32.default(1)` — 开关位；
   - `requires: [Transform]`。
   - Extract 阶段将最多 `MAX_FORCE_FIELDS = 64` 个启用的 `ParticleForceField` 按稳定迭代顺序（ADR-0011 保证）打包上传至 `force_fields` storage buffer。

### 3.2 确定性契约（ADR-0003）落地方案

ADR-0003 明确规定：
> 同一 Host 构建内，初始 Scene、随机种子、输入脚本和 `dt` 序列相同，World Hash 必须相同且与 Worker 数量无关；gameplay 永远不依赖 GPU 回读，渲染结果用带容差的 Golden Image 比对。

粒子系统采用 **CPU 确定性时钟与计数 + GPU 无状态哈希 PRNG** 的严格分工：

1. **CPU 侧（`icicle.particles.tick` System，注册在 `Update` Schedule）**：
   - 因 `Update` 在 Edit Mode 下为 `edit: "skip"`（`packages/core/src/app.ts:147-150`），Edit Mode 自动冻结 `time` 与 `stepCount`，不漂移 World Hash。
   - 每 Step 仅读取 `Time.dt`（绝不读 `performance.now()`）：
     - `dtEff = playing ? Time.dt * playbackSpeed : 0`
     - `prevTime = sys.time; sys.time += dtEff; sys.stepCount += (dtEff > 0 ? 1 : 0)`
   - **纯函数计算本帧每个 Emitter 的精确发射数 `spawnCount`**（不需要在 Component 里存浮点误差累积状态！）：
     - 连续发射（`rate`）：利用精确区间计数
       $$\text{spawnRateCount} = \lfloor \text{clamped}(t_1) \cdot r \rfloor - \lfloor \text{clamped}(t_0) \cdot r \rfloor$$
       （其中 $r = \text{rate} \cdot \text{emissionScale}$，跨循环周期自动折算周期数）——**完全无状态、可随 `time` 任意回放与存档往返！**
     - 定时爆发（`bursts`）：统计落在区间 $(t_0, t_1]$ 内的触发次数 $\times \text{burst.count}$。
     - 累计发射序号 `spawnSeqBase` 同样可由 $t_0$ 精确闭式算出，或存于每实例的渲染侧派生状态（重建时由 `time` 精确复算）。
2. **GPU 侧（无状态计数器 PRNG）**：
   - 采用 32 位 **PCG-RXS-M-XS / PCG Hash**（WGSL 原生 `u32` 运算，无 64 位整数依赖，WebGPU T0/T1/T2 与 Dawn lavapipe 逐位一致）：
     ```wgsl
     fn pcg_hash(v: u32) -> u32 {
       let state = v * 747796405u + 2891336453u;
       let word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
       return (word >> 22u) ^ word;
     }

     fn rand_u32(seed: u32, seq: u32, channel: u32) -> u32 {
       return pcg_hash(pcg_hash(seed ^ (seq * 0x9e3779b9u)) ^ (channel * 0x85ebca6bu));
     }

     fn rand_f32(seed: u32, seq: u32, channel: u32) -> f32 {
       return f32(rand_u32(seed, seq, channel) >> 8u) * (1.0 / 16777216.0);
     }
     ```
   - **关键性质**：粒子出生时的所有随机属性（位置、速度、生命周期、尺寸、旋转、颜色）都由 `(emitterSeed, spawnSeqId, channel)` 决定，**与该粒子从 `DeadList` 弹出的物理槽位号、与 `atomicAdd` 在 SIMD lane 间的完成顺序完全解耦**！
   - 粒子每帧 `simulate` 若有随机扰动，则用 `(particle.seed, stepCount, channel)`，同样与 `AliveList` 索引顺序无关。
   - **渲染顺序确定性**：
     - `additive` 混合满足交换律；
     - `alpha` / `premultiplied` 开启 `sortMode: "byDistance" | "byAge"` 时，排序键以 `particle.seed`（低位为 `spawnSeqId`）作平局决胜，消除同距离闪烁；
     - `ribbon` 严格按 `spawnSeqId` 连接，不依赖 `AliveList` 顺序。
3. **Edit Mode 与预览（`VfxPreview`）**：
   - 类比 `GLOSSARY.md` 中的 `Pose Preview`：Edit Mode 下 World 静止，但 Editor 或 agent 可调用 `particles.preview` 在渲染侧设置某个 `ParticleSystem` Entity（或独立 `.ivfx` 资产）的预览播放或时间轴拖动（`scrubTime`）。
   - 拖动到任意时刻 $T$ 时，渲染侧清零该发射器 GPU 槽位并按固定子步长 $\Delta t = 1/60\text{s}$ 连续 dispatch $\lceil T \cdot 60 \rceil$ 次（带上限如 300 步防卡顿），完全不修改 ECS World，也不污染 World Hash 与 Undo 栈。

---

## 4. GPU Compute 模拟管线与内存布局（T0/T1/T2 + Dawn lavapipe）

### 4.1 统一 Arena 缓冲架构与 WebGPU 绑定预算

为兼顾大量中小型特效（几十到几百个活跃发射器）与大型单发射器（10 万+ 粒子），同时严格控制 WebGPU 默认上限 **`maxStorageBuffersPerShaderStage = 8`** [S13] 与 **`maxStorageBufferBindingSize = 128 MiB`**，采用**统一池化 Arena（Slab/Free-list 分配器）**：

所有活跃的 GPU Emitter 实例（简称 `EmitterSlot`）在以下 6 个共享 GPU Buffer 中各占一段连续子区间 `[base, base + capacity)`，由 Extract/Session 侧的 Free-List 分配器管理（扩容时双倍重建并复制，与 `GeometryPool` / `SpritePool` 策略一致）：

| 绑定 | Buffer 名 | 用途 Flags | 布局说明 | 64K / 1M 粒子占用 |
| :--- | :--- | :--- | :--- | :--- |
| `b0` (uniform) | `SimFrameUniform` | `UNIFORM \| COPY_DST` | `dt`, `elapsed`, `emitterCount`, `forceFieldCount`, `flags`, `prevViewClip`（深度碰撞用） | 160 B |
| `b1` (ro storage) | `emitterConfigs` | `STORAGE \| COPY_DST` | 每活跃 Emitter 一条 `EmitterGpuConfig`（**512 B 对齐**，含世界变换、出生计数、形状/力场/碰撞参数、8-stop 尺寸与颜色曲线、子发射器路由） | 128 个 Emitter = 64 KiB |
| `b2` (ro storage) | `forceFields` | `STORAGE \| COPY_DST` | 最多 64 个 `ForceFieldGpu`（每条 64 B） | 4 KiB |
| `b3` (rw storage) | `particles` | `STORAGE \| COPY_DST \| COPY_SRC` | 统一 `array<Particle>`，**64 B/粒子**（16 字节对齐） | 64K = 4 MiB；1M = 64 MiB |
| `b4` (rw storage) | `lists` | `STORAGE \| COPY_DST \| COPY_SRC` | **三合一索引池**：每个 Emitter 占 `3 * capacity` 个 `u32`：<br>• `[0 .. cap)`: `DeadList` 栈<br>• `[cap .. 2*cap)`: `AliveA`<br>• `[2*cap .. 3*cap)`: `AliveB` | 64K = 768 KiB；1M = 12 MiB |
| `b5` (rw storage + indirect) | `counters` | `STORAGE \| INDIRECT \| COPY_DST \| COPY_SRC` | 每 Emitter 占 **64 字节（16 个 `u32`）**，同时包含原子计数与 GPU 间接参数！详见下表 | 128 个 Emitter = 8 KiB |
| `b6` (rw storage) | `events` | `STORAGE` | 子发射器事件环形/追加缓冲，每条 `SubEmitterEvent` 48 B（每个可被触发的子 Emitter 预留 `eventCap` 槽，默认 1024） | 32 个子 Emitter = 1.5 MiB |

> **关键设计收益**：把 `DeadList`、`AliveA`、`AliveB` 合并到单个 `lists` buffer，把原子计数与 `dispatchWorkgroupsIndirect` / `drawIndirect` 参数合并到单个 `counters` buffer 后，**Compute 阶段总计仅占用 6 个 storage buffer**，在默认上限 8 以内仍留出 **2 个冗余槽位**，可直接绑定可选的 `icicle.globalSdf`（3D 纹理/缓冲）或 `prevSceneDepth`（`texture_depth_2d`），绝不触发 WebGPU 绑定数超限！

### 4.2 精确结构体内存布局（WGSL host-shareable）

#### `Particle`（严格 64 字节 = 4 × `vec4`）

```wgsl
struct Particle {
  // 0..15: 位置（世界或局部空间）+ 归一化前年龄（秒）
  pos_age: vec4f,         // xyz = position, w = age
  // 16..31: 速度（m/s）+ 总寿命（秒）
  vel_life: vec4f,        // xyz = velocity, w = lifetime
  // 32..47: 初始颜色/当前渲染用基础颜色（线性 RGBA，乘上 colorOverLife 得到最终色）
  color: vec4f,           // rgba
  // 48..63: 紧凑标量属性
  size: f32,              // 初始尺寸（米）
  rotation: f32,          // 当前自旋角（弧度）
  angular_vel: f32,       // 角速度（弧度/秒）
  seed_ribbon: u32,       // 低 20 位 = spawnSeqId（亦作 PRNG seed 源），高 12 位 = ribbonId / flags
}
```
*为什么把 `pos`/`age`、`vel`/`life` 打包进 `vec4f`？* 既消除 WGSL `vec3f` 的 4 字节对齐空洞，又让每个粒子正好占满一条 64B GPU Cache Line，读取带宽利用率 100%。对于 `mesh` 粒子的 3D 旋转，角速度轴由 `pcg_hash(seed_ribbon)` 确定性派生，绕随机轴旋转角为 `rotation`，无需在粒子里额外存 16 字节四元数！

#### `EmitterCounters`（每 Emitter 64 字节 = 16 个 `u32`，同时是 Indirect Buffer）

```wgsl
struct EmitterCounters {
  // Offset 0 (bytes 0..11): dispatchWorkgroupsIndirect 参数（simulate pass）
  sim_dispatch_x: u32,
  sim_dispatch_y: u32,    // 恒为 1
  sim_dispatch_z: u32,    // 恒为 1
  // Offset 3 (byte 12): 本帧 ping-pong 方向（0 = 读 AliveA 写 AliveB；1 = 读 AliveB 写 AliveA）
  ping_pong: u32,

  // Offset 4 (bytes 16..31): drawIndirect 参数（16 字节对齐，符合 WebGPU drawIndirect 4×u32 格式！）
  draw_vertex_count: u32,
  draw_instance_count: u32,
  draw_first_vertex: u32,
  draw_first_instance: u32, // T1/T2 写 emitter 索引或 0；T0 强制写 0

  // Offset 8 (bytes 32..43): dispatchWorkgroupsIndirect 参数（spawn pass，含子发射器事件数）
  spawn_dispatch_x: u32,
  spawn_dispatch_y: u32,  // 恒为 1
  spawn_dispatch_z: u32,  // 恒为 1
  // Offset 11 (byte 44): 本帧实际待发射总数（min(requested + eventCount, deadTop)）
  actual_spawn: u32,

  // Offset 12..15 (bytes 48..63): 原子计数器
  alive_in: u32,          // 本帧 simulate 前存活数（含新 spawn）
  alive_out: atomic<u32>, // 本帧 simulate 后存活数
  dead_top: atomic<u32>,  // DeadList 栈顶指针（初始 = capacity；pop 时 atomicSub，死时 atomicAdd）
  event_count: atomic<u32>, // 上游 Emitter 写入的子发射器事件数
}
```
注意：`counters` 中 `sim_dispatch`（字节偏移 `64*e + 0`）、`draw_args`（字节偏移 `64*e + 16`）、`spawn_dispatch`（字节偏移 `64*e + 32`）全部满足 WebGPU `dispatchWorkgroupsIndirect` / `drawIndirect` 的 **4 字节对齐要求**！

#### `SubEmitterEvent`（48 字节）

```wgsl
struct SubEmitterEvent {
  pos_seed: vec4f,        // xyz = 触发点世界位置, w = bitcast<f32>(parent_seed)
  vel_pad: vec4f,         // xyz = 父粒子速度, w = 触发类型（0=death, 1=collision）
  color: vec4f,           // 父粒子颜色
}
```

### 4.3 每帧 GPU Compute 执行流程（`icicle.particles.simulate`）

整个 `icicle.particles.simulate` 是单个 `FrameFeature`（`scope: "frame"`），每帧先于所有 View 运行一次，内部按拓扑层级编排极简 Compute Pass：

```
FrameFeature "icicle.particles.simulate" (scope: "frame")
 │
 ├─ Pass 0 [init_dead]（仅对本帧新建或 resetNonce 变化的 Emitter dispatch）
 │    写入 DeadList[0..cap-1] = cap-1..0，重置 alive_in=0, alive_out=0, dead_top=cap, event_count=0
 │
 ├─ 按拓扑深度 d = 0 .. maxDepth（普通无子发射器特效只有 d=0 一轮！）：
 │   ├─ Pass 1 [prepare_spawn(d)]（单 workgroup，按该层 Emitter 数 dispatch）
 │   │    计算 actual_spawn = min(cpuSpawnCount + event_count, dead_top)
 │   │    写入 spawn_dispatch_x = ceil(actual_spawn / 64)
 │   │    若启用 prewarm，则在 CPU 侧循环编码多轮 prepare→spawn→simulate
 │   │
 │   ├─ Pass 2 [spawn(d)]（对层内每个 Emitter 调 dispatchWorkgroupsIndirect(counters, 64*e + 32)）
 │   │    从 DeadList 弹出槽位 idx = dead_list[dead_base + (old_top - 1 - gid)]
 │   │    用 pcg_hash(emitterSeed, spawnSeqBase + gid, ch) 生成 shape 位置、初速、寿命、尺寸、旋转、颜色
 │   │    若来自 SubEmitterEvent，继承父 pos / vel*inheritVelocity / color
 │   │    把 idx 追加到当前 AliveIn 列表尾部，更新 alive_in（Ribbon 模式同步写入环槽 spawnSeq % cap）
 │   │
 │   ├─ Pass 3 [prepare_sim(d)]（单 workgroup）
 │   │    写入 sim_dispatch_x = ceil(alive_in / 64)，清零 alive_out 与下游待写入的 event_count
 │   │
 │   └─ Pass 4 [simulate(d)]（对层内每个 Emitter 调 dispatchWorkgroupsIndirect(counters, 64*e + 0)）
 │        读取 idx = alive_in_list[gid]，加载 Particle p
 │        p.age += dt
 │        if (p.age >= p.lifetime):
 │          压回 DeadList（dead_list[atomicAdd(&dead_top, 1)] = idx）
 │          若配置了 onDeath 子发射器：向 events 写入 SubEmitterEvent（atomicAdd(&child.event_count, N)）
 │          return
 │        积分力场：gravity + 线性 drag + localForce(attractor/vortex) + 3D Curl Noise + 场景 ForceFields
 │        碰撞检测：plane / prevSceneDepth / globalSdf → 反弹、摩擦、killOnHit、onCollision 子发射器事件
 │        更新 p.pos、p.vel、p.rotation += p.angular_vel * dt，写回 particles[idx]
 │        追加到 AliveOut 列表（alive_out_list[atomicAdd(&alive_out, 1)] = idx）
 │
 └─ Pass 5 [finalize_indirect]（单 workgroup，覆盖全部活跃 Emitter）
      翻转 ping_pong ^= 1，令 alive_in = alive_out
      按 render.mode 填充 drawIndirect 4×u32：
        • billboard / stretched / horizontal：vertexCount = 6, instanceCount = alive_out
        • ribbon（单条）：vertexCount = 6, instanceCount = max(alive_out, 1) - 1
        • mesh：vertexCount = (clusterCount == 1 ? 3*triCount : 384), instanceCount = alive_out * clusterCount
      T1/T2: draw_first_instance = 0（或合批基址）；T0: draw_first_instance = 0
```

> **为什么需要按拓扑深度分组 `d = 0..maxDepth`？**  
> 无子发射器的特效（90% 情况）`maxDepth = 0`，全帧只需 1 轮共 5 个极轻量的 Compute Dispatch；带子发射器链（如火箭 `d=0` → 爆炸 `d=1` → 烟尘 `d=2`）时，`d=0` 的 `simulate` 写出的死亡/碰撞事件会在同一帧内立刻被 `d=1` 的 `spawn` 消费，**零帧延迟**，且无需 CPU 介入！

### 4.4 3D Curl Noise 湍流与碰撞实现要点

- **3D Curl Noise（无散度湍流）**：
  - 使用解析导数 Simplex 3D Noise（或 3 通道偏移的哈希梯度噪声，无需 3D 预计算噪声纹理），计算势场 $\vec{\Psi}(p) = (\psi_x, \psi_y, \psi_z)$ 的旋度 $\nabla \times \vec{\Psi}$：
    $$\vec{a}_{\text{curl}} = \left(\frac{\partial \psi_z}{\partial y} - \frac{\partial \psi_y}{\partial z},\; \frac{\partial \psi_x}{\partial z} - \frac{\partial \psi_z}{\partial x},\; \frac{\partial \psi_y}{\partial x} - \frac{\partial \psi_x}{\partial y}\right)$$
  - 用中心有限差分（$\epsilon = 10^{-3}$）仅需 6 次标量噪声求值，代码约 45 行 WGSL，在 T0/T1/T2 与 lavapipe 上完全一致且无纹理绑定消耗。
- **四种碰撞模式**：
  1. `none`：零开销。
  2. `plane`：世界空间半空间检测 `dot(p, n) < d`，精确解析法线反弹 `v' = v - (1 + bounce) * dot(v, n) * n` 与切向摩擦 `v_t *= (1 - friction)`。适用于地面/水面，Headless 与 2D/3D 全兼容。
  3. `depthBuffer`：读取上一帧主 3D View 的 `prevSceneDepth`（通过 Render Graph 的 `history` 或 `FrameFeature` 保留上一帧拷贝）与 `prevClipFromWorld`；将粒子投影到上一帧 NDC，比较 Reversed-Z 深度：当粒子位于表面后方且穿透距离 `< thickness` 时，通过邻域 3 个深度像素重建视图/世界法线并反弹。
  4. `globalSdf`：当全局 GI / Global SDF Feature 发布 `icicle.globalSdf`（3D 距离场纹理 + 边界 uniform）时，在 `simulate` 中直接采样 SDF 距离 `d` 与四面体中心差分梯度 `n = normalize(∇SDF)`；全 3D、视角无关、不丢屏幕外碰撞！若当前 App 未启用 Global SDF，解码或运行期自动降级为 `none` 并记录一次 `warn` 日志。

### 4.5 可选 GPU 排序（Alpha 混合与多条 Ribbon）

仅对 `sortMode !== "none"` 或多条 Ribbon 的 Emitter 执行（绝大多数 `additive` 火花与不透明 Mesh 粒子直接跳过）：
- **算法**：在单个 Compute Pass 内执行 **Workgroup Local Bitonic Sort + Global Bitonic Merge**（排序键值打包为 `u32`：
  - `byDistance`：将相机距离转成 16 位单调无符号整数（从远到近降序）放入高 16 位，`spawnSeqId & 0xffff` 放入低 16 位作确定性平局决胜；
  - `byAge`：归一化年龄量化为高 16 位，老粒子先画；
  - 多条 `ribbon`：`ribbonId` 占高 12 位，`spawnSeqId` 占低 20 位）。
- **为什么选 Bitonic Sort 而不是 Radix Sort？**
  - 按 ADR-0004，Icicle 必须兼容无 `subgroups` 的 T0/T1、Firefox 与 Dawn lavapipe；
  - 单个特效 Emitter 的需要排序的透明烟雾通常在 $64 \sim 4096$ 粒子之间；对 $N \le 4096$，纯共享内存（`var<workgroup>`) + 少量全局合并的 Bitonic Sort 只需约 70 行 WGSL、零前缀和临时缓冲、**与 WebGPU 任何硬件与 lavapipe 100% 兼容**。
- **距离排序的 View 相关性**：`byAge` 与 `ribbon` 排序与相机无关，放在 `icicle.particles.simulate`（FrameFeature）中每帧排一次；`byDistance` 依赖相机位置，放在 `icicle.particles.render`（ViewFeature）中该 View 绘制前对 `alive_list` 的临时副本排序（或若全帧只有 1 个主 View，则复用单份排序缓冲）。

---

## 5. Render Graph 集成、软粒子、受光与 2D 融合

### 5.1 3D Forward+ Render Path 集成与 `depthReadOnly` 增强

对照 `packages/render/src/forward-plus/forward-plus.ts`（第 528–544 行）：
```ts
// icicle.forwardPlus 现行顺序：
// icicle.cull → icicle.shadow → icicle.prepass → icicle.opaque → icicle.wireframe → icicle.outline
//   → [★ 插入 icicle.particles.render ★] → icicle.tonemap → icicle.view_mode → icicle.grid → icicle.highlight → icicle.debug_draw
```

- **锚点声明**：
  - `icicle.particles.simulate`：`scope: "frame"`，`publishes: ["icicle.particlePool", "icicle.particleLists", "icicle.particleCounters", "icicle.particleConfigs"]`。
  - `icicle.particles.render`：`scope: "view"`，`after: ["icicle.opaque", "icicle.outline"]`，`before: ["icicle.tonemap"]`。
- **渲染目标与绑定布局**（与 `forward-plus.ts` 和 `texture-pages.ts` 完全一致）：
  - **Color Attachment**：写入 `icicle.sceneColor`（`rgba16float` HDR，保留 `loadOp: "load"`, `storeOp: "store"`，使 HDR 自发光粒子能被后续 Bloom 与 Tonemap 正确处理）。
  - **Depth Attachment + 软粒子深度采样（关键发现！）**：
    - 实查 `packages/gpu/src/render-graph.ts` 第 427–444 行与第 916–934 行：当前 `RasterPassDeclaration.depth` 始终将深度附件登记为 `write: true`，导致同一 Pass 若同时在 `reads` 中声明 `[depth, "sampled"]`，会被 `checkUsageScope`（第 842 行）拦截，且 `depthAttachment()` 始终输出 `depthLoadOp`/`depthStoreOp` 而未支持 `depthReadOnly: true`。
    - 按 W3C WebGPU 规范 §13.2.1 [S13][S14]：当 `GPURenderPassDepthStencilAttachment.depthReadOnly = true`（且省略 `depthLoadOp` 和 `depthStoreOp`、Pipeline 的 `depthStencil.depthWriteEnabled = false`）时，**允许在同一 Render Pass 内将该 `depth32float` 纹理同时作为只读深度测试附件和 `texture_depth_2d` 采样绑定**（两个独立的 `GPUTextureView`）。
    - **建议对 `packages/gpu/src/render-graph.ts` 做最小扩充（~15 行）**：
      1. `RasterPassDeclaration` 新增 `readonly depthReadOnly?: boolean;`；
      2. `pass()` 中深度附件的 `write` 改为 `!d.depthReadOnly`；
      3. `depthAttachment()` 当 `depthReadOnly` 为 true 时返回 `{ view, depthReadOnly: true }`（不写 `depthLoadOp`/`depthStoreOp`）。
    - **零拷贝软粒子计算（适配 Icicle Reversed-Z）**：
      `forward-plus.ts` 使用 Reversed-Z（`clear: 0`，`depthCompare: "greater"`，近平面 `z_ndc = 1`，远平面 `z_ndc = 0`）。片元着色器中：
      ```wgsl
      // 软粒子深度淡出（透视与正交投影统一通过 ParticleView.inv_proj 解算线性视图深度）
      fn linear_depth(ndc_z: f32) -> f32 {
        let v = particle_view.inv_proj_zw * vec2f(ndc_z, 1.0); // 仅需 inv_proj 的 [2][2], [3][2], [2][3], [3][3]
        return -v.x / v.y;
      }

      fn soft_fade(frag_pos: vec4f, fade_dist: f32) -> f32 {
        if (fade_dist <= 0.0) { return 1.0; }
        let scene_z = textureLoad(scene_depth, vec2u(frag_pos.xy), 0);
        if (scene_z == 0.0) { return 1.0; } // 天空/无穷远
        let delta = linear_depth(scene_z) - linear_depth(frag_pos.z);
        return saturate(delta / fade_dist);
      }
      ```
      粒子渲染管线的深度状态固定为 `depthWriteEnabled: false, depthCompare: "greater-equal"`，硬件 Early-Z 自动剔除被不透明几何完全遮挡的粒子像素，仅对可见像素计算软化渐变！
- **Bind Group 分配（兼容 T0/T1/T2，storage buffer ≤ 5）**：
  - `@group(0)`：Particle Render Group
    - `binding(0)` uniform `ParticleView`（`clip_from_world`, `view_from_world`, `camera_pos`, `camera_right`, `camera_up`, `inv_proj_zw`, `sun_direction`, `sun_color`, `sky`, `ground`, `light_clip_from_world`, `shadow_bias`）
    - `binding(1)` ro storage `particles`
    - `binding(2)` ro storage `lists`（Alive 列表）
    - `binding(3)` ro storage `emitterConfigs`
    - `binding(4)` `texture_depth_2d` `icicle.sceneDepth`
    - `binding(5)` `texture_depth_2d_array` `icicle.shadowMap` + `binding(6)` `sampler_comparison` `shadow_sampler`（用于 `lit` 模式太阳阴影）
    - `binding(7)` ro storage `icicle.geometryPool`（仅 `mesh` 模式管线绑定，共用同一 layout 或独立 mesh layout）
  - `@group(1)`：`pages.bindGroup(table)` — 直接复用 `Renderer.pages` 的 `icicle_texture`（ADR-0025），粒子纹理通过 `TextureHandle` 零绑定切换采样！
  - `@group(2)`：
    - `binding(0)` uniform `EmitterDrawUniform`（`emitterIndex`, `aliveOffset`, `meshVertexBase`, `meshStaticVertexBase`, `meshFirstCluster`, `meshClusterCount`, `meshTriCount`），256 字节动态偏移（`hasDynamicOffset: true`），天然兼容 **T0**（无 `indirect-first-instance`）、**T1** 与 **T2**。

### 5.2 混合模式与光照融合（Unlit / Lit + GI）

- **三种混合模式（对应极少静态 Pipeline 变体）**：
  1. `premultiplied`（推荐默认，兼顾烟雾与发光）：`srcFactor: "one"`, `dstFactor: "one-minus-src-alpha"`；着色器输出 `vec4f(rgb * a, a)`。
  2. `alpha`（标准透明）：`srcFactor: "src-alpha"`, `dstFactor: "one-minus-src-alpha"`。
  3. `additive`（火焰、激光、火花）：`srcFactor: "one"`, `dstFactor: "one"`（或在 `premultiplied` 管线里将输出 alpha 置 `0.0`，与 ADR-0016 2D 技巧一致——可把 `premultiplied` 与 `additive` 合并到同一 GPU Pipeline，进一步减少状态切换！）。
- **静态管线总数**：`renderMode (3: billboard/ribbon/mesh) × blendState (2: premul+add / alpha) × lit (2: unlit / lit)` = **最多 12 条静态 Render Pipeline**，全部按需惰性向 `session.pipelines` 请求，且与场景中 `.ivfx` 数量完全无关！
- **粒子受光（`lit: "lit"`）**：
  - 直接复用 `icicle::gi::irradiance(dir)`（`packages/render/src/forward-plus/shading-models.ts:74-88`）与 `icicle_forward_plus` 的太阳阴影采样：
    - **Billboard / Ribbon 粒子**：用球面近似法线（从粒子中心指向片元 UV 偏移 + 朝向相机方向合成半球法线 `n = normalize(right * (uv.x*2-1) + up * (1-uv.y*2) + forward * 0.7)`），配合半兰伯特/前向散射（Wrapped Diffuse + Henyey-Greenstein 近似相位项）计算太阳直射光与 `sun_shadow(worldPos, n)`，再叠加 `icicle::gi::irradiance(n)`（待全局 DDGI/探针 GI 接入 `icicle::gi::irradiance` 后，粒子自动获得实时多弹跳间接光照，零代码改动！）。
    - **Mesh 粒子**：直接使用从 `GeometryPool` 拉取的真实顶点世界法线 `world_normal`，执行标准直射光 + 阴影 + `icicle::gi::irradiance(n)`。
- **View Mode 协同**：遵循 `forward-plus.ts` 的 `ViewMode`：`wireframe` 模式下可跳过或线框绘制，`unlit` 模式下强制关闭太阳/阴影只输出基色，`depth`/`normals`/`instances` 调试模式下自动跳过不写深度的透明粒子，保持调试视图干净。

### 5.3 2D Render Path（`icicle.2d`）集成

对照 `packages/render/src/features/path-2d.ts`（第 295–306 行）与 ADR-0016：
1. **共享模拟层**：`icicle.particles.simulate`（`scope: "frame"`）对 2D 和 3D 粒子完全通用。2D 特效只需把发射形状选为 `point` / `circle` / `ring` / `box`（`halfExtents.z = 0`）、重力设为 `[0, -9.8, 0]`、`render.mode = "billboard" | "stretchedBillboard" | "ribbon"`，在 $z=0$ 平面自然运行。
2. **两阶段绘制融合**：
   - **阶段 1（基线）**：在 `icicle.2d` 路径中注册 `icicle.particles.render2d` ViewFeature，锚定 `after: ["icicle.transparent2d"]`、`before: ["icicle.tonemap"]`。它复用 `icicle.spriteView`（`clip_from_world`）、`icicle.texturePages`（`@group(1)`）和相同的 Billboard/Ribbon 着色器（仅关闭深度附件与软粒子），直接混合写入 `icicle.sceneColor`（`rgba16float`），不写 `icicle.sceneId`（避免透明烟雾挡住 2D 精灵拾取）。
   - **阶段 2（层间穿插——`Sorted Draw`）**：按 ADR-0016 与 `GLOSSARY.md`，当带有 `ParticleSystem` 的 2D Entity 同时挂有 `Sorting` 组件时，它作为 `Sorted Draw` 注册到 `SpritePool.sorted` 的 `Sort Key` 序列中切分前后精灵段，使 `icicle.transparent2d` 在该 `Sort Key` 处精确插播该 `ParticleSystem` 的 `drawIndirect`——实现"火把粒子在背景墙前、在角色身后"的正确 2D 画家顺序。

### 5.4 设备丢失恢复（ADR-0029）

遵循 ADR-0029（Session Setup 整套重建渲染侧，World 不知情）：
- `ParticlesPlugin.start` 通过 `world.resource(Renderer)?.onSession(...)` 注册 Session Setup 回调：
  - 在新 `GpuSession` 上重新创建 `ParticleRenderer`（包含空 Arena Buffers、Bind Group Layouts、Shader Libraries 与 Render Features），替换 `ParticleRuntime` ObjectResource。
  - 下一次 Step 的 `Extract` 阶段检测到新 `GpuSession`（或新 `ParticleRuntime` 实例）时，自动遍历 World 中所有可见的 `ParticleSystem` 与已加载的 `icicle.vfx` 资产，为其重新分配 Arena 槽位、上传 `EmitterGpuConfig` 并触发 `init_dead`（若 `time > 0` 且处于播放态，可选择快进最近短窗口或从当前时刻继续发射）；**World 里的 `ParticleSystem` 字段分毫不动，World Hash 与未丢设备的对照运行逐位一致**。

---

## 6. Ribbon Trail 与 Mesh 粒子最小稳健实现

### 6.1 Ribbon Trail（相机朝向连接带）

**核心原则**：不维护 GPU 双向链表（极易出现原子竞争和断链），用**单调发射序号**直接定义拓扑。

1. **单条 Ribbon（最常见：剑气、导弹尾迹、魔法轨迹）**：
   - 粒子按 `slot = emitter.base + (spawnSeqId % capacity)` 写入**环形缓冲区**，无需 `DeadList` 栈，也无需任何 GPU 排序！
   - `EmitterCounters` 额外记录 `ringHead`（最老存活粒子的 `spawnSeqId`）与 `ringCount`（当前存活节点数）。
   - `simulate` 更新存活节点的年龄/位置（`world` 空间下节点滞留在发射点，随寿命淡出缩细；`local` 空间下随发射器整体移动）并淘汰队首已死节点。
   - **渲染（单次 `drawIndirect`）**：
     - `vertexCount = 6`（每段 1 个 Quad = 2 三角形），`instanceCount = max(ringCount, 1) - 1`。
     - 顶点着色器对第 `i` 个 instance 取出 4 个连续环节点：`P_prev = ring[max(i-1, 0)]`, `P0 = ring[i]`, `P1 = ring[i+1]`, `P_next = ring[min(i+2, ringCount-1)]`。
     - 在两端点 `P0` 和 `P1` 分别用中心差分切线 `T0 = normalize(P1 - P_prev)`、`T1 = normalize(P_next - P0)` 计算相机朝向侧向量：
       ```wgsl
       fn ribbon_side(tangent: vec3f, world_pos: vec3f) -> vec3f {
         let to_cam = normalize(particle_view.camera_pos.xyz - world_pos);
         let c = cross(tangent, to_cam);
         let len = length(c);
         // 切线几乎正对相机时退回相机右向量，避免 NaN
         return select(particle_view.camera_right.xyz, c / len, len > 1e-4);
       }
       ```
     - 因为 `P1` 在第 `i` 段和第 `i+1` 段使用完全相同的 `T1` 和 `ribbon_side`，**相邻两段在连接处严丝合缝，无裂口、无折叠穿帮**！
     - 宽度的 `sizeOverLife(age / life)` 与 `colorOverLife` 逐端点插值；UV 沿带方向支持 `"stretch"`（`u = f32(i) / f32(ringCount - 1)`）或 `"tile"`（基于累积弧长/序号平铺）。
2. **多条 Ribbon（由子发射器驱动，如 20 颗火花各带一条拖尾）**：
   - 每个子发射器出生粒子在 `seed_ribbon` 高 12 位写入父粒子的 `ribbonId`（`parentSlot & 0xfff`），低 20 位写入 `spawnSeqId`。
   - 绘制前运行 §4.5 的共享 GPU Bitonic Sort，键为 `(ribbonId << 20) | (spawnSeqId & 0xfffff)`。
   - 顶点着色器取 `P0 = sorted[i]`、`P1 = sorted[i+1]`：若 `ribbonId(P0) != ribbonId(P1)` 或任一节点已死，直接输出零面积退化三角形 `vec4f(0.0)`，单次 `drawIndirect` 无缝画出所有独立拖尾！

### 6.2 Mesh 粒子（复用 `GeometryPool` Cluster Vertex Pulling）

对照 `packages/render/src/pools/geometry-pool.ts`（第 156–200 行）与 `packages/render/src/forward-plus/forward-plus.ts`（第 189–211 行）：

- `GeometryPool` 已经将所有已加载 Mesh 切分为不超过 128 三角形（384 顶点）的 `Cluster`，并通过 `icicle_geometry` WESL 模块暴露 `cluster()`、`cluster_vertex()`、`position()`、`normal()`、`uv()`、`color()`。
- Extract 阶段通过 `AssetResidency.mesh(meshAssetHandle)` 查出 `ResidentMesh` 的 `vertexBase`、`staticVertexBase`、首个 Section（或全部 Sections 合并）的 `firstCluster` 与 `clusterCount`（以及当 `clusterCount == 1` 时的精确 `triangleCount`），写入该 Emitter 的 `EmitterDrawUniform` 与 `EmitterGpuConfig`。
- **单次 `drawIndirect` 绘制任意 Mesh 粒子**：
  - 当 `clusterCount == 1`（绝大多数碎片、石块、光环、晶锥 VFX 网格）：`vertexCount = 3 * triangleCount`，`instanceCount = alive_out`（零退化顶点浪费）；
  - 当 `clusterCount > 1`：`vertexCount = 384`，`instanceCount = alive_out * clusterCount`；
  - 顶点着色器：
    ```wgsl
    let particle_slot = alive_list[draw_base.alive_offset + instance_index / draw_base.cluster_count];
    let cluster_idx = draw_base.first_cluster + (instance_index % draw_base.cluster_count);
    let c = cluster(&geometry, cluster_idx);
    if (vertex_index / 3u >= c.triangle_count) { return Varyings(); } // 退化三角形
    let corner = cluster_vertex(&geometry, c, vertex_index);
    let local_pos = position(&geometry, draw_base.vertex_base + corner);
    let local_n = normal(&geometry, draw_base.vertex_base + corner);
    // 用粒子的 (pos, scale, rotation/alignToVelocity) 构造 3x3 旋转缩放矩阵变换到世界空间
    ```
- **优势**：零额外顶点缓冲、零索引缓冲拷贝、自动享受 `AssetResidency` 网格热重载与显存预算统计，且与 `icicle.forwardPlus` 使用同一套 `icicle_geometry` 解码库。

---

## 7. 模块与文件布局 + Inspection Protocol 设计

### 7.1 模块与文件布局

查核 `test/package-graph.test.ts`：`packages/render` 的允许依赖为 `["core", "gpu"]`，且已经承载 `forward-plus`、`features/path-2d`、`deform`、`pools`、`textures`、`extract`。将粒子系统放在 `packages/render` 内（作为独立子目录 `src/particles/` + `src/extract/particles.ts`），**无需新增 workspace 包、无需改动包依赖图**，且可直接复用 `TexturePages`、`GeometryPool`、`AssetResidency`、`RenderViews` 与 `icicleLibrary`：

```text
packages/gpu/src/
  render-graph.ts                     # 仅增补 RasterPassDeclaration.depthReadOnly (~15 行)

packages/render/src/
  particles/
    vfx-asset.ts                      # .ivfx 数据类型、vfxJsonSchema、parse/validate/write、曲线预处理
    vfx-asset.test.ts                 # 单元测试：TOML 往返、DAG 循环检测、曲线补齐、默认填充
    particle-pool.ts                  # GPU Arena 分配器、Buffer 布局/扩容、EmitterGpuConfig 打包
    particle-pool.test.ts             # 单元测试：槽位分配/回收、64B/512B 对齐、确定性区间发射计数
    particle-shaders.ts               # WESL ShaderLibrary `icicle_particles`：
                                      #   lib / prng / noise / sim / sort / draw_billboard / draw_ribbon / draw_mesh
    particle-renderer.ts              # FrameFeature `icicle.particles.simulate` +
                                      #   ViewFeature `icicle.particles.render` & `icicle.particles.render2d`
    particle-renderer.gpu.test.ts     # Dawn lavapipe GPU 测试：spawn/simulate/sub-emitter/soft-fade/ribbon/mesh/T0降级/设备丢失
  extract/
    particles.ts                      # ParticleSystem / ParticleForceField Components、VfxAssetKind、
                                      #   ParticlesPlugin、Extract System、VfxPreview、Inspection Methods 与 Perf Counters
    particles.test.ts                 # 单元测试：确定性 World Hash、Edit Mode 暂停、asset.move/broken_refs/preview
    particles.gpu.test.ts             # 端到端 App + Golden Image 测试（含多 Worker 确定性对照）
  protocol.ts                         # 增补 `particles.stats` / `particles.preview` / `particles.burst` 类型映射
```

- **Plugin 组织**：`ParticlesPlugin`（`name: "icicle.particles"`，`requires: [RenderPlugin, TransformPlugin, VisibilityPlugin, AssetResidencyPlugin]`），默认加入 `RenderPlugins`（`packages/render/src/extract/render-plugins.ts`），并可通过 `AppOptions.without: ["icicle.particles"]` 随时关闭。

### 7.2 Inspection Protocol 与 Perf Counters

遵循 ADR-0051，在 `packages/render/src/protocol.ts` 的 `declare module "@icicle-engine/core/protocol-client"` 中扩展 `InspectionMethods`，用 `defineMethod` 声明：

1. **`particles.stats`**（`effect: "read"`）
   - 参数：`{ entity?: EntityRef; readback?: boolean }`（默认 `readback: false`，零 GPU 管线停顿！仅在测试或 agent 明确检查精确 GPU 存活数时才异步回读 `counters` buffer）。
   - 返回：
     ```ts
     export interface ParticleEmitterStats {
       readonly name: string;
       readonly capacity: number;
       readonly spawnedLastStep: number;
       /** 仅当 readback: true 时返回 GPU 精确 alive 计数 */
       readonly alive?: Optional<number>;
       readonly renderMode: "billboard" | "stretchedBillboard" | "horizontalBillboard" | "ribbon" | "mesh";
       readonly collisionMode: "none" | "plane" | "depthBuffer" | "globalSdf";
     }

     export interface ParticleSystemStats {
       readonly entity: number;
       readonly sceneId?: Optional<string>;
       readonly effect: string;
       readonly playing: boolean;
       readonly time: number;
       readonly emitters: readonly ParticleEmitterStats[];
     }

     export interface ParticlesStats {
       readonly systems: number;
       readonly emitters: number;
       readonly totalCapacity: number;
       readonly spawnedLastStep: number;
       readonly gpuBytes: number;
       readonly forceFields: number;
       readonly details: readonly ParticleSystemStats[];
     }
     ```
2. **`particles.preview`**（`effect: "control"`，渲染侧状态，不改 World、不进 World Hash）
   - 参数：`{ entity?: EntityRef; time?: number; playing?: boolean; reset?: boolean }`
   - 作用：允许 Editor 或 AI agent 在 Edit Mode 下播放、暂停、重置或拖动时间轴预览某个 `ParticleSystem` Entity 的粒子状态，然后紧接着调用 `render.screenshot` 检验特效视觉效果。
3. **`particles.burst`**（`effect: "write"`）
   - 参数：`{ entity: EntityRef; emitter?: string | number; count: number }`
   - 作用：向指定 `ParticleSystem` 的发射器注入一次确定性即时爆发（供 gameplay、Run Script 与测试触发）。
4. **Perf Counters（`PerfCounterKind`）**：
   - `icicle.particles.systems`：当前活跃 `ParticleSystem` Entity 数；
   - `icicle.particles.emitters`：当前分配的 GPU Emitter 槽位数；
   - `icicle.particles.capacity`：已分配的总 GPU 粒子容量；
   - `icicle.particles.spawned`：上一 Step 确定性发射的粒子总数（不依赖 GPU 回读，完全确定）。

---

## 8. 分阶段实施路线与风险清单

### 8.1 建议分期实施

| 阶段 | 交付内容 | 验证标准 |
| :--- | :--- | :--- |
| **P0：基础设施 + 核心 3D Billboard** | `RenderGraph` `depthReadOnly` 支持；`.ivfx` Asset Kind + TOML 校验；`ParticleSystem` / `ParticleForceField`；GPU Arena + `init_dead/spawn/simulate/finalize`；Billboard + Stretched/Horizontal + 软粒子 + 曲线 + 平面碰撞 + `particles.stats` | T0/T1/lavapipe GPU 测试全绿；单/多 Worker World Hash 一致；Golden Image 复现；`asset.move` / `broken_refs` / 设备丢失重建测试全绿 |
| **P1：子发射器 + 湍流 + 受光 + 2D** | 拓扑分层 GPU `SubEmitterEvent` 队列（`onDeath`/`onCollision`）；3D Curl Noise；`lit` 太阳阴影 + `icicle::gi::irradiance`；GPU Bitonic 排序（`byDistance`/`byAge`）；`icicle.particles.render2d` | 爆炸+火花+烟雾复合 `.ivfx` Golden Image；2D 粒子场景测试 |
| **P2：Ribbon Trail + Mesh 粒子 + 高级碰撞** | 单/多条 Ribbon Trail；`GeometryPool` Mesh 粒子；`depthBuffer` 上一帧深度碰撞 & `globalSdf` 碰撞接口；`particles.preview` Edit Mode 拖动预览；2D `Sorted Draw` 层间穿插 | 剑气 Ribbon、破碎 Mesh 粒子与 Edit Mode scrub 截图测试 |

### 8.2 关键风险与缓解

| 风险 | 缓解措施 |
| :--- | :--- |
| **Dawn lavapipe 原子性能与排序开销** | 仅对显式声明 `sortMode !== "none"` 或多条 Ribbon 的发射器运行 Bitonic 排序；空闲发射器 `sim_dispatch_x = 0` 与 `draw_instance_count = 0`，零无效线程。 |
| **Arena 缓冲区扩容时的帧内同步** | 新建发射器超出 Arena 容量时，在 `Extract` 阶段（`FrameFeature` 执行前）用 `copyBufferToBuffer` 将旧 `particles`/`lists`/`counters` 迁移到 2× 新 buffer，不中断已在场的存活粒子。 |
| **`prewarm = true` 长周期特效首次激活卡顿** | 单帧 `prewarm` 子步数设硬上限（默认最多 180 步 = 3 秒 @ 60Hz），超出部分自动放大子步长 $\Delta t = \text{duration} / 180$，保证首帧不超预算。 |
| **WebGPU 某些旧驱动 `depthReadOnly` 兼容性** | `depthReadOnly` 是 WebGPU 1.0 核心规范必需特性（Dawn/wgpu/Chrome/Firefox/Safari 全支持）；若未来遇到特定平台 bug，Render Graph 内部可透明降级为 `copyTextureToTexture` 拷贝深度供采样，Feature 接口不变。 |

---

## 参考来源

- **[S1]** Epic Games, *Events and Event Handlers in Niagara Effects* (Unreal Engine Documentation) — 说明标准 Niagara Event Handler 面向 CPU 模拟限制及 GPU 数据流边界。
- **[S2]** Epic Games, *Simulation Stages in Niagara* (Unreal Engine Documentation) — 多阶段 GPU Compute 模拟迭代与缓冲读写架构。
- **[S3]** Epic Games, *Ribbon Renderer Reference for Niagara* (Unreal Engine Documentation) — `Ribbon ID`、`Ribbon Link Order`、宽度与多面/管状拓扑控制。
- **[S4]** Epic Games, *Overview of Niagara Effects for Unreal Engine* — System → Emitter → Stack 分层概念模型。
- **[S5]** Unity Technologies, *Visual Effect Graph — Architecture & Capacity* (Unity Manual) — 固定 Capacity 预分配属性缓冲与 GPU 粒子池机制。
- **[S6]** Unity Technologies, *Particle Strips in Visual Effect Graph* (Unity Manual) — `ParticleStrip` 拓扑、`stripIndex` 与 `particleIndexInStrip` 索引模型。
- **[S7]** Unity Technologies, *Indirect Draw & Sorting in VFX Graph* (Unity Manual) — `DrawProceduralIndirect`、紧凑存活列表与透明排序自动启用条件。
- **[S8]** Unity Technologies, *GPU Events in Visual Effect Graph* (Unity Manual) — GPU 端死亡/定频事件触发子发射器及负载传递。
- **[S9]** `djeedai/bevy_hanabi` (GitHub repository & crate docs) — `EffectAsset` / `ParticleEffect` 分离、`ExprWriter`、`init/update/render` 管线与 WGSL 模板生成。
- **[S10]** `djeedai/bevy_hanabi` (GitHub docs & design notes) — Indirect Dispatch/Draw Buffer、Ping-Pong 列表、Child Effects、`EmitSpawnEventModifier` 与 Ribbon GPU 排序。
- **[S11]** Godot Engine Documentation, *`GPUParticles3D` Class Reference* (Godot 4.x) — `draw_passes`（最多 4 个 Mesh）、`sub_emitter`、GPU 碰撞节点（Box/Sphere/SDF/HeightField）与 Trail 系统。
- **[S12]** Godot Engine Documentation, *`ParticleProcessMaterial` Class Reference* (Godot 4.x) — 数据驱动固定粒子模拟材质与碰撞反弹/摩擦参数设计。
- **[S13]** W3C, *WebGPU Specification — `GPURenderPassDepthStencilAttachment` & Usage Scope Validation* (`w3.org/TR/webgpu/`) — `depthReadOnly: true` 时必须省略 `depthLoadOp`/`depthStoreOp`，且允许同 Pass 内与 `TEXTURE_BINDING` 共存；核心默认 limits（`maxStorageBuffersPerShaderStage = 8`，`maxStorageBufferBindingSize = 128 MiB`）。
- **[S14]** MDN Web Docs, *`GPUCommandEncoder.beginRenderPass()` — `depthReadOnly`* — `depthReadOnly` 校验规则与只读深度附件行为。
- **仓内一手代码与 ADR**：`docs/adr/0003-determinism-contract.md`、`0004-webgpu-types-instead-of-rhi.md`、`0005-render-graph-shape.md`、`0011-ecs-storage-and-component-model.md`、`0014-shading-model-contract-and-material-table.md`、`0016-gpu-driven-sprite-path.md`、`0025-texture-pages-size-tiers-and-texture-table.md`、`0029-device-loss-rebuilds-the-render-side.md`、`0041-authored-assets-import-cache-and-bake.md`、`0046-toml-files-and-canonical-emitter.md`、`0051-declarative-authoring-without-decorators.md`；以及 `packages/gpu/src/render-graph.ts`、`packages/render/src/forward-plus/forward-plus.ts`、`packages/render/src/features/path-2d.ts`、`packages/render/src/pools/geometry-pool.ts`、`packages/render/src/textures/texture-pages.ts`、`packages/core/src/toml.ts`、`packages/core/src/asset-authoring.ts`、`test/package-graph.test.ts`。
