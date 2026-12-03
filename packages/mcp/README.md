# @icicle-engine/mcp

把一个 App 通过 MCP（stdio，支持 2026-07-28 版规范，也兼容 2025 版的 `initialize` 握手）交给 MCP 客户端。它只是 Inspection Protocol 的客户端，所有操作都走协议方法。有两种接入方式：

```
bun packages/mcp/src/bin.ts <projectDir | game.ts> [--read-only] [--timeout ms] [App 参数]
bun packages/mcp/src/bin.ts --url <端点 | auto | auto/<appId>> [projectDir | game.ts] [--read-only] [--timeout ms] [App 参数]
```

仓库内也可以用 `bunx icicle-mcp …`。

### 自己启动 Headless App

给 Project 目录（或 Game 模块）时，进程内启动一个暂停的 Headless App（与 `icicle serve` 相同，但不开端口）。App 参数与 `icicle serve` 完全相同，原样透传：`--mode edit|play`、`--scene f`、`--seed N`、`--assets dir`、`--without p`（可重复）、`--config <plugin>=<JSON>`（可重复）、`--executor auto|single|parallel|<module>#<export>`、`--threads N`、`--adapter software|hardware`；`icicle-mcp --help` 列出全部。`app.info` 会报告 mode、seed、executor、threads。`icicle_run` 新开的 App 用同样的参数构建（`icicle_run` 的 `seed`/`dt`/`scene`/`mode` 参数优先）。`--scene` 相对 Project 根目录（Game 模块则相对工作目录），其余路径相对 MCP 服务器的工作目录。

### 连接运行中的 App（`--url`）

`--url` 指向一个已经在运行的 App 的 Inspection Protocol 端点，服务器不再自己启动 App：

| App 在哪里 | 端点 |
|---|---|
| 桌面 GPU Editor（`icicle editor [projectDir]`） | 默认自动监听本地空闲端口并写 `.icicle/endpoint.json`（`--no-http` 可关闭）；同时服务 `main`（Edit Mode）、`editor`（Editor App）及播放时的 `play` |
| 无窗口 Editor（`icicle editor [projectDir] --serve`） | 默认 `http://127.0.0.1:15710/__icicle/rpc`；包含 `/__icicle/rpc/main`、`/__icicle/rpc/editor` 和 `GET /__icicle/apps` |
| `icicle serve <game> --http` | stderr 打印的 `url`（默认 `http://127.0.0.1:15710/__icicle/rpc`）；也有 `/__icicle/rpc/main` 和 `GET /__icicle/apps` |
| 浏览器页面（dev server 使用 `@icicle-engine/vite` 的 `icicle()` 插件，页面 `mount(game, { inspect: true })`） | `http://127.0.0.1:5173/__icicle/rpc/<appId>`；`GET /__icicle/apps` 列出 `{appId, instance, role?}` |
| 以上任何一个，只要它服务的是 Project | `auto`（主 Game App，如 `main`/`play`）或 `auto/<appId>`（如 `auto/editor`），从 Project 的 Endpoint File 读 |

