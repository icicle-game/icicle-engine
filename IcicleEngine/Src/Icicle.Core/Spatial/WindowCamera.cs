using System.Runtime.InteropServices;
using System.Text;

namespace Icicle.Core;

/// <summary>What the <c>path</c> of a Camera names. The renderer has them, and Core knows of one only this.</summary>
internal interface ICameraPath : IIdentified
{
    /// <summary>Of the Cameras of a player, one with the lowest shows the Scene: 0 for 3D, then 2D, then an interface.</summary>
    int Rank { get; }
}

/// <summary>
/// The Camera that the player looks through, for what is to be there when a Game names nothing else: the ears, the picture of a
/// Cutscene, and the middle of World Streaming. The renderer defines it and Core does not know the renderer, so it is found by its name.
/// </summary>
public static class WindowCamera
{
    /// <summary>
    /// Of the Cameras that draw to the window, the one that shows the Scene: one in 3D before one in 2D, and one that draws an
    /// interface only when there is no other; then the lowest <c>order</c>, and on a tie the lowest Entity. False without the renderer
    /// or such a Camera.
    /// </summary>
    /// <param name="player">The number of the player whose Cameras count, beside those for all. Null for what has to come out the same on every machine: there each counts.</param>
    public static bool TryFind(Hierarchy hierarchy, uint? player, out Entity camera)
    {
        ArgumentNullException.ThrowIfNull(hierarchy);
        var world = (World)hierarchy;
        camera = Entity.None;
        if (world.Registry.GetEntry(ComponentDefinition.Kind, "icicle.Camera") is not { Enabled: true, Value: var component }) return false;

        var target = component.Schema.Column<uint>("target");
        var order = component.Schema.Column<int>("order");
        var of = component.Schema.Column<uint>("player");
        var path = component.Schema.GetField("path");
        var targets = component.Schema.GetField("target").Field.EnumNames!;
        var paths = PathsOf(world.Registry);
        var first = (Rank: int.MaxValue, Order: int.MaxValue, Raw: ulong.MaxValue);
        foreach (var arch in world.Archetypes)
        {
            if (!arch.TryGetSlot(component, out var slot)) continue;
            foreach (var chunk in arch.Chunks)
            {
                var cameras = chunk.GetColumn(slot);
                for (var row = 0; row < chunk.Length; row++)
                {
                    if (targets[(int)cameras.Get(target, row)] != "window" || (player is { } seen && cameras.Get(of, row) is not 0 and var whose && whose != seen)) continue;
                    var at = (RankOf(cameras.RowWords(row).Slice(path.WordOffset, path.Field.Size / 4), path.Field.Mask, paths), cameras.Get(order, row), chunk.Entities[row].Raw);
                    if (at.CompareTo(first) < 0) (camera, first) = (chunk.Entities[row], at);
                }
            }
        }
        return camera != Entity.None;
    }

    private static IReadOnlyList<UntypedRegistryEntry> PathsOf(IRegistry registry)
    {
        var kinds = registry.GetKinds();
        for (var i = 0; i < kinds.Count; i++) if (kinds[i].Id == "icicle.renderPath") return registry.GetUntypedEntries(kinds[i]);
        return [];
    }

    private static int RankOf(ReadOnlySpan<uint> path, uint[]? mask, IReadOnlyList<UntypedRegistryEntry> paths)
    {
        Span<uint> words = stackalloc uint[path.Length];
        for (var i = 0; i < path.Length; i++) words[i] = path[i] ^ (mask is null ? 0u : mask[i]);
        var id = MemoryMarshal.AsBytes(words).TrimEnd((byte)0);
        for (var i = 0; i < paths.Count; i++) if (paths[i].Value is ICameraPath known && Ascii.Equals(id, known.Id)) return known.Rank;
        return 0;
    }
}
