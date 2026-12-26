using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Pools;
using Icicle.Render.Sprites;

namespace Icicle.Render.Extract;

/// <summary>Strongly-typed unmanaged <c>icicle.Sprite</c> component row value.</summary>
public struct SpriteRow
{
    public uint Source;
    public uint Texture;
    public uint Image;
    public Vector4 Rect;
    public Vector4 Color;
    public Vector2 Size;
    public Vector2 Anchor;
    public uint Flags;
    public uint Material;

    public static SpriteRow Default => new()
    {
        Rect = new Vector4(0f, 0f, 1f, 1f),
        Color = Vector4.One,
        Anchor = new Vector2(0.5f, 0.5f),
    };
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
public sealed class SpritePool : IDisposable
{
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

    public static ResourceDefinition Resource { get; } =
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
        ReadOnlySpan<uint> rectWords,
        ReadOnlySpan<uint> rectMask,
        ReadOnlySpan<uint> colorWords,
        ReadOnlySpan<uint> colorMask,
        float resolvedSizeW,
        float resolvedSizeH,
        ReadOnlySpan<uint> anchorWords,
        ReadOnlySpan<uint> anchorMask,
        uint flags,
        uint resolvedMaterial,
        int resolvedBucket,
        ReadOnlySpan<float> transform,
        SortKeyValue key)
    {
        var slot = Allocate(entity);
        if (WriteRecordWords(
            slot, resolvedTexture, rectWords, rectMask, colorWords, colorMask,
            resolvedSizeW, resolvedSizeH, anchorWords, anchorMask, flags, resolvedMaterial, transform))
        {
            _dirty.MarkDirty(slot);
        }
        Sorted.Set(slot, key, resolvedBucket);
    }

