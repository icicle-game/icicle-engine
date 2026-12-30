# Optional plugins chosen in `project.icicle`: findings and recommendation

Source read: clean checkout of main, commit c431b063. Nothing was built or run. Paths are relative to `IcicleEngine/Src/` unless they start with `docs/`, `Templates/`, `Examples/` or `Tests/`.

Marks: **[V]** verified by reading the source or an official page. **[I]** inferred from what was read, not tried. **[N]** looked for, not found.

---

## 0. What to know first

1. **Two decision records reject this today.** `docs/adr/0050-...md:26` refuses a plugin list in the Project Manifest ("the Game's Plugin is the only source"). `docs/adr/0087-...md:30` refuses ticking modules in `project.icicle` ("a forgotten tick is an error seen only after publishing"). The owner's request reverses both, so a new ADR is needed. The reason in 0087 goes away if the same list also applies in the Editor and `icicle run`: a missing tick then shows at once. [V]/[I]
2. **`publish` does not use compiled references.** It searches the *text* of `.cs`, `.scene`, `.statetree` and `.logic` files for words such as `"RigidBody"` (`Icicle.Cli/Publish.cs:363-423`, word lists at `:147-190`). [V]
3. **A static catalog already exists.** `Icicle.Cli/CliEnginePlugins.cs:20-37` has 13 rows: the Plugin object, its C# expression as text, and a "carry it?" rule. `publish` writes these expressions into the generated `Program.cs` (`:53-62`). This is the "name to static C# expression" map the question asks for. [V]
4. **Tools and published games differ today.** Every tool App gets all 13 rows (`CliEnginePlugins.cs:40`, `CliApp.cs:39,46-47`). A published game gets only the detected ones. So an Empty project in the Editor still starts Jolt (`Icicle.Physics.Jolt/JoltPhysicsBackend.cs:74-88`). [V] How long that takes was not measured.
5. **Navigation, state trees, logic graphs and input actions are in no catalog.** Only C# code can turn them on. The Editor cannot. [V]
6. **The engine already has "leave out" and "configure".** `AppOptions.Without` and `.Configure` (`Icicle.Core/App/App.cs:26-27`), used by `--without` and `--config` (`Icicle.Host.Native/CliFlags.cs:319-320, 362-363`). [V]

---

## 1. Every place that turns a Project into an App

Almost all go through one function: `OpenedLaunch.StartAppAsync` (`Icicle.Host.Native/ProjectLaunch.cs:279`), which builds the list at `:336-340`:
Inspection (tools only), `StoragePlugin`, the asset source Plugin (`:465-476`), then `PluginRef.WithGame(game, extras)`.
`WithGame` (`Icicle.Core/App/Plugin.cs:142-143`) puts extras with `BeforeGame` first (animation, VRM materials, particles), then the Game, then the rest. [V]

