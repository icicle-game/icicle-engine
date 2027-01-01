using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core.Protocol;

namespace Icicle.Core;

public enum FieldKind
{
    F32,
    F64,
    I32,
    U32,
    Bool,
    Entity,
    Asset,
    Enum,
    FixedString,
    Vector,
    Matrix,
    Array,
}

/// <summary>
/// WGSL host-shareable field layout descriptor with XOR-masked defaults and immutable JSON Schema 2020-12 hints.
/// All read and write operations are thread-safe (no shared scratch buffers).
/// </summary>
public sealed class FieldSchema
{
    private const uint CanonicalNanBits = 0x7fc00000u;
    private const ulong CanonicalNanBits64 = 0x7ff8_0000_0000_0000UL;

    public delegate void WriteDelegate(Span<uint> words, int wordOffset, object value);
    public delegate object ReadDelegate(ReadOnlySpan<uint> words, int wordOffset);

    private readonly WriteDelegate _write;
    private readonly ReadDelegate _read;
    private readonly Func<int, int>? _itemWordOffset;
    private readonly JsonObject _json;

    private FieldSchema(
        FieldKind kind,
        int align,
        int size,
        JsonObject json,
        WriteDelegate write,
        ReadDelegate read,
        uint[]? mask = null,
        FieldSchema? element = null,
        int elementCount = 0,
        Func<int, int>? itemWordOffset = null,
        string? assetKind = null,
        string? lazyAssetKind = null,
        string? animateMode = null,
        string[]? enumNames = null)
    {
        Kind = kind;
        Align = align;
        Size = size;
        _json = json;
        _write = write;
        _read = read;
        Mask = mask;
        Element = element;
        ElementCount = elementCount;
        _itemWordOffset = itemWordOffset;
        AssetKind = assetKind;
        LazyAssetKind = lazyAssetKind;
        AnimateMode = animateMode;
        EnumNames = enumNames;
        Minimum = JsonSchemaValidator.TryGetDouble(json["minimum"], out var min) ? min : null;
        Maximum = JsonSchemaValidator.TryGetDouble(json["maximum"], out var max) ? max : null;
        IsRequired = json["x-icicle"]?["required"] is not null;
    }

    public FieldKind Kind { get; }
    public int Align { get; }
    public int Size { get; }
    public int WordCount => Size / 4;
    public uint[]? Mask { get; }
    public FieldSchema? Element { get; }
    public int ElementCount { get; }
    public string? AssetKind { get; }
    public string? LazyAssetKind { get; }
    public string? AnimateMode { get; }
    public IReadOnlyList<string>? EnumNames { get; }
    public double? Minimum { get; }
    public double? Maximum { get; }
    public bool IsEntity => Kind == FieldKind.Entity;
    public bool IsAsset => AssetKind is not null;
    public bool IsLazyAsset => LazyAssetKind is not null;
    internal bool IsRequired { get; }
    public JsonObject JsonSchema => (JsonObject)_json.DeepClone();
    public string? Description => (string?)_json["description"];

    public int ItemWordOffset(int index) =>
        _itemWordOffset is not null
            ? _itemWordOffset(index)
            : throw new InvalidOperationException("Field has no indexed elements.");

    public void Write(Span<uint> words, int wordOffset, object value) =>
        _write(words, wordOffset, value);

    public object Read(ReadOnlySpan<uint> words, int wordOffset) =>
        _read(words, wordOffset);

    /// <summary>Encodes <paramref name="fallback"/> via XOR mask so all-zero memory reads as <paramref name="fallback"/>.</summary>
    public FieldSchema Default(object fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        var n = WordCount;
        var stepMask = new uint[n];
        _write(stepMask, 0, fallback);

        var combinedMask = new uint[n];
        for (var i = 0; i < n; i++)
        {
            combinedMask[i] = stepMask[i] ^ (Mask is not null ? Mask[i] : 0u);
        }

        var innerWrite = _write;
        var innerRead = _read;
        var json = (JsonObject)_json.DeepClone();
        json["default"] = ValueToJson(this, fallback);

        return new FieldSchema(
            Kind,
            Align,
            Size,
            json,
            (words, at, value) =>
            {
                innerWrite(words, at, value);
                for (var i = 0; i < n; i++) words[at + i] ^= stepMask[i];
            },
            (words, at) =>
            {
                if (n <= 64)
                {
                    Span<uint> scratch = stackalloc uint[n];
                    for (var i = 0; i < n; i++) scratch[i] = words[at + i] ^ stepMask[i];
                    return innerRead(scratch, 0);
                }
                var heap = new uint[n];
                for (var i = 0; i < n; i++) heap[i] = words[at + i] ^ stepMask[i];
                return innerRead(heap, 0);
            },
            combinedMask,
            Element,
            ElementCount,
            _itemWordOffset,
            AssetKind,
            LazyAssetKind,
            AnimateMode,
            EnumNames as string[]);
    }

    /// <summary>Marks this field as drivable by animation clips (<paramref name="asRotation"/> requires a 4-float quaternion).</summary>
    public FieldSchema Animatable(bool asRotation = false, bool discrete = false)
    {
        if (asRotation && discrete) throw new ArgumentException("A rotation cannot be discrete.");
        if (asRotation && (Kind != FieldKind.Vector || Element?.Kind != FieldKind.F32 || ElementCount != 4))
        {
            throw new ArgumentOutOfRangeException(nameof(asRotation), "A rotation is 4 f32: a quaternion field.");
        }
        var mode = asRotation ? "rotation" : discrete ? "discrete" : "value";
        var meta = new JsonObject { ["animatable"] = true };
        if (asRotation) meta["rotation"] = true;
        if (discrete) meta["discrete"] = true;
        return WithJson(WithMeta(_json, meta), animateMode: mode);
    }

