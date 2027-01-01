using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Metadata for a customer assembly packaged inside an <c>.icpak</c> content pack.</summary>
public sealed record ContentAssemblyEntry(string Sha256, long Bytes);

/// <summary>Entry point inside a split-mode customer assembly implementing <see cref="IPlugin"/>.</summary>
public sealed record ContentGameEntry(string Assembly, string Type, string Member);

/// <summary>How a published Game finds its Content Packs.</summary>
public enum ContentPackLookup
{
    /// <summary>It opens all that are in <c>content/</c>.</summary>
    Folder,
    /// <summary>It opens those that <c>content/packs.json</c> lists.</summary>
    Listed,
    /// <summary>It opens the one it was built with.</summary>
    Own,
}

/// <summary>What a base Content Pack says of the release it comes with, for a patch to know what that can take.</summary>
/// <param name="Plugins">The <c>[plugins]</c> of the Project Manifest that the Game was built with.</param>
/// <param name="Engine">The version of the engine in the program.</param>
/// <param name="CodeInPacks">Whether the code of the Game comes from the packs; else it is compiled into the program.</param>
/// <param name="Fonts">Whether the program has the built-in fonts.</param>
public sealed record ContentRelease(JsonObject Plugins, string Engine, bool CodeInPacks, bool Fonts, ContentPackLookup Packs)
{
    internal JsonObject ToJson() => new()
    {
        ["plugins"] = Plugins.DeepClone(),
        ["engine"] = Engine,
        ["codeInPacks"] = CodeInPacks,
        ["fonts"] = Fonts,
        ["packs"] = Packs.ToString().ToLowerInvariant(),
    };

    internal static ContentRelease Read(JsonNode node)
    {
        static FormatException Invalid(string path, string why) => new($"Invalid \"release\" field in content pack TOC: {path} {why}.");
        var fields = new JsonFields(node as JsonObject ?? throw Invalid("it", "must be an object"), error: Invalid);
        var plugins = (JsonObject)fields.Object("plugins").Given.DeepClone();
        if (plugins.Any(static table => table.Value is not JsonObject)) throw Invalid("plugins", "must hold objects");
        return new(plugins, fields.String("engine"), fields.Bool("codeInPacks"), fields.Bool("fonts"),
            fields.Parsed("packs", static text => Enum.Parse<ContentPackLookup>(text, ignoreCase: true)));
    }
}

