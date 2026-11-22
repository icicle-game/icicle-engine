# 二次元 NPR 渲染技术与 PBR 共存架构

调研日期：2026-11-22 · 来源：issue #6 · 状态：研究结论（不是 ADR）

标记约定：**[一手]** 官方规范、源码或讲者本人的材料；**[二手]** 讲座的媒体报道或复述；**[社区]** 社区逆向或教程，非官方；**[未核对]** 凭记忆引用，原文没有拿到。

---

## TL;DR

**问题**：二次元卡通（toon）渲染怎么和 PBR、GPU-driven 管线共存？

**建议（给 icicle-engine）**

1. **统一一条管线，按着色模型（shading model）分桶，不拆成两套渲染器。** 业界做 3A 级二次元的团队，都是在一条 PBR 延迟管线里给材质换光照模型：原神主机版用 clustered deferred 加“PBR based stylized rendering”，按美术需求逐材质改光照模型 [S7]；BLUE PROTOCOL 在 UE4 的 deferred PBR 上小改引擎 [S9]；Hi-Fi RUSH 用 UE4 自研的 deferred toon renderer，角色和场景一起渲 [S10]；NetEase 在 GDC 2022 讲的也是 deferred 管线 [S11]。MToon 规范本身的目标就是“与 PBR 场景协调”，不追求手绘赛璐珞 [S1]。
2. **不透明几何走 visibility buffer（或者薄 G-buffer），着色阶段按 `shadingModelId` 分 bin，toon 在 resolve 阶段直接带完整光源列表算光照，等于“延迟取材质、前向式算光照”。** 这样就绕开了传统 G-buffer 塞不下 toon 参数的问题。BLUE PROTOCOL 因为 G-buffer 放不下两套法线，只能把 NdotL 提前到 BasePass 里算 [S9]。分 bin 机制可以参考 Nanite：用 material depth 加 depth-equal 测试，或者 tile 分类，现在正往纯 compute 迁移 [S12]。WebGPU 上建议直接用 compute 做 tile 分类 + indirect dispatch。
3. **toon 光照必须拿到“阴影衰减”和 NdotL 这些分量，再自己做 ramp。** 不能把 PBR 已经乘好阴影的 radiance 交给它。three-vrm 把 shadow 乘进 shading 因子之后再 lerp 到 shade color [S3]，所以阴影区显示的是美术指定的阴影色，不会变黑。由此得出：toon 不能当成一个“吃 PBR 光照结果的后处理”。
4. **描边分两层。**
   - (a) **角色外轮廓用 inverted hull**（法线外扩 + 正面剔除的第二遍绘制）。MToon、UTS、GGXrd 都用这种做法 [S1][S5][S8]。在 GPU-driven 里，它是同一批可见实例的**额外 raster bin / indirect draw**（`cullMode:'front'`、顶点外扩），复用预蒙皮顶点。
   - (b) **场景和内线用屏幕空间边缘检测**，在 depth、法线、材质/线 ID、手绘线 mask 上做（BLUE PROTOCOL 的做法 [S9]；思想源自 Saito–Takahashi 1990 的 G-buffer 后处理 [S13]）。
   - 建议 hull 描边**不写进 visibility buffer**，而是在 vis-buffer resolve 之后用前向 pass 画（深度测试对齐 vis-buffer 深度）。原因见“描边”一节：vis-buffer 重建重心坐标时，需要可重现的外扩顶点位置。
5. **半透明 toon 走前向排序 pass**，支持 MToon 的 `transparentWithZWrite` 和 `renderQueueOffsetNumber` [S1]。这和 URP deferred 的做法一致：画不进 G-buffer 的材质走 forward-only pass [S14]。
6. **材质数据按“MToon 1.0 超集”设计。** MToon 是 VRM 生态的交换格式 [S1]，但它**忽略顶点色** [S1][S4]。GGXrd 风格大量依赖顶点色、编辑过的法线和专用光向 [S8]，原神风格还要 ramp 贴图和 SDF 脸部阴影图 [社区]。所以 toon 材质要在 MToon 字段之外，加上可选的顶点色通道语义、ramp、脸部 SDF、头发高光和描边用平滑法线。

