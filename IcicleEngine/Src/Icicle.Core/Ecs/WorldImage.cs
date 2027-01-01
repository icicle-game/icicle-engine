using System.Runtime.InteropServices;

namespace Icicle.Core;

/// <summary>
/// All a <see cref="World"/> held at one moment: the rows, ids and change ticks of every Chunk, which ids are free, the
/// order of siblings, the plain Resources and the tick. Of objects it holds the references, so one that a Game changes in
/// place shows as it is now. Object Resources that are no state of the game, and Messages, are no part of it.
/// </summary>
public sealed class WorldImage
{
    internal sealed record ChunkImage(int Rows, byte[] Entities, byte[] Ticks, Array?[] Columns);

    internal sealed record Content(
        uint Tick,
        uint SceneSpawns,
        ChunkImage[][] Archetypes,
        byte[][] Locations,
        uint NextIndex,
        byte[][] FreeIndices,
        uint FreeHead,
        uint FreeTail,
        uint FirstRoot,
        uint LastRoot,
        int Alive,
        KeyValuePair<string, Entity[]>[] SceneIds,
        KeyValuePair<Entity, SceneMemberRecord>[] SceneMembers,
        byte[][] Resources,
        object?[] Objects);

    /// <summary>Arrays of images that went, to fill again: what is kept for thousands of Steps costs the garbage collector its most.</summary>
    /// <param name="images">As many as this many images take are kept.</param>
    internal sealed class Arrays(int images = 1)
    {
        private readonly Dictionary<int, Stack<byte[]>> _byLength = [];
        private long _bytes;

        public byte[]? Take(int length)
        {
            if (!_byLength.TryGetValue(length, out var found) || !found.TryPop(out var array)) return null;
            _bytes -= length;
            return array;
        }

        public void Clear()
        {
            _byLength.Clear();
            _bytes = 0;
        }

        /// <summary>Takes the arrays of <paramref name="gone"/>, which nobody reads any more, but for those that <paramref name="next"/> shares.</summary>
        public void Add(WorldImage gone, WorldImage? next)
        {
            // Lengths that no image has any more would stay for ever.
            if (_bytes > images * (next ?? gone).Bytes) Clear();

            void Give(byte[] array, byte[]? kept)
            {
                if (ReferenceEquals(array, kept)) return;
                ref var stack = ref CollectionsMarshal.GetValueRefOrAddDefault(_byLength, array.Length, out _);
                (stack ??= new()).Push(array);
                _bytes += array.Length;
            }

            void GiveAll(byte[][] pages, byte[][]? kept)
            {
                for (var i = 0; i < pages.Length; i++) Give(pages[i], i < kept?.Length ? kept[i] : null);
            }

            for (var a = 0; a < gone.Held.Archetypes.Length; a++)
            {
                var (chunks, kept) = (gone.Held.Archetypes[a], next?.Held.Archetypes.ElementAtOrDefault(a) ?? []);
                for (var c = 0; c < chunks.Length; c++)
                {
                    var (old, now) = (chunks[c], c < kept.Length ? kept[c] : null);
                    if (ReferenceEquals(old, now)) continue;
                    Give(old.Entities, now?.Entities);
                    Give(old.Ticks, now?.Ticks);
                    for (var s = 0; s < old.Columns.Length; s++)
                    {
                        if (old.Columns[s] is byte[] column) Give(column, now?.Columns[s] as byte[]);
                    }
                }
            }
            GiveAll(gone.Held.Locations, next?.Held.Locations);
            GiveAll(gone.Held.FreeIndices, next?.Held.FreeIndices);
            GiveAll(gone.Held.Resources, next?.Held.Resources);
        }
    }

    internal WorldImage(World world, Content held, long bytes, long ownBytes) =>
        (World, Held, Bytes, OwnBytes) = (world, held, bytes, ownBytes);

    internal World World { get; }
    internal Content Held { get; }

    /// <summary>What the image would take alone.</summary>
    public long Bytes { get; }

    /// <summary>What it takes beside the image it was compared with.</summary>
    public long OwnBytes { get; }

