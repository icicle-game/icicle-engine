# 研究：参考 Flax Engine 的实时全局光照（Global SDF + Surface Atlas/Radiance Cache + DDGI）架构

- Ticket：#563（wayfinder:research）
- 调研日期：2026-11-27
- 方法：交叉核验一手来源（Flax Engine 源码结构与官方文档 [S1]–[S4]、Majercik 等 JCGT 2019/2021 论文与 NVIDIA RTXGI 规范 [S5]–[S7]、W3C WebGPU 核心规范纹理格式与默认 limits [S8]、Bærentzen & Aanæs 2005 / Jacobson 等 2013 符号距离场算法 [S9][S10]、Cigolle 等 JCGT 2014 八面体映射 [S11]）与 `icicle-engine` 现行代码/ADR（`ADR-0003/0004/0005/0006/0014/0021/0025/0029/0038/0041`、`packages/render`、`packages/importers`、`packages/gpu`）。

---

## TL;DR

**问题：WebGPU 无硬件光追、无默认 bindless、默认 limits 严格（`maxBindGroups = 4`、`maxSampledTexturesPerShaderStage = 16`、`maxStorageTexturesPerShaderStage = 4`、`r16float/rg16float/r8snorm` 非核心 storage texture 格式）的前提下，如何参考 Flax Engine 为 `icicle-engine` 设计一套支持多反弹漫反射/粗糙镜面、动静态场景、PBR 与 Toon 共用且能在 Dawn lavapipe 快速测试的实时 GI 架构？**

1. **命名核验（"Flax" vs "Flex"）**：目标架构来自开源引擎 **Flax Engine**（`FlaxEngine/FlaxEngine`）的 `GlobalSignDistanceFieldPass` + `GlobalSurfaceAtlasPass` + `DynamicDiffuseGlobalIlluminationPass` [S1][S2]。社区偶见拼作 "Flex Engine"，但 `ajweeks/FlexEngine` 是个人 Vulkan/OpenGL 教学引擎（仅基础 PBR/IBL，无 SDF+DDGI 管线），而 `NVIDIA FleX` 是已归档的 PBD 粒子物理库，两者均无实时 GI 架构参考价值。
2. **总体管线（四级软件光追闭环，零硬件光追依赖）**：
   - **Mesh SDF 烘焙（Importer 确定性离线/按需缓存）** → **Global SDF + Surface Voxel Cache 级联体纹理（Compute 合成）** → **DDGI 探针级联（球面 Fibonacci 射线步进 + 八面体辐照度/Chebyshev 距离矩 + 重定位）** → **上一帧 DDGI 回灌表面击中点实现无限次多反弹**。
3. **WebGPU 原生适配的两项关键架构决策**：
   - **Surface Cache 选型：采用与 Global SDF 同位（Co-located）的 3D 级联表面体素缓存 + Mesh SDF 最近点 UV 采样**，取代 Flax 的 6 面正交卡片 2D Surface Atlas。理由：零额外光栅 Pass、零 2D 图集装箱/溢出闪烁、零击中点反查物体列表结构；且 `icicle-engine` 的 `TexturePages` 已支持 Compute 阶段 `textureSampleGrad` 采样（`pageVisibility = fragmentStage | computeStage`），配合 Mesh SDF 体素高 16 位打包的 `(u8, v8)` 最近点 UV 和 `MaterialTable` 派生的 48B/材质 GI 摘要表，即可实现**逐纹素彩色墙面色溢与纹理自发光区域光**。
   - **WebGPU Core 纹理格式选型**：核心规范（无 `texture-formats-tier1`）不支持 `r16float`/`rg16float`/`r8snorm` 作 `STORAGE_BINDING`，也不支持 `r32float` 硬件线性过滤 [S8]。因此 Global SDF 级联采用单张堆叠 3D 纹理 `rgba16float`（`.r = signedDist(m)`，`.gba = HDR emissive`）+ 同位 `rgba8unorm`（`.rgb = sRGB albedo`，`.a = roughness/mask`）；DDGI 辐照度与距离矩图集均采用核心可过滤且可写 storage 的 **`rgba16float`**（当设备具备可选 `texture-formats-tier1` 时距离矩降为 `rg16float` 减半显存），实现 **T0/T1/T2 零分叉**。
4. **渲染图与 `icicle::gi` 零侵入集成**：
   - 4 个 `scope: "frame"` Compute Pass（`gi.global_sdf` → `gi.ddgi_trace` → `gi.ddgi_update` → `gi.ddgi_relocate`）每帧在所有 View 之前运行一次，发布 `icicle.globalSdf`（同时服务 DDGI、GPU 粒子世界碰撞、调试 View Mode）与 `icicle.ddgi`（供 `opaque`、`outline`、粒子 `lit` 模式绑定在空闲的 `@group(3)`，片段阶段总绑定数 13/16 sampled texture、6/8 storage buffer、4/4 bind group，全部落在 WebGPU 默认 limits 内）。
   - `icicle::gi` 保留 `irradiance(dir)` 契约不变，仅由 Material Pass 预先调用 `set_gi_context(world_pos, normal, view_dir, sky, ground)` 并按像素懒缓存 8 探针 Chebyshev 权重；PBR、Toon（含 MToon `giEqualizationFactor` 的 `+Y`/`-Y` 采样）、Unlit、粒子全部开箱生效，级联外或关闭 GI 时无缝回退至半球光。
   - 射线旋转采用基于 `frameIndex` 的确定性黄金比例准随机序列（不读墙钟/随机数），严格满足 ADR-0003 确定性契约；提供 `test`（lavapipe ~10–25 ms）/ `low` / `medium` / `high` 四档预设。

---

## 1. Flax Engine 实时 GI 架构深度解析

### 1.1 参考对象核验（Flax vs Flex vs 同类引擎）

| 引擎 / 方案 | 核心机制 | 是否需硬件 RT | 与 WebGPU T1 契合度 |
|---|---|---|---|
| **Flax Engine（本方案主参考）** [S1]–[S4] | Mesh SDF → 4 级联 Global SDF → Global Surface Atlas → 滚动 DDGI 探针级联（含粗糙镜面） | 否（纯 Compute 软件光追） | **极高**：无 RT 硬件需求、绑定数固定、显存可控、天生兼容 Forward+ |
| **Godot 4 SDFGI** | 动态体素化级联 + JFA 距离场 + 级联光探针 + 表面反射 | 否 | 中：全几何体素化光栅开销高，WebGPU 无保守光栅/几何着色器 |
| **Unreal Engine Lumen** | Mesh Distance Fields + Global SDF + Surface Cache (Cards) + Screen Probe Gather + Radiance Cache | 可选（软追可用） | 低：依赖复杂 Screen Probe 空间滤波、Mesh Card 管线与高阶绑定，体量过大 |
| `ajweeks/FlexEngine` / `NVIDIA FleX` | 前者为个人 PBR/IBL 教学引擎；后者为 PBD 粒子物理库 | N/A | 无关（确认系 "Flax" 常见拼误） |

### 1.2 Flax Engine 四段式数据流

Flax Engine（`Source/Engine/Renderer/GI/`）将实时多反弹全局光照拆解为四个职责清晰的 GPU 子系统 [S1]–[S4]：

```mermaid
flowchart LR
    A["离线/导入 ModelTool\nMesh SDF 3D Volume"] --> B["GlobalSignDistanceFieldPass\n4 级联滚动 Global SDF (3D)"]
    C["场景材质与灯光"] --> D["GlobalSurfaceAtlasPass\n物体 6 面投影卡片 + 纹理空间着色"]
    B -->|"SDF 软阴影光追"| D
    E["上一帧 DDGI 探针图集"] -->|"回灌多反弹"| D
    B -->|"球面步进求交"| F["DynamicDiffuseGlobalIlluminationPass\n滚动 DDGI 探针级联 (Irradiance + Distance)"]
    D -->|"击中点采样辐射度"| F
    F -->|"本帧写入 / 下帧回灌"| E
    F --> G["Forward+ / Deferred 着色\n漫反射 & 粗糙镜面 GI"]
    B --> H["复用：粒子碰撞 / 软阴影 / 离屏反射"]
```

Flax 架构的核心洞见在于**几何求交与表面着色解耦，以及时间闭环多反弹**：

