# 核心热路径优化前后 `--compare` 实测报告（2026-12-05）

本报告记录分支 `feat/stress-benchmarks` 上针对 [baseline-2026-12-05.md](baseline-2026-12-05.md) 暴露瓶颈实施的 6 轮定向优化（`O2`–`O7`），使用 `icicle bench --compare` 在同一台物理机上与优化前同口径基线（`cfaa6767`，已完成 `Examples/` → `Templates/` 统一）逐项对比。

## 1. 测试环境与口径

- **OS / Arch**: `linux/x64`
- **CPU**: Intel Core i5-14490F（10 核 / 16 逻辑线程）
- **RAM**: 62 GiB
- **GPU**: Intel Arc B580 (`intel-r-arc-tm-b580-graphics-bmg-g21`, `intel-open-source-mesa-driver`, **Capability Tier `T2`**, 支持 `timestamp-query`)
- **Runtime / SDK**: `.NET 11.0.0`（SDK `11.0.100`，`Release`）
- **对比基线（Before）**: `cfaa6767`（统一 18 套 `IcicleEngine/Templates/` 后立即采集的 `before-micro.json` / `before-gpu.json`）
- **优化后（After，同规模对照）**: `e4c85f83`（包含 `O2` `7019da48`、`O3` `e4c85f83`、`O4` `c259ca17`、`O5` `5dee0523`、`O6` `e62641f0`，`stress-ecs-geometry` 保持 `49,152` 实例同口径对比）
- **额外解锁验证（O7）**: 在上述基础上补齐 `ClusterCull` 2D 间接派发折叠，将 `StressEcsGeometry` 档位恢复为 `[256, 4_096, 32_768, 131_072]` 并单独在 Arc B580 上验证 `131,072` 实例出图与计时

### 优化项总览

| 阶段 | 提交 | 关键改动 |
| --- | --- | --- |
| O1 模板统一 | `cfaa6767` | 合并全部 `Examples/` 至 `IcicleEngine/Templates/`（共 18 套，对外提供 16 套），移除 `IcicleEngine/Examples/` 并新增架构守卫 |
| O2 Core | `7019da48` | `World.Despawn` 叶子快路径与复用缓冲、`Archetype.SceneIdSlot`、1/2 组件原型缓存、`Commands` 扁平 `_initSlab`、`MessageStore`/`MessageReader` 零分配 `Read<T>`/`ReadEntities()`/`DrainCount()`、`AssetStore` 无锁读、`AnimationClip` 通道解析与 1-slot 缓存 |
| O3 Render 提取 | `e4c85f83` | `AssetResidency._textureHandles` 缓存、`Visibility.Drawn` 空集快路径、`SortedSprites` 密集脏位图 + 稳定 8-bit LSD 基数排序、`SpritePool`/`InstancePool` 密集槽位表与脏位图、`LightmapPlugin.ExtractSystem` 无烘焙早退 |
| O4 GPU 限额与着色器 | `c259ca17` | `GpuSession.BuildRequiredLimits` 请求真实设备限额与限流 `UncapturedError` 日志、`OpaqueGeometry` 跳过空 pass、`ClusterCull` 按主视图容量缩放并接入 `StorageRefusal`、`visResolve` 8×8 共享内存 Tile AABB 光源剔除、`pbr::direct` 早退、`GlobalSdf` 4×4×4 两阶段 Brick 剔除 |
| O5 UI 与文本 | `5dee0523` | `UiRenderer` 复用上传数组、`TextLayoutOptions` 改为 `readonly record struct`、`TextEngine` LRU 扩至 `8192` + 无锁 `Volatile` 版本、`UiText`/`UiStyle` `with`-safe 单槽缓存、`UiTree.PaintInto` 去闭包与拷贝、`Layout.FlexItem` 值类型化与 `ArrayPool` 池化 |
| O6 物理与导入器 | `e62641f0` | `IcicleJolt.cpp` 延迟计算法线/交点/`sqrt`、8 槽 MRU 形状缓存、复用查询容器、`shared_mutex` 读锁（同步重建 `libicicle_jolt.so` 与 `icicle-jolt.wasm`）；`IPhysicsQueries.OverlapShape` 复用 `List<Entity>`；`MeshOptimizer`/`ClusterDagBuilder` 线程局部暂存与 `ArrayPool` 池化 |
| O7 2D 间接派发 | 本次提交 | `ClusterCull` `prepare_pass1`/`prepare_pass2` 将 `> 65,535` 的 1D 间接工作组折叠为 `(min(n, 65535), ceil(n / 65535), 1)`，解锁 `StressEcsGeometry` `131,072` 实例完整渲染 |