- **`--url auto`**：桌面 Editor、`icicle editor --serve`、`icicle serve <projectDir> --http` 和 Vite dev server 运行期间都在 Project 根目录写 `.icicle/endpoint.json`（Endpoint File，原子写，退出时删除）。`--url auto` 每次调用都重新读它，所以 Editor 换了端口重启后不用重启 MCP 服务器。Project 目录取位置参数，不给时取工作目录。没有这个文件时返回 `icicle.disconnected`。CLI 同样可以：`bun packages/cli/src/bin.ts rpc --url auto [--project dir] app.info`。
- **多 App 路由**：同一个 MCP 连接下，先调 `icicle_apps` 查看 Host 上运行的所有 App（例如 `main`、`play`、`editor`），再在 `icicle_discover`、`icicle_call`、`icicle_screenshot`、`icicle_thumbnail` 里传 `appId` 即可直接切换目标 App，无需重启 MCP 服务器。
- 可以再给 Project 目录：截图的 `resource_link` 按它解析（不给时按工作目录），并且启用 `icicle_run`（在新的 Headless App 里跑，App 参数用于它）。不给 Project 时没有 `icicle_run`。
- **`--read-only`**：
  - `icicle_call` 每次调用前按目标 App 的 `rpc.discover` 查效果类别，write/control 调用（含带 `writeParams` 的 read 方法，如带 `path` 的 `scene.save`）在发出前即返回 `icicle.forbidden`。
  - `icicle_run` 在新启的 Headless App 内原生开启 `readOnly: true`，不依赖远端连接的 App 类型（即使连接的是 `editor`，也无法在 `icicle_run` 中绕过只读限制）。
  - 端点不带 appId（以 `/__icicle/rpc` 结尾，或 `auto`）时，第一次调用按 `GET /__icicle/apps` 固定到最新的 Game App（跳过 `role: "editor"`，不会误连到 `editor`），并通过同批 `app.info` 校验 Instance Id，App 消失或重建时返回 `icicle.disconnected`。
- 连接断开时工具不会挂起，返回 `icicle.disconnected`（消息里带 URL）；App 回来后直接重试即可。
- 超时：默认 60 秒，`--timeout <ms>` 可调整。

## 工具

| 工具 | 作用 | 注解 |
|---|---|---|
| `icicle_apps` | 调 `host.apps`，列出当前 Host 上所有运行中的 App（`appId`、`mode`、`role`、`status`、`instance`） | `readOnlyHint: true` |
| `icicle_discover` | `{method?, appId?}` 不带 `method` 时列出目标 App 的所有 Inspection Method（名称、摘要、`effect`、`writeParams`）；带 `method` 时返回其参数与结果 JSON Schema | `readOnlyHint: true` |
| `icicle_call` | `{method, params?, appId?}` 调用一个方法并返回结果 JSON；写操作当场生效，`app.step` 推进 | 只读模式下 `readOnlyHint: true`，否则 `destructiveHint: true` |
| `icicle_screenshot` | `{name?, view?, window?, messages?, appId?}` 调 `render.screenshot {inline: "preview"}`，返回预览图、`resource_link` 和像素统计 | `readOnlyHint: true` |
| `icicle_thumbnail` | `{ref, size?, file?, appId?}` 调 `render.thumbnail {inline: "preview"}`；`file: false` 时只返回内联预览不写盘 | `readOnlyHint: true` |
| `icicle_run` | `{script, frames?, seed?, dt?, scene?, mode?}` 在新的 Headless App 里执行 Run Script 并返回 Run Result；不影响正在运行的 App | 同 `icicle_call` |

## 接进 MCP 客户端

Claude Code（`--` 之后原样作为服务器命令；路径用绝对路径，因为客户端的工作目录不一定是仓库根）：

```
claude mcp add --transport stdio icicle -- bun /abs/path/icicle-engine/packages/mcp/src/bin.ts /abs/path/icicle-engine/examples/showcase
```

连接 Project 上正在运行的桌面 Editor（或 `icicle editor --serve`、`icicle serve --http`），不用管端口，一个连接同时访问 `main`、`play` 和 `editor`：

```
claude mcp add --transport stdio icicle-editor -- bun /abs/path/icicle-engine/packages/mcp/src/bin.ts --url auto /abs/path/to/project
```

加 `--scope project` 会写进仓库根的 `.mcp.json`：

```json
{
  "mcpServers": {
    "icicle": {
      "type": "stdio",
      "command": "bun",
      "args": ["packages/mcp/src/bin.ts", "examples/showcase", "--read-only"]
    }
  }
}
```

需要 Bun 1.4+（直接运行 TypeScript 源码与原生 WebGPU FFI）。真实渲染的截图需要 GPU，默认用 lavapipe。stdout 只承载 MCP 消息，`icicle_run` 的 JSONL 日志写到 stderr。
