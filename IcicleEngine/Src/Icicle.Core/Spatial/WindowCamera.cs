namespace Icicle.Core;

/// <summary>
/// The Camera that the player looks through, for what is to be there when a Game names nothing else: the ears, the picture of a
/// Cutscene, and the middle of World Streaming. The renderer defines it and Core does not know the renderer, so it is found by its name.
/// </summary>
public static class WindowCamera
{
    /// <summary>
    /// Of the Cameras that draw to the window, the one that draws first: the lowest <c>order</c>, and on a tie the lowest Entity.
    /// False without the renderer or such a Camera.
    /// </summary>
    /// <param name="player">Whose Cameras count, beside those for all. Null for what has to come out the same on every machine: there each counts.</param>
    /// <param name="matrix">Its GlobalTransform: a row-major 3x4 matrix.</param>
    public static bool TryFind(Hierarchy hierarchy, LocalPlayer? player, out Entity camera, out ReadOnlySpan<float> matrix)
    {
        ArgumentNullException.ThrowIfNull(hierarchy);
        var world = (World)hierarchy;
        camera = Entity.None;
        matrix = default;
        if (world.Registry.GetEntry(ComponentDefinition.Kind, "icicle.Camera") is not { Enabled: true, Value: var component }) return false;

        var target = component.Schema.Column<uint>("target");
        var order = component.Schema.Column<int>("order");
        var of = component.Schema.Column<uint>("player");
        var targets = component.Schema.GetField("target").Field.EnumNames!;
        var first = int.MaxValue;
        foreach (var arch in world.Archetypes)
        {
            if (!arch.TryGetSlot(component, out var slot)) continue;
            foreach (var chunk in arch.Chunks)
            {
                var cameras = chunk.GetColumn(slot);
                for (var row = 0; row < chunk.Length; row++)
                {
                    if (targets[(int)cameras.Get(target, row)] != "window" || player?.Sees(cameras.Get(of, row)) == false) continue;
                    var (entity, at) = (chunk.Entities[row], cameras.Get(order, row));
                    if (camera != Entity.None && (at > first || (at == first && entity.Raw > camera.Raw))) continue;
                    (camera, first) = (entity, at);
                }
            }
        }
        if (camera == Entity.None) return false;
        matrix = TransformMath.PlacedMatrix(world, camera);
        return true;
    }
}
