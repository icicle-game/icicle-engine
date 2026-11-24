# 研究：主流引擎的视口着色 / 调试视图，以及 icicle forward+ 上的最小集合

> 调研日期 2026-11-23。对象：Unity 6（Scene view Draw Modes 与 URP Rendering Debugger）、Unreal Engine 5（View Modes、Nanite 可视化）、Godot 4（`Viewport.DebugDraw` 及其 Forward+ 实现源码）、Blender（Viewport Shading）、Babylon.js（Inspector 与 WebGPU 引擎源码）、three.js（WebGPU 渲染器源码）、UniVRM MToon（调试模式源码）、NVIDIA「Solid Wireframe」白皮书，以及 WebGPU / WGSL 规范（W3C CRD 2026-11-16）。
> 来源以一手资料为主：官方手册、引擎仓库源码（带提交号的永久链接）、W3C 规范。没在一手来源里核对到的标为「未核实」。
> 用途：为视口着色 / 调试视图的决策提供依据，并把每个候选模式对到本仓库 `packages/render` 里具体的 Pass 和着色器。

## TL;DR

1. **各家的共同核心只有六七个模式。** Unity、Unreal、Godot、Blender 都有：**着色（Lit）**、**无光照（Unlit）**、**线框（Wireframe）**、**着色 + 线框**、**仅光照（Lighting Only）**、**法线**、**过度绘制（Overdraw）**。之外的模式（G-buffer 通道、光源复杂度、mip / 纹素密度、LOD 着色、GI 探针）都绑定在各自渲染器的特定功能上。
2. **WebGPU 没有 `polygonMode`，也没有几何着色器**（`GPUPrimitiveState` 只有 topology、stripIndexFormat、frontFace、cullMode、unclippedDepth；着色阶段只有 VERTEX、FRAGMENT、COMPUTE）。three.js 和 Babylon.js 的 WebGPU 后端都把线框改画成 `line-list`。**本仓库可以走更好的路**：Cluster 用不带索引的 `vertex_index` 绘制（ADR-0006），顶点着色器从 `vertex_index % 3` 就知道自己是三角形的第几个角，**不需要几何着色器、不需要去索引化，也不需要 `primitive-index` feature，就能拿到重心坐标**。线框用 NVIDIA「Solid Wireframe」的做法：同一批三角形，片元里用 `fwidth` 画出宽度恒定、抗锯齿的边。
3. **现有架构已经给出三条实现路线，不需要新的 Render Path：**
   - **(A) 入口着色器数据分支**：把模式写进 View uniform 里空着的字（`counts.z`），`icicle.opaque` 和 `icicle.outline` 的入口着色器按它分支。没有新 pipeline，切换时也不用等编译。适用于无光照、仅光照、Cluster 着色和线框底色。
   - **(B) 复用 Draw Bucket 的新 Pass**：`icicle.wireframe` 和 `icicle.overdraw` 各用一个只读位置的 pipeline，把 prepass 的 Draw Bucket 再画一遍。它们复用 `icicle.visibleClusters` 和间接 draw 参数，不碰 cull。
   - **(C) 读 Published Resource 的全屏 Pass**：`icicle.debug_view` 排在 `icicle.tonemap` 之后，读 `icicle.sceneNormal`、`icicle.sceneDepth`、`icicle.sceneId`，或者 overdraw 计数图。适用于法线、深度、实例着色和 overdraw 热图。
4. **推荐的第一批（P0）共 9 个模式**：着色、无光照、仅光照、线框、着色 + 线框、法线、深度、实例着色、过度绘制。第二批（P1）：Cluster / 三角形着色、2D 精灵的过度绘制与线框，以及给 Shading Model 加可选函数 `neutral()`，让 toon 的「仅光照」显示明暗分界。材质通道（Base Color、Roughness、Metallic 等）、mip / 纹素密度、光源复杂度放到 P2 或者不做（理由见 §5）。
5. **模式是渲染侧状态，挂在 View 上**，和 View Override、Highlight 同一类（ADR-0027）：由一个新的 `render.*` 方法设置，不进 World、不影响 World Hash，会出现在 `render.screenshot` 里，agent 和 Editor 用法相同。**不要**用 `render.set_path` 实现：Render Path 被所有用它的 View 共享，多视口时没法逐个视口设置模式。
6. **命名提醒**：GLOSSARY 里已经有 **Debug Draw**（按图层画线，gizmo 用的就是它）。这里的概念要另起名字，建议叫 **View Mode（视图模式）**，避免混淆。

---

## 0. 基线：本仓库现状（与本题相关的部分）

