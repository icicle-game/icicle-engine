using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Materials;

namespace Icicle.Render.Decals;

/// <summary>A Decal of the World with its Material's slot. The box is the cube of 1 m around the origin.</summary>
public readonly record struct PlacedDecal(Matrix4x4 WorldFromBox, uint Material, float Opacity, float MaxAngle);

/// <summary>The visible Decals of a World, in the order they lie over each other.</summary>
public sealed record PlacedDecals(IReadOnlyList<PlacedDecal> All);

/// <summary>The box is 1 m wide and scales with the Transform. It throws the Material along its -Z, with +Y up.</summary>
[IcicleComponent("icicle.Decal", Icon = "material", IconRank = 40, Requires = [typeof(Transform), typeof(InheritedVisibility)])]
public partial struct Decal
{
    /// <summary>The Material laid over surfaces. It must be of the Shading Model <c>icicle.pbr</c>, or nothing shows.</summary>
    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle Material;

    /// <summary>How much the Decal covers what is under it; 0 hides it.</summary>
    [IcicleField(Min = 0, Max = 1, Animatable = true)]
    public float Opacity = 1f;

    /// <summary>The largest angle between a surface and the Decal's +Z at which the Decal shows; it fades out over the last 10 degrees. At π it also covers sides and backs.</summary>
    [IcicleField(Min = 0, Max = Math.PI, Unit = "rad")]
    public float MaxAngle = MathF.PI / 2f;

    /// <summary>Where Decals overlap, the higher one lies on top.</summary>
    public int SortOrder;
}

/// <summary><c>icicle.Decal</c>: lays a Material over the opaque surfaces in a box.</summary>
public static class DecalPlugin
{
    public static ComponentDefinition<Decal> Decal => global::Icicle.Render.Decals.Decal.Definition;

    public static ResourceDefinition Extracted { get; } = ResourceDefinition.DefineObject<PlacedDecals>("icicle.ExtractedDecals", state: false);

    private static readonly ColumnField<uint> Material = Decal.Schema.Column<uint>("material");
    private static readonly ColumnField<float> Opacity = Decal.Schema.Column<float>("opacity");
    private static readonly ColumnField<float> MaxAngle = Decal.Schema.Column<float>("maxAngle");
    private static readonly ColumnField<int> SortOrder = Decal.Schema.Column<int>("sortOrder");

    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.decals.extract",
        on: CoreSchedules.Extract,
        after: ["icicle.residency.sync"],
        pinned: true,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["log"] = SystemParam.Log(),
            ["all"] = SystemParam.Query([QueryTerm.Read(Decal), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Read(VisibilityComponents.InheritedVisibility)]),
        },
        run: static ctx =>
        {
            var world = ctx.World;
            if (world.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract) is not { } target) return;
            var hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
            var found = new List<(int Order, ulong Entity, PlacedDecal Decal)>();
            ctx.Query("all").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Decal, out var decals) || !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visible)) return;
                for (var row = from; row < to; row++)
                {
                    var entity = chunk.Entities[row];
                    var opacity = Math.Clamp(decals.Get(Opacity, row), 0f, 1f);
                    if (opacity == 0f || !VisibilityComponents.Drawn(visible, row, hidden, entity)) continue;
                    if (target.DecalMaterial(decals.Get(Material, row)) is not { } slot) continue;
                    var m = TransformMath.CurrentGlobalMatrix(world, entity);
                    var box = new Matrix4x4(m[0], m[4], m[8], 0f, m[1], m[5], m[9], 0f, m[2], m[6], m[10], 0f, m[3], m[7], m[11], 1f);
                    // Scaled to nothing in one direction.
                    if (!(MathF.Abs(box.GetDeterminant()) > 1e-12f)) continue;
                    found.Add((decals.Get(SortOrder, row), entity.Raw, new(box, slot, opacity, Math.Clamp(decals.Get(MaxAngle, row), 0f, MathF.PI))));
                }
            });
            found.Sort(static (a, b) => (a.Order, a.Entity).CompareTo((b.Order, b.Entity)));

            var previous = world.GetObjectResource<PlacedDecals>(Extracted)?.All ?? [];
            // Inserting moves World.Revision, so an unchanged scene must not write it again.
            if (!found.Select(static f => f.Decal).SequenceEqual(previous))
                world.InsertObjectResource(Extracted, new PlacedDecals([.. found.Select(static f => f.Decal)]));
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.decals",
        requires: [ForwardPlusPlugin.Plugin],
        register: [Decal, Extracted, ExtractSystem]);
}
