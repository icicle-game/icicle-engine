# 研究：Nanite 式虚拟几何体（Cluster DAG、HZB 两阶段遮挡剔除与 Visibility Buffer）架构

- Ticket：#561
- 调研日期：2026-11-27
- 方法：对照 `icicle-engine` 现有源码与 ADR（ADR-0004/0005/0006/0008/0014/0021/0025/0038/0041），交叉核验一手来源（UE5 Nanite SIGGRAPH 2021 讲稿、`zeux/meshoptimizer` 1.3.0 实装包与 `clusterlod.h`、Bevy `bevy_pbr::meshlet`、Schied & Dachsbacher 2015 / Burns & Hunt 2013、Mara & McGuire 2013、WebGPU 核心规范与 Dawn lavapipe limits）。每条外部结论后的 `[Sn]` 对应文末来源。

---

## TL;DR

1. **Cluster DAG 烘焙复用现有 `meshoptimizer` 1.3.0，分组用纯 TS 实现**：已安装的 `meshoptimizer@1.3.0` JS/WASM 导出了 `MeshoptClusterizer`（`buildMeshletsFlex`、`computeMeshletBounds`、`computeSphereBounds`）与 `MeshoptSimplifier`（`simplifyWithAttributes`、`generatePositionRemap`、`LockBorder`/`Sparse`/`ErrorAbsolute`），但**未导出** C++ 版的 `meshopt_partitionClusters` [S3]。因此离线/导入期按 Section 自底向上迭代：纯 TS 确定性邻接+Morton 空间分组（目标 $K=4$ Cluster/组）→ 锁定跨组共享位置顶点 → `ErrorAbsolute` + `Sparse` 简化至 ~50% → 重新切分为父 Cluster → 用 `computeSphereBounds` 合并单调嵌套包围球并累加误差 `groupError = maxChildError + simplifyError`。全流程纯函数、跨平台逐字节确定，契合 ADR-0041。
2. **数据布局增量扩展 `GeometryPool` 与 `InstancePool`，零破坏兼容既有网格**：`GeometryPool` 新增 Stream 10（`clusterLod`，每 Cluster 12 words = 48 B），显式区分用于剔除的**紧包围球**（`clusterBounds.sphere`）与用于无裂缝切面判定的**同组共享单调 LOD 球**（`lodSphere`/`parentSphere`）；用 `parentError < 0.0`（或 `is_root` 位）代替 `+Infinity`，规避 WGSL 浮点无穷大未定义行为 [S9]。每个 Section 的 LOD 0 叶 Cluster 连续排在最前 `[firstCluster, firstCluster + leafClusterCount)`，`InstanceRecord` 利用现有的 padding word 23 存 `leafClusterCount`（不膨胀 96 B 记录）。
3. **GPU 切面选择与两阶段 HZB 剔除由 `icicle.forwardPlus` 与 `icicle.visibilityBuffer` 共享**：WebGPU 无跨 workgroup 前向进度保证，不能做 Nanite 式 persistent-thread 全局工作窃取队列 [S1][S9]。推荐 **Phase 1：实例粗剔除 → `dispatchWorkgroupsIndirect` 平面并行 Cluster DAG 切面+视锥+法线锥+两阶段 HZB 剔除**（仅 2 次 compute dispatch）；**Phase 2（可选）**：对 `clusterCount > 256` 的超大网格在中间插入 8 叉浅层 BVH 的逐层 ping-pong `dispatchWorkgroupsIndirect`（最多 6 层，绝不死锁）。HZB 在 Reversed-Z（近 1 远 0）下取 `min()` 归约、`r32float` PoT 尺寸、`boxMaxZ < hzbMinDepth` 判定遮挡，靠 `RenderGraph.history`（为 `TextureDescriptor` 增补可选 `mipLevelCount`）跨帧承接。
4. **Visibility Buffer（`icicle.visibilityBuffer`）走硬件光栅 `r32uint` + Compute Tile 分类解算，100% 复用 `ShadingModel` 契约**：核心 WebGPU/Dawn lavapipe 无 64 位原子操作，软件光栅不可作为通用基线 [S9][S10]。硬件光栅写入 `depth32float`（Reversed-Z `greater`）与 `r32uint`（`0` 为背景，非零编码 `((visibleClusterIndex << 7) | triangleIndex) + 1`，25 位支持 3355 万可见 Cluster + 7 位覆盖 128 三角形，无需 `primitive-index`，原生支持 `icicle_alpha_mask`）。解算阶段先以 8×8 Tile Compute 分类统计每个 Shading Model（含开关变体）命中的 Tile 并清空背景像素，再按 Shading Model 执行 `dispatchWorkgroupsIndirect`：用**齐次无奇点解析重心坐标及屏幕空间导数 `ddx`/`ddy`** 重建 `SurfaceInput` 并直接调用 `surface`/`direct`/`indirect`/`resolve` 与 `icicle_texture::sample`（`TexturePages` 已具备 `computeStage` 可见性），同时写出与 `icicle.forwardPlus` 完全一致的 Published Resource（`icicle.sceneDepth`、`icicle.sceneNormal`、`icicle.sceneId`、`icicle.sceneColor`），令 `icicle.outline`（Hull Outline）、`icicle.tonemap`、`icicle.view_mode`、`icicle.highlight`、`icicle.grid`、`icicle.debug_draw` 与 `render.pick` 零修改通用。
5. **形变网格与阴影级联自然协同**：带 `instance_deformed` 标记的蒙皮/Morph 实例跳过 DAG 切面与法线锥剔除，直接发射连续的 LOD 0 叶区间 `[firstCluster, firstCluster + leafClusterCount)`，仍享受实例级与 HZB 剔除；阴影级联用正交误差投影公式（`e_px = e_w / cascade.texel`）配合更粗阈值（2–4 px），零额外数据大幅削减阴影三角形。

---

## 1. 现状盘点与设计约束

### 1.1 `icicle-engine` 已有地基

对照当前代码库，虚拟几何体所需的大多数基础设施已就位：

| 子系统 | 现有实现位置 | 已具备能力 | 需增量补齐 |
|---|---|---|---|
| Cluster 烘焙 | `packages/importers/src/bake-mesh.ts` | `MeshoptClusterizer.buildMeshlets`（上限 128 顶点 / 128 三角形）+ `computeMeshletBounds`（紧包围球 + 法线锥） | 多级 Cluster DAG 生成、`clusterLod` 流、`leafClusterCount` |
| 资产缓存与版本 | `packages/render/src/pools/baked-mesh.ts`、`asset-kinds.ts`、`gltf-importer.ts` | 确定性二进制 `encodeBakedMesh`、SHA-256 Import Key（ADR-0041） | `BakedMesh` 增补可选 `clusterLod` 与 `leafClusterCount`；升 `gltfImporter.version` 与 `MeshAssetKind.bakedVersion` |
| Geometry Pool | `packages/render/src/pools/geometry-pool.ts` | 单一 storage buffer（10 条流，头部存流基址），vertex pulling、`icicle_geometry` WESL 库 | 新增 Stream 10（`clusterLod`，12 words/Cluster）与解码函数 |
| Instance Pool | `packages/render/src/pools/instance-pool.ts` | 生命周期稳定槽位、96 B（24 words，word 23 空闲）、`instance_deformed` 标志 | word 23 存 `leafClusterCount`；新增 `prevWorld` 缓冲支持运动物体 HZB 重投影 |
| Shading Model / Texture | `packages/render/src/materials/material-table.ts`、`textures/texture-pages.ts`、`forward-plus/shading-models.ts` | 四函数契约（`surface`/`direct`/`indirect`/`resolve`）、显式梯度 `icicle_texture::sample`、**`TexturePages` 已带 `computeStage` 可见性**、`textureSampleCompareLevel` 已是显式 mip | `MaterialTable` 头部或辅助表暴露 `shadingModelBin` 索引供 Tile 分类使用 |
| Render Graph | `packages/gpu/src/render-graph.ts` | `history()` 双缓冲、`computePass` 允许子资源多 dispatch、按描述符池化 | `TextureDescriptor` 增补可选 `mipLevelCount`（用于 HZB 金字塔） |
| 相机与 Reversed-Z | `packages/render/src/extract/camera.ts`、`forward-plus/view-math.ts` | 视空间朝 `-Z`、`+Y` 向上、**Reversed-Z（近 1 远 0）**、深度比较 `greater`/`equal` | 记录每 View 上一帧 `prevClipFromWorld` 与 HZB 有效标志 |

### 1.2 WebGPU 核心规范与 Capability Tier 约束

依据 ADR-0004 与 WebGPU 核心规范默认 limits [S9]：

