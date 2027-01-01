# Commands

What `icicle <command> --help` prints. Written by a test from the engine itself, do not edit.

## run

```text
Usage: icicle run <Game.cs | projectDir> [flags]
Runs a Game headless and prints its Run Result.
  --mode edit|play                     Runs Simulation Systems in play only
  --without <plugin> ...               Leaves a Plugin out
  --config <plugin>=<JSON object> ...  A Plugin's config
  --scene <file>                       A Scene file from the Project root, or from the Game module's folder; the start Scene by default
  --assets <dir>                       The directory of the assets, from the working directory; the Project's by default
  --baked                              Requires pre-packaged content/*.icpak archives
  --seed <n>                           The random seed; by default that of the Project's icicle.app options, else 0
  --executor auto|single|parallel      auto, single or parallel
  --threads <n>                        Task Pool Workers, 1 to 256; more than 1 picks the Parallel Executor
  --adapter software|hardware          The GPU; hardware by default in a native window, else software
  --frames <n>                         Steps to run; the Run Script's last frame by default, or 1
  --dt <seconds>                       Seconds per Step; 1/60 by default
  --script <file> ...                  A Run Script, or the recording of a published game that failed; with --players one for each, in their order
  --players <n>                        How many play the game together, each in an App of its own and without a delay; it fails at the first difference between their Worlds
  --shot <frame>[:name] ...            Screenshots a frame
  --out <dir>                          Where shots are written, relative to the Project; .icicle/out by default
  --golden <dir>                       The Golden Images shots are compared with
  --tolerance <threshold>,<ratio>      How far a shot may be from its Golden Image
  --expect-hash <hash>                 The World Hash the run must end with
  --hash-every <n>                     Records the World Hash of every n-th frame, for icicle diff
  --draw-every <n>                     Draws only every n-th frame and those that an input or a call needs; the World comes out the same
  --sync-test <n>                      Goes back n Steps after every Step, plays them again and fails when the World comes out different: it finds what a game keeps outside of it
  --save <file>                        Where to write the end Scene
  --read-only                          Refuses write and control methods during the Run Script
  --log <file>                         Where to write the log; stderr by default
  --report <file>                      Where to copy the Run Result to
```

## serve

```text
Usage: icicle serve <Game.cs | projectDir> [flags]
Serves a Game's Inspection Protocol over stdio, or HTTP with --http; it starts paused.
  --mode edit|play                     Runs Simulation Systems in play only
  --without <plugin> ...               Leaves a Plugin out
  --config <plugin>=<JSON object> ...  A Plugin's config
  --scene <file>                       A Scene file from the Project root, or from the Game module's folder; the start Scene by default
  --assets <dir>                       The directory of the assets, from the working directory; the Project's by default
  --baked                              Requires pre-packaged content/*.icpak archives
  --seed <n>                           The random seed; by default that of the Project's icicle.app options, else 0
  --executor auto|single|parallel      auto, single or parallel
  --threads <n>                        Task Pool Workers, 1 to 256; more than 1 picks the Parallel Executor
  --adapter software|hardware          The GPU; hardware by default in a native window, else software
  --http [[host:]port]                 Serves the Inspection Protocol on this machine; port 15710 by default, 0 picks a free one
  --read-only                          Refuses write and control methods over the protocol
  --stdio                              Serves over stdio, as without --http
```

## rpc

```text
Usage: icicle rpc <method> [params JSON] [flags]
Calls one method of a served App.
  --url <endpoint>  The App's endpoint, or auto[/<appId>] for the Project's Endpoint File's; port 15710 by default
  --project <dir>   The Project --url auto reads; the working directory by default
  --timeout <ms>    How long to wait for the answer
  --stdin           Read params JSON from stdin instead of a positional argument
```

## schema

```text
Usage: icicle schema <Game.cs | projectDir> [flags]
Prints a Game's Registry, Scene, and RPC schemas.
  --mode edit|play                     Runs Simulation Systems in play only
  --without <plugin> ...               Leaves a Plugin out
  --config <plugin>=<JSON object> ...  A Plugin's config
  --out <file>                         Writes the schema JSON to a file instead of stdout
```

## diff

```text
Usage: icicle diff <a.json | dirA> <b.json | dirB>
Names the first frame two --hash-every Run Results or run output directories part at.
```

## bake

