using Icicle.Core;

namespace Icicle.Render.Extract;

/// <summary>One frame on the Sprite's texture, held for Duration seconds.</summary>
public readonly record struct SpriteFrame(int Tile, float Duration, string? Event = null, string Payload = "");

public static class SpriteFrames
{
    /// <summary>Converts an atlas sequence to a regular Timeline clip with discrete rectangle keys.</summary>
    public static AnimationClipData Clip(string target, TileSet atlas, IReadOnlyList<SpriteFrame> frames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (frames.Count == 0) throw new ArgumentException("A sprite clip needs at least one frame.", nameof(frames));
        var times = new float[frames.Count];
        var values = new float[checked(frames.Count * 4)];
        var events = new List<AnimationEventData>();
        double elapsed = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (!atlas.Tiles.TryGetValue(frame.Tile, out var tile))
                throw new ArgumentException($"Unknown tile {frame.Tile} at frame {i}.", nameof(frames));
            times[i] = (float)elapsed;
            elapsed += frame.Duration;
            if (!float.IsFinite((float)elapsed) || (float)elapsed <= times[i])
                throw new ArgumentException($"Invalid duration at frame {i}.", nameof(frames));
            tile.Rect.CopyTo(values, i * 4);
            if (frame.Event is { } name) events.Add(new(times[i], name, frame.Payload));
        }
        var id = AnimationCodec.TargetId(target);
        return new AnimationClipData(
            [new(id, "icicle.Sprite.rect", times, values, AnimationInterpolation.Step)], (float)elapsed,
            new Dictionary<uint, string> { [id] = target }, events);
    }
}
