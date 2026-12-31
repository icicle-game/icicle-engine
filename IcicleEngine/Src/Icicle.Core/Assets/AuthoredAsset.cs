using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Authored TOML with the same validation during load, preview and save.</summary>
internal static class AuthoredAsset
{
    public static int Int(JsonNode? node) =>
        JsonSchemaValidator.TryGetInt64(node, out var n) && n is >= int.MinValue and <= int.MaxValue
            ? (int)n : throw new FormatException("Expected a 32-bit integer.");

    public static float Float(JsonNode? node) =>
        JsonSchemaValidator.TryGetDouble(node, out var n) && float.IsFinite((float)n)
            ? (float)n : throw new FormatException("Expected a finite number.");

    public static AssetKindDefinition Define<T>(string kind, string extension, AssetLook look,
        Func<JsonObject, T> parse, Func<T, JsonObject> encode,
        Action<T, AssetContext>? resolve = null, Func<T, IEnumerable<string>>? dependencies = null, TomlEmitSchema? layout = null,
        Func<T, JsonObject, T>? patch = null, Func<T, JsonNode?>? describe = null) where T : class =>
        AssetKindDefinition.DefineSync<T>(kind, (bytes, ctx) =>
        {
            var value = parse(TomlCodec.Parse(AssetId.WithoutAssetId(Encoding.UTF8.GetString(bytes))));
            resolve?.Invoke(value, ctx);
            return value;
        }, [extension], look: look, describe: describe ?? encode, dependencies: dependencies,
            author: (json, _) => Encoding.UTF8.GetBytes(TomlCodec.Emit(encode(parse(
                json as JsonObject ?? throw new FormatException($"Expected a {kind} object."))), layout)), patch: patch);
}
