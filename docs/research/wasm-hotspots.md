# CPU 热点与 C++/WASM 取舍（#789）

基线 `origin/main` 111717de。机器：i5-14490F（10 核 16 线程）、Arc B580、Node 24.20、Playwright Chromium（headless）。桌面上有浏览器在跑，不是完全空闲。除注明外，每个数是 ≥5 次的中位数，方括号是最小到最大；导入的离散度在 ±5% 左右，首次运行因 JIT 慢 5–20%。"端到端"指 `importAsset`（导入）或 `app.step`（运行时）的整体耗时，不是内核耗时。原型用 wasi-sdk 34、`-O3 -msimd128`、无异常无 RTTI。源码与跑法在 `docs/research/wasm-hotspots/`，是一次性代码，**不要并入 main**（它也不过 Biome）。

## 结论

1. **收进 WASM 的只有两处，都在导入期，都已做到逐字节一致：图片解码 + mipmap，Mesh SDF 烘焙。** 端到端：单张图片 3.6–5.7 倍；网格导入在 TS 修复之上再 1.3–2.0 倍（每个 ≥90 ms），Node 与 Chromium 相同。一共 68 KB（gzip 29 KB）。只在导入时加载：发行版游戏包不含 Importer，增量为 0；Editor 包、桌面包、开发期 +68 KB。
2. **其余热点是算法和分配，不是"JS 算得慢"。** 在 TS 里改掉就拿到大头：Cluster DAG 的 O(组数 × 顶点数) 拷贝、Sprite extract、动画 apply、弹簧骨、`Query.any()` 的平方扫描、glTF 拼装。原型全部与现状结果一致（Baked Data 摘要、World Hash、Sprite Pool 字节）。
3. **动画采样**是唯一在 TS 修完之后仍过门槛的每帧候选（100 个角色单线程再省 1.9 ms，Parallel 再省 0.8 ms）。列为第二批：先落 TS 修复，重测之后再决定。
4. **Editor 帧、启动、World Hash、Scene/TOML、WESL、Import Cache 命中、文字引擎：不动**，数据见下。

## 排序表

| # | 候选 | 负载 | 现状 | TS 修复 | WASM 原型 | 端到端收益 | 体积（gz） | 风险 | 裁定 |
|---|---|---|---|---|---|---|---|---|---|
| 1 | 图片：PNG/JPEG 解码、重采样、mip | hall.glb（真实场景，14 张贴图） | 6275 ms | 4771 | 1954（含 SDF） | **3.2×**；单张 2K PNG 386→105，2K JPEG 318→73，4K JPEG 1173→238 | 43 KB（17.5） | 低：逐字节一致，可不升版本 | **WASM** |
| 2 | Mesh SDF 烘焙 | station.glb（真实，227 Section）/ 50×10k | SDF 部分 3267 / 6801 ms | 2771 / 5737 | 1458 / 2468 | SDF 2.2–5.9×；整个导入 50×10k 8518→3975（**2.1×**） | 25 KB（11） | 低：0 个体素不同；内存要按实际数量分配 | **WASM** |
| 3 | Cluster DAG | 1M 三角形 | DAG 7664 ms | **2546** | 2068 | TS：整个导入 12.2→4.97 s；2M 40→10.1 s | 109 KB（45） | 低 | **TS**（WASM 只再快 1.2×） |
| 4 | Sprite extract | 10k / 50k Sprite | 22.8 / 122 ms/帧 | **1.44 / 9.9** | – | 帧 27.7→6.2 / 146→34 ms | 0 | 低 | **TS** |
| 5 | 动画 apply | 100 角色 ×60 关节，2 clip | 15.9 ms/帧 | **3.48** | 1.57 | 帧 20.9→7.9→6.0 ms；Parallel 7.1→3.7→2.6 | 24 KB（12，含 FNV 等） | 中：每个 Worker 一份实例与 clip；列要拷进拷出 | **TS 先行，WASM 第二批** |
| 6 | 弹簧骨 | 20 模型 ×30 链 ×5 关节 | 29.1 ms/帧 | **15.5**（只改 `globalMatrix`） | – | 帧 33→19 ms，读列改掉还能再降 | 0 | 低 | **TS** |
| 7 | Transform 传播（层级） | 100k，10 节点树 | 55 ms（Parallel 22） | **30（9.7）** | – | 帧 55.7→30.6；Parallel 23.3→11.0 | 0 | 低 | **TS** |
| 8 | Transform 传播（平铺） | 100k 根 | 7.2 ms | 内核 1.40 | 内核 1.03 | WASM 只比 TS 快 1.36× | – | – | **TS** |
| 9 | glTF 拼装、切线角点 | tangent-100k | 1481 ms（含 DAG、SDF） | 1038 | – | 与 1–3 合并：783 | 0 | 低 | **TS** |
| 10 | 物理插值 | 2000 动态体 | 10.8 ms/帧 | 8.75（只改 `globalMatrix`） | – | Jolt 本身已是 WASM；慢在游标每次读列都分配数组 | 0 | 低 | **TS** |
| 11 | FNV-1a 64 | 28 MB 源文件 | 287 ms | **65** | 30 | 新文件拿 Asset Id 时一次 | – | 低 | **TS**（10 行） |
| 12 | 文字引擎改 -O2/-O3 | 2000 条新文本 | 95 ms shape | – | 77–94 | 1.2× 或没有 | +390 / +510 KB | – | **不动** |
| 13 | World Hash / saveScene / loadScene | 50k Entity | 270 / 298 / 302 ms | – | – | FNV 只占 ~4%，其余是对象与编码 | – | – | **不动** |
| 14 | TOML 解析 / 生成 | 50k（7.9 MB） | 180 / 234 ms | – | – | 产物是 JS 对象，跨边界反而更贵 | – | – | **不动** |

