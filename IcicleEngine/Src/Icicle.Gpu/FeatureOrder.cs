namespace Icicle.Gpu;

/// <summary>
/// The points of a picture of the Scene, in the order in which it reaches them. What stands at one runs after everything at those before it and
/// before everything at those behind it, whichever Render Path draws the picture.
/// </summary>
public enum ScenePoint
{
    /// <summary>The Render Path draws the shadows and all that nobody sees through.</summary>
    Surfaces,
    /// <summary>The surfaces are shaded, and nothing has changed their color since.</summary>
    AfterSurfaces,
    /// <summary>The Render Path draws outlines on them.</summary>
    Outlines,
    /// <summary>For what lies over all that nobody sees through, such as shade in corners, fog and the sky.</summary>
    BeforeTransparent,
    /// <summary>The Render Path draws glass and water, and others what is see-through too, such as particles.</summary>
    Transparent,
    /// <summary>Everything in the Scene is drawn, in the size in which it is rendered.</summary>
    BeforeUpscale,
    /// <summary>The picture becomes as large as the View.</summary>
    Upscale,
    /// <summary>The picture is as large as the View and still holds light, which has no upper limit.</summary>
    BeforeTonemap,
    /// <summary>The Render Path makes the colors of the screen from the light.</summary>
    Tonemap,
    /// <summary>For what lies over the finished picture.</summary>
    AfterTonemap,
}

public interface IAnchoredFeature
{
    string Id { get; }
    IReadOnlyList<string>? Before { get; }
    IReadOnlyList<string>? After { get; }
    /// <summary>Where in a picture of the Scene it stands; without one only its anchors say when it runs.</summary>
    ScenePoint? Point => null;
}

public static class FeatureOrder
{
    /// <summary>
    /// Orders features by the points at which they stand and by their before/after anchors, breaking ties by registration order.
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
            for (var j = 0; j < count; j++)
            {
                if (features[j].Point < feature.Point) predecessors[i].Add(j);
            }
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
                    $"Render Features {string.Join(", ", stuck)} have before/after anchors that contradict each other or the points at which they stand");
            }

            done[next] = true;
            ordered.Add(features[next]);
        }

        return ordered;
    }
}
