# Rewind and "send me the replay of your crash"

Engine read at `c431b063`. Code paths are relative to `IcicleEngine/` unless they start with `docs/`. Line numbers are from that commit; a merge that touches many of these files was under way in the `gate` worktree when I finished.

Every claim carries one mark:

| Mark | Meaning |
|---|---|
| **[read]** | I read the source code or the first-party page itself |
| **[run]** | I ran it and saw the result (Ryzen 9 9950X, .NET 11.0.101, Release, throwaway copy, now deleted) |
| **[calc]** | Arithmetic on [read] or [run] numbers; an estimate |
| **[summary]** | Only seen through a search result or a second-hand page |
| **[open]** | Not verified |
| **[opinion]** | My judgement |

## 1. The answer

1. **Look at the past: record images of the World per Step, for viewing only** (the Unreal way). It is the only option that works with any Game code, because nothing has to be put back into a running game.
2. **Continue from the past: start a second App from the recorded start and run it forward without drawing**, up to the chosen Step. It needs a deterministic Game but no new restore code in the ECS, in Jolt, or in Game code. League of Legends rewinds live matches this way.
3. **Do not build "restore a snapshot into the running App" now.** About a dozen kinds of state cannot be put back today (section 4), one of them inside Jolt and one inside Game closures the engine cannot see.
4. **Crash file: the same recording as (2)**, written by the published game into its player storage folder. Three things block it today:
   - The Step that fails is never recorded, so replaying does not fail. **[run]**
   - A published game has no way to record or replay. **[read]**
   - A recording from a published game and the author's `icicle run` compute different float results on the same machine. **[run]** So the author must open it with the same published executable.

## 2. How others do it

### Viewing only