一句话：**一条 GPU-driven 管线，加 `shadingModel ∈ {PBR, Toon, Unlit…}` 分 bin，toon 在 resolve/forward 阶段带光源列表自己算 ramp；外轮廓另开一个 inverted-hull 前向 pass，内线和场景线由屏幕空间后处理补上。**

---

## 1. 着色：ramp / step 与阴影色

### 业界做法

- **GGXrd（Arc System Works，GDC 2015，UE3）[S8]**：cel shader 的核心就是一个 `step`，只受三样东西控制：**阈值、光向、法线**。
  - 阈值：用**顶点色的一个通道**做阈值偏移（相当于 AO，值为 0 时永远处在阴影里）。他们发现顶点色比贴图更好，因为与分辨率无关。
  - 光向：**不用全局光照**，每个角色有一个专用光向量；对战中固定，过场里逐帧动画化。
  - 法线：几乎所有主要部位都手工编辑法线，脸部尤其如此。
  - 阴影色：`base` 纹理乘以 `tint` 纹理（Tint 表示材质“通透度”，比如皮肤偏红）。贴图只当查色表用，细节建在网格里。角色约 4 万三角形，**不用 normal map** [S8]。
- **MToon 1.0（VRM 规范）[S1]**：基于 Lambert 扩展。
  - 伪代码：`shading = dot(N,L) + shadingShiftFactor + tex(shadingShiftTexture)*scale`，再 `linearstep(-1+toony, 1-toony, shading)`，最后 `lerp(shadeColor, baseColor, shading) * lightColor`。
  - three-vrm 实现时把 shadow 乘进 shading [S3]。
- **UTS（Unity Toon Shader）[S5]**：三色结构（Base / 1st Shade / 2nd Shade）。`Base Color Step` 和 `Shading Color Step` 定义分界，各自配 Feather。点光源有单独的 `Step Offset`。
- **BLUE PROTOCOL（CEDEC 2021，UE4 deferred）[S9][二手]**：
  - BaseColor 写进 G-buffer。ShadowColor 单独存，因为阴影色的色相可能和 base 不同；后来为了省美术工作量，改成从 BaseColor 按表推导（服装和皮肤用不同的表），头发单独指定。
  - 点光、天光、间接光**忽略法线**，只按距离或平直地贡献，避免出现立体感。
- **ramp 贴图（1D/2D LUT）**：学术源头是 Lake 等 NPAR 2000 的 cartoon shading [S15]（论文用 1D 纹理做硬阴影 [未核对]）；X-Toon（Barla 等 NPAR 2006）用 2D ramp，按深度或视角索引 [未核对]。原神式“每个材质分区一行 ramp，昼夜两张”的说法只见于社区逆向 [S17][社区]。

### 数据需求

| 项 | 内容 |
|---|---|
| per-material 参数 | `shadeColorFactor`, `shadingShiftFactor`, `shadingToonyFactor`（MToon）；可选第二阴影色和 step（UTS）；`receiveShadow`、`shadowAttenuationMode` |
| 额外贴图 | `shadeMultiplyTexture`、`shadingShiftTexture`（MToon）；可选 ramp LUT（每材质 1 行或 1 张，可以进 texture array）；可选“控制图”（阈值偏移、高光强度、高光 mask，GGXrd 称 ILM 一类 [社区]） |
| 额外顶点属性 | 可选顶点色语义：阈值偏移，以及描边宽度、Z 偏移（GGXrd [S8]）。注意 MToon 规定忽略顶点色 [S1]，所以这是引擎扩展，不属于 MToon |
| per-instance | 可选“角色专用光向”覆盖（GGXrd [S8]），可在动画里 key |
| 额外 pass | 无。在 shading/resolve 阶段计算 |

