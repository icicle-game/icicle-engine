# 研究：WebGPU 上的 Render Graph 与 GPU-driven 3A 管线

- Ticket：#5（map #1）
- 调研日期：2026-11-22
- 方法：只采信一手来源（gpuweb 规范/提案原文、Chrome 官方 "What's New in WebGPU"、Khronos SIGGRAPH 2026 BOF 幻灯片、GDC/SIGGRAPH 原始讲稿、Bevy / wgpu / three.js / Babylon.js 源码与类型声明、开源 demo README）。每条结论后的 `[Sn]` 对应文末来源。标 **【未验证】** 的是推断或只有二手来源。

---

## TL;DR

**问题：WebGPU 约束下做 3A 级 GPU-driven 渲染器，现有技术路线是什么？**

1. **WebGPU 核心规范里 GPU-driven 的"地基"已具备，但两块关键拼图仍缺**：有 compute、`drawIndirect`/`drawIndexedIndirect`、`dispatchWorkgroupsIndirect`、storage buffer、subgroups、immediates（push constants）、`primitive-index`、transient attachments [S3][S13]。**缺的是 multi-draw-indirect（MDI）和 bindless**：MDI 只在 Chrome 以 `chromium-experimental-multi-draw-indirect` 实验特性存在（Chrome 131 起，需 `#enable-unsafe-webgpu` flag），标准提案 gpuweb#2315 / #5175 仍 open [S5][S6]；bindless 提案仍是 Draft，Chrome 2026-10 才放出第一层（只含 sampled texture + sampler 的 `sampling-resource-table`）的 flag 后实验版，macOS 未支持 [S8][S9][S10]。**没有 mesh shader、没有硬件光追、没有 64 位整数类型、没有多队列（async compute）、对象不能跨 Worker 共享**（多线程是 POSTV1）[S3]。
2. **因此"桌面原生式"GPU-driven（MDI-count + bindless + visibility buffer 单 pass 材质解算）在 WebGPU 上今天不能当默认路径**。但**"cluster-instanced 单次 indirect draw"技巧可以绕开 MDI**：把所有网格放进统一几何 buffer，用 vertex pulling；一次 `drawIndirect` 的 `instanceCount` = 可见 cluster 数，VS 里用 `instance_index` 取 cluster、`vertex_index/3` 取三角形，多余顶点输出退化三角形。Bevy meshlet 的硬件光栅路径就是这样一次 `draw_indirect` 画完所有几何 [S19]。这样 draw 数只随"pipeline × 材质 bind group"增长，不随网格数增长。
3. **Render Graph 在 WebGPU 上仍有价值，但价值点变了**：屏障（implicit barriers）、物理内存别名（无 heap/placed resource）、async compute（单队列）都不归你管或做不了 [S3]。剩下的价值是：pass 剔除与声明式排序、按描述符复用纹理（pooling，替代 aliasing）、自动给 pass 内瞬态附件加 `TRANSIENT_ATTACHMENT`、在编码前就发现 usage scope 冲突、自动 load/store op、history 资源（TAA/上一帧 HZB）、以及**可序列化、可给 AI agent 检视的整帧结构**。Frostbite 报告 4K 下 aliasing 省 570 MB（1042→472 MB）[S1]——这个收益在 WebGPU 上大部分拿不到，只能靠同描述符复用 + transient attachments 拿回一部分。
4. **光照推荐 clustered forward+（带 depth/normal/velocity prepass）为默认**，不选 deferred / visibility buffer：PBR 与 toon/NPR 多着色模型混用、MSAA（线稿）、透明都更自然；WebGPU 默认 `maxColorAttachmentBytesPerSample = 32`、`maxSampledTexturesPerShaderStage = 16` 让胖 G-buffer 和"一个 pass 解算所有材质"的 visibility buffer 都很别扭 [S3]。Bevy 在 mesh view layout 上已经撞到 16 张纹理上限（issue #16584）[S22]，SSAO 也"not currently supported on WebGPU" [S21]。
5. **阴影：CSM 作基线（GPU 剔除每个 cascade）；VSM（virtual shadow maps）推迟**。WebGPU 无 sparse texture、无 layered viewport，已有 WebGPU 引擎用 page atlas + `clip_distances` + 合并 `drawIndirect` 实现了"虚拟阴影页"，但 draw 数随页数涨，作者明说设计不能依赖 MDI [S41]。
6. **虚拟几何（Nanite 式）在 WebGPU 上只有"硬件光栅 + cluster LOD"版本真正可用**：Nanite 的软件光栅依赖 64 位 `InterlockedMax` [S24]；WebGPU 规范已合入 `atomic-vec2u-min-max`（只有 store-min/max，不返回旧值），Dawn 已在 Vulkan/Metal/DX12 实现，但 Chrome 发布状态未在官方更新日志中出现【未验证是否已默认启用】，Metal 端仅 Apple8/9 GPU [S11][S12]。公开 WebGPU 实现：Scthe/nanite-webgpu（32 位打包 depth+normal 软光栅，作者自述"tons of artifacts"）[S27]、three-virtual-geometry（仅硬件光栅，three.js r180+）[S28]。
7. **后处理在 WebGPU 上已有成熟公开实现**：three.js r187 的 TSL 节点里有 `TRAANode`（TAA）、`TAAUNode`、`GTAONode`、`SSAONode`、`BloomNode`、`SSRNode`、`SSGINode`、`SMAANode`、`FXAANode`、`DepthOfFieldNode`、`MotionBlur`、`OutlineNode` 等，以及 `ClusteredLighting`（forward+ clustered）与 `CSMShadowNode` [S31][S32][S33][S34]。GI 无硬件 RT，只能走 IBL/探针/SSGI/VXGI（three.js 有 `LightProbeGrid`、`vxgi`、`SSGINode`）[S32]。

