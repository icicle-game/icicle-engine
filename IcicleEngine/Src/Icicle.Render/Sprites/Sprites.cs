using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Pools;
using Icicle.Render.Sprites;

namespace Icicle.Render;

/// <summary>Whether a <see cref="Sprite"/> shows a texture Asset or an image the Game made.</summary>
public enum SpriteSource
{
    /// <summary>A texture Asset.</summary>
    Texture,
    /// <summary>An Image Target that a Camera draws.</summary>
    Image,
}

/// <summary>A rectangle that shows a texture or a part of it. Only Cameras on the Render Path <c>icicle.2d</c> draw it.</summary>
[IcicleComponent("icicle.Sprite", Track = true, Requires = [typeof(Transform), typeof(Sorting), typeof(InheritedVisibility)])]
public partial struct Sprite
{
    /// <summary>Whether <see cref="Texture"/> or <see cref="Image"/> is shown.</summary>
    public SpriteSource Source;

    /// <summary>The texture to show; empty is plain white and needs a <see cref="Size"/>.</summary>
    [IcicleField(AssetKind = "icicle.texture")]
    public AssetHandle Texture;

    /// <summary>Number of the Image Target to show, with the Source <see cref="SpriteSource.Image"/>: that of the Camera that draws it.</summary>
    public uint Image;

    /// <summary>The part of the texture to show: x, y, width and height from its top left, as shares from 0 to 1.</summary>
    [IcicleField(Discrete = true)]
    public Vector4 Rect = new(0f, 0f, 1f, 1f);

    /// <summary>Multiplies the colors and the opacity of the texture.</summary>
    [IcicleField(Color = true)]
    public Vector4 Color = new(1f, 1f, 1f, 1f);

    /// <summary>Width and height in meters; 0, 0 takes the size of the shown part of <see cref="Texture"/>. An Image Target has no size of its own, so it needs one here.</summary>
    public Vector2 Size;
    /// <summary>The point of the rectangle that lies on the Entity: 0, 0 is the bottom left and 1, 1 the top right.</summary>
    public Vector2 Anchor = new(0.5f, 0.5f);
    /// <summary>1 mirrors left and right, 2 mirrors top and bottom, 3 does both.</summary>
    public uint Flags;

    /// <summary>Material that draws the rectangle. Empty shows the texture unlit.</summary>
    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle Material;
}

/// <summary>A named Sorting Layer and its Sort Axis: the direction along which positions draw later.</summary>
public sealed record SortingLayer(string Name, float[] Axis);

/// <summary>The Sprite Pool's uploaded GPU buffers; an upload may replace any of them.</summary>
public readonly record struct SpritePoolBuffers(
    IGpuBuffer Records,
    IGpuBuffer Sorted,
    IGpuBuffer Segments);

/// <summary>Snapshot of an <c>icicle.Sprite</c> component for direct CPU submission.</summary>
public sealed record SpriteData
{
    public string Source { get; init; } = "texture";
    public uint Texture { get; init; }
    public uint Image { get; init; }
    public float[] Rect { get; init; } = [0f, 0f, 1f, 1f];
    public float[] Color { get; init; } = [1f, 1f, 1f, 1f];
    public float[] Size { get; init; } = [0f, 0f];
    public float[] Anchor { get; init; } = [0.5f, 0.5f];
    public uint Flags { get; init; }
    public uint Material { get; init; }
}

/// <summary>
/// CPU + GPU Sprite Pool storing 112-byte (<c>28 u32</c>) records per slot in WGSL <c>Sprite</c> layout:
/// <c>transform</c> (mat3x4f, words 0..11), <c>color</c> (vec4f, words 12..15), <c>rect</c> (vec4f, words 16..19),
/// <c>size</c> (vec2f, words 20..21), <c>anchor</c> (vec2f, words 22..23), <c>texture</c> (u32, word 24),
/// <c>material</c> (u32, word 25), <c>flags</c> (u32, word 26), <c>_pad</c> (u32, word 27).
/// </summary>
public sealed class SpritePool : IDisposable, IResource<SpritePool>
{
    static ResourceDefinition<SpritePool> IResource<SpritePool>.Definition => Resource;

    public const int RecordBytes = 112;
    public const int RecordWords = RecordBytes / 4; // 28

    public const int WordTransform = 0;
    public const int WordColor = 12;
    public const int WordRect = 16;
    public const int WordSize = 20;
    public const int WordAnchor = 22;
    public const int WordTexture = 24;
    public const int WordMaterial = 25;
    public const int WordFlags = 26;

    public static ResourceDefinition<SpritePool> Resource { get; } =
        ResourceDefinition.DefineObject<SpritePool>("icicle.SpritePool", state: false);

    public SortedSprites Sorted { get; } = new();

    public Func<uint, uint> TextureHandle { get; set; } = static texture => texture;
    public Func<uint, uint> ImageHandle { get; set; } = static _ => 0u;
    public Func<uint, uint> MaterialSlot { get; set; } = static material => material;
    public Func<uint, int> DrawBucket { get; set; } = static _ => 0;
    public Func<uint, (float Width, float Height)> TextureSize { get; set; } = static _ => (0f, 0f);

    private const uint DenseEntityCap = 2_097_152u;

    private int[] _denseSlots = [];
    private ulong[] _denseEntities = [];
    private readonly Dictionary<Entity, int> _slots = [];
    private readonly List<Entity?> _entities = [];
    private readonly Stack<int> _free = [];
    private readonly DirtyBitset _dirty = new();
    private uint[] _words = [];
    private readonly uint[] _scratch = new uint[RecordWords];
    private uint[] _segWords = [];
    private bool _reordered = true;
    private GrowableBuffer? _records;
    private IGpuBuffer? _sortedBuffer;
    private IGpuBuffer? _segmentsBuffer;
    private GpuSession? _session;
    private SpriteExtractScratch? _extractScratch;