    /// <summary>
    /// The least and the greatest value of the number, or of each number of a vector; Scenes, the Inspector and the Dev Console
    /// refuse others, and so does a Message that is sent, but a System that writes a Component or Resource is not checked.
    /// </summary>
    public FieldSchema Bounds(double? min = null, double? max = null) =>
        EachItem(json =>
        {
            var next = (JsonObject)json.DeepClone();
            if (min.HasValue) next["minimum"] = min.Value;
            if (max.HasValue) next["maximum"] = max.Value;
            return next;
        });

    /// <summary>Brings computed numbers for this field, or for its elements, within its <see cref="Bounds"/>.</summary>
    internal void ClampToBounds(Span<float> values)
    {
        var item = Element ?? this;
        if (item.Minimum is null && item.Maximum is null) return;
        foreach (ref var value in values)
            value = (float)Math.Clamp(value, item.Minimum ?? double.NegativeInfinity, item.Maximum ?? double.PositiveInfinity);
    }

    public FieldSchema Slider(double min, double max, double? step = null) =>
        EachItem(json =>
        {
            var slider = new JsonObject { ["min"] = min, ["max"] = max };
            if (step.HasValue) slider["step"] = step.Value;
            return WithMeta(json, new JsonObject { ["slider"] = slider });
        });

    public FieldSchema Color(string space = "linear", bool premultiplied = false)
    {
        if (Element?.Kind != FieldKind.F32 || Element.Element is not null || (ElementCount is not (3 or 4)))
        {
            throw new ArgumentOutOfRangeException(nameof(space), "A color is 3 or 4 f32: an RGB or RGBA field.");
        }
        var color = new JsonObject { ["space"] = space, ["premultiplied"] = premultiplied };
        return WithJson(WithMeta(_json, new JsonObject { ["color"] = color }));
    }

    /// <summary>The unit that the Inspector shows beside the value, such as <c>m</c>. An angle is kept in <c>rad</c>, or <c>rad/s</c>, and the Inspector shows and takes degrees.</summary>
    public FieldSchema Unit(string symbol) =>
        WithJson(WithMeta(_json, new JsonObject { ["unit"] = symbol }));

    /// <summary>The Registry kind of which the text names an entry; the schema that an App sends lists those it has registered.</summary>
    public FieldSchema EntryOf(string registryKind) =>
        Kind == FieldKind.FixedString
            ? WithJson(WithMeta(_json, new JsonObject { ["registry"] = registryKind }))
            : throw new InvalidOperationException("Only a fixed string can name an entry of a Registry.");

    public FieldSchema Label(string text)
    {
        var next = (JsonObject)_json.DeepClone();
        next["title"] = text;
        return WithJson(next);
    }

    /// <summary>What the field means, for the Inspector, the reference pages and whoever reads the schema.</summary>
    public FieldSchema Describe(string? text)
    {
        if (text is null) return this;
        var next = (JsonObject)_json.DeepClone();
        next["description"] = text;
        return WithJson(next);
    }

    private FieldSchema EachItem(Func<JsonObject, JsonObject> transform)
    {
        if (Element is null) return WithJson(transform(_json));
        var nextElem = Element.EachItem(transform);
        var nextJson = (JsonObject)_json.DeepClone();
        nextJson["items"] = nextElem.JsonSchema;
        return new FieldSchema(
            Kind, Align, Size, nextJson, _write, _read, Mask,
            nextElem, ElementCount, _itemWordOffset, AssetKind, LazyAssetKind, AnimateMode, EnumNames as string[]);
    }

    private FieldSchema WithJson(JsonObject json, string? animateMode = null) =>
        new(Kind, Align, Size, json, _write, _read, Mask,
            Element, ElementCount, _itemWordOffset, AssetKind, LazyAssetKind, animateMode ?? AnimateMode, EnumNames as string[]);

