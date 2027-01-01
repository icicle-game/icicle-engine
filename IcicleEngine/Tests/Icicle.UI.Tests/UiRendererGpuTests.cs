using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render;
using Icicle.Text;
using Icicle.UI.Icons;
using Icicle.WebGpu.Native;

namespace Icicle.UI.Tests;

[CollectionDefinition("UiLlvmpipeGpu", DisableParallelization = true)]
public sealed class UiLlvmpipeGpuCollection;

[Collection("UiLlvmpipeGpu")]
public sealed class UiRendererGpuTests
{
    private static (byte R, byte G, byte B, byte A) PixelAt(byte[] rgba, int width, int x, int y)
    {
        var i = (y * width + x) * 4;
        return (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]);
    }

    private static int CountBrightPixels(byte[] rgba, int width, int x0, int y0, int x1, int y1, byte threshold = 170)
    {
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var (r, g, b, _) = PixelAt(rgba, width, x, y);
                if (r > threshold && g > threshold && b > threshold)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static CameraView MakeHudView(IGpuTexture target, string id = "camera-1", string? window = "main") =>
        new()
        {
            Id = id,
            Camera = Entity.None,
            Window = window,
            Path = UiRenderer.UiRenderPath,
            Target = target,
            Order = 100,
            Viewport = (0, 0, (int)target.Width, (int)target.Height),
            ClearColor = [0.08f, 0.09f, 0.12f, 1f],
            Projection =
            [
                1f, 0f, 0f, 0f,
                0f, 1f, 0f, 0f,
                0f, 0f, 1f, 0f,
                0f, 0f, 0f, 1f,
            ],
            Transform =
            [
                1f, 0f, 0f, 0f,
                0f, 1f, 0f, 0f,
                0f, 0f, 1f, 0f,
            ],
        };

    [Fact]
    public async Task AllThreeUiWgslShadersCompileWithZeroErrorsOnNaga()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var shaders = new (string Name, ShaderSource Source)[]
        {
            ("icicle.ui.render", UiRenderer.UiShader),
            ("icicle.ui.backdropBlur", UiRenderer.BackdropBlurShader),
            ("icicle.ui.composite", UiRenderer.CompositeOverlayShader),
        };

        foreach (var (name, source) in shaders)
        {
            session.Device.PushErrorScope(GpuErrorFilter.Validation);
            using var module = session.Device.CreateShaderModule(new GpuShaderModuleDescriptor
            {
                Label = name,
                Code = source.Code,
            });
            var info = await module.GetCompilationInfoAsync();
            var scopeErr = await session.Device.PopErrorScopeAsync();

            var compileErrors = info.Messages
                .Where(static m => m.Type == GpuCompilationMessageType.Error)
                .Select(m => $"{name}:{m.LineNum}:{m.LinePos} {m.Message}")
                .ToArray();
            Assert.Empty(compileErrors);
            Assert.Null(scopeErr);
        }
    }

    [Fact]
    public async Task RendersRoundedRectOklabGradientShadowTextCjkAndIconToOffscreenTarget()
    {
        const int width = 256;
        const int height = 160;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var engine = await TextEngine.LoadAsync();
        using var atlas = new GlyphAtlas(engine);

        var gradient = UiGradient.Linear(
            90.0,
            [
                new UiColorStop(0.0, new UiColor(0.95, 0.15, 0.15, 1.0)),
                new UiColorStop(1.0, new UiColor(0.15, 0.25, 0.95, 1.0)),
            ],
            UiGradientSpace.Oklab);

        var root = new UiNode
        {
            Key = "root",
            Style = new UiStyle
            {
                Width = DimensionValue.Percent(100),
                Height = DimensionValue.Percent(100),
                Background = new UiColor(0.92, 0.92, 0.94, 1.0),
            },
            Children =
            [
                // Rounded card with Oklab gradient, border, and drop shadow on light background.
                new UiNode
                {
                    Key = "grad-card",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = DimensionValue.Px(16),
                        Top = DimensionValue.Px(14),
                        Width = DimensionValue.Px(120),
                        Height = DimensionValue.Px(44),
                        Radius = Radii.All(12),
                        Background = gradient,
                        Border = new UiBorder(Sides.All(2), new UiColor(1.0, 1.0, 1.0, 1.0)),
                        Shadows = [new UiShadow(0, 8, 12, 0, new UiColor(0.0, 0.0, 0.0, 0.85))],
                    },
                },
                // Dark banner holding English + Chinese text and a bundled vector icon.
                new UiNode
                {
                    Key = "banner",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = DimensionValue.Px(12),
                        Top = DimensionValue.Px(82),
                        Width = DimensionValue.Px(232),
                        Height = DimensionValue.Px(60),
                        Radius = Radii.All(6),
                        Background = new UiColor(0.06, 0.07, 0.10, 1.0),
                    },
                    Children =
                    [
                        new UiNode
                        {
                            Key = "en-text",
                            Text = new UiText("Hello", new TextStyle("ui", 20, 26)),
                            Style = new UiStyle
                            {
                                Position = PositionMode.Absolute,
                                Left = DimensionValue.Px(10),
                                Top = DimensionValue.Px(16),
                                Color = UiColor.White,
                            },
                        },
                        new UiNode
                        {
                            Key = "zh-text",
                            Text = new UiText("中文", new TextStyle("ui", 20, 26)),
                            Style = new UiStyle
                            {
                                Position = PositionMode.Absolute,
                                Left = DimensionValue.Px(86),
                                Top = DimensionValue.Px(16),
                                Color = UiColor.White,
                            },
                        },
                        new UiNode
                        {
                            Key = "icon",
                            Icon = UiIcons.Icon(IconName.Check, 32),
                            Style = new UiStyle
                            {
                                Position = PositionMode.Absolute,
                                Left = DimensionValue.Px(170),
                                Top = DimensionValue.Px(16),
                                Color = UiColor.White,
                            },
                        },
                    ],
                },
            ],
        };

        var surface = new UiSurface(new UiTree(root, width, height));
        using var renderer = new UiRenderer(new UiRendererOptions
        {
            Session = session,
            Atlas = atlas,
            SurfaceFor = _ => surface,
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features = [renderer.Feature],
        });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.hud.target",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst,
        });

        try
        {
            var view = MakeHudView(target);
            graph.Render([view.ToRenderView()]);
            await session.Pipelines.ReadyAsync();
            foreach (var (key, info) in session.Pipelines.Entries())
            {
                Assert.True(
                    info.Status == PipelineStatus.Ready,
                    $"Pipeline {key} failed: {string.Join("; ", info.Diagnostics.Select(d => d.Message))}");
            }

            graph.Render([view.ToRenderView()]);
            var pixels = await session.ReadTextureAsync(target);

            // Outer rounded corner (16, 14) is clipped away to light background (not red gradient).
            var corner = PixelAt(pixels, width, 16, 14);
            Assert.True(corner.G > 180 && corner.B > 180, $"Expected light background at corner, got {corner}");

            // Oklab gradient shifts from vivid red on left to vivid blue on right.
            var gradLeft = PixelAt(pixels, width, 26, 36);
            var gradMid = PixelAt(pixels, width, 76, 36);
            var gradRight = PixelAt(pixels, width, 126, 36);
            Assert.True(gradLeft.R > 190 && gradLeft.R > gradLeft.B + 80, $"Expected red at left, got {gradLeft}");
            Assert.True(gradRight.B > 190 && gradRight.B > gradRight.R + 80, $"Expected blue at right, got {gradRight}");
            Assert.True(gradMid.R < gradLeft.R && gradMid.B < gradRight.B, $"Expected intermediate Oklab midpoint, got {gradMid}");

            // Drop shadow darkens light background directly below the card compared to far background.
            var shadowPx = PixelAt(pixels, width, 76, 63);
            var bgPx = PixelAt(pixels, width, 220, 20);
            Assert.True(bgPx.R > 220, $"Expected bright background, got {bgPx}");
            Assert.True(shadowPx.R < bgPx.R - 35, $"Expected shadow darkening below card: shadow={shadowPx}, bg={bgPx}");

            // English text "Hello" rendered in left region of dark banner (x=22..84, y=94..132).
            var enInk = CountBrightPixels(pixels, width, 20, 94, 86, 132);
            Assert.True(enInk > 30, $"Expected English glyph ink > 30 px, got {enInk}");

            // Chinese text "中文" rendered via bundled Noto Sans SC (x=96..156, y=94..132).
            var zhInk = CountBrightPixels(pixels, width, 96, 94, 158, 132);
            Assert.True(zhInk > 30, $"Expected CJK glyph ink > 30 px, got {zhInk}");

            // Bundled vector icon (IconName.Check, 32px) rendered at x=178..224, y=94..138.
            var iconInk = CountBrightPixels(pixels, width, 178, 94, 224, 138);
            Assert.True(iconInk > 12, $"Expected Icon glyph ink > 12 px, got {iconInk}");
        }
        finally
        {
            target.Destroy();
        }
    }

    private sealed class OverlayObserverFeature : IViewFeature
    {
        public string Id => "test.ui.overlayObserver";
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string> After { get; } = [UiRenderer.FeatureId];
        public bool SawPublishedOverlay { get; private set; }

        public void Setup(IGraphBuilder graph, ViewContext view)
        {
            var published = graph.TryPublished<GraphTexture>(PublishedResources.UiOverlay);
            SawPublishedOverlay = published.HasValue;
        }
    }

    [Fact]
    public async Task APaintWithAUiAnimationInFlightAsksForTheNextFrameUntilItSettles()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var engine = await TextEngine.LoadAsync();
        using var atlas = new GlyphAtlas(engine);
        var root = new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100) },
            Children =
            [
                new UiNode
                {
                    Key = "fading",
                    Presence = UiPresenceMode.Fade,
                    Style = new UiStyle { Width = DimensionValue.Px(20), Height = DimensionValue.Px(20), Background = UiColor.White },
                },
            ],
        };
        var surface = new UiSurface(new UiTree(root, 64, 64));
        var time = 0.0;
        var requests = 0;
        using var renderer = new UiRenderer(new UiRendererOptions
        {
            Session = session,
            Atlas = atlas,
            SurfaceFor = _ => surface,
            Time = () => time,
            OnAnimating = () => requests++,
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [renderer.Feature] });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.anim.target",
            Size = new GpuExtent3D(64, 64, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });
        try
        {
            var view = MakeHudView(target).ToRenderView();
            graph.Render([view]);
            Assert.Equal(1, requests);

            for (var i = 0; i < 120 && surface.Tree.Motion.Active; i++)
            {
                time += 1.0 / 60.0;
                graph.Render([view]);
            }
            Assert.False(surface.Tree.Motion.Active);
            var settled = requests;
            time += 1.0;
            graph.Render([view]);
            Assert.Equal(settled, requests);
        }
        finally
        {
            target.Destroy();
        }
    }

    [Fact]
    public async Task APaintWhoseGlyphsTheFullAtlasDroppedAsksForOneRetryFrame()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var engine = await TextEngine.LoadAsync();
        using var atlas = new GlyphAtlas(engine, new GlyphAtlasOptions(PageSize: 32, MaxPages: 1), _ => { });
        var surface = new UiSurface(new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100) },
            Text = new UiText("中文", new TextStyle("ui", 20, 24)),
        }, 64, 64));
        var requests = 0;
        using var renderer = new UiRenderer(new UiRendererOptions
        {
            Session = session,
            Atlas = atlas,
            SurfaceFor = _ => surface,
            OnAnimating = () => requests++,
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [renderer.Feature] });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.dropped.target",
            Size = new GpuExtent3D(64, 64, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });
        try
        {
            var view = MakeHudView(target).ToRenderView();
            graph.Render([view]);
            Assert.True(atlas.Dropped > 0);
            Assert.Equal(1, requests);

            // The two glyphs never fit one page together, so the retry drops again and asks for nothing more.
            graph.Render([view]);
            graph.Render([view]);
            Assert.Equal(1, requests);
        }
        finally
        {
            target.Destroy();
        }
    }

    [Fact]
    public async Task BackdropBlurRunsDualFilterKawasePyramidAndSmoothsHighContrastEdge()
    {
        const int width = 128;
        const int height = 96;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var engine = await TextEngine.LoadAsync();
        using var atlas = new GlyphAtlas(engine);

        var root = new UiNode
        {
            Key = "root",
            Style = new UiStyle
            {
                Width = DimensionValue.Percent(100),
                Height = DimensionValue.Percent(100),
            },
            Children =
            [
                // Sharp vertical split at x = 64: bright red left, bright green right.
                new UiNode
                {
                    Key = "left-red",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = DimensionValue.Px(0),
                        Top = DimensionValue.Px(0),
                        Width = DimensionValue.Px(64),
                        Height = DimensionValue.Px(height),
                        Background = new UiColor(1.0, 0.0, 0.0, 1.0),
                    },
                },
                new UiNode
                {
                    Key = "right-green",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = DimensionValue.Px(64),
                        Top = DimensionValue.Px(0),
                        Width = DimensionValue.Px(64),
                        Height = DimensionValue.Px(height),
                        Background = new UiColor(0.0, 1.0, 0.0, 1.0),
                    },
                },
                // Frosted glass panel straddling the split (radius=16 -> levels=clamp(ceil(log2(8)),1,6)=3).
                new UiNode
                {
                    Key = "frosted",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = DimensionValue.Px(24),
                        Top = DimensionValue.Px(28),
                        Width = DimensionValue.Px(80),
                        Height = DimensionValue.Px(44),
                        Radius = Radii.All(8),
                        BackdropBlur = 16.0,
                        Background = new UiColor(0.1, 0.1, 0.12, 0.25),
                    },
                },
            ],
        };

        var surface = new UiSurface(new UiTree(root, width, height));
        using var renderer = new UiRenderer(new UiRendererOptions
        {
            Session = session,
            Atlas = atlas,
            SurfaceFor = _ => surface,
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features = [renderer.Feature],
        });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.backdrop.target",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst,
        });

        try
        {
            var view = MakeHudView(target);
            graph.Render([view.ToRenderView()]);
            await session.Pipelines.ReadyAsync();
            foreach (var (key, info) in session.Pipelines.Entries())
            {
                Assert.True(
                    info.Status == PipelineStatus.Ready,
                    $"Pipeline {key} failed: {string.Join("; ", info.Diagnostics.Select(d => d.Message))}");
            }

            graph.Render([view.ToRenderView()]);
            var snap = graph.Snapshot();
            var passIds = snap.Passes.Select(static p => p.Id).ToArray();
            Assert.Contains(passIds, static id => id.Contains("uiBackdropCopy", StringComparison.Ordinal));
            Assert.Contains(passIds, static id => id.Contains("uiBlurDown1", StringComparison.Ordinal));
            Assert.Contains(passIds, static id => id.Contains("uiBlurDown3", StringComparison.Ordinal));
            Assert.Contains(passIds, static id => id.Contains("uiBlurUp0", StringComparison.Ordinal));
            Assert.Contains(passIds, static id => id.Contains("uiDrawOverBackdrop", StringComparison.Ordinal));

            var pixels = await session.ReadTextureAsync(target);

            // Above the panel (y = 8), the edge at x=62 vs x=65 is razor sharp.
            var sharpL = PixelAt(pixels, width, 62, 8);
            var sharpR = PixelAt(pixels, width, 65, 8);
            var sharpDiff = Math.Abs(sharpL.R - sharpR.R) + Math.Abs(sharpL.G - sharpR.G);
            Assert.True(sharpDiff > 450, $"Expected sharp unblurred seam above panel, got {sharpL} vs {sharpR}");

            // Inside the frosted panel (y = 50), Kawase blur mixes red and green across the seam.
            var blurL = PixelAt(pixels, width, 62, 50);
            var blurR = PixelAt(pixels, width, 65, 50);
            var blurDiff = Math.Abs(blurL.R - blurR.R) + Math.Abs(blurL.G - blurR.G);
            Assert.True(blurL.G > 40, $"Expected green bleed onto left side of blurred seam, got {blurL}");
            Assert.True(blurR.R > 40, $"Expected red bleed onto right side of blurred seam, got {blurR}");
            Assert.True(blurDiff < sharpDiff / 4, $"Expected smooth transition across seam: blurDiff={blurDiff}, sharpDiff={sharpDiff}");
        }
        finally
        {
            target.Destroy();
        }
    }

    private sealed class CountingBindGroup(IGpuBindGroup inner, CountingDevice device) : IGpuBindGroup, IGpuUnwrappable
    {
        private bool _disposed;
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }

        public void Dispose()
        {
            if (!_disposed) device.LiveBindGroups--;
            _disposed = true;
            inner.Dispose();
        }
    }

    private sealed class CountingDevice(IGpuDevice inner) : IGpuDevice, IGpuUnwrappable
    {
        public int LiveBindGroups;
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }
        public IReadOnlySet<string> Features => inner.Features;
        public GpuLimits Limits => inner.Limits;
        public GpuAdapterInfo AdapterInfo => inner.AdapterInfo;
        public IGpuQueue Queue => inner.Queue;
        public Task<GpuDeviceLostInfo> Lost => inner.Lost;
        public event Action<GpuError>? UncapturedError
        {
            add => inner.UncapturedError += value;
            remove => inner.UncapturedError -= value;
        }

        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => inner.CreateBuffer(descriptor);
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => inner.CreateTexture(descriptor);
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => inner.CreateSampler(descriptor);
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => inner.CreateBindGroupLayout(descriptor);
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => inner.CreatePipelineLayout(descriptor);

        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor)
        {
            LiveBindGroups++;
            return new CountingBindGroup(inner.CreateBindGroup(descriptor), this);
        }

        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => inner.CreateShaderModule(descriptor);
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipeline(descriptor);
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipelineAsync(descriptor);
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipeline(descriptor);
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipelineAsync(descriptor);
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => inner.CreateCommandEncoder(descriptor);
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => inner.CreateRenderBundleEncoder(descriptor);
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => inner.CreateQuerySet(descriptor);
        public void PushErrorScope(GpuErrorFilter filter) => inner.PushErrorScope(filter);
        public Task<GpuError?> PopErrorScopeAsync() => inner.PopErrorScopeAsync();
        public void Destroy() => inner.Destroy();
        public void Dispose() { }
    }

    [Fact]
    public async Task BackdropBlurAndChangingContentKeepLiveBindGroupCountFlatAcrossFrames()
    {
        const int width = 64;
        const int height = 64;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        var device = new CountingDevice(native.Device);
        using var session = GpuSession.CreateBorrowed(device);

        var engine = await TextEngine.LoadAsync();
        using var atlas = new GlyphAtlas(engine);

        var tiles = 0;
        var tree = new UiTree(_ =>
        {
            var kids = new UiNode[tiles + 1];
            kids[0] = new UiNode
            {
                Key = "frosted",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = DimensionValue.Px(8),
                    Top = DimensionValue.Px(8),
                    Width = DimensionValue.Px(40),
                    Height = DimensionValue.Px(40),
                    BackdropBlur = 8.0,
                    Background = new UiColor(0.1, 0.1, 0.12, 0.25),
                },
            };
            for (var i = 0; i < tiles; i++)
            {
                kids[i + 1] = new UiNode
                {
                    Key = $"t-{i}",
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = DimensionValue.Px(i % 8),
                        Top = DimensionValue.Px(56),
                        Width = DimensionValue.Px(1),
                        Height = DimensionValue.Px(1),
                        Background = new UiColor(0.0, 0.0, 1.0, 1.0),
                    },
                };
            }
            return new UiNode
            {
                Key = "root",
                Style = new UiStyle
                {
                    Width = DimensionValue.Percent(100),
                    Height = DimensionValue.Percent(100),
                    Background = new UiColor(1.0, 0.0, 0.0, 1.0),
                },
                Children = kids,
            };
        }, width, height);
        var surface = new UiSurface(tree);
        using var renderer = new UiRenderer(new UiRendererOptions
        {
            Session = session,
            Atlas = atlas,
            SurfaceFor = _ => surface,
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [renderer.Feature] });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.bindgroup.lifetime.target",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst,
        });

        try
        {
            var view = MakeHudView(target).ToRenderView();
            graph.Render([view]);
            await session.Pipelines.ReadyAsync();
            graph.Render([view]);
            var liveAfterWarmup = device.LiveBindGroups;

            for (var frame = 0; frame < 10; frame++)
            {
                // Growing past the initial instance buffer replaces the view's cached bind group.
                if (frame == 4)
                {
                    tiles = 200;
                    tree.Invalidate();
                }
                graph.Render([view]);
            }

            Assert.Equal(liveAfterWarmup, device.LiveBindGroups);
        }
        finally
        {
            target.Destroy();
        }
    }

    [Fact]
    public async Task ImageBindGroupsAreReleasedWhenTheirTextureIsReplacedAndOnDestroy()
    {
        const int width = 32;
        const int height = 32;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var native = await GpuSession.CreateAsync(gpu);
        var device = new CountingDevice(native.Device);
        using var session = GpuSession.CreateBorrowed(device);

        var engine = await TextEngine.LoadAsync();
        using var atlas = new GlyphAtlas(engine);

        var images = new List<IGpuTexture>();
        IGpuTexture NewImage()
        {
            var tex = session.CreateTexture(new GpuTextureDescriptor
            {
                Label = $"test.image.{images.Count}",
                Size = new GpuExtent3D(4, 4, 1),
                Format = GpuTextureFormat.Rgba8Unorm,
                Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
            });
            images.Add(tex);
            return tex;
        }
        var current = NewImage();
        var tree = new UiTree(_ => new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100) },
            Children =
            [
                new UiNode
                {
                    Key = "img",
                    Style = new UiStyle { Width = DimensionValue.Px(16), Height = DimensionValue.Px(16) },
                    Image = new UiImage(UiImageSource.FromTexture(current)),
                },
            ],
        }, width, height);
        var surface = new UiSurface(tree);
        var liveBeforeRenderer = device.LiveBindGroups;
        var renderer = new UiRenderer(new UiRendererOptions
        {
            Session = session,
            Atlas = atlas,
            SurfaceFor = _ => surface,
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [renderer.Feature] });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.image.groups.target",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst,
        });

        try
        {
            var view = MakeHudView(target).ToRenderView();
            graph.Render([view]);
            await session.Pipelines.ReadyAsync();
            graph.Render([view]);
            var liveAfterFirstSwap = -1;

            for (var frame = 0; frame < 10; frame++)
            {
                // A resized Window Texture arrives as a new texture object.
                current = NewImage();
                tree.Invalidate();
                graph.Render([view]);
                if (frame == 0)
                {
                    liveAfterFirstSwap = device.LiveBindGroups;
                }
            }

            Assert.Equal(liveAfterFirstSwap, device.LiveBindGroups);
            renderer.Destroy();
            Assert.Equal(liveBeforeRenderer, device.LiveBindGroups);
        }
        finally
        {
            renderer.Destroy();
            target.Destroy();
            foreach (var tex in images)
            {
                tex.Destroy();
            }
        }
    }

    [Fact]
    public async Task SeparateOutputAndPublishOverlayCompositePremultipliedOverTarget()
    {
        const int width = 96;
        const int height = 64;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var engine = await TextEngine.LoadAsync();
        using var atlas = new GlyphAtlas(engine);

        var separateTex = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.separate.overlay",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc | GpuTextureUsage.TextureBinding,
        });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.separate.target",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst,
        });

        try
        {
            var root = new UiNode
            {
                Key = "root",
                Style = new UiStyle
                {
                    Width = DimensionValue.Percent(100),
                    Height = DimensionValue.Percent(100),
                },
                Children =
                [
                    new UiNode
                    {
                        Key = "badge",
                        Style = new UiStyle
                        {
                            Position = PositionMode.Absolute,
                            Left = DimensionValue.Px(8),
                            Top = DimensionValue.Px(8),
                            Width = DimensionValue.Px(28),
                            Height = DimensionValue.Px(20),
                            Background = new UiColor(0.95, 0.1, 0.1, 1.0),
                        },
                    },
                    new UiNode
                    {
                        Key = "translucent",
                        Style = new UiStyle
                        {
                            Position = PositionMode.Absolute,
                            Left = DimensionValue.Px(44),
                            Top = DimensionValue.Px(8),
                            Width = DimensionValue.Px(24),
                            Height = DimensionValue.Px(20),
                            Background = new UiColor(1.0, 1.0, 1.0, 0.5),
                        },
                    },
                ],
            };

            var surface = new UiSurface(
                new UiTree(root, width, height),
                new UiSurfaceOptions(SeparateOutput: separateTex, PublishOverlay: true));

            var observer = new OverlayObserverFeature();
            var path = new RenderPath("icicle.ui.observed", [UiRenderer.FeatureId, observer.Id], Kind: RenderPathKind.Interface);
            using var renderer = new UiRenderer(new UiRendererOptions
            {
                Session = session,
                Atlas = atlas,
                SurfaceFor = _ => surface,
            });
            using var graph = new RenderGraph(session, new RenderGraphOptions
            {
                Features = [renderer.Feature, observer],
            });

            var view = MakeHudView(target) with { Path = path, ClearColor = null };
            var bgClear = new GpuColor(0.0, 0.2, 0.8, 1.0);

            graph.Render([view.ToRenderView(bgClear)]);
            await session.Pipelines.ReadyAsync();
            graph.Render([view.ToRenderView(bgClear)]);

            Assert.True(observer.SawPublishedOverlay);

            var mainPixels = await session.ReadTextureAsync(target);
            var sepPixels = await session.ReadTextureAsync(separateTex);

            // Badge appears bright red in both separate overlay and composited main target.
            var mainBadge = PixelAt(mainPixels, width, 20, 16);
            var sepBadge = PixelAt(sepPixels, width, 20, 16);
            Assert.True(mainBadge.R > 220 && mainBadge.B < 40, $"mainBadge={mainBadge}");
            Assert.True(sepBadge.R > 220 && sepBadge.A == 255, $"sepBadge={sepBadge}");

            // Translucent 50% white blends premultiplied over blue background (R ~ 128, B ~ 230).
            var mainBlend = PixelAt(mainPixels, width, 56, 16);
            Assert.True(mainBlend.R is > 105 and < 150 && mainBlend.B > 200, $"mainBlend={mainBlend}");

            // Uncovered area is transparent in separate overlay and keeps blue clear color on main target.
            var sepEmpty = PixelAt(sepPixels, width, 80, 50);
            var mainEmpty = PixelAt(mainPixels, width, 80, 50);
            Assert.Equal((byte)0, sepEmpty.A);
            Assert.True(mainEmpty.B > 180 && mainEmpty.R < 20, $"mainEmpty={mainEmpty}");
        }
        finally
        {
            separateTex.Destroy();
            target.Destroy();
        }
    }

    [Fact]
    public async Task GrowsPerViewInstanceBufferWhenExceedingInitialCapacityAndDrawsLastInstance()
    {
        const int width = 128;
        const int height = 64;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var engine = await TextEngine.LoadAsync();
        using var atlas = new GlyphAtlas(engine);

        // 48 children * 128 bytes = 6144 bytes > 4096-byte initial instances buffer -> forces 2x growth to 8192 bytes.
        var children = new List<UiNode>(48);
        for (var i = 0; i < 47; i++)
        {
            children.Add(new UiNode
            {
                Key = $"tile-{i}",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = DimensionValue.Px(i * 2),
                    Top = DimensionValue.Px(2),
                    Width = DimensionValue.Px(2),
                    Height = DimensionValue.Px(10),
                    Background = new UiColor(0.2, 0.3, 0.4, 1.0),
                },
            });
        }
        children.Add(new UiNode
        {
            Key = "final-green",
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = DimensionValue.Px(80),
                Top = DimensionValue.Px(30),
                Width = DimensionValue.Px(24),
                Height = DimensionValue.Px(20),
                Background = new UiColor(0.1, 0.95, 0.2, 1.0),
            },
        });

        var surface = new UiSurface(new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100) },
            Children = children,
        }, width, height));

        using var renderer = new UiRenderer(new UiRendererOptions
        {
            Session = session,
            Atlas = atlas,
            SurfaceFor = _ => surface,
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [renderer.Feature] });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.grow.target",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });

        try
        {
            var view = MakeHudView(target);
            graph.Render([view.ToRenderView()]);
            await session.Pipelines.ReadyAsync();
            // Render twice to also exercise unchanged-stream skip path.
            graph.Render([view.ToRenderView()]);
            graph.Render([view.ToRenderView()]);

            var pixels = await session.ReadTextureAsync(target);
            var px = PixelAt(pixels, width, 92, 40);
            Assert.True(px.G > 220 && px.R < 50, $"Expected green from 48th instance after buffer grow, got {px}");
        }
        finally
        {
            target.Destroy();
        }
    }

    [Fact]
    public async Task ReusesUploadBackingArraysAcrossChangedAndResizedFrames()
    {
        const int width = 128;
        const int height = 64;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);

        var engine = await TextEngine.LoadAsync();
        using var atlas = new GlyphAtlas(engine);

        var tileStyle = new UiStyle
        {
            Position = PositionMode.Absolute,
            Left = DimensionValue.Px(0),
            Top = DimensionValue.Px(0),
            Width = DimensionValue.Px(2),
            Height = DimensionValue.Px(2),
            Background = new UiColor(0.2, 0.3, 0.4, 1.0),
        };
        var grad = UiGradient.Linear(
            90,
            [new UiColorStop(0.0, new UiColor(0.2, 0.2, 0.8, 1.0)), new UiColorStop(1.0, new UiColor(0.8, 0.2, 0.2, 1.0))],
            UiGradientSpace.Srgb);

        UiNode BuildRoot(int tileCount, UiColor swatchColor)
        {
            var kids = new UiNode[tileCount + 2];
            kids[0] = new UiNode
            {
                Key = "clipped-grad",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 0,
                    Top = 0,
                    Width = 8,
                    Height = 8,
                    Overflow = OverflowMode.Clip,
                    Background = grad,
                },
            };
            for (var i = 0; i < tileCount; i++)
            {
                kids[i + 1] = new UiNode { Key = $"t-{i}", Style = tileStyle };
            }
            kids[^1] = new UiNode
            {
                Key = "swatch",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 80,
                    Top = 20,
                    Width = 24,
                    Height = 24,
                    Background = swatchColor,
                },
            };
            return new UiNode
            {
                Key = "root",
                Style = new UiStyle { Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100) },
                Children = kids,
            };
        }

        // 1000 instances * 128 B = 128 KB (> 85 KB LOH threshold).
        var greenRoot = BuildRoot(1000, new UiColor(0.1, 0.95, 0.2, 1.0));
        var redRoot = BuildRoot(1000, new UiColor(0.95, 0.1, 0.15, 1.0));
        var blueSmallRoot = BuildRoot(8, new UiColor(0.1, 0.2, 0.95, 1.0));
        var greenMidRoot = BuildRoot(400, new UiColor(0.1, 0.95, 0.2, 1.0));
        var emptyRoot = new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100) },
        };

        var current = greenRoot;
        var tree = new UiTree(_ => current, width, height);
        var surface = new UiSurface(tree);

        using var renderer = new UiRenderer(new UiRendererOptions
        {
            Session = session,
            Atlas = atlas,
            SurfaceFor = _ => surface,
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [renderer.Feature] });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.upload.reuse.target",
            Size = new GpuExtent3D(width, height, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });

        try
        {
            var view = MakeHudView(target);
            var clearA = MakeHudView(target) with { ClearColor = [0.05f, 0.05f, 0.05f, 1f] };
            var clearB = MakeHudView(target) with { ClearColor = [0.15f, 0.05f, 0.05f, 1f] };
            var rvA = clearA.ToRenderView();
            var rvB = clearB.ToRenderView();
            graph.Render([view.ToRenderView()]);
            await session.Pipelines.ReadyAsync();
            graph.Render([rvA]);
            graph.Render([rvB]);

            // 8 frames alternating clear rect (128 KB changed instance stream each => >1 MB if copied with ToArray()).
            var alloc = Allocations.Measure(() =>
            {
                for (var f = 0; f < 8; f++)
                {
                    graph.Render([(f & 1) == 0 ? rvA : rvB]);
                }
            });
            Assert.True(alloc < 400_000, $"Expected reused upload backing arrays without per-frame LOH ToArray copies, got {alloc} bytes.");

            // Same-size content update (green -> red -> green) uploads updated instance data.
            current = redRoot;
            tree.Invalidate();
            graph.Render([view.ToRenderView()]);
            var pxRed = PixelAt(await session.ReadTextureAsync(target), width, 92, 32);
            Assert.True(pxRed.R > 220 && pxRed.G < 50, $"Expected red swatch after same-size update, got {pxRed}");

            current = greenRoot;
            tree.Invalidate();
            graph.Render([view.ToRenderView()]);
            var pxGreen = PixelAt(await session.ReadTextureAsync(target), width, 92, 32);
            Assert.True(pxGreen.G > 220 && pxGreen.R < 50, $"Expected green swatch after alternating uploads, got {pxGreen}");

            // Shrink below backing array capacity and confirm new color renders cleanly.
            current = blueSmallRoot;
            tree.Invalidate();
            graph.Render([view.ToRenderView()]);
            var pxBlue = PixelAt(await session.ReadTextureAsync(target), width, 92, 32);
            Assert.True(pxBlue.B > 220 && pxBlue.R < 50, $"Expected blue swatch after shrinking instance stream, got {pxBlue}");

            // Grow again within existing backing capacity.
            current = greenMidRoot;
            tree.Invalidate();
            graph.Render([view.ToRenderView()]);
            var pxMid = PixelAt(await session.ReadTextureAsync(target), width, 92, 32);
            Assert.True(pxMid.G > 220 && pxMid.R < 50, $"Expected green swatch after re-growing within capacity, got {pxMid}");

            // Empty instance stream (length 0) succeeds with zero GPU validation errors.
            current = emptyRoot;
            tree.Invalidate();
            graph.Render([view.ToRenderView()]);
        }
        finally
        {
            target.Destroy();
        }
    }

    private sealed class TestUiGpuHost(IGpu gpu, HostInputQueue? input = null, Func<double>? clock = null) : IRenderHost
    {
        public string Name => "test-ui-gpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
        public IHostInput? Input { get; } = input;
        public Dictionary<string, RgbaImage> Screenshots { get; } = new(StringComparer.Ordinal);
        public double? Now() => clock?.Invoke();

        public Func<string, RgbaImage, Task> WriteImageAsync => (path, image) =>
        {
            Screenshots[path] = image;
            return Task.CompletedTask;
        };
    }

    private sealed class RecordingRedrawRequest : IRedrawRequest
    {
        public int Count { get; private set; }
        public void Request() => Count++;
    }

    [Fact]
    public async Task UiUsesUnscaledTimeDuringSlowMotionAndPause()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestUiGpuHost(gpu, new HostInputQueue());
        await using var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, HostInputPlugin.Instance, UiPlugin.Plugin], Host: host));
        await app.StartAsync();
        var runtime = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!;
        app.Step(0);
        var start = runtime.Clock();
        app.Clock.Scale = 0.25;
        app.Step(0.4);
        Assert.Equal(400, runtime.Clock() - start, 3);
        app.Clock.Paused = true;
        app.Step(5);
        Assert.Equal(5400, runtime.Clock() - start, 3);
    }

    [Fact]
    public async Task TheUiOfTheGameGetsNoInputWhileTheDevConsoleIsOpen()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var input = new HostInputQueue();
        await using var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, UiPlugin.Plugin, DevConsolePlugin.Instance], Host: new TestUiGpuHost(gpu, input)));
        await app.StartAsync();
        var clicks = 0;
        var keys = 0;
        var tree = new UiTree(new UiNode
        {
            Key = "button",
            Style = new UiStyle { Width = 100.0, Height = 100.0 },
            Focusable = true,
            OnClick = _ => clicks++,
            OnKeyDown = _ => keys++,
        }, 100, 100);
        tree.Layout();
        app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.SetWindowUi("main", tree);
        void Click()
        {
            var down = new PointerInputEvent("main", PointerPhase.Down, 1, 50, 50, Button: 0, Buttons: 1);
            var key = new KeyInputEvent("main", KeyPhase.Down, "KeyA", "a");
            input.Push(down, down with { Phase = PointerPhase.Up, Buttons = 0 }, key, key with { Phase = KeyPhase.Up });
            app.Step(0.01);
        }
        void Toggle()
        {
            input.Push(new KeyInputEvent("main", KeyPhase.Down, "Backquote", "`"), new KeyInputEvent("main", KeyPhase.Up, "Backquote", "`"));
            app.Step(0.01);
        }

        Click();
        Assert.Equal((1, 1), (clicks, keys));
        Toggle();
        Click();
        Assert.Equal((1, 1), (clicks, keys));
        Toggle();
        Click();
        Assert.Equal((2, 2), (clicks, keys));
    }

    [Fact]
    public async Task UiPluginRendersHudOver3dHandlesScaledInputAndWorldSurfaceRaycastAndRpcs()
    {
        const int width = 128;
        const int height = 96;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var hostInput = new HostInputQueue();
        var host = new TestUiGpuHost(gpu, hostInput);

        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, HostInputPlugin.Instance, UiPlugin.Plugin],
            Host: host));
        await app.StartAsync();

        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = width, ["height"] = height });

            // 3D perspective camera at z = 3 looking down -Z toward the origin.
            var cam3d = app.World.Spawn([
                .. CameraComponents.Camera3d(new Dictionary<string, object?>
                {
                    ["clear"] = "color",
                    ["clearColor"] = new float[] { 0.04f, 0.06f, 0.14f, 1f },
                }),
                new ComponentInit(CoreComponents.Transform, new Dictionary<string, object?>
                {
                    ["translation"] = new float[] { 0f, 0f, 3f },
                }),
            ]);

            // 2D HUD camera on main window and offscreen image:0 world UI camera.
            app.World.Spawn([
                .. UiPlugin.UiHudCamera(),
                new ComponentInit(CoreComponents.Transform),
            ]);
            app.World.Spawn([
                .. UiPlugin.UiWorldCamera(0, 128, 128),
                new ComponentInit(CoreComponents.Transform),
            ]);

            // World panel entity centered at origin (2m x 2m facing +Z toward cam3d).
            var panelEntity = app.World.Spawn([
                new ComponentInit(CoreComponents.Transform, new Dictionary<string, object?>
                {
                    ["translation"] = new float[] { 0f, 0f, 0f },
                }),
            ]);

            var runtime = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource);
            Assert.NotNull(runtime);

            var hudClicks = 0;
            var hudTree = new UiTree(new UiNode
            {
                Key = "hud-root",
                Style = new UiStyle
                {
                    Width = DimensionValue.Percent(100),
                    Height = DimensionValue.Percent(100),
                },
                Children =
                [
                    new UiNode
                    {
                        Key = "hud-btn",
                        Role = UiRole.Button,
                        Name = "Start",
                        Text = new UiText("Go", new TextStyle("ui", 12, 16)),
                        Style = new UiStyle
                        {
                            Position = PositionMode.Absolute,
                            Left = DimensionValue.Px(4),
                            Top = DimensionValue.Px(4),
                            Width = DimensionValue.Px(32),
                            Height = DimensionValue.Px(20),
                            Background = new UiColor(0.92, 0.15, 0.15, 1.0),
                            Color = UiColor.White,
                            Cursor = "pointer",
                        },
                        OnClick = _ => hudClicks++,
                    },
                ],
            }, width, height);
            runtime.SetWindowUi("main", hudTree);

            var worldClicks = 0;
            var worldTree = new UiTree(new UiNode
            {
                Key = "panel-root",
                Style = new UiStyle
                {
                    Width = DimensionValue.Percent(100),
                    Height = DimensionValue.Percent(100),
                    Background = new UiColor(0.1, 0.2, 0.4, 1.0),
                },
                Children =
                [
                    new UiNode
                    {
                        Key = "panel-btn",
                        Role = UiRole.Button,
                        Name = "World Action",
                        Style = new UiStyle
                        {
                            Position = PositionMode.Absolute,
                            Left = DimensionValue.Px(24),
                            Top = DimensionValue.Px(24),
                            Width = DimensionValue.Px(80),
                            Height = DimensionValue.Px(80),
                            Background = new UiColor(0.15, 0.85, 0.25, 1.0),
                        },
                        OnClick = _ => worldClicks++,
                    },
                ],
            }, 128, 128);
            runtime.SetImageUi(0, worldTree);
            runtime.RegisterWorldSurface("panel-0", new WorldUiSurfaceOptions
            {
                Image = 0,
                Entity = panelEntity,
                Camera = cam3d,
                Width = 2.0,
                Height = 2.0,
                Window = "main",
            });

            // Warm up pipelines and propagate transforms & extracted RenderViews.
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            // Click the 2D HUD button at top-left (16, 12).
            hostInput.Push(
                new PointerInputEvent("main", PointerPhase.Down, 1, 16, 12, 0, 1),
                new PointerInputEvent("main", PointerPhase.Up, 1, 16, 12, 0, 0));
            app.Step(1.0 / 60.0);
            Assert.Equal(1, hudClicks);
            Assert.Equal(0, worldClicks);
            var inputFrame = app.World.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!;
            Assert.True(inputFrame.IsConsumed(0));
            Assert.True(inputFrame.IsConsumed(1));
            Assert.Equal("pointer", hostInput.Cursors["main"]);

            // Click window center (64, 48), which unprojects directly onto world panel center (u=0.5, v=0.5 -> pixel 64, 64).
            hostInput.Push(
                new PointerInputEvent("main", PointerPhase.Down, 1, 64, 48, 0, 1),
                new PointerInputEvent("main", PointerPhase.Up, 1, 64, 48, 0, 0));
            app.Step(1.0 / 60.0);
            Assert.Equal(1, worldClicks);
            Assert.True(inputFrame.IsConsumed(0));
            Assert.True(inputFrame.IsConsumed(1));

            // Click far bottom-right corner (124, 92) outside the 2m x 2m panel at z=0 (fovY=45 deg, d=3 -> halfH=1.24m).
            hostInput.Push(new PointerInputEvent("main", PointerPhase.Down, 1, 124, 92, 0, 1));
            app.Step(1.0 / 60.0);
            Assert.Equal(1, worldClicks);
            Assert.False(inputFrame.IsConsumed(0));

            // Screenshot confirms HUD red button painted at native resolution.
            var shot = (await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "hud.png" }))!.AsObject();
            Assert.False(shot["likelyBlank"]!.GetValue<bool>());
            var img = host.Screenshots["hud.png"];
            var btnPx = PixelAt(img.Pixels, img.Width, 8, 8);
            Assert.True(btnPx.R > 200 && btnPx.B < 60, $"Expected red HUD button pixel, got {btnPx}");

            // RPC: ui.fonts (read)
            var fonts = (await CallRpcAsync(app, "ui.fonts"))!.AsObject();
            var engineInfo = fonts["engine"]!.AsObject();
            Assert.False(string.IsNullOrEmpty(engineInfo["freetype"]!.GetValue<string>()));
            Assert.False(string.IsNullOrEmpty(engineInfo["harfbuzz"]!.GetValue<string>()));
            Assert.Equal(64, engineInfo["wasmSha256"]!.GetValue<string>().Length);
            var faces = fonts["faces"]!.AsArray();
            Assert.Contains(faces, f => f!["family"]!.GetValue<string>() == "Inter" && f["source"]!.GetValue<string>() == "bundled");
            Assert.Contains(faces, f => f!["family"]!.GetValue<string>() == "Noto Sans SC");
            Assert.Contains(faces, f => f!["family"]!.GetValue<string>() == "Icicle Icons");
            Assert.True(fonts["atlas"]!["glyphs"]!.GetValue<int>() > 0);
            Assert.NotNull(fonts["missing"]!.AsArray());

            // RPC: ui.surfaces (read)
            var surfaces = (await CallRpcAsync(app, "ui.surfaces"))!.AsObject();
            var winArr = surfaces["windows"]!.AsArray();
            Assert.Single(winArr);
            Assert.Equal("main", winArr[0]!["id"]!.GetValue<string>());
            Assert.Equal(width, winArr[0]!["width"]!.GetValue<double>());
            var imgArr = surfaces["images"]!.AsArray();
            Assert.Single(imgArr);
            Assert.Equal(0, imgArr[0]!["image"]!.GetValue<int>());
            Assert.Equal("image:0", imgArr[0]!["id"]!.GetValue<string>());
            var panelsArr = surfaces["worldPanels"]!.AsArray();
            Assert.Single(panelsArr);
            Assert.Equal("panel-0", panelsArr[0]!["id"]!.GetValue<string>());
            Assert.Equal(panelEntity.Raw, panelsArr[0]!["entity"]!.GetValue<ulong>());

            // RPC: ui.tree (read) — default main window, image:0, root filter, depth limit, and unknown errors.
            var mainTree = (await CallRpcAsync(app, "ui.tree"))!.AsObject();
            Assert.Equal("main", mainTree["surface"]!.GetValue<string>());
            Assert.Contains(mainTree["nodes"]!.AsArray(), n => n!["id"]!.GetValue<string>() == "hud-root/hud-btn");

            var panelTreeJson = (await CallRpcAsync(app, "ui.tree", new JsonObject { ["image"] = 0, ["root"] = "panel-root/panel-btn", ["depth"] = 0 }))!.AsObject();
            Assert.Equal("image:0", panelTreeJson["surface"]!.GetValue<string>());
            var singleNode = Assert.Single(panelTreeJson["nodes"]!.AsArray())!.AsObject();
            Assert.Equal("panel-root/panel-btn", singleNode["id"]!.GetValue<string>());
            Assert.Equal("button", singleNode["role"]!.GetValue<string>());
            Assert.Equal("World Action", singleNode["name"]!.GetValue<string>());

            var unknownSurfaceErr = await Assert.ThrowsAsync<IcicleError>(() =>
                CallRpcAsync(app, "ui.tree", new JsonObject { ["window"] = "missing" }));
            Assert.Equal(IcicleErrorCodes.UnknownName, unknownSurfaceErr.Code);

            var unknownRootErr = await Assert.ThrowsAsync<IcicleError>(() =>
                CallRpcAsync(app, "ui.tree", new JsonObject { ["window"] = "main", ["root"] = "nope" }));
            Assert.Equal(IcicleErrorCodes.UnknownName, unknownRootErr.Code);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheUiOfTheGameIsSeenInAWindowThatLooksAtTheScene(bool isMainShown)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestUiGpuHost(gpu, new HostInputQueue());
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, HostInputPlugin.Instance, UiPlugin.Plugin], Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 128, ["height"] = 128 });
        await CallRpcAsync(app, "render.add_window", new JsonObject { ["window"] = "viewport", ["width"] = 128, ["height"] = 64 });
        await CallRpcAsync(app, "render.set_view_override", JsonNode.Parse("""
            {"window":"viewport","override":{"transform":{"translation":[0,0,5],"rotation":[0,0,0,1]},"projection":{"kind":"perspective","fovY":1,"near":0.1,"far":100}}}
            """)!.AsObject());
        if (!isMainShown) await CallRpcAsync(app, "render.set_enabled", new JsonObject { ["window"] = "main", ["enabled"] = false });
        app.World.Spawn([.. UiPlugin.UiHudCamera(), new ComponentInit(CoreComponents.Transform)]);
        // The right half of the window.
        var all = DimensionValue.Percent(100);
        var tree = new UiTree(new UiNode
        {
            Style = new UiStyle { Width = all, Height = all },
            Children =
            [
                new UiNode
                {
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute, Left = DimensionValue.Percent(50), Top = 0.0, Width = DimensionValue.Percent(50), Height = all,
                        Background = new UiColor(0.92, 0.15, 0.15, 1.0),
                    },
                },
            ],
        });
        app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.SetWindowUi("main", tree);
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);

        await CallRpcAsync(app, "render.screenshot", new JsonObject { ["window"] = "viewport", ["path"] = "viewport.png" });

        var picture = host.Screenshots["viewport.png"];
        bool IsRed(int x) => PixelAt(picture.Pixels, picture.Width, x, 32) is { R: > 200, B: < 60 };
        // Beside the main window the UI keeps the square that it is laid out for there, in the middle of the other one.
        var (left, right) = isMainShown ? (64, 96) : (64, 128);
        Assert.Equal([false, true, true, false], [IsRed(left - 2), IsRed(left + 2), IsRed(right - 2), right < 128 && IsRed(right + 2)]);
        Assert.Equal(isMainShown ? (128, 128) : (128, 64), (tree.Width, tree.Height));
    }

    [Fact]
    public async Task TextEngineOnFacesChangedRequestsRedrawAndWorldImeProjectsToWindowCoords()
    {
        var backend = new NativeTextBackend();
        var engine = TextEngine.Create(backend);
        using var atlas = new GlyphAtlas(engine);
        var hostInput = new HostInputQueue();
        var redraw = new RecordingRedrawRequest();

        var app = App.Create(new AppOptions(
            Plugins: [RenderViewsPlugin.Plugin, HostInputPlugin.Instance],
            Host: NoHost.Instance));
        await app.StartAsync();
        try
        {
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);

            using var runtime = new UiRuntime(new UiRuntimeOptions
            {
                Atlas = atlas,
                HostInput = hostInput,
                World = app.World,
            });

            // 1. System fallback font load fires TextEngine.OnFacesChanged -> requests RedrawRequest.
            var before = redraw.Count;
            var iconCp = UiIcons.IconCodePoint(IconName.Check, 16);
            engine.UseFallback(cp => cp == (uint)iconCp
                ? Task.FromResult<HostFontFile?>(new HostFontFile(
                    BundledFonts.ReadBytes("icicle-icons.ttf"),
                    0,
                    "FallbackIcons",
                    "/virtual/icicle-icons.ttf"))
                : Task.FromResult<HostFontFile?>(null));
            _ = engine.Shape(char.ConvertFromUtf32(iconCp), new ShapeStyle("ui", 16));
            await engine.SettledAsync();
            Assert.Equal(before + 1, redraw.Count);

            // 2. Focus a textbox on a world-space panel and verify IME rect projects into window pixels.
            var views = app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!;
            var proj = CameraComponents.ProjectionMatrix(new ProjectionData { Kind = "perspective", FovY = MathF.PI / 2f, Near = 0.1f, Far = 100f }, 200f, 200f);
            views.SetDirectViews([
                // Draws first, but the Scene of the window is the one in 3D.
                new CameraView
                {
                    Id = "cam-2d",
                    Camera = Entity.None,
                    Window = "main",
                    Path = new RenderPath("icicle.2d", [], Kind: RenderPathKind.Scene2D),
                    Target = new FakeGpuTexture("cam-2d", 200, 200),
                    Viewport = (0, 0, 200, 200),
                    Projection = CameraComponents.ProjectionMatrix(new ProjectionData { Kind = "orthographic" }, 200f, 200f),
                    Transform = [1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 2f],
                },
                new CameraView
                {
                    Id = "cam-3d",
                    Camera = Entity.None,
                    Window = "main",
                    Path = new RenderPath("icicle.forwardPlus", []),
                    Target = new FakeGpuTexture("cam-3d", 200, 200),
                    Viewport = (0, 0, 200, 200),
                    Projection = proj,
                    Transform =
                    [
                        1f, 0f, 0f, 0f,
                        0f, 1f, 0f, 0f,
                        0f, 0f, 1f, 2f,
                    ],
                },
            ]);

            var panelTree = new UiTree(new UiNode
            {
                Key = "root",
                Style = new UiStyle { Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100) },
                Children =
                [
                    new UiNode
                    {
                        Key = "input",
                        TextInput = new UiTextInput { Value = "abc", OnChange = _ => { } },
                        Style = new UiStyle
                        {
                            Position = PositionMode.Absolute,
                            Left = DimensionValue.Px(25),
                            Top = DimensionValue.Px(25),
                            Width = DimensionValue.Px(50),
                            Height = DimensionValue.Px(50),
                        },
                    },
                ],
            }, 100, 100);
            runtime.SetImageUi(1, panelTree);
            runtime.RegisterWorldSurface("ime-panel", new WorldUiSurfaceOptions
            {
                Image = 1,
                Transform =
                [
                    1.0, 0.0, 0.0, 0.0,
                    0.0, 1.0, 0.0, 0.0,
                    0.0, 0.0, 1.0, 0.0,
                ],
                Width = 2.0,
                Height = 2.0,
                Window = "main",
            });

            // Click center of the 200x200 window (100, 100) -> center of panel (50, 50) -> focuses textbox.
            hostInput.Push(new PointerInputEvent("main", PointerPhase.Down, 1, 100, 100, 0, 1));
            runtime.DrainHostInput();

            Assert.True(hostInput.ImeStates.TryGetValue("main", out var ime));
            Assert.NotNull(ime);
            // With fovY=90 deg at z=2, the 2x2 quad spans [-0.5, 0.5] in NDC -> window [50, 150].
            // Textbox [25, 75] projects to window [75, 125], and the IME caret after "abc" sits inside [75, 125]
            // (shifted by +50 px relative to the panel's [25, 75] coordinates).
            Assert.InRange(ime.Rect.X, 75f, 125f);
            Assert.InRange(ime.Rect.Y, 75f, 125f);
            Assert.InRange(ime.Rect.Width, 0f, 50f);
            Assert.InRange(ime.Rect.Height, 1f, 50f);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void KeysAreMarkedAsTypedWhileATextFieldHasTheFocus()
    {
        using var engine = TextEngine.Create(new NativeTextBackend());
        using var atlas = new GlyphAtlas(engine);
        var hostInput = new HostInputQueue();
        using var runtime = new UiRuntime(new UiRuntimeOptions { Atlas = atlas, HostInput = hostInput });
        var tree = new UiTree(new UiNode
        {
            Key = "root",
            Style = new UiStyle { Width = 200.0, Height = 100.0, FlexDirection = FlexDirection.Column },
            Children =
            [
                new UiNode { Key = "name", TextInput = new UiTextInput { Value = "", OnChange = _ => { } }, Style = new UiStyle { Width = 200.0, Height = 50.0 } },
                new UiNode { Key = "break", Role = UiRole.Button, Style = new UiStyle { Width = 200.0, Height = 50.0 }, OnClick = _ => throw new InvalidOperationException("broken") },
            ],
        }, 200, 100);
        tree.Layout();
        runtime.SetWindowUi("main", tree);
        var frame = new InputFrameStore(hostInput);
        bool[] Typed(params HostInputEvent[] events)
        {
            hostInput.Push(events);
            frame.Step();
            try { runtime.DrainHostInput(frame); }
            catch (InvalidOperationException) { }
            return [.. events.Select((_, i) => frame.IsTyped(i))];
        }
        static PointerInputEvent Mouse(PointerPhase phase, double y) => new("main", phase, 1, 100, y, 0, phase == PointerPhase.Down ? 1 : 0);
        var key = new KeyInputEvent("main", KeyPhase.Down, "KeyP", "p");

        Assert.Equal([false], Typed(key));
        // The click and the first key can come in one Step.
        Assert.Equal([false, false, true], Typed(Mouse(PointerPhase.Down, 25), Mouse(PointerPhase.Up, 25), key));
        Assert.Equal([true, false, true], Typed(key, new TextInputEvent("main", "p"), new KeyInputEvent("main", KeyPhase.Down, "ArrowUp", "ArrowUp")));
        // The one behind the event that breaks the Step has not come to the field, but was meant for it.
        Assert.Equal([true, false, false, true], Typed(key, Mouse(PointerPhase.Down, 75), Mouse(PointerPhase.Up, 75), key));
    }

    [Fact]
    public void UiRuntimeScalesPointerLockDeltasByWindowScale()
    {
        using var engine = TextEngine.Create(new NativeTextBackend());
        using var atlas = new GlyphAtlas(engine);
        var hostInput = new HostInputQueue();
        using var runtime = new UiRuntime(new UiRuntimeOptions { Atlas = atlas, HostInput = hostInput });

        var deltas = new List<(double Dx, double Dy)>();
        var lockPointer = true;
        var tree = new UiTree(new UiNode
        {
            Key = "surface",
            Style = new UiStyle { Width = 100.0, Height = 100.0 },
            OnPointerDown = e => e.Capture(pointerLock: lockPointer),
            OnDrag = e => deltas.Add((e.Dx, e.Dy)),
        }, 100, 100, scale: 2.0);
        tree.Layout();
        runtime.SetWindowUi("main", tree);

        // Pointer-locked drag: physical Dx/Dy divided by window scale (2.0).
        hostInput.Push(
            new PointerInputEvent("main", PointerPhase.Down, 1, 80.0, 60.0, Button: 2, Buttons: 2),
            new PointerInputEvent("main", PointerPhase.Move, 1, 80.0, 60.0, Button: -1, Buttons: 2, Dx: 40.0, Dy: -20.0),
            new PointerInputEvent("main", PointerPhase.Up, 1, 80.0, 60.0, Button: 2, Buttons: 0));
        runtime.DrainHostInput();

        Assert.Single(deltas);
        Assert.Equal(20.0, deltas[0].Dx, 6);
        Assert.Equal(-10.0, deltas[0].Dy, 6);

        // Unlocked drag (Dx/Dy remain null): logical X/Y difference scaled by 2.0.
        lockPointer = false;
        hostInput.Push(
            new PointerInputEvent("main", PointerPhase.Down, 1, 40.0, 40.0, Button: 0, Buttons: 1),
            new PointerInputEvent("main", PointerPhase.Move, 1, 70.0, 20.0, Button: -1, Buttons: 1),
            new PointerInputEvent("main", PointerPhase.Up, 1, 70.0, 20.0, Button: 0, Buttons: 0));
        runtime.DrainHostInput();

        Assert.Equal(2, deltas.Count);
        Assert.Equal(15.0, deltas[1].Dx, 6);
        Assert.Equal(-10.0, deltas[1].Dy, 6);
    }

    [Fact]
    public async Task RenderViewsWindowOverridePrefers3dOver2dOverUi()
    {
        var app = App.Create(new AppOptions(
            Plugins: [RenderViewsPlugin.Plugin],
            Host: NoHost.Instance));
        await app.StartAsync();
        try
        {
            var views = app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!;
            var tex = new FakeGpuTexture("main", 100, 100);
            views.Targets = new ViewTargets(
                new Dictionary<string, IGpuTexture>(StringComparer.Ordinal) { ["main"] = tex },
                [
                    new RenderPath("icicle.ui", [], Kind: RenderPathKind.Interface),
                    new RenderPath("icicle.2d", [], Kind: RenderPathKind.Scene2D),
                    new RenderPath("icicle.forwardPlus", []),
                ]);

            var uiCam = app.World.Spawn([
                .. CameraComponents.Camera2d(new Dictionary<string, object?> { ["path"] = "icicle.ui", ["order"] = -2 }),
            ]);
            var cam2d = app.World.Spawn([
                .. CameraComponents.Camera2d(new Dictionary<string, object?> { ["order"] = -1 }),
            ]);
            var cam3d = app.World.Spawn([
                .. CameraComponents.Camera2d(new Dictionary<string, object?> { ["path"] = "icicle.forwardPlus", ["order"] = 0 }),
            ]);

            var ov = new ResolvedViewOverride(
                new ViewOverrideTransform([9f, 8f, 7f], [0f, 0f, 0f, 1f]),
                new ViewOverrideProjection("perspective", 0.1f, 100f, MathF.PI / 3f, null),
                Camera: null);
            views.SetOverride("main", ov);

            // Even when icicle.ui (-2) and icicle.2d (-1) precede icicle.forwardPlus (0), override targets the 3D view.
            views.Extract(app.World);
            var byCam = views.Views.ToDictionary(static v => v.Camera);
            Assert.False(views.IsOverridden(byCam[uiCam].Id));
            Assert.False(views.IsOverridden(byCam[cam2d].Id));
            Assert.True(views.IsOverridden(byCam[cam3d].Id));

            // Without 3D views, override prefers icicle.2d (-1) over icicle.ui (-2).
            app.World.Despawn(cam3d);
            views.Extract(app.World);
            byCam = views.Views.ToDictionary(static v => v.Camera);
            Assert.False(views.IsOverridden(byCam[uiCam].Id));
            Assert.True(views.IsOverridden(byCam[cam2d].Id));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
