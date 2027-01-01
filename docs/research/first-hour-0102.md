# 别的引擎怎样带新作者走完第一小时

调研日期 2027-01-01，对应 issue 1448。Icicle 的现状只读了源码、文档和 README 的截图，没有运行过程序。

## 先看结论

1. **第一小时最常断在两头，不在中间。** 开头是下载、安装、等编译；结尾是“怎么给别人”。Godot、Unity、Unreal、Defold、Bevy 在这两头都有官方承认或反复出现的抱怨。中间的“改一样东西、按下播放”，各家已经很接近。
2. **Icicle 的中间一段不差**：模板和示例随包自带、离线可用；游戏在编辑器里播放；C# 保存后自动重建；中文教程完整。
3. **Icicle 的两头有明显的缺口**：README 没有下载链接，快速开始从编译源码讲起；发布需要另装 .NET 11 SDK，而编辑器里没有事先说明；帮助菜单里没有教程。
4. **编辑器里的引导有实验依据，但只在“用户自己选、做真动作、很短”时成立。** 打断人的导览在简单手机应用的实验里没有效果。先把路磨平，再做引导。

## 依据的强弱

| 标记 | 意思 |
| --- | --- |
| 【实验】 | 有对照组的研究 |
| 【数据】 | 引擎团队公布的调查，或由原始数据算出 |
| 【官方】 | 官方文档、发布说明、团队成员的说法。能证明“这样做”，不能证明“有效” |
| 【得票】 | 官方仓库里的请求和 👍 数，2027-01-01 读取 |
| 【个例】 | 单个用户的说法 |
| 【推论】 | 我的判断，没有直接依据 |

Godot 2026 社区调查公开了全部原始回答（2003 份）[1]，下面的百分比由它算出。“学习者”指选了“正在跟教程或学习怎么用”的 313 人。参与者是自愿填写的 Godot 用户，不代表所有新作者。

## 各阶段对照

### 一、下载和第一次打开

| 引擎 | 做法 | 已知的问题 |
| --- | --- | --- |
| Godot | 官网下载；68.7% 的人从官网拿，Steam 占 12.1%【数据】[1] | 换了签名证书后 Windows 仍会拦，官方说只能等系统信任新证书【官方】[2][3] |
| Unity | 先装 Hub，再装编辑器；新建项目要有账号和有效许可【官方】[4] | Hub 登录失败的帖子在 2026 年仍然出现【个例，只见搜索摘要】 |
| Unreal | 启动后是项目浏览器【官方】[5] | 第一次打开要编译几千个着色器。一个帖子有 4 万次浏览、66 楼，开头就说“这正是让我这样的人迈不出第一步的原因”【个例】[6] |
| Defold | 一个编辑器，开始界面分最近、模板、教程、示例【官方】[7] | 以前没有网络就建不了空项目，多次有人报告【得票 8】；2025-08 起随编辑器附带空项目，其余模板仍要下载【官方】[8] |
| GDevelop | 有网页版编辑器；第一次进入有一份问卷，问目标和经验【官方，源码】[9] | 问卷是否有帮助，没有公开数据 |
| Bevy | 装 Rust、系统依赖，再 `cargo add`；官方说第一次构建“相当于从头构建一个引擎”【官方】[10] | 有人要求提供预编译版本：新手等约 30 分钟才看到 hello world【得票 4】[11] |
| GameMaker | 开始页有项目、最近、版本、学习资源四块，第一次有可跳过的向导【官方】[12] | 未查 |
| **Icicle** | 下载 ZIP 或 tar，解压即用，约 180 到 225 MB | README 全文没有指向发布页的链接；没有 macOS 包；发布流程里没有签名步骤 |

### 二、第一个项目

| 引擎 | 做法 |
| --- | --- |
| Godot | “新建项目”只建空项目，示例在另一个页签，要先点“联网”【官方】[13]。有人要求把模板放进新建窗口【得票 14】[14] |
| Unity | 模板分核心、示例、学习三类；“学习”里有在编辑器内一步步带着做的项目【官方】[4][15] |
| Unreal | 先选行业再选模板。5.6 起每个模板有“变体”（战斗、横版、平台跳跃），同时缩小了体积【官方】[16] |
| Defold | 模板、教程、示例都在新建窗口里【官方】[7]。有人指出“很多新用户不知道网站上有 Examples，因为只有看文档才会发现”【个例】[17] |
| **Icicle** | 开始界面：6 个模板、13 个示例，随包自带，每个有名字和一句说明。没有图片，没有教程入口（`StartScreenView.cs`） |

