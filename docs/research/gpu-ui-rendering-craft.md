# GPU 自绘 UI 精致渲染技术调研（文字、阴影、图标、动效）

问题（#641，隶属 #639）：一个纯 WebGPU 自绘 UI 要达到 Zed / Figma / Linear 级别的精致观感，渲染层需要哪些技术、各自怎么做、代价多大，落在 `packages/ui` 的哪里。

调研日期 2026-11-29。所有外部引用尽量钉在具体 commit 上；字体与图标体积是本次实测（fontTools 4.65）。

量级约定：**S** ≈ 1 天以内 / <200 行；**M** ≈ 2–5 天；**L** ≈ 1 周以上或引入新原生依赖。

---

## 0. 结论速览

| 领域 | 推荐方案 | 落点 | 量级 |
|---|---|---|---|
| 文字 AA | 只做灰度 AA，不做 LCD 子像素 | 维持 `r8unorm` 图集 | — |
| Hinting | 保持 `FT_LOAD_TARGET_LIGHT`（只在纵向对齐），横向位置用 shaping 给出的未 hint 小数 advance | `font_rasterizer.cpp:104,114` | S |
| Gamma | 编辑器 UI 在 sRGB 编码空间混合（非 `-srgb` 目标），字形覆盖率套用 DirectWrite/Zed 的 contrast+gamma 校正；叠在线性 HDR 场景上时改用 Impeller 的 `1-(1-a)^k` 曲线 | `ui-renderer.ts` 片元 `kind==1`（L211）+ `UiUniforms.flags.zw`（目前没用） | S |
| 亚像素定位 | 横向 4 档（0, ¼, ½, ¾），纵向对齐到基线整像素 | 图集 key（`glyph-atlas.ts:353`）+ 文字发射（`ui-renderer.ts:691-756`）+ 原生光栅化 `FT_Outline_Translate` | M |
| 字距/shaping | 原生端接入 HarfBuzz（GPOS kern、`tnum`/`case`/`calt` 等特性、字形 ID 级缓存） | `host-desktop/native` 新增 shaping API；`GlyphAtlas` 改为按 glyph id 建 key | M–L |
| SDF/MSDF | UI 正文不用；只用于 3D 世界空间 UI、可缩放节点图和 ≥48px 的大字 | 新 kind，离线 msdf-atlas-gen | L（延后） |
| HiDPI 对齐 | 每条边单独四舍五入到设备像素（Zed `snap_bounds`），描边宽度取整且至少 1 设备像素 | `buildUiInstances` 的 `pushInstance`（`ui-renderer.ts:442+`） | S |
| 字体 | UI 用 Inter VF（0.88 MB），等宽用 JetBrains Mono VF（0.19 MB），CJK 用 Noto Sans SC 按 GB2312 6763 字做子集（400–600 字重的 VF 子集，3.7 MB TTF），罕见字回退到系统字体 | 资源随引擎打包，`font_rasterizer.cpp` 先加载打包字体 | M |
| 圆角矩形 | 每角独立半径、每边独立边框宽度；AA 改为设备像素下的 `clamp(0.5 - d, 0, 1)` | `UiInstance` 从 28 扩到 32 float；`sd_rounded_box`（L150）、`aa`（L208） | S–M |
| 描边对齐 | 默认内描边（与现状、CSS border 一致）；外/居中描边在 TS 端扩张矩形和半径实现，focus ring 用外描边 | `emitNode`（`ui-renderer.ts:540+`） | S |
| 阴影 | 移植 Raph Levien 的闭式模糊圆角矩形（Zed 与 Impeller 现用的就是它），支持多层、spread、x/y 偏移和内阴影 | 替换 `kind==5`（L121、L233）；`UiStyle.shadows[]` | M |
| 背景模糊 | 改用 dual-filter 降采样金字塔，裁剪到面板并集；编辑器里只在视口上的浮层使用，其余用实色加阴影 | 背景模糊图（`ui-renderer.ts:972+`） | M |
| 渐变 | 线性/径向渐变在 Oklab 中插值（CSS 默认），抖动在最终 8 bit 编码空间做：三角分布噪声，幅度 ±1 LSB | 新 kind 8 | S–M |
| 图标 | 换成 Lucide（ISC，2151 个，24 网格 2px 圆头）。用其官方 TTF 图标字体，经现有 FreeType 字形管线按物理尺寸光栅化 | 替换 `icons.ts` 的 14 网格手绘胶囊 | S–M |
| 动效 | 保留模式的动画存储，按 node id + 属性做 key：颜色/透明度用帧率无关的指数阻尼；位置/尺寸用解析弹簧（Zed 的传递矩阵），参数按 SwiftUI 的 duration/bounce 给出 | 新 `packages/ui/src/animation.ts`，`emitNode` 读取动画后的值 | M |

建议的实施顺序见 §8。

---

## 1. 现状（本仓库）

- `ui-renderer.ts` 是单个实例化管线。每个实例 28 float（`INSTANCE_FLOATS`，L56）＝7 个 `vec4`，`params.z` 决定 kind：0 矩形，1 字形，2 纹理，3 九宫格，4 线段，5 阴影，6 材质球，7 三角形（L67-75）。
  - 圆角只有一个半径（`sd_rounded_box`，L150）。边框是内描边（`box_d + bw`，L316 起）。
  - AA 宽度为 `max(fwidth(d), 0.5/uiScale)`，配合 `smoothstep(-aa, aa)`（L208）。过渡带约 2 个设备像素，边缘偏软。
  - 阴影 kind 5 用 smoothstep 近似（L233-239），不是高斯，也不支持 spread 和 x 偏移。
  - 背景模糊：先把整个目标拷贝一份，在 1/4 分辨率上做 9-tap 可分离高斯（L360，L972-976）。`backdropBlur` 的数值只被当作开关，模糊半径是固定的。
  - 管线按目标格式决定是否 `decode_srgb`（L858-859）。目标为 `-srgb` 或 `rgba16float` 时颜色先转线性，再在线性空间混合。
  - 文字发射（L691-756）逐码点调用 `atlas.getGlyph`。笔位置 `penX += g.advance / s`，advance 是整数像素；没有 kerning，也没有 shaping。只有字形原点会 snap 到物理像素（`snapPx`，L456）。
