# 游戏内命令行(控制台)调研

日期:2026-12-29。只读了公开文档和源码,没有运行任何引擎。标记:**[源码]** 直接读到源码;**[文档]** 直接读到官方页面;**[摘要]** 只从搜索摘要读到,没读到原文;**[社区]** 论坛或非官方页面;**[推断]** 由源码推出,原文没有明说。

来源缩写(行号对应各仓库当前主分支):

- UE-CVar:https://dev.epicgames.com/documentation/en-us/unreal-engine/console-variables-cplusplus-in-unreal-engine
- UE-Flags:https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/Core/EConsoleVariableFlags
- UE-IVar:https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/Core/IConsoleVariable ;UE-UConsole:https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/Engine/UConsole
- Q3-cvar:https://github.com/id-Software/Quake-III-Arena/blob/master/code/qcommon/cvar.c ;Q3-keys:https://github.com/id-Software/Quake-III-Arena/blob/master/code/client/cl_keys.c
- Src-convar:https://github.com/ValveSoftware/source-sdk-2013/blob/master/src/tier1/convar.cpp ;Src-dialog:https://github.com/ValveSoftware/source-sdk-2013/blob/master/src/vgui2/vgui_controls/consoledialog.cpp
- O3-console:https://github.com/o3de/o3de/blob/development/Code/Framework/AzCore/AzCore/Console/Console.cpp ;O3-imgui:https://github.com/o3de/o3de/blob/development/Gems/ImGui/Code/Source/ImGuiManager.cpp

## 1. 变量

**命名**
- Unreal:名字尽量短但能看懂,用大小写分词,避免否定含义;官方举的坏例子有 `EnableMotionBlur`、`MotionBlurDisable`、`HideMotionBlur`。实际名字带分类前缀,如 `r.RefractionQuality`。[文档] UE-CVar
- 大小写:Unreal 的 ini 比较不分大小写 [文档] UE-CVar;O3DE 查找前把名字转成小写 [源码] O3-console#L538。

**类型、默认值、说明**
- Unreal:注册时给出名字、默认值、说明、标志;类型由默认值决定(int、float、string)。要求在引擎初始化时注册,否则补全和 Help 看不到它。[文档] UE-CVar
- Unreal 要求变量反映用户的输入,不反映系统实际状态,代码不应改它。[文档] UE-CVar

**上下限**
- Source:`ConVar` 可带 min/max,超出时夹到边界,打印变量时一并显示 min/max。[源码] Src-convar#L863、#L1377
- Unreal:注册接口的文档没有 min/max 参数,取值范围写在说明文字里。[文档] UE-CVar

**热路径读取**
- Unreal:用 `TAutoConsoleVariable` 的 `GetValueOnGameThread()` / `GetValueOnRenderThread()`;`GetInt()` 等是虚调用,更慢;按名字查找只做一次,结果存进 `static`。[文档] UE-CVar
- Unreal:`ECVF_RenderThreadSafe` 的变量另存一份副本,由渲染线程命令更新,保证顺序。[文档] UE-Flags
- Unreal:多个变量会触发同一项重建时,建议全部改完再处理一次(sink 在主线程渲染前的固定点调用),不建议用逐个回调。[文档] UE-CVar
- O3DE:算术类型的变量用原子量存储,读取就是取值。[源码] https://github.com/o3de/o3de/blob/development/Code/Framework/AzCore/AzCore/Console/IConsole.h#L209

**多处设置时谁赢**
- Unreal 用优先级,低优先级的写入被拒绝并打印日志,例如 `Console variable 'r.MyVar' wasn't set (Priority SetByDeviceProfile < SetByCommandline)`。[文档] UE-CVar
- 当前顺序(低到高):Constructor、Scalability、GameSetting、ProjectSetting、SystemSettingsIni、PluginLowPriority、DeviceProfile、PluginHighPriority、GameOverride、ConsoleVariablesIni、Hotfix、Preview、Commandline、Code、Temp、**Console(最高)**。[文档] UE-Flags(该页 Scalability 一行的说明文字明显错位,顺序以数值为准)
- 副作用:用户在控制台设过之后,画质档位改不动这个变量。[摘要] https://answers.unrealengine.com/questions/427815/view.html
- Quake 3 和 O3DE 的写入函数没有来源优先级,后写的生效。[推断] Q3-cvar#L286、O3-console#L538

**标志**