    internal bool WriteRecordWords(
        int slot,
        uint resolvedTexture,
        ReadOnlySpan<uint> rectWords,
        ReadOnlySpan<uint> rectMask,
        ReadOnlySpan<uint> colorWords,
        ReadOnlySpan<uint> colorMask,
        float resolvedSizeW,
        float resolvedSizeH,
        ReadOnlySpan<uint> anchorWords,
        ReadOnlySpan<uint> anchorMask,
        uint flags,
        uint resolvedMaterial,
        ReadOnlySpan<float> transform)
    {
        var dst = _words.AsSpan(slot * RecordWords, RecordWords);
        var tfWords = MemoryMarshal.Cast<float, uint>(transform.Slice(0, 12));
        var changed = 0u;
        for (var i = 0; i < 12; i++)
        {
            var w = tfWords[i];
            changed |= dst[WordTransform + i] ^ w;
            dst[WordTransform + i] = w;
        }
        for (var i = 0; i < 4; i++)
        {
            var w = colorWords[i] ^ colorMask[i];
            changed |= dst[WordColor + i] ^ w;
            dst[WordColor + i] = w;
        }
        for (var i = 0; i < 4; i++)
        {
            var w = rectWords[i] ^ rectMask[i];
            changed |= dst[WordRect + i] ^ w;
            dst[WordRect + i] = w;
        }
        var swBits = BitConverter.SingleToUInt32Bits(resolvedSizeW);
        var shBits = BitConverter.SingleToUInt32Bits(resolvedSizeH);
        changed |= dst[WordSize] ^ swBits;
        dst[WordSize] = swBits;
        changed |= dst[WordSize + 1] ^ shBits;
        dst[WordSize + 1] = shBits;
        for (var i = 0; i < 2; i++)
        {
            var w = anchorWords[i] ^ anchorMask[i];
            changed |= dst[WordAnchor + i] ^ w;
            dst[WordAnchor + i] = w;
        }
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

    private void Put(Entity entity, uint material, SortKeyValue key)
    {
        var slot = Allocate(entity);
        var at = slot * RecordWords;
        var changed = 0u;
        for (var i = 0; i < RecordWords; i++)
        {
            var w = _scratch[i];
            changed |= _words[at + i] ^ w;
            _words[at + i] = w;
        }
        if (changed != 0u) _dirty.MarkDirty(slot);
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

/// <summary>2D Sprite components (<c>icicle.SortKey</c>, <c>icicle.Sorting</c>, <c>icicle.Sprite</c>) and <c>icicle.SortingLayers</c>.</summary>
public static class SpriteComponents
{
    private static readonly float[] DefaultAxis = [0f, 0f, 1f];

    public static ComponentDefinition SortKey { get; } = ComponentDefinition.Define(
        "icicle.SortKey",
        ComponentSchema.Create(("hi", FieldSchema.U32), ("lo", FieldSchema.U32)),
        derived: true);

    public static ComponentDefinition Sorting { get; } = ComponentDefinition.Define(
        "icicle.Sorting",
        ComponentSchema.Create(("layer", FieldSchema.U32), ("order", FieldSchema.I32)),
        requires: [SortKey]);

    private static readonly ComponentSchema SpriteSchema = ComponentSchema.Create(
        ("source", FieldSchema.EnumOf("texture", "image")),
        ("texture", FieldSchema.AssetRef("icicle.texture")),
        ("image", FieldSchema.U32),
        ("rect", FieldSchema.Vec4f.Default(new[] { 0f, 0f, 1f, 1f }).Animatable(discrete: true)),
        ("color", FieldSchema.Vec4f.Default(new[] { 1f, 1f, 1f, 1f }).Color()),
        ("size", FieldSchema.Vec2f),
        ("anchor", FieldSchema.Vec2f.Default(new[] { 0.5f, 0.5f })),
        ("flags", FieldSchema.U32),
        ("material", FieldSchema.AssetRef("icicle.material")));

    private static readonly int SpSourceOff = SpriteSchema.GetField("source").WordOffset;
    private static readonly int SpTextureOff = SpriteSchema.GetField("texture").WordOffset;
    private static readonly int SpImageOff = SpriteSchema.GetField("image").WordOffset;
    private static readonly int SpRectOff = SpriteSchema.GetField("rect").WordOffset;
    private static readonly uint[] SpRectMask = SpriteSchema.GetField("rect").Field.Mask!;
    private static readonly int SpColorOff = SpriteSchema.GetField("color").WordOffset;
    private static readonly uint[] SpColorMask = SpriteSchema.GetField("color").Field.Mask!;
    private static readonly int SpSizeOff = SpriteSchema.GetField("size").WordOffset;
    private static readonly int SpAnchorOff = SpriteSchema.GetField("anchor").WordOffset;
    private static readonly uint[] SpAnchorMask = SpriteSchema.GetField("anchor").Field.Mask!;
    private static readonly int SpFlagsOff = SpriteSchema.GetField("flags").WordOffset;
    private static readonly int SpMaterialOff = SpriteSchema.GetField("material").WordOffset;

    public static ComponentDefinition<SpriteRow> Sprite { get; } = ComponentDefinition.Define(
        "icicle.Sprite",
        SpriteSchema,
        readRow: static (words, baseWord) => new SpriteRow
        {
            Source = words[baseWord + SpSourceOff],
            Texture = words[baseWord + SpTextureOff],
            Image = words[baseWord + SpImageOff],
            Rect = new System.Numerics.Vector4(
                BitConverter.UInt32BitsToSingle(words[baseWord + SpRectOff] ^ SpRectMask[0]),
                BitConverter.UInt32BitsToSingle(words[baseWord + SpRectOff + 1] ^ SpRectMask[1]),
                BitConverter.UInt32BitsToSingle(words[baseWord + SpRectOff + 2] ^ SpRectMask[2]),
                BitConverter.UInt32BitsToSingle(words[baseWord + SpRectOff + 3] ^ SpRectMask[3])),
            Color = new System.Numerics.Vector4(
                BitConverter.UInt32BitsToSingle(words[baseWord + SpColorOff] ^ SpColorMask[0]),
                BitConverter.UInt32BitsToSingle(words[baseWord + SpColorOff + 1] ^ SpColorMask[1]),
                BitConverter.UInt32BitsToSingle(words[baseWord + SpColorOff + 2] ^ SpColorMask[2]),
                BitConverter.UInt32BitsToSingle(words[baseWord + SpColorOff + 3] ^ SpColorMask[3])),
            Size = new System.Numerics.Vector2(
                BitConverter.UInt32BitsToSingle(words[baseWord + SpSizeOff]),
                BitConverter.UInt32BitsToSingle(words[baseWord + SpSizeOff + 1])),
            Anchor = new System.Numerics.Vector2(
                BitConverter.UInt32BitsToSingle(words[baseWord + SpAnchorOff] ^ SpAnchorMask[0]),
                BitConverter.UInt32BitsToSingle(words[baseWord + SpAnchorOff + 1] ^ SpAnchorMask[1])),
            Flags = words[baseWord + SpFlagsOff],
            Material = words[baseWord + SpMaterialOff],
        },
        writeRow: static (Span<uint> words, int baseWord, in SpriteRow v) =>
        {
            words[baseWord + SpSourceOff] = v.Source;
            words[baseWord + SpTextureOff] = v.Texture;
            words[baseWord + SpImageOff] = v.Image;
            words[baseWord + SpRectOff] = BitConverter.SingleToUInt32Bits(v.Rect.X) ^ SpRectMask[0];
            words[baseWord + SpRectOff + 1] = BitConverter.SingleToUInt32Bits(v.Rect.Y) ^ SpRectMask[1];
            words[baseWord + SpRectOff + 2] = BitConverter.SingleToUInt32Bits(v.Rect.Z) ^ SpRectMask[2];
            words[baseWord + SpRectOff + 3] = BitConverter.SingleToUInt32Bits(v.Rect.W) ^ SpRectMask[3];
            words[baseWord + SpColorOff] = BitConverter.SingleToUInt32Bits(v.Color.X) ^ SpColorMask[0];
            words[baseWord + SpColorOff + 1] = BitConverter.SingleToUInt32Bits(v.Color.Y) ^ SpColorMask[1];
            words[baseWord + SpColorOff + 2] = BitConverter.SingleToUInt32Bits(v.Color.Z) ^ SpColorMask[2];
            words[baseWord + SpColorOff + 3] = BitConverter.SingleToUInt32Bits(v.Color.W) ^ SpColorMask[3];
            words[baseWord + SpSizeOff] = BitConverter.SingleToUInt32Bits(v.Size.X);
            words[baseWord + SpSizeOff + 1] = BitConverter.SingleToUInt32Bits(v.Size.Y);
            words[baseWord + SpAnchorOff] = BitConverter.SingleToUInt32Bits(v.Anchor.X) ^ SpAnchorMask[0];
            words[baseWord + SpAnchorOff + 1] = BitConverter.SingleToUInt32Bits(v.Anchor.Y) ^ SpAnchorMask[1];
            words[baseWord + SpFlagsOff] = v.Flags;
            words[baseWord + SpMaterialOff] = v.Material;
        },
        track: true,
        requires: [CoreComponents.Transform, Sorting, VisibilityComponents.InheritedVisibility]);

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
            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                var name = obj["name"]?.GetValue<string>() ?? "default";
                var axis = RenderJson.OptFloatArray(obj, "axis", 3) ?? [0f, 0f, 1f];
                result.Add(new SortingLayer(name, axis));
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
    private static readonly int SortingLayerAt = SpriteComponents.Sorting.Schema.GetField("layer").WordOffset;
    private static readonly int SortingOrderAt = SpriteComponents.Sorting.Schema.GetField("order").WordOffset;
    private static readonly int GlobalMatrixAt = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;
    private static readonly int SortKeyHiAt = SpriteComponents.SortKey.Schema.GetField("hi").WordOffset;
    private static readonly int SortKeyLoAt = SpriteComponents.SortKey.Schema.GetField("lo").WordOffset;
    private static readonly int VisStateAt = VisibilityComponents.InheritedVisibility.Schema.GetField("state").WordOffset;

    private static readonly int SpriteSourceAt = SpriteComponents.Sprite.Schema.GetField("source").WordOffset;
    private static readonly int SpriteTextureAt = SpriteComponents.Sprite.Schema.GetField("texture").WordOffset;
    private static readonly int SpriteImageAt = SpriteComponents.Sprite.Schema.GetField("image").WordOffset;
    private static readonly int SpriteRectAt = SpriteComponents.Sprite.Schema.GetField("rect").WordOffset;
    private static readonly uint[] SpriteRectMask = SpriteComponents.Sprite.Schema.GetField("rect").Field.Mask!;
    private static readonly int SpriteColorAt = SpriteComponents.Sprite.Schema.GetField("color").WordOffset;
    private static readonly uint[] SpriteColorMask = SpriteComponents.Sprite.Schema.GetField("color").Field.Mask!;
    private static readonly int SpriteSizeAt = SpriteComponents.Sprite.Schema.GetField("size").WordOffset;
    private static readonly int SpriteAnchorAt = SpriteComponents.Sprite.Schema.GetField("anchor").WordOffset;
    private static readonly uint[] SpriteAnchorMask = SpriteComponents.Sprite.Schema.GetField("anchor").Field.Mask!;
    private static readonly int SpriteFlagsAt = SpriteComponents.Sprite.Schema.GetField("flags").WordOffset;
    private static readonly int SpriteMaterialAt = SpriteComponents.Sprite.Schema.GetField("material").WordOffset;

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
            var su = sCol.Words;
            var si = sCol.Ints;
            var gf = gCol.Floats;
            var ku = kCol.Words;
            var sStride = sCol.StrideWords;
            var gStride = gCol.StrideWords;
            var kStride = kCol.StrideWords;
            var stamped = false;

            for (var r = slice.From; r < slice.To; r++)
            {
                var sBase = r * sStride;
                var layer = su[sBase + SortingLayerAt];
                var order = si[sBase + SortingOrderAt];
                var axis = layer < (uint)axes.Length ? axes[(int)layer] : defaultAxis;
                var gBase = r * gStride + GlobalMatrixAt;
                var projection = gf[gBase + 3] * axis.X + gf[gBase + 7] * axis.Y + gf[gBase + 11] * axis.Z;
                var key = SortKeyPacker.Pack((int)Math.Min(layer, 255u), order, projection);
                var kBase = r * kStride;
                if (ku[kBase + SortKeyHiAt] == key.Hi && ku[kBase + SortKeyLoAt] == key.Lo)
                    continue;
                if (!stamped)
                {
                    if (!keys.Locate(ents[r], ref loc)) continue;
                    stamped = true;
                }
                ku[kBase + SortKeyHiAt] = key.Hi;
                ku[kBase + SortKeyLoAt] = key.Lo;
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
            var spu = spCol.Words;
            var spf = spCol.Floats;
            var gf = gCol.Floats;
            var ku = kCol.Words;
            var vu = vCol.Words;
            var spStride = spCol.StrideWords;
            var gStride = gCol.StrideWords;
            var kStride = kCol.StrideWords;
            var vStride = vCol.StrideWords;

            for (var r = slice.From; r < slice.To; r++)
            {
                var entity = ents[r];
                if (!VisibilityComponents.Drawn(vu[r * vStride + VisStateAt], hidden, entity))
                {
                    pool.Free(entity);
                    continue;
                }
                var spBase = r * spStride;
                var kBase = r * kStride;
                var isImage = spu[spBase + SpriteSourceAt] == 1u;
                var texture = spu[spBase + SpriteTextureAt];
                uint resolvedTex;
                if (isImage)
                {
                    var img = spu[spBase + SpriteImageAt];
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

                var matHandle = spu[spBase + SpriteMaterialAt];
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

                var rectWords = spu.Slice(spBase + SpriteRectAt, 4);
                var sizeW = spf[spBase + SpriteSizeAt];
                var sizeH = spf[spBase + SpriteSizeAt + 1];
                float sw, sh;
                if (sizeW == 0f && sizeH == 0f)
                {
                    if (!hasLastTexSize || texture != lastTexSizeKey)
                    {
                        (lastTexW, lastTexH) = texSizeFn(texture);
                        lastTexSizeKey = texture;
                        hasLastTexSize = true;
                    }
                    sw = lastTexW * BitConverter.UInt32BitsToSingle(rectWords[2] ^ SpriteRectMask[2]);
                    sh = lastTexH * BitConverter.UInt32BitsToSingle(rectWords[3] ^ SpriteRectMask[3]);
                }
                else
                {
                    sw = sizeW != 0f ? sizeW : 0f;
                    sh = sizeH != 0f ? sizeH : 0f;
                }

                pool.WriteRaw(
                    entity,
                    resolvedTexture: resolvedTex,
                    rectWords: rectWords,
                    rectMask: SpriteRectMask,
                    colorWords: spu.Slice(spBase + SpriteColorAt, 4),
                    colorMask: SpriteColorMask,
                    resolvedSizeW: sw,
                    resolvedSizeH: sh,
                    anchorWords: spu.Slice(spBase + SpriteAnchorAt, 2),
                    anchorMask: SpriteAnchorMask,
                    flags: spu[spBase + SpriteFlagsAt],
                    resolvedMaterial: lastMatSlot,
                    resolvedBucket: lastBucket,
                    transform: TransformMath.CurrentGlobalMatrix(world, entity, gf.Slice(r * gStride + GlobalMatrixAt, 12)),
                    key: new SortKeyValue(ku[kBase + SortKeyHiAt], ku[kBase + SortKeyLoAt]));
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
                    var spu = spCol.Words;
                    var spf = spCol.Floats;
                    var gf = gCol.Floats;
                    var ku = kCol.Words;
                    var vu = vCol.Words;
                    var spStride = spCol.StrideWords;
                    var gStride = gCol.StrideWords;
                    var kStride = kCol.StrideWords;
                    var vStride = vCol.StrideWords;

                    for (var r = slice.From; r < slice.To; r++)
                    {
                        var entity = ents[r];
                        if (!VisibilityComponents.Drawn(vu[r * vStride + VisStateAt], hidden, entity))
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

                        var spBase = r * spStride;
                        var kBase = r * kStride;
                        var isImage = spu[spBase + SpriteSourceAt] == 1u;
                        var texture = spu[spBase + SpriteTextureAt];
                        uint resolvedTex;
                        if (isImage)
                        {
                            var img = spu[spBase + SpriteImageAt];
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

                        var matHandle = spu[spBase + SpriteMaterialAt];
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

                        var rectWords = spu.Slice(spBase + SpriteRectAt, 4);
                        var sizeW = spf[spBase + SpriteSizeAt];
                        var sizeH = spf[spBase + SpriteSizeAt + 1];
                        float sw, sh;
                        if (sizeW == 0f && sizeH == 0f)
                        {
                            if (!hasLastTexSize || texture != lastTexSizeKey)
                            {
                                (lastTexW, lastTexH) = scratch.ResolveTexSize(texture, texSizeFn);
                                lastTexSizeKey = texture;
                                hasLastTexSize = true;
                            }
                            sw = lastTexW * BitConverter.UInt32BitsToSingle(rectWords[2] ^ SpriteRectMask[2]);
                            sh = lastTexH * BitConverter.UInt32BitsToSingle(rectWords[3] ^ SpriteRectMask[3]);
                        }
                        else
                        {
                            sw = sizeW != 0f ? sizeW : 0f;
                            sh = sizeH != 0f ? sizeH : 0f;
                        }

                        if (pool.WriteRecordWords(
                            slot,
                            resolvedTexture: resolvedTex,
                            rectWords: rectWords,
                            rectMask: SpriteRectMask,
                            colorWords: spu.Slice(spBase + SpriteColorAt, 4),
                            colorMask: SpriteColorMask,
                            resolvedSizeW: sw,
                            resolvedSizeH: sh,
                            anchorWords: spu.Slice(spBase + SpriteAnchorAt, 2),
                            anchorMask: SpriteAnchorMask,
                            flags: spu[spBase + SpriteFlagsAt],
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

                        var key = new SortKeyValue(ku[kBase + SortKeyHiAt], ku[kBase + SortKeyLoAt]);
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
                    var spu = spCol.Words;
                    var spf = spCol.Floats;
                    var gf = gCol.Floats;
                    var ku = kCol.Words;
                    var spBase = r * spCol.StrideWords;
                    var kBase = r * kCol.StrideWords;
                    var isImage = spu[spBase + SpriteSourceAt] == 1u;
                    var texture = spu[spBase + SpriteTextureAt];
                    var resolvedTex = isImage
                        ? scratch.ResolveImg(spu[spBase + SpriteImageAt], imgFn)
                        : scratch.ResolveTex(texture, texFn);
                    var resolvedMat = scratch.ResolveMat(spu[spBase + SpriteMaterialAt], matFn);
                    var resolvedBucket = scratch.ResolveBucket(resolvedMat, bucketFn);
                    var rectWords = spu.Slice(spBase + SpriteRectAt, 4);
                    var sizeW = spf[spBase + SpriteSizeAt];
                    var sizeH = spf[spBase + SpriteSizeAt + 1];
                    float sw, sh;
                    if (sizeW == 0f && sizeH == 0f)
                    {
                        var (tw, th) = scratch.ResolveTexSize(texture, texSizeFn);
                        sw = tw * BitConverter.UInt32BitsToSingle(rectWords[2] ^ SpriteRectMask[2]);
                        sh = th * BitConverter.UInt32BitsToSingle(rectWords[3] ^ SpriteRectMask[3]);
                    }
                    else
                    {
                        sw = sizeW != 0f ? sizeW : 0f;
                        sh = sizeH != 0f ? sizeH : 0f;
                    }
                    pool.WriteRaw(
                        entity,
                        resolvedTexture: resolvedTex,
                        rectWords: rectWords,
                        rectMask: SpriteRectMask,
                        colorWords: spu.Slice(spBase + SpriteColorAt, 4),
                        colorMask: SpriteColorMask,
                        resolvedSizeW: sw,
                        resolvedSizeH: sh,
                        anchorWords: spu.Slice(spBase + SpriteAnchorAt, 2),
                        anchorMask: SpriteAnchorMask,
                        flags: spu[spBase + SpriteFlagsAt],
                        resolvedMaterial: resolvedMat,
                        resolvedBucket: resolvedBucket,
                        transform: TransformMath.CurrentGlobalMatrix(world, entity, gf.Slice(r * gCol.StrideWords + GlobalMatrixAt, 12)),
                        key: new SortKeyValue(ku[kBase + SortKeyHiAt], ku[kBase + SortKeyLoAt]));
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