### 三、学第一样东西

| 引擎 | 做法 |
| --- | --- |
| Unity | “Get Started with Unity”在编辑器里带着做，标称 45 分钟，最后一步可选“发布并分享”【官方】[15] |
| Unreal | 5.7 新增 Home Panel，集中放教程、文档、论坛、最近项目，还有可交互的 Getting Started 示例【官方】[18] |
| GDevelop | 11 段编辑器内的短课，标称 1 到 3 分钟，每段做成一件事：跳跃、血条、发射子弹【官方，源码】[19] |
| Godot | 在线文档加两篇“第一个游戏”。2020 年重写时的目标是“尽快到能跟着做第一个游戏的程度”【官方】[20]。编辑器内的导览由第三方 GDQuest 提供 [21] |
| Roblox | 2021 年重做新手课程，因为发现“不善于自学、或者被内容的数量和难度压倒的人，很可能放弃”【官方】[22] |
| **Icicle** | 一篇写得好的《接星星》：八步，约 150 行 C#，中英文。但编辑器里没有任何地方提到它，第一步用的是命令行 |

### 四、第一次改动和写代码

| 引擎 | 做法 |
| --- | --- |
| Godot | 自带代码编辑器。67.1% 的人只用它，学习者中是 75.7%【数据】[1]。写 C# 要另装 .NET SDK、自己配外部编辑器【官方】[23] |
| Godot C# 用户 | 286 人中 VS Code 38.8%、Rider 33.9%、Visual Studio 15.0%【数据】[1] |
| GDevelop | 不写代码，用事件表；改完按“更新”就在开着的预览里生效【官方】[24] |
| **Icicle** | 双击脚本打开外部编辑器。选哪个只能靠环境变量 `ICICLE_CODE_EDITOR`；在 Windows 上没设它就每次弹出“打开方式”（`ProjectTools.cs:772`） |

### 五、按下播放

| 引擎 | 做法 | 已知的问题 |
| --- | --- | --- |
| Godot | 4.4 起游戏嵌在编辑器里【官方】[25] | 这曾是最受欢迎的编辑器请求之一【得票 526】[26]。C# 热重载的请求仍未关闭【得票 101】[27] |
| Unity | 新版手册：默认不再重载域，因为等待会“明显拖慢开发”【官方】[28]。6.0 的默认还是重载 [29] | 播放时的改动退出就丢，Cinemachine 为此单独做了保存【官方】[30] |
| GDevelop | 播放键在预览开着时变成“更新”【官方】[24] | |
| Defold | 可以热重载到运行中的游戏，包括真机【官方】[31] | |
| Bevy | 命令行构建；0.17 起有 Rust 热补丁，范围有限【官方】[32] | 编译慢，官方文档用一大节讲怎样加快 [10] |
| **Icicle** | `F5`，游戏面板在编辑器内；保存代码自动重建；还能退回过去的步 | 这一段领先。停止时丢弃播放中的改动，只在提示文字里说明 |

### 六、给别人

| 引擎 | 做法 | 已知的问题 |
| --- | --- | --- |
| Godot | 先下载“导出模板”再导出【官方】[33] | 4.7 的发布说明自己承认，必须下载全部平台的模板是“常见问题”，并改成按平台下载【官方】[34]。此前的请求【得票 62】[35]。导出窗口有三个导出按钮，“每次只想做一个能玩的版本时都要多想”【得票 57，四个多月】[36] |
| Unity | 装 Web 模块、切平台，再点 Publish to Play，得到链接【官方】[37] | 模块要回 Hub 里装，教程专门用一节讲 [37] |
| GDevelop | 点分享，上传完显示链接和二维码，免费托管；可以给测试者单独的链接【官方】[38] | 需要登录 |
| Construct 3 | 远程预览：生成一个链接，别人在浏览器里直接玩【官方，只见搜索摘要】[39] | 关掉窗口就失效 |
| Scratch | “分享”在界面顶部。头 27 个月分享了 50 万个作品，15% 以上是改编【数据】[40] | |
| PICO-8 | 一条命令导出网页，手册有上传 itch.io 的专门一节【官方】[41] | |
| Bevy | 2D 模板带一条 GitHub 流水线，可以发到 itch.io【官方】[42] | 要先配密钥和变量 |
| **Icicle** | 一个发布窗口，默认选中“可更新”的桌面版，有进度，完成后可以“打开输出目录” | 需要 .NET 11 SDK，窗口里没说；要自己打 ZIP；网页版只能用命令行 `icicle preview` 试玩 |