- **Render Path** `icicle.forwardPlus` 的 feature 顺序是：`icicle.cull` → `icicle.shadow` → `icicle.prepass` → `icicle.opaque` → `icicle.outline` → `icicle.tonemap` → `icicle.highlight` → `icicle.debug_draw`（`packages/render/src/forward-plus/forward-plus.ts` 第 457–470 行）。
- **光照现在只是骨架**：一个方向光（太阳）带一级阴影 cascade，加天空 / 地面半球环境光（同文件第 54–64、313–324 行）。ADR-0006 里的 clustered 光源列表**还没有实现**，所以「光源复杂度」「cluster 光源可视化」这类模式目前无从谈起。下文的「Cluster」一律指 **几何 Cluster**（最多 128 个三角形，是绘制单位）。
- **深度是反向 Z**：清成 0，prepass 用 `greater`，opaque 用 `equal`，outline 用 `greater-equal`（第 626–630 行）。opaque 依赖与 prepass 深度逐位相等，靠的是共用的 `vertex()` 和 `@invariant` 的 clip 输出（第 161、187–208 行）。
- **Cluster 绘制不带索引**：每个可见 Cluster 是一个 instance，`vertexCount` 固定为 384（128 个三角形 × 3），`vertex_index / 3` 是三角形号，超出的角折叠成退化三角形（第 115、186–191 行）。
- **prepass** 写三样东西：`icicle.sceneDepth`（depth32float）、`icicle.sceneNormal`（rgba16float，**视空间、插值顶点法线、没有法线贴图**，因为 prepass 不调用 Shading Model 的 `surface`）、`icicle.sceneId`（r32uint，Instance Pool 槽位 + 1）（第 327–347、905–924 行）。
- **opaque 入口着色器**依次调用 `model::surface` → `shade()`（即 `indirect` + `direct(sun)`）→ `model::resolve`（第 361–377 行）。各 Shading Model 的 `Surface` 结构体互不相同（`icicle::pbr`、`icicle::toon`、`icicle::unlit`，见 `shading-models.ts`），所以**入口着色器无法通用地取出「反照率」**。
- **View uniform** 有空字：`counts` 是 `vec4u`，只用了 x（槽位数）和 y（Draw Bucket 数）；`frame` 只用了 x（时间）和 y（宽高比）（第 140–143、674–676 行）。
- **tonemap**（`features/composite.ts`）把 `icicle.sceneColor` 合成到 View 的目标纹理上，可选 Khronos PBR Neutral（压缩起点约 0.76）。**Highlight** 排在 tonemap 之后，是一个读 `icicle.sceneId` 的全屏 Pass，在 setup 里按 View id 读渲染侧状态，状态为空时不加任何 Pass（`extract/highlight.ts`）。
- **2D 路径**（`features/path-2d.ts`）在 `icicle.transparent2d` 里发布 `icicle.sceneColor` 和 `icicle.sceneId`（精灵的 id 带最高位 `0x80000000`），**不发布** depth 和 normal。
- **Camera** 组件里有一个 `path` 字段，View 由它决定跑哪条 Render Path（`extract/camera.ts`）。`render.set_path` 修改的是一条已注册 Render Path 的 feature 与选项，**会作用于所有跑这条路径的 View**（`extract/render-plugin.ts` 第 722–745 行）。

---

## 1. 各引擎的模式清单

### 1.1 Unity 6

