using System.Collections.Frozen;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Icicle.Core.Protocol;

/// <summary>Built-in core Inspection Protocol JSON-RPC 2.0 methods registered by <see cref="InspectionPlugin"/>.</summary>
public static class CoreInspectionMethods
{
    private static JsonObject Empty => JsonSchemaValidator.EmptyObjectSchema();
    private static JsonObject Open => JsonSchemaValidator.OpenObjectSchema();
    private static JsonObject Str => JsonSchemaValidator.StringSchema();
    private static JsonObject Bool => JsonSchemaValidator.BoolSchema();
    private static JsonObject Num => JsonSchemaValidator.NumberSchema();
    private static JsonObject Int0 => JsonSchemaValidator.IntegerSchema(0);
    private static JsonObject Since => Int0.WithDefault(0);
    private static JsonObject Off => Bool.WithDefault(false);

    private static uint FrameOf(App app) => app.World.GetResource(CoreResources.Time).Frame;

    public static IReadOnlyList<InspectionMethodDefinition> All { get; } = BuildAll();

    private static IReadOnlyList<InspectionMethodDefinition> BuildAll() =>
    [
        // app.*
        AppInfo,
        AppPause,
        AppResume,
        AppStep,
        // play.*
        PlayHistory,
        PlayShowStep,
        // registry.* & schedule.*
        RegistrySchema,
        RegistryReportMethod,
        ScheduleReportMethod,
        // perf.*
        PerfRead,
        PerfMemory,
        PerfProfile,
        PerfProfiles,
        // log.* & screen.*
        LogRead,
        ScreenPrint,
        ScreenClear,
        ScreenRead,
        // world.*
        WorldHierarchy,
        WorldGetComponents,
        WorldQuery,
        WorldApply,
        WorldSpawnEntity,
        WorldDespawnEntity,
        WorldInsertComponents,
        WorldRemoveComponents,
        WorldMutateComponents,
        WorldReparentEntity,
        WorldDuplicate,
        WorldHash,
        WorldDetailMethod,
        WorldGetResources,
        WorldInsertResources,
        WorldChangesMethod,
        WorldReadMessages,
        WorldWriteMessages,
        // scene.*
        SceneSchemaMethod,
        SceneSave,
        SceneLoad,
        SceneCopyComponents,
        ScenePasteComponents,
        SceneInstanceOverridesMethod,
        SceneInstanceRevertOverrideMethod,
        SceneInstanceSetOverrideMethod,
        SceneInstanceApplyToSourceMethod,
        // asset.*
        AssetList,
        AssetResolve,
        AssetJobsMethod,
        AssetInfoMethod,
        AssetLoad,
        AssetReload,
        AssetRelease,
        AssetRead,
        AssetWrite,
        AssetPreview,
        AssetConfigure,
        AssetMove,
        AssetCopy,
        AssetExtract,
        AssetDelete,
        AssetIds,
        AssetAssignIds,
        AssetReferrersMethod,
        AssetUnreferenced,
        AssetChangesMethod,
        AssetFileChanges,
        AssetFile,
        AssetImporters,
        AssetKinds,
        AssetBrokenRefs,
        // input.*
        InputSend,
        InputState,
        InputBindings,
        InputBind,
        // storage.*
        StorageList,
        StorageGet,
        StorageSet,
        StorageRemove,
        StorageClear,
    ];

    // -------------------------------------------------------------------------
    // app.*
    // -------------------------------------------------------------------------

