# 资产：作者资产是按类型命名的 TOML 文件，源文件经确定性 Importer 导入到项目内的 Import Cache；icicle bake 产出发行用的 Baked Data

> 资产的身份已由 ADR-0068 改为 Asset Id；下文已删去"身份是 Asset Path、`asset.move` 改写引用"的规定。Asset Path 已由 ADR-0071 改为从 Project 根目录算起，代码也是 Asset。
>
> **Note:** 发行格式已改：`icicle bake` 与 `icicle publish` 把 Baked Data 写成 `content/*.icpak` 内容包，不再有 `vite build` 与 `baked/manifest.json`。

本 ADR 取代 ADR-0024，重申它的骨架，并补上它当时留空的格式、缓存、重新导入、移动与发行。

引擎的资产分三层。**作者资产**是引擎定义的 TOML 文本，由人和 agent 直接编写，进版本库，文件名以类型结尾：Scene 是 `.scene`，Material 是 `.material`，由它的 Asset Kind 认领；命名规则见 ADR-0067。作者资产没有 Importer，Asset Kind 直接解析文件字节。预制体不是单独的类型：被 Scene Instance 引用的 `.scene` 就是嵌套场景。**源文件**是外部格式（glTF、GLB、VRM、PNG、JPEG，以后加 KTX2 等），进版本库，由 Importer 认领扩展名；它旁边可选的 `<文件名>.import` 是 Import Settings（TOML），缺省时全部取 Importer 的默认值，只有"文件不存在"才等于没有设置。**导入产物**是 Importer 输出的 Baked Data（Baked Mesh、Baked Texture、Animation Clip、VRM 元数据，以及导入出的 Material、Scene 文本），格式由引擎定义，随版本自由变化，不需要迁移；它只存在于 Import Cache 和发行包里，从不作为作者文件出现在资产目录中。Project Manifest（`project.icicle`）和 Run Script（`.run`）不是 Asset，但同样是 TOML 文件。各文件的 TOML 写法由 ADR-0046 规定。

事实来源是源文件加 Import Settings，再加作者资产。Importer 是确定性纯函数：输入是源文件字节、Import Settings 和它经上下文读到的文件，输出是一个或多个 Asset 的 Baked Data；不碰 World 和 GPU，不读时钟，不用随机数，不用 Host 的原生解码器，同样的输入得到逐字节相同的输出。同一个 Importer 在两处运行，结果相同：开发期加载资产时（浏览器、Node、Editor 都一样，不需要构建步骤），以及 `icicle bake`；发行版只加载 Baked Data，不运行 Importer。Asset Kind、Importer、Asset Source 和 Material Mapper 是资产 Plugin 定义的 Registry 种类（ADR-0017）；Importer 和 Asset Kind 都可以认领扩展名，两者之间、同类之间认领同一扩展名都按平级冲突报错。扩展名的认领不区分大小写（相机和 Windows 写出的 `.PNG`、`.GLB` 照样导入），Asset Path 仍区分大小写。Asset Source 按路径前缀挂载，Plugin 的内置资产挂在 `@<Namespace>/` 下。

开发期的导入结果写进 Project 内的 **Import Cache**（`.icicle/cache/`，不进版本库）。缓存键是 SHA-256 的 Import Key，覆盖 Importer 的 id 与版本、Import Settings、Material Mapper 的 id 与版本、产出的每种 Asset Kind 的 Baked Data 布局版本，以及每个读入文件的路径与内容。每个源文件一条记录，记下读入文件清单和全部子资产的 Baked Data。加载时按记录重算 Import Key，相同就直接使用，否则重新导入并覆盖记录。因为 Importer 是确定性的，命中缓存与重新导入的结果逐字节相同；Importer 和 Baked Data 布局的作者因此必须在输出变化时提升版本。删掉缓存只会变慢。没有可写文件的 Host 不缓存。

Asset Path 是从 Project 根目录算起的路径（ADR-0071），正斜杠，区分大小写，不含 `..`、`:`、`"` 和控制字符；同一源文件导入出的多个 Asset 用 `#` 后的名字区分。身份与引用的写法见 ADR-0068。组件字段里存的是只在一次运行内有效的 Asset Handle，World Hash 按引用字符串计。引用只出现在引擎自己的文本格式里。断引用由只读的 `asset.broken_refs` 报告，`icicle bake` 在烘焙前也做同样的检查。想单独维护模型里的某个 Material 或 Scene 时，用 `asset.extract` 把它写成作者资产；Material 同时写入源文件 Import Settings 的重映射，模型导入出的 Scene 从此引用这个文件。

