using System.Collections.Frozen;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Inspector;
using Icicle.Gpu;
using Icicle.UI;

namespace Icicle.Editor.Assets;

/// <summary>Thumbnail image backed by either a texture of the App <paramref name="Owner"/> or decoded RGBA pixels, and a cache key.</summary>
public sealed record ThumbnailImage(RgbaImage Pixels, string CacheKey, IGpuTexture? Texture = null, string? Owner = null)
{
    /// <summary>What a node shows. A texture is looked up again in every frame, because its App may have been rebuilt since the node was.</summary>
    public UiImageSource ToImageSource() => Owner is not null
        ? UiImageSource.FromWindowTexture(Owner, CacheKey)
        : UiImageSource.FromPixels(Pixels, CacheKey);
}

/// <summary>
/// Sequentially requests thumbnails from the hosted App via <c>asset.load</c> + <c>render.thumbnail</c>,
/// retrying while an asset finishes loading, and evicting entries when source files change or the App resets.
/// </summary>
public sealed class AssetThumbnails
{
    public const int DefaultSize = 128;
    public const int DefaultMaxTries = 40;
    public const int DefaultRetryDelayMs = 250;

    private static readonly FrozenSet<string> DrawnKinds =
        new[] { "icicle.material", "icicle.texture", "icicle.envMap", "icicle.mesh", "icicle.scene" }.ToFrozenSet(StringComparer.Ordinal);

    private readonly AppSession _app;
    private readonly Action _changed;
    private readonly Func<string, IGpuTexture?>? _sharedTexture;
    private readonly int _maxTries;
    private readonly int _retryDelayMs;
    private readonly Dictionary<string, ThumbnailImage?> _images = new(StringComparer.Ordinal);
    private readonly Queue<string> _queue = new();
    private bool _busy;

    public AssetThumbnails(
        AppSession app,
        AssetCatalogue assets,
        Action changed,
        int maxTries = DefaultMaxTries,
        int retryDelayMs = DefaultRetryDelayMs,
        Func<string, IGpuTexture?>? sharedTexture = null)
    {
        _app = app ?? throw new ArgumentNullException(nameof(app));
        ArgumentNullException.ThrowIfNull(assets);
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        _sharedTexture = sharedTexture;
        _maxTries = Math.Max(1, maxTries);
        _retryDelayMs = Math.Max(0, retryDelayMs);

        _app.OnReplaced(() =>
        {
            _images.Clear();
            _queue.Clear();
        });
        assets.OnChanged(paths =>
        {
            if (paths.Count == 0) return;
            var files = new HashSet<string>(paths, StringComparer.Ordinal);
            var stale = _images.Keys.Where(r => files.Contains(Paths.FileOf(Paths.RefPath(r)))).ToList();
            foreach (var r in stale) _images.Remove(r);
            if (stale.Count > 0) _changed();
        });
    }

    // By path, never by Asset Id: a changed file is told by its path.
    private static string? ReferenceFor(string kind, string path)
    {
        if (string.Equals(kind, "icicle.gltf", StringComparison.Ordinal))
            return $"icicle.scene:{path}#scene";
        return DrawnKinds.Contains(kind) ? $"{kind}:{path}" : null;
    }

