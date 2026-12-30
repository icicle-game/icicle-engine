# 3D 主 Render Path：clustered forward+ 加 prepass，以 Cluster 为绘制单位

> **Note:** 纹理按尺寸档分组已被 [ADR-0083](0083-texture-page-cache-and-streaming.md) 取代；visibility buffer 已由 [ADR-0052](0052-virtual-geometry-cluster-dag-hzb-and-visibility-buffer.md) 实现为 `icicle.visibilityBuffer`。

默认的 3D Render Path 是 clustered forward+：先做一遍写 depth、法线和实例 ID 的 prepass，再做 `depthCompare: "equal"` 的前向不透明 pass，每个 Shading Model 在片元着色器里自己算光照。三个 Capability Tier 都跑这条 Render Path，区别只在 indirect draw 的发法。visibility buffer 不做默认路径，留作以后的另一条 Render Path。

GPU 上的数据按"与 Render Path 无关"组织，两条路径共用：

- 所有网格放在一个 Geometry Pool 里，按偏移引用，顶点着色器自己从 storage buffer 取顶点（vertex pulling）；位置和其余属性分成两路存，prepass 和阴影只读位置。
- 网格切成最多 128 个三角形的 Cluster。Cluster 是绘制单位：一次 `drawIndirect` 的 `instanceCount` 等于这个 Draw Bucket 的可见 Cluster 数，顶点着色器用 `instance_index` 找 Cluster，用 `vertex_index / 3` 找三角形，超出的三角形输出退化三角形。这样没有 multi-draw-indirect 也能做到每个 Draw Bucket 一次 draw，draw 数随 Shading Model × 渲染状态增长，和网格种类、物体数量都无关。
- 每个可渲染实例在 Instance Pool 里占一个生命周期内不变的槽位。
- 材质参数放在按 Shading Model 分区的 storage buffer 里，纹理通过 Texture Handle 间接引用。T1 把纹理放进按 (格式, 尺寸档) 分组的 `texture_2d_array` 页，Draw Bucket 的键因此只剩 Shading Model 和渲染状态，不含具体纹理。T2 的 resource table 发布后，句柄改成表槽，材质的写法不变。
- 网格形变（蒙皮、morph target）在剔除之前由 compute 写进该实例在 Geometry Pool 里的专属顶点区；光栅 Pass 只读形变后的位置，所以 prepass、不透明、阴影各级和描边可以复用一次形变的结果。

Capability Tier 只改变 indirect draw 的发法：

- **T1**：每个 Draw Bucket 一次 `drawIndirect`，Cluster 列表的基址写进 `firstInstance`。
- **T0**：基址改用动态 uniform offset 传入，`firstInstance` 恒为 0。
- **T2**：用 multi-draw-indirect 把同一 pipeline 的多个 Draw Bucket 合成一次调用。

## Considered Options

- **visibility buffer 加 compute 材质分类，按 Shading Model 分 bin 解算**（二次元研究推荐）：这次不当默认路径，但保留成以后的另一条 Render Path。它在 T1 上并非做不到：有了 Texture Handle，解算 bin 也能只按 Shading Model 分，所以"必须先有 bindless"这条反对理由不成立。真正的代价是另外几项。属性必须在解算时重建，要算重心坐标和解析导数；材质级的顶点形变必须在解算时逐位复现，描边外扩就做不到。MSAA 很难做。WebGPU 上也没有可参考的公开实现。而它的收益（密集小三角形下的 quad 效率）要等 Cluster 剔除和 LOD 成熟才拿得到。toon 需要的原始 NdotL 和阴影项、描边、半透明，在 forward+ 里都能直接拿到。
- **传统 G-buffer deferred**：拒绝。默认 `maxColorAttachmentBytesPerSample` 只有 32，放不下 PBR 和 toon 两套参数，toon 也会被迫拿到已经乘好阴影的光照。
- **每个 (网格, 材质) 一次 `drawIndexedIndirect`**：拒绝作为主路径。没有 MDI 时 CPU 要逐个编码，draw 数随网格种类增长。代价是 Cluster 绘制不走索引，拿不到 post-transform cache，每个三角形要跑 3 次顶点着色器，还有末尾 Cluster 的退化三角形。形变已经提前在 compute 里做完，顶点着色器只做取数和变换，所以这笔代价可以接受。
- **每个材质一个 bind group**：拒绝。Draw Bucket 数会随材质数量增长。代价是每次纹理采样多一次间接寻址，而且同一页里的纹理必须同尺寸、同格式。

## Consequences

- 想写新 Shading Model 的人，要把着色写成"表面采样 + 逐光源分量（方向、颜色、可见性分开给出）→ 颜色"的函数，不能只写一段只能在片元着色器里用的代码，这样以后的 visibility buffer Render Path 才能在 compute 解算里调用同一个函数。
- prepass 与不透明 pass 依赖深度相等。凡是在顶点阶段改位置的材质，两个 pass 都必须用同一份代码，并把位置输出标为 `@invariant`。
- 两条 Render Path 必须发布同一组 Published Resource（深度、法线、实例 ID、HDR 场景颜色、剔除结果等），二次元、2D 和 agent 拾取用的 Render Feature 才能不分路径地工作。
- Instance Pool 的槽位必须在实例的整个生命周期里保持不变（ID 缓冲、上一帧变换和两阶段遮挡剔除都依赖它），所以 ECS 侧不能把 GPU 槽位直接等同于 chunk 行号。
