using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Upscale;

/// <summary>
/// <c>icicle.upscale</c>: zero-overhead when upscaling is disabled; bridges host-provided
/// <see cref="INativeUpscaler"/> via an external pass (with redraw falling back to historyless <c>tsr</c>
/// and a failing native context failing the frame with an <see cref="IcicleError"/>),
/// and otherwise executes <see cref="WgslTsr"/> (default), <see cref="WgslFsr"/>, or <see cref="WgslFsr1"/>.
/// </summary>
public static class UpscaleFeature
{
    public const string FeatureId = "icicle.upscale";

    private sealed class NativeHolder : IDisposable
    {
        public string Key = string.Empty;
        public INativeUpscalerContext? Context;

        public void Dispose()
        {
            Context?.Dispose();
            Context = null;
        }
    }

    private static IcicleError NativeFailed(UpscaleKind kind, string reason, Exception? inner = null) =>
        new(
            IcicleErrorCodes.BadState,
            $"Upscaler \"{kind.ToWireName()}\" failed: {reason}.",
            hint: "Choose another backend: tsr, wgsl-fsr, wgsl-fsr1, or \"none\".",
            path: "backend",
            innerException: inner);

    private static (float Near, float Far, float FovY) CameraParamsFromProjection(ReadOnlySpan<float> p)
    {
        var m5 = p.Length > 5 ? p[5] : 1f;
        var m10 = p.Length > 10 ? p[10] : 0f;
        var m14 = p.Length > 14 ? p[14] : 0.1f;
        var fovY = m5 > 1e-6f ? 2f * MathF.Atan(1f / m5) : MathF.PI / 4f;
        var near = m14 > 0f ? m14 / MathF.Max(1f + m10, 1e-6f) : 0.1f;
        var far = m10 > 1e-7f && m14 > 0f ? m14 / m10 : 1000f;
        return (near, far, fovY);
    }

