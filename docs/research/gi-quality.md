# 研究：实时漫反射 GI 的质量差距（对照 RTXGI、Flax、Godot、Wicked、Brixelizer、Lumen、APV、Solari、kajiya、GTAO/DFAO）

- 调研日期：2026-11-30；我方基线 `main@5516411c`
- 方法：逐文件阅读一手源码（浅克隆在 `~/.cache/icicle-gi/src/`，只读、从不执行）、论文与讲义 PDF；我方数值用本仓库自己的 `bakeMeshSdf` / `deterministicRayRotation` 与一段复现 `update_irradiance` 公式的脚本实测（标 **[实测]**）。没有依据的数字标 **[估算]**。`:n` 行号在外部仓库均以 §9 的 commit 为准。
- 限制：RTXGI 是专有许可，这里只描述其行为，不复制代码。没有读 UE 源码；Lumen 只用 SIGGRAPH 2022 讲义（2021 的 pptx 返回 HTTP 406，未取得，其内容以 2022 讲义的回顾部分为准）。HDDAGI 不在 Godot master 内（PR #86267 未合入），只看了 SDFGI。没有做 GPU 帧时测量。
- 行号：`ddgi.ts` 等无前缀的路径是 `packages/render/src/gi/`。外部引用的仓库、commit 与 URL 见 §9。

---

## TL;DR

1. **最伤画质的不是 DDGI，而是喂给它的 SDF 与时域估计。** 10 × 3 × 0.2 m 的封闭墙烘焙后**没有任何负值**（最小 SDF +0.069 m）[实测]，sun 阴影射线（阈值 0.1 体素 = 0.025 m）会直接穿过；10 m 的单面地板则被抬高 0.388 m [实测]。两者同源：`bake-sdf.ts:554` 的 margin 对每个轴都用最长轴的体素。
2. **时域**：`max(h, 0.985)`（`ddgi.ts:405`）让用户的 hysteresis 失效；叠加 firefly 阻尼，0→1 的阶跃要 **292 帧**才到 90%，5→0 要 **383 帧** [实测]（RTXGI 0.97：76 帧，还会自适应加速）。新探针没有自己的历史年龄，固定住一帧噪声。阻尼同时丢能量：2 倍均值的尖峰（p=0.5）保留 100%，p=0.1 的 10 倍尖峰只剩 **55%**，暗处 p=0.1 的只剩 **26%** [实测]。
3. **采样**：Chebyshev 指数 2 + 二次 crush（RTXGI/Flax/Wicked 都是三次 + 三次 crush），被遮挡探针权重高 5–80 倍；`sum_w` 小于 0.008 或 ≥5 个 fallback 时切到**不看可见性**的平均，这是穿墙漏光与硬边斑块的来源。
4. **结构**：所有引擎都认为只靠探针 irradiance 做不出小尺度遮挡。Majercik 2019 自己就乘 SSAO；Lumen 2021 起用屏幕探针最终聚集替换 irradiance field，把探针降级为 2 m 以外的 world radiance cache；Brixelizer GI、kajiya、Solari 都是屏幕空间聚集 + 世界缓存。我们连 SSAO 都没有。
5. **先做的事（性价比序）**：逐轴 SDF margin + 阴影 expand → 步数耗尽按命中处理 + 分级联区间 → 逐探针年龄与自适应 hysteresis → 采样权重与级联对齐 → GTAO（bent normal + multi-bounce）→ 增量 Global SDF → 预算化射线 → 屏幕探针最终聚集。

---

## 1. 逐阶段对照表

### 1.1 场景 SDF：分辨率与体素

| 项 | 分辨率 / 体素 | 级联 | 依据 |
|---|---|---|---|
| **我方 medium** | 64³，2 级联，半径 8/24 m → 体素 0.25 / 0.75 m | 2 | `ddgi.ts:46-79` |
| **我方 high** | 80³，3 级联 → 0.2 / 0.6 / 1.8 m | 3 | 同上 |
| Flax | 128/128/192/256，按质量 2/3/4/4 级联，比例 1/2.5/5/10；逐级联独立 volume | 2–4 | `GlobalSignDistanceFieldPass.cpp` |
| Godot SDFGI | 128³ 每级联，cell 由 Environment 设定，y 比例 75% | 默认 6，最多 8 | `gi.h:562-567,663-678`（`CASCADE_SIZE 128`、`PROBE_DIVISOR 16`）|
| UE DFAO | mesh SDF ≤50³；Global SDF 4 级 clipmap，各 128³ | 4 | DFAO 2015 |
| Brixelizer | 稀疏 brick，64³ 级联 × 最多 24，图集 512³ | 24 | `ffx_brixelizer_host_gpu_shared.h:28-49` |
| kajiya | 硬件 RT 三角形，没有 SDF；ircache 12 × 32³ clipmap | 12 | `docs/gi-overview.md` |
| Mesh SDF（我方） | `DEFAULT_RESOLUTION 16` 的最长轴、最短轴 ≥8，**与尺寸无关**；margin 2 个"最长轴体素" | — | `bake-sdf.ts:369-373,548-561` |
| Mesh SDF（Flax） | **10 cm/体素**，每轴 4–256；margin 明确关掉（`#if 0`） | — | `ModelTool.cpp:257-264` |

### 1.2 保守命中、厚度与薄几何

| | 主射线命中 | 步进 / 步数 | 薄几何做法 | 阴影 expand |
|---|---|---|---|---|
| **我方** | `d < 0.5·voxel·sat(t/voxel)` | `max(d,0.25 voxel)`；**全程共 48 步**，跨级联共享；耗尽 = **miss（天空）** | 单面网格（`minExt<0.25 体素` 或开放边 >20%）烘焙时减 `0.5·最大体素` 的壳（`bake-sdf.ts:548,561,623`） | **没有**；`d≤0.1 voxel` 才算命中；起点 1.25 voxel；16 步；耗尽 = **亮**（`global-sdf.wesl.ts:185-213`） |
| Flax | 同式 `d < 0.5 voxel·sat(t/voxel)` | 最小步 = **1 voxel**，**每级联 100 步**，分级联区间 + 远处用 mip 加速（`GlobalSignDistanceField.hlsl:266-334`） | 不烘壳；逐级联 `cascadeTraceStartBias` 1–2 | 同一套 trace + 起点偏移 |
| Lumen | 半体素**对角线**，从射线起点 0 线性增加，阴影射线末端衰减；反射变体 `expand=min(MaxExpand, dist)` | 近处走 mesh SDF、远处走 Global SDF | 单面：4 个体素后视为"虚拟表面"翻面；树叶有 coverage 通道 | 有，末端衰减 | 
| DFAO 2015 | — | — | 薄物体**必须有负值 texel**；只支持统一缩放；>50% 背面命中 = 内部 | — |
| Godot | 探针射线 `d < 0.05 voxel`（`sdfgi_integrate.glsl:228`） | 按 SDF 走到级联边界再换级联 | 体素化几何至少 1 体素厚 | 无；`d < 0.001` 命中，`occlusion=min(occlusion,d)`（`sdfgi_direct_light.glsl:402-417`） |
| Brixelizer | 逐级联 AABB 树 + brick SDF 步进（命中阈值未核对） | — | — | — |

