# 精灵绘制：Sprite Pool 加 CPU 排序、GPU 保序剔除，绘制流只在 Draw Bucket 变化和 Sorted Draw 处切段

> **Note:** Sort Group 与 Sorted Draw 没有实现：Sort Key 里留给组内次序的 8 位恒为 0，2D 路径只画 Sprite Pool。

所有 Sprite（包括由瓦片地图和文字展开出来的瓦片与字形）在 GPU 上放进一个 Sprite Pool，每个要画的矩形一条记录：世界变换、Texture Handle、UV 矩形、颜色、尺寸与锚点、Material 槽位和标志位。一个 Entity 在生命周期内占同一段槽位，槽位由 Extract 里的 Pinned System 根据 Lifecycle Message 分配和回收，记录按 ECS 的脏 Chunk 增量上传，机制与 Instance Pool 相同，但两者是不同的存储，记录形状也不同。纹理通过 Texture Handle 引用，与 3D 共用纹理页和 texture table（ADR-0014）；一层里可以打包多张图，所以 texture table 的表项除了页组、层、sampler 种类，还带一个 UV 矩形。逐精灵的 tint 和 UV 矩形放在 Sprite Pool 记录里，不进 Material；Sprite 默认引用引擎自带的 `icicle.unlit` Material。

排序在 CPU 上做，剔除在 GPU 上做。Extract 维护一份按 Sort Key 排好的槽位序列：只有 Sort Key 变了的条目才重新插入，变动量大时整体做一次基数排序；序列变了才上传。每个 2D View 的剔除是一个 compute Render Feature：按排好的顺序逐条做视锥和可见性掩码测试，再用前缀和做保序压缩，得到这个 View 的可见序列和 indirect 参数。压缩不改变相对顺序，所以一次排序可以供所有 View 共用，剔除也不会破坏画家顺序。

Sprite 由一个专门的 2D Material Pass 绘制：入口着色器用 vertex pulling 读 Sprite Pool，按记录里的 Material 槽位从 Material Table 取参数，调用 Shading Model 的函数（`SurfaceInput` 的法线朝向相机）。Draw Bucket 照常由 Material Pass、Shading Model 和 Render State 决定（ADR-0014）。普通混合和叠加混合共用一个预乘 alpha 的 Render State：叠加混合在着色器里把输出 alpha 写成 0，所以两者可以交错出现在一次 draw 里。CPU 排序时顺带算出排好序列中"Draw Bucket 相同的连续段"，GPU 剔除时把每段的可见范围写进该段的 indirect 参数；被剔空的段照样发出，只是实例数为 0。不经 Sprite Pool 绘制的内容（自定义 2D 网格、Spine、Live2D、按 2D 排序的 3D 物体）是 Sorted Draw，它们在自己的 Sort Key 位置再切一刀。于是一个 2D View 的 draw 数等于连续段数加 Sorted Draw 数，与 Sprite 数量无关；全部 Sprite 都用默认 Material 时，整个透明 2D 绘制就是一次 `drawIndirect`。Capability Tier 的差别与 3D 相同：T1 把段基址写进 `firstInstance`，T0 用动态 uniform offset 传基址。

## Considered Options

- **GPU 上做剔除加基数排序**（2D 研究的建议）：骨架不采用，保留为替换排序 Render Feature 的后续优化。业界没有任何一家引擎这样画精灵，WebGPU 上的成本（无 subgroup 的 Firefox、集显、10⁵ 级元素）也没有实测数据；而 Sort Key 与相机无关，静态内容不需要每帧排序，增量的 CPU 排序在常见场景里很便宜，排错时也看得见。还有一点：GPU 排序后 CPU 不知道连续段有几个，draw 数只能取上限。等基准测试显示 CPU 排序在 Step 里超过约 1 ms，再换成 GPU 版本，"排好序的槽位序列加连续段表"这一契约不变。
- **CPU 剔除加排序、按图集合批（Bevy、Godot）**：拒绝。合批随纹理切换打断，CPU 每帧要遍历全部可见精灵并写实例数据；有了纹理页和保序 GPU 剔除，CPU 每帧只做增量排序，实例数据常驻 GPU。
- **Sprite 进 Instance Pool**：拒绝。Instance Pool 的记录为网格设计（包围球、Cluster 范围），塞进 Sprite 字段要么浪费、要么变成联合体，剔除内核也不同。代价是有两个槽位空间，拾取 ID 要用最高位区分来自哪个 Pool。
- **按 Draw Bucket 分桶、每桶一次 draw（3D 的做法）**：拒绝。2D 的画家顺序要求按 Sort Key 交错绘制，分桶会破坏顺序。只在排好序列里相邻两项落在不同 Draw Bucket 时才切段，代价是 Material 交错得越碎，draw 越多。
- **per-instance vertex buffer 回退（Godot 4.6 在老移动 GPU 上的做法）**：不做。它是为 compatibility mode 和顶点阶段没有 storage buffer 的设备准备的，而 ADR-0004 已经不支持 compatibility mode，T0、T1 的默认 limits 在顶点阶段都有 storage buffer。若以后实测发现顶点 buffer 取数更快，可以让剔除 Pass 把可见记录写进一个同时带 VERTEX 用途的 buffer，作为替换 Render Feature 加入。
- **瓦片地图按块用着色器查表绘制（Bevy TilemapChunk）**：不作为首选。按块绘制时整块只能有一个 Sort Key，俯视游戏里需要和角色按 y 交错的瓦片层无法表达；瓦片展开成 Sprite Pool 记录后与精灵同一条路径。大块静态地图的查表绘制以后作为替换 Render Feature 加入，只用于不需要交错的层。

## Consequences

- Sprite Pool 的记录形状是固定的。想给精灵加自定义着色，写一个 Shading Model 和 Material 即可；需要自定义逐实例数据或自定义几何的内容只能做成 Sorted Draw，每多一个与精灵交错的 Sorted Draw，就多两次 draw。
- 一个 Entity 可以占多个连续槽位（文字的字形、瓦片块的瓦片），数量变化时整段重新分配。
- 不透明（alpha 测试）Sprite 以后进单独的不透明 2D Pass，深度取它在排好序列里的名次，而不是 z；这样深度和画家顺序永远一致，透明 Sprite 再以只读深度画在后面。
- 纹理页里的子矩形不能用硬件的 repeat 寻址，九宫格和平铺要在着色器里对矩形取模；用 linear 采样或 mipmap 的图集需要边缘外扩，这由资产管线负责。
