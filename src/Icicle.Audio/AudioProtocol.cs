using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Audio;

public sealed record AudioBusStatus(string Bus, float Gain, bool Muted, float EffectiveGain)
{
    public JsonObject ToJson() => new()
    {
        ["bus"] = Bus,
        ["gain"] = (double)Gain,
        ["muted"] = Muted,
        ["effectiveGain"] = (double)EffectiveGain,
    };
}

public sealed record AudioListenerStatus(
    ulong Entity,
    (float X, float Y, float Z) Position,
    (float X, float Y, float Z) Forward,
    (float X, float Y, float Z) Up,
    int Priority,
    float Gain)
{
    private static JsonArray Vec3((float X, float Y, float Z) v) =>
        new((JsonNode?)JsonValue.Create((double)v.X), (JsonNode?)JsonValue.Create((double)v.Y), (JsonNode?)JsonValue.Create((double)v.Z));

    public JsonObject ToJson() => new()
    {
        ["entity"] = Entity,
        ["position"] = Vec3(Position),
        ["forward"] = Vec3(Forward),
        ["up"] = Vec3(Up),
        ["priority"] = Priority,
        ["gain"] = (double)Gain,
    };
}

public sealed record AudioVoiceInfo(
    int VoiceId,
    ulong? Entity,
    string Clip,
    string Bus,
    string State,
    float Time,
    float Gain,
    float Pitch,
    bool Loop,
    bool Spatial)
{
    public JsonObject ToJson() => new()
    {
        ["voiceId"] = VoiceId,
        ["entity"] = Entity.HasValue ? JsonValue.Create(Entity.Value) : null,
        ["clip"] = Clip,
        ["bus"] = Bus,
        ["state"] = State,
        ["time"] = (double)Time,
        ["gain"] = (double)Gain,
        ["pitch"] = (double)Pitch,
        ["loop"] = Loop,
        ["spatial"] = Spatial,
    };
}

public sealed record AudioStatusResult(
    string Backend,
    AudioBackendState State,
    int SampleRate,
    IReadOnlyList<AudioBusStatus> Buses,
    AudioListenerStatus? Listener,
    IReadOnlyList<AudioVoiceInfo> ActiveVoices,
    int LoadedClips)
{
    public JsonObject ToJson()
    {
        var busArr = new JsonArray();
        foreach (var b in Buses) busArr.Add((JsonNode?)b.ToJson());

        var voiceArr = new JsonArray();
        foreach (var v in ActiveVoices) voiceArr.Add((JsonNode?)v.ToJson());

        return new JsonObject
        {
            ["backend"] = Backend,
            ["state"] = State.ToWireName(),
            ["sampleRate"] = SampleRate,
            ["buses"] = busArr,
            ["listener"] = Listener?.ToJson(),
            ["activeVoices"] = voiceArr,
            ["loadedClips"] = LoadedClips,
        };
    }
}

/// <summary>All <c>audio.*</c> JSON-RPC 2.0 Inspection Protocol methods.</summary>
public static class AudioInspectionMethods
{
    private static JsonObject BusEnumSchema => JsonSchemaValidator.EnumSchema(AudioBuses.AllNames);

    private static JsonObject EntityRefSchema => new()
    {
        ["anyOf"] = new JsonArray(
            new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            new JsonObject { ["type"] = "string" }),
    };

    private static AudioRuntime RequireRuntime(World world) =>
        world.GetObjectResource<AudioRuntime>(AudioResources.AudioRuntime)
        ?? throw new IcicleError(IcicleErrorCodes.BadState, "AudioRuntime is not initialized.");

