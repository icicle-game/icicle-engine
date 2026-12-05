using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Gpu;
using Icicle.Render.Gi;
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

fn draw_bucket(slot: u32, pass_index: u32) -> u32 {
  let word = 8u * slot + 3u + pass_index;
  return materials[word / 4u][word % 4u];
}
""",
        });

    private sealed record Slot(
        MaterialData Material,
        ShadingModelDefinition Model,
        uint[] Buckets,
        int ShadingBin);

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
    private int _bucketsVersion;
    private bool _dirty = true;
    private IGpuBuffer? _buffer;

    public GiMaterialTable GiMaterials { get; }
    public IReadOnlyDictionary<int, int[]> Images => _images;
    public IReadOnlyList<string> DrawBuckets => _drawBuckets;
    public IReadOnlyList<DrawBucketSpec> DrawBucketSpecs => _drawBucketSpecs;
    public IReadOnlyList<ShadingBinSpec> ShadingBins => _shadingBins;
    public int BucketsVersion => _bucketsVersion;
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
        if (!outlined) return new OutlineReach(0f, 0f);
        return entry.Model.OutlineReach?.Invoke(entry.Material.Params);
    }

    public int Add(MaterialData material)
    {
        var slot = _free.Count > 0 ? _free.Pop() : _slots.Count;
        Set(slot, material);
        return slot;
    }

    public void Set(int slot, MaterialData material)
    {
        var entry = CreateSlot(material);
        while (_slots.Count <= slot) _slots.Add(null);
        _slots[slot] = entry;
        GiMaterials.Set(slot, material, entry.Model.GiSurface);

        List<int>? imgs = null;
        foreach (var v in material.Params.Values)
        {
            if (v is JsonValue jv && jv.TryGetValue<string>(out var s) &&
                s.StartsWith("icicle.image:", StringComparison.Ordinal) &&
                int.TryParse(s.AsSpan(13), CultureInfo.InvariantCulture, out var imgId))
            {
                imgs ??= [];
                imgs.Add(imgId);
            }
        }
        if (imgs is not null) _images[slot] = [.. imgs];
        else _images.Remove(slot);

        _bucketsVersion++;
        _dirty = true;
    }

    public void Remove(int slot)
    {
        if ((uint)slot >= (uint)_slots.Count || _slots[slot] is null) return;
        _slots[slot] = null;
        GiMaterials.Remove(slot);
        _images.Remove(slot);
        _free.Push(slot);
        _bucketsVersion++;
        _dirty = true;
    }

    /// <summary>Packs all 32-byte headers and parameter rows into <c>u32</c> words (4 words per <c>vec4u</c> row).</summary>
    public uint[] Pack()
    {
        var bases = new Dictionary<int, int>(_slots.Count);
        var rows = HeaderRows * _slots.Count;
        foreach (var (_, model) in _models)
        {
            for (var i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                if (slot is null || !ReferenceEquals(slot.Model, model)) continue;
                bases[i] = rows;
                rows += model.Layout.RowCount;
            }
        }

        var words = new uint[Math.Max(4, rows * 4)];
        for (var i = 0; i < _slots.Count; i++)
        {
            var header = HeaderWords * i;
            words.AsSpan(header + FirstBucketWord, MaxPasses).Fill(NoDrawBucket);
            var slot = _slots[i];
            if (slot is null) continue;
            var baseRow = bases[i];
            var rs = slot.Material.RenderState;
            var reactive = rs.Reactive || _images.ContainsKey(i);
            words[header] = (uint)baseRow;
            words[header + 1] = BitConverter.SingleToUInt32Bits(rs.AlphaCutoff);
            words[header + 2] =
                (rs.Additive ? 1u : 0u) |
                (rs.DoubleSided ? 2u : 0u) |
                (reactive ? 4u : 0u) |
                (((uint)slot.ShadingBin & 0xffffu) << 16);
            slot.Buckets.CopyTo(words, header + FirstBucketWord);

            foreach (var (name, field) in slot.Model.Schema)
            {
                var at = 4 * baseRow + slot.Model.Layout.Offsets[name] / 4;
                slot.Material.Params.TryGetValue(name, out var value);
                if (field.IsTexture)
                {
                    words[at] = value is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length > 0
                        ? _textures.HandleOf(s)
                        : 0u;
                }
                else
                {
                    field.WriteJson(words, at, value);
                }
            }
        }
        return words;
    }

    public IGpuBuffer Upload(GpuSession session)
    {
        if (_dirty || _buffer is null)
        {
            _buffer = StorageWords.Upload(session, PublishedResources.Materials, _buffer, Pack());
            _dirty = false;
        }
        return _buffer;
    }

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

        var activeSwitches = new List<string>(model.Switches.Count);
        foreach (var sw in model.Switches)
        {
            if (material.Switches.TryGetValue(sw, out var enabled) && enabled) activeSwitches.Add(sw);
        }
        var binKey = $"{model.Id}/{string.Join(",", activeSwitches)}";
        if (!_shadingBinNumbers.TryGetValue(binKey, out var shadingBin))
        {
            shadingBin = _shadingBins.Count;
            _shadingBinNumbers[binKey] = shadingBin;
            _shadingBins.Add(new ShadingBinSpec(binKey, model.Id, [.. activeSwitches]));
        }
        return new Slot(material, model, buckets, shadingBin);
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
