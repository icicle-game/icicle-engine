namespace Icicle.Gpu;

public interface IAnchoredFeature
{
    string Id { get; }
    IReadOnlyList<string>? Before { get; }
    IReadOnlyList<string>? After { get; }
}

public static class FeatureOrder
{
    /// <summary>
    /// Orders features by their before/after anchors, breaking ties by registration order.
    /// Anchors targeting unregistered ids are ignored.
    /// </summary>
    public static List<T> Sort<T>(IReadOnlyList<T> features) where T : IAnchoredFeature
    {
        var count = features.Count;
        var index = new Dictionary<string, int>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            if (!index.TryAdd(features[i].Id, i))
            {
                throw new InvalidOperationException($"Render Feature \"{features[i].Id}\" is registered twice");
            }
        }

        var predecessors = new HashSet<int>[count];
        for (var i = 0; i < count; i++)
        {
            predecessors[i] = [];
        }

        for (var i = 0; i < count; i++)
        {
            var feature = features[i];
            if (feature.After is { } after)
            {
                for (var a = 0; a < after.Count; a++)
                {
                    if (index.TryGetValue(after[a], out var j))
                    {
                        predecessors[i].Add(j);
                    }
                }
            }
            if (feature.Before is { } before)
            {
                for (var b = 0; b < before.Count; b++)
                {
                    if (index.TryGetValue(before[b], out var j))
                    {
                        predecessors[j].Add(i);
                    }
                }
            }
        }

        var done = new bool[count];
        var ordered = new List<T>(count);
        while (ordered.Count < count)
        {
            var next = -1;
            for (var i = 0; i < count; i++)
            {
                if (done[i]) continue;
                var ready = true;
                foreach (var pred in predecessors[i])
                {
                    if (!done[pred])
                    {
                        ready = false;
                        break;
                    }
                }
                if (ready)
                {
                    next = i;
                    break;
                }
            }

            if (next < 0)
            {
                var stuck = new List<string>();
                for (var i = 0; i < count; i++)
                {
                    if (!done[i]) stuck.Add($"\"{features[i].Id}\"");
                }
                throw new InvalidOperationException(
                    $"Render Features {string.Join(", ", stuck)} have cyclic before/after anchors");
            }

            done[next] = true;
            ordered.Add(features[next]);
        }

        return ordered;
    }
}
