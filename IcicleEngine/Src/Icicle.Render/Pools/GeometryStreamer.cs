using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Cull;

namespace Icicle.Render.Pools;

/// <summary>Pool operations consumed by <see cref="GeometryStreamer"/> for page residency and eviction.</summary>
public interface IGeometryPageStore
{
    ulong? Budget { get; }
    GeometryPoolStats Stats();
    bool WouldFitPage(BakedMeshPage page);
    GeometryPageAllocation MountPage(GeometryMesh mesh, int localPage, BakedMeshPage page);
    void UnmountPage(GeometryMesh mesh, int localPage);
    void ReleasePage(GeometryPageAllocation alloc);
}

public readonly record struct GeometryStreamingPageStats(int Total, int Resident, int Pinned, int Loading, int Requested, int Failed);
public readonly record struct GeometryStreamingByteStats(ulong Resident, ulong? Budget = null);
public readonly record struct GeometryStreamingCounters(long Loads, long Evictions, long Hits);
public sealed record GeometryStreamingStats(
    GeometryStreamingPageStats Pages,
    GeometryStreamingByteStats Bytes,
    GeometryStreamingCounters Counters);

public sealed record GeometryStreamerOptions
{
    public required GpuSession Session { get; init; }
    public required IGeometryPageStore Geometry { get; init; }
    public required Func<uint, string, Task<byte[]>> ReadChunkAsync { get; init; }
    public int MaxConcurrentLoads { get; init; } = 4;
    public int MaxMountsPerFrame { get; init; } = 4;
    public int EvictGraceFrames { get; init; } = 2;
    public Action? OnWorkReady { get; init; }
}

/// <summary>
/// Manages GPU-driven on-demand streaming of Virtual Geometry pages:
/// non-blocking ring readback of per-page USED bits and missing-child priorities,
/// top-down dependency-ordered async chunk loading, synchronous Extract-stage mounting,
/// and bottom-up leaf-first LRU eviction under the residency budget with deferred retirement.
/// </summary>
public sealed class GeometryStreamer : IPageFeedbackSink, IDisposable
{
    private const uint FeedbackUsedBit = 0x80000000u;
    private const uint FeedbackPriorityMask = 0x7fffffffu;
    private const int StagingRingSize = 6;

    private enum PageState { Unloaded, Loading, Ready, Resident, Failed }
    private enum SlotState { Idle, Copied, Mapping }
    private enum EvictOutcome { Evicted, Waiting, None }

    private sealed class StreamedMeshEntry(uint meshKey, GeometryMesh mesh, int pageBase, int pageCount)
    {
        public readonly uint MeshKey = meshKey;
        public readonly GeometryMesh Mesh = mesh;
        public readonly int PageBase = pageBase;
        public readonly int PageCount = pageCount;
        public readonly List<StreamedPageEntry> Pages = new(pageCount);
        public bool Disposed;
    }

    private sealed class StreamedPageEntry(
        StreamedMeshEntry owner,
        int localPage,
        int globalPage,
        BakedMeshPageMeta meta,
        bool pinned,
        int initialFrame)
    {
        public readonly StreamedMeshEntry Owner = owner;
        public readonly int LocalPage = localPage;
        public readonly int GlobalPage = globalPage;
        public readonly BakedMeshPageMeta Meta = meta;
        public readonly bool Pinned = pinned;
        public PageState State = pinned ? PageState.Resident : PageState.Unloaded;
        public int ResidentChildCount;
        public uint Priority;
        public int LastUsedFrame = pinned ? initialFrame : 0;
        public BakedMeshPage? Decoded;
        public GeometryPageAllocation? Alloc;
    }

    private sealed class StagingSlot(GrowableBuffer storage)
    {
        public readonly GrowableBuffer Storage = storage;
        public SlotState State = SlotState.Idle;
        public int CopiedWords;
        public int SubmittedFrame;
    }

    private sealed class RetiredPage(GeometryPageAllocation alloc)
    {
        public readonly GeometryPageAllocation Alloc = alloc;
        public volatile bool Ready;
    }

    private readonly Lock _lock = new();
    private readonly GpuSession? _session;
    private readonly IGeometryPageStore _geometry;
    private readonly Func<uint, string, Task<byte[]>> _readChunk;
    private readonly int _maxConcurrentLoads;
    private readonly int _maxMountsPerFrame;
    private readonly int _evictGraceFrames;
    private readonly Action? _onWorkReady;
    private readonly Action<Action> _whenGpuWorkDone;

