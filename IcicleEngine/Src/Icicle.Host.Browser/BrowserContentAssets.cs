using System.Text;
using Icicle.Core;

namespace Icicle.Host.Browser;

/// <summary>Fetches files via <see cref="IBrowserBridge"/> turning 404 and SPA <c>text/html</c> fallbacks into <see cref="NotFoundError"/>.</summary>
public static class HttpFileFetcher
{
    public static async Task<byte[]> FetchAsync(
        IBrowserBridge bridge,
        string url,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        var result = await bridge.FetchAsync(url, cancellationToken).ConfigureAwait(false);
        ValidateResponse(result, path, $"\"{path}\"", ok: result.Status is >= 200 and < 300);
        return result.Bytes;
    }

    public static async Task<BrowserFetchResult> FetchRangeAsync(
        IBrowserBridge bridge,
        string url,
        string path,
        long start,
        long endInclusive,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        var result = await bridge.FetchRangeAsync(url, start, endInclusive, cancellationToken).ConfigureAwait(false);
        ValidateResponse(result, path, $"\"{path}\" range {start}-{endInclusive}", ok: result.Status is 200 or 206);
        return result;
    }

    private static void ValidateResponse(BrowserFetchResult result, string path, string subject, bool ok)
    {
        if (!ok)
        {
            var detail = string.IsNullOrEmpty(result.StatusText)
                ? result.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : $"{result.Status} {result.StatusText}";
            var msg = $"{subject} could not be fetched: {detail}";
            if (result.Status == 404) throw new NotFoundError(msg);
            throw new IOException(msg);
        }

        // Static servers with SPA fallback answer missing files with an HTML page.
        if (!IsHtmlPath(path) &&
            result.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotFoundError($"\"{path}\" could not be fetched: the server sent an HTML page");
        }
    }

    public static string BuildProjectFileUrl(string rootUrl, string relativePath)
    {
        ValidateInsideProject(relativePath);
        var normalizedRoot = EnsureTrailingSlash(rootUrl);
        var segments = relativePath.Split('/');
        for (var i = 0; i < segments.Length; i++)
            segments[i] = Uri.EscapeDataString(segments[i]);
        return normalizedRoot + string.Join('/', segments);
    }

