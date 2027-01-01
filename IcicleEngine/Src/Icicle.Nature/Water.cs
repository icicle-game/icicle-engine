using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Icicle.Core;
using Icicle.Render;

namespace Icicle.Nature;

/// <summary>Fills the box of its Volume with water that has waves on top. Rigid Bodies float in it and characters swim. The box lies level: it may only be turned around Y. Where two overlap, the higher surface counts. A PostProcess or a FogVolume on the same Entity is what it looks like from under the waves.</summary>
[IcicleComponent("icicle.Water", Icon = "force-field", IconRank = 40, Track = true, Requires = [typeof(Volume), typeof(InheritedVisibility)])]
public partial struct Water
{
    /// <summary>From the deepest trough to the highest crest of all waves together; 0 is a still pond.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float WaveHeight = 0.2f;

    /// <summary>Length of the longest waves; the others are shorter.</summary>
    [IcicleField(Min = 0.1, Unit = "m")]
    public float WaveLength = 10f;

    /// <summary>Where the waves run, as an Entity that is turned that far around Y looks: 0 is along -Z.</summary>
    [IcicleField(Unit = "rad")]
    public float WaveHeading;

    /// <summary>The current along X and Z. It takes ripples, foam, bodies and characters with it.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector2 Flow;

    /// <summary>What deep water looks like in white light.</summary>
    [IcicleField(Color = true)]
    public Vector3 Color = new(0.012f, 0.055f, 0.06f);

    /// <summary>How deep one looks into it: from this deep about a third of the light comes back.</summary>
    [IcicleField(Min = 0.01, Unit = "m")]
    public float Clarity = 8f;

    /// <summary>How deep the water may be to foam at a shore; 0 is no foam.</summary>
    [IcicleField(Min = 0, Unit = "m")]
    public float Foam = 0.4f;

    /// <summary>How many meters <paramref name="position"/> is under water now, with the waves as they stand; 0 where no Water is.</summary>
    public static float DepthAt(World world, Vector3 position)
    {
        ArgumentNullException.ThrowIfNull(world);
        var waters = WaterBody.Collect(world, now: true);
        return WaterBody.TrySurface(waters, position, world.Resource<TimeData>().Elapsed, out var surface, out _) ? MathF.Max(0f, surface - position.Y) : 0f;
    }
}

/// <summary>The waves of a <see cref="Water"/>, for the shader and the simulation alike.</summary>
internal readonly struct WaterWaves
{
    public const int Count = 8;

    // How much shorter each wave is than the one before, and how far it turns from the heading. Neither repeats, and long waves keep together.
    private const float Shorter = 0.62f;
    private static readonly float[] Turned = [0f, 0.42f, -0.55f, 0.95f, -1.2f, 1.6f, -1.95f, 2.5f];

    // Crests are bent sideways and run ahead in places, by up to Bend of a wave's phase, or the sea would look woven from above.
    public const float Bend = 1.4f;
    public const float Across = 0.17f;
    public const float Along = 0.05f;
    public const float Apart = 2.1f;

    // One lane for each wave: the way along X and Z times the wave number, half the height from trough to crest, the phase in a second.
    private readonly Vector256<float> _x, _z, _height, _speed;

    public WaterWaves(in Water water)
    {
        // The waves are as high as they are long, all together as the Water says.
        var together = (1f - SimMath.Pow(Shorter, Count)) / (1f - Shorter);
        var share = 1f;
        for (var i = 0; i < Count; i++, share *= Shorter)
        {
            var number = 2f * MathF.PI / (water.WaveLength * share);
            var (sin, cos) = SimMath.SinCos(water.WaveHeading + Turned[i]);
            _x = _x.WithElement(i, -sin * number);
            _z = _z.WithElement(i, -cos * number);
            _height = _height.WithElement(i, 0.5f * water.WaveHeight * share / together);
            _speed = _speed.WithElement(i, MathF.Sqrt(9.81f * number));
        }
    }

    /// <summary>One wave for the shader: the way along X and Z times the wave number, half the height from trough to crest, and the phase in a second.</summary>
    public Vector4 this[int wave] => new(_x[wave], _z[wave], _height[wave], _speed[wave]);

    /// <summary>How far the surface stands above the calm one: sharp crests and flat troughs, 0 on average.</summary>
    public float HeightAt(float x, float z, float time)
    {
        if (_height[0] == 0f) return 0f;
        var bend = Sine(x * (Along * _x - Across * _z) + z * (Along * _z + Across * _x) + Apart * Vector256<float>.Indices);
        var s = 0.5f * Sine(x * _x + z * _z + Bend * bend - _speed * time) + Vector256.Create(0.5f);
        return Vector256.Sum(_height * (2f * s * s - Vector256.Create(0.75f)));
    }

    /// <summary>All eight sines at once, the same on every machine; right to 4e-6, which is a hundredth of a millimeter in a wave of 3 m.</summary>
    private static Vector256<float> Sine(Vector256<float> angle)
    {
        var turns = angle * (0.5f / MathF.PI);
        turns -= Vector256.Floor(turns + Vector256.Create(0.5f));
        // The half of the turn that is left has its quarters mirrored onto the first one.
        var size = Vector256.Abs(turns);
        var x = Vector256.Min(size, Vector256.Create(0.5f) - size) * MathF.Tau;
        var z = x * x;
        var sine = x * (Vector256<float>.One + z * (Vector256.Create(-1f / 6f) + z * (Vector256.Create(1f / 120f) + z * (Vector256.Create(-1f / 5040f) + z * (1f / 362880f)))));
        return Vector256.CopySign(sine, turns);
    }
}

