using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Thrown when a Scene, Component, or Resource JSON payload cannot be encoded, validated, or migrated.</summary>
public sealed class SceneError : Exception
{
    public string Path { get; }
    public string Reason { get; }
    public IReadOnlyList<string>? Candidates { get; }
    public string? Hint { get; }

    /// <summary>The Component or Resource that no Plugin of the App registers, when that is what is wrong.</summary>
    private string? Unregistered { get; init; }

    /// <summary>The Optional Plugins that are off and with which what the Scene names would be registered: the one of <see cref="Unregistered"/>, then the others.</summary>
    internal IReadOnlyList<string> TurnOn { get; private init; } = [];

    /// <param name="ids">All that is missing; the error is about the first.</param>
    internal static SceneError NotRegistered(string path, IReadOnlyList<string> ids, IRegistry registry, IEnumerable<string> known)
    {
        var id = ids[0];
        var plugins = registry.OffPluginsOf(id);
        var candidates = plugins.Count == 0 ? RegistryRules.Closest(id, known) : null;
        return new(
            $"{path}.{id}",
            plugins is [var plugin, ..] ? $"is of the Plugin \"{plugin}\", which is not on" : "is not saved state of this App",
            candidates,
            plugins.Count > 0 ? EnginePlugins.HowToTurnOn(plugins) : candidates is [var closest, ..] ? $"Did you mean \"{closest}\"?" : null)
        {
            Unregistered = id,
            TurnOn = plugins.Count > 0 ? [.. ids.SelectMany(registry.OffPluginsOf).Distinct()] : [],
        };
    }

    /// <summary>What <paramref name="error"/> says, with the hint of a Scene Error, for a place that takes one text.</summary>
    internal static string Tell(Exception error) => error is SceneError { Hint: { } hint } ? $"{error.Message}. {hint}" : error.Message;

    /// <summary>This error for whoever knows which Scene it is about; without a name, the one that is open.</summary>
    public IcicleError InScene(string? scene) => InFile(scene is null ? "The open Scene" : $"Scene \"{scene}\"");

    internal IcicleError InFile(string file)
    {
        var what = (Unregistered, TurnOn) switch
        {
            (null, _) => $"is not valid: {Message}",
            (var id, [var plugin, ..]) => $"has \"{id}\" of the Plugin \"{plugin}\", which is not on",
            (var id, _) => $"has \"{id}\", which no Plugin of this App registers",
        };
        var error = ToInvalidScene();
        return new(error.Code, $"{file} {what}.", error.Data, Hint, Path, Candidates, innerException: this);
    }

    public SceneError(
        string path,
        string reason,
        IReadOnlyList<string>? candidates = null,
        string? hint = null,
        Exception? innerException = null)
        : base(string.IsNullOrEmpty(path) ? reason : $"{path} {reason}", innerException)
    {
        Path = path;
        Reason = reason;
        Candidates = candidates;
        Hint = hint;
    }

    public IcicleError ToInvalidParams(string? prefix = null)
    {
        var fullPath = string.IsNullOrEmpty(prefix) ? Path : $"{prefix}.{Path}";
        var data = new JsonObject { ["path"] = fullPath };
        if (Candidates is { Count: > 0 }) data["candidates"] = JsonUtil.StringArray(Candidates);
        var label = string.IsNullOrEmpty(fullPath) ? "params" : $"\"{fullPath}\"";
        var trimmed = Reason.EndsWith('.') ? Reason[..^1] : Reason;
        return new IcicleError(
            IcicleErrorCodes.InvalidParams,
            $"Invalid params: {label} {trimmed}.",
            data,
            hint: Hint,
            path: fullPath,
            candidates: Candidates,
            innerException: InnerException);
    }

    public IcicleError ToInvalidScene()
    {
        var data = new JsonObject { ["path"] = Path };
        if (Candidates is { Count: > 0 }) data["candidates"] = JsonUtil.StringArray(Candidates);
        return new IcicleError(
            IcicleErrorCodes.InvalidScene,
            Message,
            data,
            hint: Hint,
            path: Path,
            candidates: Candidates,
            innerException: InnerException);
    }
}

/// <summary>
/// Bidirectional Component/Resource &lt;-&gt; JSON codec handling <see cref="Entity"/> &lt;-&gt; <c>SceneId</c>,
/// <see cref="AssetHandle"/> &lt;-&gt; <see cref="AssetReference"/> or inline JSON objects, field bounds
/// validation, shortest round-trip <c>f32</c> formatting, and chained <c>v -&gt; v+1</c> migrations.
/// </summary>
public static partial class ValueCodec
{
    [GeneratedRegex(@"^[A-Za-z0-9_.:/-]+$")]
    public static partial Regex SceneIdRegex();

