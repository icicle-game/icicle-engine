using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Shaders;

namespace Icicle.Render.Materials;

/// <summary>Metadata options attached to a <see cref="MaterialField"/>.</summary>
public sealed record ParamOptions
{
    /// <summary>The value of a material that gives none.</summary>
    public JsonNode? Default { get; init; }
    /// <summary>The smallest value allowed, for each number of a vector.</summary>
    public double? Min { get; init; }
    /// <summary>The largest value allowed, for each number of a vector.</summary>
    public double? Max { get; init; }
    /// <summary>What the param does, in a sentence or two. The Inspector shows it.</summary>
    public string? Doc { get; init; }
    /// <summary>The name the Inspector shows; without one it is made from the name of the param.</summary>
    public string? Title { get; init; }
    public bool Evaluated { get; init; } = true;
}

/// <summary>A single field inside a Shading Model's Material Schema (scalar, vector, enum, or texture reference).</summary>
public sealed class MaterialField
{
    private const string NotEvaluatedNote = "Not evaluated yet: stored and validated, but it changes nothing.";

    /// <summary>Texture reference field (<c>icicle.texture:*</c>, <c>icicle.image:*</c>, or <c>null</c>), stored as a <c>u32</c> texture handle.</summary>
    public static MaterialField Texture { get; } = new(
        field: null,
        isTexture: true,
        wgslType: "u32",
        align: 4,
        size: 4,
        json: new JsonObject
        {
            ["type"] = new JsonArray("string", "null"),
            ["pattern"] = @"^icicle\.(texture|image):",
            ["x-icicle"] = new JsonObject { ["asset"] = "icicle.texture" },
        },
        baseJsonKey: "texture");

    private readonly JsonObject _json;

    private MaterialField(
        FieldSchema? field,
        bool isTexture,
        string wgslType,
        int align,
        int size,
        JsonObject json,
        string baseJsonKey)
    {
        Field = field;
        IsTexture = isTexture;
        WgslType = wgslType;
        Align = align;
        Size = size;
        _json = json;
        BaseJsonKey = baseJsonKey;
    }

    public FieldSchema? Field { get; }
    public bool IsTexture { get; }
    public string WgslType { get; }
    public int Align { get; }
    public int Size { get; }
    internal string BaseJsonKey { get; }
    public JsonObject JsonSchema => (JsonObject)_json.DeepClone();

    public static MaterialField From(FieldSchema field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var wgsl = MaterialSchema.WgslTypeOf(field)
            ?? throw new ArgumentException($"Field kind {field.Kind} cannot be stored in a Material Schema.", nameof(field));
        var baseKey = field.EnumNames is not null
            ? "enum:" + string.Join("\0", field.EnumNames)
            : wgsl;
        return new MaterialField(field, false, wgsl, field.Align, field.Size, field.JsonSchema, baseKey);
    }

    public MaterialField With(ParamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var json = (JsonObject)_json.DeepClone();

        var desc = options.Evaluated
            ? options.Doc
            : string.IsNullOrEmpty(options.Doc) ? NotEvaluatedNote : $"{options.Doc} {NotEvaluatedNote}";

        if (options.Min.HasValue || options.Max.HasValue)
        {
            var target = json["items"] is JsonObject items ? items : json;
            if (options.Min.HasValue) target["minimum"] = options.Min.Value;
            if (options.Max.HasValue) target["maximum"] = options.Max.Value;
        }
        if (options.Default is not null) json["default"] = options.Default.DeepClone();
        if (options.Title is not null) json["title"] = options.Title;
        if (desc is not null) json["description"] = desc;
        if (!options.Evaluated)
        {
            var meta = json["x-icicle"] is JsonObject existing ? existing : new JsonObject();
            meta["evaluated"] = false;
            json["x-icicle"] = meta;
        }
        return new MaterialField(Field, IsTexture, WgslType, Align, Size, json, BaseJsonKey);
    }

