using System.Numerics;
using Icicle.Core;
using Icicle.Physics.Nav;

namespace Icicle.Physics.Tests;

public sealed class NavMeshTests
{
    private static readonly NavBakeParams DefaultParams = new(
        CellSize: 0.25f,
        AgentRadius: 0.35f,
        AgentHeight: 1.8f,
        MaxClimb: 0.45f,
        MaxSlopeRad: 0.7853982f);

    private static void AddQuad(List<float> tris, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        tris.Add(a.X); tris.Add(a.Y); tris.Add(a.Z);
        tris.Add(b.X); tris.Add(b.Y); tris.Add(b.Z);
        tris.Add(c.X); tris.Add(c.Y); tris.Add(c.Z);

        tris.Add(a.X); tris.Add(a.Y); tris.Add(a.Z);
        tris.Add(c.X); tris.Add(c.Y); tris.Add(c.Z);
        tris.Add(d.X); tris.Add(d.Y); tris.Add(d.Z);
    }

    private static void AddBox(List<float> tris, float cx, float cy, float cz, float hx, float hy, float hz)
    {
        var v000 = new Vector3(cx - hx, cy - hy, cz - hz);
        var v100 = new Vector3(cx + hx, cy - hy, cz - hz);
        var v110 = new Vector3(cx + hx, cy + hy, cz - hz);
        var v010 = new Vector3(cx - hx, cy + hy, cz - hz);
        var v001 = new Vector3(cx - hx, cy - hy, cz + hz);
        var v101 = new Vector3(cx + hx, cy - hy, cz + hz);
        var v111 = new Vector3(cx + hx, cy + hy, cz + hz);
        var v011 = new Vector3(cx - hx, cy + hy, cz + hz);

        AddQuad(tris, v010, v011, v111, v110); // +Y
        AddQuad(tris, v000, v100, v101, v001); // -Y
        AddQuad(tris, v100, v110, v111, v101); // +X
        AddQuad(tris, v000, v001, v011, v010); // -X
        AddQuad(tris, v001, v101, v111, v011); // +Z
        AddQuad(tris, v000, v010, v110, v100); // -Z
    }

    [Fact]
    public void Bake_EmptyOrInvalidInput_ReturnsEmptyMesh()
    {
        var empty = NavMeshBaker.Bake([], DefaultParams);
        Assert.Empty(empty.Polys);
        Assert.Equal(0, empty.PortalCount);
        Assert.Null(empty.NearestPoint(0f, 0f, 0f));
        Assert.Empty(empty.FindPath(0f, 0f, 0f, 1f, 0f, 1f));

        var truncated = NavMeshBaker.Bake([0f, 0f, 0f, 1f, 0f, 0f], DefaultParams);
        Assert.Empty(truncated.Polys);

        var trailing = NavMeshBaker.Bake(new float[10], DefaultParams);
        Assert.Empty(trailing.Polys);

        var degenerate = NavMeshBaker.Bake([0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f], DefaultParams);
        Assert.Empty(degenerate.Polys);

        var withNaN = NavMeshBaker.Bake([float.NaN, 0f, 0f, 4f, 0f, 0f, 0f, 0f, 4f], DefaultParams);
        Assert.Empty(withNaN.Polys);

        var withInf = NavMeshBaker.Bake([float.PositiveInfinity, 0f, 0f, 4f, 0f, 0f, 0f, 0f, 4f], DefaultParams);
        Assert.Empty(withInf.Polys);

        var floor = new List<float>();
        AddBox(floor, 0f, -0.5f, 0f, 3f, 0.5f, 3f);

        var badCell = NavMeshBaker.Bake(floor.ToArray(), DefaultParams with { CellSize = 1e-5f });
        Assert.Empty(badCell.Polys);

        var nanParam = NavMeshBaker.Bake(floor.ToArray(), DefaultParams with { MaxSlopeRad = float.NaN });
        Assert.Empty(nanParam.Polys);
    }