| 用途 | Unreal | Quake 3 | Source | O3DE |
|---|---|---|---|---|
| 作弊 | `ECVF_Cheat` | `CVAR_CHEAT` | `FCVAR_CHEAT` | `IsCheat` |
| 只读 | `ECVF_ReadOnly` | `CVAR_ROM`、`CVAR_INIT` | 未查 | `ReadOnly` |
| 存盘 | 未查 | `CVAR_ARCHIVE` | `FCVAR_ARCHIVE` | 未查 |
| 重启或重载后生效 | 未查 | `CVAR_LATCH` | 未查 | `NeedsReload` |
| 不出现在补全里 | 未查 | 未查 | `FCVAR_HIDDEN`、`FCVAR_DEVELOPMENTONLY` | `IsInvisible` |

来源:UE-Flags;https://github.com/id-Software/Quake-III-Arena/blob/master/code/game/q_shared.h#L934 ;https://github.com/ValveSoftware/source-sdk-2013/blob/master/src/public/tier1/iconvar.h ;https://github.com/o3de/o3de/blob/development/Code/Framework/AzCore/AzCore/Console/IConsoleTypes.h [源码/文档]

- Quake 3:关闭作弊时,所有 `CVAR_CHEAT` 变量被改回默认值。[源码] Q3-cvar#L444
- O3DE:`IsCheat` 在分发时只打印警告,命令照样执行。[源码] O3-console#L538

**只输入名字**
- Unreal:`r.GBuffer` 打印 `r.GBuffer = "1" LastSetBy: Constructor`;`名字 ?` 打印说明。[文档] UE-CVar
- Quake 3:`"名字" is:"值" default:"默认值"`,有待生效值时再加一行 `latched`。[源码] Q3-cvar#L471
- Source:值;与默认不同时加 `( def. "…" )`;再加 min/max、标志、说明。[源码] Src-convar#L1377

**恢复默认**
- Quake 3:`reset <变量>` 命令。[源码] Q3-cvar#L432
- Source:代码接口 `ConVar::Revert()`。[源码] Src-convar#L1076
- Unreal:`GetDefaultValue()` 返回构造时的值;`Unset(SetBy, Tag)` 撤销某一优先级的值,但只在开启 `UE_ALLOW_CVAR_HISTORY` 时有用。[文档] UE-IVar

## 2. 命令行本身

**打开键和再按一次**
- Unreal(PIE):第一次按 `~` 打开输入行,第二次展开成大窗口,第三次关闭。[文档] https://dev.epicgames.com/documentation/en-us/unreal-engine/playing-and-simulating-in-unreal-engine
- Quake 3:`` ` `` 和 `~` 写死,用户无法解绑;再按关闭;每次切换都清空输入行。[源码] Q3-keys#L1068、https://github.com/id-Software/Quake-III-Arena/blob/master/code/client/cl_console.c
- Source:输入框末尾出现 `~` 或 `` ` `` 时去掉该字符、清空并关闭。[源码] Src-dialog#L640
- O3DE:`~` 键,可用注册表项 `/O3DE/Imgui/ConsoleKey` 改;手柄两键同按。头文件注释写 L3+R3,代码判断的是 L1+R1。[源码] O3-imgui#L44、https://github.com/o3de/o3de/blob/development/Gems/AtomLyIntegration/ImguiAtom/Code/Source/DebugConsole.h
- Unity(没有查它是否有命令行)相近的是 Rendering Debugger 面板:左 Ctrl+Backspace,手柄 L3+R3,手机三指双击;只在 Development Build 里有。[文档] https://docs.unity3d.com/Packages/com.unity.render-pipelines.high-definition@14.0/manual/Render-Pipeline-Debug-Window.html

**打开时的游戏输入**
- Quake 3:按下事件只给控制台;**松开事件仍交给游戏**,注释说明这是为了不让角色继续执行切换前开始的动作。[源码] Q3-keys#L1120
- ioquake3:切换后立刻 `Key_ClearStates()`,把所有按住的键当作松开;窗口模式下放开鼠标。[源码] https://github.com/ioquake/ioq3/blob/main/code/client/cl_keys.c#L1260 、https://github.com/ioquake/ioq3/blob/main/code/sdl/sdl_input.c#L1251
- Unreal:`FlushPlayerInput()` 清掉玩家所有按住的键;记住打开前的焦点控件和鼠标捕获方式,关闭后恢复。[文档] UE-UConsole
- O3DE:游戏中打开时进入 "discrete input" 模式,**吞掉全部**键盘、鼠标、手柄事件,并显示光标,关闭后恢复原光标状态。[源码] O3-imgui#L527、#L676

**补全**

| | 匹配 | 列出什么 | 按键 |
|---|---|---|---|
| Quake 3 | 前缀,不分大小写 | 命令和变量名,打印到输出区 | Tab 补到公共前缀 |
| Source | 前缀,不分大小写,按名字排序 | 名字和**当前值**,最多 10 行,第 10 行是 `...` | Tab/↓ 下一个,Shift+Tab/↑ 上一个 |
| O3DE | 前缀,不分大小写 | 名字和说明,打印到日志 | Tab 补到公共前缀 |
| Unreal | 未能确认 | 边输入边列;可显示说明第一行;命令、变量、只读变量分颜色 | 未能确认 |