| Place | Where the extras come from | Manifest at hand? |
|---|---|---|
| `run`, `serve`, `schema`, `desktop`, `mcp` | `CliAppOptions.Equip`, all 13 rows: `Icicle.Cli/CliApp.cs:214, 246, 327, 718, 861` | yes, `OpenedLaunch.Project` |
| Compare two runs | same rows: `CliApp.cs:371-377`; Apps at `HeadlessRunner.cs:642-643` | yes |
| `bench` on a Project | `Bench/BenchRunner.cs:843, 1019` | yes |
| `bench` micro cases | own small Apps: `Bench/MicroBenchmarks.Core.cs:496, 643, 689, 978, 1049` | no Project |
| Editor: main App, Play App | `DefaultEditorCommandRunner.cs:92`, then `NativeAppHost.BuildAndStartAppAsync` (`NativeAppHost.cs:817-851`) | yes |
| Editor's own App | no extras (`ProjectLaunch.cs:340`), its Plugin requires what it needs (`DefaultEditorCommandRunner.cs:170-172`) | must not follow the Project |
| `editor-shot` | `EditorShot.cs:183-185` | yes |
| `host.rebuild_app` | `NativeAppHost.cs:712-815`; reuses the launch that was opened earlier | **old copy**, see 5 |
| `ids`, `bake`, `publish`, `patch` (reading assets) | `ProjectIds.WithProjectAppAsync`, `ProjectTools.cs:211-220`, with the shorter `OfflineAssets` list (`CliEnginePlugins.cs:43-50`); App is created, never started | yes |
| `preview` | no App, serves files | not needed |
| Published desktop, AOT and split | generated `Program.cs` → `PublishedDesktopGame.RunAsync` → `PublishedGame.OpenAsync` (`PublishedGame.cs:88-116`) → `OpenedLaunch` | yes, copied into the bundle (`Publish.cs:954-956`) |
| Published Web | generated `WebBoot` → `PublishedWebGame.StartAsync`, its own list (`Icicle.Host.Browser/PublishedWebGame.cs:51-62`) | yes, fetched at `:44` |
| Mobile | generated `MobileBoot` (`MobilePublish.cs:43-67`) → `MobileGame.StartAsync` (`Mobile/MobileGame.cs:47-62`) → `OpenedLaunch` | yes (`MobilePublish.cs:18, 93`) |
| `Icicle.WebRunner` | fixed self-check App (`Icicle.WebRunner/Program.cs:44-48`) | no Project |
| Bare `Game.cs` | `ProjectLaunch.cs:230-236`, all 13 rows | **no manifest** |
| Tests | `Tests/Shared/TestProject.cs` writes a manifest; many tests call `App.Create` directly | some |

**Result:** three functions need the new rule: `OpenedLaunch.StartAppAsync`, `ProjectIds.WithProjectAppAsync`, `PublishedWebGame.StartAsync`. [V]

---

## 2. Engine plugins a Game can name

### 2a. Real optional subsystems (own saved Components or asset kinds)

"Tools" = in every tool App today. "Published" = when it is carried today.

| Id | C# expression | Assembly | Options | Requires | Tools | Published |
|---|---|---|---|---|---|---|
| `icicle.physics.jolt` | `JoltPhysicsPlugin.Instance` | Icicle.Physics.Jolt | `maxBodies`, `maxBodyPairs`, `maxContactConstraints`, `workerThreads` (0), `velocityIterations`, `substeps`, `interpolate` | `icicle.physics` | yes | words found |
| `icicle.physics` (contract) | `PhysicsPlugin.Instance` | Icicle.Physics | – | a backend, transform, volume | yes | with Jolt |
| `icicle.nav` | `NavPlugin.Instance` | Icicle.Physics | – | transform, volume | **no** | only from code |
| `icicle.footIk` | `FootIk.Plugin` | Icicle.Physics | – | physics, animation | yes | physics + animation |
| `icicle.animation` | `AnimationPlugin.Instance` | Icicle.Animation | – | transform, rig | yes | words found |
| `icicle.vrm.materials` | `VrmMaterialsPlugin.Plugin` | Icicle.Vrm | – | `icicle.vrm` (→ animation), mesh renderer | yes | words or a `.vrm` file |
| `icicle.particles` | `ParticlePlugin.Plugin` | Icicle.Particles | `budget` | render, `icicle.particleEcs`, assets, residency | yes | words found |
| `icicle.audio` | `AudioPlugin.Instance` | Icicle.Audio | – | transform, volume | yes | words found |
| `icicle.ui` | `UiPlugin.Plugin` | Icicle.UI | – | render, host input | yes | words found |
| `icicle.stateTree` | `StateTreePlugin.Instance` | Icicle.Core | – | transform | **no** | only from code |
| `icicle.logic` | `LogicPlugin.Instance` | Icicle.Core | – | – | **no** | only from code |

Definitions [V]: `JoltPhysicsBackend.cs:49-63`, `PhysicsPlugin.cs:21-23`, `Nav/NavPlugin.cs:545-547`, `FootIk.cs:156-159`, `Animation.cs:3075-3078`, `VrmMaterialsPlugin.cs:341-345`, `Vrm.cs:1463-1465`, `ParticlesPlugin.cs:701-705`, `AudioPlugin.cs:66-68`, `UiPlugin.cs:1280-1282`, `StateTreePlugin.cs:85-87`, `LogicPlugin.cs:35`.