## 2. 全局光照与环境光

- MToon 定义 `giEqualizationFactor`：`gi(n) = lerp(rawGi(n), (rawGi(up)+rawGi(down))/2, factor)`，让 GI 不随法线剧烈变化，体积感变弱 [S1]。用 SH probe 实现时，只要多做两次 SH 求值，代价很低。
- BLUE PROTOCOL 对天光和间接光直接忽略法线 [S9]，相当于 `giEqualization = 1`。
- 原神主机版：ambient probe 存 3 阶 SH，relight 时不考虑阴影 [S7]。
- **数据需求**：每材质 1 个 float。管线里 GI 接口要能对**任意方向**求值，不能只给 per-pixel 预积分好的 irradiance。

## 3. 边缘光（rim）与 MatCap

- MToon [S1]：MatCap 用视空间法线构造的 UV 采样，加性叠加；参数化 rim 为 `pow(saturate(1 - N·V + lift), power)`，power 需要钳到 ε 以上防 NaN；`rimMultiplyTexture` 做 mask；`rimLightingMixFactor` 在“像自发光”和“受光照调制”之间插值。
- BLUE PROTOCOL 的 rim 用 **Sobel 边缘检测**生成，目的是和描边保持等宽 [S9][二手]。这是一种屏幕空间做法，需要后处理 pass。
- UTS 有 Rim Light 和 MatCap（MatCap 可以接自己的法线贴图）[S5]。
- **数据需求**：MToon 参数化 rim 和 MatCap 都只用 N、V，在 vis-buffer resolve 阶段就能算。屏幕空间 rim 需要 depth 和法线。

## 4. 头发高光

- UTS **Angel Ring**：需要**第 2 套 UV**，结果“固定在相机看到的位置”，以 `Texture × Color` 的方式加到光照结果上；alpha 可以当 clip mask；要求在 *With Additional Control Maps* 模式下使用 [S6]。
- BLUE PROTOCOL：头发高光用自定义节点图；还把头发 BasePass 拆成单独的 ToonHairPass，放在 Lighting 之前；BasePass 时给眉毛打 mask，让眉毛的内线 ID 不被头发覆盖，从而做出“眉毛透过刘海”的效果 [S9][二手]。
- 各向异性方案（Kajiya-Kay 一类的偏移高光）属于通用做法，本次没找到二次元厂商的一手资料 [未核对]。
- **数据需求**：UV1（Angel Ring）；高光 mask 或形状贴图；“眉毛透过头发”需要**额外的 ID/stencil 通道**，或者调整绘制顺序，这在 vis-buffer 里要预留 per-pixel 的线 ID 位。

## 5. SDF 脸部阴影

- 做法：离线把若干个光照角度下的脸部阴影形状转成 SDF，插值合成一张阈值图（每个 texel 存“光从哪个角度起照亮这里”）。运行时用头部 forward/right 向量与光向在水平面上的夹角查阈值，再 step。左右光照靠翻转 UV 或用另一个通道 [S17][S18][社区]。
- 来源情况：原神、崩铁都**没有找到 miHoYo 官方讲过这项技术**，现有资料都是社区还原（HoyoToon、各类 URP/UE 复刻）[S17][社区]。Hi-Fi RUSH 的 GDC 2024 讲座包含“toon face shadow implementation”，但具体内容没拿到 [S10]。GGXrd 靠手调脸部法线达到同类效果 [S8]；BLUE PROTOCOL 靠调整法线做出三角形的脸颊阴影 [S9]。
- **数据需求**：
  - 一张 R8/R16 阈值图。社区建议用 r16 抗锯齿 [S18]。
  - per-instance 的**头骨朝向**：至少要 head bone index，加上面部 forward/right 在骨骼空间里的定义。resolve 阶段必须能取到头骨矩阵，这对 GPU-driven 的实例数据布局有要求。
  - 社区实现的限制：要求脸部 UV 对称，或者额外提供翻转偏移 [S18]。
  - 脸部材质通常还要**关掉接收自阴影**，或者单独处理。

