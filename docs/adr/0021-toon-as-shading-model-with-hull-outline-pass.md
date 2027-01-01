# 二次元渲染不是第二条管线：Toon 是一个 Shading Model，描边是向 Shading Model 要钩子的 Material Pass，逐实例数据走 Instance Schema，色调映射不按材质区分

> **Note:** Instance Schema、`icicle.ToonInstance`、`icicle.ToonFace` 和 `icicle.ToonLight` 没有实现。下文的屏幕空间线（Screen-space Line，`icicle.lines`）也没有，现在只有外轮廓。

二次元渲染没有自己的 Render Path，也没有自己的渲染器。卡通着色是引擎自带的 Shading Model `icicle.toon`，和 `icicle.pbr` 在同一个 View、同一个 `icicle.opaque` Material Pass 里按 Draw Bucket 绘制。它的 Material Schema 在 v1 就一次定全，是 VRM 的 MToon 1.0 超集：字段名和默认值与 `VRMC_materials_mtoon` 1.0 逐字一致，引擎扩展（ramp 贴图、接收阴影系数、顶点色用法、脸部阈值图）作为额外字段放在同一个 schema 里。实现可以分批落地，还没求值的字段照样能存、能校验，schema 描述里标明"尚未求值"，写入非默认值时给出一次警告。`icicle.toon` 不声明 Shading Model 开关，所有可选效果都靠数据分支（句柄为 0 就不采样、系数为 0 就跳过），所以每个 Material Pass × Render State 只多出一个 toon Draw Bucket。MToon 的各项都能放进 ADR-0014 的四个函数：明暗分界（linearstep 或 ramp）和阴影在 `direct` 里逐光源计算；`giEqualizationFactor` 在 `indirect` 里对上、下方向调用 `irradiance`；自发光和 MatCap 在 `resolve` 里加；参数化 rim 的 `rimLightingMixFactor` 对光照是线性的，所以拆进 `direct`、`indirect`、`resolve` 三处累加，契约不用改。UV 动画在 `surface` 里读引擎模块 `icicle::frame` 的时间，这个时间是各次 Step 的 `dt` 之和，不是挂钟时间，所以 Headless run 的截图可以复现。

外轮廓用 Hull Outline 画：`icicle.outline` 是一个新的 Material Pass，同时也是排在 `icicle.opaque` 之后的 Render Feature。它复用 `icicle.drawBuckets` 里的可见集合和 Geometry Pool 里形变后的顶点，固定剔除正面（不管 Material 是否双面），深度测试用 less-equal 并写深度，输出写进 `icicle.sceneColor` 和 `icicle.sceneId`。外扩方向用网格的 Outline Normal，网格没有时退回普通法线。这个 Pass 不认识 Toon：它规定 Shading Model 可以实现两个可选函数，`outline_extent(params, vertex)` 在顶点阶段给出宽度和宽度的度量（米，或屏幕高度的比例），`outline_color(surface, lit, v)` 在片元阶段给出颜色；另外在 TS 里给一个参加谓词，打包 Material 时用它判断这个 Material 是否进入描边的 Draw Bucket。实现了这两个函数的 Shading Model，无论是引擎的还是第三方的，都会被画上描边。对 `icicle.toon` 来说，参加条件是 `outlineWidthMode` 不为 `none` 且 `outlineWidthFactor > 0`。片元阶段照常跑 `surface` 和整个光源循环，所以 `outlineLightingMixFactor` 能拿到真实的光照结果。场景和内线用的 Screen-space Line 是另一个 Render Feature（`icicle.lines`，不进骨架），它只读 `icicle.sceneDepth`、`icicle.sceneNormal`、`icicle.sceneId` 这几个 Published Resource。

角色专用的数据如果不属于 Material、而是属于某个实例，就由 Shading Model 的 Instance Schema 声明。比如 SDF 脸部阴影要用的头部前向和右向，以及角色专用的光向覆盖。Instance Schema 用的字段类型与 Material Schema 相同，同时指定一个源 Component。Extract 把带这个 Component 的实例的值按脏 Chunk 拷进一张共享的、按字解码的 GPU 表；Instance Pool 的每条记录只多一个 u32 偏移，0 表示没有。引擎生成一个解码模块，Shading Model 在 `surface` 里用 `SurfaceInput` 带来的实例槽位读出这些值。`icicle.toon` 的源 Component 是派生的 `icicle.ToonInstance`（世界空间的脸部前向和右向、光向覆盖及其权重），由一个可替换的 System 在 Transform 传播之后，从作者写的 `icicle.ToonFace`（头部引用加头部局部坐标里的两个轴）和 `icicle.ToonLight` 算出来。