### 2b. Members of `RenderPlugins.Default` that look optional

`icicle.worldStreaming`, `icicle.visibilityBuffer`, `icicle.decals`, `icicle.gi`, `icicle.lightmap`, `icicle.2d`, `icicle.toon` (`Icicle.Render/Frame/RenderPlugins.cs:14-27`). No options. Always present in tools and in published games. [V]

**They cannot safely be switched off yet:**
- Decals: `Icicle.Render/Scene/SceneLighting.cs:321` reads the decal resource with `GetObjectResource`, which throws when it is not registered (`Icicle.Core/Ecs/World.cs:526-529, 1560-1567`). The opaque pass reads it (`OpaqueGeometry.cs:847`). [V] by reading, not run.
- 2D: `Scene/Bounds.cs:42` and `Overlays/Highlight.cs:164` read `SpritePool` the same way. [V]
- Toon: imported VRM materials use `icicle.toon@2` (`Icicle.Importers/MaterialMappers.cs:145`), but the VRM Plugin does not require the toon Plugin. [V]
- A published build would not get smaller while Game code names `RenderPlugins.Default`: that property refers to every member. [I]

### 2c. Plumbing (always there or chosen by the host)

- Render core: `icicle.render` (options `width`, `height`, `RenderPlugin.cs:875-882`), `icicle.renderViews`, `icicle.camera`, `icicle.forwardPlus`, `icicle.lighting`, `icicle.meshRenderer`, `icicle.visibility`, `icicle.sprite`, `icicle.renderAssets`, `icicle.assetResidency` (option `budgets`), `icicle.studioThumbnailers`.
- Core: `icicle.app` (options `seed`, `fixedStep`, `maxFixedSteps`, `App.cs:99-107`), `icicle.transform`, `icicle.volume`, `icicle.rig`, `icicle.storage`, `icicle.hostInput`, `icicle.input` (named actions; code only).
- Host's choice: `icicle.files` / `icicle.content`, inspection, `icicle.importers` (tools and `--no-bake`), `icicle.lightmapBake` (tools), `icicle.devConsole` (tools, or `publish --dev-console`).
- **Not plugins at all:** tile maps, tile sets and terrain. `icicle.app` registers their asset kinds itself (`App.cs:90-92`), so there is nothing to switch. [V]

---

## 3. How `publish` works, and how a list would feed it

**Today** [V]
1. `PreparedProjectBuild.PrepareAsync` (`PublishStage.cs:217-240`) finds the Game's sources and libraries, then calls `DetectFeatures` (text search).
2. `OptionalModules(features)` (`Publish.cs:650-664`) gives the engine projects. They become `<ProjectReference>`s and are stored as `modules` in the base pack.
3. `RoslynGameLoader.FindEntry` compiles the Game in memory and finds `CreatePlugin()`, `Default` or a constructor. It returns a C# expression (`RoslynGameLoader.cs:195-262`).
4. **AOT, Web, mobile:** a generated `Program.cs` calls that expression and lists the engine plugins' expressions (`Publish.cs:583-605, 693-738`; `MobilePublish.cs:43-67`). No reflection.
5. **Split:** the customer DLL is built apart. The entry's type and member names go into the pack, and the host creates it by reflection (`SplitGameLoader.cs:107-147`). That is allowed only because split hosts are not trimmed. The engine plugins are still a static list in the host's `Program.cs`.
6. `patch` repeats the text search and refuses modules the base lacks (`Patch.cs:177-190`).

**Weak points of the text search**
- The word `NavPlugin` counts as physics (`Publish.cs:170`), so a navigation-only game carries Jolt and its native library. [V]
- A comment that contains "Collider" is enough to carry physics. [V]
- Godot's documentation warns about the same method: detection "may be too aggressive and disable features that are actually needed".