### 1.3 增量更新

| | 策略 |
|---|---|
| **我方** | `inject` 每帧遍历**全部体素 × 全部实例**（`global-sdf.ts:89-191`），无 dirty chunk、无实例剔除（ADR-0054 写着只更脏块）。medium 524k 体素 × N |
| Flax | 32³ chunk 的 dirty 标记；静态/动态分层；**每帧最多 1 个级联**；mip ÷4 + 5 次 flood fill |
| Godot | 滚动，只注入新进入的切片；静态体素增量累积光照 |
| DFAO | 滚动更新脏区，平均近 0，最差（传送）约 7 ms |
| Brixelizer | 静态 / 动态级联分开，逐实例可限 `maxCascade` 以免小物体进粗级联 |

### 1.4 命中点着色：反照率、自发光、法线、直接光、阴影

| | 反照率/自发光来源 | 命中法线 | 直接光 | 阴影 |
|---|---|---|---|---|
| **我方** | 共位 `rgba8unorm` + `.gba` HDR 自发光；最近实例取色（`abs(d)≤2.5 voxel`）；albedo ≤0.95 再 ≤0.9 | SDF 梯度 ±0.5 voxel | **仅 sun**（引擎只有一盏太阳 + 半球天空，无点/聚光灯，无环境贴图 → 引擎级缺口，不算 GI 偏差） | SDF trace，k=6 软阴影，16 步 |
| Flax | 表面图集 GBuffer（逐 texel，cards），命中取图；albedo `min(…,0.9)`（`GlobalSurfaceAtlas.shader:163`），带 **depth/normal 有效性检验**（`.hlsl:131-187`）| GBuffer 法线 | 全部光源（方向 + 局部） | SDF 阴影 |
| Godot | 每体素反照率/自发光；**6 方向各向异性光**，按命中法线取（`sdfgi_integrate.glsl:260-267`） | 体素梯度 | 方向/点/聚光/面光；静态/动态分体素增量（`sdfgi_direct_light.glsl:318-445`） | SDF |
| Lumen | Surface cache 卡片 + voxel lighting 4 clipmap 64³ × **6 方向**辐射（Global SDF 命中用）| — | 1024² 直接光 texel 预算 /512² 间接，8 光/tile；背面 = 黑 | mesh/global SDF |
| Wicked | 光追三角形，材质贴图 | 三角形 | 全部光种类，**随机选光** + any-hit 阴影 | 硬件光追 |
| RTXGI | 由宿主着色；SDK 只规定编码 | — | 宿主 | 宿主 |
| kajiya / Solari | 光追三角形；世界缓存给间接（Solari 需要硬件 ray query） | 三角形 | 太阳、自发光（ReSTIR） | 光追 |
| Brixelizer GI | **上一帧已着色的屏幕输出**注入 brick 内辐射缓存（屏外靠世界 SH） | 屏幕 | 隐含在上一帧里（多弹自动） | — |

- **萤火虫（能量偏差）**：我方 `max(abs Δ) > max(0.25·prev, 0.1)` 时收缩 Δ，**正负都收缩、幅度不同**，所以有偏（数字见 §8）。Wicked 只截上侧 `shortMean+0.1+8σ`（`ShaderInterop_DDGI.h:390-443`，仍有偏但阈值随方差变）。RTXGI 只对变亮且亮度差 >0.1 的 Δ×0.25。kajiya ≤10× 裁剪、W clamp 10，文档承认使角落变暗。
- **自发光膨胀**：所读源码/讲义里都没有看到面积补偿；光追（Wicked、kajiya、Solari）不膨胀，Godot 体素化至少 1 体素，Lumen/Flax 用卡片 texel。我方有烘焙壳、expand、最近实例取色三重膨胀。

### 1.5 射线数量、分布、预算、探针间距、级联

| | 射线/探针 | 分布 | 预算 | 间距 | 级联混合 |
|---|---|---|---|---|---|
| **我方** | test 32 / low 96 / medium 128 / high 192（共 524k / 1.18M 每帧） | 球面 Fibonacci + 探针 hash 四元数 + 每帧旋转 | **每帧全部活动探针全射线** | 1.0 m × 3ⁿ | 0.5 间距 box 边，对齐 snapped 原点 |
| RTXGI | 256 默认；32 条**固定**射线专供 relocation/classification 且不进混合 | Fibonacci + 随机旋转 | 变量标记 variability 可停更 | 文档建议 2–3 m（`DDGIVolume.md:799`） | 体积外 1 间距淡出 |
| Flax | 96/128/192/256 质量档，**attention**（视向 + 距离 + 不稳定度）到最少 16（`DDGI.shader:29,94-99`）；级联更新频率 {2,3,5,7}，每帧 ≤2 个级联 | 探针逐旋转 | 有 | 每级联 ~20 探针，比例 {1,3,6,10}，y ×0.8 | 2 探针 + dithering，**BlendOrigin 不 snap** |
| Godot | 8 体素/探针（1.6 m 起）；默认 16 射线，按历史帧分摊 | vogel 球 + 逐探针偏移 | 每帧更新部分，历史环形缓冲 | 1.6 m | 2 探针，按半径 |
| Wicked | ≤512，按 **inconsistency** 分配；视锥外 ×0.1；桶 4（`ddgi_rayallocationCS`） | 随机 | 有 | 32×8×32 全场景 | 单体积 |
| Majercik 2021 | Sleeping 探针省 30–50% | 球面 Fibonacci | 4 态状态机 + 场景启发式 | — | 级联混合区紧一格、以相机为中心防 pop |
| Lumen | 屏幕探针 1/16 res、8×8 oct，**按 BRDF/历史重要性采样** | 结构化 | 每探针 64 射线 | 屏幕 16 px；world 32×32 oct | — |
| kajiya | 近端 half-res 1 spp + ReSTIR；ircache 每帧 4 采样 + 4 验证 | — | M clamp 30 | — | 12 级 clipmap |

### 1.6 编码、归一化、texel 尺寸

