# Editor 只是 Inspection Protocol 的一个客户端：Editor 的能力是 agent 能力的子集

用户要做一个 Electron 编辑器，并给了一条硬约束：先做 agent 能力，Editor 的每一个编辑操作都只能通过同一套 agent 能力实现，不留编辑器专用的后门。所以 Editor 是 Inspection Protocol（ADR-0018）的一个普通客户端：它能读到的、能改的，agent 用同样的 Inspection Method 都能读到、能改。Editor 缺什么能力，就先在拥有那份数据的 Plugin 里加 Inspection Method，Editor 再去调用，绝不直接 import 引擎内部或持有 World。

为了让 Editor 能只靠协议工作，协议要提供下面这些能力，它们对 agent 同样有用：

- **变化通知**：Change Feed 的游标拉取加 `rpc.subscribe` 推送（ADR-0018）。Editor 和 agent 同时连着同一个 App 时，任何一方的修改都会出现在另一方的 Change Feed 里。
- **事务与撤销**：`world.apply` 把一组写操作原子地应用，返回一组逆操作；撤销栈和重做栈由客户端保存，撤销就是再 apply 那组逆操作。逆操作尽量用 Scene Id 指称实体，并可附带"当前值应当是什么"的前置条件，被别的客户端改过时以 `icicle.conflict` 失败，由客户端决定是否强制覆盖。
- **选择与 gizmo**：属于客户端的界面状态，不进 World，也不进 World Hash。引擎只提供原语：`render.pick` 按像素拾取 Entity 和 Scene Id，`render.view_info` 给出 View 的矩阵，供客户端在叠加层上自己画 gizmo；选中高亮是渲染侧状态（`render.set_highlight`），不是 Component。
- **视口**：Editor 运行在 Electron 的 Chromium 里，本身就有 WebGPU，所以它自己内嵌 Browser Host，App 在它的 Worker 里直接画到 OffscreenCanvas 上，不传输画面帧。Editor 界面和 App Worker 之间用 `MessagePort` 传 Inspection Protocol 消息，外部 agent 经 Electron 主进程上的 Relay 连到同一个 App。
- **编辑与运行分开**：被编辑的是一个 Edit Mode 的 App（只跑派生与渲染，不跑 simulation System）。点"运行"时，客户端用 `scene.save` 取出当前 Scene，以它为初始 Scene 另建一个 Play Mode 的 App；停止时丢弃这个 App，Edit Mode 的 App 原样不动。游戏代码改了以后，也是先存 Scene、重建 App、再加载 Scene（ADR-0001：App 构建后不变）。
- **存档与读档**：就是 `scene.save` / `scene.load`，文件写在哪里由客户端决定。

依赖方向强制这条约束：Editor 的界面代码只能 import `core` 的协议客户端子路径（类型化的 `InspectionClient` 和消息编解码），不能 import App、World 或任何 Plugin 的运行时 API；只有 Editor 的 App Worker 入口可以通过 `host-browser` 挂载 Game。Editor 的包加入仓库时，这条规则要同时写进包图测试的允许边表和 Biome 的 `noRestrictedImports`（ADR-0008 的做法）。

## Considered Options

- **Editor 直接持有 App、调用 TS 库**（Unity / Godot 式）：拒绝。编辑器专用的路径会越长越多，agent 就做不到 Editor 能做的事；而用户的要求恰恰相反。
- **原地 Play（在编辑中的 World 上运行，停止时恢复）**：拒绝。恢复本来就要一份完整快照；运行时的状态容易漏回编辑中的 World；两个 App 的做法用的是现成的 App 构建和 Scene 往返。
- **引擎侧保存撤销历史**：拒绝，理由见 ADR-0018。
- **把选择状态做成 Component**：拒绝。它会进 World Hash 和 Scene，选一下就会改变"游戏状态"。
- **把画面流式传给 Editor**：拒绝。Editor 自己就有 WebGPU；流式传输只对远程引擎有意义，而这不在目标内。agent 看画面用截图。

## Consequences

- Editor 的开发顺序被锁定为：先协议方法（带测试），后界面。
- 协议的延迟就是 Editor 的交互延迟。拖动 gizmo 这类高频操作由客户端合并后再发 `world.mutate_components`，每帧最多一次；协议本身不为 Editor 开快捷路径。
- 只要用户能在 Editor 里做，agent 就能脚本化地做，也能在 Run Script 里复现。
- Electron 侧的进程结构、传输和 App 的增删由 ADR-0026 细化（一个页面、App 在 Worker 里、Host Method）；Edit Mode 跳过哪些 System、视口状态放在哪由 ADR-0027 细化。
- 新建和打开 Project 不是 Host Method：Host Method 只作用于已经打开 Project 的 Host 里的 App。agent 新建 Project 用 `icicle new`，它和 Editor 复制同一个 Project Template（ADR-0050）。