    public static IViewFeature Create(
        GpuSession session,
        INativeUpscaler? upscaler = null,
        Func<double>? deltaTimeMs = null)
    {
        var device = session.Device;
        var adapterInfo = device.AdapterInfo;
        var rcas = new WgslRcas(session);
        var fsr1 = new WgslFsr1(session, rcas);
        var fsr = new WgslFsr(session, rcas);
        var tsr = new WgslTsr(session, rcas);

        return new DelegateViewFeature(
            FeatureId,
            after:
            [
                "icicle.opaque",
                "icicle.outline",
                "icicle.visResolve",
                "icicle.visOutline",
                "icicle.transparent2d",
                "icicle.motion_vectors",
                "icicle.transparent",
                "icicle.visTransparent",
                "icicle.particles.render",
                "icicle.particles.render2d",
            ],
            before: ["icicle.tonemap"],
            publishes: [PublishedResources.UpscaledColor],
            setup: (graph, context) =>
            {
                var view = CameraView.FromContext(context);
                var cfg = view.Upscaling;
                if (cfg is null || cfg.Backend == UpscaleKind.None) return;

                var sceneColor = graph.TryPublished<GraphTexture>(PublishedResources.SceneColor);
                if (sceneColor is null) return;
                var sceneDepth = graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth);
                var motionVectors = graph.TryPublished<GraphTexture>(PublishedResources.MotionVectors);
                var reactiveMask = graph.TryPublished<GraphTexture>(PublishedResources.ReactiveMask);

                var displaySize = ((uint)view.Viewport.Width, (uint)view.Viewport.Height);
                var renderSize = view.RenderSize ?? displaySize;

                var useNative = graph.Advances &&
                                upscaler is not null &&
                                upscaler.Kind == cfg.Backend &&
                                upscaler.IsSupported(adapterInfo);
                if (useNative && sceneDepth is not null && motionVectors is not null)
                {
                    var nativeKey = $"{renderSize.Width}x{renderSize.Height}:{displaySize.Item1}x{displaySize.Item2}:{cfg.Quality}";
                    var native = graph.PerView("icicle.upscale.native", static () => new NativeHolder());
                    var contextReset = !string.Equals(native.Key, nativeKey, StringComparison.Ordinal);
                    if (contextReset)
                    {
                        native.Dispose();
                        native.Key = string.Empty;
                        try
                        {
                            native.Context = upscaler!.CreateContext(device, new NativeUpscalerConfig(
                                renderSize,
                                displaySize,
                                GpuTextureFormat.Rgba16Float,
                                GpuTextureFormat.Depth32Float,
                                GpuTextureFormat.Rg16Float,
                                cfg.Quality,
                                Hdr: true,
                                DepthInverted: true));
                        }
                        catch (Exception ex)
                        {
                            throw NativeFailed(upscaler!.Kind, $"creating its context threw: {ex.Message}", ex);
                        }
                        native.Key = nativeKey;
                        tsr.WarmUp();
                    }

                    var activeCtx = native.Context;
                    if (activeCtx is not null)
                    {
                        var output = graph.CreateTexture(PublishedResources.UpscaledColor, new GraphTextureDescriptor
                        {
                            Format = GpuTextureFormat.Rgba16Float,
                            Size = [displaySize.Item1, displaySize.Item2],
                        });
                        var reads = new List<GraphAccess>
                        {
                            GraphAccess.Read(sceneColor.Value, GraphTextureUsage.Sampled),
                            GraphAccess.Read(sceneDepth.Value, GraphTextureUsage.Sampled),
                            GraphAccess.Read(motionVectors.Value, GraphTextureUsage.Sampled),
                        };
                        if (reactiveMask is not null)
                            reads.Add(GraphAccess.Read(reactiveMask.Value, GraphTextureUsage.Sampled));
                        var (near, far, fovY) = CameraParamsFromProjection(view.Projection);
                        var dtMs = deltaTimeMs?.Invoke() ?? (1000.0 / 60.0);
                        var reset = view.ResetHistory || contextReset;

                        graph.ExternalPass(
                            "upscale.native",
                            new PassDeclaration
                            {
                                Reads = reads,
                                Writes =
                                [
                                    GraphAccess.Write(output, GraphTextureUsage.Storage),
                                    GraphAccess.Write(output, GraphTextureUsage.Attachment),
                                ],
                            },
                            r =>
                            {
                                bool executed;
                                try
                                {
                                    executed = activeCtx.Evaluate(new NativeUpscalerDispatchInputs(
                                        r.Texture(sceneColor.Value),
                                        r.Texture(sceneDepth.Value),
                                        r.Texture(motionVectors.Value),
                                        reactiveMask is not null ? r.Texture(reactiveMask.Value) : null,
                                        r.Texture(output),
                                        renderSize,
                                        displaySize,
                                        view.JitterPx ?? (0f, 0f),
                                        (1f, 1f),
                                        dtMs,
                                        1f,
                                        1f,
                                        reset,
                                        near,
                                        far,
                                        fovY,
                                        cfg.Sharpness));
                                }
                                catch (Exception ex)
                                {
                                    native.Dispose();
                                    native.Key = string.Empty;
                                    throw NativeFailed(upscaler!.Kind, $"evaluating threw: {ex.Message}", ex);
                                }
                                if (!executed)
                                {
                                    native.Dispose();
                                    native.Key = string.Empty;
                                    // A lost device disposes the context; the device-loss rebuild reports that.
                                    if (!device.Lost.IsCompleted)
                                        throw NativeFailed(upscaler!.Kind, "the native context did not run");
                                }
                            });
                        graph.Publish(PublishedResources.UpscaledColor, output);
                        return;
                    }
                }

                if (cfg.Backend == UpscaleKind.WgslFsr1 || sceneDepth is null || motionVectors is null || reactiveMask is null)
                {
                    var outTex = fsr1.Encode(graph, sceneColor.Value, renderSize, displaySize, cfg.Sharpness);
                    graph.Publish(PublishedResources.UpscaledColor, outTex);
                    return;
                }

                var isNativeRedraw = !graph.Advances && upscaler is not null && upscaler.Kind == cfg.Backend;
                var dispatch = new TemporalUpscaleDispatch(
                    sceneColor.Value,
                    sceneDepth.Value,
                    motionVectors.Value,
                    reactiveMask.Value,
                    renderSize,
                    displaySize,
                    view.JitterPx ?? (0f, 0f),
                    view.ResetHistory || isNativeRedraw,
                    cfg.Sharpness);
                var result = cfg.Backend == UpscaleKind.WgslFsr
                    ? fsr.Encode(graph, in dispatch)
                    : tsr.Encode(graph, in dispatch);
                graph.Publish(PublishedResources.UpscaledColor, result);
            });
    }
}