    /// <summary>
    /// Whether both hold the same Entities with the same Components and values, in the same order, and the same plain Resources.
    /// When something changed does not count.
    /// </summary>
    internal bool HoldsTheSameAs(WorldImage other)
    {
        static bool Same(Array? a, Array? b) => ReferenceEquals(a, b) || (a, b) switch
        {
            (byte[] one, byte[] two) => one.AsSpan().SequenceEqual(two),
            (object?[] one, object?[] two) => one.AsSpan().SequenceEqual(two),
            _ => false,
        };

        static bool SameChunk((ChunkImage, ChunkImage) pair) => ReferenceEquals(pair.Item1, pair.Item2) ||
            (Same(pair.Item1.Entities, pair.Item2.Entities) && pair.Item1.Columns.Zip(pair.Item2.Columns).All(static columns => Same(columns.First, columns.Second)));

        // One may know more Archetypes than the other, which then has nothing in them.
        for (var i = 0; i < Math.Max(Held.Archetypes.Length, other.Held.Archetypes.Length); i++)
        {
            var (chunks, others) = (Held.Archetypes.ElementAtOrDefault(i) ?? [], other.Held.Archetypes.ElementAtOrDefault(i) ?? []);
            if (chunks.Length != others.Length || !chunks.Zip(others).All(SameChunk)) return false;
        }
        return Held.Resources.Zip(other.Held.Resources).All(static pages => Same(pages.First, pages.Second));
    }
}

public sealed unsafe partial class World
{
    // Small enough that a spawned Entity does not copy the table of all of them, large enough that a comparison is cheap.
    private const int PageBytes = 1 << 14;

    private WorldImage? _present;
    // _sceneIdIndex as the last image holds it, until it changes.
    private KeyValuePair<string, Entity[]>[]? _sceneIds;

    /// <summary>The image that <see cref="Show"/> put in the place of the present content, or null.</summary>
    public WorldImage? Shown { get; private set; }

    /// <summary>How often other content took the place of all there was, without a Lifecycle Message or a newer change tick. Who keeps anything per Entity outside the World starts over when this moves.</summary>
    public int Replacements { get; private set; }

    /// <summary>An image of the content as it is now. What is equal in <paramref name="previous"/>, compared byte by byte, is shared with it.</summary>
    public WorldImage Capture(WorldImage? previous = null) => Capture(previous, null);

    internal WorldImage Capture(WorldImage? previous, WorldImage.Arrays? spare)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var old = previous?.Held;
        long all = 0, own = 0;

        T Taken<T>(T kept, T? before, long bytes) where T : class
        {
            all += bytes;
            if (!ReferenceEquals(kept, before)) own += bytes;
            return kept;
        }

        byte[] Bytes(ReadOnlySpan<byte> now, byte[]? before)
        {
            if (before is not null && now.SequenceEqual(before)) return Taken(before, before, now.Length);
            var copy = spare?.Take(now.Length) ?? GC.AllocateUninitializedArray<byte>(now.Length);
            now.CopyTo(copy);
            return Taken(copy, before, now.Length);
        }

        byte[][] Pages(ReadOnlySpan<byte> now, byte[][]? before)
        {
            var pages = new byte[(now.Length + PageBytes - 1) / PageBytes][];
            for (var i = 0; i < pages.Length; i++)
                pages[i] = Bytes(now.Slice(i * PageBytes, Math.Min(PageBytes, now.Length - i * PageBytes)), before?.ElementAtOrDefault(i));
            return pages;
        }

        object?[] Objects(ReadOnlySpan<object?> now, object?[]? before)
        {
            var same = before?.Length == now.Length;
            for (var i = 0; same && i < now.Length; i++) same = ReferenceEquals(now[i], before![i]);
            return Taken(same ? before! : now.ToArray(), before, now.Length * (long)sizeof(nint));
        }

        WorldImage.ChunkImage ChunkOf(Archetype archetype, Chunk chunk, WorldImage.ChunkImage? before)
        {
            var rows = chunk.Length;
            var entities = Bytes(MemoryMarshal.AsBytes(chunk.Entities), before?.Entities);
            var ticks = Bytes(MemoryMarshal.AsBytes(chunk.Ticks), before?.Ticks);
            var same = before is not null && ReferenceEquals(entities, before.Entities) && ReferenceEquals(ticks, before.Ticks);
            var columns = new Array?[archetype.Components.Count];
            for (var s = 0; s < columns.Length; s++)
            {
                var was = before?.Columns[s];
                columns[s] = chunk.GetObjectsBySlot(s) is { } objects ? Objects(objects.AsSpan(0, rows), (object?[]?)was)
                    : archetype.Strides[s] > 0 ? Bytes(new(chunk.ColumnWordPtr(s), rows * archetype.Strides[s] * 4), (byte[]?)was)
                    : null;
                same &= ReferenceEquals(columns[s], was);
            }
            return same ? before! : new(rows, entities, ticks, columns);
        }

