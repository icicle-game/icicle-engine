# 跨厂商时域/空间超分契约、统一运动矢量与 WGSL/原生双路径

> **Note:** `auto` 没有原生后端时改用 TSR，见 [ADR-0075](0075-volumes-lightmap-gi-and-tsr.md)。

引擎在 `packages/core` 与 `packages/render` 中定义一套跨厂商标准超分契约（覆盖 DLSS-SR、FSR 1/2/3/4、XeSS-SR、DirectSR 与 MetalFX Temporal），并通过单 Pass MRT 光栅运动矢量、纯 WGSL 基线超分与可选零拷贝 `Host.upscaler` 接缝实现全端一致的渲染缩放。

标准契约将所有厂商差异收口在规范定义与后端适配层中：质量档位采用 6 档枚举（`nativeAA`、`ultraQuality`、`quality`、`balanced`、`performance`、`ultraPerformance`）并经 `queryOptimalResolution` 动态求取 `renderSize` 与 `recommendedMipBias`（FSR/DLSS 采用 $-\log_2(s) - 1$，XeSS 采用 $-\log_2(s)$）；亚像素相机抖动采用 1-based Halton(2,3) 居中序列（长度 $\lceil 8 s^2 \rceil$），规范化定义为渲染像素空间左上原点的几何偏移 `(jx, jy)`，在列主序右手 Reversed-Z 投影矩阵中固定施加 `P[8] -= 2*jx/rw` 与 `P[9] += 2*jy/rh`，各后端按符号表自动转换（FSR/XeSS/MetalFX 传 `+j`，DLSS/DirectSR 传 `-j`）；运动矢量固定为渲染分辨率未膨胀、无抖动 `rg16float`，存储渲染像素空间 `prevPx - currPx`（Streamline 适配层乘以 `1/renderSize`，其余厂商缩放 `(1, 1)`）；深度沿用 Reversed-Z（near=1, far=0），颜色为线性 HDR（配合可选 `preExposure`），透明粒子与动态离屏纹理通过可选 `reactiveMask`（`r8unorm`）抑制时域重影，首帧、瞬移与分辨率突变时置位 `resetHistory`。

渲染侧复用两条 3D Render Path（`icicle.forwardPlus` 与 `icicle.deferred`）共同发布的 `icicle.sceneDepth`、`icicle.sceneId` 与 `InstancePool.prevWorlds`，以单次 3 顶点全屏光栅 Pass（`icicle.motion_vectors`）通过 MRT 同时输出 `icicle.motionVectors`（`rg16float`）与 `icicle.reactiveMask`（`r8unorm`），随后由 `icicle.particles.render` 以 `max` 混合叠加粒子反应值，规避 WebGPU Core 不保证 `rg16float`/`r8unorm` 存储纹理绑定的兼容坑。`icicle.upscale` 锚定在 3D 渲染与粒子之后、`icicle.tonemap` 之前：若 `Host.upscaler` 提供可用原生后端，经 `RenderGraph.externalPass` 提交前置命令并执行原生超分；否则运行跨平台纯 WGSL FSR 2/3 时域超分（含解遮挡、邻域方差裁剪累加与 RCAS 锐化）或 FSR 1（EASU + RCAS）空间降级。`render.screenshot`、`render.pick` 与暂停 App 的 Redraw 以 `RenderGraph.render(views, { advances: false })` 重画最后一个推进帧：读那一帧读过的 history 与上一帧矩阵，自己写的一律丢弃，所以同样的输入重画出同样的像素，下一个推进帧不受影响。每份 history 带一个 `state`（写它的那帧的矩阵等），只随推进帧提交；那帧没用到它、尺寸或格式变了，或写它的 Pass 什么都没录（例如管线还在编译），`state` 就是 `undefined`，读它的 Feature 从头开始。原生后端的历史在自己手里、无法重放，重画时不求值，改用不带历史的 WGSL 时域超分。

## Considered Options

- **在浏览器端直接加载闭源 DLSS / FSR 4 / XeSS 二进制或做 WebGPU 权重提取复现**：拒绝。闭源二进制依赖专有扩展（如 `VK_NVX_binary_import`）与商业签名/AppID，与 Web 安全沙箱、开源分发及许可协议冲突；纯 WGSL 复现专有神经网络慢一个数量级以上且存在明确侵权红线。
- **使用 Compute Shader `texture_storage_2d<rg16float/r8unorm>` 生成运动矢量与反应掩码**：拒绝。这两种格式不属于 WebGPU Core 必选存储纹理集，在 Firefox 与低能力层设备上会失效；单 Pass 3 顶点全屏光栅 MRT 在 T0/T1/T2 均 100% 合法且零 Overdraw。
- **在 Forward+ 与 Visibility Buffer 各自维护一套独立的速度输出 Pass**：拒绝。两路径均已输出精确 `sceneDepth` 与携带 `InstancePool` 槽位的 `sceneId`，统一全屏光栅 Pass 避免重复维护并天然覆盖天空与描边。
- **将抖动直接写进 `CameraView.projection`**：拒绝。`pick`、`view_info`、阴影级联拟合、地面网格与调试绘制都需要无抖动投影；保留 `projection` 无抖动并新增 `jitteredProjection` 与 `renderSize` 避免破坏现有子系统。

## Consequences

- `icicle.forwardPlus` 与 `icicle.deferred` 两条 3D 路径统一将显式纹理梯度 `ddx`/`ddy` 乘以 `renderScale` 实现负 Mip Bias，无需更改采样器对象。
- 调试绘制、`icicle.grid` 与 `icicle.view_mode` 按 `textureDimensions` 归一化读取 `sceneDepth`/`sceneId`，消除 1:1 像素假设；新增 `motionVectors` 与 `reactiveMask` 调试视图。
- `RenderGraph` 增补 `advances` 与 `externalPass`，为桌面原生超分桥接保留零侵入接缝。
- 后来不推进的调用又分成两种。暂停 App 的 Redraw 仍是 Window Frame，照旧走 `advances: false`。截图、拾取和反射探针烘焙是 Capture，改走 `RenderGraph.Capture`：同样读最后一个推进帧读过的 history、丢弃自己写的，但不替换 Window Frame 的结构缓存、编译结果、Graph Snapshot 与计数，也不回收它的 pool。所以穿插在帧之间的 Capture 不会让下一个 Window Frame 重新编译。两者都要画出同一幅图：抖动、上一帧的相机、history 是否从头开始，都取自被重画的那一帧，而不是它之后的状态。