## 6. 描边（重点：GPU-driven / vis-buffer / deferred 中的难点）

### 6.1 方法谱系

| 方法 | 出处 | 优点 | 缺点 |
|---|---|---|---|
| Inverted hull（法线外扩 + 正面剔除第二遍） | GGXrd 外轮廓 [S8]；MToon 规范 [S1]；UTS 的 Normal Direction / Position Scaling 两种模式 [S5] | 美术可以逐顶点控制宽度、颜色、Z 偏移（GGXrd 用顶点色控制 [S8]），DCC 里可以预览；线宽稳定 | 几何代价翻倍；硬边法线会让外壳裂开，需要另存一份平滑法线（UTS 的 *Baked Normal Map* [S5]）；只能出外轮廓，内线不行 [S8] |
| 背面几何偏移 / 线框 | Raskar & Cohen 1999 [S16] | 实现简单 | 二面角大时效果差 [S16] |
| 屏幕空间边缘检测（depth/normal/ID 的不连续） | Saito & Takahashi 1990（G-buffer 一词的起源）[S13]；BLUE PROTOCOL [S9] | 和几何数量无关，场景也能用；天然适合 deferred | 线宽依赖分辨率；TAA 会把线糊掉约 1px（BLUE PROTOCOL 用 stencil 标记描边，改用 ResponsiveAA [S9]）；美术难以逐处控制 |
| 纹理内线（GGXrd 的 axis-aligned beam + UV 对齐） | GGXrd [S8] | 特写也不出锯齿 | UV 被严重扭曲，只适合几乎不画细节贴图的角色 [S8] |

MToon 的具体规定 [S1][S3][S4]：
- 外轮廓**总是用正面剔除**，与 `doubleSided` 无关。
- 宽度有 `worldCoordinates`（米）和 `screenCoordinates`（屏幕高度比例）两种模式；three-vrm 的屏幕模式乘的是 `viewZ / projection[1][1]`。
- 描边顶点**取蒙皮后**的位置和法线。
- `outlineLightingMixFactor` 决定描边颜色要不要乘表面的光照结果。
- three-vrm 的做法：克隆材质，设 `side = BackSide`，给 geometry 加第二个 group 再画一次 [S2]；clip.z 加 `1e-6*w` 的偏移防闪烁 [S3]。
- 规范允许“实现困难时省略描边”[S1]。

BLUE PROTOCOL 的后处理描边用一张**额外的 RGBA G-buffer** [S9][二手]：R 存线宽（取自 TexCoord1.x，再按相机和宽高比修正），G 存内线 ID，B 存手绘线 mask，A 存 depth shift。边缘检测综合四种来源：depth、ID、normal、手绘线。UE4 不支持第二套顶点色，所以导入时把它搬进 TexCoord1。

### 6.2 在 visibility buffer / deferred 中的难点

1. **Hull 写进 vis-buffer 会破坏属性重建。** vis-buffer resolve 要重新加载三角形的 3 个顶点、变换到屏幕、推导重心坐标 [S12]。hull 三角形的位置是“蒙皮位置 + 外扩量”，外扩量又依赖相机、宽度贴图和顶点色。resolve 要么完全复现这次外扩（宽度贴图要在 VS 里用 LOD0 采样，两边必须逐位一致），要么放弃重心坐标，只输出纯色。
   - **建议**：hull 描边作为 vis-buffer 之后的**前向 indirect pass**。它复用剔除结果和预蒙皮顶点，对 vis-buffer 深度做 `less-equal` 测试，只写颜色。角色数量少，多画一遍的代价可以接受。
   - 如果要让 `outlineLightingMix` 用到表面光照，可以在描边 VS 里按实例和顶点做简化光照，或者读屏幕上相邻表面像素的结果 [推断，未验证]。
