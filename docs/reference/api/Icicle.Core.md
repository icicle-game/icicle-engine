# Icicle.Core

The types of `Icicle.Core` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [ActionMapConfig](#actionmapconfig): All bindings of a game as data, to save the controls that a player chose and to load them again.
- [App](#app): Top-level engine instance owning the frozen Registry, Schedules, unmanaged World, Executor, structured Log, ScreenMessages, and Step profiling history (last 300 Steps).
- [AssetHandle](#assethandle): Runtime handle for an Asset within one App (0 represents no asset).
- [AssetInfo](#assetinfo): Status snapshot of one tracked Asset handle.
- [AssetState](#assetstate): How far an Asset is.
- [AssetStore](#assetstore): Central asynchronous Asset Store attached to every `App`.
- [Axis2dBinding](#axis2dbinding): Two actions that together are a direction, as for walking.
- [ChildOf](#childof): Makes an Entity a child of `ChildOf.Parent`: it moves with it, and despawns with it.
- [Chunk](#chunk): Fixed-capacity SoA chunk backed by a single 16-byte aligned unmanaged allocation containing entity handles, per-column change ticks, and 16-byte aligned POD component columns.
- [ColumnView](#columnview): The values of one Component for the rows of a `Chunk`, one after the other in memory.
- [Commands](#commands): Spawns, changes and removes Entities from a System; what it asks for happens in order at the next Sync Point, when the running Schedule ends.
- [ConsoleCall](#consolecall): One call of a `ConsoleCommand`.
- [ConsoleCommand](#consolecommand): Something the Dev Console does by name.
- [ConsoleValues](#consolevalues): What the Dev Console has set.
- [ConsoleVariable](#consolevariable): A number, switch or word that the Dev Console reads and changes by name.
- [CoreResources](#coreresources): Core built-in ECS Resource definitions.
- [CoreSchedules](#coreschedules): Built-in Schedule identifiers forming the Step's main sequence.
- [EcsSettings](#ecssettings): Player preference applied when a published game next creates its App.
- [EditPolicy](#editpolicy): Whether a System also runs while the game does not play: in Edit Mode, and in `CoreSchedules.PostUpdate` and `CoreSchedules.Last` while the game is paused.
- [Entity](#entity): Packed entity handle: low 32 bits are the slot index, next 31 bits are the generation (up to `Entity.MaxGeneration`; once exhausted the index retires permanently).
- [ExecutorMode](#executormode): Whether the Systems of a game share several threads.
- [FieldSchema](#fieldschema): WGSL host-shareable field layout descriptor with XOR-masked defaults and immutable JSON Schema 2020-12 hints.
- [FixedString128](#fixedstring128): A text of at most 128 UTF-8 bytes, held in the value itself: how a Component, Resource or Message holds one.
- [FixedString64](#fixedstring64): A text of at most 64 UTF-8 bytes, held in the value itself: how a Component, Resource or Message holds one.
- [FocusInputEvent](#focusinputevent): A window got or lost the keyboard.
- [GameCatalog](#gamecatalog): A game's immutable text resources, independent of the Editor's language.
- [GameClock](#gameclock): Per-App game time controls.
- [GameLocale](#gamelocale): The language that the player reads, and the texts of the game in it.
- [GamepadAxis](#gamepadaxis): The sticks and triggers of a gamepad: a stick goes from -1 to 1 with right and down positive, a trigger from 0 to 1.
- [GamepadAxisBinding](#gamepadaxisbinding): A stick or trigger of a gamepad drives the action.
- [GamepadButton](#gamepadbutton): The buttons of a gamepad, named as on an Xbox controller; a value holds every button that is down at once.
- [GamepadButtonBinding](#gamepadbuttonbinding): A button of a gamepad drives the action.
- [Generated](#generated): Omit this runtime-generated subtree from scene files.
- [GlobalTransform](#globaltransform): Where an Entity is in the world, which the engine works out from its `Transform` and its parents.
- [HostInputEvent](#hostinputevent): Something the player did in a window, with a key, the pointer, a finger or a gamepad.
- [HostInputPlugin](#hostinputplugin): Registers `icicle.InputFrame`, `icicle.input.consume_first`, `icicle.input.consume`, and `icicle.input.drain`.
- [HostStorage](#hoststorage): Host-provided key-value persistence for save data and player settings.
- [IAssetSource](#iassetsource): Source of asset source files or baked bytes mounted under a prefix.
- [IDefinedEntry](#idefinedentry): A Registry entry carrying its own `IRegistryKind` and self-registration hook.
- [IGoesBack](#igoesback): An Object Resource that is no state of the game, but that the next Step goes by, such as the keys held: a `StepImage` has a copy of it.
- [IHost](#ihost): Host capability surface queried by engine code instead of probing globals.
- [IHostInput](#ihostinput): Pull-based Host input and IME bridge drained once per Step.
- [IPlugin](#iplugin): A modular unit registering entries into an App and participating in its lifecycle.
- [IRegistrable](#iregistrable): Anything accepted by a Plugin's declarative register list or `IAppBuilder.Register`.
- [IResource\<TSelf>](#iresourcetself): A Resource as a type: a class with its Definition, or what `IcicleResourceAttribute` makes of a partial struct.
- [IcicleComponentAttribute](#iciclecomponentattribute): Makes a `partial struct` a Component.
- [IcicleFieldAttribute](#iciclefieldattribute): What the Inspector and the schema know of a field beside its type and initial value.
- [IcicleMessageAttribute](#iciclemessageattribute): Makes a `partial struct` a Message, with the same fields a Component may have.
- [IcicleResourceAttribute](#icicleresourceattribute): Makes a `partial struct` a Resource: one value for the whole World, with the same fields a Component may have.
- [InputActionTransition](#inputactiontransition): A change in the pressed state of an action across all of its bindings.
- [InputActionsStore](#inputactionsstore): The actions of the game by name, and the controls that drive each of them.
- [InputBinding](#inputbinding): A control that drives an action.
- [InputFrameStore](#inputframestore): The input events of this Step in their order, and which of them the UI or another System has used.
- [InputPlugin](#inputplugin): Registers `icicle.InputActions`, `icicle.InputState`, and per-Step `icicle.input.step`.
- [InputStateStore](#inputstatestore): Held controls reflect the latest input.
- [InspectionContext](#inspectioncontext): Invocation context supplied to an `InspectionMethodDefinition` handler.
- [InspectionEffect](#inspectioneffect): Side-effect classification of an Inspection Protocol method call.
- [InspectionMethodDefinition](#inspectionmethoddefinition): Registered JSON-RPC 2.0 Inspection Method (`icicle.inspection_method`).
- [JsonSchemaValidator](#jsonschemavalidator): Lightweight, reflection-free, AOT-safe JSON Schema 2020-12 validator covering `type`, `enum`, `const`, `minimum`, `exclusiveMinimum`, `maximum`, `minItems`, `maxItems`, `minLength`, `maxLength`, `required`, `additionalProperties`, `pattern`, `properties`, `items`, `anyOf`, and `oneOf`.
- [KeyBinding](#keybinding): A key drives the action.
- [KeyInputEvent](#keyinputevent): A key went down or up.
- [KeyPhase](#keyphase): Whether a key went down or up.
- [LaunchPolicy](#launchpolicy): How this game was started, as a Resource that the game reads.
- [LocalPlayer](#localplayer): Which player of the game sits at this machine.
- [LogicGraph](#logicgraph): Typed, acyclic game rules.
- [LogicRules](#logicrules): Evaluates a Logic Graph for this Entity in every Step: the Game says whether something is inside, and reads the score and whether the gate is open.
- [MemoryStorage](#memorystorage): Deterministic in-memory `HostStorage` implementation.
- [MessageReader\<T>](#messagereadert): The Messages of type `T` that this System has not read yet.
- [MessageWriter\<T>](#messagewritert): Sends Messages of type `T`.
- [Mulberry32](#mulberry32): Small random number sequences of your own, apart from `CoreResources.Rng`.
- [Mut\<T>](#mutt): A Component that a Query writes.
- [Opt\<T>](#optt): A Component that a row of a Query may lack.
- [PlayerStorage](#playerstorage): What the game keeps for one player: the progress apart from the preferences, and each profile apart from the others.
- [PluginContext](#plugincontext): Runtime context delivered to `IPlugin.StartAsync` and `IPlugin.DisposeAsync`.
- [PluginDefinition](#plugindefinition): Concrete `IPlugin` combining declarative `Register` items and lifecycle delegates.
- [PointerInputEvent](#pointerinputevent): A mouse, pen or finger moved, or one of its buttons went down or up.
- [PointerPhase](#pointerphase): What a mouse, pen or finger did.
- [Query](#query): Stateful Archetype/Chunk Query with chunk-granularity 32-bit wrap-safe `Changed` filtering and deterministic interleaved round-robin slicing.
- [Query\<T1, T2, T3, T4, T5>](#queryt1-t2-t3-t4-t5): The Entities that have the Components of every term.
- [Query\<T1, T2, T3, T4>](#queryt1-t2-t3-t4): The Entities that have the Components of every term.
- [Query\<T1, T2, T3>](#queryt1-t2-t3): The Entities that have the Components of every term.
- [Query\<T1, T2>](#queryt1-t2): The Entities that have the Components of every term.
- [Query\<T1>](#queryt1): The Entities that have the Components of every term.
- [ResMut\<T>](#resmutt): A Resource that a System writes.
- [ResOpt\<T>](#resoptt): A Resource that may not have been inserted, or that no Plugin of the App registers.
- [ResourceDefinition](#resourcedefinition): Definition of a global singleton ECS Resource (POD in aligned unmanaged memory, or App-thread Object).
- [ResourceDefinition\<T>](#resourcedefinitiont): A `ResourceDefinition` that knows the type it holds: a plain value kept in the World's words, or an object.
- [RgbaImage](#rgbaimage): 8-bit straight-alpha RGBA pixels, row by row from the top (`Width * Height * 4` bytes).
- [Rng](#rng): The random numbers of the game, as a parameter of a System.
- [Row\<T1, T2>](#rowt1-t2): One row of a typed Query: its Entity and the value of each term, in the order of the terms.
- [Row\<T1>](#rowt1): One row of a typed Query: its Entity and the value of each term, in the order of the terms.
- [SaveSlot\<T>](#saveslott): What a `SaveStore` holds in one slot.
- [SaveStore\<T>](#savestoret): Saves of the game by the name of a slot, with a version so that a later release still reads them.
- [SceneCodec](#scenecodec): Scene saving, atomic loading, canonical TOML/JSON parsing, world detail, diffing, and SceneInstance spawning.
- [SceneInstance](#sceneinstance): Spawns the referenced `icicle.scene` asset as a derived child subtree.
- [SceneLoadMode](#sceneloadmode): What happens to the Entities that are there when a Scene is loaded.
- [SceneTransition](#scenetransition): Changes from one level to the next, and keeps the old one until the new one is loaded: call `SceneTransition.Request` once, then `SceneTransition.Update` in every Step.
- [SceneTransitionState](#scenetransitionstate): What a `SceneTransition` does: nothing yet, loading the next level, playing one, or failed for `SceneTransition.Error`.
- [ScreenColor](#screencolor): The color of a line on the screen: red, green and blue from 0 to 1.
- [ScreenPrinter](#screenprinter): Writes lines of text over the game, for a System that takes it as a parameter.
- [SimMath](#simmath): Sines, powers, interpolation and rotations that give the same bits on every machine: what writes the World uses these, so that its World Hash is the same everywhere.
- [SkinnedMesh](#skinnedmesh): Draws the Mesh of this Entity bent by the Joints of a Skeleton, which also place it: its own Transform does not move it.
- [StateTreeEvent](#statetreeevent): Something that happened to an Entity, for its tree to act on.
- [StateTreePlugin](#statetreeplugin): Runs the `StateTree` of every Entity that has one.
- [SubScenePhase](#subscenephase): Where a Sub-Scene is in World Streaming; `SubSceneLifecycle.WireName` gives its `icicle.SubSceneState` string.
- [SubSceneState](#subscenestate): How far the `SubScene` of this Entity is loaded.
- [SystemDefinition](#systemdefinition): An executable ECS System with declared parameter access and optional Schedule placement.
- [TileArea](#tilearea): A rectangle of cells of a `TileMap`, such as those near the camera.
- [TileMap](#tilemap): Finite orthogonal map with sparse, immutable layers.
- [TileSet](#tileset): The tiles that a `TileMap` is painted with: for each the part of one texture that it shows, and whether it is solid.
- [TimeData](#timedata): The value of `icicle.Time`: the delta of the running schedule and the elapsed time, in seconds, and how many Play Steps have ended.
- [TouchInputEvent](#touchinputevent): A finger touched the screen, moved on it or left it; phones and browsers send it, the desktop does not.
- [TouchPhase](#touchphase): What a finger on the screen did.
- [Transform](#transform): Where an Entity is, how it is turned and how large it is, relative to its parent.
- [TransformMath](#transformmath): Double-precision affine transform math, SIMD 4-wide root propagation, Shepperd quaternion decomposition, and local subtree recomputation.
- [TransformPlugin](#transformplugin): Registers Transform, GlobalTransform, the `icicle.transform`, `icicle.pose` and `icicle.view` sets, and sliced propagation.
- [UpscaleQuality](#upscalequality): How much smaller than the window the 3D picture is drawn before it is scaled up; most ways of scaling use the shares given here.
- [Volume](#volume): A region of space around the Entity, in which the other Components on it that need one act, such as a `TriggerVolume` or fog.
- [WindowFocus](#windowfocus): Whether the player is at a window, and what changed about that in this Step.
- [With\<T>](#witht): Keeps the rows that have a `T`, without reading it.
- [Without\<T>](#withoutt): Leaves out the rows that have a `T`.
- [World](#world): Live storage of Entities, aligned SoA Chunks, Hierarchy links, Resources, and Messages.
- [WorldStreamingPlugin](#worldstreamingplugin): Registers Sub-Scene streaming components, config/runtime resources, budgeted streaming system, and `scene.streaming_*` RPCs.

## ActionMapConfig

`record ActionMapConfig : IEquatable<ActionMapConfig>`

All bindings of a game as data, to save the controls that a player chose and to load them again.

Used in: LanternTrail.

- `JsonObject ToJson()`
- `static ActionMapConfig Parse(JsonNode? node)`
- `ActionMapConfig(IReadOnlyDictionary<string, IReadOnlyList<InputBinding>>? Actions = null, IReadOnlyDictionary<string, Axis2dBinding>? Axes2d = null)`: All bindings of a game as data, to save the controls that a player chose and to load them again.
- `IReadOnlyDictionary<string, IReadOnlyList<InputBinding>>? Actions`: The controls of each action by its name.
- `IReadOnlyDictionary<string, Axis2dBinding>? Axes2d`: The directions by their names.

## App

`class App : IAsyncDisposable`

Top-level engine instance owning the frozen Registry, Schedules, unmanaged World, Executor, structured Log, ScreenMessages, and Step profiling history (last 300 Steps).

Used in: CliffGate, LanternTrail, TidalStation.

- `GameClock Clock`
- `AppMode Mode`
- `string Instance`
- `IHost Host`
- `int Threads`
- `IRegistry Registry`
- `World World`: The World with every Entity and Resource of the game.
- `AssetStore Assets`
- `InspectionServer Inspection`: The App's Inspection Protocol server, made for the first caller: an App nobody asks pays nothing for it. Throws without `InspectionPlugin`.
- `EngineLog Log`
- `uint Seed`
- `string ExecutorKind`
- `StepProfile Profile`
- `RingFeed<StepProfileEntry> Profiles`
- `bool Stepping`
- `bool IsDisposed`
- `IReadOnlyDictionary<string, double> ScheduleTimings`
- `IReadOnlyDictionary<string, double> SystemTimings`
- `RegistryReport GetRegistryReport()`
- `ScheduleReport GetScheduleReport()`
- `StepImage Capture(StepImage? previous = null)`: An image of all that the next Step goes by, to go back to. What is equal in `previous` is shared with it.
- `void GoBack(StepImage image)`: Makes the App as it was at `image`: the next Step is the one that followed then, with the same Entities.
- `void BetweenSteps(Action action)`: Runs `action` on the calling thread as a turn on the World, which nothing else touches meanwhile; throws once the App is disposed.
- `void OnStep(Action listener)`: Runs `listener` after each Step or Redraw, in its turn.
- `StepHistory? History`: The Steps kept to look at again, null for an App that keeps none.
- `StepHistory KeepHistory(long limit = 268435456)`: Keeps the World after every Step from now on, as many Steps as go into `limit` bytes. Only the Editor asks for it.
- `static AssembledApp Assemble(IReadOnlyList<PluginRef> plugins, IReadOnlyList<string>? without = null, IReadOnlyDictionary<string, JsonObject>? configure = null, AmbiguityPolicy ambiguity = Warn, Func<string, IReadOnlyList<string>>? offPluginsOf = null)`: Resolves Plugins, executes two-phase Build and Finish, and freezes Registry and Schedules.
- `static App Create(AppOptions options)`
- `Task StartAsync(CancellationToken cancellationToken = default(CancellationToken))`
- `void Step(double dt)`
- `bool Redraw()`
- `ValueTask DisposeAsync()`

## AssetHandle

`record struct AssetHandle : IEquatable<AssetHandle>`

Runtime handle for an Asset within one App (0 represents no asset).

Used in: Benchmark, Crowd, FirstPerson, LakeLights, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, ThirdPerson, TidalStation.

- `AssetHandle(uint Value)`: Runtime handle for an Asset within one App (0 represents no asset).
- `uint Value`: The number of the Asset while the game runs, another one in the next run; 0 for none.
- `static AssetHandle None`: No Asset.
- `bool IsNone`: Whether it names no Asset.

## AssetInfo

`record AssetInfo : IEquatable<AssetInfo>`

Status snapshot of one tracked Asset handle. `Path` is where its file is, or was last, with its `#` name; empty when no file is known, and starting with `#` for an anonymous Asset. While `Pending`, the latest request has yet to take effect and `State` is the earlier result.

Used in: Benchmark, CliffGate, FeatureGallery, LanternTrail, TidalStation.

- `AssetInfo(uint Handle, string Ref, string Kind, string Path, AssetState State, int Generation, string? Error, IReadOnlyList<string> Warnings, bool Previewed, bool Pending, AssetImport? Import = null, string? Id = null, JsonNode? Details = null)`: Status snapshot of one tracked Asset handle. `Path` is where its file is, or was last, with its `#` name; empty when no file is known, and starting with `#` for an anonymous Asset. While `Pending`, the latest request has yet to take effect and `State` is the earlier result.
- `uint Handle`: The number of the Asset while the game runs.
- `string Ref`: What it is asked for by: its kind and its Asset Id, or its path without one.
- `string Kind`
- `string Path`
- `AssetState State`: How far it is.
- `int Generation`
- `string? Error`: Why the last load failed; null when it did not.
- `IReadOnlyList<string> Warnings`
- `bool Previewed`
- `bool Pending`
- `AssetImport? Import`
- `string? Id`
- `JsonNode? Details`

## AssetState

`enum AssetState`

How far an Asset is.

Used in: Benchmark, FeatureGallery, TidalStation.

- `Loading`: It is still being read.
- `Ready`: It can be used.
- `Failed`: It could not be loaded: `AssetInfo.Error` says why.
- `Released`: It is no longer in memory.

## AssetStore

`class AssetStore : IDisposable, IResource<AssetStore>`

Central asynchronous Asset Store attached to every `App`. Loads decode asynchronously in the background and commit atomically in request order at the start of the next Step via `icicle.applyAssetLoads`.

Used in: Benchmark, CliffGate, FeatureGallery, LanternTrail, PhysicsPile, Platformer, TidalStation.

- `static string ApplySystemId = "icicle.applyAssetLoads"`: The System of `CoreSchedules.First` that makes loaded Assets ready: a System that runs after it can use them in the same Step.
- `static int ChangesKept = 2000`
- `static ResourceDefinition<AssetStore> Resource`
- `static SystemDefinition ApplyLoadsSystem`
- `AssetStore(IRegistry registry, IHostFiles? hostFiles = null, Action<string>? warn = null, Action? workQueued = null, bool assignIds = false)`
- `IRegistry Registry`
- `AssetIndex Index`
- `RingFeed<AssetChange> Changes`
- `RingFeed<string> FileChanges`
- `IReadOnlyList<string> AuthoredEndings`
- `bool IsToml(string path)`: Whether a file is TOML: an authored Asset, one beside a source file, or a `.toml` file.
- `IReadOnlyList<AssetKindDefinition> Kinds`
- `IReadOnlyList<ImporterDefinition> Importers`
- `IReadOnlyList<IAssetSource> Sources`
- `AssetJobs Jobs`
- `static AssetStore? Of(World world)`
- `Task StartIdsAsync(CancellationToken cancellationToken = default(CancellationToken))`: Loads the last-seen cache (if present) and scans mounted Asset Sources into `AssetStore.Index`.
- `void RefreshIds()`: Re-scans all mounted Asset Sources (respecting longest-prefix masking) into `AssetStore.Index`.
- `AssetKindDefinition? FindKind(string kindId)`
- `AssetKindDefinition? FindKindForFile(string path)`
- `ImporterDefinition? FindImporterForFile(string path)`
- `string? IdHolderOf(string path)`
- `<tuple>? FindSource(string fullPath)`: Where the Asset at this path is read from, and its path there; null when nothing holds such paths.
- `string CanonicalRef(string reference)`: Resolves `<kind>:<id|path>[#sub]` to its canonical form (preferring Asset Id when indexed).
- `string ResolveFilePath(string target)`: Resolves a reference's file target (Asset Id or Asset Path) to a mounted Asset Path.
- `uint Load(string reference)`: Requests an Asset to be loaded (idempotent; revokes pending release if re-requested before next Step).
- `InlineAsset DecodeInline(string kindId, JsonObject json)`: Decodes a synchronous content-addressed inline asset without queueing a load.
- `uint LoadInline(string kindId, JsonObject json)`: Creates or deduplicates a content-addressed inline Asset (`<kind>:#inline/<16hex>`).
- `uint Create(string reference, object data, IEnumerable<uint>? dependencies = null)`: Creates an anonymous or direct in-memory Asset that takes effect at the start of the next Step.
- `uint Replace(string reference, object data, IEnumerable<uint>? dependencies = null)`: Replaces an Asset's in-memory data on the next Step (emitting `reloaded` if already loaded).
- `uint Reload(string reference)`: Reloads a file-backed Asset from its source, clearing any active memory preview.
- `Task<uint> PreviewJsonAsync(string reference, JsonNode? json)`: Gives an authored Asset the data `json` decodes to in place of its file's, until its next `AssetStore.Reload`; the file stays as it is. JSON that does not decode is refused and changes nothing.
- `uint PreviewPatch(string reference, JsonObject patch)`: Like `AssetStore.PreviewJsonAsync` with only what changed since the data that the Asset has, or gets at the next Step.
- `bool Release(string reference)`: Queues a deferred release taking effect at the start of the next Step (retaining handle for reuse).
- `bool HasPendingWork`: True while any asynchronous load/import/decode is in flight or any completed load/release awaits `AssetStore.ApplyPending`.
- `Task SettledAsync(CancellationToken cancellationToken = default(CancellationToken))`: Waits until every in-flight load/import/decode (including transitive dependencies) has completed.
- `int ApplyPending(MessageWriter? eventWriter = null, SystemLogger? log = null)`: Applies all completed loads and queued releases in request order, emitting `icicle.AssetEvent`, and logs those that failed.
- `uint? Lookup(string reference)`
- `T? GetData<T>(uint handle)`: The loaded Asset, or null while it loads, after it failed, and when it is of another type.
- `object? GetData(uint handle)`: The loaded Asset whatever its type, or null while it loads and after it failed.
- `bool TryGetGeneration(AssetHandle handle, out int generation)`: Returns the current generation of `handle` in O(1) without locking or allocating.
- `AssetState? GetState(AssetHandle handle)`: Returns the current `AssetState` of `handle`, or `null` if unknown.
- `string? GetRef(uint handle)`: What the Asset is called in Scenes: its kind and its Asset Id, or its path without one; null for a handle that was never given out.
- `byte[]? GetEncodedBytes(uint handle)`: Thread-safe access to encoded asset payload written for kinds supplying `AssetKindDefinition.Encode`.
- `AssetInfo? GetInfo(uint handle)`: How far the Asset is and what went wrong; null for 0 and for a handle that was never given out.
- `AssetInfo? GetInfo(string reference)`: How far the Asset of this path or Asset Id is and what went wrong; null when nobody asked for it.
- `IReadOnlyList<AssetInfo> GetEntries(string? kindFilter = null)`
- `IReadOnlyList<uint> DependsOn(uint handle)`: The Assets that this one loads itself, such as the meshes of a Scene; empty while that is not known.
- `string ResolveCanonicalForHash(uint handle)`: Resolves a non-zero Asset handle to the canonical string hashed by `WorldHasher` (inline compact JSON for anonymous inlineable assets, otherwise canonical ref string).
- `Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken = default(CancellationToken))`
- `Task<IReadOnlyList<AssetInfo>> WriteFileAsync(string path, byte[] bytes, bool create = false, CancellationToken cancellationToken = default(CancellationToken))`: Writes a source file whole and reloads the requested Assets it feeds, which it returns. The file keeps its Asset Id whatever `bytes` say. With `create` it fails with a Conflict, leaving the file, when the path is taken; the new file gets an Asset Id of its own.
- `Task<IReadOnlyList<string>> ListFilesAsync(CancellationToken cancellationToken = default(CancellationToken))`
- `Task<byte[]?> ReadChunkAsync(string sourcePath, string chunkId, CancellationToken cancellationToken = default(CancellationToken))`
- `Task<FileImport?> ImportFileAsync(string path)`: What the Importer that claims a source file makes of it now; null when none claims it.
- `void Dispose()`

## Axis2dBinding

`record Axis2dBinding : IEquatable<Axis2dBinding>`

Two actions that together are a direction, as for walking.

Used in: FeatureGallery, FirstPerson, LakeLights, NightWatch, ThirdPerson.

- `Axis2dBinding(string X, string Y, bool Normalize = true)`: Two actions that together are a direction, as for walking.
- `string X`: The action for left (-1) and right (1).
- `string Y`: The action for the other direction.
- `bool Normalize`: Keeps the length at 1 at most, so that walking diagonally is not faster.

## ChildOf

`struct ChildOf`

Makes an Entity a child of `ChildOf.Parent`: it moves with it, and despawns with it. Spawn or insert it to attach, remove it to detach.

Used in: Benchmark, Crowd, NightWatch, Orrery.

- `Entity Parent`: The Entity it belongs to.
- `ChildOf(Entity parent)`

## Chunk

`class Chunk : IDisposable`

Fixed-capacity SoA chunk backed by a single 16-byte aligned unmanaged allocation containing entity handles, per-column change ticks, and 16-byte aligned POD component columns.

Used in: Swarm.

- `Archetype Archetype`
- `int Capacity`
- `int TotalBytes`
- `int Length`
- `byte* BasePointer`
- `ReadOnlySpan<Entity> Entities`
- `Span<uint> Ticks`
- `bool TryGetColumn(ComponentDefinition component, out ColumnView view)`: The values of `component` for every row; false when the Entities here lack it, or when it holds an object or nothing.
- `ColumnView GetColumn(int slot)`
- `object?[]? GetObjects(ComponentDefinition component)`
- `void Dispose()`

## ColumnView

`struct ColumnView`

The values of one Component for the rows of a `Chunk`, one after the other in memory.

Used in: Swarm.

- `ComponentDefinition Component`
- `int StrideWords`
- `bool IsValid`: False when the Component has no values, as with a tag, or when the Chunk does not have it.
- `Span<uint> Words`
- `Span<float> Floats`: All values as numbers, `ColumnView.StrideWords` of them per row, also for rows that hold no Entity; writing here changes the World at once.
- `Span<int> Ints`
- `T Get<T>(int row)`
- `void Set<T>(int row, in T value)`
- `T Get<T>(in ColumnField<T> field, int row)`: Reads one field of `row`.
- `void Set<T>(in ColumnField<T> field, int row, T value)`: Writes one field of `row`.
- `Span<T> AsSpan<T>()`
- `ref T GetRef<T>(int row)`

## Commands

`class Commands : ISystemParam<Commands>`

Spawns, changes and removes Entities from a System; what it asks for happens in order at the next Sync Point, when the running Schedule ends.

Used in: Benchmark, Crowd, FeatureGallery, Orrery, PhysicsPile, Swarm.

- `bool IsEmpty`
- `Entity Spawn(params ComponentInit[] inits)`: Records a deferred entity spawn and returns a temporary `Entity` handle.
- `void Insert(Entity entity, ComponentInit init)` and 1 more
- `void Set<T>(Entity entity, ComponentDefinition<T> component, in T value)`: Records a zero-boxing deferred typed component write (inserts if absent on replay).
- `void Set<T>(Entity entity, in T value)`: Writes the `T` of `entity`, which gains one when it has none.
- `void Remove<T>(Entity entity)` and 1 more
- `void Despawn(Entity entity)`: Removes the Entity and everything below it at the next Sync Point; nothing happens when it is gone by then.
- `void Replay(World world)`: Replays all recorded commands against `world` and clears the buffer.
- `void Clear()`

## ConsoleCall

`record ConsoleCall : IEquatable<ConsoleCall>`

One call of a `ConsoleCommand`.

Used in: DawnCloister.

- `ConsoleCall(World World, IReadOnlyList<object> Arguments, Action<string> Print)`: One call of a `ConsoleCommand`.
- `World World`: The World of the game that the command reads and changes.
- `IReadOnlyList<object> Arguments`: One value per parameter, as its field reads it: a float, uint, bool, string or float[].
- `Action<string> Print`: Adds a line to what the Dev Console shows.

## ConsoleCommand

`class ConsoleCommand : IDefinedEntry`

Something the Dev Console does by name. Every parameter must be given.

Used in: DawnCloister.

- `static RegistryKind<ConsoleCommand> Kind`
- `ConsoleCommand(string id, string description, Action<ConsoleCall> run, params <tuple>[] parameters)`
- `string Id`
- `string Description`
- `IReadOnlyList<<tuple>> Parameters`
- `void Apply(IAppBuilder app)`

## ConsoleValues

`class ConsoleValues : IResource<ConsoleValues>`

What the Dev Console has set. In every App, so that a game without a Dev Console reads the defaults.

Used in: DawnCloister.

- `static ResourceDefinition<ConsoleValues> Resource`
- `T Get<T>(ConsoleVariable variable)`: The value of a `variable` without `read`, as its field reads it.
- `int Revision`: Another number after everything the Dev Console sets or undoes.
- `bool TryGet<T>(ConsoleVariable variable, out T value)`: Whether `variable` was set, for one that is laid over something else.

## ConsoleVariable

`class ConsoleVariable : IDefinedEntry`

A number, switch or word that the Dev Console reads and changes by name. Without `read` and `write` it keeps its value in `ConsoleValues`, from where the Systems of a game take it. With both it stands for something kept elsewhere.

Used in: DawnCloister.

- `static RegistryKind<ConsoleVariable> Kind`
- `ConsoleVariable(string id, FieldSchema field, string? description = null, Func<World, object>? read = null, Action<World, object>? write = null, Action<World, object>? check = null)`
- `string Id`
- `FieldSchema Field`
- `string Description`
- `object Default`
- `void Apply(IAppBuilder app)`

## CoreResources

`static class CoreResources`

Core built-in ECS Resource definitions.

Used in: LakeLights, LanternTrail, TidalStation.

- `ResourceDefinition<TimeData> Time`: Frame delta (s), cumulative elapsed time (s), and completed Play Step count.
- `ResourceDefinition<FixedTimeData> FixedTime`: Fixed-update timestep configuration and carry-over accumulator.
- `ResourceDefinition Rng`: Seeded deterministic PRNG state (`state` holds the configured u32 seed; `s` holds 256-bit Xoshiro256\*\* lanes).
- `ResourceDefinition<GameClock> Clock`
- `ResourceDefinition StepNumber`
- `ResourceDefinition<AssetStore> Assets`
- `ResourceDefinition<ScreenState> ScreenMessages`
- `ResourceDefinition<HostStorage> Storage`: Where the game keeps saves and settings between runs; on a Host without storage it is lost when the game ends.
- `ResourceDefinition InputFrame`
- `ResourceDefinition InputActions`
- `ResourceDefinition InputState`
- `ResourceDefinition FramePacing`
- `ResourceDefinition StepSource`
- `ResourceDefinition RedrawRequest`

## CoreSchedules

`static class CoreSchedules`

Built-in Schedule identifiers forming the Step's main sequence.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson, TidalStation.

- `string Startup = "icicle.startup"`: Once, in the first Step of the game, before First: sets things up.
- `string First = "icicle.first"`: At the start of every Step, also while the game is paused: takes in input, loaded Assets and Scenes.
- `string FixedUpdate = "icicle.fixedUpdate"`: Not at all, once or several times in a Step, each for the same short time: physics and characters move here.
- `string Update = "icicle.update"`: Once in every Step while the game is not paused, after FixedUpdate: the rules of the game.
- `string PostUpdate = "icicle.postUpdate"`: After Update: animation, the places of Entities in the world, poses and sounds follow what the game did.
- `string Last = "icicle.last"`: At the end of the game part of a Step, before anything is drawn.
- `string Extract = "icicle.extract"`: Copies what will be drawn out of the World.
- `string Render = "icicle.render"`: Draws the frame.
- `IReadOnlyList<string> Main`

## EcsSettings

`record EcsSettings : IEquatable<EcsSettings>`

Player preference applied when a published game next creates its App.

Used in: TidalStation.

- `ExecutorMode Mode`: Whether the Systems of the game share several threads.
- `int? Workers`: How many worker threads there are, from 1 to 256; null for as many as suit the device.
- `EcsSettings(ExecutorMode mode = Auto, int? workers = null)`
- `static EcsSettings? PlatformFixed`: The settings a published Game on this platform starts with, whatever the player saved: Single on iOS and Auto in the browser. `null` where it starts with the player's saved settings.
- `ValueTask SaveAsync(HostStorage storage, CancellationToken ct = default(CancellationToken))`: Keeps the settings for the next start of the published game; iOS and browsers never use them.
- `static ValueTask<EcsSettings> LoadAsync(HostStorage storage, CancellationToken ct = default(CancellationToken))`: What the player saved with `EcsSettings.SaveAsync`, or the defaults when nothing was; a saved text that makes no sense throws an `InvalidDataException`.
- `static EcsSettings Parse(string text)`

## EditPolicy

`enum EditPolicy`

Whether a System also runs while the game does not play: in Edit Mode, and in `CoreSchedules.PostUpdate` and `CoreSchedules.Last` while the game is paused.

Used in: Benchmark, Crowd, FeatureGallery, LakeLights, LanternTrail, Orrery, PhysicsPile, Swarm.

- `Run`: It runs then too, as something that only shows the World has to.
- `Skip`: It runs only while the game plays.

## Entity

`record struct Entity : IEquatable<Entity>`

Packed entity handle: low 32 bits are the slot index, next 31 bits are the generation (up to `Entity.MaxGeneration`; once exhausted the index retires permanently). Bit 63 marks temporary entities allocated by deferred `Commands`, whose bits 32 to 62 tell which Commands.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, ThirdPerson, TidalStation.

- `Entity(ulong Raw)`: Packed entity handle: low 32 bits are the slot index, next 31 bits are the generation (up to `Entity.MaxGeneration`; once exhausted the index retires permanently). Bit 63 marks temporary entities allocated by deferred `Commands`, whose bits 32 to 62 tell which Commands.
- `ulong Raw`: The whole handle as one number, which no other Entity of this World ever has: useful to vary something from Entity to Entity.
- `static uint MaxGeneration = 2147483647`
- `static uint RetiredGeneration = 2147483648`
- `static ulong MaxSafeJsonInteger = 9007199254740991`
- `static Entity None`: Sentinel handle that is never alive (matches 2^63 - 1).
- `uint Index`
- `uint Generation`
- `bool IsNone`
- `bool IsTemporary`
- `uint TempId`
- `static Entity FromParts(uint index, uint generation)`
- `static Entity Temporary(uint id, uint scope = 0)`
- `static Entity FromSigned(long value)`: Converts a signed integer (negative values map to temporary entity handles: -1 -> 0, -2 -> 1).

## ExecutorMode

`enum ExecutorMode`

Whether the Systems of a game share several threads.

Used in: TidalStation.

- `Auto`: Several threads where the device can, one otherwise.
- `Single`: Every System runs on one thread, one after the other.
- `Parallel`: Several threads; the game does not start where the device cannot.

## FieldSchema

`class FieldSchema`

WGSL host-shareable field layout descriptor with XOR-masked defaults and immutable JSON Schema 2020-12 hints. All read and write operations are thread-safe (no shared scratch buffers).

Used in: DawnCloister.

- `FieldKind Kind`
- `int Align`
- `int Size`
- `int WordCount`
- `uint[]? Mask`
- `FieldSchema? Element`
- `int ElementCount`
- `string? AssetKind`
- `string? LazyAssetKind`
- `string? AnimateMode`
- `IReadOnlyList<string>? EnumNames`
- `double? Minimum`
- `double? Maximum`
- `bool IsEntity`
- `bool IsAsset`
- `bool IsLazyAsset`
- `JsonObject JsonSchema`
- `string? Description`
- `int ItemWordOffset(int index)`
- `void Write(Span<uint> words, int wordOffset, object value)`
- `object Read(ReadOnlySpan<uint> words, int wordOffset)`
- `FieldSchema Default(object fallback)`: Encodes `fallback` via XOR mask so all-zero memory reads as `fallback`.
- `FieldSchema Animatable(bool asRotation = false, bool discrete = false)`: Marks this field as drivable by animation clips (`asRotation` requires a 4-float quaternion).
- `FieldSchema Bounds(double? min = null, double? max = null)`: The least and the greatest value of the number, or of each number of a vector; Scenes, the Inspector and the Dev Console refuse others, and so does a Message that is sent, but a System that writes a Component or Resource is not checked.
- `FieldSchema Slider(double min, double max, double? step = null)`
- `FieldSchema Color(string space = "linear", bool premultiplied = false)`
- `FieldSchema Unit(string symbol)`: The unit that the Inspector shows beside the value, such as `m`. An angle is kept in `rad`, or `rad/s`, and the Inspector shows and takes degrees.
- `FieldSchema EntryOf(string registryKind)`: The Registry kind of which the text names an entry; the schema that an App sends lists those it has registered.
- `FieldSchema Label(string text)`
- `FieldSchema Describe(string? text)`: What the field means, for the Inspector, the reference pages and whoever reads the schema.
- `static uint FloatToCanonicalBits(float f)`
- `static ulong DoubleToCanonicalBits(double d)`
- `static FieldSchema F32`: A number with a fraction, a `float` in C#.
- `static FieldSchema F64`
- `static FieldSchema I32`
- `static FieldSchema U32`: A whole number from 0, a `uint` in C#.
- `static FieldSchema Bool`
- `static FieldSchema Vec2f`
- `static FieldSchema Vec3f`
- `static FieldSchema Vec4f`
- `static FieldSchema Vec2i`
- `static FieldSchema Vec3i`
- `static FieldSchema Vec4i`
- `static FieldSchema Vec2u`
- `static FieldSchema Vec3u`
- `static FieldSchema Vec4u`
- `static FieldSchema Mat2x2f`
- `static FieldSchema Mat2x3f`
- `static FieldSchema Mat2x4f`
- `static FieldSchema Mat3x2f`
- `static FieldSchema Mat3x3f`
- `static FieldSchema Mat3x4f`
- `static FieldSchema Mat4x2f`
- `static FieldSchema Mat4x3f`
- `static FieldSchema Mat4x4f`
- `static FieldSchema EntityRef`
- `static FieldSchema AssetRef(string kind, bool required = false)`
- `static FieldSchema LazyAssetRef(string kind, int maxBytes = 256)`: Lazy asset reference backed by `FieldKind.FixedString` (`FieldSchema.IsAsset` is `false`). Does not trigger eager scene preloading or strong `AssetReferrers` references, while still emitting Asset Picker hints in JSON Schema and canonicalizing via `AssetStore.CanonicalRef`.
- `static FieldSchema Array(FieldSchema of, int length)`
- `static FieldSchema EnumOf(params string[] names)`
- `static FieldSchema FlagsOf(params <tuple>[] flags)`: A whole number of which every named bit is a switch, a `[Flags]` enum in C#. Files and the protocol hold the sum of the bits that are on, in which a bit without a name is kept.
- `static string EnumName(string[] names, uint value)`: The name that files and the protocol have for a value of an enum; throws when it is none of `names`.
- `static ArgumentOutOfRangeException Unnamed(string id, string field, string[] names, long value)`: What a Component, Resource or Message throws that is given an enum value without a name: a file could not hold it.
- `static FieldSchema FixedString(int bytes)`
- `static object MapLeaves(FieldSchema field, object value, Func<FieldSchema, object, object> leaf)`: Recursively transforms scalar leaves of a field's managed value.

## FixedString128

`struct FixedString128 : IEquatable<FixedString128>`

A text of at most 128 UTF-8 bytes, held in the value itself: how a Component, Resource or Message holds one.

Used in: DawnCloister, FeatureGallery.

- `readonly bool Equals(FixedString128 other)`

## FixedString64

`struct FixedString64 : IEquatable<FixedString64>`

A text of at most 64 UTF-8 bytes, held in the value itself: how a Component, Resource or Message holds one.

Used in: FeatureGallery.

- `readonly bool Equals(FixedString64 other)`

## FocusInputEvent

`record FocusInputEvent : HostInputEvent, IEquatable<FocusInputEvent>`

A window got or lost the keyboard.

Used in: Benchmark, Swarm.

- `FocusInputEvent(string Window, bool Focused, bool Background = false)`: A window got or lost the keyboard.
- `bool Focused`: Whether the keys of the player go to this window.
- `bool Background`: Whether the game is out of sight, as in a hidden browser tab or after the player left the app on a phone.

## GameCatalog

`class GameCatalog`

A game's immutable text resources, independent of the Editor's language.

Used in: LanternTrail.

- `static AssetKindDefinition Kind`
- `string Fallback`
- `IEnumerable<string> Languages`
- `static GameCatalog Parse(JsonObject doc)`
- `JsonObject ToJson()`

## GameClock

`class GameClock : IResource<GameClock>, IGoesBack`

Per-App game time controls. Changes take effect at the next Step boundary.

Used in: LanternTrail, StarCatch, TidalStation.

- `double Scale`
- `bool Paused`: Holds the game still from the next Step on: FixedUpdate and Update do not run, PostUpdate and Last run only Systems with `EditPolicy.Run`, and First, Extract and Render go on, so that input and menus work.
- `bool Stopped`
- `double UnscaledDelta`: Real seconds that the last Step took, whatever `GameClock.Paused` and `GameClock.Scale` say: for menus that move while the game is paused.
- `double UnscaledElapsed`: Real seconds since the start, pauses included.

## GameLocale

`class GameLocale`

The language that the player reads, and the texts of the game in it.

Used in: LanternTrail.

- `static string Pseudo = "en-XA"`
- `Action? Changed`: Raised when another language or changed texts are in use: the moment to call `UiTree.Invalidate`.
- `string Language`: The language in use, such as `en` or `zh-CN`.
- `string Font`: The font family that the texts of this language ask for.
- `GameLocale(GameCatalog catalog, string? language = null)`
- `bool Select(string tag)`: Changes the language, and returns whether it is another one than before; without texts for `zh-CN` it takes `zh`, and without those the fallback language.
- `void Replace(GameCatalog catalog)`: Takes changed texts and keeps the language: for texts that are edited while the game runs.
- `string Text(string key, params ReadOnlySpan<<tuple>> arguments)`: The text of `key` with each `{name}` replaced by its value, from the fallback language when this one lacks it, or `[key]` when none has it; throws a `FormatException` for a name without a value, and for a text that needs `GameLocale.Count`.
- `string Count(string key, long count, params ReadOnlySpan<<tuple>> arguments)`: The text of `key` for so many things, in the singular for 1 and -1, with `{count}` replaced by the number; the rest is as in `GameLocale.Text`.
- `Task SaveAsync(PlayerStorage player, CancellationToken cancellationToken = default(CancellationToken))`: Keeps the language among the preferences of the player.
- `Task RestoreAsync(PlayerStorage player, CancellationToken cancellationToken = default(CancellationToken))`: Selects the language that `GameLocale.SaveAsync` kept, or the fallback language when it kept none; throws a `SaveSlotException` when it cannot be read.

## GamepadAxis

`enum GamepadAxis`

The sticks and triggers of a gamepad: a stick goes from -1 to 1 with right and down positive, a trigger from 0 to 1.

Used in: FeatureGallery, FirstPerson, LakeLights, NightWatch, Platformer, StarCatch, ThirdPerson.

- `LeftX`
- `LeftY`
- `RightX`
- `RightY`
- `LeftTrigger`
- `RightTrigger`

## GamepadAxisBinding

`record GamepadAxisBinding : InputBinding, IEquatable<GamepadAxisBinding>`

A stick or trigger of a gamepad drives the action.

Used in: FeatureGallery, FirstPerson, LakeLights, NightWatch, Platformer, StarCatch, ThirdPerson.

- `GamepadAxisBinding(GamepadAxis Axis, int? GamepadId = null, double Deadzone = 0.15, double Scale = 1, bool Invert = false)`: A stick or trigger of a gamepad drives the action.
- `GamepadAxis Axis`: The stick direction or the trigger.
- `int? GamepadId`: The gamepad; null for the one that is pushed farthest.
- `double Deadzone`: How far the stick moves before it counts, from 0 to 0.95; what is left still reaches the full value.
- `bool Invert`: Turns the direction around.

## GamepadButton

`enum GamepadButton`

The buttons of a gamepad, named as on an Xbox controller; a value holds every button that is down at once.

Used in: DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Platformer, StarCatch, ThirdPerson.

- `None`
- `A`
- `B`
- `X`
- `Y`
- `LeftBumper`
- `RightBumper`
- `Back`
- `Start`
- `Guide`
- `LeftStick`
- `RightStick`
- `DpadUp`
- `DpadRight`
- `DpadDown`
- `DpadLeft`

## GamepadButtonBinding

`record GamepadButtonBinding : InputBinding, IEquatable<GamepadButtonBinding>`

A button of a gamepad drives the action.

Used in: DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Platformer, StarCatch, ThirdPerson.

- `GamepadButtonBinding(GamepadButton Button, int? GamepadId = null, double Scale = 1)`: A button of a gamepad drives the action.
- `GamepadButton Button`: The button; with several of them, any one is enough.
- `int? GamepadId`: The gamepad; null for any.

## Generated

`struct Generated`

Omit this runtime-generated subtree from scene files. It remains part of the World Hash.

Used in: CliffGate, FeatureGallery, TidalStation.

## GlobalTransform

`record struct GlobalTransform : IComponent<GlobalTransform>, IEquatable<GlobalTransform>`

Where an Entity is in the world, which the engine works out from its `Transform` and its parents. Each row is one axis of the world, with the translation in W.

Used in: FeatureGallery, TidalStation.

- `Vector4 X`
- `Vector4 Y`
- `Vector4 Z`
- `static ComponentDefinition<GlobalTransform> Definition`
- `readonly Vector3 Translation`: The position in the world, in meters.
- `static GlobalTransform ReadRow(ReadOnlySpan<uint> words, int baseWord)`
- `static void WriteRow(Span<uint> words, int baseWord, in GlobalTransform value)`

## HostInputEvent

`record HostInputEvent : IEquatable<HostInputEvent>`

Something the player did in a window, with a key, the pointer, a finger or a gamepad.

Used in: Benchmark, PhysicsPile, Swarm, TidalStation.

- `HostInputEvent(string Window)`: Something the player did in a window, with a key, the pointer, a finger or a gamepad.
- `string Window`: The id of the window it happened in: `main` for the main one.

## HostInputPlugin

`static class HostInputPlugin`

Registers `icicle.InputFrame`, `icicle.input.consume_first`, `icicle.input.consume`, and `icicle.input.drain`.

Used in: Benchmark, Crowd, Orrery, PhysicsPile, Swarm.

- `string ConsumeSetId = "icicle.input.consume"`: The Systems of `CoreSchedules.First` that use input before the game does, the UI among them: a System that reads `InputFrameStore.IsConsumed` runs after it.
- `string ConsumeFirstSetId = "icicle.input.consume_first"`
- `string DrainSystemId = "icicle.input.drain"`: The System of `CoreSchedules.First` that fills `InputFrameStore.Events`: a System that reads them in First runs after it.
- `ResourceDefinition<InputFrameStore> InputFrame`
- `SystemSetDefinition ConsumeSet`
- `SystemSetDefinition ConsumeFirstSet`: What takes input before the game's own UI does.
- `SystemDefinition DrainSystem`
- `PluginDefinition Instance`: Brings `InputFrameStore`, the raw input events; every game has it without asking.

## HostStorage

`abstract class HostStorage : IResource<HostStorage>`

Host-provided key-value persistence for save data and player settings.

Used in: LakeLights, StarCatch, TidalStation.

- `string Backend`
- `void Write(string key, string value)`: Writes without waiting, which is how a System saves. Values go out in the order they were written, the game does not close before they are out, and one that cannot be written is an error in the log.
- `Task WrittenAsync()`: Ends when everything written so far is out.
- `ValueTask<bool> TryReplaceAsync(string key, string? expected, string value, string? backupKey = null, CancellationToken cancellationToken = default(CancellationToken))`: Replace only the expected contents. Custom stores with concurrent writers should override the single-writer fallback.
- `ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default(CancellationToken))`: The value kept under `key`, or null. A Game reads what it needs in the `start` of its Plugin.
- `ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default(CancellationToken))`
- `ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default(CancellationToken))`
- `ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default(CancellationToken))`

## IAssetSource

`interface IAssetSource : IDefinedEntry`

Source of asset source files or baked bytes mounted under a prefix.

Used in: TidalStation.

- `static RegistryKind<IAssetSource> Kind`
- `string Prefix`
- `bool IsBaked`: Whether it holds the packed Assets of a published game, not the source files of a Project.
- `bool CanWrite`
- `bool CanMove`
- `bool CanRemove`
- `Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default(CancellationToken))`
- `Task WriteAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default(CancellationToken))`
- `Task<bool> CreateAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default(CancellationToken))`: Writes a new file; `false`, with nothing written, when the path is taken. One operation: of two creates of one path at most one succeeds.
- `Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default(CancellationToken))`
- `IEnumerable<<tuple>> GetIds(IReadOnlyList<string> authoredEndings)`
- `IDisposable? Watch(Action<IReadOnlyList<string>> onChange)`
- `Task MoveAsync(string from, string to, CancellationToken cancellationToken = default(CancellationToken))`
- `Task RemoveAsync(string relativePath, CancellationToken cancellationToken = default(CancellationToken))`
- `Task<byte[]?> ReadChunkAsync(string relativePath, CancellationToken cancellationToken = default(CancellationToken))`

## IDefinedEntry

`interface IDefinedEntry : IIdentified, IRegistrable`

A Registry entry carrying its own `IRegistryKind` and self-registration hook.

Used in: Benchmark, FeatureGallery.

- `IRegistryKind Kind`

## IGoesBack

`interface IGoesBack`

An Object Resource that is no state of the game, but that the next Step goes by, such as the keys held: a `StepImage` has a copy of it.

Used in: LanternTrail.

- `object Capture()`: A copy of what it holds between two Steps, which nothing changes any more. When it is an `IDisposable`, it is disposed with its `StepImage`, so that its memory can serve the next one.
- `void GoBack(object image)`: Makes it as it was when it gave `image`, which can be used again.

## IHost

`interface IHost`

Host capability surface queried by engine code instead of probing globals.

Used in: Benchmark, Crowd, Orrery, PhysicsPile, Swarm.

- `string? Name`
- `bool SharedMemory`
- `bool Threads`
- `bool CanBlock`
- `int CoreBudget`
- `double? Now()`: Milliseconds of a clock that only runs forward, to measure how long something takes; null when the Host has none.
- `double? TimeOrigin`
- `IHostFiles? Files`
- `bool AssignIds`
- `IHostInput? Input`
- `IHostAudio? Audio`
- `HostStorage? Storage`
- `string? Build`: Names the code and the content of the game: the same for the desktop and the browser, and another after any change; null when the Host does not know.
- `IHostConnection Connect(Uri address)`: Begins to connect to a server at a `ws` or `wss` address. It does not wait, and what goes wrong is said by the connection.
- `Task StartAgainAsync(StartData start)`: Builds this App afresh, with the start Scene and `start`, and puts it in the place of this one, which is then disposed. This one goes on until the other is ready, and for good when that fails; only in a browser, which has room for one, it ends first.

## IHostInput

`interface IHostInput`

Pull-based Host input and IME bridge drained once per Step.

Used in: FirstPerson, ThirdPerson, TidalStation.

- `IReadOnlyList<HostInputEvent> Drain()`
- `void SetImeState(string window, HostImeState? state)`
- `void SetCursor(string window, string cursor)`
- `void SetPointerLock(string window, bool locked)`: Hides the mouse cursor and holds it in place, so that `InputStateStore.MouseDelta` goes on without end; false frees it, and so does a window that loses focus.
- `Task<string> ReadClipboardAsync(CancellationToken cancellationToken = default(CancellationToken))`
- `Task WriteClipboardAsync(string text, CancellationToken cancellationToken = default(CancellationToken))`

## IPlugin

`interface IPlugin`

A modular unit registering entries into an App and participating in its lifecycle.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, Empty, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson, TidalStation.

- `string Name`
- `JsonObject? Defaults`
- `JsonObject? ConfigSchema`: The JSON Schema its config must match, or null when any will do.
- `IReadOnlyList<PluginRef> Requires`
- `IReadOnlyList<IPlugin> Optional`: What a Game offers beside the engine's Optional Plugins: each is in the App when the Project Manifest has a table for it. Read from the Game's Plugin only.
- `string? Provides`
- `string? Summary`: One line on what it does, for whoever chooses among the `IPlugin.Optional` Plugins of a Game.
- `void Build(IAppBuilder app, JsonObject config)`
- `void Finish(IAppBuilder app, JsonObject config)`
- `ValueTask StartAsync(PluginContext ctx, JsonObject config, CancellationToken cancellationToken = default(CancellationToken))`
- `ValueTask DisposeAsync(PluginContext ctx, JsonObject config)`

## IRegistrable

`interface IRegistrable`

Anything accepted by a Plugin's declarative register list or `IAppBuilder.Register`.

Used in: LakeLights.

- `void Apply(IAppBuilder app)`

## IResource\<TSelf>

`interface IResource<TSelf> : ISystemParam<TSelf>`

A Resource as a type: a class with its Definition, or what `IcicleResourceAttribute` makes of a partial struct. A System reads it by naming the type as a parameter.

Used in: Benchmark, CliffGate, Crowd, LakeLights, LanternTrail, Orrery, PhysicsPile, Swarm, TidalStation.

- `static ResourceDefinition<TSelf> Definition`

## IcicleComponentAttribute

`class IcicleComponentAttribute : Attribute`

Makes a `partial struct` a Component. Its fields are the fields of the schema, and a plain initial value is the default: `public float Speed = 4.5f;`. The struct gains a `Definition` to register, and is itself what Systems, `World` and `Commands` take.

Used in: Benchmark, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson, TidalStation.

- `IcicleComponentAttribute(string id)`: Makes a `partial struct` a Component. Its fields are the fields of the schema, and a plain initial value is the default: `public float Speed = 4.5f;`. The struct gains a `Definition` to register, and is itself what Systems, `World` and `Commands` take.
- `string Id`
- `int Version`
- `bool Derived`
- `bool SceneInstance`
- `bool Track`: Whether `Added` and `Removed` tell who gained and lost it.
- `Type[] Requires`: The Components an Entity gains with this one.

## IcicleFieldAttribute

`class IcicleFieldAttribute : Attribute`

What the Inspector and the schema know of a field beside its type and initial value.

Used in: Benchmark, Crowd, DawnCloister, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, ThirdPerson, TidalStation.

- `string? Name`: The name in files and the protocol; the field's own in camelCase otherwise.
- `string? Label`: The name the Inspector shows.
- `string? Unit`: The unit that the Inspector shows beside the value, such as `m`. An angle is kept in `rad`, or `rad/s`, and the Inspector shows and takes degrees.
- `double Min`: The least value that Scenes, the Inspector and the Dev Console accept, none without it; a System that writes the field of a Component or Resource is not checked, one that sends a Message is.
- `double Max`: The greatest value that Scenes, the Inspector and the Dev Console accept, none without it; a System that writes the field of a Component or Resource is not checked, one that sends a Message is.
- `double[]? Slider`: The range of a slider: from, to and, when it has one, the step.
- `bool Color`: Whether the vector is a linear RGB or RGBA color.
- `bool Premultiplied`: Whether the RGB of the color is multiplied by its alpha.
- `bool AsNumber`: Whether files and the protocol hold the bool as the number 0 or 1.
- `string? AssetKind`: The kind of Asset an `AssetHandle` names. On a fixed string: an Asset that is only loaded when someone asks for it.
- `string? RegistryKind`: The Registry kind of which a fixed string names an entry, such as `icicle.renderPath`: the Inspector offers those that are registered.
- `bool Required`: Whether a Message that names no Asset here is refused where it is sent.
- `bool Animatable`: Whether Animation Clips may drive it.
- `bool Rotation`: Whether Animation Clips drive it as a rotation.
- `bool Discrete`: Whether Animation Clips switch it from value to value without blending.

## IcicleMessageAttribute

`class IcicleMessageAttribute : Attribute`

Makes a `partial struct` a Message, with the same fields a Component may have.

Used in: Benchmark, PhysicsPile.

- `IcicleMessageAttribute(string id)`: Makes a `partial struct` a Message, with the same fields a Component may have.
- `string Id`

## IcicleResourceAttribute

`class IcicleResourceAttribute : Attribute`

Makes a `partial struct` a Resource: one value for the whole World, with the same fields a Component may have.

Used in: Benchmark, CliffGate, LakeLights, LanternTrail, PhysicsPile, StarCatch, Swarm, TidalStation.

- `IcicleResourceAttribute(string id)`: Makes a `partial struct` a Resource: one value for the whole World, with the same fields a Component may have.
- `string Id`
- `int Version`
- `bool State`: Whether it is part of the state of the game, so that saves and the World Hash hold it.

## InputActionTransition

`record struct InputActionTransition : IEquatable<InputActionTransition>`

A change in the pressed state of an action across all of its bindings.

Used in: CliffGate, LanternTrail.

- `InputActionTransition(string Action, bool Pressed)`: A change in the pressed state of an action across all of its bindings.
- `string Action`: The name of the action.
- `bool Pressed`: True when it was pressed, false when it was let go.

## InputActionsStore

`class InputActionsStore : IResource<InputActionsStore>`

The actions of the game by name, and the controls that drive each of them.

Used in: CliffGate, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Platformer, StarCatch, ThirdPerson.

- `InputActionsStore(ActionMapConfig? config = null)`
- `void Bind(string action, IReadOnlyList<InputBinding> bindings)`: Sets the controls of an action in place of those it had; their values add up, within -1 to 1.
- `void AddBinding(string action, InputBinding binding)`
- `string? TryRebind(string action, int index, InputBinding binding)`: Replace one binding, or return the conflicting action without changing the map.
- `void Clear(string name)`: Removes the action and the 2D axis of this name.
- `void BindAxis2d(string name, Axis2dBinding binding)`: Gives two actions one name, under which `InputStateStore.Axis2d` reads them as a direction.
- `IReadOnlyList<InputBinding> BindingsOf(string action)`
- `Axis2dBinding? Axis2dOf(string name)`
- `IReadOnlyList<string> ActionNames()`
- `ActionMapConfig Export()`
- `void Load(ActionMapConfig config)`: Replaces every action and direction by those of `config`; a control that is held down counts again after it is let go and pressed.

## InputBinding

`record InputBinding : IEquatable<InputBinding>`

A control that drives an action.

Used in: LanternTrail.

- `InputBinding(double Scale = 1)`: A control that drives an action.
- `double Scale`: What the control adds to the action when it is fully pressed: -1 for the opposite direction.

## InputFrameStore

`class InputFrameStore : IResource<InputFrameStore>, IGoesBack`

The input events of this Step in their order, and which of them the UI or another System has used.

Used in: Benchmark, Crowd, FirstPerson, LanternTrail, Orrery, PhysicsPile, Swarm, ThirdPerson, TidalStation.

- `InputFrameStore(IHostInput? hostInput = null)`: The input events of this Step in their order, and which of them the UI or another System has used.
- `WindowFocus Focus(string window = "main")`: Whether the window has focus, and what changed about that in this Step; a window that never sent a `FocusInputEvent` counts as focused.
- `IReadOnlyList<HostInputEvent> Events`: What the player did since the last Step, in order; empty when nothing happened.
- `IHostInput? HostInput`: Locks the pointer and reaches the cursor and the clipboard; null when the game runs without a window.
- `int Queue(IEnumerable<HostInputEvent> events)`
- `void Consume(int index)`
- `bool IsConsumed(int index)`: Whether the UI or another System has used the event at this index of `InputFrameStore.Events`, as with a click on a button: the game leaves such an event alone.
- `void Take(int index)`: Consumes it for all of the game: its UI does not see it and a recording does not keep it.
- `bool IsTaken(int index)`
- `void MarkTyped(int index)`: Says that the key at this index was typed as text, so that no recording holds it. The UI does so for its text fields; a game that reads a name from the events itself has to.
- `bool IsTyped(int index)`
- `IReadOnlyList<HostInputEvent> Step(IHostInput? sourceOverride = null)`

## InputPlugin

`static class InputPlugin`

Registers `icicle.InputActions`, `icicle.InputState`, and per-Step `icicle.input.step`.

Used in: Benchmark, CliffGate, LanternTrail.

- `string StepSystemId = "icicle.input.step"`: The System of `CoreSchedules.First` that updates `InputStateStore`: a System of First that reads the input runs after it.
- `ResourceDefinition<InputActionsStore> InputActions`
- `ResourceDefinition<InputStateStore> InputState`
- `SystemDefinition StepSystem`
- `PluginDefinition Instance`: Brings `InputActionsStore` and `InputStateStore`; every game has it without asking.

## InputStateStore

`class InputStateStore : IResource<InputStateStore>, IGoesBack`

Held controls reflect the latest input. Edges and deltas cover this Step, or inside FixedUpdate all input since the preceding fixed update, shared by every reader.

Used in: Benchmark, CliffGate, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Platformer, StarCatch, ThirdPerson, TidalStation.

- `static double DefaultDeadzone = 0.15`
- `static double MaxDeadzone = 0.95`
- `InputDevice LastDevice`
- `static double ApplyDeadzone(double raw, double deadzone)`
- `void Step(InputFrameStore? frame, InputActionsStore actions)` and 1 more
- `bool IsKeyDown(string code)`: Whether the key is held; `code` is its place on a US keyboard, as `KeyW` or `Escape`.
- `bool IsKeyJustPressed(string code)`: Whether the key went down in this Step, or in FixedUpdate since the previous fixed update; `code` as in `InputStateStore.IsKeyDown`.
- `bool IsKeyJustReleased(string code)`
- `bool IsMouseDown(int button)`: Whether the mouse button is held: 0 left, 1 middle, 2 right.
- `bool IsMouseJustPressed(int button)`: Whether the mouse button went down in this Step, or in FixedUpdate since the previous fixed update: 0 left, 1 middle, 2 right.
- `bool IsMouseJustReleased(int button)`
- `<tuple> MousePosition`
- `<tuple> MouseDelta`: Pixels the mouse moved to the right and down in this Step, or in FixedUpdate since the previous fixed update; it goes on at the edge of the screen while the pointer is locked.
- `<tuple> WheelDelta`
- `GamepadSnapshot? Gamepad(int gamepadId = 0)`
- `IReadOnlyList<GamepadSnapshot> ConnectedGamepads()`
- `IReadOnlyList<TouchPoint> Touches()`
- `IReadOnlyList<string> PressedKeys()`
- `IReadOnlyList<int> PressedMouseButtons()`
- `double ActionValue(string action)`: How far the action is pressed, from -1 to 1: the sum of its controls, and 0 for an action that nothing is bound to.
- `bool IsPressed(string action)`: Whether the action is held: its value is beyond 0.5 in either direction.
- `bool JustPressed(string action)`: Whether the action was pressed in this Step, or in FixedUpdate since the previous fixed update, so that no press is missed there.
- `bool JustReleased(string action)`
- `ReadOnlySpan<InputActionTransition> ActionTransitions`: Ordered changes, including repeated taps. Valid only within the current update.
- `<tuple> Axis2d(string name)`: The direction that `InputActionsStore.BindAxis2d` named, each side from -1 to 1; (0, 0) for a name that is not bound.

## InspectionContext

`record InspectionContext : IEquatable<InspectionContext>`

Invocation context supplied to an `InspectionMethodDefinition` handler.

Used in: CliffGate, LanternTrail, TidalStation.

- `InspectionContext(App App, InspectionConnection Connection)`: Invocation context supplied to an `InspectionMethodDefinition` handler.
- `App App`: The running game: its World, Assets and clock.
- `InspectionConnection Connection`: Who called, to send notifications back.
- `T BetweenSteps<T>(Func<T> section)` and 1 more: Runs `section` on the calling thread as a turn on the World, as the handler was until its first await. An async handler touches the World or Assets after an await only in here, and re-reads anything it captured before the await. Throws BadState without running it once the App's disposal began, and for a write or control while the App is being rebuilt.

## InspectionEffect

`enum InspectionEffect`

Side-effect classification of an Inspection Protocol method call.

Used in: CliffGate, LanternTrail, TidalStation.

- `Read`
- `Write`
- `Control`

## InspectionMethodDefinition

`class InspectionMethodDefinition : IDefinedEntry`

Registered JSON-RPC 2.0 Inspection Method (`icicle.inspection_method`). Replacement is contract-locked: `InspectionMethodDefinition.Effect`, `InspectionMethodDefinition.WriteParams`, `InspectionMethodDefinition.ParamsSchema`, and `InspectionMethodDefinition.ResultSchema` cannot change. The handler gets params that passed `InspectionMethodDefinition.ParamsSchema`; one left out reads as the default the Schema gives it (`JsonSchemaValidator.WithDefault`), which is also what `rpc.discover` shows.

Used in: CliffGate, LanternTrail, TidalStation.

- `static Regex MethodIdRegex()`
- `static RegistryKind<InspectionMethodDefinition> Kind`
- `string Id`
- `string Summary`
- `InspectionEffect Effect`
- `IReadOnlyList<string>? WriteParams`
- `JsonObject ParamsSchema`
- `JsonObject ResultSchema`
- `bool IsSynchronous`
- `ValueTask<JsonNode?> InvokeAsync(JsonObject parameters, InspectionContext context)`
- `JsonNode? InvokeSync(JsonObject parameters, InspectionContext context)`
- `void Apply(IAppBuilder app)`
- `static InspectionMethodDefinition DefineSync(string id, string summary, InspectionEffect effect, JsonObject paramsSchema, JsonObject resultSchema, Func<JsonFields, InspectionContext, JsonNode?> handler, IReadOnlyList<string>? writeParams = null)`: A method of the game that the Editor, `icicle rpc` and an MCP client call by name between two Steps, to read the game or to change it.
- `static InspectionMethodDefinition DefineAsync(string id, string summary, InspectionEffect effect, JsonObject paramsSchema, JsonObject resultSchema, Func<JsonFields, InspectionContext, ValueTask<JsonNode?>> handler, IReadOnlyList<string>? writeParams = null)`
- `InspectionMethodDefinition WithHandler(Func<JsonFields, InspectionContext, JsonNode?> handler)`
- `InspectionMethodDefinition WithAsyncHandler(Func<JsonFields, InspectionContext, ValueTask<JsonNode?>> handler)`

## JsonSchemaValidator

`static class JsonSchemaValidator`

Lightweight, reflection-free, AOT-safe JSON Schema 2020-12 validator covering `type`, `enum`, `const`, `minimum`, `exclusiveMinimum`, `maximum`, `minItems`, `maxItems`, `minLength`, `maxLength`, `required`, `additionalProperties`, `pattern`, `properties`, `items`, `anyOf`, and `oneOf`.

Used in: CliffGate, LanternTrail, TidalStation.

- `SchemaMismatch? Validate(JsonNode? value, JsonObject? schema, string path = "")`
- `bool TryGetString(JsonNode? node, out string result)`: The string of a JSON string, wherever the node came from.
- `bool TryGetBool(JsonNode? node, out bool result)`: The value of a JSON true or false.
- `bool TryGetDouble(JsonNode? node, out double result)`: The value of a JSON number, whichever CLR type it is held in; infinite when a double cannot hold it.
- `bool TryGetInt64(JsonNode? node, out long result)`: The value of a JSON number that is a whole number a long can hold, however it is written: 2 and 2.0 are the same.
- `JsonObject EmptyObjectSchema()`: Compact JSON Schema object builder helpers for inspection methods and importers.
- `JsonObject ObjectSchema(IReadOnlyDictionary<string, JsonObject>? properties = null, IEnumerable<string>? required = null, bool additionalProperties = false)`
- `JsonObject OpenObjectSchema()`: The JSON Schema of an object with any fields, for a result that needs no list of them.
- `JsonObject StringSchema()`
- `JsonObject BoolSchema()`
- `JsonObject NumberSchema()`
- `JsonObject IntegerSchema(long? min = null, long? max = null)`
- `JsonObject EnumSchema(params string[] values)`
- `JsonObject WithDefault(this JsonObject schema, JsonNode value)`: Gives `schema` the value a property of it has when it is left out, as `JsonFields` reads it.
- `JsonObject WithDescription(this JsonObject schema, string text)`: Says in a sentence or two what the value is for: the tooltip of its field in the Editor, and its line in the manual.
- `JsonObject ArraySchema(JsonObject items)`

## KeyBinding

`record KeyBinding : InputBinding, IEquatable<KeyBinding>`

A key drives the action.

Used in: CliffGate, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Platformer, StarCatch, ThirdPerson.

- `KeyBinding(string Code, double Scale = 1)`: A key drives the action.
- `string Code`: The place of the key, named after a US keyboard and the same on every layout: `KeyA`, `ArrowUp`, `Space`.

## KeyInputEvent

`record KeyInputEvent : HostInputEvent, IEquatable<KeyInputEvent>`

A key went down or up.

Used in: Crowd, Orrery, PhysicsPile, Swarm.

- `KeyInputEvent(string Window, KeyPhase Phase, string Code, string Key, bool Repeat = false, InputModifier Modifiers = None)`: A key went down or up.
- `KeyPhase Phase`: Whether it went down or up.
- `string Code`: The place of the key, named after a US keyboard and the same on every layout: `KeyA`, `ArrowUp`, `Space`.
- `string Key`: What the key types on the layout of the player: `a`, `Enter`.
- `bool Repeat`: True for the further `KeyPhase.Down` events that a held key sends.
- `InputModifier Modifiers`: The modifier keys held.

## KeyPhase

`enum KeyPhase`

Whether a key went down or up.

Used in: Crowd, Orrery, PhysicsPile, Swarm.

- `Down`
- `Up`

## LaunchPolicy

`record LaunchPolicy : IResource<LaunchPolicy>, IEquatable<LaunchPolicy>`

How this game was started, as a Resource that the game reads.

Used in: TidalStation.

- `LaunchPolicy(bool EcsPreference, ExecutorMode Executor, int Workers, bool Baked)`: How this game was started, as a Resource that the game reads.
- `bool EcsPreference`: Whether this start follows the `EcsSettings` that the player saved, unless a start option or `runtime.toml` says otherwise, so that a menu may offer them.
- `ExecutorMode Executor`: How the Systems run now: `ExecutorMode.Single` or `ExecutorMode.Parallel`.
- `int Workers`: How many worker threads there are now.
- `bool Baked`: Whether all Assets come from the packs of a published game.
- `static ResourceDefinition<LaunchPolicy> Resource`

## LocalPlayer

`class LocalPlayer : IResource<LocalPlayer>, IGoesBack`

Which player of the game sits at this machine. It is no part of the World, which is the same for all players: only what is drawn, heard or shown here goes by it.

Used in: LakeLights.

- `static ResourceDefinition<LocalPlayer> Definition`
- `uint Number`: The number of the player, 1 when the game is played alone.
- `bool Sees(uint player)`: Whether what is for `player` is seen and heard at this machine; 0 is for all.

## LogicGraph

`class LogicGraph`

Typed, acyclic game rules. Validation and execution share the same plan in Edit, Play and AOT.

Used in: CliffGate.

- `static int MaxNodes = 256`
- `IReadOnlyList<LogicNode> Nodes`
- `string Score`
- `string Gate`
- `static AssetKindDefinition Kind`
- `LogicGraph(IReadOnlyList<LogicNode> nodes, string score, string gate)`
- `LogicState Evaluate(LogicState state, bool inside, int budget = 256)`
- `static LogicGraph ScoringGate(int threshold)`
- `JsonObject ToJson()`
- `static LogicGraph Parse(JsonObject doc)`

## LogicRules

`struct LogicRules`

Evaluates a Logic Graph for this Entity in every Step: the Game says whether something is inside, and reads the score and whether the gate is open.

Used in: CliffGate.

- `AssetHandle Graph`: The Logic Graph to evaluate; without one nothing changes.
- `bool Inside`: Whether something is in the zone that the rules are about. The Game writes it.
- `bool Previous`: What `LogicRules.Inside` was in the Step before, by which the graph notices an entry. The engine writes it.
- `int Score`: The score that the graph worked out, which it gets back in the next Step.
- `bool Open`: Whether the graph has the gate open, which it gets back in the next Step.

## MemoryStorage

`class MemoryStorage : HostStorage`

Deterministic in-memory `HostStorage` implementation.

Used in: LakeLights, LanternTrail, TidalStation.

## MessageReader\<T>

`struct MessageReader<T> : ISystemParam<MessageReader<T>>`

The Messages of type `T` that this System has not read yet.

Used in: Benchmark, FeatureGallery, NightWatch, PhysicsPile.

- `TypedMessageEnumerable<T> GetEnumerator()`
- `bool Any()`: Reads them all, and says whether there was one.

## MessageWriter\<T>

`struct MessageWriter<T> : ISystemParam<MessageWriter<T>>`

Sends Messages of type `T`.

Used in: FirstPerson, LakeLights, NightWatch, PhysicsPile, StarCatch, ThirdPerson.

- `void Write(in T message)`: Sends the Message: Systems that run later read it in this Step, the others in the next. One with a value out of its bounds, or without an Asset it needs, throws.

## Mulberry32

`static class Mulberry32`

Small random number sequences of your own, apart from `CoreResources.Rng`.

Used in: Crowd, Orrery, TidalStation.

- `double NextDouble(ref uint state)`: The next random number from 0 up to but not including 1; `state` starts as any seed and moves on, and the same seed gives the same numbers.

## Mut\<T>

`struct Mut<T> : IQueryTerm<Mut<T>>`

A Component that a Query writes. Each set of `Mut.Value` writes the whole Component. It is a place in the World and not a value, so it cannot be kept beyond the loop: keep the Entity, or a copy of `Mut.Value`.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson, TidalStation.

- `T Value`: A copy of the Component: take it, change it and set it to write it back.

## Opt\<T>

`struct Opt<T> : IQueryTerm<Opt<T>>`

A Component that a row of a Query may lack.

Used in: LakeLights, NightWatch, TidalStation.

- `bool HasValue`: Whether the Entity has the Component.
- `bool TryGet(out T value)`: The Component; false when the Entity has none, and then the value is zeros and not to be used.

## PlayerStorage

`class PlayerStorage`

What the game keeps for one player: the progress apart from the preferences, and each profile apart from the others.

Used in: LanternTrail, TidalStation.

- `PlayerStorage(HostStorage project, string profile = "default")`
- `HostStorage Saves`: Where the progress of this player goes, for `SaveStore`.
- `HostStorage Settings`: Where the preferences of this player go, such as volume, language and controls.
- `static HostStorage ForProject(HostStorage backend, string storageId)`: The storage a Project's Game sees on a host that keeps one store for every Project (mobile, Web): its keys under `project/<storage ID>/`.
- `static string StoreName(string storageId)`: The name of a Project's own store on a host that keeps one store per Project (desktop): `project-<storage ID>`.

## PluginContext

`class PluginContext`

Runtime context delivered to `IPlugin.StartAsync` and `IPlugin.DisposeAsync`.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, ThirdPerson, TidalStation.

- `IRegistry Registry`
- `World World`: The World of the game: the place to insert Resources and to spawn the first Entities.
- `IHost Host`: What the device offers: clock, input, storage and files.
- `void OnStep(Action listener)`: Calls `listener` after every Step, and after every redraw of a paused game, until the game ends.

## PluginDefinition

`class PluginDefinition : IPlugin`

Concrete `IPlugin` combining declarative `Register` items and lifecycle delegates.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, Empty, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson, TidalStation.

- `PluginDefinition(string name, JsonObject? defaults = null, IReadOnlyList<PluginRef>? requires = null, Func<IReadOnlyList<PluginRef>>? requiresFactory = null, string? provides = null, IReadOnlyList<IRegistrable?>? register = null, Func<JsonObject, IEnumerable<IRegistrable?>>? registerFactory = null, Action<IAppBuilder, JsonObject>? build = null, Action<IAppBuilder, JsonObject>? finish = null, Func<PluginContext, JsonObject, CancellationToken, ValueTask>? start = null, Action<PluginContext, JsonObject>? startSync = null, Func<PluginContext, JsonObject, ValueTask>? dispose = null, Action<PluginContext, JsonObject>? disposeSync = null, JsonObject? config = null, IReadOnlyList<IPlugin>? optional = null, string? summary = null)`
- `string Name`
- `JsonObject? Defaults`
- `JsonObject? ConfigSchema`
- `IReadOnlyList<PluginRef> Requires`
- `IReadOnlyList<IPlugin> Optional`
- `string? Summary`
- `string? Provides`
- `void Build(IAppBuilder app, JsonObject config)`
- `void Finish(IAppBuilder app, JsonObject config)`
- `ValueTask StartAsync(PluginContext ctx, JsonObject config, CancellationToken cancellationToken = default(CancellationToken))`
- `ValueTask DisposeAsync(PluginContext ctx, JsonObject config)`

## PointerInputEvent

`record PointerInputEvent : HostInputEvent, IEquatable<PointerInputEvent>`

A mouse, pen or finger moved, or one of its buttons went down or up.

Used in: Benchmark, PhysicsPile, Swarm.

- `PointerInputEvent(string Window, PointerPhase Phase, int PointerId, double X, double Y, int Button, int Buttons, InputModifier Modifiers = None, double? Dx = null, double? Dy = null)`: A mouse, pen or finger moved, or one of its buttons went down or up.
- `PointerPhase Phase`: What it did.
- `int PointerId`: Tells several fingers and pens apart.
- `double X`: Pixels from the left edge of the window; it stays put while the pointer is locked.
- `double Y`: Pixels from the top edge of the window; it stays put while the pointer is locked.
- `int Button`: The button that changed: 0 left, 1 middle, 2 right, 3 and 4 the side buttons, -1 for a move.
- `int Buttons`: Every button held after the event, added up: 1 left, 2 right, 4 middle, 8 and 16 the side buttons.
- `InputModifier Modifiers`: The modifier keys held.
- `double? Dx`: Pixels moved to the right while the pointer is locked, otherwise null.
- `double? Dy`: Pixels moved down while the pointer is locked, otherwise null.

## PointerPhase

`enum PointerPhase`

What a mouse, pen or finger did.

Used in: PhysicsPile.

- `Down`: A button was pressed, or a finger touched.
- `Move`: It moved, with or without a button held.
- `Up`: A button was released, or the finger left.
- `Cancel`: The press ended without a release, as when the window loses focus.

## Query

`class Query`

Stateful Archetype/Chunk Query with chunk-granularity 32-bit wrap-safe `Changed` filtering and deterministic interleaved round-robin slicing.

Used in: Swarm.

- `static uint MaxTickAge = 1073741824`: Ticks older than this are clamped so 32-bit signed difference never wraps falsely.
- `static int EnoughSlices = 512`: Target slice count beyond which Chunks are not split further.
- `static int MinSliceRows = 16`: Minimum row alignment for parallel chunk splits (16 rows >= 64 bytes per column to avoid cache-line false sharing).
- `QuerySpec Spec`
- `uint? LastRun`
- `void Begin()`
- `void Resume(uint? previousLastRun, uint? tickOverride = null)`
- `void ForEachChunk(Action<Chunk, int, int> visitor)`: Calls `visitor` with every Chunk that matches, its first row and the row after its last; the Components that the Query writes count as changed there.
- `void ForEach(Action<Entity, RowCursor> visitor)`
- `bool Has(Entity entity)`
- `RowCursor? Get(Entity entity)`
- `bool Locate(Entity entity, ref RowLocation location)`
- `bool Any()`
- `int Count()`: How many rows there are now. Counting marks nothing as changed.
- `IReadOnlyList<QuerySlice> Slices(int partitions = 1)`: Splits matched chunks into deterministic interleaved round-robin row-range Slices, matching the `Query.EnoughSlices` cap so hot adjacent rows spread across worker tasks.
- `int SliceCount(int partitions = 1)`
- `IReadOnlyList<QuerySlice> SlicesIn(int from, int to, int partitions = 1)`

## Query\<T1, T2, T3, T4, T5>

`struct Query<T1, T2, T3, T4, T5> : ISystemParam<Query<T1, T2, T3, T4, T5>>`

The Entities that have the Components of every term. A System takes it as a parameter; other code asks for one `Query.In` a World. A term is a Component by its own type to read it, or `Mut`, `Opt`, `With`, `Without` or `Changed` of one.

Used in: NightWatch.

- `Query Rows`: The same rows a Chunk at a time, for code that reads columns itself.
- `static Query<T1, T2, T3, T4, T5> In(World world)`: A Query of its own over `world`. Keep it when it is asked again: finding the Archetypes is what it costs.
- `bool Any()`: Whether any Entity matches now.
- `int Count()`: How many rows there are now.
- `bool Has(Entity entity)`: Whether the Entity is one of those that match now.
- `bool TryGet(Entity entity, out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5)`: The terms of `entity`; false when it is not one of this Query's. Then do not use the terms: they are zeros and not the defaults of their Components, and a zeroed Entity field names the first Entity of the World.
- `bool TryFirst(out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5)`: The terms of the first row, for what a World has one of; false when it has none, and then the terms are not to be used, as with `Query.TryGet`.
- `Enumerator GetEnumerator()`

## Query\<T1, T2, T3, T4>

`struct Query<T1, T2, T3, T4> : ISystemParam<Query<T1, T2, T3, T4>>`

The Entities that have the Components of every term. A System takes it as a parameter; other code asks for one `Query.In` a World. A term is a Component by its own type to read it, or `Mut`, `Opt`, `With`, `Without` or `Changed` of one.

Used in: LakeLights, NightWatch, Platformer, TidalStation.

- `Query Rows`: The same rows a Chunk at a time, for code that reads columns itself.
- `static Query<T1, T2, T3, T4> In(World world)`: A Query of its own over `world`. Keep it when it is asked again: finding the Archetypes is what it costs.
- `bool Any()`: Whether any Entity matches now.
- `int Count()`: How many rows there are now.
- `bool Has(Entity entity)`: Whether the Entity is one of those that match now.
- `bool TryGet(Entity entity, out T1 value1, out T2 value2, out T3 value3, out T4 value4)`: The terms of `entity`; false when it is not one of this Query's. Then do not use the terms: they are zeros and not the defaults of their Components, and a zeroed Entity field names the first Entity of the World.
- `bool TryFirst(out T1 value1, out T2 value2, out T3 value3, out T4 value4)`: The terms of the first row, for what a World has one of; false when it has none, and then the terms are not to be used, as with `Query.TryGet`.
- `Enumerator GetEnumerator()`

## Query\<T1, T2, T3>

`struct Query<T1, T2, T3> : ISystemParam<Query<T1, T2, T3>>`

The Entities that have the Components of every term. A System takes it as a parameter; other code asks for one `Query.In` a World. A term is a Component by its own type to read it, or `Mut`, `Opt`, `With`, `Without` or `Changed` of one.

Used in: Benchmark, Crowd, FeatureGallery, FirstPerson, LakeLights, NightWatch, Orrery, Platformer, Swarm, ThirdPerson, TidalStation.

- `Query Rows`: The same rows a Chunk at a time, for code that reads columns itself.
- `static Query<T1, T2, T3> In(World world)`: A Query of its own over `world`. Keep it when it is asked again: finding the Archetypes is what it costs.
- `bool Any()`: Whether any Entity matches now.
- `int Count()`: How many rows there are now.
- `bool Has(Entity entity)`: Whether the Entity is one of those that match now.
- `bool TryGet(Entity entity, out T1 value1, out T2 value2, out T3 value3)`: The terms of `entity`; false when it is not one of this Query's. Then do not use the terms: they are zeros and not the defaults of their Components, and a zeroed Entity field names the first Entity of the World.
- `bool TryFirst(out T1 value1, out T2 value2, out T3 value3)`: The terms of the first row, for what a World has one of; false when it has none, and then the terms are not to be used, as with `Query.TryGet`.
- `Enumerator GetEnumerator()`

## Query\<T1, T2>

`struct Query<T1, T2> : ISystemParam<Query<T1, T2>>`

The Entities that have the Components of every term. A System takes it as a parameter; other code asks for one `Query.In` a World. A term is a Component by its own type to read it, or `Mut`, `Opt`, `With`, `Without` or `Changed` of one.

Used in: Benchmark, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson, TidalStation.

- `Query Rows`: The same rows a Chunk at a time, for code that reads columns itself.
- `static Query<T1, T2> In(World world)`: A Query of its own over `world`. Keep it when it is asked again: finding the Archetypes is what it costs.
- `bool Any()`: Whether any Entity matches now.
- `int Count()`: How many rows there are now.
- `bool Has(Entity entity)`: Whether the Entity is one of those that match now.
- `bool TryGet(Entity entity, out T1 value1, out T2 value2)`: The terms of `entity`; false when it is not one of this Query's. Then do not use the terms: they are zeros and not the defaults of their Components, and a zeroed Entity field names the first Entity of the World.
- `bool TryFirst(out T1 value1, out T2 value2)`: The terms of the first row, for what a World has one of; false when it has none, and then the terms are not to be used, as with `Query.TryGet`.
- `Enumerator GetEnumerator()`

## Query\<T1>

`struct Query<T1> : ISystemParam<Query<T1>>`

The Entities that have the Components of every term. A System takes it as a parameter; other code asks for one `Query.In` a World. A term is a Component by its own type to read it, or `Mut`, `Opt`, `With`, `Without` or `Changed` of one.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, NightWatch, Orrery, PhysicsPile, Platformer, Swarm, ThirdPerson, TidalStation.

- `Query Rows`: The same rows a Chunk at a time, for code that reads columns itself.
- `static Query<T1> In(World world)`: A Query of its own over `world`. Keep it when it is asked again: finding the Archetypes is what it costs.
- `bool Any()`: Whether any Entity matches now.
- `int Count()`: How many rows there are now.
- `bool Has(Entity entity)`: Whether the Entity is one of those that match now.
- `bool TryGet(Entity entity, out T1 value1)`: The terms of `entity`; false when it is not one of this Query's. Then do not use the terms: they are zeros and not the defaults of their Components, and a zeroed Entity field names the first Entity of the World.
- `bool TryFirst(out T1 value1)`: The terms of the first row, for what a World has one of; false when it has none, and then the terms are not to be used, as with `Query.TryGet`.
- `Enumerator GetEnumerator()`

## ResMut\<T>

`struct ResMut<T> : ISystemParam<ResMut<T>>`

A Resource that a System writes.

Used in: Benchmark, FeatureGallery, LakeLights, PhysicsPile, StarCatch, Swarm.

- `T Value`: The Resource; setting it replaces it, and reading it throws while nothing has been inserted.

## ResOpt\<T>

`struct ResOpt<T> : ISystemParam<ResOpt<T>>`

A Resource that may not have been inserted, or that no Plugin of the App registers.

Used in: Benchmark, PhysicsPile.

- `T? Value`: The Resource, or null when nobody inserted it or no Plugin of the game registers it.

## ResourceDefinition

`class ResourceDefinition : IDefinedEntry`

Definition of a global singleton ECS Resource (POD in aligned unmanaged memory, or App-thread Object).

Used in: Benchmark, CliffGate, Crowd, LakeLights, LanternTrail, Orrery, PhysicsPile, Swarm, TidalStation.

- `static RegistryKind<ResourceDefinition> Kind`
- `string Id`
- `int Version`
- `ComponentSchema Schema`
- `bool IsObject`
- `bool IsState`
- `bool ThreadSafe`
- `IValueSerializer? Serializer`
- `void Apply(IAppBuilder app)`
- `static ResourceDefinition Define(string id, ComponentSchema schema, int version = 1, bool state = true)`
- `static ResourceDefinition<T> Define<T>(string id, ComponentSchema schema, int version = 1, bool state = true, ReadRow<T>? readRow = null, WriteRow<T>? writeRow = null)`: A Resource read as a `T`. Without `readRow` and `writeRow` its fields have to lie as the schema's do.
- `static ResourceDefinition<T> DefineObject<T>(string id, int version = 1, bool state = true, IValueSerializer? serializer = null, bool threadSafe = false)`: A Resource that holds an object of the game, and nothing until someone inserts it.

## ResourceDefinition\<T>

`class ResourceDefinition<T> : ResourceDefinition`

A `ResourceDefinition` that knows the type it holds: a plain value kept in the World's words, or an object.

Used in: Benchmark, CliffGate, Crowd, LakeLights, LanternTrail, Orrery, PhysicsPile, Swarm, TidalStation.

## RgbaImage

`record RgbaImage : IEquatable<RgbaImage>`

8-bit straight-alpha RGBA pixels, row by row from the top (`Width * Height * 4` bytes).

Used in: LanternTrail.

- `RgbaImage(int Width, int Height, byte[] Pixels)`: 8-bit straight-alpha RGBA pixels, row by row from the top (`Width * Height * 4` bytes).
- `int Width`
- `int Height`
- `byte[] Pixels`

## Rng

`struct Rng : ISystemParam<Rng>`

The random numbers of the game, as a parameter of a System. The seed that the game starts with decides them, so a recording plays the same way again. Systems that take it run one after the other.

Used in: FirstPerson, LakeLights, StarCatch, ThirdPerson.

- `float Next()`: A number from 0 up to 1, and never 1 itself.
- `float Range(float min, float max)`: A number from `min` up to `max`, and never `max` itself when it is the greater one.

## Row\<T1, T2>

`struct Row<T1, T2>`

One row of a typed Query: its Entity and the value of each term, in the order of the terms.

Used in: DawnCloister.

- `Row(Entity entity, T1 item1, T2 item2)`: One row of a typed Query: its Entity and the value of each term, in the order of the terms.
- `Entity Entity`
- `T1 Item1`
- `T2 Item2`
- `void Deconstruct(out T1 value1, out T2 value2)` and 1 more

## Row\<T1>

`struct Row<T1>`

One row of a typed Query: its Entity and the value of each term, in the order of the terms.

Used in: Orrery, PhysicsPile.

- `Row(Entity entity, T1 item1)`: One row of a typed Query: its Entity and the value of each term, in the order of the terms.
- `Entity Entity`
- `T1 Item1`
- `void Deconstruct(out Entity owner, out T1 value1)`

## SaveSlot\<T>

`record SaveSlot<T> : IEquatable<SaveSlot<T>>`

What a `SaveStore` holds in one slot.

Used in: LanternTrail, TidalStation.

- `SaveSlot(int Version, double SavedAt, T Data)`: What a `SaveStore` holds in one slot.
- `int Version`: The version of the save format, which is that of the store: older data has been migrated.
- `double SavedAt`: When it was saved: milliseconds since the start of 1970 in UTC, or the time of the clock that the store was given.
- `T Data`: What the game saved.

## SaveStore\<T>

`class SaveStore<T>`

Saves of the game by the name of a slot, with a version so that a later release still reads them.

Used in: LanternTrail, TidalStation.

- `SaveStore(HostStorage storage, string namespace, int version, Func<T, JsonNode?> serialize, Func<JsonNode?, T> deserialize, Func<int, JsonNode?, T>? migrate = null, Func<double>? now = null)`
- `ValueTask<SaveSlot<T>> SaveAsync(string slot, T data, CancellationToken cancellationToken = default(CancellationToken))`: Writes the slot and keeps what was there for `SaveStore.RestorePreviousAsync`; throws a `SaveSlotException` rather than overwrite a slot that cannot be read, comes from a newer release, or changed during the save.
- `ValueTask<SaveSlot<T>> ResetAsync(string slot, T data, CancellationToken cancellationToken = default(CancellationToken))`: Explicitly replace a slot, even if unreadable or created by a newer client.
- `ValueTask<SaveSlot<T>?> LoadAsync(string slot, CancellationToken cancellationToken = default(CancellationToken))`: What is in the slot, or null when nothing is; throws a `SaveSlotException` when it cannot be read, comes from a newer release, or is older and there is no migration.
- `ValueTask<SaveSlot<T>?> RestorePreviousAsync(string slot, CancellationToken cancellationToken = default(CancellationToken))`: Restore the last readable version, if present. An upgrade still requires a compatible reader.
- `ValueTask RemoveAsync(string slot, CancellationToken cancellationToken = default(CancellationToken))`
- `ValueTask<IReadOnlyList<string>> ListSlotsAsync(CancellationToken cancellationToken = default(CancellationToken))`

## SceneCodec

`static class SceneCodec`

Scene saving, atomic loading, canonical TOML/JSON parsing, world detail, diffing, and SceneInstance spawning.

Used in: Benchmark, FeatureGallery.

- `string SpawnSceneInstancesSystemId = "icicle.spawnSceneInstances"`
- `SceneDocument ForBuild(SceneDocument saved, IRegistry registry)`: The Scene of `saved` for a build of the same App: without the Resources of Plugins that are off in it. These hold the settings of such a Plugin, which go with it; a Component of one stays, and keeps the Scene from loading.
- `SystemDefinition SpawnSceneInstancesSystem`: Exclusive `First` system spawning/reloading `SceneComponents.SceneInstance` subtrees after `icicle.applyAssetLoads` (and before `icicle.input.drain`). A failed reload or release keeps the existing spawned subtree intact.
- `SceneInstanceState? GetSceneInstanceState(World world, Entity root)`
- `JsonObject ParseRaw(string text)`: Parses a Scene from either TOML (with optional leading `id = "..."`) or JSON text.
- `SceneDocument ParseScene(string text)`
- `SavedScene SaveScene(App app)`: Saves the World of an App that may be running, from any thread, as one turn on it. For an Edit App that is without the Resources it still has as it started with them, so that the game goes by its own options, code and saves.
- `SavedScene SaveScene(World world)`: Saves all covered Entities and state Resources into an `icicle.scene@1` document.
- `int MaxVariantDepth = 32`: Maximum inheritance depth allowed for Scene Variant `base` chains.
- `ResolvedSceneDocument ResolveSceneDocument(World world, JsonObject raw, uint? selfHandle = null)`: Deterministically resolves a Scene or Scene Variant (`base` + `overrides` + extra `entities`/`resources`) with cycle detection and depth bounding. Returns `SceneResolveStatus.NotReady` when any ancestor `base` is still loading, or a nested Scene its `overrides` fold into is.
- `PreparedScenePlan PrepareScenePlan(World world, JsonObject scene, SceneLoadMode mode = Additive, Entity? under = null)`: Phase 1 of Scene loading: resolves Scene Variants, validates schemas/versions/references/cycles, and computes a parent-before-child topological spawn order without mutating `world`.
- `IReadOnlyList<Entity> LoadScene(World world, SceneDocument scene, SceneLoadMode mode = Additive, Entity? under = null)`
- `IReadOnlyList<Entity> LoadScene(World world, JsonObject scene, SceneLoadMode mode = Additive, Entity? under = null)`: Validates the entire Scene before mutating `world`. `SceneLoadMode.Replace` despawns existing entities first; `SceneLoadMode.Additive` keeps them and rejects colliding SceneIds.
- `JsonObject SceneJsonSchema(IRegistry registry)`: Produces the JSON Schema 2020-12 for `icicle.scene@1` under `registry`.
- `string SceneText(SceneDocument scene, IRegistry registry)`: Formats a Scene as canonical TOML 1.0 text guided by the Registry's Scene schema.
- `string SceneText(JsonObject scene, IRegistry registry)`
- `WorldDetail GetWorldDetail(World world, Func<uint, string>? assetRefResolver = null)`: Produces canonical-order entity/resource details matching `WorldHasher.Compute`.
- `IReadOnlyList<WorldDifference> DiffWorlds(WorldDetail before, WorldDetail after)`: Computes field-level structural differences between two `WorldDetail` snapshots.

## SceneInstance

`struct SceneInstance`

Spawns the referenced `icicle.scene` asset as a derived child subtree.

Used in: Benchmark, Crowd.

- `AssetHandle Scene`: The Scene to spawn. A different one replaces the children, and none removes them.

## SceneLoadMode

`enum SceneLoadMode`

What happens to the Entities that are there when a Scene is loaded.

Used in: Benchmark, FeatureGallery.

- `Replace`: They are all removed first.
- `Additive`: They stay; loading fails when the Scene has an id that one of them has.

## SceneTransition

`class SceneTransition : IGoesBack, IDisposable`

Changes from one level to the next, and keeps the old one until the new one is loaded: call `SceneTransition.Request` once, then `SceneTransition.Update` in every Step. In a game that goes back, keep it in an Object Resource that `IGoesBack` and gives this along.

Used in: LanternTrail.

- `SceneTransition(World world)`: Changes from one level to the next, and keeps the old one until the new one is loaded: call `SceneTransition.Request` once, then `SceneTransition.Update` in every Step. In a game that goes back, keep it in an Object Resource that `IGoesBack` and gives this along.
- `SceneTransitionState State`: Whether a level plays, the next one is loading, or that failed.
- `string? Error`
- `IReadOnlyList<Entity> Entities`: The Entities of the level that plays; empty before the first one.
- `int ReadyCount`
- `int TotalCount`
- `void Request(string reference)`: Starts to load a level, given as its Asset Path or Asset Id, in place of one that is still loading; a level that cannot be found shows as `SceneTransitionState.Failed`.
- `void Cancel()`: Gives up the level that is loading and keeps the one that plays.
- `void Update(Func<IReadOnlyList<Entity>, bool>? accept = null)`: Optionally inspect the candidate before retiring the old level. Returning false discards the candidate.
- `void Dispose()`: Removes the level and lets go of its Assets.

## SceneTransitionState

`enum SceneTransitionState`

What a `SceneTransition` does: nothing yet, loading the next level, playing one, or failed for `SceneTransition.Error`.

Used in: LanternTrail.

- `Empty`
- `Loading`
- `Active`
- `Failed`

## ScreenColor

`record struct ScreenColor : IEquatable<ScreenColor>`

The color of a line on the screen: red, green and blue from 0 to 1.

Used in: Benchmark, DawnCloister, FeatureGallery, NightWatch, PhysicsPile, Swarm.

- `ScreenColor(float R, float G, float B)`: The color of a line on the screen: red, green and blue from 0 to 1.
- `float R`
- `float G`
- `float B`
- `static ScreenColor White`

## ScreenPrinter

`abstract class ScreenPrinter : ISystemParam<ScreenPrinter>`

Writes lines of text over the game, for a System that takes it as a parameter.

Used in: Benchmark, Crowd, DawnCloister, FeatureGallery, FirstPerson, NightWatch, Orrery, PhysicsPile, Platformer, Swarm, ThirdPerson.

- `void Print(string text, string? key = null, double? seconds = 2, ScreenColor? color = null, string? window = null)`: Shows a line of text over the game.
- `void Clear(string? key = null)`: Takes away the line of `key`, or every line.

## SimMath

`static class SimMath`

Sines, powers, interpolation and rotations that give the same bits on every machine: what writes the World uses these, so that its World Hash is the same everywhere. `Math` and `MathF` ask the C library of the system for them, and `Vector3.Lerp`, `Quaternion.Slerp` or a `Matrix4x4` round differently on a processor with a fused multiply-add. That is no harm to what is only drawn or heard. `+ - * /`, square roots, rounding, `Vector3.Dot`, `Cross` and `Normalize`, products of quaternions and `Vector3.Transform` with a quaternion are the same everywhere.

Used in: Benchmark, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson, TidalStation.

- `double Sin(double x)` and 1 more: The sine of an angle in radians.
- `double Cos(double x)` and 1 more: The cosine of an angle in radians.
- `<tuple> SinCos(double x)` and 1 more: The sine and the cosine of an angle in radians, for less than one after the other.
- `double Tan(double x)` and 1 more: The tangent of an angle in radians.
- `double Asin(double x)` and 1 more: The angle whose sine is `x`, from -pi/2 to pi/2.
- `double Acos(double x)` and 1 more: The angle whose cosine is `x`, from 0 to pi.
- `double Atan(double x)` and 1 more: The angle whose tangent is `x`, from -pi/2 to pi/2.
- `double Atan2(double y, double x)` and 1 more: The angle of the point (`x`, `y`) from the X axis, from -pi to pi.
- `double Exp(double x)` and 1 more: e to the power of `x`.
- `double Log(double x)` and 1 more: The natural logarithm.
- `double Pow(double x, double y)` and 1 more: `x` to the power of `y`; exact where multiplying is, so 2 to the power of 10 is 1024.
- `double Lerp(double a, double b, double t)` and 4 more: From `a` at 0 to `b` at 1, both exactly; outside of that it goes on.
- `Quaternion Slerp(Quaternion a, Quaternion b, float t)`: The shorter way from one unit quaternion to the other, at an even speed.
- `Quaternion AxisAngle(Vector3 axis, float angle)`: The turn by `angle` about `axis`, whose length is 1.
- `Quaternion YawPitchRoll(float yaw, float pitch, float roll)`: First the turn by `roll` about Z, then by `pitch` about X, then by `yaw` about Y.
- `Quaternion LookAt(Vector3 from, Vector3 to, Vector3 up)`: The turn of something at `from` whose front, -Z, looks at `to`. Not a number where the two are one point.

## SkinnedMesh

`struct SkinnedMesh`

Draws the Mesh of this Entity bent by the Joints of a Skeleton, which also place it: its own Transform does not move it.

Used in: Benchmark, Crowd.

- `Entity Skeleton`: The Entity with the `Skeleton` whose Joints bend the Mesh.

## StateTreeEvent

`struct StateTreeEvent`

Something that happened to an Entity, for its tree to act on. One that no transition waits for now is forgotten.

Used in: NightWatch.

- `Entity Entity`: The Entity whose State Tree gets the event.
- `FixedString32 Name`: Name of the event, which a transition waits for with `on`; at most 32 bytes.

## StateTreePlugin

`static class StateTreePlugin`

Runs the `StateTree` of every Entity that has one.

Used in: NightWatch.

- `string StepSystemId = "icicle.stateTree.step"`: The System of `CoreSchedules.Update` that moves every State Tree on: what the trees look at is written before it, and what they decide is read after it.
- `ComponentDefinition<StateTreeAgent> Component`
- `MessageDefinition<StateTreeEvent> Event`
- `PluginDefinition Instance`: Runs State Trees; a Project turns it on with `[plugins."icicle.stateTree"]` in `project.icicle`.
- `IReadOnlyList<string> ActiveStates(World world, Entity entity)`: The names of the active states of `entity`, outermost first; none before its tree has started.

## SubScenePhase

`enum SubScenePhase`

Where a Sub-Scene is in World Streaming; `SubSceneLifecycle.WireName` gives its `icicle.SubSceneState` string.

Used in: FeatureGallery.

- `Unloaded`: Not there: no source is near, or it waits for others to be read.
- `Loading`: The Scene is being read.
- `Spawning`: Its Entities are being spawned, so many in each Step.
- `Loaded`: All its Entities are there.
- `Unloading`: Its Entities are being despawned, so many in each Step.
- `Failed`: It could not be read or spawned; it tries again after a source has left and come back, or when the Scene changes.

## SubSceneState

`struct SubSceneState`

How far the `SubScene` of this Entity is loaded. World Streaming writes it, and a Game only reads it.

Used in: FeatureGallery.

- `SubScenePhase State`: Whether the Scene is away, on its way in, there, on its way out, or could not be loaded.
- `uint SceneHandle`: Asset handle of the Scene while it is in use; 0 when unloaded.
- `uint SpawnedEntities`: Entities of the Scene that exist so far; while unloading, those still to be despawned.
- `uint TotalEntities`: Entities that the Scene has in all; 0 until it has been read.
- `float Distance`: Distance from the surface of the Volume to the nearest source, divided by its RadiusScale and negative inside. The largest number there is when no source counts.

## SystemDefinition

`class SystemDefinition : IDefinedEntry`

An executable ECS System with declared parameter access and optional Schedule placement.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson, TidalStation.

- `static RegistryKind<SystemDefinition> Kind`
- `string Id`
- `IReadOnlyDictionary<string, SystemParam> Params`
- `Action<SystemContext> Run`
- `Action<SystemContext, IReadOnlyList<QuerySlice>>? RunSlices`
- `bool Pinned`
- `EditPolicy? Edit`
- `string? ParallelParam`
- `int? SlicePartitions`
- `string? Schedule`
- `SystemPlacementOptions? Placement`
- `SystemDefinition MayLack(params IReadOnlyList<IIdentified> definitions)`: This System, for an App in which no Plugin may register `definitions` either: there its Queries of such a Component match nothing. Without this, an App with a System that names what nobody registers is not built.
- `void Apply(IAppBuilder app)`
- `static SystemDefinition Define(string id, Action<SystemContext> run, Dictionary<string, SystemParam>? paramsMap = null, Action<SystemContext, IReadOnlyList<QuerySlice>>? runSlices = null, bool pinned = false, EditPolicy? edit = null, string? on = null, IReadOnlyList<string>? in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null)`
- `static SystemDefinition Define<T1>(string id, Action<T1> run, string? on = null, IReadOnlyList<string>? in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)` and 9 more: A System whose body names what it reads and writes by the types of its parameters: a Resource by its own type, or `ResMut`, `ResOpt`, a `Query`, `Commands`, `MessageReader`, `MessageWriter`, `Added`, `Removed`, `Hierarchy`, `SystemLogger`, `ScreenPrinter`, or the whole `World`, which keeps every other System from running beside it.

## TileArea

`record struct TileArea : IEquatable<TileArea>`

A rectangle of cells of a `TileMap`, such as those near the camera.

Used in: Platformer.

- `TileArea(int X, int Y, int Width, int Height)`: A rectangle of cells of a `TileMap`, such as those near the camera.
- `int X`: Its leftmost column.
- `int Y`: Its lowest row: rows count upwards.
- `int Width`: How many columns it has.
- `int Height`: How many rows it has.

## TileMap

`class TileMap`

Finite orthogonal map with sparse, immutable layers. Zero is empty.

Used in: Platformer.

- `static AssetKindDefinition Kind`
- `uint TileSetHandle`: The Asset handle of the Tile Set that the map is painted with; 0 when it names none, or when code made the map.
- `int Width`: How many columns the map has.
- `int Height`: How many rows the map has.
- `IReadOnlyList<string> Layers`
- `string? TileSetRef`
- `IReadOnlyDictionary<TileChunkKey, TileChunk> Chunks`
- `TileMap(int width, int height, IEnumerable<string> layers, string? tileSetRef = null)`
- `int this[int layer, int x, int y]`
- `IEnumerable<int> Missing(TileSet tiles)`
- `IEnumerable<TileChunk> Visible(TileArea view)`
- `TileMap Paint(int layer, TileArea area, int id)`
- `TileMap Fill(int layer, int x, int y, int id, int maxCells = 1048576)`
- `JsonObject ToJson()`
- `static TileMap Parse(JsonObject doc)`

## TileSet

`class TileSet`

The tiles that a `TileMap` is painted with: for each the part of one texture that it shows, and whether it is solid.

Used in: Platformer.

- `static AssetKindDefinition Kind`
- `uint TextureHandle`: The Asset handle of the texture, which comes with a Tile Set that was loaded; code that makes one gives it.
- `string Texture`
- `IReadOnlyDictionary<int, Tile> Tiles`
- `TileSet(string texture, IEnumerable<Tile> tiles, uint textureHandle = 0)`
- `JsonObject ToJson()`
- `static TileSet Parse(JsonObject doc)`

## TimeData

`record struct TimeData : IResource<TimeData>, IEquatable<TimeData>`

The value of `icicle.Time`: the delta of the running schedule and the elapsed time, in seconds, and how many Play Steps have ended.

Used in: Benchmark, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson.

- `TimeData(float Dt, float Elapsed, uint Frame)`: The value of `icicle.Time`: the delta of the running schedule and the elapsed time, in seconds, and how many Play Steps have ended.
- `float Dt`: Seconds that the running Schedule moves the game on: the time since the last Step times `GameClock.Scale`, or the fixed timestep in FixedUpdate.
- `float Elapsed`: Seconds the game has run, without pauses.
- `uint Frame`: How many Steps the game has run: 0 in the first.

## TouchInputEvent

`record TouchInputEvent : HostInputEvent, IEquatable<TouchInputEvent>`

A finger touched the screen, moved on it or left it; phones and browsers send it, the desktop does not.

Used in: TidalStation.

- `TouchInputEvent(string Window, TouchPhase Phase, int TouchId, double X, double Y)`: A finger touched the screen, moved on it or left it; phones and browsers send it, the desktop does not.
- `TouchPhase Phase`: What the finger did.
- `int TouchId`: The number of the finger, the same from its `TouchPhase.Start` to its `TouchPhase.End`.
- `double X`: Pixels from the left edge of the window.
- `double Y`: Pixels from the top edge of the window.

## TouchPhase

`enum TouchPhase`

What a finger on the screen did.

Used in: TidalStation.

- `Start`
- `Move`
- `End`
- `Cancel`: The system took the touch away, as when the window loses focus.

## Transform

`record struct Transform : IEquatable<Transform>`

Where an Entity is, how it is turned and how large it is, relative to its parent.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, Template2D, Template3D, ThirdPerson, TidalStation.

- `Vector3 Translation`: Position relative to the parent, or in the world without one.
- `Quaternion Rotation`: Rotation relative to the parent, or in the world without one, as a unit quaternion in the order X, Y, Z, W.
- `Vector3 Scale`: Size factor along each of its own axes, which its children take over; a negative value mirrors.
- `Transform(Vector3 translation)` and 2 more

## TransformMath

`static class TransformMath`

Double-precision affine transform math, SIMD 4-wide root propagation, Shepperd quaternion decomposition, and local subtree recomputation.

Used in: TidalStation.

- `Quaternion MultiplyRotations(in Quaternion a, in Quaternion b)`: Composes unit quaternions [x, y, z, w], applying `b` followed by `a`.
- `Transform Transform2D(float x, float y, float angle = 0, float sx = 1, float sy = 1)`: Creates a Transform in the XY plane rotated by `angle` radians about Z.
- `float Angle2D(in Quaternion rotation)`: Extracts rotation about Z in [-pi, pi] from a unit quaternion [x, y, z, w].
- `float[] GlobalMatrix(in Transform transform, ReadOnlySpan<float> parent = default(ReadOnlySpan<float>))`: Computes a row-major 3x4 affine global matrix in deterministic IEEE-754 float precision (no FMA).
- `float[] CurrentGlobalMatrix(World world, Entity entity)`: Where `entity` is now: its Transform under the Transforms of its parents. That is right between Steps too, when a spawn or a write has not reached GlobalTransform yet. An Entity without a Transform is where its GlobalTransform says.
- `ReadOnlySpan<float> CurrentGlobalMatrix(Hierarchy hierarchy, Entity entity, ReadOnlySpan<float> propagated)`: The same for a loop over rows, without walking the parents: what `propagated`, the matrix in the row's GlobalTransform, says. Only for an Entity that propagation has not reached yet is it `TransformMath.CurrentGlobalMatrix`. A Rigid Body between two Physics Steps is where interpolation shows it.
- `Optional<Transform> TransformUnder(ReadOnlySpan<float> world, ReadOnlySpan<float> parent = default(ReadOnlySpan<float>), Vector3? scaleSigns = null)`: Decomposes a row-major 3x4 world matrix under an optional parent via Shepperd's method. Drops shear and returns `Optional.None` when either matrix has `|det| < 1e-12`, an axis is shorter than `1e-12`, the basis yields no rotation (an infinite axis, for instance), or the translation or scale is not a finite float. By default the scale is positive and a reflection is encoded as negative `Scale.X`. With `scaleSigns` (typically the Transform's current local scale) the scale takes those component signs, negating X when they disagree with the matrix handedness.
- `void PlaceRootsSimd(float* transforms, float* globals, int count)`: Computes `count` root GlobalTransform 3x4 matrices directly from XOR-masked Transform columns (12 floats/row), using deterministic non-FMA IEEE-754 float SIMD (8-wide `Vector256` when hardware-accelerated, 4-wide `Vector128`, scalar tail).
- `void PlaceSubtree(Entity root, Query nodes, Hierarchy hierarchy, ReadOnlySpan<float> parent = default(ReadOnlySpan<float>))`: Recomputes GlobalTransforms of `root` and all descendants without per-node heap allocations. Thread-safe via thread-static scratch buffers and intrusive sibling links.

## TransformPlugin

`static class TransformPlugin`

Registers Transform, GlobalTransform, the `icicle.transform`, `icicle.pose` and `icicle.view` sets, and sliced propagation.

Used in: FeatureGallery.

- `string TransformSetId = "icicle.transform"`: The Systems of `CoreSchedules.PostUpdate` that work out `GlobalTransform`: a System that sets a `Transform` runs before it, one that reads places in the world after it.
- `string PoseSetId = "icicle.pose"`: The Systems of `CoreSchedules.PostUpdate` that bend Joints once the places in the world are known, such as IK and springs: a System that reads the final pose runs after it.
- `string ViewSetId = "icicle.view"`: The Systems of `CoreSchedules.PostUpdate` that lay something over the place of a Camera in the world, such as a shot of a cutscene: a System that asks where the picture is taken from runs after it.
- `string EndPreviewSetId = "icicle.endPreview"`
- `string GenerateSetId = "icicle.generate"`
- `string PropagateSystemId = "icicle.transform.propagate"`
- `SystemSetDefinition TransformSet`
- `SystemSetDefinition PoseSet`
- `SystemSetDefinition ViewSet`
- `SystemSetDefinition EndPreviewSet`: Systems of First that take a preview off the World, before others read what it had written.
- `SystemSetDefinition GenerateSet`: Systems of First that make and remove Entities for another one, such as the trees of a ground, before others read which came and went.
- `SystemDefinition PropagateSystem`
- `PluginDefinition Instance`

## UpscaleQuality

`enum UpscaleQuality`

How much smaller than the window the 3D picture is drawn before it is scaled up; most ways of scaling use the shares given here.

Used in: Benchmark.

- `NativeAA`: At full size: only the edges get smoother.
- `UltraQuality`: 1/1.3 of the width and height.
- `Quality`: 1/1.5 of the width and height.
- `Balanced`: 1/1.7 of the width and height.
- `Performance`: Half the width and height.
- `UltraPerformance`: A third of the width and height.

## Volume

`struct Volume`

A region of space around the Entity, in which the other Components on it that need one act, such as a `TriggerVolume` or fog.

Used in: DawnCloister.

- `VolumeShape Shape`: The form of the region, with a capsule along Y. It turns and scales with the Transform.
- `Vector3 HalfExtents`: Half the size of a box along each of its axes.
- `float Radius`: Radius of a sphere or capsule.
- `float HalfHeight`: Half the height of the straight part of a capsule, without its round ends.
- `int Priority`: Where Volumes overlap, higher ones are applied later and so win over lower ones.
- `float BlendRadius`: How far outside the shape the effect fades out; 0 ends it at the surface. Triggers, blockers and streaming take the shape alone.
- `float Weight`: Strength of the effect inside, from 0 to 1, on settings, sound, fog and physics. Triggers, blockers and streaming do not look at it.
- `uint Channel`: Bits that a `StreamingSource` picks a `SubScene` by, and that the Messages of a `TriggerVolume` carry.
- `VolumeFlags Flags`: `VolumeFlags.Enabled` switches the Volume on; `VolumeFlags.Unbound` lets it reach everywhere instead of filling its shape, which a `BlockingVolume` cannot.
- `readonly bool IsEnabled`
- `readonly bool IsUnbound`

## WindowFocus

`record struct WindowFocus : IEquatable<WindowFocus>`

Whether the player is at a window, and what changed about that in this Step.

Used in: LanternTrail, TidalStation.

- `WindowFocus(bool Focused, bool Background = false, bool LostFocus = false, bool RegainedFocus = false, bool EnteredBackground = false)`: Whether the player is at a window, and what changed about that in this Step.
- `bool Focused`: Whether the keys of the player go to this window.
- `bool Background`: Whether the game is out of sight, as in a hidden browser tab or after the player left the app on a phone.
- `bool LostFocus`: True only in the Step in which the window lost focus: the moment to pause.
- `bool RegainedFocus`: True only in the Step in which the window got focus back.
- `bool EnteredBackground`: True only in the Step in which the game went out of sight.

## With\<T>

`struct With<T> : IQueryTerm<With<T>>`

Keeps the rows that have a `T`, without reading it.

Used in: Benchmark, Crowd, DawnCloister, FirstPerson, LakeLights, NightWatch, Orrery, Platformer, StarCatch, Swarm, TidalStation.

## Without\<T>

`struct Without<T> : IQueryTerm<Without<T>>`

Leaves out the rows that have a `T`.

Used in: Benchmark, Crowd, DawnCloister, Orrery.

## World

`class World : Hierarchy, IDisposable, ISystemParam<World>`

Live storage of Entities, aligned SoA Chunks, Hierarchy links, Resources, and Messages.

Used in: Benchmark, CliffGate, Crowd, DawnCloister, FeatureGallery, FirstPerson, LakeLights, LanternTrail, NightWatch, Orrery, PhysicsPile, Platformer, StarCatch, Swarm, ThirdPerson, TidalStation.

- `T Get<T>(Entity entity)`: The `T` of `entity`, which has to have one.
- `bool TryGet<T>(Entity entity, out T value)`: Reads the `T` of `entity`; false when the Entity is gone or has none, and then the value is zeros and not to be used.
- `void Set<T>(Entity entity, in T value)`: Writes the `T` of `entity`, which gains one when it has none.
- `bool Has<T>(Entity entity)`
- `void Remove<T>(Entity entity)`
- `T Resource<T>()`: The Resource of type `T`, which has to have been inserted.
- `void SetResource<T>(in T value)`: Replaces the Resource of type `T`, or inserts it.
- `void Send<T>(in T message)`: Sends a Message, as a System with a `MessageWriter` does.
- `World(IRegistry registry, WorldOptions? options = null)`
- `IRegistry Registry`
- `MessageStore Messages`
- `IReadOnlyList<Archetype> Archetypes`
- `int AliveEntityCount`
- `uint Tick`
- `int Revision`
- `int Structure`: Advances whenever an archetype is created or any chunk gains or loses a row.
- `Action<StructuralChangeKind, Entity, IReadOnlyList<ComponentDefinition>>? Observe`: Optional hook notified on every structural mutation (for change feeds / tooling).
- `bool Alive(Entity entity)`: Whether the Entity still exists; false for `Entity.None` and for one that `Commands` has yet to spawn.
- `bool Has(Entity entity, ComponentDefinition component)`: Whether `entity` is alive and has `component`.
- `Entity? FindBySceneId(string sceneId)`: The Entity that has this id in a Scene file, the last one spawned when there are several, or null.
- `IEnumerable<string> SceneIdKeys`
- `Entity Spawn(params ComponentInit[] components)`: Makes an Entity at once with these Components and those that they require; most Systems take `Commands` for that.
- `Entity Spawn<T>(ComponentDefinition<T> component, in T value)`: Zero-boxing spawn overload for a single strongly-typed unmanaged POD Component.
- `bool TryGet<T>(Entity entity, ComponentDefinition<T> component, out T value)`: Reads a strongly-typed unmanaged Component without boxing; returns false when dead or absent.
- `void Set<T>(Entity entity, ComponentDefinition<T> component, in T value)`: Writes (or inserts and writes) a strongly-typed unmanaged Component without boxing.
- `void Insert(Entity entity, ComponentInit init)` and 1 more
- `void Remove(Entity entity, ComponentDefinition component)`: Does nothing when the Entity has no such Component, and throws when another one that it has requires it.
- `void Despawn(Entity entity)`: Removes the Entity and everything below it at once; throws when it is already gone.
- `void Reorder(Entity entity, Entity? before = null)`
- `IReadOnlyList<Entity> Roots()`
- `Dictionary<string, object?>? Get(Entity entity, ComponentDefinition component)`
- `T? GetObject<T>(Entity entity, ComponentDefinition component)`
- `void InsertResource(ResourceDefinition resource, IReadOnlyDictionary<string, object?>? values = null)` and 1 more
- `void InsertObjectResource<T>(ResourceDefinition resource, T value)` and 1 more
- `Dictionary<string, object?> GetResource(ResourceDefinition resource)` and 1 more
- `T? GetObjectResource<T>(ResourceDefinition resource)`
- `T? FindObjectResource<T>(ResourceDefinition resource)`: The Object Resource, or `null` when this World does not register it or nobody inserted it.
- `void SetResource<T>(ResourceDefinition<T> resource, in T value)`
- `T? GetObjectResource<T>(ResourceDefinition<T> resource)`: The object that the Resource holds, or null while nothing has been inserted; throws when no Plugin of the game registers the Resource.
- `Span<uint> GetResourceWords(ResourceDefinition resource)`
- `Query Query(QuerySpec spec)`
- `void Dispose()`
- `WorldImage? Shown`: The image that `World.Show` put in the place of the present content, or null.
- `int Replacements`: How often other content took the place of all there was, without a Lifecycle Message or a newer change tick. Who keeps anything per Entity outside the World starts over when this moves.
- `WorldImage Capture(WorldImage? previous = null)`: An image of the content as it is now. What is equal in `previous`, compared byte by byte, is shared with it.
- `void Show(WorldImage image)`: Puts `image` in the place of the content until `World.Return`. No Lifecycle Message is written, and the change ticks are those of the image. What is written meanwhile is lost.
- `void Return()`: Puts the content back that `World.Show` first replaced, bit for bit. Does nothing when nothing is shown.

## WorldStreamingPlugin

`static class WorldStreamingPlugin`

Registers Sub-Scene streaming components, config/runtime resources, budgeted streaming system, and `scene.streaming_*` RPCs.

Used in: FeatureGallery.

- `string UpdateSystemId = "icicle.streaming.update"`: The System of `CoreSchedules.PostUpdate` that loads the Sub-Scenes near a `StreamingSource`, or near the Camera when there is none, and removes the others.
- `SystemDefinition UpdateSystem`
- `InspectionMethodDefinition StreamingStatusMethod`
- `InspectionMethodDefinition StreamingPinMethod`
- `PluginDefinition Instance`