    private static JsonObject WithMeta(JsonObject source, JsonObject extra)
    {
        var next = (JsonObject)source.DeepClone();
        var meta = next["x-icicle"] is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
        foreach (var (k, v) in extra) meta[k] = v?.DeepClone();
        next["x-icicle"] = meta;
        return next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int RoundUp(int align, int n) => ((n + align - 1) / align) * align;

    private static double ToDouble(object v) => v switch
    {
        double d => d,
        float f => f,
        int i => i,
        uint u => u,
        long l => l,
        ulong ul => ul,
        _ => Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static float ToFloat(object v) => v switch
    {
        float f => f,
        double d => (float)d,
        int i => i,
        uint u => u,
        long l => l,
        _ => Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static int ToInt(object v) => v switch
    {
        int i => i,
        uint u => unchecked((int)u),
        long l => unchecked((int)l),
        double d => (int)d,
        float f => (int)f,
        _ => Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static uint ToUInt(object v) => v switch
    {
        uint u => u,
        int i => unchecked((uint)i),
        long l => unchecked((uint)l),
        ulong ul => unchecked((uint)ul),
        double d => (uint)d,
        float f => (uint)f,
        _ => Convert.ToUInt32(v, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static Entity ToEntity(object v) => v switch
    {
        Entity e => e,
        ulong raw => new Entity(raw),
        long signed => Entity.FromSigned(signed),
        int signed => Entity.FromSigned(signed),
        _ => throw new ArgumentException($"Expected Entity, got {v.GetType().Name}."),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint FloatToCanonicalBits(float f) =>
        float.IsNaN(f) ? CanonicalNanBits : BitConverter.SingleToUInt32Bits(f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong DoubleToCanonicalBits(double d) =>
        double.IsNaN(d) ? CanonicalNanBits64 : BitConverter.DoubleToUInt64Bits(d);

    /// <summary>A number with a fraction, a <c>float</c> in C#.</summary>
    public static FieldSchema F32 { get; } = new(
        FieldKind.F32,
        4,
        4,
        new JsonObject { ["type"] = "number" },
        (words, at, value) => words[at] = FloatToCanonicalBits(ToFloat(value)),
        (words, at) => BitConverter.UInt32BitsToSingle(words[at]));

    public static FieldSchema F64 { get; } = new(
        FieldKind.F64,
        8,
        8,
        new JsonObject { ["type"] = "number" },
        (words, at, value) =>
        {
            var bits = DoubleToCanonicalBits(ToDouble(value));
            words[at] = (uint)(bits & 0xFFFF_FFFFUL);
            words[at + 1] = (uint)(bits >> 32);
        },
        (words, at) => BitConverter.UInt64BitsToDouble(words[at] | ((ulong)words[at + 1] << 32)));

    public static FieldSchema I32 { get; } = new(
        FieldKind.I32,
        4,
        4,
        new JsonObject { ["type"] = "integer", ["minimum"] = int.MinValue, ["maximum"] = int.MaxValue },
        (words, at, value) => words[at] = unchecked((uint)ToInt(value)),
        (words, at) => unchecked((int)words[at]));

    /// <summary>A whole number from 0, a <c>uint</c> in C#.</summary>
    public static FieldSchema U32 { get; } = new(
        FieldKind.U32,
        4,
        4,
        new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = (long)uint.MaxValue },
        (words, at, value) => words[at] = ToUInt(value),
        (words, at) => words[at]);

    public static FieldSchema Bool { get; } = new(
        FieldKind.Bool,
        4,
        4,
        new JsonObject { ["type"] = "boolean" },
        (words, at, value) => words[at] = value switch
        {
            bool b => b ? 1u : 0u,
            _ => ToUInt(value) != 0u ? 1u : 0u,
        },
        (words, at) => words[at] != 0u);

    private static FieldSchema MakeFloatComposite(FieldKind kind, int count, int align, int size, Func<int, int> wordAt)
    {
        var json = new JsonObject
        {
            ["type"] = "array",
            ["items"] = F32.JsonSchema,
            ["minItems"] = count,
            ["maxItems"] = count,
        };
        return new FieldSchema(
            kind,
            align,
            size,
            json,
            (words, at, value) =>
            {
                if (value is float[] fa)
                {
                    if (fa.Length < count) throw new ArgumentException($"Expected {count} floats, got {fa.Length}.");
                    for (var i = 0; i < count; i++) words[at + wordAt(i)] = FloatToCanonicalBits(fa[i]);
                    return;
                }
                if (value is IList list)
                {
                    if (list.Count < count) throw new ArgumentException($"Expected {count} items, got {list.Count}.");
                    for (var i = 0; i < count; i++) words[at + wordAt(i)] = FloatToCanonicalBits(ToFloat(list[i]!));
                    return;
                }
                throw new ArgumentException($"Expected float sequence of length {count}.");
            },
            (words, at) =>
            {
                var result = new float[count];
                for (var i = 0; i < count; i++) result[i] = BitConverter.UInt32BitsToSingle(words[at + wordAt(i)]);
                return result;
            },
            element: F32,
            elementCount: count,
            itemWordOffset: wordAt);
    }

    private static FieldSchema MakeIntVector(int count)
    {
        var align = count == 2 ? 8 : 16;
        var json = new JsonObject
        {
            ["type"] = "array",
            ["items"] = I32.JsonSchema,
            ["minItems"] = count,
            ["maxItems"] = count,
        };
        return new FieldSchema(
            FieldKind.Vector,
            align,
            count * 4,
            json,
            (words, at, value) =>
            {
                if (value is int[] ia)
                {
                    for (var i = 0; i < count; i++) words[at + i] = unchecked((uint)ia[i]);
                    return;
                }
                if (value is IList list)
                {
                    for (var i = 0; i < count; i++) words[at + i] = unchecked((uint)ToInt(list[i]!));
                    return;
                }
                throw new ArgumentException($"Expected int sequence of length {count}.");
            },
            (words, at) =>
            {
                var result = new int[count];
                for (var i = 0; i < count; i++) result[i] = unchecked((int)words[at + i]);
                return result;
            },
            element: I32,
            elementCount: count,
            itemWordOffset: static i => i);
    }

    private static FieldSchema MakeUIntVector(int count)
    {
        var align = count == 2 ? 8 : 16;
        var json = new JsonObject
        {
            ["type"] = "array",
            ["items"] = U32.JsonSchema,
            ["minItems"] = count,
            ["maxItems"] = count,
        };
        return new FieldSchema(
            FieldKind.Vector,
            align,
            count * 4,
            json,
            (words, at, value) =>
            {
                if (value is uint[] ua)
                {
                    for (var i = 0; i < count; i++) words[at + i] = ua[i];
                    return;
                }
                if (value is IList list)
                {
                    for (var i = 0; i < count; i++) words[at + i] = ToUInt(list[i]!);
                    return;
                }
                throw new ArgumentException($"Expected uint sequence of length {count}.");
            },
            (words, at) =>
            {
                var result = new uint[count];
                for (var i = 0; i < count; i++) result[i] = words[at + i];
                return result;
            },
            element: U32,
            elementCount: count,
            itemWordOffset: static i => i);
    }

    private static FieldSchema MakeMatrix(int columns, int rows)
    {
        var colAlign = rows == 2 ? 8 : 16;
        var colWords = RoundUp(colAlign, rows * 4) / 4;
        return MakeFloatComposite(
            FieldKind.Matrix,
            columns * rows,
            colAlign,
            columns * colWords * 4,
            i => (i / rows) * colWords + (i % rows));
    }

    public static FieldSchema Vec2f { get; } = MakeFloatComposite(FieldKind.Vector, 2, 8, 8, static i => i);
    public static FieldSchema Vec3f { get; } = MakeFloatComposite(FieldKind.Vector, 3, 16, 12, static i => i);
    public static FieldSchema Vec4f { get; } = MakeFloatComposite(FieldKind.Vector, 4, 16, 16, static i => i);
    public static FieldSchema Vec2i { get; } = MakeIntVector(2);
    public static FieldSchema Vec3i { get; } = MakeIntVector(3);
    public static FieldSchema Vec4i { get; } = MakeIntVector(4);
    public static FieldSchema Vec2u { get; } = MakeUIntVector(2);
    public static FieldSchema Vec3u { get; } = MakeUIntVector(3);
    public static FieldSchema Vec4u { get; } = MakeUIntVector(4);

    public static FieldSchema Mat2x2f { get; } = MakeMatrix(2, 2);
    public static FieldSchema Mat2x3f { get; } = MakeMatrix(2, 3);
    public static FieldSchema Mat2x4f { get; } = MakeMatrix(2, 4);
    public static FieldSchema Mat3x2f { get; } = MakeMatrix(3, 2);
    public static FieldSchema Mat3x3f { get; } = MakeMatrix(3, 3);
    public static FieldSchema Mat3x4f { get; } = MakeMatrix(3, 4);
    public static FieldSchema Mat4x2f { get; } = MakeMatrix(4, 2);
    public static FieldSchema Mat4x3f { get; } = MakeMatrix(4, 3);
    public static FieldSchema Mat4x4f { get; } = MakeMatrix(4, 4);

    public static FieldSchema EntityRef { get; } = new(
        FieldKind.Entity,
        8,
        8,
        new JsonObject
        {
            ["anyOf"] = new JsonArray(
                new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = long.MaxValue },
                new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9]+$" }),
            ["x-icicle"] = new JsonObject { ["entity"] = true },
        },
        (words, at, value) =>
        {
            var e = ToEntity(value);
            words[at] = (uint)(e.Raw & 0xFFFF_FFFFUL);
            words[at + 1] = (uint)(e.Raw >> 32);
        },
        (words, at) => new Entity(words[at] | ((ulong)words[at + 1] << 32)));

    /// <param name="required">Whether a Message without the Asset is refused where it is sent.</param>
    public static FieldSchema AssetRef(string kind, bool required = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        var typeArr = new JsonArray();
        typeArr.Add((JsonNode?)JsonValue.Create("string"));
        typeArr.Add((JsonNode?)JsonValue.Create("null"));
        var json = new JsonObject
        {
            ["type"] = required ? "string" : typeArr,
            ["pattern"] = required ? $"^{Regex.Escape(kind)}:" : $"^({Regex.Escape(kind)}:|$)",
            ["x-icicle"] = new JsonObject { ["asset"] = kind },
        };
        if (required) json["x-icicle"]!["required"] = true;
        return new FieldSchema(
            FieldKind.Asset,
            4,
            4,
            json,
            (words, at, value) => words[at] = ToUInt(value),
            (words, at) => words[at],
            assetKind: kind);
    }

    /// <summary>
    /// Lazy asset reference backed by <see cref="FieldKind.FixedString"/> (<see cref="IsAsset"/> is <see langword="false"/>).
    /// Does not trigger eager scene preloading or strong <see cref="AssetReferrers"/> references, while still emitting
    /// Asset Picker hints in JSON Schema and canonicalizing via <see cref="AssetStore.CanonicalRef"/>.
    /// </summary>
    public static FieldSchema LazyAssetRef(string kind, int maxBytes = 256)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        if (maxBytes <= 0 || (maxBytes & 3) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxBytes),
                maxBytes,
                $"A lazy asset reference takes a positive multiple of 4 bytes, not {maxBytes}.");
        }
        var wordCount = maxBytes / 4;
        var typeArr = new JsonArray();
        typeArr.Add((JsonNode?)JsonValue.Create("string"));
        typeArr.Add((JsonNode?)JsonValue.Create("null"));
        var json = new JsonObject
        {
            ["type"] = typeArr,
            ["maxLength"] = maxBytes,
            ["pattern"] = $"^({Regex.Escape(kind)}:|$)",
            ["x-icicle"] = new JsonObject
            {
                ["asset"] = kind,
                ["lazy"] = true,
                ["maxBytes"] = maxBytes,
            },
        };
        return new FieldSchema(
            FieldKind.FixedString,
            4,
            maxBytes,
            json,
            (words, at, value) =>
            {
                var text = value is null
                    ? string.Empty
                    : value as string ?? throw new ArgumentException("Expected string.");
                var byteLen = Encoding.UTF8.GetByteCount(text);
                if (byteLen > maxBytes)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), $"\"{text}\" is longer than {maxBytes} UTF-8 bytes.");
                }
                var dst = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.Slice(at, wordCount));
                dst.Clear();
                Encoding.UTF8.GetBytes(text, dst);
            },
            (words, at) =>
            {
                var src = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.Slice(at, wordCount));
                var nul = src.IndexOf((byte)0);
                return Encoding.UTF8.GetString(nul < 0 ? src : src[..nul]);
            },
            lazyAssetKind: kind);
    }

    public static FieldSchema Array(FieldSchema of, int length)
    {
        ArgumentNullException.ThrowIfNull(of);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var stepWords = RoundUp(of.Align, of.Size) / 4;
        var totalBytes = length * stepWords * 4;
        uint[]? mask = null;
        if (of.Mask is not null)
        {
            mask = new uint[totalBytes / 4];
            for (var i = 0; i < length; i++)
            {
                of.Mask.CopyTo(mask, i * stepWords);
            }
        }
        var json = new JsonObject
        {
            ["type"] = "array",
            ["items"] = of.JsonSchema,
            ["minItems"] = length,
            ["maxItems"] = length,
        };
        return new FieldSchema(
            FieldKind.Array,
            of.Align,
            totalBytes,
            json,
            (words, at, value) =>
            {
                if (value is not IList list || list.Count < length)
                    throw new ArgumentException($"Expected sequence of length {length}.");
                for (var i = 0; i < length; i++) of.Write(words, at + i * stepWords, list[i]!);
            },
            (words, at) =>
            {
                var result = new object[length];
                for (var i = 0; i < length; i++) result[i] = of.Read(words, at + i * stepWords);
                return result;
            },
            mask,
            of,
            length,
            i => i * stepWords);
    }

    public static FieldSchema EnumOf(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Length == 0) throw new ArgumentException("Enum requires at least one name.", nameof(names));
        var copy = (string[])names.Clone();
        var json = new JsonObject { ["enum"] = JsonUtil.StringArray(copy) };
        return new FieldSchema(
            FieldKind.Enum,
            4,
            4,
            json,
            (words, at, value) =>
            {
                var name = value as string ?? throw new ArgumentOutOfRangeException(nameof(value), $"Expected enum name string.");
                var idx = System.Array.IndexOf(copy, name);
                if (idx < 0) throw new ArgumentOutOfRangeException(nameof(value), $"\"{name}\" is not one of {string.Join(", ", copy)}.");
                words[at] = (uint)idx;
            },
            (words, at) => EnumName(copy, words[at]),
            enumNames: copy);
    }

    /// <summary>
    /// A whole number of which every named bit is a switch, a <c>[Flags]</c> enum in C#. Files and the protocol hold the sum of
    /// the bits that are on, in which a bit without a name is kept.
    /// </summary>
    public static FieldSchema FlagsOf(params (string Name, uint Bit)[] flags)
    {
        ArgumentNullException.ThrowIfNull(flags);
        if (flags.Length == 0) throw new ArgumentException("Flags require at least one name.", nameof(flags));
        var bits = new JsonObject();
        var taken = 0u;
        foreach (var (name, bit) in flags)
        {
            ArgumentException.ThrowIfNullOrEmpty(name, nameof(flags));
            if (uint.PopCount(bit) != 1 || (taken & bit) != 0u) throw new ArgumentException($"\"{name}\" takes one bit that no other flag has, not {bit}.", nameof(flags));
            taken |= bit;
            bits.Add(name, bit);
        }
        return U32.WithJson(WithMeta(U32._json, new JsonObject { ["flags"] = bits }));
    }

    /// <summary>The name that files and the protocol have for a value of an enum; throws when it is none of <paramref name="names"/>.</summary>
    public static string EnumName(string[] names, uint value) =>
        value < (uint)names.Length ? names[value] : throw new InvalidOperationException($"{(int)value} is not one of {string.Join(", ", names)}.");

    /// <summary>What a Component, Resource or Message throws that is given an enum value without a name: a file could not hold it.</summary>
    public static ArgumentOutOfRangeException Unnamed(string id, string field, string[] names, long value) =>
        new(nameof(value), $"{value} is not one of {string.Join(", ", names)}, which \"{field}\" of \"{id}\" can be.");

    public static FieldSchema FixedString(int bytes)
    {
        if (bytes <= 0 || (bytes & 3) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bytes),
                bytes,
                $"A fixed-length string takes a positive multiple of 4 bytes, not {bytes}.");
        }
        var wordCount = bytes / 4;
        var json = new JsonObject
        {
            ["type"] = "string",
            ["maxLength"] = bytes,
            ["x-icicle"] = new JsonObject { ["maxBytes"] = bytes },
        };
        return new FieldSchema(
            FieldKind.FixedString,
            4,
            bytes,
            json,
            (words, at, value) =>
            {
                var text = value as string ?? throw new ArgumentException("Expected string.");
                var byteLen = Encoding.UTF8.GetByteCount(text);
                if (byteLen > bytes)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), $"\"{text}\" is longer than {bytes} UTF-8 bytes.");
                }
                var dst = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.Slice(at, wordCount));
                dst.Clear();
                Encoding.UTF8.GetBytes(text, dst);
            },
            (words, at) =>
            {
                var src = System.Runtime.InteropServices.MemoryMarshal.AsBytes(words.Slice(at, wordCount));
                var nul = src.IndexOf((byte)0);
                return Encoding.UTF8.GetString(nul < 0 ? src : src[..nul]);
            });
    }

    /// <summary>Recursively transforms scalar leaves of a field's managed value.</summary>
    public static object MapLeaves(FieldSchema field, object value, Func<FieldSchema, object, object> leaf)
    {
        if (field.Element is null) return leaf(field, value);
        var elem = field.Element;
        if (value is float[] fa)
        {
            var outF = new float[fa.Length];
            for (var i = 0; i < fa.Length; i++) outF[i] = ToFloat(MapLeaves(elem, fa[i], leaf));
            return outF;
        }
        if (value is int[] ia)
        {
            var outI = new int[ia.Length];
            for (var i = 0; i < ia.Length; i++) outI[i] = ToInt(MapLeaves(elem, ia[i], leaf));
            return outI;
        }
        if (value is uint[] ua)
        {
            var outU = new uint[ua.Length];
            for (var i = 0; i < ua.Length; i++) outU[i] = ToUInt(MapLeaves(elem, ua[i], leaf));
            return outU;
        }
        var list = (IList)value;
        var mapped = new object[list.Count];
        for (var i = 0; i < list.Count; i++) mapped[i] = MapLeaves(elem, list[i]!, leaf);
        return mapped;
    }

    internal static JsonNode? ValueToJson(FieldSchema field, object value)
    {
        if (field.Element is not null)
        {
            var arr = new JsonArray();
            var list = (IList)value;
            for (var i = 0; i < list.Count; i++) arr.Add(ValueToJson(field.Element, list[i]!));
            return arr;
        }
        if (field.IsAsset) return null;
        return value switch
        {
            float f => JsonValue.Create((double)f),
            double d => JsonValue.Create(d),
            int i => JsonValue.Create(i),
            uint u => JsonValue.Create(u),
            long l => JsonValue.Create(l),
            ulong ul => JsonValue.Create(ul),
            string s => JsonValue.Create(s),
            bool b => JsonValue.Create(b),
            Entity e => ValueCodec.EncodeEntityId(e),
            _ => null,
        };
    }
}

