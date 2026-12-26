using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Gi;
using Icicle.Render.Textures;

namespace Icicle.Render.Extract;

internal readonly record struct ThumbnailDrawResult(RgbaImage? Image, IGpuTexture? Texture, int Width, int Height);

/// <summary>Bounded LRU cache retaining shared rendered thumbnail GPU textures and disposing evicted entries.</summary>
public sealed class ThumbnailTextureCache : IDisposable
{
    private sealed record Entry(string Key, (uint Handle, int Generation)[] Stamps, int Size, IGpuTexture Texture);

    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private bool _disposed;

    public ThumbnailTextureCache(int capacity = Thumbnailers.MaxSharedTextures)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    public int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    public void Publish(string key, (uint Handle, int Generation)[] stamps, int size, IGpuTexture texture)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(stamps);
        ArgumentNullException.ThrowIfNull(texture);

        List<IGpuTexture>? toDispose = null;
        lock (_gate)
        {
            if (_disposed)
            {
                toDispose = [texture];
            }
            else
            {
                if (_entries.Remove(key, out var existing))
                {
                    _lru.Remove(existing);
                    if (!ReferenceEquals(existing.Value.Texture, texture))
                        (toDispose ??= []).Add(existing.Value.Texture);
                }

                var node = new LinkedListNode<Entry>(new Entry(key, stamps, size, texture));
                _lru.AddFirst(node);
                _entries[key] = node;

                while (_entries.Count > _capacity && _lru.Last is { } victim)
                {
                    _lru.RemoveLast();
                    _entries.Remove(victim.Value.Key);
                    if (!ReferenceEquals(victim.Value.Texture, texture))
                        (toDispose ??= []).Add(victim.Value.Texture);
                }
            }
        }

