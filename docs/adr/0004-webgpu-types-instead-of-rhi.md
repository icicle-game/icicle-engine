# GPU 抽象：直接用 WebGPU 类型，不做 RHI；能力按 Capability Tier 分层

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

引擎只有 WebGPU 一个后端（WebGL 回退和原生发行都不在目标内），而 WebGPU 本身已经是 Vulkan、Metal、D3D12 之上的可移植层。所以引擎不再包一层自己的 RHI：Pass、Render Feature 和第三方 Plugin 直接使用 `GPUDevice`、`GPUBuffer`、`GPUTexture` 和 WebGPU 描述符。旁边只放一个很薄的 GPU Session，只管 WebGPU 自己不提供的东西：用 Host 注入的 `GPU` 入口创建设备（浏览器是 `navigator.gpu`，Node Host 是自建的 `@icicle-engine/webgpu-node`，见 ADR-0074）；在创建时一次性判定 Capability Tier 和 Optional Feature；给资源打 label 并做统计，供检查协议读取；再加少数按 tier 变化的辅助函数，例如在没有 multi-draw-indirect 时循环调用 `drawIndirect` 的 multi-draw 辅助函数。

Capability Tier 在设备创建时确定，并且可以通过配置强制降级，这样测试和 agent 在高端硬件上也能跑到降级路径：

- **T0**：核心 WebGPU，没有 `indirect-first-instance`。
- **T1**（设计目标）：核心 WebGPU 加 `indirect-first-instance`，并且不超出规范的默认 limits。
- **T2**：T1 加 multi-draw-indirect（`multi-draw-indirect`，或 Chrome 带前缀的 `chromium-experimental-multi-draw-indirect`）。bindless resource table 不是 T2 的条件。

所有 T1 路径都必须在规范默认 limits 内成立；更高的 limits 只能当可选加速。不支持 WebGPU compatibility mode：它的顶点阶段没有 storage buffer，vertex pulling 就做不了。

## Considered Options

- **在 WebGPU 之上自建 RHI**（wgpu / bgfx 那种）：拒绝。它会把规范重抄一遍，新特性（immediates、transient attachments、resource table）总要晚一步才能用，还会让 agent 面对一套自造的词汇，而不是它们本来就熟悉的 API。只有存在第二个后端时这层才划算，而第二个后端已经被排除。
- **到处直接用 `navigator.gpu`，不要 GPU Session**：拒绝。feature 检测和 tier 判断会散落到各个 Pass 里，测试也没法注入 Node 侧 WebGPU 入口。
- **只用逐 feature 的开关，不分 tier**：不作为主开关。真正决定 GPU-driven 路径的几个能力（first-instance 的 indirect、multi-draw、bindless）总是整组决定 Pass 用哪个变体，分 tier 能把需要测试的路径数压住。各自独立变化的能力仍然作为 Optional Feature 单独查询。

## Consequences

bindless 或 multi-draw 正式发布时，改动只落在 GPU Session 的 tier 辅助函数和 T2 的 Pass 变体里；别的地方没有被包装，也就不用跟着改。将来 WebGPU 支持跨线程共享设备时，它以 WebGPU API 的形式出现，不需要改引擎的抽象层。

GPU Session 后来还接管了派生 GPU 对象的 lifetime，这不是 RHI：它没有新包装任何 WebGPU 类型，只决定对象什么时候释放。一种是 session 级共享对象，每个 session 按类型只建一份，session 结束时按创建的逆序释放。另一种是建在某个 buffer 或 texture 上的 view、bind group，这个资源被销毁时随之释放。在 Render Feature 里各自维护的静态表、锁和存活扫描因此收进了同一处。

WebGPU 规范没有“已释放的对象”，因为 JavaScript 靠垃圾回收；C# 里 GPU 对象要显式 `Dispose`，用错了必须有一个答案。这个答案写在 `Icicle.Gpu` 的 `GpuObject` 里，桌面（wgpu-native）与浏览器两个 adapter 造出的对象都继承它：使用已释放的对象抛 `ObjectDisposedException`。设备已丢失、销毁或释放时例外：对象在使用者手里失效是正常的，所以这时任何调用都不再到达 GPU，新造的对象也是空的。默认视图与 pipeline 的 bind group layout 由所有调用者共用，随父对象一起释放，这也由 `Icicle.Gpu` 负责。原先桌面 adapter 静默丢弃这类调用，陈旧的 bind group 会让 pass 沿用上一个而没有任何报告；浏览器 adapter 则在回放中途抛错并丢掉整帧。浏览器 adapter 的命令流在 encoder `Finish` 后归下一个 encoder 使用，所以此后这个 encoder 和它的 pass 再记录命令也抛 `ObjectDisposedException`。`GpuContractTests` 用同一套测试检查两个 adapter，浏览器一侧在 Node 里运行发布的 `icicle-browser.js`。

设备只有一个错误作用域栈，而 Editor 与 Game 的 App 共用一个设备，所以桌面 adapter 让每次“压入作用域、创建、弹出”连续完成，中间不让别的线程插入；着色器代码里的错误只从 `GetCompilationInfoAsync` 得到，不进入调用者的作用域。