/// <summary>Merged in-memory/JSON index view projected from mounted <c>.icpak</c> content pack TOCs (<c>format = "icicle.assetManifest@1"</c>).</summary>
public sealed partial record AssetManifest(
    string Format,
    IReadOnlyDictionary<string, string> Assets,
    IReadOnlyDictionary<string, string> Ids,
    string? Game = null,
    IReadOnlyDictionary<string, string>? Chunks = null,
    IReadOnlyDictionary<string, ContentAssemblyEntry>? Assemblies = null,
    ContentGameEntry? GameEntry = null,
    IReadOnlyList<string>? Deleted = null,
    ContentRelease? Release = null)
{
    public const string CurrentFormat = "icicle.assetManifest@1";
    public const string ContentDirName = "content";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\.dll\z", RegexOptions.CultureInvariant)]
    private static partial Regex AssemblyFileRegex();

    public static bool IsSafeAssemblyName(string? name) =>
        !string.IsNullOrEmpty(name) &&
        !name.Contains("..", StringComparison.Ordinal) &&
        AssemblyFileRegex().IsMatch(name);

    public static bool IsValidSha256Hex(string? value)
    {
        if (value is null || value.Length != 64) return false;
        for (var i = 0; i < 64; i++)
        {
            var c = value[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject { ["format"] = Format };
        if (Game is not null) obj["game"] = Game;
        var aObj = new JsonObject();
        foreach (var (k, v) in Assets.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) aObj[k] = v;
        obj["assets"] = aObj;
        var iObj = new JsonObject();
        foreach (var (k, v) in Ids.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) iObj[k] = v;
        obj["ids"] = iObj;
        if (Chunks is { Count: > 0 })
        {
            var cObj = new JsonObject();
            foreach (var (k, v) in Chunks.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) cObj[k] = v;
            obj["chunks"] = cObj;
        }
        if (Assemblies is { Count: > 0 })
        {
            var mObj = new JsonObject();
            foreach (var (k, v) in Assemblies.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                mObj[k] = new JsonObject
                {
                    ["sha256"] = v.Sha256.ToLowerInvariant(),
                    ["bytes"] = v.Bytes,
                };
            }
            obj["assemblies"] = mObj;
        }
        if (GameEntry is not null)
        {
            obj["gameEntry"] = new JsonObject
            {
                ["assembly"] = GameEntry.Assembly,
                ["type"] = GameEntry.Type,
                ["member"] = GameEntry.Member,
            };
        }
        if (Deleted is { Count: > 0 })
            obj["deleted"] = JsonUtil.StringArray(Deleted.OrderBy(static s => s, StringComparer.Ordinal));
        if (Release is not null)
            obj["release"] = Release.ToJson();
        return obj;
    }

    public string ToJsonString() => JsonUtil.ToCompactJson(ToJson());

    internal static ContentGameEntry ReadGameEntry(JsonObject obj)
    {
        if (!JsonSchemaValidator.TryGetString(obj["assembly"], out var asm) ||
            !IsSafeAssemblyName(asm) ||
            !JsonSchemaValidator.TryGetString(obj["type"], out var typeName) ||
            string.IsNullOrWhiteSpace(typeName) ||
            typeName.Any(char.IsWhiteSpace) ||
            !JsonSchemaValidator.TryGetString(obj["member"], out var member) ||
            string.IsNullOrWhiteSpace(member) ||
            member.Any(char.IsWhiteSpace))
        {
            throw new FormatException("Invalid gameEntry in content pack TOC.");
        }
        return new ContentGameEntry(asm, typeName, member);
    }

    internal static string[] ReadDeleted(JsonArray arr)
    {
        var list = new List<string>(arr.Count);
        foreach (var node in arr)
        {
            if (!JsonSchemaValidator.TryGetString(node, out var item) ||
                (!IsSafeAssemblyName(item) && !IsSafeManifestPath(item, allowSubAsset: true)))
            {
                throw new FormatException("Invalid deleted entry in content pack TOC.");
            }
            list.Add(item);
        }
        return [.. list];
    }

    internal static bool IsSafeManifestPath(string path, bool allowSubAsset) =>
        AssetPath.TryNormalize(path, out var canonical) &&
        (allowSubAsset || !canonical.Contains('#', StringComparison.Ordinal));

    public static bool IsDeletedKey(IReadOnlySet<string>? deleted, string key)
    {
        if (deleted is null) return false;
        if (deleted.Contains(key)) return true;
        var sep = key.IndexOf('#');
        return sep > 0 && deleted.Contains(key[..sep]);
    }
}

/// <summary>Byte slice of a deduplicated content payload inside an <c>.icpak</c> file (<see cref="Offset"/> is 0-based relative to <see cref="ContentPackHeader.PayloadOffset"/>).</summary>
public readonly record struct ContentPackSlice(long Offset, long Length);

/// <summary>Parsed 40-byte fixed little-endian <c>.icpak</c> header.</summary>
public sealed record ContentPackHeader(
    long BuildTimestamp,
    long PayloadLength,
    int TocLength,
    uint Flags,
    uint HeaderCrc32,
    uint FileCrc32)
{
    public long PayloadOffset => checked((long)ContentPack.HeaderSize + TocLength);
    public long TotalLength => checked(PayloadOffset + PayloadLength);
}

/// <summary>Parsed self-describing asset table (<c>icicle.contentPack@3</c>) stored immediately after the 40-byte <c>.icpak</c> header.</summary>
public sealed record ContentPackToc(
    string Format,
    long BuildTimestamp,
    IReadOnlyDictionary<string, ContentPackSlice> Entries,
    IReadOnlyDictionary<string, string> Assets,
    IReadOnlyDictionary<string, string> Ids,
    string? Game = null,
    IReadOnlyDictionary<string, string>? Chunks = null,
    IReadOnlyDictionary<string, string>? Assemblies = null,
    ContentGameEntry? GameEntry = null,
    IReadOnlyList<string>? Deleted = null,
    ContentRelease? Release = null,
    string? Code = null)
{
    public const string CurrentFormat = "icicle.contentPack@3";

    public static ContentPackToc Parse(string text, long? payloadLength = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        JsonObject root;
        try
        {
            root = JsonNode.Parse(text) as JsonObject
                ?? throw new FormatException($"Content pack TOC is not \"{CurrentFormat}\".");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid JSON in content pack TOC: {ex.Message}", ex);
        }

        if (!JsonSchemaValidator.TryGetString(root["format"], out var format) ||
            format != CurrentFormat ||
            root["buildTimestamp"] is not JsonValue tsNode ||
            tsNode.GetValueKind() != JsonValueKind.Number ||
            !tsNode.TryGetValue<long>(out var buildTimestamp) ||
            buildTimestamp <= 0 ||
            root["entries"] is not JsonObject entriesObj ||
            root["assets"] is not JsonObject assetsObj ||
            root["ids"] is not JsonObject idsObj)
        {
            throw new FormatException($"Content pack TOC is not a valid \"{CurrentFormat}\".");
        }

        var entries = ReadEntries(entriesObj, payloadLength);
        var assets = ReadHashMap(assetsObj, entries, allowSubAsset: true, label: "assets");
        var ids = ReadIdsMap(idsObj);

        string? game = null;
        if (root["game"] is { } gameNode)
        {
            if (!JsonSchemaValidator.TryGetString(gameNode, out var g) || !AssetManifest.IsSafeManifestPath(g, allowSubAsset: false))
                throw new FormatException("Invalid \"game\" field in content pack TOC.");
            game = g;
        }

        Dictionary<string, string>? chunks = null;
        if (root["chunks"] is { } chunksNode)
        {
            if (chunksNode is not JsonObject chunksObj)
                throw new FormatException("Invalid \"chunks\" field in content pack TOC (expected object).");
            chunks = ReadHashMap(chunksObj, entries, allowSubAsset: true, label: "chunks");
        }

        Dictionary<string, string>? assemblies = null;
        if (root["assemblies"] is { } asmNode)
        {
            if (asmNode is not JsonObject asmObj)
                throw new FormatException("Invalid \"assemblies\" field in content pack TOC (expected object).");
            assemblies = ReadAssembliesMap(asmObj, entries);
        }

        ContentGameEntry? gameEntry = null;
        if (root["gameEntry"] is { } geNode)
        {
            if (geNode is not JsonObject geObj)
                throw new FormatException("Invalid \"gameEntry\" field in content pack TOC (expected object).");
            gameEntry = AssetManifest.ReadGameEntry(geObj);
        }

        string[]? deleted = null;
        if (root["deleted"] is { } delNode)
        {
            if (delNode is not JsonArray delArr)
                throw new FormatException("Invalid \"deleted\" field in content pack TOC (expected array).");
            deleted = AssetManifest.ReadDeleted(delArr);
        }

        var release = root["release"] is { } releaseNode ? ContentRelease.Read(releaseNode) : null;

        string? code = null;
        if (root["code"] is { } codeNode && (!JsonSchemaValidator.TryGetString(codeNode, out code) || !AssetManifest.IsValidSha256Hex(code)))
            throw new FormatException("Invalid \"code\" field in content pack TOC (expected a SHA-256).");

        return new ContentPackToc(
            format,
            buildTimestamp,
            entries,
            assets,
            ids,
            game,
            chunks,
            assemblies,
            gameEntry,
            deleted,
            release,
            code);
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["format"] = Format,
            ["buildTimestamp"] = BuildTimestamp,
        };
        if (Game is not null) obj["game"] = Game;

        var eObj = new JsonObject();
        foreach (var (k, v) in Entries.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            eObj[k.ToLowerInvariant()] = new JsonObject
            {
                ["offset"] = v.Offset,
                ["length"] = v.Length,
            };
        }
        obj["entries"] = eObj;

        var aObj = new JsonObject();
        foreach (var (k, v) in Assets.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            aObj[k] = v.ToLowerInvariant();
        obj["assets"] = aObj;

        var iObj = new JsonObject();
        foreach (var (k, v) in Ids.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            iObj[k] = v;
        obj["ids"] = iObj;

        if (Chunks is { Count: > 0 })
        {
            var cObj = new JsonObject();
            foreach (var (k, v) in Chunks.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                cObj[k] = v.ToLowerInvariant();
            obj["chunks"] = cObj;
        }
        if (Assemblies is { Count: > 0 })
        {
            var mObj = new JsonObject();
            foreach (var (k, v) in Assemblies.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                mObj[k] = v.ToLowerInvariant();
            obj["assemblies"] = mObj;
        }
        if (GameEntry is not null)
        {
            obj["gameEntry"] = new JsonObject
            {
                ["assembly"] = GameEntry.Assembly,
                ["type"] = GameEntry.Type,
                ["member"] = GameEntry.Member,
            };
        }
        if (Deleted is { Count: > 0 })
            obj["deleted"] = JsonUtil.StringArray(Deleted.OrderBy(static s => s, StringComparer.Ordinal));
        if (Release is not null)
            obj["release"] = Release.ToJson();
        if (Code is not null)
            obj["code"] = Code;

        return obj;
    }

    public string ToJsonString() => JsonUtil.ToCompactJson(ToJson());

    private static Dictionary<string, ContentPackSlice> ReadEntries(JsonObject obj, long? payloadLength)
    {
        var map = new Dictionary<string, ContentPackSlice>(obj.Count, StringComparer.Ordinal);
        foreach (var (k, v) in obj)
        {
            if (!AssetManifest.IsValidSha256Hex(k))
                throw new FormatException($"Invalid entry SHA-256 key \"{k}\" in content pack TOC.");
            var lower = k.ToLowerInvariant();
            if (v is not JsonObject item ||
                item["offset"] is not JsonValue ov || !ov.TryGetValue<long>(out var offset) ||
                item["length"] is not JsonValue lv || !lv.TryGetValue<long>(out var length) ||
                offset < 0 ||
                length < 0)
            {
                throw new FormatException($"Invalid slice entry \"{k}\" in content pack TOC.");
            }
            long sliceEnd;
            try { sliceEnd = checked(offset + length); }
            catch (OverflowException ex) { throw new FormatException($"Slice overflow for entry \"{k}\".", ex); }
            if (payloadLength is { } end && sliceEnd > end)
                throw new FormatException($"Slice for entry \"{k}\" extends past payload length ({sliceEnd} > {end}).");
            if (!map.TryAdd(lower, new ContentPackSlice(offset, length)))
                throw new FormatException($"Duplicate entry key \"{lower}\" in content pack TOC.");
        }
        return map;
    }

    private static Dictionary<string, string> ReadHashMap(
        JsonObject obj,
        Dictionary<string, ContentPackSlice> entries,
        bool allowSubAsset,
        string label)
    {
        var map = new Dictionary<string, string>(obj.Count, StringComparer.Ordinal);
        foreach (var (k, v) in obj)
        {
            if (!AssetManifest.IsSafeManifestPath(k, allowSubAsset))
                throw new FormatException($"Invalid path \"{k}\" in content pack \"{label}\".");
            if (!JsonSchemaValidator.TryGetString(v, out var sha) || !AssetManifest.IsValidSha256Hex(sha))
                throw new FormatException($"Invalid SHA-256 reference for \"{k}\" in content pack \"{label}\".");
            var lower = sha.ToLowerInvariant();
            if (!entries.ContainsKey(lower))
                throw new FormatException($"Content pack \"{label}\" references missing entry \"{lower}\".");
            map[k] = lower;
        }
        return map;
    }

    private static Dictionary<string, string> ReadIdsMap(JsonObject obj)
    {
        var map = new Dictionary<string, string>(obj.Count, StringComparer.Ordinal);
        foreach (var (k, v) in obj)
        {
            if (!AssetManifest.IsSafeManifestPath(k, allowSubAsset: true))
                throw new FormatException($"Invalid asset path \"{k}\" in content pack \"ids\".");
            if (!JsonSchemaValidator.TryGetString(v, out var id) || id.Length == 0)
                throw new FormatException($"Invalid Asset Id for \"{k}\" in content pack \"ids\".");
            map[k] = id;
        }
        return map;
    }

    private static Dictionary<string, string> ReadAssembliesMap(
        JsonObject obj,
        Dictionary<string, ContentPackSlice> entries)
    {
        var map = new Dictionary<string, string>(obj.Count, StringComparer.Ordinal);
        foreach (var (k, v) in obj)
        {
            if (!AssetManifest.IsSafeAssemblyName(k))
                throw new FormatException($"Invalid assembly name \"{k}\" in content pack TOC.");
            if (!JsonSchemaValidator.TryGetString(v, out var sha) || !AssetManifest.IsValidSha256Hex(sha))
                throw new FormatException($"Invalid SHA-256 for assembly \"{k}\" in content pack TOC.");
            var lower = sha.ToLowerInvariant();
            if (!entries.TryGetValue(lower, out var slice) || slice.Length <= 0)
                throw new FormatException($"Assembly \"{k}\" references missing or empty entry \"{lower}\".");
            map[k] = lower;
        }
        return map;
    }
}

/// <summary>Inputs for writing a deterministic, self-describing <c>.icpak</c> content pack.</summary>
public sealed record ContentPackWriteRequest
{
    /// <summary>Positive 64-bit integer build timestamp (e.g. UTC Unix epoch milliseconds).</summary>
    public required long BuildTimestamp { get; init; }
    public required IReadOnlyDictionary<string, byte[]> Assets { get; init; }
    public IReadOnlyDictionary<string, string>? Ids { get; init; }
    public IReadOnlyDictionary<string, byte[]>? Chunks { get; init; }
    public IReadOnlyDictionary<string, byte[]>? Assemblies { get; init; }
    public string? Game { get; init; }
    public ContentGameEntry? GameEntry { get; init; }
    public IReadOnlyList<string>? Deleted { get; init; }

    /// <summary>The release that this is the base pack of; <see langword="null"/> for a patch.</summary>
    public ContentRelease? Release { get; init; }

    /// <summary>The SHA-256 of what the code of a Game for several players is built from, when it comes with this pack; <see langword="null"/> for any other Game.</summary>
    public string? Code { get; init; }
}

/// <summary>Binary reader/writer and CRC-32 verifier for immutable <c>.icpak</c> content packs with front-loaded asset lists.</summary>
public static partial class ContentPack
{
    public const string FileExtension = ".icpak";
    public const string IndexFileName = "packs.json";
    public const string IndexFormat = "icicle.packIndex@1";
    public const int HeaderSize = 40;
    public const int MaxTocBytes = 64 * 1024 * 1024;

    private const int FixedPrefixSize = 32;
    private const int FileCrcOffset = 36;
    private static ReadOnlySpan<byte> Magic => "ICPAK\0\0\x02"u8;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Returns the current UTC Unix epoch timestamp in milliseconds as a positive 64-bit integer.</summary>
    public static long CurrentBuildTimestamp() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Strictly parses a positive base-10 64-bit integer build timestamp (no whitespace, sign, or decimals).</summary>
    public static bool TryParseBuildTimestamp(string? text, out long timestamp)
    {
        timestamp = 0;
        return !string.IsNullOrEmpty(text) &&
               long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out timestamp) &&
               timestamp > 0;
    }

    public static long ParseBuildTimestamp(string text) =>
        TryParseBuildTimestamp(text, out var ts)
            ? ts
            : throw new FormatException($"Invalid 64-bit build timestamp \"{text}\" (expected positive Int64 integer).");

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\.icpak\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafePackFileNameRegex();

    public static bool IsSafePackFileName(string? name) =>
        !string.IsNullOrEmpty(name) &&
        !name.Contains("..", StringComparison.Ordinal) &&
        SafePackFileNameRegex().IsMatch(name);

    /// <summary>Writes a deterministic <c>.icpak</c> archive (40B header + front-loaded UTF-8 TOC + deduplicated payloads) in a single sequential pass.</summary>
    public static async Task<(ContentPackHeader Header, ContentPackToc Toc)> WriteAsync(
        Stream output,
        ContentPackWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(request);
        if (!output.CanWrite)
            throw new ArgumentException("Content pack output stream must be writable.", nameof(output));
        if (request.BuildTimestamp <= 0)
            throw new FormatException($"Invalid 64-bit build timestamp {request.BuildTimestamp} (must be positive).");
        if (request.Game is not null && !AssetManifest.IsSafeManifestPath(request.Game, allowSubAsset: false))
            throw new FormatException($"Invalid game path \"{request.Game}\".");

        var blobsByHash = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        string RegisterBlob(byte[] bytes)
        {
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            blobsByHash.TryAdd(sha, bytes);
            return sha;
        }

        var assets = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, bytes) in request.Assets)
        {
            if (!AssetManifest.IsSafeManifestPath(path, allowSubAsset: true))
                throw new FormatException($"Invalid asset path \"{path}\".");
            assets[path] = RegisterBlob(bytes);
        }

        var ids = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (request.Ids is not null)
        {
            foreach (var (path, id) in request.Ids)
            {
                if (!AssetManifest.IsSafeManifestPath(path, allowSubAsset: true) || string.IsNullOrEmpty(id))
                    throw new FormatException($"Invalid asset id mapping for \"{path}\".");
                ids[path] = id;
            }
        }

        SortedDictionary<string, string>? chunks = null;
        if (request.Chunks is { Count: > 0 })
        {
            chunks = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (path, bytes) in request.Chunks)
            {
                if (!AssetManifest.IsSafeManifestPath(path, allowSubAsset: true))
                    throw new FormatException($"Invalid chunk path \"{path}\".");
                chunks[path] = RegisterBlob(bytes);
            }
        }

        SortedDictionary<string, string>? assemblies = null;
        if (request.Assemblies is { Count: > 0 })
        {
            assemblies = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, bytes) in request.Assemblies)
            {
                if (!AssetManifest.IsSafeAssemblyName(name) || bytes.Length == 0)
                    throw new FormatException($"Invalid assembly \"{name}\".");
                assemblies[name] = RegisterBlob(bytes);
            }
        }

        string[]? deleted = null;
        if (request.Deleted is { Count: > 0 })
        {
            var set = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var item in request.Deleted)
            {
                if (!AssetManifest.IsSafeAssemblyName(item) && !AssetManifest.IsSafeManifestPath(item, allowSubAsset: true))
                    throw new FormatException($"Invalid deleted entry \"{item}\".");
                set.Add(item);
            }
            deleted = set.ToArray();
        }

        long payloadLength = 0;
        var entries = new Dictionary<string, ContentPackSlice>(blobsByHash.Count, StringComparer.Ordinal);
        foreach (var (sha, bytes) in blobsByHash)
        {
            entries[sha] = new ContentPackSlice(payloadLength, bytes.LongLength);
            payloadLength = checked(payloadLength + bytes.LongLength);
        }

        var toc = new ContentPackToc(
            ContentPackToc.CurrentFormat,
            request.BuildTimestamp,
            entries,
            assets,
            ids,
            request.Game,
            chunks,
            assemblies,
            request.GameEntry,
            deleted,
            request.Release,
            request.Code);

        var tocBytes = Utf8NoBom.GetBytes(toc.ToJsonString());
        if (tocBytes.Length == 0 || tocBytes.Length > MaxTocBytes)
            throw new InvalidDataException($"Content pack TOC size ({tocBytes.Length} bytes) exceeds limit ({MaxTocBytes} bytes).");

        var rawHeader = new byte[HeaderSize];
        WriteFixedPrefix(rawHeader, request.BuildTimestamp, payloadLength, tocBytes.Length, 0u);
        var headerCrc = ComputeHeaderCrc32(rawHeader.AsSpan(0, FixedPrefixSize), tocBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(rawHeader.AsSpan(FixedPrefixSize, 4), headerCrc);

        uint fileCrc = PngCodec.UpdateCrc32(0xffffffffu, rawHeader.AsSpan(0, FileCrcOffset));
        fileCrc = PngCodec.UpdateCrc32(fileCrc, tocBytes);
        foreach (var bytes in blobsByHash.Values)
        {
            if (bytes.Length > 0)
                fileCrc = PngCodec.UpdateCrc32(fileCrc, bytes);
        }
        fileCrc = ~fileCrc;
        BinaryPrimitives.WriteUInt32LittleEndian(rawHeader.AsSpan(FileCrcOffset, 4), fileCrc);

        await output.WriteAsync(rawHeader, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(tocBytes, cancellationToken).ConfigureAwait(false);
        foreach (var bytes in blobsByHash.Values)
        {
            if (bytes.Length > 0)
                await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);

        return (new ContentPackHeader(request.BuildTimestamp, payloadLength, tocBytes.Length, 0u, headerCrc, fileCrc), toc);
    }

    /// <summary>Parses and strictly validates the 40-byte <c>.icpak</c> fixed header.</summary>
    public static ContentPackHeader ParseHeader(ReadOnlySpan<byte> headerBytes, long? fileLength = null)
    {
        if (headerBytes.Length < HeaderSize)
            throw new InvalidDataException("Content pack header is truncated.");
        if (!headerBytes[..8].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid content pack magic header.");

        var buildTimestamp = BinaryPrimitives.ReadInt64LittleEndian(headerBytes.Slice(8, 8));
        var payloadLength = BinaryPrimitives.ReadInt64LittleEndian(headerBytes.Slice(16, 8));
        var tocLength = BinaryPrimitives.ReadInt32LittleEndian(headerBytes.Slice(24, 4));
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(28, 4));
        var headerCrc = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(FixedPrefixSize, 4));
        var fileCrc = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(FileCrcOffset, 4));

        if (buildTimestamp <= 0)
            throw new InvalidDataException($"Invalid content pack build timestamp: {buildTimestamp}.");
        if (payloadLength < 0)
            throw new InvalidDataException($"Invalid content pack payload length: {payloadLength}.");
        if (flags != 0u)
            throw new InvalidDataException($"Unsupported content pack flags: 0x{flags:X8}.");
        if (tocLength <= 0 || tocLength > MaxTocBytes)
            throw new InvalidDataException($"Invalid content pack TOC length: {tocLength}.");

        long expectedEnd;
        try { expectedEnd = checked((long)HeaderSize + tocLength + payloadLength); }
        catch (OverflowException ex) { throw new InvalidDataException("Content pack header length overflow.", ex); }

        if (fileLength is { } len && expectedEnd != len)
            throw new InvalidDataException($"Content pack size mismatch (header declares {expectedEnd} bytes, actual {len} bytes).");

        return new ContentPackHeader(buildTimestamp, payloadLength, tocLength, flags, headerCrc, fileCrc);
    }

    /// <summary>Verifies the header + front-loaded TOC CRC-32 against <paramref name="header"/> and parses the TOC without touching payloads.</summary>
    public static ContentPackToc VerifyAndParseToc(ContentPackHeader header, ReadOnlySpan<byte> tocBytes)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (tocBytes.Length != header.TocLength)
            throw new InvalidDataException("Content pack TOC length mismatch.");

        Span<byte> prefix = stackalloc byte[FixedPrefixSize];
        WriteFixedPrefix(prefix, header.BuildTimestamp, header.PayloadLength, header.TocLength, header.Flags);
        var actualCrc = ComputeHeaderCrc32(prefix, tocBytes);
        if (actualCrc != header.HeaderCrc32)
            throw new InvalidDataException($"Content pack header CRC-32 mismatch (expected 0x{header.HeaderCrc32:X8}, actual 0x{actualCrc:X8}).");

        ContentPackToc toc;
        try
        {
            toc = ContentPackToc.Parse(Encoding.UTF8.GetString(tocBytes), header.PayloadLength);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"Invalid content pack TOC: {ex.Message}", ex);
        }
        if (toc.BuildTimestamp != header.BuildTimestamp)
            throw new InvalidDataException($"Content pack header buildTimestamp ({header.BuildTimestamp}) does not match TOC buildTimestamp ({toc.BuildTimestamp}).");
        return toc;
    }

    /// <summary>Streams an <c>.icpak</c> from the current position and verifies its whole-file IEEE 802.3 CRC-32 without buffering the pack in RAM.</summary>
    public static async Task<ContentPackHeader> VerifyFileCrc32Async(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("Content pack stream must be readable.", nameof(stream));

        long? knownLength = stream.CanSeek ? stream.Length - stream.Position : null;
        var headerBuf = new byte[HeaderSize];
        await ReadExactAsync(stream, headerBuf, cancellationToken).ConfigureAwait(false);
        var header = ParseHeader(headerBuf, knownLength);

        uint crc = PngCodec.UpdateCrc32(0xffffffffu, headerBuf.AsSpan(0, FileCrcOffset));
        var remaining = checked((long)header.TocLength + header.PayloadLength);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var n = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (n == 0)
                    throw new InvalidDataException("Unexpected end of content pack during CRC-32 verification.");
                crc = PngCodec.UpdateCrc32(crc, buffer.AsSpan(0, n));
                remaining -= n;
            }
            if (await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
                throw new InvalidDataException("Content pack contains unexpected trailing bytes.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var actual = ~crc;
        if (actual != header.FileCrc32)
            throw new InvalidDataException($"Content pack file CRC-32 mismatch (expected 0x{header.FileCrc32:X8}, actual 0x{actual:X8}).");
        return header;
    }

    /// <summary>Parses an in-memory <c>.icpak</c> buffer into a lazy <see cref="ContentPackLayer"/> (reads only header + TOC immediately).</summary>
    public static ContentPackLayer ParseFromMemory(ReadOnlyMemory<byte> packBytes)
    {
        var span = packBytes.Span;
        var header = ParseHeader(span, span.Length);
        var toc = VerifyAndParseToc(header, span.Slice(HeaderSize, header.TocLength));
        var payloadOffset = header.PayloadOffset;

        return new ContentPackLayer(
            toc,
            (slice, _) =>
            {
                var start = checked((int)(payloadOffset + slice.Offset));
                var len = checked((int)slice.Length);
                return Task.FromResult(packBytes.Slice(start, len).ToArray());
            },
            header.PayloadLength);
    }

    /// <summary>Serializes a <c>content/packs.json</c> listing for static HTTP/Web hosts.</summary>
    public static string FormatPackIndex(IReadOnlyList<string> packFileNames)
    {
        ArgumentNullException.ThrowIfNull(packFileNames);
        foreach (var name in packFileNames)
        {
            if (!IsSafePackFileName(name))
                throw new FormatException($"Invalid content pack file name \"{name}\".");
        }
        var obj = new JsonObject
        {
            ["format"] = IndexFormat,
            ["packs"] = JsonUtil.StringArray(packFileNames),
        };
        return JsonUtil.ToCompactJson(obj);
    }

    /// <summary>Parses and validates <c>content/packs.json</c> for static HTTP/Web hosts.</summary>
    public static IReadOnlyList<string> ParsePackIndex(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject
                ?? throw new FormatException($"Pack index is not \"{IndexFormat}\".");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid pack index JSON: {ex.Message}", ex);
        }

        if (!JsonSchemaValidator.TryGetString(root["format"], out var format) ||
            format != IndexFormat ||
            root["packs"] is not JsonArray arr)
        {
            throw new FormatException($"Pack index is not \"{IndexFormat}\".");
        }

        var result = new List<string>(arr.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in arr)
        {
            if (!JsonSchemaValidator.TryGetString(node, out var name) || !IsSafePackFileName(name))
                throw new FormatException("Invalid pack file name in pack index.");
            if (!seen.Add(name))
                throw new FormatException($"Duplicate pack file name \"{name}\" in pack index.");
            result.Add(name);
        }
        if (result.Count == 0)
            throw new FormatException("Pack index must list at least one content pack.");
        return result;
    }

    private static void WriteFixedPrefix(Span<byte> dest, long buildTimestamp, long payloadLength, int tocLength, uint flags)
    {
        Magic.CopyTo(dest);
        BinaryPrimitives.WriteInt64LittleEndian(dest.Slice(8, 8), buildTimestamp);
        BinaryPrimitives.WriteInt64LittleEndian(dest.Slice(16, 8), payloadLength);
        BinaryPrimitives.WriteInt32LittleEndian(dest.Slice(24, 4), tocLength);
        BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(28, 4), flags);
    }

    private static uint ComputeHeaderCrc32(ReadOnlySpan<byte> fixedPrefix, ReadOnlySpan<byte> tocBytes)
    {
        uint crc = PngCodec.UpdateCrc32(0xffffffffu, fixedPrefix);
        crc = PngCodec.UpdateCrc32(crc, tocBytes);
        return ~crc;
    }

    private static async Task ReadExactAsync(Stream stream, Memory<byte> dest, CancellationToken ct)
    {
        var total = 0;
        while (total < dest.Length)
        {
            var n = await stream.ReadAsync(dest[total..], ct).ConfigureAwait(false);
            if (n == 0)
                throw new InvalidDataException("Content pack header is truncated.");
            total += n;
        }
    }
}

