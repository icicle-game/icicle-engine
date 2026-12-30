# Typed Systems: how other ECS frameworks declare reads and writes, and what fits us

Date 2026-12-29. Engine read at `c431b063`; code paths are relative to `IcicleEngine/`. While I worked, someone else was adding a typed form to the `gate` worktree (uncommitted). Section 2 says what I saw there; it may have moved since.

How claims are marked:

| Mark | Meaning |
|---|---|
| **[read]** | I read it in the project's own source or first-party documentation, at the pinned commit in the link |
| **[ran]** | I ran it and saw the result: .NET 11.0.1, SDK 11.0.101, on the build machine, in throwaway code outside any repository |
| **[count]** | Counted by a script over `Src`, `Examples`, `Templates` at `c431b063`; regex based, so read it as "about" |
| **[issue]** | A person's report in the project's tracker; I read the issue, I did not reproduce it |
| **[secondary]** | Only seen in someone else's write-up |
| **[open]** | Not verified |
| **[opinion]** | My judgement |

## 1. The answer

1. **Pick shape A: the types in the body's signature declare the access** (Bevy, TinyEcs). The author writes a static lambda whose parameters are the Resources and Queries; a bare Component type is read, `Mut<T>` is written, `Opt<T>` is optional. No new generator is needed. **[opinion]**, reasons in section 7.
2. **One hard rule for it: an interface must not be its own parameter type.** On our Web runtime (Mono) it throws `BadImageFormatException: Method has no body`, while desktop JIT and NativeAOT accept it, so desktop tests do not catch it. **[ran]** The uncommitted work does this for `IHierarchy`, `ISystemLogger` and `IScreenPrinter`. **[read]** A small struct around the interface works. **[ran]** Details in section 2.
3. **Keep attributed methods with a generated loop (shape B: Unity, Arch, Friflo) for later.** It is the shortest to write and the fastest on the Web, but one method per row fits at most 87 of our 145 Systems. **[count]** It can be added on top of A, over the same types.
4. **Speed and size do not decide between the shapes.** In my prototype all of them were 7 to 17 times faster per row than today's `ForEach` on desktop and 3.5 to 8 times on the Web. **[ran]**
5. **Typed access also closes a hole.** Today reading an undeclared Component is not caught at all, nor is an undeclared write inside a Chunk loop. **[read]**

## 2. The uncommitted typed work in the `gate` worktree

Read on 2026-12-29 between 23:28 and 23:32, in `Src/Icicle.Core/Ecs/Typed{Params,Query,Systems,World}.cs` (936 lines). It is shape A: `SystemDefinition.Define<T1, …>(id, Action<T1, …> run, …) where T1 : ISystemParam<T1>`. **[read]**

It is better than my own prototype of A in two ways: a Resource is a parameter by its bare type (`TimeData time`, not `Res<TimeData>`), and filters are terms of the same list (`Query<Player, Without<Dead>>`).

### The Mono problem

`public interface IHierarchy : ISystemParam<IHierarchy>` puts the static bodies in the interface itself, and `Define<IHierarchy>` then calls `T1.Declare()` with `T1` being an interface. I ran that pattern alone, without engine code. **[ran]**

| Pattern | JIT | NativeAOT | Mono wasm: AOT, AOT without IL strip, interpreter, untrimmed |
|---|---|---|---|
| Component term with default static bodies (`IComponent<T> : IQueryTerm<T>`) | ok | ok | ok |
| Class or struct Resource as a bare parameter, also two classes in one `Define` | ok | ok | ok (AOT and untrimmed interpreter for the two-class case) |
| **Interface as its own parameter type** | ok | ok | **fails in all four** |
| **`Res<IFoo>` where the interface holds its definition** | ok | ok | **fails in all four** |
| Struct around the interface | ok | ok | ok |
| Abstract class instead of the interface | ok | ok | ok |
| `Res<IFoo, FooDef>` with the definition in a separate struct | ok | ok | ok |

The smallest case that fails, cut from the program I ran (publish with `UseMonoRuntime` for `browser-wasm`):

```csharp
public interface IParam<TSelf> where TSelf : IParam<TSelf> { static abstract string Declare(); }
public interface IHier : IParam<IHier> { static string IParam<IHier>.Declare() => "hierarchy"; }
static string Declare<T>() where T : IParam<T> => T.Declare();
Declare<IHier>();   // JIT and NativeAOT: "hierarchy". Mono: BadImageFormatException: Method has no body
```

