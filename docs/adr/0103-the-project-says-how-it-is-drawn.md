# 怎么画由项目决定，并且是选出来的

以前超分写在编辑器自己的设置里，只对编辑视口有效：播放时没有，发布的游戏也没有。相机的 Render Path 要手动输入标识，写错了要到画的时候才知道。

**超分写在 `project.icicle`。** 算法、画质和锐化是 `icicle.render` 的选项，在“项目设置 → 渲染”里选。编辑、播放、`icicle run` 和每个平台的发布都用同一份。所有窗口都用它，包括编辑器的多个视口。

**临时要换，只换点名的那一项。** 启动参数、`render.set_upscaling`、游戏代码和 Dev Console 都可以盖过项目的设置。`--upscale-quality performance` 只改画质，算法和锐化照旧。明确关掉也算一种设置，不会又回到项目的。

**项目里只有到处能用的算法。** 项目会在任何显卡上跑，所以选项只有 `auto` 和引擎自带的 TSR、FSR。`auto` 在有厂商算法的显卡上用厂商的，别处用 TSR。DLSS 这类只能在启动参数里点名，没有时报错。

**引用注册项的字段有下拉。** 字段用 `[IcicleField(RegistryKind = …)]` 说明它存的是哪一类注册项的标识，`registry.schema` 就带上当前启用的那些，编辑器照着列出来。游戏注册的 Render Path 也在里面。编辑器不需要认识 Render Path。

**另一条 3D 管线叫 Deferred。** 标识是 `icicle.deferred`，中文界面叫“延迟渲染”，与 Forward+ 相对。以前叫 Visibility Buffer，那是它内部一张缓冲的名字，选管线的人看不出区别。

**Render Path 自己说明画的是什么。** 定义里的 `Kind` 是 3D 的 Scene、2D 的 Scene 或界面，不写就是 3D。水、草、粒子和超分跟着 3D 走，所以游戏自己注册的 3D 管线也有，不必叫 `icicle.forwardPlus`。Render Feature 注册时用 `runsIn` 说明它属于哪一种画面，这一种的每条 Render Path 就都会运行它；Render Path 只写画表面的那几个和色调映射。Render Feature 站在画面的哪一步也由它自己说（`ScenePoint`），不必知道每条管线里的 Pass 叫什么。以前两条内置管线各抄一份同样的清单，漏抄了没有任何提示。`render.set_path` 仍然是写什么就运行什么。哪个 View 显示 Scene 只由 `RenderViews.SceneView` 回答：实时全局光照、Volume 和草都围着它，不会再跟着监视器或界面的相机走。没有相机的窗口（编辑器的视口）用 Scene 的相机那条管线画。编辑器从 `render.view_info` 的 `kind` 和 `showsScene` 读到同样的答案。

## Considered Options

- **编辑器和游戏各有一份超分设置**：在编辑器里看到的就不是玩家看到的。
- **把超分放在相机上**：一个窗口里每个相机各缩各的没有意义，而且每个 Scene 都要再设一次。
- **编辑器里写死内置的 Render Path**：游戏自己的选不到。
- **按标识判断是不是 3D**：每加一条管线就要改所有判断的地方，游戏自己的永远不算。