| | irradiance texel | 编码 | 归一化 | 距离 |
|---|---|---|---|---|
| **我方** | 6×6（+1 px 边） | 存线性 E/π，线性时域混合，采样时 sqrt→平方插值（ADR 写 γ=5，代码是线性 + sqrt） | Σ(L·cos)/Σcos；背面射线跳过 | 14×14（+1），pow 10，clamp **1.5·spacing** |
| RTXGI | 宿主配置，无默认（`-1`） | γ=5 存，采样 γ/2 幂再平方，×2π（`Irradiance.hlsl:183-195`） | 背面 ≥10% 整个放弃更新 | 指数 **50**；maxDist `length(spacing)·1.5`（立方 = **2.6·spacing**） |
| Flax | 6 / 14 / 14（irradiance / distance / radiance） | `DDGI_SRGB_BLENDING 2` = 存线性、采样 sqrt/平方（**与我方同**） | 采样 ×2π；背面 ≥10% 放弃 | pow **10**，clamp 1.5·spacing |
| Wicked | 无 irradiance 图集：**L1 SH**；统计 8×8 | 整个 SH 加权 | — | pow **64**，lerp 0.02；KEEP_DISTANCE 0.1 |
| Godot | 6×6 oct + SH 积分、环形缓冲平均（**没有 EMA**） | E5B9G9R9 | — | 用体素遮挡纹理代替距离矩（`gi.glsl:233-247`） |
| Majercik 2019/2021 | 8×8 / 16×16 | γ=5（2021） | 余弦加权 | 余弦幂锐化，权重 <0.001 的 texel 不更新（2019） |

### 1.7 hysteresis、自适应、逐探针年龄

| | 基础 hysteresis | 变化检测 | 新探针/重定位后 |
|---|---|---|---|
| **我方** | `min(max(h,0.985), frame/(frame+1))`，frame 是**全局帧计数** | 仅阻尼（反而更慢） | 1 帧估计 → 直接 0.985；仅 `moved>0.25 spacing && 段被挡` 才清 |
| RTXGI | 0.97；单 texel 最大差（γ 空间）>0.25 变暗 → −0.75；variability 停更 | 有（`ProbeBlendingCS.hlsl:523-552`） | 滚动平面整体清空（:371-387），history 黑 = h 0 |
| Flax | slow 0.97 / fast ≤0.98；Δ>0.5 → ×0.5；距离不稳定 >0.5 → ×0.5；`lerp(slow,fast,attention³)`（:847-859） | 有 | `wasActivated` → h=0 |
| Wicked | 多尺度均值，短窗 0.08，`catchUp = smoothstep(relDiff·max(.02, inconsistency−.2))` ≥1/256 | 有，逐 texel | — |
| Majercik 2021 | texel Δ>0.25 → −0.15；>0.8 → 0；小光 −15%×4 帧、大光 −50%×10 帧、大物体 −50%×7 帧 | 有 | Newly Awake h=0，初始化 traces 5 帧 |
| Godot | 环形缓冲平均 | — | **新滚动探针取自父级联**（`sdfgi_integrate.glsl:508-565`） |
| Solari | 按样本数的 1/n + luminance-delta 降上限（`world_cache_*` :57-61） | 有 | 逐 cell 年龄 |
| kajiya | 逐采样验证每 3 帧；M clamp 30 | ReSTIR 验证 | ircache 按 rank 投票 |
| Unity Surface Cache | 短 hysteresis + 方差漂移权重（`Estimation.compute:69-130`）；滤波 0.9–0.95 | 有 | 逐 patch 初始化标志 |

### 1.8 表面偏移、Chebyshev、权重、crush、trilinear

| | 我方 | RTXGI | Flax | Wicked | Majercik |
|---|---|---|---|---|---|
| bias | `(n·0.04 + v·0.1)·spacing` | 常数**世界米** n 0.1 + v 0.1（头文件默认，建议按场景调 `DDGIVolume.md:803`） | `(n·0.2+v·0.8)·0.6·spacing·0.2` | `n·0.001` | `(n·0.2+ωo·0.8)·0.75·minSpacing·0.3` |
| wrap | `((n·d+1)/2)²+0.2`（用**未偏移**方向） | 同式 +0.2 | 同 +0.2，`weights.x=max(b²,0.1)` | 同 | 同 |
| Chebyshev 指数 | **v²** | v³ | v³ | v³ | 正文未给 |
| 下限 | `max(w,0.001)`（crush 后再 1e-5；即 cheb 为 0 时最终 1e-5） | `max(cheb,0.05)`、1e-6 | min 0.001 | min 0.01 | — |
| crush（w<0.2） | **w²/0.2**（二次，`w*=w/0.2`） | w³/0.04（三次） | 三次（:263-265） | 三次 | 正文未给 |
| 距离缩放 | dist·0.95 | — | — | — | — |
| trilinear | `sat(xyz·2)` | 每轴 max 0.001 | `sat(xyz·2)` | 普通 | 正文未给 |
| 兜底 | `smoothstep(2e-4,8e-3,Σw)` 切到不加权平均；`fallback≥5` 强制 | 无（权重非 0 即可） | `fallbacks≥5` 同 | 无 | 无 |
| **实际后果** | V=0.5 时权重 0.25 vs 三次 + 三次 crush 0.049（**5×**）；V=0.3 时 0.0405 vs 0.0005（**83×**；RTXGI 因 0.05 下限，为 0.0031，13×）。均不含 wrap 因子 | | | | |

### 1.9 relocation 与 classification

| | 我方 | RTXGI | Flax | Wicked |
|---|---|---|---|---|
| 位移 | 每轴 ±0.45·spacing 网格搜索 4³，最远 0.78 spacing；deadzone **锁住不回** | 固定射线；背面 >25% 移出 + 0.5·minFront；正常后**回原位**（:215-221）；椭球 0.45 | 距离限 {1.1,2.3,2.5,2.5}、relocate {0.4,0.5,0.6,0.7}·spacing 网格 ±0.707 | offset lerp 0.01，±0.5 cell |
| 停用 | 仅"在里面" | 背面 >25% 或体素平面内无几何 | 远离几何 inactive（:250）+ 空区 8 fallback | 无 |
| 停用后 | JFA 找最近活动探针（**不看墙**） | 完全跳过（:105） | JFA，≤1 cell 才看可见性 | — |

### 1.10 多次弹射能量、体积外

