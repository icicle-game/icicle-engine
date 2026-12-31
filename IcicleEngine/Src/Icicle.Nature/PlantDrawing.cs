using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Pools;
using Icicle.Render.VisibilityBuffer;

namespace Icicle.Nature;

/// <summary>
/// Draws the plants without a trunk of one GPU session, in patches around each camera. They are no Entities: how many there are depends on the
/// cameras, which must not change the World.
/// </summary>
internal sealed class PlantDrawing(MeshExtractTarget target) : IResource<PlantDrawing>
{
    public static ResourceDefinition<PlantDrawing> Definition { get; } = ResourceDefinition.DefineObject<PlantDrawing>("icicle.plants.drawing", state: false);

    // Entities the World makes have keys without the first bit, and the surfaces of water one without the second.
    private const ulong FirstKey = 3UL << 62;
    private const int PlantsInAPatch = 1024;
    /// <summary>The Instance Pool of the smallest device holds a million, and all that is no plant needs room in it too.</summary>
    private const int MostPlants = 750_000;
    /// <summary>How many patches are filled in a frame where they come into sight, and that is far away, when plants are thin there.</summary>
    private const int PatchesInAFrame = 2;
    /// <summary>The share of the range within which no patch may be missing for a frame.</summary>
    private const float Near = 0.75f;
    /// <summary>The first plants of a kind vanish at this share of its range, the last at the end of it.</summary>
    private const float ThinsFrom = 0.25f;

    /// <summary>A kind of plants on one ground, and what the patches it has are filled with.</summary>
    private sealed class Drawn
    {
        public PlantedGround Of;
        public PlantKind Kind = null!;
        public ResolvedMesh? Mesh;
        public int Meters;
        /// <summary>The range of the kind, or less where there are too many.</summary>
        public float Range;
        public readonly Dictionary<(int X, int Z), ulong> Patches = [];
    }

    private readonly Dictionary<(Entity Ground, int Kind), Drawn> _drawn = [];
    private readonly List<Plant> _plants = [];
    private readonly List<(float Away, int X, int Z)> _missing = [];
    private readonly HashSet<(int, int)> _near = [];
    private readonly float[] _world = new float[12];
    private ulong _keys = FirstKey;
    private PlantKind? _told;

    public void Show(World world, IReadOnlyList<PlantedGround> grounds, IReadOnlyList<CameraView> views, SystemLogger log)
    {
        var assets = world.Resource<AssetStore>();
        var eyes = views.Where(static view => view.Path.Id is ForwardPlusRenderer.PathId or VisibilityBufferRenderer.PathId)
            .Select(static view => new Vector3(view.Transform[3], view.Transform[7], view.Transform[11])).ToArray();
        var kinds = new List<(PlantedGround Ground, int Number, ResolvedMesh Mesh)>();
        foreach (var ground in grounds)
        {
            if (!ground.IsShown) continue;
            for (var number = 0; number < ground.Plants.Kinds.Count; number++)
            {
                var kind = ground.Plants.Kinds[number];
                if (kind.Trunk is not null) continue;
                var (mesh, material) = PlantShapes.Load(assets, kind);
                if (mesh == 0u || target.Resolve(mesh, material) is not { } resolved) continue;
                kinds.Add((ground, number, resolved));
            }
        }
        var share = ShareOfRange(kinds, eyes, log);
        var seen = new HashSet<(Entity, int)>();
        foreach (var (ground, number, mesh) in kinds)
        {
            seen.Add((ground.Entity, number));
            if (!_drawn.TryGetValue((ground.Entity, number), out var drawn)) drawn = _drawn[(ground.Entity, number)] = new();
            Show(drawn, ground, number, mesh, ground.Plants.Kinds[number].Range * share, eyes);
        }
        foreach (var (place, drawn) in _drawn)
        {
            if (seen.Contains(place)) continue;
            Clear(drawn);
            _drawn.Remove(place);
        }
    }