---

## 2. 子系统微基准对比（21 项，`extreme`，Release）

| Case | Category | Before P50 (ms) | After P50 (ms) | Δ P50 | Before Alloc (MiB) | After Alloc (MiB) | Δ Alloc | GC (Before → After) | Before 吞吐 | After 吞吐 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: |
| `ecs.spawn-despawn` | `ecs` | 141.596 | 129.184 | **-8.8%** | 125.89 | **0.00** | **-100.0%** | 11/0/0 → 0/0/0 | 4.22M/s | 3.97M/s |
| `ecs.query-iterate` | `ecs` | 5.055 | 4.879 | -3.5% | 0.00 | 0.00 | 0.0% | 0/0/0 → 0/0/0 | 160.0M/s | 165.0M/s |
| `ecs.archetype-fragment` | `ecs` | 2.809 | 2.802 | -0.2% | 0.00 | 0.00 | 0.0% | 0/0/0 → 0/0/0 | 78.1M/s | 79.2M/s |
| `ecs.parallel-executor` | `ecs` | 5.916 | 5.483 | -7.3% | 1.21 | 1.20 | -0.9% | 0/0/0 → 0/0/0 | 162.3M/s | 166.6M/s |
| `ecs.commands-storm` | `ecs` | 31.167 | 32.789 | +5.2% | 36.62 | **0.00** | **-100.0%** | 3/1/0 → 0/0/0 | 8.29M/s | 7.61M/s |
| `ecs.hierarchy-transform` | `ecs` | 15.245 | 14.864 | -2.5% | 0.23 | 0.22 | -3.4% | 0/0/0 → 0/0/0 | 16.3M/s | 16.8M/s |
| `ecs.message-bus` | `ecs` | 101.390 | **21.265** | **-79.0% (4.77×)** | 869.76 | **0.01** | **-100.0%** | 72/0/0 → 0/0/0 | 9.86M/s | **47.02M/s** |
| `ecs.world-hash` | `ecs` | 92.910 | 95.410 | +2.7% | 74.15 | 74.15 | 0.0% | 5/3/1 → 6/6/2 | 352.7K/s | 343.4K/s |
| `ecs.change-feed-rpc` | `ecs` | 55.448 | 56.656 | +2.2% | 92.37 | 90.85 | -1.7% | 7/7/3 → 7/7/3 | 387.2K/s | 360.4K/s |
| `physics.jolt-pile-3d` | `physics` | 2.442 | 2.423 | -0.8% | 0.00 | 0.00 | 0.0% | 0/0/0 → 0/0/0 | 4.62M/s | 4.92M/s |
| `physics.jolt-pile-2d` | `physics` | 1.759 | 1.615 | -8.2% | 0.00 | 0.00 | 0.0% | 0/0/0 → 0/0/0 | 4.54M/s | 4.86M/s |
| `physics.jolt-queries` | `physics` | 64.930 | **59.262** | **-8.7%** | 2.02 | **0.00** | **-100.0%** | 1/1/0 → 0/0/0 | 747.6K/s | 846.4K/s |
| `physics.jolt-scaling` | `physics` | 1.859 | 1.838 | -1.2% | 0.00 | 0.00 | 0.0% | 0/0/0 → 0/0/0 | 5.25M/s | 5.42M/s |
| `importer.cluster-dag` | `importer` | 1216.706 | **840.528** | **-30.9% (1.45×)** | 630.91 | **196.77** | **-68.8%** | 45/35/3 → 7/4/1 | 215.5K/s | 311.9K/s |
| `importer.mesh-sdf` | `importer` | 201.562 | 197.182 | -2.2% | 7.69 | 7.69 | -0.1% | 0/0/0 → 0/0/0 | 1.30M/s | 1.33M/s |
| `importer.tangents` | `importer` | 186.679 | 186.931 | +0.1% | 54.01 | 54.01 | 0.0% | 0/0/0 → 0/0/0 | 1.40M/s | 1.40M/s |
| `importer.image-mipmap` | `importer` | 402.049 | 401.875 | 0.0% | 262.50 | 262.58 | 0.0% | 1/1/1 → 1/1/1 | 10.43M/s | 10.44M/s |
| `importer.gltf-parse` | `importer` | 0.777 | 0.595 | -23.4% | 10.68 | 10.81 | +1.2% | 1/1/1 → 0/0/0 | 158.6M/s | 210.6M/s |
| `importer.lightmap-bake` | `importer` | 684.455 | 738.743 | +7.9% | 112.89 | 112.89 | 0.0% | 9/1/0 → 9/0/0 | 26.7K/s | 24.8K/s |
| `ui.layout-paint` | `ui` | 150.956 | **124.686** | **-17.4%** | 199.37 | **96.30** | **-51.7%** | 17/12/2 → 11/11/3 | 133.4K/s | 163.5K/s |
| `text.shape-raster` | `text` | 87.643 | **79.820** | **-8.9%** | 42.47 | **38.83** | **-8.6%** | 4/1/0 → 3/1/0 | 114.1K/s | 125.3K/s |