| | 多弹 | 体积外 / 级联外 |
|---|---|---|
| **我方** | `bounce = min(0.85, 0.9)`；albedo ≤0.9；prev E/π；级联外 = 0 | 末级外 → 半球；miss → 半球 |
| RTXGI | 宿主在命中点采样 DDGIVolume | 1 间距淡出，外面由宿主兜底 |
| Flax | 表面图集内注入探针 irradiance，albedo ≤0.9 | 专用外部探针 + 天空盒（:280-291） |
| Godot | `bounce_feedback 0.5` | — |
| Lumen | Surface cache 二次弹探针 4×4，时域 ≤4 帧，平面 + 探针深度可见性权重 | — |
| Brixelizer GI | 上一帧屏幕自动多弹 | 屏外世界 SH |
| Wicked | `energy_conservation 0.95`（`ddgi_raytraceCS.hlsl:495`） | 单体积，场景包围盒 |

### 1.11 小尺度遮挡、bent normal、屏幕空间聚集

| | 方案 | 关键参数 | 报告 GPU 时间 |
|---|---|---|---|
| **我方** | **没有** AO / 屏幕 GI；只有材质 AO 贴图乘（`s.occlusion`） | — | 0 |
| Majercik 2019 | SSAO 变体调制 | — | — |
| Lumen | 短程 AO 16 px（时域之后）+ 屏幕探针最终聚集 | 1/16 res、8×8 oct、3×3 探针空间滤波（=48² px）、重要性采样、近场屏幕 trace → mesh SDF → Global SDF → world cache（>2 m） | PS5 1080p：surface cache 0.47/0.93 + 最终聚集 2.07/3.46（High/Epic，Nanite 演示，共 2.77/4.63）；Lyra 4.29/8.70；Matrix（HWRT）6.38/11.31 |
| DFAO | 9 cone，10 m，1/8 res trace + 1/2 滤波 + 4× 时域 | bent normal 用于天光 SH 与镜面 cone/cone | HD7870 3.44 ms（global cones 0.29）；PS4 3.7 ms |
| GTAO 2016 | 半 res、1 slice、12 采样、4×4 空间 × 6 时域旋转 = 96 方向 | multi-bounce 多项式；bent normal 锥 αv=arccos√(1−A) | 0.5 ms PS4 1080p |
| XeGTAO | 全 res 3 slice × 6，半径 ×1.457，falloff 0.615，final pow 2.2，Hilbert+R2 | bent normal 可选 | High 1.4 ms 4K RTX3070；0.56 ms 1080p RTX2060；iGPU 2.39 ms；Medium ≈ 2/3 |
| Brixelizer GI | 8×8 px 屏幕探针、8×8 oct、时域 1/4、SH 世界缓存 | 内部分辨率 + 上采样 | 文档未报 |
| kajiya | half-res ReSTIR GI + 近场分离 + SSAO 作**滤波引导**（不乘） | 近端验证 1/3 帧 | RX 6800XT 1080p 总 8.4 ms：间接漫反射 ~2.3、ircache ~0.55、SSAO ~0.17、反射 ~2.2、太阳阴影 0.52 |
| Unity HDRP SSGI | 1 ray/4 px（half）或 1/px；clamp 7.0；深度差 0.1；未命中落探针/天空 | 时空去噪 | 未报数字 |
| APV | 无 AO；偏移 + validity mask + virtual offset/dilation 抑漏 | 采样噪声可选 | — |

### 1.12 镜面、最终滤波

| | 粗糙镜面 | 最终滤波 |
|---|---|---|
| **我方** | `irradiance(reflect)·mix(1,0.85,rough)` × f0（`ddgi-binding.ts:658-662`、`shading-models.ts:159-162`），无 radiance 图集、无 DFG、无 SO | 无（探针平滑） |
| Flax | 14×14 radiance 图集，box 模糊按粗糙度 0.4–1 + 哈希噪声；cos^4 预滤波（:359-425） | 抖动 |
| Godot | 辐射 oct → 粗糙 >0.2 混 irradiance；<0.2 走 SDF 反射 trace（`gi.glsl:264-474`） | — |
| Lumen | >0.4 复用屏幕探针 radiance cache；更光滑的单独 trace | 时域（深度/法线拒绝，无邻域 clamp） |
| Brixelizer | quarter-res 预追踪 | 历史 clip 0.2，≤64 样本，模糊半径 8·(1−(n/64)⁴) |
| kajiya | ReSTIR 反射 | 时空 |

---

## 2. 我方偏差：很可能肉眼可见的质量 bug

按严重程度排序。"症状"是推断的观察现象。