1. **Mesh SDF（离线烘焙）**：模型导入时通过 `ModelTool` 为每个网格烘焙局部空间 3D 符号距离场（`R8_SNORM` / `R16F`），无需每帧从三角形重建加速结构。
2. **Global SDF 级联（`GlobalSignDistanceFieldPass`）**：围绕相机维护最多 4 级滚动 3D 距离场级联（近处高分辨率、远处大范围），打包在同一张 3D 纹理中（水平拼接或分切片）。按物体包围尺寸过滤进入不同级联（小物体只进近级联，大建筑进全部级联），动态物体逐帧或按脏块（chunk）重写入，帧耗控制在 ~1 ms 以内 [S3]。除 GI 外，Global SDF 同时暴露给粒子碰撞、自定义材质与离屏反射 [S3]。
3. **Global Surface Atlas（`GlobalSurfaceAtlasPass`）**：SDF 只回答"射线打在哪里"，不提供材质与光照。Flax 将附近物体沿局部 `±X/±Y/±Z` 方向投影成低分辨率表面卡片（Tile/Card），打包到一张 2048²–4096² 的 2D Atlas（含 Albedo、Normal、Emissive、Depth），再对 Atlas 执行纹理空间直接光照着色（用 Global SDF 追踪阴影，并叠加**上一帧 DDGI** 作为间接光），输出着色后的光照图集 [S2][S4]。
4. **DDGI 探针级联（`DynamicDiffuseGlobalIlluminationPass`）**：围绕相机布置多级联（最多 4 级）滚动探针网格（Flax 典型规模约 5 万探针，约 49 MB VRAM [S2]）。每帧从活跃探针发射射线在 Global SDF 中步进求交，击中时读取 Global Surface Atlas 的已着色辐射度（未击中则采样天空），通过时间滞后（hysteresis）卷积进每个探针的八面体 Irradiance 与 Chebyshev Distance 图集 [S2][S4]。由于 Surface Atlas 着色时读入了上一帧 DDGI，经过数帧收敛后自然形成**无限次多反弹**，且完全无需硬件光追单元。

---

## 2. Mesh SDF 烘焙与 GPU 驻留（Importer + MeshSdfPool）

### 2.1 Importer 确定性烘焙（遵守 ADR-0041 与 ADR-0003）

在 `packages/importers/src/bake-mesh.ts` 中新增纯函数 `bakeMeshSdf(positions, indices, uv0, bounds, options)`，作为 glTF/VRM 导入流程的一部分，与 `bakeOutlineNormals` 并列：

- **确定性与缓存**：完全在 CPU 上以纯 TypeScript（或确定性 WASM）运行，不碰 GPU、不读时钟、不使用随机数；相同源文件与 Import Settings 产生逐字节一致的输出。输出写入 `BakedMesh` 并提升 `icicle.mesh` 的 `bakedVersion` 与 Importer `version`，自动受 `.icicle/cache/` 的 SHA-256 `Import Key` 缓存保护（ADR-0041），发行版通过 `icicle bake` 直接加载 Baked Data。
- **自适应体素分辨率**：由 Import Settings 的 `sdfResolution` 控制（默认 `"auto"`，允许显式设 `0` 禁用，或固定 `8`/`16`/`24`/`32`）：
  - 小道具（包围盒对角线 `< 1m` 或三角形 `< 64`）：`16³`（16 KB）
  - 常规物体与建筑模块：`24³`（54 KB）
  - 大型/主角建筑（对角线 `> 8m`）：`32³`（128 KB）
  - 非立方体网格支持按包围盒三轴比例分配非对称分辨率（如薄墙 `32 × 24 × 8`，最小轴不少于 `8`，避免薄板在低分辨率下坍缩）。
- **局部包围盒外扩（Padding）**：在网格紧致 AABB 基础上各轴外扩 `margin = 2 * maxVoxelSize`，保证边界体素始终位于表面外部正距离区，Global SDF 合成时在局部 AABB 外可无缝拼接解析 `sdBox` 距离。

#### 精确距离与符号判定算法

为了同时处理封闭网格和真实 glTF/游戏资产中常见的**非水密/单面开放壳体**（单面墙、地面平面、屋顶、叶片）：

1. **确定性三角 BVH**：构建按最长轴中点划分的静态数组 BVH（同坐标按三角形索引打破平局，确保确定性），查询任意体素中心 $\mathbf{p}$ 到网格的精确最小欧氏距离 $d_{\min} = \min_t \text{dist}(\mathbf{p}, \Delta_t)$，同时记录最近点所在的三角形、重心坐标 $(\alpha, \beta, \gamma)$ 及插值出的 **`uv0`**。
2. **双策略符号判定**：
   - **闭合/近水密网格**：计算最近特征（面/边/顶点）的**角度加权伪法线（Angle-Weighted Pseudo-Normal）** $\mathbf{n}_{\text{pseudo}}$ [S9]，$\text{sign} = \text{sign}((\mathbf{p} - \mathbf{q}) \cdot \mathbf{n}_{\text{pseudo}})$；并用**广义缠绕数（Generalized Winding Number）** [S10]（可由 BVH 层次偶极子近似加速，阈值 $w(\mathbf{p}) > 0.5$ 为内部）交叉校验。
   - **薄片/单面开放网格**（检测方法：包围盒某轴厚度 `< 0.5 * voxelSize` 或开放边界边占比 `> 20%`）：退化为**无符号加厚壳体** $d_{\text{signed}} = d_{\min} - 0.5 \cdot \text{voxelSize}$，确保单面地板与墙体在 Global SDF 中存在稳定的零等值面而不被射线穿透！

#### 单 `u32` 紧凑体素打包（含最近点 UV）

每个 Mesh SDF 体素仅占 **4 字节（1 个 `u32`）**：

```
bit  0..15 : snorm16 归一化有符号距离 d_norm = clamp(d / maxLocalDist, -1, 1) * 32767
             其中 maxLocalDist = length(paddedMax - paddedMin)
             （16 位有符号精度在 10m 网格上达 0.3 mm，远优于 R8_SNORM 的 7.8 cm）
bit 16..23 : unorm8  最近表面点 uv0.x（fract(u) * 255）
bit 24..31 : unorm8  最近表面点 uv0.y（fract(v) * 255）
```

**多 Section 网格处理**：`InstancePool` 已按 Section 展开（一个含 $S$ 个 Section 的 Entity 占 $S$ 个连续 `InstanceRecord`，各自绑定独立 `material` 槽位）。因此 `BakedMesh` 按 Section 存储可选的 `sdfs?: readonly BakedMeshSdf[]`（单 Section 网格仅 1 份；多 Section 网格按各自 Section 索引烘焙，极小 Section `< 16` 三角形可省略并回退到解析包围盒 SDF），与 `InstancePool` 天然 1:1 对齐。

### 2.2 零烘焙回退（Analytic Fallback）与形变网格

并非所有 Mesh 都经过 Importer（单元测试、代码生成的程序化网格、Anonymous Asset 均无烘焙 SDF），且蒙皮/Morph 角色每帧形变：

- **无烘焙 SDF（`sdf_id` 指向无体素头的描述符或 `0`）**：直接用局部 AABB 执行解析盒距离场 `sdBox(local_p - center, half_extents)`，表面 UV 用局部坐标三平面投影，保证**任何未烘焙场景和单测开箱可用**。
- **形变实例（`flags & instance_deformed`）**：优先使用绑定姿态 Mesh SDF（近似体量遮挡）或 Deformer 写回的更新后包围球/AABB（`icicle.deform.bounds` 已存在！），无需每帧 CPU 重烘焙。

### 2.3 GPU 驻留布局（`MeshSdfPool` + `InstancePool` 零扩容复用）

在 `AssetResidency`（`packages/render/src/extract/asset-residency.ts`）中新增与 `GeometryPool` 并列的 **`MeshSdfPool`**：

- **单 `GPUBuffer`（`STORAGE | COPY_DST | COPY_SRC`）**：仿照 `GeometryPool` 的 free-list + 倍增扩容 + Residency Budget 机制，不创建逐网格 `GPUTexture`，彻底规避 WebGPU 绑定上限，T0/T1/T2 完全一致；设备丢失时随 `AssetResidency` 的 `Session Setup` 自动从 `AssetStore.reread` 重建（ADR-0029），并纳入 `render.residency` 报告。
- **两段布局**（或在单缓冲内由头部给出偏移，或拆为 `headers` + `voxels` 两个小 buffer）：
  ```wgsl
  struct MeshSdfHeader {
    aabb_min: vec3f,   // padded local AABB min (无体素回退时为紧致 local AABB min)
    max_dist: f32,     // 反归一化距离乘数；0.0 表示无体素，走 analytic sdBox
    aabb_max: vec3f,   // padded local AABB max
    voxel_offset: u32, // 在 voxel buffer 中的 u32 起始下标
    dims: vec3u,       // (dx, dy, dz)，无体素时为 (0, 0, 0)
    flags: u32,        // bit 0: single_sided_shell
  } // 48 字节（3 × vec4u）
  ```
