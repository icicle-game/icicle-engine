using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.ForwardPlus;

namespace Icicle.Render;

/// <summary>Snapshot of an <c>icicle.Projection</c> component.</summary>
public sealed record ProjectionData
{
    public string Kind { get; init; } = "perspective";
    public float FovY { get; init; } = MathF.PI / 4f;
    public float Near { get; init; } = 0.1f;
    public float Far { get; init; } = 1000f;
    public string Scaling { get; init; } = "pixelsPerUnit";
    public float PixelsPerUnit { get; init; } = 100f;
    public float Height { get; init; } = 10f;
    public float[] Matrix { get; init; } = [.. ViewMath.Identity4x4];

    public static ProjectionData FromRecord(IReadOnlyDictionary<string, object?> rec) => new()
    {
        Kind = (string)rec["kind"]!,
        FovY = (float)rec["fovY"]!,
        Near = (float)rec["near"]!,
        Far = (float)rec["far"]!,
        Scaling = (string)rec["scaling"]!,
        PixelsPerUnit = (float)rec["pixelsPerUnit"]!,
        Height = (float)rec["height"]!,
        Matrix = (float[])rec["matrix"]!,
    };
}

/// <summary>Resolved upscaling settings attached to a 3D <see cref="CameraView"/>.</summary>
public sealed record ResolvedUpscaling(
    UpscaleKind Backend,
    string? RequestedBackend,
    UpscaleQuality Quality,
    float RenderScale,
    float Sharpness,
    float MipBias,
    int JitterPhaseCount,
    bool Temporal);

/// <summary>What a Camera shows in this frame: where it looks from, how, and into which picture.</summary>
public sealed record CameraView
{
    public static readonly Entity NoCamera = Entity.None;

    private static readonly ConditionalWeakTable<RenderView, CameraView> Attachments = new();

    public required string Id { get; init; }
    public required Entity Camera { get; init; }
    /// <summary>The id of the window that the Camera draws into; null when it draws into an image.</summary>
    public string? Window { get; init; }
    /// <summary>The Render Path that draws the View.</summary>
    public required RenderPath Path { get; init; }
    public required IGpuTexture Target { get; init; }
    public int Order { get; init; }
    /// <summary>The part of the window or image that the Camera fills, in pixels from the top left.</summary>
    public required (int X, int Y, int Width, int Height) Viewport { get; init; }
    /// <summary>The size in pixels that an interface is laid out for, and then made to fit <see cref="Viewport"/>; null when it is laid out for that.</summary>
    public (int Width, int Height)? LaidOutFor { get; init; }
    public float[]? ClearColor { get; init; }
    /// <summary>The projection matrix as 16 numbers, column after column, from the space of the Camera to the picture.</summary>
    public required float[] Projection { get; init; }
    /// <summary>The world matrix of the Camera as three rows of four numbers, with its position in 3, 7 and 11.</summary>
    public required float[] Transform { get; init; }
    public IReadOnlyList<string>? Ties { get; init; }
    public (uint Width, uint Height)? RenderSize { get; init; }
    public (float X, float Y)? JitterPx { get; init; }
    public float[]? JitteredProjection { get; init; }
    public float[]? PrevTransform { get; init; }
    public float[]? PrevProjection { get; init; }
    public bool ResetHistory { get; init; }
    /// <summary>What the Camera shows for now in place of what its own Components say; <see cref="Projection"/> has the angle already. Null when it never did.</summary>
    public CameraShown? Shown { get; init; }
    public ResolvedUpscaling? Upscaling { get; init; }
    /// <summary>What is drawn of the Scene; <see cref="ViewMode.Lit"/> is what a player sees.</summary>
    public ViewMode Mode { get; init; }

    /// <summary>Where in the world the View is seen from.</summary>
    public Vector3 Eye => new(Transform[3], Transform[7], Transform[11]);

    /// <summary>Whether the rays of the View are parallel, instead of parting from the eye.</summary>
    public bool IsOrthographic => MathF.Abs(Projection[11]) < 1e-5f && MathF.Abs(Projection[15] - 1f) < 1e-5f;

    /// <summary>The direction in the world the View looks along.</summary>
    public Vector3 Forward
    {
        get
        {
            var along = -new Vector3(Transform[2], Transform[6], Transform[10]);
            var length = along.Length();
            return length == 0f ? along : along / length;
        }
    }

