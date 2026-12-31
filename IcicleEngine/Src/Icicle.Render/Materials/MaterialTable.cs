using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Gpu;
using Icicle.Render.Gi;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.Materials;

/// <summary>Unique <c>(modelId, switches)</c> bin descriptor used by tile-based shading classifiers.</summary>
public sealed record ShadingBinSpec(string Key, string ModelId, IReadOnlyList<string> Switches);

/// <summary>
/// Single <c>array&lt;vec4u&gt;</c> storage buffer storing a 32-byte (2 <c>vec4u</c>) header per material slot
/// (up to 5 Material Pass Draw Buckets + <c>shadingBin</c>), followed by params records grouped by Shading Model.
/// Keeps a 1:1 aligned <see cref="GiMaterialTable"/> (48 B/slot).
/// </summary>
public sealed class MaterialTable : IDisposable
{
    public const int HeaderRows = 2;
    public const int HeaderWords = HeaderRows * 4;
    public const int HeaderBytes = HeaderWords * 4;
    public const int FirstBucketWord = 3;
    public const int MaxPasses = HeaderWords - FirstBucketWord;
    public const uint NoDrawBucket = 0xffffffffu;
    /// <summary>The Shading Bin of a material that is blended or drawn by no pass: nothing shades it from the visibility buffer.</summary>
    private const int NoShadingBin = 0xffff;