internal readonly record struct HandleLeaf(int WordOffset, bool IsEntity, uint Mask0, uint Mask1)
{
    internal Entity ReadEntity(ReadOnlySpan<uint> record) =>
        new((record[WordOffset] ^ Mask0) | ((ulong)(record[WordOffset + 1] ^ Mask1) << 32));
}

/// <summary>A number with a least or a greatest value.</summary>
internal readonly record struct BoundedLeaf(string Field, FieldSchema Item, int WordOffset, uint Mask0, uint Mask1)
{
    internal string? Problem(ReadOnlySpan<uint> record)
    {
        var low = record[WordOffset] ^ Mask0;
        var isFloat = Item.Kind == FieldKind.F32;
        var value = Item.Kind switch
        {
            FieldKind.F32 => BitConverter.UInt32BitsToSingle(low),
            FieldKind.F64 => BitConverter.UInt64BitsToDouble(low | ((ulong)(record[WordOffset + 1] ^ Mask1) << 32)),
            FieldKind.I32 => (int)low,
            _ => low,
        };
        if (!double.IsFinite(value)) return $"\"{Field}\" is not a finite number";
        // A float is compared as one: 0.1f is no less than a Min of 0.1.
        if (Item.Minimum is { } min && value < (isFloat ? (float)min : min)) return Outside(value, isFloat, $"below the Min {min.ToString(CultureInfo.InvariantCulture)} of \"{Field}\"");
        if (Item.Maximum is { } max && value > (isFloat ? (float)max : max)) return Outside(value, isFloat, $"above the Max {max.ToString(CultureInfo.InvariantCulture)} of \"{Field}\"");
        return null;

        static string Outside(double value, bool isFloat, string where) =>
            $"{(isFloat ? ((float)value).ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture))} is {where}";
    }
}