**With a list in the file**
- The catalog row stays the map: id → Plugin object, C# expression, `using`, engine projects, native libraries.
- `publish` writes only the expressions of the listed rows into `Program.cs`. Rows not listed are never mentioned, so trimming drops them. No game carries every module.
- Options need no generated code. `project.icicle` is already in every bundle and is parsed at start (section 1).
- A source generator that turns `project.icicle` into a C# file would also work. It adds a second mechanism, needs the generator in every host that compiles, and makes each switch recompile the Game. Not worth it, since the static map exists. [I]

---

## 4. When something belongs to a plugin that is off

| Case | What happens today |
|---|---|
| A Scene holds a Component nobody registers | Loading is refused: `components.icicle.RigidBody is not saved state of this App`, with similar names (`Icicle.Core/Ecs/ValueCodec.cs:589-590`; resources `:613-614`). The message names neither the Scene nor the Plugin. [V] |
| Data loss on save | None by this path. The whole Scene is checked before the World changes (`Scenes/SceneCodec.cs:1144`), so it is never half loaded and then saved. [V] |
| Turning physics off while the open Scene has a RigidBody | The rebuild copies the old World into the new App (`NativeAppHost.cs:775-780`). That throws, and the old App keeps running with the reason (`:785-796`). [V] |
| Opening a Project whose start Scene needs an off plugin | Opening fails and the Editor returns to the earlier Project (`NativeAppHost.cs:381-409`). The Start Screen says the path **"isn't a project"**, with the real reason as detail (`Icicle.Editor/ProjectSession.cs:926-932`). The person cannot repair it inside the Editor. [V] |
| `bake` and `publish` | Do not check Scenes. They look for broken references, then pack `.scene` files as they are (`ProjectTools.cs:276-330`). A second Scene with an unknown Component fails only on the player's machine. [V] |
| **A Game System queries a Component whose plugin is off** | **Silence.** `Query` never checks registration (`Ecs/Query.cs:172-190`); no archetype can hold the Component, so it matches nothing (`:274-279`). The System does nothing, with no message. [V] by reading; no test found. |
| A System spawns or inserts it | Throws `Component "..." is not registered.` at that Step (`Ecs/World.cs:521-524`). [V] |
| A System reads a Resource or Message of it | Throws at the first use (`World.cs:526-529`, `Ecs/Message.cs:253-255`). [V] |
| `before:` / `after:` names a System of it | Ignored without a message (`Ecs/Schedule.cs:593-595, 633-640`). ADR-0017 says this fails the build; the code does not do that. [V] |

The silent query is the main hole for this feature. It needs a check when the App is built.

---

## 5. How the Editor writes the project file

- **It has no way to.** `host.project` only reads (`Icicle.Core/Protocol/HostMethods.cs:104-105`). There is no Project Settings panel among the 12 panels (`Icicle.Editor/PanelCatalog.cs:59-73`). The Settings window has four pages, all personal preferences (`Settings/SettingsModal.cs:61-62`). [V]
- What writes the file today: moving or renaming an asset (replaces the reference inside the text, keeps comments: `Assets/AssetTools.cs:624-634`), `ids --fix` (`ProjectTools.cs:77-81`), and copying a template (`ProjectTemplateCopier.cs:201-210`). The last two write canonical TOML and drop comments. ADR-0046 accepts that. [V]
- Undo: moving an asset has its own undo. For the manifest there is nothing. The Editor's undo stack accepts writes outside the World (`IUndoAction`, `Undo/UndoStack.cs:17-21`), and a rebuild does not clear it (`AppSession.cs:260-271`). [V]
- **`host.rebuild_app` does not read `project.icicle` again.** It takes the launch opened earlier (`NativeAppHost.cs:721-727, 835`). Only `OpenCoreAsync` (`:927-930`) opens the file. [V]
- Hand edits are not noticed. The code watcher already watches the Project folder (`GameSource.cs:74`) but records only `.cs` and `.csproj` files. [V]
- A rebuild is refused while playing (`EditorPlugin.cs:1131-1136`). [V]
- Recordings already include `project.icicle` in their build check (`GameplayRecordingFile.cs`, `Identify`), so a changed list correctly invalidates them. [V]

---

## 6. How other engines do it

