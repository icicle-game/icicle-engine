# 导入期的热点写成 C++，编成一个 WASM；其余热点在 TypeScript 里改

测量（`research/wasm-hotspots` 分支的报告）表明，CPU 热点多半是算法和分配的问题，在 TypeScript 里改就拿到大头。只有两处在改完之后仍值得换语言，都在导入期：**图片解码加重采样加 mipmap**，与 **Mesh SDF 烘焙**。它们写成 C++，编成 `packages/importers/wasm/icicle-import.wasm`，随包提交。

**构建与加载照文字引擎（ADR-0064）的做法**：源码在 `packages/importers/native/`，`scripts/build-wasm.sh` 固定 wasi-sdk 34 与 libdeflate 1.25 的 sha256，手工重建，产物可重复，测试固定产物的哈希与体积上限。模块不引入任何 WASI 函数，没有启动代码。`import-wasm.ts` 在第一次用到时才读取并编译（ADR-0009：不用打包器才懂的写法，没有顶层 await），裸 Node、Vite、Vitest、Worker 都一样。便携 Editor 与 Bundled Engine 是 `packages/` 的源码，产物跟着走。

**接口是两个深模块、三个函数**：`bakeMeshSdf`、`decodeImage`、`wrapLevels`，字节进、字节出，调用方看不到内存与指针。它们因此变成异步。

**没有第二份 TypeScript 实现。** PNG 各色彩类型与位深（含此前报错的 1、2、4 位灰度与低位深隔行）、JPEG 基线、扩展与渐进、任意 1–4 的采样比、Adobe CMYK 与 YCCK 都由 WASM 解。`jpeg-js` 与 `fast-png` 退为测试依赖。

**输出逐字节不变**，用旧实现在 55 种小图、15 张大图的层级与 33 种网格上的摘要固定，Node 与 Chromium 相同。JPEG 的整数 IDCT、最近邻色度与取整照 jpeg-js 移植，不换成更准的算法。SDF 用 `double` 走同一套算术，f32 SIMD 只作保守的排除：坐标先移到网格中心再缩放，所以离原点多远都一样准；法线不可信的细长三角形只用包围盒，不用平面；缠绕数用复数连乘，落在 0.5 ± 1e-6 内才退回逐个 `atan2` 求和。两张 sRGB 表仍由 JavaScript 的 `Math.pow` 算好传入。例外有两处，所以 `icicle.image` 升到 2、`icicle.gltf` 升到 12：

- 带建议调色板（`PLTE`）的真彩 PNG：旧实现把颜色字节当成调色板下标，得到报错或乱图；现在忽略调色板。
- 数据损坏的文件：旧实现接受的一些（未使用完的行、超出 15 位的系数、错误的采样比等）现在报错；损坏的渐进 JPEG 仍能解出图，但坏处的像素可能不同。

仍然照旧、有意不改的：真彩与灰度的 `tRNS` 色键被忽略；Adobe 标记为 RGB 的 JPEG 仍按 YCbCr 解。

**输入不可信。** 长度、尺寸、采样比、表、索引在读取处校验；`width × height` 之类的乘积用 64 位算；分配集中在 `Array`，上限 2 GB，失败就报错。声明的尺寸与数据量对不上的文件（deflate 最多 1032 倍、JPEG 每块至少 1 位）在分配像素之前拒绝；JPEG 不超过 1 亿像素、100 次扫描；BVH 的深度有界。失败的调用写下原因并 trap，JavaScript 读出原因、丢弃实例、抛出普通的 `Error`，没有半截结果；下一次调用用新实例。长到 64 MB 以上的实例用完也丢弃，因为 WASM 内存不收缩。引用到的顶点不是有限数、索引越界的网格，导入报错。`build-wasm.sh sanitize` 用系统的 clang 加 ASan 与 UBSan 编同一份源码，跑随机变异。

**发行包不带它**：Game 自己注册 Importer，发行 bundle 里仍有导入代码（ADR-0041），但 Baked Data 不需要导入，所以 Icicle 的 Vite 插件在 `vite build` 一个 Project 时不输出这个文件。Project 的 Game 若在发行版里自己挂 Asset Source 导入源文件，会因取不到它而失败。没有 Project Manifest 的页面没有 Baked Data，只能导入源文件，它的构建照样带上。

## Considered Options

- **Cluster DAG 也写成 C++**：拒绝。meshoptimizer 已是 WASM，慢在每组拷贝整个网格；TypeScript 里按组压实之后，C++ 只再快 1.2 倍，体积却多 109 KB，还要跟着 meshoptimizer 升级。
- **文字引擎改 `-O2`/`-O3`**：拒绝。shape 只快 1.0–1.2 倍，体积多 390–510 KB。
- **World Hash、Scene 与 TOML、WESL、Import Cache 命中、Editor 帧**：拒绝。时间不在能换语言的内核里。
- **把 ECS 的 Page 放进 `WebAssembly.Memory`**：拒绝。动 ADR-0007 与 ADR-0011 的地基，省下的是内存带宽以外的一小部分。
- **每帧动画 apply 进 WASM**：TypeScript 改完之后重测，过门槛再说。
- **桌面用原生插件解码**：拒绝。浏览器必须同样可用，不做第二份实现。
- **`DecompressionStream`、浏览器的图片解码**：拒绝。前者只省 inflate 一段；后者各浏览器像素不同（ADR-0041）。
- **每个失败返回错误码**：拒绝。每层都要传递与释放；trap 加丢弃实例更短，也不会漏。

## Consequences

- 单张图片快 3.6–4.7 倍，50 个 1 万三角形的网格整个导入快 1.9 倍（对 111717de，Node，机器有负载）；SDF 的内存约每三角形 200 字节，200 万三角形 403 MB。
- 仓库与 Editor 包多 78 KB（gzip 31 KB）；游戏发行包不变。
- 改动 `native/` 之后要重建产物并更新测试里的哈希；要能下载 wasi-sdk，不要求用户装编译器。
- 导入仍在 App Thread 上跑，挪进 Worker 是另一件事。
