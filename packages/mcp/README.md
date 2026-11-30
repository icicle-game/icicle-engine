# @icicle-engine/mcp

把一个 App 通过 MCP（stdio，支持 2026-07-28 版规范，也兼容 2025 版的 `initialize` 握手）交给 MCP 客户端。它只是 Inspection Protocol 的客户端，所有操作都走协议方法。有两种接入方式：

```
node packages/mcp/src/bin.ts <projectDir | game.ts> [--read-only] [--timeout ms] [App 参数]
node packages/mcp/src/bin.ts --url <端点 | auto | auto/<appId>> [projectDir | game.ts] [--read-only] [--timeout ms] [App 参数]
```

仓库内也可以用 `pnpm exec icicle-mcp …`。

### 自己启动 Headless App

给 Project 目录（或 Game 模块）时，进程内启动一个暂停的 Headless App（与 `icicle serve` 相同，但不开端口）。App 参数与 `icicle serve` 完全相同，原样透传：`--mode edit|play`、`--scene f`、`--seed N`、`--assets dir`、`--without p`（可重复）、`--config <plugin>=<JSON>`（可重复）、`--executor auto|single|parallel|<module>#<export>`、`--threads N`、`--adapter software|hardware`；`icicle-mcp --help` 列出全部。`app.info` 会报告 mode、seed、executor、threads。`icicle_run` 新开的 App 用同样的参数构建（`icicle_run` 的 `seed` 参数优先）。`--scene` 相对 Project 根目录（Game 模块则相对工作目录），其余路径相对 MCP 服务器的工作目录。

### 连接运行中的 App（`--url`）

`--url` 指向一个已经在运行的 App 的 Inspection Protocol 端点，服务器不再自己启动 App：

| App 在哪里 | 端点 |
|---|---|
| 浏览器页面（dev server 用了 `@icicle-engine/vite` 的 `icicle()` 插件，页面 `mount(game, { inspect: true })`） | `http://127.0.0.1:5173/__icicle/rpc/<appId>`；`GET /__icicle/apps` 列出 appId 和各自的 Instance Id（`{appId, instance}`，与 `app.info.instance`、`host.apps` 一致）；不写 appId 时发给最近注册的 App |
| Editor | 启动时打印的 `Editor page: http://127.0.0.1:<port>/__icicle/editor/` 同一个端口上的 `/__icicle/rpc/edit` 或 `/__icicle/rpc/play` |
| `icicle serve <game> --http` | 它在 stderr 打印的 `url`（默认 `http://127.0.0.1:15710/__icicle/rpc`）；也有 `/__icicle/rpc/main` 和 `GET /__icicle/apps` |
| 以上任何一个，只要它服务的是 Project | `auto`（最近注册的 App）或 `auto/<appId>`，从 Project 的 Endpoint File 读 |

- **`--url auto`**：Project 的 dev server（Editor 就是其中之一）和 `icicle serve <projectDir> --http` 运行期间在 Project 根目录写 `.icicle/endpoint.json`（Endpoint File，原子写，退出时删除）：`{"format":"icicle.endpoint@1","url":"http://127.0.0.1:<port>/__icicle/rpc","apps":["edit","play"]}`，`apps` 最近注册的在最后。`--url auto` 每次调用都重新读它，所以 Editor 换了端口重启后不用重启 MCP 服务器。Project 目录取位置参数，不给时取工作目录。没有这个文件时返回 `icicle.disconnected`。CLI 同样可以：`icicle rpc --url auto [--project dir] app.info`。
- 可以再给 Project 目录：截图的 `resource_link` 按它解析（不给时按工作目录，所以也可以把服务器的工作目录设成 Project 根目录），并且有 `icicle_run`（在新的 Headless App 里跑，App 参数用于它）。不给 Project 时没有 `icicle_run`。
- `--read-only` 同样生效：每次 `icicle_call` 前按 `rpc.discover` 查效果类别，write/control 调用在发出前就返回 `icicle.forbidden`，不依赖端点自己是否只读。端点不带 appId（以 `/__icicle/rpc` 结尾，或 `auto`）时，第一次调用按 `GET /__icicle/apps` 固定到当时最近注册的 App，之后的 discover 和调用都显式发往 `/__icicle/rpc/<appId>`；那个 App 没了就返回 `icicle.disconnected`（消息里带 appId），不会转去调用别的 App，重启 MCP 服务器才会重新固定。每次调用都和 `app.info` 放进同一个 JSON-RPC batch（`app.info` 在后），第一次调用记下那个 App 的 Instance Id（`app.info.instance`），之后每次调用都在同一个 batch 里核对，核对和调用之间没有窗口：同一个 appId 下重建或重开了 App（Edit App 改代码后重建、Editor 的 `play` 停了又开），Instance Id 变了，也返回 `icicle.disconnected`，不会转去调用新的那个。端点已带 appId（`…/rpc/<appId>`、`auto/<appId>`）时按地址调用，重建后照常调用新的 App。要在端点一侧也拦住，dev server 用 `icicle({ readOnly: true })`，`icicle serve` 加 `--read-only`。
- 连接断开时工具不会挂起：连不上、请求中途断开、或该地址答的不是 JSON-RPC（比如漏了 `/__icicle/rpc`），都返回 `icicle.disconnected`，消息里带 URL。App 回来后直接重试即可，不用重启 MCP 服务器。
- 超时：每次调用最多等 60 秒（Relay 自己等 30 秒，它的 `icicle.timeout` 先到；直连 `icicle serve --http` 时卡住的 App 也在一分钟内返回 `icicle.timeout`，不必等 HTTP 客户端约 300 秒的默认超时）。`--timeout <ms>` 改这个值，进程内模式同样适用。TS 库里 `createInspectionClient(send, { timeout })` 还可以给函数，按方法名放宽 `render.ready` 这类可能合法耗时很久的调用。