/// <summary>Single immutable content pack layer (<see cref="ContentPackToc"/> + lazy slice reader).</summary>
public sealed class ContentPackLayer
{
    private readonly Func<ContentPackSlice, CancellationToken, Task<byte[]>> _readSlice;

    public ContentPackLayer(
        ContentPackToc toc,
        Func<ContentPackSlice, CancellationToken, Task<byte[]>> readSlice,
        long? payloadLength = null)
    {
        Toc = toc ?? throw new ArgumentNullException(nameof(toc));
        _readSlice = readSlice ?? throw new ArgumentNullException(nameof(readSlice));
        PayloadLength = payloadLength;
    }

    public ContentPackToc Toc { get; }
    public long? PayloadLength { get; }

    /// <summary>Validates that <paramref name="slice"/> has non-negative bounds and fits within <paramref name="payloadLength"/> when known.</summary>
    public static void ValidateSlice(ContentPackSlice slice, long? payloadLength)
    {
        if (slice.Offset < 0 || slice.Length < 0)
            throw new InvalidDataException($"Invalid content pack slice ({slice.Offset}, {slice.Length}).");
        long sliceEnd;
        try { sliceEnd = checked(slice.Offset + slice.Length); }
        catch (OverflowException ex) { throw new InvalidDataException("Content pack slice offset/length overflow.", ex); }
        if (payloadLength is { } end && sliceEnd > end)
            throw new InvalidDataException($"Content pack slice extends past payload length ({sliceEnd} > {end}).");
    }

