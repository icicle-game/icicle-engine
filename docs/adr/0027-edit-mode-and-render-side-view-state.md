# Edit Mode：按 Schedule 默认跳过 Simulation System、Step 不改状态；视角、高亮和 gizmo 都是渲染侧状态

Edit Mode 是 App 的构建选项。在 Edit Mode 下不运行的 System 叫 **Simulation System**，判定规则是"按 Schedule 给默认值，System 可以显式改"：`fixedUpdate` 和 `update` 里的 System 默认是 Simulation System；`startup` 里的 System 也默认是，因为 Game 往往在那里生成实体，而 Edit Mode 的 World 只能来自 Scene；`first`、`postUpdate`、`last`、`extract`、`render` 里的 System 默认照常运行（Transform 传播、Sort Key、资产生效、Extract 都在这里）。任何 System 注册时都可以写 `edit: "run" | "skip"` 改掉默认值，例如引擎在 `startup` 里只建渲染资源的 System 写 `run`。判定结果写进 Schedule Report。Edit Mode 的 Driver 每次都以 `dt = 0` Step（修订：原生 Host 上只在有帧请求时才 Step，见 ADR-0040），于是不变式是：**Edit Mode 下 Step 任意多次，World Hash 不变**，World 只会被 Inspection Method 改变。这条不变式就是验收用例，第三方的派生 System 如果在 Edit Mode 下改了状态，测试会直接报出来。

Editor 视口的状态都不进 World，而是渲染侧状态，经 `render.*` 方法设置，agent 同样可以用：**View Override**（`render.set_view_override`）替换一个 View 的相机位姿和投影，每个 Window 最多一份，默认作用于该 Window 上 order 最小的那个 View，其余 View 不变（修订：原为「渲染到主画面、order 最小的那个 Camera」，多 Window 见 ADR-0039）；**Highlight**（`render.set_highlight`）是一个只读 `icicle.sceneId` 的屏幕空间描边 Render Feature，所以 3D 任意 Shading Model 和 2D 精灵都能被高亮；**Debug Draw**（`render.debug_draw {layer, shapes}`）按图层画线条形状，可选是否做深度测试，Editor 的 gizmo 就是用它画的一层，命中判断和拖动换算在客户端用 `render.view_info` 的矩阵完成。按 Camera 设置的 View Override、View Mode 和放大设置随 Entity 的 Camera 组件一起消失，再给它加上 Camera 时从头开始。这些状态随 App 销毁而消失，App 重建后由客户端重新设置。

## Considered Options

- **整体跳过 `fixedUpdate`/`update`，`startup` 只跳过 Game 登记的 System**（#15 的建议）：改为按 Schedule 默认、可逐个改。"谁登记的"不是可靠的界线：第三方 Plugin 在 `startup` 里生成实体，和 Game 一样会污染被编辑的 World；而按 Schedule 给默认值，第三方把派生 System 放进 `postUpdate` 就自动在 Edit Mode 里生效。
- **只有显式标记 `edit: "run"` 的 System 才在 Edit Mode 运行**：拒绝。每个派生 System 都要记得标，忘了的表现是编辑器里画面不更新，很难查。
- **Edit Mode 的 Driver 照常给 `dt`**：拒绝。Time 是属于状态的 Resource，会进 Scene；编辑器开着不动，存出来的 Scene 也会变。
- **编辑器相机是 World 里的一个 Entity**：拒绝。它会进 World Hash 和 Scene，还要和 Game 自己的 Camera 争主画面；做成 View Override 以后，agent 也能不改场景、从任意视角截图。
- **复用 Hull Outline 做选中高亮**（#14 提过）：拒绝。只有实现了描边钩子的 Shading Model 才会画，PBR 和精灵都没有，还要改 Material；读 `icicle.sceneId` 的屏幕空间描边对所有东西都成立。
- **gizmo 画在界面的叠加 canvas 上**：拒绝。叠加层和引擎帧不同步，拖动时 gizmo 会比物体快一帧；也画不进 `render.screenshot`，agent 看不到；还没有深度遮挡。

## Consequences

- System 的注册选项多一个 `edit`，Schedule Report 多一列；`app.info` 报告 `mode`。
- `render.*` 新增 `view_info`、`set_view_override`、`bounds`、`set_highlight`、`debug_draw`；它们都不改 World，`world.hash` 不受影响，但会出现在 `render.screenshot` 里。
- Play Mode 的 App 不设 View Override，画面就是 Game 自己的 Camera。
