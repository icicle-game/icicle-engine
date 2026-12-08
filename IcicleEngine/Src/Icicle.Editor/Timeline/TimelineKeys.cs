using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Icicle.Editor.Timeline;

/// <summary>One authored or sampled channel in an Animation Clip.</summary>
public sealed record ClipChannel(
    int Target,
    string Path,
    string Interpolation,
    ImmutableArray<double> Times,
    ImmutableArray<double> Values);

/// <summary>An Animation Clip as read from <c>animation.clip_channels</c> or stored in a <c>.anim</c> file.</summary>
public sealed record ClipData(
    double Duration,
    IReadOnlyDictionary<string, string>? TargetPaths,
    ImmutableArray<ClipChannel> Channels,
    JsonArray? Events = null);

/// <summary>Identifies one keyframe by its channel index and key index inside that channel.</summary>
public readonly record struct KeyRef(int Channel, int Index);

/// <summary>Result of moving selected keyframes: updated clip and relocated key indices.</summary>
public sealed record MovedKeysResult(ClipData Clip, ImmutableArray<KeyRef> Keys);

/// <summary>Pure immutable keyframe move, delete, and insert operations for <see cref="ClipData"/>.</summary>
public static class TimelineKeys
{
    /// <summary>Seconds apart two key times count as the same timestamp.</summary>
    public const double SameTimeEpsilon = 1e-6;

    private readonly record struct KeyEntry(double Time, double[] Values, bool Moved);

    private static int KeyWidth(ClipChannel c) =>
        c.Times.Length == 0 ? c.Values.Length : c.Values.Length / c.Times.Length;

    private static KeyEntry[] KeysOf(ClipChannel c, HashSet<int>? moved = null)
    {
        var width = KeyWidth(c);
        var result = new KeyEntry[c.Times.Length];
        for (var i = 0; i < c.Times.Length; i++)
        {
            var vals = new double[width];
            for (var k = 0; k < width; k++)
                vals[k] = c.Values[i * width + k];
            result[i] = new KeyEntry(c.Times[i], vals, moved is not null && moved.Contains(i));
        }
        return result;
    }

    private static ClipChannel WithKeys(ClipChannel c, IReadOnlyList<KeyEntry> keys)
    {
        var times = ImmutableArray.CreateBuilder<double>(keys.Count);
        var totalVals = 0;
        foreach (var k in keys) totalVals += k.Values.Length;
        var values = ImmutableArray.CreateBuilder<double>(totalVals);
        foreach (var k in keys)
        {
            times.Add(k.Time);
            foreach (var v in k.Values) values.Add(v);
        }
        return c with { Times = times.MoveToImmutable(), Values = values.MoveToImmutable() };
    }

    private static ClipData Lengthened(ClipData clip, ImmutableArray<ClipChannel> channels)
    {
        var duration = clip.Duration;
        foreach (var c in channels)
        {
            if (c.Times.Length > 0 && c.Times[^1] > duration)
                duration = c.Times[^1];
        }
        return clip with { Duration = duration, Channels = channels };
    }

    private static Dictionary<int, HashSet<int>> ByChannel(IReadOnlyList<KeyRef> keys)
    {
        var map = new Dictionary<int, HashSet<int>>();
        foreach (var k in keys)
        {
            if (!map.TryGetValue(k.Channel, out var set))
            {
                set = [];
                map[k.Channel] = set;
            }
            set.Add(k.Index);
        }
        return map;
    }

    /// <summary>
    /// Moves <paramref name="keys"/> by <paramref name="dt"/> seconds, snapping each to the nearest frame (&gt;= 0).
    /// A moved key overwrites any other key at its destination time; between two moved keys the later one wins.
    /// </summary>
    public static MovedKeysResult MoveKeys(ClipData clip, IReadOnlyList<KeyRef> keys, double dt)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(keys);
        var moving = ByChannel(keys);
        var relocated = ImmutableArray.CreateBuilder<KeyRef>();
        var channels = ImmutableArray.CreateBuilder<ClipChannel>(clip.Channels.Length);

        for (var chIdx = 0; chIdx < clip.Channels.Length; chIdx++)
        {
            var c = clip.Channels[chIdx];
            if (!moving.TryGetValue(chIdx, out var chosen))
            {
                channels.Add(c);
                continue;
            }

            var shifted = KeysOf(c, chosen);
            for (var i = 0; i < shifted.Length; i++)
            {
                if (shifted[i].Moved)
                    shifted[i] = shifted[i] with { Time = TimelineTime.Snap(shifted[i].Time + dt) };
            }

            var kept = new List<KeyEntry>(shifted.Length);
            for (var i = 0; i < shifted.Length; i++)
            {
                var k = shifted[i];
                var beaten = false;
                for (var j = 0; j < shifted.Length; j++)
                {
                    if (j == i) continue;
                    var o = shifted[j];
                    if (o.Moved && (!k.Moved || j > i) && Math.Abs(o.Time - k.Time) < SameTimeEpsilon)
                    {
                        beaten = true;
                        break;
                    }
                }
                if (!beaten) kept.Add(k);
            }

            kept.Sort(static (a, b) => a.Time.CompareTo(b.Time));
            for (var index = 0; index < kept.Count; index++)
            {
                if (kept[index].Moved)
                    relocated.Add(new KeyRef(chIdx, index));
            }
            channels.Add(WithKeys(c, kept));
        }