## 1 导入与烘焙

### 合计（ms，Node；输出摘要四列全部相同）

| 输入 | 现状 | 全 TS 修复 | 推荐（TS + WASM 图片/SDF） | 全 WASM（DAG 也进 C++） |
|---|---|---|---|---|
| blob 10k | 219 | 182 | 89 | 78 |
| blob 100k | 971 [895–1109] | 648 | 445 | 401 |
| terrain 100k | 676 | 477 | 350 | 313 |
| tangent 100k | 1481 | 1038 | 783 | 724 |
| 无法线 100k | 1238 | 830 | – | 561 |
| VRM（描边法线）100k | 1001 | 674 | – | 429 |
| 50×10k | 8518 [8344–8665] | 7420 | 3975 | 3875 |
| blob 500k | 5026 | 2591 | 1901 | 1684 |
| blob 1M | 12196 [11825–13040] | 4972 | 3909 | 3126 |
| terrain 1M | 11488 | – | – | – |
| blob 2M | 39995 [38741–40486] | 10147 | 7819 | 6700 |
| station.glb | 6521 | 5238 | 3635 | 3441 |
| hall.glb | 6275 | 4771 | 2006 | 1954 |

Chromium（Vite dev server，同样 5 次）：

| 输入 | 现状 | TS | 推荐 | 全 WASM |
|---|---|---|---|---|
| blob 100k | 847 | 678 | – | 377 |
| 50×10k | 8375 | 8016 | 3988 | 3790 |
| blob 1M | 11289 | 4759 | 3725 | 3048 |
| hall.glb | 7238 | 5196 | 2018 | 1976 |
| station.glb | 6066 | 5321 | 3389 | 3191 |

四列的输出摘要在 Chromium 里也相同。占比（现状 CPU profile）：50×10k 里 SDF 76%；hall 里图片约 70%、SDF 17%；100k 里 SDF 45%；1M 里 DAG 63%（大半是 meshoptimizer 的 JS 胶水）、SDF 31%。

`icicle bake` 冷缓存：hello 472、particles 594、realtime-gi 620、showcase 654、ui-upscale 484、virtual-geometry 690 ms，其中 CLI 启动就占 456 ms；示例的资产太小，没有可收的热点。sculptures.glb 98 ms。Import Cache 命中（1M 网格，内存文件）17–26 ms，SHA-256 已是原生（28 MB 17 ms）。

导入在 App Thread 上跑（`asset.ts` 直接 await `importCached`）：浏览器里这些毫秒就是卡住的帧。把导入挪进 Worker 与 WASM 无关，但收益可以叠加，另议。

### Mesh SDF（WASM）