### 推荐的管线形态（skeleton 默认 = "Tier 1"）

```
[Render Worker 持有 GPUDevice + OffscreenCanvas；ECS worker 经 SharedArrayBuffer 交付实例数据]
  0. upload: 实例/变换/材质参数 → storage buffer（writeBuffer 脏区间）
  1. compute  cull-phase1: 视锥 + 上一帧 HZB 遮挡；per-bucket atomicAdd 写 indirect args（instanceCount=可见 instance/cluster 数）
  2. render   prepass-phase1: depth + normal + velocity (+ r32uint ID)；每个 (pipeline, material bind group) 一次 drawIndirect
  3. compute  build-HZB: 逐 mip 下采样（受 maxStorageTexturesPerShaderStage=4 限制，分多次 dispatch）
  4. compute  cull-phase2: 用新 HZB 复测 phase1 被剔除者 → 第二套 indirect args
  5. render   prepass-phase2: 补画 false negatives
  6. compute  light-cluster: froxel 光源分配；GTAO（半分辨率）
  7. render   shadow CSM ×N cascade：每个 cascade 复用同一 cull 内核 → drawIndirect
  8. render   opaque forward+：depthCompare equal，PBR / toon 各自 pipeline；NPR 描边（inverted hull 或屏幕空间 ID/法线边缘）
  9. render   sky / transparent（排序或 OIT）/ 2D sprite
 10. compute/render  TAA(U) → bloom(mip chain) → tonemap(AgX / PBR Neutral 可配) → UI 合成
```

### 能力降级阶梯（运行时 feature detect，不作为出货依赖）

| Tier | 条件 | 行为 |
|---|---|---|
| T2 | `sampling-resource-table`（bindless）+ MDI 可用 | 材质桶塌缩为"每 pipeline 一桶"；可开启 visibility buffer + compute 材质解算；MDI 把多个 indirect 合并为一次调用 |
| **T1（默认）** | 核心 WebGPU + `indirect-first-instance` | 上面的管线；cluster-instanced drawIndirect；材质按 bind group 分桶；同类材质纹理用 `texture_2d_array` / atlas 合并以减少桶数 |
| T0 | 无 `indirect-first-instance` | `firstInstance` 必须为 0 [S3]；每桶的实例基址改用 immediates（Chrome 149+）或 dynamic uniform offset 传入 |
| 任意 | 桶集合帧间不变 | 把"每桶一次 drawIndirect"的循环录进 `GPURenderBundle` 复用：indirect 参数在 GPU 上变，bundle 不必重录（Babylon "snapshot rendering" 同思路，只省 JS 侧开销）[S37] |
| 任意 | 有 MDI flag | `multiDrawIndexedIndirect` 作为可选优化路径；wgpu 在 WebGPU 后端也只是把 MDI 展开成循环 `drawIndirect`，且 `multi_draw_indirect_count` 直接 panic [S7] |

---

## 1. WebGPU 能力基线（截至 2026-11）

### 1.1 与 GPU-driven 相关的特性状态

| 能力 | 规范状态 | Chrome | 对管线的影响 |
|---|---|---|---|
| compute / `drawIndirect` / `drawIndexedIndirect` / `dispatchWorkgroupsIndirect` | 核心 [S3] | 已发布 | GPU-driven 基础 |
| `indirect-first-instance` | 可选 feature；未启用时 indirect 里 `firstInstance` 必须为 0 [S3] | 已发布 | 决定能否在 indirect args 里写实例基址 |
| multi-draw-indirect | **不在规范**；gpuweb#2315（open，Milestone 2）、#5175（open，Milestone 3）；早期 investigation #4349 于 2024 以 not_planned 关闭 [S6] | `chromium-experimental-multi-draw-indirect`，Chrome 131 起，需 unsafe flag [S5]；无 count-buffer 版本 | 不能当默认路径 |
| bindless | 提案 Draft [S9]；Khronos 2026 BOF："mid-design stage"，两层：(1) 仅 sampler+sampled texture，(2) 几乎所有资源；65536 槽；WGSL `getResource<T>(index)` [S10] | 2026-10 起 `chromium-experimental-sampling-resource-table`，Windows/Linux/Android，flag 后；macOS "coming soon"；异构表"isn't implemented in Chrome yet" [S8] | visibility buffer 单 pass 材质解算的前提 |
| sized binding arrays | 提案 Draft [S9 同目录] | — | 固定大小纹理数组也还没有 |
| `atomic-vec2u-min-max`（64 位 atomic min/max，仅 store、无返回值） | 已合入规范 feature 列表 [S3][S11] | Dawn 已实现 Vulkan/Metal/DX12；Metal 仅 Apple8/9 [S12]；**Chrome 更新日志未见发布条目【未验证】** | 软件光栅 visbuffer 的前提 |
| `subgroups` | 合入 [S3] | Chrome 134 条目"Improve ML workloads with subgroups"，subgroup_id 144、size control 151-152 [S13] | 剔除/前缀和/HZB 加速；Firefox/Safari 支持未确认 [S10] |
| immediates（push constants） | 合入，`maxImmediateSize` 默认 64 B [S3] | Chrome 149-150 [S13] | per-draw 小参数，T0 降级用 |
| `primitive-index` | 合入 [S3] | Chrome 142 [S13] | visbuffer 三角形 ID（非 vertex pulling 时） |
| `TRANSIENT_ATTACHMENT` | 合入；仅可与 RENDER_ATTACHMENT 共存，2D、单 mip、单层 [S45] | Chrome 146 [S13] | Render Graph 可自动标注；移动/Apple tile 内存收益 |
| `clip-distances` | 合入 [S3] | 已发布 | 无 layered viewport 时做阴影页/多视图裁剪 [S41] |
| mesh shader / ray tracing / 64 位整数类型 | 无；RT 被列为 bindless 之后的事 [S10]；WGSL "no near term plans" 支持 64 位整数 [S11] | — | 只能 compute 模拟 |
| early-fragment-tests | WGSL 无此属性；"Fragment depth modes — enables early-z even when writing frag_depth" 在标准化中 [S10]；Chrome 155-156 的 `fragment_depth` 扩展"temporarily disabled" [S13] | — | FS 写 storage 时 early-z 无保证（nanite-webgpu 作者称 "WebGPU does not have early-z"）[S27] |
| 多队列 / 跨 Worker 共享对象 | POSTV1（spec 内注释 `POSTV1(multi-queue)` / `POSTV1(multithreading)`）[S3] | — | 无 async compute；命令录制集中在持有 device 的单线程 |

