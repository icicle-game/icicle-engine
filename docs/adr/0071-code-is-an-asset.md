# 代码也是 Asset：Asset Path 相对 Project 根目录，Script 与 Shader 的 Asset Id 写在旁边的 `.uid` 里，移动文件改写相对 import

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

ADR-0068 让资产在任何地方移动都不断引用，代码却不在其中：Project Manifest 按路径指 Game，`src/` 里的文件在 Editor 里看不见，移动一个文件要手改所有 import。做法参照 Godot 4.4 之后的脚本：脚本是资源，id 存在 `<文件>.uid`，与其它资源同列。

**一个路径空间。** Asset Path 从 Project 根目录算起（相当于 Godot 的 `res://`），由 Project Manifest 的两个必填目录挂载：`assets` 与 `code`。`--scene`、`scene.load` 的 `path` 与 Asset Path 从此是同一种路径。两个目录都写成规范的相对路径，互不包含（不分大小写），不能是根目录自己，也不能在点目录或 `node_modules` 里；里面的文件是 Asset，外面的（`package.json`、`vite.config.ts`、`project.icicle`）不是，资产方法读写不到。文件不能从一个目录移到另一个，两个目录本身不能移动、改名、删除。引用是 id，所以 Scene 里没有东西要改。

**两种 Asset Kind。** `icicle.script`（`.ts .tsx .mts .js .mjs`）与 `icicle.shader`（`.wesl .wgsl`），解码得到文本，各有图标，共用色相 `script`。类型声明（`.d.ts`）不是 Asset。组件与 System 仍以注册名为身份，Scene 不指向代码文件；`asset("icicle.script")` 字段可以引用一个 Script，由 Game 自己用。

**id 在 `<文件>.uid`，只有一行 `id = "…"`。** 代码里没有放键的地方。补发、查重、认原主、缓存都与其它资产相同；移动、复制、删除带着它，Editor 不显示它。移动时它先走，按 id 找代码的一方不会在旧路径上看到它。

**Game 按 id 指名**：`game = "icicle.script:<Asset Id>"`。Host 在打开、重建、新建 App 时按 id 找它，所以移动之后 Project 照常运行、Play、重建。写成路径也能加载，但 `icicle ids` 会改成 id，`--check` 与 bake 报 `path_ref`。id 暂时丢失时（`.uid` 被删、还没有编辑会话补上）退回缓存里上次的路径；关着时复制出几份同 id 的文件也按缓存认原主，认不出就点名全部，由 `icicle ids --fix` 修好。没有 dev server 可问的页面同样用缓存；发行版由 `vite build` 把 Game 的 chunk 路径写进 `baked/manifest.json` 的 `game`，`icicle bake` 保留它。代码本身不进 `baked/`，归打包器。

**`asset.move` 改写相对 import。**（修订：Game 代码改为 C# 后没有相对 import。`asset.move` 不改代码，只把写着旧 Asset Path 的行列进 `mentions`；`asset.delete` 列出写着被删文件的路径或 id 的行；`asset.broken_refs` 也检查代码里按 id 写的引用，只看整个字符串就是一个引用的，运行时拼出来的不算。）移动任何文件时，两个目录里的代码（含 `.d.ts`）中指向它的相对说明符，以及随之移动的代码自己的相对说明符（目标在两个目录之外的也算），都改成移动之后的：`import`、`export … from`、`import("…")`、`require("…")`、`new URL("…", import.meta.url)`。原来的写法保留：省略扩展名、目录的 `index`、`.js` 指 `.ts`、`?query`。其余原文一个字不动，注释与字符串也不动。目录移动时内部的 import 不变。`asset.copy` 同样改写副本自己的相对说明符，让它引入的与原件相同。改不了的列进 `mentions`：HTML、运行时拼出来的路径与 glob、其它含相对路径的字符串、目录之外的代码、写着旧 Asset Path 的行。`asset.delete` 的 `mentions` 同样列出引入被删文件的行。页面里的 App 读代码用 `?icicle-file` 向 dev server 要文件本身，而不是 Vite 转换过的。core 自带一个只认注释、字符串、模板、正则的扫描器，因为它要在浏览器、Worker 与 Node 里都能跑。

**Editor**：Asset Browser 的根是 Project，下面是两个目录。双击 Script 或 Shader 经 Host Method `host.open_code` 用代码编辑器打开（`ICICLE_CODE_EDITOR`，否则 VS Code，否则系统的）；它只接受两个目录里的 Script 与 Shader。New Script 问一个名字，写一个最小的组件加 System。

## Considered Options

- **把整个 Project 根目录挂成可写的 Asset Source**：拒绝。协议就能改 `package.json` 与 `vite.config.ts`，等于能运行任意命令。
- **两个路径空间，代码另起前缀**：拒绝。`src/a.ts` 在协议里、命令行里、Editor 里要写三种。
- **id 写在代码首行的注释里**：拒绝。会随复制粘贴泄漏，格式化与打包工具会动它；Godot 同样否决。
- **id 写在 `<文件>.id.toml`**：拒绝。Godot 的 `.uid` 更短，一眼看得出不是配置。
- **用 TypeScript 或打包器的解析器改 import**：拒绝。前者几 MB，后者只有 Node 有。扫描器对仓库与 Vite 产物 906 个文件的 import 与 Rolldown 的结果一致。
- **改写移动之后指向不明的字符串**：拒绝。看不出它是不是路径；列出来由人判断。
- **组件以代码文件为身份**：拒绝。一个文件里可以有多个组件，注册名已经是身份（ADR-0017）。

## Consequences

- Project Manifest 多了必填的 `code`，没有它的 Project 打不开，错误说明要补什么；`game` 必须是 `icicle.script` 引用。格式版本不变。
- 每个代码文件旁多一个 `.uid`，随代码提交；模板的 `.gitattributes` 让 `*.uid` 不做行合并。
- `host.project` 的结果多了 `gamePath`；`OpenedProject` 的 `game()`、`startScene()`、`info()` 每次现找。
- Game 自带的、挂在根上的内存 Asset Source 不再被 Project 的资产目录盖住。
- 别名（`paths`、`imports`、`@/…`）与 WESL 模块路径不改写。WESL 的 `super::`、`package::` 相对于模块在 Shader Library 里的名字，这个名字由 Game 注册时给出，与文件在哪里无关；移动文件后改写它们反而会断。Game 按路径读 `.wesl` 的那一行列在 `mentions` 里。
