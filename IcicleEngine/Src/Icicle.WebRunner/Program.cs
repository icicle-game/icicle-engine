using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Browser;
using Icicle.Text;
using Icicle.Text.Fonts;

namespace Icicle.WebRunner;

public static class Program
{
    public static void Main(string[] args) { }
}

/// <summary>Browser WebAssembly entry point invoked by <c>wwwroot/main.js</c>.</summary>
[SupportedOSPlatform("browser")]
public static partial class WebBoot
{
    public const string ExpectedReferenceWorldHash = "da51ab5385f2c1ea";

    [JSExport]
    public static async Task<string> BootAsync(string bridgeUrl, string textWasmUrl)
    {
        var bridge = await BrowserInterop.CreateBridgeAsync(bridgeUrl).ConfigureAwait(false);
        var result = new JsonObject
        {
            ["ok"] = true,
            ["runtime"] = new JsonObject
            {
                ["framework"] = RuntimeInformation.FrameworkDescription,
                ["os"] = RuntimeInformation.OSDescription,
                ["arch"] = RuntimeInformation.ProcessArchitecture.ToString(),
                ["dynamicCodeSupported"] = RuntimeFeature.IsDynamicCodeSupported,
            },
        };

        // 1. Host + BrowserAppHost + Transform hierarchy + Inspection RPC self-check.
        await using var appHost = new BrowserAppHost(bridge);
        var mounted = await appHost.MountAsync(new BrowserAppMountOptions(
            "main",
            static (host, mode, exec) => App.Create(new AppOptions(
                [TransformPlugin.Instance, InspectionPlugin.Instance],
                Host: host,
                Mode: mode,
                ExecutorMode: exec)),
            Mode: AppMode.Play,
            ExecutorMode: ExecutorMode.Single,
            CanvasSelector: "#icicle-canvas",
            Paused: true,
            Inspect: true)).ConfigureAwait(false);

        var mainApp = appHost.TryGetApp("main")!;
        var mainHost = appHost.TryGetHost("main")!;
        var parent = mainApp.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 1f, 2f, 3f })),
            CoreComponents.SceneId.Init("parent"));
        var child = mainApp.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 4f, 5f, 6f })),
            CoreComponents.ChildOf.Init(("parent", parent)),
            CoreComponents.SceneId.Init("child"));

        for (var i = 0; i < 3; i++) mainApp.Step(1.0 / 60.0);

        var childGlobal = (float[])mainApp.World.Get(child, CoreComponents.GlobalTransform)!["matrix"]!;
        var appWorldHash = WorldHasher.Compute(mainApp.World).Hash;
        var referenceHash = ComputeReferenceWorldHash();

        // Storage round-trip self-check.
        await mainHost.BrowserStorage.SetAsync("boot:ping", "pong").ConfigureAwait(false);
        var storageVal = await mainHost.BrowserStorage.GetAsync("boot:ping").ConfigureAwait(false);
        await mainHost.BrowserStorage.RemoveAsync("boot:ping").ConfigureAwait(false);

        // HostMethods RPC round-trip self-check.
        var send = appHost.Connect("main");
        var rpcReply = await send("""{"jsonrpc":"2.0","id":1,"method":"host.apps","params":{}}""").ConfigureAwait(false);

        var target = mainHost.PresentationTargets.TryGetValue("main", out var t) ? t : null;
        result["host"] = new JsonObject
        {
            ["name"] = mainHost.Name,
            ["crossOriginIsolated"] = mainHost.SharedMemory,
            ["canBlock"] = mainHost.CanBlock,
            ["threads"] = mainHost.Threads,
            ["coreBudget"] = mainHost.CoreBudget,
            ["executor"] = mainApp.ExecutorKind,
            ["audioBackend"] = mainHost.BrowserAudio?.Backend ?? "none",
            ["audioState"] = mainHost.BrowserAudio?.State.ToString() ?? "none",
            ["storageOk"] = string.Equals(storageVal, "pong", StringComparison.Ordinal),
            ["canvasWidth"] = target?.Width ?? 0u,
            ["canvasHeight"] = target?.Height ?? 0u,
            ["scaleFactor"] = target?.ScaleFactor ?? 1f,
            ["generation"] = mounted.Generation,
            ["rpcOk"] = rpcReply is not null && rpcReply.Contains("\"main\"", StringComparison.Ordinal),
        };

        result["ecs"] = new JsonObject
        {
            ["referenceHash"] = referenceHash,
            ["referenceHashMatches"] = string.Equals(referenceHash, ExpectedReferenceWorldHash, StringComparison.Ordinal),
            ["appWorldHash"] = appWorldHash,
            ["childGlobalTranslation"] = new JsonArray(childGlobal[3], childGlobal[7], childGlobal[11]),
            ["transformOk"] = MathF.Abs(childGlobal[3] - 5f) < 1e-4f &&
                              MathF.Abs(childGlobal[7] - 7f) < 1e-4f &&
                              MathF.Abs(childGlobal[11] - 9f) < 1e-4f,
        };

        // 2. TextEngine + icicle-text.wasm isolated sandbox self-check.
        var textObj = new JsonObject();
        try
        {
            var textBackend = await BrowserTextBackend.LoadAsync(bridge, textWasmUrl).ConfigureAwait(false);
            TextEngine.RegisterDefaultBackendFactory(() => Task.FromResult<ITextRasterBackend>(textBackend));
            BuiltInFonts.Register();
            var textEngine = await TextEngine.LoadAsync().ConfigureAwait(false);
            var shaped = textEngine.Shape("Hello 世界", new ShapeStyle("ui", 16));
            var firstGlyph = shaped.Count > 0 ? textEngine.Rasterize(shaped[0].Instance, (uint)shaped[0].Glyph, 16u * 64u, 0u) : null;
            var malformedVerdict = textBackend.ProbeFace([1, 2, 3, 4], 0, Hinting.Light, 65);

            textObj["ok"] = true;
            textObj["version"] = textEngine.Version;
            textObj["sha256"] = textBackend.BackendSha256;
            textObj["shapedCount"] = shaped.Count;
            textObj["firstGlyphWidth"] = firstGlyph?.Width ?? 0;
            textObj["firstGlyphHeight"] = firstGlyph?.Height ?? 0;
            textObj["malformedProbe"] = malformedVerdict.ToString();
        }
        catch (Exception ex)
        {
            textObj["ok"] = false;
            textObj["error"] = ex.Message;
            result["ok"] = false;
        }
        result["text"] = textObj;

        // 3. Optional WebGPU probe via BrowserWebGpu + GpuSession.
        result["webgpu"] = await ProbeWebGpuAsync(mainHost.Gpu).ConfigureAwait(false);

        return JsonUtil.ToCompactJson(result);
    }

    private static string ComputeReferenceWorldHash()
    {
        var val = ComponentDefinition.Define("game.Val", ComponentSchema.Create(("v", FieldSchema.I32)));
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("to", FieldSchema.EntityRef)));
        var score = ResourceDefinition.Define("game.Score", ComponentSchema.Create(("pts", FieldSchema.I32)));

        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
        rb.Add("game", ComponentDefinition.Kind, val);
        rb.Add("game", ComponentDefinition.Kind, link);
        rb.Add("game", ResourceDefinition.Kind, score);

        using var w = new World(rb.Build());
        var a = w.Spawn(val.Init(("v", 10)));
        var b = w.Spawn(val.Init(("v", 20)), link.Init(("to", a)), CoreComponents.ChildOf.Init(("parent", a)));
        w.Insert(a, link.Init(("to", b)));
        w.InsertResource(score, ("pts", 77));
        return WorldHasher.Compute(w).Hash;
    }

    private static async Task<JsonObject> ProbeWebGpuAsync(BrowserWebGpu? gpu)
    {
        if (gpu is null || !gpu.IsAvailable)
        {
            return new JsonObject
            {
                ["hasNavigatorGpu"] = false,
                ["available"] = false,
                ["reason"] = "navigator.gpu is not exposed in this browser context.",
            };
        }

        var preferred = gpu.GetPreferredCanvasFormat().ToWebGpuString();
        try
        {
            GpuSession? session = null;
            try
            {
                session = await GpuSession.CreateAsync(gpu).ConfigureAwait(false);
            }
            catch
            {
                session = await GpuSession.CreateAsync(gpu, new GpuSessionOptions
                {
                    AdapterOptions = new GpuRequestAdapterOptions { ForceFallbackAdapter = true },
                }).ConfigureAwait(false);
            }

            using (session)
            {
                using var buf = session.CreateBuffer(new GpuBufferDescriptor
                {
                    Label = "smoke-src",
                    Size = 16,
                    Usage = GpuBufferUsage.CopySrc | GpuBufferUsage.CopyDst,
                    MappedAtCreation = true,
                });
                var dst = buf.GetMappedRange(0, 16);
                dst[0] = 0x11;
                dst[1] = 0x22;
                dst[2] = 0x33;
                dst[3] = 0x44;
                buf.Unmap();

                var readback = await session.ReadBufferAsync(buf, 0, 16).ConfigureAwait(false);
                var readbackOk = readback.Length == 16 &&
                                 readback[0] == 0x11 &&
                                 readback[1] == 0x22 &&
                                 readback[2] == 0x33 &&
                                 readback[3] == 0x44;

                return new JsonObject
                {
                    ["hasNavigatorGpu"] = true,
                    ["available"] = true,
                    ["preferredCanvasFormat"] = preferred,
                    ["tier"] = session.Tier.ToString(),
                    ["vendor"] = session.Device.AdapterInfo.Vendor,
                    ["architecture"] = session.Device.AdapterInfo.Architecture,
                    ["description"] = session.Device.AdapterInfo.Description,
                    ["isFallbackAdapter"] = session.Device.AdapterInfo.IsFallbackAdapter,
                    ["maxTextureDimension2D"] = session.Limits.MaxTextureDimension2D,
                    ["featureCount"] = session.Features.Count,
                    ["readbackOk"] = readbackOk,
                };
            }
        }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["hasNavigatorGpu"] = true,
                ["available"] = false,
                ["preferredCanvasFormat"] = preferred,
                ["reason"] = ex.Message,
            };
        }
    }
}
