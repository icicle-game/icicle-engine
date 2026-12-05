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
        bool noStore = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        var result = await bridge.FetchAsync(url, noStore, cancellationToken).ConfigureAwait(false);
        if (result.Status is < 200 or >= 300)
        {
            var detail = string.IsNullOrEmpty(result.StatusText)
                ? result.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : $"{result.Status} {result.StatusText}";
            var msg = $"\"{path}\" could not be fetched: {detail}";
            if (result.Status == 404) throw new NotFoundError(msg);
            throw new IOException(msg);
        }

        // Dev/preview servers with SPA fallback answer missing files with an HTML page.
        if (!IsHtmlPath(path) &&
            result.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotFoundError($"\"{path}\" could not be fetched: the server sent an HTML page");
        }

        return result.Bytes;
    }

    public static string BuildProjectFileUrl(string rootUrl, string relativePath, bool rawQuery = true)
    {
        ValidateInsideProject(relativePath);
        var normalizedRoot = EnsureTrailingSlash(rootUrl);
        var segments = relativePath.Split('/');
        for (var i = 0; i < segments.Length; i++)
            segments[i] = Uri.EscapeDataString(segments[i]);
        var combined = normalizedRoot + string.Join('/', segments);
        return rawQuery ? combined + "?icicle-file" : combined;
    }

    public static void ValidateInsideProject(string path)
    {
        if (path.StartsWith('/') || path.Split('/').Contains("..", StringComparer.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(path), $"\"{path}\" is outside the Project root.");
    }

    internal static string EnsureTrailingSlash(string rootUrl) =>
        rootUrl.EndsWith('/') ? rootUrl : rootUrl + "/";

    private static bool IsHtmlPath(string path) =>
        path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Project-relative <see cref="IHostFiles"/> reading over HTTP (<c>cache: "no-store"</c>) with optional write/list delegates.</summary>
public sealed class HttpHostFiles : IHostFiles
{
    private readonly IBrowserBridge _bridge;
    private readonly string _rootUrl;
    private readonly Func<string, ReadOnlyMemory<byte>, CancellationToken, Task>? _write;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<string>>>? _list;

    public HttpHostFiles(
        IBrowserBridge bridge,
        string rootUrl,
        Func<string, ReadOnlyMemory<byte>, CancellationToken, Task>? write = null,
        Func<string, CancellationToken, Task<IReadOnlyList<string>>>? list = null)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _rootUrl = HttpFileFetcher.EnsureTrailingSlash(rootUrl);
        _write = write;
        _list = list;
    }

    public Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        var url = HttpFileFetcher.BuildProjectFileUrl(_rootUrl, path, rawQuery: true);
        return HttpFileFetcher.FetchAsync(_bridge, url, path, noStore: true, cancellationToken);
    }

    public Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        HttpFileFetcher.ValidateInsideProject(path);
        return _write is not null
            ? _write(path, bytes, cancellationToken)
            : throw new NotSupportedException("Only a page connected to a dev server relay can write Project files.");
    }

    public Task<IReadOnlyList<string>> ListAsync(string directory, CancellationToken cancellationToken = default)
    {
        if (directory.Length > 0) HttpFileFetcher.ValidateInsideProject(directory);
        return _list is not null
            ? _list(directory, cancellationToken)
            : Task.FromResult<IReadOnlyList<string>>([]);
    }
}

/// <summary>HTTP <see cref="IAssetSource"/> reading with <c>cache: "no-store"</c>, <c>404</c>/HTML <see cref="NotFoundError"/>, and change watches.</summary>
public sealed class HttpAssetSource : IAssetSource
{
    private readonly IBrowserBridge _bridge;
    private readonly string _rootUrl;
    private readonly IReadOnlyList<(string Path, string Id)> _ids;
    private readonly Func<string, ReadOnlyMemory<byte>, CancellationToken, Task>? _write;
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>>? _list;
    private readonly Func<string, string, CancellationToken, Task>? _move;
    private readonly Func<string, CancellationToken, Task>? _remove;
    private readonly List<Action<IReadOnlyList<string>>> _watchers = [];