2. **raster 状态不同 ⇒ 要单独的 pipeline/bin。** 正面剔除加外扩 VS，在 GPU-driven 的实例压缩阶段要输出到单独的 indirect 参数槽，相当于 Nanite 按 raster 行为分 bin 的思路 [S12]（Nanite 的这一部分本次没核对原文 [未核对]）。
3. **屏幕空间线需要“线 ID”和“手绘线”通道。** vis-buffer 天然有 instance/triangle ID，可以直接用于 ID 边缘；但“内线 ID”“手绘线 mask”“线宽”这些美术数据，要么在 resolve 时从材质和顶点属性里算出来写进一张线属性 RT（类似 BLUE PROTOCOL 的额外 G-buffer [S9]），要么让边缘检测 pass 自己去解码 vis-buffer。
4. **TAA 与描边冲突** [S9]：描边像素要写一个 reactive/responsive mask。
5. **宽线**：屏幕空间要出几像素以上的宽线，可以用 Jump Flooding 在 compute 里做距离场 [未核对：Rong & Tan, I3D 2006]，或者多次膨胀。
6. **WebGPU 约束**：没有 geometry shader，hull 只能是第二次实例化绘制。`GPUDepthStencilState.depthBias/depthBiasSlopeScale` 可以代替手写 clip.z 偏移 [未核对具体数值行为]。

### 数据需求（描边）

| 项 | 内容 |
|---|---|
| per-material | `outlineWidthMode`, `outlineWidthFactor`, `outlineColorFactor`, `outlineLightingMixFactor`（MToon）；近、远距离的宽度衰减（UTS 的 *Nearest / Farthest Distance* [S5]；VRM0 的 `OutlineScaledMaxDistance` [S1]）；camera Z-offset（UTS [S5]） |
| 贴图 | `outlineWidthMultiplyTexture`（MToon 取 G 通道 [S3]）；可选描边颜色贴图（UTS） |
| 顶点属性 | **平滑法线**（离线按位置焊接后求平均，存进额外属性）；可选顶点色控制宽度和 Z 偏移（GGXrd） |
| 额外 pass | hull 前向 pass（角色）；屏幕空间边缘检测 compute pass（场景、内线）；可选线属性 RT |

## 7. 阴影

- three-vrm 和 MToon：阴影因子乘进 toon shading 因子，再插值到阴影色 [S3]。
- BLUE PROTOCOL：toon 表面**不接收自阴影**，理由是 shadow map 分辨率低导致瑕疵，加上阴影色本来就亮、不会全黑；toon 和非 toon 物体的阴影处理不同，用了 “offset shadow” 方法 [S9][二手]。
- UTS：提供 Receive Shadows 和 System Shadow Level 来控制混合程度 [S5]。
- 原神主机版：CSM 最多 8 级，用 Poisson 软阴影，只在半影区做软化（全屏 mask 区分阴影、非阴影、半影）[S7]。这些是场景侧的 PBR 技术，和 toon 共用。
- **管线含义**：阴影 map 共用即可，但每个材质要有 `receiveShadow` / `selfShadowMode`；阴影查询要作为**单独的标量**交给 toon 光照。

## 8. 后处理与色调

- BLUE PROTOCOL 最后加了一道“光扩散”（diffusion）后处理 [S9]。
- UTS 的 HDRP 版有 “EV Adjustment in high intensity light scenes” [S5]，说明 toon 的“美术指定颜色”和 HDR 物理曝光之间需要调和。
- **推断**：filmic tonemap 会改变美术选定的 base 和 shade 颜色，引擎需要按 shading model 控制 tonemap 或曝光的补偿方式（见 Open uncertainties）。

## 9. 同一帧混合 PBR 与 toon：架构方案比较

