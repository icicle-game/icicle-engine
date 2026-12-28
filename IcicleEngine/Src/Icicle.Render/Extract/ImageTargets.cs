using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Render.Extract;

/// <summary>Render-to-texture (<c>icicle.image:&lt;id&gt;</c>) copy feature and graph dependency tracking.</summary>
public static class ImageTargets
{
    private sealed class CopyFeature(Func<TexturePages> getPages) : IViewFeature
    {
        public string Id => PublishedResources.Image;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After => null;
        public IReadOnlyList<string> Publishes { get; } = [PublishedResources.Image];

        public void Setup(IGraphBuilder graph, ViewContext view)
        {
            var pages = getPages();
            var into = graph.ImportTexture("pages", pages.RenderTargetTexture);
            if (view.Options.TryGetValue("copy", out var copy) && copy is false)
            {
                graph.Publish(PublishedResources.Image, into);
                return;
            }
            pages.MarkRenderTargetsWritten();
            var layer = view.Options.TryGetValue("layer", out var raw) && raw is int l ? (uint)l : 0u;
            graph.CopyPass(
                "copy",
                new PassDeclaration
                {
                    Reads = [GraphAccess.Read(view.Target, GraphTextureUsage.CopySrc)],
                    Writes = [GraphAccess.Write(into, GraphTextureUsage.CopyDst)],
                },
                (encoder, r) =>
                {
                    var src = r.Texture(view.Target);
                    encoder.CopyTextureToTexture(
                        new GpuTexelCopyTextureInfo { Texture = src },
                        new GpuTexelCopyTextureInfo { Texture = r.Texture(into), Origin = new GpuOrigin3D(0, 0, layer) },
                        new GpuExtent3D(src.Width, src.Height, 1));
                });
            graph.Publish(PublishedResources.Image, into);
        }
    }

    public static IViewFeature CreateCopyFeature(Func<TexturePages> getPages) => new CopyFeature(getPages);

    /// <summary>Wraps views with initial transparent clears for image targets and appends <c>image-&lt;id&gt;</c> copy views.</summary>
    public static List<RenderView> WithImageCopies(
        IReadOnlyList<RenderView> views,
        IReadOnlyDictionary<int, IGpuTexture> images)
    {
        if (images.Count == 0) return [.. views];
        // Texture Table layers are assigned by ascending image id, not dictionary order.
        var pages = images.OrderBy(static kv => kv.Key).ToList();
        var result = new List<RenderView>(views.Count + pages.Count);
        for (var i = 0; i < views.Count; i++)
        {
            var view = views[i];
            var layer = -1;
            for (var p = 0; p < pages.Count; p++)
            {
                if (ReferenceEquals(pages[p].Value, view.Target)) { layer = p; break; }
            }
            if (layer < 0)
            {
                result.Add(view);
                continue;
            }
            var first = true;
            for (var k = 0; k < i; k++)
            {
                if (ReferenceEquals(views[k].Target, view.Target)) { first = false; break; }
            }
            var run = first ? view with { Clear = new GpuColor(0, 0, 0, 0) } : view;
            if (first) CameraView.Attach(view, run);
            result.Add(run);

            var hasLater = false;
            for (var k = i + 1; k < views.Count; k++)
            {
                if (ReferenceEquals(views[k].Target, view.Target)) { hasLater = true; break; }
            }
            if (!hasLater)
            {
                var copyPath = new RenderPath(
                    PublishedResources.Image,
                    [PublishedResources.Image],
                    new Dictionary<string, object?>(StringComparer.Ordinal) { ["layer"] = layer });
                result.Add(new RenderView($"image-{pages[layer].Key}", copyPath, view.Target));
            }
        }
        return result;
    }

    private static readonly RenderPath PublishOnly = new(
        PublishedResources.Image,
        [PublishedResources.Image],
        new Dictionary<string, object?>(StringComparer.Ordinal) { ["copy"] = false });

    /// <summary>
    /// The Views a Capture draws: <paramref name="views"/> without those that draw into an image, after one publish-only
    /// <c>image-&lt;id&gt;</c> View per image, so the rest sample every image as the last Window Frame left it.
    /// </summary>
    public static List<RenderView> ForCapture(
        IReadOnlyList<RenderView> views,
        IReadOnlyDictionary<int, IGpuTexture> images)
    {
        var result = new List<RenderView>(images.Count + views.Count);
        foreach (var (id, image) in images)
            result.Add(new RenderView($"image-{id}", PublishOnly, image));
        foreach (var view in views)
        {
            if (!images.Values.Any(image => ReferenceEquals(image, view.Target)))
                result.Add(view);
        }
        return result;
    }

    public static List<GraphAccess> ImageReads(
        IGraphBuilder graph,
        string viewId,
        IEnumerable<int> imageIds,
        IReadOnlyList<CameraView> views,
        IReadOnlyDictionary<int, IGpuTexture>? images,
        Func<string, uint> handleOf,
        bool shadow = false)
    {
        var reads = new List<GraphAccess>();
        if (images is null || images.Count == 0) return reads;
        var at = -1;
        for (var i = 0; i < views.Count; i++)
        {
            if (views[i].Id == viewId) { at = i; break; }
        }
        if (at < 0) return reads;
        var self = views[at];
        var seen = new HashSet<int>();
        foreach (var image in imageIds)
        {
            if (!seen.Add(image)) continue;
            if (!images.TryGetValue(image, out var tex)) continue;
            var last = -1;
            for (var i = views.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(views[i].Target, tex)) { last = i; break; }
            }
            if (last < 0) continue;
            // A light draws its casters in every View, so no order of the Cameras can suit them all. A shadow pass writes only
            // depth, so it samples what the Image held before this View, whether this one or a later one renders to it.
            if (shadow && last >= at) continue;
            var named = $"image {image} (Texture Handle {handleOf($"icicle.image:{image}")})";
            if (ReferenceEquals(self.Target, tex))
                throw new InvalidOperationException($"View \"{viewId}\" samples {named}, which it renders to.");
            if (last > at)
            {
                var writer = views[last];
                throw new InvalidOperationException(
                    $"View \"{viewId}\" samples {named} before View \"{writer.Id}\" renders it; give Camera {writer.Camera.Raw} a lower order than Camera {self.Camera.Raw}.");
            }
            reads.Add(GraphAccess.Read(graph.Published<GraphTexture>(PublishedResources.Image, $"image-{image}"), GraphTextureUsage.Sampled));
        }
        return reads;
    }
}
