using System.Runtime.CompilerServices;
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
    private sealed class CachedCoverage(
        WorldCoverage coverage,
        ComponentDefinition[] components,
        ResourceDefinition[] resources,
        bool hasAssetStore)
    {
        public readonly WorldCoverage Coverage = coverage;
        public readonly ComponentDefinition[] Components = components;
        public readonly ResourceDefinition[] Resources = resources;
        public readonly bool HasAssetStore = hasAssetStore;
    }

    private static readonly ConditionalWeakTable<IRegistry, CachedCoverage> CoverageCache = new();

    [ThreadStatic]
    private static HashScratch? _scratch;

    public static WorldCoverage GetCoverage(IRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return GetCachedCoverage(registry).Coverage;
    }

    private static CachedCoverage GetCachedCoverage(IRegistry registry) =>
        CoverageCache.GetValue(registry, static reg => BuildCoverage(reg));

    private static CachedCoverage BuildCoverage(IRegistry registry)
    {
        var compEntries = registry.GetEntries(ComponentDefinition.Kind);
        var resEntries = registry.GetEntries(ResourceDefinition.Kind);

        var compCount = 0;
        var uncoveredCount = 0;
        for (var i = 0; i < compEntries.Count; i++)
        {
            var c = compEntries[i].Value;
            if (c.IsDerived) continue;
            if (!c.IsObject || c.Serializer is not null) compCount++;
            else uncoveredCount++;
        }

        var resCount = 0;
        var hasAssetStore = false;
        var assetStoreId = AssetStore.Resource.Id;
        for (var i = 0; i < resEntries.Count; i++)
        {
            var entry = resEntries[i];
            if (string.Equals(entry.Id, assetStoreId, StringComparison.Ordinal)) hasAssetStore = true;
            var r = entry.Value;
            if (!r.IsState) continue;
            if (!r.IsObject || r.Serializer is not null) resCount++;
            else uncoveredCount++;
        }

        var coveredComps = compCount == 0 ? [] : new ComponentDefinition[compCount];
        var coveredRes = resCount == 0 ? [] : new ResourceDefinition[resCount];
        var uncovered = uncoveredCount == 0 ? [] : new string[uncoveredCount];

        var ci = 0;
        var ui = 0;
        for (var i = 0; i < compEntries.Count; i++)
        {
            var c = compEntries[i].Value;
            if (c.IsDerived) continue;
            if (!c.IsObject || c.Serializer is not null) coveredComps[ci++] = c;
            else uncovered[ui++] = c.Id;
        }

        var ri = 0;
        for (var i = 0; i < resEntries.Count; i++)
        {
            var r = resEntries[i].Value;
            if (!r.IsState) continue;
            if (!r.IsObject || r.Serializer is not null) coveredRes[ri++] = r;
            else uncovered[ui++] = r.Id;
        }

        if (coveredComps.Length > 1)
            coveredComps.AsSpan().Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        if (coveredRes.Length > 1)
            coveredRes.AsSpan().Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        if (uncovered.Length > 1)
            Array.Sort(uncovered, StringComparer.Ordinal);

        return new CachedCoverage(
            new WorldCoverage(coveredComps, coveredRes, uncovered),
            coveredComps,
            coveredRes,
            hasAssetStore);
    }

    private sealed class WordWriter
    {
        private uint[] _buf = new uint[1024];
        private readonly List<string> _refs = [];
        public int Length { get; private set; }
        public uint[] Buffer => _buf;

        public void Reset() => Length = 0;

        public void ClearRefs() => _refs.Clear();

        public ReadOnlySpan<uint> WrittenSpan => _buf.AsSpan(0, Length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Reserve(int count)
        {
            var at = Length;
            var needed = at + count;
            if (needed > _buf.Length)
            {
                var next = _buf.Length * 2;
                if (next < needed) next = needed;
                Array.Resize(ref _buf, next);
            }
            Length = needed;
            return at;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void WriteU32(uint value)
        {
            var at = Reserve(1);
            _buf[at] = value;
        }

        public void WriteText(string text)
        {
            var byteCount = Encoding.UTF8.GetByteCount(text);
            WriteU32((uint)byteCount);
            if (byteCount == 0) return;
            var wordCount = (byteCount + 3) >> 2;
            var at = Reserve(wordCount);
            _buf[at + wordCount - 1] = 0;
            var dst = MemoryMarshal.AsBytes(_buf.AsSpan(at, wordCount));
            Encoding.UTF8.GetBytes(text, dst);
        }

        public void WriteComponentForRecord(
            ComponentDefinition c,
            Chunk chunk,
            int slot,
            int row,
            HashScratch scratch,
            AssetStore? store,
            Func<uint, string>? resolver)
        {
            if (c.IsObject)
            {
                var value = chunk.GetObjectsBySlot(slot)?[row];
                var json = value is null
                    ? null
                    : (ReferenceEquals(c, SceneComponents.SceneOverrides) && value is SceneOverrideSet ov
                        ? SceneOverrides.ToCanonicalJsonForHash(ov, store)
                        : c.Serializer!.Save(value));
                WriteText(JsonUtil.ToCompactJson(json));
                return;
            }
            if (c.IsTag) return;
            var col = chunk.GetColumn(slot);
            var stride = col.StrideWords;
            WritePodWords(c.Schema, col.Words.Slice(row * stride, stride), scratch, store, resolver, forResource: false);
        }

        public void WriteResourceForHash(
            ResourceDefinition r,
            World world,
            HashScratch scratch,
            AssetStore? store,
            Func<uint, string>? resolver)
        {
            if (r.IsObject)
            {
                var value = world.GetRawResource(r);
                var json = value is null ? null : r.Serializer!.Save(value);
                WriteText(JsonUtil.ToCompactJson(json));
                return;
            }
            WritePodWords(r.Schema, world.GetResourceWords(r), scratch, store, resolver, forResource: true);
        }

        private void WritePodWords(
            ComponentSchema schema,
            ReadOnlySpan<uint> srcWords,
            HashScratch scratch,
            AssetStore? store,
            Func<uint, string>? resolver,
            bool forResource)
        {
            var stride = schema.StrideWords;
            var at = Reserve(stride);
            if (stride > 0)
            {
                srcWords.Slice(0, stride).CopyTo(_buf.AsSpan(at, stride));
            }
            var leaves = schema.HandleLeaves;
            var lazyLeaves = schema.LazyAssetLeaves;
            if (leaves.Length == 0 && lazyLeaves.Length == 0) return;

            var refs = _refs;
            refs.Clear();
            var cls = forResource ? scratch.Cls : null;
            for (var i = 0; i < leaves.Length; i++)
            {
                var leaf = leaves[i];
                var off = at + leaf.WordOffset;
                if (leaf.IsEntity)
                {
                    var idx = scratch.LookupEntity(leaf.ReadEntity(srcWords));
                    if (forResource)
                    {
                        var mapped = idx >= 0 ? new Entity((ulong)(uint)cls![idx]) : Entity.None;
                        _buf[off] = (uint)(mapped.Raw & 0xFFFF_FFFFUL) ^ leaf.Mask0;
                        _buf[off + 1] = (uint)(mapped.Raw >> 32) ^ leaf.Mask1;
                    }
                    else
                    {
                        scratch.AddTarget(idx);
                        _buf[off] = leaf.Mask0;
                        _buf[off + 1] = leaf.Mask1;
                    }
                }
                else
                {
                    var handle = _buf[off] ^ leaf.Mask0;
                    refs.Add(ResolveAssetHandle(handle, store, resolver));
                    _buf[off] = leaf.Mask0;
                }
            }
            for (var i = 0; i < lazyLeaves.Length; i++)
            {
                var lazy = lazyLeaves[i];
                var off = at + lazy.WordOffset;
                var text = (string)lazy.Field.Read(_buf.AsSpan(at, stride), lazy.WordOffset);
                _buf.AsSpan(off, lazy.WordCount).Clear();
                if (text.Length > 0)
                {
                    if (store is not null)
                    {
                        try { text = store.CanonicalRef(text); }
                        catch (ArgumentOutOfRangeException) { }
                    }
                    else
                    {
                        try
                        {
                            var (k, p) = AssetReference.Parse(text);
                            text = $"{k}:{p}";
                        }
                        catch (ArgumentOutOfRangeException) { }
                    }
                }
                refs.Add(text);
            }
            if (refs.Count > 0)
            {
                for (var i = 0; i < refs.Count; i++) WriteText(refs[i]);
                refs.Clear();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string ResolveAssetHandle(uint handle, AssetStore? store, Func<uint, string>? resolver)
        {
            if (handle == 0u) return string.Empty;
            if (resolver is not null) return resolver(handle) ?? string.Empty;
            if (store is not null) return store.ResolveCanonicalForHash(handle) ?? string.Empty;
            throw new InvalidOperationException(
                $"WorldHasher encountered non-zero Asset handle {handle} without an assetRefResolver.");
        }
    }

    private sealed class HashScratch
    {
        public (uint Link, int Rank)[] WalkStack = new (uint, int)[64];

        public Entity[] Entities = [];
        public int[] Ranks = [];
        public int EntityCount;

        public int[] EntityToIdx = [];
        public ulong[] EntityRaw = [];
        public int[] EntityMark = [];
        public int EntityMapStamp;
        public int EntityMapLen;

        public int[] ArchStamp = [];
        public int[] ArchSlotOffset = [];
        public int[] ArchSlotCount = [];
        public (int CovIdx, int ArchSlot)[] ArchSlots = [];
        public int ArchSlotsLen;
        public int CurrentArchStamp;

        public readonly WordWriter RecordWriter = new();
        public readonly WordWriter HashWriter = new();
        public int[] RecordOffsets = new int[1];
        public int[] TargetOffsets = new int[1];
        public int[] TargetData = [];
        public int TargetDataLen;

        public int[] Order = [];
        public int[] Pos = [];
        public int[] Cls = [];
        public int[] Size = [];
        public int[] Mark = [];
        public int[] ClassMark = [];
        public int[] ClassHead = [];
        public int[] ClassTail = [];
        public int[] NodeNext = [];
        public int[] TouchedClasses = [];
        public int[] SplitNodes = [];
        public int[] ChangedA = [];
        public int[] ChangedB = [];
        public int[] SigOffset = [];
        public int[] SigLength = [];
        public long[] SigBuf = [];
        public int Wave;

        public int[] NbrOffsets = new int[1];
        public int[] NbrCursor = [];
        public int[] NbrData = [];
        public int[] IncOffsets = new int[1];
        public int[] IncCursor = [];
        public int[] IncFrom = [];
        public int[] IncLeaf = [];

        public void ReleaseReferences()
        {
            RecordWriter.ClearRefs();
            HashWriter.ClearRefs();
        }

        public void PrepareEntityMap(int nextEntityIndex)
        {
            EntityMapLen = nextEntityIndex;
            if (nextEntityIndex > EntityToIdx.Length)
            {
                var next = NextCap(EntityToIdx.Length, nextEntityIndex);
                EntityToIdx = new int[next];
                EntityRaw = new ulong[next];
                EntityMark = new int[next];
            }
            if (EntityMapStamp == int.MaxValue)
            {
                Array.Clear(EntityMark, 0, EntityMark.Length);
                EntityMapStamp = 0;
            }
            EntityMapStamp++;
        }

        public void PrepareArchetypeTable(int archetypeCount)
        {
            ArchSlotsLen = 0;
            if (archetypeCount > ArchStamp.Length)
            {
                var next = NextCap(ArchStamp.Length, archetypeCount);
                ArchStamp = new int[next];
                ArchSlotOffset = new int[next];
                ArchSlotCount = new int[next];
            }
            if (CurrentArchStamp == int.MaxValue)
            {
                Array.Clear(ArchStamp, 0, ArchStamp.Length);
                CurrentArchStamp = 0;
            }
            CurrentArchStamp++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddArchSlot(int covIdx, int archSlot)
        {
            if (ArchSlotsLen >= ArchSlots.Length)
            {
                Array.Resize(ref ArchSlots, NextCap(ArchSlots.Length, ArchSlotsLen + 1));
            }
            ArchSlots[ArchSlotsLen++] = (covIdx, archSlot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddCovered(Entity e, int rank)
        {
            var i = EntityCount;
            if (i >= Entities.Length)
            {
                var next = NextCap(Entities.Length, i + 1);
                Array.Resize(ref Entities, next);
                Array.Resize(ref Ranks, next);
            }
            Entities[i] = e;
            Ranks[i] = rank;
            EntityCount = i + 1;

            var idx = e.Index;
            if (idx >= (uint)EntityToIdx.Length)
            {
                var next = NextCap(EntityToIdx.Length, (int)idx + 1);
                Array.Resize(ref EntityToIdx, next);
                Array.Resize(ref EntityRaw, next);
                Array.Resize(ref EntityMark, next);
            }
            if ((int)idx >= EntityMapLen) EntityMapLen = (int)idx + 1;
            EntityToIdx[idx] = i;
            EntityRaw[idx] = e.Raw;
            EntityMark[idx] = EntityMapStamp;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int LookupEntity(Entity e)
        {
            var idx = e.Index;
            if (idx < (uint)EntityMapLen && EntityMark[idx] == EntityMapStamp && EntityRaw[idx] == e.Raw)
            {
                return EntityToIdx[idx];
            }
            return -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddTarget(int targetIdx)
        {
            if (TargetDataLen >= TargetData.Length)
            {
                Array.Resize(ref TargetData, NextCap(TargetData.Length, TargetDataLen + 1));
            }
            TargetData[TargetDataLen++] = targetIdx;
        }

        public void EnsureNodeCapacity(int n)
        {
            var nPlus1 = n + 1;
            if (nPlus1 > RecordOffsets.Length)
            {
                var next = NextCap(RecordOffsets.Length, nPlus1);
                RecordOffsets = new int[next];
                TargetOffsets = new int[next];
                NbrOffsets = new int[next];
                IncOffsets = new int[next];
            }
            if (n > Order.Length)
            {
                var next = NextCap(Order.Length, n);
                Order = new int[next];
                Pos = new int[next];
                Cls = new int[next];
                Size = new int[next];
                Mark = new int[next];
                ClassMark = new int[next];
                ClassHead = new int[next];
                ClassTail = new int[next];
                NodeNext = new int[next];
                TouchedClasses = new int[next];
                SplitNodes = new int[next];
                ChangedA = new int[next];
                ChangedB = new int[next];
                SigOffset = new int[next];
                SigLength = new int[next];
                NbrCursor = new int[next];
                IncCursor = new int[next];
            }
        }

        public void EnsureEdgeCapacity(int nbrTotal, int incTotal)
        {
            if (nbrTotal > NbrData.Length)
            {
                NbrData = new int[NextCap(NbrData.Length, nbrTotal)];
            }
            if (incTotal > IncFrom.Length)
            {
                var next = NextCap(IncFrom.Length, incTotal);
                IncFrom = new int[next];
                IncLeaf = new int[next];
            }
        }

        public long[] EnsureSigCapacity(int needed)
        {
            Array.Resize(ref SigBuf, NextCap(SigBuf.Length, needed));
            return SigBuf;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int NextCap(int current, int needed)
        {
            var next = current == 0 ? 16 : current * 2;
            return next < needed ? needed : next;
        }
    }

    private readonly struct RecordNodeComparer(uint[] recBuf, int[] recOffsets) : IComparer<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(int a, int b)
        {
            var aOff = recOffsets[a];
            var aLen = recOffsets[a + 1] - aOff;
            var bOff = recOffsets[b];
            var bLen = recOffsets[b + 1] - bOff;
            var min = aLen < bLen ? aLen : bLen;
            if (min == 0) return aLen - bLen;
            ref var aRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(recBuf), aOff);
            ref var bRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(recBuf), bOff);
            for (var i = 0; i < min; i++)
            {
                var va = Unsafe.Add(ref aRef, i);
                var vb = Unsafe.Add(ref bRef, i);
                if (va != vb) return va < vb ? -1 : 1;
            }
            return aLen - bLen;
        }
    }

    private readonly struct SigNodeComparer(long[] sigBuf, int[] sigOffset, int[] sigLength) : IComparer<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(int a, int b)
        {
            var aLen = sigLength[a];
            var bLen = sigLength[b];
            var min = aLen < bLen ? aLen : bLen;
            if (min == 0) return aLen - bLen;
            ref var aRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(sigBuf), sigOffset[a]);
            ref var bRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(sigBuf), sigOffset[b]);
            for (var i = 0; i < min; i++)
            {
                var va = Unsafe.Add(ref aRef, i);
                var vb = Unsafe.Add(ref bRef, i);
                if (va != vb) return va < vb ? -1 : 1;
            }
            return aLen - bLen;
        }
    }

    internal static (List<Entity> Entities, List<int> Ranks) CollectCovered(World world, bool saving = false)
    {
        var scratch = _scratch;
        _scratch = null;
        scratch ??= new HashScratch();
        try
        {
            CollectCoveredInto(world, scratch, saving);
            var n = scratch.EntityCount;
            var entities = new List<Entity>(n);
            var ranks = new List<int>(n);
            for (var i = 0; i < n; i++)
            {
                entities.Add(scratch.Entities[i]);
                ranks.Add(scratch.Ranks[i]);
            }
            return (entities, ranks);
        }
        finally
        {
            _scratch = scratch;
        }
    }

    private static void CollectCoveredInto(World world, HashScratch scratch, bool saving = false)
    {
        scratch.EntityCount = 0;
        scratch.PrepareEntityMap((int)world.NextEntityIndex);

        var firstRoot = world.FirstRootLink;
        if (firstRoot == 0) return;

        var stack = scratch.WalkStack;
        var sp = 0;
        stack[sp++] = (firstRoot, 0);
        while (sp > 0)
        {
            var (link, rank) = stack[--sp];
            var idx = link - 1;
            var next = world.NextSiblingLink(idx);
            if (next != 0)
            {
                if (sp >= stack.Length)
                {
                    Array.Resize(ref stack, stack.Length * 2);
                    scratch.WalkStack = stack;
                }
                stack[sp++] = (next, rank + 1);
            }
            var alive = world.TryGetLocationByIndex(idx, out var gen, out var arch, out _, out _);
            if (saving && alive && arch!.Has(SceneComponents.Generated)) continue;
            scratch.AddCovered(Entity.FromParts(idx, gen), rank);
            if (alive && !arch!.HasSceneInstance)
            {
                var firstChild = world.FirstChildLink(idx);
                if (firstChild != 0)
                {
                    if (sp >= stack.Length)
                    {
                        Array.Resize(ref stack, stack.Length * 2);
                        scratch.WalkStack = stack;
                    }
                    stack[sp++] = (firstChild, 0);
                }
            }
        }
    }

    private static void CanonicalOrder(HashScratch scratch)
    {
        var n = scratch.EntityCount;
        if (n == 0) return;

        var recBuf = scratch.RecordWriter.Buffer;
        var recOffsets = scratch.RecordOffsets;
        var targetOffsets = scratch.TargetOffsets;
        var targetData = scratch.TargetData;

        var order = scratch.Order;
        var pos = scratch.Pos;
        var cls = scratch.Cls;
        var size = scratch.Size;

        for (var i = 0; i < n; i++) order[i] = i;
        if (n > 1)
        {
            order.AsSpan(0, n).Sort(new RecordNodeComparer(recBuf, recOffsets));
        }

        Array.Clear(size, 0, n);
        var hasDuplicate = false;
        var prevNode = 0;
        var prevOff = 0;
        var prevLen = 0;
        for (var p = 0; p < n; p++)
        {
            var i = order[p];
            var curOff = recOffsets[i];
            var curLen = recOffsets[i + 1] - curOff;
            var same = p > 0 && recBuf.AsSpan(prevOff, prevLen).SequenceEqual(recBuf.AsSpan(curOff, curLen));
            if (same) hasDuplicate = true;
            var c = same ? cls[prevNode] : p;
            cls[i] = c;
            size[c]++;
            pos[i] = p;
            prevNode = i;
            prevOff = curOff;
            prevLen = curLen;
        }
        if (!hasDuplicate) return;

        long maxLeaves = 1;
        var nbrCursor = scratch.NbrCursor;
        var incCursor = scratch.IncCursor;
        Array.Clear(nbrCursor, 0, n);
        Array.Clear(incCursor, 0, n);

        // Pass 1: count CSR degrees and maxLeaves.
        for (var i = 0; i < n; i++)
        {
            var tStart = targetOffsets[i];
            var tEnd = targetOffsets[i + 1];
            var tLen = tEnd - tStart;
            if (tLen > maxLeaves) maxLeaves = tLen;
            for (var k = tStart; k < tEnd; k++)
            {
                var t = targetData[k];
                if (t < 0) continue;
                nbrCursor[i]++;
                nbrCursor[t]++;
                incCursor[t]++;
            }
        }

        var nbrOffsets = scratch.NbrOffsets;
        var incOffsets = scratch.IncOffsets;
        var nbSum = 0;
        var incSum = 0;
        for (var i = 0; i < n; i++)
        {
            nbrOffsets[i] = nbSum;
            var nbDeg = nbrCursor[i];
            nbrCursor[i] = nbSum;
            nbSum += nbDeg;

            incOffsets[i] = incSum;
            var incDeg = incCursor[i];
            incCursor[i] = incSum;
            incSum += incDeg;
        }
        nbrOffsets[n] = nbSum;
        incOffsets[n] = incSum;

        scratch.EnsureEdgeCapacity(nbSum, incSum);
        var nbrData = scratch.NbrData;
        var incFrom = scratch.IncFrom;
        var incLeaf = scratch.IncLeaf;

        // Pass 2: fill CSR adjacency in exact insertion order.
        for (var i = 0; i < n; i++)
        {
            var tStart = targetOffsets[i];
            var tEnd = targetOffsets[i + 1];
            for (var k = tStart; k < tEnd; k++)
            {
                var t = targetData[k];
                if (t < 0) continue;
                nbrData[nbrCursor[i]++] = t;
                var ic = incCursor[t]++;
                incFrom[ic] = i;
                incLeaf[ic] = k - tStart;
                nbrData[nbrCursor[t]++] = i;
            }
        }

        var mark = scratch.Mark;
        var classMark = scratch.ClassMark;
        var classHead = scratch.ClassHead;
        var classTail = scratch.ClassTail;
        var nodeNext = scratch.NodeNext;
        var touchedClasses = scratch.TouchedClasses;
        var splitNodes = scratch.SplitNodes;
        var changed = scratch.ChangedA;
        var nextChanged = scratch.ChangedB;
        var sigOffset = scratch.SigOffset;
        var sigLength = scratch.SigLength;
        var sigBuf = scratch.SigBuf;
        var wave = scratch.Wave;

        void Refine(int changedCount)
        {
            while (changedCount > 0)
            {
                if (wave == int.MaxValue)
                {
                    Array.Clear(mark, 0, mark.Length);
                    Array.Clear(classMark, 0, classMark.Length);
                    wave = 0;
                }
                wave++;

                var touchedClassCount = 0;
                for (var ci = 0; ci < changedCount; ci++)
                {
                    var x = changed[ci];
                    var nbStart = nbrOffsets[x];
                    var nbEnd = nbrOffsets[x + 1];
                    for (var ni = nbStart; ni < nbEnd; ni++)
                    {
                        var y = nbrData[ni];
                        if (mark[y] == wave) continue;
                        var s = cls[y];
                        if (size[s] <= 1) continue;
                        mark[y] = wave;
                        nodeNext[y] = -1;
                        if (classMark[s] != wave)
                        {
                            classMark[s] = wave;
                            classHead[s] = y;
                            classTail[s] = y;
                            touchedClasses[touchedClassCount++] = s;
                        }
                        else
                        {
                            nodeNext[classTail[s]] = y;
                            classTail[s] = y;
                        }
                    }
                }

                if (touchedClassCount > 1)
                {
                    touchedClasses.AsSpan(0, touchedClassCount).Sort();
                }

                var nextChangedCount = 0;
                for (var ti = 0; ti < touchedClassCount; ti++)
                {
                    var s = touchedClasses[ti];
                    var sSize = size[s];
                    if (sSize <= 1) continue;

                    var head = classHead[s];
                    if (nodeNext[head] < 0)
                    {
                        // Fast path: unique touched node in class s splits cleanly to tail.
                        var tail = s + sSize - 1;
                        var displaced = order[tail];
                        var py = pos[head];
                        order[py] = displaced;
                        pos[displaced] = py;
                        order[tail] = head;
                        pos[head] = tail;
                        size[s] = tail - s;
                        size[tail] = 1;
                        cls[head] = tail;
                        nextChanged[nextChangedCount++] = head;
                        continue;
                    }

                    var splitTail = s + sSize;
                    var touchedCount = 0;
                    for (var y = head; y >= 0; y = nodeNext[y])
                    {
                        splitNodes[touchedCount++] = y;
                        splitTail--;
                        var displaced = order[splitTail];
                        var py = pos[y];
                        order[py] = displaced;
                        pos[displaced] = py;
                        order[splitTail] = y;
                        pos[y] = splitTail;
                    }

                    var sigPos = 0;
                    for (var k = 0; k < touchedCount; k++)
                    {
                        var i = splitNodes[k];
                        var tStart = targetOffsets[i];
                        var tLen = targetOffsets[i + 1] - tStart;
                        var incStart = incOffsets[i];
                        var incLen = incOffsets[i + 1] - incStart;
                        var totalLen = tLen + incLen;
                        if (sigPos + totalLen > sigBuf.Length)
                        {
                            sigBuf = scratch.EnsureSigCapacity(sigPos + totalLen);
                        }
                        sigOffset[i] = sigPos;
                        sigLength[i] = totalLen;
                        for (var j = 0; j < tLen; j++)
                        {
                            var t = targetData[tStart + j];
                            sigBuf[sigPos + j] = t < 0 ? -1L : cls[t];
                        }
                        var incDst = sigPos + tLen;
                        for (var j = 0; j < incLen; j++)
                        {
                            sigBuf[incDst + j] = cls[incFrom[incStart + j]] * maxLeaves + incLeaf[incStart + j];
                        }
                        if (incLen > 1)
                        {
                            sigBuf.AsSpan(incDst, incLen).Sort();
                        }
                        sigPos += totalLen;
                    }

                    splitNodes.AsSpan(0, touchedCount).Sort(new SigNodeComparer(sigBuf, sigOffset, sigLength));

                    var start = s;
                    var pSigOff = 0;
                    var pSigLen = 0;
                    for (var k = 0; k < touchedCount; k++)
                    {
                        var i = splitNodes[k];
                        var p = splitTail + k;
                        order[p] = i;
                        pos[i] = p;
                        var cSigOff = sigOffset[i];
                        var cSigLen = sigLength[i];
                        if (p > s && (k == 0 || !sigBuf.AsSpan(pSigOff, pSigLen).SequenceEqual(sigBuf.AsSpan(cSigOff, cSigLen))))
                        {
                            start = p;
                        }
                        size[start] = start == p ? 1 : size[start] + 1;
                        if (start != s)
                        {
                            cls[i] = start;
                            nextChanged[nextChangedCount++] = i;
                        }
                        pSigOff = cSigOff;
                        pSigLen = cSigLen;
                    }
                    if (splitTail > s) size[s] = splitTail - s;
                }

                (changed, nextChanged) = (nextChanged, changed);
                changedCount = nextChangedCount;
            }
        }

        for (var i = 0; i < n; i++) changed[i] = i;
        Refine(n);

        for (var s = 0; s < n;)
        {
            var sSize = size[s];
            if (sSize == 1)
            {
                s++;
                continue;
            }
            var end = s + sSize - 1;
            var x = order[s];
            var moved = order[end];
            order[s] = moved;
            pos[moved] = s;
            order[end] = x;
            pos[x] = end;
            size[s] = end - s;
            size[end] = 1;
            cls[x] = end;
            changed[0] = x;
            Refine(1);
        }

        scratch.Wave = wave;
    }

    private static void ComputeCore(
        World world,
        CachedCoverage cached,
        AssetStore? store,
        Func<uint, string>? resolver,
        HashScratch scratch)
    {
        CollectCoveredInto(world, scratch);
        var n = scratch.EntityCount;
        scratch.EnsureNodeCapacity(n);
        scratch.PrepareArchetypeTable(world.Archetypes.Count);

        var writer = scratch.RecordWriter;
        writer.Reset();
        scratch.TargetDataLen = 0;

        var covComps = cached.Components;
        var entities = scratch.Entities;
        var ranks = scratch.Ranks;
        var recOffsets = scratch.RecordOffsets;
        var targetOffsets = scratch.TargetOffsets;
        var archStampArr = scratch.ArchStamp;
        var archSlotOff = scratch.ArchSlotOffset;
        var archSlotCnt = scratch.ArchSlotCount;
        var archStamp = scratch.CurrentArchStamp;

        recOffsets[0] = 0;
        targetOffsets[0] = 0;

        for (var i = 0; i < n; i++)
        {
            var e = entities[i];
            if (!world.TryGetLocationByIndex(e.Index, out _, out var arch, out var chunk, out var row))
            {
                throw new InvalidOperationException($"Entity {e} is not alive.");
            }
            var archId = arch!.Id;
            if (archStampArr[archId] != archStamp)
            {
                archStampArr[archId] = archStamp;
                var start = scratch.ArchSlotsLen;
                var cnt = 0;
                for (var ci = 0; ci < covComps.Length; ci++)
                {
                    if (arch.TryGetSlot(covComps[ci], out var slot))
                    {
                        scratch.AddArchSlot(ci, slot);
                        cnt++;
                    }
                }
                archSlotOff[archId] = start;
                archSlotCnt[archId] = cnt;
            }

            var slotStart = archSlotOff[archId];
            var slotCount = archSlotCnt[archId];
            var archSlots = scratch.ArchSlots;

            writer.WriteU32((uint)slotCount);
            for (var k = 0; k < slotCount; k++)
            {
                var (ci, slot) = archSlots[slotStart + k];
                writer.WriteU32((uint)ci);
                writer.WriteComponentForRecord(covComps[ci], chunk!, slot, row, scratch, store, resolver);
            }
            writer.WriteU32((uint)ranks[i]);

            recOffsets[i + 1] = writer.Length;
            targetOffsets[i + 1] = scratch.TargetDataLen;
        }

        CanonicalOrder(scratch);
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
        ArgumentNullException.ThrowIfNull(world);
        var cached = GetCachedCoverage(world.Registry);
        var store = cached.HasAssetStore
            ? world.GetObjectResource<AssetStore>(AssetStore.Resource)
            : null;
        var resolver = assetRefResolver ?? (store is not null ? store.ResolveCanonicalForHash : null);

        var scratch = _scratch;
        _scratch = null;
        scratch ??= new HashScratch();
        try
        {
            ComputeCore(world, cached, store, assetRefResolver, scratch);

            var n = scratch.EntityCount;
            var entities = new List<Entity>(n);
            var entityIndex = new Dictionary<Entity, int>(n);
            var records = new uint[n][];
            var targets = new int[n][];
            var recBuf = scratch.RecordWriter.Buffer;
            var recOff = scratch.RecordOffsets;
            var tgtData = scratch.TargetData;
            var tgtOff = scratch.TargetOffsets;

            for (var i = 0; i < n; i++)
            {
                var e = scratch.Entities[i];
                entities.Add(e);
                entityIndex[e] = i;

                var rStart = recOff[i];
                var rLen = recOff[i + 1] - rStart;
                var rec = new uint[rLen];
                Array.Copy(recBuf, rStart, rec, 0, rLen);
                records[i] = rec;

                var tStart = tgtOff[i];
                var tLen = tgtOff[i + 1] - tStart;
                if (tLen == 0)
                {
                    targets[i] = [];
                }
                else
                {
                    var tgt = new int[tLen];
                    Array.Copy(tgtData, tStart, tgt, 0, tLen);
                    targets[i] = tgt;
                }
            }

            var order = n == 0 ? [] : scratch.Order.AsSpan(0, n).ToArray();
            var position = n == 0 ? [] : scratch.Cls.AsSpan(0, n).ToArray();
            return new CanonicalSnapshot(cached.Coverage, entities, entityIndex, records, targets, order, position, resolver);
        }
        finally
        {
            scratch.ReleaseReferences();
            _scratch = scratch;
        }
    }

    /// <summary>
    /// Computes the canonical 16-hex-character FNV-1a 64-bit hash of <paramref name="world"/>.
    /// Pass <paramref name="assetRefResolver"/> to map non-zero Asset handles to their canonical
    /// reference string or anonymous inline JSON representation; when omitted, uses the World's <see cref="AssetStore"/> if present.
    /// </summary>
    public static WorldHashResult Compute(World world, Func<uint, string>? assetRefResolver = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        var cached = GetCachedCoverage(world.Registry);
        var store = cached.HasAssetStore
            ? world.GetObjectResource<AssetStore>(AssetStore.Resource)
            : null;

        var scratch = _scratch;
        _scratch = null;
        scratch ??= new HashScratch();
        try
        {
            ComputeCore(world, cached, store, assetRefResolver, scratch);

            var n = scratch.EntityCount;
            var covComps = cached.Components;
            var covRes = cached.Resources;
            var writer = scratch.HashWriter;
            var hasher = Fnv1a.CreateHasher64();

            writer.Reset();
            writer.WriteU32((uint)covComps.Length);
            for (var ci = 0; ci < covComps.Length; ci++)
            {
                var c = covComps[ci];
                writer.WriteText(c.Id);
                writer.WriteU32((uint)c.Version);
            }
            writer.WriteU32((uint)n);
            hasher.Update(MemoryMarshal.AsBytes(writer.WrittenSpan));

            var order = scratch.Order;
            var cls = scratch.Cls;
            var recBuf = scratch.RecordWriter.Buffer;
            var recOff = scratch.RecordOffsets;
            var tgtData = scratch.TargetData;
            var tgtOff = scratch.TargetOffsets;
            var noneRank = unchecked((uint)Entity.None.Raw);

            for (var oi = 0; oi < n; oi++)
            {
                var i = order[oi];
                var rStart = recOff[i];
                hasher.Update(MemoryMarshal.AsBytes(recBuf.AsSpan(rStart, recOff[i + 1] - rStart)));
                var tStart = tgtOff[i];
                var tEnd = tgtOff[i + 1];
                if (tStart < tEnd)
                {
                    writer.Reset();
                    for (var k = tStart; k < tEnd; k++)
                    {
                        var t = tgtData[k];
                        writer.WriteU32(t < 0 ? noneRank : (uint)cls[t]);
                    }
                    hasher.Update(MemoryMarshal.AsBytes(writer.WrittenSpan));
                }
            }

            writer.Reset();
            writer.WriteU32((uint)covRes.Length);
            for (var ri = 0; ri < covRes.Length; ri++)
            {
                var r = covRes[ri];
                writer.WriteText(r.Id);
                writer.WriteU32((uint)r.Version);
                writer.WriteResourceForHash(r, world, scratch, store, assetRefResolver);
            }
            hasher.Update(MemoryMarshal.AsBytes(writer.WrittenSpan));

            return new WorldHashResult(hasher.Digest(), cached.Coverage.Uncovered);
        }
        finally
        {
            scratch.ReleaseReferences();
            _scratch = scratch;
        }
    }
}