| 方案 | 实例 | 评价 |
|---|---|---|
| A. 全前向（Forward / Forward+），每材质一个 pipeline | GGXrd（UE3）[S8]；UTS 主要支持 Forward / Forward+，URP 下 Deferred 标为“暂不可用”[S5] | 最简单，toon 拿得到全部光照分量；但 GPU-driven 下 pipeline 切换和 overdraw 要靠深度预通道和分桶 indirect 来压 |
| B. 传统 G-buffer deferred + shading model ID | UE4 系（BLUE PROTOCOL [S9]、Hi-Fi RUSH [S10]）；原神 clustered deferred [S7]；URP 在 stencil 高 4 位存 material type [S14] | 场景 PBR 效率高；toon 参数要塞进 G-buffer，带宽和槽位紧张（BLUE PROTOCOL 放不下两个法线 [S9]）；toon 风格化要大量放进后处理 [S10] |
| C. B + forward-only 材质 | URP：放不进 G-buffer 的材质用 `UniversalForwardOnly`，在 deferred lighting 之后前向绘制 [S14] | 退路通用，但 toon 角色多时就退化成方案 A |
| **D. Visibility buffer + 按 shading model 分 bin 的 resolve（推荐）** | Burns & Hunt 2013 [S19]；Nanite material pass [S12] | 只存 ID 和深度，**不存在 G-buffer 槽位问题**；toon bin 在 resolve 里用 clustered 光源列表、阴影、SH 自己算；描边和半透明走前向补充 pass；屏幕空间线和后处理照常 |

**推荐 D 的具体形态（给后续 ADR 参考）**

1. Cull（compute）→ 不透明 raster：写 vis-buffer（depth + instanceId/triangleId）。
2. Material classify（compute）：按 `materialId → shadingModel` 生成 tile 列表，接着 indirect dispatch。
3. Resolve bins：`PBR` / `Toon` / `Unlit`，各自重建属性，再“材质求值 + 光照”一次完成，输出 HDR color、可选的线属性 RT 和 velocity。
4. Forward 补充 pass（indirect，复用 cull 结果）：toon 外轮廓 hull，以及半透明（toon 和 PBR 一起，按 MToon queue 规则排序 [S1]）。
5. 屏幕空间：边缘线、rim（如果用屏幕空间 rim）→ TAA（参考 responsive mask）→ tonemap（按 shading model 区分）→ 后处理。

## 10. Toon 材质数据汇总（MToon 1.0 超集）

- **MToon 1.0 原生字段**（必须支持，用于 VRM 导入）[S1]：`shadeColorFactor`, `shadeMultiplyTexture`, `shadingShiftFactor`, `shadingShiftTexture{index,texCoord,scale}`, `shadingToonyFactor`, `giEqualizationFactor`, `matcapFactor`, `matcapTexture`, `parametricRimColorFactor`, `parametricRimFresnelPowerFactor`, `parametricRimLiftFactor`, `rimMultiplyTexture`, `rimLightingMixFactor`, `outlineWidthMode`, `outlineWidthFactor`, `outlineWidthMultiplyTexture`, `outlineColorFactor`, `outlineLightingMixFactor`, `uvAnimationMaskTexture`, `uvAnimationScroll{X,Y}SpeedFactor`, `uvAnimationRotationSpeedFactor`, `transparentWithZWrite`, `renderQueueOffsetNumber`。另外复用 glTF 的 baseColor、normal、emissive、alphaMode、doubleSided。
- **MToon 降级规则**：实现困难时可以回退到 `KHR_materials_unlit` [S1]，可以省略描边 [S1]，也可以把 `renderQueueOffsetNumber` 当作 0 [S1]。
- **引擎扩展**（可选）：顶点色语义（阈值偏移、描边宽度、描边 Z 偏移）[S8]；第二阴影色和 step [S5]；ramp LUT [社区]；脸部 SDF 阈值图和 head bone 引用 [社区]；Angel Ring 与 UV1 [S6]；平滑描边法线属性 [S5]；per-instance 专用光向 [S8]；线 ID 和手绘线 mask [S9]。
- **GPU 布局提示**：参数总量约 30 个 float 加约 8 张贴图。适合用 bindless 风格的材质 SSBO 数组加纹理数组或图集。WebGPU 目前没有标准 bindless，要靠 texture array 或 atlas 加索引，这一点由材质系统的 ticket 决定。

