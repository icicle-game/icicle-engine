using System.Runtime.InteropServices;
using System.Text;

namespace Icicle.Core;

public sealed record WorldCoverage(
    IReadOnlyList<ComponentDefinition> Components,
    IReadOnlyList<ResourceDefinition> Resources,
    IReadOnlyList<string> Uncovered);

public sealed record WorldHashResult(string Hash, IReadOnlyList<string> Uncovered);

/// <summary>
/// Canonical FNV-1a 64-bit World state hasher independent of Entity allocation or recycling order.
/// Uses Hierarchy pre-order with sibling ranks, Weisfeiler-Leman partition refinement over entity
/// references, and deterministic symmetry breaking.
/// </summary>
public static class WorldHasher
{
    public static WorldCoverage GetCoverage(IRegistry registry)
    {
        var comps = registry.GetEntries(ComponentDefinition.Kind).Select(e => e.Value).Where(static c => !c.IsDerived).ToList();
        var ress = registry.GetEntries(ResourceDefinition.Kind).Select(e => e.Value).Where(static r => r.IsState).ToList();

        var coveredComps = comps.Where(static c => !c.IsObject || c.Serializer is not null)
            .OrderBy(static c => c.Id, StringComparer.Ordinal)
            .ToArray();
        var coveredRes = ress.Where(static r => !r.IsObject || r.Serializer is not null)
            .OrderBy(static r => r.Id, StringComparer.Ordinal)
            .ToArray();

        var uncovered = comps.Where(static c => c.IsObject && c.Serializer is null).Select(static c => c.Id)
            .Concat(ress.Where(static r => r.IsObject && r.Serializer is null).Select(static r => r.Id))
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray();

        return new WorldCoverage(coveredComps, coveredRes, uncovered);
    }

    private sealed class WordWriter(Func<uint, string>? assetRefResolver)
    {
        private uint[] _buf = new uint[1024];
        private readonly List<string> _refs = [];
        public int Length { get; private set; }

        private int Reserve(int count)
        {
            if (Length + count > _buf.Length)
            {
                Array.Resize(ref _buf, Math.Max(_buf.Length * 2, Length + count));
            }
            var at = Length;
            Array.Clear(_buf, at, count);
            Length += count;
            return at;
        }

        public uint[] CopySince(int from)
        {
            var len = Length - from;
            var copy = new uint[len];
            Array.Copy(_buf, from, copy, 0, len);
            return copy;
        }

        public ReadOnlySpan<uint> SpanSince(int from) => _buf.AsSpan(from, Length - from);

        public void WriteU32(uint value)
        {
            var at = Reserve(1);
            _buf[at] = value;
        }

        public void WriteText(string text)
        {
            var byteCount = Encoding.UTF8.GetByteCount(text);
            WriteU32((uint)byteCount);
            var wordCount = (byteCount + 3) / 4;
            var at = Reserve(wordCount);
            if (byteCount > 0)
            {
                var dst = MemoryMarshal.AsBytes(_buf.AsSpan(at, wordCount));
                Encoding.UTF8.GetBytes(text, dst);
            }
        }

        public void WriteComponentFromSlot(ComponentDefinition c, Chunk chunk, int slot, int row, Func<Entity, Entity> mapEntity)
        {
            if (c.IsObject)
            {
                var value = chunk.GetObjectsBySlot(slot)?[row];
                var json = value is null ? null : c.Serializer!.Save(value);
                WriteText(JsonUtil.ToCompactJson(json));
                return;
            }
            if (c.IsTag) return;
            var col = chunk.GetColumn(slot);
            var stride = col.StrideWords;
            WritePodWords(c.Schema, col.Words.Slice(row * stride, stride), mapEntity);
        }

        public void WriteResourceFromWorld(ResourceDefinition r, World world, Func<Entity, Entity> mapEntity)
        {
            if (r.IsObject)
            {
                var value = world.GetRawResource(r);
                var json = value is null ? null : r.Serializer!.Save(value);
                WriteText(JsonUtil.ToCompactJson(json));
                return;
            }
            WritePodWords(r.Schema, world.GetResourceWords(r), mapEntity);
        }

