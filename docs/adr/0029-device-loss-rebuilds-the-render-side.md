# 设备丢失：在新 GPU Session 上重跑 Session Setup，整套重建渲染侧；World 不知道发生过

`device.lost` 解决后（`device.destroy()` 也算，只有 App 自己 dispose 时不算），RenderPlugin 重新 `requestAdapter` + `requestDevice`（一个 adapter 只能出一个 device），得到 generation 加一的新 GPU Session，换上一个新的 Renderer，然后按注册顺序把每个 Session Setup 在它上面再跑一遍。Session Setup 是 Plugin 在 `start` 里通过 `Renderer.onSession` 登记的函数，渲染侧一切由 GPU Session 派生的状态都在这里创建：Texture Pages 和 Texture Table（RenderPlugin 自己）、asset residency 和 Geometry Pool、forward+ 及其 Instance Pool、`icicle.2d`。Render Graph 照旧由新 Renderer 的第一帧用 Render Feature 工厂建出来，所以第三方用工厂注册的 Feature 和带 GPU 资源的 Plugin 都不用自己处理设备丢失。重建期间 Step 照常进行，只是不出图；`render.screenshot`、`render.pick`、`render.graph_snapshot` 立即返回 `icicle.bad_state`，不等待；丢失和重建完成各写一条 App 日志，Graph Snapshot 带 `generation`。

驻留在上传后丢了 CPU 副本，所以 residency 的 Session Setup 用 `AssetStore.reread` 从 Asset Source 重新读取、解码每个已生效的 Mesh、Texture 和 Material，再按 Handle 顺序交给新的 residency。它不走 `reload`：那会写 `AssetEvent`，Game 的 System 能看见，World 就会因为显卡出事而走上另一条路。Instance Pool 和 Sprite Pool 的内容从 World 重新 Extract：MeshRenderer 的 Extract 遇到新的目标时重放全部实体，Sprite Pool 的 CPU 记录还在，遇到新 GPU Session 时整份重新上传。World 里没有任何东西变化，World Hash 与没丢失设备的对照运行一致。

## Considered Options

- **每个 Render Feature 自己监听设备丢失并重建**：拒绝。每个第三方 Feature 都要写一遍，漏写一个就整帧出错；工厂已经是"从 GPU Session 造出 Feature"的地方，重新调用一次即可。
- **按键清单重放旧 Pipeline Cache 的请求**：拒绝。请求的描述符里有旧 device 的对象（forward+ 和 `icicle.2d` 显式的 pipeline layout），放到新 device 上必然失败。新 GPU Session 的 Pipeline Cache 由重建出的 Feature 和 Material Table 重新提交，键集合与丢失前相同，只是请求顺序可能不同。
- **重新跑 Plugin 的 `start`**：拒绝。`start` 的契约是只跑一次，里面也有与 GPU 无关的初始化（例如插入 SortingLayers）。
- **重建期间让截图等待重建完成**：拒绝。重建完成后还要等一次 Step 把 World 重新 Extract 进新的 Pool，暂停的 App 里这个等待永远不会结束。

## Consequences

- 渲染侧状态如果不放进 Session Setup 或 Render Feature 工厂，丢失设备后会留在旧 device 上。Debug Draw 因此改成工厂：图层留在 Plugin 里，顶点缓冲由每个 Feature 实例按版本号自己上传。
- 一个 Session Setup 里有 `await` 时，Step 会在它等待期间运行，看到新旧状态混合；restore 只在所有读取完成之后才同步插入新的 AssetResidency，读取期间生效的加载会被再读一遍。
- 重建时按 Asset Source 当前的文件重新读，期间源文件被改过的，新设备上看到的是新内容，而 Asset 本身没有 `reloaded` 事件。
- 重建中途失败（新 GPU Session 没能打开，或某个 Session Setup 抛错）时，这次重建已经建出的东西全部拆掉，渲染侧停在失败状态（`icicle.bad_state` 加一条 Error 日志），直到 App 释放，不会重试。

Session Setup 后来也负责收尾。它把造出的对象登记到当前 GPU Session：放进 World resource 的用 `Renderer.Own`，其余的用 `GpuSession.OnDispose`。session 结束时（设备丢失或 App 释放），帧线程先清空这些 resource，再按登记的逆序释放对象，最后才轮到 Texture Pages、Texture Table、Pipeline Cache 和 device。原先各个 Setup 在下一次重跑时才释放上一份，那时旧 device 已经销毁；有的从不释放；还有的在 store 里比对 session 身份，推断旧状态是否还活着。现在这些做法都已删除。重建窗口里，Extract 看到的 resource 是空的，不会再拿到旧 session 的对象。工厂为某个 graph 建出的 Render Feature 如果实现了 `IDisposable`，也随这个 session 释放；直接注册的实例和 resource 提供的 Feature 不在此列。
