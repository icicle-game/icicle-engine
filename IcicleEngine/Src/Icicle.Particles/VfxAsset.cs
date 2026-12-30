using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Particles;

/// <summary>One validation issue discovered when reading a <c>.vfx</c> asset document.</summary>
public readonly record struct VfxIssue(string Path, string Message);

/// <summary>Thrown when a <c>.vfx</c> document violates schema or sub-emitter DAG constraints.</summary>
public sealed class VfxException : Exception
{
    public IReadOnlyList<VfxIssue> Issues { get; }

    public VfxException(IReadOnlyList<VfxIssue> issues)
        : base(string.Join("\n", issues.Select(static i => string.IsNullOrEmpty(i.Path) ? i.Message : $"{i.Path}: {i.Message}")))
    {
        Issues = issues;
    }
}

public readonly record struct VfxBurst(double Time, int Count, int Cycles, double Interval);

public readonly record struct VfxSubEmitter(
    int Source,
    string Trigger,
    int Count,
    double InheritVelocity,
    bool InheritColor);

public sealed record VfxSpawnConfig(
    double Rate,
    IReadOnlyList<VfxBurst> Bursts,
    VfxSubEmitter? SubEmitter = null);

public sealed record VfxShapeConfig(
    string Kind,
    double Radius,
    double Angle,
    double Thickness,
    double[] HalfExtents,
    double[] Offset);

public sealed record VfxInitConfig(
    double[] Lifetime,
    double[] Speed,
    double[] VelocityBias,
    double[] Size,
    double[] Rotation,
    double[] AngularVelocity,
    double[] Color,
    double[]? ColorB,
    double[] FlipbookFrame);

public readonly record struct VfxTurbulenceConfig(double Strength, double Frequency, double ScrollSpeed);

public sealed record VfxLocalForceConfig(
    string Kind,
    double[] Center,
    double[] Axis,
    double Strength,
    double Falloff);

public sealed record VfxCollisionConfig(
    string Mode,
    double[] PlaneNormal,
    double PlaneDistance,
    double Bounce,
    double Friction,
    bool KillOnHit,
    double Thickness);

public readonly record struct VfxSizeKey(double Time, double Value);

public readonly record struct VfxColorKey(double Time, double R, double G, double B, double A);

public sealed record VfxUpdateConfig(
    double[] Gravity,
    double Drag,
    bool AlignToVelocity,
    IReadOnlyList<VfxSizeKey> SizeOverLife,
    IReadOnlyList<VfxColorKey> ColorOverLife,
    double FlipbookFps,
    double FlipbookCycles,
    VfxTurbulenceConfig Turbulence,
    VfxLocalForceConfig LocalForce,
    VfxCollisionConfig Collision);

public readonly record struct VfxRibbonConfig(
    double Width,
    string UvMode,
    double UvTileLength,
    double MinVertexDistance);

public sealed record VfxRenderConfig(
    string Mode,
    string Blend,
    string? Texture,
    int[] Flipbook,
    string? Mesh,
    double SoftParticleFade,
    bool Lit,
    string SortMode,
    double VelocityStretch,
    double MinStretchLength,
    VfxRibbonConfig? Ribbon,
    bool CastShadow,
    bool Volumetric = false,
    double Density = 1.0,
    double Anisotropy = 0.35,
    double SelfShadow = 0.5);

public sealed record VfxEmitter(
    string Name,
    int Capacity,
    string SimulationSpace,
    double Duration,
    bool Looping,
    double StartDelay,
    bool Prewarm,
    VfxSpawnConfig Spawn,
    VfxShapeConfig Shape,
    VfxInitConfig Init,
    VfxUpdateConfig Update,
    VfxRenderConfig Render,
    int TopoDepth);

public sealed record VfxEffect(
    string Format,
    double[] BoundsHalfExtent,
    IReadOnlyList<VfxEmitter> Emitters,
    IReadOnlyList<int> TopoOrder);

public readonly record struct BakedSizeCurve(int Count, VfxSizeKey[] Stops);

public readonly record struct BakedColorCurve(int Count, VfxColorKey[] Stops);

public readonly record struct IntervalSpawnResult(int Count, int SpawnSeqBase);

/// <summary>Schema, TOML/JSON codecs, curve packing, and closed-form deterministic spawn math for <c>icicle.vfx@1</c>.</summary>
public static class VfxAsset
{
    public static AssetKindDefinition Kind { get; } = AssetKindDefinition.DefineSync<VfxEffect>(
        "icicle.vfx",
        decode: static (bytes, ctx) =>
        {
            var effect = ParseToml(Encoding.UTF8.GetString(bytes));
            foreach (var em in effect.Emitters)
            {
                if (em.Render.Texture is { } t && t.StartsWith("icicle.texture:", StringComparison.Ordinal))
                    ctx.Load(t);
                if (em.Render.Mesh is { } m && m.StartsWith("icicle.mesh:", StringComparison.Ordinal))
                    ctx.Load(m);
            }
            return effect;
        },
        extensions: [Suffix],
        look: new AssetLook("VFX Effect", "vfx", "vfx"),
        inline: static (effect, _) => Write(effect),
        describe: static effect => Write(effect),
        author: static (json, _) => Encoding.UTF8.GetBytes(EmitToml(Read(json))));

    public const string FormatV1 = "icicle.vfx@1";
    public const string Suffix = ".vfx";
    public const int MaxEmitters = 16;
    public const int MaxCapacity = 262_144;
    public const int MaxCurveStops = 8;
    public const int MaxSubEmittersPerSource = 4;

    private const double TimeEps = 1e-9;