- **T0 / T1 / T2 全兼容**：默认路径必须跑在 T1（核心 WebGPU + `indirect-first-instance`）且不超出默认 limits，T0 通过动态 uniform offset 降级，T2 用 `multiDrawIndirect` 合并同 pipeline 的 Draw Bucket。
- **核心默认 limits 红线**：
  - `maxStorageBuffersPerShaderStage = 8`（计算/片元/顶点阶段各自独立）
  - `maxStorageTexturesPerShaderStage = 4`（决定了单次 HZB 归约最多同时写 4 级 mip，且 VisBuffer 解算同时写 `sceneColor`+`sceneNormal`+`sceneId` = 3 张 ≤ 4）
  - `maxComputeWorkgroupStorageSize = 16384` B（16 KB），`maxComputeInvocationsPerWorkgroup = 256`
  - `maxSampledTexturesPerShaderStage = 16`（`TexturePages` 占 10 张 + `shadowMap` 1 张 + `visBuffer`/`hzb` 1–2 张 ≤ 16）
- **不可依赖的缺失特性**：核心 WGSL 无 64 位整数（`u64`）、无 64 位 `atomicMax`（`atomic-vec2u-min-max` 在 Dawn lavapipe 与跨浏览器环境未普适 [S10]）、无 mesh shader、无跨 workgroup 前向进度保证（禁止 persistent-thread 轮询队列）、无 `float32-filterable` 保证（对 `r32float` HZB 只用 `textureLoad`，绝不 `textureSample`）。

---

## 2. Cluster DAG 离线 / 导入烘焙

### 2.1 `meshoptimizer` 1.3.0 实装能力核查

直接核查 `packages/importers/node_modules/meshoptimizer/meshopt_{clusterizer,simplifier}.d.ts`（版本 `1.3.0`）[S3]：

- **`MeshoptClusterizer` 已导出**：
  - `buildMeshlets(indices, positions, stride, maxVerts, maxTris, coneWeight?)`
  - `buildMeshletsFlex(indices, positions, stride, maxVerts, minTris, maxTris, coneWeight?, splitFactor?)`
  - `buildMeshletsSpatial(indices, positions, stride, maxVerts, minTris, maxTris, fillWeight?)`
  - `computeClusterBounds(indices, positions, stride)` / `computeMeshletBounds(buffers, positions, stride)`
  - `computeSphereBounds(positions, stride, radii?, radiiStride?)` — **可直接合并多个子包围球为紧凑的组包围球**。
- **`MeshoptSimplifier` 已导出**：
  - `generatePositionRemap(positions, stride)` — 线性时间按空间位置等价类映射顶点索引（处理 UV/法线缝）。
  - `simplifyWithAttributes(indices, positions, posStride, attrs, attrStride, attrWeights, vertexLock, targetIndexCount, targetError, flags?)`
  - `SimplifierFlags` 包含 `'LockBorder' | 'Sparse' | 'ErrorAbsolute' | 'Prune' | 'Regularize' | 'Permissive' | 'RegularizeLight' | 'PreserveFolds' | 'ErrorClamped'`。
- **关键缺失**：C++ 版 `meshoptimizer` 中的 `meshopt_partitionClusters` **未导出**至 1.3.0 的 JS/WASM 包。因此 Cluster 分组需在 `packages/importers` 中以确定性纯 TypeScript 实现（零额外 WASM/METIS 依赖，包体增量 < 3 KB）。

### 2.2 确定性自底向上 Cluster DAG 构建算法

网格的每个 `Section` 对应独立 `Material`，DAG 按 `Section` 独立构建，但跨 Section 共享的空间位置顶点必须纳入锁定集合，保证多材质接缝无裂缝。算法参考 UE5 Nanite [S1] 与 `zeux/meshoptimizer` `demo/clusterlod.h` [S2]：

```text
Input: positions (f32×3V), normals (f32×3V, optional), sections[{ material, indices }]
Config: maxClusterVertices = 128, minClusterTris = 64, maxClusterTris = 128,
        targetGroupSize = 4, simplifyRatio = 0.5, stallRatio = 0.85, maxLevels = 12
```

#### Step 0：空间位置等价映射与跨 Section 边界标记
1. 调用 `posRemap = MeshoptSimplifier.generatePositionRemap(positions, 3)`，将所有坐标 `(x, y, z)` 相同的顶点映射到同一个规范位置 ID `posId`。
   - **原因**：`gltf-importer.ts` 会因 UV 接缝、法线硬边或切线镜像将同一空间点拆分为多个顶点索引；若不按 `posId` 建邻接和锁边界，UV 接缝两侧会被分到不同组并各自坍缩，产生裂缝。
2. 统计每个 `posId` 出现在多少个 Section 中，记录 `crossSectionPos[posId] = (sectionCount > 1)`。

#### Step 1：LOD 0 叶 Cluster 生成
对每个 Section：
1. 调用 `MeshoptClusterizer.buildMeshletsFlex(section.indices, positions, 3, 128, 64, 128, 0.25, 2.0)`：
   - 相比 `buildMeshlets`，`buildMeshletsFlex` 的 `splitFactor = 2.0` 会在包围球异常拉伸时主动切分，大幅改善 LOD 包围球紧致度与 HZB 剔除效率 [S3]。
2. 调用 `MeshoptClusterizer.computeMeshletBounds` 得到每个叶 Cluster 的**紧剔除球** `cullSphere` 与法线锥 `cone`。
3. 初始化每个叶 Cluster $c$ 的 LOD 元数据：
   - `lodLevel = 0`
   - `lodError = 0.0`（精确源几何）
   - `lodSphere = cullSphere`
   - `parentError = -1.0`（哨兵值，表示尚无父节点 / DAG 根）
   - `parentSphere = cullSphere`
4. **低模短路**：若 `leafCount <= 1`（如立方体、低模道具），直接跳过 DAG 迭代，零烘焙开销、零内存膨胀。

#### Step 2：迭代构建 LOD 层级（`level = 0, 1, ..., maxLevels - 1`）
维护当前活跃层 Cluster 列表 `frontier`（初始为全部 LOD 0 叶 Cluster），当 `frontier.length > 1` 时循环：

##### 2a. 确定性邻接 + 空间局部性分组（纯 TS `partitionClusters`）
目标将 `frontier` 划分为若干大小为 $K = 4$ 的组（4 × 128 = 512 三角形 → 简化 50% 后 ~256 三角形 → 重切为 2 个父 Cluster，分支比 2:1，边界锁定占比低）：
1. **建簇间邻接图**：遍历每个活跃 Cluster 的全部三角形边 `(min(posId[a], posId[b]), max(posId[a], posId[b]))`，若一条规范边同时属于活跃 Cluster $u, v$（$u \ne v$），则无向边 $(u, v)$ 权重 `sharedEdges[u, v] += 1`。
2. **Morton 确定性排序**：将所有活跃 Cluster 的 `cullSphere` 中心按 Section AABB 量化为 10-bit/轴（30-bit Z-order Morton 码），按 `(mortonCode, clusterIndex)` 升序排列，确保跨运行、跨平台输入次序完全一致。
3. **贪心区域生长**：
   - 取未分配队列中首个 Cluster 作为新组 $G$ 的种子（优先选当前有效度数最小的种子可减少孤立碎片）。
   - 循环直到 `G.length === K` 或无未分配 Cluster：
     - 候选集 = 与 $G$ 中任意 Cluster 存在共享边的未分配 Cluster；若候选集为空（非连通网格岛），则回退至 Morton 序中空间距离最近的未分配 Cluster。
     - 对候选 $c$ 打分：
       $$\text{score}(c, G) = 1000 \cdot \sum_{u \in G} \text{sharedEdges}(c, u) - \frac{\| \mathbf{c}_c - \bar{\mathbf{c}}_G \|}{R_{\text{aabb}}}$$
     - 选最高分（严格按 `clusterIndex` 打破平局）并入 $G$。
4. **尾组吸收**：若最后出现大小为 1 的单簇孤组且总组数 $> 1$，将其并入与其共享边最多（次选中心最近）的已有组（允许该组临时扩至 $K+1$），防止单簇因边界全锁无法简化。

##### 2b. 组间边界锁定与受限简化
为确保任意相邻组在运行时选择不同 LOD 层级时**严格无缝**，本层位于不同组交界处的顶点绝不可移动；而下一层重新分组时会跨越旧边界，使原本锁定的边界顶点变成新组的内部顶点得以继续简化——这种“交替跨界分组”正是形成 **DAG（有向无环图）而非树** 的根本原因 [S1][S2]。