## 工具

| 工具 | 作用 | 注解 |
|---|---|---|
| `icicle_discover` | 不带参数时列出所有 Inspection Method（名字、摘要、效果类别，以及带上就使一次 read 方法的调用变为 write 的参数 `writeParams`）；带 `method` 时返回该方法的参数和结果 JSON Schema | `readOnlyHint: true` |
| `icicle_call` | `{method, params?}` 调用一个方法，返回结果 JSON；写操作当场生效，`app.step` 推进 | 只读模式下 `readOnlyHint: true`，否则 `destructiveHint: true` |
| `icicle_screenshot` | `{name?, view?}` 调 `render.screenshot {inline: "preview"}`，返回预览图（长边不超过 256）作为 image 内容、指向完整 PNG 文件 `.icicle/out/<name>.png` 的 `resource_link` 和像素统计；要写到别处，用 `icicle_call` 带 `path` 调用（那是 write） | `readOnlyHint: true` |
| `icicle_thumbnail` | `{ref, size?}` 调 `render.thumbnail {inline: "preview"}`（`ref` 按 Asset Id 或 Asset Path 写都行，`asset.resolve` 在两者间换算），返回缩略图作为 image 内容、指向 PNG 文件的 `resource_link`，以及 `generation`、`pixelHash`。Asset 要先 `asset.load` 并 Step 到 ready，否则返回 `icicle.bad_state` | `readOnlyHint: true` |
| `icicle_run` | 在一个新的 Headless App 里执行 Run Script（对象，或相对 Project 的文件路径），返回 Run Result；不影响正在运行的 App | 同 `icicle_call` |

效果类别到注解的映射：`read` → `readOnlyHint: true`；`control` → `readOnlyHint: false, destructiveHint: false`；`write` → `readOnlyHint: false, destructiveHint: true`。每个工具取它能触及的最宽的类别。

`--read-only`：`icicle_call` 的 write/control 调用（含带 `writeParams` 之一的 read 方法，如带 `path` 的 `scene.save`）返回 `icicle.forbidden`；`icicle_run` 拒绝含 write/control 调用的 Run Script。错误结果是 `isError: true`，文本是 `{kind, message, hint?, path?, candidates?}`。

## 接进 MCP 客户端

Claude Code（`--` 之后原样作为服务器命令；路径用绝对路径，因为客户端的工作目录不一定是仓库根）：

```
claude mcp add --transport stdio icicle -- node /abs/path/icicle-engine/packages/mcp/src/bin.ts /abs/path/icicle-engine/examples/showcase
```

连接正在运行的浏览器页面或 Editor 里的 App：

```
claude mcp add --transport stdio icicle-page -- node /abs/path/icicle-engine/packages/mcp/src/bin.ts --url http://127.0.0.1:5173/__icicle/rpc/main /abs/path/to/project
```

连接 Project 上正在运行的 Editor（或 dev server、`icicle serve --http`），不用管端口：

```
claude mcp add --transport stdio icicle-editor -- node /abs/path/icicle-engine/packages/mcp/src/bin.ts --url auto/edit /abs/path/to/project
```

加 `--scope project` 会写进仓库根的 `.mcp.json`。也可以手写这个文件（下面的相对路径以仓库根为准），其他客户端的 stdio 配置同理：

```json
{
  "mcpServers": {
    "icicle": {
      "type": "stdio",
      "command": "node",
      "args": ["packages/mcp/src/bin.ts", "examples/showcase", "--read-only"]
    }
  }
}
```

需要 Node 24（直接运行 TypeScript 源码）。真实渲染的截图需要 GPU，默认用 lavapipe。stdout 只承载 MCP 消息，`icicle_run` 的 JSONL 日志写到 stderr。
