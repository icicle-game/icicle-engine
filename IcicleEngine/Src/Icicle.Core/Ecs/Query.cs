using System.Runtime.CompilerServices;

namespace Icicle.Core;

public enum QueryAccess
{
    Read,
    Write,
    Optional,
}

public sealed record QueryTerm(ComponentDefinition Component, QueryAccess Access)
{
    public static QueryTerm Read(ComponentDefinition component) => new(component, QueryAccess.Read);

    /// <summary>Writes <paramref name="component"/>. Not a parent: the World keeps the children of every Entity in order, and a written row would pass it by.</summary>
    public static QueryTerm Write(ComponentDefinition component) => ReferenceEquals(component, CoreComponents.ChildOf)
        ? throw new ArgumentException($"A Query cannot write \"{component.Id}\": set the parent with Commands or World.")
        : new(component, QueryAccess.Write);

    public static QueryTerm Opt(ComponentDefinition component) => new(component, QueryAccess.Optional);
}

public sealed record QueryFilter(
    IReadOnlyList<ComponentDefinition>? With = null,
    IReadOnlyList<ComponentDefinition>? Without = null,
    IReadOnlyList<ComponentDefinition>? Changed = null);

public sealed record QuerySpec(
    IReadOnlyList<QueryTerm> Terms,
    QueryFilter? Filter = null,
    bool IsParallel = false,
    int? SlicePartitions = null);

public readonly record struct QuerySlice(Archetype Archetype, Chunk Chunk, int From, int To);

public struct RowLocation
{
    public Chunk? Chunk;
    public int Row;
}

/// <summary>Reusable row accessor passed to <see cref="Query.ForEach"/> or returned by <see cref="Query.Get"/>.</summary>
public sealed class RowCursor
{
    private readonly HashSet<ComponentDefinition> _writable;

    internal RowCursor(HashSet<ComponentDefinition> writable) => _writable = writable;

    public Chunk Chunk { get; internal set; } = null!;
    public int Row { get; internal set; }

    public bool Has(ComponentDefinition component) => Chunk.Archetype.Has(component);

    public ColumnView GetColumn(ComponentDefinition component) =>
        Chunk.TryGetColumn(component, out var view)
            ? view
            : throw new InvalidOperationException($"Chunk does not contain POD component \"{component.Id}\".");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get<T>(ComponentDefinition<T> component) where T : unmanaged =>
        GetColumn(component).Get<T>(Row);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set<T>(ComponentDefinition<T> component, in T value) where T : unmanaged
    {
        if (!_writable.Contains(component))
            throw new InvalidOperationException($"Component \"{component.Id}\" is not writable in this Query.");
        GetColumn(component).Set(Row, in value);
    }

    public Dictionary<string, object?>? Read(ComponentDefinition component)
    {
        if (!Chunk.Archetype.TryGetSlot(component, out var slot)) return null;
        if (component.IsTag) return new Dictionary<string, object?>(StringComparer.Ordinal);
        var col = Chunk.GetColumn(slot);
        return component.Schema.ReadRecord(col.Words, Row * col.StrideWords);
    }

    public object GetField(ComponentDefinition component, string fieldName)
    {
        var slot = Chunk.Archetype.GetSlot(component);
        var col = Chunk.GetColumn(slot);
        var field = component.Schema.GetField(fieldName);
        return field.Field.Read(col.Words, Row * col.StrideWords + field.WordOffset);
    }

    /// <summary>One field as a <typeparamref name="T"/>; an array of numbers or asset handles as a <c>float[]</c>, <c>int[]</c> or <c>uint[]</c>.</summary>
    public T GetField<T>(ComponentDefinition component, string fieldName)
    {
        var value = GetField(component, fieldName);
        if (value is object[] items && default(T) is null && typeof(T) != typeof(object[]))
        {
            if (typeof(T) == typeof(uint[])) value = Array.ConvertAll(items, static i => (uint)i);
            else if (typeof(T) == typeof(int[])) value = Array.ConvertAll(items, static i => (int)i);
            else if (typeof(T) == typeof(float[])) value = Array.ConvertAll(items, static i => (float)i);
        }
        return (T)value;
    }