---

## Open uncertainties

1. **miHoYo（原神、崩铁）角色 toon 的一手资料缺失。** 只找到主机版管线讲座 [S7]，内容不涉及角色 ramp、脸部 SDF、描边。相关说法都来自社区逆向，可信度中等。
2. **Hi-Fi RUSH 讲座细节**（G-buffer 改动、描边方法、脸部阴影）[S10]：只拿到摘要。
3. **BLUE PROTOCOL 的细节来自媒体报道** [S9]，没拿到 CEDiL 的原始幻灯片；报道注明“开发中，可能变更”。
4. **hull 描边写进 vis-buffer 的可行性**：本文推断应该走前向 pass，没有找到在 vis-buffer 管线里做 inverted hull 的公开案例。
5. **Tonemap 与 toon 色彩保真**：没有找到一手资料说明 3A 二次元项目怎么处理 filmic tonemap 对阴影色的偏移。
6. **WebGPU 侧**：大规模 per-material 纹理怎么绑定（没有 bindless），会直接影响 resolve 的 bin 粒度；`depthBias` 能不能取代手写的 clip.z 偏移，需要原型验证。
7. **X-Toon、Jump Flooding、Lake 2000 用 1D 纹理** 这几条是凭记忆引用，原文未核对。
8. Nanite 后续版本把 material pass 改成 compute shading bin 的细节，没有核对（2021 讲座里只说“likely switch to completely compute”[S12]）。

---

## Sources