```text
Usage: icicle bake [projectDir] [flags]
Bakes a Project's Assets for release.
  --out <dir>          Where to bake into; <dir>/dist by default
  --timestamp <int64>  Positive 64-bit build timestamp (Int64); current UTC Unix ms by default
```

## publish

```text
Usage: icicle publish [projectDir] [flags]
Publishes a desktop or web bundle, or exports an Android or iOS project.
  --target <desktop|web|android|ios>  desktop (default) or web bundle, android or ios project
  --profile <aot|split>               aot (full AOT, default) or split (desktop only: R2R engine + game DLL in content/*.icpak)
  --out <dir>                         Where to write the published bundle; <projectDir>/release by default
  --name <name>                       Name of the published bundle; the Project folder name by default
  --timestamp <int64>                 Positive 64-bit base content pack build timestamp (Int64); current UTC Unix ms by default
  --rid <rid>                         Target runtime identifier for desktop bundles (e.g. linux-x64, win-x64, osx-arm64)
  --no-bake                           Skip baking Assets before publishing (desktop aot only)
  --wasm-threads                      Enable WebAssembly multithreading (WasmEnableThreads); web bundles only
  --include-fonts                     Always link built-in embedded fonts even without detected UI/text usage
  --dev-console                       Let players open the Dev Console with ` and change settings of the running game; links the built-in fonts
  --no-splash                         Do not show the logo and the name of the engine while the game starts
  --no-crash-recordings               Keep no recording on the computer of the player when the game fails (desktop only)
