using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;

namespace Icicle.Editor.Inspector;

/// <summary>One field entry parsed from a component, resource, or shading-model JSON Schema.</summary>
public sealed record SchemaField(
    string Key,
    string Label,
    JsonNode? Default,
    FieldShape Shape,
    string? Description = null)
{
    /// <summary>What a file gets where the field is added to it: its usual value, if it has one.</summary>
    public JsonNode? Start => Default?.DeepClone() ?? Shape.Zero;
}

/// <summary>Merged result across a multi-entity selection (uniform JSON value, per-element mixed array, or wholly mixed).</summary>
public readonly record struct MergedValue
{
    public bool IsMixed { get; }
    public JsonNode? Uniform { get; }
    public ImmutableArray<(bool IsMixed, JsonNode? Value)> Elements { get; }
    public bool HasElementMix => !Elements.IsDefault;

    private MergedValue(bool isMixed, JsonNode? uniform, ImmutableArray<(bool IsMixed, JsonNode? Value)> elements)
    {
        IsMixed = isMixed;
        Uniform = uniform;
        Elements = elements;
    }

    public static MergedValue Mixed => new(true, null, default);
    public static MergedValue Of(JsonNode? value) => new(false, value, default);
    public static MergedValue PartialArray(ImmutableArray<(bool IsMixed, JsonNode? Value)> elements) =>
        new(false, null, elements);
}

