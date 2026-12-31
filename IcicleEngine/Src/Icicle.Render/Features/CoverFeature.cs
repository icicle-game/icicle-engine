using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Render.Features;

/// <summary>
/// Lays the color and the bars of a <see cref="CameraShown"/> over what its Camera has drawn, whichever Render Path drew it.
/// </summary>
internal static class CoverFeature
{
    public const string FeatureId = "icicle.cover";

    private static readonly ShaderSource Shader = ShaderSource.RawShader(FeatureId, """
struct Cover {
  color: vec4f, // premultiplied
  half_size: vec2f, // of the picture between the bars, in the uv of the View
  size: vec2f, // of the View in pixels
}
@group(0) @binding(0) var<uniform> cover: Cover;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let into_bar = (abs(in.uv - 0.5) - cover.half_size) * cover.size + 0.5;
  let bar = saturate(max(into_bar.x, into_bar.y));
  return mix(cover.color, vec4f(0.0, 0.0, 0.0, 1.0), bar);
}
""" + FullscreenPass.VertexShader);

    /// <summary>It has no place in a Render Path of its own: <see cref="RenderViews"/> adds it behind the others of a View that may need it.</summary>
    public static IViewFeature Create(GpuSession session) => new DelegateViewFeature(FeatureId, (graph, context) =>
    {
        var view = CameraView.FromContext(context);
        var format = view.Target.Format;
        var over = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha);
        var fragment = new FragmentStageState
        {
            EntryPoint = "fs",
            Targets = [new GpuColorTargetState { Format = format, Blend = new GpuBlendState { Color = over, Alpha = over } }],
        };
        var key = $"{FeatureId}/{format}";
        // Asked for before it is needed, or the first frames of a fade from black would show the picture.
        FullscreenPass.Prepare(session, key, static () => Shader, fragment);

        var shown = view.Shown!.Value;
        var alpha = Math.Clamp(shown.Cover.W, 0f, 1f);
        var (width, height) = ((float)view.Viewport.Width, (float)view.Viewport.Height);
        var (halfWidth, halfHeight) = (0.5f, 0.5f);
        if (shown.Bars > 0f)
        {
            var wide = width / height / shown.Bars;
            var away = 1f - Math.Clamp(shown.BarsIn, 0f, 1f);
            halfWidth = 0.5f * float.Lerp(MathF.Min(1f / wide, 1f), 1f, away);
            halfHeight = 0.5f * float.Lerp(MathF.Min(wide, 1f), 1f, away);
        }
        if (alpha == 0f && halfWidth == 0.5f && halfHeight == 0.5f) return;

        float Encoded(float c) => alpha * (FullscreenPass.IsSrgbFormat(format) ? c : c <= 0.0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f);
        FullscreenPass.Add(graph, session, new FullscreenPassSpec
        {
            Name = "cover",
            Key = key,
            Shader = static () => Shader,
            Fragment = fragment,
            Color = [context.Target],
            Viewport = view.Viewport,
            Bindings = new Dictionary<uint, PassBinding>
            {
                [0] = GraphAccess.Read(
                    graph.UploadBuffer<float>("coverParams", [Encoded(shown.Cover.X), Encoded(shown.Cover.Y), Encoded(shown.Cover.Z), alpha, halfWidth, halfHeight, width, height]),
                    GraphBufferUsage.Uniform),
            },
        });
    });
}