- **`InstancePool` 零字节开销接入**：检查现有 `packages/render/src/pools/instance-pool.ts`（第 25、221–229 行）可知，`recordWords = 24`（96 字节），目前仅使用 `0..22` 号字，**第 23 号字原本就是 16 字节对齐的空闲填充位**！将 `sdf_id: u32` 写入第 23 号字，`Instance` 结构体大小保持 96 字节不变，零额外显存、零现有着色器破坏：
  ```wgsl
  struct Instance {
    world: mat3x4f,          // words 0..11
    bounds: vec4f,           // words 12..15
    first_cluster: u32,      // word 16
    cluster_count: u32,      // word 17
    material: u32,           // word 18
    flags: u32,              // word 19
    deform_vertex_base: u32, // word 20
    static_vertex_base: u32, // word 21
    instance_data: u32,      // word 22
    sdf_id: u32,             // word 23（原空闲对齐填充位！）
  }
  ```

---

## 3. Global SDF 级联体纹理（Flax 风格滚动 3D 级联）

### 3.1 级联几何布局与 WebGPU 格式约束

围绕主相机（无相机时为原点）建立 $C$ 级嵌套的 3D 立方体级联，边长按 $3\times$ 几何倍增：

| 级联 | 覆盖范围（直径） | `64³` 体素尺寸 | `128³` 体素尺寸 | `32³`（测试档）体素尺寸 | 准入物体最小直径（按尺寸过滤） |
|---|---|---|---|---|---|
| Cascade 0（近） | `16 m`（±8m） | `0.25 m` | `0.125 m` | `0.50 m` | 全部可见物体 |
| Cascade 1（中） | `48 m`（±24m） | `0.75 m` | `0.375 m` | `1.50 m` | `≥ 0.75 m` |
| Cascade 2（远） | `144 m`（±72m） | `2.25 m` | `1.125 m` | — | `≥ 2.25 m` |
| Cascade 3（高档可选） | `432 m`（±216m） | `6.75 m` | `3.375 m` | — | `≥ 6.75 m` |

**WebGPU Core 单纹理堆叠布局**：
- 将全部 $C$ 个 $N^3$ 级联沿 X 轴拼接进**一张 3D 纹理**，尺寸为 `[N * C, N, N]`（例如 3 级 `64³` = `192 × 64 × 64`；即使 4 级 `128³` = `512 × 128 × 128`，远低于 WebGPU 默认 `maxTextureDimension3D = 2048` [S8]）。
- 仅消耗 **1 个 `texture_3d` 绑定槽**即可采样全部级联；单级联内采用硬件三线性采样（UV.x 钳位到 `[c/C + 0.5/(N*C), (c+1)/C - 0.5/(N*C)]` 防止跨级联边界串色）。
- **核心规范格式选择**：
  - `icicle.globalSdf`：`rgba16float`（WebGPU Core 同时支持 `STORAGE_BINDING` write 与可过滤 `TEXTURE_BINDING` `"float"` [S8]）：
    - `.r` = 有符号距离（米，`f16` 在表面附近精度 `< 1 mm`，最大范围 `±65504 m`，无需归一化与量程截断）
    - `.gba` = 最近表面 HDR 线性自发光 `emissive.rgb`
  - `icicle.globalSurface`：`rgba8unorm`（WebGPU Core 同时支持 `STORAGE_BINDING` write 与可过滤 `TEXTURE_BINDING` `"float"` [S8]）：
    - `.rgb` = 最近表面漫反射反照率（`sqrt(albedo)` 近似 sRGB 压缩，提升暗部色溢精度）
    - `.a` = 表面粗糙度 `roughness`（高 1 bit 或 `0` 值区分有效表面）

### 3.2 级联滚动与脏块增量更新策略

- **对齐滚动（Camera Snapping）**：每个级联的中心按 `snap = 4 * voxelSize` 对齐到世界坐标网格（`origin = floor(cameraPos / snap) * snap`），消除相机微小移动时的体素闪烁。
- **两层更新策略**：
  - **Tier A（简单稳健基线，推荐 MVP 与测试档）**：Cascade 0 每帧更新（或仅当场景有脏实例/相机滚动跨过 `snap` 步进时更新）；外层级联（C1/C2）按帧号轮转（每帧最多更新 1 个外层级联，或仅在滚动/脏标记触发时更新）。
  - **Tier B（大场景加速）**：级联按 `8×8×8` 体素划分为 Chunk（`64³` 共 512 Chunk），采用 **Toroidal 环形寻址**（`coord = (worldCell % N + N) % N`）：相机滚动仅重算新进入边界的薄层 Chunk；动态物体移动时仅将旧 AABB 与新 AABB 重叠的 Chunk 标脏并重写入。

### 3.3 `gi.global_sdf` Compute 合成管线

```
Pass 1a: cull_chunks   (@workgroup_size(64))
  - 输入: InstancePool, MeshSdfHeaders, CascadeUniforms
  - 逻辑: 对每个 8×8×8 脏 Chunk，遍历实例世界包围球/AABB（外扩 maxInfluence = 4 * voxelSize），
          过滤过小物体（scale * radius < minObjectRadius[cascade]），
          将重叠实例槽位写入 chunkInstances[chunkIdx * MAX_INST_PER_CHUNK + k]（上限 32，按距离取最近）。
  - 小场景快路径: instances.length <= 32 时跳过分块裁剪，直接全遍历。

Pass 1b: inject_voxels (@workgroup_size(4, 4, 4))
  - 对脏 Chunk 内的每个体素 (vx, vy, vz)：
    1. 计算世界坐标 world_p = cascadeOrigin + (vec3f(v) + 0.5 - 0.5 * N) * voxelSize
    2. 初始化 best_d = cascadeMaxDist, best_inst = 0xffffffffu, best_uv = vec2f(0.0)
    3. 遍历本 Chunk 的实例列表：
       - 计算 local_p = inv_world(inst.world) * world_p
         （由 mat3x4f 的 3×3 伴随/逆矩阵在 shader 内求逆，或由 Extract 预写入缓存）
       - 保守缩放因子 min_scale = min(length(col0), length(col1), length(col2))
       - 若 header.max_dist > 0：
           若 local_p 在 padded AABB 内：三线性采样 MeshSdfPool 8 个邻近体素得 local_d，
             并取最近体素高 16 位解压得 local_uv；
           否则：local_d = sdBox(local_p - center, half_ext) + boundary_d
         否则：
           local_d = sdBox(local_p - center, half_ext)
           local_uv = triplanar_uv(local_p, header)
       - world_d = local_d * min_scale
       - 若 world_d < best_d：更新 best_d, best_inst, best_uv
    4. 仅当 |best_d| <= 1.5 * voxelSize 且 best_inst != 0xffffffffu 时，
       读取 GiMaterialTable[inst.material]：
         albedo = mat.base_color
         if (mat.base_tex != 0u) {
           // Compute 阶段安全调用 icicle_texture::sample，显式梯度设为粗 mip（~voxelSize）
           albedo *= icicle_texture::sample(mat.base_tex, uv, vec2f(0.125, 0.0), vec2f(0.0, 0.125)).rgb;
         }
         emissive = mat.emissive
         if (mat.emissive_tex != 0u) {
           emissive *= icicle_texture::sample(mat.emissive_tex, uv, vec2f(0.125, 0.0), vec2f(0.0, 0.125)).rgb;
         }
    5. textureStore(global_sdf, atlas_coord, vec4f(best_d, emissive))
       textureStore(global_surface, atlas_coord, vec4f(sqrt(clamp(albedo, 0.0, 0.95)), roughness))
```

### 3.4 共享 `icicle.globalSdf` 与 `icicle::global_sdf` WESL 模块

`gi.global_sdf` 在 `scope: "frame"` 发布 `icicle.globalSdf`、`icicle.globalSurface` 与 `icicle.globalSdfUniforms`，并提供引擎共享着色器模块 `icicle::global_sdf`：