    private static bool TryGetString(JsonNode? node, out string result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) { result = s; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.String)
            {
                result = el.GetString()!;
                return true;
            }
        }
        result = string.Empty;
        return false;
    }

    private static bool TryGetBool(JsonNode? node, out bool result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) { result = b; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                result = el.GetBoolean();
                return true;
            }
        }
        result = false;
        return false;
    }

    private static bool TryGetDouble(JsonNode? node, out double result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) { result = d; return true; }
            if (v.TryGetValue<float>(out var f)) { result = f; return true; }
            if (v.TryGetValue<long>(out var l)) { result = l; return true; }
            if (v.TryGetValue<int>(out var i)) { result = i; return true; }
            if (v.TryGetValue<uint>(out var u)) { result = u; return true; }
            if (v.TryGetValue<ulong>(out var ul)) { result = ul; return true; }
            if (v.TryGetValue<decimal>(out var m)) { result = (double)m; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var ed))
            {
                result = ed;
                return true;
            }
        }
        result = 0.0;
        return false;
    }

    private static bool TryGetInt32(JsonNode? node, out int result)
    {
        if (TryGetDouble(node, out var d) && double.IsFinite(d) && Math.Truncate(d) == d && d >= int.MinValue && d <= int.MaxValue)
        {
            result = (int)d;
            return true;
        }
        result = 0;
        return false;
    }

    private static uint LoadAudioHandle(AssetStore store, string refOrPath)
    {
        try
        {
            var reference = refOrPath.Contains(':', StringComparison.Ordinal)
                ? refOrPath
                : $"{AudioAssets.AssetKindId}:{refOrPath}";
            var (kind, _) = AssetReference.Parse(reference);
            if (!string.Equals(kind, AudioAssets.AssetKindId, StringComparison.Ordinal))
                throw new ArgumentException($"expected {AudioAssets.AssetKindId}, got {kind}");
            return store.Load(reference);
        }
        catch (Exception ex)
        {
            throw IcicleError.InvalidParams("clip", $"is invalid: {ex.Message}");
        }
    }

    public static InspectionMethodDefinition Status { get; } = InspectionMethodDefinition.DefineSync(
        "audio.status",
        "Returns the Host audio backend status, mixer bus gains, active listener and active voices.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) =>
        {
            var world = ctx.App.World;
            var runtime = RequireRuntime(world);
            var mixer = AudioMixerData.FromRecord(world.GetResource(AudioResources.AudioMixer));
            return runtime.Status(world, ctx.App.Assets, in mixer).ToJson();
        });

    public static InspectionMethodDefinition SetBus { get; } = InspectionMethodDefinition.DefineSync(
        "audio.set_bus",
        "Sets the gain or mute state of an AudioMixer bus.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["bus"] = BusEnumSchema,
                ["gain"] = JsonSchemaValidator.NumberSchema(),
                ["muted"] = JsonSchemaValidator.BoolSchema(),
            },
            required: ["bus"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            TryGetString(p["bus"], out var bus);
            float? gainArg = null;
            if (p.TryGetPropertyValue("gain", out var gainNode) && gainNode is not null)
            {
                if (!TryGetDouble(gainNode, out var g) || g < 0.0 || !double.IsFinite(g))
                    throw IcicleError.InvalidParams("gain", "must be a finite non-negative number");
                gainArg = (float)g;
            }
            bool? mutedArg = p.TryGetPropertyValue("muted", out var mutedNode) && mutedNode is not null && TryGetBool(mutedNode, out var m)
                ? m
                : null;

            var mixer = AudioMixerData.FromRecord(world.GetResource(AudioResources.AudioMixer));
            var bit = (uint)AudioBuses.MaskOf(bus);
            var nextMuted = mutedArg is null
                ? mixer.Muted
                : mutedArg.Value
                    ? mixer.Muted | bit
                    : mixer.Muted & ~bit;
            var next = mixer.WithBusGain(bus, gainArg ?? mixer.GainOf(bus)) with { Muted = nextMuted };
            world.InsertResource(AudioResources.AudioMixer, next.ToRecord());

            var updated = AudioMixerData.FromRecord(world.GetResource(AudioResources.AudioMixer));
            return new AudioBusStatus(
                bus,
                updated.GainOf(bus),
                (updated.Muted & bit) != 0u,
                AudioMath.BusGainOf(in updated, bus)).ToJson();
        });

    public static InspectionMethodDefinition Play { get; } = InspectionMethodDefinition.DefineSync(
        "audio.play",
        "Plays an Entity's AudioSource or auditions a clip as a transient one-shot voice.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["entity"] = EntityRefSchema,
            ["clip"] = JsonSchemaValidator.StringSchema(),
            ["bus"] = BusEnumSchema,
            ["gain"] = JsonSchemaValidator.NumberSchema(),
            ["pitch"] = JsonSchemaValidator.NumberSchema(),
            ["loop"] = JsonSchemaValidator.BoolSchema(),
            ["offset"] = JsonSchemaValidator.NumberSchema(),
        }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var runtime = RequireRuntime(world);
            var store = ctx.App.Assets;
            var mixer = AudioMixerData.FromRecord(world.GetResource(AudioResources.AudioMixer));

            var hasEntity = p.TryGetPropertyValue("entity", out var entityNode) && entityNode is not null;
            var clipText = string.Empty;
            var hasClip = p.TryGetPropertyValue("clip", out var clipNode) && TryGetString(clipNode, out clipText);
            if (!hasEntity && !hasClip)
                throw IcicleError.InvalidParams("entity", "provide at least one of entity or clip");

            uint? clipHandle = hasClip ? LoadAudioHandle(store, clipText) : null;
            var busArg = p.TryGetPropertyValue("bus", out var busNode) && TryGetString(busNode, out var bStr) ? bStr : null;
            float? gainArg = p.TryGetPropertyValue("gain", out var gNode) && TryGetDouble(gNode, out var gVal) ? (float)gVal : null;
            float? pitchArg = p.TryGetPropertyValue("pitch", out var pNode) && TryGetDouble(pNode, out var pVal) ? (float)pVal : null;
            bool? loopArg = p.TryGetPropertyValue("loop", out var lNode) && TryGetBool(lNode, out var lVal) ? lVal : null;
            float? offsetArg = p.TryGetPropertyValue("offset", out var oNode) && TryGetDouble(oNode, out var oVal) ? (float)oVal : null;

            if (hasEntity)
            {
                var e = ValueCodec.ResolveEntity(world, entityNode, "entity");
                var prevRec = world.Get(e, AudioComponents.AudioSource)
                    ?? throw new IcicleError(IcicleErrorCodes.UnknownName, $"Entity {e.Raw} has no AudioSource.");
                var prev = AudioSourceData.FromRecord(prevRec);

                var flags = prev.Flags;
                if (loopArg.HasValue)
                {
                    flags = loopArg.Value
                        ? flags | (uint)AudioSourceFlags.Loop
                        : flags & ~(uint)AudioSourceFlags.Loop;
                }

                var nextClip = clipHandle ?? prev.Clip;
                var next = prev with
                {
                    Clip = nextClip,
                    Bus = busArg ?? prev.Bus,
                    State = "playing",
                    Time = MathF.Max(0f, offsetArg ?? 0f),
                    Gain = gainArg ?? prev.Gain,
                    Pitch = pitchArg ?? prev.Pitch,
                    Flags = flags,
                };
                world.Insert(e, AudioComponents.AudioSource, next.ToRecord());

                return new JsonObject
                {
                    ["voiceId"] = runtime.VoiceIdForEntity(e),
                    ["entity"] = e.Raw,
                    ["clip"] = nextClip == 0u ? string.Empty : (store.GetInfo(nextClip)?.Ref ?? string.Empty),
                    ["state"] = "playing",
                };
            }

            var playOpts = new TransientPlayOptions(
                store,
                mixer,
                clipHandle!.Value,
                busArg ?? AudioBuses.Sfx,
                gainArg ?? 1f,
                MathF.Max(0.01f, pitchArg ?? 1f),
                loopArg ?? false,
                MathF.Max(0f, offsetArg ?? 0f));
            var played = runtime.PlayTransient(in playOpts);

            return new JsonObject
            {
                ["voiceId"] = played.VoiceId,
                ["entity"] = null,
                ["clip"] = played.ClipRef,
                ["state"] = "playing",
            };
        });

    public static InspectionMethodDefinition Pause { get; } = InspectionMethodDefinition.DefineSync(
        "audio.pause",
        "Pauses an Entity's AudioSource, preserving its playback position.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = EntityRefSchema },
            required: ["entity"]),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = JsonSchemaValidator.IntegerSchema(),
                ["state"] = new JsonObject { ["const"] = "paused" },
            },
            required: ["entity", "state"]),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var runtime = RequireRuntime(world);
            var e = ValueCodec.ResolveEntity(world, p["entity"], "entity");
            var prevRec = world.Get(e, AudioComponents.AudioSource)
                ?? throw new IcicleError(IcicleErrorCodes.UnknownName, $"Entity {e.Raw} has no AudioSource.");
            var prev = AudioSourceData.FromRecord(prevRec);
            world.Insert(e, AudioComponents.AudioSource, (prev with { State = "paused" }).ToRecord());
            runtime.PauseEntityVoice(e);
            return new JsonObject
            {
                ["entity"] = e.Raw,
                ["state"] = "paused",
            };
        });

    public static InspectionMethodDefinition Resume { get; } = InspectionMethodDefinition.DefineSync(
        "audio.resume",
        "Resumes the Host audio backend and, when `entity` is given, resumes its paused AudioSource.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["entity"] = EntityRefSchema }),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["state"] = JsonSchemaValidator.EnumSchema("headless", "suspended", "running", "closed"),
                ["entity"] = JsonSchemaValidator.IntegerSchema(),
            },
            required: ["state"]),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var runtime = RequireRuntime(world);
            var state = runtime.ResumeBackend().ToWireName();
            if (!p.TryGetPropertyValue("entity", out var entityNode) || entityNode is null)
                return new JsonObject { ["state"] = state };

            var e = ValueCodec.ResolveEntity(world, entityNode, "entity");
            var prevRec = world.Get(e, AudioComponents.AudioSource)
                ?? throw new IcicleError(IcicleErrorCodes.UnknownName, $"Entity {e.Raw} has no AudioSource.");
            var prev = AudioSourceData.FromRecord(prevRec);
            if (prev.State == "paused")
                world.Insert(e, AudioComponents.AudioSource, (prev with { State = "playing" }).ToRecord());

            return new JsonObject
            {
                ["state"] = state,
                ["entity"] = e.Raw,
            };
        });

    public static InspectionMethodDefinition Stop { get; } = InspectionMethodDefinition.DefineSync(
        "audio.stop",
        "Stops active Entity AudioSources and/or transient voices matching the filter.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["entity"] = EntityRefSchema,
            ["voiceId"] = JsonSchemaValidator.IntegerSchema(),
            ["bus"] = BusEnumSchema,
        }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var runtime = RequireRuntime(world);
            Entity? entity = p.TryGetPropertyValue("entity", out var entityNode) && entityNode is not null
                ? ValueCodec.ResolveEntity(world, entityNode, "entity")
                : null;
            int? voiceId = p.TryGetPropertyValue("voiceId", out var vNode) && TryGetInt32(vNode, out var vid)
                ? vid
                : null;
            var bus = p.TryGetPropertyValue("bus", out var bNode) && TryGetString(bNode, out var bStr)
                ? bStr
                : null;

            var filter = new AudioStopFilter(entity, voiceId, bus);
            var stopped = runtime.StopMatching(world, in filter);
            return new JsonObject { ["stopped"] = stopped };
        });
}