    public static readonly string[] SimulationSpaces = ["world", "local"];
    public static readonly string[] SubTriggers = ["onDeath", "onCollision"];
    public static readonly string[] ShapeKinds = ["point", "sphere", "hemisphere", "box", "cone", "circle", "ring"];
    public static readonly string[] LocalForceKinds = ["none", "attractor", "vortex"];
    public static readonly string[] CollisionModes = ["none", "plane", "depthBuffer", "globalSdf"];
    public static readonly string[] RenderModes = ["billboard", "stretchedBillboard", "horizontalBillboard", "ribbon", "mesh"];
    public static readonly string[] BlendModes = ["alpha", "additive", "premultiplied"];
    public static readonly string[] SortModes = ["none", "byDistance", "byAge"];
    public static readonly string[] RibbonUvModes = ["stretch", "tile"];

    /// <summary>Canonical JSON Schema for <c>.vfx</c> TOML emission and inspection.</summary>
    public static JsonObject JsonSchema { get; } = BuildSchema();

    /// <summary>Pads a 0..8 stop size curve into a fixed 8-stop array for GPU upload.</summary>
    public static BakedSizeCurve BakeSizeCurve(IReadOnlyList<VfxSizeKey> keys)
    {
        var stops = new VfxSizeKey[MaxCurveStops];
        if (keys.Count == 0)
        {
            Array.Fill(stops, new VfxSizeKey(0.0, 1.0));
            return new BakedSizeCurve(1, stops);
        }
        var count = Math.Min(keys.Count, MaxCurveStops);
        var last = keys[count - 1];
        for (var i = 0; i < MaxCurveStops; i++)
            stops[i] = i < count ? keys[i] : last;
        return new BakedSizeCurve(count, stops);
    }

    /// <summary>Pads a 0..8 stop color curve into a fixed 8-stop array for GPU upload.</summary>
    public static BakedColorCurve BakeColorCurve(IReadOnlyList<VfxColorKey> keys)
    {
        var stops = new VfxColorKey[MaxCurveStops];
        if (keys.Count == 0)
        {
            Array.Fill(stops, new VfxColorKey(0.0, 1.0, 1.0, 1.0, 1.0));
            return new BakedColorCurve(1, stops);
        }
        var count = Math.Min(keys.Count, MaxCurveStops);
        var last = keys[count - 1];
        for (var i = 0; i < MaxCurveStops; i++)
            stops[i] = i < count ? keys[i] : last;
        return new BakedColorCurve(count, stops);
    }

    /// <summary>Parses a <c>.vfx</c> TOML (or JSON) document string, stripping any leading asset id header.</summary>
    public static VfxEffect ParseToml(string text)
    {
        var stripped = AssetId.WithoutAssetId(text);
        JsonNode? parsed = stripped.TrimStart().StartsWith('{')
            ? JsonNode.Parse(stripped)
            : TomlParser.Parse(stripped);
        return Read(parsed);
    }

    /// <summary>Emits a normalized <see cref="VfxEffect"/> as canonical TOML text.</summary>
    public static string EmitToml(VfxEffect effect) =>
        TomlCodec.Emit(Write(effect), JsonSchema);

