using Icicle.Core;

namespace Icicle.Animation;

/// <summary>A <see cref="CutsceneData"/> with its Assets asked for and the fields it drives found.</summary>
internal sealed class CutscenePlan
{
    private readonly List<string> _names = [];

    public CutscenePlan(CutsceneData data, AssetContext ctx)
    {
        Data = data;
        Path = ctx.Path;
        Views = [.. data.Shots.Select(shot => NameOf(shot.View))];
        Clips = [.. data.Clips.Select(clip => (NameOf(clip.Who), NameOf(clip.Mark), ctx.Load(clip.Clip)))];
        if (data.Sounds.Count > 0 && ctx.Registry.GetEntry(AssetKindDefinition.Kind, "icicle.audio") is null)
            throw new FormatException($"sound 1: the game has no sound. {ctx.Registry.HowToRegister("icicle.audio")}".TrimEnd());
        Sounds = [.. data.Sounds.Select(sound => (NameOf(sound.Who), ctx.Load(sound.Sound)))];
        Keys = [.. data.Keys.Select((keys, i) =>
        {
            var channel = AnimationCodec.ChannelOf(ctx.Registry, 0, keys.Path, keys.Interpolation, keys.Times, keys.Values, $"keys {i + 1}");
            return (NameOf(keys.Who), ctx.Registry.GetEntry(ComponentDefinition.Kind, channel.Component)!.Value, channel);
        })];
        ClipsInOrder = [.. Enumerable.Range(0, Clips.Length).OrderBy(i => data.Clips[i].At)];
        CastOf = [.. _names.Select(name => data.Cast.ToList().IndexOf(name))];
        EventsInOrder = [.. data.Events.OrderBy(static e => e.At)];
    }

    public CutsceneData Data { get; }
    public string Path { get; }

    /// <summary>Whom the file speaks of, each once.</summary>
    public IReadOnlyList<string> Names => _names;

    /// <summary>For each shot the place of its view in <see cref="Names"/>, or -1 for the Camera of the game.</summary>
    public int[] Views { get; }
    public (int Who, int Mark, uint Handle)[] Clips { get; }
    /// <summary>The numbers of the <see cref="Clips"/> as they begin.</summary>
    public int[] ClipsInOrder { get; }
    public (int Who, uint Handle)[] Sounds { get; }
    public (int Who, ComponentDefinition Component, AnimationChannel Channel)[] Keys { get; }

    /// <summary>For each of the <see cref="Names"/> its place in the cast, or -1.</summary>
    public int[] CastOf { get; }
    public CutsceneEventData[] EventsInOrder { get; }

    /// <summary>What has to be loaded before it can start.</summary>
    public IEnumerable<uint> Assets => Clips.Select(static clip => clip.Handle).Concat(Sounds.Select(static sound => sound.Handle));

    private int NameOf(string? name)
    {
        if (name is null) return -1;
        if (_names.IndexOf(name) is >= 0 and var known) return known;
        _names.Add(name);
        return _names.Count - 1;
    }
}