## 被证明有效的

- **在真实界面上一步步带着做，比照着纸做快、错得少。** Stencils 教程让人快 26%，错误更少，学到的程度相近【实验，只见搜索摘要】[43]。
- **及时的反馈让引导更有用。** 两个编辑器内教程对比，有目标和即时反馈的一组多完成 10% 的测试任务，快 20% 到 76%【实验】[44]。
- **引导对复杂的东西才值得。** 4.5 万名玩家的对照研究：教程让最复杂的游戏多玩 29%，对两个简单的没有明显作用【实验，只见搜索摘要】[45]。游戏引擎属于复杂的一类【推论】。
- **分享本身是动力。** Scratch 团队写道，把作品放到许多人面前、得到反馈，对很多人是很强的动力【官方】[40]。

## 被证明没用的

- **打断人的导览。** 70 人的测试里，看过教程的人成功率 91%，跳过的 94%，没有差别，而且看过的人觉得任务更难【实验】[46]。测的是简单的手机应用。
- **只看一遍的说明。** 同一团队总结：人急着开始用，会跳过；看过的也记不住。他们称赞的例子是放在侧栏、要亲手做、随时能再打开的教程【官方】[47]。

## 反复被抱怨的

| 抱怨 | 依据 |
| --- | --- |
| 发布前还要另外下载或安装东西 | Godot [33][34][35]，Unity [37] |
| 还没开始就要等很久 | Unreal [6]，Bevy [10][11] |
| 示例和教程藏在别处，新人不知道有 | Defold [17]，Godot [14] |
| 导出后不知道文件在哪里、该发哪几个 | 要求导出后打开文件夹【得票 10】[48]；有人在比赛里看到许多人遇到“找不到 .pck”，很困惑【个例】[49] |
| C# 是二等公民 | “C# deserves more”【得票 119】[50]；Godot 4 的 C# 不能导出网页，四年未解决【得票 89】[51] |

## 给 Icicle 的点子，按对新作者的帮助排序

大小按改动范围估计：S 只动一处；M 动几个文件，带界面和测试；L 动几个子系统。

### 1. README 先给下载，再讲源码（S）

- **依据**：约七成的人从官网下载 [1]；要先编译才能看到东西，Bevy 的官方文档也要为它专门解释 [10]，有人直说这会拦住新手 [11]。
- **现在**：README 两种语言都没有发布页的链接。快速开始先列 .NET SDK、CMake、Rust，示例命令全是 `dotnet run --project …`。
- **改成**：第一屏放“下载 Windows / Linux → 解压 → 双击 `icicle`”，然后是教程链接。命令一律写 `icicle …`。从源码构建移到单独一页。写明没有 macOS 包（Godot 用户中 13.9% 在 macOS 上工作 [1]），以及 Windows 可能弹出“已保护你的电脑”。

### 2. 发布前就说清楚缺什么（S），再做到什么都不用装（L）

- **依据**：这是各家共同的痛处，Godot 在 4.7 专门改了它 [34]。
- **现在**：`Publish.cs` 直接启动 `dotnet`，没有事先检查，发布窗口也没提 SDK。没装时会看到什么，我没有运行验证。
- **改成，第一步（S）**：打开窗口时检查。缺少时在对应的选项下面写“需要 .NET 11 SDK”，给出下载地址，“发布”不可点。网页版同样检查工作负载，原生版检查 C++ 编译器。
- **改成，第二步（L）**：“可更新”的桌面版不再需要 SDK。编辑器包里已有 .NET 运行时和编译 C# 的 Roslyn，这种打包方式也本来就把引擎和游戏代码分开，可以随包附带编好的播放器。要先弄清：插件决定发布带哪些模块，预编译的播放器怎样做到同样的取舍。

### 3. 发布完成后，窗口给出下一步（M）