浏览器覆盖（Khronos 2026 BOF）：Firefox Windows 2025-07、Mac Apple Silicon 2025-11；Safari 全平台 2025-09；Chromium Linux Intel Gen12+ 2026-01、老 Android（GLES 3.1）兼容模式 2026-02 [S10]。

### 1.2 关键默认 limits（规范 Default / Compatibility Mode Default）[S3]

| limit | Default | Compat | 影响 |
|---|---|---|---|
| maxBindGroups | 4 | | 帧/视图/材质/对象四层布局 |
| maxSampledTexturesPerShaderStage | 16 | | forward+ 材质 + 阴影 + AO + IBL 很快吃满 [S22] |
| maxStorageBuffersPerShaderStage | 8 | 顶点阶段 **0**、片元 4 | compat 模式下 vertex pulling 不可行 → skeleton 只面向 core |
| maxStorageTexturesPerShaderStage | 4 | 顶点阶段 0 | 单 pass 多 mip HZB（SPD 式）不可行，须分多次 dispatch |
| maxStorageBufferBindingSize | 128 MiB | | 统一几何 buffer 需分段或请求更高 limit |
| maxBufferSize | 256 MiB | | 同上 |
| maxColorAttachments / BytesPerSample | 8 / 32 | 4 / – | 胖 G-buffer 受限 |
| maxComputeWorkgroupStorageSize | 16384 B | | |
| maxComputeInvocationsPerWorkgroup | 256 | 128 | |
| maxImmediateSize | 64 B | | |

Bevy 的 GPU 剔除路径要求 `INDIRECT_FIRST_INSTANCE | IMMEDIATES` 且 storage texture ≥ 12、storage buffer ≥ 10 每阶段 [S16]——**都高于 WebGPU 默认值**，说明照搬原生引擎的 shader 布局在 Web 上会被默认 limits 卡住；icicle 应以默认 limits 为设计上限，更高 limits 只作可选加速。

---

## 2. Render Graph / Frame Graph

### 2.1 经典设计（Frostbite FrameGraph, GDC 2017）[S1][S2]

- 目标："Build high-level knowledge of the entire frame"、"Simplify resource management"、"Allow self-contained and efficient rendering modules"。
- 三阶段：**Setup**（每个 pass 声明输入输出资源）→ **Compile**（"Cull unreferenced resources and passes"、"Calculate resource lifetimes"）→ **Execute**（执行每个 pass 的回调）。
- 瞬态资源："Strive to minimize resource life times within a frame"；后端按平台选择物理内存或虚拟内存别名。4K DX12 PC：非别名 1042 MB → 别名 472 MB，省 570 MB。
- Async compute：按 pass opt-in，在首次跨队列使用输出资源处同步，资源生命周期自动延长。

Filament（开源，Google）同属这一谱系：`addPass(setup, execute)`，资源/pass 为节点，可剔除不可达节点，计算 usage bits 与 render target 的 load/store bits，支持 import/export 资源以实现 TAA 等跨帧需求 [S38]。

### 2.2 近年开源实现的动向

- **Bevy 删掉了 `RenderGraph`，改为 ECS `Schedule`**（PR #22144，2026-01-28 合入）：理由是 slot 式资源管理"has never been used"，`Schedule` 的排序能力已与 RenderGraph 重合；删除约 3k 行；资源管理将来"in ECS terms"实现 [S15]。副作用：原先的并行 command buffer 生成丢失，后续 PR #24957 只能在可并行的 system 间并行 `CommandEncoder::finish()`，作者承认"still a bit worse than what we used to have" [S15b]。
- **Babylon.js Frame Graph**：v8.0 实验、v9.0 宣布 v1.0 [S35]；`FrameGraph.optimizeTextureAllocation`（默认 true）="reuse existing textures when possible to limit GPU memory usage"；有 history texture（ping-pong 的推广）[S36]。类型声明中未见 pass 剔除。
- **three.js r187**：无显式 render graph，后处理以 TSL 节点图（`PassNode` 组合）表达 [S32]。

### 2.3 WebGPU 隐式屏障下还剩什么价值

WebGPU 的同步模型：**一个 render pass = 一个 usage scope；compute pass 中每个 dispatch = 一个 usage scope**；scope 内同一子资源只能处于"兼容 usage 列表"（全部只读，或全部 storage，或全部 attachment）；例如同一 render pass 里把 buffer 同时当 storage 和 input（INDIRECT/VERTEX/INDEX）是非法的 [S3]。屏障由实现插入。另：Dawn/wgpu 会在含 indirect draw 的 render pass 前**注入一个 compute pass 校验/清洗 indirect 参数**（写入代理 buffer）[S14]。

