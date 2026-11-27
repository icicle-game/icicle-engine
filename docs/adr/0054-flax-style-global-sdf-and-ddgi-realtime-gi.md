# Flax 式实时全局光照：Mesh SDF、Global SDF 级联、同位 Surface Voxel Cache 与 DDGI 探针级联

实时全局光照参考 Flax Engine 的软件光追闭环，由离线确定性 Mesh SDF 烘焙、相机对齐滚动的 Global SDF 3D 级联、同位 Surface Voxel Cache 与环形滚动 DDGI 探针级联四段组成，无需硬件光追扩展，全链路运行在 WebGPU Core（T0/T1/T2 与 Dawn lavapipe）默认 limits 内。

导入期为每个网格 Section 确定性烘焙局部 3D `Mesh SDF`（4 字节/体素：低 16 位 `snorm16` 归一化距离，高 16 位 `unorm8×2` 最近表面 UV），闭合网格采用角度加权伪法线与广义缠绕数判符号，单面薄壳退化为加厚无符号壳体；无烘焙 SDF 的程序化网格自动回退到局部 AABB 解析距离场。GPU 端由 `MeshSdfPool` 常驻存储，实例通过 28-word `InstanceRecord` 中的 `sdfId`（word 24）引用。

每帧在所有 View 之前运行 `scope: "frame"` 的 `icicle.gi`：先将脏块内的实例距离场与经 `GiMaterialTable` + `TexturePages` 采样的表面属性注入堆叠 3D 纹理 `icicle.globalSdf`（`rgba16float`：`.r` 有符号距离米，`.gba` HDR 自发光）与同位 `icicle.globalSurface`（`rgba8unorm`：压缩反照率与粗糙度）；随后 DDGI 探针按基于帧号的确定性球面 Fibonacci 序列在 Global SDF 中步进求交，在击中点用 Global SDF 阴影射线求直接太阳光可见性并叠加**上一帧** DDGI 间接光（反照率上限 0.95 保证收敛），经自适应滞后滤波卷积进八面体 Irradiance（$\gamma = 5$ 感知编码，1 px 边框包裹）与 Chebyshev Distance 图集，最后执行背面逃逸/贴面退让重定位与休眠分类。

全部贴图在核心 WebGPU 下采用可过滤且可写 storage 的 `rgba16float` 与 `rgba8unorm`（具备可选 `texture-formats-tier1` 时距离矩降为 `rg16float`）。光照阶段将 DDGI 绑定在 `@group(3)`，片元总绑定保持在默认上限内（4/4 bind group、13/16 sampled texture、6/8 storage buffer）。`icicle::gi::irradiance(dir)` 统一返回 $E(\text{dir})/\pi$ 并按像素懒缓存 8 探针 Chebyshev 权重，既有 PBR、Toon（含 `giEqualizationFactor`）、Unlit 与受光粒子零修改获得多反弹 GI，级联外或关闭 GI 时平滑回退到半球光。

## Considered Options

- **Flax 原生 6 面正交卡片 2D Surface Atlas**：拒绝。需要大量小视口光栅 Pass、逐 Shading Model 卡片变体、2D 装箱分配器与空间物体反查表，在 Dawn lavapipe 下开销高且易出现图集溢出闪烁；同位 3D Surface Voxel Cache 零光栅 Pass、永不溢出且与 Global SDF 共享生命周期。
- **仅使用逐实例标量反照率而忽略表面纹理**：拒绝。带纹理贴图的多色墙面或自发光灯板会失去空间色彩分布与局部色溢；利用 `Mesh SDF` 高 16 位打包最近点 UV 并在 Compute 中经 `TexturePages` 采样，几乎零额外带宽即可保留纹理级色溢。
- **使用 `r16float` / `rg16float` / `r8snorm` 作为核心基线 storage texture 格式**：拒绝。这些格式不属于 WebGPU Core 的 storage texture 必选集；基线统一用 `rgba16float` / `rgba8unorm` 实现 T0/T1/T2 零分叉，再按可选特性减半距离矩显存。
- **在 DDGI 击中点采样 View 的 `icicle.shadowMap`**：拒绝。`icicle.shadowMap` 按 View 拟合且在 `scope: "frame"` 之后生成；用 Global SDF 追踪太阳软阴影天然 View 无关、覆盖全级联且兼容多视口。

## Consequences

- `icicle.globalSdf` 同时向 DDGI、GPU 粒子世界碰撞与调试视图开放，跨子系统共享同一份场景距离场。
- 射线旋转完全由确定性帧号准随机序列生成，满足 ADR-0003 确定性要求；提供含 `test` 档在内的多档分辨率预设以保障 lavapipe 快速回归。
- 未来若需光滑镜面离屏反射，可在保持 `icicle::gi` 与 DDGI 契约不变的前提下叠加近景表面卡片层。
