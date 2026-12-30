# 纹理驻留：按格式和方形尺寸档分组的固定数量 Texture Page Group，导入时重采样到尺寸档；Texture Table 让纹理可以搬动

> Size Tier、按尺寸分组的 Texture Page Group、整层放置和“预算超出时的回退”已被 ADR-0083 取代：平铺纹理按页放进两个共用的缓存。Texture Table、Texture Handle 的间接寻址和图集仍以本文为准。
>
> **Note:** KTX2 不做 Basis Universal 转码：只读已经是 RGBA8、BCn 或 ASTC 4×4 的数据，BasisLZ 会报错。

在 T1（以及 T0）上，所有资产纹理住在少数几个 Texture Page Group 里。一个 Texture Page Group 是一个 `texture_2d_array`，同组的 Texture Page（数组的一层）格式相同、边长相同、mip 层数相同。纹理的放置方式有两种，由 Import Settings 的 `usage` 决定：

- **整层**（`wrap`）：一张纹理独占一层，硬件 repeat 寻址和完整 mip 链都照常工作，供 3D Material 使用。边长只有四个 Size Tier：256、512、1024、2048，都是方形的 2 的幂。导入时把图像重采样到与原图长边最接近的一档（按 log2 取整：1025 取 1024，1600 取 2048；超出 2048 的缩小并给出警告）；原图本来就是 2 的幂、用 nearest 采样时按整数倍放大，像素不变形。mipmap 在导入时生成，sRGB 图像在线性空间里下采样。
- **图集**（`atlas`）：多张图像打包进同一层的子矩形，供 Sprite、瓦片和字形使用。层边长固定为 2048，打包时按 sampler 外扩边缘（nearest 1 像素，linear 2 像素），骨架里不带 mip。子矩形不能用硬件 repeat，九宫格和平铺在着色器里对矩形取模（ADR-0016）。

独立图像文件的 `usage` 默认值只由源文件本身决定：方形且边长为 2 的幂的图像默认 `wrap`，其余默认 `atlas`；glTF 和 VRM 里的图像一律 `wrap`。都可以在 Import Settings 里改。

默认的 Texture Page Group 共 9 个，数量固定：4 个 Size Tier 各有 `rgba8unorm-srgb`（颜色）和 `rgba8unorm`（法线、金属度粗糙度、遮罩等数据）两组，加一个 `rgba8unorm-srgb` 的图集组。数量固定，是因为它们在 T1 上占用片元阶段的采样纹理绑定（默认上限 16，阴影等还要占几个），Shader Library 里按组 `switch` 的代码和绑定布局也随它固定；没有纹理的组绑一个 1 层的占位数组。Size Tier 和格式的集合可以在 App 构建时配置（例如游戏需要 4096 时用它换掉 256，或者为脸部阈值图这类单通道贴图加一组 `r8unorm`），只要总组数不超过绑定预算；默认集合里没有的格式，导入时放进同色彩空间的 RGBA8 组。每组从少量层开始，层不够时新建一个两倍层数的数组，用 Render Graph 的 copy Pass 把旧内容拷过去；上限是 `maxTextureArrayLayers` 和每组的显存预算。骨架里超出上限直接报错，以后用页集号（Draw Bucket 键的最后一部分，ADR-0014）开第二套页组。

纹理不直接以层号被引用。Texture Table 是 GPU 上的一张表，Texture Handle 是它的下标，每个表项记录页组、层、UV 矩形（整层纹理为整个 [0,1]²）和 sampler 种类。一张纹理在其生命周期内占同一个 Texture Handle；页组扩容、碎片整理、重新加载都只改表项，Material Table 和 Sprite Pool 里存的 Texture Handle 不变。sampler 种类来自源格式（glTF 的 sampler）或 Import Settings，不属于图像本身，所以同一张图像以不同 sampler 被引用时是两个 Texture 资产、共用同一层像素。色彩空间也一样：同一张图像既当 baseColor 又当数据贴图时，会产生 sRGB 和线性两份。

骨架里所有纹理都是未压缩的 RGBA8。压缩纹理以后经 KTX2 加入：源文件是 Basis Universal 编码的 KTX2（UASTC 或 ETC1S），加载时按 GPU Session 的 Optional Feature 转码成 BC7、ASTC 4×4、ETC2 之一，都不支持时转码成 RGBA8。格式是页组键的一部分，一个 GPU Session 里只会选中一族压缩格式，所以页组数量不变，Material 和 Texture Handle 的写法也不变。T2 有了 resource table 以后，Texture Handle 改成表槽，页组和尺寸档对 T2 不再是限制，Shader Library 里的采样接口不变。

## Considered Options

- **按纹理的实际尺寸建页组**：拒绝。尺寸组合不可数，页组数会超过采样纹理绑定的上限，按组 `switch` 的着色器也要随场景变化重建。代价是非方形纹理浪费显存（2048×512 放进 2048 档约 4 倍），非 2 的幂纹理会被轻微放大或缩小。
- **整层纹理也做子矩形打包**（只有图集一种放置）：拒绝。3D 材质需要硬件 repeat 和跨 mip 的正确过滤，子矩形只能靠着色器取模，各级 mip 之间还会串色。
- **原尺寸放进页组、用 UV 缩放表示有效区域**（只填左上角）：拒绝。repeat 寻址会采样到填充区，mip 链也会混进填充像素。
- **每张纹理一个 `GPUTexture`，每个 Material 一个 bind group**：拒绝。ADR-0006 已经否决：Draw Bucket 数会随 Material 增长。
- **骨架就上 KTX2 加 Basis 转码**：推迟。lavapipe 上的黄金图像需要先有一条无损、确定的基线，而且 Basis 转码器要以 WASM 资产的形式经 Asset Source 加载，属于独立的一块工作。
- **用浏览器 `createImageBitmap` 解码、GPU 生成 mip**：拒绝。不同 Host 解码结果可能不同（色彩管理、预乘），违反 ADR-0024 对 Importer 确定性的要求。以后如果解码成为瓶颈，Baked Data 缓存会让它只发生一次。

## Consequences

- Size Tier 和页组集合是 App 构建时的配置；改它们会改变着色器的绑定布局，但不改变任何资产数据或 Material。
- 图集的打包位置取决于加载顺序，不属于 World 状态，也不影响采样结果（外扩保证了这一点），所以不影响确定性和黄金图像。
- 2048 档 RGBA8 带 mip 每层约 22 MB。显存预算超出时的回退（降一档、流式加载）以后再做，Texture Handle 的间接寻址已经为它留好位置。
- 以图像为目标的 View 渲染出的图像拷进单独的渲染目标页组（ADR-0015），每张图像占一层，从左上角起放；页组按需长到放得下最大的图像和全部图像，不缩小。它们也有 Texture Table 表项（`icicle.image:<编号>`），可以被 Material 引用，但不计入上面这 9 个资产页组，也不参与资产的分配和搬动。