    public ReadOnlySpan<uint> Records => _words.AsSpan(0, _entities.Count * RecordWords);
    public int SlotCount => _entities.Count;
    internal DirtyBitset Dirty => _dirty;
    internal SpriteExtractScratch GetExtractScratch() => _extractScratch ??= new SpriteExtractScratch();

    public int? SlotOf(Entity entity) => TryGetSlot(entity, out var s) ? s : null;
    public Entity? EntityOf(int slot) => slot >= 0 && slot < _entities.Count ? _entities[slot] : null;

    internal bool TryGetSlot(Entity entity, out int slot)
    {
        var idx = entity.Index;
        if (!entity.IsTemporary && idx < (uint)_denseSlots.Length)
        {
            var stored = _denseSlots[idx];
            if (stored != 0 && _denseEntities[idx] == entity.Raw)
            {
                slot = stored - 1;
                return true;
            }
            if (_slots.Count == 0)
            {
                slot = 0;
                return false;
            }
        }
        else if (!entity.IsTemporary && idx < DenseEntityCap)
        {
            slot = 0;
            return false;
        }
        return _slots.TryGetValue(entity, out slot);
    }

    private void SetSlot(Entity entity, int slot)
    {
        var idx = entity.Index;
        if (!entity.IsTemporary && idx < DenseEntityCap)
        {
            if (idx >= (uint)_denseSlots.Length)
            {
                var nextLen = (int)Math.Min(DenseEntityCap, Math.Max(idx + 1u, Math.Max(64u, (uint)_denseSlots.Length * 2u)));
                Array.Resize(ref _denseSlots, nextLen);
                Array.Resize(ref _denseEntities, nextLen);
            }
            if (_denseSlots[idx] == 0 || _denseEntities[idx] == entity.Raw)
            {
                _denseSlots[idx] = slot + 1;
                _denseEntities[idx] = entity.Raw;
                if (_slots.Count > 0) _slots.Remove(entity);
                return;
            }
        }
        _slots[entity] = slot;
    }

    private bool RemoveSlot(Entity entity, out int slot)
    {
        var idx = entity.Index;
        if (!entity.IsTemporary && idx < (uint)_denseSlots.Length)
        {
            var stored = _denseSlots[idx];
            if (stored != 0 && _denseEntities[idx] == entity.Raw)
            {
                slot = stored - 1;
                _denseSlots[idx] = 0;
                _denseEntities[idx] = 0UL;
                return true;
            }
        }
        if (_slots.Count > 0) return _slots.Remove(entity, out slot);
        slot = 0;
        return false;
    }

    public int Allocate(Entity entity)
    {
        if (TryGetSlot(entity, out var held)) return held;
        int slot;
        if (_free.Count > 0)
        {
            slot = _free.Pop();
            _entities[slot] = entity;
        }
        else
        {
            slot = _entities.Count;
            _entities.Add(entity);
        }
        SetSlot(entity, slot);
        var used = _entities.Count * RecordWords;
        if (used > _words.Length)
        {
            var grown = new uint[Math.Max(used, Math.Max(RecordWords * 8, _words.Length * 2))];
            Array.Copy(_words, grown, _words.Length);
            _words = grown;
        }
        return slot;
    }

    public void Free(Entity entity)
    {
        if (!RemoveSlot(entity, out var slot)) return;
        _entities[slot] = null;
        _free.Push(slot);
        Array.Clear(_words, slot * RecordWords, RecordWords);
        _dirty.MarkDirty(slot);
        Sorted.Delete(slot);
    }

    public static (float Width, float Height) ResolveSpriteSize(
        float w,
        float h,
        uint texture,
        ReadOnlySpan<float> rect,
        Func<uint, (float Width, float Height)> textureSize)
    {
        var (tw, th) = w == 0f && h == 0f ? textureSize(texture) : (0f, 0f);
        return (w != 0f ? w : tw * rect[2], h != 0f ? h : th * rect[3]);
    }

    public void Write(Entity entity, SpriteData sprite, ReadOnlySpan<float> transform, SortKeyValue key)
    {
        var floats = MemoryMarshal.Cast<uint, float>(_scratch.AsSpan());
        _scratch.AsSpan().Clear();
        transform[..12].CopyTo(floats.Slice(WordTransform, 12));
        sprite.Color.AsSpan(0, 4).CopyTo(floats.Slice(WordColor, 4));
        sprite.Rect.AsSpan(0, 4).CopyTo(floats.Slice(WordRect, 4));
        var (sw, sh) = ResolveSpriteSize(sprite.Size[0], sprite.Size[1], sprite.Texture, sprite.Rect, TextureSize);
        floats[WordSize] = sw;
        floats[WordSize + 1] = sh;
        sprite.Anchor.AsSpan(0, 2).CopyTo(floats.Slice(WordAnchor, 2));
        _scratch[WordTexture] = string.Equals(sprite.Source, "image", StringComparison.Ordinal)
            ? ImageHandle(sprite.Image)
            : TextureHandle(sprite.Texture);
        var material = MaterialSlot(sprite.Material);
        _scratch[WordMaterial] = material;
        _scratch[WordFlags] = sprite.Flags;
        Put(entity, material, key);
    }

    internal void WriteRaw(
        Entity entity,
        uint resolvedTexture,
        Vector4 rect,
        Vector4 color,
        Vector2 resolvedSize,
        Vector2 anchor,
        uint flags,
        uint resolvedMaterial,
        int resolvedBucket,
        ReadOnlySpan<float> transform,
        SortKeyValue key)
    {
        var slot = Allocate(entity);
        if (WriteRecordWords(
            slot, resolvedTexture, rect, color, resolvedSize, anchor, flags, resolvedMaterial, transform))
        {
            _dirty.MarkDirty(slot);
        }
        Sorted.Set(slot, key, resolvedBucket);
    }