    private readonly Dictionary<uint, StreamedMeshEntry> _meshes = [];
    private readonly Dictionary<int, StreamedPageEntry> _byGlobalPage = [];
    private readonly HashSet<StreamedPageEntry> _requested = [];
    private readonly List<StreamedPageEntry> _readyQueue = [];
    private readonly List<RetiredPage> _retired = [];
    private readonly List<StagingSlot> _ring = [];
    private readonly List<StagingSlot> _pendingCopies = [];
    private readonly List<string> _failures = [];

    private int _frame;
    private int _lastFeedbackFrame = -1;
    private int _loadingCount;
    private long _residentBytes;
    private long _loads;
    private long _evictions;
    private long _hits;
    private bool _disposed;

    public GeometryStreamer(GeometryStreamerOptions options)
        : this(
            options.Session,
            options.Geometry,
            options.ReadChunkAsync,
            options.MaxConcurrentLoads,
            options.MaxMountsPerFrame,
            options.EvictGraceFrames,
            options.OnWorkReady,
            null)
    {
    }

    /// <param name="whenGpuWorkDone">Runs its argument once the GPU finished everything submitted so far; the session's queue by default.</param>
    public GeometryStreamer(
        GpuSession? session,
        IGeometryPageStore geometry,
        Func<uint, string, Task<byte[]>> readChunk,
        int maxConcurrentLoads = 4,
        int maxMountsPerFrame = 4,
        int evictGraceFrames = 2,
        Action? onWorkReady = null,
        Action<Action>? whenGpuWorkDone = null)
    {
        _session = session;
        _geometry = geometry;
        _readChunk = readChunk;
        _maxConcurrentLoads = Math.Max(1, maxConcurrentLoads);
        _maxMountsPerFrame = Math.Max(1, maxMountsPerFrame);
        _evictGraceFrames = Math.Max(0, evictGraceFrames);
        _onWorkReady = onWorkReady;
        _whenGpuWorkDone = whenGpuWorkDone
            ?? (session is not null
                ? done => session.Device.Queue.OnSubmittedWorkDoneAsync().ContinueWith(_ => done(), TaskScheduler.Default)
                : static done => done());
    }

    /// <summary>Registers a newly uploaded streamed <see cref="GeometryMesh"/> (Page 0 already pinned and resident).</summary>
    public void RegisterMesh(uint meshKey, GeometryMesh mesh)
    {
        if (mesh.PageBase is not int pageBase || mesh.PageCount is not int pageCount || mesh.Streaming is null)
            return;
        lock (_lock)
        {
            if (_disposed) return;
            if (_meshes.ContainsKey(meshKey)) UnregisterMeshLocked(meshKey);
            var entry = new StreamedMeshEntry(meshKey, mesh, pageBase, pageCount);
            for (var i = 0; i < pageCount; i++)
            {
                var meta = mesh.Streaming.Pages[i];
                var globalPage = pageBase + i;
                var pinned = i == 0;
                var page = new StreamedPageEntry(entry, i, globalPage, meta, pinned, _frame);
                entry.Pages.Add(page);
                _byGlobalPage[globalPage] = page;
            }
            _meshes[meshKey] = entry;
        }
    }

    /// <summary>Unregisters a streamed mesh before its GPU ranges are released, freeing mounted non-root pages.</summary>
    public void UnregisterMesh(uint meshKey)
    {
        lock (_lock) UnregisterMeshLocked(meshKey);
    }

