# 可选子系统单独成工程：发布的游戏只带它用到的；没有别的使用者的工程并回去

> **Note:** “发布时按需带上”“补丁不能带来新模块”和“先后次序由模块自己说明”三段已由 [ADR-0089](0089-plugins-in-the-project-file.md) 取代：带哪些模块由 `project.icicle` 的 `[plugins]` 决定，Game 总是最后登记。工程怎样划分不变。

[ADR-0008](0008-package-layout-and-dependency-direction.md) 只按依赖边界拆工程，不管一个子系统是不是每个游戏都要。结果动画、VRM 和粒子分别长在 `Icicle.Core` 与 `Icicle.Render` 里，每个发布的游戏都带着它们，也带着检查协议的整套方法表。这里补上可选子系统的规则。

**体积由登记决定，不由程序集决定。** NativeAOT 与裁剪按成员可达性留代码：一个子系统进不进发布包，看有没有 Plugin 登记它，跟它在哪个 dll 里无关。所以先断开登记，再谈拆工程。工程边界另有两个用处：编译器替我们看住“核心不认识这个子系统”，以及 `split` 发布能整个不带那个 dll（`Icicle.Physics` 为足部 IK 引用 `Icicle.Animation`，所以带物理的游戏仍有这个 dll，只是不登记）。ReadyToRun 的代码跨程序集不内联，所以 World、Query 和 Executor 不拆，留在 `Icicle.Core`。

**一个子系统单独成工程，要同时满足：**

1. 有的游戏用、有的不用，而且能从代码或素材看出来用没用；
2. 引擎其余部分不需要认识它；
3. 去掉它，发布包会明显变小，或者它带着自己的原生库。

由此单独成工程的有：`Icicle.Animation`（Animation Player、Animation Graph、IK、逐帧动画）、`Icicle.Vrm`、`Icicle.Particles`、`Icicle.Nature`（水、地形和植物）、`Icicle.Net`（几个人一起玩），加上原来就分开的 `Icicle.Audio`、`Icicle.Physics`、`Icicle.UI` 和 `Icicle.Text.Fonts`。骨骼本身（Skeleton、Joint）留在 `Icicle.Core`：网格蒙皮和物理都要读它，动画只是写它的一方。`Icicle.Animation` 与 `Icicle.Vrm` 要直接读写组件的行，`Icicle.Core` 把内部成员开放给这两个工程，而不是把跳过变更标记的写法公开给所有 Game。

**发布时按需带上。** `icicle publish` 扫描代码、Scene、State Tree、Logic Graph 和素材，得出用到哪些模块，只引用并登记它们。编辑器、`icicle run` 这类工具登记全部模块，因为作者随时会用到新的。游戏里出现没有登记的 Component 时照旧报错，不悄悄忽略。Inspection Protocol 也是一个 Plugin（`InspectionPlugin`）：工具带它，发布的游戏不带，`App.Inspection` 在没有登记它时直接抛错。

**补丁不能带来新模块。** 发布时把带上的模块记进基础内容包（`modules`）。`icicle patch --base` 发现补丁要用的模块不在其中就拒绝，并要求重新发布；没有 `--base` 的补丁无从比较。

**先后次序由模块自己说明。** 没有别的约束时，两个 System 按登记的先后运行。动画、VRM 和粒子声明 `BeforeGame`，在 Game 之前登记，所以 Game 在 PostUpdate 里改骨骼时说了算；物理和音频在 Game 之后登记，当帧就用上 Game 刚写的力和声音。

**没有第二个使用者的工程并回去。** `Icicle.IO` 只有原生宿主在用，并进 `Icicle.Host.Native`；`Icicle.Mcp` 只有命令行挂载它，并进 `Icicle.Cli`。同一件事只留一份：PNG 编解码和解码后的图片（`PngCodec`、`RgbaImage`）只在 `Icicle.Core`，原生超分的参数记录只在 `Icicle.Render`。

**工程之内，目录说明是哪个功能，命名空间说明给谁用。** `Icicle.Render` 命名空间是 Game 和宿主会写到的类型，`Icicle.Render.*` 是渲染器自己的机件，两者放在同一个功能目录里。`Icicle.Core` 按功能分目录，命名空间不分。`Src/` 下的工程关闭了传递引用：用到哪个工程就要写出来，`PackageGraphTests` 的允许表因此就是真实的依赖图。

## Considered Options

- **每个子系统一个工程**（瓦片、地形、State Tree、Decals、Fog……）：它们各自只有几百行，拆出来省不下多少体积，多出来的工程却要增加引用、发布时的判断和没人试过的组合。
- **把 ECS 从 `Icicle.Core` 拆出来**：没有哪个 App 不带 ECS，拆开还会让热循环跨程序集，`split` 发布里不再内联。
- **运行时发现并加载模块**：NativeAOT 做不到，而且会让 App 的 Plugin 集合不再在构建时冻结。
- **由作者在 `project.icicle` 里勾选模块**：漏勾就是一次发布后才看见的错误；扫描代码和素材已经能得出答案。
