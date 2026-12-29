using System.Numerics;

namespace Icicle.Render.Pools;

/// <summary>
/// Where something that casts shadows changed since they were last asked for, for those who keep pictures of the scene. Deformed Instances
/// are not noted: they change in every frame.
/// </summary>
internal sealed class ChangedPlaces
{
    /// <summary>More are not told apart.</summary>
    public const int Most = 4096;

    /// <summary>World center and radius of what was there before a change, and of what is there now.</summary>
    public List<Vector4> Spheres { get; } = [];

    /// <summary>The first Clusters of the sections of meshes that are new, or that got or lost some of their detail.</summary>
    public HashSet<uint> Sections { get; } = [];

    /// <summary>Everything may have changed: nobody asked before, or too much did.</summary>
    public bool Everywhere { get; private set; } = true;

    public void Add(Vector4 sphere)
    {
        if (Spheres.Count >= Most) Everywhere = true;
        if (!Everywhere) Spheres.Add(sphere);
    }

    public void Clear()
    {
        Spheres.Clear();
        Sections.Clear();
        Everywhere = false;
    }
}