    public static readonly ShaderLibrary Library = new(
        "icicle_material_table",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = """
const no_draw_bucket = 4294967295u;

@group(constants::materials_group) @binding(constants::materials_binding)
var<storage, read> materials: array<vec4u>;

struct MaterialHeader {
  params: u32,
  alpha_cutoff: f32,
  additive: bool,
  double_sided: bool,
  reactive: bool,
  shading_bin: u32,
}

fn header(slot: u32) -> MaterialHeader {
  let row = materials[2u * slot];
  return MaterialHeader(
    row.x,
    bitcast<f32>(row.y),
    (row.z & 1u) != 0u,
    (row.z & 2u) != 0u,
    (row.z & 4u) != 0u,
    row.z >> 16u,
  );
}

// How many meters the material may move a vertex.
fn deform_reach(slot: u32) -> f32 {
  return unpack2x16float((materials[2u * slot].z & 0xfff8u) >> 1u).x;
}

fn draw_bucket(slot: u32, pass_index: u32) -> u32 {
  let word = 8u * slot + 3u + pass_index;
  return materials[word / 4u][word % 4u];
}
""",
        });

    private readonly record struct TextureFieldRef(int Word, string Ref);

    private sealed record Slot(
        MaterialData Material,
        ShadingModelDefinition Model,
        uint[] Buckets,
        int ShadingBin,
        float DeformReach,
        uint[] ParamWords,
        TextureFieldRef[] TextureRefs,
        int[]? ImageIds);

    private readonly OrderedDictionary<string, ShadingModelDefinition> _models = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<MaterialPass> _passes;
    private readonly ITextureHandleResolver _textures;
    private readonly List<Slot?> _slots = [];
    private readonly Dictionary<int, int[]> _images = [];
    private readonly Stack<int> _free = new();
    private readonly Dictionary<string, uint> _bucketNumbers = new(StringComparer.Ordinal);
    private readonly List<string> _drawBuckets = [];
    private readonly List<DrawBucketSpec> _drawBucketSpecs = [];
    private readonly Dictionary<string, int> _shadingBinNumbers = new(StringComparer.Ordinal);
    private readonly List<ShadingBinSpec> _shadingBins = [];
    private readonly DirtyBitset _cpuDirty = new();
    private readonly DirtyBitset _gpuDirty = new();
    private uint[] _packedWords = new uint[4];
    private int _packedWordCount = 4;
    private int[] _slotBaseRows = [];
    private int _bucketsVersion;
    private bool _cpuLayoutDirty = true;
    private bool _gpuFullUpload = true;
    private IGpuBuffer? _buffer;

    public GiMaterialTable GiMaterials { get; }

    /// <summary>Whether a material of this table has moved vertices so far.</summary>
    internal bool MovesVertices { get; private set; }

    public IReadOnlyDictionary<int, int[]> Images => _images;
    public IReadOnlyList<string> DrawBuckets => _drawBuckets;
    public IReadOnlyList<DrawBucketSpec> DrawBucketSpecs => _drawBucketSpecs;
    public IReadOnlyList<ShadingBinSpec> ShadingBins => _shadingBins;
    public int BucketsVersion => _bucketsVersion;
    /// <summary>Monotonic counter incremented whenever what a material that things may have draws, or where it has holes, may have changed.</summary>
    internal int ShapesVersion { get; private set; }
    public int SlotCount => _slots.Count;

    public MaterialTable(
        IEnumerable<ShadingModelDefinition> models,
        IReadOnlyList<MaterialPass> passes,
        ITextureHandleResolver textures)
    {
        if (passes.Count > MaxPasses)
        {
            throw new ArgumentOutOfRangeException(
                nameof(passes),
                $"{passes.Count} Material Passes are given, but a Material Table header has room for at most {MaxPasses}.");
        }
        foreach (var model in models)
        {
            ShadingModelDefinition.CheckBindings(model.Id, model.Shader);
            _models[model.Id] = model;
        }
        _passes = passes;
        _textures = textures;
        GiMaterials = new GiMaterialTable(textures);
    }

    public int? DrawBucketOf(int slot, int passIndex)
    {
        if ((uint)slot >= (uint)_slots.Count) return null;
        var entry = _slots[slot];
        if (entry is null || (uint)passIndex >= (uint)entry.Buckets.Length) return null;
        var bucket = entry.Buckets[passIndex];
        return bucket == NoDrawBucket ? null : (int)bucket;
    }

    public bool TakesPart(MaterialData material)
    {
        if (!_models.TryGetValue(material.ShadingModel, out var model)) return false;
        for (var i = 0; i < _passes.Count; i++)
        {
            if (DrawBucketSpec.Of(_passes[i], model, material) is not null) return true;
        }
        return false;
    }

    /// <summary>How far the material draws outside its mesh, with the outline and with where it moves vertices; null when it does not say.</summary>
    public OutlineReach? OutlineReachOf(int slot)
    {
        if ((uint)slot >= (uint)_slots.Count) return null;
        var entry = _slots[slot];
        if (entry is null) return null;
        var outlined = false;
        for (var i = 0; i < _passes.Count; i++)
        {
            var req = _passes[i].Requires;
            if (req is not null && req.Contains("outline_extent", StringComparer.Ordinal) && entry.Buckets[i] != NoDrawBucket)
            {
                outlined = true;
                break;
            }
        }
        if (!outlined) return new OutlineReach(entry.DeformReach, 0f);
        return entry.Model.OutlineReach?.Invoke(entry.Material.Params) is { } outline ? outline with { World = outline.World + entry.DeformReach } : null;
    }

    /// <summary>How many meters the material may move a vertex.</summary>
    public float DeformReachOf(int slot) => (uint)slot < (uint)_slots.Count && _slots[slot] is { } entry ? entry.DeformReach : 0f;

    public int Add(MaterialData material)
    {
        var slot = _free.Count > 0 ? _free.Pop() : _slots.Count;
        Set(slot, material);
        return slot;
    }

    public void Set(int slot, MaterialData material)
    {
        var entry = CreateSlot(material);
        var sameLayout = slot < _slots.Count && _slots[slot] is { } prev && ReferenceEquals(prev.Model, entry.Model);
        if (slot < _slots.Count && _slots[slot] is { } old &&
            (material.RenderState.AlphaMode == AlphaMode.Mask || !old.Buckets.AsSpan().SequenceEqual(entry.Buckets)))
        {
            ShapesVersion++;
        }
        while (_slots.Count <= slot) _slots.Add(null);
        _slots[slot] = entry;
        GiMaterials.Set(slot, material, entry.Model);

        if (entry.ImageIds is not null) _images[slot] = entry.ImageIds;
        else _images.Remove(slot);

        _bucketsVersion++;
        if (sameLayout)
        {
            _cpuDirty.MarkDirty(slot);
            _gpuDirty.MarkDirty(slot);
        }
        else
        {
            _cpuLayoutDirty = true;
            _gpuFullUpload = true;
        }
    }

    public void Remove(int slot)
    {
        if ((uint)slot >= (uint)_slots.Count || _slots[slot] is null) return;
        _slots[slot] = null;
        GiMaterials.Remove(slot);
        _images.Remove(slot);
        _free.Push(slot);
        _bucketsVersion++;
        _cpuLayoutDirty = true;
        _gpuFullUpload = true;
    }

    /// <summary>Packs all 32-byte headers and parameter rows into <c>u32</c> words (4 words per <c>vec4u</c> row).</summary>
    public uint[] Pack()
    {
        SyncCpuPacked();
        return _packedWords.AsSpan(0, _packedWordCount).ToArray();
    }

    public IGpuBuffer Upload(GpuSession session)
    {
        SyncCpuPacked();
        var neededBytes = (ulong)(_packedWordCount * 4);
        if (_gpuFullUpload || _buffer is null || _buffer.Size < neededBytes)
        {
            _buffer = StorageWords.Upload(session, PublishedResources.Materials, _buffer, _packedWords.AsSpan(0, _packedWordCount));
            _gpuDirty.Clear();
            _gpuFullUpload = false;
            return _buffer;
        }

        if (_gpuDirty.HasDirty && _slots.Count > 0)
        {
            var queue = session.Device.Queue;
            foreach (var (first, end) in _gpuDirty.DrainRuns(_slots.Count))
            {
                var headerRun = _packedWords.AsSpan(first * HeaderWords, (end - first) * HeaderWords);
                queue.WriteBuffer(_buffer, (ulong)(first * HeaderBytes), MemoryMarshal.AsBytes(headerRun));

                var paramStart = -1;
                var paramEnd = -1;
                for (var i = first; i < end; i++)
                {
                    var slot = _slots[i];
                    if (slot is null) continue;
                    var rowStart = _slotBaseRows[i];
                    var rowCount = slot.Model.Layout.RowCount;
                    if (rowStart == paramEnd)
                    {
                        paramEnd += rowCount;
                    }
                    else
                    {
                        if (paramStart >= 0)
                        {
                            var run = _packedWords.AsSpan(paramStart * 4, (paramEnd - paramStart) * 4);
                            queue.WriteBuffer(_buffer, (ulong)(paramStart * 16), MemoryMarshal.AsBytes(run));
                        }
                        paramStart = rowStart;
                        paramEnd = rowStart + rowCount;
                    }
                }
                if (paramStart >= 0)
                {
                    var run = _packedWords.AsSpan(paramStart * 4, (paramEnd - paramStart) * 4);
                    queue.WriteBuffer(_buffer, (ulong)(paramStart * 16), MemoryMarshal.AsBytes(run));
                }
            }
        }
        else
        {
            _gpuDirty.Clear();
        }
        return _buffer;
    }

    private void SyncCpuPacked()
    {
        var count = _slots.Count;
        if (_cpuLayoutDirty)
        {
            if (_slotBaseRows.Length < count)
                _slotBaseRows = new int[Math.Max(count, Math.Max(8, _slotBaseRows.Length * 2))];

            var rows = HeaderRows * count;
            foreach (var (_, model) in _models)
            {
                for (var i = 0; i < count; i++)
                {
                    var slot = _slots[i];
                    if (slot is null || !ReferenceEquals(slot.Model, model)) continue;
                    _slotBaseRows[i] = rows;
                    rows += model.Layout.RowCount;
                }
            }

            _packedWordCount = Math.Max(4, rows * 4);
            if (_packedWords.Length < _packedWordCount)
                _packedWords = new uint[Math.Max(_packedWordCount, _packedWords.Length * 2)];
            Array.Clear(_packedWords, 0, _packedWordCount);

            for (var i = 0; i < count; i++)
            {
                var slot = _slots[i];
                if (slot is null)
                {
                    _packedWords.AsSpan(HeaderWords * i + FirstBucketWord, MaxPasses).Fill(NoDrawBucket);
                    continue;
                }
                WriteSlotIntoPacked(i, slot, _slotBaseRows[i]);
            }

            _cpuDirty.Clear();
            _cpuLayoutDirty = false;
            return;
        }

        if (!_cpuDirty.HasDirty) return;
        foreach (var (first, end) in _cpuDirty.DrainRuns(count))
        {
            for (var i = first; i < end; i++)
            {
                var slot = _slots[i];
                if (slot is null)
                {
                    var h = HeaderWords * i;
                    _packedWords.AsSpan(h, FirstBucketWord).Clear();
                    _packedWords.AsSpan(h + FirstBucketWord, MaxPasses).Fill(NoDrawBucket);
                    continue;
                }
                WriteSlotIntoPacked(i, slot, _slotBaseRows[i]);
            }
        }
    }

    private void WriteSlotIntoPacked(int slotIndex, Slot slot, int baseRow)
    {
        var header = HeaderWords * slotIndex;
        var rs = slot.Material.RenderState;
        var moves = slot.DeformReach > 0f;
        // Nothing knows where a vertex that the material moves was in the last frame.
        var reactive = rs.Reactive || slot.ImageIds is not null || moves;
        _packedWords[header] = (uint)baseRow;
        _packedWords[header + 1] = BitConverter.SingleToUInt32Bits(rs.AlphaCutoff);
        _packedWords[header + 2] =
            (rs.Additive ? 1u : 0u) |
            // Culling asks for it, and cannot know what way a triangle that moves faces.
            (rs.DoubleSided || moves ? 2u : 0u) |
            (reactive ? 4u : 0u) |
            (moves ? ReachBits(slot.DeformReach) : 0u) |
            (((uint)slot.ShadingBin & 0xffffu) << 16);
        _packedWords.AsSpan(header + FirstBucketWord, MaxPasses).Fill(NoDrawBucket);
        slot.Buckets.CopyTo(_packedWords, header + FirstBucketWord);

        var paramAt = 4 * baseRow;
        slot.ParamWords.CopyTo(_packedWords, paramAt);
        var texRefs = slot.TextureRefs;
        for (var t = 0; t < texRefs.Length; t++)
            _packedWords[paramAt + texRefs[t].Word] = _textures.HandleOf(texRefs[t].Ref);
    }

    /// <summary>A half float without its sign and its last two bits, rounded up.</summary>
    private static uint ReachBits(float reach) => (((uint)BitConverter.HalfToUInt16Bits((Half)Math.Min(reach, 60_000f)) >> 2) + 1u) << 3;

    private Slot CreateSlot(MaterialData material)
    {
        if (!_models.TryGetValue(material.ShadingModel, out var model))
            throw new InvalidOperationException($"Shading Model {material.ShadingModel} is not registered.");

        var buckets = new uint[_passes.Count];
        for (var i = 0; i < _passes.Count; i++)
        {
            var spec = DrawBucketSpec.Of(_passes[i], model, material);
            if (spec is null)
            {
                buckets[i] = NoDrawBucket;
                continue;
            }
            if (!_bucketNumbers.TryGetValue(spec.Key, out var num))
            {
                num = (uint)_bucketNumbers.Count;
                _bucketNumbers[spec.Key] = num;
                _drawBuckets.Add(spec.Key);
                _drawBucketSpecs.Add(spec);
            }
            buckets[i] = num;
        }

        var shadingBin = NoShadingBin;
        if (material.RenderState.AlphaMode != AlphaMode.Blend && buckets.Any(static bucket => bucket != NoDrawBucket))
        {
            var activeSwitches = model.CompiledWith(material);
            var binKey = $"{model.Id}/{string.Join(",", activeSwitches)}";
            if (!_shadingBinNumbers.TryGetValue(binKey, out shadingBin))
            {
                shadingBin = _shadingBins.Count;
                _shadingBinNumbers[binKey] = shadingBin;
                _shadingBins.Add(new ShadingBinSpec(binKey, model.Id, activeSwitches));
            }
        }

        var reach = model.DeformReach?.Invoke(material.Params) ?? 0f;
        MovesVertices |= reach > 0f;
        var paramWords = new uint[model.Layout.RowCount * 4];
        List<TextureFieldRef>? texRefs = null;
        List<int>? imgs = null;
        foreach (var (name, field) in model.Schema)
        {
            var at = model.Layout.Offsets[name] / 4;
            material.Params.TryGetValue(name, out var value);
            if (field.IsTexture)
            {
                if (value is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length > 0)
                {
                    texRefs ??= [];
                    texRefs.Add(new TextureFieldRef(at, s));
                    if (s.StartsWith("icicle.image:", StringComparison.Ordinal) &&
                        int.TryParse(s.AsSpan(13), CultureInfo.InvariantCulture, out var imgId))
                    {
                        imgs ??= [];
                        imgs.Add(imgId);
                    }
                }
            }
            else
            {
                field.WriteJson(paramWords, at, value);
            }
        }
        return new Slot(
            material,
            model,
            buckets,
            shadingBin,
            reach,
            paramWords,
            texRefs is not null ? [.. texRefs] : [],
            imgs is not null ? [.. imgs] : null);
    }

    public void Dispose()
    {
        if (_buffer is not null)
        {
            _buffer.Destroy();
            _buffer.Dispose();
        }
        _buffer = null;
        GiMaterials.Dispose();
    }
}
