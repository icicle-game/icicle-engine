using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;

namespace Icicle.Editor.Timeline;

/// <summary>What a cutscene is made of, by the names that its file has for them.</summary>
public enum CutsceneList { Shots, Clips, Sounds, Texts, Events, Keys, Fade }

/// <summary>A block of a cutscene, or one of the keys in its <see cref="CutsceneList.Keys"/> and its fade.</summary>
/// <param name="Index">Its place in the list; 0 for the fade.</param>
public readonly record struct CutscenePart(CutsceneList List, int Index, int Key = 0);

/// <summary>A line of the Timeline.</summary>
/// <param name="Who">Whose clips or keys they are.</param>
/// <param name="Path">The Property Path of keys.</param>
/// <param name="Blocks">The places in the list of what is in it.</param>
public sealed record CutsceneRow(CutsceneList List, ImmutableArray<int> Blocks, string? Who = null, string? Path = null);

/// <summary>
/// Edits of a cutscene. Each gives one that the runtime takes; a gesture that cannot go on gives null, and a command throws a
/// <see cref="FormatException"/> that says why. <c>lengthOf</c> answers how many seconds an Animation Clip or a sound takes, null while that is not known.
/// </summary>
public static class CutsceneEditor
{
    private const float Frame = 1f / TimelineTime.Fps;

    public static AssetDocuments<CutsceneData> Documents(AssetCatalogue assets, Action<EditorToast> toast, Action rebuild) =>
        new(new(assets, CutsceneData.KindId, AssetSuffixes.Cutscene,
            static (_, json) => Task.FromResult(CutsceneData.Parse(json ?? throw new FormatException("Missing Cutscene."))),
            Paths.BaseName, static cutscene => cutscene.ToJson(), toast, rebuild));

    /// <summary>The lines from top to bottom: the camera, what each figure does, and then what belongs to nobody.</summary>
    public static ImmutableArray<CutsceneRow> Rows(CutsceneData data, Func<string, float?> lengthOf)
    {
        var rows = ImmutableArray.CreateBuilder<CutsceneRow>();
        static ImmutableArray<int> All(int count) => [.. Enumerable.Range(0, count)];
        rows.Add(new(CutsceneList.Shots, All(data.Shots.Count)));
        foreach (var who in data.Clips.Select(static c => c.Who).Concat(data.Keys.Select(static k => k.Who)).Distinct(StringComparer.Ordinal))
        {
            ImmutableArray<int> clips = [.. All(data.Clips.Count).Where(i => data.Clips[i].Who == who)];
            if (clips.Length > 0) rows.Add(new(CutsceneList.Clips, clips, who));
            for (var i = 0; i < data.Keys.Count; i++)
            {
                if (data.Keys[i].Who == who) rows.Add(new(CutsceneList.Keys, [i], who, data.Keys[i].Path));
            }
        }
        // Sounds that go together would cover each other, so each goes to the first line that is free by then.
        var lines = new List<(float Until, List<int> Sounds)>();
        foreach (var i in All(data.Sounds.Count).OrderBy(i => data.Sounds[i].At))
        {
            var (at, end) = SpanOf(data, new(CutsceneList.Sounds, i), lengthOf);
            var free = lines.FindIndex(line => line.Until <= at);
            if (free < 0) lines.Add((end, [i]));
            else
            {
                lines[free].Sounds.Add(i);
                lines[free] = (end, lines[free].Sounds);
            }
        }
        rows.AddRange(lines.Select(static line => new CutsceneRow(CutsceneList.Sounds, [.. line.Sounds])));
        if (data.Texts.Count > 0) rows.Add(new(CutsceneList.Texts, All(data.Texts.Count)));
        if (data.Events.Count > 0) rows.Add(new(CutsceneList.Events, All(data.Events.Count)));
        if (data.Fade is not null) rows.Add(new(CutsceneList.Fade, [0]));
        return rows.ToImmutable();
    }