    /// <summary>Validates and normalizes a raw JSON/TOML node tree into a <see cref="VfxEffect"/>.</summary>
    public static VfxEffect Read(JsonNode? raw)
    {
        var issues = new List<VfxIssue>();
        if (raw is not JsonObject doc)
            throw new VfxException([new VfxIssue("", "VFX document must be a table or object")]);

        if (!TryGetString(doc, "format", out var fmt) || !string.Equals(fmt, FormatV1, StringComparison.Ordinal))
        {
            var got = doc["format"]?.ToJsonString() ?? "undefined";
            issues.Add(new VfxIssue("format", $"must be \"{FormatV1}\", got {got}"));
        }

        var bounds = ReadVecN(issues, doc["boundsHalfExtent"], "boundsHalfExtent", 3, [2.0, 2.0, 2.0], 0.0);

        if (doc["emitters"] is not JsonArray rawEmitters || rawEmitters.Count == 0)
        {
            issues.Add(new VfxIssue("emitters", "must be a non-empty array of emitters"));
            throw new VfxException(issues);
        }
        if (rawEmitters.Count > MaxEmitters)
            issues.Add(new VfxIssue("emitters", $"at most {MaxEmitters} emitters allowed, got {rawEmitters.Count}"));

        var parsed = new List<VfxEmitter>(rawEmitters.Count);
        for (var i = 0; i < rawEmitters.Count; i++)
        {
            var p = $"emitters[{i}]";
            if (rawEmitters[i] is not JsonObject e)
            {
                issues.Add(new VfxIssue(p, "emitter must be an object"));
                continue;
            }

            var name = TryGetString(e, "name", out var rawName) && rawName.Length > 0 ? rawName : $"emitter_{i}";
            var capacity = ReadInt(issues, e["capacity"], $"{p}.capacity", 256, 1, MaxCapacity);
            var simulationSpace = ReadOneOf(issues, e["simulationSpace"], $"{p}.simulationSpace", SimulationSpaces, "world");
            var duration = ReadNum(issues, e["duration"], $"{p}.duration", 2.0, 1e-4);
            var looping = ReadBool(issues, e["looping"], $"{p}.looping", true);
            var startDelay = ReadNum(issues, e["startDelay"], $"{p}.startDelay", 0.0, 0.0);
            var prewarm = ReadBool(issues, e["prewarm"], $"{p}.prewarm", false);

            // spawn
            var sp = AsObject(issues, e["spawn"], $"{p}.spawn");
            var rate = ReadNum(issues, sp?["rate"], $"{p}.spawn.rate", 10.0, 0.0);
            var bursts = new List<VfxBurst>();
            if (sp is not null && sp.ContainsKey("bursts") && sp["bursts"] is not null)
            {
                if (sp["bursts"] is not JsonArray rawBursts)
                {
                    issues.Add(new VfxIssue($"{p}.spawn.bursts", "must be an array"));
                }
                else
                {
                    for (var b = 0; b < rawBursts.Count; b++)
                    {
                        var bp = $"{p}.spawn.bursts[{b}]";
                        if (rawBursts[b] is not JsonObject br)
                        {
                            issues.Add(new VfxIssue(bp, "must be an object"));
                            continue;
                        }
                        bursts.Add(new VfxBurst(
                            ReadNum(issues, br["time"], $"{bp}.time", 0.0, 0.0),
                            ReadInt(issues, br["count"], $"{bp}.count", 1, 0, MaxCapacity),
                            ReadInt(issues, br["cycles"], $"{bp}.cycles", 1, 0),
                            ReadNum(issues, br["interval"], $"{bp}.interval", 0.0, 0.0)));
                    }
                }
            }

            VfxSubEmitter? subEmitter = null;
            if (sp is not null && sp.ContainsKey("subEmitter") && sp["subEmitter"] is not null)
            {
                var subPath = $"{p}.spawn.subEmitter";
                if (sp["subEmitter"] is not JsonObject sub)
                {
                    issues.Add(new VfxIssue(subPath, "must be an object"));
                }
                else
                {
                    var source = ReadInt(issues, sub["source"], $"{subPath}.source", -1, 0, rawEmitters.Count - 1);
                    if (source == i)
                        issues.Add(new VfxIssue($"{subPath}.source", "sub-emitter cannot reference itself (cycle)"));
                    subEmitter = new VfxSubEmitter(
                        source,
                        ReadOneOf(issues, sub["trigger"], $"{subPath}.trigger", SubTriggers, "onDeath"),
                        ReadInt(issues, sub["count"], $"{subPath}.count", 1, 1, 1024),
                        ReadNum(issues, sub["inheritVelocity"], $"{subPath}.inheritVelocity", 0.0, 0.0, 10.0),
                        ReadBool(issues, sub["inheritColor"], $"{subPath}.inheritColor", false));
                }
            }

            // shape
            var sh = AsObject(issues, e["shape"], $"{p}.shape");
            var shape = new VfxShapeConfig(
                ReadOneOf(issues, sh?["kind"], $"{p}.shape.kind", ShapeKinds, "point"),
                ReadNum(issues, sh?["radius"], $"{p}.shape.radius", 0.5, 0.0),
                ReadNum(issues, sh?["angle"], $"{p}.shape.angle", 0.5, 0.0, Math.PI),
                ReadNum(issues, sh?["thickness"], $"{p}.shape.thickness", 1.0, 0.0, 1.0),
                ReadVecN(issues, sh?["halfExtents"], $"{p}.shape.halfExtents", 3, [0.5, 0.5, 0.5], 0.0),
                ReadVecN(issues, sh?["offset"], $"{p}.shape.offset", 3, [0.0, 0.0, 0.0]));

            // init
            var ini = AsObject(issues, e["init"], $"{p}.init");
            var color = ReadVecN(issues, ini?["color"], $"{p}.init.color", 4, [1.0, 1.0, 1.0, 1.0]);
            double[]? colorB = ini is not null && ini.ContainsKey("colorB") && ini["colorB"] is not null
                ? ReadVecN(issues, ini["colorB"], $"{p}.init.colorB", 4, color)
                : null;
            var init = new VfxInitConfig(
                ReadRange2(issues, ini?["lifetime"], $"{p}.init.lifetime", [0.5, 1.0], 1e-4),
                ReadRange2(issues, ini?["speed"], $"{p}.init.speed", [1.0, 2.0]),
                ReadVecN(issues, ini?["velocityBias"], $"{p}.init.velocityBias", 3, [0.0, 0.0, 0.0]),
                ReadRange2(issues, ini?["size"], $"{p}.init.size", [0.1, 0.2], 0.0),
                ReadRange2(issues, ini?["rotation"], $"{p}.init.rotation", [0.0, 0.0]),
                ReadRange2(issues, ini?["angularVelocity"], $"{p}.init.angularVelocity", [0.0, 0.0]),
                color,
                colorB,
                ReadRange2(issues, ini?["flipbookFrame"], $"{p}.init.flipbookFrame", [0.0, 0.0], 0.0));

            // update
            var up = AsObject(issues, e["update"], $"{p}.update");
            var turb = up?["turbulence"] as JsonObject;
            var lf = up?["localForce"] as JsonObject;
            var col = up?["collision"] as JsonObject;
            var update = new VfxUpdateConfig(
                ReadVecN(issues, up?["gravity"], $"{p}.update.gravity", 3, [0.0, 0.0, 0.0]),
                ReadNum(issues, up?["drag"], $"{p}.update.drag", 0.0, 0.0),
                ReadBool(issues, up?["alignToVelocity"], $"{p}.update.alignToVelocity", false),
                ReadSizeCurve(issues, up?["sizeOverLife"], $"{p}.update.sizeOverLife"),
                ReadColorCurve(issues, up?["colorOverLife"], $"{p}.update.colorOverLife"),
                ReadNum(issues, up?["flipbookFps"], $"{p}.update.flipbookFps", 0.0, 0.0),
                ReadNum(issues, up?["flipbookCycles"], $"{p}.update.flipbookCycles", 0.0, 0.0),
                new VfxTurbulenceConfig(
                    ReadNum(issues, turb?["strength"], $"{p}.update.turbulence.strength", 0.0, 0.0),
                    ReadNum(issues, turb?["frequency"], $"{p}.update.turbulence.frequency", 1.0, 1e-4),
                    ReadNum(issues, turb?["scrollSpeed"], $"{p}.update.turbulence.scrollSpeed", 0.5)),
                new VfxLocalForceConfig(
                    ReadOneOf(issues, lf?["kind"], $"{p}.update.localForce.kind", LocalForceKinds, "none"),
                    ReadVecN(issues, lf?["center"], $"{p}.update.localForce.center", 3, [0.0, 0.0, 0.0]),
                    ReadVecN(issues, lf?["axis"], $"{p}.update.localForce.axis", 3, [0.0, 1.0, 0.0]),
                    ReadNum(issues, lf?["strength"], $"{p}.update.localForce.strength", 0.0),
                    ReadNum(issues, lf?["falloff"], $"{p}.update.localForce.falloff", 1.0, 0.0, 4.0)),
                new VfxCollisionConfig(
                    ReadOneOf(issues, col?["mode"], $"{p}.update.collision.mode", CollisionModes, "none"),
                    ReadVecN(issues, col?["planeNormal"], $"{p}.update.collision.planeNormal", 3, [0.0, 1.0, 0.0]),
                    ReadNum(issues, col?["planeDistance"], $"{p}.update.collision.planeDistance", 0.0),
                    ReadNum(issues, col?["bounce"], $"{p}.update.collision.bounce", 0.5, 0.0, 1.0),
                    ReadNum(issues, col?["friction"], $"{p}.update.collision.friction", 0.2, 0.0, 1.0),
                    ReadBool(issues, col?["killOnHit"], $"{p}.update.collision.killOnHit", false),
                    ReadNum(issues, col?["thickness"], $"{p}.update.collision.thickness", 0.05, 0.0)));

            // render
            var rn = AsObject(issues, e["render"], $"{p}.render");
            var mode = ReadOneOf(issues, rn?["mode"], $"{p}.render.mode", RenderModes, "billboard");
            var blend = ReadOneOf(issues, rn?["blend"], $"{p}.render.blend", BlendModes, "premultiplied");
            string? texture = null;
            if (rn is not null && rn.ContainsKey("texture") && rn["texture"] is not null)
            {
                if (rn["texture"] is JsonValue tv && tv.TryGetValue<string>(out var ts))
                {
                    if (ts.Length > 0) texture = ts;
                }
                else
                {
                    issues.Add(new VfxIssue($"{p}.render.texture", "must be a texture Asset reference string"));
                }
            }
            var fbRaw = ReadVecN(issues, rn?["flipbook"], $"{p}.render.flipbook", 2, [1.0, 1.0], 1.0);
            string? mesh = null;
            if (rn is not null && rn.ContainsKey("mesh") && rn["mesh"] is not null)
            {
                if (rn["mesh"] is JsonValue mv && mv.TryGetValue<string>(out var ms))
                {
                    if (ms.Length > 0) mesh = ms;
                }
                else
                {
                    issues.Add(new VfxIssue($"{p}.render.mesh", "must be a mesh Asset reference string"));
                }
            }
            if (mode == "mesh" && string.IsNullOrEmpty(mesh))
                issues.Add(new VfxIssue($"{p}.render.mesh", "mesh reference is required when mode is \"mesh\""));

            VfxRibbonConfig? ribbon = null;
            if (rn is not null && rn.ContainsKey("ribbon") && rn["ribbon"] is not null)
            {
                if (rn["ribbon"] is not JsonObject rb)
                {
                    issues.Add(new VfxIssue($"{p}.render.ribbon", "must be an object"));
                }
                else
                {
                    ribbon = new VfxRibbonConfig(
                        ReadNum(issues, rb["width"], $"{p}.render.ribbon.width", 0.15, 1e-4),
                        ReadOneOf(issues, rb["uvMode"], $"{p}.render.ribbon.uvMode", RibbonUvModes, "stretch"),
                        ReadNum(issues, rb["uvTileLength"], $"{p}.render.ribbon.uvTileLength", 1.0, 1e-4),
                        ReadNum(issues, rb["minVertexDistance"], $"{p}.render.ribbon.minVertexDistance", 0.05, 0.0));
                }
            }

            var render = new VfxRenderConfig(
                mode,
                blend,
                texture,
                [(int)Math.Round(fbRaw[0], MidpointRounding.AwayFromZero), (int)Math.Round(fbRaw[1], MidpointRounding.AwayFromZero)],
                mesh,
                ReadNum(issues, rn?["softParticleFade"], $"{p}.render.softParticleFade", 0.0, 0.0),
                ReadLit(issues, rn?["lit"], $"{p}.render.lit"),
                ReadOneOf(issues, rn?["sortMode"], $"{p}.render.sortMode", SortModes, "none"),
                ReadNum(issues, rn?["velocityStretch"], $"{p}.render.velocityStretch", 0.1, 0.0),
                ReadNum(issues, rn?["minStretchLength"], $"{p}.render.minStretchLength", 0.02, 0.0),
                ribbon,
                ReadBool(issues, rn?["castShadow"], $"{p}.render.castShadow", false),
                ReadBool(issues, rn?["volumetric"], $"{p}.render.volumetric", false),
                ReadNum(issues, rn?["density"], $"{p}.render.density", 1.0, 0.0, 100.0),
                ReadNum(issues, rn?["anisotropy"], $"{p}.render.anisotropy", 0.35, -0.9, 0.9),
                ReadNum(issues, rn?["selfShadow"], $"{p}.render.selfShadow", 0.5, 0.0, 4.0));

            parsed.Add(new VfxEmitter(
                name,
                capacity,
                simulationSpace,
                duration,
                looping,
                startDelay,
                prewarm,
                new VfxSpawnConfig(rate, bursts, subEmitter),
                shape,
                init,
                update,
                render,
                TopoDepth: 0));
        }

        // Validate sub-emitter DAG acyclicity and compute topological order & depth.
        var n = parsed.Count;
        var inDegree = new int[n];
        var children = new List<int>[n];
        for (var i = 0; i < n; i++) children[i] = [];
        for (var i = 0; i < n; i++)
        {
            if (parsed[i].Spawn.SubEmitter is not { } sub) continue;
            if (sub.Source >= 0 && sub.Source < n && sub.Source != i)
            {
                inDegree[i]++;
                children[sub.Source].Add(i);
            }
        }
        for (var i = 0; i < n; i++)
        {
            if (children[i].Count > MaxSubEmittersPerSource)
                issues.Add(new VfxIssue($"emitters[{i}]", $"at most {MaxSubEmittersPerSource} sub-emitters may use one source emitter, got {children[i].Count}"));
        }
        var queue = new List<int>(n);
        var depth = new int[n];
        for (var i = 0; i < n; i++)
        {
            if (inDegree[i] == 0) queue.Add(i);
        }
        var topoOrder = new List<int>(n);
        for (var head = 0; head < queue.Count; head++)
        {
            var u = queue[head];
            topoOrder.Add(u);
            foreach (var v in children[u])
            {
                depth[v] = Math.Max(depth[v], depth[u] + 1);
                inDegree[v]--;
                if (inDegree[v] == 0) queue.Add(v);
            }
        }
        if (topoOrder.Count < n)
            issues.Add(new VfxIssue("emitters", "sub-emitter graph contains a cycle; sub-emitters must form a DAG"));

        if (issues.Count > 0)
            throw new VfxException(issues);

        var emitters = new VfxEmitter[n];
        for (var i = 0; i < n; i++)
            emitters[i] = parsed[i] with { TopoDepth = depth[i] };

        return new VfxEffect(FormatV1, bounds, emitters, topoOrder.ToArray());
    }