- `glyph-atlas.ts`：2048² 的 `r8unorm` 架式打包图集，只增不减，没有淘汰。key 为 `family:weight:codePoint:size`（L353），没有 glyph id，也没有亚像素档位。默认字体族已经写成 `Inter, "Noto Sans SC"…` 和 `"JetBrains Mono"…`（L336-341），但这些字体并没有随引擎打包。
- `font_rasterizer.cpp`：FreeType 2.13.3（`CMakeLists.txt:36,43`，且设置了 `FT_DISABLE_HARFBUZZ`）。加载 Windows/macOS/Linux 的系统字体路径；用 `FT_LOAD_RENDER | FT_LOAD_TARGET_LIGHT` 渲染（L104）；advance 取 `(advance.x + 32) >> 6`，即取整（L114）。
- `icons.ts`：手绘在 14×14 网格上的折线，渲染成一段段 SDF 胶囊（kind 4，`ui-renderer.ts:645` 起）。相邻线段在拐角处重叠，图标颜色半透明时拐角会被叠加两次，颜色变深。
- 没有任何动画设施。hover/active 颜色是瞬间切换的（`ui-renderer.ts:548-551`）。

---

## 2. 文字

### 2.1 参考实现横向对比

| 实现 | 光栅化 / shaping | AA 模式 | Hinting | 亚像素定位 | 混合空间与校正 |
|---|---|---|---|---|---|
| **Zed GPUI**（Linux/wgpu） | cosmic-text 做 shaping 和回退，swash 光栅化 | 该后端的 `recommended_rendering_mode` 返回 Subpixel，由 `shaders_subpixel.wgsl` 通过双源混合 `@blend_src` 绘制；灰度走单色 sprite | 布局时 `Hinting::Disabled` | X 4 档、Y 1 档 | 交换链优先选非 sRGB 的 `Bgra8Unorm`，即在 sRGB 编码空间混合；覆盖率套用从 Windows Terminal `dwrite.hlsl`（MIT）移植的 contrast+gamma 校正，默认 gamma 1.8、灰度 contrast 1.0、子像素 contrast 0.5 |
| **Flutter Impeller** | Skia 光栅化字形，存入图集 | `Edging::kAntiAlias`（灰度） | `SkFontHinting::kSlight` | 4 档（沿用 SkPackedGlyphID 的逻辑），可按轴对齐方向选 X 或 Y | 在线性空间混合，shader 中用 `coverage = 1 - pow(1 - coverage, text_contrast)` 补偿；字形还会按深色/浅色文字分别光栅化 |
| **Skia** | 自带 ScalerContext | 灰度或 LCD | 可配置 | `kSubPixelPosLen = 2`，即 4 档 | 用 SkMaskGamma 按亮度预混覆盖率（WebRender 移植了这套 LUT） |
| **WebRender** | 各平台原生（Linux 上是 FreeType） | Mono / Alpha / Subpixel | `FontHinting::{None, Mono, Light, LCD}` 分别映射到 FreeType target；出现非轴对齐变换时关闭 hinting | `SubpixelOffset::{Zero, Quarter, Half, ThreeQuarters}`，注释写明“Skia quantizes subpixel offsets into 1/4 increments” | 从 Skia 移植的 gamma LUT；Windows 默认 gamma 180%、contrast 100% |
| **egui**（main） | skrifa 读轮廓，vello_cpu 光栅化，harfrust 做 shaping | 灰度 | skrifa 的 HintingInstance，可配置 | `SubpixelBin` 4 档 | 默认在 gamma（sRGB 编码）空间混合；可选的 interleaved-gradient-noise 抖动 |
| **Slint** | parley/fontique 负责布局和 shaping，自带 Inter VF（OFL） | 灰度 | — | — | 软件渲染器可以在编译期把字形按 `SLINT_FONT_SIZES` 预先嵌成 alpha 图或 SDF（`sdf-fonts` feature，面向 MCU） |
| **Dear ImGui** | 默认 stb_truetype（推荐 `OversampleH = 2`），可选 imgui_freetype | 灰度 | FreeType 自动 hinting，小字号更清晰 | 默认 oversampling；像素字体用 `PixelSnapH` | README 明确写道 FreeType 假定线性混合，要用 sRGB 并在 shader 输出时转换，默认样式的 alpha 需要随之调整；1.92 起图集动态增长 |