- **依据**：[36][48][49]；GDevelop 上传完就给链接和二维码 [38]。
- **现在**：弹出一条消息，只有“打开输出目录”。教程让人自己打 ZIP。
- **改成**：窗口停在完成页，三个按钮：**运行**、**打开文件夹**、**打包成 ZIP**。网页版的“运行”就是在编辑器里启动现有的 `PreviewServer` 并打开浏览器。旁边一句话说明发哪个文件。

### 4. 编辑器里能找到教程（M）

- **依据**：Unreal [18]、GameMaker [12]、Defold [7] 都把学习入口放在第一屏；[17] 说明放在网站上的例子新人看不到。
- **现在**：开始界面没有学习入口。帮助菜单只有“命令面板”和“快捷键”两项（`MainMenu.cs`）。Host 没有打开网址的方法。
- **改成**：没有最近项目时，右侧空着的位置显示“做第一个游戏”，点开是《接星星》，并同时建好项目。帮助菜单加教程、指南、参考、反馈问题。文档跟随界面语言和引擎版本。

### 5. 选代码编辑器，一次选好（M）

- **依据**：学习者中 75.7% 不离开引擎就能写代码 [1]，Icicle 做不到，所以跳出去的这一步必须顺。三种编辑器覆盖近九成的 Godot C# 用户 [1]。
- **现在**：只认环境变量；Windows 每次问，而且只打开单个文件，不打开项目文件夹。
- **改成**：设置里一行“代码编辑器”，自动找出 VS Code、Rider、Visual Studio；第一次双击脚本时问一次。总是连同项目文件夹一起打开。新项目的代码补全在没装 SDK 时是否可用，需要走查确认。

### 6. 新项目打开时，已经选中一样能改的东西（S）

- **依据**：【推论】。旁证：Unity 的人说，初学者会被过长的选项列表压倒，所以减少了默认显示的项【官方，只见搜索摘要】[52]；Scratch 的第一条设计原则是“容易摆弄” [40]。
- **现在**：没有选中时检查器显示场景设置。README 的截图里，第一眼是混音器和“迟滞、法线偏移、探针重定位”。
- **改成**：模板指定一个实体，打开时选中它。`3d` 模板选中那个转动的方块，检查器里直接是 `Spin` 的“速度”。第一次改动只剩三步：改数字、按 `F5`、看它变快。

### 7. 编译错误能点到那一行（M）

- **依据**：【推论】。初学者最先遇到的就是编译错误；Defold 有专门的“构建错误”页签 [7]。日常循环的那份调研应有更强的依据。
- **现在**：控制台写出文件和行，但右键菜单只有复制和清空；`host.open_code` 不接受行号。
- **改成**：点错误，就在代码编辑器里打开那一行。和第 5 条共用一套改动。

### 8. 一段编辑器里的短引导（L）

- **依据**：[43][44][45] 支持；[46][47][57] 划出边界：自己选、不锁定。GDevelop 的做法最值得参考：短、真动作、用数据文件描述、多语言，并且有自动测试保证每一步还能完成 [19]。
- **现在**：没有。但编辑器的状态和命令都能从协议读到，判断“这一步做完了”有现成的基础。
- **改成**：只做一段，对应教程的第 1、2 步：选中星星、改速度、播放、停止、保存。从开始界面自己点开，从不自动弹出；不锁住其他操作；随时能关、能再打开。做完后交给第 4 条的教程。
- **顺序**：放在 1 到 6 之后。路不平的时候，引导只是在解释障碍。

### 9. 发到 itch.io 的一页指南，并说出网页版的优势（S）

- **依据**：69.3% 的受访者对 itch.io 的兴趣是 4 或 5 分，对网页是 40.6% [1]。itch.io 要一个含 `index.html` 的 ZIP [53]。Godot 4 的 C# 做不了网页 [51]，Icicle 可以。
- **现在**：发布指南写“放到任何能传文件的服务器上”，没有具体例子。
- **改成**：一页带截图的步骤，配合第 3 条的 ZIP。说明默认的单线程版不需要特殊的服务器设置。README 第一段写明“C# 写的游戏可以直接在浏览器里玩”。

### 10. 命令行 `new` 说人话，教程从开始界面起步（S）

- **依据**：【推论】。命令行用户的下一步不该靠猜。
- **现在**：`icicle new` 打印一行 JSON，提示“run, serve, or desktop”，没提 `editor`。教程第一步是三条命令，还要从另一个项目里复制图片。
- **改成**：在终端里打印两三行：建在哪里、`icicle editor <目录>`、`icicle desktop <目录>`；JSON 留给 `--json` 或管道。教程第一步改为双击打开、选 2D、创建。篮子的图片和声音直接放进教程用的项目。