```wgsl
struct SdfHit {
  hit: bool,
  backface: bool,  // 起点位于物体内部（sdf < 0）或穿越背面
  t: f32,
  position: vec3f,
  cascade: u32,
}

/** 查询 world_pos 处全局有符号距离（米），自动选最精细级联并在外缘 10% 平滑过渡。 */
fn sample_global_sdf(world_pos: vec3f) -> f32

/** 4-tap 四面体有限差分法线（仅 4 次三线性采样，较 6-tap 省 33% 纹理带宽）。 */
fn sample_global_sdf_gradient(world_pos: vec3f, eps: f32) -> vec3f {
  let k0 = vec3f( 1.0, -1.0, -1.0);
  let k1 = vec3f(-1.0, -1.0,  1.0);
  let k2 = vec3f(-1.0,  1.0, -1.0);
  let k3 = vec3f( 1.0,  1.0,  1.0);
  return normalize(
    k0 * sample_global_sdf(world_pos + k0 * eps) +
    k1 * sample_global_sdf(world_pos + k1 * eps) +
    k2 * sample_global_sdf(world_pos + k2 * eps) +
    k3 * sample_global_sdf(world_pos + k3 * eps)
  );
}

/** 跨级联球面步进：随着射线远离相机自动升级到外层级联，步长下限 0.5 * voxelSize。 */
fn trace_global_sdf(origin: vec3f, dir: vec3f, t_min: f32, t_max: f32, max_steps: u32) -> SdfHit
```

**跨子系统复用**：
1. **DDGI 射线求交与太阳软阴影**（`gi.ddgi_trace`）。
2. **GPU 粒子世界碰撞**：粒子模拟 Compute Pass 声明读取 Published Resource `icicle.globalSdf`，在位置积分后查 `d = sample_global_sdf(p)`，若 `d < particle.radius` 则沿 `n = sample_global_sdf_gradient(p, eps)` 推出并反射速度——与 Flax Engine 的粒子 SDF 碰撞完全一致 [S3]。
3. **调试 View Mode**（`globalSdf`）：全屏射线步进可视化距离场等值面与表面缓存。

---

## 4. 表面辐射度缓存设计（Flax Global Surface Atlas 的 WebGPU 原生演化）

### 4.1 三种方案深度对比

| 维度 | 方案 A：Flax 6 面表面卡片 Atlas（2D） | 方案 B：仅逐实例均色 Albedo/Emissive | **方案 C（推荐）：同位 3D 级联表面体素缓存 + Mesh SDF UV 采样** |
|---|---|---|---|
| **核心原理** | 为附近物体沿 `±X/±Y/±Z` 渲染 6 张低清 GBuffer 卡片打包进 2D Atlas，纹理空间单独做光照 Pass | 击中点查实例 Material 的 `baseColorFactor` / `emissiveFactor` 标量 | 在 `gi.global_sdf` 注入时顺带对近表面体素经 `MeshSdfPool` UV 采样 `TexturePages`，写入同位 3D 纹理；在 `gi.ddgi_trace` 击中时实时求值光照 |
| **纹理/多色墙面色溢** | 极佳（卡片像素级） | 差（单张纹理上红蓝两半墙完全丢失色彩分布） | **优良**（体素级 `0.25m` 分辨率，足以精确捕获房间壁画、广告牌、自发光窗格的漫反射色溢） |
| **额外光栅 Pass / 着色器变体** | 高：每个脏物体最多 6 次正交光栅 + 为每个 Shading Model 编译卡片 Pass | 零 | **零**：完全在现有 `gi.global_sdf` Compute 内完成 |
| **动态物体 & 图集管理复杂度** | 高：需 2D 装箱分配器、碎片整理、空间分块物体反查表，满溢时闪烁 [S2][S4] | 极低 | **低**：与 Global SDF 共享坐标与脏块生命周期，永不溢出闪烁 |
| **WebGPU 绑定与 T0/T1/T2 兼容** | 需额外 4–5 张大 2D 纹理（Albedo/Normal/Emissive/Depth/Lit） | 最低 | **极佳**：仅 2 张 3D 纹理（`globalSdf` + `globalSurface`），100% Core 格式，T0/T1/T2 一致 |
| **Dawn lavapipe 成本** | 高（大量小视口光栅化 + 多 Pass 纹理空间着色） | 极低 | **低**（`32³` 测试档共 65K 体素，单次 compute 约 2–4 ms） |
| **离屏镜面反射适用性** | 极佳（表面细节锐利） | 差 | 中（适合粗糙镜面 `roughness ≥ 0.35`；光滑镜面可后续扩展卡片） |

### 4.2 推荐设计：`GiMaterialTable` + 击中点实时多反弹求值

#### 1) 着色模型无关的 `GiMaterialTable`（48 字节/材质）

`MaterialTable`（`packages/render/src/materials/material-table.ts`）中不同 Shading Model（`icicle.pbr`、`icicle.toon`、`icicle.unlit` 及第三方模型）的 `Params` 二进制布局各异。为避免 `gi.global_sdf` 依赖逐模型变体，由 `MaterialTable` 在 CPU 侧 `add`/`set` 时同步维护一份紧凑的 `giMaterials` storage buffer（按材质槽位索引，每条 3 × `vec4u` = 48 字节）：

```wgsl
struct GiMaterial {
  /** rgb: 线性基础反照率因子；a: 粗糙度（Toon 固定 0.9，Unlit 为 1.0）。 */
  base_color_roughness: vec4f,
  /** rgb: 线性自发光因子（Unlit 若勾选 emissive_to_gi 可将 baseColor 计入此处）；a: bitcast flags。 */
  emissive_flags: vec4f,
  /** x: baseColorTexture handle，y: emissiveTexture handle，z: pack2x16f(uvScale)，w: pack2x16f(uvOffset)。 */
  textures_uv: vec4u,
}
```

Shading Model 可声明可选的 TS 侧 `giSurface(params)` 提取器；引擎内置 `icicle.pbr`、`icicle.toon`（取 `mix(shadeColorFactor, baseColorFactor, 0.7)` 作有效漫反射反照率）、`icicle.unlit`（支持作为自发光灯板照亮场景）默认实现。

#### 2) `gi.ddgi_trace` 击中点辐射度与多反弹闭环

当探针射线在 `P_hit` 击中 Global SDF 时（`hit == true && !backface`）：

1. **取表面属性**：在 `P_hit` 采样 `icicle.globalSurface` 得 `(albedo, roughness)`，采样 `icicle.globalSdf.gba` 得 `emissive`，调用 `N_hit = sample_global_sdf_gradient(P_hit, 0.5 * voxelSize)`。
2. **求直接太阳光可见性（View 无关！）**：
   - **关键 Render Graph 约束**：`icicle.shadowMap` 在 `icicle.forwardPlus` 中是按 View 生成的（不同视口/相机有各自视锥拟合的 CSM），而 `gi.ddgi_trace` 是 `scope: "frame"`（在所有 View 之前运行一次）。
   - 因此，遵循 Flax 在 `GlobalSurfaceAtlasPass` 中的做法 [S1]，直接沿 `sunDirection` 从 `P_hit + N_hit * voxelSize` 发射一条 **12–16 步 Global SDF 阴影射线**计算 `sunVis ∈ [0, 1]`（带软阴影锥角因子 `min(sunVis, k * d / t)`）。这彻底解耦了 GI 与 View 阴影图，覆盖全部 144 m+ 级联范围，且天然支持多视口/Editor 分屏与 Image Target！
   - 未来接入聚光/点光集群缓冲时，同样在击中点叠加场景直接光源贡献。
3. **求上一帧 DDGI 间接光（多反弹闭环）**：
   - 以 `P_hit`、`N_hit` 和视线方向 `-rayDir` 查询**上一帧** DDGI 探针图集，得 `prev_gi = sample_ddgi_prev(P_hit, N_hit, -rayDir)`（单位为 $E / \pi$，见 §6.2）。
4. **合成出射辐射度**：
   ```wgsl
   let direct = (sun_color * max(dot(N_hit, sun_dir), 0.0) * sun_vis) / pi;
   // prev_gi 已为 E / pi，故直接乘 albedo（物理等价于 albedo * E / pi）
   let indirect = prev_gi * bounce_intensity;
   let radiance = (direct + indirect) * min(albedo, vec3f(0.95)) + emissive;
   ```
   > 能量守恒护栏：将 `albedo` 钳位在 `0.95` 以内（`bounce_intensity` 默认 `1.0`），确保无穷次迭代严格收敛（谱半径 `< 1`），绝不产生能量爆炸。