    internal bool WriteRecordWords(
        int slot,
        uint resolvedTexture,
        Vector4 rect,
        Vector4 color,
        Vector2 resolvedSize,
        Vector2 anchor,
        uint flags,
        uint resolvedMaterial,
        ReadOnlySpan<float> transform)
    {
        var dst = _words.AsSpan(slot * RecordWords, RecordWords);
        var changed = Store(dst.Slice(WordTransform, 12), MemoryMarshal.Cast<float, uint>(transform[..12]));
        changed |= Store(dst.Slice(WordColor, 4), MemoryMarshal.Cast<Vector4, uint>(new ReadOnlySpan<Vector4>(in color)));
        changed |= Store(dst.Slice(WordRect, 4), MemoryMarshal.Cast<Vector4, uint>(new ReadOnlySpan<Vector4>(in rect)));
        changed |= Store(dst.Slice(WordSize, 2), MemoryMarshal.Cast<Vector2, uint>(new ReadOnlySpan<Vector2>(in resolvedSize)));
        changed |= Store(dst.Slice(WordAnchor, 2), MemoryMarshal.Cast<Vector2, uint>(new ReadOnlySpan<Vector2>(in anchor)));
        changed |= dst[WordTexture] ^ resolvedTexture;
        dst[WordTexture] = resolvedTexture;
        changed |= dst[WordMaterial] ^ resolvedMaterial;
        dst[WordMaterial] = resolvedMaterial;
        changed |= dst[WordFlags] ^ flags;
        dst[WordFlags] = flags;
        changed |= dst[27];
        dst[27] = 0u;
        return changed != 0u;
    }

    /// <summary>Copies the words; not 0 when one of them is new.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Store(Span<uint> to, ReadOnlySpan<uint> from)
    {
        var changed = 0u;
        for (var i = 0; i < to.Length; i++)
        {
            changed |= to[i] ^ from[i];
            to[i] = from[i];
        }
        return changed;
    }

    private void Put(Entity entity, uint material, SortKeyValue key)
    {
        var slot = Allocate(entity);
        if (Store(_words.AsSpan(slot * RecordWords, RecordWords), _scratch) != 0u) _dirty.MarkDirty(slot);
        Sorted.Set(slot, key, DrawBucket(material));
    }

    public void Sort()
    {
        if (Sorted.Update()) _reordered = true;
    }

    public SpritePoolBuffers Upload(GpuSession session)
    {
        if (!ReferenceEquals(session, _session))
        {
            _records?.Dispose();
            _sortedBuffer?.Dispose();
            _segmentsBuffer?.Dispose();
            _records = new GrowableBuffer(session, PublishedResources.SpritePool, GpuBufferUsage.Storage | GpuBufferUsage.CopyDst);
            _sortedBuffer = null;
            _segmentsBuffer = null;
            _session = session;
            _reordered = true;
            for (var s = 0; s < _entities.Count; s++) _dirty.MarkDirty(s);
        }

        var storage = _records!;
        var needed = Math.Max(RecordBytes, _entities.Count * RecordBytes);
        var grown = GrowableBuffer.GrownCapacity(
            [(int)storage.Size],
            [needed],
            caps => GrowableBuffer.StorageRefusal(session, "The Sprite Pool", [(ulong)caps[0]]));
        if (grown is not null)
        {
            storage.Grow((ulong)grown[0]);
            for (var s = 0; s < _entities.Count; s++) _dirty.MarkDirty(s);
        }

        if (_dirty.HasDirty && _entities.Count > 0)
        {
            foreach (var (first, end) in _dirty.DrainRuns(_entities.Count))
            {
                var run = _words.AsSpan(first * RecordWords, (end - first) * RecordWords);
                session.Device.Queue.WriteBuffer(
                    storage.Buffer,
                    (ulong)(first * RecordBytes),
                    MemoryMarshal.AsBytes(run));
            }
        }
        else
        {
            _dirty.Clear();
        }

        if (_reordered || _sortedBuffer is null || _segmentsBuffer is null)
        {
            _sortedBuffer = StorageWords.Upload(session, PublishedResources.SortedSprites, _sortedBuffer, Sorted.SlotWords);

            var segs = Sorted.Segments;
            var segWordCount = segs.Count * 2;
            if (_segWords.Length < segWordCount) _segWords = new uint[segWordCount];
            for (var i = 0; i < segs.Count; i++)
            {
                _segWords[i * 2] = (uint)segs[i].First;
                _segWords[i * 2 + 1] = (uint)segs[i].Count;
            }
            _segmentsBuffer = StorageWords.Upload(session, PublishedResources.SpriteSegments, _segmentsBuffer, _segWords.AsSpan(0, segWordCount));
            _reordered = false;
        }

        return new SpritePoolBuffers(storage.Buffer, _sortedBuffer, _segmentsBuffer);
    }

    public void Dispose()
    {
        _records?.Dispose();
        _sortedBuffer?.Dispose();
        _segmentsBuffer?.Dispose();
        _records = null;
        _sortedBuffer = null;
        _segmentsBuffer = null;
        _session = null;
    }
}

/// <summary>The place of a Sprite in the drawing order; the lowest draws first. The engine works it out from Sorting and the position each Step, and a Game only reads it.</summary>
[IcicleComponent("icicle.SortKey", Derived = true)]
public partial struct SortKey
{
    /// <summary>The upper 32 bits: Sorting Layer, order in it, and the start of the position along the Sort Axis.</summary>
    public uint Hi;
    /// <summary>The lower 32 bits: the rest of the position along the Sort Axis.</summary>
    public uint Lo;
}

/// <summary>Which Sprites cover which: first by layer, then by order, then by the position along the layer's Sort Axis.</summary>
[IcicleComponent("icicle.Sorting", Requires = [typeof(SortKey)])]
public partial struct Sorting
{
    /// <summary>Index of the Sorting Layer in <c>icicle.SortingLayers</c>, at most 255; a higher one covers a lower one. An index without a layer sorts along +Z.</summary>
    public uint Layer;
    /// <summary>Order within the layer: the higher covers the lower. It is held between -32768 and 32767.</summary>
    public int Order;
}