| 传统价值 | WebGPU 上 | 说明 |
|---|---|---|
| 自动屏障/布局转换 | **失效** | 实现负责 [S3] |
| 物理内存 aliasing | **失效** | 无 heap/placed resource；只能"同描述符复用 GPUTexture 对象"（Babylon 做法 [S36]） |
| async compute 调度 | **失效** | 单队列，多队列为 POSTV1 [S3] |
| 并行命令录制 | **基本失效** | 对象不能跨 Worker 共享 [S3]；只能在持有 device 的线程录制 |
| pass 剔除、声明式排序、模块化 | **保留** | Frostbite/Filament 核心卖点 [S1][S38] |
| 瞬态资源生命周期 → 纹理池 | **保留（弱化）** | 按 (format, size, usage) 复用 |
| 自动 `TRANSIENT_ATTACHMENT` | **新增** | 只在单个 pass 内使用的附件（MSAA color、一次性 depth）自动标注 [S45] |
| usage scope 预检查 | **新增** | 编码前用资源声明发现"同 pass 读写同资源"（典型：HZB 逐 mip 生成必须拆 dispatch/view），给出可读错误而非 WebGPU validation error |
| load/store op 推导 | **保留** | 首写 clear / 末读后 discard [S38] |
| history 资源 | **保留** | TAA、上一帧 HZB、上一帧可见列表 [S38][S36] |
| 整帧结构可序列化 | **对本项目特别重要**【本研究推断】 | graph → JSON，供 AI agent 检视 pass/资源/尺寸/耗时（配 timestamp-query） |
| pass 合并 | **保留** | 相邻 compute 合并到同一 compute pass，减少 pass 开销；相邻 indirect draw 合并到同一 render pass，减少 Dawn 注入的校验 pass 次数【推断，基于 [S14]】 |

**结论**：做一个轻量 Frostbite 式 graph（每帧重建 setup/compile/execute，结构哈希不变时复用编译结果），资源用不透明 handle；**不要**做 Bevy 已证明没人用的 slot 输入输出系统；ECS 侧只负责"提取（extract）+ 决定哪些 pass 存在"，graph 负责资源。

---

## 3. GPU-driven 几何管线

### 3.1 源头：Ubisoft（AC Unity / RedLynx）SIGGRAPH 2015 [S23]

- "GPU controls what objects are actually rendered"；"No CPU/GPU roundtrip"。
- Mesh cluster rendering：固定拓扑（64 顶点 strip / 64 三角形 cluster）；GPU 剔除输出 cluster 列表。
- 流水线：instance 剔除（视锥/遮挡）→ cluster chunk 展开 → cluster 剔除（视锥/遮挡/三角形背面）→ index buffer compaction → multi-draw。
- 遮挡深度：最佳 300 个遮挡体 depth prepass + 上一帧深度重投影 → 512×256 → 深度层级（PS4 总计约 0.8 ms）。
- **Two-Phase Occlusion Culling**（RedLynx 部分）：第一阶段用上一帧深度金字塔剔除 objects/clusters 并绘制；第二阶段刷新深度金字塔，复测被剔除者，"Render false negatives"。
- Virtual shadow mapping："Up to 3.5x faster than SDSM in complex 'sparse' scenes"，简单场景略慢于 SDSM/CSM。

Frostbite 的 GDC 2016（Wihlidal, "Optimizing the Graphics Pipeline with Compute"）把剔除下沉到逐三角形 compute 剔除 [S44]（只作谱系参考，未细读）。

### 3.2 Nanite（Karis, SIGGRAPH 2021）[S24]

- cluster = 128 三角形；cluster group 简化成 DAG，按投影误差选 LOD。
- Two-pass occlusion：先画上一帧可见的，建 HZB，再画"现在可见但上一帧不可见"的；因为流式加载，上一帧可见的 cluster 可能已不在内存，所以改为"用上一帧 HZB 和上一帧变换测试当前选中的 cluster"。
- Visibility buffer（Object ID + Triangle ID）+ 每个材质一个全屏 quad，材质 ID 写进 depth，用深度测试只着色匹配像素。
- 软件光栅："3x faster" than HW for tiny triangles；"Use 64 bit atomics! InterlockedMax"——没有 64 位 atomic 就做不了快速软件光栅。

### 3.3 Bevy 的做法（wgpu，原生优先）

- 普通网格：GPU preprocessing + GPU 剔除 + two-phase occlusion（早/晚两次 depth prepass，中间建 HZB）；需要 `DepthPrepass`，与 deferred 不兼容；默认关闭 [S17]。
- indirect：按"batch set"用 `multi_draw_indirect_count`，GPU 写 count [S16]。wgpu 在 WebGPU 后端把 `multi_draw_indirect` 展开为循环 `draw_indirect_with_f64`，`multi_draw_indirect_count` 直接 panic [S7]。three.js WebGPUBackend 同样循环调用 `drawIndexedIndirect` [S31]。
- Meshlet（virtual geometry）："currently works only on the Vulkan and Metal backends"，要求 `TEXTURE_INT64_ATOMIC` / `SHADER_INT64` [S18]；硬件光栅路径：**一次 `draw_indirect`**，VS 中 `instance_index` → cluster，`vertex_index/3` → 三角形，超出三角形数则输出 dummy vertex，visbuffer 值为 `(cluster_id << 7) | triangle_id`（25+7 位）[S19]；小于 64 像素的 cluster 走软件光栅，硬件光栅也用 storage `atomicMax` 写 visbuffer 以便与软件光栅共用状态 [S20]。

