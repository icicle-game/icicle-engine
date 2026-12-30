# Project 不需要 package.json：从随引擎发布的模板目录新建，IDE 类型由打开时生成的 tsconfig 提供，新建不是 Host Method

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).
>
> **Note (storage ID):** 修订：项目级设置里的 `settings.storageId` 改为必填，玩家存档只按它定位，不做迁移。
>
> **Note (examples):** 修订：随引擎发布的 Project 分成 Project Template 与 Example 两类，都能新建成 Project。
>
> **Note (plugins):** 修订：Project Manifest 现在写插件清单和它们的选项，见 [ADR-0089](0089-plugins-in-the-project-file.md)。
>
> **Note:** IDE 支持已由 [ADR-0077](0077-idiomatic-dotnet11-modernization.md) 取代：每个 Project 带一个 `.csproj`，不再生成 tsconfig。

一个 Project 只由 Project Manifest、资产目录和代码目录组成。Project Manifest 是根目录下的 `project.icicle`，只有五个字段：格式版本、资产目录 `assets`、代码目录 `code`、Game，以及可选的起始 Scene；Game 与起始 Scene 写成 `icicle.script:`、`icicle.scene:` 开头的 Asset Reference，按 id 指名，文件移动之后仍然有效（ADR-0071）。另外还有项目级设置，其中 `settings.storageId` 必填：一个 UUID，是 Project 固定的身份。桌面、移动端、Web，开发运行和发行包的玩家存档都只按它定位，移动端的应用 id 也由它得出；窗口标题、发布名、目录名都不参与。`icicle new` 复制模板时写入新值。缺少这一项的 Project Manifest 打不开，`icicle ids --check` 报告缺失，`icicle ids --fix` 补写。不写项目名（目录名就是项目名），不写引擎版本（Editor 只带一份引擎，文件能否读取由格式版本把关），不写插件列表（以 Game 模块的 Plugin 为准），也不写画面分辨率（由 Game 的渲染插件选项决定）。

新建 Project 就是把一个随引擎发布的 Project 目录原样复制到目标位置。这些目录分两类：`Templates/` 里的 Project Template 只是起点，代码短、内容少，有空项目、3D、2D、第一人称、第三人称和横版跳跃六个；`Examples/` 里的 Example 演示引擎能做什么，是做成了的东西。同一类功能的小演示合在一个 Example 里（功能陈列馆的八个展厅、性能测试的六种负载），不各占一个 Project。命令是 `icicle new <dir> --template <名字>` 或 `--example <名字>`，两者只能给一个，都不给时用 3D 模板；给错了类别会报错并写出正确的写法，不会自动改用另一类。新 Project 里没有 `package.json` 和 `node_modules`：Editor 打开的 Project 中，`@icicle-engine/*` 总是解析到 Editor 随附的引擎。Game 需要第三方包时，由用户自己放 `package.json` 并安装，Editor 不做依赖管理。

IDE 的类型提示分两层。Project 提交一个只 extends `.icicle/tsconfig.json` 的 `tsconfig.json`。`.icicle/tsconfig.json` 由 Editor 每次打开 Project 时按随附引擎的实际位置生成：继承引擎自己的编译选项，并用 `paths` 把每个引擎包的每个 export 指到它的源码文件，与运行时的解析映射相同。生成的文件不进版本库，所以机器相关的绝对路径不会提交，换了 Editor 的安装位置也会自动更新。WebGPU 的类型包因此成为引擎的生产依赖，随 Editor 一起发布。

新建和打开 Project 不是 Host Method。Host Method 作用于已经打开 Project 的 Host 里的 App；新建时还没有 Project，起始界面也没有可以让 agent 连上的 Host。打开哪个 Project 是 Editor 窗口的界面状态。agent 新建 Project 用 `icicle new`，它复制的是同一套模板与示例，所以 Editor 能新建的，agent 也能新建。Editor 的起始界面经 Project 的 dev server 写文件，主进程只负责原生对话框和换 Project。最近项目由 dev server 记录在用户配置目录里。

## Considered Options

- **用代码生成新 Project 的文件**：拒绝。模板里有二进制资产，规范的 Scene 文本要用渲染插件的 Registry 才写得出来；用目录的话，模板本身就是可以打开、可以测试的 Project。
- **所有随引擎发布的 Project 都叫模板，放在一份清单里（上一版做法）**：拒绝。二十多个里只有两个是起点，其余要先删掉内容才能开始做自己的游戏；清单越长，越难看出该从哪个开始。
- **压力测试另放一个 `Benchmarks/` 目录**：拒绝。它和别的 Example 一样是可以打开、可以改的 Project，多一个目录就多一条查找和打包规则；`icicle bench --stress` 直接运行 Example `benchmark` 的场景。
- **提交的 `tsconfig.json` 直接写引擎安装目录的绝对路径，或者在 Project 里建 `node_modules` 链接**：拒绝。前者把机器相关的路径带进版本库；后者在 ZIP 制品和 Windows 上做不到，还会凭空造出 `node_modules`。
- **随引擎发 `.d.ts`**：拒绝。违背源码直出，而且引擎的 `.ts` 源码本身就是最准确的类型。
- **Project Manifest 记录项目名、引擎版本、插件列表或设计分辨率**：拒绝。每一项都已经有唯一的来源：目录名、随附的引擎、Game 的 Plugin、渲染插件的选项。
- **没有 `storageId` 时，存档目录按窗口标题、发布名或目录名定位，或不分 Project**：拒绝。玩家用 `--title` 换了标题、发布时换了 `--name`，存档就换了位置。Unity、Unreal、Godot 和 Android 都用构建时固定、在项目设置里声明的身份定位存档。用 UUID 不用名字，因为模板之间会重名，改名也会丢档。
- **把新建、打开 Project 做成 Host Method**：拒绝。新建时没有可连接的 Host；打开别的 Project 会关掉调用方自己所在的 dev server。CLI 命令和 Editor 共用模板，就满足了"Editor 能做的 agent 都能做"。
- **Editor 用随附的 npm 安装第三方依赖**：暂不做。需要 install 脚本的包会在 `PATH` 上找 `node`，制品里没有 Node。

## Consequences

- 新 Project 只要有 Editor 就能编辑和运行，不需要 Node 或包管理器；发行构建仍然需要装有 Node 的环境。
- 用 `icicle new` 建出的 Project，在 Editor 第一次打开它之前没有 `.icicle/tsconfig.json`，IDE 会报 extends 的文件找不到。
- 起始 Scene 只能是 `.scene` 文件，不能指向模型导入出的 Scene。
- Project Manifest 的格式是 `icicle.project@2`；Host 不读旧格式。
- 每个 Project Template 和 Example 带一个自己的固定 `storageId`，直接打开它运行时存档按它定位；`icicle new` 换成新值。没有 `storageId` 的旧 Project 要先运行 `icicle ids --fix`，此前按标题或目录名存下的档不会迁移过来。
- `Templates/` 与 `Examples/` 随制品发布，路径相对于随附引擎的根目录。