| # | 偏差（位置） | 理由 | 症状 |
|---|---|---|---|
| **D1** | **封闭薄壁烘焙后无负值**：margin 用最长轴体素、薄轴只分到 8 格（`bake-sdf.ts:552-561`） | 10×3×0.2 m → min SDF +0.069；6×3×0.1 → +0.050；6×3×0.2 → +0.006 [实测]。DFAO 要求薄物体必有负 texel | 墙体对 sun 阴影透明、探针穿墙、室内漏光 |
| **D2** | **单面网格壳厚 0.5·最大体素**（`:561,623`） | 10 m 地板零面抬高 0.388 m、20 m 地板 0.775 m [实测] | 地面探针被判在内部；弹射面悬浮；墙角缺接触、物体"浮起" |
| **D3** | **阴影射线无 expand，阈值 0.1 体素，耗尽=亮**，k=6 软阴影、起点 1.25+0.75 体素（`global-sdf.wesl.ts:185-213`） | 命中门槛小于 SDF 采样误差；k=6 时无遮挡平面在仰角 <9.6° 也会被减光（5° 约 −48%）；16 步短程即耗尽 | 太阳从薄墙、接触处漏光；低太阳时受光面无故变暗 |
| **D4** | **主射线步数耗尽 = 天空**（48 步全程共享，最小步 0.25 体素；Flax 每级联 100 步、最小步 1 体素） | 掠射角 / 杂乱场景先耗尽 | 天空颜色从地面附近渗入、室内无故变亮 |
| **D5** | **非均匀缩放**：`min_scale` + 已加 margin 的 AABB（`global-sdf.ts:89-191`） | 单位立方缩放 10×3×0.2：面外约 1.37 m 仍被判命中 [实测]（另一轴 0.49 m） | 缩放墙体两端出现幽灵实体，暗条、光泄 |
| **D6** | **开放网格 >512 三角**用伪法线符号，AABB 内负域无界（`:644-650`）；未烘焙网格 = 实心 AABB | Lumen 4 体素后翻面、UE/Flax 用背面射线计数 | 大洞开口附近整片发黑；程序化/凹形房间内部全黑 |
| **D7** | **hysteresis 下限 0.985**（`ddgi.ts:405`，距离图集 `482` 同） + firefly 阻尼双向 | 90% 阶跃 292/309/383 帧（0→1/1→0/5→0）[实测]；距离图集也慢 → 移动物体留影 | 开灯、开门、日照变化拖尾数秒；移动物体鬼影 |
| **D8** | **无逐探针年龄**：`ramp` 用全局帧号；新探针 1 帧后即 0.985；无父级联初始化、无加射线 | RTXGI/Flax/Godot/Solari/Unity 均有 | 滚动或重定位后约 1 s 彩斑/闪烁 |
| **D9** | **firefly 阻尼有偏**（双向收缩，阈值含 0.1 绝对值） | 能量保留 p=0.2：63%；p=0.1：55%；暗场 p=0.1：26% [实测] | 自发光、小窗亮度偏低且与设置不成比例 |
| **D10** | **自发光能量不守恒**：体素最近实例取色 + 0.5 体素 expand + 壳；`min_radii` 级联 ≥1 丢小发光体 | 5 cm 灯管（r=0.025 m）被 0.125 m expand 放大：(r+e)/r = 6× 表面积 [推导] | 灯带过亮且离墙距离影响墙面；走远灯光突灭（级联 1 丢弃） |
| **D11** | **Chebyshev 指数 2 + 二次 crush + 低下限 + 无可见性兜底**（`ddgi-binding.ts:380-424`） | V=0.5 权重高 5×、V=0.3 高 83× | 墙后探针渗光；`sum_w` 阈值与 `fallback≥5` 处出现硬边块 |
| **D12** | **fallback 探针穿墙**（inactive → 最近活动，不看可见性；`≤1.01 cell` 才用 Chebyshev） | RTXGI 跳过；Flax 同设计 | 厚墙背后亮斑 |
| **D13** | **级联混合 0.5 间距、在 snapped 原点的盒边**（`294-307`） | Flax 2 探针 + 未 snap + dither；Majercik 以相机为中心 | 相机移动时级联边线跳变 |
| **D14** | **探针前移与 SDF 前移不等**（`ddgi.ts:1074-1096`、`global-sdf.ts:297-303`）：medium c0 SDF −4.4…11.6 m，探针 −2.9…12.1 m；Flax 移探针但不移 SDF | 前方探针落到 c1 SDF；转头重洗约 6 个平面的探针 | 转头时 GI 沸腾（叠加 D8） |
| **D15** | **距离 clamp 1.5·spacing + relocation 最远 0.78·spacing** | 无遮挡时均值也只有 1.5 s、方差≈0，而重定位后的 8 角探针最远可到 1.73+0.78 ≈ 2.5 s → cheb→0。RTXGI 的 2.6 s 正好盖住；sharpness 10 vs 50/64 | 稀疏空间可见探针被判遮挡，出现暗斑；接触遮挡糊 |
| **D16** | **relocation 不回原位、每轴限幅非椭球、历史不重置**（`526-661`） | RTXGI 有回位 | 门开关后探针卡在偏移位，局部残留错误 |
| **D17** | **镜面用 irradiance 查表**、AO 不参与 GI、无 DFG | §1.12 | 金属/光滑面发灰、角落无接触暗化 |
| **D18** | **表面缓存最近实例一色、无侧/法线信息** | Godot/Lumen 6 向；Flax 深度/法线检验 | 薄墙两面互相染色、自发光泄漏到邻面 |
| **D19** | **R3 旋转序列退化**：0.56984+0.43016=1，u₃≡1−u₂ | 旋转只覆盖 SO(3) 的二维子集：x 轴向的累计均值偏 −0.785 z、y 轴在 z 上方差 0 [实测]；正确 R3 = 0.8191725/0.6710436/0.5497005 | 时域均值有方向性偏差（轻微，因每帧集合本身近均匀） |
| **D20** | **距离偏置 `+0.5 voxel +0.05 spacing`**（`303`，抄自 Flax）：其中 `+0.5 voxel` 与 expand 抵消，净偏 ≈0.05·spacing（c0 0.05 m、c1 0.15 m）；t<1 voxel 时 expand 未满而过偏 | 掠近壁的探针略放松可见性 | 轻微漏光（低优先） |
| **D21** | **Global SDF 全量重建**（`global-sdf.ts:89-191`） | 成本锁死分辨率 0.25 m | 分辨率上不去，是 D1 的放大器 |
| **D22** | ADR 与代码不符：γ=5（实为线性 + sqrt）、脏块、albedo 0.95（实为 0.9）、sleep 分类 | 文档漂移 | — |

**不算 bug**：miss 只给半球天空、外部回退半球、无局部灯——引擎没有环境贴图/点光。分辨率 6×6/14×14、trilinear `sat(xyz·2)`、JFA 设计与 Flax 一致。

> 修正：先前印象"没有 G-buffer 法线"不准确。`forward-plus.ts:186` 的 prepass 已输出 view-space `icicle.sceneNormal`（`rgba16float`，插值几何法线）；visibility-buffer 路径在 `visResolve` 才写 normal（`visibility-buffer.ts:518`），AO 若需在 resolve 前则应由 depth 重建（XeGTAO 正是如此）。

---

## 3. 排序的改进方案（质量增益 / 成本，WebGPU compute，无硬件 RT）

约束核对：group 0–2 已用、group 3 = ddgi；片段阶段 13/16 sampled、6/8 storage buffer、4/4 bind group；storage 只用 `rgba16float`/`rgba8unorm`。下列成本为 **[估算]**，以 1080p、桌面中端 GPU 为参照，未测。ADR 列指 ADR-0054 的决定。

### R1 逐轴 SDF margin 与保守阴影（高增益，≈0 成本）—— 修 D1 D2 D3 D5
- 烘焙：margin 按**各轴自己**的体素：轴内部 n_i=max(4, round)，margin_i = 2·ext_i/n_i（ext≈0 的单面轴取 margin 0.05 m 或 0.5·最长轴体素的较小者），故 8 格薄轴恒有 4 格在内部、必有负值，壳厚 = `min(0.5·该轴体素, 0.05 m)`，其余加厚改为**运行时 expand**：`d − e`，`e=0.5·voxel·sat(t/voxel)`（阴影 `e` 上限 `0.5 voxel`，末端随 t→t_max 收敛到 0，同 Lumen）。
- 阴影：步数 32–48，命中 `d < e`；耗尽时若最后 `d < 1 voxel` 判遮挡，否则返回 `vis`；起点沿法线 0.75 体素 + 沿光 0.5 体素；k 从 6 升到 32（无遮挡平面只在仰角 <1.8° 才被误减光）。
- 非均匀缩放：`world_d = max(d_local·min_scale, 点到"未加 margin 的紧 AABB"的世界距离)`。两者都是真实距离的下界，取大仍保守；幽灵壳消失。紧 AABB 由 header 的 AABB 减 margin 得到。
- 符号（D6）：开放网格改用背面射线计数（Flax/DFAO），负值深度超过 4 体素时翻正（Lumen 的 wrap）；未烘焙网格运行时补烘，而不是实心 AABB。
- 分辨率：`clamp(ceil(ext/0.1 m), 8, 64)`（`.sdfResolution` 可覆盖）；每 mesh 4 B·64³ ≤ 1 MB。
- 成本：烘焙时间随体素数；运行时不变，阴影步数 ×2（约 +0.1–0.2 ms）。
- ADR：Mesh SDF 4 B/voxel 格式不变，改的是"厚壳"决定与像素分辨率决定。