internal readonly record struct LazyAssetLeaf(int WordOffset, int WordCount, FieldSchema Field);

public sealed record SchemaField(string Name, FieldSchema Field, int ByteOffset, int WordOffset);

/// <summary>WGSL host-shareable struct layout for a Component, Resource, or Message.</summary>
public sealed class ComponentSchema
{
    public static ComponentSchema Empty { get; } = new([], 0, 4);

    /// <summary>Whether schemas say what they are for. A published Game has nobody to tell, so it is built without.</summary>
    [FeatureSwitchDefinition("Icicle.Descriptions")]
    public static bool KeepsDescriptions => !AppContext.TryGetSwitch("Icicle.Descriptions", out var kept) || kept;

    private readonly Dictionary<string, SchemaField> _byName;

    /// <summary>What the Component, Resource or Message is for.</summary>
    public string? Description { get; private set; }

    public ComponentSchema Describe(string? text)
    {
        if (text is null) return this;
        var next = (ComponentSchema)MemberwiseClone();
        next.Description = text;
        return next;
    }

    private ComponentSchema(SchemaField[] fields, int size, int align)
    {
        Fields = fields;
        Size = size;
        Align = align;
        _byName = new Dictionary<string, SchemaField>(fields.Length, StringComparer.Ordinal);
        uint[]? fullMask = null;
        List<HandleLeaf>? leaves = null;
        List<LazyAssetLeaf>? lazyLeaves = null;
        List<BoundedLeaf>? bounded = null;
        var hasEntities = false;
        foreach (var f in fields)
        {
            if (!_byName.TryAdd(f.Name, f)) throw new ArgumentException($"Two fields have the name \"{f.Name}\".", nameof(fields));
            if (f.Field.Mask is { } m)
            {
                for (var i = 0; i < m.Length; i++)
                {
                    if (m[i] == 0u) continue;
                    fullMask ??= new uint[size / 4];
                    fullMask[f.WordOffset + i] = m[i];
                }
            }
            CollectHandleLeaves(f.Field, f.WordOffset, f.Field.Mask, 0, ref leaves, ref lazyLeaves, ref hasEntities);
            CollectBoundedLeaves(f.Name, f.Field, f.WordOffset, f.Field.Mask, 0, ref bounded);
        }
        _bounded = bounded is null ? [] : [.. bounded];
        _required = [.. fields.Where(static f => f.Field.IsRequired)];
        FullMask = fullMask;
        HandleLeaves = leaves is null ? [] : [.. leaves];
        LazyAssetLeaves = lazyLeaves is null ? [] : [.. lazyLeaves];
        HasEntityLeaves = hasEntities;
        CanBeRefused = hasEntities || _bounded.Length + _required.Length != 0;
    }