| | Where the setting lives | In the editor | Restart | Content of a disabled one | Shipping build |
|---|---|---|---|---|---|
| **Unreal** | `.uproject` lists plugin references; fields `Name`, `bEnabled`, `bOptional` ("silently ignore it not being present"), platform and target lists [V][1]. Modules have loading phases, `EarliestPossible` to `PostEngineInit` [V][2] | Plugins window, an Enabled box each [V][3] | "You may need to restart the Editor" [V][3] | [N] in official pages | [N]. From memory: only enabled plugins are compiled in |
| **Unity** | `Packages/manifest.json`, direct dependencies only [V][4] | Package Manager, Built-in list, Enable/Disable [V][5] | not stated [N] | Scripts get **compile errors**. Components stay visible but greyed, and are ignored in Play mode [V][5] | Disabled components are stripped; on Web, iOS and Android no code of the package is added [V][5] |
| **Godot** | Add-ons: `editor_plugins/enabled` in `project.godot` [V][6]. Engine parts: a `.gdbuild` build profile, e.g. `disable_navigation_3d` [V][7] | Project Settings > Plugins; Engine Compilation Configuration Editor with "Detect from Project" [V][7][8] | not needed for add-ons [V][8] | Unknown nodes become `MissingNode`, which keeps their data [V][9] | The profile only affects export templates you compile yourself [V][7] |
| **Bevy** | Cargo features, plus `DefaultPlugins.build().disable::<T>()` in code [V][10] | no editor | recompile | does not apply | Features not chosen are not compiled [V][10] |
| **O3DE** | `project.json`, `gem_names` [V][11] | Project Manager > Configure Gems; shows dependencies and conflicts [V][12] | Gems with code need a rebuild [V][12] | [N] | [N] |
| **Flax** | `.flaxproj`, `References` to other projects (search summary of the official page) [13] | Tools > Plugins lists loaded plugins [V][14]. Switching there: [N] | Restart after creating a plugin (search summary) [13] | [N] | Referenced assemblies are packaged [V][15] |
| **Stride** | NuGet packages in the `.csproj` (search summary) [16] | "Add dependency" for project packages (search summary) [16] | [N] | [N] | [N] |

**Lessons**
- Everyone with an editor keeps the list in the project file. Nobody relies on detection alone; Godot offers it as a helper.
- Unity is the closest match: a disabled module is a compile error in scripts and is stripped from builds. That is "fail closed".
- Godot's data-keeping placeholder is friendlier, but it is a large feature. Icicle's refusal to load already protects the data.

[1] dev.epicgames.com/documentation/en-us/unreal-engine/API/Runtime/Projects/FPluginReferenceDescriptor
[2] .../API/Runtime/Projects/ELoadingPhase__Type  [3] .../plugins-in-unreal-engine
[4] docs.unity.com/en-us/engine/current/manual/packages-list/managing-packages-manifest/upm-manifest-prj
[5] .../packages-list/managing-packages-window/upm-ui-disable
[6] github.com/godotengine/godot, editor/editor_node.cpp  [7] docs.godotengine.org/en/stable/tutorials/editor/using_engine_compilation_configuration_editor.html and .../optimizing_for_size
[8] .../tutorials/plugins/editor/installing_plugins.html  [9] godot, doc/classes/MissingNode.xml
[10] github.com/bevyengine/bevy: docs/cargo_features.md, examples/app/plugin_group.rs, default_plugins.rs
[11] github.com/o3de/o3de, AutomatedTesting/project.json  [12] docs.o3de.org/docs/user-guide/project-config/add-remove-gems/
[13] docs.flaxengine.com/manual/scripting/plugins/plugin-project.html  [14] .../plugins-window.html  [15] .../plugins/index.html
[16] doc.stride3d.net/latest/en/manual/files-and-folders/

---

## 7. Recommendation: design A, "the file is the list"

**Rule: in a Project, an optional plugin is on exactly when `project.icicle` has a table for it. The same list applies in the Editor, `run`, `bake` and every published game.**

### 7.1 Which plugins are switches