    /// <summary>Converts a normalized <see cref="VfxEffect"/> into its canonical JSON object for TOML/inline output.</summary>
    public static JsonObject Write(VfxEffect effect)
    {
        var emittersArr = new JsonArray();
        foreach (var e in effect.Emitters)
        {
            var spawnObj = new JsonObject { ["rate"] = e.Spawn.Rate };
            if (e.Spawn.SubEmitter is { } sub)
            {
                spawnObj["subEmitter"] = new JsonObject
                {
                    ["source"] = sub.Source,
                    ["trigger"] = sub.Trigger,
                    ["count"] = sub.Count,
                    ["inheritVelocity"] = sub.InheritVelocity,
                    ["inheritColor"] = sub.InheritColor,
                };
            }
            if (e.Spawn.Bursts.Count > 0)
            {
                var bArr = new JsonArray();
                foreach (var b in e.Spawn.Bursts)
                {
                    bArr.Add((JsonNode?)new JsonObject
                    {
                        ["time"] = b.Time,
                        ["count"] = b.Count,
                        ["cycles"] = b.Cycles,
                        ["interval"] = b.Interval,
                    });
                }
                spawnObj["bursts"] = bArr;
            }

            var initObj = new JsonObject
            {
                ["lifetime"] = DoubleArray(e.Init.Lifetime),
                ["speed"] = DoubleArray(e.Init.Speed),
                ["velocityBias"] = DoubleArray(e.Init.VelocityBias),
                ["size"] = DoubleArray(e.Init.Size),
                ["rotation"] = DoubleArray(e.Init.Rotation),
                ["angularVelocity"] = DoubleArray(e.Init.AngularVelocity),
                ["color"] = DoubleArray(e.Init.Color),
            };
            if (e.Init.ColorB is { } cb) initObj["colorB"] = DoubleArray(cb);
            initObj["flipbookFrame"] = DoubleArray(e.Init.FlipbookFrame);

            var sizeKeys = new JsonArray();
            foreach (var k in e.Update.SizeOverLife) sizeKeys.Add((JsonNode?)DoubleArray([k.Time, k.Value]));
            var colorKeys = new JsonArray();
            foreach (var k in e.Update.ColorOverLife) colorKeys.Add((JsonNode?)DoubleArray([k.Time, k.R, k.G, k.B, k.A]));

            var renderObj = new JsonObject
            {
                ["mode"] = e.Render.Mode,
                ["blend"] = e.Render.Blend,
            };
            if (e.Render.Texture is not null) renderObj["texture"] = e.Render.Texture;
            renderObj["flipbook"] = new JsonArray
            {
                (JsonNode?)JsonValue.Create(e.Render.Flipbook[0]),
                (JsonNode?)JsonValue.Create(e.Render.Flipbook[1]),
            };
            if (e.Render.Mesh is not null) renderObj["mesh"] = e.Render.Mesh;
            renderObj["softParticleFade"] = e.Render.SoftParticleFade;
            renderObj["lit"] = e.Render.Lit;
            renderObj["sortMode"] = e.Render.SortMode;
            renderObj["velocityStretch"] = e.Render.VelocityStretch;
            renderObj["minStretchLength"] = e.Render.MinStretchLength;
            if (e.Render.Ribbon is { } rb)
            {
                renderObj["ribbon"] = new JsonObject
                {
                    ["width"] = rb.Width,
                    ["uvMode"] = rb.UvMode,
                    ["uvTileLength"] = rb.UvTileLength,
                    ["minVertexDistance"] = rb.MinVertexDistance,
                };
            }
            renderObj["castShadow"] = e.Render.CastShadow;
            renderObj["volumetric"] = e.Render.Volumetric;
            renderObj["density"] = e.Render.Density;
            renderObj["anisotropy"] = e.Render.Anisotropy;
            renderObj["selfShadow"] = e.Render.SelfShadow;

            emittersArr.Add((JsonNode?)new JsonObject
            {
                ["name"] = e.Name,
                ["capacity"] = e.Capacity,
                ["simulationSpace"] = e.SimulationSpace,
                ["duration"] = e.Duration,
                ["looping"] = e.Looping,
                ["startDelay"] = e.StartDelay,
                ["prewarm"] = e.Prewarm,
                ["spawn"] = spawnObj,
                ["shape"] = new JsonObject
                {
                    ["kind"] = e.Shape.Kind,
                    ["radius"] = e.Shape.Radius,
                    ["angle"] = e.Shape.Angle,
                    ["thickness"] = e.Shape.Thickness,
                    ["halfExtents"] = DoubleArray(e.Shape.HalfExtents),
                    ["offset"] = DoubleArray(e.Shape.Offset),
                },
                ["init"] = initObj,
                ["update"] = new JsonObject
                {
                    ["gravity"] = DoubleArray(e.Update.Gravity),
                    ["drag"] = e.Update.Drag,
                    ["alignToVelocity"] = e.Update.AlignToVelocity,
                    ["sizeOverLife"] = sizeKeys,
                    ["colorOverLife"] = colorKeys,
                    ["flipbookFps"] = e.Update.FlipbookFps,
                    ["flipbookCycles"] = e.Update.FlipbookCycles,
                    ["turbulence"] = new JsonObject
                    {
                        ["strength"] = e.Update.Turbulence.Strength,
                        ["frequency"] = e.Update.Turbulence.Frequency,
                        ["scrollSpeed"] = e.Update.Turbulence.ScrollSpeed,
                    },
                    ["localForce"] = new JsonObject
                    {
                        ["kind"] = e.Update.LocalForce.Kind,
                        ["center"] = DoubleArray(e.Update.LocalForce.Center),
                        ["axis"] = DoubleArray(e.Update.LocalForce.Axis),
                        ["strength"] = e.Update.LocalForce.Strength,
                        ["falloff"] = e.Update.LocalForce.Falloff,
                    },
                    ["collision"] = new JsonObject
                    {
                        ["mode"] = e.Update.Collision.Mode,
                        ["planeNormal"] = DoubleArray(e.Update.Collision.PlaneNormal),
                        ["planeDistance"] = e.Update.Collision.PlaneDistance,
                        ["bounce"] = e.Update.Collision.Bounce,
                        ["friction"] = e.Update.Collision.Friction,
                        ["killOnHit"] = e.Update.Collision.KillOnHit,
                        ["thickness"] = e.Update.Collision.Thickness,
                    },
                },
                ["render"] = renderObj,
            });
        }

        return new JsonObject
        {
            ["format"] = effect.Format,
            ["boundsHalfExtent"] = DoubleArray(effect.BoundsHalfExtent),
            ["emitters"] = emittersArr,
        };
    }