        return new MovedKeysResult(Lengthened(clip, channels.MoveToImmutable()), relocated.ToImmutable());
    }

    /// <summary>Removes <paramref name="keys"/>; channels left with zero keys are dropped.</summary>
    public static ClipData DeleteKeys(ClipData clip, IReadOnlyList<KeyRef> keys)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(keys);
        var doomed = ByChannel(keys);
        var channels = ImmutableArray.CreateBuilder<ClipChannel>(clip.Channels.Length);

        for (var chIdx = 0; chIdx < clip.Channels.Length; chIdx++)
        {
            var c = clip.Channels[chIdx];
            if (!doomed.TryGetValue(chIdx, out var gone))
            {
                channels.Add(c);
                continue;
            }
            var all = KeysOf(c);
            var kept = new List<KeyEntry>(all.Length);
            for (var i = 0; i < all.Length; i++)
            {
                if (!gone.Contains(i)) kept.Add(all[i]);
            }
            if (kept.Count > 0) channels.Add(WithKeys(c, kept));
        }

        return clip with { Channels = channels.ToImmutable() };
    }

    /// <summary>
    /// Keys each channel in <paramref name="channels"/> at <paramref name="time"/> with the matching entry
    /// in <paramref name="values"/>, replacing any key already there; <c>cubicSpline</c> keys receive flat tangents.
    /// </summary>
    public static ClipData InsertKeys(
        ClipData clip,
        IReadOnlyList<int> channels,
        double time,
        IReadOnlyList<IReadOnlyList<double>> values)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(values);

        var lookup = new Dictionary<int, int>(channels.Count);
        for (var i = 0; i < channels.Count; i++)
            lookup.TryAdd(channels[i], i);

        var next = ImmutableArray.CreateBuilder<ClipChannel>(clip.Channels.Length);
        for (var chIdx = 0; chIdx < clip.Channels.Length; chIdx++)
        {
            var c = clip.Channels[chIdx];
            if (!lookup.TryGetValue(chIdx, out var which))
            {
                next.Add(c);
                continue;
            }

            var val = which < values.Count ? values[which] : [];
            double[] payload;
            if (string.Equals(c.Interpolation, "cubicSpline", StringComparison.Ordinal))
            {
                payload = new double[val.Count * 3];
                for (var k = 0; k < val.Count; k++)
                    payload[val.Count + k] = val[k];
            }
            else
            {
                payload = new double[val.Count];
                for (var k = 0; k < val.Count; k++)
                    payload[k] = val[k];
            }

            var kept = new List<KeyEntry>(c.Times.Length + 1);
            foreach (var existing in KeysOf(c))
            {
                if (Math.Abs(existing.Time - time) >= SameTimeEpsilon)
                    kept.Add(existing);
            }
            kept.Add(new KeyEntry(time, payload, Moved: true));
            kept.Sort(static (a, b) => a.Time.CompareTo(b.Time));
            next.Add(WithKeys(c, kept));
        }

        return Lengthened(clip, next.MoveToImmutable());
    }

    /// <summary>Fallback local channel sampling used when <c>animation.clip_channels</c> omits sampled <c>value</c>.</summary>
    internal static double[] SampleChannel(ClipChannel c, double time)
    {
        if (c.Times.Length == 0) return [];
        var isCubic = string.Equals(c.Interpolation, "cubicSpline", StringComparison.Ordinal);
        var keyWidth = KeyWidth(c);
        var stride = isCubic ? keyWidth / 3 : keyWidth;
        if (stride <= 0) return [];

        double[] ValueAtKey(int idx)
        {
            var offset = idx * keyWidth + (isCubic ? stride : 0);
            var arr = new double[stride];
            for (var k = 0; k < stride; k++) arr[k] = c.Values[offset + k];
            return arr;
        }

        if (time <= c.Times[0] || c.Times.Length == 1) return ValueAtKey(0);
        if (time >= c.Times[^1]) return ValueAtKey(c.Times.Length - 1);

        var hi = 1;
        while (hi < c.Times.Length && c.Times[hi] < time) hi++;
        var lo = hi - 1;
        if (string.Equals(c.Interpolation, "step", StringComparison.Ordinal))
            return ValueAtKey(lo);

        var dt = c.Times[hi] - c.Times[lo];
        var u = dt <= 0.0 ? 0.0 : (time - c.Times[lo]) / dt;
        var a = ValueAtKey(lo);
        var b = ValueAtKey(hi);
        var outVal = new double[stride];
        for (var k = 0; k < stride; k++)
            outVal[k] = a[k] + (b[k] - a[k]) * u;
        return outVal;
    }

    internal static bool ContentEquals(ClipData? a, ClipData? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Duration != b.Duration || a.Channels.Length != b.Channels.Length) return false;
        var aHasEvents = a.Events is { Count: > 0 };
        var bHasEvents = b.Events is { Count: > 0 };
        if (aHasEvents != bHasEvents) return false;
        if (aHasEvents && !JsonNode.DeepEquals(a.Events, b.Events)) return false;
        for (var i = 0; i < a.Channels.Length; i++)
        {
            var ca = a.Channels[i];
            var cb = b.Channels[i];
            if (ca.Target != cb.Target ||
                !string.Equals(ca.Path, cb.Path, StringComparison.Ordinal) ||
                !string.Equals(ca.Interpolation, cb.Interpolation, StringComparison.Ordinal) ||
                !ca.Times.AsSpan().SequenceEqual(cb.Times.AsSpan()) ||
                !ca.Values.AsSpan().SequenceEqual(cb.Values.AsSpan()))
            {
                return false;
            }
        }
        return true;
    }
}