    /// <summary>Default JSON value used when a Material omits this field.</summary>
    public JsonNode? DefaultValue()
    {
        if (_json.TryGetPropertyValue("default", out var def)) return def?.DeepClone();
        if (_json["enum"] is JsonArray en && en.Count > 0) return en[0]?.DeepClone();
        if (IsTexture) return null;
        if (_json["type"] is JsonValue tv && tv.TryGetValue<string>(out var ts) && ts == "array" &&
            _json["minItems"] is JsonValue mv && mv.TryGetValue<int>(out var len))
        {
            var arr = new JsonArray();
            for (var i = 0; i < len; i++) arr.Add((JsonNode?)JsonValue.Create(0.0));
            return arr;
        }
        return JsonValue.Create(0);
    }

    /// <summary>Writes a validated JSON parameter value into <paramref name="words"/> at <paramref name="wordOffset"/>.</summary>
    public void WriteJson(Span<uint> words, int wordOffset, JsonNode? value)
    {
        if (IsTexture)
        {
            if (value is not null)
                throw new InvalidOperationException($"Texture {value} is stored as its Texture Handle, which only MaterialTable resolves.");
            words[wordOffset] = 0u;
            return;
        }
        var f = Field!;
        if (f.Kind == FieldKind.Enum)
        {
            var s = value?.GetValue<string>() ?? f.EnumNames![0];
            f.Write(words, wordOffset, s);
            return;
        }
        if (f.Element is not null)
        {
            var arr = value as JsonArray ?? throw new ArgumentException("Expected JSON array for vector param.");
            switch (f.Element.Kind)
            {
                case FieldKind.F32:
                    for (var i = 0; i < f.ElementCount; i++)
                        words[wordOffset + i] = BitConverter.SingleToUInt32Bits(ReadFloat(arr[i]));
                    return;
                case FieldKind.I32:
                    for (var i = 0; i < f.ElementCount; i++)
                        words[wordOffset + i] = unchecked((uint)ReadInt(arr[i]));
                    return;
                case FieldKind.U32:
                    for (var i = 0; i < f.ElementCount; i++)
                        words[wordOffset + i] = ReadUInt(arr[i]);
                    return;
            }
        }
        switch (f.Kind)
        {
            case FieldKind.F32:
                words[wordOffset] = BitConverter.SingleToUInt32Bits(ReadFloat(value));
                return;
            case FieldKind.I32:
                words[wordOffset] = unchecked((uint)ReadInt(value));
                return;
            case FieldKind.U32:
                words[wordOffset] = ReadUInt(value);
                return;
            default:
                throw new NotSupportedException($"Unsupported material field kind {f.Kind}.");
        }
    }

    private static float ReadFloat(JsonNode? node) =>
        JsonSchemaValidator.TryGetDouble(node, out var d) ? (float)d : (node is JsonValue jv && jv.TryGetValue<float>(out var fv) ? fv : 0f);

    private static int ReadInt(JsonNode? node) =>
        JsonSchemaValidator.TryGetInt64(node, out var l) ? (int)l : (JsonSchemaValidator.TryGetDouble(node, out var d) ? (int)d : 0);

    private static uint ReadUInt(JsonNode? node)
    {
        if (node is JsonValue jv && jv.TryGetValue<uint>(out var u)) return u;
        if (node is JsonValue jv2 && jv2.TryGetValue<ulong>(out var ul)) return (uint)ul;
        if (JsonSchemaValidator.TryGetInt64(node, out var l)) return unchecked((uint)l);
        return JsonSchemaValidator.TryGetDouble(node, out var d) ? unchecked((uint)(long)d) : 0u;
    }
}

/// <summary>Computed byte offsets and padded 16-byte row size of a Material Schema.</summary>
public sealed class MaterialLayout
{
    public IReadOnlyDictionary<string, int> Offsets { get; }
    public int Align { get; }
    public int Size { get; }
    public int RowCount => Math.Max(1, (Size + 15) / 16);

    internal MaterialLayout(IReadOnlyDictionary<string, int> offsets, int align, int size)
    {
        Offsets = offsets;
        Align = align;
        Size = size;
    }

