using Icicle.Render.Pools;

namespace Icicle.Render.Tests;

internal static class ResidentMesh
{
    /// <summary>A mesh with these sections as it lies in a Geometry Pool, without one. Its sphere is around its origin.</summary>
    public static GeometryMesh Of(float radius, params GeometryMeshSection[] sections) => new()
    {
        VertexBase = 0,
        StaticVertexBase = 0,
        VertexCount = 3,
        Bounds = [0f, 0f, 0f, radius],
        Aabb = [-radius, -radius, -radius, radius, radius, radius],
        Sections = sections,
    };
}