    /// <summary>Builds a <see cref="RenderView"/> linked to this <see cref="CameraView"/> for <see cref="RenderGraph.Render"/>.</summary>
    public RenderView ToRenderView(GpuColor? clear = null)
    {
        var rv = new RenderView(Id, Path, Target, clear, Ties);
        Attachments.AddOrUpdate(rv, this);
        return rv;
    }

    public static CameraView FromContext(ViewContext ctx) =>
        Attachments.TryGetValue(ctx.View, out var cv)
            ? cv
            : throw new InvalidOperationException($"View \"{ctx.View.Id}\" is not a Camera's.");

    /// <summary>The Camera whose View is drawn now; false when no Camera is behind it, as with a preview.</summary>
    public static bool TryFromContext(ViewContext ctx, out CameraView? cv) =>
        Attachments.TryGetValue(ctx.View, out cv);

    /// <summary>Links a cloned <see cref="RenderView"/> (e.g. with <c>Clear</c> set) to the same <see cref="CameraView"/>.</summary>
    public static void Attach(RenderView from, RenderView to)
    {
        if (Attachments.TryGetValue(from, out var cv))
            Attachments.AddOrUpdate(to, cv);
    }
}

/// <summary>The pictures that Cameras draw into.</summary>
/// <param name="Windows">The picture of each window by its id.</param>
/// <param name="Paths">The Render Paths that Cameras may ask for.</param>
/// <param name="Images">The pictures of Cameras that draw into an image, by the number of the image; null without any.</param>
public sealed record ViewTargets(
    IReadOnlyDictionary<string, IGpuTexture> Windows,
    IReadOnlyList<RenderPath> Paths,
    IReadOnlyDictionary<int, IGpuTexture>? Images = null);

/// <summary>What a Camera of the window main draws, known also while that is hidden.</summary>
/// <param name="Viewport">The part of the window that the Camera fills: left, top, width and height, each from 0 to 1.</param>
internal readonly record struct MainCamera(Entity Entity, int Order, RenderPath Path, float[] Viewport, float[]? ClearColor)
{
    /// <summary>The part that the Camera fills of a picture of this size, in pixels from the top left.</summary>
    public (int X, int Y, int Width, int Height) PartOf(uint width, uint height)
    {
        var (x, y) = ((int)MathF.Round(Viewport[0] * width), (int)MathF.Round(Viewport[1] * height));
        return (x, y, (int)MathF.Round((Viewport[0] + Viewport[2]) * width) - x, (int)MathF.Round((Viewport[1] + Viewport[3]) * height) - y);
    }
}

/// <summary>What the window main shows, known also while it is hidden.</summary>
/// <param name="Scene">The Camera that shows the Scene, a 3D one before a 2D one; null without any.</param>
/// <param name="Interfaces">The Cameras that draw an interface over that, in the order in which they draw.</param>
internal sealed record MainCameras(MainCamera? Scene, IReadOnlyList<MainCamera> Interfaces)
{
    public static MainCameras None { get; } = new(null, []);
}

public enum ProjectionKind
{
    /// <summary>Things look smaller the farther away they are; <see cref="Projection.FovY"/> sets how much shows.</summary>
    Perspective,
    /// <summary>Things look equally large at any distance; <see cref="Projection.Scaling"/> sets how much shows.</summary>
    Orthographic,
    /// <summary>Only <see cref="Projection.Matrix"/> counts.</summary>
    Custom,
}

/// <summary>What decides how much an orthographic camera shows.</summary>
public enum OrthographicScaling
{
    /// <summary>A meter always takes as many pixels, so a larger window shows more.</summary>
    PixelsPerUnit,
    /// <summary>As many meters always fit from bottom to top, however large the window is.</summary>
    FixedHeight,
}

public enum CameraTarget
{
    /// <summary>The main window of the Game.</summary>
    Window,
    /// <summary>An Image Target, which Materials and Sprites can show.</summary>
    Image,
}

public enum CameraClear
{
    /// <summary>Fills the Viewport with <see cref="Camera.ClearColor"/>.</summary>
    Color,
    /// <summary>Leaves what earlier Cameras drew.</summary>
    None,
}