    /// <summary>From when to when a block is on. Both are the same for an event or a key.</summary>
    public static (float At, float End) SpanOf(CutsceneData data, CutscenePart part, Func<string, float?> lengthOf)
    {
        var at = AtOf(data, part);
        return (at, part.List switch
        {
            CutsceneList.Shots => part.Index + 1 < data.Shots.Count ? data.Shots[part.Index + 1].At : data.Duration,
            CutsceneList.Clips => at + data.LengthOf(data.Clips[part.Index], lengthOf(data.Clips[part.Index].Clip) ?? float.PositiveInfinity),
            CutsceneList.Sounds => at + data.LengthOf(data.Sounds[part.Index], lengthOf(data.Sounds[part.Index].Sound) ?? float.PositiveInfinity),
            CutsceneList.Texts => at + data.Texts[part.Index].Length,
            _ => at,
        });
    }

    /// <summary>Whether <paramref name="part"/> is there: a file may be changed by others while it is selected.</summary>
    public static bool Has(CutsceneData data, CutscenePart part) => part.Index >= 0 && part.List switch
    {
        CutsceneList.Shots => part.Index < data.Shots.Count,
        CutsceneList.Clips => part.Index < data.Clips.Count,
        CutsceneList.Sounds => part.Index < data.Sounds.Count,
        CutsceneList.Texts => part.Index < data.Texts.Count,
        CutsceneList.Events => part.Index < data.Events.Count,
        CutsceneList.Keys => part.Index < data.Keys.Count && part.Key < data.Keys[part.Index].Times.Length,
        _ => data.Fade is { } fade && part.Key < fade.Times.Length,
    };

    /// <summary>What the App calls a block of <paramref name="list"/> when it tells what is wrong with one.</summary>
    public static string NameOf(CutsceneList list) => list switch
    {
        CutsceneList.Shots => "shot",
        CutsceneList.Clips => "clip",
        CutsceneList.Sounds => "sound",
        CutsceneList.Texts => "text",
        CutsceneList.Events => "event",
        CutsceneList.Keys => "keys",
        _ => "fade",
    };

    /// <summary>The names of Entities in a block.</summary>
    public static IEnumerable<string> NamesIn(CutsceneData data, CutscenePart part) => (part.List switch
    {
        CutsceneList.Shots => new[] { data.Shots[part.Index].View },
        CutsceneList.Clips => [data.Clips[part.Index].Who, data.Clips[part.Index].Mark],
        CutsceneList.Sounds => [data.Sounds[part.Index].Who],
        CutsceneList.Keys => [data.Keys[part.Index].Who],
        _ => [],
    }).OfType<string>();

    /// <summary>The Animation Clip or the sound of a block, or null.</summary>
    public static string? AssetOf(CutsceneData data, CutscenePart part) => part.List switch
    {
        CutsceneList.Clips => data.Clips[part.Index].Clip,
        CutsceneList.Sounds => data.Sounds[part.Index].Sound,
        _ => null,
    };

    private static float AtOf(CutsceneData data, CutscenePart part) => part.List switch
    {
        CutsceneList.Shots => data.Shots[part.Index].At,
        CutsceneList.Clips => data.Clips[part.Index].At,
        CutsceneList.Sounds => data.Sounds[part.Index].At,
        CutsceneList.Texts => data.Texts[part.Index].At,
        CutsceneList.Events => data.Events[part.Index].At,
        CutsceneList.Keys => data.Keys[part.Index].Times[part.Key],
        _ => data.Fade!.Times[part.Key],
    };

    /// <summary>
    /// Moves <paramref name="parts"/> by as many seconds as all of them can go, each to a whole frame, and tells which they are now. A key
    /// takes the place of another at its new second.
    /// </summary>
    public static (CutsceneData Next, ImmutableArray<CutscenePart> Parts)? Move(CutsceneData data, IReadOnlyList<CutscenePart> parts, double by)
    {
        if (parts.Count == 0) return null;
        // What has a length cannot begin with the end.
        double least = parts.Min(p => AtOf(data, p)), most = parts.Min(p => data.Duration - AtOf(data, p) - (p.List < CutsceneList.Events ? Frame : 0f));
        by = Math.Clamp(by, -least, Math.Max(0.0, most));
        var blocks = MoveBlocks(data, parts, by);
        var keys = TimelineKeys.MoveKeys(KeysOf(data), [.. parts.Where(static p => p.List >= CutsceneList.Keys).Select(p => new KeyRef(ChannelOf(data, p), p.Key))], by);
        var (next, moved) = InOrder(WithKeys(blocks, keys.Clip), [.. parts.Where(static p => p.List < CutsceneList.Keys)]);
        return CanBe(next)
            ? (next, [.. moved, .. keys.Keys.Select(k => k.Channel < data.Keys.Count ? new CutscenePart(CutsceneList.Keys, k.Channel, k.Index) : new CutscenePart(CutsceneList.Fade, 0, k.Index))])
            : null;
    }

