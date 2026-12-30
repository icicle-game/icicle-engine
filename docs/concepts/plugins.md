# 可选插件

引擎的一部分不是每个游戏都用得上：物理、声音、动画、粒子、界面……它们是可选插件。用到时才启用，发布的游戏也只带启用的，所以更小。

## 启用

在编辑器里选**文件 ▸ 项目设置…**，在**插件**页打开开关。结果写在 `project.icicle` 里，也可以直接改这个文件，编辑器会跟着重建：

```toml
[plugins."icicle.audio"]

[plugins."icicle.physics.jolt"]
maxBodies = 20000
```

有这张表就是启用，没有就是关闭，表里的键是选项。全部插件和选项见[手册](../reference/settings.md)。

编辑器、`icicle run` 和发布的游戏用的是同一份清单，不会出现“编辑器里能跑，发布后不行”。改了清单以后，旧的发布版不能再打补丁，要重新发布。

同一个插件的选项只能写在一处：写在 `project.icicle` 里，或者写在代码里。

没有 `project.icicle`、直接运行单个 `Game.cs` 时，只有代码里 `requires` 的插件。

## 忘了启用会怎样

- 场景里有某个插件的组件，但插件没有启用：打开时报错，说明是哪个场景、哪个组件，以及要加哪张表。编辑器会给出一个启用它的按钮。
- 代码用到没有启用的插件：启动时报错，说明是哪个系统。
- 一个插件需要另一个：两个都要启用，缺了会说明缺哪个。在编辑器里启用时会一起打开。

反过来，还有文件或别的插件在用的，就关不掉，编辑器会列出是哪些。

## 自己的可选插件

游戏或类库也可以提供可选插件，在代码里列出来，在 `project.icicle` 里用同样的方法启用：

<!-- given
public static class WeatherPlugin { public static readonly PluginDefinition Instance = new("acme.weather"); }
-->

```csharp
public static IPlugin CreatePlugin() => new PluginDefinition(
    "game",
    optional: [WeatherPlugin.Instance],
    register: []);
```

```toml
[plugins."acme.weather"]
```

## 先后

引擎的插件先启动、先登记，游戏最后。所以游戏的 `start` 里，引擎的资源都已经在了；同一阶段里没有写明先后的系统，引擎的先运行，游戏的后运行，由游戏说了算。