5. **未击中（Miss）**：直接求值天空/地面半球光 `mix(ground, sky, saturate(ray_dir.y * 0.5 + 0.5))`，与现有 `icicle::gi` 保持完全一致的基准色温。

> **演进路径**：若未来需要高质量低粗糙度离屏反射，可在不改动 DDGI 与 `icicle::gi` 契约的前提下，仅在 `evaluate_hit_radiance()` 背后叠加一层面向近景英雄物体的轻量 Surface Card 缓存。

---

## 5. DDGI 探针级联（Majercik 2019/2021 + Flax）

### 5.1 级联网格与环形滚动（Toroidal Scrolling）

每级 DDGI 级联对应一个固定维度的 3D 探针网格 `(Dx, Dy, Dz)`（要求均为 2 的幂以便位运算取模），间距随级联按 `3×` 扩大，与 Global SDF 级联覆盖范围一一对应：

- **Medium 默认**：2 级联 × `16 × 8 × 16`（单级联 2,048 探针，共 4,096 探针），间距 `1.0 m`（16×8×16 m）与 `3.0 m`（48×24×48 m）。
- **High**：3 级联 × `16 × 8 × 16`（共 6,144 探针），间距 `1.0 m` / `3.0 m` / `9.0 m`（144×72×144 m）。
- **Test（lavapipe）**：1 级联 × `8 × 4 × 8`（256 探针），间距 `1.0 m`。

**环形滚动地址映射**：
- 级联原点对齐到探针间距整数倍：`scroll_origin = vec3i(floor(camera_pos / spacing))`（网格索引空间）。
- 世界格点 `grid_coord = scroll_origin + local_coord - dims / 2` 映射到图集中的物理槽位：
  ```wgsl
  fn toroidal_index(grid_coord: vec3i, dims: vec3i) -> vec3u {
    return vec3u((grid_coord % dims + dims) % dims);
  }
  ```
- 当相机移动导致 `scroll_origin` 变化 $\Delta$ 时，凡是在某轴上新滚入边界的探针（`|new_grid - old_center| >= dims / 2`），在 `gi.ddgi_relocate` / CPU 均匀参数中将其状态置为 `PROBE_NEW`（偏移清零、本帧 hysteresis 强制为 `0.0`），其余未出界探针完整保留历史收敛数据，实现零闪烁的无限世界漫游。

### 5.2 八面体图集布局与 1px 边界包裹（Border Gutter）

每个探针的球面数据经八面体映射 [S11] 展开到 2D 图集（`packages/render/src/pools/octahedral.ts` 已有同源编解码实现），所有级联按层存放在 `texture_2d_array`（每级联 1 层，层数 = `cascadeCount`）：

| 资源 | 格式（Core / Tier1） | 单探针纹素（内芯 + 1px 边框） | `16×8×16` 单层尺寸 | 3 级联总显存（双缓冲） |
|---|---|---|---|---|
| **Irradiance Atlas** | `rgba16float`（Core） | `6×6` 内芯 → **`8×8`** | `2048 × 64` | `2048×64×3×8B × 2` = **6.0 MB** |
| **Distance Moments Atlas** | `rgba16float`（Core）<br>`rg16float`（可选 tier1） | `14×14` 内芯 → **`16×16`** | `4096 × 128` | **24.0 MB**（Core）<br>**12.0 MB**（tier1） |
| **Probe State Buffer** | `storage` `array<vec4f>` | 16 B / 探针（`offset.xyz` + `state_age`） | 32 KB / 级联 | **0.1 MB** |

> 尺寸校验：`4096 × 128` 远低于 WebGPU 默认 `maxTextureDimension2D = 8192` [S8]。Irradiance 编码前采用 Majercik 2019 的感知伽马 $I' = I^{1/\gamma}$（$\gamma = 5.0$），采样插值后再还原 $I = (I')^\gamma$，大幅抑制明暗交界处的线性插值漏光 [S5]。

**八面体映射与 1px 边框复制规则（WGSL）**：

```wgsl
fn sign_not_zero(v: vec2f) -> vec2f {
  return select(vec2f(-1.0), vec2f(1.0), v >= vec2f(0.0));
}

/** 单位方向 -> [-1, 1]^2 八面体坐标（与 pools/octahedral.ts 一致）。 */
fn oct_encode(n: vec3f) -> vec2f {
  let l1 = abs(n.x) + abs(n.y) + abs(n.z);
  var p = n.xy / max(l1, 1e-6);
  if (n.z < 0.0) {
    p = (1.0 - abs(p.yx)) * sign_not_zero(p);
  }
  return p;
}

/** [-1, 1]^2 -> 单位方向。 */
fn oct_decode(e: vec2f) -> vec3f {
  var v = vec3f(e.xy, 1.0 - abs(e.x) - abs(e.y));
  if (v.z < 0.0) {
    let folded = (1.0 - abs(v.yx)) * sign_not_zero(v.xy);
    v.x = folded.x;
    v.y = folded.y;
  }
  return normalize(v);
}

/**
 * 将 1px 边框像素坐标 (tx, ty) ∈ [0, S-1]^2（S = 8 或 16）映射到对应的内芯源坐标：
 * - 四个角点映射到对角内芯角点：(0,0)->(S-2,S-2), (S-1,0)->(1,S-2) 等；
 * - 四条边映射到相邻内芯边界的镜像位置：如顶边 (x, 0) -> (S-1-x, 1)。
 */
fn oct_border_source(t: vec2u, S: u32) -> vec2u {
  let max_i = S - 1u;
  let on_x = (t.x == 0u || t.x == max_i);
  let on_y = (t.y == 0u || t.y == max_i);
  if (on_x && on_y) {
    return vec2u(select(1u, S - 2u, t.x == 0u), select(1u, S - 2u, t.y == 0u));
  }
  if (on_y) {
    return vec2u(max_i - t.x, select(S - 2u, 1u, t.y == 0u));
  }
  return vec2u(select(S - 2u, 1u, t.x == 0u), max_i - t.y);
}
```

### 5.3 四阶段 `scope: "frame"` Compute 管线

在 `RenderGraph`（`packages/gpu/src/render-graph.ts`）中注册一个 `FrameFeature`（`id: "icicle.gi"`，`scope: "frame"`，排在 `icicle.deform.bounds` 之后、所有 View 之前）。

> **Render Graph 适配说明**：当前 `packages/gpu/src/render-graph.ts` 的 `TextureDescriptor` 仅支持 2D 尺寸（`[w, h]`），而 `importTexture` 原生支持任意 `GPUTexture`（含 `dimension: "3d"` 与 `2d-array`）。由于 Global SDF 级联、DDGI 双缓冲图集与 Probe State 均为跨帧持久状态资源（随 `Session Setup` 创建与重建，ADR-0029），由 `GiSystem` 自身持有并在 `setup(graph)` 中通过 `graph.importTexture` / `graph.importBuffer` 导入、通过 `graph.publish` 公开即可，**无需改动 Render Graph 核心数据结构**（顺带在 `render.graph_snapshot` 中自动记录全部 4 个 Pass 的依赖、dispatch 计数与 GPU 耗时）。若 `GI` 开启且当前帧处于双缓冲翻转，`current` 历史图集通过 `graph.output(...)` 标记以防无 View 消费时被误剔除。

四 Pass 精确职责与公式：

#### Pass 1：`frame/gi.global_sdf`
- 按 §3.3 更新脏级联/脏块，写入 `icicle.globalSdf`（`rgba16float`）与 `icicle.globalSurface`（`rgba8unorm`）。

#### Pass 2：`frame/gi.ddgi_trace`
- Dispatch：`ceil(activeProbes * raysPerProbe / 64)`（每个线程追踪 1 条射线；`INACTIVE` 探针仅追踪前 16 条用于周期唤醒检测，节省 ~40–60% 射线开销）。
- **确定性球面 Fibonacci 射线生成**（严格遵守 ADR-0003，无 `Math.random()` / 墙钟）：
  ```wgsl
  const golden_ratio = 1.6180339887498949;
  const two_pi = 6.2831853071795865;

  fn spherical_fibonacci(i: u32, n: u32) -> vec3f {
    let phi = two_pi * fract(f32(i) / golden_ratio);
    let cos_theta = 1.0 - (2.0 * f32(i) + 1.0) / f32(n);
    let sin_theta = sqrt(saturate(1.0 - cos_theta * cos_theta));
    return vec3f(cos(phi) * sin_theta, sin(phi) * sin_theta, cos_theta);
  }
  ```
  每帧用由 `frameIndex` 经 Halton(2, 3, 5) / 3D R-sequence 导出的确定性单位四元数（CPU 侧算好写入 `DdgiUniforms.ray_rotation: mat3x3f`）旋转全部射线方向，保证时间超采样覆盖全向球面且 Headless run 黄金图 100% 复现。
