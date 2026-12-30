# 组件是结构体，System 用参数的类型说明它读写什么

[ADR-0077](0077-idiomatic-dotnet11-modernization.md) 把引擎搬到 C#，但编写方式仍是按名字的：System 用 `paramsMap` 给每样东西起一个字符串名，再在函数体里按名字取；引擎自带的 68 个 Component 没有对应的 C# 类型，字段要写 `row.Read(...)["speed"]`。编译器看不出拼错的名字、写错的类型，也看不出“声明了没用”和“用了没声明”。

**一个 Component、Resource 或 Message 就是一个 `partial struct`。** 标上 `[IcicleComponent("game.Player")]`，字段就是 Schema 的字段，普通的初始值就是默认值，`///` 注释就是说明。源生成器写出 `Definition` 和逐行的编解码。引擎自带的也用同一种写法，没有特殊通道；场景格式、协议和 World Hash 不变，生成的定义与旧定义逐字节相同。没有写初始值的 Entity 字段是 `Entity.None`，因为全零的 Entity 是第一个 Entity，而不是“没有”。

**System 的参数类型就是它的 Access。**

```csharp
SystemDefinition.Define("game.walk", on: CoreSchedules.FixedUpdate,
    run: static (InputStateStore input, Query<Player, CharacterState, Mut<CharacterMove>> players) =>
    {
        foreach (var (player, state, move) in players)
            move.Value = new CharacterMove { Velocity = ... };
    });
```

`T` 是读，`Mut<T>` 是写，`Opt<T>` 可以没有，`With<T>`、`Without<T>`、`Changed<T>` 只过滤。Resource 直接写它自己的类型。每种参数实现静态抽象接口 `ISystemParam<T>`，所以没有反射，NativeAOT 与裁剪零警告。逐行迭代不分配内存，约为按名字读行的六分之一到九分之一的时间。

**接口不能当参数类型。** 桌面上能运行，Mono 的 WebAssembly 却在第一次调用时报 `Method has no body`。`Define` 遇到接口就直接抛错，引擎交给 System 的能力因此都是抽象类（`Hierarchy`、`SystemLogger`、`ScreenPrinter`、`PhysicsQueries`、`HostStorage`）。

**父子关系不能在 Query 里改写。** World 为每个 Entity 保存子项的次序，直接写行会绕过它。`Mut<ChildOf>` 在定义时就报错，改父级用 `Commands` 或 `World`。

**按名字的一层留给不认识类型的代码**：场景编解码、检查协议、编辑器和内核。模板、示例、新建脚本和文档只用有类型的写法，由架构测试看住。

## Considered Options

- **由源生成器改写带特性的方法**（`[System] static void Walk(...)`）：方法之外还要约定注册名和顺序写在哪里，出错时看到的是生成的代码。用参数的类型就够了，生成器只管结构体。
- **`ref` 字段的行类型，直接改内存**：默认值以异或掩码存储，内存里的字不等于字段的值；而且写入必须盖上变更标记。整个读出、整个写回，规则只有一条。
- **每个 Component 另写一个“有类型的访问器”，旧定义不动**：两份声明会走样，作者还要先学会哪一份是准的。
- **保留 `paramsMap` 作为模板里的可选写法**：开发阶段不留双轨。
