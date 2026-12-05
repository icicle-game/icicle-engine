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

/// <summary>Strict <c>Major.Minor.Patch</c> version embedded in each immutable <c>.icpak</c> content pack.</summary>
public readonly record struct ContentPackVersion(int Major, int Minor, int Patch) : IComparable<ContentPackVersion>
{
    public int CompareTo(ContentPackVersion other)
    {
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        return c != 0 ? c : Patch.CompareTo(other.Patch);
    }

    public static bool operator <(ContentPackVersion left, ContentPackVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(ContentPackVersion left, ContentPackVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(ContentPackVersion left, ContentPackVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(ContentPackVersion left, ContentPackVersion right) => left.CompareTo(right) >= 0;

    public static bool TryParse(string? text, out ContentPackVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(text))
            return false;
        var span = text.AsSpan();
        var p1 = span.IndexOf('.');
        if (p1 <= 0) return false;
        var rest = span[(p1 + 1)..];
        var p2 = rest.IndexOf('.');
        if (p2 <= 0) return false;
        var majorSpan = span[..p1];
        var minorSpan = rest[..p2];
        var patchSpan = rest[(p2 + 1)..];
        if (patchSpan.Length == 0 || patchSpan.IndexOf('.') >= 0)
            return false;
        if (!int.TryParse(majorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(minorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(patchSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }
        version = new ContentPackVersion(major, minor, patch);
        return true;
    }

    public static ContentPackVersion Parse(string text) =>
        TryParse(text, out var v)
            ? v
            : throw new FormatException($"Invalid content pack version \"{text}\" (expected Major.Minor.Patch).");

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
}

/// <summary>Byte slice of a deduplicated content payload inside an <c>.icpak</c> file.</summary>
public readonly record struct ContentPackSlice(long Offset, long Length);

/// <summary>Parsed 56-byte fixed little-endian <c>.icpak</c> header.</summary>
public sealed record ContentPackHeader(
    long TocOffset,
    int TocLength,
    uint Flags,
    byte[] TocSha256,
    byte[] RawBytes)
{
    public string HeaderSha256Hex => Convert.ToHexStringLower(SHA256.HashData(RawBytes));
}

/// <summary>Parsed self-describing table of contents (<c>icicle.contentPack@1</c>) at the end of an <c>.icpak</c> file.</summary>
public sealed record ContentPackToc(
    string Format,
    ContentPackVersion Version,
    IReadOnlyDictionary<string, ContentPackSlice> Entries,
    IReadOnlyDictionary<string, string> Assets,
    IReadOnlyDictionary<string, string> Ids,
    string? Game = null,
    IReadOnlyDictionary<string, string>? Chunks = null,
    IReadOnlyDictionary<string, string>? Assemblies = null,
    ContentGameEntry? GameEntry = null,
    IReadOnlyList<string>? Deleted = null,
    string? MinEngineVersion = null,
    string? MaxEngineVersion = null)
{
    public const string CurrentFormat = "icicle.contentPack@1";

    public bool IsEngineCompatible(string engineVersion)
    {
        if (!PatchManifest.TryParseCoreSemVer(engineVersion, out var current))
            return false;
        if (MinEngineVersion is not null && (!PatchManifest.TryParseCoreSemVer(MinEngineVersion, out var min) || current.CompareTo(min) < 0))
            return false;
        if (MaxEngineVersion is not null && (!PatchManifest.TryParseCoreSemVer(MaxEngineVersion, out var max) || current.CompareTo(max) > 0))
            return false;
        return true;
    }

    public static ContentPackToc Parse(string text, long? payloadEndOffset = null)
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
            !JsonSchemaValidator.TryGetString(root["version"], out var versionText) ||
            !ContentPackVersion.TryParse(versionText, out var version) ||
            root["entries"] is not JsonObject entriesObj ||
            root["assets"] is not JsonObject assetsObj ||
            root["ids"] is not JsonObject idsObj)
        {
            throw new FormatException($"Content pack TOC is not a valid \"{CurrentFormat}\".");
        }

        var entries = ReadEntries(entriesObj, payloadEndOffset);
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

        string? minVer = null;
        (int Major, int Minor, int Patch)? minParsed = null;
        if (root["minEngineVersion"] is { } minNode)
        {
            if (!JsonSchemaValidator.TryGetString(minNode, out var mn) || !PatchManifest.TryParseCoreSemVer(mn, out var mp))
                throw new FormatException("Invalid \"minEngineVersion\" field in content pack TOC.");
            minVer = mn;
            minParsed = mp;
        }

        string? maxVer = null;
        if (root["maxEngineVersion"] is { } maxNode)
        {
            if (!JsonSchemaValidator.TryGetString(maxNode, out var mx) || !PatchManifest.TryParseCoreSemVer(mx, out var mxp))
                throw new FormatException("Invalid \"maxEngineVersion\" field in content pack TOC.");
            if (minParsed is { } mnVal && mnVal.CompareTo(mxp) > 0)
                throw new FormatException($"minEngineVersion \"{minVer}\" must not be greater than maxEngineVersion \"{mx}\".");
            maxVer = mx;
        }

        return new ContentPackToc(
            format,
            version,
            entries,
            assets,
            ids,
            game,
            chunks,
            assemblies,
            gameEntry,
            deleted,
            minVer,
            maxVer);
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["format"] = Format,
            ["version"] = Version.ToString(),
        };
        if (MinEngineVersion is not null) obj["minEngineVersion"] = MinEngineVersion;
        if (MaxEngineVersion is not null) obj["maxEngineVersion"] = MaxEngineVersion;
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

        return obj;
    }

    public string ToJsonString() => JsonUtil.ToCompactJson(ToJson());

    /// <summary>
    /// Merges one or more pack TOCs strictly from lowest to highest <see cref="Version"/>.
    /// Higher versions override lower versions; duplicate versions fail closed with <see cref="InvalidDataException"/>.
    /// </summary>
    public static AssetManifest MergeToManifest(IReadOnlyList<ContentPackToc> packs)
    {
        ArgumentNullException.ThrowIfNull(packs);
        if (packs.Count == 0)
            throw new InvalidDataException("At least one content pack is required.");

        var ordered = packs.OrderBy(static p => p.Version).ToArray();
        for (var i = 1; i < ordered.Length; i++)
        {
            if (ordered[i].Version == ordered[i - 1].Version)
                throw new InvalidDataException($"Duplicate content pack version \"{ordered[i].Version}\".");
        }

        var assets = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var chunks = new Dictionary<string, string>(StringComparer.Ordinal);
        var assemblies = new Dictionary<string, ContentAssemblyEntry>(StringComparer.Ordinal);
        var assetHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        string? game = null;
        ContentGameEntry? gameEntry = null;

        foreach (var toc in ordered)
        {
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
            {
                assets[k] = sha;
                assetHashes[sha] = sha;
            }
            foreach (var (k, id) in toc.Ids)
                ids[k] = id;
            if (toc.Chunks is not null)
            {
                foreach (var (k, sha) in toc.Chunks)
                {
                    chunks[k] = sha;
                    assetHashes[sha] = sha;
                }
            }
            if (toc.Assemblies is not null)
            {
                foreach (var (asmName, sha) in toc.Assemblies)
                {
                    var slice = toc.Entries[sha];
                    assemblies[asmName] = new ContentAssemblyEntry(sha, sha, slice.Length);
                }
            }
            if (toc.Game is not null)
                game = toc.Game;
            if (toc.GameEntry is not null)
                gameEntry = toc.GameEntry;
        }

        return new AssetManifest(
            AssetManifest.CurrentFormat,
            assets,
            ids,
            game,
            chunks.Count > 0 ? chunks : null,
            assemblies.Count > 0 ? assemblies : null,
            gameEntry,
            Deleted: null,
            AssetHashes: assetHashes.Count > 0 ? assetHashes : null);
    }

    private static void RemoveDeleted(Dictionary<string, string> map, HashSet<string> deleted)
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

    private static Dictionary<string, ContentPackSlice> ReadEntries(JsonObject obj, long? payloadEndOffset)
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
                offset < ContentPack.HeaderSize ||
                length < 0)
            {
                throw new FormatException($"Invalid slice entry \"{k}\" in content pack TOC.");
            }
            if (payloadEndOffset is { } end)
            {
                long sliceEnd;
                try { sliceEnd = checked(offset + length); }
                catch (OverflowException ex) { throw new FormatException($"Slice overflow for entry \"{k}\".", ex); }
                if (sliceEnd > end)
                    throw new FormatException($"Slice for entry \"{k}\" extends past payload end ({sliceEnd} > {end}).");
            }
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
    public required ContentPackVersion Version { get; init; }
    public required IReadOnlyDictionary<string, byte[]> Assets { get; init; }
    public IReadOnlyDictionary<string, string>? Ids { get; init; }
    public IReadOnlyDictionary<string, byte[]>? Chunks { get; init; }
    public IReadOnlyDictionary<string, byte[]>? Assemblies { get; init; }
    public string? Game { get; init; }
    public ContentGameEntry? GameEntry { get; init; }
    public IReadOnlyList<string>? Deleted { get; init; }
    public string? MinEngineVersion { get; init; }
    public string? MaxEngineVersion { get; init; }
}

/// <summary>Binary reader/writer and verification primitives for immutable versioned <c>.icpak</c> content packs.</summary>
public static partial class ContentPack
{
    public const string FileExtension = ".icpak";
    public const string SignatureExtension = ".sig";
    public const string IndexFileName = "packs.json";
    public const string IndexFormat = "icicle.packIndex@1";
    public const int HeaderSize = 56;
    public const int MaxTocBytes = 64 * 1024 * 1024;

    private static ReadOnlySpan<byte> Magic => "ICPAK\0\0\x01"u8;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\.icpak$", RegexOptions.CultureInvariant)]
    private static partial Regex SafePackFileNameRegex();

    public static bool IsSafePackFileName(string? name) =>
        !string.IsNullOrEmpty(name) &&
        !name.Contains("..", StringComparison.Ordinal) &&
        SafePackFileNameRegex().IsMatch(name);

    /// <summary>Writes a deterministic <c>.icpak</c> archive (56B header + deduplicated payloads + tail UTF-8 TOC) to a seekable stream.</summary>
    public static async Task<(ContentPackHeader Header, ContentPackToc Toc)> WriteAsync(
        Stream output,
        ContentPackWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(request);
        if (!output.CanWrite || !output.CanSeek)
            throw new ArgumentException("Content pack output stream must be writable and seekable.", nameof(output));

        if (request.Game is not null && !AssetManifest.IsSafeManifestPath(request.Game, allowSubAsset: false))
            throw new FormatException($"Invalid game path \"{request.Game}\".");
        if (request.MinEngineVersion is not null && !PatchManifest.TryParseCoreSemVer(request.MinEngineVersion, out _))
            throw new FormatException($"Invalid minEngineVersion \"{request.MinEngineVersion}\".");
        if (request.MaxEngineVersion is not null && !PatchManifest.TryParseCoreSemVer(request.MaxEngineVersion, out _))
            throw new FormatException($"Invalid maxEngineVersion \"{request.MaxEngineVersion}\".");
        if (request.MinEngineVersion is not null && request.MaxEngineVersion is not null &&
            PatchManifest.TryParseCoreSemVer(request.MinEngineVersion, out var mn) &&
            PatchManifest.TryParseCoreSemVer(request.MaxEngineVersion, out var mx) &&
            mn.CompareTo(mx) > 0)
        {
            throw new FormatException($"minEngineVersion \"{request.MinEngineVersion}\" must not be greater than maxEngineVersion \"{request.MaxEngineVersion}\".");
        }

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

        var startPos = output.Position;
        var placeholder = new byte[HeaderSize];
        await output.WriteAsync(placeholder, cancellationToken).ConfigureAwait(false);

        long cursor = HeaderSize;
        var entries = new Dictionary<string, ContentPackSlice>(blobsByHash.Count, StringComparer.Ordinal);
        foreach (var (sha, bytes) in blobsByHash)
        {
            if (bytes.Length > 0)
                await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            entries[sha] = new ContentPackSlice(cursor, bytes.LongLength);
            cursor = checked(cursor + bytes.LongLength);
        }

        var toc = new ContentPackToc(
            ContentPackToc.CurrentFormat,
            request.Version,
            entries,
            assets,
            ids,
            request.Game,
            chunks,
            assemblies,
            request.GameEntry,
            deleted,
            request.MinEngineVersion,
            request.MaxEngineVersion);

        var tocBytes = Utf8NoBom.GetBytes(toc.ToJsonString());
        if (tocBytes.Length == 0 || tocBytes.Length > MaxTocBytes)
            throw new InvalidDataException($"Content pack TOC size ({tocBytes.Length} bytes) exceeds limit ({MaxTocBytes} bytes).");

        await output.WriteAsync(tocBytes, cancellationToken).ConfigureAwait(false);
        var tocSha = SHA256.HashData(tocBytes);

        var rawHeader = new byte[HeaderSize];
        Magic.CopyTo(rawHeader);
        BinaryPrimitives.WriteInt64LittleEndian(rawHeader.AsSpan(8, 8), cursor);
        BinaryPrimitives.WriteInt32LittleEndian(rawHeader.AsSpan(16, 4), tocBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(rawHeader.AsSpan(20, 4), 0u);
        tocSha.CopyTo(rawHeader.AsSpan(24, 32));

        output.Seek(startPos, SeekOrigin.Begin);
        await output.WriteAsync(rawHeader, cancellationToken).ConfigureAwait(false);
        output.Seek(startPos + cursor + tocBytes.Length, SeekOrigin.Begin);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);

        return (new ContentPackHeader(cursor, tocBytes.Length, 0u, tocSha, rawHeader), toc);
    }

    /// <summary>Parses and strictly validates the 56-byte <c>.icpak</c> header.</summary>
    public static ContentPackHeader ParseHeader(ReadOnlySpan<byte> headerBytes, long? fileLength = null)
    {
        if (headerBytes.Length < HeaderSize)
            throw new InvalidDataException("Content pack header is truncated.");
        if (!headerBytes[..8].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid content pack magic header.");

        var tocOffset = BinaryPrimitives.ReadInt64LittleEndian(headerBytes.Slice(8, 8));
        var tocLength = BinaryPrimitives.ReadInt32LittleEndian(headerBytes.Slice(16, 4));
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(20, 4));
        if (flags != 0u)
            throw new InvalidDataException($"Unsupported content pack flags: 0x{flags:X8}.");
        if (tocOffset < HeaderSize)
            throw new InvalidDataException($"Invalid content pack TOC offset: {tocOffset}.");
        if (tocLength <= 0 || tocLength > MaxTocBytes)
            throw new InvalidDataException($"Invalid content pack TOC length: {tocLength}.");

        long expectedEnd;
        try { expectedEnd = checked(tocOffset + tocLength); }
        catch (OverflowException ex) { throw new InvalidDataException("Content pack TOC offset/length overflow.", ex); }

        if (fileLength is { } len && expectedEnd != len)
            throw new InvalidDataException($"Content pack size mismatch (header declares {expectedEnd} bytes, actual {len} bytes).");

        var tocSha = headerBytes.Slice(24, 32).ToArray();
        var raw = headerBytes[..HeaderSize].ToArray();
        return new ContentPackHeader(tocOffset, tocLength, flags, tocSha, raw);
    }

    /// <summary>Verifies the TOC SHA-256 in constant time against <paramref name="header"/> and parses the TOC with slice bounds checks.</summary>
    public static ContentPackToc VerifyAndParseToc(ContentPackHeader header, ReadOnlySpan<byte> tocBytes)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (tocBytes.Length != header.TocLength)
            throw new InvalidDataException("Content pack TOC length mismatch.");
        Span<byte> actual = stackalloc byte[32];
        SHA256.HashData(tocBytes, actual);
        if (!CryptographicOperations.FixedTimeEquals(actual, header.TocSha256))
            throw new InvalidDataException("Content pack TOC SHA-256 mismatch.");

        try
        {
            return ContentPackToc.Parse(Encoding.UTF8.GetString(tocBytes), header.TocOffset);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"Invalid content pack TOC: {ex.Message}", ex);
        }
    }

    /// <summary>Verifies <paramref name="payload"/> matches <paramref name="expectedSha256Hex"/> in constant time.</summary>
    public static bool VerifyPayloadHash(ReadOnlySpan<byte> payload, string expectedSha256Hex)
    {
        Span<byte> actual = stackalloc byte[32];
        SHA256.HashData(payload, actual);
        Span<byte> expected = stackalloc byte[32];
        if (Convert.FromHexString(expectedSha256Hex, expected, out _, out var written) != OperationStatus.Done || written != 32)
            return false;
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>Parses and verifies an in-memory <c>.icpak</c> buffer into a <see cref="ContentPackLayer"/> (used by Browser hosts and tests).</summary>
    public static ContentPackLayer ParseFromMemory(
        ReadOnlyMemory<byte> packBytes,
        string? signatureBase64 = null,
        string? publicKeyPem = null,
        string? engineVersion = null)
    {
        var span = packBytes.Span;
        var header = ParseHeader(span, span.Length);
        if (!string.IsNullOrWhiteSpace(publicKeyPem))
        {
            if (string.IsNullOrWhiteSpace(signatureBase64) || !PatchSignature.Verify(header.RawBytes, signatureBase64, publicKeyPem))
                throw new InvalidDataException("Content pack signature verification failed.");
        }
        var toc = VerifyAndParseToc(header, span.Slice((int)header.TocOffset, header.TocLength));
        if (!string.IsNullOrWhiteSpace(engineVersion) && !toc.IsEngineCompatible(engineVersion))
            throw new InvalidDataException($"Content pack version \"{toc.Version}\" is incompatible with engine version \"{engineVersion}\".");

        return new ContentPackLayer(
            toc,
            (slice, expectedSha, _) =>
            {
                var copy = packBytes.Slice(checked((int)slice.Offset), checked((int)slice.Length)).ToArray();
                if (!VerifyPayloadHash(copy, expectedSha))
                    return Task.FromException<byte[]>(new InvalidDataException($"Content pack payload SHA-256 mismatch for \"{expectedSha}\"."));
                return Task.FromResult(copy);
            });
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
}

/// <summary>Single immutable versioned content pack layer (<see cref="ContentPackToc"/> + verified slice reader).</summary>
public sealed class ContentPackLayer
{
    private readonly HashSet<string>? _deleted;
    private readonly Func<ContentPackSlice, string, CancellationToken, Task<byte[]>> _readSlice;

    public ContentPackLayer(
        ContentPackToc toc,
        Func<ContentPackSlice, string, CancellationToken, Task<byte[]>> readSlice)
    {
        Toc = toc ?? throw new ArgumentNullException(nameof(toc));
        _readSlice = readSlice ?? throw new ArgumentNullException(nameof(readSlice));
        if (toc.Deleted is { Count: > 0 })
            _deleted = new HashSet<string>(toc.Deleted, StringComparer.Ordinal);
    }

    public ContentPackToc Toc { get; }

    public bool IsDeleted(string key) => AssetManifest.IsDeletedKey(_deleted, key);

    public Task<byte[]> ReadEntryAsync(string sha256, CancellationToken cancellationToken = default)
    {
        if (!Toc.Entries.TryGetValue(sha256, out var slice))
            return Task.FromException<byte[]>(new InvalidDataException($"Missing entry \"{sha256}\" in pack version \"{Toc.Version}\"."));
        return _readSlice(slice, sha256, cancellationToken);
    }
}

/// <summary>
/// Read-only <see cref="IAssetSource"/> mounting multiple versioned <see cref="ContentPackLayer"/> archives.
/// Higher <see cref="ContentPackVersion"/> entries override lower ones; duplicate versions fail closed.
/// </summary>
public sealed class LayeredPackAssetSource : IAssetSource
{
    private readonly ContentPackLayer[] _ascending;
    private readonly ContentPackLayer[] _descending;

    public LayeredPackAssetSource(string id, string prefix, IReadOnlyList<ContentPackLayer> layers)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(layers);
        if (layers.Count == 0)
            throw new InvalidDataException("At least one content pack layer is required.");

        var asc = layers.OrderBy(static l => l.Toc.Version).ToArray();
        for (var i = 1; i < asc.Length; i++)
        {
            if (asc[i].Toc.Version == asc[i - 1].Toc.Version)
                throw new InvalidDataException($"Duplicate content pack version \"{asc[i].Toc.Version}\".");
        }

        Id = id;
        Prefix = prefix;
        _ascending = asc;
        _descending = new ContentPackLayer[asc.Length];
        for (var i = 0; i < asc.Length; i++)
            _descending[i] = asc[asc.Length - 1 - i];
    }

    public string Id { get; }
    public string Prefix { get; }
    public bool IsBaked => true;
    public ContentPackVersion HighestVersion => _descending[0].Toc.Version;

    public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var key = Prefix + relativePath;
        foreach (var layer in _descending)
        {
            if (layer.Toc.Assets.TryGetValue(key, out var sha))
                return layer.ReadEntryAsync(sha, cancellationToken);
            if (layer.IsDeleted(key))
                return Task.FromException<byte[]>(new NotFoundError($"No packaged content for \"{key}\"."));
        }
        return Task.FromException<byte[]>(new NotFoundError($"No packaged content for \"{key}\"."));
    }

    public async Task<byte[]?> ReadChunkAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var key = Prefix + relativePath;
        foreach (var layer in _descending)
        {
            if (layer.Toc.Chunks is { } chunks && chunks.TryGetValue(key, out var sha))
                return await layer.ReadEntryAsync(sha, cancellationToken).ConfigureAwait(false);
            if (layer.IsDeleted(key))
                return null;
        }
        return null;
    }

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var layer in _ascending)
        {
            if (layer.Toc.Deleted is { Count: > 0 })
                set.RemoveWhere(rel => layer.IsDeleted(Prefix + rel));
            foreach (var key in layer.Toc.Assets.Keys)
            {
                if (!key.StartsWith(Prefix, StringComparison.Ordinal) || key.Contains('#'))
                    continue;
                set.Add(key[Prefix.Length..]);
            }
        }
        return Task.FromResult<IReadOnlyList<string>>(set.ToArray());
    }

    public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var layer in _ascending)
        {
            if (layer.Toc.Deleted is { Count: > 0 })
            {
                List<string>? drop = null;
                foreach (var rel in map.Keys)
                {
                    if (layer.IsDeleted(Prefix + rel))
                        (drop ??= []).Add(rel);
                }
                if (drop is not null)
                {
                    foreach (var d in drop)
                        map.Remove(d);
                }
            }
            foreach (var (k, v) in layer.Toc.Ids)
            {
                if (!k.StartsWith(Prefix, StringComparison.Ordinal))
                    continue;
                map[k[Prefix.Length..]] = v;
            }
        }
        foreach (var (path, id) in map)
            yield return (path, id);
    }
}