Ten in the first version: `icicle.animation`, `icicle.audio`, `icicle.footIk`, `icicle.logic`, `icicle.nav`, `icicle.particles`, `icicle.physics.jolt`, `icicle.stateTree`, `icicle.ui`, `icicle.vrm.materials`.

Why these ten: each is already missing from some App today (a published game without it, or a tool App), so the engine should run without it. [I] The render members of 2b come later, after the repairs listed there.

`icicle.physics`, `icicle.vrm` and `icicle.particleEcs` are not switches. They come along with the switch that requires them.

### 7.2 The file

```toml
format = "icicle.project@2"
game = "icicle.script:nw7m2k9p4a"
assets = "Assets"
code = "Src"
startScene = "icicle.scene:nw6s1t2v3w"

[settings]
storageId = "cc1f3818d6784eff8383c607032756be"

[plugins."icicle.animation"]

[plugins."icicle.nav"]

[plugins."icicle.physics.jolt"]
workerThreads = 4

[plugins."icicle.stateTree"]
```

- Names are the Plugin ids already used by `--without`, `--config` and the Registry Report. No second set of names.
- The existing TOML writer already produces this shape, including empty tables (`Data/TomlCodec.cs:1228-1272`). The parser already reads quoted headers; Scenes use them. [V]
- Keys inside are the Plugin's options, checked by its JSON Schema as today (`Plugin.cs:486-494`).
- **No table, or no `[plugins]` at all: off.** No `= true` or `= false`, so there is one way to write it.
- If a switch needs another switch, both must be listed. The Editor adds both with one click. The file then shows everything optional that is loaded.
- `workerThreads = 0` is already the default (`JoltPhysicsBackend.cs:59`). The four Projects that pass only this can drop it.

### 7.3 What stays in Game code

- `requires: [InputPlugin.Instance]`, and the Project's own plugins that it always needs.
- `RenderPlugin.Plugin` and `RenderPlugins.Default` can go: every host adds them. Exception: `bake`, `ids` and `patch` use the short `OfflineAssets` list and get render plugins only through the Game today, so those three must use the same list as the others. [V] for the lists, [I] for the effect.
- Code *may* still require a switch, for example `requires: [JoltPhysicsPlugin.Instance]`. It means "I cannot work without it". The file must then list it, or the App does not build.
- Options for a switch belong in one place. If the code and the file both give options, that is an error. **Trap:** App-level options replace the Game's options as a whole (`Plugin.cs:437-475`), so an empty table in the file must count as "no options", or it would silently reset `maxBodies` to the default.

### 7.4 A Project's own plugin, or one from a library

A file cannot name a C# object, and looking types up by name is impossible with NativeAOT. So the Game offers them in code:

```csharp
new PluginDefinition("game", optional: [WeatherPlugin.Instance], ...)
```

`[plugins."acme.weather"]` then turns it on, with options. This is one new list on `IPlugin` / `PluginDefinition`. It is a static reference, so it works the same in the Editor, split, AOT, Web and mobile. The cost: an offered plugin's code stays in the build even when it is off. That is the Project's own code, so it is acceptable.

### 7.5 Error messages

| Case | Message |
|---|---|
| Unknown name | `project.icicle turns on the Plugin "icicle.phisics.jolt", which neither the engine nor the Game offers.` Hint: `Did you mean "icicle.physics.jolt"?` |
| Always-on name | `"icicle.lighting" is always on and has no options. Remove its table from project.icicle.` |
| Code requires an off switch | `"game" requires "icicle.physics.jolt", which project.icicle does not turn on.` Hint: `Add [plugins."icicle.physics.jolt"] to project.icicle, or turn it on in Project Settings.` |
| A switch needs another | `"icicle.footIk" requires "icicle.animation", which project.icicle does not turn on.` |
| Options in both places | `"icicle.physics.jolt" has options in project.icicle and in "game". Keep one.` |
| Scene uses an off plugin | `Scene "Assets/Scenes/main.scene" has "icicle.RigidBody" of the Plugin "icicle.physics.jolt", which is not on.` |
| System uses an off plugin | `System "game.walk" uses the Component "icicle.RigidBody", which no Plugin of this App registers.` |
| Published file edited by hand | `This build does not carry the Plugin "icicle.nav". Publish the Game again.` |