    /// <summary>How much of its range every kind is seen in, so that there is room for all of them: 1 unless an author asks for very many.</summary>
    private float ShareOfRange(List<(PlantedGround Ground, int Number, ResolvedMesh Mesh)> kinds, Vector3[] eyes, SystemLogger log)
    {
        float Count((PlantedGround Ground, int Number, ResolvedMesh Mesh) one, float share)
        {
            var (kind, half, area) = (one.Ground.Plants.Kinds[one.Number], one.Ground.Ground.Size / 2, 0f);
            var reach = kind.Range * share + MetersOf(kind);
            foreach (var eye in eyes)
            {
                float Along(float at) => MathF.Max(MathF.Min(at + reach, half) - MathF.Max(at - reach, -half), 0f);
                area += MathF.Min(MathF.PI * reach * reach, Along(eye.X - one.Ground.At.X) * Along(eye.Z - one.Ground.At.Z));
            }
            return MathF.Min(area, one.Ground.Plants.AreaOf(one.Number)) * kind.PerSquareMeter * one.Mesh.Mesh.Sections.Count;
        }

        var share = 1f;
        // In few steps, for all patches are made anew when it is another.
        while (share > 0.001f && kinds.Sum(one => Count(one, share)) > MostPlants) share *= 0.875f;
        var most = share == 1f ? null : kinds.Select(one => (Kind: one.Ground.Plants.Kinds[one.Number], Count: Count(one, 1f))).MaxBy(static one => one.Count).Kind;
        if (most is not null && _told != most)
            log.Warn(string.Create(CultureInfo.InvariantCulture, $"There are more plants around the cameras than the {MostPlants} there is room for, so none is seen farther than {share:P0} of its range. Most are \"{most.Name}\", {most.PerSquareMeter:0.####} in a square meter up to {most.Range:0.#} m away: take fewer or a shorter range."));
        _told = most;
        return share;
    }

    /// <summary>How long and wide the patches of a kind are.</summary>
    private static int MetersOf(PlantKind kind)
    {
        var meters = 64;
        while (meters > 4 && meters * meters * kind.PerSquareMeter > PlantsInAPatch) meters /= 2;
        return meters;
    }

    private void Clear(Drawn drawn)
    {
        foreach (var key in drawn.Patches.Values) target.Instances.Free(key);
        drawn.Patches.Clear();
    }

    private void Show(Drawn drawn, PlantedGround ground, int number, ResolvedMesh mesh, float range, Vector3[] eyes)
    {
        var (kind, before) = (ground.Plants.Kinds[number], drawn.Of);
        var isLike = drawn.Mesh is { } old && drawn.Kind == kind && drawn.Range == range && before.At == ground.At && ReferenceEquals(old.Mesh, mesh.Mesh) && old.Materials.AsSpan().SequenceEqual(mesh.Materials);
        if (!isLike)
        {
            Clear(drawn);
            (drawn.Kind, drawn.Mesh, drawn.Range, drawn.Meters) = (kind, mesh, range, MetersOf(kind));
        }
        drawn.Of = ground;
        if (isLike && !(ReferenceEquals(before.Plants, ground.Plants) && ReferenceEquals(before.Ground, ground.Ground)))
        {
            foreach (var (x, z) in drawn.Patches.Keys.ToArray())
            {
                if (!ground.StandsAsIn(before, number, x * drawn.Meters, z * drawn.Meters, drawn.Meters)) Fill(drawn, number, x, z);
            }
        }

        // A patch stays a little longer than it has to, or a camera on the border would have it made again and again.
        var (meters, half) = (drawn.Meters, ground.Ground.Size / 2);
        float Away(Vector3 eye, int x, int z) => Vector2.Distance(new(eye.X - ground.At.X, eye.Z - ground.At.Z), Vector2.Clamp(new(eye.X - ground.At.X, eye.Z - ground.At.Z), new Vector2(x, z) * meters, new Vector2(x + 1, z + 1) * meters));
        foreach (var ((x, z), key) in drawn.Patches)
        {
            if (Array.Exists(eyes, eye => Away(eye, x, z) < range + meters)) continue;
            target.Instances.Free(key);
            drawn.Patches.Remove((x, z));
        }
        _missing.Clear();
        _near.Clear();
        foreach (var eye in eyes)
        {
            var (atX, atZ) = (eye.X - ground.At.X, eye.Z - ground.At.Z);
            for (var z = FirstOf(atZ - range); z * meters < MathF.Min(atZ + range, half); z++)
            for (var x = FirstOf(atX - range); x * meters < MathF.Min(atX + range, half); x++)
            {
                if (!drawn.Patches.ContainsKey((x, z)) && Away(eye, x, z) is var away && away < range && _near.Add((x, z))) _missing.Add((away, x, z));
            }
        }
        if (_missing.Count == 0) return;
        _missing.Sort();
        for (var i = 0; i < _missing.Count && (i < PatchesInAFrame || _missing[i].Away < Near * range); i++) Fill(drawn, number, _missing[i].X, _missing[i].Z);

        int FirstOf(float edge) => (int)MathF.Floor(MathF.Max(edge, -half) / meters);
    }

