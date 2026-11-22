# 研究：2D 与 3D 并存的引擎架构

> Ticket: #17 · 调研日期：2026-11-22 · 源码版本：Godot `master@67421f3`（2026-11-20）、Bevy `v0.20.1`、spine-runtimes `4.3`（spine-core 4.3.13）、CubismWebFramework `5-r.5`、WebGPU W3C CR（2026-11-16 版）。
> 标记 **[未核实]** 的内容没有一手来源确认；**[二手]** 表示来源是厂商员工的论坛帖或搜索摘要，不是正式文档。

## TL;DR

**问题：2D 是"3D 管线里的正交相机 + 平面网格"，还是独立管线？**
业界三种主流做法，没有一家是"直接拿 3D 管线加正交相机"：

| 引擎 | 场景/数据层 | 渲染层 | 排序 | 光照 |
|---|---|---|---|---|
| Godot 4 | **独立**节点体系（CanvasItem/Node2D vs Node3D），独立 2D/3D 物理 | **独立** canvas 渲染器（`RendererCanvasRender*`），与 `RendererSceneRender` 并列 | 画家算法：CanvasLayer → z_index 桶 → 树序 / y-sort；不用深度排序 | 独立 2D 光（每 item ≤16、每次 render ≤256），1D 阴影图 |
| Unity URP | **共享** GameObject/Transform；2D 物理独立 | **同一 SRP**，但换一个 Renderer（2D Renderer 替代 Universal Renderer） | 全部在 transparent 队列：Sorting Layer → Order in Layer → render queue → 到相机距离/自定义轴 | 独立 2D 光：先把光/影画进低分辨率 light texture，再画物体 |
| Bevy 0.20 | **共享** ECS、共享 3D `Transform`、共享资源/批处理基础设施 | **共享** render app，但 2D 有自己的 core pipeline（`Core2d` schedule）和自己的 phase：`Opaque2d`/`AlphaMask2d`（binned）+ `Transparent2d`（sorted） | sprite 按 `translation.z` 在 `Transparent2d` 排序 | 无内置 2D 光 |

**给 icicle 的建议（GPU-driven ECS 引擎）：走 Bevy 式"共享一切基础设施，2D 只是另一组 phase + 排序规则"，再补上 Godot/Unity 已证明必要的 2D 专属能力。** 具体：

1. **一个 ECS、一个 Transform（3D 仿射，2D 用 z/排序键分层）、一个 render graph、一套 GPU 资源与上传系统。** 2D 不是第二个引擎，而是一组组件（Sprite / Mesh2d / TilemapChunk / Text2d / Spine / Live2D）+ 一组 2D phase。
2. **2D phase 必须以"排序键"而不是深度为主。** 三家都证明 2D 的核心语义是画家顺序（层 / 层内顺序 / y-sort / z）。建议 `Transparent2D` 用 64-bit 排序键 `layer | order | ysort | z | stableId`；完全不透明且无需混合的精灵可走 `Opaque2D`（binned + 深度，从排序键派生深度）减少 overdraw。
3. **精灵 GPU-driven：** 所有精灵共享一个 pipeline、实例数据进 storage buffer、纹理走"同尺寸图集页组成的 texture array"（WebGPU 无 bindless，默认 `maxSampledTexturesPerShaderStage=16`、`maxTextureArrayLayers=256`），compute 做剔除 + 按排序键的 GPU 排序 + 压缩，最后少量 `drawIndirect`。batch 只在 material / blend / array 变化时打断。Bevy 目前仍是 CPU 合批（同图连续才合），Godot 也是 CPU 合批——这里是 icicle 能做得更好的地方。
4. **保留兼容路径：** WebGPU compatibility mode 下 `maxStorageBuffersInVertexStage` 默认 0，实例数据需能退化为 per-instance vertex buffer；Godot 4.6 正是把 2D 实例数据从 storage buffer 改成 VBO，在老移动 GPU 上快 1.1–7×。
5. **2D 光照做成 render graph 里的独立 pass（Unity 式 light texture），不复用 3D 聚簇光照**；另提供"2.5D"选项：带法线贴图的精灵可进 3D 光照路径。
6. **混合：** 3D-in-2D 用"sort as 2D"（按排序键插进 `Transparent2D`，深度只在对象内部有效）或渲染到纹理；2D-in-3D 用 billboard / world-space sprite 材质进 3D transparent phase。多相机按 `order` 合成。
7. **Spine 用 spine-core（渲染无关）+ 自写 WebGPU 渲染器；Live2D 只能做成可选插件，Cubism Core 由游戏开发者自行下载提供，引擎不得捆绑。** 两者都要在文档里写清授权义务（见 §8、§9）。

