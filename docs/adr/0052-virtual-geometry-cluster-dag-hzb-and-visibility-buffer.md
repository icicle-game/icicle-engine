# 虚拟几何体：纯 TS 确定性 Cluster DAG、共享两阶段 Reversed-Z HZB 剔除与硬件光栅 Visibility Buffer

虚拟几何体由离线/导入期多级 Cluster DAG 烘焙、跨 Render Path 共享的 GPU 切面与两阶段 HZB 剔除，以及 `icicle.visibilityBuffer` Render Path 三段构成，全部运行在 WebGPU Core（T0/T1/T2 与 Dawn lavapipe）且不新增内部包或第三方依赖。

导入期在 `packages/importers` 中按 Section 自底向上构建 Cluster DAG：复用 `meshoptimizer` 的 `generatePositionRemap` 跨越 UV/法线/Section 缝锁定共享空间顶点，以确定性纯 TS 邻接+Morton 空间分组（目标 4 Cluster/组）替代未导出至 WASM 的 C++ 分区器，经 `simplifyWithAttributes`（`Sparse` + `ErrorAbsolute` + `LockBorder`）减面并用 `computeSphereBounds` 合并单调嵌套包围球与累加误差 `groupError = maxChildError + simplifyError`，含停滞熔断保护保证 $O(\log N)$ 终止。每个 Section 的 LOD 0 叶 Cluster 连续排在最前，`GeometryPool` 新增 Stream 10（`clusterLod`，12 words/Cluster）显式分离紧剔除球与组内逐位一致的单调 LOD 球，并用 `parentError < 0.0` 哨兵替代 `+Infinity` 规避 WGSL 浮点无穷大未定义行为。`InstanceRecord` 扩展为 28 words（112 字节，16 字节对齐）以同时承载 `leafClusterCount` 与 `sdfId`，`InstancePool` 并列维护 `prevWorlds` 缓冲供运动实例时间重投影。

GPU 剔除管线（`packages/render/src/cull/`）由 `icicle.forwardPlus` 与 `icicle.visibilityBuffer` 共享：先由实例粗剔除按块发射任务，再经 `dispatchWorkgroupsIndirect` 平面并行执行无分支透视/正交统一误差切面（`parentError > T && lodError <= T`）、局部空间非均匀缩放精确法线锥背面剔除与两阶段 Reversed-Z HZB 遮挡剔除（`r32float` 2 的幂金字塔 `min()` 归约；Pass 1 用上帧 HZB 与 `prevWorlds` 重投影，Pass 2 用中帧 HZB 补画新露出簇）。形变实例（`instance_deformed`）跳过 DAG 切面与法线锥，直接走连续 LOD 0 叶区间与动态包围球；正交阴影级联复用同一切面公式配合更粗纹素阈值降面。

`icicle.visibilityBuffer` 采用硬件光栅写入 `r32uint`（`0` 为背景，非零为 `((visibleClusterIndex << 7) | triangleIndex) + 1`）与 Reversed-Z `depth32float`，随后经 8×8 Compute Tile 分类按 Shading Model 变体执行 `dispatchWorkgroupsIndirect` 解算，使用无除 $w_i$ 的齐次边函数法计算透视校正重心坐标、`front_facing` 与解析 `ddx`/`ddy`，零修改复用全部 `ShadingModel` 与 `TexturePages`，并发布与 `icicle.forwardPlus` 完全一致的 `icicle.sceneDepth`、`icicle.sceneNormal`、`icicle.sceneId`、`icicle.sceneColor`，使 `icicle.outline`、`icicle.tonemap`、`icicle.view_mode`、`icicle.highlight`、`icicle.grid`、`icicle.debug_draw` 与 `render.pick` 无缝衔接。

## Considered Options

- **GPU persistent-thread 全局工作窃取队列遍历 BVH**：拒绝。WebGPU 规范不保证未调度 workgroup 间的前向进度，自旋队列在多平台与 Dawn lavapipe 上可能死锁；两级 `dispatchWorkgroupsIndirect` 平面并行在所有 WebGPU 实现上严格合法且零 BVH 流开销。
- **软件 Compute 光栅（64-bit `atomicMax`）写 Visibility Buffer**：拒绝。核心 WebGPU 与 Dawn lavapipe 无 64 位原子操作，且 `icicle_alpha_mask` 与大三角形在软件光栅下代价高；硬件光栅原生提供裁剪、Early-Z 与 Alpha Mask 兼容。
- **全屏 `depthCompare: "equal"` 按材质深度解算 Visibility Buffer**：拒绝。片元着色器 2×2 quad 在微三角形场景仍会浪费高达 75% helper lane，且需额外全屏 `depth32float` 缓冲；8×8 Tile Compute 分类既消除 quad 浪费又能跳过未命中的 Shading Model。
- **在 `InstanceRecord` 中复用同一填充字承载 `leafClusterCount` 与 `sdfId`**：拒绝。虚拟几何体与实时 GI 同时需要两个独立字段，将记录扩至 28 words（112 字节）保持 16 字节对齐且彻底避免字段复用冲突。

## Consequences

- `MeshAssetKind.bakedVersion` 与 `gltfImporter.version` 递增，既有 `.icicle/cache/` 资产缓存自动失效重建；程序化或未烘焙 DAG 的网格在 `GeometryPool.add()` 中自动回填单层根元数据，零改动兼容。
- `RenderGraph` 的 `TextureDescriptor` 增补可选 `mipLevelCount` 以支持多级 HZB 纹理池化与 `history` 双缓冲。
- `ViewMode` 增补 `clusters`、`lod`、`triangles` 三种调试视图，与现有渲染侧调试模式契约一致。