### 11. 开始界面给模板和示例配图（M）

- **依据**：【推论】。Unity 可以先看模板的详情再建 [4]；GameMaker 的最近项目可以切成图块 [12]。没有找到证明图片有效的数据。
- **现在**：图标加一句话。示例的画面是 Icicle 最有说服力的东西，却要建好项目才看得到。
- **改成**：选中一项时，旁边显示一张图和它用到的功能。列表保持现在的样子。图片由现有的无窗口截图生成。

### 12. 开始界面显示版本，可以手动检查更新（S）

- **依据**：Godot 有人要求并已实现【得票 15】[54]，而且默认不联网、先问用户 [13]。引擎还在开发，每个版本都可能改变文件格式，作者需要知道自己用的是哪一版。
- **改成**：角落里显示版本号，点了才联网查。

## 明确不该学的

| 做法 | 谁在做 | 为什么不学 |
| --- | --- | --- |
| 打开编辑器或新建项目要登录、要许可 | Unity [4] | Icicle 没有账号，现在零门槛，这是优势 |
| 第一次打开自动弹出导览，锁住其他操作 | Unity 的教程框架可以遮住并锁定整个编辑器【官方】[56] | 打断人的导览没有效果 [46]；按需出现的提示比一直锁着的让人多完成 47% 的后续任务【实验，只见搜索摘要】[57] |
| 开始前先填问卷 | GDevelop [9] | 没有公开的好处；Icicle 没有按答案推荐的内容 |
| 新闻、广告、商店占据第一屏 | Godot 有此提案 [55] | 提案自己也要求默认关闭。第一屏留给项目和教程 |
| 自己办托管平台 | GDevelop、Unity Play、Scratch | 要长期运营、审核、付费。给好 ZIP 和 itch.io 的步骤就够 |
| 几十门课程的学习中心 | Roblox 首发 26 门 [22] | 一篇真正走得通的教程更值得维护；Godot 因为维护不动而放弃了大量教程 [20] |
| 用“高级选项”开关把难懂的导出窗口盖住 | Godot [36] | 先减少选项。Icicle 的发布窗口现在够简单，不要加回去 |
| 编辑器里的 AI 助手作为新手入口 | Unreal 5.7 [18] | 没有公开的效果数据；Icicle 已有 MCP，愿意用的人可以接自己的 |

## 没能核实的

- **没有一家公布过新手引导的完成率或留存**。Unity、Unreal、GDevelop 都没有找到。所以“证明有效”只来自学术实验，不来自引擎自己的数据。
- 标了“只见搜索摘要”的几条：论文原文或网站拒绝访问（华盛顿大学、construct.net），我没有读到全文。
- Unreal 的着色器等待没有找到 Epic 的正式回应，也不知道新版本改善了多少；帖子是 2022 年的。
- Icicle 没装 .NET SDK 时发布的实际表现、Windows 的拦截提示、第一次打开的等待时间，都没有运行，要由走查确认。
- 中文社区的新手经验没有查。得票多的仓库都是英文的，这是明显的偏差。

顺手发现：开始界面说“功能展厅”有九个展厅，README 和示例文档说十一个（两种语言都是）。

## 来源