    public Task<byte[]> ReadSliceAsync(ContentPackSlice slice, CancellationToken cancellationToken = default)
    {
        try { ValidateSlice(slice, PayloadLength); }
        catch (InvalidDataException ex) { return Task.FromException<byte[]>(ex); }
        return slice.Length == 0
            ? Task.FromResult(Array.Empty<byte>())
            : _readSlice(slice, cancellationToken);
    }

    public Task<byte[]> ReadEntryAsync(string sha256, CancellationToken cancellationToken = default)
    {
        if (!Toc.Entries.TryGetValue(sha256, out var slice))
            return Task.FromException<byte[]>(new InvalidDataException($"Missing entry \"{sha256}\" in content pack (ts={Toc.BuildTimestamp})."));
        return ReadSliceAsync(slice, cancellationToken);
    }
}

/// <summary>Winning resolved content pack entry after merging all mounted pack headers by 64-bit build timestamp.</summary>
public readonly record struct ResolvedPackEntry(ContentPackLayer Layer, string Sha256, ContentPackSlice Slice);

/// <summary>
/// Unified, immutable asset mapping table aggregated from all mounted <see cref="ContentPackLayer"/> headers
/// (newer 64-bit build timestamps override older ones; <c>deleted</c> tombstones remove prior entries;
/// duplicate timestamps fail closed). No payload bytes are read while building this table.
/// </summary>
public sealed class ContentPackIndex
{
    private readonly Dictionary<string, ResolvedPackEntry> _assets;
    private readonly Dictionary<string, ResolvedPackEntry> _chunks;
    private readonly Dictionary<string, ResolvedPackEntry> _assemblies;
    private readonly Dictionary<string, string> _ids;
    private AssetManifest? _mergedManifest;