来源:https://github.com/id-Software/Quake-III-Arena/blob/master/code/qcommon/common.c#L3193 ;Src-dialog#L452、#L581、#L695;O3-console#L289;https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/EngineSettings/UConsoleSettings ;UE-UConsole

- 读到源码的三家都只做前缀匹配。Source:输入为空时,补全列表显示历史。[源码] Src-dialog#L452

**历史、编辑键、输出**
- Quake 3:↑/↓ 或 Ctrl+P/Ctrl+N 翻历史;PgUp/PgDn、滚轮滚动输出;Ctrl+Home/End 到顶/底;Ctrl+L 清屏。[源码] Q3-keys#L477
- Unreal:历史 `HistoryBuffer` 是 Config 属性(应会跨次启动保留 [推断]),输出行数有上限 `MaxScrollbackSize`,支持选择和复制粘贴。[文档] UE-UConsole、UConsoleSettings
- O3DE:输出最多 1028 条,历史最多 512 条,按日志级别上色。[源码] DebugConsole.h/.cpp(同上)

**一行多条命令**
- Quake 3:用 `;` 分隔,引号内的 `;` 不算。[源码] https://github.com/id-Software/Quake-III-Arena/blob/master/code/qcommon/cmd.c#L168
- Unreal:命令行参数 `-ExecCmds="r.BloomQuality 12,vis 21,Quit"` 用逗号。[文档] UE-CVar。控制台里的分隔符没有查到。

## 3. 正式发行版

- Unreal:`Target.cs` 有 `bUseConsoleInShipping`("Whether to turn on console for shipping builds")、`bUseLoggingInShipping`、`bUseExecCommandsInShipping` 三个独立开关。[文档] https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-engine-build-tool-target-reference
- Unreal:宏 `ALLOW_CONSOLE_IN_SHIPPING` 默认 0,即编译期去掉;有用户说只改这个宏后仍有许多命令在 Shipping 里不可用。[社区] https://forums.unrealengine.com/t/enable-console-in-shipping-build/353468
- Unreal:没有键入框时,`ExecuteConsoleCommand` 节点在 Shipping 里仍能执行命令,所以"去掉输入框"不等于"去掉命令"。[社区] https://forums.unrealengine.com/t/ue5-0-how-to-enable-console-command-in-shipping-build/541210
- Unreal 官方更推荐用 `#if !(UE_BUILD_SHIPPING || UE_BUILD_TEST)` 把调试功能整个编译掉。[文档] UE-CVar
- Source:控制台随正式版发出,默认关闭,由玩家在选项里勾选,或用启动参数 `-console`(Half-Life: Alyx 的官方步骤)。[文档] https://help.steampowered.com/en/faqs/view/4700-D10E-26BE-DDDD
- Source:带 `FCVAR_CHEAT` 的变量只在单人、调试或开了 `sv_cheats` 的多人局可用;`FCVAR_DEVELOPMENTONLY` 在发行版里隐藏。[源码] iconvar.h(同上)
- 风险:玩家可用命令作弊(穿墙、无敌);论坛的建议是自做输入框加命令白名单。[社区] 353468 同上。没有找到官方的风险说明。

## 4. 覆盖还是写入场景设置

- `r.MotionBlur.Max`:默认 `-1`,说明是"覆盖后处理设置",`-1` 表示不覆盖。[摘要] 官方变量参考 https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-engine-console-variables-reference ;同样的说明文字和源码摘录见 [社区] https://indxzero.github.io/ue544cvarwiki/articles/r.motionblur.max
- 覆盖作用在最终的 `FinalPostProcessSettings` 上 [社区] 同上;因此不改 Volume 里保存的值,设回 `-1` 场景值就重新生效 [推断]。
- `r.DepthOfFieldQuality`(默认 2)、`r.BloomQuality`:这是**质量档位**,0 为关,与场景里的强度参数相互独立。[文档] 官方变量参考(同上)
- `ShowFlag.*`:0 强制关,1 强制开,2 不干预(默认)。[摘要] 官方变量参考(同上)。它在游戏和编辑器里都盖过 show flag,并让编辑器对应的界面开关失效。[文档] https://dev.epicgames.com/documentation/en-us/unreal-engine/performance-and-profiling-overview?application_version=4.27

归纳:Unreal 有三种做法——带"不干预"值的覆盖(`-1` 或 `2`)、独立的质量档位、直接的总开关(如 `r.Fog` 0/1)。三种都不写回场景资源。

## 5. 用户报告的问题