/// <summary>How a Camera maps the World to its picture.</summary>
[IcicleComponent("icicle.Projection")]
public partial struct Projection
{
    /// <summary>How distance changes the size of things.</summary>
    public ProjectionKind Kind;
    /// <summary>Angle that a <see cref="ProjectionKind.Perspective"/> Camera sees from bottom to top.</summary>
    [IcicleField(Unit = "rad")]
    public float FovY = MathF.PI / 4f;
    /// <summary>Distance before which nothing shows. It must be above 0 for <see cref="ProjectionKind.Perspective"/> and may be below 0 for <see cref="ProjectionKind.Orthographic"/>.</summary>
    [IcicleField(Unit = "m")]
    public float Near = 0.1f;
    /// <summary>Distance beyond which nothing shows.</summary>
    [IcicleField(Unit = "m")]
    public float Far = 1000f;
    /// <summary>What decides how much an <see cref="ProjectionKind.Orthographic"/> Camera shows.</summary>
    public OrthographicScaling Scaling;
    /// <summary>Pixels that a meter takes on the target, with the Scaling <see cref="OrthographicScaling.PixelsPerUnit"/>.</summary>
    public float PixelsPerUnit = 100f;
    /// <summary>How much shows from bottom to top, with the Scaling <see cref="OrthographicScaling.FixedHeight"/>.</summary>
    [IcicleField(Unit = "m")]
    public float Height = 10f;
    /// <summary>The matrix from view space to clip space of a <see cref="ProjectionKind.Custom"/> projection, column by column. Depth is 1 at the near plane and 0 at the far one.</summary>
    public Matrix4x4 Matrix = Matrix4x4.Identity;
}

/// <summary>Draws the World as its Entity sees it, looking along -Z with +Y up.</summary>
[IcicleComponent("icicle.Camera", Requires = [typeof(Projection), typeof(Transform)])]
public partial struct Camera
{
    /// <summary>Cameras with the same target draw from the lowest to the highest, each over those before it.</summary>
    public int Order;
    /// <summary>Where the picture goes.</summary>
    public CameraTarget Target;
    /// <summary>Number of the Image Target to draw, with the Target <see cref="CameraTarget.Image"/>. A Material shows it as <c>icicle.image:</c> and the number.</summary>
    public uint Image;
    /// <summary>Width of the Image Target in pixels; 0 takes that of the window. Cameras that share an Image Target must give the same.</summary>
    public uint Width;
    /// <summary>Height of the Image Target in pixels; 0 takes that of the window. Cameras that share an Image Target must give the same.</summary>
    public uint Height;
    /// <summary>The part of the target to draw into: x, y, width and height from its top left, as shares from 0 to 1.</summary>
    public Vector4 Viewport = new(0f, 0f, 1f, 1f);
    /// <summary>What is behind everything the Camera draws.</summary>
    public CameraClear Clear;

    /// <summary>The color behind everything, with the Clear <see cref="CameraClear.Color"/>. Where its alpha is below 1, earlier Cameras show through.</summary>
    [IcicleField(Color = true, Premultiplied = true)]
    public Vector4 ClearColor = new(0f, 0f, 0f, 1f);

    /// <summary>The Render Path that draws the picture: <c>icicle.forwardPlus</c> or <c>icicle.deferred</c> for 3D, <c>icicle.2d</c> for Sprites. An unknown one is an error.</summary>
    [IcicleField(RegistryKind = "icicle.renderPath")]
    public FixedString64 Path = "icicle.forwardPlus";

    /// <summary>In a game for several, the number of the player who sees its picture, from 1; 0 is for all. It is drawn on no other machine.</summary>
    public uint Player;
}

/// <summary><c>icicle.Camera</c>, <c>icicle.Projection</c>, reversed-Z projection math, and view extraction.</summary>
public static class CameraComponents
{
    public static ComponentDefinition<Projection> Projection => global::Icicle.Render.Projection.Definition;

    public static ComponentDefinition<Camera> Camera => global::Icicle.Render.Camera.Definition;

    /// <summary>Returns <see cref="ComponentInit"/> entries for a perspective 3D camera using <c>icicle.forwardPlus</c>.</summary>
    public static ComponentInit[] Camera3d(
        IReadOnlyDictionary<string, object?>? cameraFields = null,
        IReadOnlyDictionary<string, object?>? projectionFields = null)
    {
        var cam = new Dictionary<string, object?>(StringComparer.Ordinal) { ["path"] = "icicle.forwardPlus" };
        if (cameraFields is not null)
        {
            foreach (var (k, v) in cameraFields) cam[k] = v;
        }
        var proj = new Dictionary<string, object?>(StringComparer.Ordinal) { ["kind"] = "perspective" };
        if (projectionFields is not null)
        {
            foreach (var (k, v) in projectionFields) proj[k] = v;
        }
        return [new ComponentInit(Camera, cam), new ComponentInit(Projection, proj)];
    }