    public static MaterialLayout Compute(IReadOnlyList<KeyValuePair<string, MaterialField>> schema)
    {
        var offsets = new Dictionary<string, int>(schema.Count, StringComparer.Ordinal);
        var align = 4;
        var end = 0;
        for (var i = 0; i < schema.Count; i++)
        {
            var (name, field) = schema[i];
            var off = ((end + field.Align - 1) / field.Align) * field.Align;
            offsets[name] = off;
            end = off + field.Size;
            if (field.Align > align) align = field.Align;
        }
        var size = end == 0 ? 0 : ((end + align - 1) / align) * align;
        return new MaterialLayout(offsets, align, size);
    }
}

/// <summary>Material Schema helpers: WGSL type mapping, snake_case conversion, and generated <c>&lt;id&gt;_params</c> WESL library.</summary>
public static class MaterialSchema
{
    /// <summary>A param that is a number, a vector, a color or a choice, such as <see cref="FieldSchema.F32"/>.</summary>
    public static MaterialField Param(FieldSchema field, ParamOptions options) =>
        MaterialField.From(field).With(options);

    /// <summary>A param that is a texture: <see cref="MaterialField.Texture"/>.</summary>
    public static MaterialField Param(MaterialField field, ParamOptions options) =>
        field.With(options);

    public static JsonArray Vec(params double[] values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create(v));
        return arr;
    }

    /// <summary>Returns the WGSL type of <paramref name="field"/>, or null when unsupported in a Material Schema.</summary>
    public static string? WgslTypeOf(FieldSchema field)
    {
        if (field.Kind == FieldKind.Enum) return "u32";
        if (field.Kind == FieldKind.F32) return "f32";
        if (field.Kind == FieldKind.I32) return "i32";
        if (field.Kind == FieldKind.U32) return "u32";
        if (field.Kind == FieldKind.Vector && field.Element is { } elem && field.ElementCount is >= 2 and <= 4)
        {
            return elem.Kind switch
            {
                FieldKind.F32 => $"vec{field.ElementCount}f",
                FieldKind.I32 => $"vec{field.ElementCount}i",
                FieldKind.U32 => $"vec{field.ElementCount}u",
                _ => null,
            };
        }
        return null;
    }

    /// <summary>Converts <c>baseColor</c> to <c>base_color</c> and <c>icicle.positionOnly</c> to <c>icicle_position_only</c>.</summary>
    public static string SnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        foreach (var c in name)
        {
            if (c == '.')
                sb.Append('_');
            else if (c is >= 'A' and <= 'Z')
            {
                sb.Append('_');
                sb.Append((char)(c + ('a' - 'A')));
            }
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Generates the <c>&lt;snake_id&gt;_params</c> WESL <see cref="ShaderLibrary"/> containing <c>struct Params</c> and <c>fn load(base: u32)</c>.</summary>
    public static ShaderLibrary BuildParamsLibrary(
        string id,
        IReadOnlyList<KeyValuePair<string, MaterialField>> schema,
        MaterialLayout layout)
    {
        var members = new StringBuilder();
        var loads = new StringBuilder();
        for (var i = 0; i < schema.Count; i++)
        {
            var (name, field) = schema[i];
            var type = field.WgslType;
            var offset = layout.Offsets[name];
            var row = offset >> 4;
            var lane = (offset & 15) >> 2;
            var laneCount = (field.Size + 3) / 4;
            var lanes = "xyzw".Substring(lane, laneCount);
            var idx = row == 0 ? "base" : $"base + {row}u";
            var word = $"materials[{idx}].{lanes}";
            var isUnsigned = type is "u32" or "vec2u" or "vec3u" or "vec4u";
            members.Append("  ").Append(SnakeCase(name)).Append(": ").Append(type).Append(",\n");
            loads.Append("    ").Append(isUnsigned ? word : $"bitcast<{type}>({word})").Append(",\n");
        }
        if (schema.Count == 0)
        {
            members.Append("  unused: u32,\n");
            loads.Append("    0u,\n");
        }

        var code = $"import icicle_material_table::materials;\n\nstruct Params {{\n{members}}}\n\nfn load(base: u32) -> Params {{\n  return Params(\n{loads}  );\n}}\n";
        return ShaderLibrary.GetOrAdd(
            $"{SnakeCase(id)}_params",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["./lib.wesl"] = code });
    }
}
