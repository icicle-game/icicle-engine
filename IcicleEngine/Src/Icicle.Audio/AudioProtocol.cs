using System.Numerics;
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

/// <summary>The ears; without an Entity they are those of the Editor.</summary>
public sealed record AudioListenerStatus(
    ulong? Entity,
    Vector3 Position,
    Vector3 Forward,
    Vector3 Up,
    int Priority,
    float Gain)
{
    private static JsonArray Vec3(Vector3 v) =>
        new((JsonNode?)JsonValue.Create((double)v.X), (JsonNode?)JsonValue.Create((double)v.Y), (JsonNode?)JsonValue.Create((double)v.Z));

    public JsonObject ToJson() => new()
    {
        ["entity"] = Entity is { } entity ? ValueCodec.EncodeEntityId(new Entity(entity)) : null,
        ["position"] = Vec3(Position),
        ["forward"] = Vec3(Forward),
        ["up"] = Vec3(Up),
        ["priority"] = Priority,
        ["gain"] = (double)Gain,
    };
}

/// <summary>What the ears hear of one voice.</summary>
/// <param name="Left">Loudness in the left ear: 1 is as recorded.</param>
/// <param name="Right">Loudness in the right ear.</param>
/// <param name="Echo">Loudness in the rooms around the ears, before that of the room itself.</param>
/// <param name="Cutoff">The frequency in Hz above which it is dull.</param>
/// <param name="Blocked">How much walls and other obstacles keep from the ears, from 0 to 1.</param>
public sealed record AudioHeardStatus(float Left, float Right, float Echo, float Cutoff, float Blocked)
{
    public JsonObject ToJson() => new()
    {
        ["left"] = (double)Left,
        ["right"] = (double)Right,
        ["echo"] = (double)Echo,
        ["cutoff"] = (double)Cutoff,
        ["blocked"] = (double)Blocked,
    };
}

/// <summary>A room whose echo is heard.</summary>
/// <param name="EchoTime">Seconds in which it loses 60 dB.</param>
/// <param name="EchoBrightness">In which share of that its high tones do.</param>
/// <param name="Loudness">How loud it is for the ears: its Echo times how far they are inside.</param>
public sealed record AudioRoomStatus(float EchoTime, float EchoBrightness, float Loudness)
{
    public JsonObject ToJson() => new()
    {
        ["echoTime"] = (double)EchoTime,
        ["echoBrightness"] = (double)EchoBrightness,
        ["loudness"] = (double)Loudness,
    };
}

/// <summary>One sound that plays or is paused. Heard is null for one that is paused, too far away or still loading.</summary>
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
    bool Spatial,
    AudioHeardStatus? Heard)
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
        ["heard"] = Heard?.ToJson(),
    };
}

