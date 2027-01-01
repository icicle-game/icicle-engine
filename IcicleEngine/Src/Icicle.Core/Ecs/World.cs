using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Icicle.Core;

public enum StructuralChangeKind
{
    Spawn,
    Despawn,
    Insert,
    Remove,
    Reorder,
    /// <summary>Other content took the place of all there was, so no single change can be told.</summary>
    Replace,
}

public sealed record WorldOptions(int ChunkRows = 256)
{
    internal void Validate()
    {
        if (ChunkRows < 1 || !BitOperations.IsPow2((uint)ChunkRows))
        {
            throw new ArgumentOutOfRangeException(
                nameof(ChunkRows),
                ChunkRows,
                $"ChunkRows must be a positive power of two, not {ChunkRows}.");
        }
    }
}

/// <summary>The values of one Component for the rows of a <see cref="Chunk"/>, one after the other in memory.</summary>
public readonly unsafe struct ColumnView
{
    private readonly byte* _ptr;
    private readonly int _capacity;

    internal ColumnView(byte* ptr, int capacity, ComponentDefinition component)
    {
        _ptr = ptr;
        _capacity = capacity;
        Component = component;
        StrideWords = component.Schema.StrideWords;
    }

    internal static ColumnView Tag(ComponentDefinition component) => new(null, 0, component);

    public ComponentDefinition Component { get; }
    public int StrideWords { get; }
    /// <summary>False when the Component has no values, as with a tag, or when the Chunk does not have it.</summary>
    public bool IsValid => _ptr is not null;

    public Span<uint> Words => new(_ptr, _capacity * StrideWords);
    /// <summary>
    /// All values as numbers, <see cref="StrideWords"/> of them per row, also for rows that hold no Entity; writing here changes
    /// the World at once.
    /// </summary>
    public Span<float> Floats => new(_ptr, _capacity * StrideWords);
    public Span<int> Ints => new(_ptr, _capacity * StrideWords);
    internal float* FloatPointer => (float*)_ptr;
    internal uint* WordPointer => (uint*)_ptr;

    /// <summary>The words of one row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<uint> RowWords(int row)
    {
        if ((uint)row >= (uint)_capacity) throw new ArgumentOutOfRangeException(nameof(row));
        return new((uint*)_ptr + (nint)row * StrideWords, StrideWords);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get<T>(int row) where T : unmanaged
    {
        if ((uint)row >= (uint)_capacity) throw new ArgumentOutOfRangeException(nameof(row));
        return Component is ComponentDefinition<T> typed
            ? typed.ReadRow(Words, row * StrideWords)
            : Component.Schema.ReadBlittable<T>(Words, row * StrideWords);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set<T>(int row, in T value) where T : unmanaged
    {
        if ((uint)row >= (uint)_capacity) throw new ArgumentOutOfRangeException(nameof(row));
        if (Component is ComponentDefinition<T> typed)
            typed.WriteRow(Words, row * StrideWords, in value);
        else
            Component.Schema.WriteBlittable(Words, row * StrideWords, in value);
    }

    /// <summary>Reads one field of <paramref name="row"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get<T>(in ColumnField<T> field, int row) where T : unmanaged => field.Read(Words, row * StrideWords);

    /// <summary>Writes one field of <paramref name="row"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set<T>(in ColumnField<T> field, int row, T value) where T : unmanaged => field.Write(Words, row * StrideWords, value);

    public Span<T> AsSpan<T>() where T : unmanaged
    {
        if (_ptr is null) return Span<T>.Empty;
        if (Component.Schema.FullMask is not null)
            throw new InvalidOperationException($"Component \"{Component.Id}\" has XOR default masks; use Get<T>/Set<T> instead of AsSpan<T>().");
        if (Component is ComponentDefinition<T> typed && !typed.IsDirectBlittable)
            throw new InvalidOperationException($"Component \"{Component.Id}\" storage layout differs from {typeof(T).Name}; use Get<T>/Set<T> instead of AsSpan<T>().");
        if (Unsafe.SizeOf<T>() != StrideWords * 4)
            throw new InvalidOperationException($"Size of {typeof(T).Name} ({Unsafe.SizeOf<T>()}B) does not match component \"{Component.Id}\" stride ({StrideWords * 4}B).");
        return new Span<T>(_ptr, _capacity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetRef<T>(int row) where T : unmanaged => ref AsSpan<T>()[row];
}

/// <summary>
/// Fixed-capacity SoA chunk backed by a single 16-byte aligned unmanaged allocation
/// containing entity handles, per-column change ticks, and 16-byte aligned POD component columns.
/// </summary>
public sealed unsafe class Chunk : IDisposable
{
    private byte* _base;
    private readonly int _ticksOffset;
    private readonly int[] _columnOffsets;
    private readonly int[] _strides;
    private readonly object?[]?[]? _objects;

    internal Chunk(Archetype archetype, int capacity, int totalBytes, int ticksOffset, int[] columnOffsets, int[] strides)
    {
        Archetype = archetype;
        Capacity = capacity;
        TotalBytes = totalBytes;
        _ticksOffset = ticksOffset;
        _columnOffsets = columnOffsets;
        _strides = strides;
        _base = (byte*)NativeMemory.AlignedAlloc((nuint)totalBytes, 16);
        NativeMemory.Clear(_base, (nuint)totalBytes);

        var hasObjects = false;
        foreach (var c in archetype.Components)
        {
            if (c.IsObject) { hasObjects = true; break; }
        }
        if (hasObjects)
        {
            _objects = new object?[archetype.Components.Count][];
            for (var s = 0; s < archetype.Components.Count; s++)
            {
                if (archetype.Components[s].IsObject)
                {
                    _objects[s] = new object?[capacity];
                }
            }
        }
    }

    public Archetype Archetype { get; }
    public int Capacity { get; }
    public int TotalBytes { get; }
    public int Length { get; internal set; }
    public byte* BasePointer => _base;
    internal bool IsDisposed => _base is null;

    public ReadOnlySpan<Entity> Entities => new(_base, Length);
    internal Span<Entity> AllEntities => new(_base, Capacity);
    public Span<uint> Ticks => new(_base + _ticksOffset, Archetype.Components.Count);

    // For each Component the last comparison in which it differed; none in a game that never goes back.
    private int[]? _differedAt;

    /// <summary>Whether the values of a Component here were others in the comparison with this number or a later one: see <see cref="World.NoteDifferences"/>.</summary>
    internal bool DiffersSince(int slot, int comparison) => _differedAt is { } at && at[slot] >= comparison;

    internal void NoteDifferences(int comparison, Func<int, bool> differs)
    {
        _differedAt ??= new int[Archetype.Components.Count];
        for (var slot = 0; slot < _differedAt.Length; slot++) if (differs(slot)) _differedAt[slot] = comparison;
    }

    /// <summary>
    /// The values of <paramref name="component"/> for every row; false when the Entities here lack it, or when it holds an object
    /// or nothing.
    /// </summary>
    public bool TryGetColumn(ComponentDefinition component, out ColumnView view)
    {
        if (Archetype.TryGetSlot(component, out var slot) && _columnOffsets[slot] >= 0)
        {
            view = new ColumnView(_base + _columnOffsets[slot], Capacity, component);
            return true;
        }
        view = default;
        return false;
    }

    public ColumnView GetColumn(int slot) =>
        _columnOffsets[slot] >= 0
            ? new ColumnView(_base + _columnOffsets[slot], Capacity, Archetype.Components[slot])
            : throw new InvalidOperationException($"Slot {slot} has no POD column.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint* ColumnWordPtr(int slot) => (uint*)(_base + _columnOffsets[slot]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float* ColumnFloatPtr(int slot) => (float*)(_base + _columnOffsets[slot]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint* TicksPtr() => (uint*)(_base + _ticksOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Entity* EntitiesPtr() => (Entity*)_base;

    public object?[]? GetObjects(ComponentDefinition component) =>
        _objects is not null && Archetype.TryGetSlot(component, out var slot) ? _objects[slot] : null;

    internal object?[]? GetObjectsBySlot(int slot) => _objects?[slot];

    internal void ClearSlotRow(int slot, int row)
    {
        var off = _columnOffsets[slot];
        if (off >= 0)
        {
            var stride = _strides[slot];
            Archetype.Components[slot].Schema.ClearRecord(new Span<uint>(_base + off + (nuint)(row * stride * 4), stride));
        }
        else if (_objects?[slot] is { } arr)
        {
            arr[row] = null;
        }
    }

    internal void CopySlotRow(int dstSlot, int dstRow, Chunk src, int srcSlot, int srcRow)
    {
        var off = _columnOffsets[dstSlot];
        if (off >= 0)
        {
            var bytes = (nuint)(_strides[dstSlot] * 4);
            Buffer.MemoryCopy(
                src._base + src._columnOffsets[srcSlot] + (nuint)srcRow * bytes,
                _base + off + (nuint)dstRow * bytes,
                bytes,
                bytes);
        }
        else if (_objects?[dstSlot] is { } dstArr && src._objects?[srcSlot] is { } srcArr)
        {
            dstArr[dstRow] = srcArr[srcRow];
        }
    }

    internal void SwapMoveRow(int dstRow, Chunk src, int srcRow, uint tick)
    {
        AllEntities[dstRow] = src.AllEntities[srcRow];
        Ticks.Fill(tick);
        for (var s = 0; s < _columnOffsets.Length; s++)
        {
            CopySlotRow(s, dstRow, src, s, srcRow);
            if (src._objects?[s] is { } srcArr) srcArr[srcRow] = null;
        }
    }

    internal void ResetForReuse()
    {
        Length = 0;
        Ticks.Clear();
        if (_objects is not null)
        {
            foreach (var arr in _objects)
            {
                if (arr is not null) Array.Clear(arr);
            }
        }
    }

    public void Dispose()
    {
        if (_base is null) return;
        NativeMemory.AlignedFree(_base);
        _base = null;
    }
}

internal sealed class ArchetypeTransition(
    Archetype target,
    (int FromSlot, int ToSlot)[] kept,
    int[] gainedSlots,
    ComponentDefinition[] gainedComponents,
    ComponentDefinition[] gainedTracked)
{
    public Archetype Target { get; } = target;
    public (int FromSlot, int ToSlot)[] Kept { get; } = kept;
    public int[] GainedSlots { get; } = gainedSlots;
    public ComponentDefinition[] GainedComponents { get; } = gainedComponents;
    public ComponentDefinition[] GainedTracked { get; } = gainedTracked;
}

/// <summary>Normalized set of Components ordered by ascending dense registration index.</summary>
public sealed class Archetype
{
    private readonly Dictionary<ComponentDefinition, int> _slots;
    private readonly List<Chunk> _chunks = [];
    internal readonly Dictionary<ComponentDefinition, ArchetypeTransition> InsertTransitions = new(ReferenceEqualityComparer.Instance);
    internal readonly Dictionary<ComponentDefinition, ArchetypeTransition> RemoveTransitions = new(ReferenceEqualityComparer.Instance);
    internal readonly int TicksOffset;
    internal readonly int[] ColumnOffsets;
    internal readonly int[] Strides;
    internal readonly int ChunkTotalBytes;
    internal readonly int ChunkRows;
    internal Chunk? Spare;

    /// <summary>Goes up whenever an Entity comes or leaves, which may give a row to another Entity.</summary>
    internal int Moves;

    internal Archetype(int id, ComponentDefinition[] components, int[] denseIds, int chunkRows)
    {
        Id = id;
        Components = components;
        DenseIds = denseIds;
        ChunkRows = chunkRows;
        _slots = new Dictionary<ComponentDefinition, int>(components.Length, ReferenceEqualityComparer.Instance);
        ColumnOffsets = new int[components.Length];
        Strides = new int[components.Length];
        var tracked = new List<ComponentDefinition>();
        var hasSceneInstance = false;

        TicksOffset = chunkRows * 8;
        var offset = TicksOffset + components.Length * 4;
        for (var i = 0; i < components.Length; i++)
        {
            var c = components[i];
            _slots[c] = i;
            if (c.Track) tracked.Add(c);
            if (c.IsSceneInstance) hasSceneInstance = true;
            if (!c.IsTag && !c.IsObject)
            {
                offset = FieldSchema.RoundUp(16, offset);
                ColumnOffsets[i] = offset;
                var stride = c.Schema.StrideWords;
                Strides[i] = stride;
                offset += chunkRows * stride * 4;
            }
            else
            {
                ColumnOffsets[i] = -1;
                Strides[i] = 0;
            }
        }
        ChunkTotalBytes = Math.Max(16, FieldSchema.RoundUp(16, offset));
        Tracked = [.. tracked];
        HasSceneInstance = hasSceneInstance;
        ChildOfSlot = _slots.TryGetValue(CoreComponents.ChildOf, out var cs) ? cs : -1;
        TransformSlot = _slots.TryGetValue(CoreComponents.Transform, out var ts) ? ts : -1;
        GlobalTransformSlot = _slots.TryGetValue(CoreComponents.GlobalTransform, out var gs) ? gs : -1;
        SceneIdSlot = _slots.TryGetValue(CoreComponents.SceneId, out var ss) ? ss : -1;
    }

    public int Id { get; }
    public IReadOnlyList<ComponentDefinition> Components { get; }
    internal ComponentDefinition[] ComponentArray => (ComponentDefinition[])Components;
    internal int[] DenseIds { get; }
    internal ComponentDefinition[] Tracked { get; }
    public bool HasSceneInstance { get; }
    public IReadOnlyList<Chunk> Chunks => _chunks;
    internal List<Chunk> ChunkList => _chunks;
    /// <summary>The slot of <see cref="CoreComponents.ChildOf"/>, or -1.</summary>
    internal int ChildOfSlot { get; }
    internal int TransformSlot { get; }
    internal int GlobalTransformSlot { get; }
    internal int SceneIdSlot { get; }

    public bool Has(ComponentDefinition component) => _slots.ContainsKey(component);

    public bool TryGetSlot(ComponentDefinition component, out int slot) => _slots.TryGetValue(component, out slot);

    public int GetSlot(ComponentDefinition component) => _slots[component];
}

/// <summary>Live storage of Entities, aligned SoA Chunks, Hierarchy links, Resources, and Messages.</summary>
public sealed unsafe partial class World : Hierarchy, IDisposable, ISystemParam<World>
{
    private struct EntityLocation
    {
        public uint Generation;
        public int ArchetypeIndex; // -1 when dead
        public int ChunkIndex;
        public int Row;
        public uint ParentLink; // 0 = unlinked, 1 = root list, parentIndex + 2 = child list of parentIndex
        public uint FirstChild; // index + 1 (0 = empty)
        public uint LastChild;  // index + 1 (0 = empty)
        public uint PrevSibling; // index + 1 (0 = empty)
        public uint NextSibling; // index + 1 (0 = empty)
    }

    private readonly int _chunkRows;
    private readonly Dictionary<ComponentDefinition, int> _componentDense = new(ReferenceEqualityComparer.Instance);
    private readonly ComponentDefinition[] _componentsByDense;
    private readonly int[] _stamps;

    private readonly Dictionary<ResourceDefinition, int> _resourceDense = new(ReferenceEqualityComparer.Instance);
    private readonly int[] _resourceByteOffsets;
    private readonly int[] _resourceStrides;
    private readonly int _resourceBytes;
    private byte* _resourceBuffer;
    /// <summary>How often a Scene Instance was spawned, which numbers them.</summary>
    internal uint SceneSpawns { get; set; }

    private readonly object?[] _objectResources;
    internal IEnumerable<(ResourceDefinition Definition, object? Object)> ObjectResources => _resourceDense.Where(static entry => entry.Key.IsObject).Select(entry => (entry.Key, _objectResources[entry.Value]));

    private sealed class ArchetypeKeyComparer : IEqualityComparer<int[]>, IAlternateEqualityComparer<ReadOnlySpan<int>, int[]>
    {
        public static readonly ArchetypeKeyComparer Instance = new();

        public bool Equals(int[]? x, int[]? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.AsSpan().SequenceEqual(y));

        public int GetHashCode(int[] obj) => GetHashCode(obj.AsSpan());

        public bool Equals(ReadOnlySpan<int> alternate, int[] other) => alternate.SequenceEqual(other);

        public int GetHashCode(ReadOnlySpan<int> alternate)
        {
            var hash = new HashCode();
            hash.AddBytes(MemoryMarshal.AsBytes(alternate));
            return hash.ToHashCode();
        }

        public int[] Create(ReadOnlySpan<int> alternate) => alternate.ToArray();
    }

    private readonly List<Archetype> _archetypes = [];
    private readonly Dictionary<int[], Archetype> _archetypesByKey = new(ArchetypeKeyComparer.Instance);
    private readonly HashSet<int> _archetypeScratchSet = [];
    private readonly Stack<ComponentDefinition> _archetypeScratchStack = new();
    private readonly List<int> _archetypeScratchIds = [];
    private Archetype? _emptyArchetype;
    private ComponentDefinition? _lastSingleComp;
    private Archetype? _lastSingleArch;
    private ComponentDefinition? _lastPairA;
    private ComponentDefinition? _lastPairB;
    private Archetype? _lastPairArch;
    private List<Entity>? _despawnScratch;
    private readonly Dictionary<int, Stack<Chunk>> _chunkFreelist = [];

    private EntityLocation[] _locations = new EntityLocation[64];
    private uint _nextIndex;
    private uint[] _freeIndices = new uint[64];
    private uint _freeHead;
    private uint _freeTail;

    private uint _firstRoot; // index + 1 (0 = empty)
    private uint _lastRoot;  // index + 1 (0 = empty)

    private readonly Dictionary<string, List<Entity>> _sceneIdIndex = new(StringComparer.Ordinal);
    internal SceneInstanceLedger? _sceneLedger;
    private bool _disposed;

    public World(IRegistry registry, WorldOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var opts = options ?? new WorldOptions();
        opts.Validate();
        _chunkRows = opts.ChunkRows;
        Registry = registry;

        var compEntries = registry.GetEntries(ComponentDefinition.Kind);
        _componentsByDense = new ComponentDefinition[compEntries.Count];
        _stamps = new int[compEntries.Count];
        for (var i = 0; i < compEntries.Count; i++)
        {
            var c = compEntries[i].Value;
            _componentsByDense[i] = c;
            _componentDense[c] = i;
        }

        // Validate all Required Components are registered.
        var missing = new List<BuildIssue>();
        foreach (var entry in compEntries)
        {
            foreach (var req in entry.Value.Requires)
            {
                if (!_componentDense.ContainsKey(req))
                {
                    missing.Add(new BuildIssue(
                        "component/unregistered-required",
                        $"Component \"{entry.Id}\" requires \"{req.Id}\", which is not registered.",
                        entry.Plugin,
                        req.Id,
                        ComponentDefinition.Kind.Id,
                        [entry.Plugin]));
                }
            }
        }
        if (missing.Count > 0) throw new AppBuildError(missing);

        // Allocate single 16B-aligned unmanaged buffer for all POD resources.
        var resEntries = registry.GetEntries(ResourceDefinition.Kind);
        _resourceByteOffsets = new int[resEntries.Count];
        _resourceStrides = new int[resEntries.Count];
        _objectResources = new object?[resEntries.Count];
        var resBytes = 0;
        for (var i = 0; i < resEntries.Count; i++)
        {
            var r = resEntries[i].Value;
            _resourceDense[r] = i;
            if (!r.IsObject)
            {
                resBytes = FieldSchema.RoundUp(16, resBytes);
                _resourceByteOffsets[i] = resBytes;
                _resourceStrides[i] = Math.Max(1, r.Schema.StrideWords);
                resBytes += _resourceStrides[i] * 4;
            }
            else
            {
                _resourceByteOffsets[i] = -1;
            }
        }
        if (resBytes > 0)
        {
            _resourceBytes = FieldSchema.RoundUp(16, resBytes);
            _resourceBuffer = (byte*)NativeMemory.AlignedAlloc((nuint)_resourceBytes, 16);
            NativeMemory.Clear(_resourceBuffer, (nuint)_resourceBytes);
        }

        // Register declared Messages and Lifecycle Messages for tracked Components.
        var msgs = new List<MessageDefinition>();
        foreach (var entry in registry.GetEntries(MessageDefinition.Kind)) msgs.Add(entry.Value);
        foreach (var c in _componentsByDense)
        {
            if (c.Track)
            {
                msgs.Add(LifecycleMessage.Added(c));
                msgs.Add(LifecycleMessage.Removed(c));
            }
        }
        Messages = new MessageStore(msgs);
    }

    public IRegistry Registry { get; }
    public MessageStore Messages { get; }
    public IReadOnlyList<Archetype> Archetypes => _archetypes;
    public int AliveEntityCount { get; private set; }
    public uint Tick { get; set; }
    public int Revision { get; private set; }

    /// <summary>Advances whenever an archetype is created or any chunk gains or loses a row.</summary>
    public int Structure { get; private set; }

    /// <summary>Optional hook notified on every structural mutation (for change feeds / tooling).</summary>
    public Action<StructuralChangeKind, Entity, IReadOnlyList<ComponentDefinition>>? Observe { get; set; }

    internal int GetStampCount(ComponentDefinition component) =>
        _componentDense.TryGetValue(component, out var dense) ? Volatile.Read(ref _stamps[dense]) : 0;

    internal void BumpStamp(ComponentDefinition component)
    {
        if (_componentDense.TryGetValue(component, out var dense))
        {
            Interlocked.Increment(ref _stamps[dense]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void BumpStampByDense(int dense) => Interlocked.Increment(ref _stamps[dense]);

    private int DenseOf(ComponentDefinition c) =>
        _componentDense.TryGetValue(c, out var id)
            ? id
            : throw new KeyNotFoundException($"Component \"{c.Id}\" is not registered.");

    private int DenseOf(ResourceDefinition r) =>
        _resourceDense.TryGetValue(r, out var id)
            ? id
            : throw new KeyNotFoundException($"Resource \"{r.Id}\" is not registered.");

    /// <summary>
    /// Whether the Entity still exists; false for <see cref="Entity.None"/> and for one that <see cref="Commands"/> has yet to
    /// spawn.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Alive(Entity entity)
    {
        if (entity.IsNone || entity.IsTemporary) return false;
        var idx = entity.Index;
        if (idx >= _nextIndex) return false;
        ref readonly var loc = ref _locations[idx];
        return loc.ArchetypeIndex >= 0 && loc.Generation == entity.Generation;
    }

    /// <summary>Whether <paramref name="entity"/> is alive and has <paramref name="component"/>.</summary>
    public bool Has(Entity entity, ComponentDefinition component) => TryLocate(entity, out var archetype, out _, out _) && archetype.Has(component);

    internal bool TryLocate(Entity entity, out Archetype archetype, out Chunk chunk, out int row)
    {
        if (!entity.IsNone && !entity.IsTemporary)
        {
            var idx = entity.Index;
            if (idx < _nextIndex)
            {
                ref readonly var loc = ref _locations[idx];
                if (loc.ArchetypeIndex >= 0 && loc.Generation == entity.Generation)
                {
                    archetype = _archetypes[loc.ArchetypeIndex];
                    chunk = archetype.ChunkList[loc.ChunkIndex];
                    row = loc.Row;
                    return true;
                }
            }
        }
        archetype = null!;
        chunk = null!;
        row = 0;
        return false;
    }

    internal (Archetype Archetype, Chunk Chunk, int Row) LocateOrThrow(Entity entity)
    {
        if (!TryLocate(entity, out var a, out var c, out var r))
            throw new InvalidOperationException($"Entity {entity} is not alive.");
        return (a, c, r);
    }

    private Archetype GetOrCreateSingleArchetype(ComponentDefinition c)
    {
        if (_lastSingleArch is not null && ReferenceEquals(c, _lastSingleComp)) return _lastSingleArch;
        _archetypeScratchStack.Push(c);
        var arch = GetOrCreateArchetypeFromScratch();
        _lastSingleComp = c;
        _lastSingleArch = arch;
        return arch;
    }

    private Archetype GetOrCreateArchetype(ReadOnlySpan<ComponentInit> rawComponents)
    {
        if (rawComponents.Length == 0)
            return _emptyArchetype ??= GetOrCreateArchetypeFromScratch();
        if (rawComponents.Length == 1)
            return GetOrCreateSingleArchetype(rawComponents[0].Component);
        if (rawComponents.Length == 2)
        {
            var c0 = rawComponents[0].Component;
            var c1 = rawComponents[1].Component;
            if (_lastPairArch is not null &&
                ((ReferenceEquals(c0, _lastPairA) && ReferenceEquals(c1, _lastPairB)) ||
                 (ReferenceEquals(c0, _lastPairB) && ReferenceEquals(c1, _lastPairA))))
            {
                return _lastPairArch;
            }
            _archetypeScratchStack.Push(c0);
            _archetypeScratchStack.Push(c1);
            var arch = GetOrCreateArchetypeFromScratch();
            _lastPairA = c0;
            _lastPairB = c1;
            _lastPairArch = arch;
            return arch;
        }
        for (var i = 0; i < rawComponents.Length; i++)
            _archetypeScratchStack.Push(rawComponents[i].Component);
        return GetOrCreateArchetypeFromScratch();
    }

    private Archetype GetOrCreateArchetype(IEnumerable<ComponentDefinition> rawComponents)
    {
        foreach (var c in rawComponents) _archetypeScratchStack.Push(c);
        return GetOrCreateArchetypeFromScratch();
    }

    private Archetype GetOrCreateArchetypeFromScratch()
    {
        _archetypeScratchSet.Clear();
        _archetypeScratchIds.Clear();
        try
        {
            while (_archetypeScratchStack.Count > 0)
            {
                var c = _archetypeScratchStack.Pop();
                var dense = DenseOf(c);
                if (!_archetypeScratchSet.Add(dense)) continue;
                _archetypeScratchIds.Add(dense);
                foreach (var req in c.Requires) _archetypeScratchStack.Push(req);
            }
        }
        finally
        {
            _archetypeScratchStack.Clear();
        }

        var span = CollectionsMarshal.AsSpan(_archetypeScratchIds);
        span.Sort();
        var lookup = _archetypesByKey.GetAlternateLookup<ReadOnlySpan<int>>();
        if (lookup.TryGetValue(span, out var existing)) return existing;

        var sortedIds = span.ToArray();
        var comps = new ComponentDefinition[sortedIds.Length];
        for (var i = 0; i < sortedIds.Length; i++) comps[i] = _componentsByDense[sortedIds[i]];

        var created = new Archetype(_archetypes.Count, comps, sortedIds, _chunkRows);
        _archetypes.Add(created);
        _archetypesByKey[sortedIds] = created;
        Structure++;
        return created;
    }

    private ArchetypeTransition GetInsertTransition(Archetype from, ComponentDefinition adding)
    {
        if (from.InsertTransitions.TryGetValue(adding, out var cached)) return cached;
        DenseOf(adding);
        var to = from.Has(adding)
            ? from
            : GetOrCreateArchetype(from.ComponentArray.Append(adding));
        var transition = BuildTransition(from, to);
        from.InsertTransitions[adding] = transition;
        return transition;
    }

    private ArchetypeTransition GetRemoveTransition(Archetype from, ComponentDefinition removing)
    {
        if (from.RemoveTransitions.TryGetValue(removing, out var cached)) return cached;
        foreach (var c in from.ComponentArray)
        {
            if (!ReferenceEquals(c, removing)) _archetypeScratchStack.Push(c);
        }
        var to = GetOrCreateArchetypeFromScratch();
        var transition = BuildTransition(from, to);
        from.RemoveTransitions[removing] = transition;
        return transition;
    }

    private static ArchetypeTransition BuildTransition(Archetype from, Archetype to)
    {
        var kept = new List<(int, int)>();
        var gainedSlots = new List<int>();
        var gainedComps = new List<ComponentDefinition>();
        var gainedTracked = new List<ComponentDefinition>();
        for (var toSlot = 0; toSlot < to.Components.Count; toSlot++)
        {
            var c = to.Components[toSlot];
            if (from.TryGetSlot(c, out var fromSlot))
            {
                kept.Add((fromSlot, toSlot));
            }
            else
            {
                gainedSlots.Add(toSlot);
                gainedComps.Add(c);
                if (c.Track) gainedTracked.Add(c);
            }
        }
        return new ArchetypeTransition(to, [.. kept], [.. gainedSlots], [.. gainedComps], [.. gainedTracked]);
    }

    private (Chunk Chunk, int ChunkIndex, int Row) AllocateRow(Archetype archetype, Entity entity)
    {
        var chunks = archetype.ChunkList;
        Chunk tail;
        int chunkIdx;
        if (chunks.Count > 0 && chunks[^1].Length < _chunkRows)
        {
            chunkIdx = chunks.Count - 1;
            tail = chunks[chunkIdx];
        }
        else
        {
            tail = AcquireChunk(archetype);
            chunkIdx = chunks.Count;
            chunks.Add(tail);
        }
        Structure++;
        archetype.Moves++;
        var row = tail.Length++;
        tail.AllEntities[row] = entity;
        return (tail, chunkIdx, row);
    }

    private Chunk AcquireChunk(Archetype archetype)
    {
        if (archetype.Spare is { } spare)
        {
            archetype.Spare = null;
            spare.ResetForReuse();
            return spare;
        }
        if (_chunkFreelist.TryGetValue(archetype.ChunkTotalBytes, out var pool) && pool.Count > 0)
        {
            var reused = pool.Pop();
            // Freelist matches byte size; only reuse directly if same archetype layout, otherwise replace.
            if (ReferenceEquals(reused.Archetype, archetype))
            {
                reused.ResetForReuse();
                return reused;
            }
            reused.Dispose();
        }
        return new Chunk(
            archetype,
            _chunkRows,
            archetype.ChunkTotalBytes,
            archetype.TicksOffset,
            archetype.ColumnOffsets,
            archetype.Strides);
    }

    private void ReleaseTailChunk(Archetype archetype)
    {
        var chunks = archetype.ChunkList;
        var empty = chunks[^1];
        chunks.RemoveAt(chunks.Count - 1);
        Structure++;
        if (archetype.Spare is null)
        {
            archetype.Spare = empty;
            return;
        }
        if (!_chunkFreelist.TryGetValue(empty.TotalBytes, out var pool))
        {
            pool = new Stack<Chunk>();
            _chunkFreelist[empty.TotalBytes] = pool;
        }
        pool.Push(empty);
    }

    private Entity AllocateEntityHandle()
    {
        uint idx;
        if (_freeHead != _freeTail)
        {
            idx = _freeIndices[_freeHead & (uint)(_freeIndices.Length - 1)];
            _freeHead++;
            var gen = _locations[idx].Generation;
            return Entity.FromParts(idx, gen);
        }
        idx = _nextIndex++;
        if (idx >= _locations.Length)
        {
            var oldLen = _locations.Length;
            Array.Resize(ref _locations, oldLen * 2);
            for (var i = oldLen; i < _locations.Length; i++) _locations[i].ArchetypeIndex = -1;
        }
        _locations[idx] = new EntityLocation { ArchetypeIndex = -1 };
        return Entity.FromParts(idx, 0);
    }

    private void EnqueueFreeIndex(uint idx)
    {
        var count = _freeTail - _freeHead;
        if (count >= (uint)_freeIndices.Length)
        {
            var next = new uint[_freeIndices.Length * 2];
            for (uint i = 0; i < count; i++)
            {
                next[i] = _freeIndices[(_freeHead + i) & (uint)(_freeIndices.Length - 1)];
            }
            _freeIndices = next;
            _freeHead = 0;
            _freeTail = count;
        }
        _freeIndices[_freeTail & (uint)(_freeIndices.Length - 1)] = idx;
        _freeTail++;
    }

    // Changes are found per Chunk, so whichever Chunk gains a row, the one whose hole the tail row fills too, is marked changed.
    private void Unplace(Archetype archetype, int chunkIndex, int row)
    {
        var chunks = archetype.ChunkList;
        var dstChunk = chunks[chunkIndex];
        var lastChunkIdx = chunks.Count - 1;
        var lastChunk = chunks[lastChunkIdx];
        var lastRow = lastChunk.Length - 1;

        if (!(chunkIndex == lastChunkIdx && row == lastRow))
        {
            dstChunk.SwapMoveRow(row, lastChunk, lastRow, Tick);
            var moved = dstChunk.AllEntities[row];
            ref var movedLoc = ref _locations[moved.Index];
            movedLoc.ChunkIndex = chunkIndex;
            movedLoc.Row = row;
        }
        else
        {
            for (var s = 0; s < archetype.Components.Count; s++)
            {
                if (lastChunk.GetObjectsBySlot(s) is { } arr) arr[lastRow] = null;
            }
        }
        lastChunk.Length--;
        Structure++;
        archetype.Moves++;
        if (lastChunk.Length == 0) ReleaseTailChunk(archetype);
    }

    private void WriteComponentValue(Archetype archetype, Chunk chunk, int row, ComponentDefinition c, object? value)
    {
        var slot = archetype.GetSlot(c);
        if (c.IsObject)
        {
            var arr = chunk.GetObjectsBySlot(slot)!;
            var prev = arr[row];
            arr[row] = value;
            if (ReferenceEquals(c, CoreComponents.SceneId))
            {
                UpdateSceneId(chunk.AllEntities[row], prev as string, value as string);
            }
        }
        else if (!c.IsTag && value is not null)
        {
            var col = chunk.GetColumn(slot);
            if (value is ITypedComponentInit typedInit)
            {
                typedInit.WriteTo(col.Words, row * col.StrideWords);
            }
            else
            {
                var map = value as IReadOnlyDictionary<string, object?>
                    ?? throw new ArgumentException($"Component \"{c.Id}\" expects field dictionary value.");
                c.Schema.WriteRecord(col.Words, row * col.StrideWords, map);
            }
            c.Schema.RefuseTemporary(col.RowWords(row), c.Id);
        }
        chunk.Ticks[slot] = Tick;
        BumpStampByDense(archetype.DenseIds[slot]);
        Revision++;
    }

    private void UpdateSceneId(Entity entity, string? oldId, string? newId)
    {
        if (string.Equals(oldId, newId, StringComparison.Ordinal)) return;
        _sceneIds = null;
        if (oldId is not null && _sceneIdIndex.TryGetValue(oldId, out var oldList))
        {
            oldList.Remove(entity);
            if (oldList.Count == 0) _sceneIdIndex.Remove(oldId);
        }
        if (newId is not null)
        {
            if (!_sceneIdIndex.TryGetValue(newId, out var list))
            {
                list = [];
                _sceneIdIndex[newId] = list;
            }
            list.Add(entity);
        }
    }

    /// <summary>The Entity that has this id in a Scene file, the last one spawned when there are several, or null.</summary>
    public Entity? FindBySceneId(string sceneId) =>
        _sceneIdIndex.TryGetValue(sceneId, out var list) && list.Count > 0 ? list[^1] : null;

    public IEnumerable<string> SceneIdKeys => _sceneIdIndex.Keys;

    private static Entity RequireParent(object? value)
    {
        if (value is ITypedComponentInit typed)
        {
            Span<uint> words = stackalloc uint[2];
            typed.WriteTo(words, 0);
            return CoreComponents.ChildOf.ReadRow(words, 0).Parent;
        }
        if (value is IReadOnlyDictionary<string, object?> dict && dict.TryGetValue("parent", out var raw) && raw is not null)
            return raw is Entity e ? e : new Entity(Convert.ToUInt64(raw, System.Globalization.CultureInfo.InvariantCulture));
        throw new InvalidOperationException($"Component \"{CoreComponents.ChildOf.Id}\" needs a \"parent\" Entity value.");
    }

    private Entity ReadParent(Archetype archetype, Chunk chunk, int row)
    {
        var slot = archetype.ChildOfSlot;
        var ptr = chunk.ColumnWordPtr(slot) + row * 2;
        return new Entity(ptr[0] | ((ulong)ptr[1] << 32));
    }

    private void Link(uint index, uint list, uint beforeLink)
    {
        var self = index + 1;
        ref var loc = ref _locations[index];
        loc.ParentLink = list;

        ref var first = ref (list == 1 ? ref _firstRoot : ref _locations[list - 2].FirstChild);
        ref var last = ref (list == 1 ? ref _lastRoot : ref _locations[list - 2].LastChild);

        if (beforeLink == 0)
        {
            loc.PrevSibling = last;
            loc.NextSibling = 0;
            if (last != 0) _locations[last - 1].NextSibling = self;
            else first = self;
            last = self;
        }
        else
        {
            ref var beforeLoc = ref _locations[beforeLink - 1];
            var prev = beforeLoc.PrevSibling;
            loc.PrevSibling = prev;
            loc.NextSibling = beforeLink;
            beforeLoc.PrevSibling = self;
            if (prev != 0) _locations[prev - 1].NextSibling = self;
            else first = self;
        }
    }

    private void Detach(uint index)
    {
        ref var loc = ref _locations[index];
        var list = loc.ParentLink;
        if (list == 0) return;

        ref var first = ref (list == 1 ? ref _firstRoot : ref _locations[list - 2].FirstChild);
        ref var last = ref (list == 1 ? ref _lastRoot : ref _locations[list - 2].LastChild);

        var prev = loc.PrevSibling;
        var next = loc.NextSibling;
        if (prev != 0) _locations[prev - 1].NextSibling = next;
        else first = next;
        if (next != 0) _locations[next - 1].PrevSibling = prev;
        else last = prev;

        loc.ParentLink = 0;
        loc.PrevSibling = 0;
        loc.NextSibling = 0;
    }

    private void Vacate(Entity entity)
    {
        ref var loc = ref _locations[entity.Index];
        var archetype = _archetypes[loc.ArchetypeIndex];
        var chunk = archetype.ChunkList[loc.ChunkIndex];
        var row = loc.Row;
        var sidSlot = archetype.SceneIdSlot;
        if (sidSlot >= 0)
        {
            var oldSid = chunk.GetObjectsBySlot(sidSlot)?[row] as string;
            UpdateSceneId(entity, oldSid, null);
        }
        _sceneLedger?.Remove(entity);
        Unplace(archetype, loc.ChunkIndex, row);
        AliveEntityCount--;
        Revision++;

        loc.ArchetypeIndex = -1;
        loc.ChunkIndex = 0;
        loc.Row = 0;
        loc.ParentLink = 0;
        loc.FirstChild = 0;
        loc.LastChild = 0;
        loc.PrevSibling = 0;
        loc.NextSibling = 0;
        loc.Generation++;

        // Once generation reaches 2^31 the index retires permanently.
        if (loc.Generation < Entity.RetiredGeneration)
        {
            EnqueueFreeIndex(entity.Index);
        }
    }

    internal void SetDeadSlotGeneration(uint index, uint generation)
    {
        if (index >= _nextIndex || _locations[index].ArchetypeIndex >= 0)
            throw new InvalidOperationException($"Slot {index} must be allocated and dead.");
        _locations[index].Generation = generation;
    }

    private void EmitLifecycle(bool isAdded, Entity entity, ReadOnlySpan<ComponentDefinition> tracked)
    {
        foreach (var c in tracked)
        {
            var msg = isAdded ? LifecycleMessage.Added(c) : LifecycleMessage.Removed(c);
            Messages.WriteEntity(msg, entity);
        }
    }

    /// <summary>
    /// Makes an Entity at once with these Components and those that they require; most Systems take <see cref="Commands"/> for
    /// that.
    /// </summary>
    public Entity Spawn(params ComponentInit[] components) => Spawn(components.AsSpan());

    internal Entity Spawn(ReadOnlySpan<ComponentInit> components)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var archetype = GetOrCreateArchetype(components);
        if (archetype.ChildOfSlot >= 0)
        {
            foreach (ref readonly var init in components)
            {
                if (ReferenceEquals(init.Component, CoreComponents.ChildOf)) RequireParent(init.Value);
            }
        }
        var entity = AllocateEntityHandle();
        var (chunk, chunkIdx, row) = AllocateRow(archetype, entity);
        ref var loc = ref _locations[entity.Index];
        loc.ArchetypeIndex = archetype.Id;
        loc.ChunkIndex = chunkIdx;
        loc.Row = row;
        AliveEntityCount++;

        try
        {
            var denseIds = archetype.DenseIds;
            var ticks = chunk.Ticks;
            for (var s = 0; s < denseIds.Length; s++)
            {
                chunk.ClearSlotRow(s, row);
                ticks[s] = Tick;
                BumpStampByDense(denseIds[s]);
            }
            for (var i = 0; i < components.Length; i++)
            {
                ref readonly var init = ref components[i];
                if (init.Component.IsObject || init.Value is not null)
                {
                    WriteComponentValue(archetype, chunk, row, init.Component, init.Value);
                }
            }
        }
        catch
        {
            Vacate(entity);
            throw;
        }

        Revision++;
        EmitLifecycle(true, entity, archetype.Tracked);
        Observe?.Invoke(StructuralChangeKind.Spawn, entity, archetype.Components);

        if (archetype.ChildOfSlot >= 0)
        {
            var parent = ReadParent(archetype, chunk, row);
            if (parent == entity || !Alive(parent))
            {
                Despawn(entity);
            }
            else
            {
                Link(entity.Index, parent.Index + 2, 0);
            }
        }
        else
        {
            Link(entity.Index, 1, 0);
        }
        return entity;
    }

    /// <summary>Zero-boxing spawn overload for a single strongly-typed unmanaged POD Component.</summary>
    public Entity Spawn<T>(ComponentDefinition<T> component, in T value) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(component);
        if (ReferenceEquals(component, CoreComponents.ChildOf)) return Spawn(component.Init(in value));
        var archetype = GetOrCreateSingleArchetype(component);
        var entity = AllocateEntityHandle();
        var (chunk, chunkIdx, row) = AllocateRow(archetype, entity);
        ref var loc = ref _locations[entity.Index];
        loc.ArchetypeIndex = archetype.Id;
        loc.ChunkIndex = chunkIdx;
        loc.Row = row;
        AliveEntityCount++;

        try
        {
            var denseIds = archetype.DenseIds;
            var ticks = chunk.Ticks;
            for (var s = 0; s < denseIds.Length; s++)
            {
                chunk.ClearSlotRow(s, row);
                ticks[s] = Tick;
                BumpStampByDense(denseIds[s]);
            }
            if (!component.IsTag)
            {
                var slot = archetype.GetSlot(component);
                var col = chunk.GetColumn(slot);
                component.WriteRow(col.RowWords(row), 0, in value);
                component.Schema.RefuseTemporary(col.RowWords(row), component.Id);
            }
        }
        catch
        {
            Vacate(entity);
            throw;
        }

        Revision++;
        EmitLifecycle(true, entity, archetype.Tracked);
        Observe?.Invoke(StructuralChangeKind.Spawn, entity, archetype.Components);
        Link(entity.Index, 1, 0);
        return entity;
    }

    /// <summary>Reads a strongly-typed unmanaged Component without boxing; returns false when dead or absent.</summary>
    public bool TryGet<T>(Entity entity, ComponentDefinition<T> component, out T value) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(component);
        if (TryLocate(entity, out var archetype, out var chunk, out var row) &&
            archetype.TryGetSlot(component, out var slot))
        {
            if (component.IsTag)
            {
                value = default;
                return true;
            }
            var col = chunk.GetColumn(slot);
            value = component.ReadRow(col.Words, row * col.StrideWords);
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>Writes (or inserts and writes) a strongly-typed unmanaged Component without boxing.</summary>
    public void Set<T>(Entity entity, ComponentDefinition<T> component, in T value) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(component);
        if (ReferenceEquals(component, CoreComponents.ChildOf))
        {
            Insert(entity, component.Init(in value));
            return;
        }
        var (from, chunk, row) = LocateOrThrow(entity);
        var (to, dstChunk, dstRow, transition) = EnsureComponentSlot(entity, from, chunk, row, component);
        var slot = to.GetSlot(component);
        if (!component.IsTag)
        {
            var col = dstChunk.GetColumn(slot);
            component.WriteRow(col.RowWords(dstRow), 0, in value);
            component.Schema.RefuseTemporary(col.RowWords(dstRow), component.Id);
        }
        dstChunk.Ticks[slot] = Tick;
        BumpStampByDense(to.DenseIds[slot]);
        Revision++;
        if (transition is not null)
        {
            EmitLifecycle(true, entity, transition.GainedTracked);
            if (transition.GainedComponents.Length > 0)
            {
                Observe?.Invoke(StructuralChangeKind.Insert, entity, transition.GainedComponents);
            }
        }
    }

    /// <summary>The words of <paramref name="entity"/>'s row of <paramref name="component"/>, empty when it has none. Writing them marks no change.</summary>
    internal Span<uint> GetRawWords(Entity entity, ComponentDefinition component)
    {
        var (archetype, chunk, row) = LocateOrThrow(entity);
        if (component.IsTag || !archetype.TryGetSlot(component, out var slot)) return [];
        var col = chunk.GetColumn(slot);
        return col.Words.Slice(row * col.StrideWords, col.StrideWords);
    }

    /// <summary>Sets <paramref name="entity"/>'s row of <paramref name="component"/> to <paramref name="srcWords"/>, in the layout of its schema; adds the Component when it has none.</summary>
    internal void SetRawWords(Entity entity, ComponentDefinition component, ReadOnlySpan<uint> srcWords)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (ReferenceEquals(component, CoreComponents.ChildOf))
        {
            Insert(entity, component, new RawWordsComponentInit(srcWords.ToArray()));
            return;
        }
        var (from, chunk, row) = LocateOrThrow(entity);
        var (to, dstChunk, dstRow, transition) = EnsureComponentSlot(entity, from, chunk, row, component);
        var slot = to.GetSlot(component);
        if (!component.IsTag)
        {
            var col = dstChunk.GetColumn(slot);
            srcWords.Slice(0, col.StrideWords).CopyTo(col.Words.Slice(dstRow * col.StrideWords, col.StrideWords));
        }
        dstChunk.Ticks[slot] = Tick;
        BumpStampByDense(to.DenseIds[slot]);
        Revision++;
        if (transition is not null)
        {
            EmitLifecycle(true, entity, transition.GainedTracked);
            if (transition.GainedComponents.Length > 0)
            {
                Observe?.Invoke(StructuralChangeKind.Insert, entity, transition.GainedComponents);
            }
        }
    }

    private (Archetype To, Chunk Chunk, int Row, ArchetypeTransition? Transition) EnsureComponentSlot(
        Entity entity,
        Archetype from,
        Chunk chunk,
        int row,
        ComponentDefinition component)
    {
        if (from.Has(component)) return (from, chunk, row, null);
        var transition = GetInsertTransition(from, component);
        var (dstChunk, dstRow) = MoveRow(entity, from, chunk, row, transition);
        return (transition.Target, dstChunk, dstRow, transition);
    }

    /// <summary>Moves an Entity's row to the transition's Archetype: kept columns are copied, gained ones cleared, and the hole is filled.</summary>
    private (Chunk Chunk, int Row) MoveRow(Entity entity, Archetype from, Chunk chunk, int row, ArchetypeTransition transition)
    {
        var to = transition.Target;
        var oldChunkIdx = _locations[entity.Index].ChunkIndex;
        var (dstChunk, dstChunkIdx, dstRow) = AllocateRow(to, entity);
        foreach (var (fromSlot, toSlot) in transition.Kept) dstChunk.CopySlotRow(toSlot, dstRow, chunk, fromSlot, row);
        foreach (var gainedSlot in transition.GainedSlots)
        {
            dstChunk.ClearSlotRow(gainedSlot, dstRow);
            BumpStampByDense(to.DenseIds[gainedSlot]);
        }
        dstChunk.Ticks.Fill(Tick);
        Unplace(from, oldChunkIdx, row);
        ref var loc = ref _locations[entity.Index];
        loc.ArchetypeIndex = to.Id;
        loc.ChunkIndex = dstChunkIdx;
        loc.Row = dstRow;
        return (dstChunk, dstRow);
    }

    public void Insert(Entity entity, ComponentInit init) => Insert(entity, init.Component, init.Value);

    public void Insert(Entity entity, ComponentDefinition component, object? value = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (from, chunk, row) = LocateOrThrow(entity);
        var isChildOf = ReferenceEquals(component, CoreComponents.ChildOf);
        Entity newParent = default;
        var moves = false;

        if (isChildOf)
        {
            newParent = RequireParent(value);
            var hadSameParent = from.ChildOfSlot >= 0 &&
                                ReadParent(from, chunk, row) == newParent &&
                                _locations[entity.Index].ParentLink != 0;
            moves = !hadSameParent;
            if (moves)
            {
                var cur = newParent;
                while (Alive(cur))
                {
                    if (cur == entity)
                    {
                        throw new InvalidOperationException(
                            $"Entity {entity} cannot be a child of {newParent}, which is itself or its descendant.");
                    }
                    var (ca, cc, cr) = LocateOrThrow(cur);
                    if (ca.ChildOfSlot < 0) break;
                    cur = ReadParent(ca, cc, cr);
                }
            }
        }

        var transition = GetInsertTransition(from, component);
        var to = transition.Target;
        if (!ReferenceEquals(to, from)) (chunk, row) = MoveRow(entity, from, chunk, row, transition);

        WriteComponentValue(to, chunk, row, component, value);
        EmitLifecycle(true, entity, transition.GainedTracked);
        if (transition.GainedComponents.Length > 0)
        {
            Observe?.Invoke(StructuralChangeKind.Insert, entity, transition.GainedComponents);
        }

        if (moves)
        {
            Detach(entity.Index);
            if (!Alive(newParent))
            {
                Despawn(entity);
            }
            else
            {
                Link(entity.Index, newParent.Index + 2, 0);
            }
        }
    }

    /// <summary>Does nothing when the Entity has no such Component, and throws when another one that it has requires it.</summary>
    public void Remove(Entity entity, ComponentDefinition component)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (from, chunk, row) = LocateOrThrow(entity);
        if (!from.Has(component)) return;
        var transition = GetRemoveTransition(from, component);
        if (ReferenceEquals(transition.Target, from)) throw Required(entity, from, component);

        var isChildOf = ReferenceEquals(component, CoreComponents.ChildOf);
        if (ReferenceEquals(component, CoreComponents.SceneId))
        {
            UpdateSceneId(entity, chunk.GetObjectsBySlot(from.SceneIdSlot)?[row] as string, null);
        }

        MoveRow(entity, from, chunk, row, transition);
        Revision++;

        if (component.Track)
        {
            Messages.WriteEntity(LifecycleMessage.Removed(component), entity);
        }
        Observe?.Invoke(StructuralChangeKind.Remove, entity, [component]);

        if (isChildOf)
        {
            Detach(entity.Index);
            Link(entity.Index, 1, 0);
        }
    }

    private static InvalidOperationException Required(Entity entity, Archetype archetype, ComponentDefinition component) =>
        new($"Entity {entity} keeps \"{component.Id}\": \"{archetype.Components.First(c => ValueCodec.RequiredBy(c).Contains(component)).Id}\" requires it.");

    /// <summary>Removes those of <paramref name="components"/> that nothing else the Entity has requires, in whatever order they are given.</summary>
    internal void RemoveUnrequired(Entity entity, IReadOnlyList<ComponentDefinition> components)
    {
        for (var removed = true; removed;)
        {
            removed = false;
            foreach (var component in components)
            {
                var from = LocateOrThrow(entity).Archetype;
                if (!from.Has(component) || ReferenceEquals(GetRemoveTransition(from, component).Target, from)) continue;
                Remove(entity, component);
                removed = true;
            }
        }
    }

    /// <summary>Removes the Entity and everything below it at once; throws when it is already gone.</summary>
    public void Despawn(Entity entity)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (rootArch, _, _) = LocateOrThrow(entity);
        if (_locations[entity.Index].FirstChild == 0)
        {
            Detach(entity.Index);
            EmitLifecycle(false, entity, rootArch.Tracked);
            Observe?.Invoke(StructuralChangeKind.Despawn, entity, rootArch.Components);
            Vacate(entity);
            return;
        }
        var doomed = _despawnScratch ?? new List<Entity>();
        _despawnScratch = null;
        try
        {
            doomed.Add(entity);
            for (var i = 0; i < doomed.Count; i++)
            {
                var cur = doomed[i];
                for (var link = _locations[cur.Index].FirstChild; link != 0; link = _locations[link - 1].NextSibling)
                {
                    var childIdx = link - 1;
                    doomed.Add(Entity.FromParts(childIdx, _locations[childIdx].Generation));
                }
            }
            Detach(entity.Index);
            for (var i = 0; i < doomed.Count; i++)
            {
                var d = doomed[i];
                if (!TryLocate(d, out var arch, out _, out _)) continue;
                EmitLifecycle(false, d, arch.Tracked);
                Observe?.Invoke(StructuralChangeKind.Despawn, d, arch.Components);
                Vacate(d);
            }
        }
        finally
        {
            doomed.Clear();
            _despawnScratch = doomed;
        }
    }

    public void Reorder(Entity entity, Entity? before = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        LocateOrThrow(entity);
        var list = _locations[entity.Index].ParentLink;
        if (before.HasValue)
        {
            var b = before.Value;
            if (b == entity || !Alive(b) || list == 0 || _locations[b.Index].ParentLink != list)
            {
                throw new InvalidOperationException(
                    $"Entity {b} is not a sibling of Entity {entity}, so it cannot go before it.");
            }
        }
        var targetLink = before.HasValue ? before.Value.Index + 1 : 0u;
        if (list == 0 || _locations[entity.Index].NextSibling == targetLink) return;
        Detach(entity.Index);
        Link(entity.Index, list, targetLink);
        Observe?.Invoke(StructuralChangeKind.Reorder, entity, [CoreComponents.ChildOf]);
    }

    public override Entity? FirstChild(Entity parent)
    {
        LocateOrThrow(parent);
        return AtLink(_locations[parent.Index].FirstChild);
    }

    public override Entity? NextSibling(Entity entity)
    {
        LocateOrThrow(entity);
        return AtLink(_locations[entity.Index].NextSibling);
    }

    private Entity? AtLink(uint link) => link == 0 ? null : Entity.FromParts(link - 1, _locations[link - 1].Generation);

    public IReadOnlyList<Entity> Roots()
    {
        var result = new List<Entity>();
        for (var link = _firstRoot; link != 0; link = _locations[link - 1].NextSibling)
        {
            var idx = link - 1;
            result.Add(Entity.FromParts(idx, _locations[idx].Generation));
        }
        return result;
    }

    public override IReadOnlyList<Entity> Children(Entity parent)
    {
        if (!Alive(parent)) return [];
        var result = new List<Entity>();
        for (var link = _locations[parent.Index].FirstChild; link != 0; link = _locations[link - 1].NextSibling)
        {
            var idx = link - 1;
            result.Add(Entity.FromParts(idx, _locations[idx].Generation));
        }
        return result;
    }

    public override bool HasChildren(Entity parent) => Alive(parent) && _locations[parent.Index].FirstChild != 0;

    public override void ForEachChild(Entity parent, Action<Entity> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if (!Alive(parent)) return;
        for (var link = _locations[parent.Index].FirstChild; link != 0; link = _locations[link - 1].NextSibling)
        {
            var idx = link - 1;
            visitor(Entity.FromParts(idx, _locations[idx].Generation));
        }
    }

    internal uint FirstRootLink => _firstRoot;
    internal uint NextEntityIndex => _nextIndex;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint FirstChildLink(uint entityIndex) => _locations[entityIndex].FirstChild;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint NextSiblingLink(uint entityIndex) => _locations[entityIndex].NextSibling;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetLocationByIndex(uint entityIndex, out uint generation, out Archetype? archetype, out Chunk? chunk, out int row)
    {
        if (entityIndex < _nextIndex)
        {
            ref readonly var loc = ref _locations[entityIndex];
            generation = loc.Generation;
            if (loc.ArchetypeIndex >= 0)
            {
                archetype = _archetypes[loc.ArchetypeIndex];
                chunk = archetype.ChunkList[loc.ChunkIndex];
                row = loc.Row;
                return true;
            }
        }
        generation = 0;
        archetype = null;
        chunk = null;
        row = 0;
        return false;
    }

    public Dictionary<string, object?>? Get(Entity entity, ComponentDefinition component)
    {
        if (component.IsObject)
            throw new InvalidOperationException($"Use GetObject<T> for Object Component \"{component.Id}\".");
        var (archetype, chunk, row) = LocateOrThrow(entity);
        if (!archetype.TryGetSlot(component, out var slot)) return null;
        if (component.IsTag) return new Dictionary<string, object?>(StringComparer.Ordinal);
        var col = chunk.GetColumn(slot);
        return component.Schema.ReadRecord(col.Words, row * col.StrideWords);
    }

    public T? GetObject<T>(Entity entity, ComponentDefinition component)
    {
        if (!component.IsObject)
            throw new InvalidOperationException($"Component \"{component.Id}\" is not an Object Component.");
        var (archetype, chunk, row) = LocateOrThrow(entity);
        if (!archetype.TryGetSlot(component, out var slot)) return default;
        return (T?)chunk.GetObjectsBySlot(slot)?[row];
    }

    internal object? GetRaw(Entity entity, ComponentDefinition component)
    {
        var (archetype, chunk, row) = LocateOrThrow(entity);
        if (!archetype.TryGetSlot(component, out var slot)) return null;
        if (component.IsObject) return chunk.GetObjectsBySlot(slot)?[row];
        if (component.IsTag) return new Dictionary<string, object?>(StringComparer.Ordinal);
        var col = chunk.GetColumn(slot);
        return component.Schema.ReadRecord(col.Words, row * col.StrideWords);
    }

    public void InsertResource(ResourceDefinition resource, IReadOnlyDictionary<string, object?>? values = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (resource.IsObject)
            throw new InvalidOperationException($"Use InsertObjectResource for Object Resource \"{resource.Id}\".");
        var dense = DenseOf(resource);
        var words = new Span<uint>(_resourceBuffer + _resourceByteOffsets[dense], _resourceStrides[dense]);
        resource.Schema.ClearRecord(words);
        resource.Schema.WriteRecord(words, 0, values);
        Revision++;
    }

    public void InsertResource(ResourceDefinition resource, params (string Name, object? Value)[] fields)
    {
        var map = new Dictionary<string, object?>(fields.Length, StringComparer.Ordinal);
        foreach (var (k, v) in fields) map[k] = v;
        InsertResource(resource, map);
    }

    public void InsertObjectResource<T>(ResourceDefinition resource, T value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!resource.IsObject)
            throw new InvalidOperationException($"Resource \"{resource.Id}\" is not an Object Resource.");
        var dense = DenseOf(resource);
        _objectResources[dense] = value;
        Revision++;
    }

    public Dictionary<string, object?> GetResource(ResourceDefinition resource)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (resource.IsObject)
            throw new InvalidOperationException($"Use GetObjectResource<T> for Object Resource \"{resource.Id}\".");
        var dense = DenseOf(resource);
        var words = new ReadOnlySpan<uint>(_resourceBuffer + _resourceByteOffsets[dense], _resourceStrides[dense]);
        return resource.Schema.ReadRecord(words, 0);
    }

    public T? GetObjectResource<T>(ResourceDefinition resource)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!resource.IsObject)
            throw new InvalidOperationException($"Resource \"{resource.Id}\" is not an Object Resource.");
        var dense = DenseOf(resource);
        return (T?)_objectResources[dense];
    }

    /// <summary>The Object Resource, or <see langword="null"/> when this World does not register it or nobody inserted it.</summary>
    public T? FindObjectResource<T>(ResourceDefinition resource) where T : class =>
        _resourceDense.ContainsKey(resource) ? GetObjectResource<T>(resource) : null;

    public T GetResource<T>(ResourceDefinition<T> resource) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.Of(this);
    }

    public void SetResource<T>(ResourceDefinition<T> resource, in T value) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(resource);
        resource.Put(this, value);
    }

    internal T ReadResource<T>(ResourceDefinition resource, RowCodec<T> codec) where T : unmanaged => codec.Read(GetResourceWords(resource), 0);

    internal void WriteResource<T>(ResourceDefinition resource, RowCodec<T> codec, in T value) where T : unmanaged
    {
        var words = GetResourceWords(resource);
        words.Clear();
        codec.Write(words, 0, in value);
        resource.Schema.RefuseTemporary(words, resource.Id);
        Revision++;
    }

    /// <summary>
    /// The object that the Resource holds, or null while nothing has been inserted; throws when no Plugin of the game registers
    /// the Resource.
    /// </summary>
    public T? GetObjectResource<T>(ResourceDefinition<T> resource) where T : class =>
        GetObjectResource<T>((ResourceDefinition)resource);

    public void InsertObjectResource<T>(ResourceDefinition<T> resource, T value) where T : class =>
        InsertObjectResource<T>((ResourceDefinition)resource, value);

    internal object? GetRawResource(ResourceDefinition resource) =>
        resource.IsObject ? _objectResources[DenseOf(resource)] : GetResource(resource);

    public Span<uint> GetResourceWords(ResourceDefinition resource)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (resource.IsObject)
            throw new InvalidOperationException($"Object Resource \"{resource.Id}\" has no unmanaged words.");
        var dense = DenseOf(resource);
        return new Span<uint>(_resourceBuffer + _resourceByteOffsets[dense], _resourceStrides[dense]);
    }

    public Query Query(QuerySpec spec) => new(this, spec);

    /// <summary>Clamps chunk change ticks older than <see cref="Core.Query.MaxTickAge"/> relative to <paramref name="tick"/>.</summary>
    internal void ClampTicks(uint tick)
    {
        var oldest = unchecked(tick - Core.Query.MaxTickAge);
        foreach (var archetype in _archetypes)
        {
            foreach (var chunk in archetype.ChunkList)
            {
                var ticks = chunk.Ticks;
                for (var s = 0; s < ticks.Length; s++)
                {
                    if (unchecked(tick - ticks[s]) > Core.Query.MaxTickAge)
                    {
                        ticks[s] = oldest;
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var archetype in _archetypes)
        {
            foreach (var chunk in archetype.ChunkList) chunk.Dispose();
            archetype.ChunkList.Clear();
            archetype.Spare?.Dispose();
            archetype.Spare = null;
        }
        foreach (var pool in _chunkFreelist.Values)
        {
            while (pool.Count > 0) pool.Pop().Dispose();
        }
        _chunkFreelist.Clear();
        if (_resourceBuffer is not null)
        {
            NativeMemory.AlignedFree(_resourceBuffer);
            _resourceBuffer = null;
        }
        Messages.Dispose();
    }
}