来源：
- Zed：[`shaders.wgsl` L31-77](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui_wgpu/src/shaders.wgsl#L31-L77)，[`shaders_subpixel.wgsl`](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui_wgpu/src/shaders_subpixel.wgsl)，[`text_system.rs` L51-54](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui/src/text_system.rs#L51-L54)，[`cosmic_text_system.rs` L278-283, L515-555, L764](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui_wgpu/src/cosmic_text_system.rs#L515-L555)，[`wgpu_renderer.rs` L401-415（表面格式）, L2547-2569（默认参数）](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui_wgpu/src/wgpu_renderer.rs#L2543-L2571)，[`platform.rs` L1810-1838 `get_gamma_correction_ratios`（表名为 `GAMMA_INCORRECT_TARGET_RATIOS`）](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui/src/platform.rs#L1810-L1838)
- Impeller：[`glyph_atlas.frag`](https://github.com/flutter/flutter/blob/c02bb08098caf0a4c6092bf4fcb283e68d9ba509/engine/src/flutter/impeller/entity/shaders/glyph_atlas.frag)，[`text_frame.cc` L75-111](https://github.com/flutter/flutter/blob/c02bb08098caf0a4c6092bf4fcb283e68d9ba509/engine/src/flutter/impeller/typographer/text_frame.cc#L75-L111)，[`typographer_context_skia.cc` L260-275](https://github.com/flutter/flutter/blob/c02bb08098caf0a4c6092bf4fcb283e68d9ba509/engine/src/flutter/impeller/typographer/backends/skia/typographer_context_skia.cc#L260-L275)
- Skia：[`SkGlyph.h` L52-70](https://github.com/google/skia/blob/044893652d327bbd814e942a0d765ccc5031f827/src/core/SkGlyph.h#L52-L70)
- WebRender：[`rasterizer.rs` L1061-1073](https://github.com/servo/webrender/blob/e1c924ebad9ffdfe8c8c606aba77eb3f888c396a/wr_glyph_rasterizer/src/rasterizer.rs#L1061-L1073)，[`gamma_lut.rs`](https://github.com/servo/webrender/blob/e1c924ebad9ffdfe8c8c606aba77eb3f888c396a/wr_glyph_rasterizer/src/gamma_lut.rs#L5-L8)，[`font.rs` L325-335](https://github.com/servo/webrender/blob/e1c924ebad9ffdfe8c8c606aba77eb3f888c396a/webrender_api/src/font.rs#L325-L335)，[`unix/font.rs` L448-475](https://github.com/servo/webrender/blob/e1c924ebad9ffdfe8c8c606aba77eb3f888c396a/wr_glyph_rasterizer/src/platform/unix/font.rs#L448-L475)
- egui：[`glyph_atlas.rs` L78-90](https://github.com/emilk/egui/blob/de7af55b36227f87e307b4cae521d4056fbcaef6/crates/epaint/src/text/glyph_atlas.rs#L78-L90)，[`font_face.rs` L9-10, L347-373](https://github.com/emilk/egui/blob/de7af55b36227f87e307b4cae521d4056fbcaef6/crates/epaint/src/text/font_face.rs#L347-L373)，[`egui.wgsl` L30-41, L173-200](https://github.com/emilk/egui/blob/de7af55b36227f87e307b4cae521d4056fbcaef6/crates/egui-wgpu/src/egui.wgsl#L173-L200)
- Slint：[`embed_glyphs.rs` L134-152, L404-410](https://github.com/slint-ui/slint/blob/02bb0be28ad031bb84240ae752561f508e1e18e4/internal/compiler/passes/embed_glyphs.rs#L404-L410)，[`sharedparley.rs`](https://github.com/slint-ui/slint/blob/02bb0be28ad031bb84240ae752561f508e1e18e4/internal/core/textlayout/sharedparley.rs#L5-L6)，[Inter 许可](https://github.com/slint-ui/slint/blob/02bb0be28ad031bb84240ae752561f508e1e18e4/internal/common/sharedfontique/Inter-VariableFont.ttf.license)
- Dear ImGui：[`docs/FONTS.md`](https://github.com/ocornut/imgui/blob/0baafdcd3870bcdf5714a81ee2e4b1cc90ed134c/docs/FONTS.md)（L74-75 oversampling，L95-115 1.92 动态字体，L389-394 FreeType），[`misc/freetype/README.md` L12-17](https://github.com/ocornut/imgui/blob/0baafdcd3870bcdf5714a81ee2e4b1cc90ed134c/misc/freetype/README.md)

### 2.2 灰度 vs LCD 子像素 —— 决定：只做灰度

- LCD 子像素 AA 需要满足几个条件：WebGPU 可选特性 `"dual-source-blending"`（Zed 用 `@blend_src(0/1)` 实现）、已知且不透明的背景、字形不旋转也不做 3D 变换，以及正确的子像素排列（RGB/BGR，Zed 的 `is_bgr`）。FreeType 文档还提到，只有在线性混合下才能真正压住彩边（[FreeType 文本渲染说明](https://freetype.org/freetype2/docs/hinting/text-rendering-general.html)）。
- 本引擎的 UI 会画在 3D 场景上、画进离屏 overlay（`separateOutput`），也会画成 3D 世界空间 UI，这三种情况 LCD 都不成立。主流目标是 HiDPI 屏，收益本来就小。Impeller 和 egui 都只做灰度。
- 将来如果要给 1x 屏的 Linux/Windows 编辑器加“清晰模式”：需要单独的管线（请求 `dual-source-blending`）、RGB 三通道图集，并且只用在不透明的面板上。量级 L，暂不做。

### 2.3 Hinting —— 决定：保持 LIGHT（只在纵向对齐），advance 不用 hint 后的值

- `FT_LOAD_TARGET_LIGHT` 只在 Y 方向对齐像素网格，X 方向保留字形原本的形状，因此和横向亚像素定位兼容。FreeType 文档说明 LIGHT 下 advance 会被取整，并建议用 `lsb_delta` / `rsb_delta` 拿到小数 advance 来做亚像素定位（[FT glyph retrieval](https://freetype.org/freetype2/docs/reference/ft2-glyph_retrieval.html)）。FreeType 作者也认为 slight hinting 是比 full hinting 更好的默认值（[文本渲染说明](https://freetype.org/freetype2/docs/hinting/text-rendering-general.html)）。
- Impeller 用 `kSlight`，WebRender 的 `FontHinting::Light` 直接映射到 `FT_LOAD_TARGET_LIGHT`，与本仓库现状一致。
- 推荐的三个字体（Inter、Geist、Noto Sans SC）实测都没有 `fpgm`，即都没有 TrueType 原生 hinting。LIGHT 实际走的是 FreeType 的自动 hinter，它也覆盖 CJK。
- **要改的地方**：`font_rasterizer.cpp:114` 把 advance 取整后返回，逐字累加时误差会叠加。引入 shaping（§2.5）后，横向位置应以 HarfBuzz 输出的 26.6 定点 advance 为准，光栅化器只负责位图和 bearing。

### 2.4 Gamma / 线性混合 —— 决定：编辑器在 sRGB 编码空间混合，并对字形覆盖率做亮度相关校正

背景：FreeType 输出的是线性覆盖率。

- 在**线性**空间直接混合：浅色字配深色背景会显得粗、发糊，深色字配浅色背景会显得细。FreeType 用 stem darkening 来补偿后一种情况。
- 在 **sRGB 编码空间**直接混合：效果正好相反。

各家的做法：

- **Zed**：选非 sRGB 交换链，在编码空间混合。字形覆盖率先按文字亮度做 `enhance_contrast`（只对浅色字），再做 `apply_alpha_correction`，系数取自 DirectWrite 的 gamma-incorrect-target 表（gamma 1.8）。整套代码不到 50 行 WGSL，加上 13 行系数表。
- **Impeller**：在线性空间混合，用 `1-(1-a)^k` 把覆盖率往粗的方向拉。
- **egui**：在编码空间混合，与 CSS 和浏览器的行为一致，设计稿里的颜色和透明度可以直接照搬。
- **Dear ImGui**：如果切到线性混合，默认样式的 alpha 要重新调。

本仓库的决定：

1. **编辑器 UI 用非 `-srgb` 目标混合**：editor 的 swapchain 或 overlay 选 `rgba8unorm` / `bgra8unorm`，此时 `decode_srgb = false`（L859）。这样 Figma 或 CSS 里取的颜色、半透明叠加和阴影都和设计稿一致，这是“观感对齐 Figma/Linear”的前提。
2. **字形片元**（L211-217）：`decode_srgb = false` 时移植 Zed 的 `apply_contrast_and_gamma_correction`。代码源自 MS Terminal，MIT 许可，需保留版权行。gamma ratios 在 CPU 侧算好，`grayscale_enhanced_contrast` 和 gamma 放进目前没用的 `UiUniforms.flags.zw`，也可以单独加一个 uniform。`decode_srgb = true`（叠在 HDR 或线性场景上的游戏 HUD）时，改用 Impeller 的 `1 - pow(1 - a, k)`，k 约 1.2–1.5，主题里可调。量级 **S**。
3. 不启用 stem darkening（只有在线性 + gamma 正确时才需要）。

### 2.5 亚像素定位 —— 决定：横向 4 档

- Skia、WebRender、Impeller、egui、Zed 一致采用 X 方向 4 档（¼ 像素）。Zed 的 Y 是 1 档；Impeller 可以按变换选择 X 或 Y 方向。
- 不做亚像素定位、只把每个字形原点取整的话，小字号下字间距会不均匀：同一个单词每次重绘排出来都略有不同，看起来像抖。这是“廉价感”的主要来源之一。
- 实现：
  - 笔位置用 float 物理像素累加。
  - `variant = round(frac(x) * 4) % 4`，进位时整数部分加 1。
  - 原生端改成先 `FT_Load_Glyph`（不带 `FT_LOAD_RENDER`），再 `FT_Outline_Translate(outline, variant * 16, 0)`，最后 `FT_Render_Glyph`。FreeType 文档的伪代码正是 `FT_Outline_Translate(slot->outline, origin_x & 63, 0)`。
  - 图集 key 加入 `variant`。Impeller 在非 0 档时会把字形 bounds 横向多留 2px，这里也照做。
  - 基线 Y 照旧 snap 到整像素。
- 代价：图集占用最多变成 4 倍。2048² r8 只有 4 MB，但 CJK 加上 4 档之后，“只增不减”的图集撑不住，需要同时加淘汰机制：按帧 LRU，满了就整页重建，或者改成多页。见 §2.9。量级 **M**（含原生 API 变更）。

### 2.6 字距与 shaping —— 决定：接入 HarfBuzz

- 实测 Google Fonts 仓库里的 Inter、Geist、Noto Sans SC 可变字体都**没有**传统的 `kern` 表，字距全在 GPOS `kern` feature 里（见 §3 实测）。现在的逐码点 advance 累加对这些字体等于完全没有字距。像 “AV”“To”“Ty” 这样的组合在 UI 字号下就会显得松散。
- FreeType 2.13.3 的 `FT_Get_Kerning` 只有在编译时定义 `TT_CONFIG_OPTION_GPOS_KERNING` 后才读 GPOS 的成对 kern（默认是注释掉的）。头文件原话是“Use a higher-level library like HarfBuzz instead”（[ftoption.h L761-773](https://github.com/freetype/freetype/blob/VER-2-13-3/include/freetype/config/ftoption.h#L761-L773)）。它只能处理简单字对，不处理 mark 定位，也不支持 OpenType 特性。
- 编辑器实际需要的 OpenType 特性：
  - 检查器（Inspector）数值栏要用 `tnum`（等宽数字），否则拖动数值时宽度会跳。
  - `case`（大写场景下的标点）。
  - Inter 的 `cv11`/`ss01` 等风格开关。
  - 等宽字体的 `calt`/ligature 开关。
  - CJK 的 `halt`/`palt`（标点挤压）。
  - 用户输入的组合字符（mark/mkmk）。
- 参考实现全部做了 shaping：egui 用 harfrust，Zed 用 cosmic-text，Slint 用 parley，浏览器的 Canvas 也自带 shaping。
- 方案：`host-desktop/native` 通过 FetchContent 引入 HarfBuzz（MIT 系许可），用 `hb_ft_font_create_referenced` 共享 FreeType face。新增原生 API `shapeRun(text, face, px, features) → [glyphId, xAdvance26_6, xOffset, yOffset, cluster]`；`GlyphAtlas` 的 key 改成 `face:glyphId:px:variant`。shaping 结果按 `(string, style)` 做 LRU 缓存，编辑器标签基本是静态的，命中率高。光标定位和选区用 `cluster` 映射回字符串索引。
- 浏览器路径（`tryRasterizeCanvas2d`）短期内维持逐字符；要统一时再上 harfbuzzjs（WASM），量级 L。
- 量级：原生端 **M–L**（构建、跨平台 CI、API），TS 端 **M**。
- 可选的过渡方案（不推荐长期用）：在 FreeType 编译选项里打开 `TT_CONFIG_OPTION_GPOS_KERNING`，在 TS 端逐对调用 kerning，量级 S。只能修好字距，修不了 `tnum` 等特性。

### 2.7 SDF / MSDF —— 决定：正文不用；3D 世界空间 UI 和可缩放画布再考虑

- Skia 的策略：默认只在设备字号 ≥ 162（`kLargeDFFontLimit`，未开启 `useSDFTForSmallText` 时），或者有透视变换时才走 SDF 文本；常规字号一律走位图掩码（[SubRunControl.cpp L25-87](https://github.com/google/skia/blob/044893652d327bbd814e942a0d765ccc5031f827/src/text/gpu/SubRunControl.cpp#L25-L87)）。
- MSDF 用三个通道保住尖角（[msdfgen](https://github.com/Chlumsky/msdfgen)，MIT）。它要求屏幕上的像素距离范围至少 1，低于 2 时 AA 可能失效，而且做不了 hinting 和亚像素调校。所以 11–14px 的正文字号下，MSDF 明显不如 LIGHT hinting 加覆盖率位图锐利。
- 适用场景：
  - 3D 世界空间 UI（`uiRenderPath` 同时服务 3D）。
  - 能缩放的 VFX/材质节点图（`editor-vfx-graph.ts`）。
  - 启动页这类大标题。
- 方案：用 msdf-atlas-gen 离线生成，新加一个 kind，量级 **L**，不在本轮。Slint 的 `sdf-fonts` 是为 MCU 省 flash 设计的，和这里的场景不同。

### 2.8 HiDPI 像素对齐

- Zed 的做法：关闭 taffy 的取整（`taffy.disable_rounding()`），改在设备像素里取整。
  - `snap_bounds` 把**左、上、右、下四条边分别**四舍五入到设备像素，尺寸由取整后的边相减得到。
  - `snap_stroke` 把描边宽度四舍五入（半值向零取），任何非零值至少保留 1 设备像素。
  - 来源：[window.rs L3590-3730](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui/src/window.rs#L3709-L3730)，[taffy.rs L192](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui/src/taffy.rs#L192)。
- Skia 对 hairline 的定义：线宽为 0 的描边“are always exactly one pixel wide in device space”（[SkPaint.h L302-305](https://github.com/google/skia/blob/044893652d327bbd814e942a0d765ccc5031f827/include/core/SkPaint.h#L302-L305)）。
- 本仓库：现在只有文字做了 `snapPx`，矩形、边框和分隔线都没有对齐。在 1.25 或 1.5 倍缩放下，1px 分隔线会糊成两个半透明像素。
  - 在 `pushInstance` 统一做：`x0 = round(x*s)/s`，`x1 = round((x+w)*s)/s`。
  - 边框宽度和线宽用 `max(1, round(w*s))/s`。
  - 奇数设备像素宽的线段放在像素中心（+0.5/s）。
  - 注意 `logicalW = round(vw / uiScale)` 会让实际缩放 `vw/logicalW` 与 `uiScale` 存在细微差别（L518-522）。snap 必须用实际的 `scaleX/scaleY`。
  - 量级 **S**。

### 2.9 图集

- 维持 `r8unorm`。彩色 emoji 将来需要的话，另开 `rgba8unorm` 页。
- 加淘汰机制：每个条目记录最后使用的帧。分配失败时先尝试整页清空重建（Dear ImGui 1.92 的做法是增长加拷贝，旧纹理和新纹理会同时存在约一帧），也可以改成多页数组纹理。量级 **M**，和 §2.5 一起做。

---

## 3. 字体选型

### 3.1 候选（全部 SIL OFL 1.1）

| 字体 | 版本 | 文件（Google Fonts 仓库）| 体积 | 轴 | 备注 |
|---|---|---|---|---|---|
| **Inter** | 4.x（上游最新发布 v4.1） | `Inter[opsz,wght].ttf` | 876,576 B | opsz 14–32，wght 100–900 | 2933 个字形；GSUB 有 `tnum` `case` `cv01–cv13` `ss01–ss08` `calt` `zero`；没有 `fpgm`（不带 hinting） |
| **Geist** | 上游最新发布 v1.9.2 | `Geist[wght].ttf` | 169,056 B | wght 100–900 | 975 个字形；没有 opsz |
| Geist Mono | 1.9.2 | `GeistMono[wght].ttf` | 171,948 B | wght | |
| **IBM Plex Sans** | 1.3.6 | `IBMPlexSans[wdth,wght].ttf` | 537,244 B | wdth，wght | Zed 内置的 UI 字体（`.ZedSans`） |
| **JetBrains Mono** | 2.304 | `JetBrainsMono[wght].ttf` | 187,208 B | wght | |
| **Noto Sans SC** | — | `NotoSansSC[wght].ttf` | 17,772,300 B | wght 100–900，**默认值 100（Thin）** | 31036 个字形；GPOS 有 `halt` `palt` `kern` `vert` |
| 思源黑体 Source Han Sans | 2.005R | 发布包里 SC 子集 OTF zip 约 95 MB | — | — | 与 Noto Sans CJK 同源，OFL |

许可来源：
- 仓库 license API：[rsms/inter](https://github.com/rsms/inter)、[vercel/geist-font](https://github.com/vercel/geist-font)、[IBM/plex](https://github.com/IBM/plex)、[JetBrains/JetBrainsMono](https://github.com/JetBrains/JetBrainsMono)，均为 OFL-1.1。
- 各字体目录下的 `OFL.txt`，见 [google/fonts/ofl](https://github.com/google/fonts/tree/main/ofl)。
- Zed 内置字体：[assets/fonts](https://github.com/zed-industries/zed/tree/9fa23a0cf0d173f29afc19998b029855ba298326/assets/fonts)（IBM Plex Sans 与 Lilex）。
- Slint 内置 Inter VF（OFL-1.1-RFN）。

OFL 允许捆绑、子集化和随软件分发，但子集化后的修改版不能使用保留字体名（RFN）。所以在内部给子集起名时，要避开 “Noto”“Source” 这类保留名，或者干脆保持原文件名、不改 name 表。按 OFL 第 3 条，“修改版”指改动后再以原名发布。随引擎分发时附上 `OFL.txt` 即可。

### 3.2 CJK 子集实测（Noto Sans SC VF）

子集范围都包含 ASCII、CJK 标点 U+3000–303F 和全角字符 U+FF00–FFEF。

| 子集 | 字重 | TTF | WOFF2 |
|---|---|---|---|
| 不做字符子集 | 静态 400 | 10,595,892 B | — |
| GB2312 一级（3755 字） | 静态 400 | 1,233,748 B | 573,212 B |
| GB2312 全部（6763 字） | 静态 400 | 2,249,308 B | 1,005,784 B |
| GB2312 全部（6763 字） | VF 400–600 | 3,725,028 B | 1,757,060 B |

注意：
1. 这个 VF 的 wght **默认值是 100**。实例化或在 FreeType 里使用时必须显式 `FT_Set_Var_Design_Coordinates` 到 400，否则显示成 Thin。
2. 当前 CMake 设置了 `FT_DISABLE_BROTLI`，FreeType 读不了 WOFF2，所以要打包 TTF。
3. GB2312 之外的罕见字，继续走 `font_rasterizer.cpp` 已有的系统字体回退链（微软雅黑、苹方、Noto CJK）。

### 3.3 决定

- **UI 无衬线体：Inter VF**。
  - 它有 opsz 轴（14–32，从 text 到 display 自动切换），小字号更开阔，标题更紧凑。opsz 设为 `clamp(逻辑字号, 14, 32)`。
  - `tnum` 和 `case` 是编辑器刚需。
  - 体积 0.88 MB 可以接受。
  - 默认字体族（`glyph-atlas.ts:336-341`）里本来就写的是 Inter。
  - 没选的两个：Geist 小得多（169 KB），但字形覆盖少、没有 opsz；IBM Plex 是 Zed 的选择，风格更“人文”，作为主题可选项保留。
- **等宽：JetBrains Mono VF**（187 KB），默认字体族里同样已经写了它。
- **CJK：Noto Sans SC，GB2312 全集，VF 400–600 子集，3.7 MB TTF**。它覆盖 Regular 到 SemiBold，编辑器只用这几档；其余字靠系统回退。如果更在意体积，可以只打包静态 400 + 600 两个文件（约 4.5 MB），或者只要 400（2.25 MB）、粗体靠 FreeType 合成（`FT_GlyphSlot_Embolden`，效果较差）。
- 落点：字体文件放进引擎资源目录（随 Bundled Engine 分发）。`font_rasterizer.cpp` 的候选路径表先查打包路径，再查系统路径；字重通过变量轴设置。浏览器路径用 `FontFace` 加载同一批文件。量级 **M**（含子集化脚本和许可文件）。

---

## 4. 形状：圆角矩形 SDF、每角半径、描边对齐、发丝线

### 4.1 解析式 AA

- Zed 的 `fs_quad` 在设备像素里算有符号距离 d，取 `antialias_threshold = 0.5`，最终 alpha 为 `saturate(0.5 - d)`。过渡带正好 1 个像素，这是最锐利、又不出锯齿的线性覆盖近似。
- Zed 还有几处优化：
  - 内部快速路径：离边框足够远的像素直接输出背景色，不再算 SDF。
  - 直边边框的内侧距离用快速路径计算。
  - 不同边宽在圆角处形成椭圆内边，用 `quarter_ellipse_sdf` 处理。
  - 支持虚线边框。
  - 来源：[shaders.wgsl L338-386, L598-720](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui_wgpu/src/shaders.wgsl#L598-L720)。
- 本仓库现状是 `smoothstep(-aa, aa, d)`，`aa ≥ 0.5/s` 逻辑像素（L208）。过渡宽约 2 设备像素，边缘偏软。改为 `cov = clamp(0.5 - d * s, 0, 1)`，d 为逻辑像素距离，s 为设备缩放。变换后的 3D UI 继续用 `fwidth` 估算。量级 **S**。

### 4.2 每角独立半径 + 每边独立边宽

- 按象限选择半径（Zed 的 `pick_corner_radius`），用 `vec4 radii` 表示 tl/tr/br/bl。边宽按最近的两条边选。
- 实例从 28 float 扩到 **32 float（8×vec4 = 128 B）**：新增 `radii: vec4f`。`border_widths` 可以和九宫格字段共用，因为九宫格不需要边框。
- 半径限制：每个半径不超过 `min(w, h) / 2`。相邻两角之和超过边长时，按 CSS 的规则等比缩小（CSS Backgrounds 3 的 corner overlap 规则）。
- 量级 **S–M**（shader、TS 的 style 字段、测试）。

### 4.3 描边对齐

- Figma 提供内、外、居中三种描边；CSS `border` 相当于内描边，`outline` 相当于外描边。
- 决定：**shader 只实现内描边**（现状）。外描边和居中描边在 TS 端把矩形外扩 `w` 或 `w/2`、半径加 `w` 或 `w/2`（半径为 0 时不加，以保持直角），再画一个只有边框的实例。
- focus ring 统一用外描边加 `outlineOffset`，不占布局空间。
- 量级 **S**，落在 `emitNode`。

### 4.4 发丝线

- 见 §2.8：描边宽度 `max(1, round(w*s))/s`，矩形各边分别 snap。
- 半透明的发丝线（比如 `rgba(255,255,255,0.06)` 的分隔线）在非整数缩放下必须先 snap，否则会被 AA 再淡一半。
- 当前提交里的 “Porter-Duff hairline borders” 是在 shader 里合成边框，与这里不冲突。
- 量级 **S**。

---

## 5. 阴影与高程

### 5.1 解析式模糊圆角矩形

- **Evan Wallace 方法**（[原文](https://madebyevan.com/shaders/fast-rounded-rectangle-shadows/)）：
  - 直角矩形的高斯阴影等于两条一维 box 与高斯卷积的乘积，可以用 erf 闭式精确求出。
  - 圆角没有闭式解：X 方向解析积分，Y 方向在 ±3σ 范围内用 4 个中点采样数值积分。
  - 每像素约 8 次 erf，成本与模糊半径无关。
- **Raph Levien 方法**（[原文](https://raphlinus.github.io/graphics/2020/04/21/blurred-rounded-rects.html)）：
  - 用超椭圆距离场加 erf 一维剖面，没有循环。
  - 半径随模糊增大：`sqrt(r² + 1.15²s²)` 与 `sqrt(r² + 4s²)`；峰值和长轴另有修正。
  - 作者说 UI 阴影场景下“nearly perfect”，但没有给出定量误差。
- **Zed 现用 Levien 版**，并且按象限选择每角参数，所以支持每角半径；`erf7` 用 rsqrt 近似（[shaders.wgsl L1025-1130](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui_wgpu/src/shaders.wgsl#L1025-L1130)）。**Impeller 的 `rrect_blur.frag` 同样基于 Levien 的文章**（[源码](https://github.com/flutter/flutter/blob/c02bb08098caf0a4c6092bf4fcb283e68d9ba509/engine/src/flutter/impeller/entity/shaders/rrect_blur.frag)）。
- 其他做法：
  - Skia Graphite 用预计算的圆形 Rice 分布 CDF 查找表（`AnalyticRRectBlurMask.cpp`）。
  - WebRender 先把最小尺寸的阴影形状画进遮罩，做两次可分离高斯 render task，缓存后九宫格拉伸（[box_shadow.rs L98-160, L278-283](https://github.com/servo/webrender/blob/e1c924ebad9ffdfe8c8c606aba77eb3f888c396a/webrender/src/box_shadow.rs#L98-L160)）。这种做法精确，但需要额外的 pass 和缓存。
  - egui 的 `Shadow` 只有 `blur`/`spread`/`offset`，靠 tessellator 的 feathering 生成渐变边。
- CSS 的语义：blur radius = 2σ，并要求每个像素与真高斯的误差在 5% 以内（[CSS Backgrounds 3](https://www.w3.org/TR/css-backgrounds-3/)）。

**决定**：用 Levien/Zed 版替换 kind 5，按 CSS 语义解释参数（σ = blur/2）。
- 实例包围盒外扩 `3σ + spread + |offset|`。
- 每像素 1 次 `pow` 加 2 次 erf，比 Wallace 版更便宜。
- 量级 **S**（shader）+ **S**（参数）。

### 5.2 多层、spread 与内阴影

- `UiStyle.shadows?: readonly UiShadow[]`，其中 `UiShadow = { x, y, blur, spread, color, inset? }`，语义与 CSS `box-shadow` 相同，按数组顺序从下往上绘制。现有的 `shadowBlur`/`shadowOffsetY`/`shadowColor` 作为单层简写保留。
- 内阴影照 Zed 的做法：`alpha = (1 - blurred(hole)) * saturate(0.5 - sdf(element))`。hole 是向内收缩 spread、再按偏移平移后的矩形。
- 高程 token（主题层的建议值，非外部来源）：
  - e1 = `0 1 2 /0.24`
  - e2 = `0 1 2 /0.20 + 0 4 12 /0.16`
  - e3 = `0 2 4 /0.20 + 0 12 32 /0.24`
  - 一层贴近的“接触阴影”叠一层大范围的“环境阴影”，是 Linear/Figma 这类界面层次感的主要来源。
- 量级 **M**（含 style 与主题 token）。

### 5.3 背景模糊成本

- 现状：整目标 copy，然后在 1/4 分辨率做两 pass 9-tap（L972-976）。像素量约为全屏的 1/16 × 2，本身不贵；问题在于半径固定，并且只模糊 3D 场景，不包含下层 UI。
- 要支持大半径，改用 **dual filter**（Bjørge, ARM, SIGGRAPH 2015）：先逐级降采样再逐级升采样，每级用不同的小核，采样距离保持不变，用远低于 Kawase 的带宽得到近似效果（[slides](https://community.arm.com/cfs-file/__key/communityserver-blogs-components-weblogfiles/00-00-00-20-66/siggraph2015_2D00_mmg_2D00_marius_2D00_slides.pdf)，[notes](https://community.arm.com/cfs-file/__key/communityserver-blogs-components-weblogfiles/00-00-00-20-66/siggraph2015_2D00_mmg_2D00_marius_2D00_notes.pdf)）。级数按本帧最大 `backdropBlur` 决定，并把 copy 和模糊裁剪到所有模糊面板的并集外扩 3σ。
- 设计取舍（决定）：编辑器里 Zed 和 Linear 用的是实色面板加阴影，基本不用毛玻璃。毛玻璃只用于浮在 3D 视口上的 HUD 和工具条，菜单、弹窗、命令面板一律用实色加 e2/e3 阴影。这样可以避开“模糊下层 UI”所需的分层渲染。
- 量级 **M**。

---

## 6. 渐变与去色带

- **插值空间**：CSS Color 4 规定，宿主语法没有指定时，插值空间默认为 Oklab（“If the host syntax does not define what color space interpolation should take place in, it defaults to Oklab.”，[CSS Color 4 §13](https://www.w3.org/TR/css-color-4/)）。Zed 的渐变同时支持 sRGB 和 Oklab（`linear_srgb_to_oklab`，引用 [Ottosson](https://bottosson.github.io/posts/oklab/)）。
- **抖动**：
  - Zed 用 4×4 Bayer，色彩加 ±1/255、alpha 加 ±1.5/255（[shaders.wgsl L425-485](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui_wgpu/src/shaders.wgsl#L425-L485)）。
  - egui 用 interleaved gradient noise，乘 0.95 以免纯色也被抖动。它特别注明，配合 sRGB 目标时要在 **gamma 编码后的值** 上抖动。
  - Gjøl（Playdead）建议用三角分布噪声，幅度 2 LSB：两个均匀随机数相加再减 1。在纯黑和纯白附近退回 1 LSB 均匀噪声；alpha 用更大的幅度（约 10 LSB），因为混合之前就已经被量化（[Gjøl, Banding](https://pixelmager.github.io/linelight/banding)）。
- **决定**：
  - 新增 kind 8 渐变矩形：`color` 与 `border_color` 作为两端颜色，`uv_rect` 作为起点和终点（径向渐变时为圆心和半径），模式标志放在空闲字段。默认在 Oklab 插值，可切到 sRGB。
  - 只对渐变和阴影抖动，纯色不抖。在**最终 8 bit 编码空间**加三角噪声：如果目标是 `-srgb`，先转到 sRGB、加噪声、再转回线性输出。
  - 现在的“顶部高光”（`params.w` sheen，L297-302）改成一段由主题定义的渐变。
- 量级 **S–M**。

---

## 7. 图标

### 7.1 图标集

| 集合 | 许可 | 数量 | 风格与网格 | 可用格式 |
|---|---|---|---|---|
| **Lucide** 1.84 | ISC（部分源自 Feather 的图标为 MIT） | 2151 个 SVG | 24×24，2px 居中描边，圆头圆角，至少 1px 内边距，坐标尽量对齐像素网格 | SVG；`lucide-static` 带图标字体：`lucide.ttf` 1,047,812 B，2185 个字形，UPM 1000，外加 `codepoints.json` |
| **Phosphor** core 2.0.8 | MIT | 1512 个 × 6 个字重（thin/light/regular/bold/fill/duotone） | 256×256 viewBox，**描边已经展开成填充轮廓** | SVG、字体 |
| **Tabler** 3.53 | MIT | 5509 线性 + 1054 填充 | 24×24，2px 描边，可调 stroke-width（webfont 另有 1.5 和 1 的变体） | SVG、webfont |
| **Material Symbols** | Apache-2.0 | 3800+ | 可变字体：FILL 0–1、wght 100–700、GRAD −50–200、opsz 20–48 | 可变字体、SVG |

来源：
- Lucide：[设计规范](https://lucide.dev/guide/design/icon-design-guide)，[LICENSE](https://github.com/lucide-icons/lucide/blob/main/LICENSE)，[lucide-static](https://lucide.dev/guide/packages/lucide-static)。字体是本次实测：unpkg `lucide-static@1.84.0/font/lucide.ttf`。
- Phosphor：[core](https://github.com/phosphor-icons/core)，按 `assets/<weight>/` 计数。
- Tabler：[tabler-icons](https://github.com/tabler/tabler-icons)。
- Material Symbols：[开发者文档](https://developers.google.com/fonts/docs/material_symbols)。

**决定：Lucide**。
- 它的极简线性风格最接近现有 `icons.ts` 的观感（注释里本来就写着 “Lucide minimalist aesthetic”），也最接近 Zed 和 Linear 这一类界面。
- ISC 许可没有署名之外的负担。
- 需要实心或双色变体时，从 Phosphor 的 fill/duotone 字重补充（MIT，网格不同，要单独校准视觉大小）。
- Material Symbols 风格偏 Google，文件也大，不选。

### 7.2 GPU 渲染方式

| 方式 | 优点 | 缺点 |
|---|---|---|
| 现状：线段 SDF 胶囊 | 无需纹理，任意缩放 | 拐角重叠导致半透明图标拐角变深；曲线要手工折线化；风格是手绘的 |
| **CPU 光栅化成 alpha 图，按物理尺寸进图集，shader 着色**（Zed：resvg/tiny-skia 光栅化 SVG，存成单色 sprite） | 覆盖率精确，与文字走同一条管线、同样的 gamma 处理；小尺寸最锐利 | 每种尺寸一份，但编辑器图标尺寸只有 12/14/16/20 等少数几档 |
| SDF/MSDF 图集 | 一份数据可任意缩放 | 小尺寸偏软；描边类图标的细节和尖角会丢 |
| GPU 路径细分 / 曲线覆盖率（Loop-Blinn、Slug 类） | 任意缩放且精确 | 实现量 L，对 UI 图标属于过度设计 |

**决定**：
- 把 `lucide.ttf` 当作一个 `icon` 字体族，交给现有 FreeType 管线：用 `FT_LOAD_NO_HINTING` 渲染（图标本身已经按网格设计），按 `icon:glyphId:px` 进入同一张 `r8unorm` 图集，以 kind 1 绘制，quad 原点 snap 到设备像素。
- 构建时用 pyftsubset 按 `codepoints.json` 裁到实际用到的图标，几十个图标只有几十 KB。浏览器路径用 `FontFace` 加 Canvas2D 绘制同一字形。
- 渲染路径换成字体以后，`icons.ts` 的 `EditorIconName` 映射到 Lucide 名称，再映射到码点。`iconStrokes` 留给 gizmo 和连线这类真正需要动态几何的场景。
- 代价：描边宽度固定为 2/24，16px 时约 1.33px，这正是 Lucide 的设计意图；运行时不能调 stroke-width。
- 量级 **S–M**。

---

## 8. 动效

### 8.1 参考

- **Zed GPUI**：
  - 时长型动画：`Animation::new(duration).with_easing(...)`，带 `ease_in_out`、`ease_out_quint`、`bounce` 等。
  - `with_spring(id, SpringAnimation, animator)`：用 ElementId 在帧之间保存位置和速度，目标改变时不重启。
  - `SpringConfig::step` 是**解析解**（`propagator` 给出精确的 2×2 状态转移矩阵，分欠阻尼、临界、过阻尼三种情况），作者注明“independent of frame rate and preserves velocity”。`step_ramp` 用一阶保持处理拖拽中移动的目标，避免帧率相关的滞后。
  - 来源：[spring.rs L8-135](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui/src/spring.rs#L39-L135)，[animation.rs L133-170](https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/crates/gpui/src/elements/animation.rs#L133-L170)。
- **Flutter**：`SpringDescription.withDurationAndBounce`，与 SwiftUI 的 `spring(duration:bounce:)` 等价：`k = 4π²m/T²`；bounce > 0 时 `ζ = 1 - bounce`，否则 `ζ = 1/(bounce + 1)`；`c = 2ζ√(mk)`（[spring_simulation.dart L46-82](https://github.com/flutter/flutter/blob/c02bb08098caf0a4c6092bf4fcb283e68d9ba509/packages/flutter/lib/src/physics/spring_simulation.dart#L46-L82)）。
- **egui**（即时模式）：`ctx.animate_bool(id, value)` 和 `animate_value`，按 Id 保存上次的值和切换时间，在 `animation_time` 内线性推进，并在动画期间请求重绘（[animation_manager.rs L29-60](https://github.com/emilk/egui/blob/de7af55b36227f87e307b4cae521d4056fbcaef6/crates/egui/src/animation_manager.rs#L29-L60)）。
- **帧率无关的阻尼**：每帧 `lerp(a, b, r)` 依赖帧率，`r*dt` 又可能超过 1。正确写法是 `lerp(a, b, 1 - exp(-λ·dt))`（[Rory Driscoll](https://www.rorydriscoll.com/2016/03/07/frame-rate-independent-damping-using-lerp/)）。

### 8.2 决定

- 新建 `packages/ui/src/animation.ts`，提供 `UiAnimationStore`，key 为 `nodeId:property`，由 `UiInteractionController` 持有，跨帧存活。UI 树每帧重建，所以必须像 egui/Zed 那样按 id 保存状态。
- 两种驱动：
  1. **颜色/透明度**（hover、press、focus、选中）：指数阻尼，λ 由“到达 95% 所需时间”反推，即 `λ = 3/t95`，hover 默认 t95 ≈ 120 ms，press 约 60 ms。颜色在 Oklab 中插值。
  2. **位置/尺寸/展开**（dock 拖拽吸附、标签指示条、折叠面板、弹出层）：用临界或轻欠阻尼弹簧，移植 Zed 的解析传递矩阵；对外参数用 `duration + bounce`（Flutter/SwiftUI 公式），默认 `duration 0.25 s, bounce 0`。
- `emitNode` 中，`bg` 从“瞬间选择 hover 色”（L548-551）改成取 store 里的当前值。动画未稳定时请求下一帧，稳定后停止，空闲时不必持续重绘。
- dt 取自帧时钟，并钳到 ≤ 1/15 s，避免窗口隐藏后恢复时跳变。设置里提供“减少动效”开关，打开时 t95 取 0。
- 量级 **M**。

---

## 9. 建议实施顺序（每步都能单独看到观感提升）

1. **像素对齐 + 1px AA + 每边 snap 的描边**（§2.8、§4.1、§4.4）。S，收益最大，改动最小。
2. **编辑器在非 sRGB 目标混合 + 字形 gamma/contrast 校正**（§2.4）。S。
3. **Levien 阴影 + 多层/内阴影 + 每角半径**（§4.2、§5）。M。
4. **打包 Inter / JetBrains Mono / Noto Sans SC 子集**（§3）。M。
5. **HarfBuzz shaping + 4 档亚像素定位 + 图集淘汰**（§2.5、§2.6、§2.9）。M–L，原生端需要跨平台 CI。
6. **Lucide 图标字体**（§7）。S–M，可以和第 4 步共用字体加载代码。
7. **动画存储（阻尼 + 弹簧）**（§8）。M。
8. **渐变 + 抖动**（§6），**dual-filter 背景模糊**（§5.3）。S–M / M。
9. 延后：LCD 子像素（§2.2）、MSDF 世界空间文字（§2.7）、浏览器端 harfbuzzjs。

## 10. 未决与风险

- HarfBuzz 加入 `host-desktop/native` 的 FetchContent 后，Windows 和 Linux 的构建时间与二进制体积会增加；可移植编辑器的打包流程需要验证。
- CJK 子集只覆盖 GB2312。繁体和日文汉字依赖系统回退；没有回退字体的 Linux 发行版会显示豆腐块，需要提示用户安装 `fonts-noto-cjk`，或者提供一个可选的完整字体包。
- 改为在非 sRGB 目标上混合以后，现有主题里的半透明色和阴影 alpha 需要重新校对一遍。
- Lucide 图标字体的码点在不同版本之间是否稳定没有查证；构建脚本应当按名称（`codepoints.json`）解析，不要把码点写死。