**Unreal Rewind Debugger.** Records a segment of play to a trace file; the author scrubs a timeline and the object in the viewport follows the recorded pose. Recording stops when the simulation pauses. Only traced data is there. The page says nothing about playing on from a scrubbed point, and gives no cost. **[read]** [Animation Rewind Debugger](https://dev.epicgames.com/documentation/en-us/unreal-engine/animation-rewind-debugger-in-unreal-engine)

### Start state plus inputs, run again

**League of Legends (Chronobreak).** The closest match to "continue from the past". **[read]** [Introduction](https://technology.riotgames.com/news/determinism-league-legends-introduction), [Implementation](https://technology.riotgames.com/news/determinism-league-legends-implementation), [Fixing divergences](https://technology.riotgames.com/news/determinism-league-legends-fixing-divergences), [Unified clock](https://technology.riotgames.com/news/determinism-league-legends-unified-clock)
- The server records inputs, match settings and configuration, one frame at a time. To rewind, a new server process plays the recording up to the chosen time, then players reconnect to it.
- "A recovery to 40 minutes often takes less than 3 minutes", so at least 13 times real time.
- They had looked at memory snapshots first; that and other options "failed to give esports officials the precise tools they needed". 100% equal memory between runs was "nearly impossible"; they compare gameplay state only.
- The particle system did not clean up emitters when the spectator view went back in time.
- Only the first divergence matters. They log cheaply, and run again with detailed logs only when the cheap logs differ.

**Factorio.**
- A replay is the inputs since the start, stored in the save, off by default. Old versions cannot be played, and there is no skipping ahead or going back. **[read]** [Replay system](https://wiki.factorio.com/Replay_system)
- A desync report holds both saves and the log. **[read]** [Desynchronization](https://wiki.factorio.com/Desynchronization)
- "Heavy mode" saves, loads and compares constantly. It reliably finds hidden state that is not saved. **[read]** [FFF-63](https://www.factorio.com/blog/post/fff-63)

### Snapshot plus re-running

**Box2D replay (June 2026).** Written for exactly our question: "allow users to send me files I can use to reproduce bugs". **[read]** [Replay](https://box2d.org/posts/2026/06/replay/)
- File = header, one full snapshot, then every API call with its arguments, plus a hash of the body transforms and velocities per step.
- The **viewer** makes full key frames while loading, every 16 steps by default, within a memory budget. They are never stored in the file, which keeps it small.
- "Without determinism, I would need to record a snapshot for every time step."
- Restoring works because Box2D uses indices, plain data and few callbacks.

**Unreal Replay System.** A baseline, then changes, plus checkpoints every 30 s by default. A longer interval gives smaller files and slower scrubbing. **[read]** [DemoNetDriver and Streamers](https://dev.epicgames.com/documentation/en-us/unreal-engine/demonetdriver-and-streamers-in-unreal-engine) Scrubbing goes to the nearest earlier checkpoint and fast-forwards. **[summary]**

**rr.** Goes to a checkpoint before the target and runs forward. Checkpoint policy limits the overhead. **[read]** [ReplayTimeline.h](https://github.com/rr-debugger/rr/blob/master/src/ReplayTimeline.h) What transfers: make checkpoints during replay, not during recording.

**Jolt 5.7.0.** **[read]** [Architecture.md](https://github.com/jrouwe/JoltPhysics/blob/v5.7.0/Docs/Architecture.md), sections "Deterministic Simulation" and "Rolling Back"
- `SaveState` holds only what an update changes. It does not hold which bodies exist: after adding or removing bodies "the RestoreState function will not work" unless the caller first recreates the same bodies with the same ids.
- Determinism needs the same call order and the same binary, or the cross-platform build option (about 8% slower).
- The samples app saves state and input **before** each step. Its "Check Determinism" mode steps again and compares.
- `CharacterVirtual` has its own save; its pointer to another character, user data and contact material cannot be restored.
- Size: 134 B per moving body, about 190 B per contact pair with a 4-point manifold. **[calc]** from the `SaveState` source. 50 awake bodies with 3 contacts each is about 35 KB; 10,000 is about 7 MB.

### Rollback (fighting games)

**GGPO.** State must be "fully encapsulated and serializable", the random generator included. Sounds and effects are held back during rollback. Its sync test rolls back one frame every frame and compares. **[read]** [Developer Guide](https://github.com/pond3r/ggpo/blob/master/doc/DeveloperGuide.md)

**Bevy (`bevy_ggrs`, third party).** Only registered components and resources are saved. Unregistered state desyncs silently, `Local<T>` drifts, messages are not saved, entity ids change, and restoring triggers change detection. This is the list we would inherit. **[read]** [bevy_ggrs](https://github.com/gschup/bevy_ggrs)

**Unity Netcode for Entities.** Only networked objects roll back, at most 64 ticks. **[read]** [Prediction details](https://docs.unity3d.com/Packages/com.unity.netcode@1.6/manual/prediction-details.html)

### Shipped games with little public detail

- **Braid**: 30 to 60 minutes of exact rewind in 40 MB on consoles. **[read]** [GDC Vault](https://gdcvault.com/play/1012210) How it does so: talk not readable. **[open]**
- **Overwatch**: replays serve the kill cam, highlights and bug reproduction. **[read]** [GDC Vault](https://gdcvault.com/play/1024053) A second ECS World plays the replay while the live one stays. **[summary]**
- **Tomorrow Corporation**: no readable first-party text. **[open]**
- **Unity Editor, Godot, Bevy core**: I found no built-in gameplay rewind. That is not proof there is none. **[open]** Unity's Input System can record and replay input only. **[summary]**

### Rendering state

No source restores temporal history, live particles or sound exactly. Riot had to fix leftover particle emitters, GGPO suppresses sound during rollback, and Jolt's sample redraws by stepping again. **[read]**

### What crash reports contain

- **Unreal**: error type, call stacks, system info, log, game-set keys, user comment. Stored under `AppData\Local\<Project>\Saved\Crashes`. The user can leave the log out or send nothing. **[read]** [Crash Reporting](https://dev.epicgames.com/documentation/en-us/unreal-engine/crash-reporting-in-unreal-engine)
- **Factorio**: uploads by default with an opt-out: basic system info, display settings, operation log, main-thread stack, rarely a minidump. Players objected. They then removed IP addresses from the log. **[read]** [FFF-231](https://www.factorio.com/blog/post/fff-231) Its normal log holds the updater login name and full paths. **[read]** [Log file](https://wiki.factorio.com/Log_file)
- **Minidumps** can hold environment variables, local paths and typed passwords. **[summary]** (Sentry docs)

## 3. What our recorder does today

`GameplayRecorder` (`Src/Icicle.Core/Protocol/GameplayRecorder.cs:73`) stores, per Step, the inputs, the time step, asset commits and a World Hash. `ScriptRunner` (`Protocol/RunScript.cs`) replays them and reports "Recording diverged at Step N" (`:418-425`). **[read]** This is already most of the "start plus inputs" mechanism.

| Gap | Evidence |
|---|---|
| **The failing Step is missing.** `App.Step` rethrows at `App/App.cs:575-580`; the recorder is a step listener called at `:588`. | **[run]** 6 Steps begun, 5 recorded; the key that caused the throw is absent; replaying gives no failure |
| It writes only when the run ends (`Src/Icicle.Host.Desktop/DesktopDriver.cs:467-506`), so a native crash or kill leaves nothing. | **[read]** |
| Only `icicle desktop --record` records. A published game has no such flag (`Src/Icicle.Host.Native/PublishedGame.cs:76-83`) and no Inspection (`:104`), which `ScriptRunner` needs. | **[read]** |
| The published game throws the exception away: `PublishedDesktopGame.cs:58` catches and shows only a code. | **[read]** |
| Identity (`GameplayRecordingFile.cs:44-63`) hashes source or pack files. In an AOT build the Game's code is in the executable and is not covered; a published game never matches its source Project. | **[read]**, not run |
| It hashes the World every Step: 0.3 ms at 200 entities, 16.3 ms at 50,000. | **[run]** |
| Size: 1.17 MB per minute as TOML, 0.21 MB with brotli, with the mouse moving in every Step. | **[run]** |
| Privacy: text and IME events are left out, but a key the Game reads raw is stored **with its character**. | **[read]** |
| Console input is not recorded (`docs/gameplay.md:178`). Inspector edits during Play are not either. | **[read]** |

### Published and development builds do not agree on floats

100,000 random inputs. **[run]**

| Differs between JIT (with FMA) and Native AOT | Same |
|---|---|
| `Vector3.Lerp`, `float.Lerp`, `Vector3.Transform(Matrix4x4)` | quaternion transform and multiply, `Slerp`, `Dot`, `a*b+c`, `Sin`, `Pow`, `Exp` |

- Cause: .NET uses FMA for these only if the CPU features are enabled at compile time; our AOT build targets a baseline without AVX2/FMA. JIT with `DOTNET_EnableAVX2=0` gives exactly the AOT results. **[run]**
- Simulation code uses them: `Src/Icicle.Physics/FollowCamera.cs:85`, `PhysicsVolumes.cs:84`, and `float.Lerp(player.Stride…)` in the ThirdPerson template. **[read]**
- .NET also documents that `MathF.Sin` may differ between operating systems. **[read]** [MathF.Sin](https://learn.microsoft.com/en-us/dotnet/api/system.mathf.sin)
- The contract only promises the same result for the same build, so this is not a contract bug. It does decide where a crash file can be opened.

## 4. What an App holds, and whether it can be put back today

"Yes" means captured and restored exactly by code that exists now. All **[read]** unless marked.

| State | Where | Today |
|---|---|---|
| Component data in chunks | `Src/Icicle.Core/Ecs/World.cs:101-244` | Copy out: easy (one block per chunk). Put back: **no API**. Through a Scene: values yes, ids and order no |
| Object components | `World.cs:107,127-133` | References only; a value the Game changes in place would show the present |
| Entity ids, free list, row and archetype order, root order | `World.cs:341-407, 772-838` | **No**; a Scene load gives new ones |
| Change ticks and each System's last-run tick | `Ecs/Query.cs:162-233`, `Ecs/Executor.cs:236-243` | **No** |
| Messages and reader positions | `Ecs/Message.cs:218-242, 377, 429-445` | **No**; lost by a Scene save |
| Commands | `Ecs/Executor.cs:768-844` | Nothing to save: empty between Steps |
| Time, FixedTime with its remainder, Rng | `App/TimeAndRng.cs:47-70` | **Yes** |
| Game clock, Step number, "Startup has run" | `TimeAndRng.cs:7-35`, `App/Perf.cs:43`, `App/App.cs:127` | Partly; a rebuilt App runs Startup again |
| Input held down, pointer, action values | `Input/InputActions.cs:284-300` | **No**; can be rebuilt by feeding the events again |
| Asset handles and commit queue | `Assets/AssetSystem.cs:1155-1160, 1830-1920` | Valid only inside the same App |
| World streaming | `Scenes/WorldStreaming.cs:57, 257-286` | **No** |
| **Volumes: elapsed, active, fired once** | `Spatial/Volume.cs:133-155` | **No, silently.** After a load, "once" triggers fire again and cooldowns are lost |
| State trees, Logic | `Logic/StateTreePlugin.cs:16-22` | **Yes** |
| Animation players and controllers | `Src/Icicle.Animation/Animation.cs:262-369` | **Yes**, except rest poses in a static cache (`:1485-1546, 2260-2263`): a load in mid-blend takes the blended pose as rest |
| VRM spring bones | `Src/Icicle.Vrm/Vrm.cs:90-101` | **Yes** |
| **Physics World** (contacts, impulses, sleep timers, characters) | `Native/Jolt/IcicleJolt.cpp:596-720` | **No.** The C interface (`IcicleJolt.h:300-448`) has no save or restore. ADR-0022 left it out until replay or rollback needs it |
| Physics sync tables, `StepPoses`, `CharacterState` | `Src/Icicle.Physics/PhysicsSync.cs:39-96`, `PhysicsComponents.cs:65-78, 166-194` | **No**; not in a Scene. Templates read the ground state to allow a jump |
| Navigation path cache | `Src/Icicle.Physics/Nav/NavPlugin.cs:17-49, 305-315` | **No**; a new search may give another path |
| Audio sources | `Src/Icicle.Audio/AudioSchema.cs:213-229` | State and time yes; one-shot voices no |
| Particles | `Src/Icicle.Particles/ParticlesEcs.cs:80-93`, `ParticleSim.cs:1070-1076` | Settings yes; live particles are on the GPU. Picture only |
| Temporal history, GI, shadow pages | `Src/Icicle.Render/Frame/Views.cs:416-421` | Converges again. No explicit "cut" request exists; a jump needs one |
| UI trees, focus | `Src/Icicle.UI/UiPlugin.cs:152-222` | **No**; the Game holds the trees |
| Console values | `App/ConsoleVariables.cs:111-117` | **No**; not in recordings |
| **Game closures, statics, object resources** | `FollowCamera.cs:16-25`; `Templates/ThirdPerson/Src/Game.cs:134`; `Templates/Platformer/Src/Game.cs:46-47`; `Examples/LanternTrail/Src/Game.cs:25, 66-91` | **No, and the engine cannot see them** |
| Player storage on disk | `Src/Icicle.Host.Native/NativeStorage.cs:37-62` | Outside; a replay that reads it may differ |

**Existing helpers**
- `SceneCodec.SaveScene` / `LoadScene` (`Scenes/SceneCodec.cs:586-677, 1138-1162`): values only. It lists what it could not cover.
- `WorldHasher`: ignores ids and row order by design. Equal hashes do **not** prove an exact restore.
- `host.rebuild_app` (`NativeAppHost.cs:712-815`): Scene save and load into a new App. It carries the same losses.
- `DiffRunsAsync` (`Src/Icicle.Host.Native/HeadlessRunner.cs:610`): finds the first diverging frame of two runs and lists the differences. Directly reusable.
- `RollbackSession`: only for a plain value the Game supplies. It cannot hold a World.

## 5. Options for the Editor

Measured with Transform, GlobalTransform and two small Game components; no hierarchy, physics or drawing. **[run]**

| | 200 entities | 50,000, all moving | 50,000, 10% moving |
|---|---|---|---|
| World data | 47 KB | 9.2 MB | 9.2 MB |
| The Step itself | 0.03 ms | 6.2 ms | 0.15 ms |
| Raw copy | 0.001 ms | 0.12 ms | 0.14 ms |
| Difference to the previous Step, brotli 1 | 3 KB, 0.1 ms | 718 KB, 7.3 ms | 82 KB, 1.7 ms |
| World Hash | 0.3 ms | 16.3 ms | 13.2 ms |
| Scene save / load | 1.5 / 2.2 ms | 356 / 368 ms | not kept / 434 ms |

The entity table adds about 2.4 MB at 50,000. **[calc]** A real Game has more components, so treat these as lower bounds.

Costs below are **[calc]** at 60 Steps per second.

| | A. Snapshot, restore, continue | B. Run again from the start | C. Snapshots and running again | D. Record for viewing |
|---|---|---|---|---|
| Any Game code | No: closures and hidden state | Any **deterministic** Game | No, same as A | **Yes** |
| Extra work per Step | the copy, plus Jolt state | inputs, and a hash now and then | near zero; one snapshot per second | the copy; compression on another thread |
| Memory, small game, 5 min | 53 MB | about 1 MB | 14 MB raw | 53 MB |
| Memory, 50,000 entities | 4.9 to 43 MB/s | about 1 MB per 5 min | 9.2 MB/s raw, 1.6 MB/s compressed | 4.9 to 43 MB/s |
| Going to a point 5 min in | instant | 0.5 s small; 2.7 s to 112 s at 50,000 | at most 60 Steps | instant |
| Breaks on | everything marked No in section 4 | unrecorded edits, code or files changed during Play, player storage, outside services | both lists | nothing; but only recorded data is visible |
| New engine code | large: World restore, Jolt save, hooks for Games | small | largest | medium |

A 256 MB limit for D holds about 24 minutes of the small game, 52 s at 50,000 with 10% moving, or 6 s with everything moving. **[calc]**

## 6. Which to pick **[opinion]**

### Look at the past: D

- Keep a ring of World images with a fixed memory limit. Show how far back it reaches, and drop the oldest.
- Store component data, the entity table and plain resources. Encode object components by value.
- **Show the image in a separate App in Edit mode; do not write it into the paused Play App.** Edit mode already skips Simulation Systems (`CliFlags.cs:318`), and the host already runs several Apps. The Play App stays untouched, so Resume is exact with nothing to prove.
- Writing into the Play App looks simpler but is a trap. The renderer finds moved objects through change ticks (`MeshRenderer.cs:230-233`), so the ticks must be raised to make the past visible. Physics uses the same ticks to pick up moved bodies and new impulses (`PhysicsSync.cs:403-418`), so Resume would act on them.
- Still to solve: asset handles belong to one App, so images need them translated; entity ids in the viewer must match for selection to hold; the view needs a "cut" that resets temporal history. I did not prototype any of these. **[open]**
- Say in the panel that particles, sound and GI are not from the past.

### Continue from the past: B

- Keep the start Scene that `sceneFrom` already produces, the seed, and the per-Step record. Build a new App, run it without drawing to the chosen Step, compare hashes on the way, then make it the Play App.
- Edits made during Play must go into the recording as calls. Until they do, refuse to continue from a point after the first edit, and say why.
- If the hashes differ, stop and name the Step.
- Hash every 60th Step, not every Step. Then the cost is small even at 50,000.
- If long sessions prove too slow, add checkpoints then. A second App parked some Steps behind is a checkpoint that needs no restore code.

### Not now: A and C

Go there only if online rollback is wanted. Then the order is: Jolt save and restore in the C interface, volume state moved into components, a World restore, and a sync test like GGPO's or Factorio's heavy mode to find the rest.

## 7. What a published game should write **[opinion]**

**When**
- Write each Step's time step and input **before** the Step runs, so the failing Step is in the file.
- Append to disk about once a second, so a native crash loses at most that. A clean exit deletes the file.
- On an exception, close the file with the failure record.

**Where:** `crash/` in the game's own player storage folder. Keep the last three.

| System | Folder |
|---|---|
| Windows | `%APPDATA%\icicle\project-<storageId>\crash\` |
| Linux | `~/.local/share/icicle/project-<storageId>/crash/` |
| macOS | `~/Library/Application Support/icicle/project-<storageId>/crash/` |

Send nothing by itself. The failure dialog names the file and offers to open the folder. The dialog today only offers restart (`Native/Desktop/Src/restart.cpp:16`) and does nothing on macOS. The web build has no such folder and needs its own decision.

**Contents**
- Format version; build identity that covers the executable, profile and platform.
- Failure code, Step, exception type, method names of the stack. Whether AOT stacks give usable names in our build is **[open]**.
- OS, CPU features, GPU, executor, thread count.
- Seed, start Scene path, time steps, inputs, asset commits, a hash every 60 Steps, the count of inputs left out.
- Whether the Game read player storage, since the replay may then differ.

**Size:** at most about 0.2 MB per minute compressed (**[run]**, today's text format with a hash in every Step); less with sampled hashes. A one-hour session is about 13 MB. **[calc]** A recording must reach back to the start, so a length limit makes the file unreplayable. When the limit is hit, say so in the file.

**How the author opens it**
1. With the **same published executable**: `<game> --replay <file>`. It runs to the failing Step. This is the only way that gives the same floats. It needs a replayer that works without Inspection.
2. In the Editor, by running the source at that version. Useful for seeing the World, but it may diverge; report the first differing Step.
3. Authors must keep the builds they ship. Factorio has the same limit.

Alternative worth a decision: make AOT and JIT agree by not using the three functions in simulation code. Then the Editor could open crash files directly, on the same OS. Game code can still call them, so this needs a rule or an analyzer.

**Must be left out**

| Leave out | Why |
|---|---|
| Typed text, IME, clipboard, dropped files | Already left out today, except the next row |
| The **character** of a key; keep the physical key only | Stored today. A Game reading raw keys for a name would leak it. Physical keys still allow a guess, so also omit keys while a text field has focus |
| Exception message and log lines | Hold paths and Game text. Give the author a way to opt in per message |
| Absolute paths, user name, machine name, environment variables | Unreal and Factorio logs show how they get in |
| Player save contents | Ask the player before adding |
| Minidumps | Can hold anything in memory |
| Wall-clock time | Not needed to replay |

For the failing Step, "was this key typed into a field" may not be decided yet when it is written. If a field has focus, leave the key out and count it.

## 8. Found on the way

1. **The recorder loses the failing Step.** Worth fixing whatever is chosen; it also affects `icicle desktop --record` today.
2. **Key characters are in recordings** that authors are already told they can share (`docs/gameplay.md:126` asks them to check first).
3. **Volume "once" and cooldown state is lost** by a Scene load, and so by `host.rebuild_app` after a code change. Not reproduced in a running Game.
4. **JIT and AOT differ** on `Lerp` and matrix transforms.

## 9. Not verified

- No prototype of the viewer App, of taking over a re-run App, or of `--replay` in a published game.
- Costs exclude physics, hierarchy, many components and drawing. The re-run times are Step time times count.
- Jolt sizes come from reading `SaveState`, not from a measured buffer.
- Floats compared on one x64 Linux machine only; not Windows, ARM, or the browser.
