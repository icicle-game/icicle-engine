using System.Numerics;
using Icicle.Audio;
using Icicle.Core;

namespace Icicle.Physics;

/// <summary>Which Colliders muffle the Spatial sounds behind them.</summary>
[IcicleResource("icicle.SoundOcclusion")]
public partial struct SoundOcclusion
{
    /// <summary>Bits of the Layers of the Colliders that muffle a sound. Without the Layer of the characters, one that walks past does not. Sensors never do.</summary>
    public uint LayerMask = PhysicsConstants.AllLayers;
}

/// <summary>
/// Lets Colliders muffle sound: rays find how much of the way from a source to the ears is free. An <see cref="AudioVolume"/> with
/// walls does the same for one room, for less and without physics.
/// </summary>
public static class SoundOcclusionPlugin
{
    /// <summary>For an App that has both sound and Physics.</summary>
    public static PluginDefinition Plugin { get; } = new(
        "icicle.soundOcclusion",
        icon: "collider",
        requires: [AudioPlugin.Instance, PhysicsPlugin.Instance],
        register: [SoundOcclusion.Definition],
        startSync: static (ctx, _) => ctx.World.Resource<AudioRuntime>().Obstacles = new Colliders(ctx.World));

    private sealed class Colliders(World world) : ISoundObstacles
    {
        /// <summary>Meters that a sound may be inside a Collider and still count as on its surface: bodies that meet are a little inside each other.</summary>
        private const float Skin = 0.05f;

        private readonly List<Entity> _exclude = [];

        public bool Blocks(Vector3 from, Vector3 to, Entity ears, Entity source)
        {
            var way = to - from;
            var length = way.Length();
            if (length < 1e-3f) return false;
            _exclude.Clear();
            AddWithParents(ears);
            AddWithParents(source);
            var filter = new PhysicsQueryFilter(world.Resource<SoundOcclusion>().LayerMask, _exclude, IncludeSensors: false);
            // Of a step on the floor, or a hit on a wall, the floor and the wall keep nothing away.
            return world.Resource<PhysicsQueries>().Raycast(from, way / length, length, filter) is { } hit && Vector3.Dot(hit.Point - to, hit.Normal) > Skin;
        }

        private void AddWithParents(Entity entity)
        {
            while (!entity.IsNone && !_exclude.Contains(entity))
            {
                _exclude.Add(entity);
                entity = world.TryGet(entity, CoreComponents.ChildOf, out var child) ? child.Parent : Entity.None;
            }
        }
    }
}
