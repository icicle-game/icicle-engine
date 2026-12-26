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
        ["entity"] = ValueCodec.EncodeEntityId(new Entity(Entity)),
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
        ["entity"] = Entity.HasValue ? ValueCodec.EncodeEntityId(new Entity(Entity.Value)) : null,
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

    private static AudioRuntime RequireRuntime(World world) =>
        world.GetObjectResource<AudioRuntime>(AudioResources.AudioRuntime)
        ?? throw new IcicleError(IcicleErrorCodes.BadState, "AudioRuntime is not initialized.");

    private static uint LoadClip(AssetStore store, string refOrPath)
    {
        var reference = refOrPath.Contains(':', StringComparison.Ordinal) ? refOrPath : $"{AudioAssets.AssetKindId}:{refOrPath}";
        var (kind, _) = AssetReference.Parse(reference);
        return kind == AudioAssets.AssetKindId
            ? store.Load(reference)
            : throw new ArgumentException($"expected {AudioAssets.AssetKindId}, got {kind}");
    }

    private static AudioSourceData SourceOf(World world, Entity entity) =>
        AudioSourceData.FromRecord(world.Get(entity, AudioComponents.AudioSource)
            ?? throw new IcicleError(IcicleErrorCodes.UnknownName, $"Entity {entity.Raw} has no AudioSource."));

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
                ["gain"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 },
                ["muted"] = JsonSchemaValidator.BoolSchema(),
            },
            required: ["bus"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var bus = p.String("bus");
            var mixer = AudioMixerData.FromRecord(world.GetResource(AudioResources.AudioMixer));
            var bit = (uint)AudioBuses.MaskOf(bus);
            var muted = p.BoolOrNull("muted") switch { true => mixer.Muted | bit, false => mixer.Muted & ~bit, null => mixer.Muted };
            var next = mixer.WithBusGain(bus, p.FloatOrNull("gain") ?? mixer.GainOf(bus)) with { Muted = muted };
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
            ["entity"] = ValueCodec.EntityRefSchema,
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

            if (!p.Has("entity") && !p.Has("clip"))
                throw p.Invalid("entity", "provide at least one of entity or clip");

            uint? clip = p.Has("clip") ? p.Parsed("clip", text => LoadClip(store, text)) : null;
            var bus = p.StringOrNull("bus");
            var gain = p.FloatOrNull("gain");
            var pitch = p.FloatOrNull("pitch");
            var loop = p.BoolOrNull("loop");
            var offset = MathF.Max(0f, p.FloatOrNull("offset") ?? 0f);

            if (p.EntityOrNull(world, "entity") is { } e)
            {
                var prev = SourceOf(world, e);
                var nextClip = clip ?? prev.Clip;
                var next = prev with
                {
                    Clip = nextClip,
                    Bus = bus ?? prev.Bus,
                    State = "playing",
                    Time = offset,
                    Gain = gain ?? prev.Gain,
                    Pitch = pitch ?? prev.Pitch,
                    Flags = loop switch
                    {
                        true => prev.Flags | (uint)AudioSourceFlags.Loop,
                        false => prev.Flags & ~(uint)AudioSourceFlags.Loop,
                        null => prev.Flags,
                    },
                };
                world.Insert(e, AudioComponents.AudioSource, next.ToRecord());

                return new JsonObject
                {
                    ["voiceId"] = runtime.VoiceIdForEntity(e),
                    ["entity"] = ValueCodec.EncodeEntityId(e),
                    ["clip"] = nextClip == 0u ? string.Empty : (store.GetInfo(nextClip)?.Ref ?? string.Empty),
                    ["state"] = "playing",
                };
            }

            var playOpts = new TransientPlayOptions(
                store,
                mixer,
                clip!.Value,
                bus ?? AudioBuses.Sfx,
                gain ?? 1f,
                MathF.Max(0.01f, pitch ?? 1f),
                loop ?? false,
                offset);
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
            new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema },
            required: ["entity"]),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = FieldSchema.EntityRef.JsonSchema,
                ["state"] = new JsonObject { ["const"] = "paused" },
            },
            required: ["entity", "state"]),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var runtime = RequireRuntime(world);
            var e = p.Entity(world, "entity");
            world.Insert(e, AudioComponents.AudioSource, (SourceOf(world, e) with { State = "paused" }).ToRecord());
            runtime.PauseEntityVoice(e);
            return new JsonObject
            {
                ["entity"] = ValueCodec.EncodeEntityId(e),
                ["state"] = "paused",
            };
        });

    public static InspectionMethodDefinition Resume { get; } = InspectionMethodDefinition.DefineSync(
        "audio.resume",
        "Resumes the Host audio backend and, when `entity` is given, resumes its paused AudioSource.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema }),
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["state"] = JsonSchemaValidator.EnumSchema("headless", "suspended", "running", "closed"),
                ["entity"] = FieldSchema.EntityRef.JsonSchema,
            },
            required: ["state"]),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var runtime = RequireRuntime(world);
            var state = runtime.ResumeBackend().ToWireName();
            if (p.EntityOrNull(world, "entity") is not { } e)
                return new JsonObject { ["state"] = state };

            var prev = SourceOf(world, e);
            if (prev.State == "paused")
                world.Insert(e, AudioComponents.AudioSource, (prev with { State = "playing" }).ToRecord());

            return new JsonObject
            {
                ["state"] = state,
                ["entity"] = ValueCodec.EncodeEntityId(e),
            };
        });

    public static InspectionMethodDefinition Stop { get; } = InspectionMethodDefinition.DefineSync(
        "audio.stop",
        "Stops active Entity AudioSources and/or transient voices matching the filter.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["entity"] = ValueCodec.EntityRefSchema,
            ["voiceId"] = JsonSchemaValidator.IntegerSchema(),
            ["bus"] = BusEnumSchema,
        }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var runtime = RequireRuntime(world);
            var filter = new AudioStopFilter(p.EntityOrNull(world, "entity"), p.IntegerOrNull("voiceId"), p.StringOrNull("bus"));
            var stopped = runtime.StopMatching(world, in filter);
            return new JsonObject { ["stopped"] = stopped };
        });
}
