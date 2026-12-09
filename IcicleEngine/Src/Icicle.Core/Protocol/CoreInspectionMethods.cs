using System.Collections.Frozen;
using System.Globalization;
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

    private static JsonObject EntityRefSchema => new()
    {
        ["anyOf"] = new JsonArray(
            new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            new JsonObject { ["type"] = "string" }),
    };

    public static IReadOnlyList<InspectionMethodDefinition> All { get; } = BuildAll();

    private static IReadOnlyList<InspectionMethodDefinition> BuildAll() =>
    [
        // app.*
        AppInfo,
        AppPause,
        AppResume,
        AppStep,
        // registry.* & schedule.*
        RegistrySchema,
        RegistryReportMethod,
        ScheduleReportMethod,
        // perf.*
        PerfRead,
        PerfCounters,
        PerfMemory,
        PerfProfile,
        PerfProfiles,
        PerfStepProfile,
        // log.* & screen.*
        LogRead,
        ScreenPrint,
        ScreenClear,
        ScreenRead,
        // world.*
        WorldEntities,
        WorldEntity,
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
        WorldResources,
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
                ["frame"] = (uint)time["frame"]!,
                ["time"] = (double)(float)time["elapsed"]!,
            };
            if (paused.HasValue) obj["paused"] = paused.Value;
            return obj;
        });

    private static InspectionMethodDefinition AppPause => InspectionMethodDefinition.DefineSync(
        "app.pause",
        "Pauses the attached AppDriver loop.",
        InspectionEffect.Control,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var drv = AppDriver.TryGet(ctx.App)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "This App has no running Driver to pause.");
            drv.Pause();
            return new JsonObject { ["paused"] = true };
        });

    private static InspectionMethodDefinition AppResume => InspectionMethodDefinition.DefineSync(
        "app.resume",
        "Resumes the paused AppDriver loop.",
        InspectionEffect.Control,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var drv = AppDriver.TryGet(ctx.App)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "This App has no running Driver to resume.");
            drv.Resume();
            return new JsonObject { ["paused"] = false };
        });

    private static InspectionMethodDefinition AppStep => InspectionMethodDefinition.DefineSync(
        "app.step",
        "Manually steps the App by one or more frames (requires paused Driver if a Driver is attached). The returned frame and time are the simulation clock, which Edit Mode Steps do not advance.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["frames"] = JsonSchemaValidator.IntegerSchema(1),
            ["dt"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
            ["hash"] = Bool,
        }),
        Open,
        static (p, ctx) =>
        {
            var frames = JsonSchemaValidator.TryGetInt64(p["frames"], out var f) ? (int)f : 1;
            var dt = JsonSchemaValidator.TryGetDouble(p["dt"], out var d) ? d : 1.0 / 60.0;
            var wantHash = JsonSchemaValidator.TryGetBool(p["hash"], out var h) && h;
            var drv = AppDriver.TryGet(ctx.App);
            if (drv is not null)
                drv.ManualStep(frames, dt);
            else
                for (var i = 0; i < frames; i++) ctx.App.Step(dt);

            var time = ctx.App.World.GetResource(CoreResources.Time);
            var obj = new JsonObject
            {
                ["frame"] = (uint)time["frame"]!,
                ["time"] = (double)(float)time["elapsed"]!,
            };
            if (wantHash) obj["hash"] = WorldHasher.Compute(ctx.App.World).Hash;
            return obj;
        });

    // -------------------------------------------------------------------------
    // registry.* & schedule.*
    // -------------------------------------------------------------------------

    private static InspectionMethodDefinition RegistrySchema => InspectionMethodDefinition.DefineSync(
        "registry.schema",
        "Returns JSON Schema 2020-12 definitions for all registered Components, Resources, and Messages.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var comps = new JsonObject();
            foreach (var e in ctx.App.Registry.GetEntries(ComponentDefinition.Kind).OrderBy(static e => e.Id, StringComparer.Ordinal))
                comps[e.Id] = e.Value.ToJsonSchema();
            var ress = new JsonObject();
            foreach (var e in ctx.App.Registry.GetEntries(ResourceDefinition.Kind).OrderBy(static e => e.Id, StringComparer.Ordinal))
            {
                var r = e.Value;
                var meta = new JsonObject { ["version"] = r.Version, ["object"] = r.IsObject, ["state"] = r.IsState };
                var schema = r.IsObject ? new JsonObject { ["title"] = r.Id } : r.Schema.ToJsonSchema(r.Id);
                schema["x-icicle"] = meta;
                ress[r.Id] = schema;
            }
            var msgs = new JsonObject();
            foreach (var e in ctx.App.Registry.GetEntries(MessageDefinition.Kind).OrderBy(static e => e.Id, StringComparer.Ordinal))
                msgs[e.Id] = e.Value.Schema.ToJsonSchema(e.Id);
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

    private static JsonObject ReadPerfObject(App app, JsonArray? filterNames)
    {
        HashSet<string>? filter = null;
        if (filterNames is not null)
        {
            filter = new HashSet<string>(StringComparer.Ordinal);
            foreach (var n in filterNames)
            {
                if (JsonSchemaValidator.TryGetString(n, out var s)) filter.Add(s);
            }
        }
        var counters = new JsonObject();
        foreach (var e in app.Registry.GetEntries(PerfCounter.Kind).Where(static e => e.Enabled).OrderBy(static e => e.Id, StringComparer.Ordinal))
        {
            if (filter is not null && !filter.Contains(e.Id)) continue;
            counters[e.Id] = e.Value.Read(app.World);
        }
        var schedMs = new JsonObject();
        foreach (var (k, v) in app.ScheduleTimings.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) schedMs[k] = v;
        var sysMs = new JsonObject();
        foreach (var (k, v) in app.SystemTimings.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) sysMs[k] = v;
        return new JsonObject
        {
            ["counters"] = counters,
            ["schedules"] = schedMs,
            ["systems"] = sysMs,
        };
    }

    private static InspectionMethodDefinition PerfRead => InspectionMethodDefinition.DefineSync(
        "perf.read",
        "Reads deterministic performance counters and latest Schedule/System timings.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["names"] = JsonSchemaValidator.ArraySchema(Str) }),
        Open,
        static (p, ctx) => ReadPerfObject(ctx.App, p["names"] as JsonArray));

    private static InspectionMethodDefinition PerfCounters => InspectionMethodDefinition.DefineSync(
        "perf.counters",
        "Reads registered deterministic performance counters.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["names"] = JsonSchemaValidator.ArraySchema(Str) }),
        Open,
        static (p, ctx) => ReadPerfObject(ctx.App, p["names"] as JsonArray));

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

    private static InspectionMethodDefinition PerfStepProfile => InspectionMethodDefinition.DefineSync(
        "perf.step_profile",
        "Returns the latest StepProfile (alias of perf.profile).",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) => SerializeStepProfile(ctx.App.Profile));

    private static InspectionMethodDefinition PerfProfiles => InspectionMethodDefinition.DefineSync(
        "perf.profiles",
        "Reads retained StepProfile history (last 300 Steps), subscribable via since.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["since"] = Int0,
            ["limit"] = JsonSchemaValidator.IntegerSchema(1),
            ["spans"] = Bool,
        }),
        Open,
        static (p, ctx) =>
        {
            var since = JsonSchemaValidator.TryGetInt64(p["since"], out var s) ? s : 0L;
            var limit = JsonSchemaValidator.TryGetInt64(p["limit"], out var l) ? (int)l : 300;
            var includeSpans = !JsonSchemaValidator.TryGetBool(p["spans"], out var sp) || sp;
            var read = ctx.App.Profiles.ReadSince(since, limit);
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
            ["since"] = Int0,
            ["level"] = JsonSchemaValidator.EnumSchema("debug", "info", "warn", "error"),
            ["source"] = Str,
            ["limit"] = JsonSchemaValidator.IntegerSchema(1),
        }),
        Open,
        static (p, ctx) =>
        {
            var since = JsonSchemaValidator.TryGetInt64(p["since"], out var s) ? s : 0L;
            var limit = JsonSchemaValidator.TryGetInt64(p["limit"], out var l) ? (int)l : int.MaxValue;
            var minLevel = JsonSchemaValidator.TryGetString(p["level"], out var lv) ? lv switch
            {
                "info" => LogLevel.Info,
                "warn" => LogLevel.Warn,
                "error" => LogLevel.Error,
                _ => LogLevel.Debug,
            } : LogLevel.Debug;
            var source = JsonSchemaValidator.TryGetString(p["source"], out var src) ? src : null;
            var read = ctx.App.Log.Read(since, minLevel, source, limit);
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
        "Displays an overlay screen message with optional key, duration, color, and window.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["text"] = Str,
                ["key"] = Str,
                ["duration"] = new JsonObject { ["type"] = new JsonArray((JsonNode?)JsonValue.Create("number"), (JsonNode?)JsonValue.Create("null")), ["minimum"] = 0 },
                ["color"] = new JsonObject { ["type"] = "array", ["items"] = Num, ["minItems"] = 3, ["maxItems"] = 3 },
                ["window"] = Str,
            },
            required: ["text"]),
        Open,
        static (p, ctx) =>
        {
            var screen = ctx.App.World.GetObjectResource<IScreenMessages>(CoreResources.ScreenMessages)!;
            var text = p["text"]!.GetValue<string>();
            var key = JsonSchemaValidator.TryGetString(p["key"], out var k) ? k : null;
            var win = JsonSchemaValidator.TryGetString(p["window"], out var w) ? w : null;
            Optional<double?> dur = Optional<double?>.None;
            if (p.TryGetPropertyValue("duration", out var dNode))
            {
                dur = dNode is null
                    ? Optional<double?>.Some(null)
                    : Optional<double?>.Some(dNode.GetValue<double>());
            }
            ScreenColor? color = null;
            if (p["color"] is JsonArray ca)
            {
                color = new ScreenColor(
                    (float)ca[0]!.GetValue<double>(),
                    (float)ca[1]!.GetValue<double>(),
                    (float)ca[2]!.GetValue<double>());
            }
            screen.Print(text, new ScreenPrintOptions { Key = key, Duration = dur, Color = color, Window = win });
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
            var screen = ctx.App.World.GetObjectResource<IScreenMessages>(CoreResources.ScreenMessages)!;
            var key = JsonSchemaValidator.TryGetString(p["key"], out var k) ? k : null;
            var cleared = screen.Clear(key);
            return new JsonObject { ["cleared"] = cleared };
        });

    private static InspectionMethodDefinition ScreenRead => InspectionMethodDefinition.DefineSync(
        "screen.read",
        "Returns active overlay screen messages.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var screen = ctx.App.World.GetObjectResource<IScreenMessages>(CoreResources.ScreenMessages)!;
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
            comps[c.Id] = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), RefFmt);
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

    private static InspectionMethodDefinition WorldEntities => InspectionMethodDefinition.DefineSync(
        "world.entities",
        "Lists all live Entities in Hierarchy pre-order (alias of world.hierarchy).",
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
                ["entity"] = EntityRefSchema,
                ["components"] = JsonSchemaValidator.ArraySchema(Str),
                ["names"] = Bool,
            },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var e = ValueCodec.ResolveEntity(ctx.App.World, p["entity"], "entity");
            var names = ReadStringList(p["components"] as JsonArray);
            var useNames = JsonSchemaValidator.TryGetBool(p["names"], out var un) && un;
            return ReadEntityComponentsPayload(ctx.App.World, e, names, useNames);
        });

    private static InspectionMethodDefinition WorldEntity => InspectionMethodDefinition.DefineSync(
        "world.entity",
        "Reads a single Entity's Component values and SceneId (alias of world.get_components).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
                ["components"] = JsonSchemaValidator.ArraySchema(Str),
                ["names"] = Bool,
            },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var e = ValueCodec.ResolveEntity(ctx.App.World, p["entity"], "entity");
            var names = ReadStringList(p["components"] as JsonArray);
            var useNames = JsonSchemaValidator.TryGetBool(p["names"], out var un) && un;
            return ReadEntityComponentsPayload(ctx.App.World, e, names, useNames);
        });

    private static InspectionMethodDefinition WorldQuery => InspectionMethodDefinition.DefineSync(
        "world.query",
        "Paginated query returning Entities matching with/without filters and optional selected components.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["with"] = JsonSchemaValidator.ArraySchema(Str),
            ["without"] = JsonSchemaValidator.ArraySchema(Str),
            ["select"] = JsonSchemaValidator.ArraySchema(Str),
            ["limit"] = JsonSchemaValidator.IntegerSchema(1),
            ["cursor"] = Int0,
            ["names"] = Bool,
        }),
        Open,
        static (p, ctx) =>
        {
            var w = ctx.App.World;
            var byId = ComponentMap(w);
            var with = ResolveComponents(byId, p["with"] as JsonArray, "with");
            var without = ResolveComponents(byId, p["without"] as JsonArray, "without");
            var select = p["select"] is JsonArray sa ? ResolveComponents(byId, sa, "select") : with;
            var limit = JsonSchemaValidator.TryGetInt64(p["limit"], out var lim) ? (int)lim : 100;
            var offset = JsonSchemaValidator.TryGetInt64(p["cursor"], out var cur) ? (int)cur : 0;
            var useNames = JsonSchemaValidator.TryGetBool(p["names"], out var un) && un;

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
            var end = Math.Min(matched.Count, offset + limit);
            JsonNode? RefFmt(Entity t) => FormatEntityRef(w, t, useNames);
            for (var i = offset; i < end; i++)
            {
                var e = matched[i];
                var comps = new JsonObject();
                foreach (var c in select)
                {
                    if (w.TryLocate(e, out var a, out _, out _) && a.Has(c) && (!c.IsObject || c.Serializer is not null))
                        comps[c.Id] = ValueCodec.EncodeComponent(w, c, w.GetRaw(e, c), RefFmt);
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
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["detail"] = Bool }),
        Open,
        static (p, ctx) =>
        {
            var res = WorldHasher.Compute(ctx.App.World);
            var obj = new JsonObject
            {
                ["hash"] = res.Hash,
                ["uncovered"] = JsonUtil.StringArray(res.Uncovered),
            };
            if (JsonSchemaValidator.TryGetBool(p["detail"], out var det) && det)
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

    private static JsonObject ReadResourcesPayload(World world, JsonArray? names, bool useNames)
    {
        var byId = ResourceMap(world);
        IEnumerable<ResourceDefinition> chosen;
        if (names is null)
        {
            chosen = byId.Values.OrderBy(static r => r.Id, StringComparer.Ordinal);
        }
        else
        {
            var list = new List<ResourceDefinition>(names.Count);
            for (var i = 0; i < names.Count; i++)
            {
                var id = names[i]!.GetValue<string>();
                if (!byId.TryGetValue(id, out var r))
                    throw IcicleError.UnknownName("Resource", id, byId.Keys, $"resources[{i}]");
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
            ["names"] = Bool,
        }),
        Open,
        static (p, ctx) => ReadResourcesPayload(ctx.App.World, p["resources"] as JsonArray, JsonSchemaValidator.TryGetBool(p["names"], out var un) && un));

    private static InspectionMethodDefinition WorldResources => InspectionMethodDefinition.DefineSync(
        "world.resources",
        "Reads registered Resources as JSON (alias of world.get_resources).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["resources"] = JsonSchemaValidator.ArraySchema(Str),
            ["names"] = Bool,
        }),
        Open,
        static (p, ctx) => ReadResourcesPayload(ctx.App.World, p["resources"] as JsonArray, JsonSchemaValidator.TryGetBool(p["names"], out var un) && un));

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
            foreach (var (rid, val) in (JsonObject)p["resources"]!)
            {
                ops.Add((JsonNode?)new JsonObject
                {
                    ["op"] = "set_resource",
                    ["resource"] = rid,
                    ["value"] = val?.DeepClone(),
                });
            }
            return ApplyWorldOps(ctx.App.World, ops);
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
            if (!JsonSchemaValidator.TryGetString(p["since"], out var since))
            {
                return new JsonObject
                {
                    ["cursor"] = feed.Cursor,
                    ["structural"] = new JsonArray(),
                    ["changed"] = new JsonArray(),
                };
            }
            List<ComponentDefinition>? filter = null;
            if (p["components"] is JsonArray ca)
                filter = ResolveComponents(ComponentMap(ctx.App.World), ca, "components");
            return feed.Read(since, filter, "since").ToJson();
        });

    private static InspectionMethodDefinition WorldReadMessages => InspectionMethodDefinition.DefineSync(
        "world.read_messages",
        "Reads unexpired buffered Messages of a MessageDefinition (subscribable via since).",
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
            var msgId = p["message"]!.GetValue<string>();
            var msg = ResolveMessage(w, msgId, "message");
            var (first, end) = w.Messages.Live(msg);
            var since = JsonSchemaValidator.TryGetInt64(p["since"], out var s) ? s : first;
            var limit = JsonSchemaValidator.TryGetInt64(p["limit"], out var l) ? (int)l : int.MaxValue;
            var from = since > end ? first : Math.Max(since, first);
            var to = Math.Min(end, from + limit);
            var arr = new JsonArray();
            foreach (var rec in w.Messages.Read(msg, from, to))
                arr.Add((JsonNode?)ValueCodec.EncodeMessage(w, msg, rec, static e => ValueCodec.EncodeEntityId(e)));
            return new JsonObject { ["messages"] = arr, ["cursor"] = to };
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
            var msgId = p["message"]!.GetValue<string>();
            var msg = ResolveMessage(w, msgId, "message");
            var list = (JsonArray)p["values"]!;
            var decoded = new List<Dictionary<string, object?>>(list.Count);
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
                    decoded.Add(d);
                }
            }
            catch (SceneError ex)
            {
                throw ex.ToInvalidParams();
            }
            foreach (var d in decoded) w.Messages.Write(msg, d);
            return new JsonObject { ["written"] = decoded.Count };
        });

    private static InspectionMethodDefinition WorldApply => InspectionMethodDefinition.DefineSync(
        "world.apply",
        "Atomically executes a batch of WorldOps (spawn/despawn/insert/remove/mutate/reparent/set_resource) and returns inverse ops for undo/redo.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["ops"] = new JsonObject { ["type"] = "array", ["items"] = Open } },
            required: ["ops"]),
        Open,
        static (p, ctx) => ApplyWorldOps(ctx.App.World, (JsonArray)p["ops"]!));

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
            var op = new JsonObject { ["op"] = "spawn" };
            if (p.TryGetPropertyValue("sceneId", out var sid) && sid is not null) op["sceneId"] = sid.DeepClone();
            if (p.TryGetPropertyValue("components", out var comps) && comps is not null) op["components"] = comps.DeepClone();
            var applied = ApplyWorldOps(ctx.App.World, new JsonArray((JsonNode?)op));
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
            new Dictionary<string, JsonObject> { ["entity"] = EntityRefSchema, ["expect"] = Open },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var op = new JsonObject { ["op"] = "despawn", ["entity"] = p["entity"]!.DeepClone() };
            if (p["expect"] is JsonObject exp) op["expect"] = exp.DeepClone();
            return ApplyWorldOps(ctx.App.World, new JsonArray((JsonNode?)op));
        });

    private static InspectionMethodDefinition WorldInsertComponents => InspectionMethodDefinition.DefineSync(
        "world.insert_components",
        "Inserts or replaces Components on an Entity (single-op wrapper over world.apply).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
                ["components"] = Open,
                ["expect"] = Open,
            },
            required: ["entity", "components"]),
        Open,
        static (p, ctx) =>
        {
            var op = new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = p["entity"]!.DeepClone(),
                ["components"] = p["components"]!.DeepClone(),
            };
            if (p["expect"] is JsonObject exp) op["expect"] = exp.DeepClone();
            return ApplyWorldOps(ctx.App.World, new JsonArray((JsonNode?)op));
        });

    private static InspectionMethodDefinition WorldRemoveComponents => InspectionMethodDefinition.DefineSync(
        "world.remove_components",
        "Removes Components from an Entity (single-op wrapper over world.apply).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
                ["components"] = JsonSchemaValidator.ArraySchema(Str),
                ["expect"] = Open,
            },
            required: ["entity", "components"]),
        Open,
        static (p, ctx) =>
        {
            var op = new JsonObject
            {
                ["op"] = "remove",
                ["entity"] = p["entity"]!.DeepClone(),
                ["components"] = p["components"]!.DeepClone(),
            };
            if (p["expect"] is JsonObject exp) op["expect"] = exp.DeepClone();
            return ApplyWorldOps(ctx.App.World, new JsonArray((JsonNode?)op));
        });

    private static InspectionMethodDefinition WorldMutateComponents => InspectionMethodDefinition.DefineSync(
        "world.mutate_components",
        "Applies a JSON Merge Patch (supporting indexed object patches for arrays) to an Entity's Components.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
                ["components"] = Open,
                ["expect"] = Open,
            },
            required: ["entity", "components"]),
        Open,
        static (p, ctx) =>
        {
            var op = new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = p["entity"]!.DeepClone(),
                ["components"] = p["components"]!.DeepClone(),
            };
            if (p["expect"] is JsonObject exp) op["expect"] = exp.DeepClone();
            return ApplyWorldOps(ctx.App.World, new JsonArray((JsonNode?)op));
        });

    private static InspectionMethodDefinition WorldReparentEntity => InspectionMethodDefinition.DefineSync(
        "world.reparent_entity",
        "Reparents or reorders an Entity (forbids mutating SceneInstance derived subtrees).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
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
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var op = new JsonObject { ["op"] = "reparent", ["entity"] = p["entity"]!.DeepClone() };
            if (p.TryGetPropertyValue("parent", out var par)) op["parent"] = par?.DeepClone();
            if (p.TryGetPropertyValue("before", out var bef)) op["before"] = bef?.DeepClone();
            if (p.TryGetPropertyValue("keepWorldTransform", out var kwt) && kwt is not null) op["keepWorldTransform"] = kwt.DeepClone();
            if (p["expect"] is JsonObject exp) op["expect"] = exp.DeepClone();
            return ApplyWorldOps(ctx.App.World, new JsonArray((JsonNode?)op));
        });

    private static InspectionMethodDefinition WorldDuplicate => InspectionMethodDefinition.DefineSync(
        "world.duplicate",
        "Duplicates an Entity and its owned subtree (stopping at SceneInstance subtrees).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = EntityRefSchema },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var w = ctx.App.World;
            var root = ValueCodec.ResolveEntity(w, p["entity"], "entity");
            if (ValueCodec.IsInsideSceneInstance(w, root))
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot duplicate Entity {root} inside a Scene Instance subtree.", path: "entity");
            var subtree = ValueCodec.CollectOwnedSubtree(w, root);
            var ops = BuildSubtreeSpawnOps(w, subtree, includeSceneId: false, offset: 0);
            var arr = new JsonArray();
            foreach (var o in ops) arr.Add((JsonNode?)o);
            var applied = ApplyWorldOps(w, arr);
            return new JsonObject
            {
                ["entity"] = applied["results"]![0]!["entity"]!.DeepClone(),
                ["inverse"] = applied["inverse"]!.DeepClone(),
                ["cursor"] = applied["cursor"]!.DeepClone(),
            };
        });

    /// <summary>Executes <paramref name="ops"/> atomically and computes exact reversible <c>inverse</c> ops.</summary>
    public static JsonObject ApplyWorldOps(World world, JsonArray ops)
    {
        var compById = ComponentMap(world);
        var resById = ResourceMap(world);
        var feed = ChangeFeed.For(world);

        // Pre-validate op names and forward references before executing.
        var isSpawnOp = new bool[ops.Count];
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i] is not JsonObject opObj || !JsonSchemaValidator.TryGetString(opObj["op"], out var kind))
                throw IcicleError.InvalidParams($"ops[{i}].op", "must be a valid WorldOp name");
            if (kind is not ("spawn" or "despawn" or "insert" or "remove" or "mutate" or "reparent" or "set_resource"))
                throw IcicleError.InvalidParams($"ops[{i}].op", $"unknown op \"{kind}\"");
            isSpawnOp[i] = kind == "spawn";
        }

        var spawnedByOp = new Dictionary<int, Entity>();
        var results = new JsonArray();
        var perOpInverses = new List<List<JsonObject>>(ops.Count);
        Dictionary<Entity, (bool HadOverrides, SceneOverrideSet? Overrides, bool HadSpawned, uint SpawnScene, uint SpawnSeq, uint SpawnOvHash)>? touchedInstances = null;

        void SnapshotInstance(Entity inst)
        {
            if (!world.Alive(inst)) return;
            touchedInstances ??= [];
            if (touchedInstances.ContainsKey(inst)) return;
            var hadOv = world.TryLocate(inst, out var ia, out _, out _) && ia.Has(SceneComponents.SceneOverrides);
            var ov = hadOv ? world.GetObject<SceneOverrideSet>(inst, SceneComponents.SceneOverrides) : null;
            var sp = world.Get(inst, SceneComponents.SpawnedScene);
            touchedInstances[inst] = (
                hadOv,
                ov,
                sp is not null,
                sp is not null ? (uint)sp["scene"]! : 0u,
                sp is not null ? (uint)sp["spawn"]! : 0u,
                sp is not null ? (uint)sp["overrideHash"]! : 0u);
        }

        void SnapshotMemberOwners(SceneMemberRecord member)
        {
            SnapshotInstance(member.RootOwner);
            var cur = member.DirectOwner;
            while (cur != member.RootOwner && world.Alive(cur) && SceneInstanceLedger.TryGet(world, cur, out var rec))
            {
                SnapshotInstance(cur);
                cur = rec.DirectOwner;
            }
        }

        SceneMemberRecord? RequireDerivedMember(Entity target, string entityPath)
        {
            if (!ValueCodec.IsInsideSceneInstance(world, target)) return null;
            if (!SceneInstanceLedger.TryGet(world, target, out var member))
            {
                throw IcicleError.InvalidParams(
                    entityPath,
                    $"Entity {target} inside a Scene Instance has no stable Scene Id path and cannot record overrides");
            }
            if (!SceneOverrides.HasSceneInstanceOwnerChain(world, member))
            {
                throw new IcicleError(
                    IcicleErrorCodes.Forbidden,
                    $"Cannot edit Entity {target} inside a Sub-Scene subtree.",
                    path: entityPath);
            }
            if (!SceneOverrides.IsValidRelativePath(member.RelativePath))
            {
                throw IcicleError.InvalidParams(
                    entityPath,
                    $"Entity {target} inside a Scene Instance has no stable Scene Id path and cannot record overrides");
            }
            return member;
        }

        void EnsureDerivedWritable(ComponentDefinition c, string path, bool restore)
        {
            if (ReferenceEquals(c, CoreComponents.ChildOf) || ReferenceEquals(c, CoreComponents.SceneId))
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot modify \"{c.Id}\" on an Entity inside a Scene Instance subtree.", path: path);
            if (!restore && SceneOverrides.IsForbiddenComponent(c))
                throw IcicleError.InvalidParams(path, $"Component \"{c.Id}\" cannot be overridden on a Scene Instance member");
        }

        Entity ResolveOpEntity(JsonNode? node, int opIndex, string path)
        {
            if (JsonSchemaValidator.TryGetString(node, out var s) && s.StartsWith('~') &&
                int.TryParse(s[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var refIdx))
            {
                if (refIdx < 0 || refIdx >= opIndex || !isSpawnOp[refIdx] || !spawnedByOp.TryGetValue(refIdx, out var se))
                    throw IcicleError.InvalidParams(path, $"\"{s}\" does not refer to an earlier spawn op");
                return se;
            }
            return ValueCodec.ResolveEntity(world, node, path);
        }

        object DecodeEntityField(JsonNode? raw, int opIndex, string at)
        {
            if (raw is null || (JsonSchemaValidator.TryGetString(raw, out var empty) && empty.Length == 0))
                return Entity.None;
            if (JsonSchemaValidator.TryGetString(raw, out var s) && s.StartsWith('~') &&
                int.TryParse(s[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var refIdx))
            {
                if (refIdx < 0 || refIdx >= opIndex || !isSpawnOp[refIdx] || !spawnedByOp.TryGetValue(refIdx, out var se))
                    throw new SceneError(at, $"\"{s}\" does not refer to an earlier spawn op");
                return se;
            }
            if (JsonSchemaValidator.TryGetInt64(raw, out var id) && id >= 0)
                return new Entity((ulong)id);
            if (JsonSchemaValidator.TryGetString(raw, out var sid) &&
                world.FindBySceneId(sid) is null &&
                ulong.TryParse(sid, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
                parsed > Entity.MaxSafeJsonInteger && parsed <= (ulong)long.MaxValue)
            {
                return new Entity(parsed);
            }
            return ValueCodec.ResolveEntity(world, raw, at);
        }

        void CheckExpect(Entity e, JsonObject? expect, string path)
        {
            if (expect is null) return;
            foreach (var (cid, expVal) in expect)
            {
                if (!compById.TryGetValue(cid, out var c))
                    throw IcicleError.UnknownName("Component", cid, compById.Keys, $"{path}.{cid}");
                var has = world.TryLocate(e, out var a, out _, out _) && a.Has(c);
                if (expVal is null)
                {
                    if (has) throw IcicleError.Conflict($"{path}.{cid}", "expected component to be absent");
                    continue;
                }
                if (!has) throw IcicleError.Conflict($"{path}.{cid}", "expected component to be present");
                var actual = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), static t => ValueCodec.EncodeEntityId(t));
                if (RunScriptCodec.Match(expVal, actual).Count > 0)
                    throw IcicleError.Conflict($"{path}.{cid}", "does not match expected value");
            }
        }

        void EnsureCanReparent(Entity e, Entity? newParent, string path)
        {
            if (ValueCodec.IsInsideSceneInstance(world, e))
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot change parent of Entity {e} inside a Scene Instance subtree.", path: path);
            if (newParent.HasValue && !newParent.Value.IsNone)
            {
                if (ValueCodec.IsSceneInstance(world, newParent.Value) || ValueCodec.IsInsideSceneInstance(world, newParent.Value))
                    throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot parent Entity {e} inside a Scene Instance subtree.", path: path);
                var cur = newParent;
                while (cur.HasValue && world.Alive(cur.Value))
                {
                    if (cur.Value == e)
                        throw IcicleError.InvalidParams(path, "reparenting forms a hierarchy cycle");
                    cur = ValueCodec.TryGetParent(world, cur.Value);
                }
            }
        }

        void Rollback()
        {
            if (perOpInverses.Count > 0)
            {
                var combined = CombineInverses(perOpInverses);
                try { _ = ApplyWorldOps(world, combined); }
                catch { /* best-effort rollback */ }
            }
            if (touchedInstances is not null)
            {
                foreach (var (inst, snap) in touchedInstances)
                {
                    if (!world.Alive(inst)) continue;
                    if (snap.HadOverrides && snap.Overrides is not null)
                        world.Insert(inst, SceneComponents.SceneOverrides.Init(snap.Overrides));
                    else
                        world.Remove(inst, SceneComponents.SceneOverrides);
                    if (snap.HadSpawned)
                    {
                        world.Insert(inst, SceneComponents.SpawnedScene.Init(
                            ("scene", snap.SpawnScene),
                            ("spawn", snap.SpawnSeq),
                            ("overrideHash", snap.SpawnOvHash)));
                    }
                }
            }
        }

        try
        {
            for (var i = 0; i < ops.Count; i++)
            {
                var opObj = (JsonObject)ops[i]!;
                var opKind = opObj["op"]!.GetValue<string>();
                var opPath = $"ops[{i}]";

                switch (opKind)
                {
                    case "spawn":
                    {
                        var inits = new List<ComponentInit>();
                        if (JsonSchemaValidator.TryGetString(opObj["sceneId"], out var sid))
                        {
                            if (!ValueCodec.IsValidSceneId(sid))
                                throw IcicleError.InvalidParams($"{opPath}.sceneId", "must match [A-Za-z0-9_.:/-]+");
                            if (world.FindBySceneId(sid) is { } dup && world.Alive(dup))
                                throw IcicleError.Conflict($"{opPath}.sceneId", $"already names Entity {dup}");
                            inits.Add(CoreComponents.SceneId.Init(sid));
                        }
                        if (opObj["components"] is JsonObject cObj)
                        {
                            foreach (var (cid, cVal) in cObj)
                            {
                                var c = GetWritableComponent(compById, cid, $"{opPath}.components.{cid}", restore: true);
                                if (ReferenceEquals(c, CoreComponents.ChildOf) && cVal is JsonObject co && co.TryGetPropertyValue("parent", out var pNode))
                                {
                                    var parentEnt = ResolveOpEntity(pNode, i, $"{opPath}.components.{cid}.parent");
                                    if (ValueCodec.IsSceneInstance(world, parentEnt) || ValueCodec.IsInsideSceneInstance(world, parentEnt))
                                        throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot spawn Entity inside Scene Instance {parentEnt}.", path: $"{opPath}.components.{cid}.parent");
                                }
                                var mat = DecodeComponentForOp(world, c, cVal, $"{opPath}.components.{cid}", (raw, at) => DecodeEntityField(raw, i, at));
                                if (ReferenceEquals(c, SceneComponents.SceneOverrides) && mat is SceneOverrideSet spawnOv)
                                {
                                    try { spawnOv = SceneOverrides.Canonicalize(world, spawnOv, $"{opPath}.components.{cid}"); }
                                    catch (SceneError ex) { throw ex.ToInvalidParams(); }
                                    if (spawnOv.IsEmpty) continue;
                                    mat = spawnOv;
                                }
                                inits.Add(c.Init(mat));
                            }
                        }
                        var spawned = world.Spawn([.. inits]);
                        spawnedByOp[i] = spawned;
                        results.Add((JsonNode?)new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(spawned) });
                        perOpInverses.Add([new JsonObject { ["op"] = "despawn", ["entity"] = ValueCodec.EncodeEntityId(spawned) }]);
                        break;
                    }

                    case "despawn":
                    {
                        var e = ResolveOpEntity(opObj["entity"], i, $"{opPath}.entity");
                        if (ValueCodec.IsInsideSceneInstance(world, e))
                            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot despawn Entity {e} inside a Scene Instance subtree.", path: $"{opPath}.entity");
                        CheckExpect(e, opObj["expect"] as JsonObject, $"{opPath}.expect");
                        var subtree = ValueCodec.CollectOwnedSubtree(world, e);
                        var nextSib = world.NextSibling(e);
                        var inv = BuildSubtreeSpawnOps(world, subtree, includeSceneId: true, offset: 0);
                        var parent = ValueCodec.TryGetParent(world, e);
                        if (parent.HasValue && nextSib.HasValue)
                        {
                            var rep = new JsonObject
                            {
                                ["op"] = "reparent",
                                ["entity"] = "~0",
                                ["parent"] = ValueCodec.EncodeEntityId(parent.Value),
                                ["before"] = ValueCodec.EncodeEntityId(nextSib.Value),
                            };
                            inv.Add(rep);
                        }
                        world.Despawn(e);
                        results.Add((JsonNode?)new JsonObject { ["despawned"] = ValueCodec.EncodeEntityId(e) });
                        perOpInverses.Add(inv);
                        break;
                    }

                    case "insert":
                    {
                        var e = ResolveOpEntity(opObj["entity"], i, $"{opPath}.entity");
                        var restore = JsonSchemaValidator.TryGetBool(opObj["restore"], out var rFlag) && rFlag;
                        var derivedMember = RequireDerivedMember(e, $"{opPath}.entity");
                        CheckExpect(e, opObj["expect"] as JsonObject, $"{opPath}.expect");
                        if (opObj["components"] is not JsonObject cObj)
                            throw IcicleError.InvalidParams($"{opPath}.components", "must be an object");

                        var (arch, _, _) = world.LocateOrThrow(e);
                        var priorPresent = new JsonObject();
                        var priorAbsent = new List<string>();
                        var toWrite = new List<(ComponentDefinition Comp, object? Value)>(cObj.Count);
                        var directOverridesTouched = false;

                        foreach (var (cid, cVal) in cObj)
                        {
                            var c = GetWritableComponent(compById, cid, $"{opPath}.components.{cid}", restore);
                            if (derivedMember.HasValue)
                                EnsureDerivedWritable(c, $"{opPath}.components.{cid}", restore);
                            var mat = DecodeComponentForOp(world, c, cVal, $"{opPath}.components.{cid}", (raw, at) => DecodeEntityField(raw, i, at));
                            if (ReferenceEquals(c, CoreComponents.ChildOf) && mat is Dictionary<string, object?> dict && dict.TryGetValue("parent", out var pr) && pr is Entity pe)
                                EnsureCanReparent(e, pe, $"{opPath}.components.{cid}.parent");
                            if (ReferenceEquals(c, SceneComponents.SceneOverrides) && mat is SceneOverrideSet ovVal)
                            {
                                try { ovVal = SceneOverrides.Canonicalize(world, ovVal, $"{opPath}.components.{cid}"); }
                                catch (SceneError ex) { throw ex.ToInvalidParams(); }
                                mat = ovVal;
                                directOverridesTouched = true;
                            }

                            if (arch.Has(c))
                            {
                                if (ValueCodec.IsRestorable(c))
                                    priorPresent[cid] = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), static t => ValueCodec.EncodeEntityId(t));
                            }
                            else
                            {
                                priorAbsent.Add(cid);
                            }
                            toWrite.Add((c, mat));
                        }

                        var inv = new List<JsonObject>();
                        if (priorAbsent.Count > 0)
                        {
                            inv.Add(new JsonObject
                            {
                                ["op"] = "remove",
                                ["entity"] = ValueCodec.EncodeEntityId(e),
                                ["components"] = JsonUtil.StringArray(priorAbsent),
                            });
                        }
                        if (priorPresent.Count > 0)
                        {
                            inv.Add(new JsonObject
                            {
                                ["op"] = "insert",
                                ["entity"] = ValueCodec.EncodeEntityId(e),
                                ["components"] = priorPresent,
                                ["restore"] = true,
                            });
                        }

                        if (derivedMember.HasValue) SnapshotMemberOwners(derivedMember.Value);
                        else if (directOverridesTouched) SnapshotInstance(e);

                        perOpInverses.Add(inv);
                        foreach (var (c, val) in toWrite)
                        {
                            if (ReferenceEquals(c, SceneComponents.SceneOverrides) && val is SceneOverrideSet ovSet && ovSet.IsEmpty)
                                world.Remove(e, SceneComponents.SceneOverrides);
                            else if (!c.IsObject && !c.IsTag && val is Dictionary<string, object?> partial)
                                world.Insert(e, c, ComponentSnippet.BuildFullRecordWithDefaults(world, c.Schema, partial, $"{opPath}.components.{c.Id}"));
                            else
                                world.Insert(e, c, val);
                        }

                        if (derivedMember.HasValue)
                        {
                            var touched = toWrite.Select(static x => x.Comp).ToArray();
                            SceneOverrides.RecordDerivedComponentOverrides(world, derivedMember.Value, e, touched, $"{opPath}.components");
                        }
                        else if (directOverridesTouched && world.Get(e, SceneComponents.SceneInstance) is not null)
                        {
                            try { SceneCodec.TryRespawnSceneInstance(world, e); }
                            catch (SceneError ex) { throw ex.ToInvalidParams(); }
                        }

                        results.Add((JsonNode?)new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(e) });
                        break;
                    }

                    case "remove":
                    {
                        var e = ResolveOpEntity(opObj["entity"], i, $"{opPath}.entity");
                        var derivedMember = RequireDerivedMember(e, $"{opPath}.entity");
                        CheckExpect(e, opObj["expect"] as JsonObject, $"{opPath}.expect");
                        if (opObj["components"] is not JsonArray cArr)
                            throw IcicleError.InvalidParams($"{opPath}.components", "must be an array");

                        var (arch, _, _) = world.LocateOrThrow(e);
                        var restoreComps = new JsonObject();
                        var toRemove = new List<ComponentDefinition>(cArr.Count);
                        var directOverridesRemoved = false;

                        for (var k = 0; k < cArr.Count; k++)
                        {
                            var cid = cArr[k]!.GetValue<string>();
                            var c = GetWritableComponent(compById, cid, $"{opPath}.components[{k}]", restore: true);
                            if (ReferenceEquals(c, CoreComponents.ChildOf))
                                EnsureCanReparent(e, null, $"{opPath}.components[{k}]");
                            if (derivedMember.HasValue)
                                EnsureDerivedWritable(c, $"{opPath}.components[{k}]", restore: false);
                            if (arch.Has(c))
                            {
                                if (ValueCodec.IsRestorable(c))
                                    restoreComps[cid] = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), static t => ValueCodec.EncodeEntityId(t));
                                toRemove.Add(c);
                                if (ReferenceEquals(c, SceneComponents.SceneOverrides))
                                    directOverridesRemoved = true;
                            }
                        }

                        if (derivedMember.HasValue)
                        {
                            SceneOverrides.ValidateDerivedRemoveRequired(world, e, toRemove, $"{opPath}.components");
                            SnapshotMemberOwners(derivedMember.Value);
                        }
                        else if (directOverridesRemoved)
                        {
                            SnapshotInstance(e);
                        }

                        var inv = new List<JsonObject>();
                        if (restoreComps.Count > 0)
                        {
                            inv.Add(new JsonObject
                            {
                                ["op"] = "insert",
                                ["entity"] = ValueCodec.EncodeEntityId(e),
                                ["components"] = restoreComps,
                                ["restore"] = true,
                            });
                        }
                        perOpInverses.Add(inv);

                        foreach (var c in toRemove) world.Remove(e, c);

                        if (derivedMember.HasValue && toRemove.Count > 0)
                        {
                            SceneOverrides.RecordDerivedComponentOverrides(world, derivedMember.Value, e, toRemove, $"{opPath}.components");
                        }
                        else if (directOverridesRemoved && world.Get(e, SceneComponents.SceneInstance) is not null)
                        {
                            try { SceneCodec.TryRespawnSceneInstance(world, e); }
                            catch (SceneError ex) { throw ex.ToInvalidParams(); }
                        }
                        results.Add((JsonNode?)new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(e) });
                        break;
                    }

                    case "mutate":
                    {
                        var e = ResolveOpEntity(opObj["entity"], i, $"{opPath}.entity");
                        var derivedMember = RequireDerivedMember(e, $"{opPath}.entity");
                        CheckExpect(e, opObj["expect"] as JsonObject, $"{opPath}.expect");
                        if (opObj["components"] is not JsonObject cObj)
                            throw IcicleError.InvalidParams($"{opPath}.components", "must be an object");

                        var (arch, _, _) = world.LocateOrThrow(e);
                        var prior = new JsonObject();
                        var toWrite = new List<(ComponentDefinition Comp, object? Value)>(cObj.Count);
                        var directOverridesTouched = false;

                        foreach (var (cid, patchNode) in cObj)
                        {
                            var c = GetWritableComponent(compById, cid, $"{opPath}.components.{cid}", restore: false);
                            if (derivedMember.HasValue)
                                EnsureDerivedWritable(c, $"{opPath}.components.{cid}", restore: false);
                            if (!arch.Has(c))
                                throw IcicleError.InvalidParams($"{opPath}.components.{cid}", $"Entity {e} does not have \"{cid}\"");
                            var currentJson = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), static t => ValueCodec.EncodeEntityId(t));
                            prior[cid] = currentJson?.DeepClone();
                            var merged = SceneOverrides.MergePatchWithIndexedArrays(currentJson?.DeepClone(), patchNode);
                            var mat = DecodeComponentForOp(world, c, merged, $"{opPath}.components.{cid}", (raw, at) => DecodeEntityField(raw, i, at));
                            if (ReferenceEquals(c, CoreComponents.ChildOf) && mat is Dictionary<string, object?> dict && dict.TryGetValue("parent", out var pr) && pr is Entity pe)
                                EnsureCanReparent(e, pe, $"{opPath}.components.{cid}.parent");
                            if (ReferenceEquals(c, SceneComponents.SceneOverrides) && mat is SceneOverrideSet ovVal)
                            {
                                try { ovVal = SceneOverrides.Canonicalize(world, ovVal, $"{opPath}.components.{cid}"); }
                                catch (SceneError ex) { throw ex.ToInvalidParams(); }
                                mat = ovVal;
                                directOverridesTouched = true;
                            }
                            toWrite.Add((c, mat));
                        }

                        if (derivedMember.HasValue) SnapshotMemberOwners(derivedMember.Value);
                        else if (directOverridesTouched) SnapshotInstance(e);

                        perOpInverses.Add([
                            new JsonObject
                            {
                                ["op"] = "insert",
                                ["entity"] = ValueCodec.EncodeEntityId(e),
                                ["components"] = prior,
                                ["restore"] = true,
                            },
                        ]);
                        foreach (var (c, val) in toWrite)
                        {
                            if (ReferenceEquals(c, SceneComponents.SceneOverrides) && val is SceneOverrideSet ovSet && ovSet.IsEmpty)
                                world.Remove(e, SceneComponents.SceneOverrides);
                            else
                                world.Insert(e, c, val);
                        }

                        if (derivedMember.HasValue)
                        {
                            var touched = toWrite.Select(static x => x.Comp).ToArray();
                            SceneOverrides.RecordDerivedComponentOverrides(world, derivedMember.Value, e, touched, $"{opPath}.components");
                        }
                        else if (directOverridesTouched && world.Get(e, SceneComponents.SceneInstance) is not null)
                        {
                            try { SceneCodec.TryRespawnSceneInstance(world, e); }
                            catch (SceneError ex) { throw ex.ToInvalidParams(); }
                        }
                        results.Add((JsonNode?)new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(e) });
                        break;
                    }

                    case "reparent":
                    {
                        var e = ResolveOpEntity(opObj["entity"], i, $"{opPath}.entity");
                        CheckExpect(e, opObj["expect"] as JsonObject, $"{opPath}.expect");
                        Entity? newParent = opObj.TryGetPropertyValue("parent", out var pNode) && pNode is not null
                            ? ResolveOpEntity(pNode, i, $"{opPath}.parent")
                            : null;
                        Entity? before = opObj.TryGetPropertyValue("before", out var bNode) && bNode is not null
                            ? ResolveOpEntity(bNode, i, $"{opPath}.before")
                            : null;
                        var keepWorld = JsonSchemaValidator.TryGetBool(opObj["keepWorldTransform"], out var kw) && kw;

                        EnsureCanReparent(e, newParent, $"{opPath}.parent");
                        var oldParent = ValueCodec.TryGetParent(world, e);
                        var oldNext = world.NextSibling(e);
                        JsonNode? oldTransformJson = null;

                        if (keepWorld && world.Get(e, CoreComponents.Transform) is { } tfRec)
                        {
                            oldTransformJson = ValueCodec.EncodeComponent(world, CoreComponents.Transform, tfRec, static t => ValueCodec.EncodeEntityId(t));
                            var worldMat = VolumeMath.MatrixOf(world, e);
                            var parentMat = newParent.HasValue ? VolumeMath.MatrixOf(world, newParent.Value) : null;
                            var local = TransformMath.TransformUnder(worldMat, parentMat is null ? ReadOnlySpan<float>.Empty : parentMat);
                            if (local.HasValue)
                            {
                                var ld = local.Value;
                                world.Insert(e, CoreComponents.Transform.Init(
                                    ("translation", new[] { ld.Translation.X, ld.Translation.Y, ld.Translation.Z }),
                                    ("rotation", new[] { ld.Rotation.X, ld.Rotation.Y, ld.Rotation.Z, ld.Rotation.W }),
                                    ("scale", new[] { ld.Scale.X, ld.Scale.Y, ld.Scale.Z })));
                            }
                        }

                        if (newParent != oldParent)
                        {
                            if (newParent.HasValue)
                                world.Insert(e, CoreComponents.ChildOf.Init(("parent", newParent.Value)));
                            else
                                world.Remove(e, CoreComponents.ChildOf);
                        }

                        if (opObj.ContainsKey("before"))
                        {
                            try { world.Reorder(e, before); }
                            catch (InvalidOperationException ex) { throw IcicleError.InvalidParams($"{opPath}.before", ex.Message); }
                        }

                        var inv = new List<JsonObject>
                        {
                            new()
                            {
                                ["op"] = "reparent",
                                ["entity"] = ValueCodec.EncodeEntityId(e),
                                ["parent"] = oldParent.HasValue ? ValueCodec.EncodeEntityId(oldParent.Value) : null,
                                ["before"] = oldNext.HasValue ? ValueCodec.EncodeEntityId(oldNext.Value) : null,
                            },
                        };
                        if (oldTransformJson is not null)
                        {
                            inv.Add(new JsonObject
                            {
                                ["op"] = "insert",
                                ["entity"] = ValueCodec.EncodeEntityId(e),
                                ["components"] = new JsonObject { [CoreComponents.Transform.Id] = oldTransformJson },
                                ["restore"] = true,
                            });
                        }
                        results.Add((JsonNode?)new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(e) });
                        perOpInverses.Add(inv);
                        break;
                    }

                    case "set_resource":
                    {
                        if (!JsonSchemaValidator.TryGetString(opObj["resource"], out var rid))
                            throw IcicleError.InvalidParams($"{opPath}.resource", "must be a Resource id");
                        if (!resById.TryGetValue(rid, out var r))
                            throw IcicleError.UnknownName("Resource", rid, resById.Keys, $"{opPath}.resource");
                        if (r.IsObject && r.Serializer is null)
                            throw IcicleError.InvalidParams($"{opPath}.resource", $"Resource \"{rid}\" is not serializable");

                        var priorVal = ValueCodec.EncodeResource(world, r, world.GetRawResource(r), static t => ValueCodec.EncodeEntityId(t));
                        if (opObj.TryGetPropertyValue("expect", out var expNode) && expNode is not null)
                        {
                            if (RunScriptCodec.Match(expNode, priorVal).Count > 0)
                                throw IcicleError.Conflict($"{opPath}.expect", "does not match current resource value");
                        }

                        var rawVal = opObj["value"];
                        if (r.IsObject)
                        {
                            world.InsertObjectResource(r, r.Serializer!.Load(rawVal));
                        }
                        else
                        {
                            try
                            {
                                var lazyCanonical = AssetStore.Of(world) is { } lazyAssets ? (Func<string, string>)lazyAssets.CanonicalRef : null;
                                var decoded = ValueCodec.DecodeFields(
                                    r.Schema,
                                    rawVal,
                                    $"{opPath}.value",
                                    (rn, at) => DecodeEntityField(rn, i, at),
                                    (an, at, kind) => ValueCodec.ResolveAssetLeaf(world, an, at, kind, allowInline: true),
                                    lazyCanonical);
                                world.InsertResource(r, decoded);
                            }
                            catch (SceneError ex)
                            {
                                throw ex.ToInvalidParams();
                            }
                        }
                        perOpInverses.Add([
                            new JsonObject
                            {
                                ["op"] = "set_resource",
                                ["resource"] = rid,
                                ["value"] = priorVal?.DeepClone(),
                            },
                        ]);
                        results.Add((JsonNode?)new JsonObject { ["resource"] = rid });
                        break;
                    }
                }
            }
        }
        catch
        {
            Rollback();
            throw;
        }

        return new JsonObject
        {
            ["results"] = results,
            ["inverse"] = CombineInverses(perOpInverses),
            ["cursor"] = feed.Cursor,
        };
    }

    private static JsonArray CombineInverses(List<List<JsonObject>> perOp)
    {
        var combined = new JsonArray();
        for (var i = perOp.Count - 1; i >= 0; i--)
        {
            var baseOffset = combined.Count;
            foreach (var op in perOp[i])
            {
                var shifted = baseOffset == 0
                    ? (JsonObject)op.DeepClone()
                    : (JsonObject)AssetReference.MapStrings(op, s => ShiftTempRef(s, baseOffset))!;
                combined.Add((JsonNode?)shifted);
            }
        }
        return combined;
    }

    private static string ShiftTempRef(string s, int offset)
    {
        if (s.StartsWith('~') && int.TryParse(s[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var idx))
            return $"~{(idx + offset).ToString(CultureInfo.InvariantCulture)}";
        return s;
    }

    private static List<JsonObject> BuildSubtreeSpawnOps(World world, List<Entity> subtree, bool includeSceneId, int offset)
    {
        var indexOf = new Dictionary<Entity, int>(subtree.Count);
        for (var i = 0; i < subtree.Count; i++) indexOf[subtree[i]] = i;

        var spawns = new List<JsonObject>(subtree.Count);
        var inserts = new List<JsonObject>();

        for (var i = 0; i < subtree.Count; i++)
        {
            var e = subtree[i];
            var (arch, _, _) = world.LocateOrThrow(e);
            var comps = new JsonObject();
            var ahead = new JsonObject();
            string? sceneId = null;

            foreach (var c in arch.Components.OrderBy(static c => c.Id, StringComparer.Ordinal))
            {
                if (!ValueCodec.IsRestorable(c)) continue;
                if (ReferenceEquals(c, CoreComponents.SceneId))
                {
                    if (includeSceneId) sceneId = world.GetObject<string>(e, CoreComponents.SceneId);
                    continue;
                }
                var later = false;
                var json = ValueCodec.EncodeComponent(world, c, world.GetRaw(e, c), target =>
                {
                    if (indexOf.TryGetValue(target, out var j))
                    {
                        if (j >= i) later = true;
                        return JsonValue.Create($"~{j + offset}");
                    }
                    return ValueCodec.EncodeEntityId(target);
                });
                (later ? ahead : comps)[c.Id] = json;
            }

            var spawnOp = new JsonObject
            {
                ["op"] = "spawn",
                ["components"] = comps,
            };
            if (sceneId is not null) spawnOp["sceneId"] = sceneId;
            spawns.Add(spawnOp);

            if (ahead.Count > 0)
            {
                inserts.Add(new JsonObject
                {
                    ["op"] = "insert",
                    ["entity"] = $"~{i + offset}",
                    ["components"] = ahead,
                    ["restore"] = true,
                });
            }
        }
        spawns.AddRange(inserts);
        return spawns;
    }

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
            var saved = SceneCodec.SaveScene(ctx.App.World);
            var sceneJson = saved.Scene.ToJson();
            var result = new JsonObject
            {
                ["scene"] = sceneJson,
                ["uncovered"] = JsonUtil.StringArray(saved.Uncovered),
            };
            if (JsonSchemaValidator.TryGetString(p["path"], out var path))
            {
                var toml = SceneCodec.SceneText(saved.Scene, ctx.App.Registry);
                var existingId = ctx.App.Assets.Index.IdOf(AssetPath.Normalize(path));
                if (existingId is not null) toml = AssetId.WithAssetId(toml, existingId);
                await ctx.App.Assets.WriteFileAsync(path, Encoding.UTF8.GetBytes(toml), ctx.Connection.CancellationToken).ConfigureAwait(false);
                result["path"] = AssetPath.Normalize(path);
            }
            return result;
        },
        writeParams: ["path"]);

    private static InspectionMethodDefinition SceneLoad => InspectionMethodDefinition.DefineAsync(
        "scene.load",
        "Validates, migrates, and loads a Scene (inline scene object or mounted path) in replace or additive/merge mode.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["scene"] = Open,
            ["path"] = Str,
            ["mode"] = JsonSchemaValidator.EnumSchema("replace", "additive", "merge"),
        }),
        Open,
        static async (p, ctx) =>
        {
            var hasScene = p.TryGetPropertyValue("scene", out var sNode) && sNode is JsonObject;
            var hasPath = JsonSchemaValidator.TryGetString(p["path"], out var path);
            if (hasScene == hasPath)
                throw IcicleError.InvalidParams("", "specify exactly one of \"scene\" or \"path\"");

            JsonObject raw;
            if (hasScene)
            {
                raw = (JsonObject)sNode!;
            }
            else
            {
                raw = await ProjectManifestCodec.ReadSceneRawAsync(
                    path,
                    async () => Encoding.UTF8.GetString(await ctx.App.Assets.ReadFileAsync(path, ctx.Connection.CancellationToken).ConfigureAwait(false)),
                    "path").ConfigureAwait(false);
            }

            var modeStr = JsonSchemaValidator.TryGetString(p["mode"], out var ms) ? ms : "additive";
            var mode = modeStr == "replace" ? SceneLoadMode.Replace : SceneLoadMode.Additive;
            IReadOnlyList<Entity> spawned;
            try
            {
                spawned = SceneCodec.LoadScene(ctx.App.World, raw, mode);
            }
            catch (SceneError ex)
            {
                throw ex.ToInvalidParams("scene");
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
                ["entity"] = EntityRefSchema,
                ["components"] = JsonSchemaValidator.ArraySchema(Str),
            },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var e = ValueCodec.ResolveEntity(ctx.App.World, p["entity"], "entity");
            var names = ReadStringList(p["components"] as JsonArray);
            var copied = ComponentSnippet.Copy(ctx.App.World, e, names);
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
                ["entities"] = new JsonObject { ["type"] = "array", ["items"] = EntityRefSchema },
                ["text"] = Str,
                ["components"] = JsonSchemaValidator.ArraySchema(Str),
            },
            required: ["entities", "text"]),
        Open,
        static (p, ctx) =>
        {
            var eArr = (JsonArray)p["entities"]!;
            var targets = new Entity[eArr.Count];
            for (var i = 0; i < eArr.Count; i++) targets[i] = ValueCodec.ResolveEntity(ctx.App.World, eArr[i], $"entities[{i}]");
            var names = ReadStringList(p["components"] as JsonArray);
            var pasted = ComponentSnippet.Paste(ctx.App.World, targets, p["text"]!.GetValue<string>(), names);
            return new JsonObject
            {
                ["components"] = JsonUtil.StringArray(pasted.Components),
                ["unresolved"] = JsonUtil.StringArray(pasted.Unresolved),
                ["inverse"] = pasted.Inverse,
                ["cursor"] = ChangeFeed.For(ctx.App.World).Cursor,
            };
        });

    private static (Entity Instance, SceneMemberRecord? Member) ResolveSceneInstanceOrMember(World world, JsonNode? entityNode, string path)
    {
        var ent = ValueCodec.ResolveEntity(world, entityNode, path);
        if (SceneInstanceLedger.TryGet(world, ent, out var member))
        {
            if (!SceneOverrides.HasSceneInstanceOwnerChain(world, member))
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Entity {ent} belongs to a Sub-Scene subtree and does not support Scene Overrides.", path: path);
            return (member.RootOwner, member);
        }
        if (world.TryLocate(ent, out var arch, out _, out _) && arch.Has(SceneComponents.SceneInstance))
            return (ent, null);
        if (ValueCodec.IsSceneInstance(world, ent))
            throw new IcicleError(IcicleErrorCodes.Forbidden, $"Entity {ent} is a Sub-Scene and does not support Scene Overrides.", path: path);
        throw IcicleError.InvalidParams(path, $"Entity {ent} is neither a Scene Instance nor inside a Scene Instance subtree");
    }

    private static InspectionMethodDefinition SceneInstanceOverridesMethod => InspectionMethodDefinition.DefineSync(
        "scene.instance_overrides",
        "Inspects recorded Scene Overrides and stale targets for a Scene Instance (accepts the instance root or any derived member).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = EntityRefSchema },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var (instance, _) = ResolveSceneInstanceOrMember(world, p["entity"], "entity");
            var si = world.Get(instance, SceneComponents.SceneInstance);
            var sceneHandle = si is not null ? (uint)si["scene"]! : 0u;
            var sceneRef = sceneHandle != 0u ? ValueCodec.RefOf(world, sceneHandle) : null;
            var sceneId = ValueCodec.SceneIdOf(world, instance);
            var ov = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
            if (ov is { IsEmpty: false })
                ov = SceneOverrides.Canonicalize(world, ov, "overrides");
            var hasOverrides = ov is { IsEmpty: false };
            var stale = hasOverrides
                ? SceneOverrides.FindStaleTargets(world, instance, ov!)
                : [];
            return new JsonObject
            {
                ["instance"] = ValueCodec.EncodeEntityId(instance),
                ["sceneId"] = sceneId is not null ? JsonValue.Create(sceneId) : null,
                ["scene"] = sceneRef is not null ? JsonValue.Create(sceneRef) : null,
                ["hasOverrides"] = hasOverrides,
                ["overrides"] = hasOverrides ? ov!.ToJson() : new JsonObject(),
                ["staleTargets"] = JsonUtil.StringArray(stale),
            };
        });

    private static InspectionMethodDefinition SceneInstanceRevertOverrideMethod => InspectionMethodDefinition.DefineSync(
        "scene.instance_revert_override",
        "Reverts a field, component, entity, or all Scene Overrides on a Scene Instance (in-place when non-structural) and returns reversible inverse ops.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
                ["target"] = Str,
                ["component"] = Str,
                ["field"] = Str,
            },
            required: ["entity"]),
        Open,
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var (instance, member) = ResolveSceneInstanceOrMember(world, p["entity"], "entity");
            var target = JsonSchemaValidator.TryGetString(p["target"], out var tStr) && tStr.Length > 0
                ? tStr
                : member?.RelativePath;
            var component = JsonSchemaValidator.TryGetString(p["component"], out var cStr) && cStr.Length > 0 ? cStr : null;
            var fieldName = JsonSchemaValidator.TryGetString(p["field"], out var fStr) && fStr.Length > 0 ? fStr : null;

            if (fieldName is not null && component is null)
                throw IcicleError.InvalidParams("field", "requires \"component\"");
            if (component is not null && target is null)
                throw IcicleError.InvalidParams("component", "requires \"target\" or a derived member \"entity\"");

            var feed = ChangeFeed.For(world);
            var priorOv = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
            if (priorOv is null || priorOv.IsEmpty)
            {
                return new JsonObject
                {
                    ["instance"] = ValueCodec.EncodeEntityId(instance),
                    ["reverted"] = false,
                    ["hasOverrides"] = false,
                    ["inverse"] = new JsonArray(),
                    ["cursor"] = feed.Cursor,
                };
            }

            var (extracted, remaining) = SceneOverrides.SplitOverrides(priorOv, target, component, fieldName, world, instance);
            if (extracted.IsEmpty)
            {
                return new JsonObject
                {
                    ["instance"] = ValueCodec.EncodeEntityId(instance),
                    ["reverted"] = false,
                    ["hasOverrides"] = !priorOv.IsEmpty,
                    ["inverse"] = new JsonArray(),
                    ["cursor"] = feed.Cursor,
                };
            }

            var isStructural = extracted.RemovedEntities.Count > 0 || extracted.AddedEntities.Count > 0;
            var compById = ComponentMap(world);
            var ledger = SceneInstanceLedger.For(world);

            var canRevertInPlace = !isStructural && extracted.Entities.Count > 0;
            var inPlaceTargets = new List<(string RelPath, Entity Entity, SceneMemberRecord Rec, SceneEntityOverride ExtractedOv)>();
            if (canRevertInPlace)
            {
                foreach (var (relPath, exOv) in extracted.Entities)
                {
                    if (exOv.Set.ContainsKey(SceneComponents.SceneInstance.Id) ||
                        exOv.Add.ContainsKey(SceneComponents.SceneInstance.Id) ||
                        exOv.Remove.Contains(SceneComponents.SceneInstance.Id, StringComparer.Ordinal))
                    {
                        canRevertInPlace = false;
                        break;
                    }
                    var foundEnt = ledger.FindMember(world, instance, relPath);
                    if (!foundEnt.HasValue || !SceneInstanceLedger.TryGet(world, foundEnt.Value, out var rec))
                    {
                        canRevertInPlace = false;
                        break;
                    }
                    inPlaceTargets.Add((relPath, foundEnt.Value, rec, exOv));
                }
            }

            var inverse = new JsonArray();
            if (canRevertInPlace)
            {
                // Snapshot prior derived values and validate RequiredBy constraints before mutating.
                var plan = new List<(Entity Entity, SceneMemberRecord Rec, List<ComponentDefinition> Comps, SceneOverrides.ResolvedBaseEntity BaseEnt, SceneEntityOverride? RemOv)>();
                foreach (var (relPath, targetEnt, rec, exOv) in inPlaceTargets)
                {
                    var baseEnt = SceneOverrides.ResolveBaseEntityInInstance(world, instance, relPath);
                    var remOv = remaining.Entities.GetValueOrDefault(relPath);
                    var affectedIds = new SortedSet<string>(StringComparer.Ordinal);
                    foreach (var k in exOv.Set.Keys) affectedIds.Add(k);
                    foreach (var k in exOv.Add.Keys) affectedIds.Add(k);
                    foreach (var k in exOv.Remove) affectedIds.Add(k);

                    var comps = new List<ComponentDefinition>(affectedIds.Count);
                    var removing = new List<ComponentDefinition>();
                    foreach (var cid in affectedIds)
                    {
                        if (!compById.TryGetValue(cid, out var c)) continue;
                        comps.Add(c);
                        var keptByRemAdd = remOv is not null &&
                            (remOv.Add.ContainsKey(cid) || SceneOverrides.IsImplicitlyRequiredByAdd(compById, remOv, cid));
                        var willRemove =
                            (remOv is not null && remOv.Remove.Contains(cid, StringComparer.Ordinal)) ||
                            (!baseEnt.Found && !keptByRemAdd) ||
                            (baseEnt.Found &&
                             !(baseEnt.Components?.ContainsKey(cid) == true || baseEnt.ImplicitRequired.Contains(cid)) &&
                             !keptByRemAdd);
                        if (willRemove) removing.Add(c);
                    }
                    SceneOverrides.ValidateDerivedRemoveRequired(world, targetEnt, removing, "component");
                    plan.Add((targetEnt, rec, comps, baseEnt, remOv));
                }

                var rollback = new List<(Entity Entity, ComponentDefinition Comp, bool Had, object? Raw)>();
                var touchedMembers = new List<SceneMemberRecord>(plan.Count);
                try
                {
                    foreach (var (targetEnt, rec, comps, baseEnt, remOv) in plan)
                    {
                        var (arch, _, _) = world.LocateOrThrow(targetEnt);
                        var priorPresent = new JsonObject();
                        var priorAbsent = new List<string>();
                        foreach (var c in comps)
                        {
                            var had = arch.Has(c);
                            var raw = had ? world.GetRaw(targetEnt, c) : null;
                            rollback.Add((targetEnt, c, had, raw));
                            if (had)
                            {
                                if (ValueCodec.IsRestorable(c))
                                    priorPresent[c.Id] = ValueCodec.EncodeComponent(world, c, raw, static t => ValueCodec.EncodeEntityId(t));
                            }
                            else
                            {
                                priorAbsent.Add(c.Id);
                            }
                        }

                        foreach (var c in comps)
                        {
                            SceneOverrides.RestoreDerivedComponentInPlace(world, targetEnt, rec, c, baseEnt, remOv, $"entities.{rec.RelativePath}.{c.Id}");
                        }

                        if (priorAbsent.Count > 0)
                        {
                            inverse.Add((JsonNode?)new JsonObject
                            {
                                ["op"] = "remove",
                                ["entity"] = ValueCodec.EncodeEntityId(targetEnt),
                                ["components"] = JsonUtil.StringArray(priorAbsent),
                            });
                        }
                        if (priorPresent.Count > 0)
                        {
                            inverse.Add((JsonNode?)new JsonObject
                            {
                                ["op"] = "insert",
                                ["entity"] = ValueCodec.EncodeEntityId(targetEnt),
                                ["components"] = priorPresent,
                                ["restore"] = true,
                            });
                        }

                        touchedMembers.Add(rec);
                    }
                }
                catch (SceneError ex)
                {
                    for (var ri = rollback.Count - 1; ri >= 0; ri--)
                    {
                        var (ent, comp, had, raw) = rollback[ri];
                        if (!world.Alive(ent)) continue;
                        if (had)
                        {
                            if (comp.IsTag) world.Insert(ent, comp.Init());
                            else world.Insert(ent, comp, raw);
                        }
                        else
                        {
                            world.Remove(ent, comp);
                        }
                    }
                    throw ex.ToInvalidParams();
                }

                SceneOverrides.ApplyUpdatedOverrideSetToRoot(world, instance, touchedMembers, remaining);
            }
            else
            {
                inverse.Add((JsonNode?)new JsonObject
                {
                    ["op"] = "insert",
                    ["entity"] = ValueCodec.EncodeEntityId(instance),
                    ["components"] = new JsonObject { [SceneComponents.SceneOverrides.Id] = priorOv.ToJson() },
                    ["restore"] = true,
                });

                ApplyStructuralOverridesWithRollback(world, instance, priorOv, remaining);
            }

            return new JsonObject
            {
                ["instance"] = ValueCodec.EncodeEntityId(instance),
                ["reverted"] = true,
                ["hasOverrides"] = !remaining.IsEmpty,
                ["inverse"] = inverse,
                ["cursor"] = feed.Cursor,
            };
        });

    private static InspectionMethodDefinition SceneInstanceSetOverrideMethod => InspectionMethodDefinition.DefineSync(
        "scene.instance_set_override",
        "Applies explicit structural Scene Overrides (removedEntities, addedEntities, or full overrides) on a Scene Instance with fail-closed validation and exact inverse ops.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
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
            var (instance, _) = ResolveSceneInstanceOrMember(world, p["entity"], "entity");

            var hasRemove = JsonSchemaValidator.TryGetString(p["removeEntity"], out var removeEntity) && removeEntity.Length > 0;
            var hasRestore = JsonSchemaValidator.TryGetString(p["restoreEntity"], out var restoreEntity) && restoreEntity.Length > 0;
            var hasAdd = p["addEntity"] is JsonObject;
            var hasRemoveAdded = JsonSchemaValidator.TryGetString(p["removeAddedEntity"], out var removeAddedEntity) && removeAddedEntity.Length > 0;
            var hasRemovedList = p["removedEntities"] is JsonArray;
            var hasAddedList = p["addedEntities"] is JsonArray;
            var hasFullOverrides = p["overrides"] is JsonObject;

            if (!hasRemove && !hasRestore && !hasAdd && !hasRemoveAdded && !hasRemovedList && !hasAddedList && !hasFullOverrides)
                throw IcicleError.InvalidParams("", "specify at least one override edit parameter");

            var priorOv = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
            var baseOv = priorOv ?? SceneOverrideSet.Empty;
            var compById = ComponentMap(world);
            var assets = AssetStore.Of(world);

            SceneOverrideSet candidate;
            try
            {
                if (hasFullOverrides)
                {
                    candidate = SceneOverrideSet.FromJson(p["overrides"], "overrides");
                }
                else
                {
                    var versions = new Dictionary<string, int>(baseOv.Versions, StringComparer.Ordinal);
                    var entities = new Dictionary<string, SceneEntityOverride>(baseOv.Entities, StringComparer.Ordinal);
                    var removed = new SortedSet<string>(baseOv.RemovedEntities, StringComparer.Ordinal);
                    var added = new List<SceneAddedEntity>(baseOv.AddedEntities);

                    if (hasRemovedList)
                    {
                        removed.Clear();
                        var arr = (JsonArray)p["removedEntities"]!;
                        for (var i = 0; i < arr.Count; i++)
                        {
                            if (!JsonSchemaValidator.TryGetString(arr[i], out var rp) || !SceneOverrides.IsValidRelativePath(rp))
                                throw new SceneError($"removedEntities[{i}]", "must be a stable relative Scene Id path");
                            removed.Add(rp);
                        }
                    }

                    if (hasAddedList)
                    {
                        added.Clear();
                        var arr = (JsonArray)p["addedEntities"]!;
                        for (var i = 0; i < arr.Count; i++)
                        {
                            var ae = SceneAddedEntity.FromJson(arr[i], $"addedEntities[{i}]");
                            foreach (var (cid, _) in ae.Components)
                            {
                                if (!versions.ContainsKey(cid) && compById.TryGetValue(cid, out var c))
                                    versions[cid] = c.Version;
                            }
                            added.Add(ae);
                        }
                    }

                    if (hasRemove)
                    {
                        if (!SceneOverrides.IsValidRelativePath(removeEntity))
                            throw new SceneError("removeEntity", $"\"{removeEntity}\" must be a stable relative Scene Id path");
                        // Verify target exists when base scene is ready.
                        var siCheck = world.Get(instance, SceneComponents.SceneInstance);
                        var sh = siCheck is not null ? (uint)siCheck["scene"]! : 0u;
                        if (sh != 0u && assets?.GetState(new AssetHandle(sh)) == AssetState.Ready && !removed.Contains(removeEntity))
                        {
                            var found = SceneOverrides.ResolveBaseEntityInInstance(world, instance, removeEntity);
                            if (!found.Found)
                                throw new SceneError("removeEntity", $"target \"{removeEntity}\" does not exist in this Scene Instance");
                        }
                        removed.Add(removeEntity);
                    }

                    if (hasRestore)
                    {
                        if (!SceneOverrides.IsValidRelativePath(restoreEntity))
                            throw new SceneError("restoreEntity", $"\"{restoreEntity}\" must be a stable relative Scene Id path");
                        removed.Remove(restoreEntity);
                    }

                    if (hasRemoveAdded)
                    {
                        added.RemoveAll(a => string.Equals(a.Id, removeAddedEntity, StringComparison.Ordinal));
                    }

                    if (hasAdd)
                    {
                        var ae = SceneAddedEntity.FromJson(p["addEntity"], "addEntity");
                        foreach (var (cid, _) in ae.Components)
                        {
                            if (!versions.ContainsKey(cid) && compById.TryGetValue(cid, out var c))
                                versions[cid] = c.Version;
                        }
                        added.Add(ae);
                    }

                    candidate = new SceneOverrideSet(versions, entities, [.. removed], added);
                }

                candidate = SceneOverrides.Canonicalize(world, candidate, "overrides");

                // Validate full application against resolved base scene BEFORE mutating world (fail closed!).
                var si = world.Get(instance, SceneComponents.SceneInstance);
                var sceneHandle = si is not null ? (uint)si["scene"]! : 0u;
                if (sceneHandle != 0u && assets is not null && assets.GetState(new AssetHandle(sceneHandle)) == AssetState.Ready && !candidate.IsEmpty)
                {
                    var sceneData = assets.GetData(sceneHandle);
                    var raw = sceneData as JsonObject ?? (sceneData as SceneDocument)?.ToJson();
                    if (raw is not null)
                    {
                        var resolved = SceneCodec.ResolveSceneDocument(world, raw, selfHandle: sceneHandle);
                        if (resolved.Status == SceneResolveStatus.Ready && resolved.Document is not null)
                        {
                            _ = SceneOverrides.ApplyToDocument(world, resolved.Document, candidate);
                        }
                    }
                }
            }
            catch (SceneError ex)
            {
                throw ex.ToInvalidParams();
            }

            var inverse = new JsonArray();
            if (priorOv is null || priorOv.IsEmpty)
            {
                inverse.Add((JsonNode?)new JsonObject
                {
                    ["op"] = "remove",
                    ["entity"] = ValueCodec.EncodeEntityId(instance),
                    ["components"] = JsonUtil.StringArray([SceneComponents.SceneOverrides.Id]),
                });
            }
            else
            {
                inverse.Add((JsonNode?)new JsonObject
                {
                    ["op"] = "insert",
                    ["entity"] = ValueCodec.EncodeEntityId(instance),
                    ["components"] = new JsonObject { [SceneComponents.SceneOverrides.Id] = priorOv.ToJson() },
                    ["restore"] = true,
                });
            }

            ApplyStructuralOverridesWithRollback(world, instance, priorOv, candidate);

            return new JsonObject
            {
                ["instance"] = ValueCodec.EncodeEntityId(instance),
                ["hasOverrides"] = !candidate.IsEmpty,
                ["overrides"] = candidate.ToJson(),
                ["inverse"] = inverse,
                ["cursor"] = ChangeFeed.For(world).Cursor,
            };
        });

    private static void ApplyStructuralOverridesWithRollback(
        World world,
        Entity instance,
        SceneOverrideSet? priorOv,
        SceneOverrideSet nextOv)
    {
        var prevSpawned = world.Get(instance, SceneComponents.SpawnedScene);
        var prevSpawnSeq = prevSpawned is not null ? (uint)prevSpawned["spawn"]! : 0u;
        var prevSceneHandle = prevSpawned is not null ? (uint)prevSpawned["scene"]! : 0u;

        if (nextOv.IsEmpty)
            world.Remove(instance, SceneComponents.SceneOverrides);
        else
            world.Insert(instance, SceneComponents.SceneOverrides.Init(nextOv));

        try
        {
            if (!SceneCodec.TryRespawnSceneInstance(world, instance, allowInitialSpawn: prevSpawned is not null) &&
                prevSpawnSeq != 0u)
            {
                SceneCodec.SyncSpawnedOverrideHash(world, instance, nextOv.ContentHash);
            }
        }
        catch (SceneError ex)
        {
            if (priorOv is null || priorOv.IsEmpty) world.Remove(instance, SceneComponents.SceneOverrides);
            else world.Insert(instance, SceneComponents.SceneOverrides.Init(priorOv));

            // If outer DespawnChildren/MaterializeScenePlan already replaced children before a nested respawn threw,
            // synchronously restore the live world back to priorOv so it is never left half-replaced.
            var afterSpawned = world.Get(instance, SceneComponents.SpawnedScene);
            var afterSpawnSeq = afterSpawned is not null ? (uint)afterSpawned["spawn"]! : 0u;
            if (afterSpawnSeq != prevSpawnSeq)
            {
                if (prevSpawnSeq != 0u)
                {
                    try { SceneCodec.TryRespawnSceneInstance(world, instance, allowInitialSpawn: true); }
                    catch (SceneError) { }
                }
                else
                {
                    SceneCodec.DespawnChildren(world, instance);
                    if (prevSpawned is not null)
                    {
                        world.Insert(instance, SceneComponents.SpawnedScene.Init(
                            ("scene", prevSceneHandle),
                            ("spawn", 0u),
                            ("overrideHash", priorOv?.ContentHash ?? 0u)));
                    }
                }
            }
            throw ex.ToInvalidParams();
        }
    }

    private static InspectionMethodDefinition SceneInstanceApplyToSourceMethod => InspectionMethodDefinition.DefineAsync(
        "scene.instance_apply_to_source",
        "Merges Scene Instance overrides into its writable source .scene TOML file (preserving Asset Id; folding into overrides for Scene Variants), reloads the asset, and clears applied overrides.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
                ["target"] = Str,
                ["component"] = Str,
            },
            required: ["entity"]),
        Open,
        static async (p, ctx) =>
        {
            var world = ctx.App.World;
            var assets = ctx.App.Assets;
            var (instance, member) = ResolveSceneInstanceOrMember(world, p["entity"], "entity");
            var target = JsonSchemaValidator.TryGetString(p["target"], out var tStr) && tStr.Length > 0
                ? tStr
                : member?.RelativePath;
            var component = JsonSchemaValidator.TryGetString(p["component"], out var cStr) && cStr.Length > 0 ? cStr : null;
            if (component is not null && target is null)
                throw IcicleError.InvalidParams("component", "requires \"target\" or a derived member \"entity\"");

            var si = world.Get(instance, SceneComponents.SceneInstance);
            var sceneHandle = si is not null ? (uint)si["scene"]! : 0u;
            if (sceneHandle == 0u)
                throw new IcicleError(IcicleErrorCodes.BadState, $"Scene Instance {instance} has no Scene.");

            var info = assets.GetInfo(sceneHandle)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, $"Scene handle {sceneHandle} is unknown.");
            if (info.State != AssetState.Ready)
                throw new IcicleError(IcicleErrorCodes.BadState, $"Scene \"{info.Ref}\" is not ready ({info.State.ToWireName()}).");

            if (info.Path.StartsWith('#'))
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot apply overrides to anonymous Scene \"{info.Ref}\".", path: "entity");

            var (fileTarget, subName) = AssetReference.SplitName(info.Path);
            if (subName.Length > 0)
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Cannot apply overrides to imported sub-asset Scene \"{info.Ref}\".", path: "entity");

            string filePath;
            try { filePath = assets.ResolveFilePath(fileTarget); }
            catch (Exception ex) { throw new IcicleError(IcicleErrorCodes.BadState, ex.Message, path: "entity"); }

            var foundSrc = assets.FindSource(filePath);
            if (foundSrc is null || !foundSrc.Value.Source.CanWrite || foundSrc.Value.Source.IsBaked)
                throw new IcicleError(IcicleErrorCodes.Forbidden, $"Source Scene \"{filePath}\" is read-only.", path: "entity");

            var feed = ChangeFeed.For(world);
            var priorOv = world.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
            if (priorOv is null || priorOv.IsEmpty)
            {
                return new JsonObject
                {
                    ["instance"] = ValueCodec.EncodeEntityId(instance),
                    ["path"] = filePath,
                    ["ref"] = info.Ref,
                    ["applied"] = false,
                    ["hasOverrides"] = false,
                    ["cursor"] = feed.Cursor,
                };
            }

            var (toApply, remaining) = SceneOverrides.SplitOverrides(priorOv, target, component, field: null, world, instance);
            if (toApply.IsEmpty)
            {
                return new JsonObject
                {
                    ["instance"] = ValueCodec.EncodeEntityId(instance),
                    ["path"] = filePath,
                    ["ref"] = info.Ref,
                    ["applied"] = false,
                    ["hasOverrides"] = !priorOv.IsEmpty,
                    ["cursor"] = feed.Cursor,
                };
            }

            var sourceBytes = await assets.ReadFileAsync(filePath, ctx.Connection.CancellationToken).ConfigureAwait(false);
            var sourceText = Encoding.UTF8.GetString(sourceBytes);
            var existingId = AssetId.AssetIdOf(sourceText);

            JsonObject updatedSourceDoc;
            try
            {
                var sourceDoc = SceneCodec.ParseRaw(sourceText);
                updatedSourceDoc = SceneOverrides.ApplyToSourceDocument(world, sourceDoc, toApply);
            }
            catch (SceneError ex)
            {
                throw ex.ToInvalidParams();
            }

            var toml = SceneCodec.SceneText(updatedSourceDoc, ctx.App.Registry);
            if (existingId is not null) toml = AssetId.WithAssetId(toml, existingId);
            await assets.WriteFileAsync(filePath, Encoding.UTF8.GetBytes(toml), ctx.Connection.CancellationToken).ConfigureAwait(false);

            assets.Reload(info.Ref);
            await assets.SettledAsync(ctx.Connection.CancellationToken).ConfigureAwait(false);
            var eventWriter = world.Registry.GetEntry(MessageDefinition.Kind, CoreMessages.AssetEvent.Id) is not null
                ? new MessageWriter(world.Messages.Write, CoreMessages.AssetEvent)
                : null;
            assets.ApplyPending(eventWriter);

            if (remaining.IsEmpty)
                world.Remove(instance, SceneComponents.SceneOverrides);
            else
                world.Insert(instance, SceneComponents.SceneOverrides.Init(remaining));
            SceneCodec.SyncSpawnedOverrideHash(world, instance, remaining.ContentHash);

            return new JsonObject
            {
                ["instance"] = ValueCodec.EncodeEntityId(instance),
                ["path"] = filePath,
                ["ref"] = info.Ref,
                ["applied"] = true,
                ["hasOverrides"] = !remaining.IsEmpty,
                ["cursor"] = feed.Cursor,
            };
        });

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
            ["path"] = info.Path,
            ["state"] = info.State.ToWireName(),
            ["generation"] = info.Generation,
            ["warnings"] = JsonUtil.StringArray(info.Warnings),
            ["previewed"] = info.Previewed,
        };
        if (info.Error is not null) obj["error"] = info.Error;
        if (info.Id is not null) obj["id"] = info.Id;
        if (info.Details is not null) obj["details"] = info.Details.DeepClone();
        return obj;
    }

    private static InspectionMethodDefinition AssetList => InspectionMethodDefinition.DefineAsync(
        "asset.list",
        "Lists tracked Assets and mounted source files, optionally filtered by Asset Kind id.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["kind"] = Str }),
        Open,
        static async (p, ctx) =>
        {
            var kind = JsonSchemaValidator.TryGetString(p["kind"], out var k) ? k : null;
            var arr = new JsonArray();
            foreach (var info in ctx.App.Assets.GetEntries(kind)) arr.Add((JsonNode?)SerializeAssetInfo(info));
            var listedFiles = await ctx.App.Assets.ListFilesAsync(ctx.Connection.CancellationToken).ConfigureAwait(false);
            var filesArr = new JsonArray();
            foreach (var path in listedFiles)
            {
                var fileKind = ctx.App.Assets.FindKindForFile(path)?.Id;
                if (kind is not null && !string.Equals(fileKind, kind, StringComparison.Ordinal))
                    continue;
                var fo = new JsonObject { ["path"] = path };
                if (ctx.App.Assets.Index.IdOf(path) is { Length: > 0 } id) fo["id"] = id;
                if (fileKind is not null) fo["kind"] = fileKind;
                filesArr.Add((JsonNode?)fo);
            }
            return new JsonObject { ["assets"] = arr, ["files"] = filesArr };
        });

    private static InspectionMethodDefinition AssetResolve => InspectionMethodDefinition.DefineSync(
        "asset.resolve",
        "Resolves an Asset reference to its canonical form and backing file path.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = Str }, ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var r = p["ref"]!.GetValue<string>();
            var canonical = ctx.App.Assets.CanonicalRef(r);
            var (kind, path) = AssetReference.Parse(canonical);
            var (target, sub) = AssetReference.SplitName(path);
            string? file = null;
            if (!path.StartsWith('#'))
            {
                try { file = ctx.App.Assets.ResolveFilePath(target); } catch { }
            }
            var obj = new JsonObject { ["ref"] = canonical, ["kind"] = kind };
            if (file is not null) obj["path"] = file + sub;
            return obj;
        });

    private static InspectionMethodDefinition AssetJobsMethod => InspectionMethodDefinition.DefineSync(
        "asset.jobs",
        "Returns import/bake job counters.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var j = ctx.App.Assets.Jobs;
            return new JsonObject { ["importing"] = j.Importing, ["baking"] = j.Baking, ["done"] = j.Done, ["failed"] = j.Failed };
        });

    private static InspectionMethodDefinition AssetInfoMethod => InspectionMethodDefinition.DefineSync(
        "asset.info",
        "Returns status, generation, warnings, error, and details for an Asset reference.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = Str }, ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var r = p["ref"]!.GetValue<string>();
            var info = ctx.App.Assets.GetInfo(r)
                ?? throw IcicleError.UnknownName("Asset", r, ctx.App.Assets.GetEntries().Select(static a => a.Ref), "ref");
            return SerializeAssetInfo(info);
        });

    private static InspectionMethodDefinition AssetLoad => InspectionMethodDefinition.DefineSync(
        "asset.load",
        "Requests an Asset load (takes effect at the start of the next Step).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = Str }, ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var handle = ctx.App.Assets.Load(p["ref"]!.GetValue<string>());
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
            var handle = ctx.App.Assets.Reload(p["ref"]!.GetValue<string>());
            return SerializeAssetInfo(ctx.App.Assets.GetInfo(handle)!);
        });

    private static InspectionMethodDefinition AssetRelease => InspectionMethodDefinition.DefineSync(
        "asset.release",
        "Queues deferred release of an Asset (and unreferenced transitive dependencies when cascade is true).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["ref"] = Str, ["cascade"] = Bool },
            ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var r = p["ref"]!.GetValue<string>();
            var cascade = JsonSchemaValidator.TryGetBool(p["cascade"], out var c) && c;
            if (cascade)
            {
                var queued = AssetReferrers.CascadeRelease(ctx.App.World, r);
                return new JsonObject { ["released"] = JsonUtil.StringArray(queued) };
            }
            var ok = ctx.App.Assets.Release(r);
            return new JsonObject { ["released"] = JsonUtil.StringArray(ok ? [ctx.App.Assets.CanonicalRef(r)] : []) };
        });

    private static InspectionMethodDefinition AssetRead => InspectionMethodDefinition.DefineAsync(
        "asset.read",
        "Reads an Asset file as text, base64, or parsed TOML document JSON.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["path"] = Str,
            ["encoding"] = JsonSchemaValidator.EnumSchema("text", "base64", "json"),
        }, ["path"]),
        Open,
        static async (p, ctx) =>
        {
            var path = p["path"]!.GetValue<string>();
            var enc = JsonSchemaValidator.TryGetString(p["encoding"], out var e) ? e : "text";
            byte[] bytes;
            try { bytes = await ctx.App.Assets.ReadFileAsync(path, ctx.Connection.CancellationToken).ConfigureAwait(false); }
            catch (NotFoundError) { throw IcicleError.UnknownName("file", path, [], "path"); }
            return enc switch
            {
                "base64" => new JsonObject { ["path"] = path, ["base64"] = Convert.ToBase64String(bytes) },
                "json" => new JsonObject { ["path"] = path, ["json"] = TomlParser.Parse(AssetId.WithoutAssetId(Encoding.UTF8.GetString(bytes))) },
                _ => new JsonObject { ["path"] = path, ["text"] = Encoding.UTF8.GetString(bytes) },
            };
        });

    private static InspectionMethodDefinition AssetWrite => InspectionMethodDefinition.DefineAsync(
        "asset.write",
        "Writes an Asset file from json, text, or base64 payload.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["path"] = Str,
            ["text"] = Str,
            ["base64"] = Str,
            ["json"] = Open,
            ["create"] = Bool,
        }, ["path"]),
        Open,
        static async (p, ctx) =>
        {
            var path = AssetPath.Normalize(p["path"]!.GetValue<string>());
            byte[] bytes;
            if (p["json"] is JsonObject jObj)
            {
                var kind = ctx.App.Assets.FindKindForFile(path);
                bytes = kind?.Author is not null
                    ? kind.Author(jObj, ctx.App.Registry)
                    : Encoding.UTF8.GetBytes(TomlEmitter.Emit(jObj));
                var existingId = ctx.App.Assets.Index.IdOf(path);
                if (existingId is not null)
                    bytes = Encoding.UTF8.GetBytes(AssetId.WithAssetId(Encoding.UTF8.GetString(bytes), existingId));
            }
            else if (JsonSchemaValidator.TryGetString(p["text"], out var text))
            {
                bytes = Encoding.UTF8.GetBytes(text);
            }
            else if (JsonSchemaValidator.TryGetString(p["base64"], out var b64))
            {
                bytes = Convert.FromBase64String(b64);
            }
            else
            {
                throw IcicleError.InvalidParams("", "provide one of \"json\", \"text\", or \"base64\"");
            }
            await ctx.App.Assets.WriteFileAsync(path, bytes, ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["path"] = path, ["bytes"] = bytes.Length };
        });

    private static InspectionMethodDefinition AssetPreview => InspectionMethodDefinition.DefineSync(
        "asset.preview",
        "Injects an authored JSON preview for an Asset in memory without modifying disk.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["ref"] = Str, ["json"] = Open },
            ["ref", "json"]),
        Open,
        static (p, ctx) =>
        {
            var handle = ctx.App.Assets.PreviewJson(p["ref"]!.GetValue<string>(), p["json"]);
            return SerializeAssetInfo(ctx.App.Assets.GetInfo(handle)!);
        });

    private static InspectionMethodDefinition AssetConfigure => InspectionMethodDefinition.DefineAsync(
        "asset.configure",
        "Applies a JSON Merge Patch to a source file's .import sidecar.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["path"] = Str, ["patch"] = Open },
            ["path", "patch"]),
        Open,
        static async (p, ctx) =>
        {
            var doc = await AssetAuthoring.ConfigureAsync(ctx.App.Assets, p["path"]!.GetValue<string>(), (JsonObject)p["patch"]!).ConfigureAwait(false);
            return new JsonObject { ["settings"] = doc };
        });

    private static InspectionMethodDefinition AssetMove => InspectionMethodDefinition.DefineAsync(
        "asset.move",
        "Moves an Asset file and its sidecars, rewriting path references in authored TOML files.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["from"] = Str, ["to"] = Str },
            ["from", "to"]),
        Open,
        static async (p, ctx) =>
        {
            var rewritten = await AssetAuthoring.MoveAsync(ctx.App.Assets, p["from"]!.GetValue<string>(), p["to"]!.GetValue<string>()).ConfigureAwait(false);
            return new JsonObject { ["rewritten"] = JsonUtil.StringArray(rewritten) };
        });

    private static InspectionMethodDefinition AssetCopy => InspectionMethodDefinition.DefineAsync(
        "asset.copy",
        "Copies an Asset file and its sidecars.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["from"] = Str, ["to"] = Str },
            ["from", "to"]),
        Open,
        static async (p, ctx) =>
        {
            await AssetAuthoring.CopyAsync(ctx.App.Assets, p["from"]!.GetValue<string>(), p["to"]!.GetValue<string>()).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true };
        });

    private static InspectionMethodDefinition AssetExtract => InspectionMethodDefinition.DefineAsync(
        "asset.extract",
        "Extracts an imported sub-asset into a standalone authored file and remaps .import when supported.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["ref"] = Str, ["path"] = Str },
            ["ref", "path"]),
        Open,
        static async (p, ctx) =>
        {
            var (path, newRef, id) = await AssetAuthoring.ExtractAsync(ctx.App.Assets, p["ref"]!.GetValue<string>(), p["path"]!.GetValue<string>()).ConfigureAwait(false);
            return new JsonObject { ["path"] = path, ["ref"] = newRef, ["id"] = id };
        });

    private static InspectionMethodDefinition AssetDelete => InspectionMethodDefinition.DefineAsync(
        "asset.delete",
        "Deletes an Asset file and its sidecars (supports dryRun).",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["path"] = Str, ["dryRun"] = Bool },
            ["path"]),
        Open,
        static async (p, ctx) =>
        {
            var dry = JsonSchemaValidator.TryGetBool(p["dryRun"], out var d) && d;
            var removed = await AssetAuthoring.DeleteAsync(ctx.App.Assets, p["path"]!.GetValue<string>(), dry).ConfigureAwait(false);
            return new JsonObject { ["removed"] = JsonUtil.StringArray(removed), ["dryRun"] = dry };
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
        "Assigns missing Asset Ids and splits duplicated copies.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["paths"] = JsonSchemaValidator.ArraySchema(Str),
            ["random"] = Bool,
            ["dryRun"] = Bool,
            ["fix"] = Bool,
        }),
        Open,
        static async (p, ctx) =>
        {
            var res = await AssetAssigner.AssignIdsAsync(ctx.App.Assets, new AssignIdsOptions(
                Paths: ReadStringList(p["paths"] as JsonArray),
                Random: JsonSchemaValidator.TryGetBool(p["random"], out var r) && r,
                DryRun: JsonSchemaValidator.TryGetBool(p["dryRun"], out var d) && d,
                Fix: JsonSchemaValidator.TryGetBool(p["fix"], out var f) && f)).ConfigureAwait(false);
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
            return new JsonObject { ["assigned"] = assignedArr, ["problems"] = probArr };
        });

    private static InspectionMethodDefinition AssetReferrersMethod => InspectionMethodDefinition.DefineSync(
        "asset.referrers",
        "Lists all Entities, Resources, and Assets referencing an Asset.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["ref"] = Str }, ["ref"]),
        Open,
        static (p, ctx) =>
        {
            var handle = ctx.App.Assets.Lookup(p["ref"]!.GetValue<string>());
            var arr = new JsonArray();
            if (handle.HasValue)
            {
                foreach (var r in AssetReferrers.GetReferrers(ctx.App.World, handle.Value))
                    arr.Add((JsonNode?)r.ToJson());
            }
            return new JsonObject { ["referrers"] = arr };
        });

    private static InspectionMethodDefinition AssetUnreferenced => InspectionMethodDefinition.DefineSync(
        "asset.unreferenced",
        "Lists ready Assets not referenced by any Entity, Resource, or Asset.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["kind"] = Str }),
        Open,
        static (p, ctx) =>
        {
            var kind = JsonSchemaValidator.TryGetString(p["kind"], out var k) ? k : null;
            return new JsonObject { ["assets"] = JsonUtil.StringArray(AssetReferrers.GetUnreferenced(ctx.App.World, kind)) };
        });

    private static InspectionMethodDefinition AssetChangesMethod => InspectionMethodDefinition.DefineSync(
        "asset.changes",
        "Reads Asset lifecycle changes (loaded/failed/reloaded/released/renamed) since cursor.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["since"] = Int0 }),
        Open,
        static (p, ctx) =>
        {
            var since = JsonSchemaValidator.TryGetInt64(p["since"], out var s) ? s : 0L;
            var read = ctx.App.Assets.Changes.ReadSince(since);
            var arr = new JsonArray();
            foreach (var ch in read.Records)
            {
                var o = new JsonObject { ["handle"] = ch.Handle, ["ref"] = ch.Ref, ["event"] = ch.Event };
                if (ch.PreviousRef is not null) o["previousRef"] = ch.PreviousRef;
                arr.Add((JsonNode?)o);
            }
            return new JsonObject { ["changes"] = arr, ["cursor"] = read.Cursor };
        });

    private static InspectionMethodDefinition AssetFileChanges => InspectionMethodDefinition.DefineSync(
        "asset.file_changes",
        "Reads watcher file change paths since cursor.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["since"] = Int0 }),
        Open,
        static (p, ctx) =>
        {
            var since = JsonSchemaValidator.TryGetInt64(p["since"], out var s) ? s : 0L;
            var read = ctx.App.Assets.FileChanges.ReadSince(since);
            return new JsonObject { ["paths"] = JsonUtil.StringArray(read.Records), ["cursor"] = read.Cursor };
        });

    private static InspectionMethodDefinition AssetFile => InspectionMethodDefinition.DefineAsync(
        "asset.file",
        "Describes a mounted source file (id, kind, importer, source, holder).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["path"] = Str }, ["path"]),
        Open,
        static async (p, ctx) =>
        {
            var path = AssetPath.Normalize(p["path"]!.GetValue<string>());
            var found = ctx.App.Assets.FindSource(path);
            var kind = ctx.App.Assets.FindKindForFile(path);
            var imp = ctx.App.Assets.FindImporterForFile(path);
            var exists = true;
            try { _ = await ctx.App.Assets.ReadFileAsync(path, ctx.Connection.CancellationToken).ConfigureAwait(false); }
            catch (NotFoundError) { exists = false; }
            return new JsonObject
            {
                ["path"] = path,
                ["exists"] = exists,
                ["id"] = ctx.App.Assets.Index.IdOf(path),
                ["source"] = found?.Source.Id,
                ["kind"] = kind?.Id,
                ["importer"] = imp?.Id,
                ["holder"] = ctx.App.Assets.IdHolderOf(path),
            };
        });

    private static InspectionMethodDefinition AssetImporters => InspectionMethodDefinition.DefineSync(
        "asset.importers",
        "Lists all enabled Importers and their claimed extensions/produced kinds.",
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
                    ["defaults"] = imp.Defaults.DeepClone(),
                    ["settings"] = imp.SettingsSchema.DeepClone(),
                });
            }
            return new JsonObject { ["importers"] = arr };
        });

    private static InspectionMethodDefinition AssetKinds => InspectionMethodDefinition.DefineSync(
        "asset.kinds",
        "Lists all enabled Asset Kinds.",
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
        "Scans authored TOML files for broken Asset references.",
        InspectionEffect.Read,
        Empty,
        Open,
        static async (_, ctx) =>
        {
            var broken = await AssetAuthoring.FindBrokenRefsAsync(ctx.App.Assets).ConfigureAwait(false);
            var arr = new JsonArray();
            foreach (var b in broken)
                arr.Add((JsonNode?)new JsonObject { ["file"] = b.File, ["ref"] = b.Ref, ["reason"] = b.Reason });
            return new JsonObject { ["broken"] = arr };
        });

    // -------------------------------------------------------------------------
    // input.* & storage.*
    // -------------------------------------------------------------------------

    private static InspectionMethodDefinition InputSend => InspectionMethodDefinition.DefineSync(
        "input.send",
        "Injects synthetic HostInputEvent entries into icicle.InputFrame for the next Step.",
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
            var evArr = (JsonArray)p["events"]!;
            var parsed = new List<HostInputEvent>(evArr.Count);
            for (var i = 0; i < evArr.Count; i++)
                parsed.Add(ParseInputEvent((JsonObject)evArr[i]!, $"events[{i}]"));
            var queued = frame.Queue(parsed);
            return new JsonObject { ["queued"] = parsed.Count, ["pending"] = queued };
        });

    private static InspectionMethodDefinition InputState => InspectionMethodDefinition.DefineSync(
        "input.state",
        "Reads current evaluated device and semantic action input state.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var state = ctx.App.World.Registry.GetEntry(ResourceDefinition.Kind, InputPlugin.InputState.Id) is not null
                ? ctx.App.World.GetObjectResource<InputStateStore>(InputPlugin.InputState)
                : null;
            if (state is null)
                throw new IcicleError(IcicleErrorCodes.BadState, "InputPlugin is not installed on this App.");
            var btns = new JsonArray();
            foreach (var b in state.PressedMouseButtons()) btns.Add((JsonNode?)JsonValue.Create(b));
            return new JsonObject
            {
                ["keys"] = JsonUtil.StringArray(state.PressedKeys()),
                ["mouseButtons"] = btns,
                ["mousePosition"] = new JsonArray((JsonNode?)JsonValue.Create(state.MousePosition.X), (JsonNode?)JsonValue.Create(state.MousePosition.Y)),
                ["mouseDelta"] = new JsonArray((JsonNode?)JsonValue.Create(state.MouseDelta.Dx), (JsonNode?)JsonValue.Create(state.MouseDelta.Dy)),
                ["wheelDelta"] = new JsonArray((JsonNode?)JsonValue.Create(state.WheelDelta.Dx), (JsonNode?)JsonValue.Create(state.WheelDelta.Dy)),
            };
        });

    private static InspectionMethodDefinition InputBindings => InspectionMethodDefinition.DefineSync(
        "input.bindings",
        "Lists registered semantic action names.",
        InspectionEffect.Read,
        Empty,
        Open,
        static (_, ctx) =>
        {
            var actions = ctx.App.World.Registry.GetEntry(ResourceDefinition.Kind, InputPlugin.InputActions.Id) is not null
                ? ctx.App.World.GetObjectResource<InputActionsStore>(InputPlugin.InputActions)
                : null;
            if (actions is null)
                throw new IcicleError(IcicleErrorCodes.BadState, "InputPlugin is not installed on this App.");
            return new JsonObject { ["actions"] = JsonUtil.StringArray(actions.ActionNames().OrderBy(static a => a, StringComparer.Ordinal)) };
        });

    private static InspectionMethodDefinition InputBind => InspectionMethodDefinition.DefineSync(
        "input.bind",
        "Binds a semantic action to one or more key/mouse/gamepad bindings.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["action"] = Str,
                ["bindings"] = new JsonObject { ["type"] = "array", ["items"] = Open },
            },
            ["action", "bindings"]),
        Open,
        static (p, ctx) =>
        {
            var actions = ctx.App.World.Registry.GetEntry(ResourceDefinition.Kind, InputPlugin.InputActions.Id) is not null
                ? ctx.App.World.GetObjectResource<InputActionsStore>(InputPlugin.InputActions)
                : null;
            if (actions is null)
                throw new IcicleError(IcicleErrorCodes.BadState, "InputPlugin is not installed on this App.");
            var list = new List<InputBinding>();
            foreach (var item in (JsonArray)p["bindings"]!)
            {
                if (item is not JsonObject bo || !JsonSchemaValidator.TryGetString(bo["kind"], out var kind))
                    throw IcicleError.InvalidParams("bindings", "each binding requires a \"kind\"");
                var scale = JsonSchemaValidator.TryGetDouble(bo["scale"], out var sc) ? sc : 1.0;
                list.Add(kind switch
                {
                    "key" => new KeyBinding(bo["code"]!.GetValue<string>(), scale),
                    "mouseButton" => new MouseButtonBinding(bo["button"]!.GetValue<int>(), scale),
                    "gamepadButton" => new GamepadButtonBinding((GamepadButton)bo["button"]!.GetValue<int>(), null, scale),
                    "gamepadAxis" => new GamepadAxisBinding((GamepadAxis)bo["axis"]!.GetValue<int>(), null, JsonSchemaValidator.TryGetDouble(bo["deadzone"], out var dz) ? dz : 0.15, scale),
                    _ => throw IcicleError.InvalidParams("bindings", $"unknown binding kind \"{kind}\""),
                });
            }
            actions.Bind(p["action"]!.GetValue<string>(), list);
            return new JsonObject { ["ok"] = true };
        });

    private static IHostStorage RequireStorage(App app)
    {
        if (app.Registry.GetEntry(ResourceDefinition.Kind, StoragePlugin.Resource.Id) is null)
            throw new IcicleError(IcicleErrorCodes.BadState, "StoragePlugin is not installed on this App.");
        return app.World.GetObjectResource<IHostStorage>(StoragePlugin.Resource)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Storage resource is not initialized.");
    }

    private static InspectionMethodDefinition StorageList => InspectionMethodDefinition.DefineAsync(
        "storage.list",
        "Lists keys stored in HostStorage matching optional prefix.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["prefix"] = Str }),
        Open,
        static async (p, ctx) =>
        {
            var prefix = JsonSchemaValidator.TryGetString(p["prefix"], out var px) ? px : string.Empty;
            var keys = await RequireStorage(ctx.App).KeysAsync(prefix, ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["keys"] = JsonUtil.StringArray(keys) };
        });

    private static InspectionMethodDefinition StorageGet => InspectionMethodDefinition.DefineAsync(
        "storage.get",
        "Reads a value from HostStorage by key.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["key"] = Str }, ["key"]),
        Open,
        static async (p, ctx) =>
        {
            var val = await RequireStorage(ctx.App).GetAsync(p["key"]!.GetValue<string>(), ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["value"] = val };
        });

    private static InspectionMethodDefinition StorageSet => InspectionMethodDefinition.DefineAsync(
        "storage.set",
        "Writes a string value to HostStorage by key.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["key"] = Str, ["value"] = Str }, ["key", "value"]),
        Open,
        static async (p, ctx) =>
        {
            await RequireStorage(ctx.App).SetAsync(p["key"]!.GetValue<string>(), p["value"]!.GetValue<string>(), ctx.Connection.CancellationToken).ConfigureAwait(false);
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
            await RequireStorage(ctx.App).RemoveAsync(p["key"]!.GetValue<string>(), ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true };
        });

    private static InspectionMethodDefinition StorageClear => InspectionMethodDefinition.DefineAsync(
        "storage.clear",
        "Removes all keys matching optional prefix from HostStorage.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["prefix"] = Str }),
        Open,
        static async (p, ctx) =>
        {
            var storage = RequireStorage(ctx.App);
            var prefix = JsonSchemaValidator.TryGetString(p["prefix"], out var px) ? px : string.Empty;
            var keys = await storage.KeysAsync(prefix, ctx.Connection.CancellationToken).ConfigureAwait(false);
            foreach (var k in keys) await storage.RemoveAsync(k, ctx.Connection.CancellationToken).ConfigureAwait(false);
            return new JsonObject { ["removed"] = keys.Count };
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed class RegistryMaps(
        int compCount,
        FrozenDictionary<string, ComponentDefinition> components,
        int resCount,
        FrozenDictionary<string, ResourceDefinition> resources,
        int msgCount,
        FrozenDictionary<string, MessageDefinition> messages)
    {
        public int CompCount { get; } = compCount;
        public FrozenDictionary<string, ComponentDefinition> Components { get; } = components;
        public int ResCount { get; } = resCount;
        public FrozenDictionary<string, ResourceDefinition> Resources { get; } = resources;
        public int MsgCount { get; } = msgCount;
        public FrozenDictionary<string, MessageDefinition> Messages { get; } = messages;
    }

    private static readonly ConditionalWeakTable<IRegistry, RegistryMaps> CachedRegistryMaps = new();

    private static RegistryMaps GetRegistryMaps(World world)
    {
        var reg = world.Registry;
        var comps = reg.GetEntries(ComponentDefinition.Kind);
        var ress = reg.GetEntries(ResourceDefinition.Kind);
        var msgs = reg.GetEntries(MessageDefinition.Kind);
        if (CachedRegistryMaps.TryGetValue(reg, out var cached) &&
            cached.CompCount == comps.Count &&
            cached.ResCount == ress.Count &&
            cached.MsgCount == msgs.Count)
        {
            return cached;
        }
        var built = new RegistryMaps(
            comps.Count,
            comps.ToFrozenDictionary(static e => e.Id, static e => e.Value, StringComparer.Ordinal),
            ress.Count,
            ress.ToFrozenDictionary(static e => e.Id, static e => e.Value, StringComparer.Ordinal),
            msgs.Count,
            msgs.ToFrozenDictionary(static e => e.Id, static e => e.Value, StringComparer.Ordinal));
        CachedRegistryMaps.AddOrUpdate(reg, built);
        return built;
    }

    internal static FrozenDictionary<string, ComponentDefinition> ComponentMap(World world) =>
        GetRegistryMaps(world).Components;

    internal static FrozenDictionary<string, ResourceDefinition> ResourceMap(World world) =>
        GetRegistryMaps(world).Resources;

    private static MessageDefinition ResolveMessage(World world, string id, string path)
    {
        var map = GetRegistryMaps(world).Messages;
        if (map.TryGetValue(id, out var m)) return m;
        throw IcicleError.UnknownName("Message", id, map.Keys, path);
    }

    private static List<ComponentDefinition> ResolveComponents(FrozenDictionary<string, ComponentDefinition> byId, JsonArray? arr, string path)
    {
        var list = new List<ComponentDefinition>();
        if (arr is null) return list;
        for (var i = 0; i < arr.Count; i++)
        {
            var id = arr[i]!.GetValue<string>();
            if (!byId.TryGetValue(id, out var c))
                throw IcicleError.UnknownName("Component", id, byId.Keys, $"{path}[{i}]");
            list.Add(c);
        }
        return list;
    }

    private static ComponentDefinition GetWritableComponent(FrozenDictionary<string, ComponentDefinition> byId, string id, string path, bool restore)
    {
        if (!byId.TryGetValue(id, out var c))
            throw IcicleError.UnknownName("Component", id, byId.Keys, path);
        if (c.IsDerived && !restore)
            throw IcicleError.InvalidParams(path, $"Component \"{id}\" is derived and cannot be written directly");
        if (c.IsObject && c.Serializer is null)
            throw IcicleError.InvalidParams(path, $"Object Component \"{id}\" has no serializer");
        return c;
    }

    private static object? DecodeComponentForOp(
        World world,
        ComponentDefinition c,
        JsonNode? raw,
        string path,
        Func<JsonNode?, string, object> entityOf)
    {
        if (c.IsObject) return c.Serializer!.Load(raw);
        if (c.IsTag) return null;
        try
        {
            var lazyCanonical = AssetStore.Of(world) is { } lazyAssets ? (Func<string, string>)lazyAssets.CanonicalRef : null;
            return ValueCodec.DecodeFields(
                c.Schema,
                raw,
                path,
                entityOf,
                (aNode, at, kind) => ValueCodec.ResolveAssetLeaf(world, aNode, at, kind, allowInline: true),
                lazyCanonical);
        }
        catch (SceneError ex)
        {
            throw ex.ToInvalidParams();
        }
    }

    private static JsonNode FormatEntityRef(World world, Entity target, bool useNames)
    {
        if (useNames && world.Alive(target) && ValueCodec.SceneIdOf(world, target) is { } sid)
            return JsonValue.Create(sid);
        return ValueCodec.EncodeEntityId(target);
    }

    private static string[]? ReadStringList(JsonArray? arr)
    {
        if (arr is null) return null;
        var res = new string[arr.Count];
        for (var i = 0; i < arr.Count; i++) res[i] = arr[i]!.GetValue<string>();
        return res;
    }

    private static HostInputEvent ParseInputEvent(JsonObject o, string path)
    {
        var kind = JsonSchemaValidator.TryGetString(o["kind"], out var k)
            ? k
            : throw IcicleError.InvalidParams($"{path}.kind", "is required");
        var window = JsonSchemaValidator.TryGetString(o["window"], out var w) ? w : "main";
        var mods = JsonSchemaValidator.TryGetInt64(o["modifiers"], out var md) ? (InputModifier)(int)md : InputModifier.None;
        return kind switch
        {
            "key" => new KeyInputEvent(
                window,
                JsonSchemaValidator.TryGetString(o["phase"], out var kp) && kp == "up" ? KeyPhase.Up : KeyPhase.Down,
                o["code"]?.GetValue<string>() ?? throw IcicleError.InvalidParams($"{path}.code", "is required"),
                o["key"]?.GetValue<string>() ?? string.Empty,
                JsonSchemaValidator.TryGetBool(o["repeat"], out var rep) && rep,
                mods),
            "pointer" => new PointerInputEvent(
                window,
                (o["phase"]?.GetValue<string>()) switch
                {
                    "down" => PointerPhase.Down,
                    "up" => PointerPhase.Up,
                    "cancel" => PointerPhase.Cancel,
                    _ => PointerPhase.Move,
                },
                JsonSchemaValidator.TryGetInt64(o["pointerId"], out var pid) ? (int)pid : 0,
                JsonSchemaValidator.TryGetDouble(o["x"], out var px) ? px : 0,
                JsonSchemaValidator.TryGetDouble(o["y"], out var py) ? py : 0,
                JsonSchemaValidator.TryGetInt64(o["button"], out var btn) ? (int)btn : 0,
                JsonSchemaValidator.TryGetInt64(o["buttons"], out var btns) ? (int)btns : 0,
                mods,
                JsonSchemaValidator.TryGetDouble(o["dx"], out var pdx) ? pdx : null,
                JsonSchemaValidator.TryGetDouble(o["dy"], out var pdy) ? pdy : null),
            "wheel" => new WheelInputEvent(
                window,
                JsonSchemaValidator.TryGetDouble(o["x"], out var wx) ? wx : 0,
                JsonSchemaValidator.TryGetDouble(o["y"], out var wy) ? wy : 0,
                JsonSchemaValidator.TryGetDouble(o["dx"], out var wdx) ? wdx : 0,
                JsonSchemaValidator.TryGetDouble(o["dy"], out var wdy) ? wdy : 0,
                mods),
            "text" => new TextInputEvent(window, o["text"]?.GetValue<string>() ?? string.Empty),
            "focus" => new FocusInputEvent(window, !JsonSchemaValidator.TryGetBool(o["focused"], out var foc) || foc),
            "touch" => new TouchInputEvent(
                window,
                (o["phase"]?.GetValue<string>()) switch
                {
                    "start" => TouchPhase.Start,
                    "end" => TouchPhase.End,
                    "cancel" => TouchPhase.Cancel,
                    _ => TouchPhase.Move,
                },
                JsonSchemaValidator.TryGetInt64(o["touchId"], out var tid) ? (int)tid : 0,
                JsonSchemaValidator.TryGetDouble(o["x"], out var tx) ? tx : 0,
                JsonSchemaValidator.TryGetDouble(o["y"], out var ty) ? ty : 0),
            "drop" => new DropInputEvent(
                window,
                JsonSchemaValidator.TryGetDouble(o["x"], out var dx) ? dx : 0,
                JsonSchemaValidator.TryGetDouble(o["y"], out var dy) ? dy : 0,
                ReadStringList(o["paths"] as JsonArray) ?? []),
            "ime" => new ImeInputEvent(
                window,
                (o["phase"]?.GetValue<string>()) switch
                {
                    "start" => ImePhase.Start,
                    "commit" => ImePhase.Commit,
                    "cancel" => ImePhase.Cancel,
                    _ => ImePhase.Update,
                },
                o["text"]?.GetValue<string>() ?? string.Empty,
                JsonSchemaValidator.TryGetInt64(o["cursor"], out var cur) ? (int)cur : null),
            "gamepad" => new GamepadInputEvent(
                window,
                JsonSchemaValidator.TryGetInt64(o["gamepadId"], out var gid) ? (int)gid : 0,
                !JsonSchemaValidator.TryGetBool(o["connected"], out var conn) || conn,
                (GamepadButton)(JsonSchemaValidator.TryGetInt64(o["buttons"], out var gbtn) ? (int)gbtn : 0),
                o["axes"] is JsonArray ax ? ax.Select(static n => JsonSchemaValidator.TryGetDouble(n, out var v) ? (float)v : 0f).ToArray() : new float[6]),
            _ => throw IcicleError.InvalidParams($"{path}.kind", $"unknown input event kind \"{kind}\""),
        };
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