    [GeneratedRegex(@"^~\d+$")]
    public static partial Regex TempSceneIdRegex();

    public static bool IsValidSceneId(string? id) =>
        id is not null && id.Length > 0 && SceneIdRegex().IsMatch(id);

    public static bool IsRestorable(ComponentDefinition c) =>
        !c.IsDerived && (!c.IsObject || c.Serializer is not null);

    public static bool RefersToEntities(FieldSchema f) =>
        f.IsEntity || (f.Element is not null && RefersToEntities(f.Element));

    public static bool ComponentRefersToEntities(ComponentDefinition c) =>
        !c.IsObject && c.Schema.Fields.Any(static sf => RefersToEntities(sf.Field));

    public static string? SceneIdOf(World world, Entity entity) =>
        world.Alive(entity) ? world.GetObject<string>(entity, CoreComponents.SceneId) : null;

    public static string? RefOf(World world, uint handle)
    {
        if (handle == 0u) return null;
        var assets = AssetStore.Of(world)
            ?? throw new InvalidOperationException("This World has no Assets, so it cannot resolve Asset Handles.");
        return assets.GetRef(handle);
    }

    public static HashSet<string> InlineKindIds(IRegistry registry)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in registry.GetEntries(AssetKindDefinition.Kind))
        {
            if (entry.Enabled && entry.Value.Inline is not null) set.Add(entry.Id);
        }
        return set;
    }

    /// <summary>Returns the shortest decimal <see cref="double"/> that rounds back to the same IEEE-754 <see cref="float"/>.</summary>
    public static double ShortestF32(float value)
    {
        if (!float.IsFinite(value) || value == 0f) return value; // preserves -0.0
        if (MathF.Abs(value) <= 16_777_216f && MathF.Truncate(value) == value) return value;
        Span<char> buf = stackalloc char[32];
        if (value.TryFormat(buf, out var written, default, CultureInfo.InvariantCulture) &&
            double.TryParse(buf[..written], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            (float)parsed == value)
        {
            return parsed;
        }
        return value;
    }

    /// <summary>Encodes a POD field value to <see cref="JsonNode"/>.</summary>
    public static JsonNode? EncodeField(
        World world,
        FieldSchema field,
        object value,
        Func<Entity, string, JsonNode?> entityRef,
        Func<uint, string, JsonNode?>? assetRef = null,
        string indexPath = "")
    {
        if (field.Element is not null)
        {
            var arr = new JsonArray();
            if (value is float[] numbers)
            {
                foreach (var number in numbers) arr.Add((JsonNode)JsonValue.Create(ShortestF32(number)));
                return arr;
            }
            var list = (System.Collections.IList)value;
            for (var i = 0; i < list.Count; i++)
            {
                arr.Add(EncodeField(world, field.Element, list[i]!, entityRef, assetRef, $"{indexPath}[{i}]"));
            }
            return arr;
        }
        if (field.IsEntity) return entityRef((Entity)value, indexPath);
        if (field.IsAsset)
        {
            var handle = (uint)value;
            if (handle == 0u) return null;
            return assetRef is not null
                ? assetRef(handle, indexPath)
                : JsonValue.Create(RefOf(world, handle));
        }
        if (field.LazyAssetKind is not null)
        {
            var s = value as string ?? string.Empty;
            if (s.Length > 0 && AssetStore.Of(world) is { } lazyAssets)
            {
                try { s = lazyAssets.CanonicalRef(s); }
                catch (ArgumentOutOfRangeException) { }
            }
            return JsonValue.Create(s);
        }
        return field.Kind switch
        {
            FieldKind.F32 => JsonValue.Create(ShortestF32((float)value)),
            FieldKind.F64 => JsonValue.Create((double)value),
            FieldKind.I32 => JsonValue.Create((int)value),
            FieldKind.U32 => JsonValue.Create((uint)value),
            FieldKind.Bool => JsonValue.Create((bool)value),
            FieldKind.Enum or FieldKind.FixedString => JsonValue.Create((string)value),
            _ => FieldSchema.ValueToJson(field, value),
        };
    }

    /// <summary>
    /// Encodes a full Component, Resource, or Message value to JSON (including default fields). An error of its
    /// serializer names <paramref name="entity"/>, the one that has it.
    /// </summary>
    public static JsonNode? EncodeComponent(World world, ComponentDefinition component, object? value, Func<Entity, JsonNode?> entityRef, Entity? entity = null)
    {
        if (component.IsObject)
            return EncodeObject(component.Serializer, value, component.Id, entity);
        if (component.IsTag)
            return new JsonObject();
        var record = value as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();
        return EncodePod(world, component.Schema, record, entityRef);
    }

    public static JsonNode? EncodeResource(World world, ResourceDefinition resource, object? value, Func<Entity, JsonNode?> entityRef)
    {
        if (resource.IsObject)
            return EncodeObject(resource.Serializer, value, resource.Id);
        var record = value as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();
        return EncodePod(world, resource.Schema, record, entityRef);
    }

    public static JsonObject EncodeMessage(World world, MessageDefinition message, IReadOnlyDictionary<string, object?> record, Func<Entity, JsonNode?> entityRef) =>
        EncodePod(world, message.Schema, record, entityRef);

    private static JsonObject EncodePod(World world, ComponentSchema schema, IReadOnlyDictionary<string, object?> record, Func<Entity, JsonNode?> entityRef)
    {
        var obj = new JsonObject();
        Func<Entity, string, JsonNode?> nameOf = (e, _) => entityRef(e);
        foreach (var sf in schema.Fields)
        {
            if (record.TryGetValue(sf.Name, out var fieldVal) && fieldVal is not null)
                obj[sf.Name] = EncodeField(world, sf.Field, fieldVal, nameOf);
        }
        return obj;
    }

    /// <summary>
    /// Encodes a Component or Resource for Scene persistence: omits non-entity fields holding their XOR-zero default,
    /// encodes entities via <paramref name="idOf"/>, and encodes anonymous assets via <c>kind.Inline</c>.
    /// </summary>
    public static JsonNode? EncodeSceneComponent(
        World world,
        ComponentDefinition component,
        object? value,
        string path,
        Func<Entity, string, JsonNode?> idOf)
    {
        if (component.IsObject)
            return EncodeObject(component.Serializer, value, path);
        return EncodeScenePod(world, component.Schema, value as IReadOnlyDictionary<string, object?>, path, idOf);
    }

    public static JsonNode? EncodeSceneResource(
        World world,
        ResourceDefinition resource,
        object? value,
        string path,
        Func<Entity, string, JsonNode?> idOf)
    {
        if (resource.IsObject)
            return EncodeObject(resource.Serializer, value, path);
        return EncodeScenePod(world, resource.Schema, value as IReadOnlyDictionary<string, object?>, path, idOf);
    }

    private static JsonObject EncodeScenePod(
        World world,
        ComponentSchema schema,
        IReadOnlyDictionary<string, object?>? record,
        string path,
        Func<Entity, string, JsonNode?> idOf)
    {
        JsonNode? AssetJson(uint handle, string at)
        {
            var assets = AssetStore.Of(world)
                ?? throw new InvalidOperationException("This World has no Assets, so it cannot resolve Asset Handles.");
            var info = assets.GetInfo(handle)
                ?? throw new SceneError(at, $"refers to unknown Asset handle {handle}");
            if (!info.Path.StartsWith('#')) return JsonValue.Create(info.Ref);
            var kind = assets.FindKind(info.Kind);
            var data = assets.GetData(handle);
            if (kind?.Inline is not null && data is not null)
                return kind.Inline(data, world.Registry);
            throw new SceneError(at, $"refers to the anonymous Asset \"{info.Ref}\", which a Scene cannot hold inline");
        }

        var obj = new JsonObject();
        if (record is null) return obj;
        foreach (var sf in schema.Fields)
        {
            if (!record.TryGetValue(sf.Name, out var fieldVal) || fieldVal is null) continue;
            var words = new uint[Math.Max(1, sf.Field.WordCount)];
            sf.Field.Write(words, 0, fieldVal);
            if (!RefersToEntities(sf.Field) && IsAllZero(words)) continue;
            var at = $"{path}.{sf.Name}";
            obj[sf.Name] = EncodeField(
                world,
                sf.Field,
                fieldVal,
                (e, idx) => idOf(e, at + idx),
                (h, idx) => AssetJson(h, at + idx));
        }
        return obj;
    }

    private static bool IsAllZero(uint[] words)
    {
        foreach (var w in words)
        {
            if (w != 0u) return false;
        }
        return true;
    }

    /// <summary>Produces a Scene JSON Schema for a Component or Resource (entities as string|null, inlineable assets allow object).</summary>
    public static JsonObject SceneValueSchema(ComponentSchema schema, bool isObject, IReadOnlySet<string> inlineKinds)
    {
        if (isObject) return new JsonObject();
        var props = new JsonObject();
        foreach (var sf in schema.Fields)
            props[sf.Name] = SceneFieldSchema(sf.Field, inlineKinds);
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["additionalProperties"] = false,
        };
    }

    private static JsonObject SceneFieldSchema(FieldSchema field, IReadOnlySet<string> inlineKinds)
    {
        if (field.IsEntity)
        {
            var t = new JsonArray();
            t.Add((JsonNode?)JsonValue.Create("string"));
            t.Add((JsonNode?)JsonValue.Create("null"));
            return new JsonObject { ["type"] = t };
        }
        if (field.Element is not null)
        {
            var copy = field.JsonSchema;
            copy["items"] = SceneFieldSchema(field.Element, inlineKinds);
            return copy;
        }
        if (field.AssetKind is not null && inlineKinds.Contains(field.AssetKind))
        {
            var branches = new JsonArray();
            branches.Add((JsonNode?)field.JsonSchema);
            branches.Add((JsonNode?)new JsonObject { ["type"] = "object" });
            return new JsonObject { ["anyOf"] = branches };
        }
        return field.JsonSchema;
    }

    /// <summary>
    /// Validates and decodes a JSON object against <paramref name="schema"/> (enforcing field names, enum members,
    /// array lengths, UTF-8 byte lengths, and <c>Bounds</c> minimum/maximum). Missing fields stay omitted.
    /// </summary>
    public static Dictionary<string, object?> DecodeFields(
        ComponentSchema schema,
        JsonNode? json,
        string path,
        Func<JsonNode?, string, object> entityOf,
        Func<JsonNode?, string, string, object>? assetOf = null,
        Func<string, string>? lazyAssetOf = null)
    {
        if (json is not JsonObject obj)
            throw new SceneError(path, "must be an object");

        var result = new Dictionary<string, object?>(obj.Count, StringComparer.Ordinal);
        foreach (var (name, raw) in obj)
        {
            var fieldPath = $"{path}.{name}";
            if (!schema.TryGetField(name, out var sf))
            {
                var fieldNames = schema.Fields.Select(static f => f.Name).ToArray();
                throw new SceneError(
                    fieldPath,
                    "is not a field",
                    RegistryRules.Closest(name, fieldNames),
                    fieldNames.Length > 0 ? $"Its fields are {string.Join(", ", fieldNames)}." : null);
            }
            result[name] = DecodeFieldValue(sf.Field, raw, fieldPath, entityOf, assetOf, lazyAssetOf);
        }
        return result;
    }

    /// <summary>
    /// What the serializer of an Object Component or Object Resource saves. Anything it throws is an error at
    /// <paramref name="path"/> and, when given, of <paramref name="entity"/>.
    /// </summary>
    internal static JsonNode? EncodeObject(IValueSerializer? serializer, object? value, string path, Entity? entity = null)
    {
        if (value is null) return null;
        try { return serializer?.Save(value); }
        catch (Exception ex) { throw new SceneError(entity is null ? path : $"{path} of {entity}", $"could not be saved: {ex.Message}", innerException: ex); }
    }

    /// <summary>
    /// The value of an Object Component or Object Resource. Anything its serializer throws is an error at
    /// <paramref name="path"/>, followed by the place the serializer names inside the value.
    /// </summary>
    internal static object DecodeObject(IValueSerializer serializer, JsonNode? json, string path)
    {
        string Within(string inner) => inner is "" or ['.' or '[', ..] ? path + inner : $"{path}.{inner}";
        try { return serializer.Load(json); }
        catch (SceneError ex) { throw new SceneError(Within(ex.Path), ex.Reason, ex.Candidates, ex.Hint, ex); }
        catch (IcicleError ex) when (ex.Reason is { } why) { throw new SceneError(Within(ex.Path!), why, hint: ex.Hint, innerException: ex); }
        catch (Exception ex) { throw new SceneError(path, $"could not be read: {ex.Message}", innerException: ex); }
    }

    // Scene plans defer Entity references as indices. Snippets and overrides already hold live Entities.
    internal static Dictionary<string, object?> MaterializeRecord(
        World world,
        ComponentSchema schema,
        Dictionary<string, object?> decoded,
        string path,
        Entity[]? spawned = null)
    {
        var final = new Dictionary<string, object?>(decoded.Count, StringComparer.Ordinal);
        foreach (var (fname, rawVal) in decoded)
        {
            if (rawVal is null) continue;
            var sf = schema.GetField(fname);
            final[fname] = FieldSchema.MapLeaves(sf.Field, rawVal, (lf, leaf) =>
            {
                if (lf.IsEntity && leaf is int idx)
                {
                    return idx >= 0 && spawned is not null ? spawned[idx] : Entity.None;
                }
                if (lf.AssetKind is { } ak)
                {
                    var node = ReferenceEquals(leaf, DBNull.Value) ? null : (JsonNode)leaf;
                    return ResolveAssetLeaf(world, node, $"{path}.{fname}", ak, allowInline: true);
                }
                return leaf;
            });
        }
        return final;
    }

    private static object DecodeFieldValue(
        FieldSchema field,
        JsonNode? raw,
        string at,
        Func<JsonNode?, string, object> entityOf,
        Func<JsonNode?, string, string, object>? assetOf,
        Func<string, string>? lazyAssetOf)
    {
        if (field.Element is not null)
        {
            if (raw is not JsonArray arr || arr.Count != field.ElementCount)
                throw new SceneError(at, $"must be an array of {field.ElementCount}");
            var elem = field.Element;
            if (field.Kind is FieldKind.Vector or FieldKind.Matrix && elem.Kind == FieldKind.F32)
            {
                var fa = new float[arr.Count];
                for (var i = 0; i < arr.Count; i++)
                    fa[i] = (float)DecodeNumber(elem, arr[i], at, i);
                return fa;
            }
            if (field.Kind == FieldKind.Vector && elem.Kind == FieldKind.I32)
            {
                var ia = new int[arr.Count];
                for (var i = 0; i < arr.Count; i++)
                    ia[i] = (int)(long)DecodeNumber(elem, arr[i], at, i);
                return ia;
            }
            if (field.Kind == FieldKind.Vector && elem.Kind == FieldKind.U32)
            {
                var ua = new uint[arr.Count];
                for (var i = 0; i < arr.Count; i++)
                    ua[i] = (uint)(long)DecodeNumber(elem, arr[i], at, i);
                return ua;
            }
            var items = new object[arr.Count];
            for (var i = 0; i < arr.Count; i++)
                items[i] = DecodeFieldValue(elem, arr[i], $"{at}[{i}]", entityOf, assetOf, lazyAssetOf);
            return items;
        }

        if (field.IsEntity) return entityOf(raw, at);

        if (field.LazyAssetKind is { } lazyKind)
        {
            if (raw is null || (JsonSchemaValidator.TryGetString(raw, out var emptyLazy) && emptyLazy.Length == 0))
                return string.Empty;
            if (!JsonSchemaValidator.TryGetString(raw, out var lazyStr))
                throw new SceneError(at, $"must be a \"{lazyKind}\" reference, not {JsonUtil.ToCompactJson(raw)}");
            string parsedKind;
            string parsedPath;
            try
            {
                (parsedKind, parsedPath) = AssetReference.Parse(lazyStr);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new SceneError(at, ex.Message);
            }
            if (!string.Equals(parsedKind, lazyKind, StringComparison.Ordinal))
                throw new SceneError(at, $"must be a \"{lazyKind}\" reference, not {JsonUtil.ToCompactJson(raw)}");
            var normalized = $"{parsedKind}:{parsedPath}";
            var canonical = lazyAssetOf is not null ? lazyAssetOf(normalized) : normalized;
            if (Encoding.UTF8.GetByteCount(canonical) > field.Size)
                throw new SceneError(at, $"must be a string of at most {field.Size} UTF-8 bytes");
            return canonical;
        }

        if (field.AssetKind is { } assetKind && assetOf is not null)
        {
            if (raw is null || (JsonSchemaValidator.TryGetString(raw, out var emptyStr) && emptyStr.Length == 0))
                return assetOf(null, at, assetKind);
            if (JsonSchemaValidator.TryGetString(raw, out var refStr))
            {
                var colon = refStr.IndexOf(':');
                if (colon <= 0 || !string.Equals(refStr[..colon], assetKind, StringComparison.Ordinal))
                    throw new SceneError(at, $"must be a \"{assetKind}\" reference, not {JsonUtil.ToCompactJson(raw)}");
                return assetOf(raw, at, assetKind);
            }
            if (raw is JsonObject)
                return assetOf(raw, at, assetKind);
            throw new SceneError(at, $"must be a \"{assetKind}\" reference, not {JsonUtil.ToCompactJson(raw)}");
        }

        if (field.EnumNames is { } enumNames)
        {
            if (JsonSchemaValidator.TryGetString(raw, out var ev) && enumNames.Contains(ev, StringComparer.Ordinal))
                return ev;
            var actual = raw is null ? "null" : JsonUtil.ToCompactJson(raw);
            throw new SceneError(
                at,
                $"must be one of {string.Join(", ", enumNames)}",
                RegistryRules.Closest(actual.Trim('"'), enumNames),
                $"Its values are {string.Join(", ", enumNames)}.");
        }

        if (field.Kind == FieldKind.FixedString)
        {
            if (!JsonSchemaValidator.TryGetString(raw, out var str) || Encoding.UTF8.GetByteCount(str) > field.Size)
                throw new SceneError(at, $"must be a string of at most {field.Size} UTF-8 bytes");
            return str;
        }

        if (field.Kind == FieldKind.Bool)
        {
            if (raw is JsonValue bv && bv.TryGetValue<bool>(out var b))
                return b;
            throw new SceneError(at, "must be a boolean");
        }

        var number = DecodeNumber(field, raw, at);
        return field.Kind switch
        {
            FieldKind.I32 => (int)(long)number,
            FieldKind.U32 or FieldKind.Asset => (uint)(long)number,
            FieldKind.F64 => number,
            _ => (object)(float)number,
        };
    }

    // The elements of a vector or matrix share the path of their field: only one that is wrong costs a path of its own.
    private static double DecodeNumber(FieldSchema field, JsonNode? raw, string path, int index = -1)
    {
        string At() => index < 0 ? path : $"{path}[{index}]";
        var hasMin = field.Minimum.HasValue;
        var hasMax = field.Maximum.HasValue;
        var min = field.Minimum.GetValueOrDefault();
        var max = field.Maximum.GetValueOrDefault();

        if (field.Kind is FieldKind.I32 or FieldKind.U32 or FieldKind.Asset)
        {
            if (!JsonSchemaValidator.IsInteger(raw) || !JsonSchemaValidator.TryGetDouble(raw, out var iv) ||
                (hasMin && iv < min) || (hasMax && iv > max))
            {
                throw new SceneError(
                    At(),
                    "must be an integer in range",
                    hint: hasMin && hasMax ? $"It is an integer from {(long)min} to {(long)max}." : null);
            }
            return iv;
        }

        // F32 / F64
        if (!JsonSchemaValidator.TryGetDouble(raw, out var fv))
            throw new SceneError(At(), "must be a number");
        if ((hasMin && fv < min) || (hasMax && fv > max))
        {
            if (!hasMin)
                throw new SceneError(At(), $"must be at most {max.ToString(CultureInfo.InvariantCulture)}");
            if (!hasMax)
                throw new SceneError(At(), $"must be at least {min.ToString(CultureInfo.InvariantCulture)}");
            throw new SceneError(
                At(),
                $"must be a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}");
        }
        return fv;
    }

    /// <summary>Validates a version map against the state Components of <paramref name="registry"/>, ensuring every chained <c>v -&gt; v+1</c> migration exists.</summary>
    public static Dictionary<string, (ComponentDefinition Component, int Version)> ValidateComponentVersions(
        JsonNode? table,
        string path,
        IRegistry registry)
    {
        var found = new Dictionary<string, (ComponentDefinition, int)>(StringComparer.Ordinal);
        if (table is not JsonObject obj) return found;
        var byId = WorldHasher.GetCoverage(registry).Components.Where(static c => !ReferenceEquals(c, CoreComponents.SceneId))
            .ToDictionary(static c => c.Id, StringComparer.Ordinal);
        foreach (var (id, verNode) in obj)
        {
            if (!byId.TryGetValue(id, out var c))
                throw SceneError.NotRegistered(path, [.. obj.Select(static entry => entry.Key).Where(key => !byId.ContainsKey(key))], registry, byId.Keys);
            if (!JsonSchemaValidator.TryGetInt64(verNode, out var ver) || ver < 1 || ver > c.Version)
                throw new SceneError($"{path}.{id}", $"must be a version from 1 to {c.Version}");
            for (var v = (int)ver; v < c.Version; v++)
            {
                if (!c.Migrations.ContainsKey(v))
                    throw new SceneError($"{path}.{id}", $"has no migration from version {v}");
            }
            found[id] = (c, (int)ver);
        }
        return found;
    }

    public static Dictionary<string, (ResourceDefinition Resource, int Version)> ValidateResourceVersions(
        JsonNode? table,
        string path,
        IRegistry registry)
    {
        var found = new Dictionary<string, (ResourceDefinition, int)>(StringComparer.Ordinal);
        if (table is not JsonObject obj) return found;
        var byId = WorldHasher.GetCoverage(registry).Resources.ToDictionary(static r => r.Id, StringComparer.Ordinal);
        foreach (var (id, verNode) in obj)
        {
            if (!byId.TryGetValue(id, out var r))
                throw SceneError.NotRegistered(path, [.. obj.Select(static entry => entry.Key).Where(key => !byId.ContainsKey(key))], registry, byId.Keys);
            if (!JsonSchemaValidator.TryGetInt64(verNode, out var ver) || ver < 1 || ver > r.Version)
                throw new SceneError($"{path}.{id}", $"must be a version from 1 to {r.Version}");
            for (var v = (int)ver; v < r.Version; v++)
            {
                if (!r.Migrations.ContainsKey(v))
                    throw new SceneError($"{path}.{id}", $"has no migration from version {v}");
            }
            found[id] = (r, (int)ver);
        }
        return found;
    }

    public static JsonNode? Migrate(int fromVersion, int toVersion, IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>> migrations, JsonNode? json)
    {
        var cur = json?.DeepClone();
        for (var v = fromVersion; v < toVersion; v++)
        {
            cur = migrations[v](cur);
        }
        return cur;
    }

    public static HashSet<ComponentDefinition> RequiredBy(ComponentDefinition component)
    {
        var result = new HashSet<ComponentDefinition>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<ComponentDefinition>(component.Requires);
        while (stack.Count > 0)
        {
            var r = stack.Pop();
            if (result.Add(r))
            {
                foreach (var next in r.Requires) stack.Push(next);
            }
        }
        return result;
    }

    public static bool IsSceneInstance(World world, Entity entity) =>
        world.TryLocate(entity, out var arch, out _, out _) && arch.HasSceneInstance;

    /// <summary>Whether <paramref name="entity"/> is a descendant of an entity carrying a <c>sceneInstance</c> component.</summary>
    public static bool IsInsideSceneInstance(World world, Entity entity)
    {
        var parent = TryGetParent(world, entity);
        while (parent.HasValue && world.Alive(parent.Value))
        {
            if (IsSceneInstance(world, parent.Value)) return true;
            parent = TryGetParent(world, parent.Value);
        }
        return false;
    }

    /// <summary>What <paramref name="entity"/> is a child of, or null.</summary>
    internal static Entity? TryGetParent(World world, Entity entity)
    {
        if (!world.Alive(entity)) return null;
        var rec = world.Get(entity, CoreComponents.ChildOf);
        return rec is not null && rec.TryGetValue("parent", out var raw) && raw is Entity p ? p : null;
    }

    /// <summary>Collects <paramref name="root"/> and its owned descendants in BFS order, stopping at Scene Instance subtrees.</summary>
    public static List<Entity> CollectOwnedSubtree(World world, Entity root)
    {
        var list = new List<Entity> { root };
        for (var i = 0; i < list.Count; i++)
        {
            var e = list[i];
            if (!IsSceneInstance(world, e))
            {
                foreach (var child in world.Children(e)) list.Add(child);
            }
        }
        return list;
    }

    /// <summary>Inspection input accepting an Entity handle or a Scene Id.</summary>
    public static JsonObject EntityRefSchema => new()
    {
        ["anyOf"] = new JsonArray(
            new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            new JsonObject { ["type"] = "string" }),
    };

    /// <summary>Encodes an <see cref="Entity"/> handle as a JSON number when &lt;= 2^53 - 1, or as an exact decimal string above that.</summary>
    public static JsonValue EncodeEntityId(Entity entity) =>
        entity.Raw <= Entity.MaxSafeJsonInteger
            ? JsonValue.Create(entity.Raw)
            : JsonValue.Create(entity.Raw.ToString(CultureInfo.InvariantCulture));

    /// <summary>Decodes a non-temporary <see cref="Entity"/> handle from either an exact JSON integer or a decimal string.</summary>
    public static bool TryDecodeEntityId(JsonNode? raw, out Entity entity)
    {
        if (JsonSchemaValidator.TryGetInt64(raw, out var id) && id >= 0)
        {
            entity = new Entity((ulong)id);
            return true;
        }
        if (JsonSchemaValidator.TryGetString(raw, out var s) &&
            ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
            parsed <= (ulong)long.MaxValue)
        {
            entity = new Entity(parsed);
            return true;
        }
        entity = default;
        return false;
    }

    /// <summary>Resolves an Entity reference (numeric raw handle, decimal string handle, or SceneId string) against <paramref name="world"/>.</summary>
    /// <summary>The live Entity that <paramref name="raw"/>, a Scene Id or an Entity id, names; null when there is none.</summary>
    public static Entity? FindEntity(World world, JsonNode? raw)
    {
        long id;
        if (JsonSchemaValidator.TryGetString(raw, out var sid))
        {
            if (world.FindBySceneId(sid) is { } found && world.Alive(found)) return found;
            if (!long.TryParse(sid, NumberStyles.None, CultureInfo.InvariantCulture, out id)) return null;
        }
        else if (!JsonSchemaValidator.TryGetInt64(raw, out id) || id < 0)
        {
            return null;
        }
        var e = new Entity((ulong)id);
        return world.Alive(e) ? e : null;
    }

    public static Entity ResolveEntity(World world, JsonNode? raw, string path)
    {
        if (FindEntity(world, raw) is { } found) return found;
        if (JsonSchemaValidator.TryGetString(raw, out var sid))
        {
            throw new IcicleError(
                IcicleErrorCodes.NoEntity,
                $"There is no Entity with Scene Id \"{sid}\".",
                new JsonObject { ["path"] = path, ["candidates"] = JsonUtil.StringArray(RegistryRules.Closest(sid, world.SceneIdKeys)) },
                path: path);
        }
        if (JsonSchemaValidator.TryGetInt64(raw, out var id) && id >= 0)
        {
            throw new IcicleError(
                IcicleErrorCodes.NoEntity,
                $"Entity {id} is not alive.",
                new JsonObject { ["path"] = path },
                path: path);
        }
        throw IcicleError.InvalidParams(path, "must be a live Entity id or Scene Id");
    }

    /// <summary>Resolves a JSON Asset leaf (null/empty, reference string, or inline JSON object) into a runtime handle.</summary>
    internal static uint ResolveAssetLeaf(World world, JsonNode? raw, string path, string expectedKind, bool allowInline)
    {
        if (raw is null) return 0u;
        if (JsonSchemaValidator.TryGetString(raw, out var s))
        {
            if (s.Length == 0) return 0u;
            var assets = AssetStore.Of(world)
                ?? throw new SceneError(path, "cannot resolve Asset references without an AssetStore");
            try
            {
                return assets.Load(s);
            }
            catch (Exception ex)
            {
                throw new SceneError(path, ex.Message);
            }
        }
        if (raw is JsonObject inlineObj)
        {
            if (!allowInline)
                throw new SceneError(path, $"inline Asset object is not allowed here for \"{expectedKind}\"");
            var assets = AssetStore.Of(world)
                ?? throw new SceneError(path, "cannot load inline Asset without an AssetStore");
            try
            {
                var pre = SceneCodec.GetPredecodedInlineAsset(inlineObj);
                return pre ?? assets.LoadInline(expectedKind, inlineObj);
            }
            catch (Exception ex)
            {
                throw new SceneError(path, ex.Message);
            }
        }
        throw new SceneError(path, $"must be a \"{expectedKind}\" reference");
    }

    /// <summary>Validates an Asset leaf without mutating <see cref="AssetStore"/> (two-phase load safety).</summary>
    internal static void ValidateAssetLeaf(World world, JsonNode? raw, string path, string expectedKind, bool allowInline)
    {
        if (raw is null) return;
        if (JsonSchemaValidator.TryGetString(raw, out var s))
        {
            if (s.Length == 0) return;
            try
            {
                var (k, _) = AssetReference.Parse(s);
                if (!string.Equals(k, expectedKind, StringComparison.Ordinal))
                    throw new SceneError(path, $"must be a \"{expectedKind}\" reference, not \"{s}\"");
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new SceneError(path, ex.Message);
            }
            if (AssetStore.Of(world) is null)
                throw new SceneError(path, "cannot resolve Asset references without an AssetStore");
            return;
        }
        if (raw is JsonObject inlineObj)
        {
            if (!allowInline)
                throw new SceneError(path, $"inline Asset object is not allowed here for \"{expectedKind}\"");
            var assets = AssetStore.Of(world)
                ?? throw new SceneError(path, "cannot load inline Asset without an AssetStore");
            try
            {
                if (SceneCodec.GetPredecodedInlineAsset(inlineObj) is null)
                    _ = assets.DecodeInline(expectedKind, inlineObj);
            }
            catch (Exception ex)
            {
                throw new SceneError(path, ex.Message);
            }
            return;
        }
        throw new SceneError(path, $"must be a \"{expectedKind}\" reference");
    }
}