- **非美式键盘,键不对**:德语键盘上控制台由 `ö` 打开,于是聊天里打不出 `ö`;法语键盘找不到该键,改用 F12。[社区] https://forums.unrealengine.com/t/bug-console-opens-on-o-instead-of-tilde-on-german-layout/277125
- **日语键盘**:美式 `~` 的位置是"全角/半角"键,打不开控制台,要按 `@`;Unreal 之后加了可改的 Console Keys 设置。[社区] https://forums.unrealengine.com/t/how-to-use-console-command-with-jp-keyboard/276921
- **一打字控制台就消失**:Valve 说多数由非英语键盘布局引起,建议改绑到 F1–F12,避免用会打出字符的键。[文档] https://help.steampowered.com/en/faqs/view/57A7-0501-FCB4-E242
- **输入法**:Source 源码注释 "Alt-Tilde toggles Japanese IME on/off!!!",所以按住 Alt 或 Ctrl 时的 `~` 只去掉字符,不关闭控制台。[源码] Src-dialog#L660
- **输入法开启时关不掉控制台**(Battlefield 1,日语输入法)。[摘要] https://forums.ea.com/discussions/battlefield-franchise-discussion-en/unable-to-close-in-game-console/6698275/replies/6698278
- **反引号进了输入行**:按键事件和文字事件是分开的两条,各家都要单独丢掉文字事件。Quake 3 在字符事件里丢弃 `` ` `` 和 `~`(Q3-keys#L1207);ioquake3 在控制台键之后忽略文字事件(sdl_input.c#L1065);O3DE 在该键按住期间丢弃文字(O3-imgui#L604)。[源码]
- **按键卡住**:Unreal 切到仅界面输入后收不到松开事件,角色一直走,解决办法是 `FlushPressedKeys`。[摘要] https://forums.unrealengine.com/t/set-input-mode-ui-only-makes-inputaxis-value-stuck/113580
- **截图里有控制台文字**:没有找到可靠来源。Unreal 的截图文档没有说界面或控制台是否入镜。[文档] https://dev.epicgames.com/documentation/en-us/unreal-engine/taking-screenshots-in-unreal-engine

## 没能核实的内容

- Unreal 引擎源码(需要关联 Epic 账号)没有读:补全是前缀还是子串、方向键/Tab/回车的具体行为、`ECVF_Cheat` 在 Shipping 里的确切效果、控制台打开时手柄如何处理。
- Valve Developer Wiki、Unreal issue tracker、EA 论坛拒绝自动访问(403)。Source 部分改用 SDK 源码和 Steam 官方帮助;Source 2 没有查。
- O3DE 的界面控制台由 `IMGUI_ENABLED` 宏控制,没有查到它在 release 配置里是否关闭。Godot 和 Bevy 没有查。

## 对我们的建议

1. 变量在启动时集中注册,每个都有:名字、类型、默认值、一行说明;数值另有上下限。名字用 `r.MotionBlur` 这种"分类.名字",不用否定词,查找不分大小写。
2. 热路径不按名字查。每帧开始时把所有变量取成一份不可变快照,渲染只读快照,同时解决线程和"多个变量一起改"的问题。
3. 来源先只分三层:默认 < 工程/启动参数 < 控制台。打印变量时写出是谁设的。Unreal 的 16 层我们用不上。
4. 会盖过场景的变量用"未设置"状态,不用 `-1` 这类数字。在 Volume 混合完成后再套用,绝不写回场景。
5. `reset <名字>` 清掉控制台的值,场景值随即恢复;另给 `reset all`。
6. 只输入名字:打印当前值、默认值、范围、来源、说明。超出范围时报错并说明范围,不悄悄夹住(符合本仓库"出错就明说"的约定;Source 是夹住)。
7. 开关键默认是物理位置上的反引号键,并允许在工程设置里换成别的键(如 F12)。再按一次就关,不做 Unreal 的三段式;Esc 也能关。
8. 按着 Ctrl、Alt 或输入法正在组字时,不把该键当开关。开关键产生的那次文字输入必须丢掉,要为此写测试。
9. 打开的瞬间把游戏里按住的键、鼠标键、手柄键全部当作松开;打开期间游戏收不到键盘、鼠标、手柄;关闭后恢复鼠标锁定状态。
10. 边输入边列出匹配项,每行显示名字、当前值、说明。前缀匹配排前面,子串匹配排后面(子串是我们加的,三家源码都只有前缀)。↑/↓ 选择,Tab 接受,输入为空时 ↑ 翻历史。一行多条用 `;`。
11. 发行版默认不包含控制台,用一个明确的发布选项打开;打开后仍只放行标为"玩家可用"的变量。日志开关与它分开。
12. 引擎自带的截图默认不含控制台,需要时用参数包含进来。