```

## patch

```text
Usage: icicle patch [projectDir] [flags]
Generates an incremental merged .icpak patch against a base release.
  --base <path>                 Base bundle directory (containing content/*.icpak), directory of *.icpak files, or single .icpak path (may be left out with --asset/--assembly/--delete; then nothing checks that the release can take the patch)
  --out <path>                  Output directory (writes patch-<timestamp>.icpak) or explicit *.icpak file path; <projectDir>/patches by default
  --asset <path|dir/> ...       Asset file path or directory prefix to include selectively (repeatable; rejects .cs source files)
  --assembly <Name.dll> ...     Compiled customer assembly (*.dll) to include selectively at assembly granularity (repeatable)
  --delete <path|Name.dll> ...  Explicit deleted tombstone (asset path or *.dll assembly name; repeatable)
  --timestamp <int64>           Positive 64-bit build timestamp (Int64; strictly greater than base highest when --base is set; current UTC Unix ms by default)
  --name <name>                 Bundle name override (defaults to base gameEntry assembly stem or Project folder name)
  --assets-only                 Diff and package Assets only without rebuilding customer assemblies; a release published with --profile aot or for the web takes nothing else
```

## preview

```text
Usage: icicle preview [dir] [flags]
Serves a published Web bundle over HTTP with COOP/COEP headers for SharedArrayBuffer.
  --port <port>  Port to bind; 4173 by default (0 picks a free port)
  --host <host>  Host to bind; 127.0.0.1 by default
```

## relay

```text
Usage: icicle relay [flags]
Brings the players of a Game together who play it over a network. Behind a web server that does TLS, it serves a Web Game too.
  --port <port>     Port to listen on; 7777 by default (0 picks a free port)
  --host <address>  Address of this computer to listen on; 127.0.0.1 by default, which only this computer reaches, and 0.0.0.0 is every network
```

## ids

```text
Usage: icicle ids [projectDir] [--list | --check | --fix]
Gives each file of a Project an Asset Id, and refers by it where a file refers by path.
  --list   Print the Asset Id of each file instead
  --check  Write nothing: list what is left to settle, broken references and a missing storage ID too, and exit 1 if any is
  --fix    Give project.icicle a storage ID if it has none, and let the file with the shortest path keep an Asset Id several files came with
```

## new

```text
Usage: icicle new <dir> [flags]
Creates a Project from a Project Template.
  --template <name>  The Project Template to start from: empty, 3d, 2d, first-person, third-person or platformer; 3d by default
  --example <name>   The Example to copy instead: star-catch, tidal-station, dawn-cloister, night-watch, lantern-trail, lake-lights, cliff-gate, crowd, physics-pile, orrery, swarm, feature-gallery or benchmark
```

## desktop

```text
Usage: icicle desktop <Game.cs | projectDir> [flags]
Runs a Game in a native window.
  --mode edit|play                     Runs Simulation Systems in play only
  --without <plugin> ...               Leaves a Plugin out
  --config <plugin>=<JSON object> ...  A Plugin's config
  --scene <file>                       A Scene file from the Project root, or from the Game module's folder; the start Scene by default
  --assets <dir>                       The directory of the assets, from the working directory; the Project's by default
  --baked                              Requires pre-packaged content/*.icpak archives
  --seed <n>                           The random seed; by default that of the Project's icicle.app options, else 0
  --executor auto|single|parallel      auto, single or parallel
  --threads <n>                        Task Pool Workers, 1 to 256; more than 1 picks the Parallel Executor
  --adapter software|hardware          The GPU; hardware by default in a native window, else software
  --headless                           Hides the native window
  --upscaler <upscaler>                auto, none, tsr, wgsl-fsr1, wgsl-fsr, dlss, fsr3, fsr4, xess, directsr or metalfx
  --quality <preset>                   nativeAA, ultraQuality, quality, balanced, performance or ultraPerformance
  --sharpness <0..1>                   The upscaler's sharpening
  --frames <n>                         Closes after n frames
  --dt <seconds>                       Seconds per frame; real time by default
  --width <pixels>                     The window's width
  --height <pixels>                    The window's height
  --title <text>                       The window's title
  --http [[host:]port]                 Serves the Inspection Protocol on this machine; port 15710 by default, 0 picks a free one
  --read-only                          Refuses write and control methods over the protocol
  --record <file.run>                  Records Play input, timing and World Hashes in a Run Script
```

## editor

```text
Usage: icicle editor [projectDir | Game.cs] [flags]
Opens the Editor, main in Edit Mode, on the Start Screen without a Project.
Input methods work on X11 only: not on native Wayland, Windows or macOS.
  --mode edit|play                     Runs Simulation Systems in play only
  --without <plugin> ...               Leaves a Plugin out
  --config <plugin>=<JSON object> ...  A Plugin's config
  --scene <file>                       A Scene file from the Project root, or from the Game module's folder; the start Scene by default
  --assets <dir>                       The directory of the assets, from the working directory; the Project's by default
  --baked                              Requires pre-packaged content/*.icpak archives
  --seed <n>                           The random seed; by default that of the Project's icicle.app options, else 0
  --executor auto|single|parallel      auto, single or parallel
  --threads <n>                        Task Pool Workers, 1 to 256; more than 1 picks the Parallel Executor
  --adapter software|hardware          The GPU; hardware by default in a native window, else software
  --http [[host:]port]                 Serves the Inspection Protocol on this machine; port 15710 by default, 0 picks a free one
  --read-only                          Refuses write and control methods over the protocol
  --theme <id>                         The Editor's Theme, for this session
  --density default|compact            The Editor's density, for this session
  --locale <tag>                       The Editor's language, for this session: en-US, zh-CN, en-XA
  --ui-scale <0.75..2>                 The Editor's UI scale, for this session
  --serve                              Serves the Editor over HTTP without a window, so it takes no window flags
  --headless                           Hides the native window
  --upscaler <upscaler>                auto, none, tsr, wgsl-fsr1, wgsl-fsr, dlss, fsr3, fsr4, xess, directsr or metalfx
  --quality <preset>                   nativeAA, ultraQuality, quality, balanced, performance or ultraPerformance
  --sharpness <0..1>                   The upscaler's sharpening
  --frames <n>                         Closes after n frames
  --dt <seconds>                       Seconds per frame; real time by default
  --width <pixels>                     The window's width
  --height <pixels>                    The window's height
  --title <text>                       The window's title
  --no-http                            Disables the local HTTP inspection endpoint in windowed mode
```

## editor-shot

```text
Usage: icicle editor-shot <projectDir> | --demo --out <dir> [flags]
Runs main and the Editor App headlessly, sets each named state via RPC, and writes screenshots to --out.
  --demo                       Shoots the 3D Project Template
  --out <dir>                  Where to write the screenshots
  --theme <id>[,<id>]|all      User Theme ids, or built-in ones, all of these by default: glacier, glacier-light, basalt, glacier-contrast
  --size <width>x<height>      1600x900 by default
  --ui-scale <factor>          The Editor's UI scale, 0.75 to 2; 1 by default
  --scale <s>[,<s>]            Shoots <size> logical pixels at each UI scale to <out>/<theme>-<state>@<s>x.png
  --locale <tag>[,<tag>]|all   en-US by default; one of en-US, zh-CN, en-XA
  --state <state>[,<state>]    default by default; one of default, selected, hover, tooltip, focus, palette, console, toast, animate, anim-graph, vfx, vfx-graph, menu, menu-scroll, palette-assets, palette-help, layout-pick, drag, drag-row, start, fields, timeline, cutscene, cutscene-shot, material, theme-editor, play, settings, keymap, settings-viewport, project-settings, project-rendering, publish, field-menu, assets, code, prototype, console-editor, play-viewport, play-past, stats
  --adapter software|hardware  software by default
  --hide-stats                 Hides the FPS/frame stats overlay
```

## theme

```text
Usage: icicle theme list [--json] | check <id | file.toml> [--json] | init <id> [flags]
Lists, checks, or creates Themes.
  --json             Prints JSON
  --extends <id>     Parent theme id for `theme init`
  --mode dark|light  Base mode for `theme init` (dark or light)
  --name <text>      Display name for `theme init`
  --out <file>       Output file path for `theme init`
```

## bench

```text
Usage: icicle bench [Game.cs | projectDir] [flags]
Runs micro-benchmarks and/or end-to-end Project stress benchmarks and emits JSON/Markdown reports.
  --mode edit|play                     Runs Simulation Systems in play only
  --without <plugin> ...               Leaves a Plugin out
  --config <plugin>=<JSON object> ...  A Plugin's config
  --scene <file>                       A Scene file from the Project root, or from the Game module's folder; the start Scene by default
  --assets <dir>                       The directory of the assets, from the working directory; the Project's by default
  --baked                              Requires pre-packaged content/*.icpak archives
  --seed <n>                           The random seed; by default that of the Project's icicle.app options, else 0
  --executor auto|single|parallel      auto, single or parallel
  --threads <n>                        Task Pool Workers, 1 to 256; more than 1 picks the Parallel Executor
  --adapter software|hardware          The GPU; hardware by default in a native window, else software
  --suite <name|all> ...               Micro-benchmark id, category prefix (e.g. ecs, physics, importer, ui, text), or all
  --stress <name|all> ...              Loads of the Benchmark Example, comma-separated, or all
  --tier smoke|heavy|extreme           Pressure tier: smoke, heavy or extreme; smoke by default
  --warmup <n>                         Warmup iterations or frames before measurement
  --iterations <n>                     Measured iterations for micro-benchmarks
  --frames <n>                         Measured Steps for Project benchmarks
  --dt <seconds>                       Seconds per Step for Project benchmarks; 1/60 by default
  --pass-timing                        Enables per-pass GPU timestamp queries when supported
  --gpu-sync                           Waits for submitted GPU work after each measured Step
  --list                               Lists the micro-benchmarks and the loads of the Benchmark Example as JSON
  --out <file>                         Writes the JSON benchmark report to a file
  --markdown <file>                    Writes a Markdown summary report to a file
  --compare <baseline.json>            Compares results against a previously saved JSON benchmark report
```

## mcp

```text
Usage: icicle mcp <projectDir | Game.cs> [flags]
Serves the Model Context Protocol (MCP) over stdio, starting a headless App or attaching via --url <endpoint> [projectDir | Game.cs].
  --url <endpoint>                     A running App's endpoint; auto or auto/<appId> reads it from the Project's .icicle/endpoint.json
  --read-only                          Refuses write and control methods
  --timeout <ms>                       How long to wait for each answer
  --mode edit|play                     Runs Simulation Systems in play only
  --without <plugin> ...               Leaves a Plugin out
  --config <plugin>=<JSON object> ...  A Plugin's config
  --scene <file>                       A Scene file from the Project root, or from the Game module's folder; the start Scene by default
  --assets <dir>                       The directory of the assets, from the working directory; the Project's by default
  --baked                              Requires pre-packaged content/*.icpak archives
  --seed <n>                           The random seed; by default that of the Project's icicle.app options, else 0
  --executor auto|single|parallel      auto, single or parallel
  --threads <n>                        Task Pool Workers, 1 to 256; more than 1 picks the Parallel Executor
  --adapter software|hardware          The GPU; hardware by default in a native window, else software
```