    private static CutsceneData MoveBlocks(CutsceneData data, IReadOnlyList<CutscenePart> parts, double by)
    {
        float To(float at) => (float)Math.Min(TimelineTime.Snap(at + by), data.Duration);
        IReadOnlyList<T> Each<T>(IReadOnlyList<T> blocks, CutsceneList list, Func<T, T> move) =>
            parts.Any(p => p.List == list) ? [.. blocks.Select((b, i) => parts.Contains(new(list, i)) ? move(b) : b)] : blocks;
        return data with
        {
            Shots = Each(data.Shots, CutsceneList.Shots, s => s with { At = To(s.At) }),
            Clips = Each(data.Clips, CutsceneList.Clips, c => c with { At = To(c.At) }),
            Sounds = Each(data.Sounds, CutsceneList.Sounds, s => s with { At = To(s.At) }),
            Texts = Each(data.Texts, CutsceneList.Texts, t => t with { At = To(t.At) }),
            Events = Each(data.Events, CutsceneList.Events, e => e with { At = To(e.At) }),
        };
    }

    /// <summary>Puts one edge of a block at <paramref name="to"/> and leaves the other where it is. The end of the last shot is that of the cutscene.</summary>
    public static CutsceneData? Trim(CutsceneData data, CutscenePart part, bool atEnd, double to, Func<string, float?> lengthOf)
    {
        var second = (float)TimelineTime.Snap(to);
        static IReadOnlyList<T> With<T>(IReadOnlyList<T> blocks, int index, Func<T, T> change) => [.. blocks.Select((b, i) => i == index ? change(b) : b)];
        CutsceneData next;
        if (part.List == CutsceneList.Shots)
        {
            var edge = part.Index + (atEnd ? 1 : 0);
            next = edge == data.Shots.Count ? data with { Duration = MathF.Max(second, Frame) } : data with { Shots = With(data.Shots, edge, s => s with { At = second }) };
            return CanBe(next) ? next : null;
        }
        var (at, end) = SpanOf(data, part, lengthOf);
        if (atEnd) end = MathF.Max(second, at + Frame);
        else second = MathF.Min(second, end - Frame);
        next = part.List switch
        {
            CutsceneList.Clips => data with { Clips = With(data.Clips, part.Index, clip =>
            {
                if (atEnd) return clip with { Length = end - at };
                if (clip.Loop) return clip with { At = second, Length = end - second };
                // What is cut off is not played, and before its beginning there is nothing to show.
                var begin = MathF.Max(second, at - clip.From / clip.Speed);
                return clip with { At = begin, Length = end - begin, From = MathF.Max(0f, clip.From + (begin - at) * clip.Speed) };
            }) },
            CutsceneList.Sounds => data with { Sounds = With(data.Sounds, part.Index, s => atEnd ? s with { Length = end - at } : s with { At = second, Length = end - second }) },
            CutsceneList.Texts => data with { Texts = With(data.Texts, part.Index, t => atEnd ? t with { Length = end - at } : t with { At = second, Length = end - second }) },
            _ => data,
        };
        return CanBe(next) ? next : null;
    }