    public HttpAssetSource(
        string id,
        string prefix,
        IBrowserBridge bridge,
        string rootUrl,
        IReadOnlyList<(string Path, string Id)>? ids = null,
        Func<string, ReadOnlyMemory<byte>, CancellationToken, Task>? write = null,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? list = null,
        Func<string, string, CancellationToken, Task>? move = null,
        Func<string, CancellationToken, Task>? remove = null)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        if (prefix.Length > 0 && !prefix.EndsWith('/'))
            throw new ArgumentException($"Asset source prefix \"{prefix}\" must end with \"/\".", nameof(prefix));
        Id = id;
        Prefix = prefix;
        _bridge = bridge;
        _rootUrl = HttpFileFetcher.EnsureTrailingSlash(rootUrl);
        _ids = ids ?? [];
        _write = write;
        _list = list;
        _move = move;
        _remove = remove;
    }

    public string Id { get; }
    public string Prefix { get; }
    public bool CanWrite => _write is not null;
    public bool CanMove => _move is not null;
    public bool CanRemove => _remove is not null;

    public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var full = Prefix + relativePath;
        var url = HttpFileFetcher.BuildProjectFileUrl(_rootUrl, full, rawQuery: true);
        return HttpFileFetcher.FetchAsync(_bridge, url, full, noStore: true, cancellationToken);
    }

    public Task WriteAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        _write is not null
            ? _write(Prefix + relativePath, bytes, cancellationToken)
            : throw new NotSupportedException($"Asset source \"{Id}\" is read-only.");

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) =>
        _list is not null ? _list(cancellationToken) : Task.FromResult<IReadOnlyList<string>>([]);

    public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings)
    {
        foreach (var (path, id) in _ids)
        {
            if (path.StartsWith(Prefix, StringComparison.Ordinal))
                yield return (path[Prefix.Length..], id);
        }
    }

    public IDisposable Watch(Action<IReadOnlyList<string>> onChange)
    {
        ArgumentNullException.ThrowIfNull(onChange);
        _watchers.Add(onChange);
        return new Unsub(() => _watchers.Remove(onChange));
    }

    /// <summary>Filters project-relative change notifications to this source's prefix and invokes watchers.</summary>
    public void NotifyFilesChanged(IReadOnlyList<string> projectPaths)
    {
        if (_watchers.Count == 0 || projectPaths.Count == 0) return;
        var matched = new List<string>();
        for (var i = 0; i < projectPaths.Count; i++)
        {
            var p = projectPaths[i];
            if (p.StartsWith(Prefix, StringComparison.Ordinal))
                matched.Add(p[Prefix.Length..]);
        }
        if (matched.Count == 0) return;
        foreach (var cb in _watchers.ToArray()) cb(matched);
    }

    public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) =>
        _move is not null
            ? _move(Prefix + from, Prefix + to, cancellationToken)
            : throw new NotSupportedException($"Asset source \"{Id}\" does not support move.");

    public Task RemoveAsync(string relativePath, CancellationToken cancellationToken = default) =>
        _remove is not null
            ? _remove(Prefix + relativePath, cancellationToken)
            : throw new NotSupportedException($"Asset source \"{Id}\" does not support remove.");

    private sealed class Unsub(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}

/// <summary>
/// Loads <c>content/packs.json</c> and every listed versioned <c>.icpak</c> archive over HTTP,
/// building <see cref="LayeredPackAssetSource"/> mounts where higher versions override lower ones.
/// </summary>
public sealed class BrowserContentAssets
{
    private readonly ContentPackLayer[] _layers;

    public BrowserContentAssets(string rootUrl, IReadOnlyList<ContentPackLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        if (layers.Count == 0)
            throw new InvalidDataException("At least one content pack is required.");
        RootUrl = HttpFileFetcher.EnsureTrailingSlash(rootUrl);
        _layers = layers.OrderBy(static l => l.Toc.BuildTimestamp).ToArray();
        Manifest = ContentPackToc.MergeToManifest(_layers.Select(static l => l.Toc).ToArray());
        HighestBuildTimestamp = _layers[^1].Toc.BuildTimestamp;
    }

    public string RootUrl { get; }
    public AssetManifest Manifest { get; }
    public long HighestBuildTimestamp { get; }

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
            noStore: false,
            cancellationToken).ConfigureAwait(false);
        var packNames = ContentPack.ParsePackIndex(Encoding.UTF8.GetString(indexBytes));

        var layers = new ContentPackLayer[packNames.Count];
        for (var i = 0; i < packNames.Count; i++)
        {
            var packName = packNames[i];
            var url = HttpFileFetcher.BuildProjectFileUrl(contentBaseUrl, packName, rawQuery: false);
            var bytes = await HttpFileFetcher.FetchAsync(
                bridge,
                url,
                $"{AssetManifest.ContentDirName}/{packName}",
                noStore: false,
                cancellationToken).ConfigureAwait(false);
            layers[i] = ContentPack.ParseFromMemory(bytes);
        }
        return new BrowserContentAssets(normalized, layers);
    }

    public LayeredPackAssetSource CreateSource(string id, string prefix) =>
        new(id, prefix, _layers);

    public IReadOnlyList<LayeredPackAssetSource> CreateProjectSources(string assetsDir = "assets", string codeDir = "src") =>
    [
        CreateSource("icicle.project", EnsureDirPrefix(assetsDir)),
        CreateSource("icicle.code", EnsureDirPrefix(codeDir)),
    ];

    public PluginDefinition CreatePlugin(string assetsDir = "assets", string codeDir = "src") =>
        new("icicle.content", register: CreateProjectSources(assetsDir, codeDir));

    private static string EnsureDirPrefix(string dir) => dir.EndsWith('/') ? dir : dir + "/";
}
