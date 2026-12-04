using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Textures;

namespace Icicle.Render.Extract;

/// <summary>Draws thumbnails for one Asset Kind (<see cref="Id"/>) without modifying the World.</summary>
public sealed class ThumbnailerEntry(string id, Func<App, uint, int, Task<RgbaImage>> draw) : IDefinedEntry
{
    public static readonly RegistryKind<ThumbnailerEntry> RegistryKind = new(
        "icicle.thumbnailer",
        [Verb.Add, Verb.Replace, Verb.Disable]);

    public string Id { get; } = id;
    public IRegistryKind Kind => RegistryKind;

    public Task<RgbaImage> DrawAsync(App app, uint asset, int size) => draw(app, asset, size);
    public void Apply(IAppBuilder app) => app.Add(RegistryKind, this);
}

/// <summary>Thumbnail registry helpers, built-in <c>icicle.texture</c> thumbnailer, generation cache, and <c>render.thumbnail</c> RPC.</summary>
public static class Thumbnailers
{
    private sealed record CacheEntry(string Generations, RgbaImage Image);

    private static readonly ConditionalWeakTable<AssetStore, Dictionary<string, CacheEntry>> DrawnByStore = new();

    public static ThumbnailerEntry TextureThumbnailer { get; } = new(
        "icicle.texture",
        static (app, asset, size) =>
        {
            var store = app.Assets;
            var baked = store.GetData<BakedTexture>(asset)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "Texture asset data is unavailable.");
            var (sw, sh) = baked.SourceSize;
            var scale = Math.Min(1.0, (double)size / Math.Max(1, Math.Max(sw, sh)));
            var level = new RgbaImage(baked.Width, baked.Height, baked.Levels[0]);
            return Task.FromResult(PngEncoder.Resize(
                level,
                Math.Max(1, (int)Math.Round(sw * scale)),
                Math.Max(1, (int)Math.Round(sh * scale))));
        });

    private static string? GenerationsOf(AssetStore store, uint asset)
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

        var sb = new StringBuilder();
        foreach (var h in order)
        {
            var info = store.GetInfo(h);
            if (info is null || info.State == AssetState.Loading) return null;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(info.Ref).Append('@').Append(info.Generation);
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
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        async (args, ctx) =>
        {
            var app = ctx.App;
            var write = RenderJson.OptBool(args, "file") ?? true;
            var inline = RenderJson.OptString(args, "inline");
            if (!write && !string.Equals(inline, "preview", StringComparison.Ordinal))
            {
                throw IcicleError.InvalidParams("inline", "must be \"preview\" when \"file\" is false, or the image goes nowhere");
            }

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

            var cache = DrawnByStore.GetValue(store, static _ => new Dictionary<string, CacheEntry>(StringComparer.Ordinal));
            var cacheKey = $"{canonical} {size}";
            var generations = GenerationsOf(store, handle);
            var hit = generations is not null && cache.TryGetValue(cacheKey, out var entry) && string.Equals(entry.Generations, generations, StringComparison.Ordinal);
            var image = hit ? cache[cacheKey].Image : await thumbnailer.DrawAsync(app, handle, size).ConfigureAwait(false);
            if (generations is not null) cache[cacheKey] = new CacheEntry(generations, image);
            if (path is not null) await CaptureService.WritePngAsync(app.Host, path, image).ConfigureAwait(false);

            var res = new JsonObject
            {
                ["ref"] = canonical,
                ["generation"] = info.Generation,
                ["width"] = image.Width,
                ["height"] = image.Height,
                ["pixelHash"] = PngEncoder.Fnv1aHex(image.Pixels),
            };
            if (path is not null) res["path"] = path;
            if (hit) res["cached"] = true;
            if (string.Equals(inline, "preview", StringComparison.Ordinal))
            {
                res["preview"] = new JsonObject
                {
                    ["width"] = image.Width,
                    ["height"] = image.Height,
                    ["base64"] = Convert.ToBase64String(PngEncoder.Encode(image)),
                };
            }
            return res;
        },
        writeParams: ["path"]);
}