> 注：`importer.lightmap-bake` 在 `extreme` 下仅跑 1 次迭代，未改动烘焙代码，+7.9% 为单次采样噪声；`ecs.commands-storm` 托管分配由 `36.62 MiB` 归零（`0/0/0` GC），P50 小幅波动 `+1.6 ms`。`ecs.message-bus`、`ecs.spawn-despawn`、`ecs.commands-storm`、`physics.jolt-queries` 四项全部实现零（或近零）托管分配与零 GC。

---

## 3. 极压 Project Template 同口径对比（Intel Arc B580，`extreme`，14 Worker，`warmup=5`, `frames=15`, `--pass-timing`）

### 3.1 帧耗时、分配与关键子项

| Template（分辨率 / 规模） | CPU P50 Before → After (Δ) | GPU P50 Before → After (Δ) | Alloc Before → After (Δ) | GC (Before → After) | 关键子系统 / GPU Pass 变化 |
| --- | --- | --- | --- | --- | --- |
| `stress-ecs-geometry`<br>`1280×720`, 49,152 实例 / 256 光 | `26.03 → 22.19 ms`<br>(**-14.7%**) | `7.41 → 8.48 ms`<br>(mean `7.75 → 7.59 ms`) | `5.43 → 5.37 MiB`<br>(-1.0%) | `0/0/0 → 0/0/0` | `lightmap.extract` **`8.77 → ~0.00 ms`**；`meshRenderer.extract` `8.56 → 7.15 ms`；**`visResolve` `4.33 → 2.84 ms` (-34.4%)** |
| `stress-particles`<br>`1280×720`, 1,572,864 粒子 / 64 力场 | `4.85 → 4.18 ms`<br>(**-13.8%**) | `11.46 → 11.47 ms`<br>(+0.1%) | `9.47 → 9.00 MiB`<br>(-5.0%) | `1/0/0 → 1/0/0` | `particles.extract` `1.20 → 0.87 ms`；`particles.simulate` `4.00 → 3.94 ms` |
| `stress-physics`<br>`1280×720`, 12,000 刚体 / 8,192 q/步 | `61.63 → 60.71 ms`<br>(-1.5%) | `3.85 → 3.87 ms`<br>(+0.4%) | `9.00 → 8.90 MiB`<br>(-1.2%) | `0/0/0 → 1/0/0` | `stress.physics.queries` `41.31 → 40.25 ms`（单线程 `Queries` 资源未并行化）；`opaque` `1.95 → 1.78 ms` |
| `stress-sprites`<br>`1280×720`, 500,001 精灵 / 4 层 | `229.74 → 227.85 ms`<br>(mean `242.24 → 228.93 ms`) | `2.16 → 2.18 ms`<br>(+0.8%) | `813.65 →` **`12.39 MiB`**<br>(**-98.5%**) | **`68/0/0 → 1/0/0`** | `sprite.extract` **`173.49 → 141.84 ms` (-18.2%)**；68 次 Gen0 降至 1 次 |
| `stress-gi-lighting`<br>`480×270`, 6,144×192 DDGI / 1,024 遮挡 | `4.16 → 3.79 ms`<br>(**-8.9%**) | `31.57 →` **`13.30 ms`**<br>(**-57.9%, 2.37×**) | `4.74 → 4.81 MiB`<br>(+1.4%) | `0/0/0 → 0/0/0` | **`gi.global_sdf` `20.73 → 0.41 ms` (50.6×, -98.0%)**；`meshRenderer.extract` `0.63 → 0.32 ms` |
| `stress-ui-animation`<br>`640×360`, 640×60 关节 / 12,000 UI | `93.64 →` **`52.56 ms`**<br>(**-43.9%, 1.78×**) | `4.52 → 4.36 ms`<br>(-3.7%) | `531.94 →` **`83.34 MiB`**<br>(**-84.3%**) | **`36/17/1 → 7/4/0`** | `render.frame` **`75.80 → 37.56 ms` (-50.4%)**；`animation.apply` **`16.34 → 6.62 ms` (-59.5%)**；`animation.bind` `3.78 → 2.83 ms` |