    public static void ValidateInsideProject(string path)
    {
        if (path.StartsWith('/') || path.Contains('\\', StringComparison.Ordinal) || path.Split('/').Contains("..", StringComparer.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(path), $"\"{path}\" is outside the Project root.");
    }

    internal static string EnsureTrailingSlash(string rootUrl) =>
        rootUrl.EndsWith('/') ? rootUrl : rootUrl + "/";

    private static bool IsHtmlPath(string path) =>
        path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Loads <c>content/packs.json</c> and fetches ONLY the 40-byte fixed header and front-loaded TOC
/// of each listed <c>.icpak</c> archive via HTTP <c>Range</c> requests, merging them into one
/// <see cref="ContentPackIndex"/> before fetching individual asset payload slices on demand.
/// </summary>
public sealed class BrowserContentAssets
{
    public BrowserContentAssets(string rootUrl, IReadOnlyList<ContentPackLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        RootUrl = HttpFileFetcher.EnsureTrailingSlash(rootUrl);
        Index = ContentPackIndex.Build(layers);
    }

    public string RootUrl { get; }
    public ContentPackIndex Index { get; }
    public AssetManifest Manifest => Index.MergedManifest;
    public long HighestBuildTimestamp => Index.HighestBuildTimestamp;

    public static async Task<BrowserContentAssets> LoadAsync(
        IBrowserBridge bridge,
        string rootUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        var normalized = HttpFileFetcher.EnsureTrailingSlash(rootUrl);
        var contentBaseUrl = normalized + AssetManifest.ContentDirName + "/";
        var indexRel = $"{AssetManifest.ContentDirName}/{ContentPack.IndexFileName}";
        var indexBytes = await HttpFileFetcher.FetchAsync(
            bridge,
            contentBaseUrl + ContentPack.IndexFileName,
            indexRel,
            cancellationToken).ConfigureAwait(false);
        var packNames = ContentPack.ParsePackIndex(Encoding.UTF8.GetString(indexBytes));

        var layers = new ContentPackLayer[packNames.Count];
        for (var i = 0; i < packNames.Count; i++)
        {
            var packName = packNames[i];
            var url = HttpFileFetcher.BuildProjectFileUrl(contentBaseUrl, packName);
            var rel = $"{AssetManifest.ContentDirName}/{packName}";
            layers[i] = await LoadPackLayerAsync(bridge, url, rel, cancellationToken).ConfigureAwait(false);
        }
        return new BrowserContentAssets(normalized, layers);
    }

    private static async Task<ContentPackLayer> LoadPackLayerAsync(
        IBrowserBridge bridge,
        string url,
        string relPath,
        CancellationToken cancellationToken)
    {
        var headRes = await HttpFileFetcher.FetchRangeAsync(
            bridge,
            url,
            relPath,
            0,
            ContentPack.HeaderSize - 1,
            cancellationToken).ConfigureAwait(false);
        if (headRes.Status == 200)
            return ContentPack.ParseFromMemory(headRes.Bytes);
        if (headRes.Bytes.Length != ContentPack.HeaderSize)
            throw new InvalidDataException($"Content pack \"{relPath}\" header range length mismatch ({headRes.Bytes.Length} != {ContentPack.HeaderSize}).");

        var header = ContentPack.ParseHeader(headRes.Bytes);
        var tocEnd = checked((long)ContentPack.HeaderSize + header.TocLength - 1);
        var tocRes = await HttpFileFetcher.FetchRangeAsync(
            bridge,
            url,
            relPath,
            ContentPack.HeaderSize,
            tocEnd,
            cancellationToken).ConfigureAwait(false);
        if (tocRes.Status == 200)
            return ContentPack.ParseFromMemory(tocRes.Bytes);
        if (tocRes.Bytes.Length != header.TocLength)
            throw new InvalidDataException($"Content pack \"{relPath}\" TOC range length mismatch ({tocRes.Bytes.Length} != {header.TocLength}).");

        var toc = ContentPack.VerifyAndParseToc(header, tocRes.Bytes);
        var payloadOffset = header.PayloadOffset;
        byte[]? cachedFull = null;

        return new ContentPackLayer(
            toc,
            async (slice, ct) =>
            {
                var start = checked(payloadOffset + slice.Offset);
                var len = checked((int)slice.Length);
                if (Volatile.Read(ref cachedFull) is { } full)
                    return full.AsSpan(checked((int)start), len).ToArray();

                var end = checked(start + slice.Length - 1);
                var sliceRes = await HttpFileFetcher.FetchRangeAsync(
                    bridge,
                    url,
                    relPath,
                    start,
                    end,
                    ct).ConfigureAwait(false);
                if (sliceRes.Status == 200)
                {
                    var fullHeader = ContentPack.ParseHeader(sliceRes.Bytes, sliceRes.Bytes.LongLength);
                    if (fullHeader != header)
                        throw new InvalidDataException($"Content pack \"{relPath}\" full response header mismatch.");
                    _ = ContentPack.VerifyAndParseToc(fullHeader, sliceRes.Bytes.AsSpan(ContentPack.HeaderSize, fullHeader.TocLength));
                    Volatile.Write(ref cachedFull, sliceRes.Bytes);
                    return sliceRes.Bytes.AsSpan(checked((int)start), len).ToArray();
                }
                if (sliceRes.Bytes.Length != len)
                    throw new InvalidDataException($"Content pack \"{relPath}\" slice range length mismatch ({sliceRes.Bytes.Length} != {len}).");
                return sliceRes.Bytes;
            },
            header.PayloadLength);
    }

    public LayeredPackAssetSource CreateSource(string id, string prefix) =>
        new(id, prefix, Index);

    public ContentPackHostFiles CreateHostFiles() => new(Index);

    public IReadOnlyList<LayeredPackAssetSource> CreateProjectSources(string assetsDir = "assets", string codeDir = "src") =>
    [
        CreateSource("icicle.project", EnsureDirPrefix(assetsDir)),
        CreateSource("icicle.code", EnsureDirPrefix(codeDir)),
    ];

    public PluginDefinition CreatePlugin(string assetsDir = "assets", string codeDir = "src") =>
        new("icicle.content", register: CreateProjectSources(assetsDir, codeDir));

    private static string EnsureDirPrefix(string dir) => dir.EndsWith('/') ? dir : dir + "/";
}