### 3.4 在 WebGPU 上没有 MDI 时怎么画

| 方案 | draw 数 | 代价 | 公开实现 |
|---|---|---|---|
| A. 每 (mesh, material) 一次 `drawIndexedIndirect`，GPU 写 instanceCount | 网格种类 × 材质 | CPU 侧循环；Dawn 每 pass 注入校验 [S14]；剔除为 0 的 draw 依然要编码 | three.js 循环 [S31]、PlayCanvas `getIndirectDrawSlot`（默认上限 1024，仅 WebGPU）[S30]、Trillion3D [S41] |
| B. **cluster-instanced 单次 drawIndirect**（统一几何 buffer + vertex pulling） | pipeline × 材质 bind group | 失去 post-transform cache（非索引）；退化三角形浪费；顶点阶段需 storage buffer（compat 模式不可用）[S3] | Bevy meshlet HW raster [S19]、three-virtual-geometry "One draw call per mesh" [S28] |
| C. A/B + `GPURenderBundle` 复用 | 同上 | 只省 JS 开销 [S37] | Babylon snapshot rendering [S37] |
| D. MDI（flag） | 1 / pipeline | 仅 Chrome flag [S5] | — |

**推荐 B 作为 T1 主路径，A 作为不想预处理成 cluster 的小资产/蒙皮网格的退路**。B 天然承接后续 cluster 剔除和 DAG LOD。

### 3.5 Visibility buffer

- 原始提出：Burns & Hunt, JCGT 2013 [S25]；工程化代表：The Forge 的 Triangle Visibility Buffer [S26]；Karis 定义"只有 Object ID + Triangle ID 才叫 Visibility Buffer"，其余是 deferred texturing [S24]。
- **在 WebGPU 上硬件光栅版本不需要 atomics**：r32uint 颜色附件 + 硬件深度测试，ID 用 B 方案的 `(cluster<<7)|tri` 或 `primitive_index`（Chrome 142）[S13][S19]。
- **瓶颈在材质解算**：没有 bindless 就无法在一个 pass 里采样所有材质纹理 [S9]；可选：(1) Nanite 式"材质 ID → depth、每材质一个全屏 quad + depthCompare equal"[S24]，(2) compute 按 tile 分类后 `dispatchWorkgroupsIndirect` 每材质一次。两者都可在 WebGPU 核心实现，但会让 toon/NPR（描边、MSAA、逐材质顶点形变）复杂化。
- 公开 WebGPU visbuffer 实现：未找到完整的；nanite-webgpu 明确"No visibility buffer"[S27]。**【未验证：可能存在未被检索到的私有/小型实现】**
- **建议**：skeleton 不以 visbuffer 为主着色路径；但 prepass 顺手输出 r32uint ID 缓冲，用于 GPU picking 和 agent 的"像素 → 实体"查询。等 bindless 发布后再评估 T2 visbuffer。

### 3.6 Meshlet / 虚拟几何的 WebGPU 移植

| 项目 | 做法 | 局限 |
|---|---|---|
| Scthe/nanite-webgpu [S27] | 浏览器内 WASM 版 meshoptimizer + METIS 预处理；instance + meshlet 级视锥/遮挡剔除；遮挡只用上一帧深度金字塔，**无 two-pass**；软件光栅把 u16 depth + 2×u8 八面体法线打包进 32 位（因无 `atomic<u64>`）；12 方向 impostor；Jinx 场景 640M 三角形、1.7B 三角形场景中约 98% 走软件光栅 | "16-bit depth ... produces **tons** of artifacts"；无 visbuffer、无流式、无压缩、无阴影；每 meshlet 一线程无 work queue；Chrome 默认 128 MB storage binding 上限 |
| three-virtual-geometry [S28] | 128 三角形 cluster、DAG、compute 选 LOD（误差 < 1 px）+ 视锥/尺寸/遮挡剔除；**仅硬件光栅**；`.vgeo` 离线烘焙 | 仅静态网格（无蒙皮/morph）、单 UV；仓库很新（16 commits），自报 M4 Pro 上 5.7B 三角形 160–230 FPS@1080p【自报，未复现】 |
| Bevy meshlet [S18] | 完整（软/硬光栅、visbuffer、材质 depth 技巧） | 仅 Vulkan/Metal，不支持 WebGPU |

**对 icicle**：资产管线从第一天起就把网格烘焙成 meshlet（meshoptimizer，≤128 三角形，离线 CLI），即使 skeleton 只做 instance 级剔除；DAG LOD 与软件光栅等 `atomic-vec2u-min-max` 在 Chrome 默认可用后再做。二次元角色是蒙皮 + morph target，不适合静态 DAG，应走 compute 预蒙皮后再进同一 cluster 管线【推断】。

### 3.7 Hi-Z / 两阶段遮挡剔除在 WebGPU 上

- 可行，且有公开实现：VTK 9.4 的 WebGPU compute "Hierarchical two-pass occlusion culling"，在"hundreds of millions" cell 的简单场景中优于 OpenGL + CPU coverage culling [S29]；Bevy 的 two-phase 在 WebGPU 默认 limits 下会被禁用（见 1.2）[S16]。
- 实现约束：`maxStorageTexturesPerShaderStage = 4` → HZB 每次最多写 4 个 mip，或每 mip 一个 dispatch；读上一 mip、写下一 mip 必须用不同 texture view，且同一 dispatch 内不能对同一子资源既 storage 写又 sampled 读（usage scope 规则）[S3]。
- 两阶段剔除需要"上一帧可见"位图作为 history 资源，正好由 Render Graph 管理。