        if (toDispose is not null)
        {
            foreach (var old in toDispose)
                Thumbnailers.DisposeTexture(old);
        }
    }

    public IGpuTexture? TryGet(string key, AssetStore store, int? requiredSize = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(store);

        lock (_gate)
        {
            if (_disposed || !_entries.TryGetValue(key, out var node))
                return null;
            var entry = node.Value;
            if (requiredSize.HasValue && entry.Size != requiredSize.Value)
                return null;
            if (!IsCurrent(store, entry.Stamps))
                return null;
            if (!ReferenceEquals(_lru.First, node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
            return entry.Texture;
        }
    }

    public void Dispose()
    {
        IGpuTexture[] all;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = new IGpuTexture[_entries.Count];
            var i = 0;
            foreach (var node in _entries.Values)
                all[i++] = node.Value.Texture;
            _entries.Clear();
            _lru.Clear();
        }
        foreach (var tex in all)
            Thumbnailers.DisposeTexture(tex);
    }

    private static bool IsCurrent(AssetStore store, (uint Handle, int Generation)[] stamps)
    {
        for (var i = 0; i < stamps.Length; i++)
        {
            var (handle, generation) = stamps[i];
            var info = store.GetInfo(handle);
            if (info is null ||
                info.Generation != generation ||
                info.State is AssetState.Loading or AssetState.Released or AssetState.Failed)
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>Draws thumbnails for one Asset Kind (<see cref="Id"/>) without modifying the World.</summary>
public sealed class ThumbnailerEntry : IDefinedEntry
{
    public static readonly RegistryKind<ThumbnailerEntry> RegistryKind = new(
        "icicle.thumbnailer",
        [Verb.Add, Verb.Replace, Verb.Disable]);

    private readonly Func<App, uint, int, bool, Task<ThumbnailDrawResult>> _draw;

    public ThumbnailerEntry(string id, Func<App, uint, int, Task<RgbaImage>> draw)
    {
        Id = id;
        _draw = async (app, asset, size, _) =>
        {
            var img = await draw(app, asset, size).ConfigureAwait(false);
            return new ThumbnailDrawResult(img, null, img.Width, img.Height);
        };
    }

    internal ThumbnailerEntry(string id, Func<App, uint, int, bool, Task<ThumbnailDrawResult>> draw)
    {
        Id = id;
        _draw = draw;
    }

    public string Id { get; }
    public IRegistryKind Kind => RegistryKind;

    public async Task<RgbaImage> DrawAsync(App app, uint asset, int size)
    {
        var result = await _draw(app, asset, size, true).ConfigureAwait(false);
        if (result.Texture is not null)
            Thumbnailers.DisposeTexture(result.Texture);
        return result.Image ?? new RgbaImage(result.Width, result.Height, new byte[4 * result.Width * result.Height]);
    }

    internal Task<ThumbnailDrawResult> DrawAsync(App app, uint asset, int size, bool needPixels) =>
        _draw(app, asset, size, needPixels);

    public void Apply(IAppBuilder app) => app.Add(RegistryKind, this);
}

/// <summary>Thumbnail registry helpers, built-in <c>icicle.texture</c> thumbnailer, generation cache, and <c>render.thumbnail</c> RPC.</summary>
public static class Thumbnailers
{
    public const int MaxSharedTextures = 128;
    public const string SharedTexturePrefix = "thumbnail:";

    private sealed record CacheEntry(string Generations, RgbaImage Image);

    private static readonly ConditionalWeakTable<AssetStore, Dictionary<string, CacheEntry>> DrawnByStore = new();

    public static string SharedTextureKey(string reference) => $"{SharedTexturePrefix}{reference}";

    /// <summary>Returns the retained shared GPU thumbnail texture for <paramref name="reference"/> when still current.</summary>
    public static IGpuTexture? GetSharedTexture(App app, string reference)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (string.IsNullOrEmpty(reference)) return null;
        var state = TryGetLiveState(app);
        if (state is null) return null;
        string canonical;
        try
        {
            canonical = app.Assets.CanonicalRef(reference);
        }
        catch (Exception)
        {
            return null;
        }
        return state.ThumbnailTextures.TryGet(SharedTextureKey(canonical), app.Assets);
    }

    internal static void DisposeTexture(IGpuTexture texture)
    {
        texture.Destroy();
        texture.Dispose();
    }

    private static RendererState? TryGetLiveState(App app)
    {
        var renderer = app.World.GetObjectResource<Renderer>(Renderer.Resource);
        if (renderer is null) return null;
        var state = Renderer.StateOf(renderer);
        return state.IsDown ? null : state;
    }

    private static IGpuTexture UploadTexture(GpuSession session, string label, RgbaImage image)
    {
        var w = (uint)Math.Max(1, image.Width);
        var h = (uint)Math.Max(1, image.Height);
        var texture = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = label,
            Size = new GpuExtent3D(w, h, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
        });
        try
        {
            session.Device.Queue.WriteTexture(
                new GpuTexelCopyTextureInfo { Texture = texture },
                image.Pixels,
                new GpuTexelCopyBufferLayout { BytesPerRow = w * 4u },
                new GpuExtent3D(w, h, 1));
            return texture;
        }
        catch
        {
            DisposeTexture(texture);
            throw;
        }
    }

    public static ThumbnailerEntry TextureThumbnailer { get; } = new(
        "icicle.texture",
        static (app, asset, size) =>
        {
            var store = app.Assets;
            var baked = store.GetData<BakedTexture>(asset)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "Texture asset data is unavailable.");
            var (sw, sh) = baked.SourceSize;
            var scale = Math.Min(1.0, (double)size / Math.Max(1, Math.Max(sw, sh)));
            var mip0 = baked.EffectiveFormat.IsCompressed()
                ? BlockTextureCodec.Decode(baked.Levels[0], baked.Width, baked.Height, baked.EffectiveFormat)
                : baked.Levels[0];
            var level = new RgbaImage(baked.Width, baked.Height, mip0);
            return Task.FromResult(PngEncoder.Resize(
                level,
                Math.Max(1, (int)Math.Round(sw * scale)),
                Math.Max(1, (int)Math.Round(sh * scale))));
        });

    public static ThumbnailerEntry EnvMapThumbnailer { get; } = new(
        "icicle.envMap",
        static (app, asset, size) =>
        {
            var baked = app.Assets.GetData<BakedEnvMap>(asset)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "Environment asset data is unavailable.");
            var w = Math.Max(1, size);
            var h = Math.Max(1, size / 2);
            var pixels = new byte[w * h * 4];
            var mip0 = baked.Levels[0];
            var octSize = baked.Size;
            var maxRange = baked.MaxRange;

            static byte LinearToSrgbByte(float c)
            {
                var mapped = MathF.Max(0f, c) / (1f + MathF.Max(0f, c));
                var s = mapped <= 0.0031308f ? mapped * 12.92f : 1.055f * MathF.Pow(mapped, 1f / 2.4f) - 0.055f;
                return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
            }

            for (var y = 0; y < h; y++)
            {
                var theta = ((y + 0.5f) / h) * MathF.PI;
                var sinT = MathF.Sin(theta);
                var cosT = MathF.Cos(theta);
                for (var x = 0; x < w; x++)
                {
                    var u = (x + 0.5f) / w;
                    var phi = (u - 0.5f) * 2f * MathF.PI;
                    var dir = new Vector3(sinT * MathF.Sin(phi), cosT, -sinT * MathF.Cos(phi));
                    var oct = EnvMapCache.OctEncode(dir);
                    var ox = Math.Clamp((int)MathF.Floor((oct.X * 0.5f + 0.5f) * octSize), 0, octSize - 1);
                    var oy = Math.Clamp((int)MathF.Floor((oct.Y * 0.5f + 0.5f) * octSize), 0, octSize - 1);
                    var src = (oy * octSize + ox) * 4;
                    var (lr, lg, lb) = LightmapUv.DecodeRgbm(mip0[src], mip0[src + 1], mip0[src + 2], mip0[src + 3], maxRange);
                    var dst = (y * w + x) * 4;
                    pixels[dst] = LinearToSrgbByte(lr);
                    pixels[dst + 1] = LinearToSrgbByte(lg);
                    pixels[dst + 2] = LinearToSrgbByte(lb);
                    pixels[dst + 3] = 255;
                }
            }
            return Task.FromResult(new RgbaImage(w, h, pixels));
        });

    private static (uint Handle, int Generation)[]? GenerationStampsOf(AssetStore store, uint asset)
    {
        var seen = new HashSet<uint>();
        var order = new List<uint>();
        void Visit(uint h)
        {
            if (!seen.Add(h)) return;
            order.Add(h);
            foreach (var dep in store.DependsOn(h)) Visit(dep);
        }
        Visit(asset);

        var stamps = new (uint Handle, int Generation)[order.Count];
        for (var i = 0; i < order.Count; i++)
        {
            var h = order[i];
            var info = store.GetInfo(h);
            if (info is null || info.State == AssetState.Loading) return null;
            stamps[i] = (h, info.Generation);
        }
        return stamps;
    }

    private static string? FormatGenerations(AssetStore store, (uint Handle, int Generation)[]? stamps)
    {
        if (stamps is null) return null;
        var sb = new StringBuilder();
        for (var i = 0; i < stamps.Length; i++)
        {
            var (h, gen) = stamps[i];
            var info = store.GetInfo(h);
            if (info is null) return null;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(info.Ref).Append('@').Append(gen);
        }
        return sb.ToString();
    }

    private static uint ReadyAsset(AssetStore store, string assetRef)
    {
        const string stepHint = "Step the App until asset.info says it is ready.";
        var handle = store.Lookup(assetRef);
        if (handle is not uint h)
        {
            var known = store.GetEntries().Select(static e => e.Ref);
            throw IcicleError.UnknownName(
                "requested Asset",
                assetRef,
                known,
                "ref",
                $"Call asset.load {{\"ref\": \"{assetRef}\"}}, then {stepHint.ToLowerInvariant()}");
        }
        var info = store.GetInfo(h)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, $"Asset \"{assetRef}\" has no info.");
        if (info.State == AssetState.Ready) return h;

        var why = info.State switch
        {
            AssetState.Failed => $"failed to load: {info.Error}",
            AssetState.Released => "was released",
            AssetState.Loading => "is still loading",
            _ => "has a request yet to take effect",
        };
        var hint = info.State is AssetState.Failed or AssetState.Released
            ? $"Call asset.load, then {stepHint}"
            : stepHint;
        throw new IcicleError(IcicleErrorCodes.BadState, $"Asset \"{assetRef}\" {why}.", hint: hint);
    }

    public static InspectionMethodDefinition ThumbnailMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "render.thumbnail",
        "Draws a ready Asset as a Thumbnail at most size pixels a side, cached per size and dependency generations.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("ref"),
            ["properties"] = new JsonObject
            {
                ["ref"] = new JsonObject { ["type"] = "string" },
                ["size"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = CaptureService.PreviewMaxSide },
                ["path"] = new JsonObject { ["type"] = "string" },
                ["inline"] = new JsonObject { ["const"] = "preview" },
                ["file"] = new JsonObject { ["const"] = false },
                ["skipPng"] = new JsonObject { ["type"] = "boolean" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        async (args, ctx) =>
        {
            var app = ctx.App;
            var write = RenderJson.OptBool(args, "file") ?? true;
            var inline = RenderJson.OptString(args, "inline");
            var skipPng = RenderJson.OptBool(args, "skipPng") ?? false;
            var wantInline = string.Equals(inline, "preview", StringComparison.Ordinal);
            var needPixels = write || (wantInline && !skipPng);
            if (!write && !wantInline && !skipPng)
            {
                throw IcicleError.InvalidParams("inline", "must be \"preview\" when \"file\" is false, or the image goes nowhere");
            }

            var writeImage = write ? CaptureService.ImageWriterOf(app.Host) : null;

            var size = RenderJson.OptInt(args, "size") ?? 128;
            if (size < 1 || size > CaptureService.PreviewMaxSide)
                throw IcicleError.InvalidParams("size", $"must be an integer in [1, {CaptureService.PreviewMaxSide}]");

            var rawRef = RenderJson.OptString(args, "ref")
                ?? throw IcicleError.InvalidParams("ref", "must be a string");
            var store = app.Assets;
            string canonical;
            try
            {
                canonical = store.CanonicalRef(rawRef);
            }
            catch (Exception ex)
            {
                throw IcicleError.InvalidParams("ref", $"is invalid: {ex.Message}");
            }

            var colon = canonical.IndexOf(':');
            if (colon <= 0 || colon == canonical.Length - 1)
                throw IcicleError.InvalidParams("ref", "must be \"<kind>:<path>\"");
            var parsedKind = canonical[..colon];
            var parsedPath = canonical[(colon + 1)..];
            var enabledEntries = app.Registry.GetEntries(ThumbnailerEntry.RegistryKind)
                .Where(static e => e.Enabled)
                .ToArray();
            var thumbnailer = enabledEntries.FirstOrDefault(e => string.Equals(e.Id, parsedKind, StringComparison.Ordinal))?.Value;
            if (thumbnailer is null)
            {
                throw IcicleError.UnknownName(
                    "Thumbnailer for Asset Kind",
                    parsedKind,
                    enabledEntries.Select(static e => e.Id),
                    "ref");
            }

            var handle = ReadyAsset(store, canonical);
            var info = store.GetInfo(handle)!;
            var assetPath = info.Path ?? parsedPath;
            string? path = write
                ? RenderJson.OptString(args, "path") ?? CaptureService.OwnedPath(
                    $".icicle/thumbnails/{parsedKind}",
                    $"{assetPath.Replace('#', '/')}.{size}",
                    "ref")
                : null;

            var sharedKey = SharedTextureKey(canonical);
            var renderState = TryGetLiveState(app);
            var stamps = GenerationStampsOf(store, handle);
            if (!needPixels && renderState is not null && stamps is not null &&
                renderState.ThumbnailTextures.TryGet(sharedKey, store, size) is { } cachedTex)
            {
                return new JsonObject
                {
                    ["ref"] = canonical,
                    ["generation"] = info.Generation,
                    ["width"] = (int)cachedTex.Width,
                    ["height"] = (int)cachedTex.Height,
                    ["shared"] = true,
                    ["cached"] = true,
                };
            }

            var cache = DrawnByStore.GetValue(store, static _ => new Dictionary<string, CacheEntry>(StringComparer.Ordinal));
            var cacheKey = $"{canonical} {size}";
            var generations = FormatGenerations(store, stamps);
            var hit = generations is not null && cache.TryGetValue(cacheKey, out var entry) && string.Equals(entry.Generations, generations, StringComparison.Ordinal);

            RgbaImage? image;
            int width;
            int height;
            var shared = false;
            if (hit)
            {
                var cachedImage = cache[cacheKey].Image;
                image = cachedImage;
                width = cachedImage.Width;
                height = cachedImage.Height;
                if (renderState is not null && !renderState.IsDown && stamps is not null)
                {
                    if (renderState.ThumbnailTextures.TryGet(sharedKey, store, size) is null)
                        renderState.ThumbnailTextures.Publish(sharedKey, stamps, size, UploadTexture(renderState.Session, sharedKey, cachedImage));
                    shared = true;
                }
            }
            else
            {
                var drawn = await thumbnailer.DrawAsync(app, handle, size, needPixels).ConfigureAwait(false);
                image = drawn.Image;
                width = drawn.Width;
                height = drawn.Height;
                shared = ctx.BetweenSteps(() =>
                {
                    var published = false;
                    if (renderState is not null && !renderState.IsDown && stamps is not null)
                    {
                        if (drawn.Texture is { } gpuTex)
                        {
                            renderState.ThumbnailTextures.Publish(sharedKey, stamps, size, gpuTex);
                            published = true;
                        }
                        else if (drawn.Image is { } img)
                        {
                            renderState.ThumbnailTextures.Publish(sharedKey, stamps, size, UploadTexture(renderState.Session, sharedKey, img));
                            published = true;
                        }
                    }
                    else if (drawn.Texture is { } orphan)
                    {
                        DisposeTexture(orphan);
                    }
                    if (generations is not null && drawn.Image is { } cachedImg)
                        cache[cacheKey] = new CacheEntry(generations, cachedImg);
                    return published;
                });
            }

            if (!needPixels)
            {
                var fastRes = new JsonObject
                {
                    ["ref"] = canonical,
                    ["generation"] = info.Generation,
                    ["width"] = width,
                    ["height"] = height,
                    ["shared"] = shared,
                };
                if (hit) fastRes["cached"] = true;
                return fastRes;
            }

            var finalImage = image ?? new RgbaImage(width, height, new byte[4 * width * height]);
            if (writeImage is not null) await writeImage(path!, finalImage).ConfigureAwait(false);

            var res = new JsonObject
            {
                ["ref"] = canonical,
                ["generation"] = info.Generation,
                ["width"] = finalImage.Width,
                ["height"] = finalImage.Height,
                ["pixelHash"] = PngEncoder.Fnv1aHex(finalImage.Pixels),
            };
            if (path is not null) res["path"] = path;
            if (hit) res["cached"] = true;
            if (wantInline)
            {
                res["preview"] = new JsonObject
                {
                    ["width"] = finalImage.Width,
                    ["height"] = finalImage.Height,
                    ["base64"] = Convert.ToBase64String(PngEncoder.Encode(finalImage)),
                };
            }
            return res;
        },
        writeParams: ["path"]);
}