/// <summary>2D Sprite components (<c>icicle.SortKey</c>, <c>icicle.Sorting</c>, <c>icicle.Sprite</c>) and <c>icicle.SortingLayers</c>.</summary>
public static class SpriteComponents
{
    private static readonly float[] DefaultAxis = [0f, 0f, 1f];

    public static ComponentDefinition<SortKey> SortKey => global::Icicle.Render.SortKey.Definition;

    public static ComponentDefinition<Sorting> Sorting => global::Icicle.Render.Sorting.Definition;

    internal static readonly ColumnField<uint> SpriteSource = global::Icicle.Render.Sprite.Definition.Schema.Column<uint>("source");
    internal static readonly ColumnField<uint> SpriteTexture = global::Icicle.Render.Sprite.Definition.Schema.Column<uint>("texture");
    internal static readonly ColumnField<uint> SpriteImage = global::Icicle.Render.Sprite.Definition.Schema.Column<uint>("image");
    internal static readonly ColumnField<Vector4> SpriteRect = global::Icicle.Render.Sprite.Definition.Schema.Column<Vector4>("rect");
    internal static readonly ColumnField<Vector4> SpriteColor = global::Icicle.Render.Sprite.Definition.Schema.Column<Vector4>("color");
    internal static readonly ColumnField<Vector2> SpriteSize = global::Icicle.Render.Sprite.Definition.Schema.Column<Vector2>("size");
    internal static readonly ColumnField<Vector2> SpriteAnchor = global::Icicle.Render.Sprite.Definition.Schema.Column<Vector2>("anchor");
    internal static readonly ColumnField<uint> SpriteFlags = global::Icicle.Render.Sprite.Definition.Schema.Column<uint>("flags");
    internal static readonly ColumnField<uint> SpriteMaterial = global::Icicle.Render.Sprite.Definition.Schema.Column<uint>("material");

    public static ComponentDefinition<Sprite> Sprite => global::Icicle.Render.Sprite.Definition;

    private sealed class SortingLayersSerializer : IValueSerializer
    {
        public JsonNode? Save(object value)
        {
            var layers = (IReadOnlyList<SortingLayer>)value;
            var arr = new JsonArray();
            foreach (var l in layers)
            {
                arr.Add((JsonNode?)new JsonObject
                {
                    ["name"] = l.Name,
                    ["axis"] = RenderJson.Floats(l.Axis),
                });
            }
            return arr;
        }

        public object Load(JsonNode? node)
        {
            if (node is not JsonArray arr) return new[] { new SortingLayer("default", [0f, 0f, 1f]) };
            var result = new List<SortingLayer>(arr.Count);
            for (var i = 0; i < arr.Count; i++)
            {
                var layer = new JsonFields(arr[i] as JsonObject ?? throw IcicleError.InvalidParams($"[{i}]", "must be an object"), path: $"[{i}]");
                result.Add(new SortingLayer(layer.StringOrNull("name") ?? "default", layer.FloatsOrNull("axis", 3) ?? [0f, 0f, 1f]));
            }
            return result.Count > 0 ? result.ToArray() : new[] { new SortingLayer("default", [0f, 0f, 1f]) };
        }
    }

    public static ResourceDefinition SortingLayers { get; } = ResourceDefinition.DefineObject<IReadOnlyList<SortingLayer>>(
        "icicle.SortingLayers",
        serializer: new SortingLayersSerializer(),
        threadSafe: true);

    public static SortKeyValue ComputeSpriteSortKey(
        uint layer,
        int order,
        ReadOnlySpan<float> matrix,
        IReadOnlyList<SortingLayer>? layers)
    {
        var axis = layers is not null && layer < (uint)layers.Count ? layers[(int)layer].Axis : DefaultAxis;
        var projection = matrix[3] * axis[0] + matrix[7] * axis[1] + matrix[11] * axis[2];
        return SortKeyPacker.Pack((int)Math.Min(layer, 255u), order, projection);
    }
}

/// <summary>Sprites and their Sort Keys, and the Sprite Pool that Extract keeps in step with them.</summary>
public static class SpritePlugin
{
    private static readonly ColumnField<uint> SortingLayerField = SpriteComponents.Sorting.Schema.Column<uint>("layer");
    private static readonly ColumnField<int> SortingOrder = SpriteComponents.Sorting.Schema.Column<int>("order");
    private static readonly ColumnField<uint> SortKeyHi = SpriteComponents.SortKey.Schema.Column<uint>("hi");
    private static readonly ColumnField<uint> SortKeyLo = SpriteComponents.SortKey.Schema.Column<uint>("lo");
    private static readonly int GlobalMatrixAt = CoreComponents.GlobalTransform.Schema.UnmaskedOffset("matrix");

    public static SystemDefinition KeysSystem { get; } = SystemDefinition.Define(
        "icicle.sort2d.keys",
        on: CoreSchedules.PostUpdate,
        after: [TransformPlugin.TransformSetId],
        paramsMap: new()
        {
            ["sprites"] = SystemParam.ParallelQuery(
                [QueryTerm.Read(SpriteComponents.Sorting), QueryTerm.Read(CoreComponents.GlobalTransform)],
                new QueryFilter(With: [SpriteComponents.SortKey]),
                slicePartitions: 32),
            ["keys"] = SystemParam.Query([QueryTerm.Write(SpriteComponents.SortKey)]),
            ["layers"] = SystemParam.Res(SpriteComponents.SortingLayers),
        },
        run: static ctx =>
        {
            var q = ctx.Query("sprites");
            var slices = ctx.CurrentSlice is { } only ? [only] : q.Slices(32);
            ComputeKeySlices(ctx, slices);
        },
        runSlices: ComputeKeySlices);

