using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core.Protocol;

public sealed record StructuralChangeRecord(
    string Kind,
    Entity Entity,
    string? SceneId,
    IReadOnlyList<string> Components);

public sealed record ChangedComponentsRecord(
    Entity Entity,
    IReadOnlyList<string> Components);

public sealed record WorldChanges(
    string Cursor,
    IReadOnlyList<StructuralChangeRecord> Structural,
    IReadOnlyList<ChangedComponentsRecord> Changed)
{
    public JsonObject ToJson()
    {
        var structArr = new JsonArray();
        foreach (var s in Structural)
        {
            var so = new JsonObject
            {
                ["kind"] = s.Kind,
                ["entity"] = ValueCodec.EncodeEntityId(s.Entity),
                ["components"] = JsonUtil.StringArray(s.Components),
            };
            if (s.SceneId is not null) so["sceneId"] = s.SceneId;
            structArr.Add((JsonNode?)so);
        }
        var chArr = new JsonArray();
        foreach (var c in Changed)
        {
            chArr.Add((JsonNode?)new JsonObject
            {
                ["entity"] = ValueCodec.EncodeEntityId(c.Entity),
                ["components"] = JsonUtil.StringArray(c.Components),
            });
        }
        return new JsonObject
        {
            ["cursor"] = Cursor,
            ["structural"] = structArr,
            ["changed"] = chArr,
        };
    }
}

/// <summary>
/// Lazy cursor-indexed World Change Feed backed by <see cref="World.Observe"/> and chunk change ticks.
/// Retains the newest <see cref="Capacity"/> (20,000) structural records; cursor format is <c>"&lt;seq&gt;.&lt;tick&gt;"</c>.
/// </summary>
public sealed partial class ChangeFeed
{
    public const int Capacity = 20_000;

    [GeneratedRegex(@"^(\d+)\.(\d+)$")]
    private static partial Regex CursorRegex();

    private static readonly ConditionalWeakTable<World, ChangeFeed> Feeds = new();

    // World passes immutable archetype/transition arrays or fresh ones, so the list is kept without copying.
    private readonly record struct StoredEntry(
        StructuralChangeKind Kind,
        Entity Entity,
        string? SceneId,
        IReadOnlyList<ComponentDefinition> Components);

    private readonly World _world;
    private readonly RingFeed<StoredEntry> _feed = new(Capacity);

    private ChangeFeed(World world)
    {
        _world = world;
        var previous = world.Observe;
        world.Observe = (kind, entity, components) =>
        {
            previous?.Invoke(kind, entity, components);
            string? sceneId = null;
            if (kind is StructuralChangeKind.Spawn or StructuralChangeKind.Despawn)
            {
                for (var i = 0; i < components.Count; i++)
                {
                    if (!ReferenceEquals(components[i], CoreComponents.SceneId)) continue;
                    sceneId = world.GetObject<string>(entity, CoreComponents.SceneId);
                    break;
                }
            }
            _feed.Push(new StoredEntry(kind, entity, sceneId, components));
        };
    }

    /// <summary>Gets or lazily attaches the <see cref="ChangeFeed"/> for <paramref name="world"/>.</summary>
    public static ChangeFeed For(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        return Feeds.GetValue(world, static w => new ChangeFeed(w));
    }

    public string Cursor => $"{_feed.End.ToString(CultureInfo.InvariantCulture)}.{_world.Tick.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Whether anything was written since <paramref name="since"/>. A tick in which nothing was written is no change.</summary>
    public bool HasChangedSince(string since)
    {
        var (seq, tick) = Parse(since, nameof(since));
        if (seq < _feed.End) return true;
        foreach (var arch in _world.Archetypes)
        {
            foreach (var chunk in arch.Chunks)
            {
                for (var s = 0; s < arch.Components.Count; s++)
                    if (unchecked((int)(chunk.Ticks[s] - tick)) > 0) return true;
            }
        }
        return false;
    }

    private (long Seq, uint Tick) Parse(string since, string path)
    {
        var m = CursorRegex().Match(since ?? string.Empty);
        if (!m.Success ||
            !long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) ||
            !uint.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var tick) ||
            seq > _feed.End)
        {
            throw IcicleError.InvalidParams(
                path,
                "is not a cursor of this App's Change Feed",
                hint: "Call world.changes without since to get a cursor.");
        }
        return (seq, tick);
    }

    /// <summary>Reads structural and chunk-level component writes occurring since <paramref name="since"/>.</summary>
    public WorldChanges Read(
        string since,
        IReadOnlyCollection<ComponentDefinition>? filter = null,
        string path = "since")
    {
        var (fromSeq, fromTick) = Parse(since, path);
        if (fromSeq < _feed.Start)
        {
            throw IcicleError.InvalidParams(
                path,
                "is older than the changes kept",
                hint: "Read the World again, then follow it from a new cursor.");
        }

        bool Wanted(ComponentDefinition c) => filter is null || filter.Contains(c);

        var structural = new List<StructuralChangeRecord>();
        var readRes = _feed.ReadSince(fromSeq);
        foreach (var entry in readRes.Records)
        {
            var ids = entry.Components.Where(Wanted).Select(static c => c.Id).ToArray();
            if (ids.Length > 0 || filter is null)
            {
                var wireKind = entry.Kind switch
                {
                    StructuralChangeKind.Spawn => "spawn",
                    StructuralChangeKind.Despawn => "despawn",
                    StructuralChangeKind.Insert => "insert",
                    StructuralChangeKind.Remove => "remove",
                    StructuralChangeKind.Reorder => "reorder",
                    _ => "insert",
                };
                structural.Add(new StructuralChangeRecord(wireKind, entry.Entity, entry.SceneId, ids));
            }
        }

        var changed = new List<ChangedComponentsRecord>();
        foreach (var arch in _world.Archetypes)
        {
            foreach (var chunk in arch.Chunks)
            {
                var ticks = chunk.Ticks;
                List<string>? ids = null;
                for (var s = 0; s < arch.Components.Count; s++)
                {
                    var c = arch.Components[s];
                    if (Wanted(c) && unchecked((int)(ticks[s] - fromTick)) > 0)
                    {
                        ids ??= [];
                        ids.Add(c.Id);
                    }
                }
                if (ids is null) continue;
                var idArr = ids.ToArray();
                foreach (var e in chunk.Entities)
                {
                    changed.Add(new ChangedComponentsRecord(e, idArr));
                }
            }
        }

        return new WorldChanges(Cursor, structural, changed);
    }
}