- **[S1]** VRM Consortium, *VRMC_materials_mtoon 1.0 specification*. https://github.com/vrm-c/vrm-specification/blob/master/specification/VRMC_materials_mtoon-1.0/README.md [一手]
- **[S2]** pixiv/three-vrm, `MToonMaterialLoaderPlugin.ts`（`_generateOutline`：克隆材质，设 BackSide，加第二个 geometry group）。https://github.com/pixiv/three-vrm/blob/dev/packages/three-vrm-materials-mtoon/src/MToonMaterialLoaderPlugin.ts [一手]
- **[S3]** pixiv/three-vrm, `shaders/mtoon.vert` / `mtoon.frag`（描边外扩、屏幕宽度模式、`getShading` 中 `shading *= shadow`）。https://github.com/pixiv/three-vrm/tree/dev/packages/three-vrm-materials-mtoon/src/shaders [一手]
- **[S4]** pixiv/three-vrm, `nodes/MToonNodeMaterial.ts`（基于 `three/webgpu` 的 TSL 实现；会警告“MToon ignores vertex colors”）。https://github.com/pixiv/three-vrm/blob/dev/packages/three-vrm-materials-mtoon/src/nodes/MToonNodeMaterial.ts [一手]
- **[S5]** Unity, *Unity Toon Shader* 手册 0.13：Feature Model、Outline、Shading Step and Feather。https://docs.unity3d.com/Packages/com.unity.toonshader@0.13/manual/FeatureModel_en.html , https://docs.unity3d.com/Packages/com.unity.toonshader@0.13/manual/Outline.html , https://docs.unity3d.com/Packages/com.unity.toonshader@0.7/manual/ShadingStepAndFeather.html [一手]
- **[S6]** Unity, *UTS Angel Ring*。https://docs.unity3d.com/Packages/com.unity.toonshader@0.13/manual/AngelRing.html [一手]
- **[S7]** Zhenzhong Yi (miHoYo), 「原神」におけるコンソールプラットフォーム開発, Unity Dojo 2021. https://www.slideshare.net/slideshow/210617-unity-dojo20211mihoyozhenzhongyi/249437133 [一手幻灯片]
- **[S8]** Junya C. Motomura (Arc System Works), *GuiltyGearXrd's Art Style: The X Factor Between 2D and 3D*, GDC 2015，讲者讲稿 PDF。https://www.ggxrd.com/Motomura_Junya_GuiltyGearXrd.pdf （原站无响应，内容取自 Wayback 快照 20261018）；视频 https://gdcvault.com/play/1022031/ [一手]
- **[S9]** 大井隆義 (Bandai Namco Studios), 『BLUE PROTOCOL』アニメ表現 実装編, CEDEC 2021，GameBusiness.jp 报道。https://www.gamebusiness.jp/article/2021/09/13/19051.html [二手]
- **[S10]** Kosuke Tanaka, Takashi Komada (Tango Gameworks), *3D Toon Rendering in 'Hi-Fi RUSH'*, GDC 2024（仅摘要）。https://gdcvault.com/play/1034330/3D-Toon-Rendering-in-Hi ；80.lv 报道 https://80.lv/articles/the-making-of-hi-fi-rush-s-3d-toon-rendering-style [一手摘要 / 二手]
- **[S11]** Chen Zhou (NetEase Games), *Finding Harmony in Anime Style and Physically Based Rendering*, GDC 2022 TA Summit（仅摘要）。https://gdcvault.com/play/1027995/ [一手摘要]
- **[S12]** Brian Karis et al. (Epic), *A Deep Dive into Nanite Virtualized Geometry*, SIGGRAPH 2021 Advances（material depth、depth-equal 全屏 quad、8x4 tile mask、计划转向 compute）。https://advances.realtimerendering.com/s2021/Karis_Nanite_SIGGRAPH_Advances_2021_final.pdf [一手]
- **[S13]** T. Saito, T. Takahashi, *Comprehensible Rendering of 3-D Shapes*, SIGGRAPH 1990, Computer Graphics 24(4):197–206. https://www.cs.princeton.edu/courses/archive/fall00/cs597b/papers/saito90.pdf [一手]
- **[S14]** Unity, *URP deferred: make shader compatible* 与 *G-buffer layout*（`UniversalForwardOnly`；material type 存在 stencil 高 4 位；Complex Lit 走 forward）。https://docs.unity3d.com/Manual/urp/rendering/make-shader-compatible-with-deferred.html , https://docs.unity.com/en-us/engine/current/manual/render-pipelines/universal-render-pipeline/introduction/urp-concepts/rendering-paths/deferred-rendering-path/g-buffer-layout [一手]
- **[S15]** A. Lake, C. Marshall, M. Harris, M. Blackstein, *Stylized Rendering Techniques for Scalable Real-Time 3D Animation*, NPAR 2000, doi:10.1145/340916.340918. [一手，正文未细读]
- **[S16]** R. Raskar, M. Cohen, *Image Precision Silhouette Edges*, I3D 1999. https://www.cs.princeton.edu/courses/archive/fall00/cs597b/papers/raskar-sil-i3d99.pdf [一手]
- **[S17]** HoyoToon（社区复刻 HoYoverse 着色）https://github.com/Melioli/HoyoToon/wiki/Using-the-Genshin-Shader ；NoiRC256/URPSimpleGenshinShaders https://github.com/NoiRC256/URPSimpleGenshinShaders [社区]
- **[S18]** ChiliMilk/URP_Toon（SDF 脸部阴影：要求对称 UV，建议 r16）https://github.com/ChiliMilk/URP_Toon ；Anime Shading Plus 脸部阴影图烘焙流程 https://erichu33.github.io/ASPDocs/en/articles/face-shadow-map-creation-and-baking-workflow.html [社区]
- **[S19]** C. A. Burns, W. A. Hunt, *The Visibility Buffer: A Cache-Friendly Approach to Deferred Shading*, JCGT 2(2), 2013. https://jcgt.org/published/0002/02/04/paper.pdf [一手]
