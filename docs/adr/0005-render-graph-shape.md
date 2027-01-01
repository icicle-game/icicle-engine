# Render Graph：每帧重建、按声明顺序执行、Render Feature 以锚点插入

Render Graph 每帧在持有设备的线程上重建，分三步：build（各 Render Feature 添加 Pass，并在不透明、不带版本的资源句柄上声明读写）、compile（剔除对任何 Graph Output 都没有贡献的 Pass，计算资源生命周期，推导 load/store op 和 `TRANSIENT_ATTACHMENT` 用法，从池里分配纹理与 buffer）、execute（把每个 Pass 的回调依次录进同一个 command encoder，每帧一次 submit）。compile 的结果按图的结构哈希缓存，结构不变的帧只付 build 的开销。一帧的所有 View 共用一张图，所以跨 View 的依赖（两个相机共用的阴影图、给材质供图的渲染到纹理相机）也能正确剔除和排序。

执行顺序就是 Render Feature 排好序之后的声明顺序，编译器从不重排 Pass。Render Feature 说明自己站在画面的哪一步（`ScenePoint`，如表面画完之后、透明物体之前、超分之前、色调映射之后），同一步里再用 `before` / `after` 锚定其他 feature 的 id，平局按注册顺序。Plugin 在 App 构建时注册 Render Feature，可以按 id 新增、替换或停用，不用改引擎源码。按 id 替换时不继承任何东西，原来那一项登记时带的先后也不留，只有别的 Plugin 用 `Order` 给这个 id 的还在：原来的写了 `runsIn`，新的也要写；原来的说明了自己站在哪一步或在谁先后，新的也要说明（`Point` 或 `before` / `after`）。漏写 `runsIn` 时 App 构建失败，漏写位置时画第一幅画面就报错（工厂造出 Feature 之后才知道位置），报错写明原来的说了什么。Render Path 是数据（一组 feature id 加选项，写的先后没有作用），运行时可以调整启用哪些 feature。feature 之间通过 Published Resource 的稳定名字找到彼此的资源，而不是靠输入/输出 slot 连线。Render Graph 不认识 ECS，也不预设任何一条 Render Path：forward+ 和 visibility buffer 都只是一组 Render Feature。

每次编译后的图都能导出 Graph Snapshot（键序确定的 JSON：Pass、类型、读写、剔除原因、资源描述与生命周期、Capability Tier、逐 Pass 的 draw/dispatch 计数，以及可选的 GPU 耗时），供 agent 和测试做结构断言。

## Considered Options

- **用 Bevy 式 ECS 调度代替图**：拒绝。Bevy 在 2026 年删掉 render graph 之后丢掉了资源生命周期管理和并行命令录制；而资源生命周期、剔除和 Graph Snapshot 都需要一张显式的资源图。
- **带版本的句柄（Frostbite 每次写入都给资源改名）**：拒绝。它让读写冒险一目了然，但第三方在两个已有 Pass 之间插入一个 Pass 时，下游所有句柄都得重新接线。句柄不带版本、顺序固定，插入一个 feature 就只是局部改动。
- **编译器重排以求重叠**：拒绝。WebGPU 只有一个队列、屏障由实现隐式插入，重排几乎没有收益；顺序固定，Plugin 作者好预测，agent 也好读。
- **物理内存别名**：WebGPU 上做不到（没有 heap，也没有 placed resource）。用按描述符池化加 `TRANSIENT_ATTACHMENT` 代替。
- **节点之间的 slot / port 连线**：拒绝。Bevy 的 slot 系统事实上没人用；名字对 Plugin 和 agent 都更容易发现。

## Consequences

正确性依赖作者把每次读写都声明出来。全屏 Pass（`FullscreenPass`）和只用一组绑定的 compute Pass（`ComputePass`）只描述一次绑定，读写声明与 bind group 都由它推出；工作组数超过单维上限 65535 时由 `Workgroups.Folded` 折成多行。开发构建会在编码前按 WebGPU 的 usage scope 规则核对这些声明，报错时给出 Pass 名和资源名。目前一个 Pass 对应一个 WebGPU pass，这样能逐 Pass 计时；把相邻 compute pass 合并是以后的编译优化，不改 Pass 的 API。