public sealed record AudioStatusResult(
    string Backend,
    AudioBackendState State,
    int SampleRate,
    IReadOnlyList<AudioBusStatus> Buses,
    AudioListenerStatus? Listener,
    IReadOnlyList<AudioRoomStatus> Rooms,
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
            ["rooms"] = new JsonArray([.. Rooms.Select(static room => room.ToJson())]),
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

    private static AudioSource SourceOf(World world, Entity entity) =>
        world.TryGet<AudioSource>(entity, out var source)
            ? source
            : throw new IcicleError(IcicleErrorCodes.UnknownName, $"Entity {entity.Raw} has no AudioSource.");

    public static InspectionMethodDefinition Status { get; } = InspectionMethodDefinition.DefineSync(
        "audio.status",
        "Returns the Host audio backend status, mixer bus gains, active listener, the rooms whose echo is heard, and the active voices with what the ears hear of each.",
        InspectionEffect.Read,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) =>
        {
            var world = ctx.App.World;
            var runtime = RequireRuntime(world);
            var mixer = world.Resource<AudioMixer>();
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
            var bus = AudioBuses.Parse(p.String("bus"));
            var mixer = world.Resource<AudioMixer>();
            var bit = AudioBuses.MaskOf(bus);
            var muted = p.BoolOrNull("muted") switch { true => mixer.Muted | bit, false => mixer.Muted & ~bit, null => mixer.Muted };
            var next = mixer.WithBusGain(bus, p.FloatOrNull("gain") ?? mixer.GainOf(bus)) with { Muted = muted };
            world.SetResource(next);

            var updated = world.Resource<AudioMixer>();
            return new AudioBusStatus(
                bus.ToWireName(),
                updated.GainOf(bus),
                (updated.Muted & bit) != 0,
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
            var mixer = world.Resource<AudioMixer>();

            if (!p.Has("entity") && !p.Has("clip"))
                throw p.Invalid("entity", "provide at least one of entity or clip");

            uint? clip = p.Has("clip") ? p.Parsed("clip", text => LoadClip(store, text)) : null;
            AudioBus? bus = p.StringOrNull("bus") is { } busName ? AudioBuses.Parse(busName) : null;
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
                    State = AudioPlayState.Playing,
                    Time = offset,
                    Gain = gain ?? prev.Gain,
                    Pitch = pitch ?? prev.Pitch,
                    Flags = loop switch
                    {
                        true => prev.Flags | AudioSourceFlags.Loop,
                        false => prev.Flags & ~AudioSourceFlags.Loop,
                        null => prev.Flags,
                    },
                };
                world.Set(e, next);

                return new JsonObject
                {
                    ["voiceId"] = runtime.VoiceIdForEntity(e),
                    ["entity"] = ValueCodec.EncodeEntityId(e),
                    ["clip"] = nextClip == 0u ? string.Empty : (store.GetInfo(nextClip)?.Ref ?? string.Empty),
                    ["state"] = "playing",
                };
            }

            var playOptions = new TransientPlayOptions(
                store,
                mixer,
                clip!.Value,
                bus ?? AudioBus.Sfx,
                gain ?? 1f,
                pitch ?? 1f,
                loop ?? false,
                offset);
            var played = ctx.App.Mode == AppMode.Edit ? runtime.Preview(in playOptions) : runtime.PlayTransient(in playOptions);

            return new JsonObject
            {
                ["voiceId"] = played.VoiceId,
                ["entity"] = null,
                ["clip"] = played.ClipRef,
                ["state"] = "playing",
            };
        });

    public static InspectionMethodDefinition Listen { get; } = InspectionMethodDefinition.DefineSync(
        "audio.listen",
        "Lets a World in Edit Mode be heard from a place, facing the -Z axis of the rotation: every AudioSource that plays or has Autoplay. Call it again as the place or the World changes, and without a place to end it. Does not change the World.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["position"] = NumbersSchema(3),
            ["rotation"] = NumbersSchema(4),
        }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            if (ctx.App.Mode != AppMode.Edit) throw new IcicleError(IcicleErrorCodes.BadState, "A World that plays is heard by its own AudioListener.");
            if (p.Has("position") != p.Has("rotation")) throw p.Invalid("rotation", "comes together with position");
            var world = ctx.App.World;
            var mixer = world.Resource<AudioMixer>();
            AudioEars? ears = p.FloatsOrNull("position", 3) is { } at && p.FloatsOrNull("rotation", 4) is { } turned
                ? AudioEars.At(TransformMath.GlobalMatrix(new Transform(new Vector3(at), new Quaternion(turned[0], turned[1], turned[2], turned[3]))))
                : null;
            var runtime = RequireRuntime(world);
            try
            {
                runtime.Listen(world, ctx.App.Assets, in mixer, ears);
            }
            catch
            {
                // What began before the error would go on without anybody to end it.
                runtime.Listen(world, ctx.App.Assets, in mixer, null);
                throw;
            }
            return new JsonObject();
        });

    private static JsonObject NumbersSchema(int count) =>
        new() { ["type"] = "array", ["items"] = JsonSchemaValidator.NumberSchema(), ["minItems"] = count, ["maxItems"] = count };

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
            world.Set(e, SourceOf(world, e) with { State = AudioPlayState.Paused });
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
            if (prev.State == AudioPlayState.Paused)
                world.Set(e, prev with { State = AudioPlayState.Playing });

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
            var filter = new AudioStopFilter(p.EntityOrNull(world, "entity"), p.IntegerOrNull("voiceId"), p.StringOrNull("bus") is { } bus ? AudioBuses.Parse(bus) : null);
            var stopped = runtime.StopMatching(world, in filter);
            return new JsonObject { ["stopped"] = stopped };
        });
}