    public void SetField(ComponentDefinition component, string fieldName, object value)
    {
        if (!_writable.Contains(component))
            throw new InvalidOperationException($"Component \"{component.Id}\" is not writable in this Query.");
        var slot = Chunk.Archetype.GetSlot(component);
        var col = Chunk.GetColumn(slot);
        var field = component.Schema.GetField(fieldName);
        field.Field.Write(col.Words, Row * col.StrideWords + field.WordOffset, value);
    }

    public T? GetObject<T>(ComponentDefinition component)
    {
        var arr = Chunk.GetObjects(component);
        return arr is null ? default : (T?)arr[Row];
    }

    public void SetObject<T>(ComponentDefinition component, T? value)
    {
        if (!_writable.Contains(component))
            throw new InvalidOperationException($"Component \"{component.Id}\" is not writable in this Query.");
        var arr = Chunk.GetObjects(component)
            ?? throw new InvalidOperationException($"Chunk does not contain Object component \"{component.Id}\".");
        arr[Row] = value;
    }
}

/// <summary>
/// Stateful Archetype/Chunk Query with chunk-granularity 32-bit wrap-safe <c>Changed</c> filtering
/// and deterministic interleaved round-robin slicing.
/// </summary>
public sealed class Query
{
    /// <summary>Ticks older than this are clamped so 32-bit signed difference never wraps falsely.</summary>
    public const uint MaxTickAge = 1u << 30;

    /// <summary>Target slice count beyond which Chunks are not split further.</summary>
    public const int EnoughSlices = 512;

    /// <summary>Minimum row alignment for parallel chunk splits (16 rows &gt;= 64 bytes per column to avoid cache-line false sharing).</summary>
    public const int MinSliceRows = 16;

    private sealed record ArchetypeMatch(
        Archetype Archetype,
        int[] WriteSlots,
        ComponentDefinition[] WriteComponents,
        int[] ChangedSlots);

    private readonly World _world;
    private readonly QuerySpec _spec;
    private readonly HashSet<ComponentDefinition> _writable = new(ReferenceEqualityComparer.Instance);
    private readonly ComponentDefinition[] _required;
    private readonly ComponentDefinition[] _excluded;
    private readonly ComponentDefinition[] _changed;
    private readonly RowCursor _sharedCursor;
    private readonly bool _isFork;

    private int _matchedArchetypeCount;
    private readonly List<ArchetypeMatch> _matches;
    private readonly Dictionary<Archetype, ArchetypeMatch?> _matchCache;

    private bool _hasRun;
    private uint _tick;
    private uint? _lastRun;

    // Cached Any() state.
    private bool _anyCached;
    private uint _anyTick;
    private uint? _anyLastRun;
    private int _anyRevision = -1;
    private int _anyStamps = -1;

    // Cached slice list.
    private int _sliceStructure = -1;
    private int _slicePartitions;
    private IReadOnlyList<QuerySlice> _slices = [];

    internal Query(World world, QuerySpec spec)
    {
        _world = world;
        _spec = spec;
        var req = new List<ComponentDefinition>();
        foreach (var term in spec.Terms)
        {
            if (term.Access == QueryAccess.Write) _writable.Add(term.Component);
            if (term.Access != QueryAccess.Optional) req.Add(term.Component);
        }
        if (spec.Filter?.With is not null) req.AddRange(spec.Filter.With);
        if (spec.Filter?.Changed is not null) req.AddRange(spec.Filter.Changed);
        _required = req.Distinct(ReferenceEqualityComparer.Instance).Cast<ComponentDefinition>().ToArray();
        _excluded = spec.Filter?.Without is null ? [] : [.. spec.Filter.Without];
        _changed = spec.Filter?.Changed is null ? [] : [.. spec.Filter.Changed];
        _sharedCursor = new RowCursor(_writable);
        _matches = [];
        _matchCache = new Dictionary<Archetype, ArchetypeMatch?>(ReferenceEqualityComparer.Instance);
    }