    private readonly ContentRelease? _release;
    private readonly string? _code;

    private ContentPackIndex(
        long[] buildTimestamps,
        Dictionary<string, ResolvedPackEntry> assets,
        Dictionary<string, ResolvedPackEntry> chunks,
        Dictionary<string, ResolvedPackEntry> assemblies,
        Dictionary<string, string> ids,
        string? game,
        ContentGameEntry? gameEntry,
        ContentRelease? release,
        string? code)
    {
        BuildTimestamps = buildTimestamps;
        HighestBuildTimestamp = buildTimestamps[^1];
        _assets = assets;
        _chunks = chunks;
        _assemblies = assemblies;
        _ids = ids;
        Game = game;
        GameEntry = gameEntry;
        _release = release;
        _code = code;
    }

    public IReadOnlyList<long> BuildTimestamps { get; }
    public long HighestBuildTimestamp { get; }
    public IReadOnlyDictionary<string, ResolvedPackEntry> Assets => _assets;
    public IReadOnlyDictionary<string, ResolvedPackEntry> Chunks => _chunks;
    public IReadOnlyDictionary<string, ResolvedPackEntry> Assemblies => _assemblies;
    public IReadOnlyDictionary<string, string> Ids => _ids;
    public string? Game { get; }
    public ContentGameEntry? GameEntry { get; }
    public AssetManifest MergedManifest => _mergedManifest ??= BuildMergedManifest();