    private void UnregisterMeshLocked(uint meshKey)
    {
        if (!_meshes.Remove(meshKey, out var entry)) return;
        entry.Disposed = true;
        foreach (var page in entry.Pages)
        {
            _byGlobalPage.Remove(page.GlobalPage);
            _requested.Remove(page);
            page.Decoded = null;
            if (!page.Pinned && page.State == PageState.Resident && page.Alloc is { } alloc)
            {
                _geometry.UnmountPage(entry.Mesh, page.LocalPage);
                _residentBytes -= alloc.Bytes;
                _geometry.ReleasePage(alloc);
                page.Alloc = null;
            }
            page.State = PageState.Unloaded;
        }
        for (var i = _readyQueue.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_readyQueue[i].Owner, entry))
                _readyQueue.RemoveAt(i);
        }
    }

    /// <summary>Schedules a copy pass from <paramref name="cullWork"/> into an idle <c>MAP_READ</c> ring slot.</summary>
    public void RecordFeedbackCopy(
        IGraphBuilder graph,
        string viewId,
        GraphBuffer cullWork,
        uint feedbackBaseWord,
        uint pageCount)
    {
        StagingSlot? slot;
        lock (_lock)
        {
            if (_disposed || _session is null || pageCount == 0u || _meshes.Count == 0) return;
            slot = AcquireStagingSlotLocked((int)pageCount);
            if (slot is null) return;
            slot.State = SlotState.Copied;
            slot.CopiedWords = (int)pageCount;
            slot.SubmittedFrame = _frame;
            _pendingCopies.Add(slot);
        }

        var dst = graph.ImportBuffer($"icicle.pageFeedback.{viewId}", slot.Storage.Buffer);
        var srcOffset = 4UL * feedbackBaseWord;
        var byteLen = 4UL * pageCount;
        graph.CopyPass(
            "cull_feedback",
            new PassDeclaration
            {
                Reads = [GraphAccess.Read(cullWork, GraphBufferUsage.CopySrc)],
                Writes = [GraphAccess.Write(dst, GraphBufferUsage.CopyDst)],
            },
            (encoder, r) => encoder.CopyBufferToBuffer(r.Buffer(cullWork), srcOffset, r.Buffer(dst), 0, byteLen));
        graph.Output(dst);
    }

    /// <summary>Starts non-blocking <c>MapAsync</c> readback for every feedback copy submitted in the last frame.</summary>
    public void OnSubmitted()
    {
        StagingSlot[] slots;
        lock (_lock)
        {
            if (_disposed || _pendingCopies.Count == 0)
            {
                _pendingCopies.Clear();
                return;
            }
            slots = [.. _pendingCopies];
            _pendingCopies.Clear();
            foreach (var s in slots) s.State = SlotState.Mapping;
        }

        foreach (var slot in slots)
        {
            var words = slot.CopiedWords;
            var submittedFrame = slot.SubmittedFrame;
            var buffer = slot.Storage.Buffer;
            var byteLen = 4UL * (ulong)words;
            _ = MapFeedbackSlotAsync(slot, buffer, words, byteLen, submittedFrame);
        }
    }

    private async Task MapFeedbackSlotAsync(StagingSlot slot, IGpuBuffer buffer, int words, ulong byteLen, int submittedFrame)
    {
        try
        {
            await buffer.MapAsync(GpuMapMode.Read, 0, byteLen).ConfigureAwait(false);
            uint[] copy;
            bool disposed;
            lock (_lock) disposed = _disposed;
            if (disposed)
            {
                try { buffer.Unmap(); } catch { }
                buffer.Destroy();
                buffer.Dispose();
                return;
            }
            copy = new uint[words];
            MemoryMarshal.Cast<byte, uint>(buffer.GetMappedRange(0, byteLen)).CopyTo(copy);
            buffer.Unmap();
            lock (_lock) slot.State = SlotState.Idle;
            ProcessFeedback(copy, submittedFrame);
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                slot.State = SlotState.Idle;
                if (!_disposed) _failures.Add($"Reading back page feedback failed: {ex.Message}");
            }
        }
    }

    /// <summary>Ingests a page-feedback word array for <paramref name="submittedFrame"/> and schedules top-down loads.</summary>
    public void ProcessFeedback(ReadOnlySpan<uint> words, int submittedFrame)
    {
        List<StreamedPageEntry>? toLoad;
        lock (_lock)
        {
            if (_disposed) return;
            if (submittedFrame > _lastFeedbackFrame)
            {
                foreach (var p in _requested) p.Priority = 0u;
                _requested.Clear();
                _lastFeedbackFrame = submittedFrame;
            }

            var isLatestFrame = submittedFrame == _lastFeedbackFrame;
            for (var g = 0; g < words.Length; g++)
            {
                var w = words[g];
                if (w == 0u) continue;
                if (!_byGlobalPage.TryGetValue(g, out var page) || page.Owner.Disposed) continue;
                if ((w & FeedbackUsedBit) != 0u)
                {
                    if (submittedFrame > page.LastUsedFrame) page.LastUsedFrame = submittedFrame;
                    _hits++;
                }
                if (!isLatestFrame) continue;
                var prio = w & FeedbackPriorityMask;
                if (prio > 0u && page.State is not (PageState.Resident or PageState.Failed))
                {
                    if (prio > page.Priority) page.Priority = prio;
                    _requested.Add(page);
                }
            }
            toLoad = CollectLoadsToStartLocked();
        }
        LaunchLoads(toLoad);
    }

    /// <summary>
    /// Runs synchronously during Extract: drains retired GPU page allocations, mounts ready pages
    /// (evicting LRU non-root leaf pages if over budget), tops up async chunk loads, and logs
    /// load failures recorded since the last call to <paramref name="log"/>.
    /// </summary>
    public void Tick(ISystemLogger? log = null)
    {
        bool notifyReady;
        List<StreamedPageEntry>? toLoad;
        string[]? failures = null;
        lock (_lock)
        {
            if (_disposed) return;
            _frame++;
            DrainRetiredLocked();
            notifyReady = MountReadyPagesLocked();
            toLoad = CollectLoadsToStartLocked();
            if (log is not null && _failures.Count > 0)
            {
                failures = [.. _failures];
                _failures.Clear();
            }
        }
        if (failures is not null)
        {
            foreach (var failure in failures) log!.Error(failure);
        }
        LaunchLoads(toLoad);
        if (notifyReady) _onWorkReady?.Invoke();
    }

    public GeometryStreamingStats Stats()
    {
        lock (_lock)
        {
            int total = 0, resident = 0, pinned = 0, loading = 0, failed = 0;
            foreach (var page in _byGlobalPage.Values)
            {
                total++;
                if (page.State == PageState.Resident) resident++;
                if (page.Pinned) pinned++;
                if (page.State == PageState.Loading) loading++;
                if (page.State == PageState.Failed) failed++;
            }
            return new GeometryStreamingStats(
                new GeometryStreamingPageStats(total, resident, pinned, loading, _requested.Count, failed),
                new GeometryStreamingByteStats((ulong)Math.Max(0L, _residentBytes), _geometry.Budget),
                new GeometryStreamingCounters(_loads, _evictions, _hits));
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingCopies.Clear();
            _readyQueue.Clear();
            _requested.Clear();
            _retired.Clear();
            foreach (var entry in _meshes.Values) entry.Disposed = true;
            _meshes.Clear();
            _byGlobalPage.Clear();
            foreach (var slot in _ring)
            {
                if (slot.State != SlotState.Mapping) slot.Storage.Dispose();
            }
            _ring.Clear();
        }
    }

    private StagingSlot? AcquireStagingSlotLocked(int words)
    {
        StagingSlot? slot = null;
        foreach (var s in _ring)
        {
            if (s.State == SlotState.Idle) { slot = s; break; }
        }
        if (slot is null && _ring.Count < StagingRingSize && _session is not null)
        {
            slot = new StagingSlot(new GrowableBuffer(
                _session,
                "icicle.pageFeedback.staging",
                GpuBufferUsage.CopyDst | GpuBufferUsage.MapRead));
            _ring.Add(slot);
        }
        var bytes = 4UL * (ulong)Math.Max(64, words);
        if (slot is not null && slot.Storage.Size < bytes)
            slot.Storage.Grow(Math.Max(bytes, 2UL * slot.Storage.Size));
        return slot;
    }

    private static StreamedPageEntry? FindLoadCandidate(StreamedPageEntry page)
    {
        foreach (var depIdx in page.Meta.Deps)
        {
            if ((uint)depIdx >= (uint)page.Owner.Pages.Count) continue;
            var dep = page.Owner.Pages[depIdx];
            if (dep.State == PageState.Resident) continue;
            if (dep.State == PageState.Unloaded) return FindLoadCandidate(dep);
            return null;
        }
        return page.State == PageState.Unloaded ? page : null;
    }

    private List<StreamedPageEntry>? CollectLoadsToStartLocked()
    {
        if (_disposed || _loadingCount >= _maxConcurrentLoads || _requested.Count == 0)
            return null;
        var ordered = _requested.ToList();
        ordered.Sort(static (a, b) =>
        {
            var p = b.Priority.CompareTo(a.Priority);
            return p != 0 ? p : a.GlobalPage.CompareTo(b.GlobalPage);
        });
        List<StreamedPageEntry>? started = null;
        foreach (var req in ordered)
        {
            if (_loadingCount >= _maxConcurrentLoads) break;
            var target = FindLoadCandidate(req);
            if (target is null || string.IsNullOrEmpty(target.Meta.ChunkId)) continue;
            target.State = PageState.Loading;
            _loadingCount++;
            started ??= [];
            started.Add(target);
        }
        return started;
    }

    private void LaunchLoads(List<StreamedPageEntry>? targets)
    {
        if (targets is null) return;
        foreach (var target in targets)
            _ = LoadPageAsync(target);
    }

    private async Task LoadPageAsync(StreamedPageEntry target)
    {
        var owner = target.Owner;
        try
        {
            var bytes = await _readChunk(owner.MeshKey, target.Meta.ChunkId).ConfigureAwait(false);
            var decoded = BakedMeshCodec.DecodePage(bytes);
            List<StreamedPageEntry>? nextLoads;
            bool notify;
            lock (_lock)
            {
                _loadingCount--;
                if (_disposed || owner.Disposed) return;
                target.Decoded = decoded;
                target.State = PageState.Ready;
                _readyQueue.Add(target);
                notify = true;
                nextLoads = CollectLoadsToStartLocked();
            }
            if (notify) _onWorkReady?.Invoke();
            LaunchLoads(nextLoads);
        }
        catch (Exception ex)
        {
            List<StreamedPageEntry>? nextLoads;
            lock (_lock)
            {
                _loadingCount--;
                if (_disposed || owner.Disposed) return;
                // Terminal until the mesh is registered again: feedback never re-requests a failed page.
                target.State = PageState.Failed;
                target.Priority = 0u;
                _failures.Add(
                    $"Streamed page {target.LocalPage} (chunk \"{target.Meta.ChunkId}\") of mesh handle {owner.MeshKey} failed to load: {ex.Message}");
                _requested.Remove(target);
                _requested.RemoveWhere(req => DependsOn(req, target));
                nextLoads = CollectLoadsToStartLocked();
            }
            LaunchLoads(nextLoads);
        }
    }

    private static bool DependsOn(StreamedPageEntry page, StreamedPageEntry candidate)
    {
        if (ReferenceEquals(page, candidate)) return true;
        foreach (var depIdx in page.Meta.Deps)
        {
            if ((uint)depIdx < (uint)page.Owner.Pages.Count && DependsOn(page.Owner.Pages[depIdx], candidate))
                return true;
        }
        return false;
    }

    private static bool DepsResident(StreamedPageEntry page)
    {
        foreach (var depIdx in page.Meta.Deps)
        {
            if ((uint)depIdx >= (uint)page.Owner.Pages.Count ||
                page.Owner.Pages[depIdx].State != PageState.Resident)
            {
                return false;
            }
        }
        return true;
    }

    private static void CollectAncestors(StreamedPageEntry page, HashSet<StreamedPageEntry> acc)
    {
        foreach (var depIdx in page.Meta.Deps)
        {
            if ((uint)depIdx >= (uint)page.Owner.Pages.Count) continue;
            var dep = page.Owner.Pages[depIdx];
            if (acc.Add(dep)) CollectAncestors(dep, acc);
        }
    }

    private EvictOutcome EvictForLocked(StreamedPageEntry target, BakedMeshPage payload)
    {
        var protectedPages = new HashSet<StreamedPageEntry> { target };
        CollectAncestors(target, protectedPages);

        var needVerts = payload.Positions.Length / 3;
        var needSlots = payload.ClusterVertices.Length;
        var needTriWords = (payload.ClusterTriangles.Length + 3) / 4;

        int retiredVerts = 0, retiredSlots = 0, retiredTriWords = 0;
        foreach (var r in _retired)
        {
            retiredVerts += r.Alloc.VertexCount;
            retiredSlots += r.Alloc.SlotCount;
            retiredTriWords += r.Alloc.TriangleWordCount;
        }

        var stats = _geometry.Stats();
        int FreeOf(string name) => stats.Streams.TryGetValue(name, out var s) ? s.LargestFree : 0;
        bool Covers() =>
            (FreeOf("vertices") >= needVerts || retiredVerts >= needVerts) &&
            (FreeOf("staticVertices") >= needVerts || retiredVerts >= needVerts) &&
            (FreeOf("slots") >= needSlots || retiredSlots >= needSlots) &&
            (FreeOf("triangleWords") >= needTriWords || retiredTriWords >= needTriWords);

        if (_retired.Count > 0 && Covers()) return EvictOutcome.Waiting;

        var evictable = new List<StreamedPageEntry>();
        foreach (var page in _byGlobalPage.Values)
        {
            if (page.Pinned ||
                page.State != PageState.Resident ||
                page.ResidentChildCount > 0 ||
                page.LastUsedFrame >= _frame - _evictGraceFrames ||
                _requested.Contains(page) ||
                page.Priority > 0u ||
                protectedPages.Contains(page))
            {
                continue;
            }
            evictable.Add(page);
        }
        evictable.Sort(static (a, b) =>
        {
            var u = a.LastUsedFrame.CompareTo(b.LastUsedFrame);
            return u != 0 ? u : b.GlobalPage.CompareTo(a.GlobalPage);
        });

        var evicted = 0;
        foreach (var victim in evictable)
        {
            if (evicted > 0 && Covers()) break;
            if (victim.Alloc is not { } alloc) continue;
            _geometry.UnmountPage(victim.Owner.Mesh, victim.LocalPage);
            victim.State = PageState.Unloaded;
            victim.Alloc = null;
            _residentBytes -= alloc.Bytes;
            foreach (var depIdx in victim.Meta.Deps)
            {
                if ((uint)depIdx < (uint)victim.Owner.Pages.Count &&
                    victim.Owner.Pages[depIdx].ResidentChildCount > 0)
                {
                    victim.Owner.Pages[depIdx].ResidentChildCount--;
                }
            }
            _evictions++;
            evicted++;
            retiredVerts += alloc.VertexCount;
            retiredSlots += alloc.SlotCount;
            retiredTriWords += alloc.TriangleWordCount;
            RetireLocked(alloc);
        }

        if (evicted > 0) return EvictOutcome.Evicted;
        return _retired.Count > 0 ? EvictOutcome.Waiting : EvictOutcome.None;
    }

    private void RetireLocked(GeometryPageAllocation alloc)
    {
        var item = new RetiredPage(alloc);
        _retired.Add(item);
        _whenGpuWorkDone(() =>
        {
            item.Ready = true;
            bool notify;
            lock (_lock) notify = !_disposed && _readyQueue.Count > 0;
            if (notify) _onWorkReady?.Invoke();
        });
    }

    private void DrainRetiredLocked()
    {
        var kept = 0;
        for (var i = 0; i < _retired.Count; i++)
        {
            var item = _retired[i];
            if (item.Ready) _geometry.ReleasePage(item.Alloc);
            else _retired[kept++] = item;
        }
        if (kept < _retired.Count)
            _retired.RemoveRange(kept, _retired.Count - kept);
    }

    private bool MountReadyPagesLocked()
    {
        if (_readyQueue.Count == 0) return false;
        _readyQueue.Sort(static (a, b) =>
        {
            var d = (DepsResident(b) ? 1 : 0).CompareTo(DepsResident(a) ? 1 : 0);
            if (d != 0) return d;
            var p = b.Priority.CompareTo(a.Priority);
            return p != 0 ? p : a.LocalPage.CompareTo(b.LocalPage);
        });

        var mounted = 0;
        var i = 0;
        while (i < _readyQueue.Count && mounted < _maxMountsPerFrame)
        {
            var page = _readyQueue[i];
            if (page.Owner.Disposed || page.Decoded is null || page.State != PageState.Ready)
            {
                _readyQueue.RemoveAt(i);
                continue;
            }
            if (!DepsResident(page))
            {
                i++;
                continue;
            }
            if (!_geometry.WouldFitPage(page.Decoded))
            {
                var outcome = EvictForLocked(page, page.Decoded);
                if (outcome is EvictOutcome.Evicted or EvictOutcome.Waiting)
                {
                    i++;
                    continue;
                }
                page.Decoded = null;
                page.State = PageState.Unloaded;
                page.Priority = 0u;
                _requested.Remove(page);
                _readyQueue.RemoveAt(i);
                continue;
            }
            var alloc = _geometry.MountPage(page.Owner.Mesh, page.LocalPage, page.Decoded);
            page.Alloc = alloc;
            page.Decoded = null;
            page.State = PageState.Resident;
            page.LastUsedFrame = _frame;
            page.Priority = 0u;
            _requested.Remove(page);
            foreach (var depIdx in page.Meta.Deps)
            {
                if ((uint)depIdx < (uint)page.Owner.Pages.Count)
                    page.Owner.Pages[depIdx].ResidentChildCount++;
            }
            _residentBytes += alloc.Bytes;
            _loads++;
            mounted++;
            _readyQueue.RemoveAt(i);
        }

        return mounted > 0 && (_readyQueue.Count > 0 || _loadingCount > 0);
    }
}