    private static void ComputeKeySlices(SystemContext ctx, IReadOnlyList<QuerySlice> slices)
    {
        ctx.TryResource<IReadOnlyList<SortingLayer>>("layers", out var layers);
        var layerCount = layers?.Count ?? 0;
        Span<Vector3> axesBuf = layerCount <= 32 ? stackalloc Vector3[layerCount] : new Vector3[layerCount];
        for (var i = 0; i < layerCount; i++)
        {
            var a = layers![i].Axis;
            axesBuf[i] = new Vector3(a[0], a[1], a[2]);
        }
        ReadOnlySpan<Vector3> axes = axesBuf;

        var keys = ctx.Query("keys");
        var loc = default(RowLocation);
        var defaultAxis = new Vector3(0f, 0f, 1f);

        for (var s = 0; s < slices.Count; s++)
        {
            var slice = slices[s];
            var chunk = slice.Chunk;
            if (!chunk.TryGetColumn(SpriteComponents.Sorting, out var sCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol) ||
                !chunk.TryGetColumn(SpriteComponents.SortKey, out var kCol))
            {
                continue;
            }
            var ents = chunk.Entities;
            var gf = gCol.Floats;
            var gStride = gCol.StrideWords;
            var stamped = false;

            for (var r = slice.From; r < slice.To; r++)
            {
                var layer = sCol.Get(SortingLayerField, r);
                var order = sCol.Get(SortingOrder, r);
                var axis = layer < (uint)axes.Length ? axes[(int)layer] : defaultAxis;
                var gBase = r * gStride + GlobalMatrixAt;
                var projection = gf[gBase + 3] * axis.X + gf[gBase + 7] * axis.Y + gf[gBase + 11] * axis.Z;
                var key = SortKeyPacker.Pack((int)Math.Min(layer, 255u), order, projection);
                if (kCol.Get(SortKeyHi, r) == key.Hi && kCol.Get(SortKeyLo, r) == key.Lo)
                    continue;
                if (!stamped)
                {
                    if (!keys.Locate(ents[r], ref loc)) continue;
                    stamped = true;
                }
                kCol.Set(SortKeyHi, r, key.Hi);
                kCol.Set(SortKeyLo, r, key.Lo);
            }
        }
    }

    private const int ParallelExtractThreshold = 4096;

    private static bool CanParallel =>
        !OperatingSystem.IsBrowser()
        && RuntimeFeature.IsMultithreadingSupported
        && Environment.ProcessorCount > 1;

    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.sprite.extract",
        on: CoreSchedules.Extract,
        paramsMap: new()
        {
            ["sprites"] = SystemParam.Query(
            [
                QueryTerm.Read(SpriteComponents.Sprite),
                QueryTerm.Read(CoreComponents.GlobalTransform),
                QueryTerm.Read(SpriteComponents.SortKey),
                QueryTerm.Read(VisibilityComponents.InheritedVisibility),
            ]),
            ["alive"] = SystemParam.Query([QueryTerm.Read(SpriteComponents.Sprite)]),
            ["added"] = SystemParam.ReadMessages(LifecycleMessage.Added(SpriteComponents.Sprite)),
            ["removed"] = SystemParam.ReadMessages(LifecycleMessage.Removed(SpriteComponents.Sprite)),
            ["world"] = SystemParam.World(),
        },
        run: static ctx =>
        {
            var pool = ctx.World.GetObjectResource<SpritePool>(SpritePool.Resource);
            if (pool is null) return;
            var alive = ctx.Query("alive");
            var hidden = ctx.World.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);

            foreach (var e in ctx.MessagesReader("added").ReadEntities())
            {
                if (alive.Has(e)) pool.Allocate(e);
            }
            foreach (var e in ctx.MessagesReader("removed").ReadEntities())
            {
                if (!alive.Has(e)) pool.Free(e);
            }

            var chunks = ctx.Query("sprites").Slices(1);
            var totalRows = 0;
            for (var i = 0; i < chunks.Count; i++)
                totalRows += chunks[i].To - chunks[i].From;

            if (totalRows >= ParallelExtractThreshold && CanParallel)
                ExtractParallel(ctx.World, pool, hidden, chunks, totalRows);
            else
                ExtractSerial(ctx.World, pool, hidden, chunks);