The System check is new and runs when the App is built, for every System's Components, Resources and Messages. At least one engine System relies on today's silence: `NavPlugin` queries `CharacterMove`, which physics registers (`Nav/NavPlugin.cs:231`), without requiring physics. So a query needs an explicit "may be missing" mark. The other engine Systems (over 90 single-line query declarations) must be checked for the same case.

### 7.6 The Editor

**Where:** a Project Settings window with a Plugins page, opened from the main menu near Publish. It can reuse the Settings window's layout, but not its pages: those are personal, this one is saved in the Project.

**Each row:** switch, name, id, one-line description, and its options as fields made from the Plugin's schema. Groups: Engine, This Game.

**Notes on a row:**
- `Needs Animation, Physics` and `Needed by Foot IK`. Turning Foot IK on offers to turn on what it needs. Turning Animation off while Foot IK is on is refused and says why.
- `Used by 3 files`, with the list. `Not used by any file` when on but unused. It is only a note: code may use it.
- Turning off one in use is refused, with the files.

**Later:** the Add Component menu shows Components of off plugins under "Off in this Project", with a "Turn on" button.

**Protocol** (so an agent can do the same):
- `host.plugins`, read: every switch with on/off, options, schema, needs, needed by, its Components and asset kinds, and the files that use them. The Components can come from `App.Assemble` (`App.cs:237`) over the full catalog, which starts nothing. No table to maintain by hand.
- `host.set_plugins`, control: takes the new `[plugins]` content and applies it in this order: check, build the new App with it, write the file, swap the Apps. If the build fails, neither the file nor the running App changes. It returns the previous content, which the Editor records for undo.

**Also needed:** `host.rebuild_app` must open `project.icicle` again, and `GameSource.Scan` must include it so a hand edit triggers the rebuild. No restart.

**Project that does not open** because of a missing switch: show the real reason instead of "isn't a project", with a "Turn on Physics and open" button. The person clicks it; nothing changes on its own.

### 7.7 What each host does

| Host | Change |
|---|---|
| All native ones (Editor, run, serve, bench, mcp, desktop, published desktop, mobile) | One shared function in `Icicle.Core`: (Game, always-on list, optional list, manifest) → plugin list and options. Called in `OpenedLaunch.StartAppAsync` |
| Web | The same function in `PublishedWebGame.StartAsync` |
| `ids`, `bake`, `patch`, `publish` | The same function in `ProjectIds.WithProjectAppAsync`; `OfflineAssets` goes away |
| Editor's own App | Unchanged |
| Bare `Game.cs` | No file, so it gets the always-on list plus what its code requires |
| `--without`, `--config` | Still work, on top of the file |

### 7.8 `publish` and `patch`

1. Read the list. It decides the engine projects, native libraries and generated lines. Jolt goes with `icicle.physics.jolt` only, so a navigation-only game loses it.
2. Check before the slow build: every `.scene` and `.statetree` against the registry of the App that `bake` builds anyway; and the engine assemblies the Game's code uses (Roslyn's `Compilation.GetUsedAssemblyReferences`) against the listed ones. The second check also runs when the Editor compiles, so both fail alike.
3. Report plugins that are on but unused as a note, not an error.
4. The text search goes away, except for fonts (see the open decisions).
5. The base pack stores the `[plugins]` content instead of `modules`. A patch does not carry `project.icicle` (`ProjectTools.cs:290-305` packs only the assets and code folders), so `patch` refuses when the content differs and asks for a new publish.

### 7.9 The 17 Projects