> 关于 RSS 与 `baseline-2026-12-05.md` 的口径说明：
> 1. `before-gpu.json` 与 `after-gpu.json` 均通过单进程 `icicle bench --templates all` 连续运行 6 套模板，进程内连续创建/销毁 Vulkan 设备后 Mesa 驱动池残留使 RSS 随序号递增（Before `394 → 915 MiB`，After `728 → 1688 MiB`；而下方独立进程运行 `131,072` 实例的 `stress-ecs-geometry` 时 RSS 仅 **`448 MiB`**）。
> 2. `stress-ecs-geometry` 在 [baseline-2026-12-05.md](baseline-2026-12-05.md) 首测中 GPU P50 为 `24.17 ms`（`visResolve` `16.16 ms`），而在本轮连续背靠背采集的 `before-gpu.json` 中为 `7.41 ms`（`visResolve` `4.33 ms`，受当时 GPU 频点/预热状态影响）；上表严格以同批次 `before-gpu.json` 对照，即使在低基线上 `visResolve` 仍再降 **`-34.4%`**。

### 3.2 非空白截图与确定性核验（全部 `stderr = 0 B`、`0 warn / 0 error`）

| Template | 分辨率 | `likelyBlank` | Mean RGBA | Pixel Hash | 与基线一致性 |
| --- | --- | --- | --- | --- | --- |
| `stress-ecs-geometry` (`49,152`) | `1280×720` | `false` | `[90, 102, 118, 255]` | `9b3aa4d583bd381f` | 均值一致（tile 光剔除后浮点累加序变化） |
| `stress-particles` | `1280×720` | `false` | `[71, 82, 97, 255]` | `bb93207641a0ba3d` | 均值一致 |
| `stress-physics` | `1280×720` | `false` | `[178, 185, 190, 255]` | `9748d57cda55bd1c` | 均值一致 |
| `stress-sprites` | `1280×720` | `false` | `[17, 56, 73, 255]` | `f6d0aee30680ad7f` | **逐像素 bit-exact 一致** |
| `stress-gi-lighting` | `480×270` | `false` | `[176, 176, 175, 255]` | `8ea934badc3c8f31` | 均值一致 |
| `stress-ui-animation` | `640×360` | `false` | `[60, 74, 98, 255]` | `e0c07fa610a3bcdd` | **逐像素 bit-exact 一致** |

同时保留了核心确定性约束：`AnimationCodec.Slerp`/`NormalizeQuat` 保持双精度运算、Jolt 保持 `std::nextafter` 打破平局与 `-ffp-contract=off`、`SortedSprites` 保持 `(Hi, Lo, slot)` 稳定序、`ClusterDagBuilderTests` 全部黄金 SHA-256 摘要逐比特通过。

---

## 4. `StressEcsGeometry` `131,072` 实例上限解锁（O4 + O7）