    public static CutsceneData Delete(CutsceneData data, IReadOnlyList<CutscenePart> parts)
    {
        IReadOnlyList<T> Left<T>(IReadOnlyList<T> blocks, CutsceneList list) => [.. blocks.Where((_, i) => !parts.Contains(new(list, i)))];
        var keys = KeysOf(data);
        ClipChannel? KeysLeft(CutscenePart of) => TimelineKeys.DeleteKeys(
            keys with { Channels = [keys.Channels[ChannelOf(data, of)]] }, [.. parts.Where(p => p with { Key = 0 } == of).Select(static p => new KeyRef(0, p.Key))]).Channels.FirstOrDefault();
        var next = data with
        {
            Shots = Left(data.Shots, CutsceneList.Shots),
            Clips = Left(data.Clips, CutsceneList.Clips),
            Sounds = Left(data.Sounds, CutsceneList.Sounds),
            Texts = Left(data.Texts, CutsceneList.Texts),
            Events = Left(data.Events, CutsceneList.Events),
            Keys = [.. data.Keys.Select((k, i) => KeysLeft(new(CutsceneList.Keys, i)) is { } left ? WithKeys(k, left) : null).OfType<CutsceneKeys>()],
            Fade = data.Fade is { } fade && KeysLeft(new(CutsceneList.Fade, 0)) is { } rest ? WithKeys(fade, rest) : null,
        };
        next.Check();
        return next;
    }

    /// <summary>A copy of the blocks among <paramref name="parts"/>, after the last of them and with the same distances. The cutscene grows if it has to.</summary>
    public static (CutsceneData Next, ImmutableArray<CutscenePart> Parts) Duplicate(CutsceneData data, IReadOnlyList<CutscenePart> parts, Func<string, float?> lengthOf)
    {
        CutscenePart[] blocks = [.. parts.Where(static p => p.List < CutsceneList.Keys)];
        if (blocks.Length == 0) return (data, [.. parts]);
        var spans = blocks.Select(p => SpanOf(data, p, lengthOf)).ToArray();
        var end = spans.Max(static s => s.End);
        // An event has no length, and its copy is not to lie on it.
        var by = MathF.Max(end - spans.Min(static s => s.At), Frame);
        data = data with { Duration = MathF.Max(data.Duration, (float)TimelineTime.Snap(end + by)) };
        var moved = MoveBlocks(data, blocks, by);
        var copies = new List<CutscenePart>();
        IReadOnlyList<T> Twice<T>(CutsceneList list, IReadOnlyList<T> own, IReadOnlyList<T> later)
        {
            T[] made = [.. blocks.Where(p => p.List == list).Select(p => later[p.Index])];
            copies.AddRange(made.Select((_, i) => new CutscenePart(list, own.Count + i)));
            return made.Length == 0 ? own : [.. own, .. made];
        }
        return Added(data with
        {
            Shots = Twice(CutsceneList.Shots, data.Shots, moved.Shots),
            Clips = Twice(CutsceneList.Clips, data.Clips, moved.Clips),
            Sounds = Twice(CutsceneList.Sounds, data.Sounds, moved.Sounds),
            Texts = Twice(CutsceneList.Texts, data.Texts, moved.Texts),
            Events = Twice(CutsceneList.Events, data.Events, moved.Events),
        }, copies);
    }

    /// <summary>What <paramref name="next"/> is with its new <paramref name="parts"/> in their places.</summary>
    public static (CutsceneData Next, ImmutableArray<CutscenePart> Parts) Added(CutsceneData next, params IReadOnlyList<CutscenePart> parts)
    {
        var added = InOrder(next, parts);
        added.Next.Check();
        return added;
    }

    /// <summary>Puts a key at <paramref name="time"/> into the keys and the fade that <paramref name="parts"/> name, with the value of that second.</summary>
    public static CutsceneData AddKeys(CutsceneData data, IReadOnlyList<CutscenePart> parts, double time, Func<string, bool> isRotation)
    {
        var keys = KeysOf(data);
        int[] channels = [.. parts.Select(p => ChannelOf(data, p)).Distinct()];
        var next = WithKeys(data, TimelineKeys.InsertKeys(keys, channels, TimelineTime.Snap(time), [.. channels.Select(c =>
        {
            var channel = keys.Channels[c];
            var (times, interpolation) = (Floats(channel.Times), AnimationInterpolationExtensions.Parse(channel.Interpolation));
            var width = channel.Values.Length / times.Length / (interpolation == AnimationInterpolation.CubicSpline ? 3 : 1);
            var value = new float[width];
            AnimationCodec.SampleChannel(new AnimationChannel(0, channel.Path, interpolation, times, Floats(channel.Values), "", "", 0, width, isRotation(channel.Path), false), (float)time, value);
            return (IReadOnlyList<double>)[.. value.Select(static v => (double)v)];
        })]));
        next.Check();
        return next;
    }