1. 统计本层每个 `posId` 被多少个活跃组引用：`posGroupCount[posId]`。
2. 对每个组 $G$：
   - 拼接组内全部 Cluster 的三角形索引为 `groupIndices`（全局顶点索引）。
   - 构造 `vertexLock`（仅需覆盖组内引用的顶点，或复用整网长度的 `Uint8Array` 在 `Sparse` 模式下按需置位后清零）：
     对组内每个顶点 $v$，`vertexLock[v] = (posGroupCount[posRemap[v]] > 1 || crossSectionPos[posRemap[v]]) ? 1 : 0`。
   - 调用 `MeshoptSimplifier.simplifyWithAttributes`：
     - `flags`: `['Sparse', 'ErrorAbsolute', 'LockBorder', 'Regularize']`
       - `'Sparse'`：无需重排整网顶点缓冲，复杂度仅与组内三角形数 $O(|T_G|)$ 成正比 [S3]。
       - `'ErrorAbsolute'`：误差直接以**网格局部空间米（m）**度量，不再依赖全局 scale，可直接送入 GPU 屏幕投影公式 [S3]。
       - `'LockBorder'`：同时保护网格本身的开放轮廓边界不内缩；若高 LOD 层级开放边过多导致简化停滞，可仅对 `level === 0` 启用或依赖 `vertexLock` 精确锁定组间边界。
     - 属性权重：若传入 `normals`（stride 3，权重 `[0.5, 0.5, 0.5]`），可显著保护硬边与法线特征；无额外属性时按 `meshopt_simplifier.test.js` 验证的用法传入空 `Float32Array(0), 0, []` [S3]。
     - `targetIndexCount = Math.max(3, Math.floor((groupIndices.length / 3) * 0.5) * 3)`，`targetError = 1e30`（允许达到目标减半率并返回真实 `simplifyError`）。
   - **停滞保护（保证 $O(\log N)$ 必然终止）**：
     若 `simplified.length >= groupIndices.length * 0.85`（边界锁定导致无法有效减面），将组 $G$ 中所有子 Cluster 保持 `parentError = -1.0`（升级为 DAG 根），不再产生父 Cluster，从下一层 `nextFrontier` 中移除。

##### 2c. 单调嵌套包围球与累加误差（无裂缝核心不变量）
对成功简化的组 $G$：
1. **合并单调组包围球** $S_G = (\mathbf{c}_G, r_G)$：收集所有子 Cluster $c \in G$ 的 `c.lodSphere`（注意是**`lodSphere`**而非 `cullSphere`，保证递归嵌套包含 $S_{\text{child}} \subseteq S_G$），调用：
   `MeshoptClusterizer.computeSphereBounds(childLodCenters, 3, childLodRadii, 1)` [S3]。
2. **累加单调误差**：
   $$e_G = \max_{c \in G}(c.\text{lodError}) + \text{simplifyError}_G$$
   - 为防误差精度塌缩或极小负值，取 `simplifyError_G = Math.max(0, resultError)`，并保证 $e_G \ge \max_{c \in G}(c.\text{lodError})$。
3. **回写子 Cluster 的父切面字段**：对组内每个子 Cluster $c \in G$ 写入**完全相同**的 `(parentSphere = S_G, parentError = e_G)`。
4. **重切父 Cluster**：对 `simplified` 调用 `MeshoptClusterizer.buildMeshletsFlex(..., 128, 64, 128, 0.25, 2.0)` 与 `computeMeshletBounds`，生成 1–2 个父 Cluster $p$：
   - `p.cullSphere`, `p.cone` = 各自的紧包围球与法线锥（用于视锥/背面/HZB 剔除）；
   - `p.lodSphere = S_G`, `p.lodError = e_G`（**全组父 Cluster 共享逐位一致的 $(S_G, e_G)$**！）；
   - `p.parentSphere = S_G`, `p.parentError = -1.0`（暂定为根，若下一层继续合并则被回写）；
   - `p.lodLevel = level + 1`, `p.groupId = nextGroupId`。
   - 将所有 $p$ 加入 `nextFrontier`。

#### 2.3 无裂缝唯一切面定理（为什么必须区分 `cullSphere` 与 `lodSphere`）

设投影误差函数 $P(S, e)$ 对包围球包含关系（$S_1 \subseteq S_2 \implies P(S_1, e) \le P(S_2, e)$）和误差（$e_1 \le e_2 \implies P(S, e_1) \le P(S, e_2)$）均单调非减。沿 DAG 中任意一条叶到根路径 $c_0 \to c_1 \to \dots \to c_k$：
$$0 = P(S_0, e_0) \le P(S_1, e_1) \le \dots \le P(S_k, e_k) < P_{\text{root}} = +\infty$$
对任意屏幕像素阈值 $T \ge 0$，半开区间族 $\{[P_i, P_{i+1}) \mid P_i < P_{i+1}\}$ 构成 $[0, +\infty)$ 的**严格互斥完备划分**。运行时每个 Cluster 独立判定：
$$\text{onCut}(c) \iff \big(c.\text{isRoot} \;\lor\; P(c.\text{parentSphere}, c.\text{parentError}) > T\big) \;\land\; P(c.\text{lodSphere}, c.\text{lodError}) \le T$$

1. **无重画、无漏画**：任意叶到根路径上**有且仅有唯一一层**满足 `onCut`。即使是完全共面的平面（$e_0 = e_1 = 0, P_0 = P_1 = 0$），叶层因 `parentError` 投影 $0 \not> T$ 不画，父层因 `0 <= T < parent` 被唯一选中，自动折叠平坦网格！
2. **组内一致性（零裂缝）**：同一组 $G$ 的所有子 Cluster 的 `(parentSphere, parentError)` 与所有父 Cluster 的 `(lodSphere, lodError)` 共享**逐位相同的 IEEE-754 浮点数** $(S_G, e_G)$。因此要么整组子 Cluster 全选、要么整组父 Cluster 全选，绝不会一半选子一半选父；而相邻组 $G_1, G_2$ 之间由于边界顶点被锁定，即使分别处于 LOD $L$ 与 LOD $L+1$ 也**严格共享边界边**，零 T-junction 裂缝 [S1][S2]。
3. **关键易错点**：若误用每个 Cluster 各自的紧球 `cullSphere` 做 LOD 投影，同组兄弟 Cluster 算出的距离不同，就会导致组内分裂裂缝。**`cullSphere` 只用于可见性剔除，`lodSphere`/`parentSphere` 只用于切面判定**。

### 2.4 `BakedMesh`、`GeometryPool` 与 `InstancePool` 二进制布局

#### Cluster 排列顺序（叶簇连续前置）
每个 Section 的所有 Cluster 按 LOD 升序存放：
- `[firstCluster, firstCluster + leafClusterCount)`：全部 LOD 0 叶 Cluster；
- `[firstCluster + leafClusterCount, firstCluster + clusterCount)`：LOD 1 .. `maxLod` 简化 Cluster。

优势：形变网格（蒙皮/Morph）只需处理前 `leafClusterCount` 个 Cluster；无 DAG 的程序化/旧版网格天然满足 `leafClusterCount = clusterCount`（每簇 `lodError = 0, parentError = -1.0`），向后完全兼容。

#### `BakedMesh` / `MeshData` 扩展
```ts
// packages/render/src/pools/geometry-pool.ts & baked-mesh.ts
export interface MeshSectionData {
  readonly firstCluster: number;
  readonly clusterCount: number;
  /** Number of LOD 0 leaf clusters stored contiguously at [firstCluster, firstCluster + leafClusterCount). */
  readonly leafClusterCount?: number;
}

// Added to MeshData:
/** Per Cluster, 12 words (48 B): lodSphere(4f), parentSphere(4f), lodError(f), parentError(f), meta(u32), reserved(u32). */
readonly clusterLod?: Uint32Array;
```
按 ADR-0041，扩展布局时递增 `MeshAssetKind.bakedVersion`（`1 -> 2`）与 `gltfImporter.version`（`5 -> 6`），`.icicle/cache/` Import Key 自动失效重建。

#### `GeometryPool` 新增 Stream 10（`clusterLod`）
现有 `GeometryPool` 头部存 10 条流的起始 word（`headerWords = 10`），扩展为 11 条流（`headerWords = 11`），新增 Stream 10 按 `clusters` 计数、每 Cluster **12 words（48 字节）**：

| Word 偏移 | 类型 | 字段名 | 语义 |
|---|---|---|---|
| `0..3` | `vec4f` | `lod_sphere` | 组单调 LOD 包围球 `(cx, cy, cz, r)`（网格局部空间） |
| `4..7` | `vec4f` | `parent_sphere` | 父组单调 LOD 包围球 `(cx, cy, cz, r)` |
| `8` | `f32` | `lod_error` | 本组累积几何误差（米；LOD 0 为 `0.0`） |
| `9` | `f32` | `parent_error` | 父组累积误差（米；**DAG 根节点写 `-1.0`**，严禁写 `Infinity` 防 WGSL UB） |
| `10` | `u32` | `meta` | `bits[0..7]: lod_level (0..255)`；`bit[8]: is_leaf`；`bit[9]: is_root`；`bits[16..31]: group_id` |
| `11` | `u32` | `reserved` | 预留（对齐 16 B；后续可存父节点 BVH 索引或量化标志） |