    private static int BurstCountInCycle(VfxBurst burst, double limit, bool inclusiveEnd)
    {
        if (burst.Count <= 0) return 0;
        if (inclusiveEnd ? limit + TimeEps < burst.Time : limit - TimeEps <= burst.Time) return 0;
        if (burst.Interval <= 0.0) return burst.Count;
        var span = limit - burst.Time;
        var triggers = inclusiveEnd
            ? (int)Math.Floor((span + TimeEps) / burst.Interval) + 1
            : (int)Math.Floor((span - TimeEps) / burst.Interval) + 1;
        var capped = burst.Cycles > 0 ? Math.Min(burst.Cycles, triggers) : triggers;
        return Math.Max(0, capped) * burst.Count;
    }

    /// <summary>
    /// Closed-form cumulative deterministic spawn count in <c>[0, t]</c> (0 at <c>t &lt;= 0</c>).
    /// Evaluating any interval as <c>F(t1) - F(t0)</c> prevents accumulated drift across step sizes.
    /// </summary>
    public static int CumulativeEmitterSpawns(
        VfxEmitter emitter,
        double time,
        string loopOverride,
        double emissionScale)
    {
        if (time <= 0.0) return 0;
        var rawU = time - emitter.StartDelay;
        if (rawU + TimeEps < 0.0) return 0;
        var u = Math.Max(0.0, rawU);
        var looping = loopOverride == "asset" ? emitter.Looping : loopOverride == "on";
        var duration = emitter.Duration;
        var activeTime = looping ? u : Math.Min(u, duration);

        var effectiveRate = Math.Max(0.0, emitter.Spawn.Rate * Math.Max(0.0, emissionScale));
        var total = effectiveRate > 0.0 ? (int)Math.Floor(activeTime * effectiveRate + TimeEps) : 0;

        foreach (var burst in emitter.Spawn.Bursts)
        {
            if (burst.Count <= 0) continue;
            if (!looping)
            {
                total += BurstCountInCycle(burst, activeTime, true);
            }
            else
            {
                var perFullCycle = BurstCountInCycle(burst, duration, false);
                var completedCycles = (int)Math.Floor((u + TimeEps) / duration);
                var rem = Math.Max(0.0, u - completedCycles * duration);
                total += completedCycles * perFullCycle + BurstCountInCycle(burst, rem, true);
            }
        }
        return total;
    }