            pool.Sort();
        });

    private static void ExtractSerial(World world, SpritePool pool, RenderHiddenState? hidden, IReadOnlyList<QuerySlice> chunks)
    {
        var texFn = pool.TextureHandle;
        var imgFn = pool.ImageHandle;
        var matFn = pool.MaterialSlot;
        var bucketFn = pool.DrawBucket;
        var texSizeFn = pool.TextureSize;
        var hasLastTex = false;
        var lastTex = 0u;
        var lastTexHandle = 0u;
        var hasLastImg = false;
        var lastImg = 0u;
        var lastImgHandle = 0u;
        var hasLastMat = false;
        var lastMat = 0u;
        var lastMatSlot = 0u;
        var hasLastBucket = false;
        var lastBucketKey = 0u;
        var lastBucket = 0;
        var hasLastTexSize = false;
        var lastTexSizeKey = 0u;
        var lastTexW = 0f;
        var lastTexH = 0f;

        for (var c = 0; c < chunks.Count; c++)
        {
            var slice = chunks[c];
            var chunk = slice.Chunk;
            if (!chunk.TryGetColumn(SpriteComponents.Sprite, out var spCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol) ||
                !chunk.TryGetColumn(SpriteComponents.SortKey, out var kCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var vCol))
            {
                continue;
            }
            var ents = chunk.Entities;
            var gf = gCol.Floats;
            var gStride = gCol.StrideWords;

            for (var r = slice.From; r < slice.To; r++)
            {
                var entity = ents[r];
                if (!VisibilityComponents.Drawn(vCol, r, hidden, entity))
                {
                    pool.Free(entity);
                    continue;
                }
                var isImage = spCol.Get(SpriteComponents.SpriteSource, r) == 1u;
                var texture = spCol.Get(SpriteComponents.SpriteTexture, r);
                uint resolvedTex;
                if (isImage)
                {
                    var img = spCol.Get(SpriteComponents.SpriteImage, r);
                    if (!hasLastImg || img != lastImg)
                    {
                        lastImg = img;
                        lastImgHandle = imgFn(img);
                        hasLastImg = true;
                    }
                    resolvedTex = lastImgHandle;
                }
                else
                {
                    if (!hasLastTex || texture != lastTex)
                    {
                        lastTex = texture;
                        lastTexHandle = texFn(texture);
                        hasLastTex = true;
                    }
                    resolvedTex = lastTexHandle;
                }

                var matHandle = spCol.Get(SpriteComponents.SpriteMaterial, r);
                if (!hasLastMat || matHandle != lastMat)
                {
                    lastMat = matHandle;
                    lastMatSlot = matFn(matHandle);
                    hasLastMat = true;
                }
                if (!hasLastBucket || lastMatSlot != lastBucketKey)
                {
                    lastBucketKey = lastMatSlot;
                    lastBucket = bucketFn(lastMatSlot);
                    hasLastBucket = true;
                }

                var rect = spCol.Get(SpriteComponents.SpriteRect, r);
                var size = spCol.Get(SpriteComponents.SpriteSize, r);
                if (size == Vector2.Zero)
                {
                    if (!hasLastTexSize || texture != lastTexSizeKey)
                    {
                        (lastTexW, lastTexH) = texSizeFn(texture);
                        lastTexSizeKey = texture;
                        hasLastTexSize = true;
                    }
                    size = new Vector2(lastTexW * rect.Z, lastTexH * rect.W);
                }

                pool.WriteRaw(
                    entity,
                    resolvedTexture: resolvedTex,
                    rect: rect,
                    color: spCol.Get(SpriteComponents.SpriteColor, r),
                    resolvedSize: size,
                    anchor: spCol.Get(SpriteComponents.SpriteAnchor, r),
                    flags: spCol.Get(SpriteComponents.SpriteFlags, r),
                    resolvedMaterial: lastMatSlot,
                    resolvedBucket: lastBucket,
                    transform: TransformMath.CurrentGlobalMatrix(world, entity, gf.Slice(r * gStride + GlobalMatrixAt, 12)),
                    key: new SortKeyValue(kCol.Get(SortKeyHi, r), kCol.Get(SortKeyLo, r)));
            }
        }
    }

    private static IReadOnlyList<QuerySlice> SplitChunksContiguous(IReadOnlyList<QuerySlice> chunks, int totalRows, int targetPartitions)
    {
        var blockSize = Math.Max(64, (totalRows + targetPartitions - 1) / targetPartitions);
        var result = new List<QuerySlice>(targetPartitions + chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            for (var f = c.From; f < c.To; f += blockSize)
                result.Add(new QuerySlice(c.Archetype, c.Chunk, f, Math.Min(c.To, f + blockSize)));
        }
        return result;
    }

    private static void ExtractParallel(
        World world,
        SpritePool pool,
        RenderHiddenState? hidden,
        IReadOnlyList<QuerySlice> chunks,
        int totalRows)
    {
        var maxWorkers = Math.Min(Environment.ProcessorCount, 32);
        var workSlices = chunks.Count >= maxWorkers ? chunks : SplitChunksContiguous(chunks, totalRows, maxWorkers);
        var partCount = Math.Min(workSlices.Count, maxWorkers);

        var existingSlots = pool.SlotCount;
        var dirtyBits = pool.Dirty.EnsureCapacityAndGetBits(existingSlots);
        var sorted = pool.Sorted;
        var changedBits = sorted.EnsureCapacityAndGetChangedBits(existingSlots);
        var scratch = pool.GetExtractScratch();
        var partitions = scratch.PreparePartitions(partCount);

        var texFn = pool.TextureHandle;
        var imgFn = pool.ImageHandle;
        var matFn = pool.MaterialSlot;
        var bucketFn = pool.DrawBucket;
        var texSizeFn = pool.TextureSize;

        try
        {
            Parallel.For(0, partCount, p =>
            {
                var sStart = (int)((long)p * workSlices.Count / partCount);
                var sEnd = (int)((long)(p + 1) * workSlices.Count / partCount);
                var part = partitions[p];
                var deferred = part.Deferred;

                var hasLastTex = false;
                var lastTex = 0u;
                var lastTexHandle = 0u;
                var hasLastImg = false;
                var lastImg = 0u;
                var lastImgHandle = 0u;
                var hasLastMat = false;
                var lastMat = 0u;
                var lastMatSlot = 0u;
                var hasLastBucket = false;
                var lastBucketKey = 0u;
                var lastBucket = 0;
                var hasLastTexSize = false;
                var lastTexSizeKey = 0u;
                var lastTexW = 0f;
                var lastTexH = 0f;

                var curDirtyWord = -1;
                var curDirtyMask = 0u;
                var minDirtyWord = int.MaxValue;
                var maxDirtyWord = -1;

                var curChangedWord = -1;
                var curChangedMask = 0u;
                var minChangedWord = int.MaxValue;
                var maxChangedWord = -1;
                var addedChanged = 0;

                for (var s = sStart; s < sEnd; s++)
                {
                    var slice = workSlices[s];
                    var chunk = slice.Chunk;
                    if (!chunk.TryGetColumn(SpriteComponents.Sprite, out var spCol) ||
                        !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol) ||
                        !chunk.TryGetColumn(SpriteComponents.SortKey, out var kCol) ||
                        !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var vCol))
                    {
                        continue;
                    }
                    var ents = chunk.Entities;
                    var gf = gCol.Floats;
                    var gStride = gCol.StrideWords;

                    for (var r = slice.From; r < slice.To; r++)
                    {
                        var entity = ents[r];
                        if (!VisibilityComponents.Drawn(vCol, r, hidden, entity))
                        {
                            if (pool.TryGetSlot(entity, out _))
                                deferred.Add(new SpriteExtractScratch.DeferredOp(chunk, r, IsFree: true));
                            continue;
                        }
                        if (!pool.TryGetSlot(entity, out var slot))
                        {
                            deferred.Add(new SpriteExtractScratch.DeferredOp(chunk, r, IsFree: false));
                            continue;
                        }

                        var isImage = spCol.Get(SpriteComponents.SpriteSource, r) == 1u;
                        var texture = spCol.Get(SpriteComponents.SpriteTexture, r);
                        uint resolvedTex;
                        if (isImage)
                        {
                            var img = spCol.Get(SpriteComponents.SpriteImage, r);
                            if (!hasLastImg || img != lastImg)
                            {
                                lastImg = img;
                                lastImgHandle = scratch.ResolveImg(img, imgFn);
                                hasLastImg = true;
                            }
                            resolvedTex = lastImgHandle;
                        }
                        else
                        {
                            if (!hasLastTex || texture != lastTex)
                            {
                                lastTex = texture;
                                lastTexHandle = scratch.ResolveTex(texture, texFn);
                                hasLastTex = true;
                            }
                            resolvedTex = lastTexHandle;
                        }

                        var matHandle = spCol.Get(SpriteComponents.SpriteMaterial, r);
                        if (!hasLastMat || matHandle != lastMat)
                        {
                            lastMat = matHandle;
                            lastMatSlot = scratch.ResolveMat(matHandle, matFn);
                            hasLastMat = true;
                        }
                        if (!hasLastBucket || lastMatSlot != lastBucketKey)
                        {
                            lastBucketKey = lastMatSlot;
                            lastBucket = scratch.ResolveBucket(lastMatSlot, bucketFn);
                            hasLastBucket = true;
                        }

                        var rect = spCol.Get(SpriteComponents.SpriteRect, r);
                        var size = spCol.Get(SpriteComponents.SpriteSize, r);
                        if (size == Vector2.Zero)
                        {
                            if (!hasLastTexSize || texture != lastTexSizeKey)
                            {
                                (lastTexW, lastTexH) = scratch.ResolveTexSize(texture, texSizeFn);
                                lastTexSizeKey = texture;
                                hasLastTexSize = true;
                            }
                            size = new Vector2(lastTexW * rect.Z, lastTexH * rect.W);
                        }

                        if (pool.WriteRecordWords(
                            slot,
                            resolvedTexture: resolvedTex,
                            rect: rect,
                            color: spCol.Get(SpriteComponents.SpriteColor, r),
                            resolvedSize: size,
                            anchor: spCol.Get(SpriteComponents.SpriteAnchor, r),
                            flags: spCol.Get(SpriteComponents.SpriteFlags, r),
                            resolvedMaterial: lastMatSlot,
                            transform: TransformMath.CurrentGlobalMatrix(world, entity, gf.Slice(r * gStride + GlobalMatrixAt, 12))))
                        {
                            var dw = slot >>> 5;
                            var db = 1u << (slot & 31);
                            if (dw == curDirtyWord)
                            {
                                curDirtyMask |= db;
                            }
                            else
                            {
                                if (curDirtyMask != 0u)
                                {
                                    Interlocked.Or(ref dirtyBits[curDirtyWord], curDirtyMask);
                                    if (curDirtyWord < minDirtyWord) minDirtyWord = curDirtyWord;
                                    if (curDirtyWord > maxDirtyWord) maxDirtyWord = curDirtyWord;
                                }
                                curDirtyWord = dw;
                                curDirtyMask = db;
                            }
                        }

                        var key = new SortKeyValue(kCol.Get(SortKeyHi, r), kCol.Get(SortKeyLo, r));
                        if (sorted.WriteEntryUnchecked(slot, key, lastBucket))
                        {
                            var cw = slot >>> 5;
                            var cb = 1u << (slot & 31);
                            if (cw == curChangedWord)
                            {
                                curChangedMask |= cb;
                            }
                            else
                            {
                                if (curChangedMask != 0u)
                                {
                                    var prev = Interlocked.Or(ref changedBits[curChangedWord], curChangedMask);
                                    addedChanged += BitOperations.PopCount(curChangedMask & ~prev);
                                    if (curChangedWord < minChangedWord) minChangedWord = curChangedWord;
                                    if (curChangedWord > maxChangedWord) maxChangedWord = curChangedWord;
                                }
                                curChangedWord = cw;
                                curChangedMask = cb;
                            }
                        }
                    }
                }

                if (curDirtyMask != 0u)
                {
                    Interlocked.Or(ref dirtyBits[curDirtyWord], curDirtyMask);
                    if (curDirtyWord < minDirtyWord) minDirtyWord = curDirtyWord;
                    if (curDirtyWord > maxDirtyWord) maxDirtyWord = curDirtyWord;
                }
                if (curChangedMask != 0u)
                {
                    var prev = Interlocked.Or(ref changedBits[curChangedWord], curChangedMask);
                    addedChanged += BitOperations.PopCount(curChangedMask & ~prev);
                    if (curChangedWord < minChangedWord) minChangedWord = curChangedWord;
                    if (curChangedWord > maxChangedWord) maxChangedWord = curChangedWord;
                }

                part.MinDirtyWord = minDirtyWord;
                part.MaxDirtyWord = maxDirtyWord;
                part.MinChangedWord = minChangedWord;
                part.MaxChangedWord = maxChangedWord;
                part.AddedChanged = addedChanged;
            });

            for (var p = 0; p < partCount; p++)
            {
                var part = partitions[p];
                pool.Dirty.MergeDirtyRange(part.MinDirtyWord, part.MaxDirtyWord);
                sorted.MergeChangedRange(part.MinChangedWord, part.MaxChangedWord, part.AddedChanged);
            }

            // Replay frees and allocations strictly in partition & row order to preserve free-list slot determinism.
            for (var p = 0; p < partCount; p++)
            {
                var deferred = partitions[p].Deferred;
                for (var i = 0; i < deferred.Count; i++)
                {
                    var op = deferred[i];
                    var chunk = op.Chunk;
                    var r = op.Row;
                    var entity = chunk.Entities[r];
                    if (op.IsFree)
                    {
                        pool.Free(entity);
                        continue;
                    }
                    if (!chunk.TryGetColumn(SpriteComponents.Sprite, out var spCol) ||
                        !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol) ||
                        !chunk.TryGetColumn(SpriteComponents.SortKey, out var kCol))
                    {
                        continue;
                    }
                    var gf = gCol.Floats;
                    var isImage = spCol.Get(SpriteComponents.SpriteSource, r) == 1u;
                    var texture = spCol.Get(SpriteComponents.SpriteTexture, r);
                    var resolvedTex = isImage
                        ? scratch.ResolveImg(spCol.Get(SpriteComponents.SpriteImage, r), imgFn)
                        : scratch.ResolveTex(texture, texFn);
                    var resolvedMat = scratch.ResolveMat(spCol.Get(SpriteComponents.SpriteMaterial, r), matFn);
                    var resolvedBucket = scratch.ResolveBucket(resolvedMat, bucketFn);
                    var rect = spCol.Get(SpriteComponents.SpriteRect, r);
                    var size = spCol.Get(SpriteComponents.SpriteSize, r);
                    if (size == Vector2.Zero)
                    {
                        var (tw, th) = scratch.ResolveTexSize(texture, texSizeFn);
                        size = new Vector2(tw * rect.Z, th * rect.W);
                    }
                    pool.WriteRaw(
                        entity,
                        resolvedTexture: resolvedTex,
                        rect: rect,
                        color: spCol.Get(SpriteComponents.SpriteColor, r),
                        resolvedSize: size,
                        anchor: spCol.Get(SpriteComponents.SpriteAnchor, r),
                        flags: spCol.Get(SpriteComponents.SpriteFlags, r),
                        resolvedMaterial: resolvedMat,
                        resolvedBucket: resolvedBucket,
                        transform: TransformMath.CurrentGlobalMatrix(world, entity, gf.Slice(r * gCol.StrideWords + GlobalMatrixAt, 12)),
                        key: new SortKeyValue(kCol.Get(SortKeyHi, r), kCol.Get(SortKeyLo, r)));
                }
            }
        }
        finally
        {
            scratch.Clear(partCount);
        }
    }

    public static PluginDefinition Plugin { get; } = new(
        "icicle.sprite",
        requires: [TransformPlugin.Instance, RenderAssetsPlugin.Plugin, VisibilityPlugin.Plugin],
        register:
        [
            SpriteComponents.SortKey,
            SpriteComponents.Sorting,
            SpriteComponents.Sprite,
            SpriteComponents.SortingLayers,
            SpritePool.Resource,
            new PerfCounter(
                "icicle.render.sprites",
                static world => world.GetObjectResource<SpritePool>(SpritePool.Resource)?.Sorted.Slots.Count ?? 0),
            KeysSystem,
            ExtractSystem,
        ],
        start: static (ctx, _, _) =>
        {
            ctx.World.InsertObjectResource<IReadOnlyList<SortingLayer>>(
                SpriteComponents.SortingLayers,
                [new SortingLayer("default", [0f, 0f, 1f])]);
            ctx.World.InsertObjectResource(SpritePool.Resource, new SpritePool());
            return ValueTask.CompletedTask;
        });
}