    private readonly BoundedLeaf[] _bounded;
    private readonly SchemaField[] _required;

    /// <summary>For each word whether it belongs to a number with a fraction.</summary>
    internal bool[] Fractions()
    {
        var words = new bool[StrideWords];
        void Mark(FieldSchema field, int at)
        {
            for (var i = 0; field.Element is { } item && i < field.ElementCount; i++) Mark(item, at + field.ItemWordOffset(i));
            if (field.Kind is FieldKind.F32 or FieldKind.F64) words.AsSpan(at, field.WordCount).Fill(true);
        }
        foreach (var field in Fields) Mark(field.Field, field.WordOffset);
        return words;
    }

    /// <summary>Whether a record of a Message with these fields can be one that is not sent.</summary>
    internal bool CanBeRefused { get; }

    /// <summary>All its floating-point numbers, for one who takes a record from somebody else: also a field without bounds may not be NaN then.</summary>
    internal BoundedLeaf[] Floats()
    {
        List<BoundedLeaf>? leaves = null;
        foreach (var f in Fields) CollectBoundedLeaves(f.Name, f.Field, f.WordOffset, f.Field.Mask, 0, ref leaves, floats: true);
        return leaves is null ? [] : [.. leaves];
    }

    private static void CollectBoundedLeaves(string name, FieldSchema field, int baseWord, uint[]? mask, int maskOffset, ref List<BoundedLeaf>? leaves, bool floats = false)
    {
        if (field.Element is { } item)
        {
            for (var i = 0; i < field.ElementCount; i++) CollectBoundedLeaves(name, item, baseWord + field.ItemWordOffset(i), mask, maskOffset + field.ItemWordOffset(i), ref leaves, floats);
            return;
        }
        // Every value of 32 bits is within the bounds that a whole number has by itself.
        if (field.Kind is not (FieldKind.F32 or FieldKind.F64 or FieldKind.I32 or FieldKind.U32) || floats && field.Kind is not (FieldKind.F32 or FieldKind.F64) ||
            !floats && (field.Minimum, field.Maximum) is (null, null) or ((double)int.MinValue, (double)int.MaxValue) or (0d, (double)uint.MaxValue)) return;
        (leaves ??= []).Add(new(name, field, baseWord, mask?[maskOffset] ?? 0u, field.Kind == FieldKind.F64 ? mask?[maskOffset + 1] ?? 0u : 0u));
    }