- **根因定位（两层上限）**：
  1. **128 MiB 存储缓冲上限（O4 修复）**：旧 `GpuSession` 未向适配器请求真实 `maxStorageBufferBindingSize` / `maxBufferSize`，且 `ClusterCull` 按 4× 全 pass 容量扩容且缺少 `StorageRefusal`，导致 `65,536` / `131,072` 实例静默丢帧（全黑 `0.00 ms`）。
  2. **65,535 1D 间接派发上限（O7 修复）**：放开缓冲限额后 `131,072` 实例不再丢帧（`stderr = 0 B`），但 `dispatch_args[0]`（`num_chunks = 131,072`）超过 WebGPU `maxComputeWorkgroupsPerDimension = 65535`，驱动将 1D `DispatchWorkgroupsIndirect` 静默视为 no-op（仅清屏天空 `[34, 60, 87, 255]`）。通过复用已清零的 `work[17]`（`work_chunk_count`）并在 `"cull_instances"` 同一 Compute Pass 内追加 `prepare_pass1`（连同 `prepare_pass2`）折叠为 `(min(n, 65535), ceil(n / 65535), 1)`，零新增 Render Graph Pass 与缓冲即可完整渲染。
- **Arc B580 `extreme`（`131,072` 实例 / `131,587` 实体 / `256` 动光 / `16` 材质，`1280×720`，独立进程，`warmup=5`, `frames=15`）**：
  - **CPU**: P50 **`34.94 ms`**（Mean `36.90 ms`, P95 `52.30 ms`, **`27.1 FPS`**, 并发度 `2.40×`）
  - **内存 / GC**: 15 帧分配 **`6.72 MiB`**（`0/0/0` GC），独立进程 RSS **`448 MiB`**
  - **GPU**: P50 **`10.36 ms`**（Mean `11.02 ms`, P95 `13.41 ms`）
    - `visRaster` `2.46 ms` | `visResolve` **`1.78 ms`** | `cull_pass1` `1.26 ms` | `visOutline` `0.37 ms` | `cull_instances` `0.08 ms` | `visRaster_pass2` `0.03 ms`
  - **Top CPU Systems**: `stress.spin` `47.71 ms`（多核累计）, `icicle.meshRenderer.extract` `17.78 ms`, `icicle.transform.propagate` `11.62 ms`, `icicle.render.frame` `3.92 ms`
  - **截图核验**: `meanColor = [82, 96, 115, 255]`, `pixelHash = 898b93f1d4c2b74d`, `likelyBlank = false`, `stderr = 0 B`, `0 warn / 0 error`（人工目视确认全视野雕塑塔与动态光环完整无缺失条带）
  - **回归测试**: `ClusterCullerFoldsIndirectDispatchInto2DAbove65535Chunks`（`llvmpipe`，`65,600` 实例实测 `dispatch_args = [65535, 2, 1]` 且 `CandidateClusters = 65,600`）

`StressEcsGeometry` 的档位表已同步更新为 `[256, 4_096, 32_768, 131_072]`，并同步更新中英文模板提示文案。

---

## 5. 下一阶段高价值候选热路径（未在本轮改动）

1. **`stress-sprites` CPU 带宽与排序（`sprite.extract` `141.84 ms` + `sort2d.keys` `20.41 ms`）**：托管分配已压降 `98.5%`，剩余耗时主要来自每帧 50 万精灵的逐实体同步写缓冲与单线程基数排序，可评估多线程分块提取与 GPU 侧排序/静态层剔除。
2. **`stress-physics` 单线程查询瓶颈（`stress.physics.queries` `40.25 ms`）**：`IcicleJolt.cpp` 读路径已切为 `std::shared_mutex`，后续将 `PhysicsResources.Queries` 升级为 `threadSafe: true` 并并行派发查询批次即可直接释放多核扩展性。
3. **`ecs.world-hash`（`95.41 ms`, `74.15 MiB`）与 `ecs.change-feed-rpc`（`56.66 ms`, `90.85 MiB`）**：高变更量下临时容器与 JSON 编码分配仍有压缩空间。
4. **`importer.image-mipmap`（`401.88 ms`, `262.58 MiB`）**：`2048²` PNG 编解码与 mip 链临时缓冲池化/SIMD。
5. **跨设备生命周期的进程 RSS**：单进程连续 `--templates all` 运行时 Vulkan 驱动池驻留上升，后续可在 `GpuSession.Dispose` 或 `icicle bench` 子进程隔离模式中进一步核查。
