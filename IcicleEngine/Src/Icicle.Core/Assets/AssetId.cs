using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Icicle.Core;

/// <summary>Standard engine file suffixes for authored files and sidecars.</summary>
public static class AssetSuffixes
{
    public const string Import = ".import";
    public const string Uid = ".uid";
    public const string Scene = ".scene";
    public const string Material = ".material";
    public const string Vfx = ".vfx";
    public const string Anim = ".anim";
    public const string Logic = ".logic";
    public const string StateTree = ".statetree";
    public const string Cutscene = ".cutscene";
    public const string Locale = ".locale";
    public const string Terrain = ".terrain";
    public const string Plants = ".plants";
    public const string TileMap = ".tilemap";
    public const string TileSet = ".tileset";
    public const string AnimGraph = ".animgraph";

    /// <summary>The baked light of the Scene of the same name beside it.</summary>
    public const string Lighting = ".lighting";

    public static IReadOnlyList<string> Sidecars { get; } = [Import, Uid];
}

/// <summary>
/// 10-character lowercase Crockford base32 Asset Id generation, deterministic derivation,
/// validation, and first-line TOML header extraction/rewriting.
/// </summary>
public static partial class AssetId
{
    public const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";
    public const string Letters = "abcdefghjkmnpqrstvwxyz";
    public const int Length = 10;

    /// <summary>How many bytes from the start of a file are scanned for an Asset Id header.</summary>
    public const int HeadBytes = 4096;

    [GeneratedRegex(@"^[abcdefghjkmnpqrstvwxyz](?=.*[0-9])[0-9abcdefghjkmnpqrstvwxyz]{9}$")]
    public static partial Regex IdRegex();

    [GeneratedRegex(@"^(\uFEFF?(?:[ \t]*(?:#[^\r\n]*)?\r?\n)*)[ \t]*id[ \t]*=[ \t]*(?:""([^""\n]*)""|'([^'\n]*)')[ \t]*(?:#[^\r\n]*)?(?=\r?\n|$)")]
    private static partial Regex IdLineRegex();

    [GeneratedRegex(@"^\uFEFF?(?:[ \t]*(?:#[^\r\n]*)?(?:\r?\n|$))*$")]
    private static partial Regex LeadingCommentsOnlyRegex();

    [GeneratedRegex(@"^\r?\n")]
    private static partial Regex LeadingNewlineRegex();

    [GeneratedRegex(@"^[^\n]*\r\n")]
    private static partial Regex FirstLineCrlfRegex();

    /// <summary>Whether <paramref name="text"/> is a valid 10-char Crockford base32 Asset Id.</summary>
    public static bool IsValid(string? text) =>
        text is not null && text.Length == Length && IdRegex().IsMatch(text);

    /// <summary>Generates a random Asset Id not rejected by <paramref name="taken"/> using unbiased rejection sampling.</summary>
    public static string CreateRandom(Func<string, bool>? taken = null, Action<byte[]>? fillRandom = null)
    {
        var bytes = new byte[Length];
        var chars = new char[Length];
        const int limit = 22 * 11; // 242 — exact multiple of Letters.Length (22)
        while (true)
        {
            if (fillRandom is not null) fillRandom(bytes);
            else RandomNumberGenerator.Fill(bytes);

            var first = bytes[0];
            if (first >= limit) continue;
            chars[0] = Letters[first % Letters.Length];
            for (var i = 1; i < Length; i++) chars[i] = Alphabet[bytes[i] & 31];
            var id = new string(chars);
            if (IsValid(id) && (taken is null || !taken(id))) return id;
        }
    }