        private void WritePodWords(ComponentSchema schema, ReadOnlySpan<uint> srcWords, Func<Entity, Entity> mapEntity)
        {
            var stride = schema.StrideWords;
            var at = Reserve(stride);
            if (stride > 0)
            {
                srcWords.Slice(0, stride).CopyTo(_buf.AsSpan(at, stride));
            }
            var leaves = schema.HandleLeaves;
            if (leaves.Length == 0) return;

            var refs = _refs;
            refs.Clear();
            for (var i = 0; i < leaves.Length; i++)
            {
                var leaf = leaves[i];
                var off = at + leaf.WordOffset;
                if (leaf.IsEntity)
                {
                    var lo = _buf[off] ^ leaf.Mask0;
                    var hi = _buf[off + 1] ^ leaf.Mask1;
                    var mapped = mapEntity(new Entity(lo | ((ulong)hi << 32)));
                    _buf[off] = (uint)(mapped.Raw & 0xFFFF_FFFFUL) ^ leaf.Mask0;
                    _buf[off + 1] = (uint)(mapped.Raw >> 32) ^ leaf.Mask1;
                }
                else
                {
                    var handle = _buf[off] ^ leaf.Mask0;
                    if (handle == 0u)
                    {
                        refs.Add(string.Empty);
                    }
                    else if (assetRefResolver is not null)
                    {
                        refs.Add(assetRefResolver(handle) ?? string.Empty);
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"WorldHasher encountered non-zero Asset handle {handle} without an assetRefResolver.");
                    }
                    _buf[off] = leaf.Mask0;
                }
            }
            for (var i = 0; i < refs.Count; i++) WriteText(refs[i]);
            refs.Clear();
        }
    }

    internal static (List<Entity> Entities, List<int> Ranks) CollectCovered(World world)
    {
        var entities = new List<Entity>();
        var ranks = new List<int>();
        var stack = new Stack<(IReadOnlyList<Entity> Siblings, int Index)>();
        stack.Push((world.Roots(), 0));
        while (stack.Count > 0)
        {
            var (siblings, rank) = stack.Pop();
            if (rank >= siblings.Count) continue;
            stack.Push((siblings, rank + 1));
            var e = siblings[rank];
            entities.Add(e);
            ranks.Add(rank);
            if (world.TryLocate(e, out var arch, out _, out _) && !arch.HasSceneInstance)
            {
                var children = world.Children(e);
                if (children.Count > 0) stack.Push((children, 0));
            }
        }
        return (entities, ranks);
    }

    private static int CompareU32(uint[] a, uint[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
        {
            if (a[i] != b[i]) return a[i] < b[i] ? -1 : 1;
        }
        return a.Length.CompareTo(b.Length);
    }

    private static int CompareI64(long[] a, long[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
        {
            if (a[i] != b[i]) return a[i] < b[i] ? -1 : 1;
        }
        return a.Length.CompareTo(b.Length);
    }

    private static (int[] Order, int[] Position) CanonicalOrder(uint[][] records, int[][] targets)
    {
        var n = records.Length;
        var order = new int[n];
        for (var i = 0; i < n; i++) order[i] = i;
        Array.Sort(order, (a, b) => CompareU32(records[a], records[b]));

        var cls = new int[n];
        var size = new int[n];
        for (var p = 0; p < n; p++)
        {
            var i = order[p];
            var same = p > 0 && CompareU32(records[order[p - 1]], records[i]) == 0;
            var c = same ? cls[order[p - 1]] : p;
            cls[i] = c;
            size[c]++;
        }

        long maxLeaves = 1;
        for (var i = 0; i < n; i++)
        {
            if (targets[i].Length > maxLeaves) maxLeaves = targets[i].Length;
        }

        var incoming = new List<int>[n];
        var neighbors = new List<int>[n];
        for (var i = 0; i < n; i++)
        {
            incoming[i] = [];
            neighbors[i] = [];
        }
        for (var i = 0; i < n; i++)
        {
            var to = targets[i];
            for (var leaf = 0; leaf < to.Length; leaf++)
            {
                var t = to[leaf];
                if (t < 0) continue;
                neighbors[i].Add(t);
                incoming[t].Add(i);
                incoming[t].Add(leaf);
                neighbors[t].Add(i);
            }
        }

        long[] Signature(int i)
        {
            var to = targets[i];
            var inc = incoming[i];
            var incCount = inc.Count / 2;
            var sig = new long[to.Length + incCount];
            for (var k = 0; k < to.Length; k++) sig[k] = to[k] < 0 ? -1L : cls[to[k]];
            for (var k = 0; k < incCount; k++)
            {
                sig[to.Length + k] = cls[inc[k * 2]] * maxLeaves + inc[k * 2 + 1];
            }
            if (incCount > 1) Array.Sort(sig, to.Length, incCount);
            return sig;
        }

        var mark = new int[n];
        Array.Fill(mark, -1);
        var wave = 0;
        var pos = new int[n];
        void Place(int i, int p)
        {
            order[p] = i;
            pos[i] = p;
        }
        for (var p = 0; p < n; p++) Place(order[p], p);

        void Split(int s, List<int> touched, List<int> changed)
        {
            var tail = s + size[s];
            foreach (var y in touched)
            {
                tail--;
                Place(order[tail], pos[y]);
                Place(y, tail);
            }
            var sigs = new Dictionary<int, long[]>(touched.Count);
            foreach (var i in touched) sigs[i] = Signature(i);
            touched.Sort((a, b) => CompareI64(sigs[a], sigs[b]));

            var start = s;
            for (var k = 0; k < touched.Count; k++)
            {
                var i = touched[k];
                var p = tail + k;
                Place(i, p);
                if (p > s && (k == 0 || CompareI64(sigs[touched[k - 1]], sigs[i]) != 0)) start = p;
                size[start] = start == p ? 1 : size[start] + 1;
                if (start != s)
                {
                    cls[i] = start;
                    changed.Add(i);
                }
            }
            if (tail > s) size[s] = tail - s;
        }

        void Refine(List<int> changed)
        {
            while (changed.Count > 0)
            {
                wave++;
                var touched = new Dictionary<int, List<int>>();
                foreach (var x in changed)
                {
                    foreach (var y in neighbors[x])
                    {
                        if (mark[y] == wave) continue;
                        mark[y] = wave;
                        var s = cls[y];
                        if (!touched.TryGetValue(s, out var list))
                        {
                            list = [];
                            touched[s] = list;
                        }
                        list.Add(y);
                    }
                }
                changed = [];
                var sortedClasses = touched.Keys.ToArray();
                Array.Sort(sortedClasses);
                foreach (var s in sortedClasses)
                {
                    if (size[s] > 1) Split(s, touched[s], changed);
                }
            }
        }

        var initial = new List<int>(n);
        for (var i = 0; i < n; i++) initial.Add(i);
        Refine(initial);

        for (var s = 0; s < n;)
        {
            if (size[s] == 1)
            {
                s++;
                continue;
            }
            var end = s + size[s] - 1;
            var x = order[s];
            Place(order[end], s);
            Place(x, end);
            size[s] = end - s;
            size[end] = 1;
            cls[x] = end;
            Refine([x]);
        }

        return (order, cls);
    }

    internal sealed record CanonicalSnapshot(
        WorldCoverage Coverage,
        List<Entity> Entities,
        Dictionary<Entity, int> EntityIndex,
        uint[][] Records,
        int[][] Targets,
        int[] Order,
        int[] Position,
        Func<uint, string>? Resolver);

    internal static CanonicalSnapshot ComputeCanonical(World world, Func<uint, string>? assetRefResolver = null)
    {
        var resolver = assetRefResolver;
        if (resolver is null && AssetStore.Of(world) is { } store)
            resolver = store.ResolveCanonicalForHash;

        var cov = GetCoverage(world.Registry);
        var (entities, ranks) = CollectCovered(world);
        var entityIndex = new Dictionary<Entity, int>(entities.Count);
        for (var i = 0; i < entities.Count; i++) entityIndex[entities[i]] = i;

        var writer = new WordWriter(resolver);
        var records = new uint[entities.Count][];
        var targets = new int[entities.Count][];

        var ownIndices = new List<int>(cov.Components.Count);
        var to = new List<int>();
        Entity MapRef(Entity t)
        {
            to.Add(entityIndex.TryGetValue(t, out var idx) ? idx : -1);
            return default;
        }

        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            var (arch, chunk, row) = world.LocateOrThrow(e);
            ownIndices.Clear();
            for (var ci = 0; ci < cov.Components.Count; ci++)
            {
                if (arch.Has(cov.Components[ci])) ownIndices.Add(ci);
            }
            to.Clear();

            var from = writer.Length;
            writer.WriteU32((uint)ownIndices.Count);
            for (var oi = 0; oi < ownIndices.Count; oi++)
            {
                var ci = ownIndices[oi];
                var c = cov.Components[ci];
                writer.WriteU32((uint)ci);
                writer.WriteComponentFromSlot(c, chunk, arch.GetSlot(c), row, MapRef);
            }
            writer.WriteU32((uint)ranks[i]);
            records[i] = writer.CopySince(from);
            targets[i] = to.Count == 0 ? [] : [.. to];
        }

        var (order, position) = CanonicalOrder(records, targets);
        return new CanonicalSnapshot(cov, entities, entityIndex, records, targets, order, position, resolver);
    }

    /// <summary>
    /// Computes the canonical 16-hex-character FNV-1a 64-bit hash of <paramref name="world"/>.
    /// Pass <paramref name="assetRefResolver"/> to map non-zero Asset handles to their canonical
    /// reference string or anonymous inline JSON representation; when omitted, uses the World's <see cref="AssetStore"/> if present.
    /// </summary>
    public static WorldHashResult Compute(World world, Func<uint, string>? assetRefResolver = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        var snap = ComputeCanonical(world, assetRefResolver);
        var cov = snap.Coverage;
        var entities = snap.Entities;
        var entityIndex = snap.EntityIndex;
        var records = snap.Records;
        var targets = snap.Targets;
        var order = snap.Order;
        var position = snap.Position;
        var writer = new WordWriter(snap.Resolver);
        uint RankOf(int t) => t < 0 ? unchecked((uint)Entity.None.Raw) : (uint)position[t];
        Entity ResourceEntityRank(Entity e) =>
            entityIndex.TryGetValue(e, out var idx) ? new Entity((ulong)position[idx]) : Entity.None;

        var hasher = Fnv1a.CreateHasher64();
        void Feed(ReadOnlySpan<uint> words) => hasher.Update(MemoryMarshal.AsBytes(words));

        var hdrFrom = writer.Length;
        writer.WriteU32((uint)cov.Components.Count);
        foreach (var c in cov.Components)
        {
            writer.WriteText(c.Id);
            writer.WriteU32((uint)c.Version);
        }
        writer.WriteU32((uint)entities.Count);
        Feed(writer.SpanSince(hdrFrom));

        foreach (var i in order)
        {
            Feed(records[i]);
            var tFrom = writer.Length;
            foreach (var t in targets[i]) writer.WriteU32(RankOf(t));
            Feed(writer.SpanSince(tFrom));
        }

        var resFrom = writer.Length;
        writer.WriteU32((uint)cov.Resources.Count);
        foreach (var r in cov.Resources)
        {
            writer.WriteText(r.Id);
            writer.WriteU32((uint)r.Version);
            writer.WriteResourceFromWorld(r, world, ResourceEntityRank);
        }
        Feed(writer.SpanSince(resFrom));

        return new WorldHashResult(hasher.Digest(), cov.Uncovered);
    }
}
