# @icicle-engine/mcp

把一个 Project 的 App 通过 MCP（stdio，支持 2026-07-28 版规范，也兼容 2025 版的 `initialize` 握手）交给 MCP 客户端。它只是 Inspection Protocol 的客户端：App 以暂停状态启动，所有操作都走协议方法。

```
node packages/mcp/src/bin.ts <projectDir | game.ts> [--read-only]
```

仓库内也可以用 `pnpm exec icicle-mcp <projectDir>`。

## 工具

| 工具 | 作用 | 注解 |
|---|---|---|
| `icicle_discover` | 不带参数时列出所有 Inspection Method（名字、摘要、效果类别）；带 `method` 时返回该方法的参数和结果 JSON Schema | `readOnlyHint: true` |
| `icicle_call` | `{method, params?}` 调用一个方法，返回结果 JSON；写操作当场生效，`app.step` 推进 | 只读模式下 `readOnlyHint: true`，否则 `destructiveHint: true` |
| `icicle_screenshot` | `{name?, path?, view?}` 调 `render.screenshot {inline: "preview"}`，返回预览图（长边不超过 256）作为 image 内容、指向完整 PNG 文件的 `resource_link` 和像素统计 | `readOnlyHint: true` |
| `icicle_run` | 在一个新的 Headless App 里执行 Run Script（对象，或相对 Project 的文件路径），返回 Run Result；不影响正在运行的 App | 同 `icicle_call` |

效果类别到注解的映射：`read` → `readOnlyHint: true`；`control` → `readOnlyHint: false, destructiveHint: false`；`write` → `readOnlyHint: false, destructiveHint: true`。每个工具取它能触及的最宽的类别。

`--read-only`：`icicle_call` 调 write/control 方法时返回 `icicle.forbidden`；`icicle_run` 拒绝含 write/control 调用的 Run Script。错误结果是 `isError: true`，文本是 `{kind, message, hint?, path?, candidates?}`。

## 接进 MCP 客户端

Claude Code（`--` 之后原样作为服务器命令；路径用绝对路径，因为客户端的工作目录不一定是仓库根）：

```
claude mcp add --transport stdio icicle -- node /abs/path/icicle-engine/packages/mcp/src/bin.ts /abs/path/icicle-engine/examples/showcase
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
