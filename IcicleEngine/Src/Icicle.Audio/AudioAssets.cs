using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Audio;

/// <summary>Decoded audio asset metadata paired with its raw container bytes for Host decoding.</summary>
public sealed record AudioClip(
    AudioFormat Format,
    int SampleRate,
    int Channels,
    double Duration,
    int ByteLength,
    byte[] Bytes);

/// <summary>Asset Kind (<c>icicle.audio</c>) and source file Importer (<c>.wav</c>, <c>.ogg</c>, <c>.mp3</c>).</summary>
public static class AudioAssets
{
    /// <summary>The kind of audio clips, for <see cref="IcicleFieldAttribute.AssetKind"/> on a field that names one.</summary>
    public const string AssetKindId = "icicle.audio";
    public const string ImporterId = "icicle.audio";
    public const int ImporterVersion = 2;

    /// <summary>
    /// Makes a clip of the bytes of a WAV, Ogg Vorbis or MP3 file, as for a sound that the game computes; throws a
    /// <see cref="FormatException"/> for anything else.
    /// </summary>
    public static AudioClip ParseClip(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var header = AudioParser.ParseHeader(bytes);
        return new AudioClip(
            header.Format,
            header.SampleRate,
            header.Channels,
            header.Duration,
            header.ByteLength,
            bytes);
    }

    public static AssetKindDefinition AssetKind { get; } = AssetKindDefinition.DefineSync(
        AssetKindId,
        static (bytes, _) => ParseClip(bytes),
        look: new AssetLook("Audio", "audio", "audio"),
        describe: static clip => new JsonObject
        {
            ["format"] = clip.Format.ToWireName(),
            ["sampleRate"] = clip.SampleRate,
            ["channels"] = clip.Channels,
            ["duration"] = clip.Duration,
            ["byteLength"] = clip.ByteLength,
        });

    /// <summary>Validates binary audio source files and passes raw container bytes through unchanged.</summary>
    public static ImporterDefinition Importer { get; } = new(
        ImporterId,
        ImporterVersion,
        [".wav", ".ogg", ".mp3"],
        [AssetKindId],
        static async ctx =>
        {
            var bytes = await ctx.ReadAsync(ctx.Path).ConfigureAwait(false);
            AudioParser.ParseHeader(bytes);
            return new Dictionary<string, byte[]>(StringComparer.Ordinal) { [string.Empty] = bytes };
        },
        settingsSchema: JsonSchemaValidator.EmptyObjectSchema(),
        defaults: new JsonObject());
}