    [Fact]
    public void Bake_SingleFlatPlane_MergesIntoSingleQuadAndFindsDirectPath()
    {
        var tris = new List<float>();
        AddBox(tris, 0f, -0.5f, 0f, 4f, 0.5f, 4f);

        var mesh = NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = 0.5f, AgentRadius = 0.25f });

        Assert.Single(mesh.Polys);
        Assert.Equal(0, mesh.PortalCount);

        var poly = mesh.Polys[0];
        Assert.Equal(0f, poly.Y, precision: 3);
        Assert.True(poly.MaxX > poly.MinX);
        Assert.True(poly.MaxZ > poly.MinZ);

        var near = mesh.NearestPoint(1.25f, 3.0f, -0.75f);
        Assert.NotNull(near);
        Assert.Equal(0, near.Value.PolyIndex);
        Assert.Equal(1.25f, near.Value.X, precision: 3);
        Assert.Equal(0f, near.Value.Y, precision: 3);
        Assert.Equal(-0.75f, near.Value.Z, precision: 3);

        var path = mesh.FindPath(-2f, 0f, -1f, 2f, 0f, 1.5f);
        Assert.Equal(2, path.Length);
        Assert.Equal(new Vector3(-2f, 0f, -1f), path[0]);
        Assert.Equal(new Vector3(2f, 0f, 1.5f), path[1]);
    }

    [Fact]
    public void AGroundOf256MetersIsWalkableInEveryCorner()
    {
        var tris = new List<float>();
        AddBox(tris, 0f, -0.5f, 0f, 128f, 0.5f, 128f);
        AddBox(tris, 0f, 1f, 0f, 1f, 1f, 1f);

        var mesh = NavMeshBaker.Bake(tris.ToArray(), DefaultParams);

        foreach (var (x, z) in new[] { (-126f, -126f), (126f, -126f), (-126f, 126f), (126f, 126f) })
        {
            var near = Assert.NotNull(mesh.NearestPoint(x, 0f, z));
            Assert.Equal((x, z), (near.X, near.Z));
        }
        Assert.Equal(new Vector3(126f, 0f, 126f), mesh.FindPath(-126f, 0f, -126f, 126f, 0f, 126f)[^1]);
    }

    /// <summary>Cutting the rest off would leave agents standing where nobody can see why.</summary>
    [Theory]
    [InlineData(0.25f, "The ground is 1000 x 80 m, and a NavMesh has at most 2048 cells to a side, so its cells have to be at least 0.49 m. A NavBoundsVolume around the part that agents walk in allows smaller ones.")]
    [InlineData(0.49f, null)]
    public void AGroundWithTooManyCellsIsRefused(float cellSize, string? says)
    {
        var tris = new List<float>();
        AddBox(tris, 0f, -0.5f, 0f, 500f, 0.5f, 40f);

        var error = Record.Exception(() => NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = cellSize }));

        Assert.Equal(says, error?.Message);
    }

    /// <summary>Counted when each polygon was still compared with every other.</summary>
    [Fact]
    public void ThePolygonsOfAHillHaveAllTheirNeighbours()
    {
        var hill = new TerrainField(128).Raise(Vector2.Zero, 30f, 9f);
        var tris = new List<float>();
        for (var z = -64; z < 64; z++)
        for (var x = -64; x < 64; x++)
        {
            Vector3 At(int dx, int dz) => new(x + dx, hill[x + dx, z + dz], z + dz);
            AddQuad(tris, At(0, 0), At(0, 1), At(1, 1), At(1, 0));
        }

        var mesh = NavMeshBaker.Bake(tris.ToArray(), DefaultParams);

        Assert.Equal((3857, 10120), (mesh.Polys.Count, mesh.PortalCount));
    }

    private static float PathLengthXz(ReadOnlySpan<Vector3> path)
    {
        float len = 0f;
        for (int i = 1; i < path.Length; i++)
        {
            float dx = path[i].X - path[i - 1].X;
            float dz = path[i].Z - path[i - 1].Z;
            len += MathF.Sqrt(dx * dx + dz * dz);
        }
        return len;
    }

    private static bool SegmentHitsAabbXz(Vector3 a, Vector3 b, float minX, float maxX, float minZ, float maxZ)
    {
        const int steps = 64;
        for (int s = 0; s <= steps; s++)
        {
            float t = s / (float)steps;
            float x = a.X + (b.X - a.X) * t;
            float z = a.Z + (b.Z - a.Z) * t;
            if (x > minX && x < maxX && z > minZ && z < maxZ)
                return true;
        }
        return false;
    }

    [Fact]
    public void FindPath_CentralBarrier_DetoursAroundWallAndRespectsMaxPoints()
    {
        var tris = new List<float>();
        AddBox(tris, 0f, -0.5f, 0f, 5f, 0.5f, 5f);
        AddBox(tris, 0f, 1.0f, 0f, 0.5f, 1.0f, 2.5f);

        var mesh = NavMeshBaker.Bake(
            tris.ToArray(),
            DefaultParams with { CellSize = 0.25f, AgentRadius = 0.3f, AgentHeight = 1.5f, MaxClimb = 0.4f });

        Assert.True(mesh.Polys.Count > 1);
        Assert.True(mesh.PortalCount > 0);

        var path = mesh.FindPath(-3.5f, 0f, 0f, 3.5f, 0f, 0f);
        Assert.True(path.Length >= 3);
        Assert.Contains(path, p => MathF.Abs(p.Z) > 2.4f);
        for (int i = 1; i < path.Length; i++)
            Assert.False(SegmentHitsAabbXz(path[i - 1], path[i], -0.45f, 0.45f, -2.4f, 2.4f));

        Assert.Equal(2, mesh.FindPath(-3.5f, 0f, 0f, 3.5f, 0f, 0f, maxPoints: 2).Length);
        Assert.Empty(mesh.FindPath(-3.5f, 0f, 0f, 3.5f, 0f, 0f, maxPoints: 0));
        Assert.Empty(mesh.FindPath(-3.5f, 0f, 0f, 3.5f, 0f, 0f, maxPoints: -1));
    }

    private static void AddFlatQuad(List<float> tris, float minX, float maxX, float minZ, float maxZ, float y)
    {
        AddQuad(
            tris,
            new Vector3(minX, y, minZ),
            new Vector3(minX, y, maxZ),
            new Vector3(maxX, y, maxZ),
            new Vector3(maxX, y, minZ));
    }

    [Fact]
    public void FindPath_LShapedCorridor_FunnelPullsStringToInnerCorner()
    {
        var tris = new List<float>();
        // Continuous L-shaped floor surface without internal vertical seams.
        AddFlatQuad(tris, -1f, 7f, -1.5f, 1.5f, 0f);
        AddFlatQuad(tris, 4f, 7f, 1.5f, 7f, 0f);

        // Without erosion the inner corner is a single vertex: SSFA emits [start, (4, 0, 1.5), goal].
        var tight = NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = 0.25f, AgentRadius = 0f });
        var tightPath = tight.FindPath(0f, 0f, 0f, 5.5f, 0f, 6f);
        Assert.Equal(3, tightPath.Length);
        Assert.Equal(4f, tightPath[1].X, precision: 3);
        Assert.Equal(1.5f, tightPath[1].Z, precision: 3);

        // With 1-cell Manhattan erosion the inner corner forms a 2-vertex chamfer around (4, 1.25)-(4.25, 1.5).
        var mesh = NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = 0.25f, AgentRadius = 0.25f });
        Assert.True(mesh.Polys.Count >= 2);
        Assert.True(mesh.PortalCount >= 1);

        var path = mesh.FindPath(0f, 0f, 0f, 5.5f, 0f, 6f);
        Assert.Equal(4, path.Length);
        for (int i = 1; i < path.Length - 1; i++)
        {
            Assert.InRange(path[i].X, 3.9f, 4.3f);
            Assert.InRange(path[i].Z, 1.2f, 1.6f);
        }
        // Strictly shorter than centerline detour (11.5m) or outer-corner path (~11.8m).
        Assert.True(PathLengthXz(path) < 9.5f);
    }

    [Fact]
    public void FindPath_UShapedCorridor_NavigatesBothTurnsCleanly()
    {
        var tris = new List<float>();
        // Continuous U-shaped floor surface with an open central recess.
        AddFlatQuad(tris, -5f, -2f, -1f, 4f, 0f);
        AddFlatQuad(tris, 2f, 5f, -1f, 4f, 0f);
        AddFlatQuad(tris, -5f, 5f, -4f, -1f, 0f);

        // Without erosion SSFA collapses to [start, (-2, 0, -1), (2, 0, -1), goal].
        var tight = NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = 0.25f, AgentRadius = 0f });
        var tightPath = tight.FindPath(-3.5f, 0f, 3f, 3.5f, 0f, 3f);
        Assert.Equal(4, tightPath.Length);
        Assert.Equal(-2f, tightPath[1].X, precision: 3);
        Assert.Equal(-1f, tightPath[1].Z, precision: 3);
        Assert.Equal(2f, tightPath[2].X, precision: 3);
        Assert.Equal(-1f, tightPath[2].Z, precision: 3);

        var mesh = NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = 0.25f, AgentRadius = 0.25f });
        Assert.True(mesh.Polys.Count >= 3);

        var path = mesh.FindPath(-3.5f, 0f, 3f, 3.5f, 0f, 3f);
        Assert.Equal(6, path.Length);
        for (int i = 1; i < path.Length; i++)
            Assert.False(SegmentHitsAabbXz(path[i - 1], path[i], -1.9f, 1.9f, -0.9f, 4f));
        for (int i = 1; i < path.Length - 1; i++)
        {
            Assert.InRange(MathF.Abs(path[i].X), 1.9f, 2.3f);
            Assert.InRange(path[i].Z, -1.3f, -0.9f);
        }
        Assert.True(PathLengthXz(path) < 13.5f);
    }

    [Fact]
    public void FindPath_StraightLineAcrossMultiplePolys_CollapsesToTwoPoints()
    {
        var tris = new List<float>();
        // Plus-shaped floor forces 3 Z-stacked quads; moving straight along Z crosses 2 portals.
        AddFlatQuad(tris, -1f, 1f, -5f, -1f, 0f);
        AddFlatQuad(tris, -4f, 4f, -1f, 1f, 0f);
        AddFlatQuad(tris, -1f, 1f, 1f, 5f, 0f);

        var mesh = NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = 0.5f, AgentRadius = 0f });
        Assert.Equal(3, mesh.Polys.Count);
        Assert.Equal(2, mesh.PortalCount);

        // Plus-shaped floor: greedy merge builds the center Z-strip first, splitting X into 3 quads.
        var startNear = mesh.NearestPoint(-3.5f, 0f, 0f);
        var goalNear = mesh.NearestPoint(3.5f, 0f, 0f);
        Assert.NotNull(startNear);
        Assert.NotNull(goalNear);
        Assert.NotEqual(startNear.Value.PolyIndex, goalNear.Value.PolyIndex);

        var path = mesh.FindPath(-3.5f, 0f, 0f, 3.5f, 0f, 0f);
        Assert.Equal(2, path.Length);
        Assert.Equal(new Vector3(-3.5f, 0f, 0f), path[0]);
        Assert.Equal(new Vector3(3.5f, 0f, 0f), path[1]);
    }

    [Fact]
    public void FindPath_UShapedWallTrap_DetoursOutAndAround()
    {
        var tris = new List<float>();
        // Large floor with a U-shaped wall barrier enclosing the start on +X, +Z, and -Z.
        AddBox(tris, 0f, -0.5f, 0f, 7f, 0.5f, 6f);
        AddBox(tris, 0f, 1f, 0f, 0.4f, 1f, 2.5f);     // back wall between start and goal
        AddBox(tris, -1.75f, 1f, 2.5f, 2.15f, 1f, 0.4f); // north wing
        AddBox(tris, -1.75f, 1f, -2.5f, 2.15f, 1f, 0.4f); // south wing

        var mesh = NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = 0.25f, AgentRadius = 0.25f });
        var path = mesh.FindPath(-2f, 0f, 0f, 3.5f, 0f, 0f);

        Assert.True(path.Length >= 4);
        Assert.Contains(path, p => p.X < -3.5f);
        Assert.Contains(path, p => MathF.Abs(p.Z) > 2.8f);
        for (int i = 1; i < path.Length; i++)
            Assert.False(SegmentHitsAabbXz(path[i - 1], path[i], -0.35f, 0.35f, -2.4f, 2.4f));
    }

    [Fact]
    public void FindPath_DisconnectedIslands_ReturnsEmpty()
    {
        var tris = new List<float>();
        AddBox(tris, -5f, -0.5f, 0f, 2f, 0.5f, 2f);
        AddBox(tris, 5f, -0.5f, 0f, 2f, 0.5f, 2f);

        var mesh = NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = 0.5f, AgentRadius = 0.25f });
        Assert.Equal(2, mesh.Polys.Count);
        Assert.Equal(0, mesh.PortalCount);
        Assert.Empty(mesh.FindPath(-5f, 0f, 0f, 5f, 0f, 0f));
    }

    private static List<float> CreateRamp(float slopeDeg, float runX = 6f, float widthZ = 4f)
    {
        float riseY = runX * MathF.Tan(slopeDeg * MathF.PI / 180f);
        float hz = widthZ * 0.5f;
        var tris = new List<float>();
        AddQuad(
            tris,
            new Vector3(0f, 0f, -hz),
            new Vector3(0f, 0f, hz),
            new Vector3(runX, riseY, hz),
            new Vector3(runX, riseY, -hz));
        return tris;
    }

    [Fact]
    public void Bake_SlopeFiltering_RejectsSurfacesAboveMaxSlopeAndDownwardNormals()
    {
        var parameters = DefaultParams with { CellSize = 0.25f, AgentRadius = 0.25f, MaxSlopeRad = MathF.PI / 4f };

        var gentle = NavMeshBaker.Bake(CreateRamp(30f).ToArray(), parameters);
        Assert.NotEmpty(gentle.Polys);
        var path = gentle.FindPath(1f, 0.5f, 0f, 5f, 2.9f, 0f);
        Assert.True(path.Length >= 2);
        Assert.True(path[^1].Y > path[0].Y + 1.5f);

        var steep = NavMeshBaker.Bake(CreateRamp(60f).ToArray(), parameters);
        Assert.Empty(steep.Polys);

        // Inverted (downward-facing -Y) quad must never be walkable.
        var flipped = new List<float>();
        AddQuad(
            flipped,
            new Vector3(-3f, 0f, -3f),
            new Vector3(3f, 0f, -3f),
            new Vector3(3f, 0f, 3f),
            new Vector3(-3f, 0f, 3f));
        Assert.Empty(NavMeshBaker.Bake(flipped.ToArray(), parameters).Polys);
    }

    [Fact]
    public void Bake_StepClimb_RespectsMaxClimbBoundary()
    {
        static NavMesh BakeStep(float stepHeight, float maxClimb)
        {
            var tris = new List<float>();
            AddFlatQuad(tris, -4f, 0f, -2f, 2f, 0f);
            AddFlatQuad(tris, 0f, 4f, -2f, 2f, stepHeight);
            return NavMeshBaker.Bake(
                tris.ToArray(),
                DefaultParams with { CellSize = 0.25f, AgentRadius = 0.25f, MaxClimb = maxClimb });
        }

        var climbable = BakeStep(stepHeight: 0.40f, maxClimb: 0.45f);
        Assert.True(climbable.PortalCount >= 1);
        var upPath = climbable.FindPath(-2.5f, 0f, 0f, 2.5f, 0.40f, 0f);
        Assert.True(upPath.Length >= 2);
        Assert.Equal(0f, upPath[0].Y, precision: 2);
        Assert.Equal(0.40f, upPath[^1].Y, precision: 2);

        var tooHigh = BakeStep(stepHeight: 0.50f, maxClimb: 0.45f);
        Assert.Equal(0, tooHigh.PortalCount);
        Assert.Empty(tooHigh.FindPath(-2.5f, 0f, 0f, 2.5f, 0.50f, 0f));
    }

    [Fact]
    public void Bake_LowCeiling_FiltersSpansBelowAgentHeight()
    {
        var tris = new List<float>();
        AddFlatQuad(tris, -5f, 5f, -2f, 2f, 0f);
        // Downward-facing ceiling slab over x in [-1, 1] at y = 1.4 (span yMin = 1.38).
        AddQuad(
            tris,
            new Vector3(-1f, 1.4f, -2.5f),
            new Vector3(1f, 1.4f, -2.5f),
            new Vector3(1f, 1.4f, 2.5f),
            new Vector3(-1f, 1.4f, 2.5f));

        var tallAgent = NavMeshBaker.Bake(
            tris.ToArray(),
            DefaultParams with { CellSize = 0.25f, AgentRadius = 0.25f, AgentHeight = 1.8f });
        Assert.Empty(tallAgent.FindPath(-3.5f, 0f, 0f, 3.5f, 0f, 0f));

        var shortAgent = NavMeshBaker.Bake(
            tris.ToArray(),
            DefaultParams with { CellSize = 0.25f, AgentRadius = 0.25f, AgentHeight = 1.2f });
        var path = shortAgent.FindPath(-3.5f, 0f, 0f, 3.5f, 0f, 0f);
        Assert.True(path.Length >= 2);
    }

    [Fact]
    public void Bake_CorridorErosion_BlocksPassageNarrowerThanAgentRadius()
    {
        var tris = new List<float>();
        // Two rooms joined by a 1.0m wide bridge (4 cells at cellSize = 0.25).
        AddFlatQuad(tris, -6f, -2f, -3f, 3f, 0f);
        AddFlatQuad(tris, 2f, 6f, -3f, 3f, 0f);
        AddFlatQuad(tris, -2f, 2f, -0.5f, 0.5f, 0f);

        // erodeCells = floor(0.25 / 0.25) = 1 -> 2 center cells remain passable.
        var slim = NavMeshBaker.Bake(
            tris.ToArray(),
            DefaultParams with { CellSize = 0.25f, AgentRadius = 0.25f });
        Assert.NotEmpty(slim.FindPath(-4f, 0f, 0f, 4f, 0f, 0f));

        // erodeCells = floor(0.55 / 0.25) = 2 -> all 4 bridge cells erode away.
        var wide = NavMeshBaker.Bake(
            tris.ToArray(),
            DefaultParams with { CellSize = 0.25f, AgentRadius = 0.55f });
        Assert.Empty(wide.FindPath(-4f, 0f, 0f, 4f, 0f, 0f));
    }

    [Fact]
    public void Bake_TwoStoryPlatforms_PreservesBothVerticalLayers()
    {
        var tris = new List<float>();
        // Lower deck at y = 0, upper deck top at y = 3.0 (bottom at y = 2.6, clearance = 2.58m >= 1.8m).
        AddBox(tris, 0f, -0.25f, 0f, 4f, 0.25f, 4f);
        AddBox(tris, 0f, 2.8f, 0f, 4f, 0.2f, 4f);

        var mesh = NavMeshBaker.Bake(
            tris.ToArray(),
            DefaultParams with { CellSize = 0.5f, AgentRadius = 0.25f, AgentHeight = 1.8f });

        Assert.Equal(2, mesh.Polys.Count);
        Assert.Equal(0, mesh.PortalCount);

        var lowHit = mesh.NearestPoint(0f, 0.2f, 0f);
        var highHit = mesh.NearestPoint(0f, 2.8f, 0f);
        Assert.NotNull(lowHit);
        Assert.NotNull(highHit);
        Assert.NotEqual(lowHit.Value.PolyIndex, highHit.Value.PolyIndex);
        Assert.Equal(0f, lowHit.Value.Y, precision: 3);
        Assert.Equal(3.0f, highHit.Value.Y, precision: 3);

        var lowPath = mesh.FindPath(-2f, 0f, -2f, 2f, 0f, 2f);
        Assert.Equal(2, lowPath.Length);
        Assert.All(lowPath, p => Assert.Equal(0f, p.Y, precision: 3));

        var highPath = mesh.FindPath(-2f, 3f, -2f, 2f, 3f, 2f);
        Assert.Equal(2, highPath.Length);
        Assert.All(highPath, p => Assert.Equal(3.0f, p.Y, precision: 3));

        // Disconnected vertically with no ramp/stairs.
        Assert.Empty(mesh.FindPath(0f, 0f, 0f, 0f, 3f, 0f));
    }

    [Fact]
    public void Bake_TwoStoryConnectedByRamp_FindsPathBetweenFloors()
    {
        var tris = new List<float>();
        // Lower deck: x in [-4, 4], z in [-2, 2], y = 0
        AddFlatQuad(tris, -4f, 4f, -2f, 2f, 0f);
        // Ramp along +X from x = 4 (y = 0) to x = 10 (y = 2.4), slope = atan(2.4/6) ~= 21.8 deg
        AddQuad(
            tris,
            new Vector3(4f, 0f, -1.5f),
            new Vector3(4f, 0f, 1.5f),
            new Vector3(10f, 2.4f, 1.5f),
            new Vector3(10f, 2.4f, -1.5f));
        // Upper landing, side return bridge, and overhanging balcony directly above the lower deck.
        AddFlatQuad(tris, 10f, 14f, -2f, 2f, 2.4f);
        AddFlatQuad(tris, 10f, 14f, 2f, 5f, 2.4f);
        AddFlatQuad(tris, -4f, 10f, 2f, 5f, 2.4f);
        AddFlatQuad(tris, -4f, 2f, -2f, 2f, 2.4f);

        var mesh = NavMeshBaker.Bake(
            tris.ToArray(),
            DefaultParams with { CellSize = 0.5f, AgentRadius = 0f, AgentHeight = 1.8f, MaxClimb = 0.5f });

        var path = mesh.FindPath(-2f, 0f, 0f, -2f, 2.4f, 0f);
        Assert.True(path.Length >= 4);
        Assert.Equal(0f, path[0].Y, precision: 2);
        Assert.Equal(2.4f, path[^1].Y, precision: 2);
        Assert.Contains(path, p => p.X > 9.5f);
    }

    [Fact]
    public void NearestPoint_ClampsExteriorQueryAndRejectsNonFiniteInput()
    {
        var tris = new List<float>();
        AddFlatQuad(tris, -2f, 2f, -3f, 3f, 1.5f);

        var mesh = NavMeshBaker.Bake(tris.ToArray(), DefaultParams with { CellSize = 0.5f, AgentRadius = 0f });
        var poly = Assert.Single(mesh.Polys);

        var hit = mesh.NearestPoint(10f, 1.5f, -20f);
        Assert.NotNull(hit);
        Assert.Equal(poly.MaxX, hit.Value.X);
        Assert.Equal(1.5f, hit.Value.Y, precision: 3);
        Assert.Equal(poly.MinZ, hit.Value.Z);
        Assert.Equal(0, hit.Value.PolyIndex);

        Assert.Null(mesh.NearestPoint(float.NaN, 0f, 0f));
        Assert.Null(mesh.NearestPoint(0f, float.PositiveInfinity, 0f));
        Assert.Empty(mesh.FindPath(float.NaN, 0f, 0f, 0f, 0f, 0f));
        Assert.Empty(mesh.FindPath(0f, 0f, 0f, 0f, 0f, float.NegativeInfinity));
    }

    [Fact]
    public void BakeAndFindPath_AreBitwiseDeterministicAcrossRepeatedRuns()
    {
        var tris = new List<float>();
        // Symmetric central barrier creates exact cost ties across +Z and -Z detours.
        AddBox(tris, 0f, -0.5f, 0f, 6f, 0.5f, 6f);
        AddBox(tris, 0f, 1f, 0f, 0.5f, 1f, 2.5f);
        float[] triArray = tris.ToArray();
        var parameters = new NavBakeParams();

        var baseline = NavMeshBaker.Bake(triArray, parameters);
        var baselineNear = baseline.NearestPoint(-4f, 1.2f, 0.3f);
        var baselinePath = baseline.FindPath(-4f, 0f, 0f, 4f, 0f, 0f);

        Assert.NotNull(baselineNear);
        Assert.True(baselinePath.Length >= 3);

        for (int run = 0; run < 5; run++)
        {
            var mesh = NavMeshBaker.Bake(triArray, parameters);
            Assert.Equal(baseline.PortalCount, mesh.PortalCount);
            Assert.Equal(baseline.Polys.Count, mesh.Polys.Count);
            for (int i = 0; i < baseline.Polys.Count; i++)
            {
                NavPoly a = baseline.Polys[i];
                NavPoly b = mesh.Polys[i];
                Assert.Equal(BitConverter.SingleToInt32Bits(a.MinX), BitConverter.SingleToInt32Bits(b.MinX));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.MaxX), BitConverter.SingleToInt32Bits(b.MaxX));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.MinZ), BitConverter.SingleToInt32Bits(b.MinZ));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.MaxZ), BitConverter.SingleToInt32Bits(b.MaxZ));
                Assert.Equal(BitConverter.SingleToInt32Bits(a.Y), BitConverter.SingleToInt32Bits(b.Y));
            }

            var near = mesh.NearestPoint(-4f, 1.2f, 0.3f);
            Assert.NotNull(near);
            Assert.Equal(baselineNear.Value.PolyIndex, near.Value.PolyIndex);
            Assert.Equal(BitConverter.SingleToInt32Bits(baselineNear.Value.X), BitConverter.SingleToInt32Bits(near.Value.X));
            Assert.Equal(BitConverter.SingleToInt32Bits(baselineNear.Value.Y), BitConverter.SingleToInt32Bits(near.Value.Y));
            Assert.Equal(BitConverter.SingleToInt32Bits(baselineNear.Value.Z), BitConverter.SingleToInt32Bits(near.Value.Z));

            var path = mesh.FindPath(-4f, 0f, 0f, 4f, 0f, 0f);
            Assert.Equal(baselinePath.Length, path.Length);
            for (int i = 0; i < baselinePath.Length; i++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(baselinePath[i].X), BitConverter.SingleToInt32Bits(path[i].X));
                Assert.Equal(BitConverter.SingleToInt32Bits(baselinePath[i].Y), BitConverter.SingleToInt32Bits(path[i].Y));
                Assert.Equal(BitConverter.SingleToInt32Bits(baselinePath[i].Z), BitConverter.SingleToInt32Bits(path[i].Z));
            }
        }
    }

    [Fact]
    public void Bake_HugeBounds_IsRefusedWithoutOverflow()
    {
        var tris = new List<float>();
        AddFlatQuad(tris, 0f, 1e30f, 0f, 1f, 0f);
        Assert.Equal("cellSize", Assert.Throws<IcicleError>(() => NavMeshBaker.Bake(tris.ToArray(), DefaultParams)).Path);
    }

    [Fact]
    public void NavBakeParams_ParameterlessConstructor_MatchesDefaults()
    {
        var p = new NavBakeParams();
        Assert.Equal(0.25f, p.CellSize);
        Assert.Equal(0.35f, p.AgentRadius);
        Assert.Equal(1.8f, p.AgentHeight);
        Assert.Equal(0.45f, p.MaxClimb);
        Assert.Equal(0.7853982f, p.MaxSlopeRad);
    }
}