- [1] Godot 2026 社区调查与原始数据 https://godotengine.org/article/godot-community-poll-2026/ ； [2] https://github.com/godotengine/godot/issues/108505 ； [3] https://github.com/godotengine/godot/issues/110612
- [4] Unity Hub 新建项目 https://docs.unity.com/en-us/hub/project-create ； [5] https://dev.epicgames.com/documentation/en-us/unreal-engine/creating-a-new-project-in-unreal-engine ； [6] https://forums.unrealengine.com/t/501146 ，同类：/t/501995、/t/514488
- [7] Defold 编辑器 https://defold.com/manuals/editor ； [8] https://github.com/defold/defold/issues/3930 ，同类 #8031、#9395，改动见 PR #11057 ； [9] https://github.com/4ian/GDevelop 的 `newIDE/app/src/MainFrame/EditorContainers/HomePage/GetStartedSection/`
- [10] https://bevy.org/learn/quick-start/getting-started/setup/ ； [11] https://github.com/bevyengine/bevy/issues/24967 ； [12] https://manual.gamemaker.io/monthly/en/Introduction/The_Start_Page.htm
- [13] https://docs.godotengine.org/en/stable/getting_started/introduction/first_look_at_the_editor.html ； [14] https://github.com/godotengine/godot-proposals/issues/3029 ； [15] https://learn.unity.com/tutorial/get-started-with-unity-in-editor-tutorial
- [16] Unreal 5.6 https://forums.unrealengine.com/t/unreal-engine-5-6-released/2538952 （变体的名称见搜索摘要） ； [17] https://github.com/defold/defold/issues/11792 ； [18] Unreal 5.7 https://forums.unrealengine.com/t/unreal-engine-5-7-released/2673913
- [19] https://github.com/GDevelopApp/GDevelop-tutorials ，时长见 GDevelop 源码 `GuidedLessons.js`，测试见 `InAppTutorialOrchestrator.js` ； [20] https://godotengine.org/article/godot-docs-improvements-report/ ； [21] GDTour，读的是复刻的说明 https://github.com/celyk/GDTour ；锁定操作一条见搜索摘要
- [22] https://devforum.roblox.com/t/try-the-new-roblox-studio-onboarding-experience/1100323 ； [23] https://docs.godotengine.org/en/stable/tutorials/scripting/c_sharp/c_sharp_basics.html ； [24] https://wiki.gdevelop.io/gdevelop5/interface/preview/
- [25] https://godotengine.org/releases/4.4/ ； [26] https://github.com/godotengine/godot-proposals/issues/7213 ； [27] https://github.com/godotengine/godot-proposals/issues/7746
- [28] https://docs.unity3d.com/Manual/configurable-enter-play-mode.html ； [29] https://docs.unity3d.com/6/Documentation/Manual/domain-reloading.html ； [30] https://docs.unity3d.com/Packages/com.unity.cinemachine@2.6/manual/CinemachineSavingDuringPlay.html
- [31] https://defold.com/manuals/hot-reload/ ； [32] https://bevy.org/news/bevys-fifth-birthday/ ； [33] https://docs.godotengine.org/en/stable/tutorials/export/exporting_projects.html
- [34] https://godotengine.org/releases/4.7/ ； [35] https://github.com/godotengine/godot-proposals/issues/647 ； [36] https://github.com/godotengine/godot-proposals/issues/15388
- [37] https://learn.unity.com/tutorial/publish-on-unity-play ； [38] https://wiki.gdevelop.io/gdevelop5/publishing/web ； [39] https://www.construct.net/en/blogs/construct-official-blog-1/introducing-remote-preview-877
- [40] Resnick 等，Scratch: Programming for All https://web.media.mit.edu/~mres/papers/Scratch-CACM-final.pdf ； [41] https://www.lexaloffle.com/dl/docs/pico-8_manual.html ； [42] https://github.com/TheBevyFlock/bevy_new_2d/blob/main/docs/workflows.md
- [43] Kelleher、Pausch，CHI 2005 https://doi.org/10.1145/1054972.1055047 ； [44] Li、Grossman、Fitzmaurice，GamiCAD，UIST 2012 https://doi.org/10.1145/2380116.2380131 （数字取自论文原文） ； [45] Andersen 等，CHI 2012 https://doi.org/10.1145/2207676.2207687
- [46] https://www.nngroup.com/articles/mobile-tutorials/ ； [47] https://www.nngroup.com/articles/onboarding-tutorials/ ； [48] https://github.com/godotengine/godot-proposals/issues/4114
- [49] https://github.com/godotengine/godot-proposals/issues/14236 ； [50] https://github.com/godotengine/godot-proposals/discussions/4007 ； [51] https://github.com/godotengine/godot/issues/70796
- [52] Unity 论坛，VFX Graph 节点搜索（2024-09），只见搜索摘要，没有拿到原帖地址 ； [53] https://itch.io/docs/creators/html5 ； [54] https://github.com/godotengine/godot-proposals/issues/1132
- [55] https://github.com/godotengine/godot-proposals/issues/14841 ； [56] https://docs.unity3d.com/Packages/com.unity.learn.iet-framework@3.1/manual/framework-documentation.html ； [57] Stencils 教程的后续研究 https://www.academia.edu/65309637/Improving_learning_transfer_from_stencils_based_tutorials