> **内存开销评估**：一个 100 万三角形的高模约产生 ~8,000 个 LOD 0 Cluster，加上各级简化 Cluster（几何级数 $\sum_{k=0}^\infty 2^{-k} \approx 2\times$），总计 ~16,000 个 Cluster。Stream 10 仅增加 $16000 \times 48\text{ B} \approx 768\text{ KB}$，总 `GeometryPool` 仍远低于 WebGPU 默认 `maxStorageBufferBindingSize`（128 MB）。无 `clusterLod` 的网格在 `GeometryPool.add()` 中自动回填默认单层根元数据（`lod_sphere = cull_sphere, lod_error = 0, parent_error = -1.0, meta = 0x300u`）。

#### `InstancePool` 零膨胀扩展与 `prevWorld`
- `InstanceRecord` 现有 24 words（96 B），word 23 当前为未用填充：直接定义为 **`leaf_cluster_count: u32`**，结构大小保持 96 B 不变。
- **运动物体上一帧矩阵（`prev_worlds: array<mat3x4f>`）**：在 `InstancePool` 内并列维护一份与 slot 1:1 对齐的 `prevWorld` 缓冲（每槽位 48 B），每次 `Extract` 写新矩阵前把旧 `world` 拷入 `prevWorld`（新分配槽位初始化 `prevWorld = world`），用于两阶段 HZB Pass 1 的精确时间重投影。

---

## 3. GPU Cluster DAG 切面选择与两阶段 HZB 遮挡剔除

### 3.1 统一屏幕空间误差投影公式（透视 + 正交）

`icicle-engine` 的 `Projection`（`packages/render/src/extract/camera.ts`）使用右手视空间（相机朝 `-Z`、`+Y` 向上）、Reversed-Z（近 1 远 0）：
- 透视矩阵：$P_{11} = \frac{1}{\tan(\text{fovY}/2)}$，$P_{23} = -1$；
- 正交矩阵：$P_{11} = \frac{1}{\text{halfHeight}}$，$P_{23} = 0$。

对局部空间包围球 $(\mathbf{c}_l, r_l)$ 与误差 $e_l$，经实例世界矩阵 $W$（最大轴缩放 $s_{\max} = \max(\|\text{col}_0\|, \|\text{col}_1\|, \|\text{col}_2\|)$）变换到世界空间：
$$\mathbf{c}_w = W \cdot (\mathbf{c}_l, 1)^T, \quad r_w = r_l \cdot s_{\max}, \quad e_w = e_l \cdot s_{\max}$$
定义 `proj_scale = 0.5 * viewport_height * P[1][1]`，则透视与正交统一为无分支公式 [S1][S2]：
$$d = \begin{cases} \max\big(\|\mathbf{c}_w - \mathbf{p}_{\text{cam}}\| - r_w,\; z_{\text{near}}\big) & \text{perspective} \\ 1.0 & \text{orthographic} \end{cases}, \qquad e_{\text{px}} = \frac{e_w \cdot \text{proj\_scale}}{d}$$

- **旋转不变性**：使用欧氏距离 $\|\mathbf{c}_w - \mathbf{p}_{\text{cam}}\| - r_w$ 而非视空间深度 $-z_v - r_w$，旋转相机时不会因屏幕边缘视角变化引发 LOD 跳变 [S2]。
- **正交一致性验证**：对正交阴影级联，$P_{11} = 1 / r_{\text{cascade}}$，$H_{\text{px}} = \text{shadowMapSize}$，故 $\text{proj\_scale} = \frac{\text{shadowMapSize}}{2 r_{\text{cascade}}} = \frac{1}{\text{cascade.texel}}$，于是 $e_{\text{px}} = e_w / \text{cascade.texel}$，精确等于误差覆盖的阴影纹素数！

```wgsl
fn projected_error_px(sphere_w: vec4f, error_w: f32, cam_pos: vec3f, proj_scale: f32, z_near: f32, is_ortho: bool) -> f32 {
  let dist = max(length(sphere_w.xyz - cam_pos) - sphere_w.w, z_near);
  let denom = select(dist, 1.0, is_ortho);
  return (error_w * proj_scale) / denom;
}

fn cluster_on_cut(lod: ClusterLod, world: mat3x4f, scale: f32, threshold_px: f32) -> bool {
  let is_root = (lod.meta & 0x200u) != 0u || lod.parent_error < 0.0;
  let lod_s = vec4f(vec4f(lod.lod_sphere.xyz, 1.0) * world, lod.lod_sphere.w * scale);
  if (projected_error_px(lod_s, lod.lod_error * scale, ...) > threshold_px) {
    return false;
  }
  if (is_root) { return true; }
  let par_s = vec4f(vec4f(lod.parent_sphere.xyz, 1.0) * world, lod.parent_sphere.w * scale);
  return projected_error_px(par_s, lod.parent_error * scale, ...) > threshold_px;
}
```

### 3.2 平面并行切面判定 vs BVH 层级遍历：WebGPU 选型对比

UE5 Nanite 使用单个 persistent compute kernel 搭配全局原子工作队列在 GPU 内动态展开 BVH [S1]。**WebGPU 明确禁止该模式**：规范不保证未调度的 workgroup 之间存在并发前向进度，自旋等待队列为空或父节点写完在多个驱动（尤其是 Apple Metal / Dawn lavapipe）上会直接死锁 [S9]。

在 WebGPU 合法的两种方案对比如下：

| 维度 | 方案 A：两级平面并行（Instance Cull → `dispatchWorkgroupsIndirect` Cluster Cut） | 方案 B：浅层 8 叉 Cluster BVH 逐层 Ping-Pong `dispatchWorkgroupsIndirect` |
|---|---|---|
| **Dispatch 次数** | 固定 **2 次**（实例剔除 + 簇切面剔除） | $1 + D$ 次（实例 + 最多 5–6 层 BVH ping-pong） |
| **每簇线程开销** | 对视锥内实例的所有 LOD 层簇各起 1 线程（若 10 万可见实例但总簇 ≤ 100 万，耗时 < 0.3 ms） | 远景大建筑在高层 BVH 整棵子树剪枝，总簇 1000 万+ 仍保持 O(可见簇) |
| **数据结构复杂度** | **零 BVH 节点流**，仅需 `clusterLod` | 需烘焙 8 叉 BVH 节点（含保守 `maxParentError` / `minLodError`）+ 双节点队列缓冲 |
| **剪枝正确性陷阱** | 无（每簇独立 O(1) 判定） | 内部节点必须同时存子树 `maxParentError`（防错剪粗层）与合并包围球 |
| **Dawn lavapipe 友好度** | 极佳（无多次 indirect 同步开销） | 中等（每次 ping-pong 产生一次 compute barrier） |

**推荐演进路线**：
- **Phase 1（优先落地）采用方案 A（两级平面并行）**：
  1. `cull_instances`（1 线程/Instance）：测实例包围球视锥（及可选 Pass 1 HZB），通过者按每 64 个 Cluster 为一块，原子追加任务包 `ClusterChunk { instance_slot, first_cluster, count }` 到 `candidate_chunks` 缓冲，并 `atomicAdd(&indirect_dispatch.x, 1u)`。
     - 形变实例（`flags & instance_deformed != 0`）仅发射 `leaf_cluster_count` 对应的块；静态实例发射完整 `cluster_count` 的块。
  2. `cull_clusters_pass1`（`dispatchWorkgroupsIndirect(indirect_dispatch, 0)`，`@workgroup_size(64)`）：每个 workgroup 处理 1 个 `ClusterChunk`，64 个线程并行执行 **DAG 切面 → 视锥 → 法线锥 → Pass 1 HZB**！
- **Phase 2（超大规模场景按需开启）平滑叠加方案 B**：当某个 Mesh 的 `clusterCount > 256` 时，烘焙附加 8 叉 BVH 流；`cull_instances` 把带 BVH 的实例送入最多 6 轮的 ping-pong BVH 遍历产生 `candidate_chunks`，其余中小网格仍直通方案 A。两者下游的 `cull_clusters_pass1`、HZB 与 VisBuffer **完全复用同一套代码**。

### 3.3 法线锥背面剔除（精确兼容非均匀缩放）

依据 `meshoptimizer.h` 一手公式 [S3]，`clusterBounds` 存有 `(center, radius)` 与 `(coneAxis, coneCutoff)`，当簇内全部三角形背向相机时满足：
$$\text{dot}(\mathbf{c} - \mathbf{p}_{\text{cam}},\, \mathbf{n}_{\text{cone}}) \ge \text{coneCutoff} \cdot \|\mathbf{c} - \mathbf{p}_{\text{cam}}\| + r$$
- 退化/不可剔除簇的 `coneCutoff = 1.0`，因 $\text{dot}(\mathbf{v}, \mathbf{n}) \le \|\mathbf{v}\| < \|\mathbf{v}\| + r$，恒不误剔；相机在球内时右侧严格为正，亦不误剔。
- **非均匀缩放与镜像安全处理**：
  - 将世界空间相机位置 $\mathbf{p}_{\text{cam}}$ 通过实例世界矩阵 $W$ 的 3×3 伴随/逆矩阵变到**局部空间** $\mathbf{p}_{\text{cam,local}} = W^{-1} \mathbf{p}_{\text{cam}}$，再直接用局部空间的 `center, radius, coneAxis, coneCutoff` 套上述公式——对任意非均匀缩放均 **100% 精确**（局部空间角度与球半径无形变）！
  - 以下三种情况**直接跳过法线锥剔除**：① 材质 `doubleSided == true`（在 `MaterialHeader` 标志位里记录）；② 实例 `flags & instance_deformed != 0`（法线已形变）；③ $\det(W_{3\times 3}) \le 0$（负缩放镜像翻转绕序）。