| Project | Tables |
|---|---|
| Templates: Empty, Template3D, Template2D | none |
| FirstPerson, Platformer | `icicle.physics.jolt` |
| ThirdPerson | `icicle.animation`, `icicle.physics.jolt` |
| Examples: DawnCloister, Orrery, Swarm | none |
| Benchmark | `icicle.animation`, `icicle.particles`, `icicle.physics.jolt` (`maxBodies = 20000`, `maxBodyPairs = 262144`, `maxContactConstraints = 65536`, `workerThreads = "auto"`), `icicle.ui` |
| CliffGate | `icicle.logic` |
| Crowd | `icicle.animation` |
| FeatureGallery | `icicle.animation`, `icicle.footIk`, `icicle.particles`, `icicle.physics.jolt` (`interpolate = false`), `icicle.ui` |
| LanternTrail | `icicle.ui` |
| NightWatch | `icicle.animation`, `icicle.nav`, `icicle.physics.jolt`, `icicle.stateTree` |
| PhysicsPile | `icicle.audio`, `icicle.physics.jolt` |
| TidalStation | `icicle.audio`, `icicle.ui` |

Found by searching their code and Scenes; to be confirmed by running them.

### 7.10 Risk: the order of Systems

A plugin the Game requires is registered *before* the Game. One that only the host adds is registered *after* it (`Plugin.cs:142-143`, `:276-320`). Where nothing else orders two Systems, that order decides. Moving physics, navigation, state trees and logic from code to the file therefore changes the default order. ADR-0087 wants physics after the Game, and the three physics templates and NightWatch already order their main Systems with `before:` / `after:`. The playable checks (`checks.run`, `Tests/Icicle.Cli.Tests/Templates/*.run`) must confirm it.

---

## 8. Alternative B: "the file only subtracts"

```toml
[plugins]
without = ["icicle.audio"]

[plugins.config."icicle.physics.jolt"]
workerThreads = 4
```

Tools keep loading everything, `publish` keeps searching text, and the file feeds the existing `Without` and `Configure`.

**For:** much less work; no change for the 17 Projects; no order risk.

**Why A is better:**
- B's file does not say what is loaded. A person still cannot tell without reading code.
- The Editor could not turn on navigation, state trees or logic graphs: those need C# in B.
- Tools and published games still differ, and the text search still guesses.
- The Empty project still starts Jolt.
- B cannot answer "is it on?" in the Editor. It can only say "not removed".

B's plumbing (reading the table in three functions, reopening the file on rebuild) is also the first step of A.

---

## 9. Suggested order of work for A

1. Manifest table, `optional:` list, shared function, errors; the 17 Projects; the ADR.
2. The System check, with the "may be missing" mark.
3. `publish` and `patch` by list; the Scene and assembly checks; remove the text search.
4. `host.plugins`, `host.set_plugins`, rebuild from the new file, watching the file.
5. The Editor page and the repair button.
6. Later: render members as switches, after the repairs in 2b.

Steps 1 and 3 should land together. In between, the Editor would follow the file while `publish` still guesses.

---

## 10. Open decisions for the owner

1. **Replace ADR-0050 and ADR-0087 on this point?** Needed for either design.
2. **No table means off** (recommended), or everything on as in tools today?
3. **Render extras** (GI, decals, toon, 2D, visibility buffer, lightmaps, world streaming): later (recommended), or in the first version with the repairs?
4. **Dev console:** keep `publish --dev-console` (recommended: it is about one build, not the Project), or make it a switch?
5. **Fonts:** a game that prints screen messages without UI needs `Icicle.Text.Fonts` (about 5 MB of source files). Today the text search finds this. Keep the search for fonts only (recommended for now), or add a switch?
6. **`width` / `height` of `icicle.render`:** may the file also set options of always-on plugins? Eight Examples set these in code. Useful, but it blurs "a table means on".
7. **A separate Project Settings window** (recommended), or a page in the existing Settings?
8. **Bare `Game.cs`:** only what its code requires (recommended), or everything as today?

---

## 11. Not verified

- Nothing was built or run. In particular: the silent query (section 4), the decal and sprite failures (2b), and System order after the move (7.10).
- No measurement of start time or size saved by turning a plugin off.
- Which engine Systems besides `NavPlugin` rely on a silent query.
- Whether every test that uses a bare Game or a Project without tables would still pass. Many will need a table.
- Unreal: what happens to content of a disabled plugin, and whether shipping builds drop it. The official pages that loaded did not say.
- Flax and Stride: partly from search summaries. O3DE, Flax and Stride: disabled content not found.
