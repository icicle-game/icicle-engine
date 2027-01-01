# 虚拟几何体：纯 TS 确定性 Cluster DAG、共享两阶段 Reversed-Z HZB 剔除与硬件光栅 Visibility Buffer

> **Note:** 这条 Render Path 叫 Deferred（`icicle.deferred`），见 [ADR-0103](0103-the-project-says-how-it-is-drawn.md)；Visibility Buffer 只指它用的那张缓冲。

> **Note:** 实现已改为 C#（[ADR-0076](0076-dotnet11-dual-target-migration.md)）；已没有 `InstanceRecord` 这个类型：一个 Instance 的记录现为 32 words，只由 `InstancePool.Place` 写入（[ADR-0075](0075-volumes-lightmap-gi-and-tsr.md)）。

虚拟几何体由离线/导入期多级 Cluster DAG 烘焙、跨 Render Path 共享的 GPU 切面与两阶段 HZB 剔除，以及 `icicle.deferred` Render Path 三段构成，全部运行在 WebGPU Core（T0/T1/T2 与 Dawn lavapipe）且不新增内部包或第三方依赖。

导入期在 `packages/importers` 中按 Section 自底向上构建 Cluster DAG：复用 `meshoptimizer` 的 `generatePositionRemap` 跨越 UV/法线/Section 缝锁定共享空间顶点，以确定性纯 TS 邻接+Morton 空间分组（目标 4 Cluster/组）替代未导出至 WASM 的 C++ 分区器，每组先按首次使用次序压实顶点（meshoptimizer 的 JS 接口会拷贝收到的全部顶点），再经 `simplifyWithAttributes`（`ErrorAbsolute` + `LockBorder`）减面并用 `computeSphereBounds` 合并单调嵌套包围球与累加误差 `groupError = maxChildError + simplifyError`，含停滞熔断保护保证 $O(\log N)$ 终止。非流式与形变网格中每个 Section 的 LOD 0 叶 Cluster 连续排在最前；超过根页上限的静态网格进一步按简化组原子化、严格粗到细（`lodLevel` 降序 + `parentSphere` Morton 序）切分为无环 **Geometry Page**（满足每条依赖 $q \in \text{deps}[p]$ 严格有 $q < p$），Section 内 Cluster 按页序连续排列，Page 0 汇总全部根 Cluster 并随主 `BakedMesh` 内联常驻，Page 1..N 压实顶点后经 `encodeMeshPage` 作为独立 chunk 经 `ImportContext.emitChunk` 落盘至 `ImportCache`（`.chunks/*.bin`）与 `icicle bake`（`AssetManifest.chunks`），通过 `AssetStore.readChunk` 按需读取且不进入 `subAssets`、不发射 `AssetEvent`、不影响 World Hash。`GeometryPool` 维护 Stream 10（`clusterLod`，12 words/Cluster，word 11 打包 `(localPageId, childPageId)`，用 `parentError < 0.0` 哨兵规避 WGSL 浮点无穷大未定义行为）与 Stream 11（`pages`，4 words/Page：`vertex_base`、`static_vertex_base`、`flags`、`reserved`）；`InstanceRecord` 28 words（112 字节，16 字节对齐）承载 `leafClusterCount`、`sdfId` 与 `pageBase`（word 25，非流式/形变为 `0xffffffffu`），`InstancePool` 并列维护 `prevWorlds` 缓冲供运动实例时间重投影。