### R2 主射线步数与级联区间（高增益，≈0）—— 修 D4
- 每级联单独计步（64–96 步）、按射线进入/离开级联的区间 [t0,t1]，最小步 `0.5·voxel`；**步数耗尽 → 回退到当前级联的粗一级再走 16 步；仍未收敛 → 视为命中**（不返回天空）。
- ADR：sphere trace 决定；不动资源。

### R3 时域：逐 texel 年龄 + 自适应 hysteresis（高增益，≈0）—— 修 D7 D8 D9
- irradiance 图集 alpha（现恒 1.0，免费）存样本数 n。`h = 1 − 1/min(n+1, N)`，N=32（≈0.97），即由用户 hysteresis 推出 N = 1/(1−h)，用户设置重新生效。距离图集（tier1 时是 `rg16float`，没有 alpha）读同探针 irradiance 图集的 n。
- 变化检测（sqrt 空间）：`rel = max abs(√new − √prev) / max(√prev, 0.05)`，`rel>0.25`→ n=min(n, N/4)；`rel>0.8`→ n=1（Majercik 阈值；逐 texel）。
- firefly：只钳**上侧**、按统计（Wicked：短均值 + 0.1 + 8σ）。短均值 + 方差需要第二张 `rgba16float`（irradiance update 多写 1 张 storage，未超 4）。过渡期可用"射线级"钳 `L ≤ 10·probeMean`。
- 新探针：n=0 → 首帧全部射线数 ×2（探针自身预算，见 R7）；父级联采样初始化（Godot）。距离：`abs(Δ)/prev>0.5` → 历史权重 ×0.5（Flax）。旋转常数换 R3：0.8191725/0.6710436/0.5497005（D19）。
- 成本 ≈0（+0.05 ms）。ADR：无冲突，替换 hysteresis 的说明文字。

### R4 采样权重与级联（高增益，≈0）—— 修 D11 D12 D13 D14 D20
- Chebyshev 用 v³；`max(cheb,0.05)`；crush 三次 `w³/0.04`；删 `smoothstep(2e-4,8e-3)` 与 `fallback≥5`，改为仅在 Σw<1e-6 时由父级联兜底。
- bias 改世界尺度下限：`(n·0.2+v·0.8)·0.75·minSpacing·0.3`（Majercik 2021），或 0.04·spacing 与 0.1 m 取大。
- 距离：clamp `length(spacing)·1.5`；sharpness 10→24 左右（128 射线时 pow 50 每 texel 有效射线仅约 1.3 条，pow 10 约 5.8 条 [推导：128·(2π/(k+1))/4π]，RTXGI 的 50 配 256 射线）；`+0.05·spacing` 改 `+0.02·spacing`，`+0.5 voxel` 保留（抵消 expand）。
- fallback：inactive 一律跳过；仅当 8 个全 inactive 时取最近活动（且 `dist ≤1 cell` 并做可见性测试）。
- 级联混合：中心 = **未 snap 的相机**位置，宽 1.5 spacing + IGN 抖动；SDF 中心 = 探针中心（同一前移量，或都不移）。
- 重定位：椭球 0.45、无遮挡且离墙够远时回原位、位移 >0.1 spacing 即 n=0（D16）。
- 成本：每像素 8 探针 8 次距离查询不变。ADR：采样协议、背面重定位决定。

### R5 GTAO + bent normal + multi-bounce（高增益，~0.5–1.0 ms）—— 修 D17 的遮挡部分
- 半分辨率、XeGTAO Medium（2 slice × 4–6 步；深度 MIP 5 级、Hilbert+R2、半径 ×1.457、falloff 0.615、pow 2.2）；Forward+ 在 prepass 之后、opaque 之前；vis 路径在 `visClassify` 之后、`visResolve` 之前，depth 重建法线（edge-aware）。
- 输出 `rgba8unorm`：rgb = bent normal（八面体或 view-space×0.5+0.5）、a = 可见度。5×5 边保持去噪 + 4 帧时域旋转。
- 合成：`E' = irradiance(bent) · GTAO_MB(albedo)`，`a=2.0404ρ−0.3324, b=4.7951ρ−0.6417, c=2.7552ρ+0.6903; A=((A·a−b)·A+c)·A`；镜面遮挡用 GTSO / DFAO 的 bent-cone 与镜面锥相交。漫反射只乘间接光，不乘 sun。
- 绑定：group 3 加 1 张 sampled（14/16）。GTSO、bent normal 均对 `icicle::gi` 透明。
- 时域 reprojection：现 motion vectors 在 opaque **之后**（`motion-vectors.ts` `after:[...]`）；它只依赖 depth、`sceneId`、`prevWorlds`，因此可把这个 pass 移到 prepass / `visClassify` 之后、opaque 之前；且现仅在开启 temporal upscale 时运行（`needsMotion`），AO/GI 需让它常开。无 temporal 时先只用空间去噪。
- ADR：group 3 binding 预算决定（从 13→14）；新增屏幕空间 pass。

### R6 增量 Global SDF → 更高分辨率（中高增益）—— 修 D21，放大 R1
- 16³ dirty brick（由实例 bounds 变换 + 滚动新片生成），每 brick 先剔除实例列表（AABB 对 brick），每帧最多 K brick（K=64）；静态/动态分层（动态层覆盖静态层，`min`）；滚动用 toroidal。
- 目标 c0 128³ @ 0.125 m（半径 8 m，同今）、c1 128³ @ 0.375 m（半径 24 m）；`rgba16float` 128³ = 16.8 MB/级联（加 rgba8unorm 8.4 MB）；2 级联 ≈ 50 MB，3 级联 ≈ 75 MB（现 64³：3.1 MB/级联）。
- 成本：平均 0.1–0.3 ms，传送最差数 ms（按 DFAO 经验约 7 ms，可分帧）。
- ADR：兑现"dirty chunk"承诺；不改格式。

### R7 射线/探针预算（中增益，省时）—— 修 D8 支撑
- 状态加 **sleep**：周围 1 spacing 内 `d > 2·spacing` 且 n>64 → 隔 8 帧 1 次；inactive 跳过。
- attention：视锥外 ×0.25、屏幕远端 ×0.5、n<8 或 instability → ×2（32–128 条）。级联隔帧：c0 每帧，c1 每 2，c2 每 4（Flax {2,3,5,7} 量级）。现 medium 524k → 约 150–250k。
- ADR：`ray rotation 确定性`不变（按帧索引）。