    private void Fill(Drawn drawn, int number, int x, int z)
    {
        var (instances, ground, kind, mesh) = (target.Instances, drawn.Of, drawn.Kind, drawn.Mesh!);
        _plants.Clear();
        PlantScatter.Fill(ground.Ground, ground.Plants, number, x * drawn.Meters, z * drawn.Meters, drawn.Meters, _plants);
        var sections = mesh.Mesh.Sections;
        var count = _plants.Count * sections.Count;
        var key = drawn.Patches.GetValueOrDefault((x, z));
        if (key == 0UL || (instances.SlotsOf(key)?.Count ?? 0) != count)
        {
            if (key != 0UL) instances.Free(key);
            drawn.Patches[(x, z)] = key = ++_keys;
            if (count > 0) instances.Allocate(key, count);
        }
        if (count == 0) return;
        var slot = instances.SlotsOf(key)!.Value.First;
        foreach (ref readonly var plant in CollectionsMarshal.AsSpan(_plants))
        {
            var turn = Matrix4x4.CreateFromQuaternion(plant.Turn);
            var (at, size) = (ground.At + plant.At, plant.Size);
            (_world[0], _world[1], _world[2], _world[3]) = (turn.M11 * size, turn.M21 * size, turn.M31 * size, at.X);
            (_world[4], _world[5], _world[6], _world[7]) = (turn.M12 * size, turn.M22 * size, turn.M32 * size, at.Y);
            (_world[8], _world[9], _world[10], _world[11]) = (turn.M13 * size, turn.M23 * size, turn.M33 * size, at.Z);
            for (var s = 0; s < sections.Count; s++)
            {
                instances.Write(slot++, new InstanceRecord
                {
                    World = _world,
                    Bounds = mesh.Mesh.Bounds,
                    FirstCluster = (uint)sections[s].FirstCluster,
                    ClusterCount = (uint)sections[s].ClusterCount,
                    LeafClusterCount = (uint)sections[s].LeafClusterCount,
                    Material = s < mesh.Materials.Length ? mesh.Materials[s] : 0u,
                    Flags = InstancePool.FlagWithoutDecals | (kind.CastsShadow ? 0u : InstancePool.FlagWithoutShadow),
                    DeformVertexBase = (uint)mesh.Mesh.VertexBase,
                    StaticVertexBase = (uint)mesh.Mesh.StaticVertexBase,
                    PageBase = mesh.Mesh.PageBase is { } page ? (uint)page : GeometryPool.NoStreamingPageBase,
                    Vanish = drawn.Range * (1f - (1f - ThinsFrom) * plant.Rank),
                });
            }
        }
    }
}