    /// <summary>
    /// Names the engine, the code and the content of a Game for several players: the same for its desktop and its Web bundle, and
    /// another after any change. A patch brings no engine, so the one that the release was published with counts.
    /// <see langword="null"/> for any other Game.
    /// </summary>
    public string? GameBuild
    {
        get
        {
            if (_code is null) return null;
            var all = new StringBuilder(_release?.Engine).Append('\0').Append(_code);
            foreach (var (path, entry) in _assets.Concat(_chunks).OrderBy(static file => file.Key, StringComparer.Ordinal))
                all.Append('\n').Append(path).Append('\0').Append(entry.Sha256);
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())).AsSpan(0, 8));
        }
    }

    private AssetManifest BuildMergedManifest()
    {
        var manifestAssets = new Dictionary<string, string>(_assets.Count, StringComparer.Ordinal);
        foreach (var (k, e) in _assets)
            manifestAssets[k] = e.Sha256;

        Dictionary<string, string>? manifestChunks = null;
        if (_chunks.Count > 0)
        {
            manifestChunks = new Dictionary<string, string>(_chunks.Count, StringComparer.Ordinal);
            foreach (var (k, e) in _chunks)
                manifestChunks[k] = e.Sha256;
        }

        Dictionary<string, ContentAssemblyEntry>? manifestAsms = null;
        if (_assemblies.Count > 0)
        {
            manifestAsms = new Dictionary<string, ContentAssemblyEntry>(_assemblies.Count, StringComparer.Ordinal);
            foreach (var (k, e) in _assemblies)
                manifestAsms[k] = new ContentAssemblyEntry(e.Sha256, e.Slice.Length);
        }

        return new AssetManifest(
            AssetManifest.CurrentFormat,
            manifestAssets,
            _ids,
            Game,
            manifestChunks,
            manifestAsms,
            GameEntry,
            Deleted: null,
            Release: _release);
    }

    public static ContentPackIndex Build(IReadOnlyList<ContentPackLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        if (layers.Count == 0)
            throw new InvalidDataException("At least one content pack layer is required.");

        var ordered = layers.OrderBy(static l => l.Toc.BuildTimestamp).ToArray();
        var timestamps = new long[ordered.Length];
        for (var i = 0; i < ordered.Length; i++)
        {
            timestamps[i] = ordered[i].Toc.BuildTimestamp;
            if (i > 0 && timestamps[i] == timestamps[i - 1])
                throw new InvalidDataException($"Duplicate content pack build timestamp {timestamps[i]}.");
        }

        var assets = new Dictionary<string, ResolvedPackEntry>(StringComparer.Ordinal);
        var chunks = new Dictionary<string, ResolvedPackEntry>(StringComparer.Ordinal);
        var assemblies = new Dictionary<string, ResolvedPackEntry>(StringComparer.Ordinal);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        string? game = null;
        ContentGameEntry? gameEntry = null;
        ContentRelease? release = null;
        string? code = null;

        foreach (var layer in ordered)
        {
            var toc = layer.Toc;
            if (toc.Deleted is { Count: > 0 })
            {
                var delSet = new HashSet<string>(toc.Deleted, StringComparer.Ordinal);
                RemoveDeleted(assets, delSet);
                RemoveDeleted(ids, delSet);
                RemoveDeleted(chunks, delSet);
                foreach (var d in delSet)
                    assemblies.Remove(d);
            }

            foreach (var (k, sha) in toc.Assets)
                assets[k] = new ResolvedPackEntry(layer, sha, toc.Entries[sha]);
            foreach (var (k, id) in toc.Ids)
                ids[k] = id;
            if (toc.Chunks is not null)
            {
                foreach (var (k, sha) in toc.Chunks)
                    chunks[k] = new ResolvedPackEntry(layer, sha, toc.Entries[sha]);
            }
            if (toc.Assemblies is not null)
            {
                foreach (var (asmName, sha) in toc.Assemblies)
                    assemblies[asmName] = new ResolvedPackEntry(layer, sha, toc.Entries[sha]);
            }
            if (toc.Game is not null)
                game = toc.Game;
            if (toc.GameEntry is not null)
                gameEntry = toc.GameEntry;
            release = toc.Release ?? release;
            code = toc.Code ?? code;
        }

        return new ContentPackIndex(timestamps, assets, chunks, assemblies, ids, game, gameEntry, release, code);
    }

    public bool ContainsAsset(string assetPath) => _assets.ContainsKey(assetPath);

    public bool TryGetAsset(string assetPath, out ResolvedPackEntry entry) =>
        _assets.TryGetValue(assetPath, out entry);

    public Task<byte[]> ReadAssetAsync(string assetPath, CancellationToken cancellationToken = default) =>
        _assets.TryGetValue(assetPath, out var entry)
            ? entry.Layer.ReadSliceAsync(entry.Slice, cancellationToken)
            : Task.FromException<byte[]>(new NotFoundError($"No packaged content for \"{assetPath}\"."));

    public async Task<byte[]?> ReadChunkAsync(string chunkPath, CancellationToken cancellationToken = default) =>
        _chunks.TryGetValue(chunkPath, out var entry)
            ? await entry.Layer.ReadSliceAsync(entry.Slice, cancellationToken).ConfigureAwait(false)
            : null;

    public async Task<byte[]> ReadAssemblyAsync(string assemblyName, CancellationToken cancellationToken = default)
    {
        if (!_assemblies.TryGetValue(assemblyName, out var entry))
            throw new InvalidDataException($"Assembly \"{assemblyName}\" was not found in any mounted content pack.");
        var bytes = await entry.Layer.ReadSliceAsync(entry.Slice, cancellationToken).ConfigureAwait(false);
        if (bytes.LongLength != entry.Slice.Length)
            throw new InvalidDataException($"Assembly \"{assemblyName}\" size mismatch.");
        return bytes;
    }

    public async Task<Dictionary<string, byte[]>> ReadAllAssembliesAsync(CancellationToken cancellationToken = default)
    {
        if (_assemblies.Count == 0)
            throw new InvalidDataException("Mounted content packs contain no customer assemblies.");
        var result = new Dictionary<string, byte[]>(_assemblies.Count, StringComparer.Ordinal);
        foreach (var (asmName, entry) in _assemblies)
        {
            var bytes = await entry.Layer.ReadSliceAsync(entry.Slice, cancellationToken).ConfigureAwait(false);
            if (bytes.LongLength != entry.Slice.Length)
                throw new InvalidDataException($"Assembly \"{asmName}\" size mismatch.");
            result[asmName] = bytes;
        }
        return result;
    }

    private static void RemoveDeleted<TValue>(Dictionary<string, TValue> map, HashSet<string> deleted)
    {
        List<string>? toRemove = null;
        foreach (var key in map.Keys)
        {
            if (AssetManifest.IsDeletedKey(deleted, key))
                (toRemove ??= []).Add(key);
        }
        if (toRemove is not null)
        {
            foreach (var k in toRemove)
                map.Remove(k);
        }
    }
}

/// <summary>
/// Read-only <see cref="IAssetSource"/> backed by a single pre-merged <see cref="ContentPackIndex"/>.
/// Reads payload bytes strictly on demand via O(1) lookup against the winning pack entry.
/// </summary>
public sealed class LayeredPackAssetSource : IAssetSource
{
    private readonly ContentPackIndex _index;
    private readonly string[] _listedFiles;
    private readonly (string Path, string Id)[] _ids;

    public LayeredPackAssetSource(string id, string prefix, ContentPackIndex index)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(prefix);
        _index = index ?? throw new ArgumentNullException(nameof(index));
        Id = id;
        Prefix = prefix;