加载是异步的，但只在 Step 开头生效：`assets.load` 立即返回 Handle；已完成的加载在 `first` Schedule 的第一个 System 里按请求顺序生效，并写出资产事件；状态是 loading、ready、failed 之一；没就绪的网格不画，没就绪或失败的纹理先指向占位纹理；Headless run 的固定步长 Driver 在每次 Step 前等待 `settled()`。重新加载就地替换数据，Handle 不变。Asset Source 可以报告文件变化：开发期 dev server 监听 Project 的两个目录（资产与代码），把变化转给页面和 Editor 里的 App。源文件、它的 Import Settings，或它的导入读过的任何文件一变，受影响的 Asset 就重新加载，仍在 Step 开头生效。Headless run 和 `icicle serve` 不监听。

`icicle bake` 在发行前运行（`vite build` 之后，因为 Vite 会清空输出目录）：它先做 `asset.broken_refs` 的检查，再导入资产目录下的每个源文件（命中 Import Cache 就复用），把每个 Asset 的 Baked Data 和其余文件（作者资产等，Import Settings 与代码除外）的原文按内容 hash 命名写到 `<out>/baked/`，最后写 Asset Manifest `<out>/baked/manifest.json`（Asset Path → 文件，以及各文件的 Asset Id；`vite build` 写下的 Game 的 chunk 路径原样保留）。有断引用或导入失败时列出问题、以退出码 1 结束，不写 Asset Manifest。发行版的 Host（浏览器的 `openProject`、Node 的 `icicle run <dir>`）在 Project 根下发现 `baked/manifest.json` 时，挂一个只按 manifest 读 Baked Data 的 Asset Source，不运行 Importer；Project Manifest 里的起始 Scene 也按 manifest 读出。作者资产在发行包里仍是 TOML 原文。`icicle bake` 是开发工具，打包的 Editor 不带它。

## Considered Options

- **以导入结果为事实来源**（Unreal 式，导入成进版本库的引擎二进制文件）：拒绝。格式一变就要写迁移；二进制文件不可 diff，agent 读写不了；"放一个文件、跑起来"的循环里多了一步导入。
- **导入时自动把模型里的 Material、Scene 写成作者资产**：拒绝。会产生大量没人改的文件，而且"重新导入时覆盖还是保留手改"没有好答案。按需提取把边界划清楚。
- **单独的预制体类型**：拒绝。它与 Scene 格式相同，嵌套已由 Scene Instance 承担。（"覆盖有意不做"已由 ADR-0079 取代：覆盖是 Scene Overrides。）
- **只做离线烘焙，运行时只认引擎格式**：拒绝。agent 每改一次源文件都得先烘焙，否则测到的是过期数据。
- **在 Vite 插件里导入**：拒绝。违反 ADR-0009，Node Host 和 Task Pool 的 Worker 加载不了。
- **内容 hash 作身份**：拒绝。改一个像素身份就变了。内容 hash 只用作缓存键和发行文件名。
- **缓存放在用户目录或全机共享**：拒绝。项目内的缓存路径确定，随项目一起删除，项目之间不会冲突。
- **缓存先比 size 和 mtime**：暂不做。要给 Asset Source 加 stat；SHA-256 已比冷导入快两个数量级。
- **改写引用时把文件解析后按规范写法整文件重写**：拒绝。需要全部 Component Schema，缺 Plugin 时写不出来，还会丢注释、重排手写文件。
- **烘焙时把 TOML 转成 JSON 或二进制**：拒绝。每种 Asset Kind 多一条 decode 路径，换来的只是省掉一个约 6.6 KB 的解析器。
- **只烘焙从起始 Scene 可达的资产**：暂不做。Game 代码里动态加载的引用收集不到，发行版会缺资产。
- **浏览器原生解码**、**加载完成立刻生效**、**在 Step 里同步等待加载**：拒绝，理由同 ADR-0024。

## Consequences

- `AssetKind` 多了 `extensions`、`bakedVersion`、`author`；`AssetSource` 多了可选的 `watch`、`move`、`baked`。`.scene` 由 `icicle.scene` 认领，`.material` 由 `icicle.material` 认领。Importer 的输出（包括算法）变化时必须提升 `version`；`render` 改 Baked Mesh 或 Baked Texture 的布局时必须提升 `bakedVersion`。
- 导入出的 Scene 和 Material 的 Baked Data 仍是 JSON 文本，它们的 Asset Kind 按路径是不是自己认领的文件区分 TOML 与 JSON（ADR-0067）。
- `vite build` 不再复制资产目录，发行需要在其后运行 `icicle bake`。Baked Texture 未压缩，纹理多的游戏发行体积大，要靠传输压缩，以后用 KTX2。Game 自己注册 Importer，所以发行 bundle 里仍有导入代码，只是发行期不运行；它们的 WASM 不随发行（ADR-0072）。
- Import Key 改用 SHA-256（WebCrypto）；没有 `crypto.subtle` 的 Host 不缓存。缓存键不进 World Hash。
- Asset Source 的 `read` 仍要区分"不存在"（`NotFoundError`）与"读取失败"，`.import` 同样遵守。