    /// <summary>Exact closed-form spawn count and starting sequence id for <c>(prevTime, nextTime]</c>.</summary>
    public static IntervalSpawnResult CountIntervalSpawns(
        VfxEmitter emitter,
        double prevTime,
        double nextTime,
        string loopOverride,
        double emissionScale)
    {
        var baseSeq = CumulativeEmitterSpawns(emitter, prevTime, loopOverride, emissionScale);
        if (nextTime <= prevTime) return new IntervalSpawnResult(0, baseSeq);
        var endSeq = CumulativeEmitterSpawns(emitter, nextTime, loopOverride, emissionScale);
        return new IntervalSpawnResult(Math.Max(0, endSeq - baseSeq), baseSeq);
    }

    private static JsonArray DoubleArray(ReadOnlySpan<double> values)
    {
        var arr = new JsonArray();
        for (var i = 0; i < values.Length; i++) arr.Add((JsonNode?)JsonValue.Create(values[i]));
        return arr;
    }

    private static bool TryGetString(JsonObject obj, string key, out string value)
    {
        if (obj[key] is JsonValue v && v.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool TryReadNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<bool>(out _) || jv.TryGetValue<string>(out _)) return false;
        if (jv.TryGetValue<double>(out var d)) { value = d; return double.IsFinite(d); }
        if (jv.TryGetValue<long>(out var l)) { value = l; return true; }
        if (jv.TryGetValue<int>(out var i)) { value = i; return true; }
        if (jv.TryGetValue<decimal>(out var m)) { value = (double)m; return double.IsFinite(value); }
        return false;
    }