- It is a known kind of failure: [dotnet/runtime #82217](https://github.com/dotnet/runtime/issues/82217) describes this exact case on Android and was closed in 2024 as a duplicate of [dotnet/runtime #79331](https://github.com/dotnet/runtime/issues/79331), which is about reflection and is still open. **[issue]** I reproduced it on 11.0.1, so it is not fixed there. **[ran]**
- No engine or game System used one of the three interfaces as a typed parameter when I looked, so the Web build was not broken by it yet. One new unit test does: `Tests/Icicle.Core.Tests/TypedSystemTests.cs`, line 233, takes `IHierarchy` and `ISystemLogger`. Unit tests run on the desktop runtime, where the pattern works, so a green test says nothing about the Web here. **[read]**
- Smallest fix: `readonly struct` parameters that hold the interface. The same applies to interface-typed Resources, 7 of them: `IHostStorage`, `IFramePacing`, `IRedrawRequest`, `IScreenMessages`, `IPhysicsBackend`, `IPhysicsWorld`, `IPhysicsQueries`. Two more Resources, a `uint` and an `IReadOnlyList<SortingLayer>`, need a type of their own in any case. **[count]**
- I did not check whether our Android and iOS exports run on Mono. **[open]**

### Two smaller things

- `Define` goes up to 10 parameters. Five Systems have more today: 11, 13, 14, 17 and 29. **[count]** They need grouping or more overloads.
- The parameters are declared under the names "0" to "9". The hash of `ScheduleReport` includes the name of a parallel parameter, so that hash changes; the World Hash does not. **[read]**

## 3. What an author writes, framework by framework

### Bevy (Rust), 0.20.0-dev

```rust
fn change_detection(changed: Query<Ref<MyComponent>, Changed<MyComponent>>, my_resource: Res<MyResource>)
fn move_system(mut sprites: Query<(&mut Transform, &Velocity)>) { sprites.par_iter_mut().for_each(…) }
```

| Need | Form | Source |
|---|---|---|
| read, write | `&T`, `&mut T` | [Bevy: parallel_query.rs:28](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/examples/ecs/parallel_query.rs#L28) **[read]** |
| tag filter | `Query<Entity, With<Enemy>>` | [Bevy: fallible_params.rs:89](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/examples/ecs/fallible_params.rs#L89) **[read]** |
| optional | `Option<&T>` | [Bevy: custom_query_param.rs:54](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/examples/ecs/custom_query_param.rs#L54) **[read]** |
| changed rows | `Changed<T>`, tested per entity | [Bevy: change_detection.rs:77](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/examples/ecs/change_detection.rs#L77) **[read]** |
| resource | `Res<T>`, `ResMut<T>` | [Bevy: change_detection.rs:63](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/examples/ecs/change_detection.rs#L63) **[read]** |
| messages | `MessageReader<T>`, `MessageWriter<T>`; both at once is `MessageMutator<T>` | [Bevy: message.rs:43](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/examples/ecs/message.rs#L43) **[read]** |
| structural commands | `mut commands: Commands` | [Bevy: removal_detection.rs:29](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/examples/ecs/removal_detection.rs#L29) **[read]** |
| parallel slices | `par_iter_mut()` in the body | [Bevy: parallel_query.rs:38](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/examples/ecs/parallel_query.rs#L38) **[read]** |

Up to 16 parameters. [Bevy: system_param.rs:2423](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/crates/bevy_ecs/src/system/system_param.rs#L2423) **[read]**

### Unity Entities 1.5.0 (C#, source generators)

Read in a mirror of the official package.

```csharp
foreach (var (transform, speed) in SystemAPI.Query<RefRW<LocalTransform>, RefRO<RotationSpeed>>())   // on the main thread
partial struct ASampleJob : IJobEntity { void Execute(ref SampleComponent c) { … } }                 // new ASampleJob().ScheduleParallel();
```

| Need | Form | Source |
|---|---|---|
| read, write | `RefRO<T>` or bare `T`, `RefRW<T>`; in a job `in`, `ref` | [Unity: SystemAPIExamples.cs:17](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/DocCodeSamples.Tests/SystemAPIExamples.cs#L17), [Unity: SystemAPIExamples.cs:32](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/DocCodeSamples.Tests/SystemAPIExamples.cs#L32) **[read]** |
| tag, changed | `.WithAll<T>()`; `[WithChangeFilter(typeof(T))]`, per Chunk and by declared access, like ours | [Unity: systems-entityquery-filters.md:29](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/Documentation~/systems-entityquery-filters.md#L29) **[read]** |
| optional | not in the list of `Execute` parameters | [Unity: iterating-data-ijobentity.md:40](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/Documentation~/iterating-data-ijobentity.md#L40) **[read]** |
| resource, messages | a singleton Component; I found no message feature | **[read]** |
| structural commands in slices | `EntityCommandBuffer.ParallelWriter` with the chunk index as sort key | [Unity: DynamicBufferExamples.cs:27](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/DocCodeSamples.Tests/DynamicBufferExamples.cs#L27) **[read]** |

### Arch with Arch.System.SourceGenerator 2.2.0 (C#, source generator)

```csharp
public partial class MovementSystem : BaseSystem<World, float>
{
    [Query] public void Move([Data] in float time, ref Position pos, in Velocity vel) { … }
}
```

- `ref` is written, `in` and by-value are read; the generator turns this into the access used for parallel groups. [Arch: README.md:302](https://github.com/genaray/Arch.Extended/blob/1214cae39c1df334912f8ea4dc7b9f84150565d7/README.md#L302) **[read]**
- Commands are a `CommandBuffer` parameter. [Arch: README.md:258](https://github.com/genaray/Arch.Extended/blob/1214cae39c1df334912f8ea4dc7b9f84150565d7/README.md#L258) Parallel rows are `[Query(Parallel = true)]` on a static method. [Arch: README.md:244](https://github.com/genaray/Arch.Extended/blob/1214cae39c1df334912f8ea4dc7b9f84150565d7/README.md#L244) **[read]**
- A System that does not declare its access runs alone. [Arch: README.md:313](https://github.com/genaray/Arch.Extended/blob/1214cae39c1df334912f8ea4dc7b9f84150565d7/README.md#L313) **[read]**
- I found no optional parameter, no changed filter and no messages. **[read]**

### Friflo (C#)

```csharp
class MoveSystem : QuerySystem<Position, Velocity>
{
    protected override void OnUpdate() => Query.ForEachEntity((ref Position position, ref Velocity velocity, Entity entity) => { position.value += velocity.value; });
}
```

- [Friflo: README.md:291](https://github.com/friflo/Friflo.Engine.ECS/blob/3929d8ea29c1f80baa48fc21866969a198f321c9/README.md#L291) Everything is `ref`; it does not tell reads from writes. At most 5 type arguments. **[read]**
- Since 3.6.0 there is also a generator with `[Query]` methods, because "calling the `ForEach` delegate is expensive". [Query optimization](https://friflo.gitbook.io/friflo.engine.ecs/documentation/query-optimization.md) **[read]**
- Parallel is `QueryJob.RunParallel` with `CommandBuffer.Synced`. Same page. **[read]**

### Flecs.NET (C#, 2025-04)

```csharp
world.System<Position, Velocity>().Each((Entity e, ref Position p, ref Velocity v) => { … });
```

- [Flecs.NET: Basics.cs:16](https://github.com/BeanCheeseBurrito/Flecs.NET/blob/9e9c05b190176385e068f5c5c3a7342d40e5950c/src/Flecs.NET.Examples/Systems/Basics.cs#L16) Type arguments default to read and write; read-only is a call: `.With<Position>().In()`. [Flecs.NET: ChangeTracking.cs:30](https://github.com/BeanCheeseBurrito/Flecs.NET/blob/9e9c05b190176385e068f5c5c3a7342d40e5950c/src/Flecs.NET.Examples/Queries/ChangeTracking.cs#L30) **[read]**
- Optional is `.Optional()`. [Flecs.NET: Hierarchy.cs:54](https://github.com/BeanCheeseBurrito/Flecs.NET/blob/9e9c05b190176385e068f5c5c3a7342d40e5950c/src/Flecs.NET.Examples/Queries/Hierarchy.cs#L54) Resources are singletons. [Flecs.NET: Singleton.cs:27](https://github.com/BeanCheeseBurrito/Flecs.NET/blob/9e9c05b190176385e068f5c5c3a7342d40e5950c/src/Flecs.NET.Examples/Queries/Singleton.cs#L27) **[read]**
- Structural changes inside a System are deferred; `.Write<Velocity>()` tells the scheduler where to put the sync point. [Flecs.NET: SyncPoint.cs:28](https://github.com/BeanCheeseBurrito/Flecs.NET/blob/9e9c05b190176385e068f5c5c3a7342d40e5950c/src/Flecs.NET.Examples/Systems/SyncPoint.cs#L28) **[read]**
- Parallel is `.MultiThreaded()`. [Flecs.NET: SystemBuilder.cs:165](https://github.com/BeanCheeseBurrito/Flecs.NET/blob/9e9c05b190176385e068f5c5c3a7342d40e5950c/src/Flecs.NET/Core/SystemBuilder.cs#L165) **[read]**

### TinyEcs (C#, no generator): the closest to what we want

```csharp
app.AddSystem((Query<Data<Position, Velocity>> query, Res<Time> time) => { foreach (var (pos, vel) in query) … }).InStage(Stage.Update).Build();
```

- [TinyEcs: README.md:173](https://github.com/andreakarasho/TinyEcs/blob/66493f38e000516cbb11a22e9db9efe550cbdd26/README.md#L173) Filters are `With`, `Without`, `Changed`, `Optional`, `Or` in a second type argument. [TinyEcs: README.md:364](https://github.com/andreakarasho/TinyEcs/blob/66493f38e000516cbb11a22e9db9efe550cbdd26/README.md#L364) `ResMut<T>`, `Commands`, `EventReader<T>` and `EventWriter<T>` are parameters. [TinyEcs: README.md:424](https://github.com/andreakarasho/TinyEcs/blob/66493f38e000516cbb11a22e9db9efe550cbdd26/README.md#L424) **[read]**
- **Its default is write; reads have to be marked** with `View<…>` or `Read<T>`. [TinyEcs: README.md:292](https://github.com/andreakarasho/TinyEcs/blob/66493f38e000516cbb11a22e9db9efe550cbdd26/README.md#L292) **[read]** Ours should stay the other way round: forgetting the mark then costs a compile error, not parallelism. **[opinion]**
- 0 to 16 parameters. [TinyEcs: README.md:236](https://github.com/andreakarasho/TinyEcs/blob/66493f38e000516cbb11a22e9db9efe550cbdd26/README.md#L236) **[read]**

### Unreal Mass (C++)

- Access is declared in `ConfigureQueries`, or by the types of a query definition: `FMutableFragmentAccess<T>`, `FConstFragmentAccess<T>`, optional variants, `FMassTagRequired<T>`. API pages of [FQueryDefinition](https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/MassEntity/FQueryDefinition) and [UMassProcessor](https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/MassEntity/UMassProcessor), Unreal 5.9 **[read]**
- The page with Epic's own example of the simplified form came back empty, so the only code I saw is from a [blog](https://nukethebees.com/unreal-mass-entity-simplified-query-api/). **[secondary]**

### fennecs (C#)

`stream.For(uniform: …, action: static (dt, ref velocity) => …)`, and `Job` for parallel. [fennecs: README.md:56](https://github.com/outfox/fennecs/blob/95407bf763049e33c158afe4a4012e1cd6d6adb4/README.md#L56) No access modes and no scheduler, so it has nothing for our question except its warning about closures (section 6). **[read]**

## 4. Order, schedule, edit time, conditions

| | Order | Schedule | Runs in the editor | Condition |
|---|---|---|---|---|
| Bevy | `.before(sys)`, `.after(sys)`, `.chain()`, sets are types | `add_systems(Update, …)` | not looked for **[open]** | `.run_if(…)` [Bevy: run_conditions.rs:20](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/examples/ecs/run_conditions.rs#L20) **[read]** |
| Unity | `[UpdateBefore(typeof(X))]`, `[UpdateAfter]` [Unity: systems-update-order.md:29](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/Documentation~/systems-update-order.md#L29) | `[UpdateInGroup(typeof(G))]` | `[WorldSystemFilter(…Editor)]` [Unity: WorldSystemFiltering.cs:72](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/Unity.Entities/WorldSystemFiltering.cs#L72) | `RequireForUpdate<T>()` **[read]** |
| Arch | `[UpdateAfter(typeof(X))]` or `group.Order<A>().After<B>()` [Arch: README.md:277](https://github.com/genaray/Arch.Extended/blob/1214cae39c1df334912f8ea4dc7b9f84150565d7/README.md#L277), read by reflection | group and `SystemPhase` | none found | own code **[read]** |
| Friflo | order in the `SystemRoot` | `SystemGroup` | none found | `Enabled` **[read]** |
| Flecs.NET | declaration order inside a phase | `.Kind(Ecs.OnUpdate)` [Flecs.NET: Pipeline.cs:15](https://github.com/BeanCheeseBurrito/Flecs.NET/blob/9e9c05b190176385e068f5c5c3a7342d40e5950c/src/Flecs.NET.Examples/Systems/Pipeline.cs#L15) | none found | `Interval`, `Rate` **[read]** |
| TinyEcs | strings: `.Label("input")`, `.After("input")` [TinyEcs: README.md:210](https://github.com/andreakarasho/TinyEcs/blob/66493f38e000516cbb11a22e9db9efe550cbdd26/README.md#L210) | `.InStage(…)` | none found | `.RunIf((Res<Counter> c) => …)` [TinyEcs: README.md:484](https://github.com/andreakarasho/TinyEcs/blob/66493f38e000516cbb11a22e9db9efe550cbdd26/README.md#L484) **[read]** |
| Mass | `ExecuteBefore`, `ExecuteAfter` with `FName` | processing phase | execution flags | not looked for **[open]** |
| Icicle | strings, checked when the App is built | `on:` | `edit:` | none **[read]** |

- Ours is on a par. Strings for order are common even in typed frameworks (TinyEcs, Mass). An unknown name already fails when the App is built. **[read]** I would leave `on`, `in`, `before`, `after` and `edit` as they are in this step. **[opinion]**
- Conditions do not exist in our engine. That is a separate feature to decide on, not part of this change.

## 5. Which errors come at compile time, and which only at run time

| | Compile time | Only at run time |
|---|---|---|
| Bevy | a parameter that is not a `SystemParam` [Bevy: mod.rs:178](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/crates/bevy_ecs/src/system/mod.rs#L178); writing through `&T` | two Queries of one System in conflict (B0001 [Bevy: system_param.rs:537](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/crates/bevy_ecs/src/system/system_param.rs#L537), B0002 for Resources), missing Resource, order ambiguity **[read]** |
| Unity | generator errors, e.g. a duplicate Component, a generic job; missing `partial` [Unity: common-errors.md:58](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/Documentation~/common-errors.md#L58) | conflicts between jobs, which I did not look up **[open]** |
| Arch | 7 errors and 2 warnings (`ARCHSYS001` to `009`), among them structural changes in a query [Arch: README.md:242](https://github.com/genaray/Arch.Extended/blob/1214cae39c1df334912f8ea4dc7b9f84150565d7/README.md#L242) | order cycles; calls through delegates are not seen [Arch: README.md:269](https://github.com/genaray/Arch.Extended/blob/1214cae39c1df334912f8ea4dc7b9f84150565d7/README.md#L269) **[read]** |
| Flecs.NET | types only | everything else, by asserts of the **debug** package [Flecs.NET: README.md:72](https://github.com/BeanCheeseBurrito/Flecs.NET/blob/9e9c05b190176385e068f5c5c3a7342d40e5950c/README.md#L72) **[read]** |
| Friflo, TinyEcs, fennecs | types only | the rest **[read]** |
| Icicle today | a Component where a Resource belongs, and the reverse (CS1503 **[ran]**); nothing about names, fields or access | wrong names; writes through `Set` and `SetField` **[read]** |

What today's API does not catch at all: `Get`, `GetField` and `Read` on an undeclared Component, and `chunk.TryGetColumn(…).Set(…)` on an undeclared one (`Src/Icicle.Core/Ecs/Query.cs`). The Schedule may then run two Systems at once that touch the same column. **[read]** I did not look for a System that does this. **[open]**

What the compiler said about the same mistake in my prototype **[ran]**:

| Mistake | Today | A | B | C |
|---|---|---|---|---|
| Field name wrong | compiles | CS1061 names type and field | same | same |
| Write to a read Component | compiles | CS1654 "Cannot modify members of 'player' because it is a 'foreach iteration variable'" | CS8332 "…because it is a readonly variable" | as A |
| Write one field of a written Component, `move.Value.Flags = 3` | allowed, by string | CS1612; the whole value has to be set | allowed | as A |
| A Component as a parameter by itself | – | CS0315 "no boxing conversion from 'Player' to 'ISystemParam<Player>'" | allowed | – |
| Resource and Component mixed up | CS1503, clear | CS0315, in one case with a misleading CS1593 | – | CS0411 |
| Too many or too few parameters | – | CS1593, misleading | – | CS1593 with the exact types expected |

Still only found at run time in every shape: two Queries of one System that conflict, unknown order names, a missing Resource, more than one parallel Query. **[read]** An analyzer could find some of these, but see section 6: analyzers do not run in our script path.

## 6. Costs

### Generator time and IDE

- Roslyn's own rules: models with value equality, `ForAttributeWithMetadataName` ("at least 99x more efficient") [Roslyn: incremental-generators.cookbook.md:113](https://github.com/dotnet/roslyn/blob/3d56c95bad984d562e02812340f7f0b9c7d11723/docs/features/incremental-generators.cookbook.md#L113); no scan for types that implement an interface, "disastrous" for the IDE [Roslyn: incremental-generators.cookbook.md:147](https://github.com/dotnet/roslyn/blob/3d56c95bad984d562e02812340f7f0b9c7d11723/docs/features/incremental-generators.cookbook.md#L147); generators only add code, never change it [Roslyn: incremental-generators.cookbook.md:46](https://github.com/dotnet/roslyn/blob/3d56c95bad984d562e02812340f7f0b9c7d11723/docs/features/incremental-generators.cookbook.md#L46). **[read]** Our generator already follows the first two. **[read]**
- Unity's changelog is the best record of what goes wrong: [Unity: CHANGELOG.md:358](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/CHANGELOG.md#L358) compile time regression with many system methods; [Unity: CHANGELOG.md:957](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/CHANGELOG.md#L957) faster after using syntax only; [Unity: CHANGELOG.md:1014](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/CHANGELOG.md#L1014) IDE did not re-run the generator, so generated code could not be found or debugged. **[read]**
- **Unity is removing its two most magical forms**, `Entities.ForEach` and `IAspect`, "to consolidate our API and improve iteration time". [Unity: CHANGELOG.md:183](https://github.com/needle-mirror/com.unity.entities/blob/4630ff54ff3c2c4d8edbf92892e376ff55485359/CHANGELOG.md#L183) **[read]** That is an argument against aspects and against rewriting calls in lambdas.
- Arch: IDE tools stopped running the generator and showed false warnings ([#124](https://github.com/genaray/Arch.Extended/issues/124)); nullable warnings out of generated code ([#107](https://github.com/genaray/Arch.Extended/issues/107)). **[issue]**
- Interceptors: stable since the 9.0.2xx SDK, but only for ordinary method calls [Roslyn: interceptors.md:94](https://github.com/dotnet/roslyn/blob/3d56c95bad984d562e02812340f7f0b9c7d11723/docs/features/interceptors.md#L94), some diagnostics only in the command-line build [Roslyn: interceptors.md:213](https://github.com/dotnet/roslyn/blob/3d56c95bad984d562e02812340f7f0b9c7d11723/docs/features/interceptors.md#L213), and opt-in per namespace [Roslyn: interceptors.md:219](https://github.com/dotnet/roslyn/blob/3d56c95bad984d562e02812340f7f0b9c7d11723/docs/features/interceptors.md#L219). **[read]** I would not use them. **[opinion]**

### Our script path (`Src/Icicle.Host.Native/RoslynGameLoader.cs`)

- It runs exactly two generators, listed by hand in `CreateGenerators()`: ours and the JSON one. A new generator class has to be added there. **[read]**
- It runs **no analyzers** and drops compiler warnings. Roslyn recommends putting diagnostics in an analyzer [Roslyn: incremental-generators.cookbook.md:385](https://github.com/dotnet/roslyn/blob/3d56c95bad984d562e02812340f7f0b9c7d11723/docs/features/incremental-generators.cookbook.md#L385); for us that would hide them from authors who use `icicle run`. Rules must come from the generator, or the loader must run analyzers. **[read]**
- At `c431b063` our generator's diagnostics have no file or line (`Location.None`). The uncommitted version already creates real locations. **[read]**
- Generated files are compiled without embedded source, so a debugger cannot step into them. This matters for B only. **[read]**
- Interceptors would need a parse option there as well. **[read]**
- Reload compiles everything again and loads a new assembly, so the limits of Edit and Continue on lambdas do not apply. **[read]**

Reload time, median of 25 edits, two runs **[ran]**:

| Game | `Load` after an edit | of which generators | emit alone |
|---|---|---|---|
| ThirdPerson, 156 lines | 32–35 ms | 2.4–2.5 ms | 33–36 ms |
| Night Watch, 355 lines | 35–36 ms | 1.1–1.7 ms | 23–25 ms |
| Crowd, 795 lines | 132–149 ms | 1.8–2.7 ms | 66–95 ms |

- The two right columns come from my own harness and do not add up exactly to the left one. The first load in a process took 0.97 s, mostly one-time start-up.
- Keeping the generator driver between reloads gained nothing measurable. **[ran]**
- So generator time is no argument against B, as long as it looks at attributes and signatures only. A generator that reads method bodies would cost more; I did not measure one. **[open]**

### Delegates, lambdas, ref structs

- `static` lambdas do not allocate per call. fennecs warns about the other kind: "Allocates memory for closure on each call!" [fennecs: Stream.For.md:118](https://github.com/outfox/fennecs/blob/95407bf763049e33c158afe4a4012e1cd6d6adb4/doc/docs/Basic/Streams/Stream.For.md#L118) **[read]** 124 of our Systems use static lambdas, 21 capture state. **[count]** Those 21 capture once, when the System is defined, not per Step.
- A lambda cannot capture a ref local or a ref struct (CS8175). **[ran]** With `foreach` in the body, as in A and C, there is no inner lambda and the limit disappears. My prototype uses plain readonly structs for rows and terms.
- **A `ref T` into a column is not possible for us.** Columns are `uint` words combined with a default mask, and `Vector3` and `bool` have another layout there. Every form has to copy in and write back; `Mut<T>.Value` and a generated `ref` local both do that. **[read]**

### Speed, allocation and size (my prototype)

Per row: two Components read, one written, with a default, a `Vector3` and a `bool`. B's generated code was written by hand. Times in ns. **[ran]**

| | today, `ForEach` | today, Chunk loop | A | B | C |
|---|---|---|---|---|---|
| JIT, 100k rows, 1 System | 39 | 14.1 | 5.5 | 5.0 | 5.5 |
| JIT, 1k rows, 100 Systems | 36 | 14 | 3.9 | 4.6 | 3.9 |
| NativeAOT, 100k rows | 76 | 26 | 4.4 | 4.8 | 4.5 |
| Mono wasm AOT, 20k rows | 165 | not measured | 46.5 | 20.5 | 46.5 |

100 different Systems, more than an app without them **[ran]**:

| | today | A | B | C |
|---|---|---|---|---|
| Bytes allocated per Step | 16,992 | 192 | 192 | 192 (192 is the idle value) |
| NativeAOT executable | +897 KB | +388 KB | +279 KB | +450 KB |
| Wasm, raw | +447 KB | +859 KB | +443 KB | +935 KB |
| Wasm, Brotli | +43 KB | +91 KB | +26 KB | +94 KB |

- Generic code per struct argument is a documented cost of NativeAOT ([native-aot docs](https://github.com/dotnet/docs/blob/main/docs/core/deploying/native-aot/index.md)). **[read]** Here the typed form is still *smaller* than today on NativeAOT.
- On the Web, A costs about 0.5 KB more per System than today after Brotli.
- These are small loops. A System that does real work per row gains much less.

### Breakpoints

A and C: the body is the author's own code, in the author's own file. B: the body is too, but the caller is a generated file, with the problems listed above. **[opinion]**, from the points above

## 7. Three shapes for us

The listings follow the template's current behaviour. The parameter and Query forms compiled in my prototype, but **these exact listings have not been compiled**: at `c431b063` `CharacterState` and `CharacterMove` have no C# type yet.

Today, for comparison: 23 lines, six names the compiler does not check (`input`, `players`, `velocity`, `flags`, `groundState`, `onGround`), and an array allocated for every row.

### A. Types in the body's signature (Bevy, TinyEcs)

```csharp
private static readonly SystemDefinition WalkSystem = SystemDefinition.Define(
    "game.walk",
    on: CoreSchedules.FixedUpdate,
    before: [PhysicsPlugin.PhysicsSetId],
    run: static (InputStateStore input, Query<PlayerComponent, CharacterState, Mut<CharacterMove>> players) =>
    {
        var (x, z) = input.Axis2d("walk");
        var pressed = input.JustPressed("jump");
        foreach (var (player, state, move) in players)
        {
            var jump = pressed && state.GroundState == CharacterGroundState.OnGround;
            var velocity = Vector3.Transform(new Vector3((float)x, 0f, (float)z) * player.Speed, Quaternion.CreateFromAxisAngle(Vector3.UnitY, player.Yaw));
            move.Value = new CharacterMove
            {
                Velocity = velocity with { Y = jump ? player.Jump : 0f },
                Flags = jump ? CharacterMoveFlags.Jump : CharacterMoveFlags.None,
            };
        }
    });
```

- **For:** name and access in one place. Any number of Queries, captured state and code after the loop all work. No new generator. The script path needs no change.
- **Against:** every Resource and Message needs its own type. Some compiler errors are clumsy (section 5). The Mono rule from section 2.
- **To build:** `ISystemParam`, terms, `Query<…>` for 1 to 4 terms (no Query has more than 4 today **[count]**), overloads by parameter count: about 900 lines, as the uncommitted work shows.

### B. An attributed method per row, and a generated loop (Unity, Arch, Friflo)

```csharp
public static partial class Game
{
    [System("game.walk", On = CoreSchedules.FixedUpdate, Before = [PhysicsPlugin.PhysicsSetId])]
    private static void Walk(InputStateStore input, in PlayerComponent player, in CharacterState state, ref CharacterMove move)
    {
        var (x, z) = input.Axis2d("walk");
        var jump = input.JustPressed("jump") && state.GroundState == CharacterGroundState.OnGround;
        var velocity = Vector3.Transform(new Vector3((float)x, 0f, (float)z) * player.Speed, Quaternion.CreateFromAxisAngle(Vector3.UnitY, player.Yaw));
        move.Velocity = velocity with { Y = jump ? player.Jump : 0f };
        move.Flags = jump ? CharacterMoveFlags.Jump : CharacterMoveFlags.None;
    }
}
// The generator writes: public static readonly SystemDefinition WalkSystem = …, which the plugin lists as it does today.
```

- **For:** shortest; plain `in` and `ref`; single fields can be set; 2.3 times faster than A and C per row on the Web, and the smallest there. **[ran]**
- **Against:** 58 of 145 Systems have more than one Query **[count]**, so a second form is needed anyway. The 21 that capture state need another way to get it. Attribute arguments must be constants (`PhysicsSetId` and `FixedUpdate` are **[read]**). The input is read once per row instead of once per Step.
- **To build:** the same types as A, plus a second generator, its diagnostics with locations, snapshot tests, one line in `CreateGenerators()`, and embedded source for debugging. For scale: our Component generator alone is 915 lines.

### C. Typed values outside, inferred names inside (Bevy's `SystemParamBuilder`)

```csharp
private static readonly SystemDefinition WalkSystem = SystemDefinition.Define(
    "game.walk",
    Res(InputPlugin.InputState),
    Query(Read(Player), Read(PhysicsComponents.CharacterState), Write(PhysicsComponents.CharacterMove)),
    on: CoreSchedules.FixedUpdate,
    before: [PhysicsPlugin.PhysicsSetId],
    run: static (input, players) =>
    {
        var (x, z) = input.Axis2d("walk");
        var pressed = input.JustPressed("jump");
        foreach (var (player, state, move) in players)
        {
            var jump = pressed && state.GroundState == CharacterGroundState.OnGround;
            var velocity = Vector3.Transform(new Vector3((float)x, 0f, (float)z) * player.Speed, Quaternion.CreateFromAxisAngle(Vector3.UnitY, player.Yaw));
            move.Value = new CharacterMove
            {
                Velocity = velocity with { Y = jump ? player.Jump : 0f },
                Flags = jump ? CharacterMoveFlags.Jump : CharacterMoveFlags.None,
            };
        }
    });
```

- Bevy has this as its builder: "If a closure is used, the parameter types must all be inferred from the builders". [Bevy: builder.rs:68](https://github.com/bevyengine/bevy/blob/dcba42879860faf8513a4b53c1cc2b8b04567c04/crates/bevy_ecs/src/system/builder.rs#L68) **[read]**
- **For:** definitions stay values, so interface-typed Resources work as they are, on Mono too **[ran]**; closest to today's code; clearest errors about parameters.
- **Against:** what is declared and what it is called stand in two lists, matched by position. Two Queries with the same terms and different filters have the same type, so swapped names compile. I found no such System, but could not parse the Queries of 7. **[count]**
- **To build:** about as much as A, without the types for Resources and Messages.

### Needed for all three

- **C# types for the built-in Components.** 105 definitions are still untyped, 48 use `[IcicleComponent]`. **[count]** (The ticket says 68; I did not find out how it counts.)
- The generator at `c431b063` knows no enum fields, no arrays and no 3×4 matrix, and the attribute has no `Requires`, unit or label. `CharacterState.groundState` needs an enum that is stored exactly as today, or the scene format changes. The uncommitted generator already has enums and arrays. **[read]**
- A check that every new typed definition has the same schema, default and word layout as the old one. That is what keeps scene format, protocol and World Hash unchanged. **[opinion]**
- A Chunk form for hot loops: 86 `ForEachChunk` calls exist. **[count]** It should only hand out declared columns, or the hole from section 5 stays open.

### My pick: A

1. It is the only shape where access, type and name are one thing to read and write. That is what the question asks for.
2. It covers every kind of System we have. B does not.
3. It has been proven in C# by TinyEcs and on a larger scale by Bevy. C has a precedent only as Bevy's builder.
4. A and C were equal in speed and close in size, so nothing measurable is lost.

I leaned towards C at first, because nine Resources cannot carry a static definition and because its errors are clearer. The first reason shrank to a few wrapper structs once I had tested them on Mono. The rest is a small margin: **if definitions must stay plain values, C is a sound second choice.**

Do not build: aspects, interceptors, or anything that rewrites calls in the author's code.

## 8. What I did not verify

- Epic's page on the simplified Mass query form (empty when fetched).
- Unity from the official registry; I used a mirror of the package.
- The uncommitted typed work itself: I read it and tested its patterns in isolation, but did not build or run it.
- Editor lag with our generator in a real IDE.
- A real generator for B: time, errors and IDE behaviour.
- Safari, Firefox and phones: the Web numbers are from Node.js.
