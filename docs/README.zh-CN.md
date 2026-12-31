# Icicle Engine 文档

[English](README.md) | **简体中文**

## 做第一个游戏

[接星星](tutorial/star-catch.zh-CN.md)：一共八步，从空项目做到可以发给朋友的程序。

## 做一件事

| 指南 | |
| --- | --- |
| [状态树](guides/state-trees.md) | 决定角色接下来做什么 |
| [根运动](guides/root-motion.md) | 让动画带着角色走 |
| [布娃娃](guides/ragdolls.md) | 让人物瘫倒，再站起来 |
| [过场动画](guides/cutscenes.md) | 把镜头、动作、声音、字幕和事件排在一条时间线上 |
| [烘焙光照](guides/baked-lighting.md) | 提前算好不会动的光照 |
| [声音](guides/sound.md) | 声音从哪里来，房间的回声、墙和耳机 |
| [地形和植物](guides/terrain-and-plants.md) | 堆山，种草种树，起风 |
| [水](guides/water.md) | 海、湖和池塘：东西会浮，角色能游泳 |
| [几个人一起玩](guides/several-players.md) | 联网、房间、中继、操作马上生效，以及怎样找出让玩家不同的地方 |
| [玩法零件](guides/building-blocks.md) | 瓦片地图、逐帧动画、跟随相机、多语言 |
| [命令行](guides/dev-console.md) | 在运行的游戏里改设置 |
| [回看与继续](guides/rewind.md) | 在编辑器里回到过去的一步，从那里重新玩 |
| [录制和检查](guides/record-and-check.md) | 录下试玩、重放玩家的出错、写自动检查 |
| [发布](guides/publish.md) | 桌面和网页、补丁、线程 |
| [Android 和 iOS](guides/mobile.md) | 导出并构建原生工程 |

[示例](examples.md)是可以阅读和修改的完整项目。

## 查资料

由程序从引擎里生成，和你手上的版本一致。内容是英文。

| | |
| --- | --- |
| [组件](reference/components.md) | 每个字段的默认值、范围和单位 |
| [资源和消息](reference/resources-and-messages.md) | 系统可以要什么 |
| [系统](reference/systems.md) | 一步的顺序，谁读什么、写什么 |
| [插件和选项](reference/settings.md) | `project.icicle` 里能启用什么 |
| [类型](reference/api) | C# 类型，按模块分 |
| [命令](reference/cli.md) | `icicle` 和它的选项 |
| [命令行变量](reference/console.md) | 命令行能改什么 |
| [协议方法](reference/methods.md) | 脚本和 agent 能调用什么 |

## 了解引擎

[各部分怎样配合](concepts/ecs.md)、[可选插件](concepts/plugins.md)、[运行约定](concepts/runtime.md)。

参与引擎本身的开发：[约定](conventions.md)、[不为旧版本留代码](no-older-versions.md)、[术语表](../GLOSSARY.md)，以及写明原因的[决策记录](adr)。
