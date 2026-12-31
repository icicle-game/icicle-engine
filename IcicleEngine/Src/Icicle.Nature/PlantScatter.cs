using System.Numerics;
using Icicle.Core;

namespace Icicle.Nature;

/// <summary>Where a plant stands on its ground, seen from the middle of that.</summary>
/// <param name="Rank">From 0 to 1; the ones with a low rank are there first and stay in sight longest.</param>
internal readonly record struct Plant(Vector3 At, Quaternion Turn, float Size, float Rank);

/// <summary>
/// Turns paint into plants. Each kind has a grid with a cell for every plant that can be there, and everything about that plant follows from the
/// kind's name and the number of the cell: so it is the same on every machine, and more paint adds plants and moves none.
/// </summary>
internal static class PlantScatter
{
    /// <summary>Adds the plants of a kind that stand in a square, by the rows of their cells.</summary>
    public static void Fill(TerrainField ground, PlantField field, int number, int left, int near, int meters, List<Plant> into)
    {
        var kind = field.Kinds[number];
        var cell = 1f / MathF.Sqrt(kind.PerSquareMeter);
        var seed = SeedOf(kind.Name);
        var flattest = SimMath.Cos(kind.MaxSlope);
        // The paint can be larger than the ground.
        var edge = ground.Size / 2;
        var (right, far) = (Math.Min(left + meters, edge), Math.Min(near + meters, edge));
        (left, near) = (Math.Max(left, -edge), Math.Max(near, -edge));
        var (firstX, endX) = ((int)MathF.Floor(left / cell), (int)MathF.Ceiling(right / cell));
        for (int z = (int)MathF.Floor(near / cell), endZ = (int)MathF.Ceiling(far / cell); z < endZ; z++)
        for (var x = firstX; x < endX; x++)
        {
            var random = new Dice(seed, x, z);
            var rank = random.Next();
            var (atX, atZ) = ((x + random.Next()) * cell, (z + random.Next()) * cell);
            if (atX < left || atX >= right || atZ < near || atZ >= far) continue;
            if (rank >= field.Density(number, (int)MathF.Floor(atX + 0.5f), (int)MathF.Floor(atZ + 0.5f))) continue;
            var height = ground.HeightAt(atX, atZ);
            if (height < kind.MinHeight || height > kind.MaxHeight) continue;
            var normal = Vector3.Normalize(new(ground.HeightAt(atX - 0.5f, atZ) - ground.HeightAt(atX + 0.5f, atZ), 1f, ground.HeightAt(atX, atZ - 0.5f) - ground.HeightAt(atX, atZ + 0.5f)));
            if (normal.Y < flattest) continue;

            // Half the angle around Y as a point on a circle; then from Y to the way it stands.
            var half = new Vector2(random.Next() - 0.5f, random.Next() - 0.5f);
            half = half == Vector2.Zero ? Vector2.UnitX : Vector2.Normalize(half);
            var up = Vector3.Normalize(SimMath.Lerp(Vector3.UnitY, normal, kind.Align));
            var tilt = Quaternion.Normalize(new(up.Z, 0f, -up.X, 1f + up.Y));
            into.Add(new(new(atX, height, atZ), tilt * new Quaternion(0f, half.X, 0f, half.Y), kind.MinSize + (kind.MaxSize - kind.MinSize) * random.Next(), rank));
        }
    }

    private static uint SeedOf(string name)
    {
        var seed = 2166136261u;
        foreach (var letter in name) seed = (seed ^ letter) * 16777619u;
        return seed;
    }

    /// <summary>Numbers from 0 to below 1 for a cell.</summary>
    private struct Dice(uint seed, int x, int z)
    {
        private uint _state = Mix(Mix(seed ^ (uint)x) + (uint)z);

        public float Next()
        {
            _state += 0x9E3779B9u;
            return (Mix(_state) >> 8) * (1f / 16777216f);
        }

        private static uint Mix(uint value)
        {
            value = (value ^ (value >> 16)) * 0x7FEB352Du;
            value = (value ^ (value >> 15)) * 0x846CA68Bu;
            return value ^ (value >> 16);
        }
    }
}