    private static InspectionMethodDefinition AppInfo => InspectionMethodDefinition.DefineSync(
        "app.info",
        "Returns metadata, mode, host, executor, thread count, pause state, frame, and elapsed time of this App. frame and time are the simulation clock: Edit Mode Steps do not advance them.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var app = ctx.App;
            var time = app.World.GetResource(CoreResources.Time);
            var paused = AppDriver.GetPaused(app);
            var obj = new JsonObject
            {
                ["instance"] = app.Instance,
                ["mode"] = app.Mode == AppMode.Edit ? "edit" : "play",
                ["seed"] = app.Seed,
                ["host"] = app.Host.Name ?? "headless",
                ["executor"] = app.ExecutorKind,
                ["threads"] = app.Threads,
                ["frame"] = time.Frame,
                ["time"] = (double)time.Elapsed,
            };
            if (paused.HasValue) obj["paused"] = paused.Value;
            return obj;
        });

    private static InspectionMethodDefinition AppPause => InspectionMethodDefinition.DefineSync(
        "app.pause",
        "Stops the Driver stepping the App, which app.step then advances by hand; an App without a Driver only steps by hand, paused or not. app.info tells paused.",
        InspectionEffect.Control,
        Empty,
        Open,
        static (_, ctx) =>
        {
            AppDriver.Pause(ctx.App);
            return new JsonObject { ["frame"] = FrameOf(ctx.App) };
        });

    private static InspectionMethodDefinition AppResume => InspectionMethodDefinition.DefineSync(
        "app.resume",
        "Lets the Driver, if the App has one, step the App in real time again.",
        InspectionEffect.Control,
        Empty,
        Open,
        static (_, ctx) =>
        {
            AppDriver.Resume(ctx.App);
            return new JsonObject { ["frame"] = FrameOf(ctx.App) };
        });

    private static InspectionMethodDefinition AppStep => InspectionMethodDefinition.DefineSync(
        "app.step",
        "Manually steps the App by one or more frames (requires paused Driver if a Driver is attached). The returned frame and time are the simulation clock, which Edit Mode Steps do not advance.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["frames"] = JsonSchemaValidator.IntegerSchema(1).WithDefault(1),
            ["dt"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["default"] = 1.0 / 60.0 },
            ["hash"] = Off,
        }),
        Open,
        static (p, ctx) =>
        {
            var frames = p.Integer("frames");
            var dt = p.Number("dt");
            var drv = AppDriver.TryGet(ctx.App);
            if (drv is not null)
                drv.ManualStep(frames, dt);
            else
                for (var i = 0; i < frames; i++) ctx.App.Step(dt);

            var time = ctx.App.World.GetResource(CoreResources.Time);
            var obj = new JsonObject
            {
                ["frame"] = time.Frame,
                ["time"] = (double)time.Elapsed,
            };
            if (p.Bool("hash")) obj["hash"] = WorldHasher.Compute(ctx.App.World).Hash;
            return obj;
        });

    // -------------------------------------------------------------------------
    // play.*
    // -------------------------------------------------------------------------

    private static StepHistory HistoryOf(App app) => app.History
        ?? throw new IcicleError(IcicleErrorCodes.BadState, "The App keeps no past Steps.", hint: "host.create_app with history true makes one that does, as the Editor does to play.");

    private static InspectionMethodDefinition PlayHistory => InspectionMethodDefinition.DefineSync(
        "play.history",
        "Tells which past Steps the App still has to look at: the first and last one, the one shown (null in the present), and the bytes they take of the limit. host.continue_app can go on from the Steps up to continuesTo; missing is the change after it that no run from the start would do again, and continuing the Steps such a run has made so far.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var history = HistoryOf(ctx.App);
            return new JsonObject
            {
                ["first"] = history.First,
                ["last"] = history.Last,
                ["shown"] = history.Shown,
                ["bytes"] = history.Bytes,
                ["limit"] = history.Limit,
                ["continuesTo"] = history.ContinuesTo,
                ["missing"] = history.Missing is { } missing ? new JsonObject { ["step"] = missing.Step, ["kind"] = missing.Kind, ["what"] = missing.What, ["of"] = missing.Of } : null,
                ["continuing"] = history.Continuing,
            };
        });

    private static InspectionMethodDefinition PlayShowStep => InspectionMethodDefinition.DefineSync(
        "play.show_step",
        "Shows a past Step of the paused App as it was, or the present again with null. The World reads as it was then and refuses writes; particles, sound, global illumination and the interface of the game stay those of the present.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["step"] = new() { ["type"] = new JsonArray("integer", "null"), ["minimum"] = 1, ["maximum"] = uint.MaxValue } },
            required: ["step"]),
        Open,
        static (p, ctx) =>
        {
            var history = HistoryOf(ctx.App);
            var step = (uint?)p.LongOrNull("step");
            if (step is not null && AppDriver.GetPaused(ctx.App) == false)
                throw new IcicleError(IcicleErrorCodes.BadState, "The App is running; only a paused App shows a past Step.", hint: "Call app.pause first.");
            history.Show(step);
            var time = ctx.App.World.GetResource(CoreResources.Time);
            return new JsonObject { ["frame"] = time.Frame, ["time"] = (double)time.Elapsed };
        });

    // -------------------------------------------------------------------------
    // registry.* & schedule.*
    // -------------------------------------------------------------------------

    private static InspectionMethodDefinition RegistrySchema => InspectionMethodDefinition.DefineSync(
        "registry.schema",
        "Returns JSON Schema 2020-12 definitions for all registered Components, Resources, and Messages; x-icicle of a Component or Resource names the Plugin that registers it, and of a Component its icon.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var comps = new JsonObject();
            foreach (var e in ctx.App.Registry.GetEntries(ComponentDefinition.Kind).OrderBy(static e => e.Id, StringComparer.Ordinal))
            {
                comps[e.Id] = e.Value.ToJsonSchema(ctx.App.Registry);
                comps[e.Id]!["x-icicle"]!["plugin"] = e.Plugin;
            }
            var ress = new JsonObject();
            foreach (var e in ctx.App.Registry.GetEntries(ResourceDefinition.Kind).OrderBy(static e => e.Id, StringComparer.Ordinal))
            {
                var r = e.Value;
                var meta = new JsonObject { ["version"] = r.Version, ["object"] = r.IsObject, ["state"] = r.IsState, ["plugin"] = e.Plugin };
                var schema = r.IsObject ? new JsonObject { ["title"] = r.Id } : r.Schema.ToJsonSchema(r.Id, ctx.App.Registry);
                schema["x-icicle"] = meta;
                ress[r.Id] = schema;
            }
            var msgs = new JsonObject();
            foreach (var e in ctx.App.Registry.GetEntries(MessageDefinition.Kind).OrderBy(static e => e.Id, StringComparer.Ordinal))
                msgs[e.Id] = e.Value.Schema.ToJsonSchema(e.Id, ctx.App.Registry);
            return new JsonObject { ["components"] = comps, ["resources"] = ress, ["messages"] = msgs };
        });

    private static InspectionMethodDefinition RegistryReportMethod => InspectionMethodDefinition.DefineSync(
        "registry.report",
        "Returns the frozen Registry Report including resolved Plugins, Kinds, Entries, Executor, Backends, and Hash.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) => SerializeRegistryReport(ctx.App.GetRegistryReport()));

    private static InspectionMethodDefinition ScheduleReportMethod => InspectionMethodDefinition.DefineSync(
        "schedule.report",
        "Returns the frozen Schedule Report including linearized Systems, Access, Conflicts, Ambiguities, and Hash.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) => SerializeScheduleReport(ctx.App.GetScheduleReport()));

    // -------------------------------------------------------------------------
    // perf.*
    // -------------------------------------------------------------------------

    private static JsonObject ReadPerfObject(App app, string[]? names)
    {
        var known = app.Registry.GetEntries(PerfCounter.Kind).Where(static e => e.Enabled).OrderBy(static e => e.Id, StringComparer.Ordinal).ToArray();
        for (var i = 0; i < names?.Length; i++)
        {
            if (!known.Any(e => e.Id == names[i]))
                throw IcicleError.UnknownName("perf counter", names[i], known.Select(static e => e.Id), $"names[{i}]", hint: "Call perf.read without names to list every counter.");
        }
        var counters = new JsonObject();
        foreach (var e in known)
            if (names is null || names.Contains(e.Id, StringComparer.Ordinal)) counters[e.Id] = e.Value.Read(app.World);
        var schedMs = new JsonObject();
        foreach (var (k, v) in app.ScheduleTimings.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) schedMs[k] = v;
        var sysMs = new JsonObject();
        foreach (var (k, v) in app.SystemTimings.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) sysMs[k] = v;
        return new JsonObject
        {
            ["frame"] = FrameOf(app),
            ["counters"] = counters,
            ["schedules"] = schedMs,
            ["systems"] = sysMs,
        };
    }

    private static InspectionMethodDefinition PerfRead => InspectionMethodDefinition.DefineSync(
        "perf.read",
        "Reads the perf counters, all or by name, and the latest Schedule/System timings.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["names"] = JsonSchemaValidator.ArraySchema(Str) }),
        Open,
        static (p, ctx) => ReadPerfObject(ctx.App, p.StringsOrNull("names")));

    private static InspectionMethodDefinition PerfMemory => InspectionMethodDefinition.DefineSync(
        "perf.memory",
        "Reads managed heap, GC and process memory of the hosting process (not deterministic).",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, _) =>
        {
            var obj = new JsonObject
            {
                ["gcHeapBytes"] = GC.GetTotalMemory(forceFullCollection: false),
                ["allocatedBytes"] = GC.GetTotalAllocatedBytes(),
                ["gcCounts"] = new JsonArray(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)),
                ["gcPauseMs"] = GC.GetTotalPauseDuration().TotalMilliseconds,
            };
            // Browsers have no process working set and report 0.
            if (Environment.WorkingSet is > 0 and var ws) obj["workingSetBytes"] = ws;
            return obj;
        });

    private static InspectionMethodDefinition PerfProfile => InspectionMethodDefinition.DefineSync(
        "perf.profile",
        "Returns the latest StepProfile with Schedule summaries and System spans.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) => SerializeStepProfile(ctx.App.Profile));

    private static InspectionMethodDefinition PerfProfiles => InspectionMethodDefinition.DefineSync(
        "perf.profiles",
        "Reads retained StepProfile history (last 300 Steps), subscribable via since; spans only when asked for.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["since"] = Since,
            ["limit"] = JsonSchemaValidator.IntegerSchema(1).WithDefault(300),
            ["spans"] = Off,
        }),
        Open,
        static (p, ctx) =>
        {
            var includeSpans = p.Bool("spans");
            var read = ctx.App.Profiles.ReadSince(p.Long("since"), p.Integer("limit"));
            var arr = new JsonArray();
            foreach (var rec in read.Records)
            {
                var o = new JsonObject
                {
                    ["step"] = rec.Step,
                    ["frame"] = rec.Frame,
                    ["startMs"] = rec.StartMs,
                    ["wallMs"] = rec.WallMs,
                    ["schedules"] = SerializeScheduleProfiles(rec.Schedules),
                };
                if (includeSpans) o["spans"] = SerializeSpans(rec.Spans);
                arr.Add((JsonNode?)o);
            }
            return new JsonObject { ["profiles"] = arr, ["cursor"] = read.Cursor };
        });

    // -------------------------------------------------------------------------
    // log.* & screen.*
    // -------------------------------------------------------------------------

    private static InspectionMethodDefinition LogRead => InspectionMethodDefinition.DefineSync(
        "log.read",
        "Reads structured engine log entries from a cursor (subscribable via since).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["since"] = Since,
            ["level"] = JsonSchemaValidator.EnumSchema("debug", "info", "warn", "error").WithDefault("debug"),
            ["source"] = Str,
            ["limit"] = JsonSchemaValidator.IntegerSchema(1),
        }),
        Open,
        static (p, ctx) =>
        {
            var minLevel = p.String("level") switch
            {
                "info" => LogLevel.Info,
                "warn" => LogLevel.Warn,
                "error" => LogLevel.Error,
                _ => LogLevel.Debug,
            };
            var read = ctx.App.Log.Read(p.Long("since"), minLevel, p.StringOrNull("source"), p.IntegerOrNull("limit") ?? int.MaxValue);
            var arr = new JsonArray();
            foreach (var r in read.Records)
            {
                var o = new JsonObject
                {
                    ["frame"] = r.Frame,
                    ["level"] = r.Level.ToString().ToLowerInvariant(),
                    ["source"] = r.Source,
                    ["msg"] = r.Message,
                };
                if (r.Data is not null) o["data"] = r.Data.DeepClone();
                arr.Add((JsonNode?)o);
            }
            return new JsonObject { ["records"] = arr, ["cursor"] = read.Cursor };
        });

    private static InspectionMethodDefinition ScreenPrint => InspectionMethodDefinition.DefineSync(
        "screen.print",
        "Displays an overlay screen message with optional key, duration, sRGB color (each part 0 to 1), and window.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["text"] = Str,
                ["key"] = Str,
                ["duration"] = new JsonObject { ["type"] = new JsonArray((JsonNode?)JsonValue.Create("number"), (JsonNode?)JsonValue.Create("null")), ["minimum"] = 0, ["default"] = ScreenState.DefaultDuration },
                ["color"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 }, ["minItems"] = 3, ["maxItems"] = 3 },
                ["window"] = Str,
            },
            required: ["text"]),
        Open,
        static (p, ctx) =>
        {
            var screen = ctx.App.World.GetObjectResource<ScreenState>(CoreResources.ScreenMessages)!;
            screen.Print(
                p.String("text"),
                p.StringOrNull("key"),
                p.NumberOrNull("duration"),
                p.FloatsOrNull("color", 3) is { } c ? new ScreenColor(c[0], c[1], c[2]) : null,
                p.StringOrNull("window"));
            return new JsonObject { ["ok"] = true };
        });

    private static InspectionMethodDefinition ScreenClear => InspectionMethodDefinition.DefineSync(
        "screen.clear",
        "Clears all screen messages or the one matching key.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["key"] = Str }),
        Open,
        static (p, ctx) =>
        {
            var screen = ctx.App.World.GetObjectResource<ScreenState>(CoreResources.ScreenMessages)!;
            return new JsonObject { ["cleared"] = screen.Clear(p.StringOrNull("key")) };
        });

    private static InspectionMethodDefinition ScreenRead => InspectionMethodDefinition.DefineSync(
        "screen.read",
        "Returns active overlay screen messages.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var screen = ctx.App.World.GetObjectResource<ScreenState>(CoreResources.ScreenMessages)!;
            var arr = new JsonArray();
            foreach (var m in screen.Read())
            {
                var o = new JsonObject
                {
                    ["text"] = m.Text,
                    ["color"] = new JsonArray(
                        (JsonNode?)JsonValue.Create((double)m.Color.R),
                        (JsonNode?)JsonValue.Create((double)m.Color.G),
                        (JsonNode?)JsonValue.Create((double)m.Color.B)),
                    ["remaining"] = m.Remaining.HasValue ? JsonValue.Create(m.Remaining.Value) : null,
                };
                if (m.Key is not null) o["key"] = m.Key;
                if (m.Window is not null) o["window"] = m.Window;
                arr.Add((JsonNode?)o);
            }
            return new JsonObject { ["messages"] = arr };
        });

    // -------------------------------------------------------------------------
    // world.*
    // -------------------------------------------------------------------------

    private static JsonObject ReadHierarchyPayload(World world)
    {
        var arr = new JsonArray();
        void Visit(Entity e, Entity? parent)
        {
            if (!world.TryLocate(e, out var arch, out _, out _)) return;
            var sid = arch.Has(CoreComponents.SceneId) ? world.GetObject<string>(e, CoreComponents.SceneId) : null;
            var o = new JsonObject
            {
                ["entity"] = ValueCodec.EncodeEntityId(e),
                ["parent"] = parent.HasValue ? ValueCodec.EncodeEntityId(parent.Value) : null,
                ["components"] = JsonUtil.StringArray(arch.Components.Select(static c => c.Id).OrderBy(static id => id, StringComparer.Ordinal)),
                ["sceneInstance"] = arch.HasSceneInstance,
            };
            if (sid is not null) o["sceneId"] = sid;
            arr.Add((JsonNode?)o);
            foreach (var child in world.Children(e)) Visit(child, e);
        }
        foreach (var root in world.Roots()) Visit(root, null);
        return new JsonObject { ["entities"] = arr };
    }

    private static JsonObject ReadEntityComponentsPayload(World world, Entity e, IReadOnlyList<string>? names, bool useNames)
    {
        var (arch, _, _) = world.LocateOrThrow(e);
        var byId = ComponentMap(world);
        IEnumerable<ComponentDefinition> selected;
        if (names is null)
        {
            selected = arch.Components.OrderBy(static c => c.Id, StringComparer.Ordinal);
        }
        else
        {
            var list = new List<ComponentDefinition>(names.Count);
            for (var i = 0; i < names.Count; i++)
            {
                if (!byId.TryGetValue(names[i], out var c))
                    throw IcicleError.UnknownName("Component", names[i], byId.Keys, $"components[{i}]");
                if (arch.Has(c)) list.Add(c);
            }
            selected = list;
        }
        JsonNode? RefFmt(Entity target) => FormatEntityRef(world, target, useNames);
        var comps = new JsonObject();
        foreach (var c in selected)
        {
            if (c.IsObject && c.Serializer is null) continue;
            comps[c.Id] = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), RefFmt, e);
        }
        var res = new JsonObject
        {
            ["entity"] = ValueCodec.EncodeEntityId(e),
            ["components"] = comps,
        };
        var sid = ValueCodec.SceneIdOf(world, e);
        if (sid is not null) res["sceneId"] = sid;
        return res;
    }

    private static InspectionMethodDefinition WorldHierarchy => InspectionMethodDefinition.DefineSync(
        "world.hierarchy",
        "Lists live Entities in Hierarchy pre-order.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) => ReadHierarchyPayload(ctx.App.World));

    private static InspectionMethodDefinition WorldGetComponents => InspectionMethodDefinition.DefineSync(
        "world.get_components",
        "Reads an Entity's Component values as JSON.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["components"] = JsonSchemaValidator.ArraySchema(Str),
                ["names"] = Off,
            },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var e = p.Entity(ctx.App.World, "entity");
            return ReadEntityComponentsPayload(ctx.App.World, e, p.StringsOrNull("components"), p.Bool("names"));
        });

    private static InspectionMethodDefinition WorldQuery => InspectionMethodDefinition.DefineSync(
        "world.query",
        "Paginated query returning Entities matching with/without filters, each with its values of the Components select names, those of with when it is left out.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["with"] = JsonSchemaValidator.ArraySchema(Str),
            ["without"] = JsonSchemaValidator.ArraySchema(Str),
            ["select"] = JsonSchemaValidator.ArraySchema(Str),
            ["limit"] = JsonSchemaValidator.IntegerSchema(1).WithDefault(100),
            ["cursor"] = Since,
            ["names"] = Off,
        }),
        Open,
        static (p, ctx) =>
        {
            var w = ctx.App.World;
            var byId = ComponentMap(w);
            var with = ResolveComponents(byId, p, "with") ?? [];
            var without = ResolveComponents(byId, p, "without") ?? [];
            var select = ResolveComponents(byId, p, "select") ?? with;
            var useNames = p.Bool("names");

            var matched = new List<Entity>();
            foreach (var arch in w.Archetypes)
            {
                if (with.Any(c => !arch.Has(c)) || without.Any(c => arch.Has(c))) continue;
                foreach (var chunk in arch.Chunks)
                {
                    foreach (var e in chunk.Entities) matched.Add(e);
                }
            }
            matched.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));

            var page = new JsonArray();
            var offset = (int)Math.Min(p.Long("cursor"), matched.Count);
            var end = (int)Math.Min(p.Long("limit"), matched.Count - offset) + offset;
            JsonNode? RefFmt(Entity t) => FormatEntityRef(w, t, useNames);
            for (var i = offset; i < end; i++)
            {
                var e = matched[i];
                var comps = new JsonObject();
                foreach (var c in select)
                {
                    if (w.TryLocate(e, out var a, out _, out _) && a.Has(c) && (!c.IsObject || c.Serializer is not null))
                        comps[c.Id] = ValueCodec.EncodeComponent(w, c, w.GetRaw(e, c), RefFmt, e);
                }
                var row = new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(e), ["components"] = comps };
                var sid = ValueCodec.SceneIdOf(w, e);
                if (sid is not null) row["sceneId"] = sid;
                page.Add((JsonNode?)row);
            }
            var res = new JsonObject
            {
                ["entities"] = page,
                ["total"] = matched.Count,
            };
            if (end < matched.Count) res["cursor"] = end;
            return res;
        });

    private static InspectionMethodDefinition WorldHash => InspectionMethodDefinition.DefineSync(
        "world.hash",
        "Computes canonical FNV-1a 64-bit World hash and optional per-entity/resource detail.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["detail"] = Off }),
        Open,
        static (p, ctx) =>
        {
            var res = WorldHasher.Compute(ctx.App.World);
            var obj = new JsonObject
            {
                ["frame"] = FrameOf(ctx.App),
                ["hash"] = res.Hash,
                ["uncovered"] = JsonUtil.StringArray(res.Uncovered),
            };
            if (p.Bool("detail"))
                obj["detail"] = SceneCodec.GetWorldDetail(ctx.App.World).ToJson();
            return obj;
        });

    private static InspectionMethodDefinition WorldDetailMethod => InspectionMethodDefinition.DefineSync(
        "world.detail",
        "Returns canonical-order per-entity hashes, component values, and resource values.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) => SceneCodec.GetWorldDetail(ctx.App.World).ToJson());

    private static JsonObject ReadResourcesPayload(World world, JsonFields p)
    {
        var names = p.StringsOrNull("resources");
        var useNames = p.Bool("names");
        var byId = ResourceMap(world);
        IEnumerable<ResourceDefinition> chosen;
        if (names is null)
        {
            chosen = byId.Values.OrderBy(static r => r.Id, StringComparer.Ordinal);
        }
        else
        {
            var list = new List<ResourceDefinition>(names.Length);
            for (var i = 0; i < names.Length; i++)
            {
                if (!byId.TryGetValue(names[i], out var r))
                    throw IcicleError.UnknownName("Resource", names[i], byId.Keys, $"resources[{i}]");
                list.Add(r);
            }
            chosen = list;
        }
        var outObj = new JsonObject();
        foreach (var r in chosen)
        {
            if (r.IsObject && r.Serializer is null) continue;
            outObj[r.Id] = ValueCodec.EncodeResource(world, r, world.GetRawResource(r), t => FormatEntityRef(world, t, useNames));
        }
        return new JsonObject { ["resources"] = outObj };
    }

    private static InspectionMethodDefinition WorldGetResources => InspectionMethodDefinition.DefineSync(
        "world.get_resources",
        "Reads registered Resources as JSON.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["resources"] = JsonSchemaValidator.ArraySchema(Str),
            ["names"] = Off,
        }),
        Open,
        static (p, ctx) => ReadResourcesPayload(ctx.App.World, p));

    private static InspectionMethodDefinition WorldInsertResources => InspectionMethodDefinition.DefineSync(
        "world.insert_resources",
        "Batch-writes one or more Resources via world.apply.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["resources"] = Open },
            required: ["resources"]),
        Open,
        static (p, ctx) =>
        {
            var ops = new JsonArray();
            foreach (var (rid, val) in p.Json("resources")!.AsObject())
            {
                ops.Add((JsonNode?)new JsonObject
                {
                    ["op"] = "set_resource",
                    ["resource"] = rid,
                    ["value"] = val?.DeepClone(),
                });
            }
            return WorldOpBatch.Apply(ctx.App.World, ops);
        });

    private static InspectionMethodDefinition WorldChangesMethod => InspectionMethodDefinition.DefineSync(
        "world.changes",
        "Reads structural and chunk-level component changes since cursor (subscribable via since).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["since"] = Str,
            ["components"] = JsonSchemaValidator.ArraySchema(Str),
        }),
        Open,
        static (p, ctx) =>
        {
            var feed = ChangeFeed.For(ctx.App.World);
            var filter = ResolveComponents(ComponentMap(ctx.App.World), p, "components");
            if (p.StringOrNull("since") is not { } since)
            {
                return new JsonObject
                {
                    ["cursor"] = feed.Cursor,
                    ["structural"] = new JsonArray(),
                    ["changed"] = new JsonArray(),
                };
            }
            return feed.Read(since, filter, "since").ToJson();
        });

    private static InspectionMethodDefinition WorldReadMessages => InspectionMethodDefinition.DefineSync(
        "world.read_messages",
        "Reads unexpired buffered Messages of a MessageDefinition (subscribable via since), and how many since the cursor expired unread (dropped).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["message"] = Str,
                ["since"] = Int0,
                ["limit"] = JsonSchemaValidator.IntegerSchema(1),
            },
            required: ["message"]),
        Open,
        static (p, ctx) =>
        {
            var w = ctx.App.World;
            var msg = ResolveMessage(w, p.String("message"), "message");
            var (first, end) = w.Messages.Live(msg);
            var since = p.LongOrNull("since") ?? first;
            var from = Math.Clamp(since, first, end);
            var to = p.LongOrNull("limit") is { } limit && limit < end - from ? from + limit : end;
            var arr = new JsonArray();
            foreach (var rec in w.Messages.Read(msg, from, to))
                arr.Add((JsonNode?)ValueCodec.EncodeMessage(w, msg, rec, static e => ValueCodec.EncodeEntityId(e)));
            return new JsonObject { ["messages"] = arr, ["cursor"] = to, ["dropped"] = Math.Max(0, first - since) };
        });

    private static InspectionMethodDefinition WorldWriteMessages => InspectionMethodDefinition.DefineSync(
        "world.write_messages",
        "Appends Messages for Systems to read on the next Step.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["message"] = Str,
                ["values"] = new JsonObject { ["type"] = "array", ["items"] = Open },
            },
            required: ["message", "values"]),
        Open,
        static (p, ctx) =>
        {
            var w = ctx.App.World;
            var msg = ResolveMessage(w, p.String("message"), "message");
            var list = p.Json("values")!.AsArray();
            var decoded = new List<uint[]>(list.Count);
            try
            {
                var lazyCanonical = AssetStore.Of(w) is { } lazyAssets ? (Func<string, string>)lazyAssets.CanonicalRef : null;
                for (var i = 0; i < list.Count; i++)
                {
                    var d = ValueCodec.DecodeFields(
                        msg.Schema,
                        list[i],
                        $"values[{i}]",
                        (raw, at) => raw is null ? Entity.None : ValueCodec.ResolveEntity(w, raw, at),
                        (aNode, at, kind) => ValueCodec.ResolveAssetLeaf(w, aNode, at, kind, allowInline: false),
                        lazyCanonical);
                    try { decoded.Add(msg.WordsOf(d)); }
                    catch (ArgumentException ex) { throw IcicleError.InvalidParams($"values[{i}]", $"cannot be used: {ex.Message.TrimEnd('.')}"); }
                }
            }
            catch (SceneError ex)
            {
                throw ex.ToInvalidParams();
            }
            foreach (var words in decoded) w.Messages.WriteWords(msg, words);
            return new JsonObject { ["written"] = decoded.Count };
        });

    private static InspectionMethodDefinition WorldApply => InspectionMethodDefinition.DefineSync(
        "world.apply",
        "Atomically executes a batch of WorldOps (spawn/despawn/insert/remove/mutate/reparent/set_resource) and returns inverse ops for undo/redo. An op with expect fails with icicle.conflict unless the World holds those values; the inverse ops expect what the batch left, so drop their expect to force them.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["ops"] = JsonSchemaValidator.ArraySchema(WorldOpBatch.OpSchema) },
            required: ["ops"]),
        Open,
        static (p, ctx) => WorldOpBatch.Apply(ctx.App.World, p.Json("ops")!.AsArray()));

    // The params of a single-op method are the fields of that op.
    private static JsonObject ApplyOne(string kind, JsonFields p, InspectionContext ctx)
    {
        var op = p.Given.DeepClone();
        op["op"] = kind;
        return WorldOpBatch.Apply(ctx.App.World, new JsonArray(op));
    }

    private static InspectionMethodDefinition WorldSpawnEntity => InspectionMethodDefinition.DefineSync(
        "world.spawn_entity",
        "Spawns one Entity with optional sceneId and components (single-op wrapper over world.apply).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["sceneId"] = Str,
            ["components"] = Open,
        }),
        Open,
        static (p, ctx) =>
        {
            var applied = ApplyOne("spawn", p, ctx);
            return new JsonObject
            {
                ["entity"] = applied["results"]![0]!["entity"]!.DeepClone(),
                ["inverse"] = applied["inverse"]!.DeepClone(),
                ["cursor"] = applied["cursor"]!.DeepClone(),
            };
        });

    private static InspectionMethodDefinition WorldDespawnEntity => InspectionMethodDefinition.DefineSync(
        "world.despawn_entity",
        "Despawns an Entity and its subtree (single-op wrapper over world.apply).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema, ["expect"] = Open },
            required: ["entity"]),
        Open,
        static (p, ctx) => ApplyOne("despawn", p, ctx));

    private static InspectionMethodDefinition WorldInsertComponents => InspectionMethodDefinition.DefineSync(
        "world.insert_components",
        "Inserts or replaces Components on an Entity (single-op wrapper over world.apply).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["components"] = Open,
                ["expect"] = Open,
            },
            required: ["entity", "components"]),
        Open,
        static (p, ctx) => ApplyOne("insert", p, ctx));

    private static InspectionMethodDefinition WorldRemoveComponents => InspectionMethodDefinition.DefineSync(
        "world.remove_components",
        "Removes Components from an Entity (single-op wrapper over world.apply).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["components"] = JsonSchemaValidator.ArraySchema(Str),
                ["expect"] = Open,
            },
            required: ["entity", "components"]),
        Open,
        static (p, ctx) => ApplyOne("remove", p, ctx));

    private static InspectionMethodDefinition WorldMutateComponents => InspectionMethodDefinition.DefineSync(
        "world.mutate_components",
        "Applies a JSON Merge Patch (supporting indexed object patches for arrays) to an Entity's Components.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["components"] = Open,
                ["expect"] = Open,
            },
            required: ["entity", "components"]),
        Open,
        static (p, ctx) => ApplyOne("mutate", p, ctx));

    private static InspectionMethodDefinition WorldReparentEntity => InspectionMethodDefinition.DefineSync(
        "world.reparent_entity",
        "Puts an Entity under a parent, or among the roots when parent is null, and in front of a sibling when before is given (forbids mutating SceneInstance derived subtrees).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["parent"] = new JsonObject
                {
                    ["anyOf"] = new JsonArray(
                        new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        new JsonObject { ["type"] = "string" },
                        new JsonObject { ["type"] = "null" }),
                },
                ["before"] = new JsonObject
                {
                    ["anyOf"] = new JsonArray(
                        new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        new JsonObject { ["type"] = "string" },
                        new JsonObject { ["type"] = "null" }),
                },
                ["keepWorldTransform"] = Bool,
                ["expect"] = Open,
            },
            required: ["entity", "parent"]),
        Open,
        static (p, ctx) => ApplyOne("reparent", p, ctx));

    private static InspectionMethodDefinition WorldDuplicate => InspectionMethodDefinition.DefineSync(
        "world.duplicate",
        "Duplicates an Entity and its owned subtree (stopping at SceneInstance subtrees). Each copy of an Entity with a Scene Id gets the first free <id>-<n>.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var w = ctx.App.World;
            var root = p.Entity(w, "entity");
            if (ValueCodec.IsInsideSceneInstance(w, root))
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot duplicate Entity {root} inside a Scene Instance subtree.", path: "entity");
            var subtree = ValueCodec.CollectOwnedSubtree(w, root);
            var ops = WorldOpBatch.SpawnSubtree(w, subtree, restore: false);
            var arr = new JsonArray();
            foreach (var o in ops) arr.Add((JsonNode?)o);
            var applied = WorldOpBatch.Apply(w, arr);
            var answer = new JsonObject
            {
                ["entity"] = applied["results"]![0]!["entity"]!.DeepClone(),
                ["inverse"] = applied["inverse"]!.DeepClone(),
                ["cursor"] = applied["cursor"]!.DeepClone(),
            };
            if (ops[0]["sceneId"] is { } sceneId) answer["sceneId"] = sceneId.DeepClone();
            return answer;
        });

    // -------------------------------------------------------------------------
    // scene.*
    // -------------------------------------------------------------------------

    private static InspectionMethodDefinition SceneSchemaMethod => InspectionMethodDefinition.DefineSync(
        "scene.schema",
        "Returns the JSON Schema 2020-12 for this App's icicle.scene@1 files.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) => SceneCodec.SceneJsonSchema(ctx.App.Registry));

    private static InspectionMethodDefinition SceneSave => InspectionMethodDefinition.DefineAsync(
        "scene.save",
        "Saves the current World as an icicle.scene@1 document; supplying path promotes this call to a write and persists canonical TOML.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["path"] = Str,
        }),
        Open,
        static async (p, ctx) =>
        {
            var path = p.StringOrNull("path");
            if (path is not null && !AssetId.EndsIn(path, AssetSuffixes.Scene))
                throw p.Invalid("path", $"must end in {AssetSuffixes.Scene}");
            var saved = SceneCodec.SaveScene(ctx.App);
            var sceneJson = saved.Scene.ToJson();
            var result = new JsonObject
            {
                ["scene"] = sceneJson,
                ["uncovered"] = JsonUtil.StringArray(saved.Uncovered),
            };
            if (path is not null)
            {
                var toml = SceneCodec.SceneText(saved.Scene, ctx.App.Registry);
                await ctx.App.Assets.WriteFileAsync(path, Encoding.UTF8.GetBytes(toml), cancellationToken: ctx.Connection.CancellationToken).ConfigureAwait(false);
                result["path"] = AssetPath.Normalize(path);
            }
            return result;
        },
        writeParams: ["path"]);

    private static InspectionMethodDefinition SceneLoad => InspectionMethodDefinition.DefineAsync(
        "scene.load",
        "Validates and loads a Scene (inline scene object or mounted path) in replace or additive mode.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["scene"] = Open,
            ["path"] = Str,
            ["mode"] = JsonSchemaValidator.EnumSchema("replace", "additive").WithDefault("additive"),
        }),
        Open,
        static async (p, ctx) =>
        {
            var path = p.StringOrNull("path");
            if (p.Has("scene") == path is not null)
                throw IcicleError.InvalidParams("", "specify exactly one of \"scene\" or \"path\"");

            var raw = path is null
                ? p.Json("scene")!.AsObject()
                : await ProjectManifestCodec.ReadSceneRawAsync(
                    path,
                    async () => Encoding.UTF8.GetString(await ctx.App.Assets.ReadFileAsync(path, ctx.Connection.CancellationToken).ConfigureAwait(false)),
                    "path").ConfigureAwait(false);
            var mode = p.String("mode") == "replace" ? SceneLoadMode.Replace : SceneLoadMode.Additive;
            IReadOnlyList<Entity> spawned;
            try
            {
                spawned = ctx.BetweenSteps(() => SceneCodec.LoadScene(ctx.App, raw, mode));
            }
            catch (SceneError ex)
            {
                throw path is null ? ex.ToInvalidParams("scene") : ex.InScene(path);
            }
            var arr = new JsonArray();
            foreach (var e in spawned) arr.Add((JsonNode?)ValueCodec.EncodeEntityId(e));
            return new JsonObject { ["entities"] = arr, ["count"] = spawned.Count };
        });

    private static InspectionMethodDefinition SceneCopyComponents => InspectionMethodDefinition.DefineSync(
        "scene.copy_components",
        "Exports selected or default state Components of an Entity as a Component Snippet TOML string.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["components"] = JsonSchemaValidator.ArraySchema(Str),
            },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var e = p.Entity(ctx.App.World, "entity");
            var copied = ComponentSnippet.Copy(ctx.App.World, e, p.StringsOrNull("components"));
            return new JsonObject
            {
                ["text"] = copied.Text,
                ["components"] = JsonUtil.StringArray(copied.Components),
                ["unresolved"] = JsonUtil.StringArray(copied.Unresolved),
            };
        });

    private static InspectionMethodDefinition ScenePasteComponents => InspectionMethodDefinition.DefineSync(
        "scene.paste_components",
        "Atomically pastes a Component Snippet onto one or more target Entities and returns inverse ops for undo/redo.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entities"] = new JsonObject { ["type"] = "array", ["items"] = ValueCodec.EntityRefSchema },
                ["text"] = Str,
                ["components"] = JsonSchemaValidator.ArraySchema(Str),
            },
            required: ["entities", "text"]),
        Open,
        static (p, ctx) =>
        {
            var pasted = ComponentSnippet.Paste(ctx.App.World, p.Entities(ctx.App.World, "entities"), p.String("text"), p.StringsOrNull("components"));
            return new JsonObject
            {
                ["components"] = JsonUtil.StringArray(pasted.Components),
                ["unresolved"] = JsonUtil.StringArray(pasted.Unresolved),
                ["inverse"] = pasted.Inverse,
                ["cursor"] = ChangeFeed.For(ctx.App.World).Cursor,
            };
        });

    private static InspectionMethodDefinition SceneInstanceOverridesMethod => InspectionMethodDefinition.DefineSync(
        "scene.instance_overrides",
        "Inspects recorded Scene Overrides and stale targets for a Scene Instance (accepts the instance root or any derived member).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var view = SceneOverrides.Inspect(world, p.Entity(world, "entity"));
            var sceneRef = view.Scene != 0u ? ValueCodec.RefOf(world, view.Scene) : null;
            var sceneId = ValueCodec.SceneIdOf(world, view.Instance);
            var hasOverrides = !view.Overrides.IsEmpty;
            return new JsonObject
            {
                ["instance"] = ValueCodec.EncodeEntityId(view.Instance),
                ["sceneId"] = sceneId is not null ? JsonValue.Create(sceneId) : null,
                ["scene"] = sceneRef is not null ? JsonValue.Create(sceneRef) : null,
                ["hasOverrides"] = hasOverrides,
                ["overrides"] = hasOverrides ? view.Overrides.ToJson() : new JsonObject(),
                ["staleTargets"] = JsonUtil.StringArray(view.StaleTargets),
            };
        });

    private static InspectionMethodDefinition SceneInstanceRevertOverrideMethod => InspectionMethodDefinition.DefineSync(
        "scene.instance_revert_override",
        "Reverts a field, component, entity, or all Scene Overrides on a Scene Instance (in-place when non-structural) and returns reversible inverse ops.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["target"] = Str,
                ["component"] = Str,
                ["field"] = Str,
            },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var edit = SceneOverrides.Revert(
                world,
                p.Entity(world, "entity"),
                NonEmpty(p, "target"),
                NonEmpty(p, "component"),
                NonEmpty(p, "field"));
            return new JsonObject
            {
                ["instance"] = ValueCodec.EncodeEntityId(edit.Instance),
                ["reverted"] = edit.Changed,
                ["hasOverrides"] = !edit.Overrides.IsEmpty,
                ["inverse"] = edit.Inverse,
                ["cursor"] = ChangeFeed.For(world).Cursor,
            };
        });

    private static InspectionMethodDefinition SceneInstanceSetOverrideMethod => InspectionMethodDefinition.DefineSync(
        "scene.instance_set_override",
        "Applies explicit structural Scene Overrides (removedEntities, addedEntities, or full overrides) on a Scene Instance with fail-closed validation and exact inverse ops.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["removeEntity"] = Str,
                ["restoreEntity"] = Str,
                ["addEntity"] = Open,
                ["removeAddedEntity"] = Str,
                ["removedEntities"] = JsonSchemaValidator.ArraySchema(Str),
                ["addedEntities"] = new JsonObject { ["type"] = "array", ["items"] = Open },
                ["overrides"] = Open,
            },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var entity = p.Entity(world, "entity");
            SceneOverrides.StructuralEdit structural;
            try
            {
                structural = p.Json("overrides") is { } full
                    ? new SceneOverrides.StructuralEdit(Overrides: SceneOverrideSet.FromJson(full.AsObject(), "overrides"))
                    : new SceneOverrides.StructuralEdit(
                        RemovedEntities: p.StringsOrNull("removedEntities"),
                        AddedEntities: p.Json("addedEntities") is JsonArray added
                            ? [.. added.Select(static (n, i) => SceneAddedEntity.FromJson(n, $"addedEntities[{i}]"))]
                            : null,
                        RemoveEntity: NonEmpty(p, "removeEntity"),
                        RestoreEntity: NonEmpty(p, "restoreEntity"),
                        AddEntity: p.Json("addEntity") is { } add ? SceneAddedEntity.FromJson(add, "addEntity") : null,
                        RemoveAddedEntity: NonEmpty(p, "removeAddedEntity"));
            }
            catch (SceneError ex)
            {
                throw ex.ToInvalidParams();
            }

            var edit = SceneOverrides.SetStructural(world, entity, structural);
            return new JsonObject
            {
                ["instance"] = ValueCodec.EncodeEntityId(edit.Instance),
                ["hasOverrides"] = !edit.Overrides.IsEmpty,
                ["overrides"] = edit.Overrides.ToJson(),
                ["inverse"] = edit.Inverse,
                ["cursor"] = ChangeFeed.For(world).Cursor,
            };
        });

    private static InspectionMethodDefinition SceneInstanceApplyToSourceMethod => InspectionMethodDefinition.DefineAsync(
        "scene.instance_apply_to_source",
        "Merges Scene Instance overrides into its writable source .scene TOML file (preserving Asset Id; folding into overrides for Scene Variants), reloads the asset, and clears applied overrides.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["target"] = Str,
                ["component"] = Str,
            },
            required: ["entity"]),
        Open,
        static async (p, ctx) =>
        {
            var applied = await SceneOverrides.ApplyToSourceAsync(
                ctx,
                p.Entity(ctx.App.World, "entity"),
                NonEmpty(p, "target"),
                NonEmpty(p, "component")).ConfigureAwait(false);
            return new JsonObject
            {
                ["instance"] = ValueCodec.EncodeEntityId(applied.Instance),
                ["path"] = applied.Path,
                ["ref"] = applied.Ref,
                ["applied"] = applied.Applied,
                ["hasOverrides"] = applied.HasOverrides,
                ["cursor"] = applied.Cursor,
            };
        });

    private static string? NonEmpty(JsonFields p, string name) => p.StringOrNull(name) is { Length: > 0 } s ? s : null;

    // -------------------------------------------------------------------------
    // asset.*
    // -------------------------------------------------------------------------

    private static JsonObject SerializeAssetInfo(AssetInfo info)
    {
        var obj = new JsonObject
        {
            ["handle"] = info.Handle,
            ["ref"] = info.Ref,
            ["kind"] = info.Kind,
            ["state"] = info.State.ToWireName(),
            ["generation"] = info.Generation,
            ["pending"] = info.Pending,
            ["warnings"] = JsonUtil.StringArray(info.Warnings),
            ["previewed"] = info.Previewed,
        };
        if (info.Path.Length > 0 && !info.Path.StartsWith('#')) obj["path"] = info.Path;
        if (info.Id is not null) obj["id"] = info.Id;
        if (info.Error is not null) obj["error"] = info.Error;
        if (info.Import is { } import)
        {
            obj["importer"] = import.Importer;
            if (import.Settings is not null)
            {
                obj["settings"] = import.Settings.DeepClone();
                obj["dependencies"] = JsonUtil.StringArray(import.Reads);
                obj["subAssets"] = JsonUtil.StringArray(import.SubAssets);
                obj["cached"] = import.Cached;
            }
        }
        if (info.Details is not null) obj["details"] = info.Details.DeepClone();
        return obj;
    }

    private static InspectionMethodDefinition AssetList => InspectionMethodDefinition.DefineAsync(
        "asset.list",
        "Lists the requested Assets and the source files, those of one Asset Kind and the files under a path prefix if given.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["kind"] = Str, ["prefix"] = Str.WithDefault("") }),
        Open,
        static async (p, ctx) =>
        {
            var kind = p.StringOrNull("kind");
            var prefix = p.String("prefix");
            var arr = new JsonArray();
            foreach (var info in ctx.App.Assets.GetEntries(kind)) arr.Add((JsonNode?)SerializeAssetInfo(info));
            var listedFiles = await ctx.App.Assets.ListFilesAsync(ctx.Connection.CancellationToken).ConfigureAwait(false);
            var filesArr = ctx.BetweenSteps(() =>
            {
                var files = new JsonArray();
                foreach (var path in listedFiles.Where(f => f.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    var fileKind = ctx.App.Assets.FindKindForFile(path)?.Id;
                    if (kind is not null && !string.Equals(fileKind, kind, StringComparison.Ordinal))
                        continue;
                    var fo = new JsonObject { ["path"] = path };
                    if (ctx.App.Assets.Index.IdOf(path) is { Length: > 0 } id) fo["id"] = id;
                    if (fileKind is not null) fo["kind"] = fileKind;
                    files.Add((JsonNode?)fo);
                }
                return files;
            });
            return new JsonObject { ["assets"] = arr, ["files"] = filesArr };
        });

    private static InspectionMethodDefinition AssetResolve => InspectionMethodDefinition.DefineSync(
        "asset.resolve",
        "Says which Asset a reference, or a bare Asset Id or Asset Path, names: its canonical reference and kind when the kind is known, and the id and path of its file; lastPath is where the file of an id was that no file has now.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = Str }, ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var assets = ctx.App.Assets;
            var (kind, path) = p.Parsed<(string?, string)>("ref", static given => given.Contains(':') ? AssetReference.Parse(given) : (null, AssetPath.Normalize(given)));
            if (kind is not null) RequireKind(assets, kind, "ref");
            if (path.StartsWith('#')) return new JsonObject { ["ref"] = $"{kind}:{path}", ["kind"] = kind };

            assets.RefreshIds();
            var (target, name) = AssetReference.SplitName(path);
            var isId = AssetId.IsValid(target);
            var id = isId ? target : assets.Index.IdOf(target);
            var file = isId ? assets.Index.PathOf(target) : target;
            if (file is not null && name.Length == 0) kind ??= assets.FindKindForFile(file)?.Id;
            var obj = new JsonObject();
            if (kind is not null)
            {
                obj["ref"] = $"{kind}:{id ?? target}{name}";
                obj["kind"] = kind;
            }
            if (id is not null) obj["id"] = id;
            if (file is not null) obj["path"] = file + name;
            else if (assets.Index.LastPathOf(target) is { } last) obj["lastPath"] = last + name;
            return obj;
        });

    private static InspectionMethodDefinition AssetJobsMethod => InspectionMethodDefinition.DefineSync(
        "asset.jobs",
        "Counts the Asset loads and reloads under way: importing those reading their bytes, by an import or not, baking those decoding them, done the finished ones of the running batch (0 once none runs); failed names the path and error of those that failed in the running batch, or else the last one.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var j = ctx.App.Assets.Jobs;
            var failed = new JsonArray([.. j.Failed.Select(static f => new JsonObject { ["path"] = f.Path, ["error"] = f.Error })]);
            return new JsonObject { ["importing"] = j.Importing, ["baking"] = j.Baking, ["done"] = j.Done, ["failed"] = failed };
        });

    private static InspectionMethodDefinition AssetInfoMethod => InspectionMethodDefinition.DefineSync(
        "asset.info",
        "Describes a requested Asset: its canonical reference, the path and Asset Id of its file, its state, whether a request is pending, why it failed, the import that made it, and its details.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = Str }, ["ref"]),
        Open,
        static (p, ctx) =>
        {
            return SerializeAssetInfo(Requested(ctx.App.Assets, p));
        });

    private static void RequireKind(AssetStore assets, string kind, string path)
    {
        if (assets.FindKind(kind) is null) throw IcicleError.UnknownName("Asset Kind", kind, assets.Kinds.Select(static k => k.Id), path);
    }

    /// <summary>The Asset <c>ref</c> names, in the form the App keeps, of an Asset Kind it has.</summary>
    private static string Reference(AssetStore assets, JsonFields p)
    {
        var canonical = p.Parsed("ref", assets.CanonicalRef);
        RequireKind(assets, canonical[..canonical.IndexOf(':')], "ref");
        return canonical;
    }

    private static AssetInfo Requested(AssetStore assets, JsonFields p)
    {
        var reference = Reference(assets, p);
        return assets.GetInfo(reference) ?? throw IcicleError.UnknownName("Asset", reference, assets.GetEntries().Select(static a => a.Ref), "ref");
    }

    private static InspectionMethodDefinition AssetLoad => InspectionMethodDefinition.DefineSync(
        "asset.load",
        "Requests an Asset load (takes effect at the start of the next Step).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = Str }, ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var handle = ctx.App.Assets.Load(Reference(ctx.App.Assets, p));
            return SerializeAssetInfo(ctx.App.Assets.GetInfo(handle)!);
        });

    private static InspectionMethodDefinition AssetReload => InspectionMethodDefinition.DefineSync(
        "asset.reload",
        "Reloads a file-backed Asset from its source and clears any active memory preview.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = Str }, ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var reference = Reference(ctx.App.Assets, p);
            if (AssetReference.IsAnonymous(reference)) throw p.Invalid("ref", "names an Asset without a source file to reload");
            var handle = ctx.App.Assets.Reload(reference);
            return SerializeAssetInfo(ctx.App.Assets.GetInfo(handle)!);
        });

    private static InspectionMethodDefinition AssetRelease => InspectionMethodDefinition.DefineSync(
        "asset.release",
        "Queues deferred release of an Asset (and unreferenced transitive dependencies when cascade is true).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["ref"] = Str, ["cascade"] = Off },
            ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var asset = Requested(ctx.App.Assets, p).Ref;
            return new JsonObject
            {
                ["released"] = JsonUtil.StringArray(
                    p.Bool("cascade") ? AssetReferrers.CascadeRelease(ctx.App.World, asset)
                    : ctx.App.Assets.Release(asset) ? [asset] : []),
            };
        });

    private static InspectionMethodDefinition AssetRead => InspectionMethodDefinition.DefineAsync(
        "asset.read",
        "Reads a file: a document, such as a .scene, .material, .import or .json file, parsed into JSON without its Asset Id, or with encoding any file as text or base64.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["path"] = Str,
            ["encoding"] = JsonSchemaValidator.EnumSchema("text", "base64", "json").WithDefault("json"),
        }, ["path"]),
        Open,
        static async (p, ctx) =>
        {
            var assets = ctx.App.Assets;
            var given = p.String("path");
            var path = AssetAuthoring.FilePath(assets, given);
            var ct = ctx.Connection.CancellationToken;
            var encoding = p.String("encoding");
            try
            {
                if (encoding == "json")
                    return new JsonObject { ["path"] = path, ["json"] = await AssetAuthoring.ReadDocumentAsync(assets, path, ct).ConfigureAwait(false) };
                var bytes = await assets.ReadFileAsync(path, ct).ConfigureAwait(false);
                return new JsonObject { ["path"] = path, [encoding] = encoding == "text" ? Encoding.UTF8.GetString(bytes) : Convert.ToBase64String(bytes) };
            }
            catch (NotFoundError)
            {
                throw IcicleError.UnknownName("file", given, await assets.ListFilesAsync(ct).ConfigureAwait(false), "path");
            }
        });

    private static InspectionMethodDefinition AssetWrite => InspectionMethodDefinition.DefineAsync(
        "asset.write",
        "Writes a source file from exactly one of json, text or base64; the requested Assets it feeds reload at the start of the next Step and are listed. JSON becomes TOML where the file is TOML, and its references by path become references by id. The file keeps its Asset Id; with create it gets a new one, and the write fails when the file exists.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["path"] = Str,
            ["text"] = Str,
            ["base64"] = Str,
            ["json"] = Open,
            ["create"] = Off,
        }, ["path"]),
        Open,
        static async (p, ctx) =>
        {
            var assets = ctx.App.Assets;
            var path = AssetAuthoring.FilePath(assets, p.String("path"));
            if (p.Bool("create")) AssetAuthoring.RefusePassedOver(path, isDirectory: false, "path");
            if (new[] { "json", "text", "base64" }.Count(p.Has) != 1)
                throw IcicleError.InvalidParams("", "must give exactly one of \"json\", \"text\" and \"base64\"");
            byte[] bytes;
            if (p.StringOrNull("text") is { } text)
            {
                bytes = Encoding.UTF8.GetBytes(text);
            }
            else if (p.Has("base64"))
            {
                bytes = p.Parsed("base64", Convert.FromBase64String);
            }
            else if (AssetId.MayHoldAssetId(path, assets.AuthoredEndings))
            {
                // Only here is a string a reference; one of another file may merely look like one.
                var json = (JsonObject)AssetReference.WithCanonicalRefs(p.Json("json"), assets.CanonicalRef)!;
                bytes = assets.FindKindForFile(path)?.Author is { } author
                    ? author(json, ctx.App.Registry)
                    : Encoding.UTF8.GetBytes(TomlEmitter.Emit(json));
            }
            else
            {
                var json = p.Json("json")!.AsObject();
                bytes = Encoding.UTF8.GetBytes(AssetId.EndsIn(path, ".toml") ? TomlEmitter.Emit(json) : JsonUtil.ToIndentedJson(json) + "\n");
            }
            var reloaded = await assets.WriteFileAsync(path, bytes, p.Bool("create"), ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["path"] = path, ["bytes"] = bytes.Length, ["reloaded"] = Reloaded(reloaded) };
        });

    // The reloads a write queued: a caller waits for the generation to know that its data took effect.
    private static JsonArray Reloaded(IReadOnlyList<AssetInfo> assets) =>
        new([.. assets.Select(static a => new JsonObject { ["ref"] = a.Ref, ["generation"] = a.Generation })]);

    private static JsonArray Mentions(IReadOnlyList<CodeLine> lines) =>
        new([.. lines.Select(static l => new JsonObject { ["file"] = l.File, ["line"] = l.Line })]);

    private static JsonArray Unreadable(IReadOnlyList<UnreadableFile> files) =>
        new([.. files.Select(static f => new JsonObject { ["file"] = f.File, ["problem"] = f.Problem })]);

    private static InspectionMethodDefinition AssetPreview => InspectionMethodDefinition.DefineAsync(
        "asset.preview",
        "Gives an authored Asset data decoded from JSON in place of its file's, from the start of the next Step until its next reload; the file stays as it is, and JSON that does not decode is refused. Kinds of large Assets, such as icicle.terrain, take a patch instead of json: the parts that changed since the last preview.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["ref"] = Str, ["json"] = Open, ["patch"] = Open },
            ["ref"]),
        Open,
        static async (p, ctx) =>
        {
            var reference = Reference(ctx.App.Assets, p);
            var (json, patch) = (p.Json("json"), p.Json("patch"));
            if (json is null == patch is null) throw IcicleError.InvalidParams("json", "or patch is needed, and not both");
            var handle = patch is null
                ? await ctx.App.Assets.PreviewJsonAsync(reference, json).ConfigureAwait(false)
                : ctx.App.Assets.PreviewPatch(reference, patch as JsonObject ?? throw IcicleError.InvalidParams("patch", "is no object"));
            return ctx.BetweenSteps(() => SerializeAssetInfo(ctx.App.Assets.GetInfo(handle)!));
        });

    private static InspectionMethodDefinition AssetConfigure => InspectionMethodDefinition.DefineAsync(
        "asset.configure",
        "Changes a source file's Import Settings by a JSON Merge Patch of those in effect, where an object patches an array item by item, keyed by index, and writes those that are not defaults to its .import. Returns the settings in effect; the requested Assets it feeds reload at the start of the next Step and are listed.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["path"] = Str, ["patch"] = Open },
            ["path", "patch"]),
        Open,
        static async (p, ctx) =>
        {
            var (settings, reloaded) = await AssetAuthoring.ConfigureAsync(ctx.App.Assets, p.String("path"), p.Json("patch")!.AsObject()).ConfigureAwait(false);
            return new JsonObject { ["settings"] = settings, ["reloaded"] = Reloaded(reloaded) };
        });

    private static InspectionMethodDefinition AssetMove => InspectionMethodDefinition.DefineAsync(
        "asset.move",
        "Moves a file, with its Import Settings and the file of its id, or a directory. Its Asset Id, which a file without one gets first, goes with it, so references hold and running Assets keep their Handles; references to it by path in authored Assets, Import Settings and the Project Manifest become ones by id in place, keeping their formatting. When a step fails, everything is put back. Lists the lines of code that name a moved file by its old path, which it never changes, and the code it could not read for that.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["from"] = Str, ["to"] = Str },
            ["from", "to"]),
        Open,
        static async (p, ctx) =>
        {
            var move = await AssetAuthoring.MoveAsync(ctx.App.Assets, p.String("from"), p.String("to")).ConfigureAwait(false);
            return new JsonObject
            {
                ["moved"] = new JsonArray([.. move.Moved.Select(static m => new JsonObject { ["from"] = m.From, ["to"] = m.To })]),
                ["rewritten"] = JsonUtil.StringArray(move.Rewritten),
                ["project"] = move.Project,
                ["mentions"] = Mentions(move.Mentions),
                ["unreadable"] = Unreadable(move.Unreadable),
            };
        });

    private static InspectionMethodDefinition AssetCopy => InspectionMethodDefinition.DefineAsync(
        "asset.copy",
        "Copies an Asset file and its sidecars to a new path, with an Asset Id of its own; fails when a name is taken.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["from"] = Str, ["to"] = Str },
            ["from", "to"]),
        Open,
        static async (p, ctx) =>
        {
            await AssetAuthoring.CopyAsync(ctx.App.Assets, p.String("from"), p.String("to")).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true };
        });

    private static InspectionMethodDefinition AssetExtract => InspectionMethodDefinition.DefineAsync(
        "asset.extract",
        "Writes an Asset imported from a source file as an authored file, which must not exist and must end as files of its Asset Kind do, and points the references to it in authored Assets, Import Settings and the Project Manifest at the file, and the source file's import where its Importer can. When a step fails, everything is put back.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["ref"] = Str, ["path"] = Str },
            ["ref", "path"]),
        Open,
        static async (p, ctx) =>
        {
            var made = await AssetAuthoring.ExtractAsync(ctx.App.Assets, p.String("ref"), p.String("path")).ConfigureAwait(false);
            var result = new JsonObject { ["path"] = made.Path, ["ref"] = made.Ref, ["id"] = made.Id, ["rewritten"] = JsonUtil.StringArray(made.Rewritten) };
            if (made.Settings is { } settings) result["settings"] = settings;
            return result;
        });

    private static InspectionMethodDefinition AssetDelete => InspectionMethodDefinition.DefineAsync(
        "asset.delete",
        "Deletes a file, with its Import Settings and the file of its id, or a directory, and lists the references to it left in other authored Assets, Import Settings and the Project Manifest, the lines of code that name it by path or id, which it never changes, and the files it could not read for that. With dryRun it only lists. Requested Assets of the deleted files reload, and so fail, at the start of the next Step.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["path"] = Str, ["dryRun"] = Off },
            ["path"]),
        Open,
        static async (p, ctx) =>
        {
            var gone = await AssetAuthoring.DeleteAsync(ctx.App.Assets, p.String("path"), p.Bool("dryRun")).ConfigureAwait(false);
            return new JsonObject
            {
                ["deleted"] = JsonUtil.StringArray(gone.Deleted),
                ["broken"] = new JsonArray([.. gone.Broken.Select(static b => new JsonObject { ["file"] = b.File, ["ref"] = b.Ref })]),
                ["mentions"] = Mentions(gone.Mentions),
                ["unreadable"] = Unreadable(gone.Unreadable),
                ["reloaded"] = Reloaded(gone.Reloaded),
            };
        });

    private static InspectionMethodDefinition AssetIds => InspectionMethodDefinition.DefineSync(
        "asset.ids",
        "Returns indexed Asset Id mappings and any duplicate IDs.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            ctx.App.Assets.RefreshIds();
            var map = new JsonObject();
            foreach (var (path, id) in ctx.App.Assets.Index.Held().OrderBy(static x => x.Path, StringComparer.Ordinal))
                map[path] = id;
            return new JsonObject
            {
                ["ids"] = map,
                ["duplicates"] = JsonUtil.StringArray(ctx.App.Assets.Index.Duplicates()),
            };
        });

    private static InspectionMethodDefinition AssetAssignIds => InspectionMethodDefinition.DefineAsync(
        "asset.assign_ids",
        "Gives files their missing Asset Ids and copies one of their own, then makes the references by path in authored Assets, Import Settings and the Project Manifest ones by id. With paths it only gives those files ids; with dryRun it writes nothing.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["paths"] = JsonSchemaValidator.ArraySchema(Str),
            ["random"] = Off,
            ["dryRun"] = Off,
            ["fix"] = Off,
        }),
        Open,
        static async (p, ctx) =>
        {
            var res = await AssetAuthoring.AssignIdsAsync(ctx.App.Assets, new AssignIdsOptions(
                Paths: p.StringsOrNull("paths") is { } paths ? [.. paths.Select((path, i) => AssetAuthoring.FilePath(ctx.App.Assets, path, $"paths[{i}]"))] : null,
                Random: p.Bool("random"),
                DryRun: p.Bool("dryRun"),
                Fix: p.Bool("fix"))).ConfigureAwait(false);
            var assignedArr = new JsonArray();
            foreach (var a in res.Assigned)
            {
                var ao = new JsonObject { ["path"] = a.Path, ["id"] = a.Id };
                if (a.CopyOf is not null) ao["copyOf"] = a.CopyOf;
                if (a.Restored) ao["restored"] = true;
                assignedArr.Add((JsonNode?)ao);
            }
            var probArr = new JsonArray();
            foreach (var pr in res.Problems)
                probArr.Add((JsonNode?)new JsonObject { ["path"] = pr.Path, ["problem"] = pr.Problem });
            return new JsonObject { ["assigned"] = assignedArr, ["problems"] = probArr, ["rewritten"] = JsonUtil.StringArray(res.Rewritten) };
        });

    private static InspectionMethodDefinition AssetReferrersMethod => InspectionMethodDefinition.DefineSync(
        "asset.referrers",
        "Lists all Entities, Resources, and Assets referencing a requested Asset.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = Str }, ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var asset = Requested(ctx.App.Assets, p);
            return new JsonObject { ["referrers"] = new JsonArray([.. AssetReferrers.GetReferrers(ctx.App.World, asset.Handle).Select(static r => r.ToJson())]) };
        });

    private static InspectionMethodDefinition AssetUnreferenced => InspectionMethodDefinition.DefineSync(
        "asset.unreferenced",
        "Lists ready Assets not referenced by any Entity, Resource, or Asset.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["kind"] = Str }),
        Open,
        static (p, ctx) =>
        {
            var kind = p.StringOrNull("kind");
            if (kind is not null) RequireKind(ctx.App.Assets, kind, "kind");
            return new JsonObject { ["assets"] = JsonUtil.StringArray(AssetReferrers.GetUnreferenced(ctx.App.World, kind)) };
        });

    private static InspectionMethodDefinition AssetChangesMethod => InspectionMethodDefinition.DefineSync(
        "asset.changes",
        "Reads, from a cursor, each load or release that took effect: the Asset, the generation of the request, and whether it loaded, failed (and why), reloaded or was released; and each rename, when its file moved or got its first Asset Id, with the reference it had before.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["since"] = Since }),
        Open,
        static (p, ctx) =>
        {
            var read = ctx.App.Assets.Changes.ReadSince(p.Long("since"));
            var arr = new JsonArray();
            foreach (var ch in read.Records)
            {
                var o = new JsonObject { ["handle"] = ch.Handle, ["ref"] = ch.Ref, ["generation"] = ch.Generation, ["event"] = ch.Event };
                if (ch.Error is not null) o["error"] = ch.Error;
                if (ch.PreviousRef is not null) o["previousRef"] = ch.PreviousRef;
                arr.Add((JsonNode?)o);
            }
            return new JsonObject { ["changes"] = arr, ["cursor"] = read.Cursor };
        });

    private static InspectionMethodDefinition AssetFileChanges => InspectionMethodDefinition.DefineSync(
        "asset.file_changes",
        "Reads, from a cursor, the Asset Paths of the files added, changed or removed, by the App or, where the Host watches the Project's directories, by another program.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["since"] = Since }),
        Open,
        static (p, ctx) =>
        {
            var read = ctx.App.Assets.FileChanges.ReadSince(p.Long("since"));
            return new JsonObject { ["paths"] = JsonUtil.StringArray(read.Records), ["cursor"] = read.Cursor };
        });

    private static InspectionMethodDefinition AssetFile => InspectionMethodDefinition.DefineAsync(
        "asset.file",
        "Imports a source file as it is now: the Importer that claims it, its Import Settings, the files the import read, why it failed, and its Assets, those it imports to and those requested of it, with kind and state. For a file an Asset Kind claims, that kind, and the file as its Asset.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["path"] = Str }, ["path"]),
        Open,
        static async (p, ctx) =>
        {
            var assets = ctx.App.Assets;
            var path = AssetAuthoring.FilePath(assets, p.String("path"));
            var import = await assets.ImportFileAsync(path).ConfigureAwait(false);
            var exists = (await assets.ListFilesAsync(ctx.Connection.CancellationToken).ConfigureAwait(false)).Contains(path);
            return ctx.BetweenSteps(() =>
            {
                var kind = assets.FindKindForFile(path)?.Id;
                var id = assets.Index.IdOf(path);
                var made = (import?.Result?.Assets.Keys ?? []).Select(name => (Path: name.Length == 0 ? path : $"{path}#{name}", Kind: import!.Importer.ResolveKind(name))).ToList();
                if (kind is not null) made.Add((path, kind));
                // Then what is requested of the file that the import did not make, as when it fails.
                var requested = assets.GetEntries().Where(a => AssetReference.SplitName(a.Path).File == path).Select(static a => (a.Path, a.Kind));
                var listed = new JsonArray();
                foreach (var asset in made.Union(requested))
                {
                    var reference = $"{asset.Kind}:{id ?? path}{asset.Path[path.Length..]}";
                    var o = new JsonObject { ["ref"] = reference, ["path"] = asset.Path, ["kind"] = asset.Kind };
                    if (assets.GetInfo(reference) is { } info) o["state"] = info.State.ToWireName();
                    listed.Add((JsonNode?)o);
                }
                var obj = new JsonObject { ["path"] = path, ["exists"] = exists, ["assets"] = listed };
                if (id is not null) obj["id"] = id;
                if (kind is not null) obj["kind"] = kind;
                if (assets.FindSource(path) is { } found) obj["source"] = found.Source.Id;
                if (import is null) return obj;
                obj["importer"] = $"{import.Importer.Id}@{import.Importer.Version}";
                if (import.Settings is not null) obj["settings"] = import.Settings.DeepClone();
                if (import.Error is not null) obj["error"] = import.Error;
                if (import.Result is not { } result) return obj;
                obj["dependencies"] = JsonUtil.StringArray(result.Reads);
                obj["warnings"] = JsonUtil.StringArray(result.Warnings);
                return obj;
            });
        });

    private static JsonObject? LookJson(AssetLook? look) =>
        look is null ? null : new JsonObject { ["label"] = look.Label, ["icon"] = look.Icon, ["hue"] = look.Hue };

    private static InspectionMethodDefinition AssetImporters => InspectionMethodDefinition.DefineSync(
        "asset.importers",
        "Lists the Importers: the file endings each claims, the Asset Kinds it produces, the look it declares, and its Import Settings schema and defaults.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var arr = new JsonArray();
            foreach (var imp in ctx.App.Assets.Importers.OrderBy(static i => i.Id, StringComparer.Ordinal))
            {
                arr.Add((JsonNode?)new JsonObject
                {
                    ["id"] = imp.Id,
                    ["version"] = imp.Version,
                    ["extensions"] = JsonUtil.StringArray(imp.Extensions),
                    ["produces"] = JsonUtil.StringArray(imp.Produces),
                    ["look"] = LookJson(imp.Look),
                    ["defaults"] = imp.Defaults.DeepClone(),
                    ["settings"] = imp.SettingsSchema.DeepClone(),
                });
            }
            return new JsonObject { ["importers"] = arr };
        });

    private static InspectionMethodDefinition AssetKinds => InspectionMethodDefinition.DefineSync(
        "asset.kinds",
        "Lists the Asset Kinds, the file endings of the files each claims, and the look it declares.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var arr = new JsonArray();
            foreach (var k in ctx.App.Assets.Kinds.OrderBy(static k => k.Id, StringComparer.Ordinal))
            {
                arr.Add((JsonNode?)new JsonObject
                {
                    ["id"] = k.Id,
                    ["extensions"] = JsonUtil.StringArray(k.Extensions),
                    ["look"] = LookJson(k.Look),
                    ["code"] = k.IsCode,
                    ["bakedVersion"] = k.BakedVersion,
                    ["inline"] = k.Inline is not null,
                    ["author"] = k.Author is not null,
                });
            }
            return new JsonObject { ["kinds"] = arr };
        });

    private static InspectionMethodDefinition AssetBrokenRefs => InspectionMethodDefinition.DefineAsync(
        "asset.broken_refs",
        "Lists what keeps references in authored Assets, Import Settings, the Project Manifest and the Game's code from naming an Asset: ones of no registered kind, of an id no file or several have, to no file, or to no Asset of their kind that their file makes, and ones by the path of a file that takes an id. Also the files that share an Asset Id, and those that cannot be read.",
        InspectionEffect.Read,
        Empty,
        Open,
        static async (_, ctx) =>
        {
            var broken = await AssetAuthoring.FindBrokenRefsAsync(ctx.App.Assets).ConfigureAwait(false);
            var arr = new JsonArray();
            foreach (var b in broken)
            {
                var entry = new JsonObject { ["file"] = b.File };
                if (b.Line is { } line) entry["line"] = line;
                if (b.Ref is not null) entry["ref"] = b.Ref;
                entry["reason"] = b.Reason;
                if (b.Path is not null) entry["path"] = b.Path;
                if (b.Fix is not null) entry["fix"] = b.Fix;
                if (b.Candidates is { Count: > 0 }) entry["candidates"] = JsonUtil.StringArray(b.Candidates);
                if (b.Problem is not null) entry["problem"] = b.Problem;
                arr.Add((JsonNode)entry);
            }
            return new JsonObject { ["broken"] = arr };
        });

    // -------------------------------------------------------------------------
    // input.* & storage.*
    // -------------------------------------------------------------------------

    private static InspectionMethodDefinition InputSend => InspectionMethodDefinition.DefineSync(
        "input.send",
        "Queues Host Input events for the next Step. The kind is pointer (phase down|move|up|cancel, x, y), wheel (x, y), key (key or code; phase down by default, or up), text (text), ime (phase start|update|commit|cancel, text), drop (x, y, paths), focus (focused), gamepad or touch (phase start|move|end|cancel, x, y). modifiers is a list of shift, ctrl, alt and meta, or their bits.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["events"] = new JsonObject { ["type"] = "array", ["items"] = Open } },
            ["events"]),
        Open,
        static (p, ctx) =>
        {
            if (ctx.App.Registry.GetEntry(ResourceDefinition.Kind, HostInputPlugin.InputFrame.Id) is null)
                throw new IcicleError(IcicleErrorCodes.BadState, "HostInputPlugin is not installed on this App.");
            var frame = ctx.App.World.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "InputFrame resource has not been initialized.");
            HostInputEvent[] events = [.. p.Objects("events").Select(HostInputCodec.Decode)];
            var pending = frame.Queue(events);
            return new JsonObject { ["queued"] = events.Length, ["pending"] = pending };
        });

    private static InspectionMethodDefinition InputState => InspectionMethodDefinition.DefineSync(
        "input.state",
        "Reads the input state of the last Step: the held keys and mouse buttons, the mouse, the value of each action and 2D axis, the connected gamepads, and the touches.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var bound = RequireInput(ctx.App);
            var state = ctx.App.World.GetObjectResource<InputStateStore>(InputPlugin.InputState)!;
            static JsonArray Pair((double X, double Y) v) => new(v.X, v.Y);
            return new JsonObject
            {
                ["keys"] = JsonUtil.StringArray(state.PressedKeys()),
                ["mouseButtons"] = new JsonArray([.. state.PressedMouseButtons().Select(static b => (JsonNode)b)]),
                ["mousePosition"] = Pair(state.MousePosition),
                ["mouseDelta"] = Pair(state.MouseDelta),
                ["wheelDelta"] = Pair(state.WheelDelta),
                ["actions"] = new JsonObject(bound.Names.Select(name => KeyValuePair.Create(name, (JsonNode?)state.ActionValue(name)))),
                ["axes2d"] = new JsonObject(bound.Axis2dNames.Select(name => KeyValuePair.Create(name, (JsonNode?)Pair(state.Axis2d(name))))),
                ["gamepads"] = new JsonArray([.. state.ConnectedGamepads().Select(static pad => new JsonObject
                {
                    ["gamepadId"] = pad.GamepadId,
                    ["buttons"] = (int)pad.Buttons,
                    ["axes"] = new JsonArray([.. pad.Axes.Select(static axis => (JsonNode)axis)]),
                })]),
                ["touches"] = new JsonArray([.. state.Touches().Select(static t => new JsonObject { ["touchId"] = t.TouchId, ["x"] = t.X, ["y"] = t.Y })]),
            };
        });

    private static InputActionsStore RequireInput(App app) =>
        app.World.FindObjectResource<InputActionsStore>(InputPlugin.InputActions)
        ?? throw new IcicleError(IcicleErrorCodes.BadState, "InputPlugin is not installed on this App.");

    private static InspectionMethodDefinition InputBindings => InspectionMethodDefinition.DefineSync(
        "input.bindings",
        "Returns the bindings of every semantic action, and the 2D axes made of two actions.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) => RequireInput(ctx.App).Export().ToJson());

    private static InspectionMethodDefinition InputBind => InspectionMethodDefinition.DefineSync(
        "input.bind",
        "Replaces the key/mouse/gamepad/touch bindings of a semantic action, makes a 2D axis of two actions, or with clear removes the action and the axis of the name. Give exactly one of bindings, axis2d and clear.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["action"] = Str,
                ["bindings"] = new JsonObject { ["type"] = "array", ["items"] = Open },
                ["axis2d"] = JsonSchemaValidator.ObjectSchema(
                    new Dictionary<string, JsonObject> { ["x"] = Str, ["y"] = Str, ["normalize"] = Bool.WithDefault(true) }, ["x", "y"]),
                ["clear"] = Off,
            },
            ["action"]),
        Open,
        static (p, ctx) =>
        {
            var actions = RequireInput(ctx.App);
            var action = p.String("action");
            var bindings = p.ObjectsOrNull("bindings");
            var axis2d = p.ObjectOrNull("axis2d");
            var clear = p.Bool("clear");
            if (new[] { bindings is not null, axis2d is not null, clear }.Count(static given => given) != 1)
                throw IcicleError.InvalidParams("", "must give exactly one of \"bindings\", \"axis2d\" and \"clear\"");
            if (clear) actions.Clear(action);
            if (bindings is not null) actions.Bind(action, ActionMapConfig.ParseBindings(bindings));
            if (axis2d is not null) actions.BindAxis2d(action, ActionMapConfig.ParseAxis2d(axis2d, actions));
            return new JsonObject { ["action"] = action, ["count"] = clear ? 0 : bindings?.Length ?? 1 };
        });

    private static HostStorage RequireStorage(App app)
    {
        if (app.Registry.GetEntry(ResourceDefinition.Kind, StoragePlugin.Resource.Id) is null)
            throw new IcicleError(IcicleErrorCodes.BadState, "StoragePlugin is not installed on this App.");
        return app.World.GetObjectResource<HostStorage>(StoragePlugin.Resource)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Storage resource is not initialized.");
    }

    private static InspectionMethodDefinition StorageList => InspectionMethodDefinition.DefineAsync(
        "storage.list",
        "Lists keys stored in HostStorage matching optional prefix.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["prefix"] = Str.WithDefault("") }),
        Open,
        static async (p, ctx) =>
        {
            var storage = RequireStorage(ctx.App);
            var keys = await storage.KeysAsync(p.String("prefix"), ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["backend"] = storage.Backend, ["keys"] = JsonUtil.StringArray(keys) };
        });

    private static InspectionMethodDefinition StorageGet => InspectionMethodDefinition.DefineAsync(
        "storage.get",
        "Reads a value from HostStorage by key.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["key"] = Str }, ["key"]),
        Open,
        static async (p, ctx) =>
        {
            var key = p.String("key");
            var val = await RequireStorage(ctx.App).GetAsync(key, ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["key"] = key, ["value"] = val };
        });

    private static InspectionMethodDefinition StorageSet => InspectionMethodDefinition.DefineAsync(
        "storage.set",
        "Writes a string value to HostStorage by key.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["key"] = Str, ["value"] = Str }, ["key", "value"]),
        Open,
        static async (p, ctx) =>
        {
            await RequireStorage(ctx.App).SetAsync(p.String("key"), p.String("value"), ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true };
        });

    private static InspectionMethodDefinition StorageRemove => InspectionMethodDefinition.DefineAsync(
        "storage.remove",
        "Removes a key from HostStorage.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["key"] = Str }, ["key"]),
        Open,
        static async (p, ctx) =>
        {
            await RequireStorage(ctx.App).RemoveAsync(p.String("key"), ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true };
        });

    private static InspectionMethodDefinition StorageClear => InspectionMethodDefinition.DefineAsync(
        "storage.clear",
        "Removes all keys matching optional prefix from HostStorage.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["prefix"] = Str.WithDefault("") }),
        Open,
        static async (p, ctx) =>
        {
            var storage = RequireStorage(ctx.App);
            var keys = await storage.KeysAsync(p.String("prefix"), ctx.Connection.CancellationToken).ConfigureAwait(false);
            foreach (var k in keys) await storage.RemoveAsync(k, ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["removed"] = keys.Count };
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static FrozenDictionary<string, ComponentDefinition> ComponentMap(World world) =>
        RegistryMaps.Of(world.Registry).Components;

    private static FrozenDictionary<string, ResourceDefinition> ResourceMap(World world) =>
        RegistryMaps.Of(world.Registry).Resources;

    private static MessageDefinition ResolveMessage(World world, string id, string path)
    {
        var map = RegistryMaps.Of(world.Registry).Messages;
        if (map.TryGetValue(id, out var m)) return m;
        throw IcicleError.UnknownName("Message", id, map.Keys, path);
    }

    private static List<ComponentDefinition>? ResolveComponents(FrozenDictionary<string, ComponentDefinition> byId, JsonFields p, string name)
    {
        if (p.StringsOrNull(name) is not { } ids) return null;
        var list = new List<ComponentDefinition>(ids.Length);
        for (var i = 0; i < ids.Length; i++)
            list.Add(byId.GetValueOrDefault(ids[i]) ?? throw IcicleError.UnknownName("Component", ids[i], byId.Keys, $"{name}[{i}]"));
        return list;
    }

    private static JsonNode FormatEntityRef(World world, Entity target, bool useNames)
    {
        if (useNames && world.Alive(target) && ValueCodec.SceneIdOf(world, target) is { } sid)
            return JsonValue.Create(sid);
        return ValueCodec.EncodeEntityId(target);
    }

    private static JsonObject SerializeRegistryReport(RegistryReport r)
    {
        var plugins = new JsonArray();
        foreach (var p in r.Plugins)
        {
            plugins.Add((JsonNode?)new JsonObject
            {
                ["name"] = p.Name,
                ["config"] = p.Config.DeepClone(),
                ["defaults"] = p.Defaults.DeepClone(),
                ["requires"] = JsonUtil.StringArray(p.Requires),
                ["provides"] = p.Provides,
                ["addedBy"] = p.AddedBy,
            });
        }
        var kinds = new JsonArray();
        foreach (var k in r.Kinds)
            kinds.Add((JsonNode?)new JsonObject { ["id"] = k.Id, ["verbs"] = JsonUtil.StringArray(k.Verbs) });
        var entries = new JsonArray();
        foreach (var e in r.Entries)
        {
            var eo = new JsonObject
            {
                ["kind"] = e.Kind,
                ["id"] = e.Id,
                ["plugin"] = e.Plugin,
                ["enabled"] = e.Enabled,
                ["overriddenBy"] = e.OverriddenBy,
                ["before"] = JsonUtil.StringArray(e.Before),
                ["after"] = JsonUtil.StringArray(e.After),
            };
            if (e.Replacement is not null) eo["replacement"] = e.Replacement;
            entries.Add((JsonNode?)eo);
        }
        var exec = new JsonObject { ["kind"] = r.Executor.Kind, ["reason"] = r.Executor.Reason };
        if (r.Executor.Workers is int w) exec["workers"] = w;
        var backends = new JsonObject();
        foreach (var (k, v) in r.Backends) backends[k] = v;
        return new JsonObject
        {
            ["plugins"] = plugins,
            ["kinds"] = kinds,
            ["entries"] = entries,
            ["executor"] = exec,
            ["backends"] = backends,
            ["hash"] = r.Hash,
        };
    }

    private static JsonObject SerializeScheduleReport(ScheduleReport r)
    {
        var scheds = new JsonArray();
        foreach (var s in r.Schedules)
        {
            var sysArr = new JsonArray();
            foreach (var sys in s.Systems)
            {
                var so = new JsonObject
                {
                    ["id"] = sys.Id,
                    ["plugin"] = sys.Plugin,
                    ["overriddenBy"] = sys.OverriddenBy,
                    ["enabled"] = sys.Enabled,
                    ["sets"] = JsonUtil.StringArray(sys.Sets),
                    ["before"] = JsonUtil.StringArray(sys.Before),
                    ["after"] = JsonUtil.StringArray(sys.After),
                    ["read"] = JsonUtil.StringArray(sys.Read),
                    ["write"] = JsonUtil.StringArray(sys.Write),
                    ["exclusive"] = sys.Exclusive,
                    ["pinned"] = sys.Pinned,
                    ["edit"] = sys.Edit == EditPolicy.Skip ? "skip" : "run",
                };
                if (sys.Parallel is not null) so["parallel"] = sys.Parallel;
                if (sys.SlicePartitions.HasValue) so["slicePartitions"] = sys.SlicePartitions.Value;
                sysArr.Add((JsonNode?)so);
            }
            static JsonArray PairArr(IReadOnlyList<(string First, string Second)> pairs)
            {
                var a = new JsonArray();
                foreach (var (f, sec) in pairs)
                    a.Add((JsonNode?)new JsonArray((JsonNode?)JsonValue.Create(f), (JsonNode?)JsonValue.Create(sec)));
                return a;
            }
            scheds.Add((JsonNode?)new JsonObject
            {
                ["id"] = s.Id,
                ["systems"] = sysArr,
                ["conflicts"] = PairArr(s.Conflicts),
                ["ambiguities"] = PairArr(s.Ambiguities),
            });
        }
        return new JsonObject { ["schedules"] = scheds, ["hash"] = r.Hash };
    }

    private static JsonArray SerializeScheduleProfiles(IReadOnlyList<ScheduleProfile> list)
    {
        var arr = new JsonArray();
        foreach (var sp in list)
        {
            arr.Add((JsonNode?)new JsonObject
            {
                ["schedule"] = sp.Schedule,
                ["wallMs"] = sp.WallMs,
                ["workMs"] = sp.WorkMs,
                ["concurrency"] = sp.Concurrency,
                ["criticalPathMs"] = sp.CriticalPathMs,
                ["criticalPath"] = JsonUtil.StringArray(sp.CriticalPath),
            });
        }
        return arr;
    }

    private static JsonArray SerializeSpans(IReadOnlyList<StepProfileSpan> list)
    {
        var arr = new JsonArray();
        foreach (var sp in list)
        {
            arr.Add((JsonNode?)new JsonObject
            {
                ["schedule"] = sp.Schedule,
                ["iteration"] = sp.Iteration,
                ["system"] = sp.System,
                ["position"] = sp.Position,
                ["thread"] = sp.Thread,
                ["startMs"] = sp.StartMs,
                ["endMs"] = sp.EndMs,
            });
        }
        return arr;
    }

    private static JsonObject SerializeStepProfile(StepProfile p) => new()
    {
        ["schedules"] = SerializeScheduleProfiles(p.Schedules),
        ["spans"] = SerializeSpans(p.Spans),
    };
}