色调映射对整个 View 只用一个算子，不按 Material 或 Shading Model 区分。默认算子是 Khronos PBR Neutral，它在压缩起点（约 0.76）以下是恒等映射，曝光之后低于这个值的美术指定颜色会原样输出；测试会守住这一点。

## Considered Options

- **Toon 作为独立的 Render Path 或单独的渲染器**：拒绝。业界做 3A 二次元的团队都是一条管线、按材质换光照模型。拆开之后，PBR 和 toon 物体在同一帧里就要在两条路径之间合成深度、阴影和半透明排序。
- **Toon 吃 PBR 的光照结果再做后处理**：拒绝。阴影会被预先乘进光照，阴影区就只能变黑，出不来美术指定的阴影色。
- **Material Schema 只放骨架用到的字段，以后逐步加**：拒绝。按 ADR-0014，布局变化要升版本并写迁移函数，每加一组 MToon 特性就要迁移一次；而且 VRM 导入从第一天起就会丢字段。代价是 Material 记录从一开始就有大约 13 个字（208 字节），片元着色器解码的开销留给 timestamp-query 实测。
- **描边只用屏幕空间后处理**：不作为外轮廓的主方案。线宽随分辨率变化，美术没法逐顶点控制，也读不到 MToon 的描边宽度贴图和颜色。屏幕空间线保留下来负责场景和内线。
- **只给 Toon 用的描边 Pass**：拒绝。第三方的二次元 Shading Model 就得重写一遍描边。用"Material Pass 要求的可选函数加参加谓词"这个形式，任何模型都能参加，运行时也没有额外开销。
- **hull 描边写进 prepass**：拒绝。外扩只属于描边这一遍，写进 prepass 的话，深度相等测试和法线都会被外壳污染。
- **逐实例数据放进 Material（每个角色克隆一份 Material，每帧改写）**：拒绝。Material 是共享的资产，不是 gameplay 状态；每帧通过 `materials.update` 改朝向，会让 Material 数量随实例数增长，也会把动画数据藏到 World 之外，agent 看不到。
- **每条 Instance Pool 记录固定带 toon 字段**：拒绝。绝大多数实例不是 toon，这些字段对它们是浪费，第三方模型也加不了自己的字段。
- **把任意 Component 镜像到 GPU，由着色器按 Component id 读取**：拒绝。GPU 上要从实例找回 Entity、Archetype 和 Chunk 行，而这些位置会随 Archetype 迁移变化，正是 ADR-0006 要求 Instance Pool 槽位稳定的原因。
- **按 Material 跳过色调映射**：拒绝。跳过与不跳过的像素相邻时，bloom、以后的 TAA 和 AA 会在边界上留下接缝；色调映射还会被 Material 反向牵着走。PBR Neutral 在常用亮度范围里本来就不改颜色，需要逐像素区分的项目可以按 id 替换 `icicle.tonemap`，通过 `icicle.sceneId` 查到每个像素的 Shading Model。

## Consequences

- ADR-0014 的契约增加三项：顶点输入带 Outline Normal（没有时等于法线）和顶点色；有引擎模块 `icicle::frame`，提供时间和 View 的相机数据（MatCap 要用视空间法线）；Shading Model 可以带 Instance Schema。替换 Shading Model 时，Instance Schema 也必须兼容，规则与 Material Schema 相同。
- 每个 Material Pass 可以声明自己要求的可选 Shading Model 函数和参加谓词，Material Table 头部按谓词的结果记录这个 Material 在这个 Pass 里落入哪个 Draw Bucket，不参加的记为空。
- Hull Outline 会写 `icicle.sceneDepth`，所以这张图的含义是"不透明几何加描边之后的深度"。Screen-space Line 要跳过已经有 Hull Outline 的实例，否则会出双线。描边像素在 `icicle.sceneId` 里属于被描边的实体，点在描边上能拾取到角色。
- 剔除不为描边放大包围球。实例整个在视锥外、只有外壳伸进画面边缘时，那几个像素的描边会缺失，这个代价可以接受。
- Shading Model 可以在 TS 里给出 `outlineReach`，即 `outline_extent` 在米和屏幕高度两种度量下各自的上界。Highlight 用它加上 Mesh 的 AABB，把描边 pass 限定在屏幕上的一块范围里。实现了 `outline_extent` 却没给 `outlineReach` 的 Shading Model，它的 Hull Outline 视为可能伸到屏幕上任何地方。
- 半透明的 toon 等 `icicle.transparent` 落地后再做：`transparentWithZWrite` 成为 Render State 的 `depthWrite` 取值；`renderQueueOffsetNumber` 是 Material 头部里的一个数值，作为排序的第一键，不进 Draw Bucket 键。