### R8 SDF 锥形 AO / bent normal（中增益，~0.3–1 ms）—— 补 2–10 m 遮挡
- 1/4 或 1/8 res，5–9 锥（DFAO 9），每锥 ≤10 步、步长随 d，最大 10 m，Global SDF（近端加 mesh SDF 距离近 2 m）。结果与 GTAO 取 `min`（可见度）/加权（bent）。镜面用锥 AO 抑制漏光。
- ADR：Global SDF 复用，不改。

### R9 自发光能量守恒（中增益）—— 修 D10
- 注入时按**表面积比**缩放：`E_stored = E · A_box(ext) / A_box(ext + 2e_c)`，ext = 实例世界 AABB 尺寸、e_c = 0.5·该级联体素 + 壳厚，`A_box` = 三对面的面积和；每实例每级联一个标量，5 cm 灯管得约 1/6，大面板得约 1。近似且无需额外贴图。
- 自发光实例不受 `min_radii` 剔除，改由上式随级联变暗（总功率守恒），走远不再突灭。
- ADR：`.gba` 存 emissive 的语义（改为面积归一）。

### R10 radiance 图集 + DFG（中，~0.2 ms 查表）—— 修 D17
- 每探针 14×14 oct（cos^4 预滤波，roughness 0.4–1 box 模糊），DFG 用 2D 多项式近似；与 GTSO 相乘。占 1 sampled（15/16）+ 1 storage texture。
- 光滑镜面（<0.4）继续半球/未来反射，不在本轮。ADR：sampled 预算。

### R11 侧向感知表面缓存（中，~+0）—— 修 D18
- 把 a 通道（现为 roughness）改存法线八面体的 8 级量化面朝向，命中时 `dot(n_stored, n_hit)<0` 则用沿 `n_hit` 外移 1 体素的采样；Lumen/Godot 的 6 向辐射是上界方案（显存 ×6）。
- ADR：co-located `rgba8unorm` 语义（改 a 通道）。

### R12 屏幕探针最终聚集（最大的绝对增益，~2–4 ms，最高成本）—— §4
- 16 px 间隔探针（1080p = 120×68 ≈ 8.2k 探针），8×8 oct 64 射线 = **522k 射线/帧**（与今天 medium DDGI 的 524k 相当）；trace 次序：屏幕 trace（深度、半分辨率、≤0.5 m 内）→ Global SDF（32–64 步）→ 命中/未命中取 **DDGI（作为 world radiance cache）**。
- 探针空间滤波 3×3；分层自适应插入（深度边缘）；重要性采样（上帧 oct × 余弦）；时域累积（重投影、深度/法线拒绝、≤8 帧、移动命中降样本）；全分辨率双边上采样 + R5 短程 AO。
- 输出 rgba16float SH 或 irradiance 图；group 3 用 1 张（改 `icicle::gi::irradiance` 优先取屏幕 GI，外面/粒子仍取 DDGI）。`test`/`low` 预设不启用，保 lavapipe 回归可跑。
- 预算由 R7（DDGI 减半）+ 现有 medium trace 抵消。
- ADR：新增屏幕空间 pass、`irradiance(dir)` 契约保留（扩展为先屏幕后探针）。

### 不建议现在做
硬件 RT / ReSTIR（Solari 需要 ray query，WebGPU 没有）；Surface Atlas（ADR 已拒绝；单是 Lumen/Flax 的 card 管线超预算）；SSGI 单独做（无世界缓存的屏外信息，效果被 R12 覆盖）。

**建议落地顺序**：R1 → R2 → R3 → R4（几乎零成本，直接消除 D1–D14）→ R5 → R6 → R7 → R9 → R8/R10/R11 → R12。R1–R4 各加回归测试：薄墙 min SDF<0、阶跃响应帧数、Chebyshev 权重、阴影透墙率。

---

## 4. DDGI 的固有局限与各引擎的替代

1. **irradiance 在探针处而非像素处计算** → 漏光、过度遮挡、光照响应慢、"独特的扁平观感"（Lumen 2022 讲义对 Irradiance Field 的四项批评）。探针间距 1 m 抓不到 <1 m 的几何。
2. **小尺度遮挡不在信号里**：Majercik 2019 明说 probe irradiance "does not account for local occlusion around a shading point"，建议再乘 SSAO 变体。Godot/APV 用偏移、validity mask；Flax 在 DDGI 结果上 ×`gBuffer.AO`。
3. **收敛慢 vs 响应**：Majercik 2021 用阈值/场景启发式打破 hysteresis 的两难（大光变化 −50%×10 帧等），仍属补丁。
4. **可见性靠统计矩（Chebyshev）**：薄墙、遮挡边界必然漏或过暗；RTXGI/Flax/Wicked 用 crush 与下限权衡；Godot 用体素遮挡纹理代替；kajiya ircache 取消规范探针位，靠投票 + rank + 法线偏移修薄墙漏光。
5. **存储与更新 O(探针数)**：远端级联粗，Flax/Majercik 的级联混合是为 pop 打的补丁。

**替代 / 增补路径**（按采用度）：
- **Lumen**：probe 仅作 world radiance cache（>2 m），像素级由屏幕探针最终聚集 + SDF/HWRT trace；短程由 AO。
- **Brixelizer GI / HDRP SSGI**：屏幕探针 + 稀疏 brick SDF / 屏幕 ray；屏外 SH 世界缓存。
- **kajiya / Solari**：half-res ReSTIR GI + 世界 hash/clipmap 缓存，去掉探针插值，全分辨率噪声 + 时空滤波。
- **Wicked**：Surfel GI（≤100k，目标 80k，32 px，4×4 moments，birth 淡入 64 帧，刷新 1/8）与 DDGI 并列的可选方案。
- **Unity**：新 Surface Cache + APV。

结论：我们的 R1–R11 都是在**修复 DDGI 固有的可修部分与自身 bug**；R12 才能去除 1 与 4 的根源。

---

## 5. 每项改动涉及的 ADR-0054 决定

