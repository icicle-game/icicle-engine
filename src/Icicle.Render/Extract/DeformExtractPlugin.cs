using System.Globalization;
using Icicle.Core;
using Icicle.Render.Deform;

namespace Icicle.Render.Extract;

/// <summary>Extracts joint world matrices (<c>icicle.Joint</c>) and <c>icicle.MorphWeights</c> into <see cref="Deformer"/>.</summary>
public static class DeformExtractPlugin
{
    public static ResourceDefinition DeformerResource { get; } =
        ResourceDefinition.DefineObject<Deformer>("icicle.Deformer", state: false);

    private static readonly QueryTerm[] JointTerms =
    [
        QueryTerm.Read(AnimationComponents.Joint),
        QueryTerm.Read(CoreComponents.GlobalTransform),
    ];

    private static float[]? ReadWeights(object? raw)
    {
        if (raw is float[] fa) return fa;
        if (raw is object[] oa)
        {
            var r = new float[oa.Length];
            for (var i = 0; i < oa.Length; i++) r[i] = Convert.ToSingle(oa[i], CultureInfo.InvariantCulture);
            return r;
        }
        return null;
    }

    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.deform.extract",
        on: CoreSchedules.Extract,
        after: ["icicle.meshRenderer.extract"],
        paramsMap: new() { ["world"] = SystemParam.World() },
        run: static ctx =>
        {
            var world = ctx.World;
            var deformer = world.GetObjectResource<Deformer>(DeformerResource);
            if (deformer is null) return;

            var jointCounts = new Dictionary<Entity, int>();
            var jointOrder = new List<Entity>();
            var jointQuery = world.Query(new QuerySpec(JointTerms));
            jointQuery.ForEach((_, row) =>
            {
                var skel = row.GetField<Entity>(AnimationComponents.Joint, "skeleton");
                var idx = (int)row.GetField<uint>(AnimationComponents.Joint, "index");
                if (!jointCounts.TryGetValue(skel, out var cur))
                {
                    jointOrder.Add(skel);
                    jointCounts[skel] = idx + 1;
                }
                else if (idx + 1 > cur)
                {
                    jointCounts[skel] = idx + 1;
                }
            });

            var bases = new Dictionary<Entity, uint>(jointOrder.Count);
            var total = 0;
            foreach (var skel in jointOrder)
            {
                bases[skel] = (uint)total;
                total += jointCounts[skel];
            }

            var pool = new float[12 * total];
            if (total > 0)
            {
                jointQuery.ForEach((_, row) =>
                {
                    var skel = row.GetField<Entity>(AnimationComponents.Joint, "skeleton");
                    var idx = (int)row.GetField<uint>(AnimationComponents.Joint, "index");
                    var mat = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
                    var dst = 12 * ((int)bases[skel] + idx);
                    Array.Copy(mat, 0, pool, dst, 12);
                });
            }

            var weights = new List<float>();
            var instances = new Dictionary<Entity, DeformPose>();
            foreach (var entity in deformer.Entities)
            {
                var globalRec = world.Get(entity, CoreComponents.GlobalTransform);
                if (globalRec is null) continue;
                var worldMat = (float[])globalRec["matrix"]!;

                uint? jointBase = null;
                if (world.Get(entity, AnimationComponents.SkinnedMesh) is { } skinRec)
                {
                    var skel = (Entity)skinRec["skeleton"]!;
                    if (bases.TryGetValue(skel, out var b)) jointBase = b;
                }

                uint? weightBase = null;
                if (world.Get(entity, AnimationComponents.MorphWeights) is { } morphRec &&
                    ReadWeights(morphRec["weights"]) is { Length: > 0 } w)
                {
                    weightBase = (uint)weights.Count;
                    weights.AddRange(w);
                }

                instances[entity] = new DeformPose(worldMat, jointBase, weightBase);
            }

            deformer.Pose(new DeformFrame(pool, [.. weights], instances));
        });
}