    /// <summary>Returns <see cref="ComponentInit"/> entries for an orthographic 2D camera using <c>icicle.2d</c>.</summary>
    public static ComponentInit[] Camera2d(
        IReadOnlyDictionary<string, object?>? cameraFields = null,
        IReadOnlyDictionary<string, object?>? projectionFields = null)
    {
        var cam = new Dictionary<string, object?>(StringComparer.Ordinal) { ["path"] = "icicle.2d" };
        if (cameraFields is not null)
        {
            foreach (var (k, v) in cameraFields) cam[k] = v;
        }
        var proj = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["kind"] = "orthographic",
            ["near"] = -1000f,
            ["far"] = 1000f,
        };
        if (projectionFields is not null)
        {
            foreach (var (k, v) in projectionFields) proj[k] = v;
        }
        return [new ComponentInit(Camera, cam), new ComponentInit(Projection, proj)];
    }

    /// <summary>Reversed-Z clip-from-view matrix (column-major <c>mat4x4f</c>): depth 1 at <c>near</c>, 0 at <c>far</c>.</summary>
    public static float[] ProjectionMatrix(ProjectionData p, float width, float height)
    {
        if (p.Kind == "custom") return [.. p.Matrix];
        var n = (double)p.Near;
        var f = (double)p.Far;
        if (p.Kind == "perspective")
        {
            var y = 1.0 / SimMath.Tan(p.FovY * 0.5);
            return
            [
                (float)(y * height / width), 0f, 0f, 0f,
                0f, (float)y, 0f, 0f,
                0f, 0f, (float)(n / (f - n)), -1f,
                0f, 0f, (float)((n * f) / (f - n)), 0f,
            ];
        }
        var halfHeight = p.Scaling == "pixelsPerUnit" ? height * 0.5 / p.PixelsPerUnit : p.Height * 0.5;
        var halfWidth = halfHeight * width / height;
        return
        [
            (float)(1.0 / halfWidth), 0f, 0f, 0f,
            0f, (float)(1.0 / halfHeight), 0f, 0f,
            0f, 0f, (float)(1.0 / (f - n)), 0f,
            0f, 0f, (float)(f / (f - n)), 1f,
        ];
    }

    /// <summary>Computes column-major <c>projection * inverse(worldFromView)</c>.</summary>
    public static float[] ClipFromWorld(ReadOnlySpan<float> projection, ReadOnlySpan<float> transform)
    {
        double a = transform[0], b = transform[1], c = transform[2], x = transform[3];
        double d = transform[4], e = transform[5], f = transform[6], y = transform[7];
        double g = transform[8], h = transform[9], i = transform[10], z = transform[11];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        var invDet = 1.0 / det;

        double r00 = (e * i - f * h) * invDet, r01 = (c * h - b * i) * invDet, r02 = (b * f - c * e) * invDet;
        double r10 = (f * g - d * i) * invDet, r11 = (a * i - c * g) * invDet, r12 = (c * d - a * f) * invDet;
        double r20 = (d * h - e * g) * invDet, r21 = (b * g - a * h) * invDet, r22 = (a * e - b * d) * invDet;

        var tx = -(r00 * x + r01 * y + r02 * z);
        var ty = -(r10 * x + r11 * y + r12 * z);
        var tz = -(r20 * x + r21 * y + r22 * z);

        Span<double> v =
        [
            r00, r10, r20, 0,
            r01, r11, r21, 0,
            r02, r12, r22, 0,
            tx,  ty,  tz,  1,
        ];

        var outMat = new float[16];
        for (var col = 0; col < 4; col++)
        {
            for (var row = 0; row < 4; row++)
            {
                var sum = 0.0;
                for (var k = 0; k < 4; k++) sum += projection[4 * k + row] * v[4 * col + k];
                outMat[4 * col + row] = (float)sum;
            }
        }
        return outMat;
    }

    public static float[] ClipFromWorld(CameraView view, bool jittered = false) =>
        ClipFromWorld(jittered && view.JitteredProjection is not null ? view.JitteredProjection : view.Projection, view.Transform);

    /// <summary>Returns the view's <c>icicle.sceneDepth</c>, or a 1x1 far-plane (0.0 under reversed-Z) depth texture.</summary>
    public static GraphTexture DepthOrFar(IGraphBuilder graph) =>
        graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth)
        ?? graph.CreateTexture("noDepth", new GraphTextureDescriptor { Format = GpuTextureFormat.Depth32Float, Size = [1, 1] });

    private static readonly QuerySpec CameraQuerySpec = new([
        QueryTerm.Read(Camera),
        QueryTerm.Read(Projection),
        QueryTerm.Read(CoreComponents.GlobalTransform),
    ]);

    public static List<CameraView> ExtractViews(World world, ViewTargets targets) =>
        ExtractViews(world, targets, out _);

    internal static List<CameraView> ExtractViews(World world, ViewTargets targets, out MainCameras main)
    {
        MainCamera? scene = null;
        var interfaces = new List<MainCamera>();
        var windowOrder = targets.Windows.Keys.ToList();
        var items = new List<(string Key, CameraView View)>();
        var player = world.FindObjectResource<LocalPlayer>(LocalPlayer.Definition);
        var q = world.Query(CameraQuerySpec);
        q.ForEach((e, row) =>
        {
            var cam = row.Read(Camera)!;
            var proj = ProjectionData.FromRecord(row.Read(Projection)!);

            if (player?.Sees((uint)cam["player"]!) == false) return;

            var pathId = (string)cam["path"]!;
            RenderPath? path = null;
            for (var i = 0; i < targets.Paths.Count; i++)
            {
                if (targets.Paths[i].Id == pathId) { path = targets.Paths[i]; break; }
            }
            if (path is null)
                throw new InvalidOperationException($"Camera {e.Raw} runs Render Path \"{pathId}\", which is not registered.");

            var isImage = (string)cam["target"]! == "image";
            var imageId = (int)(uint)cam["image"]!;
            string? window = isImage ? null : "main";
            IGpuTexture? target = null;
            var order = (int)cam["order"]!;
            var clearColor = (string)cam["clear"]! == "color" ? (float[])cam["clearColor"]! : null;
            var drawn = new MainCamera(e, order, path, (float[])cam["viewport"]!, clearColor);
            if (isImage)
            {
                if (targets.Images is null || !targets.Images.TryGetValue(imageId, out target))
                    throw new InvalidOperationException($"Camera {e.Raw} renders to image {imageId}, which has no texture.");
            }
            else
            {
                // During play the Game panel may be hidden while the Viewport still shows what these Cameras do.
                if (path.Kind == RenderPathKind.Interface) interfaces.Add(drawn);
                else if (scene is not { } best || (path.Kind, order, e.Raw).CompareTo((best.Path.Kind, best.Order, best.Entity.Raw)) < 0)
                    scene = drawn;
                if (!targets.Windows.TryGetValue("main", out target)) return;
            }

            var (x, y, w, h) = drawn.PartOf(target.Width, target.Height);
            if (w <= 0 || h <= 0) return;

            CameraShown? shown = world.TryGet(e, out CameraShown now) ? now : null;
            if (now.FovY > 0f) proj = proj with { FovY = now.FovY };

            items.Add((
                isImage ? $"image {imageId}" : $"window:{window}",
                new CameraView
                {
                    Id = $"camera-{e.Raw}",
                    Camera = e,
                    Window = window,
                    Path = path,
                    Target = target,
                    Order = order,
                    Viewport = (x, y, w, h),
                    ClearColor = clearColor,
                    Projection = ProjectionMatrix(proj, w, h),
                    Transform = TransformMath.CurrentGlobalMatrix(world, e, row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix")).ToArray(),
                    Shown = shown,
                }));
        });

        // What the Scene is drawn over is not seen.
        if (scene is { } under) interfaces.RemoveAll(one => (one.Order, one.Entity.Raw).CompareTo((under.Order, under.Entity.Raw)) < 0);
        interfaces.Sort(static (a, b) => (a.Order, a.Entity.Raw).CompareTo((b.Order, b.Entity.Raw)));
        main = new(scene, interfaces);
        int Rank(CameraView v) => v.Window is null ? -1 : windowOrder.IndexOf(v.Window);
        items.Sort((a, b) =>
        {
            var r = Rank(a.View).CompareTo(Rank(b.View));
            if (r != 0) return r;
            var o = a.View.Order.CompareTo(b.View.Order);
            return o != 0 ? o : a.View.Camera.Raw.CompareTo(b.View.Camera.Raw);
        });

        var result = new List<CameraView>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var (key, view) = items[i];
            List<string>? ties = null;
            for (var j = 0; j < items.Count; j++)
            {
                if (j != i && items[j].Key == key && items[j].View.Order == view.Order)
                {
                    ties ??= [];
                    ties.Add(items[j].View.Id);
                }
            }
            result.Add(ties is not null ? view with { Ties = ties } : view);
        }
        return result;
    }
}

public static class CameraPlugin
{
    public static PluginDefinition Plugin { get; } = new(
        "icicle.camera",
        requires: [TransformPlugin.Instance],
        register: [CameraComponents.Projection, CameraComponents.Camera]);
}