internal sealed class SpriteExtractScratch
{
    internal readonly record struct DeferredOp(Chunk Chunk, int Row, bool IsFree);

    internal sealed class PartitionState
    {
        public int MinDirtyWord = int.MaxValue;
        public int MaxDirtyWord = -1;
        public int MinChangedWord = int.MaxValue;
        public int MaxChangedWord = -1;
        public int AddedChanged;
        public readonly List<DeferredOp> Deferred = [];
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<uint, uint> _tex = [];
    private readonly Dictionary<uint, uint> _img = [];
    private readonly Dictionary<uint, uint> _mat = [];
    private readonly Dictionary<uint, int> _bucket = [];
    private readonly Dictionary<uint, (float Width, float Height)> _texSize = [];
    private PartitionState[] _partitions = [];

    public PartitionState[] PreparePartitions(int count)
    {
        if (_partitions.Length < count)
        {
            var prev = _partitions.Length;
            Array.Resize(ref _partitions, count);
            for (var i = prev; i < count; i++) _partitions[i] = new PartitionState();
        }
        for (var i = 0; i < count; i++)
        {
            var p = _partitions[i];
            p.MinDirtyWord = int.MaxValue;
            p.MaxDirtyWord = -1;
            p.MinChangedWord = int.MaxValue;
            p.MaxChangedWord = -1;
            p.AddedChanged = 0;
            p.Deferred.Clear();
        }
        return _partitions;
    }