- **步进与记录**：从 `probePos = baseGridPos + probeState.offset` 沿 `rayDir` 调用 `trace_global_sdf`（最大步数 48–64，最大距离 `1.5 * cascadeExtent`）。按 §4.2 计算击中辐射度，写入瞬态 `rayBuffer`（`vec4f(radiance.rgb, signed_hit_dist)`：若击中背面/起始在物体内，写负值 `-0.2 * abs(dist)` 以标记背面击中）。

#### Pass 3：`frame/gi.ddgi_update`
分为两个紧凑 Compute Dispatch（可共享同一 `rayBuffer` 读取）：

1. **Irradiance 更新**（`@workgroup_size(8, 8, 1)`，每工作组处理 1 个探针的 `8×8` 块，利用 `workgroupStorage` 缓存本探针的 `R` 条射线减少全局带宽）：
   - 对内芯 `6×6` 线程，计算纹素八面体方向 `dir = oct_decode(uv)`：
     $$\text{result} = \frac{\sum_{i: d_i \ge 0} \max(\mathbf{dir} \cdot \mathbf{r}_i, 0) \cdot L_i}{\max\left(\sum_{i: d_i \ge 0} \max(\mathbf{dir} \cdot \mathbf{r}_i, 0), 10^{-5}\right)}$$
     （若该探针背面击中比例 `> 0.25`，停止累加新辐照度以免被封闭内部黑洞污染。）
   - **自适应滞后滤波（Adaptive Hysteresis，Majercik 2021）** [S6]：
     - 稳态默认值 $\alpha = 0.97$；
     - `PROBE_NEW`（首帧或刚滚入）强制 $\alpha = 0.0$（瞬间收敛）；
     - 感知亮度突变检测：记 `delta = max_channel(abs(new_enc - prev_enc))`；若 `delta > 0.25`（如灯光开关或门打开），将 $\alpha$ 临时降至 `max(0.0, alpha - 0.15)` 加速响应；对显著变暗更激进，避免漏光拖尾；
     - 写入感知编码值 `mix(pow(result, 1/5), prev_enc, alpha)` 至 shared memory，执行 `workgroupBarrier()`；
   - 边框线程按 `oct_border_source(local_id.xy, 8u)` 从 shared memory 复制 1px 边框，一次性 `textureStore` 写入 `irradianceAtlas[current]`。

2. **Distance Moments 更新**（`@workgroup_size(16, 16, 1)`，每工作组处理 1 个探针的 `16×16` 块）：
   - 内芯 `14×14` 线程以锐化余弦权重 $w_i = \max(\mathbf{dir} \cdot \mathbf{r}_i, 0)^{\text{depthSharpness}}$（`depthSharpness = 50.0`）积分钳位距离 $d_i' = \min(|d_i|, 1.5 \cdot \text{spacing})$ 与 $(d_i')^2$，得 $(\mu_1, \mu_2)$；
   - 按滞后系数混合并经 `workgroupBarrier()` 复制 1px 边框，写入 `distanceAtlas[current]`（`.rg = vec2f(mean, meanSq)`）。

#### Pass 4：`frame/gi.ddgi_relocate`（重定位 + 活跃分类）
- `@workgroup_size(64)`，每线程处理 1 个探针（参考 Majercik 2021 [S6]）：
  - 遍历前 `min(R, 32)` 条射线，统计背面击中数 `backface_count`、最近背面距离 `closest_backface_dist` 及其方向、最近正面距离 `closest_frontface_dist` 及其方向、最远正面方向 `farthest_frontface_dir`。
  - **逃离几何内部（Backface Escape）**：若 `backface_count / count > 0.25`，沿最近背面方向外推（结合 `sample_global_sdf_gradient(probePos)` 的直接梯度推进，比纯光追法收敛更快！），位移叠加至 `offset`。
  - **远离薄壁贴面（Frontface Backoff）**：若无过多背面击中但 `closest_frontface_dist < 0.2 * spacing`，向最远正面方向微推，保持最小安全间隙。
  - **回正漂移（Drift Home）**：若四周开阔（`closest_frontface_dist > 0.5 * spacing` 且无背面击中），以小步长向格点中心归位。
  - **椭球钳位**：限制 `|offset.xyz| <= 0.45 * spacing`（每轴独立钳位），确保探针永不跨出自身单元造成三线性网格反转。
  - **状态分类**：若钳位后仍 `backface_ratio > 0.8`（完全埋在实心山体/厚墙内），标记为 `PROBE_INACTIVE`，渲染采样时权重直接置 0，下帧射线预算减至最小唤醒探针数。

### 5.4 运行时探针采样与 Chebyshev 可见性公式

对任意世界表面点 `P`、法线 `N`、视线 `V`、采样方向 `dir`：

1. **级联选择**：从 Cascade 0 起找包含 `P` 的最精细级联 `c`；若 `P` 落在级联外缘 `15%` 过渡带内，同时采样 `c+1`（或最外级联外混合至天空/地面半球光）。
2. **表面偏移防自遮挡**：
   $$\mathbf{P}_{\text{bias}} = \mathbf{P} + \left(k_{\text{normal}} \cdot \mathbf{N} + k_{\text{view}} \cdot \mathbf{V}\right) \cdot \text{spacing}_c$$
   默认 $k_{\text{normal}} = 0.20$，$k_{\text{view}} = 0.08$ [S5][S6]。
3. **8 探针三线性笼权重**：定位包含 $\mathbf{P}_{\text{bias}}$ 的 8 个相邻探针 $j \in \{0..7\}$，对每个探针：
   - 若 `state == PROBE_INACTIVE`：跳过（权重 0）。
   - 探针实际世界坐标 $\mathbf{Q}_j = \text{gridPos}_j + \text{offset}_j$；$\mathbf{d}_{\text{unbiased}} = \mathbf{Q}_j - \mathbf{P}$，$\mathbf{d}_{\text{biased}} = \mathbf{Q}_j - \mathbf{P}_{\text{bias}}$，$r = \|\mathbf{d}_{\text{biased}}\|$。
   - **平滑背面包裹权重**（消除法线朝向突变）：
     $$w_{\text{dir}} = \left(\frac{\mathbf{N} \cdot \widehat{\mathbf{d}_{\text{unbiased}}} + 1}{2}\right)^2 + 0.2$$
   - **单边 Chebyshev 不等式可见性测试**（消除穿墙漏光）[S5]：
     用方向 $-\widehat{\mathbf{d}_{\text{biased}}}$ 采样探针 $j$ 的 Distance Atlas 得 $(\mu_1, \mu_2)$：
     $$w_{\text{cheb}} = \begin{cases} 1 & r \le \mu_1 \\ \max\left(\left(\dfrac{\sigma^2}{\sigma^2 + (r - \mu_1)^2}\right)^3, 0\right) & r > \mu_1 \end{cases}, \quad \sigma^2 = |\mu_2 - \mu_1^2|$$
   - **微小权重压制**：$w = w_{\text{dir}} \cdot w_{\text{cheb}}$；若 $w < 0.2$ 则 $w \leftarrow w \cdot (w^2 / 0.04)$，再乘以三线性权重 $w_{\text{trilin}}$。