/// <summary>A <see cref="Water"/> where it is: a level box with waves on top.</summary>
internal readonly struct WaterBody
{
    public required Entity Entity { get; init; }
    public required Water Water { get; init; }
    public required WaterWaves Waves { get; init; }
    /// <summary>The middle of the calm surface.</summary>
    public required Vector3 Center { get; init; }
    /// <summary>Half the length along the box's own X and Z.</summary>
    public required Vector2 Half { get; init; }
    /// <summary>The way of the box's own X, along X and Z.</summary>
    public required Vector2 Along { get; init; }
    public required float Floor { get; init; }
    /// <summary>Whether it reaches everywhere.</summary>
    public required bool IsSea { get; init; }
    public required bool IsShown { get; init; }

    private static readonly QuerySpec Spec = new(
    [
        QueryTerm.Read(Water.Definition),
        QueryTerm.Read(Volume.Definition),
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ]);

    /// <summary>The Waters that are switched on and can be water; those that cannot go to <paramref name="refused"/> with the reason.</summary>
    /// <param name="now">Where they are now, for the simulation and questions between Steps; otherwise where the picture has them.</param>
    public static List<WaterBody> Collect(World world, bool now, Dictionary<Entity, string>? refused = null)
    {
        var hidden = world.FindObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        bool Read(Chunk chunk, int row, out (Water, bool) data)
        {
            chunk.TryGetColumn(Water.Definition, out var waters);
            chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visible);
            data = (waters.Get<Water>(row), VisibilityComponents.Drawn(visible, row, hidden, chunk.Entities[row]));
            return true;
        }
        var bodies = new List<WaterBody>();
        foreach (var placed in VolumeMath.Collect<(Water, bool)>(world.Query(Spec), Read, now))
        {
            if (Of(placed, out var body) is not { } reason) bodies.Add(body);
            else if (refused is not null) refused[placed.Entity] = reason;
        }
        return bodies;
    }

    private static string? Of(PlacedVolume<(Water Water, bool IsShown)> placed, out WaterBody body)
    {
        body = default;
        if (placed.Volume.Shape != VolumeShape.Box) return $"its Volume is no box but a {placed.Volume.Shape.ToString().ToLowerInvariant()}";
        var m = placed.Matrix;
        var (x, y, z) = (new Vector3(m[0], m[4], m[8]), new Vector3(m[1], m[5], m[9]), new Vector3(m[2], m[6], m[10]));
        var scale = new Vector3(x.Length(), y.Length(), z.Length());
        if (scale.X < 1e-6f || scale.Y < 1e-6f || scale.Z < 1e-6f) return "it is scaled to nothing";
        if (y.Y / scale.Y < 0.99999f) return "it is tilted, and water lies level";
        var half = Vector3.Max(placed.Volume.HalfExtents, Vector3.Zero) * scale;
        var water = placed.Data.Water;
        if (!(water.WaveLength > 0f)) return "its waveLength is not above 0";
        body = new WaterBody
        {
            Entity = placed.Entity,
            Water = water,
            Waves = new(water),
            Center = new(m[3], m[7] + half.Y, m[11]),
            Half = new(half.X, half.Z),
            Along = new Vector2(x.X, x.Z) / scale.X,
            Floor = m[7] - half.Y,
            IsSea = placed.Volume.IsUnbound,
            IsShown = placed.Data.IsShown,
        };
        return null;
    }

    /// <summary>A place along X and Z, seen from the middle of the box along its own axes.</summary>
    public Vector2 Local(float x, float z)
    {
        var from = new Vector2(x - Center.X, z - Center.Z);
        return new(Vector2.Dot(from, Along), Vector2.Dot(from, new(-Along.Y, Along.X)));
    }

    /// <summary>Whether a point is over the floor and between the sides, below the surface or above it.</summary>
    public bool Holds(Vector3 point)
    {
        if (IsSea) return true;
        if (point.Y < Floor) return false;
        var local = Vector2.Abs(Local(point.X, point.Z));
        return local.X <= Half.X && local.Y <= Half.Y;
    }

    /// <summary>The Volume of a Water as a camera is in it: up to the waves in front of it. A sea is as deep and wide as one can see.</summary>
    public static (Volume Volume, float[] Matrix)? AtCamera(World world, Entity entity, Volume volume, Vector3 camera)
    {
        if (!world.Has(entity, Water.Definition)) return null;
        const float Sight = 5000f;
        foreach (var body in Collect(world, now: false))
        {
            if (body.Entity != entity) continue;
            var top = body.SurfaceAt(camera.X, camera.Z, world.Resource<TimeData>().Elapsed);
            var floor = body.IsSea ? MathF.Min(top, camera.Y) - Sight : MathF.Min(body.Floor, top);
            var (half, middle, along) = body.IsSea ? (new(Sight), new Vector2(camera.X, camera.Z), Vector2.UnitX) : (body.Half, new Vector2(body.Center.X, body.Center.Z), body.Along);
            return (
                volume with { HalfExtents = new(half.X, (top - floor) / 2f, half.Y), Flags = VolumeFlags.Enabled },
                [along.X, 0f, -along.Y, middle.X, 0f, 1f, 0f, (top + floor) / 2f, along.Y, 0f, along.X, middle.Y]);
        }
        return null;
    }

    /// <summary>Whether it looks the same and is at the same place.</summary>
    public bool IsLike(in WaterBody other)
    {
        var (mine, its) = (Water, other.Water);
        return (Center, Half, Along, IsSea) == (other.Center, other.Half, other.Along, other.IsSea) &&
            MemoryMarshal.AsBytes(new ReadOnlySpan<Water>(in mine)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<Water>(in its)));
    }

    public float SurfaceAt(float x, float z, float time) => Center.Y + Waves.HeightAt(x, z, time);

    /// <summary>The highest surface over or under a point, and the current of that Water; false where no Water is.</summary>
    public static bool TrySurface(List<WaterBody> waters, Vector3 point, float time, out float surface, out Vector2 flow)
    {
        (surface, flow) = (float.NegativeInfinity, default);
        foreach (ref readonly var body in CollectionsMarshal.AsSpan(waters))
        {
            if (!body.Holds(point) || body.SurfaceAt(point.X, point.Z, time) is var height && height <= surface) continue;
            (surface, flow) = (height, body.Water.Flow);
        }
        return surface != float.NegativeInfinity;
    }
}