| 决定 | 受影响的改进 |
|---|---|
| Mesh SDF 4B/voxel、snorm16 距离 | R1（不改格式，改分辨率与 margin；shell 语义废弃） |
| 角加权伪法线 + winding | D6（改为背面计数、翻面 wrap） |
| Global SDF `rgba16float` 堆叠 3D、共位 surface | R6（不改）、R9（.gba 语义）、R11（a 通道） |
| dirty chunk 声明 | R6（兑现） |
| sun 经 Global SDF ray 阴影 | R1 |
| 多弹 albedo 0.95 | 与代码 0.9 对齐（D22） |
| γ=5 编码 | D22：保留 sqrt 或落实 γ=5，二选一 |
| 八面体 1px 边、背面重定位 | R3 R4（回位、状态） |
| rg16float 距离 tier1 | R4（sharpness/clamp 不改格式） |
| group(3) 13/16 sampled、6/8 storage | R5(+1 sampled)、R10(+1)、R12(+1)：最终 16/16，**须复核**（R10 与 R12 二选一或合并到 1 张图集） |
| `icicle::gi::irradiance(dir)` = E/π 契约 | R5 R12（不改，内部多取） |
| 外部回退半球 | R4（级联兜底改父级联） |
| ray 旋转按帧索引确定性 | D19（换正确 R3 常数，不变原则） |

---

## 6. 对已有研究与实现的核对

- `docs/research/flax-realtime-gi.md`（分支 `research/flax-realtime-gi`）把 Flax Atlas 换成共位体素缓存：本次对照显示代价是 D18（侧向信息）与 D10。
- 与 Flax 一致、可保留：`sat(xyz·2)` trilinear、6/14 尺寸、线性存储 + sqrt 采样、主射线 expand 公式、`ray_dist` 的 +0.5 voxel。与 Flax 一致但仍漏光：穿墙 JFA fallback。

---

## 7. 未解与不确定

- 各改进的 GPU 时间是估算，没有在目标机器测。步数耗尽（D4）、阴影透光（D3）由代码推出，没有 GPU 实测。§8 的阻尼能量表是"单 texel 每帧估计为两点分布"的模型，不是真实场景。
- Lumen 2021 pptx 未取得（HTTP 406）；UE 源码未读。
- Godot HDDAGI 未合入 master，未纳入。
- 上述"症状"没有用截图验证；修复前应各写失败的回归测试（薄壁 SDF、阶跃响应、Chebyshev 权重）。

---

## 8. 附：实测脚本结果（复现公式，只读我方代码）

| 实测 | 结果 |
|---|---|
| 单面 `bakeMeshSdf` 平面 2/5/10/20 m（res 16×8×16，flags=1）零面抬升 | 0.078 / 0.194 / 0.388 / 0.775 m |
| 封闭盒 6×3×0.2、6×3×0.1、10×3×0.2、3×2.5×0.12 的最小 SDF | +0.006 / +0.050 / +0.069 / −0.006 m |
| 单位立方缩放 10×3×0.2：沿 x/y 面外被判命中的最远距离（`d<0.5·0.25 m`） | 1.37 / 0.49 m |
| `deterministicRayRotation` 20000 帧：x 轴均值 | (0, 0, −0.785)；协方差对角 0.167/0.167/0.667（理想 0.333×3） |
| y 轴 | 协方差 0.5/0.5/**0.0** |
| `update_irradiance` 阶跃到 90% 的帧数（h=0.985 + 阻尼） | 0→1:292，1→0:309，0→5:312，5→0:383，1→1.2:153；纯 0.985:153；0.97:76 |
| 阻尼后的均值保留比例（均值 1 / 暗 0.2） | p=0.5:1.00，0.2:0.63，0.1:0.55，0.05:0.53；暗 p=0.1:0.26 |

---

## 9. 来源（一手）

| 名 | commit / URL |
|---|---|
| RTXGI-DDGI | github.com/NVIDIAGameWorks/RTXGI-DDGI，`f33e496`（专有许可，仅描述）：`rtxgi-sdk/include/rtxgi/ddgi/DDGIVolume.h:97-152`，`shaders/ddgi/Irradiance.hlsl`，`ProbeBlendingCS.hlsl`，`docs/DDGIVolume.md:763,799,803-808` |
| Flax | github.com/FlaxEngine/FlaxEngine，`46a5f25`：`Source/Shaders/GI/DDGI.hlsl`、`DDGI.shader`、`Source/Engine/Renderer/GI/DynamicDiffuseGlobalIllumination.cpp`、`Source/Shaders/Utils/GlobalSignDistanceField.{hlsl,shader}`、`Engine/Renderer/Utils/GlobalSignDistanceFieldPass.cpp`、`Engine/Tools/ModelTool/ModelTool.cpp:247-264` |
| Godot | github.com/godotengine/godot，`7c97c29`：`servers/rendering/renderer_rd/environment/gi.h`，`shaders/environment/sdfgi_integrate.glsl`、`sdfgi_direct_light.glsl`、`gi.glsl` |
| Wicked Engine | github.com/turanszkij/WickedEngine，`5e71c22`：`shaders/ShaderInterop_DDGI.h`、`ddgi_updateCS.hlsl`、`ddgi_rayallocationCS.hlsl`、`wiRenderer.cpp:144`、`wiScene.cpp:939`，surfel GI |
| FidelityFX | `7539ae8`；Brixelizer 用 v1.1.4（`c6efa6b`）：`docs/techniques/brixelizer-gi.md`、`ffx_brixelizergi_main.h` |
| Bevy Solari | github.com/bevyengine/bevy，`ce95f3c`：`crates/bevy_solari/src/realtime/world_cache_*.wesl`；ReSTIR 空间半径 30 px |
| kajiya | github.com/EmbarkStudios/kajiya，`9fdec0f`：`docs/gi-overview.md` |
| XeGTAO | github.com/GameTechDev/XeGTAO，`a5b1686`：`README`、`XeGTAO.h/.hlsli` |
| Unity | github.com/Unity-Technologies/Graphics，`09e812d`：`ProbeVolume.hlsl`、`ScreenSpaceGlobalIllumination.compute`、`SurfaceCache/*` |
| Lumen 2022 | advances.realtimerendering.com/s2022/SIGGRAPH2022-Advances-Lumen-Wright%20et%20al.pdf |
| DFAO 2015 | advances.realtimerendering.com/s2015/DynamicOcclusionWithSignedDistanceFields.pdf |
| Majercik 2019 / 2021 | jcgt.org/published/0008/02/01/ ；jcgt.org/published/0010/02/01/ |
| GTAO 2016 | Jimenez 等 "Practical Realtime Strategies for Accurate Indirect Occlusion"（activision.com 论文 PDF） |
| 我方 | `packages/render/src/gi/{ddgi,ddgi-binding,global-sdf,global-sdf.wesl}.ts`、`packages/importers/src/bake-sdf.ts`、`packages/render/src/pools/mesh-sdf-pool.ts`、`packages/render/src/forward-plus/forward-plus.ts`、`docs/adr/0054-flax-style-global-sdf-and-ddgi-realtime-gi.md` |