### 3.4 Reversed-Z HZB 金字塔与两阶段遮挡剔除

#### HZB 纹理规格与构建（严格符合 WebGPU 核心 limits）
- **格式**：`r32float`（核心 WebGPU 原生支持 `texture_storage_2d<r32float, write>` + `texture_2d<f32>` 配合 `textureLoad`，**不依赖** `float32-filterable` [S9]）。
- **尺寸（保守 PoT 策略）**：对任意视口尺寸 $W \times H$（如 $1280 \times 720$），取
  $$W_{\text{hzb}} = \max(1,\, \text{prevPow2}(W)), \qquad H_{\text{hzb}} = \max(1,\, \text{prevPow2}(H)), \qquad M = \lfloor \log_2(\max(W_{\text{hzb}}, H_{\text{hzb}})) \rfloor + 1$$
  - **Mip 0 构建**：从全分辨率 `depth32float`（`texture_depth_2d`）采样，每个 HZB mip 0 纹素 $(x, y)$ 覆盖源深度图矩形 $[\lfloor x W / W_{\text{hzb}} \rfloor,\; \lceil (x+1) W / W_{\text{hzb}} \rceil) \times [\lfloor y H / H_{\text{hzb}} \rfloor,\; \lceil (y+1) H / H_{\text{hzb}} \rceil)$（必为 $2\times 2$ 或 $3\times 3$ 纹素），对其全部纹素取 **`min()`**。
  - **Mip $k \to k+1$ 构建**：因 mip 0 已是 2 的幂，此后每一级都是**严格 $2\times 2$ 无漏边 `min()` 归约**，直达 $1\times 1$。
  - **Dispatch 合并优化**：利用 `var<workgroup> tile: array<f32, 256>`（1 KB ≪ 16 KB 上限），一个 `16×16` workgroup 单次 dispatch 可同时写出 **4 级 mip**（恰好命中 `maxStorageTexturesPerShaderStage = 4`），1080p/4K 整条金字塔仅需 **3 次 dispatch**（均在同一个 `computePass` 内，各 dispatch 绑独立 `baseMipLevel` view，符合 WebGPU usage scope）。
- **Render Graph 最小改动**（`packages/gpu/src/render-graph.ts`）：
  - `TextureDescriptor` 增加可选 `readonly mipLevelCount?: number`（默认 `1`）；
  - `poolKey`、history `key` 与 `session.createTexture` 透传 `mipLevelCount`。

#### Reversed-Z 遮挡判定与近平面保护
在 `icicle-engine` 的 Reversed-Z（近 `1.0`、远 `0.0`、背景清 `0.0`）下，更远物体深度值**更小**，因此 HZB 的 `min()` 存储的是该区域内**最远**遮挡物的深度。

对世界空间紧包围球 $(\mathbf{c}_w, r_w)$：
1. 变到视空间：$\mathbf{c}_v = (\text{view\_from\_world} \cdot (\mathbf{c}_w, 1))^T$（相机朝 `-Z`，物体在前方时 $c_{v,z} < 0$）。
2. **近平面裁剪保护**：若 $c_{v,z} + r_w \ge -z_{\text{near}}$（球体触及或跨越近平面），**直接判定为可见（不可剔除）**，彻底杜绝近平面投影翻转导致的闪烁或误剔。
3. **精确屏幕 AABB（Mara & McGuire 2013 [S6]）**：直接对视空间球体 $(\mathbf{c}_v, r_w)$ 求透视投影后的紧密 NDC 范围 $[x_{\min}, x_{\max}] \times [y_{\min}, y_{\max}]$（仅 ~15 条 ALU 指令，无需构造 8 角点），映射到 UV $[0, 1]^2$（注意 WebGPU 纹理 Y 向下：$u = 0.5 x + 0.5,\; v = 0.5 - 0.5 y$）并 clamp 到 $[0, 1]$。
4. **球体最近深度 `boxMaxZ`**：在视空间取球体最靠近相机的点 $z_{\text{nearest}} = c_{v,z} + r_w$（$< -z_{\text{near}}$），经投影矩阵得 Reversed-Z 深度：
   $$\text{boxMaxZ} = \frac{P_{22} \cdot z_{\text{nearest}} + P_{32}}{-z_{\text{nearest}}}$$
   （对正交投影直接用 $P_{22} \cdot z_{\text{nearest}} + P_{32}$）。
5. **选 mip 并采样 4 角**：
   ```wgsl
   let size_px = vec2f((max_u - min_u) * f32(hzb_size.x), (max_v - min_v) * f32(hzb_size.y));
   let mip = clamp(u32(ceil(log2(max(max(size_px.x, size_px.y), 1.0)))), 0u, hzb_mips - 1u);
   let mip_size = max(hzb_size >> vec2u(mip), vec2u(1u));
   let p0 = clamp(vec2u(floor(vec2f(min_u, min_v) * vec2f(mip_size))), vec2u(0u), mip_size - 1u);
   let p1 = clamp(vec2u(floor(vec2f(max_u, max_v) * vec2f(mip_size))), vec2u(0u), mip_size - 1u);
   let d00 = textureLoad(hzb, vec2u(p0.x, p0.y), i32(mip)).r;
   let d10 = textureLoad(hzb, vec2u(p1.x, p0.y), i32(mip)).r;
   let d01 = textureLoad(hzb, vec2u(p0.x, p1.y), i32(mip)).r;
   let d11 = textureLoad(hzb, vec2u(p1.x, p1.y), i32(mip)).r;
   let hzb_min = min(min(d00, d10), min(d01, d11));
   let occluded = box_max_z < hzb_min; // Reversed-Z: strictly farther than farthest occluder
   ```

#### 两阶段 HZB 遮挡剔除完整流程（Two-Pass HZB）
```mermaid
flowchart LR
  H0["History HZB (prev frame)"] --> C1["Pass 1 Cull<br/>DAG Cut + Frustum + Cone + Prev HZB"]
  C1 -->|Visible P1| R1["Pass 1 Raster<br/>(VisBuffer / Prepass, clear depth=0)"]
  C1 -->|Occluded List| C2["Pass 2 Cull<br/>(dispatchWorkgroupsIndirect on Cur HZB)"]
  R1 --> B1["Build Mid-Frame HZB"]
  B1 --> C2
  C2 -->|Disoccluded P2| R2["Pass 2 Raster<br/>(load depth & visBuffer)"]
  R2 --> B2["Build Final HZB"]
  B2 --> H1["History HZB (next frame)"]
```

- **首帧 / 相机瞬移 / 视口缩放**：当 `hzbValid == 0`（如第 0 帧或 `View` 尺寸改变导致 `RenderGraph.history` 重建）时，Pass 1 跳过 HZB 判定直接全画，Pass 2 的 `occludedCount == 0` 自动空转，画面零 1 帧闪烁。
- **Pass 1（时间重投影）**：用 `prev_view_from_world` + 实例 `prev_world` 测试上一帧 HZB；通过者追加进 Pass 1 Draw Bucket，**未通过者写入 `occludedClusters` 缓冲**（`(instanceSlot, clusterIndex)` + 原子计数 `occludedCount`）。
- **Pass 2（本帧补画消除漏剔）**：从 Pass 1 深度重建本帧 HZB；以 `dispatchWorkgroupsIndirect` 仅测试 `occludedClusters`（使用**当帧** `view_from_world` + `world`）；新露出的 Cluster 写入 Pass 2 Draw Bucket 并叠加光栅到同一深度与目标纹理（`loadOp: "load"`），随后更新终版 HZB 供下一帧使用。
- **两条 Render Path 共享同一套剔除核心**：
  - `icicle.forwardPlus`：Pass 1 Prepass → Mid HZB → Pass 2 Prepass → Final HZB → `icicle.opaque` 绘制合并后的全部可见 Cluster（或 Pass 1 + Pass 2 列表）；
  - `icicle.visibilityBuffer`：Pass 1 VisRaster → Mid HZB → Pass 2 VisRaster → Final HZB → `icicle.visResolve` 延迟材质解算。

---

## 4. Visibility Buffer Render Path（`icicle.visibilityBuffer`）

### 4.1 硬件光栅 `r32uint` + `depth32float` 选型理由与位布局