    /// <summary>The thumbnail of a file, or null until it is drawn and for a <paramref name="kind"/> that has none.</summary>
    public ThumbnailImage? Get(string kind, string path)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(path);
        if (ReferenceFor(kind, path) is not { } reference) return null;
        if (!_images.TryGetValue(reference, out var image))
        {
            if (_sharedTexture?.Invoke(reference) is { } shared)
            {
                var wrapped = OfTexture(shared, reference);
                _images[reference] = wrapped;
                return wrapped;
            }
            Enqueue(reference);
            return null;
        }
        if (image?.Texture is not null && _sharedTexture is not null)
        {
            var current = _sharedTexture(reference);
            if (ReferenceEquals(current, image.Texture))
                return image;
            if (current is not null)
            {
                var refreshed = OfTexture(current, reference);
                _images[reference] = refreshed;
                return refreshed;
            }
            // Shared GPU texture was evicted or invalidated; re-request instead of sampling a disposed texture.
            Enqueue(reference);
            return null;
        }
        return image;
    }

    private ThumbnailImage OfTexture(IGpuTexture texture, string reference) =>
        new(new RgbaImage((int)texture.Width, (int)texture.Height, []), $"thumbnail:{reference}", texture, _app.Id);

    private void Enqueue(string reference)
    {
        _images[reference] = null;
        _queue.Enqueue(reference);
        EditorAsync.Track(DrainAsync(), "thumbnails.drain");
    }

    private static bool IsPending(Exception ex) => ex is IcicleError { Code: "icicle.thumbnail_pending" };

    private async Task DrainAsync()
    {
        if (_busy || _queue.Count == 0) return;
        var reference = _queue.Dequeue();
        _busy = true;
        try
        {
            var image = await DrawAsync(reference);
            if (!_images.ContainsKey(reference)) return;
            _images[reference] = image;
            _changed();
        }
        catch (Exception ex) when (IsPending(ex))
        {
            // What it draws with is loading, which can take long the first time: the others go first.
            if (_images.ContainsKey(reference)) _queue.Enqueue(reference);
            await Task.Delay(_retryDelayMs);
        }
        catch (Exception ex)
        {
            // Keep kind icon when thumbnail rendering fails; report unexpected programming errors.
            EditorAsync.ReportIfUnexpected("thumbnails.draw", ex);
        }
        finally
        {
            _busy = false;
            if (_queue.Count > 0) EditorAsync.Track(DrainAsync(), "thumbnails.drain");
        }
    }

    private async Task<ThumbnailImage?> DrawAsync(string reference)
    {
        await _app.CallAsync("asset.load", new JsonObject { ["ref"] = reference });
        for (var tries = 1; ; tries++)
        {
            if (_sharedTexture?.Invoke(reference) is { } shared)
                return OfTexture(shared, reference);
            try
            {
                var req = new JsonObject
                {
                    ["ref"] = reference,
                    ["size"] = DefaultSize,
                    ["file"] = false,
                };
                if (_sharedTexture is not null)
                    req["skipPng"] = true;
                else
                    req["inline"] = "preview";
                var answer = await _app.CallAsync("render.thumbnail", req) as JsonObject;
                if (_sharedTexture is not null)
                {
                    if (_sharedTexture(reference) is { } produced)
                    {
                        return OfTexture(produced, reference);
                    }
                    if (answer?["preview"] is not JsonObject)
                    {
                        answer = await _app.CallAsync("render.thumbnail", new JsonObject
                        {
                            ["ref"] = reference,
                            ["size"] = DefaultSize,
                            ["inline"] = "preview",
                            ["file"] = false,
                        }) as JsonObject;
                    }
                }
                if (answer?["preview"] is not JsonObject preview ||
                    !JsonNodeHelpers.TryGetString(preview["base64"], out var base64))
                {
                    return null;
                }
                var hash = JsonNodeHelpers.TryGetString(answer["pixelHash"], out var ph) ? ph : string.Empty;
                return new ThumbnailImage(PngCodec.Decode(Convert.FromBase64String(base64)), $"thumbnail:{reference}:{hash}");
            }
            catch (Exception ex) when (!IsPending(ex) && (tries < _maxTries || ex is IcicleError or InvalidOperationException))
            {
                var info = await _app.CallAsync("asset.info", new JsonObject { ["ref"] = reference }) as JsonObject;
                var state = info is not null && JsonNodeHelpers.TryGetString(info["state"], out var s) ? s : null;
                // shortcut: polls on a timer while the asset loads; subscribe to asset.changes if needed later.
                if (tries >= _maxTries || string.Equals(state, "failed", StringComparison.Ordinal))
                    throw;
                if (_retryDelayMs > 0)
                    await Task.Delay(_retryDelayMs);
            }
        }
    }
}