---

## 1. 三种架构的一手证据

### 1.1 Godot：独立 2D 渲染器 + 独立节点体系

- 2D 与 3D 在 RenderingServer 内是**两套并列的实现**：`servers/rendering/` 下有 `renderer_canvas_cull.*` / `renderer_canvas_render.*`（2D）与 `renderer_scene_cull.*` / `renderer_scene_render.*`（3D）。来源：Godot 源码目录 `servers/rendering/`（master@67421f3）。
- 节点体系分离："CanvasItem is the base for all 2D nodes"；2D 节点由 Viewport 显示，每个 Viewport 有自己的 `World2D`，3D 用 `World3D`。来源：[Canvas layers](https://docs.godotengine.org/en/stable/tutorials/2d/canvas_layers.html)、[Using Viewports](https://docs.godotengine.org/en/stable/tutorials/rendering/viewports.html)。
- **合成顺序**：`RendererViewport` 先 `_draw_3d()`，再按 `(layer, sublayer)` 顺序画所有 canvas layer；只有 Environment 背景设为 `ENV_BG_CANVAS` 时，`canvas_max_layer` 及以下的层才作为 3D 的背景先画。来源：`servers/rendering/renderer_viewport.cpp` L356–L758。
- **排序是纯画家算法**：z_index 范围 `[-4096, 4096]`（`rendering_server_enums.h` L40–41），cull 阶段按 z 分桶（`renderer_canvas_cull.cpp` L198/L465），桶内按树序；`y_sort_enabled` 让 "child nodes with a higher Y position are rendered in front"，且 "Nodes sort relative to each other only if they are on the same z_index"。来源：`doc/classes/CanvasItem.xml` L703–707。
- **单位**：2D 物理默认重力 `980.0`（"pixels per second squared"），3D 为 `9.8`（m/s²）——2D 世界单位就是像素。来源：`doc/classes/ProjectSettings.xml` L2547、L2630。

### 1.2 Unity URP：同一 SRP，换一个 Renderer

- 2D Renderer 是 URP 的一个 Renderer Data 资产，控制 "how 2D lights apply to 2D GameObjects"。"Unity renders 2D objects during the transparent render pass"。来源：[Renderer 2D asset reference (6000.0)](https://docs.unity.com/en-us/engine/6000.0/manual/unity2d/2d-urp/2drenderer-data-overview)。
- 排序规则：Sorting Layer → Order in Layer → material render queue（2D 默认 3000）→ 到相机距离（Orthographic 用到相机平面的距离、Perspective 用到相机点的距离），或 Transparency Sort Mode = Custom Axis（如 `(0,1,0)` 做 top-down y-sort、`(1,1,0)` 做等距）。来源：[Change the sorting order of 2D GameObjects (6000.6)](https://docs.unity.com/en-us/engine/6000.6/manual/unity2d/sprite/sort-sprites/2d-renderer-sorting.md)。
- 3D 物体与 2D 混排：6.2 文档明说 "2D Lighting does not work on or effect 3D Renderers such as the Mesh Renderer"，建议多相机 + Render Texture。来源：[Lights 2D intro (6000.2)](https://docs.unity3d.com/6000.2/Documentation/Manual/urp/Lights-2D-intro.html)。6.6 文档已支持 3D GameObject 接收 2D 光、与精灵同队列排序：Sorting Group 上开 **Sort as 2D**，"if 3D meshes have the same depth, Unity renders them like overlapping 2D sprites instead of intersecting meshes"，代价是 "clears the object's depth information which means you cannot use it with depth-based post-processing"。来源：[3D GameObjects in 2D URP scenes](https://docs.unity.com/en-us/engine/6000.6/manual/unity2d/2d-urp/2d-renderer-urp-features.md)、[Sort 3D GameObjects with 2D sprites](https://docs.unity.com/en-us/engine/6000.6/manual/unity2d/2d-urp/2d-renderer-urp-features/sorting-workflows.md)。支持起点为 6.3 **[二手]**（Unity 论坛 "Rendering 3D as 2D in Unity 6.3 Beta"）。

### 1.3 Bevy 0.20：共享 ECS 与渲染基础设施，2D 独立 core pipeline

- `Camera2d` 组件 `#[require(Camera, Projection::Orthographic(OrthographicProjection::default_2d()), ...)]`，注释 "Enables the 2D render graph for a Camera"。`default_2d()` 的 near 为 `-1000.0`，"so that the camera can still render the scene when using positive z coordinates to order foreground elements"。来源：`crates/bevy_camera/src/components.rs` L8–16、`crates/bevy_camera/src/projection.rs` L767–785。
- 0.20 的 "render graph" 已是 schedule：`CameraRenderGraph::new(Core2d)`，`Core2d` 内 `(main_opaque_pass_2d, main_transparent_pass_2d).chain()`，再 `tonemapping`、`upscaling`。来源：`crates/bevy_core_pipeline/src/core_2d/mod.rs` L21–82。
- phase：`Opaque2d`、`AlphaMask2d` 是 `BinnedPhaseItem`，`Transparent2d` 是 `SortedPhaseItem`（`FloatOrd` 排序键）；2D 也有深度缓冲 `CORE_2D_DEPTH_FORMAT = Depth32Float`。注释："Since 2D meshes presently can't be multidrawn, the batch set key is irrelevant"。来源：同上 L164–166、L279–281。3D 对应 `Opaque3d`/`AlphaMask3d`（binned）/`Transparent3d`（sorted），来源 `core_3d/mod.rs` L173–431。
- `Mesh2d` 与 `Mesh3d` 是**不同组件、不同 material trait、不同 pipeline**（`bevy_sprite_render/src/mesh2d/`），但复用同一 `batch_and_prepare_binned_render_phase` / `batch_and_prepare_sorted_render_phase`。来源：`mesh2d/mesh.rs` L46–119。
- 3D 的 GPU 剔除/间接绘制只在满足 `INDIRECT_FIRST_INSTANCE | IMMEDIATES`、`max_storage_textures_per_shader_stage >= 12`、`max_storage_buffers_per_shader_stage >= 10` 且支持 compute 时启用。来源：`crates/bevy_render/src/batching/gpu_preprocessing.rs` L1563–1578。**这些超过 WebGPU 默认 limits（storage textures 4、storage buffers 8，见 §3），在默认 WebGPU 设备上 Bevy 会退回 CPU 路径。**
- 无内置 2D 光：0.20 全仓库搜不到 `Light2d`/`PointLight2d`。来源：对 `crates/` 的源码检索。

### 1.4 Defold / Cocos Creator（轻量参照）

- Defold：单一 Lua render script，用 material tag 组成 predicate 选择绘制对象；默认脚本**先画 3D model（深度写入开），再画 tile/sprite/particle（混合 + 深度测试），最后切到 GUI 相机画 GUI**；默认正交投影 "suitable for 2D games"；绘制可选 `SORT_FRONT_TO_BACK` / `SORT_NONE`，排序影响合批。来源：[Defold Render manual](https://defold.com/manuals/render/)。
- Cocos Creator 3.8：2D 对象必须挂在 `RenderRoot2D` 下且带 `UITransform`，相机可见性 "there is no difference between 2D rendering objects and 3D renderable nodes"（共用 layer/visibility）。来源：[2D Render](https://docs.cocos.com/creator/3.8/manual/en/2d-object/2d-render/index.html)。合批按节点树顺序，条件：同 material、同 Blend/DepthStencil 状态、同 MeshBuffer、同纹理与 sampler；TiledMap、Spine、DragonBones 走各自内部合批。来源：[2D Render Batching](https://docs.cocos.com/creator/3.8/manual/en/ui-system/components/engine/ui-batch.html)。

**结论**：差异主要在"数据层是否分离"。渲染层上，三家都给 2D 单独的 pass/phase 与排序语义；只有 Godot 把场景数据和物理也完全分开。对 ECS 引擎而言 Bevy 模式最自然，但 Bevy 的 2D 在 GPU-driven 上落后于其 3D。

## 2. 精灵合批与 GPU-driven

### 2.1 现有实现都是 CPU 合批

- **Bevy sprite**：每个 sprite 是 `Transparent2d` 中按 `translation.z` 排序的 transient item；排序后 CPU 遍历，**图片句柄与上一个不同就开新 batch**，实例数据为 `SpriteInstance { i_model_transpose: [Vec4;3], i_color, i_uv_offset_scale }`（80 字节）写入 per-instance vertex buffer，每个 batch 一次 `draw_indexed(0..6, 0, range)`。来源：`crates/bevy_sprite_render/src/render/mod.rs` L362–380、L495–515、L592–620、L832。
- **Godot 4.4+**：4.4 把自动 2D 批处理带到 Forward+/Mobile（GH-92797），"previously only in Compatibility"。来源：[Godot 4.4 release](https://godotengine.org/releases/4.4/)。打断条件（源码）：命令类型变化、lighting 开关变化、blend 与 modulate 变化、纹理变化、MSDF/LCD 文本参数变化、每 item 光源数达上限。来源：`renderer_canvas_render_rd.cpp` L2395–2465；`Batch` 结构 `renderer_canvas_render_rd.h` L516–546。单 batch 上限由 `rendering/2d/batching/item_buffer_size`（默认 16384）控制，来源同文件 L2127。
- **Godot 4.6 回调**：4.4 的批处理在 GPU-bound 老移动设备上反而比 4.3 慢；4.6 "Massively optimize canvas 2D rendering by using vertex buffers"——核心改动是 "switch instance data from a uniform buffer (shader storage buffer object) to a vertex buffer object (VBO)"，测得 1.1–7× 提速。来源：[Godot 4.6 dev 5](https://godotengine.org/article/dev-snapshot-godot-4-6-dev-5/)、[godot#112481](https://github.com/godotengine/godot/pull/112481)（2025-11-14 合并）。
- **Unity**：2023.1a18 起 SpriteRenderer/SpriteShapeRenderer/TilemapRenderer 支持 SRP Batcher；shader 不兼容或 SRP Batcher 关闭时退回 dynamic batching。**[二手]** 来源：Unity 员工在 [SRP Batcher & SpriteRenderer](https://discussions.unity.com/t/srp-batcher-spriterenderer/918871) 论坛帖中的说明。

### 2.2 对 icicle 的含义

- 2D 的透明排序是**强约束**：排序后相邻且状态相同才能合批，所以合批率取决于"纹理是否统一"。把纹理统一成 texture array 后，几乎所有普通精灵可进同一 batch，CPU 只剩"按 material/blend 分段"。
- GPU-driven 路径建议：实例数据常驻 storage buffer（ECS 变更增量上传）→ compute 视锥剔除 → compute 生成排序键并做 GPU radix sort → 按段写 indirect args → 每段一次 `drawIndexedIndirect`。**[未核实]** 没有找到三家引擎中已有该路径的实现，需要原型验证排序成本（10⁵ 量级精灵）。
- WebGPU 约束：indirect args 中 `firstInstance` 必须为 0，除非启用 `"indirect-first-instance"` feature，否则 "the drawIndirect() call will be treated as a no-op"；multi-draw-indirect 不在核心规范中（Chrome 仅以 `chromium-experimental-multi-draw-indirect` 实验提供 **[二手]**）。来源：[WebGPU spec §drawIndirect](https://www.w3.org/TR/webgpu/)；[New in WebGPU 131](https://developer.chrome.com/blog/new-in-webgpu-131)。→ 段数必须少，或在 vertex shader 里用 `instance_index + 段基址`（写进 immediates/uniform）绕开 `firstInstance`。

## 3. 图集、纹理数组与 WebGPU limits

WebGPU 核心默认 limits（W3C CR 2026-11-16）：`maxTextureDimension2D 8192`、`maxTextureArrayLayers 256`、`maxSampledTexturesPerShaderStage 16`、`maxSamplersPerShaderStage 16`、`maxStorageBuffersPerShaderStage 8`、`maxStorageTexturesPerShaderStage 4`、`maxStorageBufferBindingSize 128 MiB`、`maxBufferSize 256 MiB`、`maxBindGroups 4`；`maxStorageBuffersInVertexStage` 核心默认 8、compatibility mode 默认 0。来源：[WebGPU spec, Limits](https://www.w3.org/TR/webgpu/)。

- WebGPU 没有 bindless / binding array，所以"每精灵一张纹理"无法在一个 draw 里采样。可行方案：**同尺寸图集页（如 2048² 或 4096²）组成 `texture_2d_array`**，实例带 `(layer, uvRect)`；默认 ≤256 页，按格式（RGBA8 / BC / ASTC）与 sampler（nearest 像素风 / linear）分几个 array，batch 只在 array 切换时打断。
- Bevy 的 `TilemapChunk` 已采用 array 路线："The index of the tile in the corresponding tileset array texture"，每个 chunk "rendered as a single mesh"。来源：`crates/bevy_sprite_render/src/tilemap_chunk/mod.rs` L51–104。
- Cocos 的 Dynamic Atlas / Auto Atlas 是同一问题的运行时解法：图集化后 "can be batched with other components"。来源：[2D Render Batching](https://docs.cocos.com/creator/3.8/manual/en/ui-system/components/engine/ui-batch.html)。

## 4. Tilemap

- Godot `TileMapLayer.rendering_quadrant_size` 默认 16："A quadrant is a group of tiles to be drawn together on a single canvas item"；**y-sort 时 quadrant 失效**，"tiles are grouped by Y position instead"。来源：`modules/tilemap/doc_classes/TileMapLayer.xml` L320–324。
- Bevy `TilemapChunk`：一个 chunk 一个 mesh，tile 数据（索引、颜色、可见性、朝向）+ tileset array texture。来源：同 §3。
- 建议：静态层用"chunk = 一个 quad 网格 + tile 索引纹理/缓冲"，在 shader 里查 tileset array（一次 draw 一个 chunk，甚至 instanced 所有 chunk）；需要与角色 y-sort 交错的层（等距、俯视墙体）不能整块画，要把 tile 作为普通精灵实例进排序。这和 Godot 的取舍一致。

## 5. 2D 光照与阴影

| | Godot 4 | Unity URP 2D |
|---|---|---|
| 模型 | 前向：每 canvas item 在着色时累加光 | 先把光/影画进 light texture，再画物体时采样 |
| 上限 | `MAX_LIGHTS_PER_ITEM = 16`、`MAX_LIGHTS_PER_RENDER = 256` | `Max Light Render Textures` 默认 4、`Render Scale` 默认 0.5；每个 blend style + sorting layer 一个 global light |
| 阴影 | 每光一行的 1D 阴影图（`R32F`，高 `MAX_LIGHTS_PER_RENDER*2`），对 occluder 做 4 方向渲染；LightOccluder2D 多边形 | Shadow caster 形状画进 shadow texture（`Max Shadow Render Textures` 默认 1） |
| 其它 | CanvasModulate 当环境色；法线/高光贴图经 CanvasTexture；PCF5/PCF13；LightOccluder2D 还生成 2D SDF 供 shader / GPUParticles2D 碰撞 | Blend style（Additive/Multiply/Subtractive + mask 通道）；"2D lighting is not physically-based" |

来源：Godot `renderer_canvas_render_rd.h` L106–109、`renderer_canvas_render_rd.cpp` L965–1000/L552/L1095；[2D lights and shadows](https://docs.godotengine.org/en/stable/tutorials/2d/2d_lights_and_shadows.html)；`ProjectSettings.xml` L2869–2876、`LightOccluder2D.xml` L19–21。Unity：[Renderer 2D asset reference](https://docs.unity.com/en-us/engine/6000.0/manual/unity2d/2d-urp/2drenderer-data-overview)、[Lights 2D intro](https://docs.unity.com/en-us/engine/current/manual/unity2d/2d-urp/2d-index/lights-2d-intro)（"Unity tries to render all the light and shadow textures before it renders any GameObjects"）。

**建议**：Unity 的 light-texture 方案天然是 render graph pass（光/影 pass → 精灵 pass 采样），与"大量精灵 + 少量光"的 GPU-driven 精灵路径解耦，光数不受 per-item 上限限制，优先采用。阴影优先做 occluder → 2D SDF（同时服务粒子碰撞、软阴影、2D GI 扩展），1D 阴影图作为低端回退。**[未核实]** SDF 方案在 WebGPU 上的成本需原型测量。

## 6. 排序与透明

- 三家共同点：2D 默认全在透明/混合路径里画，排序是第一语义（Godot 画家算法；Unity transparent 队列；Bevy sprite 全进 `Transparent2d`）。
- 排序维度需同时支持：层（Godot CanvasLayer / Unity Sorting Layer）→ 层内序（z_index / Order in Layer）→ y-sort 或自定义轴（Godot `y_sort_enabled`、Unity Custom Axis）→ z → 稳定 tie-break。Unity 的 **Sorting Group** 与 Godot 的 "y-sort 父节点下子树作为整体" 都说明需要"组排序"：一个角色的多个部件（含 Spine 部件）作为整体参与外层排序。来源：§1.1、§1.2 引用。
- 建议：排序键在 ECS 中由系统计算（层表 + 组 + 轴投影），作为 64-bit 整数上传；"组"在 GPU 排序时编码为高位前缀，组内用次级键。让 agent 可直接读写/检视排序键，排错成本远低于隐式树序。

## 7. 坐标、单位、像素对齐、物理

- 单位：Godot 2D 以像素为单位（2D 重力 980 px/s²），Unity 以米为单位、精灵用 Pixels Per Unit 换算（Pixel Perfect Camera 的 `Asset Pixels Per Unit` "Set this value to match the Pixels Per Unit values of all the sprites"）。来源：§1.1；[Pixel Perfect Camera reference](https://docs.unity.com/en-us/engine/6000.6/manual/unity2d/2d-urp/2d-pixelperfect/ref.md)。Unity 精灵默认 PPU=100 **[未核实]**（本次未取到导入设置页）。
- 像素对齐两种实现：
  - 顶点/变换吸附：Godot `snap_2d_transforms_to_pixel`、`snap_2d_vertices_to_pixel`（代价是运动不平滑）。来源：`ProjectSettings.xml` L2882–2891。Godot 文档还指出 2D 阴影按视口分辨率计算，像素风需在 shader 里吸附 `LIGHT_VERTEX`/`SHADOW_VERTEX`。来源：[2D lights and shadows](https://docs.godotengine.org/en/stable/tutorials/2d/2d_lights_and_shadows.html)。
  - 低分辨率 RT + 整数放大：Unity `Upscale Render Texture` "Renders the scene to a temporary texture with a resolution that matches Reference Resolution… then upscales"，配合 Crop Frame（Letterbox/Pillarbox/Windowbox）。来源：同上 Unity 页。
- 物理：Godot、Unity 都有独立 2D 物理（Godot 分 2D/3D 物理设置；Unity 2D 物理为独立组件族 **[未核实：本次未取 Unity 物理文档]**）。Bevy 本体无物理。
- 建议：**全引擎统一世界单位 = 米**（与 3D、物理、音频一致），2D 资产带 PPU，提供 Pixel Perfect 相机组件（参考分辨率 + 吸附模式二选一）。2D 物理作为独立模块（2D 刚体/碰撞在 XY 平面），但共享 Transform 与时间步。

## 8. Spine（spine-ts）

- 当前版本：仓库默认分支 `4.3`，`@esotericsoftware/spine-core` 4.3.13；另有 `5.0` 分支（开发中）。spine-ts 模块：`spine-core`、`spine-webgl`、`spine-canvas`、`spine-canvaskit`、`spine-threejs`、`spine-pixi-v7`、`spine-pixi-v8`、`spine-phaser-v3/v4`、`spine-player`、`spine-webcomponents`、`spine-construct3`。来源：GitHub API `EsotericSoftware/spine-runtimes`（`spine-ts/` 目录与 `spine-core/package.json`）。
- WebGPU：官方没有独立 WebGPU 渲染器；`spine-pixi-v8` 通过 PixiJS v8 的 `ExtensionType.WebGPUPipes` 跑在 WebGPU 上。来源：`spine-ts/spine-pixi-v8/src/SpinePipe.ts`。"The generic runtimes handle everything except rendering." 来源：[Spine Runtimes](https://esotericsoftware.com/spine-runtimes)。
- 集成点：`spine-core` 的 `SkeletonRendererCore.render(skeleton, pma, ...)` 遍历 draw order，处理 Region/Mesh/Clipping attachment，产出按纹理与 blend 分段的 `RenderCommand`；`BlendMode { Normal, Additive, Multiply, Screen }`。来源：`spine-core/src/SkeletonRendererCore.ts`、`SlotData.ts` L64。→ icicle 只需写"RenderCommand → 动态顶点缓冲 + 进 Transparent2D 排序"的适配器；同图集、同 blend 的多个骨架可合并到一个 batch。顶点变形在 CPU（spine-core 输出世界坐标顶点），可在 worker 线程并行。
- **授权**：Runtimes License：可集成/派生，条件是 "each user of the Products must obtain their own Spine Editor license"，再分发须附带许可与版权声明。Editor License §2.1 要求集成方持有有效 Editor license、产品 "adds significant and primary functionality"、且不能替代 Spine Editor 编辑骨骼/动画；§2.4 明说 "each user of such an SDK, game toolkit, or software library" 须自行购买 Editor license。Essential/Professional 适用于 12 个月内收入/融资 "less than $500,000 USD"。来源：[Spine Runtimes License](https://esotericsoftware.com/spine-runtimes-license)、[Spine Editor License](https://esotericsoftware.com/spine-editor-license)、`SkeletonRendererCore.ts` 文件头。
  → **含义**：可以把 spine-core 作为依赖放进可选包 `@icicle/spine`（附 Exhibit A），但 icicle 维护者需持有 Editor license，且文档须告知用户自行购买；不能把 spine-core 放进核心包让所有用户被动受约束。

## 9. Live2D Cubism（Web）

- 组成：CubismWebFramework（TypeScript 源码，GitHub 公开，最新 `5-r.5`，2026-04-02）+ Cubism Core（闭源）。"Cubism Core is not published on GitHub"，只随官网 SDK 包下载。来源：[CubismWebFramework](https://github.com/Live2D/CubismWebFramework)、[Cubism SDK for Web manual](https://docs.live2d.com/en/cubism-sdk-manual/cubism-sdk-for-web)。
- 渲染：Framework 定义抽象 `CubismRenderer`（`doDrawModel` 等抽象方法），官方只实现 WebGL（`src/rendering/*_webgl.ts`）。5-r.4 起要求 `WebGL2RenderingContext`，Cubism 5.3 新增的 Blend mode 与 Offscreen 绘制使用 `blitFramebuffer()`。**无 WebGPU 实现**（官方仓库与文档均未提及）。来源：`src/rendering/cubismrenderer.ts` L20–L310、`CHANGELOG.md` L76–96。→ icicle 需自写 `CubismRenderer_WebGPU`：每个模型 = 剪裁蒙版 pass + 可能的 offscreen pass + 合成，作为 render graph 子图，输出当作一个"大精灵"进 `Transparent2D` 排序。不可与普通精灵合批。
- **授权（关键）**：
  - Framework：Live2D Open Software License；Core：Live2D Proprietary Software License。来源：Framework `LICENSE.md`。
  - Release License："All business users must obtain a Cubism SDK Release License"，business 指最近财年营收超过 1000 万日元的主体。来源：同上 `LICENSE.md`。官网另说明个人与小规模事业者豁免，**Expandable Application**（"any work having significant expandability"）需 Live2D 审核与特别协议。来源：[Live2D SDK License](https://www.live2d.com/en/sdk/license/)。
  - Core 再分发：仅限 `RedistributableFiles.txt` 所列文件，且只能 "as a part of the Derivative Works and Output Files of the Customer"（§5.1）；不得 "distribute or disclose all or part of this Software, or bundle the same with the Derivative Work"（§6.2）；替客户做需要该软件的工作的第三方 "must obtain its own license directly from Live2D"（§6.5）；禁止与竞争中间件一起使用（§6.8）。来源：[Proprietary Software License v2.1（2025-02-03）](https://www.live2d.com/eula/live2d-proprietary-software-license-agreement_en.html)。
  - Framework 修改：§2.1 授予 "use, copy, show, demonstrate and alter the Software"，但 §5.1 写 "Except as expressly permitted… may not modify, port, adapt, or translate the Software"，二者存在张力。来源：[Open Software License v1.4（2025-02-03）](https://www.live2d.com/eula/live2d-open-software-license-agreement_en.html)。
  → **含义**：引擎（尤其是开源、面向第三方开发者分发的引擎）**不能捆绑 Cubism Core**；只能提供 `@icicle/live2d` 适配层，运行时由游戏开发者注入其从官网下载的 Core。"把 Framework 移植到 WebGPU 渲染器"是否算允许的 alter，需向 Live2D 书面确认。

## 10. 2D 与 3D 混合

- **3D in 2D**：
  - Godot：SubViewport 作为 render target，`get_texture()` 得 ViewportTexture 贴到 sprite 上。来源：[Using Viewports](https://docs.godotengine.org/en/stable/tutorials/rendering/viewports.html)。
  - Unity 6.3+：Sort as 2D 把 3D mesh 插入 2D 排序队列并可接收 2D 光，但清除深度信息。来源：§1.2。
- **2D in 3D**：Godot `Sprite3D`（SpriteBase3D `billboard` 模式；注意开阴影时 billboard 朝向在多相机下未定义）。来源：`doc/classes/SpriteBase3D.xml` L59–61。Godot 合成顺序默认"3D 在下、canvas 在上"（§1.1）。Defold 默认"3D → 2D → GUI"三段（§1.4）。
- **建议**：
  1. 相机/视图是 ECS 实体，带 `order` 与目标纹理，render graph 按 order 合成（Bevy/Godot/Defold 均为此模式）。
  2. 3D-in-2D 两条路：(a) "Sort as 2D"——3D 物体获得 2D 排序键进 `Transparent2D`，每个物体内部用深度（按物体清/偏移深度范围）；(b) 渲染到纹理再当精灵。(a) 适合少量角色模型（如 2D 背景中的 3D 角色），(b) 适合复杂 3D 场景嵌入。
  3. 2D-in-3D：sprite/billboard 是 3D 材质的一种（进 3D Opaque/AlphaMask/Transparent phase，参与 3D 深度与光照），不是 2D phase 的物体。world-space UI 同理。
  4. 二次元常见"3D 场景 + 2D 立绘（Spine/Live2D）+ UI"：立绘走 2D overlay 视图（独立 order），不要硬塞进 3D 深度。

## 11. 对 icicle 架构的具体落点（汇总）

```
ECS: Transform(3D) ─┬─ Sprite / Mesh2d / TilemapChunk / Text2d / SpineSkeleton / Live2DModel  → 2D extract
                    └─ Mesh3d / Billboard / ...                                                 → 3D extract
Render graph (per View, ordered):
  View2D: [2D light/shadow passes] → Opaque2D(binned, depth) → Transparent2D(GPU-sorted key) → post
  View3D: 3D GPU-driven passes ... → Transparent3D → post
  Composite by view.order
```

- 共享：ECS、Transform、资源/上传、render graph、材质系统骨架、GPU 剔除与 indirect 基础设施、后处理。
- 2D 专属：排序键系统、2D phase、texture-array 图集、2D 光照 pass、pixel-perfect 相机、tilemap chunk、2D 物理模块、Spine/Live2D 适配器。

## Open uncertainties

1. **GPU 排序成本**：10⁵ 级精灵每帧 GPU radix sort + indirect 在 WebGPU（含集显/移动）上是否优于 CPU 排序 + 分段合批，无一手数据，需原型。三家引擎均未实现 GPU 排序精灵路径。
2. **WebGPU compatibility mode 的覆盖目标**：若要支持 compat（`maxStorageBuffersInVertexStage=0`），GPU-driven 精灵需 vertex-buffer 回退；是否把 compat 列为目标平台需决策。
3. **multi-draw-indirect / bindless 的标准化时间**：未找到 2026 年的官方进展；`indirect-first-instance` 也是可选 feature，设计须在无这些特性时成立。
4. **Live2D 授权**：Open Software License §2.1 与 §5.1 对"修改/移植 Framework"的冲突；开源引擎提供 Live2D 适配层是否落入 "Expandable Application" 或需要额外协议——需向 Live2D 书面确认。
5. **Spine 授权对开源引擎的影响**：维护者需持有 Editor license；社区贡献者修改 `@icicle/spine` 是否各自需要 license（Editor License §2.3 暗示需要）——需确认。
6. **Unity "Sort as 2D" 的实现细节**（深度如何清除、是否逐物体清深度）未见一手说明，仅有"clears the object's depth information"。
7. **2D 光照方案的 WebGPU 成本**（light texture 分辨率、SDF 生成）未测量。
8. Unity 精灵默认 PPU=100、Unity 2D 物理细节本次未取到一手文档。