4. **辐照度加权平均与伽马还原**：
   - 用采样方向 `dir` 查每个探针的 Irradiance Atlas 得 $I'_j$：
   $$\mathbf{E}_{\text{norm}}(\mathbf{dir}) = \left(\frac{\sum_{j=0}^{7} w_j \cdot I'_j}{\max\left(\sum_{j=0}^{7} w_j, 10^{-5}\right)}\right)^{\gamma}, \quad \gamma = 5.0$$

---

## 6. `icicle::gi` 演化、Shading Model 与管线集成

### 6.1 Bind Group 与 WebGPU 默认 Limits 核验

检查 `packages/render/src/forward-plus/forward-plus.ts` 现有绑定布局（`opaque` 与 `outline` Pass）：

| Group | 现有用途 | Sampled Texture | Sampler | Storage Buffer | Uniform Buffer |
|---|---|---|---|---|---|
| `@group(0)` | `drawLayout`（view, geometry, instances, materials, visible, T0 bucket） | 0 | 0 | 4 | 1（T0: 2） |
| `@group(1)` | `pages.layout`（TextureTable + 4 sampler + 10 `texture_2d_array`） | 10 | 4 | 1 | 0 |
| `@group(2)` | `shadowLayout`（shadow_map + shadow_sampler） | 1 | 1 | 0 | 0 |
| **`@group(3)`（新增）** | **`giLayout`（`ddgi_uniforms` + `ddgi_irradiance` + `ddgi_distance` + `ddgi_sampler` + `ddgi_probes`）** | **2** | **1** | **1** | **1** |
| **合计 / WebGPU Core 默认上限** | **4 / 4** ✅ | **13 / 16** ✅ | **6 / 16** ✅ | **6 / 8** ✅ | **2(3) / 12** ✅ |

全部落在 WebGPU Core 默认 limits 内，**无需任何扩展或额外 Shader Variant**：当 GI 关闭或 View Mode 为 `unlit` 时，`@group(3)` 绑定 1×1 占位纹理与 `enabled = 0u` 的 uniform，零管线重编译。

### 6.2 `icicle::gi` 契约演化与辐射度单位约定

现有 `packages/render/src/forward-plus/shading-models.ts`（第 74–88 行）中：
- `icicle::pbr::indirect` 计算 `s.albedo * (1.0 - s.metallic) * irradiance(s.n)`（**未除以 $\pi$**）；
- `icicle::toon::indirect` 计算 `mix(irradiance(s.n), 0.5 * (irradiance(+Y) + irradiance(-Y)), s.gi_equalization) * s.base`；
- 现有 `irradiance(dir)` 返回 `mix(ground, sky, saturate(dir.y * 0.5 + 0.5))`。

**统一辐射度约定**：`icicle::gi::irradiance(dir)` 返回**除以 $\pi$ 后的半球辐照度**（即 Lambert 等效平均入射辐射度 $E(\mathbf{dir}) / \pi$）。由此：
- 半球光回退值 `mix(ground, sky, ...)` 与 DDGI 积分值（cosine-weighted average radiance，已归一化除以 $\sum \cos\theta$，天然就是 $E / \pi$！）**单位完全一致**，开/关 GI 或跨出最外级联边界时亮度无缝衔接，零跳变！

**演化后的 `icicle::gi` 模块（无历史包袱，直接替换 `set_hemisphere`）**：

```wgsl
@group(3) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(3) @binding(1) var ddgi_irradiance: texture_2d_array<f32>;
@group(3) @binding(2) var ddgi_distance: texture_2d_array<f32>;
@group(3) @binding(3) var ddgi_sampler: sampler;
@group(3) @binding(4) var<storage, read> ddgi_probes: array<vec4f>;

var<private> gi_sky: vec3f;
var<private> gi_ground: vec3f;
var<private> gi_world_pos: vec3f;
var<private> gi_normal: vec3f;
var<private> gi_view: vec3f;
var<private> gi_force_hemisphere: bool;

// 每像素懒缓存 8 探针 Chebyshev 权重，避免 Toon 调用 3 次 irradiance() 时重复算 3 遍 8 探针可见性！
var<private> gi_cage_ready: bool;
var<private> gi_cage_cascade: u32;
var<private> gi_cage_slots: array<vec2u, 8>; // 8 个探针在图集中的基坐标
var<private> gi_cage_weights: array<f32, 8>;
var<private> gi_cage_weight_sum: f32;
var<private> gi_cascade_blend: f32;          // 最外级联边缘向半球光过渡系数

/** 由 Material Pass 在调用 model::indirect 之前设置一次。 */
fn set_gi_context(world_pos: vec3f, normal: vec3f, view_dir: vec3f, sky: vec3f, ground: vec3f, use_ddgi: bool) {
  gi_world_pos = world_pos;
  gi_normal = normal;
  gi_view = view_dir;
  gi_sky = sky;
  gi_ground = ground;
  gi_force_hemisphere = !use_ddgi || (ddgi.cascade_count == 0u);
  gi_cage_ready = false;
}

/** 保持现有所有 Shading Model 调用签名零改动！ */
fn irradiance(dir: vec3f) -> vec3f {
  let hemi = mix(gi_ground, gi_sky, saturate(dir.y * 0.5 + 0.5));
  if (gi_force_hemisphere) { return hemi; }
  if (!gi_cage_ready) { prepare_probe_cage(); gi_cage_ready = true; }
  if (gi_cage_weight_sum <= 1e-5) { return hemi; }
  let ddgi_val = sample_cage_irradiance(dir);
  return mix(ddgi_val, hemi, gi_cascade_blend);
}

/** 粗糙镜面间接光：粗糙表面直接用反射方向采样 DDGI，光滑金属可后续平滑接入 SDF 反射。 */
fn specular_indirect(reflect_dir: vec3f, roughness: f32) -> vec3f {
  return irradiance(reflect_dir) * mix(1.0, 0.85, roughness);
}
```

### 6.3 各渲染消费方验证

| 消费方 | 集成方式与效果 |
|---|---|
| **PBR (`icicle::pbr`)** | 漫反射继续调用 `irradiance(s.n)`，获得彩色墙面色溢、暗角间接阴影与自发光区域光；粗糙镜面将 `f0(s) * irradiance(reflect(-v, s.n))` 升级为粗糙度感知 Schlick Fresnel `f_rough * specular_indirect(reflect(-v, s.n), s.roughness)`，消除高粗糙度金属边缘发亮。 |
| **Toon (`icicle::toon`)** | 现有 `indirect` 已调用 `irradiance(s.n)`、`irradiance(+Y)`、`irradiance(-Y)` 并按 `gi_equalization` 混合！配合**像素级探针笼懒缓存**，3 次调用只做 1 次 Chebyshev 可见性测试，零额外开销即可让二次元角色在红墙旁/绿草地上获得柔和的环境色溢，同时 `giEqualizationFactor = 0.9` 保持脸部平坦通透。 |
| **Unlit (`icicle::unlit`)** | `indirect` 恒为 0，接收端完全不受影响；作为发射端可通过 `GiMaterial` 将自发光注入 Global Surface Cache 充当灯箱/霓虹面积光。 |
| **粒子 (`lit` 模式)** | 粒子渲染 Pass 绑定 `@group(3)` 的 `icicle.ddgi`，调用 `set_gi_context` + 各向同性采样 `0.5 * (irradiance(+Y) + irradiance(-Y))`（烟雾/灰尘自然受房间彩色间接光照亮）；粒子模拟 Pass 读取 `icicle.globalSdf` 实现 GPU 世界碰撞。 |

### 6.4 调试 View Mode、ECS Resource 与 Inspection Protocol

1. **新增调试 View Mode**（扩展 `viewModes` 与 `packages/render/src/extract/view-mode-feature.ts`，遵守 ADR-0038 渲染侧状态不进 World）：
   - `giIrradiance`：在 `opaque` 入口的 `View.counts.z` 分支中输出纯间接辐照度 `irradiance(normalize(input.normal))`（不乘 albedo、不含太阳直接光），直观核验色溢与防漏光效果。
   - `giProbes`：新增轻量 Render Feature `icicle.gi_probes`（排在 `icicle.tonemap` 之后或 `opaque` 之后、深度测试 `greater-equal`），用 `drawInstanced` 在每个探针的 `basePos + offset` 处画小球，按方向采样该探针 Irradiance Atlas 上色（`INACTIVE` 探针标红，发生重定位的探针画偏移指示线），直接对标 Flax 的 DDGI Probe Debug View。
   - `globalSdf`：在 `icicle.view_mode` 中新增全屏片元入口，从相机发射射线调用 `trace_global_sdf`，渲染 Global SDF 等值面法线 / Surface Cache Albedo，便于 agent 与开发者定位 SDF 精度或穿模问题。
2. **ECS Resource `icicle.GlobalIllumination`**（`state: true`，进 `.iscene` 与 `World Hash`）：
   - `enabled: boolean`（默认 `true`，或按场景/预设开启）
   - `preset: "off" | "test" | "low" | "medium" | "high"`
   - 高级覆写字段：`cascadeCount`、`sdfResolution`、`probeSpacing`、`raysPerProbe`、`hysteresis`、`bounceIntensity`、`normalBias`、`viewBias`、`relocationEnabled`
   - 放在 `Extract` 阶段提取到 GI Render Feature；配置变更（如切换 preset 或改 `probeSpacing`）时自动重建探针缓冲与 SDF 纹理。
3. **Inspection Protocol 零冗余集成**：
   - `render.set_view_mode { mode: "giIrradiance" | "giProbes" | "globalSdf" }` 直接复用现有方法；
   - `render.residency` 增加 `meshSdf` 池统计与预算；
   - `render.graph_snapshot` 与 `render.gpu_profiles` 自动呈现 4 个 `frame/gi.*` Pass 的 dispatch 数与逐 Pass 耗时。

---

## 7. 性能、显存与 Dawn lavapipe 测试预算

### 7.1 四档预设与资源预算

| 预设 | Global SDF 级联 | SDF + Surface VRAM | DDGI 探针级联 | DDGI VRAM（Core `rgba16f` 双缓冲） | 每探针射线 | 每帧总射线数 | 硬件估算（中端 GPU） | Dawn lavapipe 估算（CI CPU） |
|---|---|---|---|---|---|---|---|---|
| **`test`（单测/CI）** | 1 级 × `32³`（16m） | `0.38 MB` | 1 级 × `8×4×8`（256） | `0.75 MB` | `32` | `8,192` | `< 0.2 ms` | **~15–30 ms / 帧** |
| **`low`（集显/移动）** | 2 级 × `64³`（16/48m） | `6.0 MB` | 2 级 × `8×6×8`（768） | `2.4 MB` | `48` | `36,864` | `~0.8 ms` | ~120 ms |
| **`medium`（默认）** | 3 级 × `64³`（16/48/144m） | `9.0 MB` | 2 级 × `16×8×16`（4,096） | `20.0 MB` | `64` | `262,144` | `~1.8–2.5 ms` | — |
| **`high`（桌面高画质）** | 3 级 × `128³`（16/48/144m） | `72.0 MB` | 3 级 × `16×8×16`（6,144） | `30.0 MB` | `128` | `786,432` | `~4.0–5.5 ms` | — |

> 注：以上 DDGI VRAM 为 WebGPU Core 双缓冲保守值；若设备启用 `texture-formats-tier1` 将 Distance Moments 降为 `rg16float`，`medium` 总 VRAM 降至 **21 MB**（与 Flax 的 49 MB / 5 万探针处于同一效率量级）。`rayBuffer` 为瞬态池化缓冲，`medium` 档 `262,144 × 16 B = 4.0 MB`。

### 7.2 测试与验证策略（TDD + Golden Image）

1. **纯单元测试（`*.test.ts`，Node，毫秒级）**：
   - `bakeMeshSdf`：单位立方体、球体、开放单面平面（验证加厚壳符号）、UV 最近点提取、确定性逐字节复现；
   - 环形滚动索引、八面体 `oct_border_source` 4 角点与 4 边界对称性验证；
   - `GiMaterialTable` 与 `MeshSdfPool` free-list / budget / 扩容边界测试。
2. **GPU 节点测试（`*.gpu.test.ts`，Dawn lavapipe，使用 `test` 预设）**：
   - **Cornell Box 经典色溢验证**：红左墙 + 绿右墙 + 白背墙/地面 + 顶灯/太阳，推进 8 帧（低滞后快速收敛），断言靠近红墙的白球左侧像素 `R > G * 1.3`，靠近绿墙右侧 `G > R * 1.3`；
   - **薄墙防漏光验证（Chebyshev）**：中间插入隔墙，亮室太阳直照、暗室完全遮挡，验证暗室无显著穿墙亮斑；
   - **动态物体实时响应**：移动遮挡物或切换自发光板颜色，数帧内间接光照同步变化；
   - **探针防穿模重定位**：在探针初始格点放置实心方块，断言 `gi.ddgi_relocate` 将探针推出到 `sdf > 0` 区域或标记 `INACTIVE`；
   - **Toon `giEqualizationFactor` 与 View Mode 回归**：验证 `giIrradiance`、`giProbes`、`globalSdf` 渲染无 validation error 且像素非空，设备丢失后 `Session Setup` 完整恢复。

---

## 8. 推荐实施阶段划分

| 阶段 | 交付内容 | 可验证里程碑 |
|---|---|---|
| **M1：Mesh SDF 烘焙与 `MeshSdfPool`** | `packages/importers` 确定性 `bakeMeshSdf`（含最近点 UV）、`BakedMesh` 扩展、`MeshSdfPool` + `InstanceRecord.sdf_id` + `AssetResidency` / `render.residency` | 单测覆盖闭合/开放网格与确定性缓存；未烘焙网格回退 `sdBox` |
| **M2：Global SDF 级联 + Surface Voxel Cache** | `GiMaterialTable`、`gi.global_sdf` Compute Pass、Published `icicle.globalSdf` / `icicle.globalSurface`、`icicle::global_sdf` WESL 模块、`globalSdf` View Mode | lavapipe GPU 测试验证 SDF 精确距离、法线梯度、纹理采样色溢及粒子碰撞可读 |
| **M3：DDGI 探针级联核心** | `gi.ddgi_trace` / `gi.ddgi_update` / `gi.ddgi_relocate`、双缓冲八面体图集、确定性 Fibonacci 旋转、Chebyshev 采样与多反弹闭环 | Cornell Box 色溢、薄墙防漏光、探针重定位 GPU 测试通过 |
| **M4：`icicle::gi` 集成、ECS 与调试视图** | `icicle::gi` 位置感知 + 像素级探针笼缓存、PBR/Toon/粒子接入、`icicle.GlobalIllumination` Resource、`giIrradiance` / `giProbes` View Mode、设备丢失重建 | 完整 Forward+ PBR+Toon 场景 Golden Image，T0/T1/T2 零分叉验证 |

---

## 参考来源

- **[S1]** Flax Engine GitHub Repository — `Source/Engine/Renderer/GI/GlobalSignDistanceFieldPass.h`, `GlobalSurfaceAtlasPass.h`, `DynamicDiffuseGlobalIlluminationPass.h` (`github.com/FlaxEngine/FlaxEngine`)
- **[S2]** Flax Engine Documentation — Global Illumination & DDGI (`docs.flaxengine.com/manual/graphics/lighting/gi/`)
- **[S3]** Flax Engine Documentation — Global SDF (`docs.flaxengine.com/manual/graphics/lighting/gi/global-sdf.html`)
- **[S4]** Flax Engine Documentation — Global Surface Atlas (`docs.flaxengine.com/manual/graphics/lighting/gi/global-surface-atlas.html`)
- **[S5]** Z. Majercik, J.-P. Guertin, D. Nowrouzezahrai, M. McGuire, *"Dynamic Diffuse Global Illumination with Ray-Traced Irradiance Fields"*, Journal of Computer Graphics Techniques (JCGT), Vol. 8, No. 2, 2019.
- **[S6]** Z. Majercik, A. Marrs, J. Spjut, M. McGuire, *"Scaling Probe-Based Real-Time Dynamic Global Illumination for Production"*, Journal of Computer Graphics Techniques (JCGT), Vol. 10, No. 2, 2021 (NVIDIA RTXGI SDK).
- **[S7]** Z. Majercik et al., *"Dynamic Diffuse Global Illumination Resampling"*, Eurographics Symposium on Rendering / Computer Graphics Forum, 2021.
- **[S8]** W3C WebGPU Specification — §26.1.1 Plain Color Formats (`STORAGE_BINDING`, `filterable`, `texture-formats-tier1`) & §3.6.2 Supported Limits (`w3.org/TR/webgpu/`).
- **[S9]** J. A. Bærentzen & H. Aanæs, *"Signed Distance Computation Using the Angle Weighted Pseudonormal"*, IEEE TVCG, Vol. 11, No. 3, 2005.
- **[S10]** A. Jacobson, L. Kavan, O. Sorkine-Hornung, *"Robust Inside-Outside Segmentation using Generalized Winding Numbers"*, ACM SIGGRAPH 2013.
- **[S11]** Z. H. Cigolle, S. Donow, D. Evangelakos, M. Mara, M. McGuire, Q. Meyer, *"A Survey of Efficient Representations for Independent Unit Vectors"*, JCGT, Vol. 3, No. 2, 2014.