| 对比维度 | 硬件光栅 `r32uint` + `depth32float`（推荐） | 软件 Compute 光栅（64-bit `atomicMax`） |
|---|---|---|
| **WebGPU 核心兼容性** | **T0 / T1 / T2 & Dawn lavapipe 100% 通用** | 需要 `atomic-vec2u-min-max`（非核心、Metal 限 Apple8+、lavapipe 缺失 [S10]） |
| **Alpha Mask 材质** | 与现有 `prepass` 完全一致，直接调 `model::coverage` + `discard` | 需在软件光栅循环内手动做纹理梯度与丢弃，极慢 |
| **裁剪与精度** | 硬件近平面裁剪、Top-Left 填充规则、Early-Z 免费获得 | 需手写齐次裁剪与亚像素定点光栅 |
| **大三角形性能** | 极快（硬件 tile 光栅器） | 极慢（必须额外维护大/小三角形分流双路径） |

> 结论：硬件光栅作为通用主路径；未来仅在 `atomic-vec2u-min-max` 成为 WebGPU 普遍特性后，才考虑将亚像素微三角形分流至软件光栅作为可选加速。

#### `r32uint` 位布局（零可选特性依赖）
- **`0u`**：背景像素（pass clear 值 `0u`）。
- **非零像素 `v`**：令 `payload = v - 1u`：
  - **低 7 位**（`payload & 0x7Fu`）：`triangle_index`（`0..127`，恰好覆盖 `maxClusterTriangles = 128`）；
  - **高 25 位**（`payload >> 7u`）：`visible_cluster_index`（上限 **33,554,431** 个可见 Cluster/帧）。
- **无需 `@builtin(primitive_index)`**：因为 `icicle-engine` 的 Cluster 绘制本来就用非索引 vertex pulling（`verticesPerCluster = 384`，每个三角形为 `tri = vertex_index / 3u`），VS 直接输出 `@location(0) @interpolate(flat) vis_id: u32 = ((vis_cluster_idx << 7u) | (vertex_index / 3u)) + 1u`，FS 仅写一条 `return in.vis_id;`！
- **统一可见 Cluster 数组**：Pass 1 与 Pass 2 的 VisRaster 共享同一个 `visibleClusters` 数组（Pass 1 用普通区间，Pass 2 追加其后，或按 Draw Bucket 分段由 `first_visible() + instance_index` 得到全局唯一 `vis_cluster_idx`），于是单个 25 位下标即可在解算阶段直接查回 `(instance_slot, cluster_index)`。

### 4.2 解析重心坐标与精确屏幕空间导数（近平面无奇点版）

Visibility Buffer 解算在 Compute Shader 中进行，没有硬件 `dpdx`/`dpdy`。常规 `CalcFullBary`（先除 `pt_i.w` 得到 `ndc_i` [S5][S7]）在三角形有顶点跨越相机近平面（$p_{i,w} \le 0$）时会产生除零或符号翻转。

采用**齐次投影边函数法**（Blinn / Olano & Greer 1997；UE5 Nanite `ComputeBarycentrics` 同样思路 [S1][S7]），全程**不除以任意顶点的 $w_i$**，在近平面裁剪三角形上同样精确无奇点：

设可见三角形的 3 个裁剪空间顶点 $\mathbf{p}_0, \mathbf{p}_1, \mathbf{p}_2 \in \mathbb{R}^4$，取其齐次投影向量 $\mathbf{h}_i = (p_{i,x},\; p_{i,y},\; p_{i,w})^T$；当前像素中心在 NDC 中为 $\mathbf{q} = (\text{ndc}_x,\; \text{ndc}_y,\; 1)^T$，视口尺寸 $(W, H)$：
1. 计算三条齐次边向量（3×3 伴随余子式）：
   $$\mathbf{e}_0 = \mathbf{h}_1 \times \mathbf{h}_2, \qquad \mathbf{e}_1 = \mathbf{h}_2 \times \mathbf{h}_0, \qquad \mathbf{e}_2 = \mathbf{h}_0 \times \mathbf{h}_1$$
2. 计算未归一化重心坐标与总和：
   $$b_i = \mathbf{e}_i \cdot \mathbf{q} \quad (i=0,1,2), \qquad S = b_0 + b_1 + b_2$$
3. **透视校正重心坐标**与**正背面判定**：
   $$\boldsymbol{\lambda} = \frac{(b_0, b_1, b_2)}{S}, \qquad \text{front\_facing} = (S > 0)$$
   （证明：对屏幕上任意位于相机前方的有效像素，$w_{\text{interp}} = \sum \lambda_i p_{i,w} > 0$，且 $S = \det([\mathbf{h}_0, \mathbf{h}_1, \mathbf{h}_2]) / w_{\text{interp}}$，因此 $S$ 的符号严格等于三角形在 NDC 中的 CCW/CW 绕序！）
4. **精确解析屏幕空间偏导数（商法则 + 链式法则）**：
   因 $\frac{\partial \mathbf{q}}{\partial p_x} = (\frac{2}{W}, 0, 0)$、$\frac{\partial \mathbf{q}}{\partial p_y} = (0, -\frac{2}{H}, 0)$（屏幕 Y 向下、NDC Y 向上），记 $\mathbf{e}_x = (e_{0,x}, e_{1,x}, e_{2,x})$、$\Sigma_x = e_{0,x} + e_{1,x} + e_{2,x}$（$y$ 同理）：
   $$\frac{\partial \boldsymbol{\lambda}}{\partial p_x} = \frac{2}{W} \cdot \frac{\mathbf{e}_x - \boldsymbol{\lambda} \cdot \Sigma_x}{S}, \qquad \frac{\partial \boldsymbol{\lambda}}{\partial p_y} = -\frac{2}{H} \cdot \frac{\mathbf{e}_y - \boldsymbol{\lambda} \cdot \Sigma_y}{S}$$

```wgsl
struct BaryDeriv {
  lambda: vec3f,
  ddx: vec3f,
  ddy: vec3f,
  front_facing: bool,
}

fn calc_bary_deriv(p0: vec4f, p1: vec4f, p2: vec4f, pixel_ndc: vec2f, viewport_size: vec2f) -> BaryDeriv {
  let h0 = vec3f(p0.x, p0.y, p0.w);
  let h1 = vec3f(p1.x, p1.y, p1.w);
  let h2 = vec3f(p2.x, p2.y, p2.w);
  let e0 = cross(h1, h2);
  let e1 = cross(h2, h0);
  let e2 = cross(h0, h1);
  let q = vec3f(pixel_ndc, 1.0);
  let b = vec3f(dot(e0, q), dot(e1, q), dot(e2, q));
  let s = b.x + b.y + b.z;
  let inv_s = select(1.0 / s, 0.0, abs(s) < 1e-20);
  let lambda = b * inv_s;
  let ex = vec3f(e0.x, e1.x, e2.x);
  let ey = vec3f(e0.y, e1.y, e2.y);
  let ddx = (ex - lambda * (ex.x + ex.y + ex.z)) * (inv_s * (2.0 / viewport_size.x));
  let ddy = (ey - lambda * (ey.x + ey.y + ey.z)) * (inv_s * (-2.0 / viewport_size.y));
  return BaryDeriv(lambda, ddx, ddy, s > 0.0);
}
```
对任意顶点属性 $a_0, a_1, a_2$（如 `uv0`、`uv1`）：
- 插值值：`a = a0 * lambda.x + a1 * lambda.y + a2 * lambda.z`
- 梯度：`a_ddx = a0 * ddx.x + a1 * ddx.y + a2 * ddx.z`，`a_ddy = a0 * ddy.x + a1 * ddy.y + a2 * ddy.z`

然后组装标准 `SurfaceInput`（含 `uv0_ddx`/`uv0_ddy`、`uv1_ddx`/`uv1_ddy`、`front_facing`、背面翻转法线），直接传入现有的 `model::surface`、`model::direct`、`model::indirect`、`model::resolve` 与 `icicle_texture::sample`——**PBR、Toon（MToon）、Unlit 及一切第三方 `ShadingModel` 零修改复用**！

### 4.3 按 Shading Model 分 Bin 解算：Compute Tile 分类 vs 全屏 Depth-Equal

| 对比维度 | 方案 1：8×8 Compute Tile 分类 + 按 Shading Model `dispatchWorkgroupsIndirect`（推荐） | 方案 2：Bevy 式 `materialDepth` 全屏三角 `depthCompare: "equal"` [S4] |
|---|---|---|
| **2×2 Quad Helper Lane 浪费** | **完全消除**（微三角形高密度场景核心收益） | 仍存在（片元阶段 2×2 quad 强制同步，微小三角形边界可达 75% 浪费） |
| **空模型开销** | 屏幕无某 Shading Model 像素时 `workgroupsX == 0`，GPU 直接跳过 | 仍需全屏光栅 Early-Z 扫过所有像素 |
| **额外显存** | 仅轻量 Tile 列表缓冲（1080p 约 32,400 tiles × 4 B ≈ 130 KB/bin） | 需额外全屏 `depth32float` `materialDepth`（1080p ≈ 8 MB） |
| **WebGPU 核心限制核查** | `dispatchWorkgroupsIndirect` 属核心；3 张写入 storage 纹理（`sceneColor`/`sceneNormal`/`sceneId`）≤ 4；`TexturePages` 已含 `computeStage`；`textureSampleCompareLevel` 在 compute 合法 | 同样合法 |