        var files = new List<string>();
        foreach (var key in index.Assets.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal) && !key.Contains('#'))
                files.Add(key[prefix.Length..]);
        }
        files.Sort(StringComparer.Ordinal);
        _listedFiles = files.ToArray();

        var idList = new List<(string Path, string Id)>();
        foreach (var (k, v) in index.Ids)
        {
            if (k.StartsWith(prefix, StringComparison.Ordinal))
                idList.Add((k[prefix.Length..], v));
        }
        _ids = idList.ToArray();
    }

    public LayeredPackAssetSource(string id, string prefix, IReadOnlyList<ContentPackLayer> layers)
        : this(id, prefix, ContentPackIndex.Build(layers))
    {
    }

    public string Id { get; }
    public string Prefix { get; }
    public bool IsBaked => true;
    public ContentPackIndex Index => _index;
    public long HighestBuildTimestamp => _index.HighestBuildTimestamp;

    public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default) =>
        _index.ReadAssetAsync(Prefix + relativePath, cancellationToken);

    public Task<byte[]?> ReadChunkAsync(string relativePath, CancellationToken cancellationToken = default) =>
        _index.ReadChunkAsync(Prefix + relativePath, cancellationToken);

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(_listedFiles);

    public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings) => _ids;
}

/// <summary>Read-only <see cref="IHostFiles"/> backed directly by a merged <see cref="ContentPackIndex"/> with lazy on-demand reads.</summary>
public sealed class ContentPackHostFiles(ContentPackIndex index) : IHostFiles
{
    private readonly ContentPackIndex _index = index ?? throw new ArgumentNullException(nameof(index));

    public ContentPackIndex Index => _index;

    public Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!AssetPath.TryNormalize(path, out var norm))
            return Task.FromException<byte[]>(new NotFoundError($"No packaged content for \"{path}\"."));
        return _index.ReadAssetAsync(norm, cancellationToken);
    }

    public Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Packaged content is read-only.");

    public Task<IReadOnlyList<string>> ListAsync(string directory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        string prefix;
        if (directory.Length == 0)
        {
            prefix = string.Empty;
        }
        else
        {
            if (directory.StartsWith('/') || directory.Contains('\\', StringComparison.Ordinal))
                throw new ArgumentOutOfRangeException(nameof(directory), $"\"{directory}\" is outside the content pack root.");
            var trimmed = directory.TrimEnd('/');
            if (trimmed.Length == 0 || !AssetPath.TryNormalize(trimmed, out var norm) || norm.Contains('#', StringComparison.Ordinal))
                throw new ArgumentOutOfRangeException(nameof(directory), $"\"{directory}\" is outside the content pack root.");
            prefix = norm + "/";
        }
        var files = new List<string>();
        foreach (var key in _index.Assets.Keys)
        {
            if (key.Contains('#'))
                continue;
            if (prefix.Length == 0)
                files.Add(key);
            else if (key.StartsWith(prefix, StringComparison.Ordinal))
                files.Add(key[prefix.Length..]);
        }
        files.Sort(StringComparer.Ordinal);
        return Task.FromResult<IReadOnlyList<string>>(files.ToArray());
    }
}

/// <summary>Normalized selective asset file or directory-prefix selector for <see cref="ContentPackPatch"/>.</summary>
public readonly record struct ContentPackAssetSelector(string Raw, string Normalized, bool DirectoryOnly)
{
    public bool MatchesKey(string key)
    {
        var hashIdx = key.IndexOf('#');
        var file = hashIdx < 0 ? key : key[..hashIdx];
        if (DirectoryOnly)
            return file.StartsWith(Normalized + "/", StringComparison.Ordinal);
        return string.Equals(file, Normalized, StringComparison.Ordinal) ||
               file.StartsWith(Normalized + "/", StringComparison.Ordinal);
    }
}

/// <summary>Pure in-memory inputs for computing a deterministic incremental or selective <c>.icpak</c> delta.</summary>
public sealed record ContentPackDeltaInput
{
    public required long BuildTimestamp { get; init; }
    public AssetManifest? BaseManifest { get; init; }
    public IReadOnlyDictionary<string, byte[]>? CurrentAssets { get; init; }
    public IReadOnlyDictionary<string, string>? CurrentIds { get; init; }
    public IReadOnlyDictionary<string, byte[]>? CurrentChunks { get; init; }
    public IReadOnlyDictionary<string, byte[]>? CurrentAssemblies { get; init; }
    public ContentGameEntry? CurrentGameEntry { get; init; }
    public Func<string, bool>? AssetFilter { get; init; }
    public bool SelectiveAssemblies { get; init; }
    public IReadOnlySet<string>? ExplicitDeletes { get; init; }
    public string? Code { get; init; }
}

/// <summary>Result of <see cref="ContentPackPatch.ComputeDelta"/> paired with change summary counts.</summary>
public sealed record ContentPackDeltaResult(
    ContentPackWriteRequest WriteRequest,
    int AddedAssets,
    int ChangedAssets,
    int DeletedEntries,
    int UpdatedAssemblies,
    int UnchangedSkipped);

/// <summary>Shared bundle-name validation, selective patch selector validation, and pure delta calculation co-located with <see cref="ContentPackIndex"/>.</summary>
public static class ContentPackPatch
{
    private static readonly char[] InvalidBundleNameChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    public static bool IsSafeBundleName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        name is not ("." or "..") &&
        !name.Contains("..", StringComparison.Ordinal) &&
        name.IndexOfAny(InvalidBundleNameChars) < 0 && !name.Any(char.IsControl);

    public static bool IsCodeSourcePath(string normalizedPath, string? codeDirRel)
    {
        if (normalizedPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.IsNullOrEmpty(codeDirRel))
            return false;
        var codeDir = codeDirRel.Replace('\\', '/').Trim('/');
        return codeDir.Length > 0 &&
               (string.Equals(normalizedPath, codeDir, StringComparison.Ordinal) ||
                normalizedPath.StartsWith(codeDir + "/", StringComparison.Ordinal));
    }

    public static bool TryParseAssetSelector(
        string? raw,
        string? codeDirRel,
        out ContentPackAssetSelector selector,
        out string? error)
    {
        var slashed = (raw ?? string.Empty).Trim().Replace('\\', '/');
        var dirOnly = slashed.EndsWith('/');
        var trimmed = slashed.TrimEnd('/');
        if (trimmed.Length == 0 || !AssetPath.TryNormalize(trimmed, out var norm) || norm.Contains('#', StringComparison.Ordinal))
        {
            selector = default;
            error = $"Invalid asset path \"{raw}\".";
            return false;
        }
        if (IsCodeSourcePath(norm, codeDirRel))
        {
            selector = default;
            error = $"Code cannot be packaged per source file (\"{raw}\"); select compiled assemblies with --assembly <Name.dll> instead.";
            return false;
        }
        selector = new ContentPackAssetSelector(raw!, norm, dirOnly);
        error = null;
        return true;
    }