    /// <summary>The first field of <paramref name="record"/> that names no Asset although it has to; null when there is none.</summary>
    internal string? MissingAsset(ReadOnlySpan<uint> record)
    {
        foreach (var field in _required)
            if ((record[field.WordOffset] ^ (field.Field.Mask?[0] ?? 0u)) == 0u) return field.Name;
        return null;
    }

    /// <summary>What is wrong with the first number of <paramref name="record"/> that is outside of its bounds; null when none is.</summary>
    internal string? OutOfBounds(ReadOnlySpan<uint> record)
    {
        foreach (var leaf in _bounded)
            if (leaf.Problem(record) is { } problem) return problem;
        return null;
    }

    private static void CollectHandleLeaves(
        FieldSchema field,
        int baseWord,
        uint[]? outerMask,
        int maskOffset,
        ref List<HandleLeaf>? leaves,
        ref List<LazyAssetLeaf>? lazyLeaves,
        ref bool hasEntities)
    {
        if (field.IsEntity)
        {
            var m0 = outerMask is not null && maskOffset < outerMask.Length ? outerMask[maskOffset] : 0u;
            var m1 = outerMask is not null && maskOffset + 1 < outerMask.Length ? outerMask[maskOffset + 1] : 0u;
            leaves ??= [];
            leaves.Add(new HandleLeaf(baseWord, IsEntity: true, m0, m1));
            hasEntities = true;
            return;
        }
        if (field.IsAsset)
        {
            var m0 = outerMask is not null && maskOffset < outerMask.Length ? outerMask[maskOffset] : 0u;
            leaves ??= [];
            leaves.Add(new HandleLeaf(baseWord, IsEntity: false, m0, 0u));
            return;
        }
        if (field.IsLazyAsset)
        {
            lazyLeaves ??= [];
            lazyLeaves.Add(new LazyAssetLeaf(baseWord, field.WordCount, field));
            return;
        }
        if (field.Kind == FieldKind.Array && field.Element is { } elem)
        {
            for (var i = 0; i < field.ElementCount; i++)
            {
                var itemOff = field.ItemWordOffset(i);
                CollectHandleLeaves(elem, baseWord + itemOff, outerMask ?? field.Mask, maskOffset + itemOff, ref leaves, ref lazyLeaves, ref hasEntities);
            }
        }
    }