        var archetypes = new WorldImage.ChunkImage[_archetypes.Count][];
        for (var a = 0; a < archetypes.Length; a++)
        {
            var chunks = _archetypes[a].ChunkList;
            var before = old?.Archetypes.ElementAtOrDefault(a);
            var kept = chunks.Count == 0 ? [] : new WorldImage.ChunkImage[chunks.Count];
            for (var c = 0; c < kept.Length; c++) kept[c] = ChunkOf(_archetypes[a], chunks[c], before?.ElementAtOrDefault(c));
            archetypes[a] = kept;
        }

        var members = _sceneLedger?.Members ?? [];
        _sceneIds ??= [.. _sceneIdIndex.Select(static id => KeyValuePair.Create(id.Key, id.Value.ToArray()))];
        var held = new WorldImage.Content(
            Tick,
            SceneSpawns,
            archetypes,
            Pages(MemoryMarshal.AsBytes(_locations.AsSpan(0, (int)_nextIndex)), old?.Locations),
            _nextIndex,
            Pages(MemoryMarshal.AsBytes(_freeIndices.AsSpan()), old?.FreeIndices),
            _freeHead,
            _freeTail,
            _firstRoot,
            _lastRoot,
            AliveEntityCount,
            Taken(_sceneIds, old?.SceneIds, _sceneIds.Length * 64L),
            Taken(members, old?.SceneMembers, members.Length * 64L),
            Pages(new(_resourceBuffer, _resourceBytes), old?.Resources),
            Objects(_objectResources, old?.Objects));
        return new WorldImage(this, held, all, own);
    }

    /// <summary>
    /// Puts <paramref name="image"/> in the place of the content until <see cref="Return"/>. No Lifecycle Message is written, and
    /// the change ticks are those of the image. What is written meanwhile is lost.
    /// </summary>
    internal void Show(WorldImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!ReferenceEquals(image.World, this)) throw new ArgumentException("The image is one of another World.", nameof(image));
        _present ??= Capture(image);
        Put(image.Held);
        Replacements++;
        Shown = image;
    }

    /// <summary>Puts the content back that <see cref="Show"/> first replaced, bit for bit. Does nothing when nothing is shown.</summary>
    internal void Return()
    {
        if (_present is not { } present) return;
        Put(present.Held);
        Replacements++;
        _present = null;
        Shown = null;
    }

    /// <summary>Puts <paramref name="image"/> in the place of the content for good: the World goes on from there.</summary>
    /// <param name="soon">Whether it is soon where it was, so that who keeps something per Entity goes on with that: <see cref="NoteDifferences"/> tells what is other then.</param>
    internal void GoBack(WorldImage image, bool soon = false)
    {
        if (!ReferenceEquals(image.World, this)) throw new ArgumentException("The image is one of another World.", nameof(image));
        if (Shown is not null) throw new InvalidOperationException("The World shows an image: return to the present first.");
        Put(image.Held);
        if (!soon) Replacements++;
    }

    /// <summary>How often <see cref="NoteDifferences"/> has compared.</summary>
    internal int Comparisons { get; private set; }

    /// <summary>
    /// Compares the content with <paramref name="before"/>, which some have seen last: for a Query whose <see cref="Query.SeenAt"/> is
    /// this comparison, all that differs counts as changed. <paramref name="told"/> gets the Entities that a tracked Component came
    /// to or went from, for which there may be no Lifecycle Message.
    /// </summary>
    internal WorldImage NoteDifferences(WorldImage before, WorldImage.Arrays? spare, Action<ComponentDefinition, bool, Entity> told)
    {
        var now = Capture(before, spare);
        Comparisons++;
        Dictionary<Entity, Archetype>? had = null, has = null;
        for (var a = 0; a < now.Held.Archetypes.Length; a++)
        {
            var (chunks, others) = (now.Held.Archetypes[a], before.Held.Archetypes.ElementAtOrDefault(a) ?? []);
            for (var c = 0; c < Math.Max(chunks.Length, others.Length); c++)
            {
                var (one, other) = (chunks.ElementAtOrDefault(c), others.ElementAtOrDefault(c));
                if (ReferenceEquals(one, other)) continue;
                var moved = !ReferenceEquals(one?.Entities, other?.Entities);
                if (one is not null) _archetypes[a].ChunkList[c].NoteDifferences(Comparisons, slot => moved || !ReferenceEquals(one.Columns[slot], other!.Columns[slot]));
                if (!moved) continue;
                foreach (var entity in MemoryMarshal.Cast<byte, Entity>((other?.Entities).AsSpan())) (had ??= [])[entity] = _archetypes[a];
                foreach (var entity in MemoryMarshal.Cast<byte, Entity>((one?.Entities).AsSpan())) (has ??= [])[entity] = _archetypes[a];
            }
        }
        foreach (var (entity, archetype) in had ?? [])
        {
            var next = has?.GetValueOrDefault(entity);
            if (ReferenceEquals(next, archetype)) continue;
            foreach (var component in archetype.Components) if (component.Track && next?.Has(component) != true) told(component, false, entity);
        }
        foreach (var (entity, archetype) in has ?? [])
        {
            var last = had?.GetValueOrDefault(entity);
            if (ReferenceEquals(last, archetype)) continue;
            foreach (var component in archetype.Components) if (component.Track && last?.Has(component) != true) told(component, true, entity);
        }
        return now;
    }

    private void Put(WorldImage.Content image)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        static void Fill(byte[][] pages, Span<byte> to)
        {
            for (var i = 0; i < pages.Length; i++) pages[i].CopyTo(to[(i * PageBytes)..]);
        }

        // Archetypes are only ever added, so those of the image are the first ones here.
        for (var a = 0; a < _archetypes.Count; a++)
        {
            var archetype = _archetypes[a];
            var kept = image.Archetypes.ElementAtOrDefault(a) ?? [];
            var chunks = archetype.ChunkList;
            while (chunks.Count > kept.Length) ReleaseTailChunk(archetype);
            while (chunks.Count < kept.Length) chunks.Add(AcquireChunk(archetype));
            for (var c = 0; c < kept.Length; c++)
            {
                var (rows, entities, ticks, columns) = kept[c];
                var chunk = chunks[c];
                chunk.Length = rows;
                entities.CopyTo(MemoryMarshal.AsBytes(chunk.AllEntities));
                ticks.CopyTo(MemoryMarshal.AsBytes(chunk.Ticks));
                for (var s = 0; s < columns.Length; s++)
                {
                    if (chunk.GetObjectsBySlot(s) is { } objects)
                    {
                        columns[s]!.CopyTo(objects, 0);
                        Array.Clear(objects, rows, objects.Length - rows);
                    }
                    else if (columns[s] is byte[] words)
                    {
                        words.CopyTo(new Span<byte>(chunk.ColumnWordPtr(s), words.Length));
                    }
                }
            }
        }

        Fill(image.Locations, MemoryMarshal.AsBytes(_locations.AsSpan()));
        _nextIndex = image.NextIndex;
        var free = image.FreeIndices.Sum(static page => page.Length) / sizeof(uint);
        if (_freeIndices.Length != free) _freeIndices = new uint[free];
        Fill(image.FreeIndices, MemoryMarshal.AsBytes(_freeIndices.AsSpan()));
        (_freeHead, _freeTail) = (image.FreeHead, image.FreeTail);
        (_firstRoot, _lastRoot) = (image.FirstRoot, image.LastRoot);
        AliveEntityCount = image.Alive;

        _sceneIdIndex.Clear();
        foreach (var (id, entities) in image.SceneIds) _sceneIdIndex[id] = [.. entities];
        _sceneIds = image.SceneIds;
        if (_sceneLedger is { } ledger) ledger.Members = image.SceneMembers;

        Fill(image.Resources, new(_resourceBuffer, _resourceBytes));
        foreach (var (resource, dense) in _resourceDense)
        {
            if (resource is { IsObject: true, IsState: true }) _objectResources[dense] = image.Objects[dense];
        }

        (Tick, SceneSpawns) = (image.Tick, image.SceneSpawns);
        for (var i = 0; i < _stamps.Length; i++) _stamps[i]++;
        Revision++;
        Structure++;
        Observe?.Invoke(StructuralChangeKind.Replace, Entity.None, []);
    }
}
