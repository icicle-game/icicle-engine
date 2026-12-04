# Project 不需要 package.json：从随引擎发布的模板目录新建，IDE 类型由打开时生成的 tsconfig 提供，新建不是 Host Method

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

一个 Project 只由 Project Manifest、资产目录和代码目录组成。Project Manifest 是根目录下的 `project.icicle`，只有五个字段：格式版本、资产目录 `assets`、代码目录 `code`、Game，以及可选的起始 Scene；Game 与起始 Scene 写成 `icicle.script:`、`icicle.scene:` 开头的 Asset Reference，按 id 指名，文件移动之后仍然有效（ADR-0071）。另外还有可选的项目级设置。不写项目名（目录名就是项目名），不写引擎版本（Editor 只带一份引擎，文件能否读取由格式版本把关），不写插件列表（以 Game 模块的 Plugin 为准），也不写画面分辨率（由 Game 的渲染插件选项决定）。

新建 Project 就是把一个 Project Template 目录原样复制到目标位置。模板随引擎发布，每个模板本身都是一个可以打开的 Project，目前有 3D 和 2D 两个。新 Project 里没有 `package.json` 和 `node_modules`：Editor 打开的 Project 中，`@icicle-engine/*` 总是解析到 Editor 随附的引擎。Game 需要第三方包时，由用户自己放 `package.json` 并安装，Editor 不做依赖管理。

IDE 的类型提示分两层。Project 提交一个只 extends `.icicle/tsconfig.json` 的 `tsconfig.json`。`.icicle/tsconfig.json` 由 Editor 每次打开 Project 时按随附引擎的实际位置生成：继承引擎自己的编译选项，并用 `paths` 把每个引擎包的每个 export 指到它的源码文件，与运行时的解析映射相同。生成的文件不进版本库，所以机器相关的绝对路径不会提交，换了 Editor 的安装位置也会自动更新。WebGPU 的类型包因此成为引擎的生产依赖，随 Editor 一起发布。

新建和打开 Project 不是 Host Method。Host Method 作用于已经打开 Project 的 Host 里的 App；新建时还没有 Project，起始界面也没有可以让 agent 连上的 Host。打开哪个 Project 是 Editor 窗口的界面状态。agent 新建 Project 用 `icicle new`，它复制的是同一套模板，所以 Editor 能新建的，agent 也能新建。Editor 的起始界面经 Project 的 dev server 写文件，主进程只负责原生对话框和换 Project。最近项目由 dev server 记录在用户配置目录里。

## Considered Options

- **用代码生成新 Project 的文件**：拒绝。模板里有二进制资产，规范的 Scene 文本要用渲染插件的 Registry 才写得出来；用目录的话，模板本身就是可以打开、可以测试的 Project。
- **提交的 `tsconfig.json` 直接写引擎安装目录的绝对路径，或者在 Project 里建 `node_modules` 链接**：拒绝。前者把机器相关的路径带进版本库；后者在 ZIP 制品和 Windows 上做不到，还会凭空造出 `node_modules`。
- **随引擎发 `.d.ts`**：拒绝。违背源码直出，而且引擎的 `.ts` 源码本身就是最准确的类型。
- **Project Manifest 记录项目名、引擎版本、插件列表或设计分辨率**：拒绝。每一项都已经有唯一的来源：目录名、随附的引擎、Game 的 Plugin、渲染插件的选项。
- **把新建、打开 Project 做成 Host Method**：拒绝。新建时没有可连接的 Host；打开别的 Project 会关掉调用方自己所在的 dev server。CLI 命令和 Editor 共用模板，就满足了"Editor 能做的 agent 都能做"。
- **Editor 用随附的 npm 安装第三方依赖**：暂不做。需要 install 脚本的包会在 `PATH` 上找 `node`，制品里没有 Node。

## Consequences

- 新 Project 只要有 Editor 就能编辑和运行，不需要 Node 或包管理器；发行构建仍然需要装有 Node 的环境。
- 用 `icicle new` 建出的 Project，在 Editor 第一次打开它之前没有 `.icicle/tsconfig.json`，IDE 会报 extends 的文件找不到。
- 起始 Scene 只能是 `.scene` 文件，不能指向模型导入出的 Scene。
- Project Manifest 的格式是 `icicle.project@2`；Host 不读旧格式。
- 模板目录随制品发布，路径相对于随附引擎的根目录。