    public uint ResolveTex(uint key, Func<uint, uint> fn)
    {
        lock (_gate)
        {
            if (!_tex.TryGetValue(key, out var v)) _tex[key] = v = fn(key);
            return v;
        }
    }

    public uint ResolveImg(uint key, Func<uint, uint> fn)
    {
        lock (_gate)
        {
            if (!_img.TryGetValue(key, out var v)) _img[key] = v = fn(key);
            return v;
        }
    }

    public uint ResolveMat(uint key, Func<uint, uint> fn)
    {
        lock (_gate)
        {
            if (!_mat.TryGetValue(key, out var v)) _mat[key] = v = fn(key);
            return v;
        }
    }

    public int ResolveBucket(uint key, Func<uint, int> fn)
    {
        lock (_gate)
        {
            if (!_bucket.TryGetValue(key, out var v)) _bucket[key] = v = fn(key);
            return v;
        }
    }

    public (float Width, float Height) ResolveTexSize(uint key, Func<uint, (float Width, float Height)> fn)
    {
        lock (_gate)
        {
            if (!_texSize.TryGetValue(key, out var v)) _texSize[key] = v = fn(key);
            return v;
        }
    }

    public void Clear(int activePartitions)
    {
        _tex.Clear();
        _img.Clear();
        _mat.Clear();
        _bucket.Clear();
        _texSize.Clear();
        for (var i = 0; i < activePartitions; i++)
            _partitions[i].Deferred.Clear();
    }
}