    /// <summary>The document of the file, with the numbers of each key together, so that every field in the Inspector is a place in it.</summary>
    public static JsonObject ToFields(CutsceneData data)
    {
        var json = data.ToJson();
        for (var i = 0; i < data.Keys.Count; i++)
        {
            var width = WidthOf(data.Keys[i]);
            if (width == 1) continue;
            var numbers = json["keys"]![i]!["values"]!.AsArray();
            json["keys"]![i]!["values"] = new JsonArray([.. numbers.Chunk(width).Select(static key => (JsonNode)new JsonArray([.. key.Select(static n => n!.DeepClone())]))]);
        }
        return json;
    }

    /// <summary>The cutscene that a changed answer of <see cref="ToFields"/> describes.</summary>
    public static CutsceneData FromFields(JsonObject json)
    {
        json = (JsonObject)json.DeepClone();
        foreach (var keys in json["keys"] as JsonArray ?? [])
        {
            if (keys!["values"] is JsonArray values)
                keys["values"] = new JsonArray([.. values.SelectMany(static v => v is JsonArray key ? key : (IEnumerable<JsonNode?>)[v]).Select(static n => n?.DeepClone())]);
        }
        return CutsceneData.Parse(json);
    }

    /// <summary>How many numbers a value of <paramref name="keys"/> has.</summary>
    public static int WidthOf(CutsceneKeys keys) => keys.Values.Length / keys.Times.Length / (keys.Interpolation == AnimationInterpolation.CubicSpline ? 3 : 1);

    private static bool CanBe(CutsceneData data)
    {
        try
        {
            data.Check();
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>With the shots in the order in which they begin.</summary>
    private static (CutsceneData Next, ImmutableArray<CutscenePart> Parts) InOrder(CutsceneData data, IReadOnlyList<CutscenePart> parts)
    {
        int[] order = [.. Enumerable.Range(0, data.Shots.Count).OrderBy(i => data.Shots[i].At)];
        return (data with { Shots = [.. order.Select(i => data.Shots[i])] }, [.. parts.Select(p => p.List == CutsceneList.Shots ? p with { Index = Array.IndexOf(order, p.Index) } : p)]);
    }

    // Keys and the fade are edited as the Channels of a clip are: the fade is the last of them.
    private static int ChannelOf(CutsceneData data, CutscenePart part) => part.List == CutsceneList.Fade ? data.Keys.Count : part.Index;

    private static ClipData KeysOf(CutsceneData data) => new(data.Duration, null,
    [
        .. data.Keys.Select(static k => new ClipChannel(0, k.Path, k.Interpolation.ToWireName(), [.. k.Times], [.. k.Values])),
        .. data.Fade is { } fade ? (ClipChannel[])[new(0, "", AnimationInterpolation.Linear.ToWireName(), [.. fade.Times], [.. fade.Values])] : [],
    ]);

    private static CutsceneData WithKeys(CutsceneData data, ClipData clip) => data with
    {
        Keys = [.. data.Keys.Select((k, i) => WithKeys(k, clip.Channels[i]))],
        Fade = data.Fade is { } fade ? WithKeys(fade, clip.Channels[data.Keys.Count]) : null,
    };

    private static CutsceneKeys WithKeys(CutsceneKeys keys, ClipChannel channel) => keys with { Times = Floats(channel.Times), Values = Floats(channel.Values) };

    private static CutsceneFade WithKeys(CutsceneFade fade, ClipChannel channel) => fade with { Times = Floats(channel.Times), Values = Floats(channel.Values) };

    private static float[] Floats(ImmutableArray<double> numbers) => [.. numbers.Select(static n => (float)n)];
}