**Scene view Draw Modes**（[ViewModes, 6000.2](https://docs.unity3d.com/6000.2/Documentation/Manual/ViewModes.html)）：

- Shading Mode：**Shaded**「Show surfaces with their textures visible」；**Wireframe**「Draw meshes with a wireframe representation」；**Shaded Wireframe**「Show meshes textured and with wireframes overlaid」；**Unlit**「Don't use scene lighting」。
- Debug：Lighting（Contributors / Receivers、**Shadow Cascades**）、Realtime / Baked GI、**Deferred**（「View each of the elements of the G-buffer in isolation」）。
- Miscellaneous：Render Paths（按物体的渲染路径上色）、**Alpha Channel**、**Overdraw**「Render GameObjects as transparent 'silhouettes'」（颜色叠加，用来看哪里有物体叠画）、**Mipmaps**（用颜色表示纹理是否偏大：红色表示比需要的大，蓝色表示可能还可以更大）、Texture Mipmap Streaming、Sprite Mask。Validate Albedo / Metal Specular。

**URP Rendering Debugger**（[reference, 6000.0](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/graphics-performance-profiling/in-urp/understand-performance/rendering-debugger/reference)）：

- Material Override：Albedo、Specular、Alpha、Smoothness、AmbientOcclusion、Emission、NormalWorldSpace、NormalTangentSpace、**LightingComplexity**（「how many Lights affect areas of the screen space」）、Metallic、SpriteMask、RenderingLayerMasks。Vertex Attribute：Texcoord0–3、Color、Tangent、Normal。Material Validation：Albedo / Metallic 越界上色。
- Lighting Debug Mode：Shadow Cascades、**Lighting Without Normal Maps**（「Uses neutral materials and disables normal maps」）、**Lighting With Normal Maps**、Reflections、Reflections With Smoothness。Lighting Features 可以逐项关闭（GI、主光、附加光、顶点光、自发光、AO）。
- Rendering：Map Overlays（Depth、主光 / 附加光阴影图）、**Overdraw**（复选框）、Mipmap Streaming Debug View、**Additional Wireframe Modes**：Wireframe（只画边）、Solid Wireframe（边加面）、Shaded Wireframe（边叠在着色画面上）；**Pixel Validation**：高亮 NaN / Inf / 负值，或者超出指定范围的值。

### 1.2 Unreal Engine 5

**View Modes**（[Viewport Modes](https://dev.epicgames.com/documentation/en-us/unreal-engine/viewport-modes-in-unreal-engine)）：

- **Lit**；**Unlit**「removes all lighting from the scene, showing you Base Color only」；**Wireframe**「shows all of the polygon edges in the scene」。
- **Detail Lighting**：「activates a neutral Material across the entire scene, using the normal maps of the original materials」。**Lighting Only**：同样用中性材质，但忽略法线贴图。
- 性能类：**Light Complexity**（影响该几何的非静态光源数量）、**Shader Complexity**（「the number of shader instructions being used to calculate each pixel」，绿色便宜，红到白昂贵）、Quad Overdraw（文档只说按 quad 覆盖上色，2×2 quad 的具体机制未核实）、Lightmap Density。
- **LOD Coloration**「displays the current LOD index of a primitive」、HLOD Coloration、Reflections（全部换成平坦法线、粗糙度 0）、碰撞视图。
- **Buffer Visualization**：Base Color、Diffuse Color、Shading Model、Material AO、Metallic、Opacity、Roughness、Specular、Subsurface Color、**World Normal**、**Scene Depth**（「a constant gradient from white (farthest away) to black (closest)」）、Scene Color（后处理之前）、Ambient Occlusion 等。

**Nanite Visualization**（[Nanite Technical Details](https://dev.epicgames.com/documentation/en-us/unreal-engine/nanite-technical-details)）：Mask、**Triangles**、**Clusters**（「colored representations of all grouping of triangles」）、Primitives、**Instances**（「a different color for each instance」）、**Overdraw**、Lightmap UV、Evaluate WPO、Raster Bins 等。Nanite 和本仓库一样以 Cluster 为绘制单位，它的 Clusters / Instances 视图正好对应这里可以免费拿到的信息。

### 1.3 Godot 4

**`Viewport.DebugDraw`**（[class_viewport](https://docs.godotengine.org/en/stable/classes/class_viewport.html)），通用部分：

- `DISABLED`；`UNSHADED`「Objects are displayed without light information」；`LIGHTING`「Objects are displayed without textures and only with lighting information」；`OVERDRAW`「Objects are displayed semi-transparent with additive blending」；`WIREFRAME`；`NORMAL_BUFFER`；`PSSM_SPLITS`（按阴影 cascade 上色）；`DISABLE_LOD`；`CLUSTER_OMNI_LIGHTS` / `SPOT_LIGHTS` / `DECALS` / `REFLECTION_PROBES`（Forward+ 的 cluster 可视化）；`OCCLUDERS`；`MOTION_VECTORS`；`INTERNAL_BUFFER`（tonemap 前的线性颜色）；另外还有各种图集和 GI 缓冲的视图。
- 文档说明：「In the Compatibility renderer, backfaces are always visible when using wireframe rendering」，而且必须在加载网格之前调用 `RenderingServer.set_debug_generate_wireframes()`。也就是说，在没有 polygon mode 的 GLES3 后端上，线框要**预先生成线框索引**。Overdraw、Lighting、PSSM Splits 这几种模式会忽略自定义着色器。

**Forward+ 的实现方式**（源码，提交 `a661dfd`）：

- `LIGHTING` 和 `OVERDRAW` 都是**替换材质**：渲染不透明列表时把每个表面的 shader 和 uniform set 换成引擎自带的默认材质或 overdraw 材质（[render_forward_clustered.cpp#L374-L380](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/forward_clustered/render_forward_clustered.cpp#L374-L380)）。默认材质是 `ALBEDO = vec3(0.6); ROUGHNESS = 0.8; METALLIC = 0.2;`（[scene_shader_forward_clustered.cpp#L940-L949](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/forward_clustered/scene_shader_forward_clustered.cpp#L940-L949)）。overdraw 材质是 `render_mode blend_add, unshaded` 加 `ALBEDO = vec3(0.4, 0.8, 0.8); ALPHA = 0.1;`，注释说用低不透明度是为了「more "layers" of overlapping objects can be distinguished」（[同文件 #L962-L976](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/forward_clustered/scene_shader_forward_clustered.cpp#L962-L976)）。overdraw 模式下背景固定为黑（[render_forward_clustered.cpp#L2102-L2103](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/forward_clustered/render_forward_clustered.cpp#L2102-L2103)）。
- `UNSHADED` 和 `OVERDRAW` **直接清空光源列表**（还有反射探针、VoxelGI、lightmap）（[renderer_scene_render_rd.cpp#L1490-L1495](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/renderer_scene_render_rd.cpp#L1490-L1495)）。
- `WIREFRAME` 是 **pipeline key 里的一位**，最后落到光栅状态 `raster_state.wireframe`，即 Vulkan / D3D12 的 polygon mode（[scene_shader_forward_clustered.cpp#L427-L429](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/forward_clustered/scene_shader_forward_clustered.cpp#L427-L429)）。
- 哪些模式关掉相机效果（tonemap 等后处理）是逐个规定的：完全替换画面的模式（Unshaded、Overdraw、Wireframe、cluster 视图）关掉，Lighting 和 PSSM Splits 保留（[renderer_scene_render_rd.cpp#L1005-L1045](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/renderer_scene_render_rd.cpp#L1005-L1045)）。

### 1.4 Blender

**Viewport Shading**（[Blender Manual](https://docs.blender.org/manual/en/latest/editors/3dview/display/shading.html)）：

- **Wireframe**：只画边；线色可以跟随主题、物体显示设置或按物体随机；可以开 X-Ray（带不透明度滑块）。
- **Solid**（Workbench 引擎）：Lighting 有 Flat / Studio / MatCap；Color 有 Material / Object / **Random** / Attribute / **Texture** / Custom；Options 有 Backface Culling、**X-Ray**、Shadow、**Cavity**、**Outline**、Specular。
- **Material Preview**（EEVEE 加 HDRI）和 **Rendered**（场景渲染器）；两者都有 Render Pass 选项，可以单独显示某个 pass。
- Blender 的组织方式不同：「着色模式」只有四个大档，具体看哪个通道是档内的选项。

### 1.5 Babylon.js（WebGPU 上的参照）

- **Inspector**（[legacy/inspector](https://doc.babylonjs.com/legacy/inspector/)）：Debug 面板开关渲染特性，画网格（Render grid）和物理代理；网格属性里有 Vertex normal viewer、Normal painter、Skeleton Map Shader（每根骨骼一个颜色）、Bone Weight Shader（选中骨骼的权重热图）；材质属性里有 Texture painter（把某张纹理当自发光直接显示）。文档**没有**列出 overdraw 和逐通道视图。
- **WebGPU 线框**：`Constants.MATERIAL_WireFrameFillMode` 被映射为 `PrimitiveTopology.LineList`（[webgpuCacheRenderPipeline.ts#L614-L615](https://github.com/BabylonJS/Babylon.js/blob/087c79263b3709f0eb2c23ea0232345accbf370f/packages/dev/core/src/Engines/WebGPU/webgpuCacheRenderPipeline.ts#L614-L615)）。线段索引怎么生成，未核实。
- three.js 的 WebGPU 渲染器做法相同：`material.wireframe` 时在 CPU 上把每个三角形 (a,b,c) 展开成三条线段 ab、bc、ca，生成一份线框索引（`getWireframeIndex`，[Geometries.js#L42-L80](https://github.com/mrdoob/three.js/blob/b5420afe572157a2df6158a3e522eddd12f45dd1/src/renderers/common/Geometries.js#L42-L80)）。

### 1.6 二次元：UniVRM MToon 的调试模式

MToon（0.x）带两个调试 keyword：`MTOON_DEBUG_NORMAL` 输出 `worldNormal * 0.5 + 0.5`；`MTOON_DEBUG_LITSHADERATE` 输出 `lightIntensity * lighting`，也就是明暗分界之后的「亮部比例 × 光照」（[MToonCore.cginc#L262-L275](https://github.com/vrm-c/UniVRM/blob/efd20f62f1bf0ac3fcc34de1e497324c5197d146/Packages/VRM/MToon/Shaders/MToonCore.cginc#L262-L275)）。对 toon 美术来说，这就是「仅光照」该显示的内容：调 `shadingShift` 和 `shadingToony` 时，要看的是分界线落在哪里。

### 1.7 对比表

| 模式 | Unity | Unreal | Godot | Blender | Babylon | 主要用途 |
|---|---|---|---|---|---|---|
| 着色 Lit | Shaded | Lit | DISABLED | Material Preview / Rendered | 默认 | 最终画面 |
| 无光照 Unlit | Unlit | Unlit（只显示 Base Color） | UNSHADED | Solid + Flat | — | 看贴图和颜色本身 |
| 线框 | Wireframe | Wireframe | WIREFRAME | Wireframe | material.wireframe | 拓扑、面数 |
| 着色 + 线框 | Shaded Wireframe | （Lit Wireframe，未核实） | — | Solid + 叠加层线框（未核实） | — | 拓扑与外观对照 |
| 仅光照 | URP：Lighting With / Without Normal Maps | Detail Lighting / Lighting Only | LIGHTING | Solid + Studio（近似） | — | 光照与阴影问题、明暗分界 |
| 法线 | URP：NormalWorldSpace | Buffer：World Normal | NORMAL_BUFFER | —（Render Pass） | Vertex normal viewer | 法线方向、翻面、平滑组 |
| 深度 | URP：Map Overlay Depth | Buffer：Scene Depth | — | —（Render Pass） | — | 近远平面、深度精度、z-fighting |
| 实例 / 随机色 | — | Nanite Instances | — | Solid + Random | — | 实例边界、合批、拾取 |
| Cluster / 三角形 | — | Nanite Clusters / Triangles | — | — | — | GPU-driven 管线调试 |
| 过度绘制 | Overdraw | Quad Overdraw / Shader Complexity | OVERDRAW | — | — | 填充率，2D 和半透明尤其要看 |
| 材质通道 | URP Material Override、Deferred | Buffer Visualization | — | Render Pass | Texture painter | 逐通道检查 PBR 输入 |
| mip / 纹素密度 | Mipmaps | Lightmap Density、Required Texture Resolution | — | — | — | 纹理分辨率是否合适 |
| 光源复杂度 | URP LightingComplexity | Light Complexity | CLUSTER_*_LIGHTS | — | — | 光源剔除效果 |
| 阴影 cascade | Shadow Cascades | — | PSSM_SPLITS | — | — | 阴影分辨率分配 |
| LOD | Texture Streaming 等 | LOD Coloration | DISABLE_LOD | — | — | LOD 切换距离 |
| 数值校验 | Pixel Validation（NaN/Inf/负值） | — | — | — | — | HDR 管线 bug |

前七行四大引擎都有，可以算「标配」。实例和 Cluster 两行只在以 Cluster 为绘制单位的渲染器（Nanite）里才有，但本仓库的数据结构和 Nanite 一样，拿到这两样几乎不花代价。

---

## 2. 实现手段，以及在 WebGPU 上是否可行

### 2.1 手段一览

| 手段 | 谁在用 | 原理 | WebGPU |
|---|---|---|---|
| 光栅状态改成线（polygon mode） | Godot（Vulkan / D3D12 的 `raster_state.wireframe`） | pipeline 的 fill mode 改成 line | **不可行**：`GPUPrimitiveState` 里没有这一项（见 2.2） |
| 改 topology 为 `line-list` 加线框索引 | three.js、Babylon.js 的 WebGPU 后端；Godot Compatibility（GLES3）要求预生成 | 每个三角形展开成 3 条线段 | 可行，但线宽 1px、光栅算法由实现决定、和三角形的深度会 z-fighting（见 2.2、2.3） |
| 几何着色器算边距离 | NVIDIA Solid Wireframe（D3D10） | GS 拿到三个顶点，算出片元到各边的距离 | **不可行**：WebGPU 只有 VERTEX / FRAGMENT / COMPUTE 三个阶段 |
| 重心坐标线框（顶点里给出每个角的重心坐标，片元里用导数算边宽） | Bærentzen 等 2006 的 Single-Pass Wireframe Rendering（NVIDIA 白皮书引用） | 片元用 `fwidth(bary)` 把到边的距离换成像素宽度 | **可行**，而且对本仓库**几乎零成本**（见 2.4） |
| 替换材质 / 替换着色器 | Godot（LIGHTING、OVERDRAW）、Unity（Overdraw） | 渲染列表遍历时换成引擎内置材质 | 可行。本仓库对应的做法是「入口着色器分支」或「同一批 Draw Bucket 换 pipeline 再画一遍」 |
| 着色器 keyword / specialization | Unity（MToon 的 `MTOON_DEBUG_*`、URP debug keyword） | 编译期变体 | 可行（WESL `@if` 或 pipeline `override` 常量），但每个模式都会让每个 Draw Bucket 多一条 pipeline，切换时要等异步编译 |
| 运行时数据分支 | — | uniform 里放模式号，着色器 `switch` | 可行，而且符合 ADR-0014「能用数据分支的就用数据分支」 |
| 全屏后处理读 G-buffer 或 prepass 输出 | Unreal Buffer Visualization、Godot NORMAL_BUFFER、URP Map Overlays | 全屏三角形读纹理，映射成颜色 | 可行，本仓库已经有同样形状的 Highlight |
| 加法混合统计覆盖次数 | Godot、Unity 的 Overdraw | `blend_add`，关闭深度测试 | 可行，计数目标用 `r16float`（可混合）；`r32float` 要可选 feature `float32-blendable` |
| 片元 atomics 精确计数（quad overdraw 之类） | Unreal Quad Overdraw（机制未核实） | 片元往 storage buffer 做原子加 | 可行：只有 VERTEX 阶段禁止可写 storage；受 `maxStorageBuffersInFragmentStage` 限制（compat 模式默认 4） |

### 2.2 WebGPU 规范里的关键事实

（[WebGPU, W3C CRD 2026-11-16](https://www.w3.org/TR/webgpu/)，[WGSL](https://www.w3.org/TR/WGSL/)）

- `GPUPrimitiveState` 的全部成员是 `topology`、`stripIndexFormat`、`frontFace`、`cullMode`、`unclippedDepth`（后者需要 `depth-clip-control`）。`GPUPrimitiveTopology` 只有 `point-list`、`line-list`、`line-strip`、`triangle-list`、`triangle-strip`。**没有 polygon mode 或 fill mode。**
- `GPUShaderStage` 只有 `VERTEX`、`FRAGMENT`、`COMPUTE`。**没有几何着色器。**
- 线光栅化（§23.2.5.2）：「The exact algorithm used for line rasterization is not defined, and may differ between implementations」，可以是 1px 宽的矩形，也可以是 Bresenham。**没有线宽参数。**
- 可选 feature `"primitive-index"`：允许在 WGSL 里使用 `primitive_index`（只在片元阶段）。它的定义是「Per-primitive index ... Resets to 0 between each instance drawn」。本仓库每个 instance 恰好是一个 Cluster，所以 `primitive_index` 等于 `vertex_index / 3`，而后者在顶点阶段本来就有。**不需要这个 feature。**
- 可选 feature `"float32-blendable"` 才能让 `r32float` / `rg32float` / `rgba32float` 参与混合。`r16float` 在核心规范里就可以混合。
- 绑定组布局校验：如果 `visibility` 含 `VERTEX`，buffer 只能是 `"uniform"` 或 `"read-only-storage"`。**片元阶段可以用可写 storage buffer 和 atomics。**
- WGSL 的 `dpdx` / `fwidth`（§17.6）必须在 uniform control flow 中调用（§15.2）。

### 2.3 为什么不走 `line-list`

- 线宽固定 1px，没有抗锯齿保证；高 DPI 视口上很细。
- NVIDIA 白皮书把经典两遍法（先填深度、再画线）的问题写得很清楚：线和三角形「are different—filled triangles verses lines—thus the depth rasterized from the two passes may be different which causes z fighting」，只能靠 depth bias 补救（[Solid Wireframe, 2007](https://developer.download.nvidia.com/SDK/10/direct3d/Source/SolidWireframe/Doc/SolidWireframe.pdf)）。
- 放到本仓库里，还有结构性的成本：Cluster 的间接 draw 参数是 cull 内核写的，`vertexCount` 固定为 384（三角形）。线需要每个三角形 6 个顶点，也就是 768，得另写一份间接参数，或者加一次 compute / copy。

### 2.4 重心坐标线框在本仓库里怎么做

NVIDIA 白皮书的思路是：「Instead of using conventional line primitives, the technique draws triangle primitives and displays only the fragments on the edges of the triangles」；「the depth test works with no error because the technique uses exactly the same filled faces as the depth pass」；而且只需要位置属性。它原本用 GS 拿三角形的三个顶点。本仓库不需要 GS，原因是：

1. Cluster 用不带索引的 `vertex_index` 绘制，每个三角形的三个角是三次独立的顶点调用。**`vertex_index % 3` 就是角号**，输出一个 one-hot 的 `vec3f` varying，插值后就是重心坐标。用索引绘制的引擎必须先去索引化，或者靠 GS / `primitive-index`，这里都不用。
2. 片元里 `let d = bary / fwidth(bary); let edge = 1.0 - saturate(min(d.x, min(d.y, d.z)) - width + 0.5);`，得到宽度恒定（以像素计）、带抗锯齿的边。`fwidth` 放在入口着色器的最外层，满足 uniform control flow。ADR-0014 禁止的只是 **Shading Model 函数**里用导数，入口着色器本来就在 `surface_input` 里用 `dpdx`。
3. 深度用 `equal` 对 prepass 的 `icicle.sceneDepth` 做测试，不写深度。位置来自同一个 `vertex()`，输出标了 `@invariant`，所以深度逐位相等，没有 z-fighting，也不需要 bias。这正是 ADR-0006 已经为 opaque 保证过的性质。
4. alpha 测试镂空的部分在 prepass 里没写深度，`equal` 测试自然会把这些地方的线框剔掉。
5. 白皮书提到的唯一缺点是轮廓边只画了内侧一半，看起来细一些，外侧也没有抗锯齿。线框视图可以接受这一点。

（附带好处：同一个 varying 加上 `entry.y`（Cluster 号）和 `vertex_index / 3`（三角形号），就能做 Nanite 式的 Cluster / 三角形着色，见 §3。）

---

## 3. 映射到本仓库：每个模式改哪些 Pass

### 3.1 三条实现路线

**(A) 入口着色器里的数据分支。** 把 View Mode 写进 View uniform 的空字 `counts.z`（View 结构体不变）。`icicle.opaque` 和 `icicle.outline` 的入口模块（`forward-plus.ts` 里的 `entries.opaque` / `entries.outline`）按它 `switch`。整次 draw 的 `view` 都是同一个值，所以这是 uniform 分支：`dpdx` 和 `textureSampleGrad` 仍然合法，分支成本可以忽略。**不新增 pipeline，Draw Bucket 数量不变，切换模式不用等异步编译**（ADR-0013 的异步 pipeline 在新变体就绪前什么都不画，用 `@if` 变体的话切换时会闪一下）。

**(B) 复用 Draw Bucket 的新 Pass。** 新的 Render Feature 调用现成的 `drawing(graph, id, prepassMaterialPass)`，再加一个参数：所有 Draw Bucket 都换成同一条 pipeline。这样就沿用了 prepass 的可见 Cluster 列表、间接参数和 T0 的动态偏移。prepass 里的 Draw Bucket 恰好覆盖全部不透明几何。新 pipeline 只读位置，**不需要 Shading Model 提供任何函数**，第三方 Shading Model 自动支持。它们是 Render Feature 而不是 Material Pass：不进 Material Table 头部，不增加 cull 内核里的 `pass_count`。

**(C) 读 Published Resource 的全屏 Pass。** 新 Render Feature `icicle.debug_view`，`after: ["icicle.tonemap"]`、`before: ["icicle.highlight"]`。它和 Highlight 一样，在 View 的 viewport 里画一个全屏三角形到 View 的目标纹理上，读 `icicle.sceneNormal` / `icicle.sceneDepth` / `icicle.sceneId`。排在 tonemap 之后有两个原因：法线和深度的颜色不应该被 PBR Neutral 压缩（它在 0.76 以上会压缩）；Highlight 和 gizmo（Debug Draw）仍然画在最上层，编辑器在调试视图里照样能选中、能拖动。ADR-0006 规定两条 3D Render Path 发布同一组 Published Resource，所以这一路对以后的 visibility buffer 路径同样成立。2D 路径只发布 `icicle.sceneId`，读不到的资源就跳过（与 Highlight 读不到 `icicle.sceneId` 时的处理方式相同）。

这三个新 feature 都常驻在 `icicle.forwardPlus` 的 feature 列表里，View Mode 为 Lit 时什么 Pass 都不加（与 Highlight 状态为空时一样）。切换模式会改变图的结构哈希，Render Graph 重新编译一次（ADR-0005），之后照常命中缓存。

### 3.2 模式 × Pass 矩阵

「—」表示不变。

| 模式 | cull | shadow | prepass | opaque | outline | 新 Pass | tonemap 之后 | 2D 路径 |
|---|---|---|---|---|---|---|---|---|
| **着色 Lit** | — | — | — | — | — | — | — | — |
| **无光照** | — | 可以跳过 | — | (A) `resolve(s, indirect(s, v), v)`，半球光设成全 1，太阳设成 0 | (A) 同上，描边色不受光照 | — | — | 已经是无光照 |
| **仅光照** | — | — | — | (A) 中性表面：用 `icicle::pbr` 的 `direct` / `indirect` 计算一个固定表面（参照 Godot：albedo 0.6、roughness 0.8、metallic 0.2），法线取 `SurfaceInput.normal`（不含法线贴图，等同 Unreal Lighting Only 或 URP Lighting Without Normal Maps） | (A) 同上 | — | — | 不适用 |
| **线框** | — | 可以跳过 | — | (A) 输出纯色底（取 View 的 clear color 或中灰） | 跳过 | (B) `icicle.wireframe`：重心坐标线框，`depthCompare: "equal"`，不写深度，alpha 混合进 `icicle.sceneColor`，`cullMode: "none"`，排在 opaque 之后、outline 之前 | — | P1 |
| **着色 + 线框** | — | — | — | — | — | (B) 同上，叠在着色结果上 | — | P1 |
| **法线** | — | — | — | — | — | — | (C) 读 `icicle.sceneNormal`（视空间），用 `icicle.view` 的 `view_from_world` 转回世界空间，再按 `n * 0.5 + 0.5` 显示 | 不适用 |
| **深度** | — | — | — | — | — | — | (C) 读 `icicle.sceneDepth`（反向 Z），按投影线性化后按对数映射成灰度（近处亮或近处暗二选一，Unreal 是远白近黑） | 不适用 |
| **实例着色** | — | — | — | — | — | — | (C) `hash(sceneId)` 转成颜色，0 显示背景 | 可用：精灵 id 带最高位，读法相同 |
| **过度绘制** | — | 可以跳过 | — | 可以跳过 | 可以跳过 | (B) `icicle.overdraw`：把 prepass 加上 outline 的 Draw Bucket 再画一遍，不做深度测试，加法混合，每个片元加 1，写进 `r16float` 计数图 | (C) 计数图映射成热图，背景为黑（同 Godot） | P1：精灵 segment 用计数 pipeline 再画一遍 |
| Cluster / 三角形着色（P1） | — | — | — | (A) 需要在 `Varyings` 里加一个 flat 的 `cluster` 字段（来自 `entry.y`），按 `hash(cluster)` 或 `hash(cluster, vertex_index / 3)` 上色 | — | — | — | 不适用 |

说明：

- **过度绘制在 3D 和 2D 里的含义不同。** forward+ 的 opaque 用 `depthCompare: "equal"`，每个像素基本只着色一次，所以 3D 的 overdraw 图显示的是「光栅化了多少层」（prepass 和 hull 外壳的成本），而不是 shading 的成本。2D 精灵全部 alpha 混合，每一层都要着色，overdraw 才是真正的填充率成本。Unreal 的 Quad Overdraw 和 Shader Complexity 统计的是 2×2 quad 效率和指令数，WebGPU 拿不到指令数；逐 Pass 的 GPU 时间由 Graph Snapshot 给出（ADR-0005），属于另一项能力，不放进 View Mode。
- **「可以跳过」是优化，不是正确性要求。** 不跳也能出正确的图。Godot 在 Unshaded / Overdraw 下清空光源列表就是这个用意。第一版可以先全跑，只靠分支改输出。
- **法线视图显示的是插值顶点法线**，因为 prepass 不调用 `surface`。法线贴图之后的着色法线要走 (A)，还需要 Shading Model 提供一个可选函数，放在 P2。Godot 文档对 NORMAL_BUFFER 的描述是「textures replaced by normal mapping」，即含法线贴图；Unreal 的 World Normal 读的是 G-buffer（是否含法线贴图，文档原文没说，未核实）。Editor 菜单的提示里要写明本仓库显示的是顶点法线。
- **线框不画 hull 外壳**：(B) 读的是 prepass 的 Draw Bucket，外壳属于 `icicle.outline` 的 Draw Bucket。这和「线框看的是网格拓扑」的意图一致。

### 3.3 toon（ADR-0021）的特殊之处

- **无光照**：`icicle::toon` 的 `indirect` 是 `mix(irradiance(n), even, gi_equalization) * base`。半球光设成全 1 时它就等于 `base`，再加上 `resolve` 里的自发光，正好是 MToon 的 base color。描边走同一条分支，`outline_color(s, lit, v)` 收到的 `lit` 也是全 1 的结果，描边显示 `outlineColorFactor` 本身。
- **仅光照**：P0 的通用中性 PBR 表面对 toon 物体显示的是物理光照，**看不到明暗分界**。toon 美术真正想看的是 MToon `LITSHADERATE` 那种「分界之后的亮部比例 × 光照」。建议在 P1 给 Shading Model 契约加一个可选函数 `neutral(s: Surface) -> Surface`，返回把颜色项换成中性值的 Surface。形式与 ADR-0021 的 `outline_extent` / `outline_color` 一样，按 `functions` 声明，入口模块按模型生成，`forwardPlusLibrary` 本来就是逐模型拼接入口模块的：
  - `icicle.toon`：`base = 1`、`shade = 0`、`emissive = 0`。这时 `direct` 输出 `lit * mix(1, shadow, receive_shadow) * light.color`，就是 MToon 的 LitShadeRate × 光照。
  - `icicle.pbr`：`albedo = 0.6`、`metallic = 0`、`roughness = 0.8`，**保留法线贴图后的 `n`**。这正是 Unreal 的 Detail Lighting 或 URP 的 Lighting With Normal Maps。
  - 没实现 `neutral` 的模型（第三方）退回 P0 的通用中性表面。
- **线框、法线、深度、实例、overdraw** 都不经过 Shading Model，toon 不需要做任何事。

### 3.4 状态、协议与测试的形状

- **状态**：渲染侧 Resource，按 View 存。默认目标与 View Override 相同：渲染到主画面、order 最小的那个 Camera 的 View（ADR-0027）。多视口落地后，每个视口的 View 各存一份。各 feature 在 `setup(graph, context)` 里按 `context.id` 读取，与 Highlight 读 `RenderViews` 的方式一样。View Mode 写进 `icicle.view` uniform 的 `counts.z`，在 `writeView` 里赋值。
- **协议**：先有 agent 能力，再有 Editor（ADR-0020）。例如 `render.set_view_mode { camera?, mode }`，`effect: "control"`，不改 World；`render.view_info` 的每个 View 多报一个 `mode` 字段。参数校验报出可用模式的候选列表，与 `render.set_path` 报 feature 名的方式一致。Editor 的视口头部菜单只是调用这个方法。
- **验收用例**（按现有测试分层）：
  - unit：参数 schema 和默认目标解析。
  - gpu-node（lavapipe）：用 `test/forward-plus-scene.ts` 的场景，每个模式截图后断言几个像素。例如无光照下 PBR 白色立方体的受光面和背光面颜色相等；线框模式下三角形边上的像素与内部像素不同；实例模式下两个实例颜色不同；overdraw 下两个重叠物体的交叠区比单层亮。
  - protocol：`set_view_mode` 之后 `world.hash` 不变；`render.graph_snapshot` 在 Lit 下没有 `wireframe` / `overdraw` / `debug_view` 这几个 Pass，在相应模式下有。

---

## 4. 推荐集合

### P0（第一批，Editor 视口菜单里的就是这些）

| # | 模式 | 路线 | 改动 |
|---|---|---|---|
| 1 | 着色 Lit | — | 默认 |
| 2 | 无光照 Unlit | (A) | opaque、outline 入口模块加分支 |
| 3 | 仅光照 Lighting | (A) | 同上，用通用中性 PBR 表面 |
| 4 | 线框 Wireframe | (A) + (B) | 底色分支，加新 feature `icicle.wireframe`（一个只读位置的 pipeline，加一个重心坐标 varying） |
| 5 | 着色 + 线框 | (B) | 同上 |
| 6 | 法线 Normals | (C) | 新 feature `icicle.debug_view` |
| 7 | 深度 Depth | (C) | 同上 |
| 8 | 实例着色 Instances | (C) | 同上；2D 也能用 |
| 9 | 过度绘制 Overdraw | (B) + (C) | 新 feature `icicle.overdraw`（`r16float` 加法计数），热图放在 `icicle.debug_view` 里 |

选择依据：1–5、6、9 是四大引擎的共同核心（§1.7 的前七行）；7 和 8 不改任何着色器，只读现成的 Published Resource，几乎零成本，对 agent 很有用（agent 截一张深度图或实例图，就能判断「东西在不在、哪个是哪个」，比读 Lit 画面更可靠）。

### P1

- **Cluster / 三角形着色**：(A)，给 `Varyings` 加一个 flat 的 Cluster 号。用来调试 GPU-driven 管线：Cluster 划分、剔除、以后的 LOD。对应 Nanite 的 Clusters / Triangles。
- **可选 Shading Model 函数 `neutral()`**：让 toon 的「仅光照」显示明暗分界，让 PBR 的「仅光照」保留法线贴图（§3.3）。这是对 ADR-0014 契约的扩展，需要一条 ADR 或一次修订。
- **2D 路径**：精灵的 overdraw（加法计数 pipeline）和线框（用 quad 的 UV 到边距离画四条边，不画对角线），以及实例着色（P0 已经能用）。

### P2 或不做

- **材质通道（Base Color、Roughness、Metallic、AO、Emission）**：各 Shading Model 的 `Surface` 互不相同，通用做法只能是再加一个可选函数（例如 `debug_channel(s, k) -> vec4f`）。Godot 也没有这些模式；它们在 Unreal 和 URP 里存在，是因为 deferred G-buffer 或 Lit 着色器的输入是固定的。无光照模式已经近似显示了 base color（PBR 会多出 0.04 的 F0，并乘上 AO）。等有了具体需求再加。
- **mip / 纹素密度**：需要知道纹理尺寸。`icicle::texture` 用显式梯度采样，技术上可以在采样函数里统计，但牵涉 Texture Table 和页的格式（ADR-0025），收益不大。
- **光源复杂度、cluster 光源可视化**：要等 clustered 光源列表落地。
- **阴影 cascade 着色**：现在只有一级 cascade，等多级 cascade 时再加，(A) 一行分支就够。
- **像素数值校验（NaN / Inf / 负值）**：(C) 读 `icicle.sceneColor` 就能做，代价很小，可以作为开发者模式顺手加，不进 Editor 菜单。
- **线框 X-Ray**（隐藏线也画）：(B) 改用 `depthCompare: "always"`，再降低不透明度。Blender 的 Wireframe 默认就是这样，有需求再加。

---

## 5. 风险与未决

- **`counts.z` 当模式号**只是把空字用起来，但 `View` 结构体的注释要同步更新，cull 内核也 import 了 `View`（字段语义要一致）。
- **(B) 的 pipeline 覆写**需要给 `drawing()` 加一个参数。T2 合并 multi-draw 的条件是「相邻 slot 的 pipeline 相同」，覆写后所有 slot 用同一条 pipeline，T2 下会合成更少的调用，这是正向的影响，但要有测试覆盖。
- **深度 `equal` 依赖 `@invariant`**：新的线框入口必须复用 `vertex()`，不能自己写一份变换。审查时要守住这一点。
- **跳过 shadow / opaque 之类的优化**会改变图的结构，Graph Snapshot 的断言要按模式分别写。第一版建议不做跳过，只改输出。
- **Highlight 在调试视图里仍然可用**，因为它只读 `icicle.sceneId`。但线框模式下 outline 被跳过，被描边的 toon 角色的 hull 像素不再出现在 `sceneId` 里，Highlight 会贴着网格轮廓画，而不是贴着描边外缘。这符合预期，记录在案。
- **模式和多视口的关系**：如果多视口决定每个视口一个 View，状态按 View 存即可。如果多视口用同一个 View 分屏，就需要别的方案。依赖多视口的决策。

---

## 来源

- Unity：[Scene view Draw Modes (6000.2)](https://docs.unity3d.com/6000.2/Documentation/Manual/ViewModes.html)；[URP Rendering Debugger reference (6000.0)](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/graphics-performance-profiling/in-urp/understand-performance/rendering-debugger/reference)
- Unreal：[Viewport Modes](https://dev.epicgames.com/documentation/en-us/unreal-engine/viewport-modes-in-unreal-engine)；[Nanite Technical Details](https://dev.epicgames.com/documentation/en-us/unreal-engine/nanite-technical-details)
- Godot：[Viewport.DebugDraw](https://docs.godotengine.org/en/stable/classes/class_viewport.html)；源码 `a661dfd`：[render_forward_clustered.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/forward_clustered/render_forward_clustered.cpp)、[scene_shader_forward_clustered.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/forward_clustered/scene_shader_forward_clustered.cpp)、[renderer_scene_render_rd.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/servers/rendering/renderer_rd/renderer_scene_render_rd.cpp)
- Blender：[Viewport Shading](https://docs.blender.org/manual/en/latest/editors/3dview/display/shading.html)
- Babylon.js：[Inspector](https://doc.babylonjs.com/legacy/inspector/)；[webgpuCacheRenderPipeline.ts @ 087c792](https://github.com/BabylonJS/Babylon.js/blob/087c79263b3709f0eb2c23ea0232345accbf370f/packages/dev/core/src/Engines/WebGPU/webgpuCacheRenderPipeline.ts#L614-L615)
- three.js：[Geometries.js @ b5420af](https://github.com/mrdoob/three.js/blob/b5420afe572157a2df6158a3e522eddd12f45dd1/src/renderers/common/Geometries.js#L42-L80)
- UniVRM：[MToonCore.cginc @ efd20f6](https://github.com/vrm-c/UniVRM/blob/efd20f62f1bf0ac3fcc34de1e497324c5197d146/Packages/VRM/MToon/Shaders/MToonCore.cginc#L262-L275)
- NVIDIA：[Solid Wireframe, WP-03014-001_v01, 2007](https://developer.download.nvidia.com/SDK/10/direct3d/Source/SolidWireframe/Doc/SolidWireframe.pdf)（其中引用 Bærentzen 等，SIGGRAPH 2006 sketch「Single-Pass Wireframe Rendering」）
- W3C：[WebGPU（CRD 2026-11-16）](https://www.w3.org/TR/webgpu/) §10.3.2 Primitive State、§23.2.5 Rasterization、§25 Features（`primitive-index`、`float32-blendable`）、createBindGroupLayout 校验；[WGSL](https://www.w3.org/TR/WGSL/) §13.3.1.1.11 `primitive_index`、§15.2 Uniformity、§17.6 Derivative Built-in Functions
- 本仓库：`packages/render/src/forward-plus/forward-plus.ts`、`forward-plus/shading-models.ts`、`features/composite.ts`、`features/path-2d.ts`、`extract/highlight.ts`、`extract/render-plugin.ts`、`extract/camera.ts`；ADR-0005、0006、0013、0014、0020、0021、0025、0027