    private static JsonObject? AsObject(List<VfxIssue> issues, JsonNode? node, string path)
    {
        if (node is null) return null;
        if (node is JsonObject o) return o;
        issues.Add(new VfxIssue(path, "must be an object"));
        return null;
    }

    private static double ReadNum(List<VfxIssue> issues, JsonNode? node, string path, double fallback, double? min = null, double? max = null)
    {
        if (node is null) return fallback;
        if (!TryReadNumber(node, out var v))
        {
            issues.Add(new VfxIssue(path, "must be a finite number"));
            return fallback;
        }
        if (min is { } lo && v < lo)
            issues.Add(new VfxIssue(path, string.Create(CultureInfo.InvariantCulture, $"must be at least {lo}, got {v}")));
        if (max is { } hi && v > hi)
            issues.Add(new VfxIssue(path, string.Create(CultureInfo.InvariantCulture, $"must be at most {hi}, got {v}")));
        return v;
    }

    private static int ReadInt(List<VfxIssue> issues, JsonNode? node, string path, int fallback, int? min = null, int? max = null)
    {
        if (node is null) return fallback;
        if (!TryReadNumber(node, out var d) || Math.Floor(d) != d || d < int.MinValue || d > int.MaxValue)
        {
            issues.Add(new VfxIssue(path, "must be an integer"));
            return fallback;
        }
        var v = (int)d;
        if (min is { } lo && v < lo)
            issues.Add(new VfxIssue(path, $"must be at least {lo}, got {v}"));
        if (max is { } hi && v > hi)
            issues.Add(new VfxIssue(path, $"must be at most {hi}, got {v}"));
        return v;
    }

    private static bool ReadBool(List<VfxIssue> issues, JsonNode? node, string path, bool fallback)
    {
        if (node is null) return fallback;
        if (node is JsonValue jv && jv.TryGetValue<bool>(out var b)) return b;
        issues.Add(new VfxIssue(path, "must be a boolean"));
        return fallback;
    }

