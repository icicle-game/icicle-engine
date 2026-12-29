# 游戏自己的命令行：变量从设置的 schema 生成，改动盖在 Scene 上面

在运行的游戏里按 `` ` `` 唤出一行命令，按名字开关特性、调整数值，类似 Unreal 的控制台。它在 `icicle desktop` 与 Editor 打开的游戏里一直可用，发布出去的游戏要用 `publish --dev-console` 才带上。

## 变量和命令是登记项

Console Variable 与 Console Command 都由 Plugin 登记，名字沿用现有的命名空间规则：引擎的是 `render.*`、`gi.*`、`audio.*`、`physics.*`、`app.*`，游戏的是 `mygame.*`。变量的类型和范围就是一个 `FieldSchema`，命令行据此解析、报错和补全。

变量的值在哪里，有三种：

- **由命令行保存**：游戏自己的数值。System 用 `ConsoleValues.Get` 读。`ConsoleValues` 每个 App 都有，所以没带命令行的游戏读到默认值，代码不用分两种写法。
- **代表别处的状态**：给出读和写，例如时间倍率、View Mode、超分。命令行记住改之前的值，`reset` 时放回去。
- **盖在 Scene 的设置上**：`ConsoleOverrides` 给 Post Process、Sky Environment、主方向光、Global Illumination、重力、混音的每个字段各生成一个变量。使用设置的地方最后把设过的字段盖上去。Scene、它的文件和 World Hash 都不变，Scene 随后改了没设过的字段照样生效。光照烘焙读 Scene 本身，不受影响。

## 输入

命令行在 First 里排在 UI 之前取走输入（`icicle.input.consume_first`）。打开时，游戏收不到这个 Window 的按下、移动、滚轮和手柄；松开照常放行，否则打开前按住的键会一直按着。

开关键认的是物理键 `Backquote`，所以换了键盘布局也在 Tab 上面。带 Ctrl、Alt、Meta 或正在组字时不触发。这个键打出的文字不给任何人。

命令行里只打名字和数字，所以打开时 Host 不开输入法（`HostImeState.Latin`）。桌面上关掉输入法后按键仍有文字；浏览器里焦点留在画布上，文字取自按键本身，Tab 等键不再有网页自己的作用。游戏的文本框聚焦、输入法又开着时，`` ` `` 归输入法。

Editor 里，焦点在视口或 Game View 时按 `` ` `` 打开所显示 App 的命令行，并把键盘借给那个 App；命令行关闭或在任何地方按下鼠标，键盘就还给 Editor。

## 画面

由画 Screen Message 的那一层画（ADR-0070），在 Render Graph 之外：不装 UI 的游戏也有，截图默认不含，Graph Snapshot 不变。

## Considered Options

- **每个可调的值手写一个变量**：漏掉的比写出来的多，字段改名时还会不同步。
- **直接改 Scene 里的 Resource**：World Hash 变了，Editor 会把试出来的数值当成作者的改动存盘。
- **用游戏 UI 画**：不装 UI Plugin 的游戏就没有，而且会挡在游戏自己的界面和焦点之间。
- **变量的来源优先级、把改动存盘、作弊标记**：没有用到的地方，先不做。

## Consequences

- Run Script 的录制不含命令行的输入。录制时改了数值，回放会与录制不同。
- `render.*` 管所有 Window；View Mode、超分和渲染比例只管 `main`。
- 命令行关闭后，原先聚焦的游戏文本框要重新聚焦，输入法才恢复。
- 手机上没有唤出它的方法，只能由连上的客户端用 `console.run` 使用。