    public IReadOnlyList<SchemaField> Fields { get; }
    public int Size { get; }
    public int Align { get; }
    public int StrideWords => Size / 4;
    public bool IsEmpty => Fields.Count == 0;
    internal uint[]? FullMask { get; }
    internal HandleLeaf[] HandleLeaves { get; }
    internal LazyAssetLeaf[] LazyAssetLeaves { get; }
    internal bool HasEntityLeaves { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T ReadBlittable<T>(ReadOnlySpan<uint> words, int baseWord) where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() != Size)
        {
            throw new InvalidOperationException(
                $"Size of {typeof(T).Name} ({Unsafe.SizeOf<T>()}B) does not match schema size ({Size}B); supply explicit ReadRow/WriteRow delegates or use [IcicleComponent].");
        }
        var stride = StrideWords;
        if (stride == 0) return default;
        var src = words.Slice(baseWord, stride);
        T value = default;
        var dst = System.Runtime.InteropServices.MemoryMarshal.Cast<T, uint>(
            System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref value, 1));
        if (FullMask is { } mask)
        {
            for (var i = 0; i < stride; i++) dst[i] = src[i] ^ mask[i];
        }
        else
        {
            src.CopyTo(dst);
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WriteBlittable<T>(Span<uint> words, int baseWord, in T value) where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() != Size)
        {
            throw new InvalidOperationException(
                $"Size of {typeof(T).Name} ({Unsafe.SizeOf<T>()}B) does not match schema size ({Size}B); supply explicit ReadRow/WriteRow delegates or use [IcicleComponent].");
        }
        var stride = StrideWords;
        if (stride == 0) return;
        var dst = words.Slice(baseWord, stride);
        var src = System.Runtime.InteropServices.MemoryMarshal.Cast<T, uint>(
            System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in value), 1));
        if (FullMask is { } mask)
        {
            for (var i = 0; i < stride; i++) dst[i] = src[i] ^ mask[i];
        }
        else
        {
            src.CopyTo(dst);
        }
    }

    public bool TryGetField(string name, out SchemaField field) => _byName.TryGetValue(name, out field!);

    public SchemaField GetField(string name) =>
        _byName.TryGetValue(name, out var field)
            ? field
            : throw new KeyNotFoundException($"Field \"{name}\" is not defined on this schema.");

    /// <summary>The field <paramref name="name"/>, to read and write rows with; throws when it does not hold a <typeparamref name="T"/>.</summary>
    public ColumnField<T> Column<T>(string name) where T : unmanaged
    {
        var field = GetField(name);
        return new ColumnField<T>(name, field.Field, field.WordOffset, field.Field.Mask);
    }

    /// <summary>
    /// Where the field <paramref name="name"/> begins in a row, for a loop that reads its words as they are stored: a matrix, an
    /// array, or a loop that measurably needs it. Throws when the field has a default, because then its words are not its value.
    /// </summary>
    public int UnmaskedOffset(string name) =>
        GetField(name) is { Field.Mask: null, WordOffset: var at } ? at : throw new InvalidOperationException($"Field \"{name}\" has a default, so its words are not its value.");

    /// <summary>The fields of a generated schema; <paramref name="at"/> is the one that is being made.</summary>
    public delegate (string Name, FieldSchema Field)[] FieldList(ref string? at);

    /// <summary>Makes the schema of a generated Component, Resource or Message; an error says whose it is, and which field is wrong.</summary>
    public static ComponentSchema Of(string id, FieldList fields)
    {
        string? at = null;
        try
        {
            var made = fields(ref at);
            at = null;
            return Create(made);
        }
        catch (Exception wrong)
        {
            throw new InvalidOperationException($"{(at is null ? "" : $"\"{at}\" of ")}\"{id}\": {wrong.Message}", wrong);
        }
    }

    public static ComponentSchema Create(params (string Name, FieldSchema Field)[] fields)
    {
        if (fields.Length == 0) return Empty;
        var list = new SchemaField[fields.Length];
        var align = 4;
        var end = 0;
        for (var i = 0; i < fields.Length; i++)
        {
            var (name, field) = fields[i];
            var offset = FieldSchema.RoundUp(field.Align, end);
            list[i] = new SchemaField(name, field, offset, offset / 4);
            end = offset + field.Size;
            align = Math.Max(align, field.Align);
        }
        var made = new ComponentSchema(list, FieldSchema.RoundUp(align, end), align);
        // An Entity that leaves the field alone would hold a value that no Scene accepts.
        return made.OutOfBounds(new uint[made.StrideWords]) is { } wrong ? throw new ArgumentException($"the default {wrong}.") : made;
    }

    public Dictionary<string, object?> ReadRecord(ReadOnlySpan<uint> words, int baseWord)
    {
        var result = new Dictionary<string, object?>(Fields.Count, StringComparer.Ordinal);
        foreach (var f in Fields)
        {
            result[f.Name] = f.Field.Read(words, baseWord + f.WordOffset);
        }
        return result;
    }

    /// <summary>Resets a record to its empty value: all-zero words, except that unmasked Entity leaves hold <see cref="Entity.None"/>.</summary>
    internal void ClearRecord(Span<uint> record)
    {
        record.Clear();
        if (!HasEntityLeaves) return;
        foreach (var leaf in HandleLeaves)
        {
            if (!leaf.IsEntity || leaf.Mask0 != 0u || leaf.Mask1 != 0u) continue;
            record[leaf.WordOffset] = (uint)(Entity.None.Raw & 0xFFFF_FFFFUL);
            record[leaf.WordOffset + 1] = (uint)(Entity.None.Raw >> 32);
        }
    }

    /// <summary>Throws when a record that is to stay names an Entity that <see cref="Commands"/> has yet to spawn: nothing would ever turn it into the real one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RefuseTemporary(Span<uint> record, string id)
    {
        if (HasEntityLeaves) RefuseTemporaryLeaves(record, id);
    }

    private void RefuseTemporaryLeaves(Span<uint> record, string id)
    {
        foreach (var leaf in HandleLeaves)
        {
            if (!leaf.IsEntity || !leaf.ReadEntity(record).IsTemporary) continue;
            ClearRecord(record);
            throw new InvalidOperationException($"\"{id}\" cannot hold an Entity that Commands has yet to spawn: give it to a Component with the same Commands, which put the real one in its place.");
        }
    }

    public void WriteRecord(Span<uint> words, int baseWord, IReadOnlyDictionary<string, object?>? values)
    {
        if (values is null) return;
        foreach (var (name, val) in values)
        {
            if (val is not null && _byName.TryGetValue(name, out var f))
            {
                f.Field.Write(words, baseWord + f.WordOffset, val);
            }
        }
    }

    internal void FillDefaults(Dictionary<string, object?> values)
    {
        if (values.Count == Fields.Count) return;
        var empty = new uint[StrideWords];
        ClearRecord(empty);
        foreach (var f in Fields)
            if (!values.ContainsKey(f.Name))
                values.Add(f.Name, f.Field.Read(empty, f.WordOffset));
    }

    /// <summary>Produces a JSON Schema 2020-12 object with all-zero defaults computed for every field.</summary>
    /// <param name="id">The title of the schema.</param>
    /// <param name="registry">The Registry whose entries the fields that name one list; null leaves those fields plain text.</param>
    public JsonObject ToJsonSchema(string id, IRegistry? registry = null)
    {
        var props = new JsonObject();
        var empty = new uint[Math.Max(1, StrideWords)];
        ClearRecord(empty);
        foreach (var f in Fields)
        {
            var defVal = f.Field.Read(empty, f.WordOffset);
            var fieldSchema = f.Field.JsonSchema;
            fieldSchema["default"] = FieldSchema.ValueToJson(f.Field, defVal);
            if ((string?)fieldSchema["x-icicle"]?["registry"] is { } named && registry?.GetKinds().FirstOrDefault(kind => kind.Id == named) is { } known)
                fieldSchema["enum"] = JsonUtil.StringArray(registry.GetUntypedEntries(known).Where(static entry => entry.Enabled).Select(static entry => entry.Id));
            props[f.Name] = fieldSchema;
        }
        var schema = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = id,
            ["type"] = "object",
            ["properties"] = props,
            ["additionalProperties"] = false,
        };
        if (Description is not null) schema["description"] = Description;
        return schema;
    }
}