- 慢在：`BvhNode` 是对象数组，`closestPointOnTriangle` 写一个 8 字段对象，顶点焊接与边用字符串键 `Map`，闭合性不足时每个体素对 ≤512 个三角形做 `hypot` + `atan2`。
- 只改 TS（平铺 BVH、整数键、以前一个体素的最近三角形为初始上界）：1.1–2.2×。主循环是查询本身，SIMD 才能再压。
- 原型：同一算法用 `double`，二叉 BVH 收成 4 叉，`f32x4` 测盒与三角形平面作保守下界（放宽 2e-6 × 最大坐标），幸存者再用 `f64` 精确算；缠绕数改成复数连乘数穿越次数，不用 `atan2`。`Math.hypot` 按 V8 的 Kahan 写法移植。**全部输入共数百万体素，0 个不同**。注意 `f32x4.max` 在 x64 上很贵，改 `f32x4.pmax` 就快了 20%。
- 数据：字节进字节出（positions、indices、uvs → 体素），一次拷贝 < 1 ms/10 万三角形；每个 Section 独立，Worker 各自实例化即可并行。
- 要改：原型按最坏情况分配，约 650 B/三角形（2M 三角形 1.3 GB）；实现时先数顶点与边再分配，烘焙完丢弃实例（WASM 内存不收缩）。
- 确定性：结果不再依赖 `Math.acos/atan2/hypot` 的引擎实现，跨浏览器一致，ADR-0003 只会更强。

### 图片（WASM）

ms，Node，7 次中位（Chromium 的 2K PNG 428→333→106、2K JPEG 302→255→81、1500² JPEG 519→253→118、4K JPEG 1225→846→245）：

| 文件 | 现状 | TS 修复 | WASM |
|---|---|---|---|
| 1K PNG | 103 | 88 | 27 |
| 2K PNG | 386 | 311 | 105 |
| 2K PNG RGBA | 419 | 345 | 116 |
| 1500² PNG（要重采样） | 551 | 295 | 133 |
| 4K PNG | 1323 | 890 | 312 |
| 1K JPEG | 109 | 85 | 19 |
| 2K JPEG | 299 | 199 | 77 |
| 2K JPEG q95 4:2:0 | 318 | 273 | 73 |
| 2K JPEG 渐进 4:4:4 | 482 | 409 | 124 |
| 1500² JPEG | 517 | 259 | 114 |
| 4K JPEG | 1173 | 766 | 238 |

- PNG：libdeflate 1.25 解压 + 自写去滤波；JPEG：把 jpeg-js 的整数 IDCT、最近邻色度上采样、YCbCr 公式原样移植（256³ 组输入穷举，0 处不同），哈夫曼改 9 位查表，列方向 IDCT 用 SIMD。mip：`f64x2` 求和再舍入到 f32，与 JS 相同；两张 sRGB 表由 JS 算好传入。11 个文件摘要全部相同。
- 现状还有上限：jpeg-js 每块一个 `Int32Array`，512 MB 内存上限。
- 原型不接的格式（16 位、<8 位灰度、交织、CMYK）返回空、退回 JS。实现时要么补齐、要么保留 JS 路径；坏文件的错误信息照旧由 JS 路径给出。
- 依赖：libdeflate（MIT）只编入 4 个文件。最后可以删掉 jpeg-js；fast-png 仍被 `Host` 的 PNG 编解码使用。
- TS 侧另有 `DecompressionStream`（inflate 是确定的），但只省 inflate 那一段，且变成异步。不如 WASM。

### Cluster DAG（TS）

- meshoptimizer 已是 WASM，慢在它的 JS 接口：`simplifyWithAttributes`、`buildMeshletsFlex`、`computeMeshletBounds` **每个组都拷贝整个网格的顶点**。按组压实顶点（按首次使用的次序，与 `Sparse` 内部的重映射同序）之后逐字节一致；边表改开放寻址。DAG 10k/100k/500k/1M：32/336/2716/7664 → 25/229/1245/2546 ms。
- 整个 DAG 写成 C++（静态链接 meshoptimizer 1.3，逐字节一致）：20/195/987/2068 ms，只比 TS 快 1.2×，体积 109 KB，还要跟着 npm 的 meshoptimizer 一起升级。**不做**。将来 1M 级的 0.5 s 值得再谈时，它是现成的。
- glTF 拼装：切线角点的字符串键、每顶点的数组、`bounds` 的三次 `filter`，全部是 TS 修复（tangent-100k 与 station 各省 0.3–1 s）。mikktspace 已是 WASM。

## 2 运行时每帧

单线程 / Parallel（默认 14 Worker），120 步中位：

| 负载 | Single | Parallel | 主要系统 |
|---|---|---|---|
| 平铺 10k / 100k 移动 | 0.86 / 9.3 | 1.6 / 8.0 | propagate 0.65 / 7.1 |
| 10 节点树 10k / 100k | 3.1 / 55 | 1.5 / 22 | propagate 3.1 / 54 |
| 100 角色 ×60 关节，2 clip，52 形变 | 20.9 | 7.1 | apply.Transform 15.9 / 4.9 |
| 20 模型弹簧骨（3000 关节） | 33 | 17 | springBone 29 / 13.3 |
| Sprite 10k / 50k | 27.7 / 146 | – | sprite.extract 22.8 / 122；sort2d.keys 3.8 / 18.9 |
| 物理 2000 箱 | 12.4 | – | physics.interpolate 10.8 |
| 10k 实例渲染（真 GPU，9001 在动） | 5.9 | – | propagate 2.8、extract 1.6、render 1.1–1.3 |
| spawn / despawn 50k | 106 / 29 | – | – |