---

## 4. 光照：clustered forward+ vs deferred vs visibility buffer

| | clustered forward+ | deferred (G-buffer) | visibility buffer |
|---|---|---|---|
| 多着色模型（PBR + toon/NPR） | 每材质自己的 FS，天然支持 | G-buffer 需编码着色模型 ID 与 toon 参数，32 B/sample 上限 [S3] | 材质解算需 bindless 或每材质全屏 pass [S9][S24] |
| MSAA（线稿/描边） | 直接支持 | 代价高 | 代价高 |
| 透明 | 同路径 | 需另走 forward | 需另走 forward |
| 纹理绑定压力 | 每材质 FS 同时绑材质纹理 + 阴影 + AO + IBL，易撞 16 张上限 [S22] | 材质 pass 与光照 pass 分离，压力小 | 同 deferred |
| 过度着色 | 靠 prepass + depth equal 消除 | 无 | 无 |
| WebGPU 公开实现 | three.js `ClusteredLighting`（默认 1024 灯、32 px tile、24 个指数深度切片、每簇 64 灯）[S33]；toji/webgpu-clustered-shading（早期 demo）[S39] | webgpu-samples deferred 示例 [S46] | 无完整实现（见 3.5） |

理论来源：Olsson et al. "Clustered Deferred and Forward Shading"（HPG 2012）[S40]。

**推荐 clustered forward+ + prepass**；对 16 张纹理上限的对策：阴影 cascade 用 `texture_depth_2d_array`、IBL 合并成 cube array、材质纹理按 (尺寸, 格式) 合并成 `texture_2d_array`，等 bindless 落地后迁移。

---

## 5. 阴影：CSM vs VSM

- **CSM**：WebGPU 上成熟——three.js `CSMShadowNode` [S34]；Babylon 的 CSM 在 WebGPU 上可用（论坛有 `autoCalcDepthBounds` 问题讨论）【未细查】。每个 cascade 视为一个 view，复用 GPU 剔除内核（Ubisoft 对每个 cascade 也做了深度重投影 + 层级剔除，约 0.11 ms/cascade on PS4）[S23]。
- **VSM（Unreal Virtual Shadow Maps）**：16k 虚拟分辨率 + 页缓存，依赖 Nanite 高效渲染页 [S42]。WebGPU 无 sparse texture、"A draw has one viewport and one scissor, and there are no layered viewports"，Trillion3D 用物理页 atlas + user clip planes（`clip_distances`）+ compute gather 合并 caster，把 3,138/3,150 个阴影 draw 降到约 780–793 [S41]——可行但 draw 数仍高，且无 MDI 时 CPU 成本"grows with the pages drawn"。
- **建议**：skeleton 用 CSM（3–4 cascades，depth array，PCF；toon 材质对阴影做 ramp 阈值化）；VSM 列为 bindless/MDI 之后的研究项。

---

## 6. GI 与后处理

### 6.1 GI
WebGPU 无硬件光追（RT 排在 bindless 之后，"we still won't be looking at that very soon"）[S10]；Bevy 的 Solari（实时 RT GI）因此与 Web 无关【推断】。WebGPU 上可走的：IBL + 探针网格（three.js `LightProbeGrid`）、`SSGINode`、`vxgi`、`RayTracedRadiosity`（三者均在 three.js r187 examples 中，后两者实现细节未查）[S32]。**建议 skeleton 用 IBL（预滤波 cube + SH）+ 可选探针**。

### 6.2 后处理（WebGPU 已有公开实现）

| 效果 | 原始方法 | WebGPU 实现 |
|---|---|---|
| TAA / TAAU | Karis, "High Quality Temporal Supersampling", SIGGRAPH 2014【未取原文】 | three.js `TRAANode`、`TAAUNode`、`TemporalReprojectNode` [S32] |
| GTAO | Jimenez et al., "Practical Real-Time Strategies for Accurate Indirect Occlusion" (Activision 2016) [S43] | three.js `GTAONode` [S32]；Bevy SSAO（XeGTAO 系）"not currently supported on WebGPU" [S21] |
| Bloom | Jimenez, CoD:AW post-processing, SIGGRAPH 2014【未取原文】 | three.js `BloomNode` [S32] |
| Tonemap | AgX / Khronos PBR Neutral / ACES | three.js 内置 tone mapping（节点）[S32]；NPR 场景建议 PBR Neutral 或可关闭以保色相【推断】 |
| AA 其他 | — | `SMAANode`、`FXAANode`、`FSR1Node` [S32] |
| NPR | — | `OutlineNode`、`SobelOperatorNode` [S32] |

这些都是 fullscreen/compute pass，无 MDI/bindless 依赖，WebGPU 上没有结构性障碍。

---

## 7. "已有可工作的公开 WebGPU 实现" 一览

| 技术 | WebGPU 公开实现 | 成熟度 |
|---|---|---|
| Render/Frame Graph | Babylon.js Frame Graph v1.0（9.0）[S35][S36] | 生产 |
| compute 剔除 + indirect | PlayCanvas indirect drawing [S30]、three.js indirect [S31]、luma.gl GPU frustum culling 示例【只见搜索摘要】 | 生产/示例 |
| two-pass Hi-Z 遮挡剔除 | VTK 9.4 WebGPU occlusion culler [S29]；nanite-webgpu（单阶段）[S27] | 生产（VTK）/demo |
| meshlet / 虚拟几何 | nanite-webgpu [S27]、three-virtual-geometry [S28] | demo / 早期库 |
| visibility buffer | 未找到完整公开实现 | — |
| clustered forward+ | three.js `ClusteredLighting` [S33]、toji demo [S39] | 生产 / demo |
| CSM | three.js `CSMShadowNode` [S34] | 生产 |
| 虚拟阴影页 | Trillion3D [S41] | 项目内 |
| TAA / GTAO / bloom / SSR / SSGI | three.js r187 TSL 节点 [S32] | 生产 |