    public static bool TryParseAssemblySelector(string? raw, out string name, out string? error)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            name = string.Empty;
            error = $"Code cannot be packaged per source file (\"{raw}\"); pass a compiled assembly name ending in .dll.";
            return false;
        }
        if (!AssetManifest.IsSafeAssemblyName(trimmed))
        {
            name = string.Empty;
            error = $"Invalid assembly name \"{raw}\" (expected <Name>.dll).";
            return false;
        }
        name = trimmed;
        error = null;
        return true;
    }

    public static bool TryParseDeleteSelector(string? raw, string? codeDirRel, out string entry, out string? error)
    {
        var trimmed = (raw ?? string.Empty).Trim().Replace('\\', '/');
        if (AssetManifest.IsSafeAssemblyName(trimmed))
        {
            entry = trimmed;
            error = null;
            return true;
        }
        if (AssetPath.TryNormalize(trimmed, out var norm))
        {
            if (IsCodeSourcePath(norm, codeDirRel))
            {
                entry = string.Empty;
                error = $"Code cannot be tombstoned per source file (\"{raw}\"); specify a compiled assembly name ending in .dll.";
                return false;
            }
            entry = norm;
            error = null;
            return true;
        }
        entry = string.Empty;
        error = $"Invalid delete entry \"{raw}\".";
        return false;
    }

    public static ContentPackAssetSelector[] ParseAssetSelectors(IReadOnlyList<string> raw, string? codeDirRel)
    {
        if (raw.Count == 0) return [];
        var result = new ContentPackAssetSelector[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            if (!TryParseAssetSelector(raw[i], codeDirRel, out result[i], out var err))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, err!);
        }
        return result;
    }

    public static SortedSet<string> ParseAssemblySelectors(IReadOnlyList<string> raw)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            if (!TryParseAssemblySelector(item, out var name, out var err))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, err!);
            set.Add(name);
        }
        return set;
    }

    public static SortedSet<string> ParseDeleteSelectors(IReadOnlyList<string> raw, string? codeDirRel)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            if (!TryParseDeleteSelector(item, codeDirRel, out var entry, out var err))
                throw new IcicleError(IcicleErrorCodes.InvalidInput, err!);
            set.Add(entry);
        }
        return set;
    }

    public static bool MatchesAny(ReadOnlySpan<ContentPackAssetSelector> selectors, string key)
    {
        for (var i = 0; i < selectors.Length; i++)
        {
            if (selectors[i].MatchesKey(key))
                return true;
        }
        return false;
    }

    /// <summary>Computes an incremental or selective <see cref="ContentPackWriteRequest"/> and preserves surviving <c>file#sub</c> entries when a parent key is tombstoned.</summary>
    public static ContentPackDeltaResult ComputeDelta(ContentPackDeltaInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var baseManifest = input.BaseManifest;
        var explicitDeletes = input.ExplicitDeletes;
        var hasExplicitDeletes = explicitDeletes is { Count: > 0 };
        bool Selected(string key) => (input.AssetFilter is null || input.AssetFilter(key)) &&
            !(hasExplicitDeletes && AssetManifest.IsDeletedKey(explicitDeletes, key));

        var patchAssets = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var patchIds = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var patchChunks = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var patchAssemblies = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var deleted = explicitDeletes is null
            ? new SortedSet<string>(StringComparer.Ordinal)
            : new SortedSet<string>(explicitDeletes, StringComparer.Ordinal);

        int addedAssets = 0, changedAssets = 0, updatedAssemblies = 0, unchangedSkipped = 0;

        if (input.CurrentAssets is { } curAssets)
        {
            var curChunks = input.CurrentChunks;
            var curIds = input.CurrentIds;

            foreach (var (key, bytes) in curAssets)
            {
                if (!Selected(key))
                    continue;
                var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (baseManifest is null || !baseManifest.Assets.TryGetValue(key, out var baseSha))
                {
                    addedAssets++;
                    patchAssets[key] = bytes;
                }
                else if (!string.Equals(sha, baseSha, StringComparison.Ordinal))
                {
                    changedAssets++;
                    patchAssets[key] = bytes;
                }
                else
                {
                    unchangedSkipped++;
                }
            }
            if (baseManifest is not null)
            {
                foreach (var key in baseManifest.Assets.Keys)
                {
                    if (Selected(key) && !curAssets.ContainsKey(key))
                        deleted.Add(key);
                }
            }

            if (curChunks is not null)
            {
                foreach (var (key, bytes) in curChunks)
                {
                    if (!Selected(key))
                        continue;
                    var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (baseManifest?.Chunks is null ||
                        !baseManifest.Chunks.TryGetValue(key, out var baseSha) ||
                        !string.Equals(sha, baseSha, StringComparison.Ordinal))
                    {
                        patchChunks[key] = bytes;
                    }
                    else
                    {
                        unchangedSkipped++;
                    }
                }
            }
            if (baseManifest?.Chunks is not null)
            {
                foreach (var key in baseManifest.Chunks.Keys)
                {
                    if (Selected(key) &&
                        (curChunks is null || !curChunks.ContainsKey(key)) &&
                        !curAssets.ContainsKey(key))
                    {
                        deleted.Add(key);
                    }
                }
            }

            if (curIds is not null)
            {
                foreach (var (key, id) in curIds)
                {
                    if (!Selected(key))
                        continue;
                    if (baseManifest is null || !baseManifest.Ids.TryGetValue(key, out var baseId) || !string.Equals(id, baseId, StringComparison.Ordinal))
                        patchIds[key] = id;
                }
            }
            if (baseManifest is not null)
            {
                foreach (var key in baseManifest.Ids.Keys)
                {
                    if (Selected(key) &&
                        (curIds is null || !curIds.ContainsKey(key)) &&
                        !curAssets.ContainsKey(key))
                    {
                        deleted.Add(key);
                    }
                }
            }

            // Preserve any surviving sub-key (`file#sub`) whose parent key was tombstoned in the same pack.
            if (deleted.Count > 0)
            {
                unchangedSkipped -= PreserveSurvivingSubKeys(curAssets, patchAssets, deleted, Selected);
                if (curChunks is not null)
                    unchangedSkipped -= PreserveSurvivingSubKeys(curChunks, patchChunks, deleted, Selected);
                if (curIds is not null)
                    _ = PreserveSurvivingSubKeys(curIds, patchIds, deleted, Selected);
            }
        }

        ContentGameEntry? patchGameEntry = null;
        if (input.CurrentAssemblies is { } curAssemblies)
        {
            foreach (var (asmName, bytes) in curAssemblies)
            {
                if (hasExplicitDeletes && explicitDeletes!.Contains(asmName))
                    continue;
                var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (baseManifest?.Assemblies is not null &&
                    baseManifest.Assemblies.TryGetValue(asmName, out var baseEntry) &&
                    string.Equals(sha, baseEntry.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    bytes.LongLength == baseEntry.Bytes)
                {
                    unchangedSkipped++;
                }
                else
                {
                    updatedAssemblies++;
                    patchAssemblies[asmName] = bytes;
                }
            }
            if (baseManifest?.Assemblies is not null && !input.SelectiveAssemblies)
            {
                foreach (var asmName in baseManifest.Assemblies.Keys)
                {
                    if (!curAssemblies.ContainsKey(asmName))
                        deleted.Add(asmName);
                }
            }
            if (input.CurrentGameEntry is { } curGameEntry &&
                !(hasExplicitDeletes && explicitDeletes!.Contains(curGameEntry.Assembly)) &&
                curGameEntry != baseManifest?.GameEntry)
            {
                patchGameEntry = curGameEntry;
            }
        }

        var request = new ContentPackWriteRequest
        {
            BuildTimestamp = input.BuildTimestamp,
            Assets = patchAssets,
            Ids = patchIds.Count > 0 ? patchIds : null,
            Chunks = patchChunks.Count > 0 ? patchChunks : null,
            Assemblies = patchAssemblies.Count > 0 ? patchAssemblies : null,
            GameEntry = patchGameEntry,
            Deleted = deleted.Count > 0 ? [.. deleted] : null,
            Code = input.Code,
        };
        return new ContentPackDeltaResult(
            request,
            addedAssets,
            changedAssets,
            deleted.Count,
            updatedAssemblies,
            unchangedSkipped);
    }

    private static int PreserveSurvivingSubKeys<TValue>(
        IReadOnlyDictionary<string, TValue> current,
        SortedDictionary<string, TValue> patch,
        SortedSet<string> deleted,
        Func<string, bool> selected)
    {
        var reEmitted = 0;
        foreach (var (key, value) in current)
        {
            if (!patch.ContainsKey(key) && selected(key) && AssetManifest.IsDeletedKey(deleted, key))
            {
                patch[key] = value;
                reEmitted++;
            }
        }
        return reEmitted;
    }
}