**Compute Tile 分类与解算两步流**：
1. **`classify_tiles`（1 workgroup = 8×8 像素，覆盖整个视口）**：
   - 64 个线程读取 `vis_buffer`：
     - 若 `vis == 0u`（背景像素）：直接写出 `sceneColor = view.clearColor`、`sceneNormal = vec4f(0)`、`sceneId = 0u`（顺带省掉一次额外清屏 Pass！）。
     - 若 `vis != 0u`：查 `visibleClusters[vis_cluster_idx]` 得 `instance_slot`，查 `instances[instance_slot].material`，查 `MaterialTable` 头部新增的 `shading_bin`（按 `(modelId, switches)` 编号，典型场景仅 2–8 个，**与材质数量无关，零 pipeline 爆炸**），在 `var<workgroup> tile_mask: array<atomic<u32>, 2>`（支持最多 64 个 Shading Model 变体）中置位 `1u << bin`。
   - `workgroupBarrier()` 后，由线程 `0..binCount-1` 检查 `tile_mask`：凡本 Tile 命中的 `bin`，原子追加打包坐标 `(tile_x | (tile_y << 16u))` 到 `tile_lists[bin]` 并递增 `resolve_dispatch[bin].x`。
2. **`resolve_model`（每个活跃 Shading Model 变体 1 条 `GPUComputePipeline`，统一 BindGroup 布局）**：
   - 循环全部 `bin`，对每个 `bin` 编码一次 `pass.dispatchWorkgroupsIndirect(resolve_dispatch, bin * 12)`。
   - 每个 workgroup（8×8）读入 `tile_lists[bin][workgroup_id.x]`，每个线程核对当前像素的 `shading_bin == bin`（不匹配即早退）；匹配则拉取 3 个顶点 → `calc_bary_deriv` → 构造 `SurfaceInput` → 执行与 `forward-plus.ts` 完全相同的 `shade()`（含 `set_hemisphere`、`sun_shadow`、`view.counts.z` View Mode 分支）→ 写出 `sceneColor`、`sceneNormal`（视空间法线）、`sceneId`（`instance_slot + 1u`）。
   - **免费解析线框**：当 `view.counts.z` 为 `wireframe` 或 `litWireframe` 时，在 `resolve_model` 内直接用 `min(bary.lambda / (abs(bary.ddx) + abs(bary.ddy)))` 算出精确 1.5 px 线框叠加，**省去单独的 `icicle.wireframe` 几何重画 Pass**！

### 4.4 Published Resource 统一与既有 Feature 无缝衔接

`icicle.visibilityBuffer` 发布的 Published Resource 与 `icicle.forwardPlus` 保持**完全超集一致**：

| Published Resource | 格式 | 生产 Feature（Forward+） | 生产 Feature（Visibility Buffer） | 下游消费者 |
|---|---|---|---|---|
| `icicle.view`, `icicle.geometryPool`, `icicle.instancePool`, `icicle.materials`, `icicle.texturePages`, `icicle.drawBuckets`, `icicle.visibleClusters` | buffers | `icicle.cull` | `icicle.visCull` | 所有几何 Pass、Outline、Shadow |
| `icicle.shadowMap`, `icicle.shadowCascades` | `depth32float` / buf | `icicle.shadow` | `icicle.shadow`（**直接复用**） | Opaque / VisResolve / Outline |
| `icicle.sceneDepth` | `depth32float` | `icicle.prepass` | `icicle.visRaster` | Outline、View Mode、Pick、Grid、Particles |
| `icicle.sceneNormal` | `rgba16float` | `icicle.prepass` | `icicle.visResolve` | View Mode (`normals`)、Screen-space Line |
| `icicle.sceneId` | `r32uint` | `icicle.prepass` | `icicle.visResolve` | Outline、View Mode (`instances`)、Highlight、Pick |
| `icicle.sceneColor` | `rgba16float` | `icicle.opaque` | `icicle.visResolve` | Outline、Tonemap |
| `icicle.visBuffer` *(新增)* | `r32uint` | — | `icicle.visRaster` | VisResolve、View Mode (`clusters`/`lod`/`triangles`) |
| `icicle.hzb` *(新增, history)* | `r32float` (mipped) | `icicle.hzb` | `icicle.hzb` | Pass 1 / Pass 2 Cull、未来 SSR |

- **Hull Outline（`icicle.outline`，ADR-0021）**：排在 `icicle.visResolve` 之后、`icicle.tonemap` 之前。由于外扩顶点仅属于描边外壳，保留 `icicle.outline` 为标准硬件光栅 Pass（复用 `icicle.drawBuckets` 的 outline 桶、`icicle.sceneDepth`、`icicle.sceneColor`、`icicle.sceneId`），**零改动兼容**，也无需在 VisBuffer 解算中复现顶点外扩。
- **下游全兼容**：`icicle.tonemap`、`icicle.view_mode`、`icicle.grid`、`icicle.highlight`、`icicle.debug_draw`、`render.pick` 均无需感知当前跑的是哪条 3D Render Path。

### 4.5 Debug View Modes 与 GPU 剔除统计（Inspection Protocol）

- **新增 View Mode**（遵循 ADR-0038，追加至 `packages/render/src/protocol.ts` 的 `viewModes`）：
  1. `clusters`：由 `visBuffer` 取出 `clusterIndex` 经黄金比例哈希着色，直观检验 Cluster 切分与空间局部性。
  2. `lod`：读取 `clusterLod.meta & 0xFFu` 的 `lod_level` 映射到阶梯色带（LOD 0 绿 → LOD 1 青 → LOD 2 黄 → LOD 3 橙 → LOD 4+ 红/品红），直观验证无缝 LOD 切面过渡。
  3. `triangles`：直接对 `visBuffer` 的 `r32uint` 值哈希着色，检视微三角形屏幕像素密度。
  - 在 `icicle.visibilityBuffer` 下，三种模式均由 `icicle.view_mode` 在 `tonemap` 之后读取 `icicle.visBuffer` + `icicle.visibleClusters` + `icicle.geometryPool` 一次全屏 Pass 完成（不增加新几何 Pass）；在 `icicle.forwardPlus` 下，`clusters` 和 `lod` 可选在 `opaque` 的 `View.counts.z` 均匀分支中输出，`triangles` 按 ADR-0038 规则自然回退为 `lit`。
- **GPU 剔除统计（不阻塞渲染、不进 World Hash）**：
  - `cull` Compute Shader 维护一个 64 B 的 `ClusterStats` storage buffer（全原子计数）：`candidateClusters`、`visiblePass1`、`visiblePass2`、`culledFrustum`、`culledCone`、`culledHzb`、`lodDistribution[8]`。
  - 采用类似 `FrameStats` / `GpuProfiles` 的**按需异步回读**（仅在调用 Inspection Method `render.cluster_stats` 或开启诊断开关时将 64 B 拷至 `MAP_READ` 环缓冲），绝不在常规渲染帧触发 GPU-CPU 同步停顿。

---

## 5. 形变网格（Deformer）与阴影级联协同

### 5.1 蒙皮 / Morph Target（`icicle.deform`）

`packages/render/src/deform/deformer.ts` 已在所有 View 剔除之前（`scope: "frame"`）将蒙皮与 Morph Target 结果写入该实例在 `GeometryPool` 的 **Exclusive Region**，并由 `icicle.deform.bounds` 将形变后的动态包围球回写至 `InstancePool[slot].bounds`：
- **为什么形变网格跳过静态 Cluster DAG**：简化层的三角形索引指向静止网格的静态拓扑；虽然也可以对高 LOD 顶点做蒙皮，但角色/面部（尤其 VRM 表情 Morph）在近景需要精确拓扑且变形后静态误差/法线锥全部失效。
- **零成本协同策略**：
  1. `cull_instances` 检测到 `inst.flags & instance_deformed != 0u` 时，只为该实例发射 `[inst.first_cluster, inst.first_cluster + inst.leaf_cluster_count)`（全部 LOD 0 叶 Cluster）。
  2. `cull_clusters` 中对 `instance_deformed` 跳过 DAG 切面测试与法线锥背面剔除，但**仍执行实例级视锥剔除与实例级 HZB 遮挡剔除**（使用 `icicle.deform.bounds` 刚算出的精准动态包围球）。
  3. 在 `icicle.visibilityBuffer` 中，形变网格直接走完全相同的 `visRaster` + `visResolve` 路径：顶点拉取读的是 `inst.deform_vertex_base`（已是当帧形变后位置与法线），因此角色与静态 Nanite 场景在同一个 Visibility Buffer 中自动混合遮挡、着色与 Hull Outline！