原因几乎都是同一个：游标读写一个 `vec3`/`vec4`/`mat` 字段就新建一个数组，再加上每 Entity 的 `Map`、`find`、解构与 `Object.entries`。

- **列的默认值是异或存放的**（零字 = 默认值）。任何直接读写列的代码（TS 或 C++）都要异或掩码；漏掉会得到看似合理的错值。
- 100k 树：`Query.any()` 每个 Slice 扫一遍所有 Chunk（3128 Slice × 4 个查询），按 World tick 缓存一行就省 45%。剩下的是实体表随机访问（`loc` 返回元组、`Math.floor(e / 2^32)`）。要 C++ 化就得把 Entity 表与 Page 放进一块共享 `WebAssembly.Memory`，动 ADR-0007/0011 的地基，不做。
- 平铺矩阵：列拷进拷出加上调用是 1.03 ms/100k，TS 直读列 1.40 ms，逐位一致；瓶颈是内存带宽。
- 动画：TS 版按 Chunk 直写列、缓存 player 与键位，World Hash 不变；C++ 版 clip 一次传入、每 Chunk 拷列（256 行 12 KB ≈ 1 µs）、`sin/acos` 用 musl，World Hash 也不变。每个 Task Pool Worker 各需实例（24 KB）与一份 clip。
- 弹簧骨：`globalMatrix` 每次新建两个 `Float64Array(12)` 再 `Array.from`，改成标量就 29→15.5；剩下的大头是游标取列，也是 TS 的事。
- 粒子在 GPU 上，CPU 侧没有热点。

## 3 Editor 与启动

10k Entity 的 Project，1920×1080，真 GPU：空闲 1.06 ms、滚动 Hierarchy 1.22、指针移动 5.98 [max 31]、主题切换 8.4 [max 11.2]、改选择 8.3 [15.1]、编辑 6.7、Hierarchy 增长 10.7 [89]。CPU profile 是平的（最高一项 GC 4.4%，文字引擎 3.6%），没有超过 0.5 ms/帧的单个函数。

启动：模块加载 400、Host 与两个 App 400、首帧与管线 190 ms。按包：core 313、Node 模块加载 217、WASM（文字引擎，首批字形）213、gpu 126、ui 124、wesl 76、smol-toml 45 ms。WESL 链接 76 ms，分散且是第三方 JS，不值得。文字引擎从 -Oz 改 -O2/-O3 只让 shape 快 1.0–1.2×，栅格化没变，代价 +390/+510 KB；保持 -Oz。

## 4 落地约束

- 加载：照 `packages/text` 的 `readBytes(new URL("../wasm/x.wasm", import.meta.url))`，裸 Node、Vite、Vitest、Worker 都可用；原型里的顶层 await 不要照搬，应在导入第一次用到时惰性 `await`。编译加实例化 < 0.5 ms。
- 接口：两个深模块，各一个函数：`bakeMeshSdf(positions, indices, uvs, options)`（签名不变，变异步或先备好实例）与 `decodeImage(bytes)` / `wrapLevels(image, nearest, srgb)`。调用方与测试都不用改。
- 陷阱：实参里先取 `memory.buffer` 再调用会分配的导出，视图会脱离；先求指针，再建视图。
- 产物提交进仓库，`scripts/build-wasm.sh` 固定 wasi-sdk 34 与 libdeflate 1.25 的 sha256，测试照 `packages/text` 校验产物哈希与体积。两者可以编成一个 `icicle-import.wasm`（约 68 KB）。
- 版本：输出逐字节相同，Importer 版本不必升。
- 桌面有原生插件，但浏览器必须同样可用，所以不做第二份原生实现。
- 金标准：对照现有 TS 实现的字节，至少覆盖上表文件；TS 的 SDF 与 JPEG 可以只留在测试里作参照，或删掉并固定摘要。

## 5 没有测

SIMD 变体之外的 relaxed-simd；Firefox/Safari；真实 VRM 角色（用合成负载代替）；Editor 的浏览器版；导入放进 Worker 后的收益；World Hash 原型（按 profile 判定不值）。TOML、Scene、JSON 没有写原型。