GPU 剔除管线（`packages/render/src/cull/`）由 `icicle.forwardPlus` 与 `icicle.deferred` 共享：先由实例粗剔除按块发射任务，再经 `dispatchWorkgroupsIndirect` 平面并行执行无分支透视/正交统一误差切面（`parentError > T && lodError <= T`）、局部空间非均匀缩放精确法线锥背面剔除与两阶段 Reversed-Z HZB 遮挡剔除（`r32float` 2 的幂金字塔 `min()` 归约；Pass 1 用上帧 HZB 与 `prevWorlds` 重投影，Pass 2 用中帧 HZB 补画新露出簇）。对流式实例，Pass 1 与阴影切面均检查 Stream 11 页驻留：子页未驻留时自动在已驻留父簇截断实现零孔洞/零裂缝回退；相机视锥内通过复用于 `cullWork` 尾部的反馈区（保持 Pass 1 存储缓冲数 $\le 8$ 以严格满足 WebGPU Core 上限）以 `atomicOr` 写回页 `USED` 位并以 `atomicMax` 写回缺失子页误差优先级。`GeometryStreamer` 通过非阻塞环形 staging 拷贝回读反馈，自顶向下按依赖并发加载 chunk，在 `Extract` 阶段每帧限额挂载并在超出 `Residency Budget` 时自底向上按 LRU 逐出未用非根叶页（经 `onSubmittedWorkDone` 延迟释放防止在途 GPU 命令 UAF）；设备丢失后仅重建根页并由后续帧自动续流，`render.residency` 汇报 `streaming` 统计。形变实例（`instance_deformed`）跳过 DAG 切面、分页与法线锥，直接走连续 LOD 0 叶区间与动态包围球。

`icicle.deferred` 采用硬件光栅写入 `r32uint`（`0` 为背景，非零为 `((visibleClusterIndex << 7) | triangleIndex) + 1`）与 Reversed-Z `depth32float`，随后经 8×8 Compute Tile 分类按 Shading Model 变体执行 `dispatchWorkgroupsIndirect` 解算，使用无除 $w_i$ 的齐次边函数法计算透视校正重心坐标、`front_facing` 与解析 `ddx`/`ddy`，零修改复用全部 `ShadingModel` 与 `TexturePages`，并发布与 `icicle.forwardPlus` 完全一致的 `icicle.sceneDepth`、`icicle.sceneNormal`、`icicle.sceneId`、`icicle.sceneColor`，使 `icicle.outline`、`icicle.tonemap`、`icicle.view_mode`、`icicle.highlight`、`icicle.grid`、`icicle.debug_draw` 与 `render.pick` 无缝衔接。

## Considered Options

- **GPU persistent-thread 全局工作窃取队列遍历 BVH**：拒绝。WebGPU 规范不保证未调度 workgroup 间的前向进度，自旋队列在多平台与 Dawn lavapipe 上可能死锁；两级 `dispatchWorkgroupsIndirect` 平面并行在所有 WebGPU 实现上严格合法且零 BVH 流开销。
- **软件 Compute 光栅（64-bit `atomicMax`）写 Visibility Buffer**：拒绝。核心 WebGPU 与 Dawn lavapipe 无 64 位原子操作，且 `icicle_alpha_mask` 与大三角形在软件光栅下代价高；硬件光栅原生提供裁剪、Early-Z 与 Alpha Mask 兼容。
- **全屏 `depthCompare: "equal"` 按材质深度解算 Visibility Buffer**：拒绝。片元着色器 2×2 quad 在微三角形场景仍会浪费高达 75% helper lane，且需额外全屏 `depth32float` 缓冲；8×8 Tile Compute 分类既消除 quad 浪费又能跳过未命中的 Shading Model。
- **在 `InstanceRecord` 中复用同一填充字承载 `leafClusterCount` 与 `sdfId`**：拒绝。虚拟几何体与实时 GI 同时需要两个独立字段，将记录扩至 28 words（112 字节）保持 16 字节对齐且彻底避免字段复用冲突。

## Consequences

- `MeshAssetKind.bakedVersion` 与 `gltfImporter.version` 递增，既有 `.icicle/cache/` 资产缓存自动失效重建；程序化或未烘焙 DAG 的网格在 `GeometryPool.add()` 中自动回填单层根元数据，零改动兼容。
- `RenderGraph` 的 `TextureDescriptor` 增补可选 `mipLevelCount` 以支持多级 HZB 纹理池化与 `history` 双缓冲。
- `ViewMode` 增补 `clusters`、`lod`、`triangles` 三种调试视图，与现有渲染侧调试模式契约一致。