    private static bool ReadLit(List<VfxIssue> issues, JsonNode? node, string path)
    {
        if (node is null) return false;
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out var b)) return b;
            if (jv.TryGetValue<string>(out var s))
            {
                if (s == "lit") return true;
                if (s == "unlit") return false;
            }
        }
        issues.Add(new VfxIssue(path, "must be a boolean or \"lit\" | \"unlit\""));
        return false;
    }

    private static string ReadOneOf(List<VfxIssue> issues, JsonNode? node, string path, string[] allowed, string fallback)
    {
        if (node is null) return fallback;
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s) && allowed.Contains(s, StringComparer.Ordinal))
            return s;
        issues.Add(new VfxIssue(path, $"must be one of {string.Join(", ", allowed)}"));
        return fallback;
    }

    private static double[] ReadVecN(List<VfxIssue> issues, JsonNode? node, string path, int len, double[] fallback, double? min = null)
    {
        if (node is null) return (double[])fallback.Clone();
        if (node is not JsonArray arr || arr.Count != len)
        {
            issues.Add(new VfxIssue(path, $"must be an array of {len} numbers"));
            return (double[])fallback.Clone();
        }
        var outArr = new double[len];
        for (var i = 0; i < len; i++)
            outArr[i] = ReadNum(issues, arr[i], $"{path}[{i}]", fallback[i], min);
        return outArr;
    }

    private static double[] ReadRange2(List<VfxIssue> issues, JsonNode? node, string path, double[] fallback, double? min = null)
    {
        var arr = ReadVecN(issues, node, path, 2, fallback, min);
        if (arr[0] > arr[1])
            issues.Add(new VfxIssue(path, string.Create(CultureInfo.InvariantCulture, $"min ({arr[0]}) must be <= max ({arr[1]})")));
        return arr;
    }

    private static List<double[]> ReadCurveRaw(List<VfxIssue> issues, JsonNode? node, string path, int tupleLen)
    {
        var res = new List<double[]>();
        if (node is null) return res;
        if (node is not JsonArray arr)
        {
            issues.Add(new VfxIssue(path, "must be an array of keyframe tuples"));
            return res;
        }
        if (arr.Count > MaxCurveStops)
        {
            issues.Add(new VfxIssue(path, $"at most {MaxCurveStops} stops allowed, got {arr.Count}"));
            return res;
        }
        var prevT = -1.0;
        for (var i = 0; i < arr.Count; i++)
        {
            var p = $"{path}[{i}]";
            if (arr[i] is not JsonArray tuple || tuple.Count != tupleLen)
            {
                issues.Add(new VfxIssue(p, $"must be a tuple of {tupleLen} numbers"));
                continue;
            }
            var vals = new double[tupleLen];
            for (var j = 0; j < tupleLen; j++)
                vals[j] = ReadNum(issues, tuple[j], $"{p}[{j}]", 0.0);
            var t = vals[0];
            if (t < 0.0 || t > 1.0)
                issues.Add(new VfxIssue($"{p}[0]", string.Create(CultureInfo.InvariantCulture, $"time must be in [0, 1], got {t}")));
            if (t < prevT)
                issues.Add(new VfxIssue($"{p}[0]", string.Create(CultureInfo.InvariantCulture, $"stops must be sorted by ascending time ({t} < {prevT})")));
            prevT = t;
            res.Add(vals);
        }
        return res;
    }

    private static VfxSizeKey[] ReadSizeCurve(List<VfxIssue> issues, JsonNode? node, string path)
    {
        var raw = ReadCurveRaw(issues, node, path, 2);
        var outArr = new VfxSizeKey[raw.Count];
        for (var i = 0; i < raw.Count; i++) outArr[i] = new VfxSizeKey(raw[i][0], raw[i][1]);
        return outArr;
    }

    private static VfxColorKey[] ReadColorCurve(List<VfxIssue> issues, JsonNode? node, string path)
    {
        var raw = ReadCurveRaw(issues, node, path, 5);
        var outArr = new VfxColorKey[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            var v = raw[i];
            outArr[i] = new VfxColorKey(v[0], v[1], v[2], v[3], v[4]);
        }
        return outArr;
    }

    private static JsonObject NumArraySchema(int len) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "number" },
        ["minItems"] = len,
        ["maxItems"] = len,
    };

    private static JsonObject IntArraySchema(int len) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "integer" },
        ["minItems"] = len,
        ["maxItems"] = len,
    };

    private static JsonObject EnumSchema(string[] values) => new()
    {
        ["type"] = "string",
        ["enum"] = JsonUtil.StringArray(values),
    };

    private static JsonObject BuildSchema() => new()
    {
        ["type"] = "object",
        ["required"] = JsonUtil.StringArray(["format", "emitters"]),
        ["properties"] = new JsonObject
        {
            ["format"] = new JsonObject { ["type"] = "string", ["const"] = FormatV1 },
            ["boundsHalfExtent"] = NumArraySchema(3),
            ["emitters"] = new JsonObject
            {
                ["type"] = "array",
                ["minItems"] = 1,
                ["maxItems"] = MaxEmitters,
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string" },
                        ["capacity"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxCapacity },
                        ["simulationSpace"] = EnumSchema(SimulationSpaces),
                        ["duration"] = new JsonObject { ["type"] = "number", ["exclusiveMinimum"] = 0 },
                        ["looping"] = new JsonObject { ["type"] = "boolean" },
                        ["startDelay"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                        ["prewarm"] = new JsonObject { ["type"] = "boolean" },
                        ["spawn"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["rate"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["subEmitter"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject
                                    {
                                        ["source"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                                        ["trigger"] = EnumSchema(SubTriggers),
                                        ["count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                                        ["inheritVelocity"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                        ["inheritColor"] = new JsonObject { ["type"] = "boolean" },
                                    },
                                },
                                ["bursts"] = new JsonObject
                                {
                                    ["type"] = "array",
                                    ["items"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["time"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                            ["count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                                            ["cycles"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                                            ["interval"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                        },
                                    },
                                },
                            },
                        },
                        ["shape"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["kind"] = EnumSchema(ShapeKinds),
                                ["radius"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["angle"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["thickness"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                                ["halfExtents"] = NumArraySchema(3),
                                ["offset"] = NumArraySchema(3),
                            },
                        },
                        ["init"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["lifetime"] = NumArraySchema(2),
                                ["speed"] = NumArraySchema(2),
                                ["velocityBias"] = NumArraySchema(3),
                                ["size"] = NumArraySchema(2),
                                ["rotation"] = NumArraySchema(2),
                                ["angularVelocity"] = NumArraySchema(2),
                                ["color"] = NumArraySchema(4),
                                ["colorB"] = NumArraySchema(4),
                                ["flipbookFrame"] = IntArraySchema(2),
                            },
                        },
                        ["update"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["gravity"] = NumArraySchema(3),
                                ["drag"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["alignToVelocity"] = new JsonObject { ["type"] = "boolean" },
                                ["sizeOverLife"] = new JsonObject { ["type"] = "array", ["items"] = NumArraySchema(2) },
                                ["colorOverLife"] = new JsonObject { ["type"] = "array", ["items"] = NumArraySchema(5) },
                                ["flipbookFps"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["flipbookCycles"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["turbulence"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject
                                    {
                                        ["strength"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                        ["frequency"] = new JsonObject { ["type"] = "number", ["exclusiveMinimum"] = 0 },
                                        ["scrollSpeed"] = new JsonObject { ["type"] = "number" },
                                    },
                                },
                                ["localForce"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject
                                    {
                                        ["kind"] = EnumSchema(LocalForceKinds),
                                        ["center"] = NumArraySchema(3),
                                        ["axis"] = NumArraySchema(3),
                                        ["strength"] = new JsonObject { ["type"] = "number" },
                                        ["falloff"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                    },
                                },
                                ["collision"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject
                                    {
                                        ["mode"] = EnumSchema(CollisionModes),
                                        ["planeNormal"] = NumArraySchema(3),
                                        ["planeDistance"] = new JsonObject { ["type"] = "number" },
                                        ["bounce"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                                        ["friction"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                                        ["killOnHit"] = new JsonObject { ["type"] = "boolean" },
                                        ["thickness"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                    },
                                },
                            },
                        },
                        ["render"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["mode"] = EnumSchema(RenderModes),
                                ["blend"] = EnumSchema(BlendModes),
                                ["texture"] = new JsonObject { ["type"] = "string" },
                                ["flipbook"] = IntArraySchema(2),
                                ["mesh"] = new JsonObject { ["type"] = "string" },
                                ["softParticleFade"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["lit"] = new JsonObject { ["type"] = "boolean" },
                                ["sortMode"] = EnumSchema(SortModes),
                                ["velocityStretch"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["minStretchLength"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["ribbon"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject
                                    {
                                        ["width"] = new JsonObject { ["type"] = "number", ["exclusiveMinimum"] = 0 },
                                        ["uvMode"] = EnumSchema(RibbonUvModes),
                                        ["uvTileLength"] = new JsonObject { ["type"] = "number", ["exclusiveMinimum"] = 0 },
                                        ["minVertexDistance"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                    },
                                },
                                ["castShadow"] = new JsonObject { ["type"] = "boolean" },
                                ["volumetric"] = new JsonObject { ["type"] = "boolean" },
                                ["density"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                                ["anisotropy"] = new JsonObject { ["type"] = "number", ["minimum"] = -0.9, ["maximum"] = 0.9 },
                                ["selfShadow"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                            },
                        },
                    },
                },
            },
        },
    };
}