    /// <summary>Normalizes CRLF to LF for text payloads (inputs containing NUL are treated as binary).</summary>
    private static byte[] NormalizeLf(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IndexOf((byte)0) >= 0 || bytes.IndexOf((byte)13) < 0)
            return bytes.ToArray();
        var outBuf = new List<byte>(bytes.Length);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 13 && i + 1 < bytes.Length && bytes[i + 1] == 10) continue;
            outBuf.Add(bytes[i]);
        }
        return [.. outBuf];
    }

    /// <summary>
    /// Deterministically derives an Asset Id from <paramref name="path"/> (case-insensitive) and
    /// <paramref name="bytes"/> (CRLF-normalized when text), matching the cross-platform FNV-1a formula.
    /// </summary>
    public static string Derive(string path, ReadOnlySpan<byte> bytes, Func<string, bool>? taken = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        var normalized = NormalizeLf(bytes);
        var digest = Fnv1a.Hash64(normalized);
        var seed = $"{path.ToLowerInvariant()}\0{digest}";
        var chars = new char[Length];
        ulong letterCount = (ulong)Letters.Length;

        for (long salt = 0; ; salt++)
        {
            var h = Fnv1a.Hash64Value(Encoding.UTF8.GetBytes($"{seed}\0{salt}"));
            chars[0] = Letters[(int)(h % letterCount)];
            h /= letterCount;
            for (var i = 1; i < Length; i++, h /= 32UL)
            {
                chars[i] = Alphabet[(int)(h & 31UL)];
            }
            var id = new string(chars);
            if (IsValid(id) && (taken is null || !taken(id))) return id;
        }
    }

    /// <summary>Extracts the valid Asset Id from the first non-comment, non-blank line of TOML text.</summary>
    public static string? AssetIdOf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var m = IdLineRegex().Match(text);
        if (!m.Success) return null;
        var id = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
        return IsValid(id) ? id : null;
    }

    /// <summary>Blanks the Asset Id line while keeping its line break so all following line numbers stay unchanged.</summary>
    public static string WithoutAssetId(string text) =>
        AssetIdOf(text) is null ? text : IdLineRegex().Replace(text, "$1", 1);

    /// <summary>Inserts or replaces the leading <c>id = "..."</c> line.</summary>
    public static string WithAssetId(string text, string id)
    {
        ArgumentNullException.ThrowIfNull(text);
        var line = $"id = \"{id}\"";
        if (AssetIdOf(text) is not null)
            return IdLineRegex().Replace(text, $"$1{line}", 1);
        var bom = text.StartsWith('\uFEFF') ? "\uFEFF" : string.Empty;
        var rest = text[bom.Length..];
        if (LeadingNewlineRegex().IsMatch(rest))
            return $"{bom}{line}{rest}";
        var nl = FirstLineCrlfRegex().IsMatch(rest) ? "\r\n" : "\n";
        return $"{bom}{line}{nl}{rest}";
    }

    /// <summary>Whether no Asset is found in a directory of this name.</summary>
    public static bool IsPassedOver(string name) =>
        name.StartsWith('.') || name is "node_modules" or "bin" or "obj";

    /// <summary>Case-insensitive file extension check.</summary>
    public static bool EndsIn(string path, string ending) =>
        path.EndsWith(ending, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a file prefix contains only optional BOM, whitespace, and <c>#</c> comment lines.</summary>
    public static bool EndsInComment(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return LeadingCommentsOnlyRegex().IsMatch(text);
    }

    public static string? SidecarSuffixOf(string path)
    {
        foreach (var suffix in AssetSuffixes.Sidecars)
        {
            if (path.EndsWith(suffix, StringComparison.Ordinal)) return suffix;
        }
        return null;
    }

    /// <summary>Whether <paramref name="path"/> is a <c>.import</c> or <c>.uid</c> sidecar belonging to another file.</summary>
    public static bool IsSidecar(string path) => SidecarSuffixOf(path) is not null;

    /// <summary>The asset file whose Asset Id is stored inside <paramref name="path"/>.</summary>
    public static string IdFileOf(string path)
    {
        var suffix = SidecarSuffixOf(path);
        return suffix is null ? path : path[..^suffix.Length];
    }

    /// <summary>Whether <paramref name="path"/> may hold an Asset Id line (authored TOML or sidecar).</summary>
    public static bool MayHoldAssetId(string path, IReadOnlyList<string> authoredEndings)
    {
        if (IsSidecar(path)) return true;
        foreach (var ending in authoredEndings)
        {
            if (EndsIn(path, ending)) return true;
        }
        return false;
    }

    /// <summary>Returns the file path storing the Asset Id of <paramref name="path"/> according to its kind/importer.</summary>
    public static string? IdHolderOf(string path, AssetKindDefinition? kind, bool isImported = false)
    {
        if (kind is not null) return kind.IsCode ? path + AssetSuffixes.Uid : path;
        return isImported ? path + AssetSuffixes.Import : null;
    }

    /// <summary>Extracts <c>(assetPath, id)</c> pairs from files that may carry an Asset Id.</summary>
    public static IEnumerable<(string Path, string Id)> AssetIdsIn<T>(
        IEnumerable<(string Path, T File)> files,
        IReadOnlyList<string> authoredEndings,
        Func<T, string> textOf)
    {
        foreach (var (path, file) in files)
        {
            if (!MayHoldAssetId(path, authoredEndings)) continue;
            var id = AssetIdOf(textOf(file));
            if (id is not null) yield return (IdFileOf(path), id);
        }
    }
}