/// <summary>JSON Schema → <see cref="SchemaField"/> mapping and multi-selection merging.</summary>
public static class InspectorSchema
{
    /// <summary>Formats camelCase / snake_case identifiers (<c>castShadows</c>, <c>max_steps</c>) as Title Case.</summary>
    public static string Humanize(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length == 0) return string.Empty;
        var sb = new StringBuilder(key.Length + 6);
        for (var i = 0; i < key.Length; i++)
        {
            var ch = key[i];
            if (ch is ' ' or '_' or '-' or '\t')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            if (i > 0 && char.IsUpper(ch) && (char.IsLower(key[i - 1]) || char.IsDigit(key[i - 1])) &&
                sb.Length > 0 && sb[^1] != ' ')
            {
                sb.Append(' ');
            }
            sb.Append(sb.Length == 0 || sb[^1] == ' ' ? char.ToUpperInvariant(ch) : ch);
        }
        return sb.ToString();
    }

    /// <summary>Formats <c>icicle.MeshRenderer</c> as <c>Mesh Renderer</c>.</summary>
    public static string ComponentTitle(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var dot = id.LastIndexOf('.');
        return Humanize(dot >= 0 ? id[(dot + 1)..] : id);
    }

    /// <summary>Resolves a Component or Resource title from <paramref name="messages"/>, falling back to <see cref="ComponentTitle(string)"/>.</summary>
    public static string ComponentTitle(string id, MessageCatalog? messages, out bool localized)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (messages is not null && messages.TryGet("components", id, out var found))
        {
            localized = true;
            return found;
        }
        localized = false;
        return ComponentTitle(id);
    }

    /// <summary>
    /// Resolves a field label from <paramref name="messages"/> using owner-scoped (<c>ownerId.key</c>)
    /// then shared (<c>key</c>) lookup, falling back to <see cref="SchemaField.Label"/>.
    /// </summary>
    public static string FieldLabel(string ownerId, SchemaField field, MessageCatalog? messages, out bool localized)
    {
        ArgumentNullException.ThrowIfNull(ownerId);
        ArgumentNullException.ThrowIfNull(field);
        if (messages is not null)
        {
            if (ownerId.Length > 0 && messages.TryGet("inspectorFields", $"{ownerId}.{field.Key}", out var scoped))
            {
                localized = true;
                return scoped;
            }
            if (messages.TryGet("inspectorFields", field.Key, out var shared))
            {
                localized = true;
                return shared;
            }
        }
        localized = false;
        return field.Label;
    }

    /// <summary>
    /// What an author reads for a value of an enum or one of flags: the name it has for <paramref name="ownerId"/>, then the one
    /// it has everywhere, then its own word as <see cref="Humanize"/> writes it, or the id as it is of something a Game registered. Files keep the word.
    /// </summary>
    public static string ValueLabel(string ownerId, string value, MessageCatalog messages, out bool localized)
    {
        ArgumentNullException.ThrowIfNull(messages);
        localized = messages.TryGet("inspectorValues", $"{ownerId}.{value}", out var name) || messages.TryGet("inspectorValues", value, out name);
        return localized ? name : value.Contains('.', StringComparison.Ordinal) ? value : Humanize(value);
    }

    /// <summary>The choices of a field, by name.</summary>
    public static DropdownOption[] ValueOptions(string ownerId, IEnumerable<string> values, MessageCatalog messages) =>
        [.. values.Select(value => new DropdownOption(value, ValueLabel(ownerId, value, messages, out var localized), Verbatim: !localized))];

    /// <summary>The switches of a field of flags, by name.</summary>
    public static FlagOption[] FlagOptions(string ownerId, FlagsFieldShape shape, MessageCatalog messages)
    {
        ArgumentNullException.ThrowIfNull(shape);
        return [.. shape.Flags.Select(flag => new FlagOption(ValueLabel(ownerId, flag.Name, messages, out var localized), flag.Bit, Verbatim: !localized))];
    }

    /// <summary>Parses the top-level <c>properties</c> of a Component, Resource, or Material schema in declared order.</summary>
    public static ImmutableArray<SchemaField> FieldsOf(JsonObject schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema["properties"] is not JsonObject props || props.Count == 0)
            return [];
        var builder = ImmutableArray.CreateBuilder<SchemaField>(props.Count);
        foreach (var (key, node) in props)
        {
            if (node is not JsonObject propObj) continue;
            var label = JsonNodeHelpers.TryGetString(propObj["title"], out var title) ? title : Humanize(key);
            var description = JsonNodeHelpers.TryGetString(propObj["description"], out var desc) && desc.Length > 0
                ? desc
                : null;
            builder.Add(new SchemaField(key, label, ZeroOf(propObj), ShapeOf(propObj), description));
        }
        return builder.MoveToImmutable();
    }

    /// <summary>Merges values across a multi-entity selection; equal-length arrays report per-component mixed flags.</summary>
    public static MergedValue Merge(IReadOnlyList<JsonNode?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0) return MergedValue.Of(null);
        var first = values[0];
        var allSame = true;
        for (var i = 1; i < values.Count; i++)
        {
            if (!Same(first, values[i]))
            {
                allSame = false;
                break;
            }
        }
        if (allSame) return MergedValue.Of(first);

        if (first is JsonArray fa)
        {
            var sameLen = true;
            for (var i = 1; i < values.Count; i++)
            {
                if (values[i] is not JsonArray oa || oa.Count != fa.Count)
                {
                    sameLen = false;
                    break;
                }
            }
            if (sameLen)
            {
                var builder = ImmutableArray.CreateBuilder<(bool, JsonNode?)>(fa.Count);
                for (var c = 0; c < fa.Count; c++)
                {
                    var elem = fa[c];
                    var elemSame = true;
                    for (var i = 1; i < values.Count; i++)
                    {
                        if (!Same(((JsonArray)values[i]!)[c], elem))
                        {
                            elemSame = false;
                            break;
                        }
                    }
                    builder.Add(elemSame ? (false, elem) : (true, null));
                }
                return MergedValue.PartialArray(builder.MoveToImmutable());
            }
        }
        return MergedValue.Mixed;
    }

    private static bool Same(JsonNode? a, JsonNode? b) =>
        string.Equals(JsonUtil.ToCompactJson(a), JsonUtil.ToCompactJson(b), StringComparison.Ordinal);

    private static JsonObject Meta(JsonObject obj) =>
        obj["x-icicle"] as JsonObject ?? new JsonObject();

    private static double? OptDouble(JsonNode? node) =>
        JsonNodeHelpers.TryGetDouble(node, out var d) ? d : null;

    private static NumberSpec ReadNumberSpec(JsonObject json)
    {
        var hints = Meta(json);
        var slider = hints["slider"] as JsonObject;
        var isInt = JsonNodeHelpers.TryGetString(json["type"], out var t) && t == "integer";
        var unit = JsonNodeHelpers.TryGetString(hints["unit"], out var u) ? u : null;
        return new NumberSpec(
            Integer: isInt,
            Unit: unit,
            Min: OptDouble(json["minimum"]),
            Max: OptDouble(json["maximum"]),
            SoftMin: OptDouble(slider?["min"]),
            SoftMax: OptDouble(slider?["max"]),
            Step: OptDouble(slider?["step"]),
            Decimals: (int?)OptDouble(hints["decimals"]));
    }

    private static JsonNode? ZeroOf(JsonObject json)
    {
        if (json.TryGetPropertyValue("default", out var def))
            return def?.DeepClone();
        if (JsonNodeHelpers.TryGetString(json["type"], out var type))
        {
            if (type is "number" or "integer") return JsonValue.Create(0);
            if (type == "boolean") return JsonValue.Create(false);
            if (type == "string") return JsonValue.Create(string.Empty);
        }
        if (json["enum"] is JsonArray en && en.Count > 0)
            return en[0]?.DeepClone();
        return null;
    }

    private static FieldShape ShapeOf(JsonObject json)
    {
        var hints = Meta(json);
        if (JsonNodeHelpers.TryGetString(hints["asset"], out var assetKind))
            return new AssetFieldShape(assetKind);
        if (JsonNodeHelpers.TryGetBool(hints["entity"], out var isEnt) && isEnt)
            return new EntityFieldShape();
        if (json["enum"] is JsonArray enumArr)
        {
            var opts = ImmutableArray.CreateBuilder<string>(enumArr.Count);
            foreach (var item in enumArr)
            {
                if (JsonNodeHelpers.TryGetString(item, out var s)) opts.Add(s);
            }
            return new EnumFieldShape(opts.ToImmutable());
        }
        if (hints["flags"] is JsonObject bits)
            return new FlagsFieldShape([.. bits.Select(static flag => (flag.Key, JsonNodeHelpers.TryGetInt64(flag.Value, out var bit) ? bit : 0L)).Where(static flag => flag.Item2 != 0L)]);

        var type = JsonNodeHelpers.TryGetString(json["type"], out var ts) ? ts : null;
        if (type is "number" or "integer")
            return ReadNumberSpec(json) is { Integer: true, Min: 0.0, Max: 1.0 } ? new BoolFieldShape(Number: true) : NumberFieldShape.Of(ReadNumberSpec(json));
        if (type == "boolean")
            return new BoolFieldShape();
        if (type == "string")
            return new StringFieldShape();
        if (type == "array" && JsonNodeHelpers.TryGetInt64(json["minItems"], out var minItems) && minItems >= 0)
        {
            var n = (int)minItems;
            var items = json["items"] as JsonObject ?? new JsonObject();
            // What is said of the list holds for each of its elements.
            if (hints["unit"] is { } unit)
            {
                items = items.DeepClone().AsObject();
                items["x-icicle"] = new JsonObject { ["unit"] = unit.DeepClone() };
            }
            if (hints["color"] is JsonObject color)
            {
                var space = JsonNodeHelpers.TryGetString(color["space"], out var sp) ? sp : "linear";
                return new ColorFieldShape(Alpha: n == 4, Linear: !string.Equals(space, "srgb", StringComparison.Ordinal));
            }
            if (JsonNodeHelpers.TryGetBool(hints["rotation"], out var isRot) && isRot && n == 4)
                return new RotationFieldShape();
            var itemType = JsonNodeHelpers.TryGetString(items["type"], out var it) ? it : null;
            if (itemType is "number" or "integer" && n is >= 2 and <= 4 && Meta(items)["flags"] is null)
                return new VectorFieldShape(n, NumberFieldShape.Of(ReadNumberSpec(items)));
            var defArr = json["default"] as JsonArray;
            var elemFields = ImmutableArray.CreateBuilder<SchemaField>(n);
            for (var i = 0; i < n; i++)
            {
                var key = i.ToString(CultureInfo.InvariantCulture);
                var elemDef = defArr is not null && i < defArr.Count ? defArr[i]?.DeepClone() : ZeroOf(items);
                elemFields.Add(new SchemaField(key, key, elemDef, ShapeOf(items)));
            }
            return new GroupFieldShape(elemFields.MoveToImmutable());
        }
        if (type == "object" && json["properties"] is JsonObject)
            return new GroupFieldShape(FieldsOf(json));
        return new JsonFieldShape();
    }
}
