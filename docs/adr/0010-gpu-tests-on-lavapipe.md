# GPU 测试默认跑在 lavapipe 上，黄金图像只在 Node Host 上生成和比对

> **Note:** 测试已迁到 xUnit（[ADR-0076](0076-dotnet11-dual-target-migration.md)）：用 `dotnet test` 运行，GPU 测试走 lavapipe；没有 `ICICLE_GPU`，命令行用 `--adapter` 选择。容差与 `ICICLE_UPDATE_GOLDEN` 仍以本文为准。

测试分三层：

- **unit**：文件后缀 `*.test.ts`，在 Node 里跑，没有 GPU。
- **gpu-node**：文件后缀 `*.gpu.test.ts`，在 Node 里跑，GPU 用 Node Host 的 dawn.node。
- **browser**：文件后缀 `*.browser.test.ts`，用 Vitest browser mode 加 Playwright 的 chrome-headless-shell。

gpu-node 层即使在有显卡的开发机上，也默认通过 Dawn 的 `adapter=llvmpipe` 选中 lavapipe（软件 Vulkan）；设置 `ICICLE_GPU=hardware` 才改用真 GPU。这样本地的快速循环和 CI 跑的是同一个光栅器，黄金图像在本地和 CI 之间可以复现，agent 在任何机器上看到的失败都和 CI 一致。

黄金图像只在 gpu-node 层产生：把画面渲染到纹理，回读，编码成 PNG，和提交在测试旁边的基准图比较。容差包括逐像素阈值和差异像素的最大占比，默认是 2/255 和 0.5%：太阳光颜色或强度改动约 5% 时判为 mismatch，而 lavapipe 与 SwiftShader 之间、不同 Mesa 版本之间、多次运行之间的差异都在其内。最初沿用 three.js e2e 的 0.1 和 0.1%，但它连太阳光的这类改动都判为 match。测试需要不同的容差时才显式写出。设置 `ICICLE_UPDATE_GOLDEN=1` 时重写基准图。本地和 CI 的 Mesa 版本不同、结果对不上时，以 CI 为准：CI 在失败时上传实际输出，用它作为新的基准图。browser 层只做冒烟测试：能拿到 adapter、canvas 能呈现、Worker 和共享内存的降级路径能跑通。它不比对黄金图像，在 CI 上用 SwiftShader。

.NET 版本没有 browser 层。`Icicle.Hosts.Tests` 改在 Node 里加载发布的 `icicle-browser.js`，用一个只记录、不绘制的 WebGPU 回放 C# 写出的命令流，逐条核对到达 WebGPU 的调用。这个 WebGPU 由规范的 WebIDL（`Fixtures/WebGpu.idl`）生成：浏览器会拒绝的参数它也拒绝，浏览器会默默忽略的未知字段它也拒绝。它不检查 WebGPU 的校验规则、着色器和画面，这些仍由 lavapipe 上的测试覆盖；canvas 呈现只有手动运行的 `Scripts/SmokeLanternTrail.cjs` 覆盖。找不到 Node 时测试失败，不跳过。

## Considered Options

- **在浏览器层用 `toMatchScreenshot` 比对黄金图像**：拒绝。SwiftShader 和 lavapipe 会各需要一套基准图；浏览器冷启动要 470ms；Chromium 一升级，基准图就可能跟着变。
- **本地默认用真 GPU**：拒绝。不同显卡跑出的图像不一样，黄金图像只在 CI 上成立，本地的红绿就失去了意义。
- **mock 掉 GPU**：已由 ADR-0002 否决。

## Consequences

- 默认的 `pnpm test` 抓不到只在特定驱动上出现的问题。真 GPU 由 browser 层（本地经 ANGLE 走 Vulkan）和 `ICICLE_GPU=hardware pnpm test` 覆盖。
- lavapipe 没有 `texture-formats-tier1/2` 等能力，所以基线路径必须能在它上面跑通。这与 ADR-0004 的要求一致。
- 跑 gpu-node 测试的机器必须装有 lavapipe（Debian/Ubuntu 上是 `mesa-vulkan-drivers`）。