    private Query(Query parent, uint tick, uint? lastRun, QuerySlice? only)
    {
        parent.SyncMatches();
        _world = parent._world;
        _spec = parent._spec;
        _writable = parent._writable;
        _required = parent._required;
        _excluded = parent._excluded;
        _changed = parent._changed;
        _sharedCursor = new RowCursor(_writable);
        _isFork = true;
        _matchedArchetypeCount = parent._matchedArchetypeCount;
        _matches = parent._matches;
        _matchCache = parent._matchCache;
        _hasRun = true;
        _tick = tick;
        _lastRun = lastRun;
        Only = only;
        SeenAt = parent.SeenAt;
        WrittenBesideSlices = parent.WrittenBesideSlices;
    }

    internal World World => _world;
    public QuerySpec Spec => _spec;
    public uint? LastRun => _lastRun;
    internal QuerySlice? Only { get; set; }

    /// <summary>
    /// The first comparison of the World that the System of this Query has not seen the outcome of, 0 for none: what differed since
    /// counts as changed, whenever it was written.
    /// </summary>
    internal int SeenAt { get; set; }

    /// <summary>The parallel System that has this Query, when it writes with it and splits another; null for any other Query.</summary>
    internal string? WrittenBesideSlices { get; set; }

    /// <summary>Creates a lightweight thread-local view sharing the parent's matched archetype tables without rescanning.</summary>
    internal Query Fork(uint tick, uint? lastRun, QuerySlice? only = null) =>
        new(this, tick, lastRun, only);

    /// <summary>Rebinds an existing forked view to a new tick/slice window without allocating.</summary>
    internal void ResetFork(Query parent, uint tick, uint? lastRun, QuerySlice? only = null)
    {
        _matchedArchetypeCount = parent._matchedArchetypeCount;
        _hasRun = true;
        _tick = tick;
        _lastRun = lastRun;
        Only = only;
        SeenAt = parent.SeenAt;
    }

    public void Begin()
    {
        var current = _world.Tick;
        if (!_hasRun)
        {
            _hasRun = true;
            _lastRun = null;
            _tick = current;
        }
        else if (_tick != current)
        {
            _lastRun = _tick;
            _tick = current;
        }
    }

    /// <summary>A Query that no System runs has no last run, and what it writes counts as written now, however long it is kept.</summary>
    private void Touch()
    {
        if (!_hasRun) _tick = _world.Tick;
    }

    /// <summary>When the System that has it ran last and the time before, which <c>Changed</c> goes by.</summary>
    internal (bool HasRun, uint Tick, uint? LastRun) Runs
    {
        get => (_hasRun, _tick, _lastRun);
        set => (_hasRun, _tick, _lastRun) = value;
    }

    /// <summary>Forgets the last run, so everything there counts as changed in the next one.</summary>
    internal void StartOver() => (_hasRun, _lastRun) = (false, null);

    public void Resume(uint? previousLastRun, uint? tickOverride = null)
    {
        _hasRun = true;
        _tick = tickOverride ?? _world.Tick;
        _lastRun = previousLastRun;
    }

    internal void SyncMatches()
    {
        var all = _world.Archetypes;
        if (_matchedArchetypeCount >= all.Count) return;
        if (_isFork) return;
        while (_matchedArchetypeCount < all.Count)
        {
            var a = all[_matchedArchetypeCount++];
            var m = TryMatch(a);
            _matchCache[a] = m;
            if (m is not null) _matches.Add(m);
        }
    }

    private ArchetypeMatch? MatchOf(Archetype a)
    {
        SyncMatches();
        return _matchCache.TryGetValue(a, out var m) ? m : null;
    }