---

## Open uncertainties

1. **`atomic-vec2u-min-max` 是否已在 Chrome 稳定版默认可用**：规范已合入、Dawn 三后端已实现 [S3][S12]，但 Chrome "What's New in WebGPU" 索引（至 155-156）没有对应条目 [S13]。需在真机 `adapter.features.has('atomic-vec2u-min-max')` 验证。
2. **bindless 发布时间**：Chrome 仅 flag 后实验 tier 1；Khronos 说"please be patient"[S8][S10]。Safari/Firefox 无信息。
3. **MDI 是否会标准化**：#2315/#5175 open，但 Chrome 实验特性自 131 起未推进 [S5][S6]。
4. **Safari / Firefox 对 `indirect-first-instance`、`subgroups`、`primitive-index`、`transient attachments`、immediates 的支持矩阵**未逐一核实（Khronos 幻灯片称 subgroups 在 FF/Safari "support unconfirmed"[S10]）。
5. **实际 adapter limits 分布**（多少设备给出 >8 storage buffer、>4 storage texture、>128 MiB binding）未查；本建议按规范默认值设计。
6. **Dawn indirect 校验 pass 的真实开销**：机制已确认 [S14]，没有找到量化数据；需要 skeleton 里用 timestamp-query 实测"N 个 drawIndirect vs 1 个 cluster-instanced drawIndirect"。
7. **cluster-instanced 非索引绘制丢失 post-transform cache 的代价**在 Web 端各 GPU 上的实测数据未找到。
8. **蒙皮/morph 角色进入 cluster 管线**（compute 预蒙皮后重建 cluster 包围盒）的成本未调研，留给"骨骼动画"ticket。
9. Frostbite GDC 2017 只读了 SlideShare 转写稿，未看视频；Wihlidal GDC 2016、Karis TAA 2014、Jimenez bloom 2014 未取原文，仅作谱系引用。

---

## Sources