### 5.2 阴影级联（`icicle.shadow`）

- 阴影 Pass 的正交矩阵来自 `fitCascade`（`view-math.ts`），其 `cascade.texel` 已知。
- 在 `cull_clusters` 为 `shadow_pass` 选切面时，将 `is_ortho = true`、`proj_scale = 1.0 / cascade.texel`，并将阈值设为 **`shadowLodErrorThreshold = 2.0..4.0` 阴影纹素**（远高于主视口的 `1.0` 像素）：
  - 阴影贴图本身经 PCF 过滤，2–4 纹素的几何简化在视觉上不可察觉，却可使高模阴影投射三角形数降低 **4×–16×**！
  - 阴影 Pass 仅需视锥 + DAG 切面（无需 HZB；单向光正交投影下 `dot(lightDir, coneAxis) >= coneCutoff` 还可免费做正交背面剔除，注意保留双面材质与形变实例不剔）。

---

## 6. 具体模块、文件架构与落地路线

严格遵守 ADR-0008 与 `test/package-graph.test.ts` 的包依赖有向无环图（`gpu -> types`；`render -> core, gpu`；`importers -> core, render`），**不新增任何内部包、不引入任何新第三方依赖**：

```text
packages/gpu/src/
  render-graph.ts                     # [改] TextureDescriptor 增加可选 mipLevelCount，透传至池化键与 history

packages/importers/src/
  cluster-dag.ts                      # [新] 纯 TS 确定性分区 + MeshoptSimplifier 锁边界简化 + 单调球/误差 DAG 构建
  cluster-dag.test.ts                 # [新] 单元测试：确定性逐字节一致、无裂缝边界锁定、单调误差/球嵌套、停滞终止
  bake-mesh.ts                        # [改] 接入 cluster-dag.ts，输出 leafClusterCount 与 clusterLod（低模自动短路）
  gltf-importer.ts                    # [改] 升 version 5 -> 6

packages/render/src/
  pools/
    baked-mesh.ts                     # [改] MeshData/BakedMesh 增加可选 leafClusterCount 与 clusterLod
    geometry-pool.ts                  # [改] 新增 Stream 10 (clusterLod, 12 words/Cluster) 及 icicle_geometry::cluster_lod
    instance-pool.ts                  # [改] word 23 = leaf_cluster_count；并列维护 prevWorlds 缓冲
  cull/                               # [新] Forward+ 与 Visibility Buffer 共享的 GPU 剔除与 HZB 模块
    hzb.ts                            # [新] Reversed-Z r32float PoT HZB 4-mip 归约构建 + RenderFeature icicle.hzb
    cluster-cull.ts                   # [新] Instance Cull + Flat Parallel DAG Cut + Cone + Two-Pass HZB Compute
    cluster-cull.gpu.test.ts          # [新] Dawn lavapipe GPU 测试：切面唯一性、法线锥、HZB 遮挡与 Pass 2 补画
  visibility-buffer/                  # [新] icicle.visibilityBuffer Render Path
    visibility-buffer.ts              # [新] createVisibilityBuffer()：visRaster、visClassify、visResolve + 共享 shadow/outline
    barycentrics.wesl.ts              # [新] 齐次无奇点解析重心与 ddx/ddy WESL 模块（单测对比硬件 dpdx/dpdy）
    visibility-buffer.gpu.test.ts     # [新] Dawn lavapipe 黄金图像：对比 forwardPlus 像素一致性（PBR/Toon/Unlit/AlphaMask/Skinned/Outline）
  forward-plus/
    forward-plus.ts                   # [改] 接入共享 cull/cluster-cull.ts 与 Two-Pass HZB（支持关闭 HZB/LOD 开关便于回归对比）
  materials/
    material-table.ts                 # [改] MaterialHeader 暴露 shading_bin（按 model+switches 编号）与 double_sided 标志位
  extract/
    asset-kinds.ts                    # [改] MeshAssetKind 升 bakedVersion
    view-mode-feature.ts              # [改] 支持 clusters / lod / triangles 调试视图
    visibility-buffer-plugin.ts       # [新] 注册 icicle.visibilityBuffer RenderPath 与相关 RenderFeature
  protocol.ts                         # [改] viewModes 追加 clusters / lod / triangles；可选 render.cluster_stats
```

### 建议分期实施（TDD 闭环）
1. **Milestone 1 — Cluster DAG 烘焙与池扩展**（纯 CPU 单测 + `geometry-pool` GPU 测试）：落地 `cluster-dag.ts`、Stream 10 与 `leafClusterCount`；验证所有既有单测与黄金图像在默认 `lodErrorThreshold = 0`（或全叶模式）下零退化。
2. **Milestone 2 — 共享 GPU Cluster DAG 切面 + 法线锥 + 两阶段 HZB**（Dawn lavapipe GPU 测试）：先接入 `icicle.forwardPlus`，验证切面无缝（高模旋转无裂缝/无孔洞）、遮挡剔除正确与 Pass 2 相机突变零漏画、阴影级联降面生效。
3. **Milestone 3 — `icicle.visibilityBuffer` Render Path + 调试视图**（Dawn lavapipe + Chromium 黄金图像）：落地 `visRaster`、`classify_tiles`、`visResolve`（齐次解析梯度）及 `clusters`/`lod`/`triangles` View Mode；在同一场景下将 `icicle.visibilityBuffer` 与 `icicle.forwardPlus` 的 PBR / Toon / Unlit / AlphaMask / Skinned / Hull Outline 渲染结果做逐像素容差比对，确保视觉等价。
4. **Milestone 4（按需）— 超大场景 8 叉 BVH 逐层遍历**：仅当实测 `cull_clusters` 在百万级候选簇成为瓶颈时，在 `cull_instances` 与 `cull_clusters` 之间插入最多 6 层 ping-pong BVH 遍历。

---

## 参考来源

- **[S1]** Brian Karis, Rune Stubbe, Graham Wihlidal (Epic Games). *A Deep Dive into Nanite Virtualized Geometry*. SIGGRAPH 2021 Advances in Real-Time Rendering Course. https://advances.realtimerendering.com/s2021/Karis_Nanite_SIGGRAPH_Advances_2021_final.pdf
- **[S2]** Arseny Kapoulkine (`zeux`). *meshoptimizer — `demo/clusterlod.h` & Continuous LOD Hierarchy*. GitHub `zeux/meshoptimizer`. https://github.com/zeux/meshoptimizer/blob/master/demo/clusterlod.h
- **[S3]** `meshoptimizer` v1.3.0（本仓库实装包 `packages/importers/node_modules/meshoptimizer/`）：`meshopt_clusterizer.d.ts`、`meshopt_simplifier.d.ts`、`meshopt_clusterizer.test.js`、`meshopt_simplifier.test.js`、`README.md` 及上游 `meshoptimizer.h` 法线锥剔除公式。
- **[S4]** Bevy Engine. *`bevy_pbr::meshlet` — Virtual Geometry, Two-Pass HZB & Visibility Buffer Material Shading*. https://github.com/bevyengine/bevy/tree/main/crates/bevy_pbr/src/meshlet
- **[S5]** Christopher A. Burns, Warren A. Hunt. *The Visibility Buffer: A Cache-Friendly Approach to Deferred Shading*. Journal of Computer Graphics Techniques (JCGT), Vol. 2, No. 2, 2013. https://jcgt.org/published/0002/02/04/
- **[S6]** Michael Mara, Morgan McGuire. *2D Polyhedral Bounds of a Clipped, Perspective-Projected 3D Sphere*. Journal of Computer Graphics Techniques (JCGT), Vol. 2, No. 2, 2013. https://jcgt.org/published/0002/02/05/
- **[S7]** Christoph Schied, Carsten Dachsbacher. *Deferred Attribute Interpolation for Memory-Efficient Deferred Shading*. High-Performance Graphics (HPG) 2015；以及 John Hable *Visibility Buffer Rendering with Material Graphs*（`CalcFullBary` 与齐次边函数推导）。http://filmicworlds.com/blog/visibility-buffer-rendering-with-material-graphs/
- **[S8]** Marc Olano, Trey Greer. *Triangle Scan Conversion using 2D Homogeneous Coordinates*. Graphics Hardware 1997（无除 $w$ 齐次重心插值与绕序公式）。
- **[S9]** W3C GPU for the Web Working Group. *WebGPU Specification & WGSL Specification*（核心默认 limits、storage texture formats、compute usage scopes、`textureSampleCompareLevel`、浮点无穷大语义）。https://www.w3.org/TR/webgpu/ & https://www.w3.org/TR/WGSL/
- **[S10]** 本仓库先前调研 `origin/research/render-graph-gpu-driven:docs/research/render-graph-gpu-driven.md`（WebGPU `atomic-vec2u-min-max`、MDI、bindless 与 Dawn/浏览器支持核查）。