    private ArchetypeMatch? TryMatch(Archetype a)
    {
        foreach (var r in _required)
        {
            if (!a.Has(r)) return null;
        }
        foreach (var ex in _excluded)
        {
            if (a.Has(ex)) return null;
        }
        var writeSlots = new List<int>();
        var writeComps = new List<ComponentDefinition>();
        foreach (var w in _writable)
        {
            if (a.TryGetSlot(w, out var slot))
            {
                writeSlots.Add(slot);
                writeComps.Add(w);
            }
        }
        var changedSlots = new int[_changed.Length];
        for (var i = 0; i < _changed.Length; i++)
        {
            changedSlots[i] = a.GetSlot(_changed[i]);
        }
        return new ArchetypeMatch(a, [.. writeSlots], [.. writeComps], changedSlots);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsTickChanged(uint chunkTick, uint? lastRun) =>
        !lastRun.HasValue || unchecked((int)(chunkTick - lastRun.Value)) > 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool PassesChanged(Chunk chunk, ArchetypeMatch match)
    {
        if (match.ChangedSlots.Length == 0 || !_lastRun.HasValue) return true;
        var last = _lastRun.Value;
        var ticks = chunk.Ticks;
        foreach (var slot in match.ChangedSlots)
        {
            if (unchecked((int)(Volatile.Read(ref ticks[slot]) - last)) <= 0 && (SeenAt == 0 || !chunk.DiffersSince(slot, SeenAt))) return false;
        }
        return true;
    }

    private bool ReachAndStamp(Chunk chunk, ArchetypeMatch match)
    {
        if (chunk.Length == 0 || !PassesChanged(chunk, match)) return false;
        if (match.WriteSlots.Length > 0)
        {
            var ticks = chunk.Ticks;
            for (var i = 0; i < match.WriteSlots.Length; i++)
            {
                var slot = match.WriteSlots[i];
                ref var cell = ref ticks[slot];
                if (Volatile.Read(ref cell) != _tick && Interlocked.Exchange(ref cell, _tick) != _tick)
                {
                    _world.BumpStamp(match.WriteComponents[i]);
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Calls <paramref name="visitor"/> with every Chunk that matches, its first row and the row after its last; the Components
    /// that the Query writes count as changed there.
    /// </summary>
    public void ForEachChunk(Action<Chunk, int, int> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if (Only is not null)
        {
            for (var walk = Walk(); walk.MoveNext();) visitor(walk.Chunk, walk.From, walk.To);
            return;
        }
        // Most Systems of the engine come through here, and the compiler makes less of the same loop over a ChunkWalk.
        Enter();
        foreach (var match in _matches)
        {
            var archetype = match.Archetype;
            var moves = archetype.Moves;
            foreach (var chunk in archetype.ChunkList)
            {
                if (!ReachAndStamp(chunk, match)) continue;
                visitor(chunk, 0, chunk.Length);
                if (archetype.Moves != moves) ChunkWalk.ThrowMoved();
            }
        }
    }

    /// <summary>The Chunks this Query reaches, one at a time. Reaching one marks what the Query writes as changed.</summary>
    internal ChunkWalk Walk()
    {
        Enter();
        return new ChunkWalk(this);
    }

    private void Enter()
    {
        if (WrittenBesideSlices is { } system)
            throw new InvalidOperationException($"System \"{system}\" is parallel, and every worker would write all rows of this Query, which is not the one it splits: write single rows with TryGet, or do it in a System of its own.");
        Touch();
        if (Only is null) SyncMatches();
    }

    internal struct ChunkWalk
    {
        private readonly Query _query;
        private List<ArchetypeMatch>.Enumerator _matches;
        private List<Chunk>.Enumerator _chunks;
        private ArchetypeMatch? _match;
        private Archetype? _archetype;
        private int _moves;
        private bool _done;

        internal ChunkWalk(Query query)
        {
            _query = query;
            _matches = query._matches.GetEnumerator();
        }

        public Chunk Chunk { get; private set; } = null!;
        public int From { get; private set; }
        public int To { get; private set; }

        /// <summary>True, unless an Entity came to or left the Archetype that is walked since the walk came to it: then a row may hold another Entity than it did.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool Unmoved()
        {
            if (_archetype is not null && _archetype.Moves != _moves) ThrowMoved();
            return true;
        }

        internal static void ThrowMoved() => throw new InvalidOperationException(
            "The rows of this Query moved while a loop went over them, because an Entity was spawned or despawned or gained or lost a Component: leave that to Commands, or collect the Entities first.");

        public bool MoveNext()
        {
            if (_query.Only is { } only)
            {
                if (_done) return false;
                _done = true;
                (Chunk, From, To) = (only.Chunk, only.From, only.To);
                return _query.MatchOf(only.Archetype) is { } match && From < To && _query.ReachAndStamp(Chunk, match);
            }
            while (true)
            {
                while (_match is not null && _chunks.MoveNext())
                {
                    if (!_query.ReachAndStamp(_chunks.Current, _match)) continue;
                    (Chunk, To) = (_chunks.Current, _chunks.Current.Length);
                    return true;
                }
                if (!_matches.MoveNext()) return false;
                _match = _matches.Current;
                (_archetype, _moves) = (_match.Archetype, _match.Archetype.Moves);
                _chunks = _archetype.ChunkList.GetEnumerator();
            }
        }
    }

    public void ForEach(Action<Entity, RowCursor> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        for (var walk = Walk(); walk.Unmoved() && walk.MoveNext();)
        {
            _sharedCursor.Chunk = walk.Chunk;
            for (var row = walk.From; walk.Unmoved() && row < walk.To; row++)
            {
                _sharedCursor.Row = row;
                visitor(walk.Chunk.AllEntities[row], _sharedCursor);
            }
        }
    }

    public bool Has(Entity entity)
    {
        Touch();
        if (!_world.TryLocate(entity, out var arch, out var chunk, out var row)) return false;
        if (Only is { } only && (!ReferenceEquals(only.Chunk, chunk) || row < only.From || row >= only.To))
            return false;
        var match = MatchOf(arch);
        return match is not null && PassesChanged(chunk, match);
    }

    public RowCursor? Get(Entity entity)
    {
        Touch();
        if (!_world.TryLocate(entity, out var arch, out var chunk, out var row)) return null;
        if (Only is { } only && (!ReferenceEquals(only.Chunk, chunk) || row < only.From || row >= only.To))
            return null;
        var match = MatchOf(arch);
        if (match is null || !ReachAndStamp(chunk, match)) return null;
        return new RowCursor(_writable) { Chunk = chunk, Row = row };
    }

    public bool Locate(Entity entity, ref RowLocation location)
    {
        Touch();
        if (!_world.TryLocate(entity, out var arch, out var chunk, out var row)) return false;
        if (Only is { } only && (!ReferenceEquals(only.Chunk, chunk) || row < only.From || row >= only.To))
            return false;
        var match = MatchOf(arch);
        if (match is null || !ReachAndStamp(chunk, match)) return false;
        location.Chunk = chunk;
        location.Row = row;
        return true;
    }

    public bool Any()
    {
        Touch();
        var stampSum = 0;
        foreach (var c in _changed) stampSum = unchecked(stampSum + _world.GetStampCount(c));
        var rev = _world.Revision;
        if (Only is null &&
            _anyRevision == rev &&
            _anyTick == _tick &&
            _anyLastRun == _lastRun &&
            _anyStamps == stampSum)
        {
            return _anyCached;
        }
        var found = false;
        if (Only is { } only)
        {
            var match = MatchOf(only.Archetype);
            found = match is not null && only.From < only.To && PassesChanged(only.Chunk, match);
            return found;
        }
        SyncMatches();
        foreach (var match in _matches)
        {
            foreach (var chunk in match.Archetype.ChunkList)
            {
                if (chunk.Length > 0 && PassesChanged(chunk, match))
                {
                    found = true;
                    break;
                }
            }
            if (found) break;
        }
        _anyCached = found;
        _anyTick = _tick;
        _anyLastRun = _lastRun;
        _anyRevision = rev;
        _anyStamps = stampSum;
        return found;
    }

    /// <summary>How many rows there are now. Counting marks nothing as changed.</summary>
    public int Count()
    {
        Touch();
        if (Only is { } only) return MatchOf(only.Archetype) is { } part && PassesChanged(only.Chunk, part) ? Math.Max(0, only.To - only.From) : 0;
        SyncMatches();
        var rows = 0;
        foreach (var match in _matches)
        {
            foreach (var chunk in match.Archetype.ChunkList)
            {
                if (PassesChanged(chunk, match)) rows += chunk.Length;
            }
        }
        return rows;
    }

    /// <summary>
    /// Splits matched chunks into deterministic interleaved round-robin row-range Slices,
    /// matching the <see cref="EnoughSlices"/> cap so hot adjacent rows spread across worker tasks.
    /// </summary>
    public IReadOnlyList<QuerySlice> Slices(int partitions = 1)
    {
        var parts = Math.Max(1, partitions);
        var structure = _world.Structure;
        if (_sliceStructure == structure && _slicePartitions == parts) return _slices;

        SyncMatches();
        var nonEmpty = new List<Archetype>();
        var totalChunks = 0;
        foreach (var match in _matches)
        {
            var count = match.Archetype.ChunkList.Count;
            if (count > 0)
            {
                nonEmpty.Add(match.Archetype);
                totalChunks += count;
            }
        }

        if (totalChunks == 0)
        {
            _sliceStructure = structure;
            _slicePartitions = parts;
            _slices = [];
            return _slices;
        }

        if (parts == 1 || nonEmpty.Count >= EnoughSlices || totalChunks >= parts)
        {
            var whole = new List<QuerySlice>(totalChunks);
            foreach (var arch in nonEmpty)
            {
                foreach (var chunk in arch.ChunkList)
                {
                    if (chunk.Length > 0) whole.Add(new QuerySlice(arch, chunk, 0, chunk.Length));
                }
            }
            _sliceStructure = structure;
            _slicePartitions = parts;
            _slices = whole;
            return _slices;
        }

        var archParts = new int[nonEmpty.Count];
        var maxRounds = 1;
        for (var i = 0; i < nonEmpty.Count; i++)
        {
            var arch = nonEmpty[i];
            var chunkCount = arch.ChunkList.Count;
            var maxBlocks = Math.Max(1, (arch.ChunkRows + MinSliceRows - 1) / MinSliceRows);
            var ceilShare = (EnoughSlices + nonEmpty.Count * chunkCount - 1) / (nonEmpty.Count * chunkCount);
            var n = Math.Min(parts, Math.Min(maxBlocks, ceilShare));
            n = Math.Max(1, n);
            archParts[i] = n;
            if (n > maxRounds) maxRounds = n;
        }

        var rounds = new List<QuerySlice>[maxRounds];
        for (var r = 0; r < maxRounds; r++) rounds[r] = [];

        var turn = 0;
        for (var a = 0; a < nonEmpty.Count; a++)
        {
            var arch = nonEmpty[a];
            var n = archParts[a];
            foreach (var chunk in arch.ChunkList)
            {
                if (chunk.Length == 0) continue;
                var blocks = (chunk.Length + MinSliceRows - 1) / MinSliceRows;
                var chunkParts = Math.Max(1, Math.Min(n, blocks));
                var first = chunkParts < maxRounds ? turn++ : 0;
                for (var part = 0; part < chunkParts; part++)
                {
                    var from = ((part * blocks) / chunkParts) * MinSliceRows;
                    var to = Math.Min(chunk.Length, (((part + 1) * blocks) / chunkParts) * MinSliceRows);
                    var round = (first + (part * maxRounds) / chunkParts) % maxRounds;
                    if (to > from) rounds[round].Add(new QuerySlice(arch, chunk, from, to));
                }
            }
        }

        var flat = new List<QuerySlice>();
        foreach (var r in rounds) flat.AddRange(r);
        _sliceStructure = structure;
        _slicePartitions = parts;
        _slices = flat;
        return _slices;
    }

    public int SliceCount(int partitions = 1) => Slices(partitions).Count;

    public IReadOnlyList<QuerySlice> SlicesIn(int from, int to, int partitions = 1)
    {
        var all = Slices(partitions);
        if (from >= to) return [];
        if (from == 0 && to == all.Count) return all;
        var count = to - from;
        var result = new QuerySlice[count];
        for (var i = 0; i < count; i++) result[i] = all[from + i];
        return result;
    }
}
