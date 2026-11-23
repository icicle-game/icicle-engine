# 2D 是同一张 Render Graph 上的一条 Render Path，与 3D 共用 Transform 和米制单位，绘制顺序由与相机无关的 Sort Key 决定

2D 不是第二个渲染器。2D 内容和 3D 内容住在同一个 World 里，用同一个 `icicle.Transform`（平移 vec3、旋转四元数、缩放 vec3）和同一个 `icicle.GlobalTransform`（按行存的 3×4 仿射，与 Instance Pool 的变换布局一致），由同一个传播 System 计算。2D 的旋转就是绕 Z 轴的四元数，API 提供 2D 的读写辅助函数，但不另设 2D 变换组件。全引擎的世界单位是米：2D 图像带 Pixels Per Unit（默认 100，可按图像和按项目改），Sprite 的默认世界尺寸是像素尺寸除以 Pixels Per Unit。

每个 Camera 产生一个 View，View 运行一条按注册名引用的 Render Path。默认 2D Render Path（`icicle.2d`）和默认 3D Render Path 一样只是一组 Render Feature，在同一张 Render Graph 里按 ADR-0005 编译、剔除和执行。投影（正交、透视或自定义矩阵）与 Render Path 互相独立：正交相机可以跑 3D Render Path（等距 3D），透视相机也可以跑 2D Render Path（视差）。同一个渲染目标上的多个 View 依次合成：先跑以图像为目标的 View，再跑以窗口为目标的 View；同一目标内按 Camera 的 `order` 升序，平局按 Entity 名次，并在 Graph Snapshot 里报告平局。每个 View 自带色调映射，在显示空间里以预乘 alpha 的 over 叠到目标上；不清屏的 View 就是叠加层。深度默认不跨 View 共享。2D Render Path 的默认色调映射算子是 `none`，Sprite 的颜色原样输出。

2D Render Path 里的绘制顺序只由 Sort Key 决定，不由深度、也不由 z 决定。Sort Key 是一个 64 位值，存成两个 u32 字段的派生 Component，由一个可替换的 System 在 GlobalTransform 传播之后计算。字段从高到低依次是：Sorting Layer 序号（8 位）、层内次序（有符号 16 位，加偏移）、位置在该 Sorting Layer 的 Sort Axis 上的投影（f32 转成可按整数比较的 32 位）、Sort Group 内次序（8 位）。键值小的先画。Sort Axis 默认是 +z（z 大的在前，兼容 Bevy 习惯），俯视游戏改成按 y，等距游戏改成斜轴。键完全相同时按 Sprite Pool 槽位定先后，槽位在生命周期内不变，所以不会闪烁，结果也是确定的。Sort Key 只看世界位置、不看相机，所以一次排序可以供所有 2D View 共用，agent 也能直接读写和检查它。

3D 物体与 2D 内容在同一帧混合时遵守三条规则。第一，跨 View 合成按上面的 order 规则（3D 场景加 2D 立绘或 HUD 叠加层是最常见的形态）。第二，2D 内容进 3D View：Sprite 被 3D Render Path 看到时作为世界空间 Sprite 进 `icicle.transparent`，按视深和其他半透明物体一起排序，参与 3D 深度测试。第三，3D 内容进 2D View：要么渲染到纹理再当 Sprite 画，要么作为 Sorted Draw 拿到自己的 Sort Key（"按 2D 排序"，深度只在物体内部有效）。

## Considered Options

- **独立的 2D 渲染器和独立的 2D 节点体系（Godot）**：拒绝。两套场景数据、两套变换传播、两套物理设置，混合 2D 和 3D 时要在边界上互相翻译；而 Render Graph 已经能让 2D 和 3D 只是两条 Render Path。
- **单独的 Transform2D 组件**：拒绝。每个 2D 实体省下约 24 字节和一点四元数运算，代价是两个传播 System、2D 父 3D 子这类混合层级无从表达、Instance Pool 和 Sprite Pool 要处理两种变换布局、物理适配器也要写两份。
- **2D 世界单位用像素（Godot）**：拒绝。Jolt 按米调过参数，像素单位会让 2D 物理的数值范围失真；3D 和 2D 混合时也需要换算。Pixels Per Unit 把像素语义留在图像上。
- **用 z 或深度决定 2D 顺序（Bevy 用 `translation.z`）**：拒绝作为唯一语义。层、层内次序、俯视按 y 排、组排序都是 2D 游戏的基本需求，深度只能表达其中一维；用 z 时这些需求都得编码进一个浮点数。默认 Sort Axis 取 +z，Bevy 的写法照样成立。
- **按到相机的距离排序（Unity 透视相机）**：拒绝作为默认。键会随相机变化，每个 View 每帧都要重排，也就不能被 agent 当成稳定的状态检查。需要时把计算 Sort Key 的 System 替换掉即可。
- **跨 View 共享一个深度缓冲**：不作为默认。2D 叠加层要永远在 3D 之上，共享深度会让它被遮挡；需要深度合成的场景以后作为 Camera 的选项加入。

## Consequences

- 2D 的 Transform 也带完整的三维旋转和 z。z 不影响 2D 的绘制顺序（除非 Sort Axis 选了 z），但会影响透视相机下的投影和视锥剔除。
- Sort Key 只有 8 位给 Sorting Layer（最多 256 层）、16 位给层内次序、8 位给组内次序。超出范围的值在计算时钳制，并在开发构建里报告。
- 2D 物理组件以 XY 平面、米、绕 Z 的角度为语义，由物理适配器翻译成后端的形状和约束，并只写回 Transform 的 x、y 和绕 Z 的旋转，z 保持不变。
- 以图像为目标的 View 渲染进那张图像自己的纹理，图像的最后一个 View 之后再拷进专用的渲染目标纹理页，不进资产纹理页：WebGPU 不允许同一个 pass 里既采样又写入同一个子资源，而 View 需要一张与图像同尺寸的目标。拷贝只在有 Pass 采样这张图像时才不被剔除。图像每帧在它的第一个 View 里清成透明黑，与窗口一样从空白开始，之后的 View 叠加在上面；不清屏的 View 只保留同一帧里先前 View 画的内容，不保留上一帧。
- View 的顺序不因采样关系而改变：一个 View 采样的图像（其视锥内 Sprite 和实例的 Material 引用的图像，Sprite 自己采样的图像；阴影 Pass 按阴影级联而不是视锥判定，只画位置的 Draw Bucket 不算采样）若由它自己渲染，或由排在它之后的 View 渲染，这一帧在构建 Render Graph 时报错，点名 View 和图像，提示调整 Camera 的 `order`。
