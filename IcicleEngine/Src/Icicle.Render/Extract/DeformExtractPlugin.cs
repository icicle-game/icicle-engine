using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Render.Deform;

namespace Icicle.Render.Extract;

/// <summary>Extracts joint world matrices (<c>icicle.Joint</c>) and <c>icicle.MorphWeights</c> into <see cref="Deformer"/>.</summary>
public static class DeformExtractPlugin
{
    public static ResourceDefinition DeformerResource { get; } =
        ResourceDefinition.DefineObject<Deformer>("icicle.Deformer", state: false);

    private static readonly QuerySpec JointQuerySpec = new(
    [
        QueryTerm.Read(AnimationComponents.Joint),
        QueryTerm.Read(CoreComponents.GlobalTransform),
    ]);

    private static readonly QuerySpec GlobalTransformQuerySpec = new(
    [
        QueryTerm.Read(CoreComponents.GlobalTransform),
    ]);

    private static readonly int JointSkelAt = AnimationComponents.Joint.Schema.GetField("skeleton").WordOffset;
    private static readonly int JointIdxAt = AnimationComponents.Joint.Schema.GetField("index").WordOffset;
    private static readonly int SkinnedSkelAt = AnimationComponents.SkinnedMesh.Schema.GetField("skeleton").WordOffset;
    private static readonly int MorphWeightsAt = AnimationComponents.MorphWeights.Schema.GetField("weights").WordOffset;
    private static readonly int GlobalMatrixAt = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;

    private readonly record struct StagedJoint(Entity Skeleton, int Index, int MatOffset);

    private sealed class ExtractScratch
    {
        public readonly Dictionary<Entity, int> JointCounts = [];
        public readonly List<Entity> JointOrder = [];
        public readonly Dictionary<Entity, uint> Bases = [];
        public readonly List<StagedJoint> StagedJoints = [];
        public float[] StagedMats = [];
        public float[] Pool = [];
        public readonly List<float> Weights = [];
        public readonly Dictionary<Entity, DeformPose> Instances = [];
        public readonly List<float[]> WorldMats = [];

        public void Clear()
        {
            JointCounts.Clear();
            JointOrder.Clear();
            Bases.Clear();
            StagedJoints.Clear();
            Weights.Clear();
            Instances.Clear();
        }
    }

    private static readonly ConditionalWeakTable<Deformer, ExtractScratch> ScratchByDeformer = new();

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

            var scratch = ScratchByDeformer.GetOrCreateValue(deformer);
            scratch.Clear();
            var stagedCount = 0;

            world.Query(JointQuerySpec).ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AnimationComponents.Joint, out var jCol) ||
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol))
                {
                    return;
                }
                var jw = jCol.Words;
                var gf = gCol.Floats;
                var ents = chunk.Entities;
                var jStride = jCol.StrideWords;
                var gStride = gCol.StrideWords;
                var need = (stagedCount + (to - from)) * 12;
                if (scratch.StagedMats.Length < need)
                {
                    var next = new float[Math.Max(need, Math.Max(12 * 16, scratch.StagedMats.Length * 2))];
                    Array.Copy(scratch.StagedMats, next, stagedCount * 12);
                    scratch.StagedMats = next;
                }

                for (var r = from; r < to; r++)
                {
                    var jBase = r * jStride;
                    var skel = new Entity(jw[jBase + JointSkelAt] | ((ulong)jw[jBase + JointSkelAt + 1] << 32));
                    var idx = (int)jw[jBase + JointIdxAt];
                    if (!scratch.JointCounts.TryGetValue(skel, out var cur))
                    {
                        scratch.JointOrder.Add(skel);
                        scratch.JointCounts[skel] = idx + 1;
                    }
                    else if (idx + 1 > cur)
                    {
                        scratch.JointCounts[skel] = idx + 1;
                    }
                    var matOff = stagedCount * 12;
                    TransformMath.CurrentGlobalMatrix(world, ents[r], gf.Slice(r * gStride + GlobalMatrixAt, 12)).CopyTo(scratch.StagedMats.AsSpan(matOff, 12));
                    scratch.StagedJoints.Add(new StagedJoint(skel, idx, matOff));
                    stagedCount++;
                }
            });

            var total = 0;
            foreach (var skel in scratch.JointOrder)
            {
                scratch.Bases[skel] = (uint)total;
                total += scratch.JointCounts[skel];
            }

            var poolLen = 12 * total;
            if (poolLen > 0)
            {
                if (scratch.Pool.Length < poolLen)
                    scratch.Pool = new float[Math.Max(poolLen, scratch.Pool.Length * 2)];
                Array.Clear(scratch.Pool, 0, poolLen);
                var staged = CollectionsMarshal.AsSpan(scratch.StagedJoints);
                for (var i = 0; i < staged.Length; i++)
                {
                    ref readonly var sj = ref staged[i];
                    var dst = 12 * ((int)scratch.Bases[sj.Skeleton] + sj.Index);
                    Array.Copy(scratch.StagedMats, sj.MatOffset, scratch.Pool, dst, 12);
                }
            }

            var gtQuery = world.Query(GlobalTransformQuerySpec);
            var loc = default(RowLocation);
            var worldMatIdx = 0;
            foreach (var entity in deformer.Entities)
            {
                if (!gtQuery.Locate(entity, ref loc)) continue;
                var chunk = loc.Chunk!;
                var row = loc.Row;
                if (!chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol)) continue;

                if (worldMatIdx == scratch.WorldMats.Count)
                    scratch.WorldMats.Add(new float[12]);
                var worldMat = scratch.WorldMats[worldMatIdx++];
                TransformMath.CurrentGlobalMatrix(world, entity, gCol.Floats.Slice(row * gCol.StrideWords + GlobalMatrixAt, 12)).CopyTo(worldMat);

                uint? jointBase = null;
                if (chunk.TryGetColumn(AnimationComponents.SkinnedMesh, out var sCol))
                {
                    var sw = sCol.Words;
                    var sBase = row * sCol.StrideWords + SkinnedSkelAt;
                    var skel = new Entity(sw[sBase] | ((ulong)sw[sBase + 1] << 32));
                    if (scratch.Bases.TryGetValue(skel, out var b)) jointBase = b;
                }

                uint? weightBase = null;
                if (chunk.TryGetColumn(AnimationComponents.MorphWeights, out var mwCol))
                {
                    weightBase = (uint)scratch.Weights.Count;
                    var mwSlice = mwCol.Floats.Slice(row * mwCol.StrideWords + MorphWeightsAt, AnimationComponents.MaxMorphWeights);
                    scratch.Weights.AddRange(mwSlice);
                }

                scratch.Instances[entity] = new DeformPose(worldMat, jointBase, weightBase);
            }

            deformer.Pose(
                scratch.Pool.AsMemory(0, poolLen),
                CollectionsMarshal.AsSpan(scratch.Weights),
                scratch.Instances);
            scratch.Clear();
        });
}