- [S1] Y. O'Donnell, "FrameGraph: Extensible Rendering Architecture in Frostbite", GDC 2017 — slides: https://www.slideshare.net/DICEStudio/framegraph-extensible-rendering-architecture-in-frostbite
- [S2] GDC Vault 同讲座：https://www.gdcvault.com/play/1024612/FrameGraph-Extensible-Rendering-Architecture-in
- [S3] WebGPU 规范（Editor's Draft 源 `index.bs`，gpuweb/gpuweb main）：https://gpuweb.github.io/gpuweb/ —— `GPUFeatureName` 枚举、limits 表、§Resource Usages / Synchronization（usage scope）、`indirect-first-instance` 校验、`POSTV1(multithreading|multi-queue)` 注释；WGSL：https://gpuweb.github.io/gpuweb/wgsl/
- [S5] Chrome, "What's New in WebGPU (Chrome 131)" — Experimental support for multi-draw indirect：https://developer.chrome.com/blog/new-in-webgpu-131
- [S6] gpuweb issues：#2315 https://github.com/gpuweb/gpuweb/issues/2315 （open, Milestone 2）；#5175 https://github.com/gpuweb/gpuweb/issues/5175 （open, Milestone 3）；#4349 https://github.com/gpuweb/gpuweb/issues/4349 （closed, not_planned）
- [S7] wgpu WebGPU 后端 `multi_draw_indirect` / `multi_draw_indirect_count`：https://github.com/gfx-rs/wgpu/blob/trunk/wgpu/src/backend/webgpu.rs
- [S8] B. Jones (Toji), "WebGPU bindless"（2026-10-06）：https://toji.dev/2026/10/06/webgpu-bindless.html ；Chrome 155-156 横幅：https://developer.chrome.com/blog/new-in-webgpu-155-156
- [S9] gpuweb 提案目录（bindless.md Draft、sized-binding-arrays.md Draft、README 状态定义）：https://github.com/gpuweb/gpuweb/tree/main/proposals
- [S10] Khronos, "WebGL & WebGPU BOF", SIGGRAPH 2026（khr.io/web26b）：https://www.khronos.org/developers/linkto/webgl-and-webgpu-sigg26
- [S11] gpuweb 提案 atomic-64-min-max.md（Merged）：https://github.com/gpuweb/gpuweb/blob/main/proposals/atomic-64-min-max.md
- [S12] Dawn 提交：Vulkan 实验实现 https://dawn.googlesource.com/dawn/+/f8bb650b474fcec02e883472cf4e31abb5f02dcc ；Metal https://dawn.googlesource.com/dawn/+/b620b2fe514a5ee2e6a2d924fd998c514019da87 ；DX12 https://dawn.googlesource.com/dawn/+/e2f0828f7c6919dba0521a47c19fc44df88dbadc
- [S13] Chrome "What's New in WebGPU" 索引：https://developer.chrome.com/docs/web-platform/webgpu/news ；147-148：https://developer.chrome.com/blog/new-in-webgpu-147-148
- [S14] Dawn `IndirectDrawValidationEncoder.cpp`：https://dawn.googlesource.com/dawn/+/refs/heads/main/src/dawn/native/IndirectDrawValidationEncoder.cpp ；Mozilla bug 1786566：https://bugzilla.mozilla.org/show_bug.cgi?id=1786566
- [S15] Bevy PR #22144 "Replace `RenderGraph` with systems"：https://github.com/bevyengine/bevy/pull/22144 ；[S15b] PR #24957 "Fix parallel render graph"：https://github.com/bevyengine/bevy/pull/24957
- [S16] Bevy `gpu_preprocessing.rs`（`GpuPreprocessingSupport`、`IndirectBatchSet`）：https://github.com/bevyengine/bevy/blob/main/crates/bevy_render/src/batching/gpu_preprocessing.rs
- [S17] Bevy `occlusion_culling/mod.rs`：https://github.com/bevyengine/bevy/blob/main/crates/bevy_render/src/occlusion_culling/mod.rs
- [S18] Bevy `meshlet/mod.rs`（MeshletPlugin 文档）：https://github.com/bevyengine/bevy/blob/main/crates/bevy_pbr/src/meshlet/mod.rs
- [S19] Bevy `visibility_buffer_hardware_raster.wesl` 与 `visibility_buffer_raster_node.rs`：https://github.com/bevyengine/bevy/tree/main/crates/bevy_pbr/src/meshlet
- [S20] jms55（Bevy meshlet 作者博客）, "Virtual Geometry in Bevy 0.15"：https://jms55.github.io/posts/2024-11-14-virtual-geometry-bevy-0-15/
- [S21] Bevy `ssao/mod.rs`：https://github.com/bevyengine/bevy/blob/main/crates/bevy_pbr/src/ssao/mod.rs
- [S22] Bevy issue #16584 "Too many textures in mesh pipeline view layout"：https://github.com/bevyengine/bevy/issues/16584
- [S23] U. Haar, S. Aaltonen, "GPU-Driven Rendering Pipelines", SIGGRAPH 2015 Advances：https://advances.realtimerendering.com/s2015/aaltonenhaar_siggraph2015_combined_final_footer_220dpi.pdf
- [S24] B. Karis et al., "Nanite: A Deep Dive", SIGGRAPH 2021 Advances：https://advances.realtimerendering.com/s2021/Karis_Nanite_SIGGRAPH_Advances_2021_final.pdf
- [S25] C. Burns, W. Hunt, "The Visibility Buffer: A Cache-Friendly Approach to Deferred Shading", JCGT 2013：https://jcgt.org/published/0002/02/04/
- [S26] ConfettiFX The Forge（Triangle Visibility Buffer）：https://github.com/ConfettiFX/The-Forge
- [S27] Scthe/nanite-webgpu README：https://github.com/Scthe/nanite-webgpu
- [S28] three-virtual-geometry README：https://github.com/elad12390/three-virtual-geometry
- [S29] VTK 9.4 release notes, WebGPU occlusion culler：https://docs.vtk.org/en/latest/release_details/9.4/webgpu-occlusion-culler.html
- [S30] PlayCanvas, Indirect Drawing：https://developer.playcanvas.com/user-manual/graphics/advanced-rendering/indirect-drawing/
- [S31] three.js `WebGPUBackend.js`（循环 drawIndexedIndirect）：https://github.com/mrdoob/three.js/blob/dev/src/renderers/webgpu/WebGPUBackend.js
- [S32] three.js r187（2026-10-30）`examples/jsm/tsl/display/` 与 `examples/jsm/lighting/`：https://github.com/mrdoob/three.js/tree/dev/examples/jsm/tsl/display
- [S33] three.js `ClusteredLighting.js`：https://github.com/mrdoob/three.js/blob/dev/examples/jsm/lighting/ClusteredLighting.js
- [S34] three.js `CSMShadowNode.js`：https://github.com/mrdoob/three.js/blob/dev/examples/jsm/csm/CSMShadowNode.js
- [S35] Babylon.js 论坛 "Frame Graph v1.0 is now live"：https://forum.babylonjs.com/t/frame-graph-v1-0-is-now-live/62163
- [S36] `@babylonjs/core@9.18.0` `FrameGraph/frameGraph.d.ts`：https://cdn.jsdelivr.net/npm/@babylonjs/core@9.18.0/FrameGraph/frameGraph.d.ts
- [S37] Babylon.js, WebGPU Snapshot Rendering：https://doc.babylonjs.com/setup/support/webGPU/webGPUOptimization/webGPUSnapshotRendering
- [S38] Filament, FrameGraph notes：https://google.github.io/filament/notes/framegraph.html
- [S39] toji/webgpu-clustered-shading：https://github.com/toji/webgpu-clustered-shading
- [S40] O. Olsson, M. Billeter, U. Assarsson, "Clustered Deferred and Forward Shading", HPG 2012：https://www.cse.chalmers.se/~uffe/clustered_shading_preprint.pdf
- [S41] Trillion3D issue #815（WebGPU 虚拟阴影页，2026-09-26）：https://github.com/pasquelin/Trillion3D/issues/815
- [S42] Unreal Engine, Virtual Shadow Maps：https://dev.epicgames.com/documentation/en-us/unreal-engine/virtual-shadow-maps-in-unreal-engine
- [S43] J. Jimenez et al., "Practical Real-Time Strategies for Accurate Indirect Occlusion", 2016：https://www.activision.com/cdn/research/Practical_Real_Time_Strategies_for_Accurate_Indirect_Occlusion_NEW%20VERSION_COLOR.pdf
- [S44] G. Wihlidal, "Optimizing the Graphics Pipeline with Compute", GDC 2016：https://www.gdcvault.com/play/1023109/Optimizing-the-Graphics-Pipeline-With
- [S45] gpuweb 提案 transient-attachments.md（Merged）：https://github.com/gpuweb/gpuweb/blob/main/proposals/transient-attachments.md
- [S46] WebGPU Samples：https://webgpu.github.io/webgpu-samples/
