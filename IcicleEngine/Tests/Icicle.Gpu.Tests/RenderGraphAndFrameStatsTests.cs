using Icicle.Gpu;

namespace Icicle.Gpu.Tests;

public sealed class RenderGraphAndFrameStatsTests
{
    private sealed class ViewFeatureStub(
        string id,
        Action<IGraphBuilder, ViewContext> setup,
        IReadOnlyList<string>? before = null,
        IReadOnlyList<string>? after = null,
        IReadOnlyList<string>? publishes = null) : IViewFeature
    {
        public string Id => id;
        public IReadOnlyList<string>? Before => before;
        public IReadOnlyList<string>? After => after;
        public IReadOnlyList<string>? Publishes => publishes;
        public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
    }

    private sealed class FrameFeatureStub(
        string id,
        Action<IGraphBuilder> setup,
        IReadOnlyList<string>? before = null,
        IReadOnlyList<string>? after = null,
        IReadOnlyList<string>? publishes = null) : IFrameFeature
    {
        public string Id => id;
        public IReadOnlyList<string>? Before => before;
        public IReadOnlyList<string>? After => after;
        public IReadOnlyList<string>? Publishes => publishes;
        public void Setup(IGraphBuilder graph) => setup(graph);
    }

    private sealed class DisposableCounter : IDisposable
    {
        public int DisposedCount { get; private set; }
        public void Dispose() => DisposedCount++;
    }

    [Fact]
    public void FrameWindowTracksSlidingWindowBackpressureAndStuckFrames()
    {
        double now = 1000;
        var win = new FrameWindow(() => now, timestampsSupported: true);

        Assert.Equal(GpuUnavailableReason.NoSamples, win.Read().GpuUnavailable);
        Assert.True(win.Ready());
        var settle1 = win.Submitted();
        Assert.True(win.Ready());
        var settle2 = win.Submitted();
        Assert.False(win.Ready()); // inFlight == 2 -> held back
        Assert.Equal(2, win.Read().InFlight);

        now = 1250;
        settle1(true);
        Assert.True(win.Ready()); // inFlight == 1
        Assert.True(win.RecordGpuTime(4.0));
        Assert.True(win.RecordGpuTime(6.0));
        Assert.False(win.RecordGpuTime(-0.1));
        Assert.False(win.RecordGpuTime(1000.1));
        Assert.False(win.RecordGpuTime(double.NaN));

        var mid = win.Read();
        Assert.Equal(250, mid.SampleMs);
        Assert.Equal(4.0, mid.CompletedFps, 3);
        Assert.Equal(16.0, mid.RequestedFps!.Value, 3);
        Assert.Equal(5.0, mid.GpuFrameMs!.Value, 3);
        Assert.Equal(2, mid.GpuSamples);
        Assert.Null(mid.GpuUnavailable);

        // Advance past 1s window: pending frame 2 stops counting as in-flight and old samples prune out.
        now = 2500;
        var later = win.Read();
        Assert.Equal(1000, later.SampleMs);
        Assert.Equal(0, later.InFlight);
        Assert.Equal(0, later.CompletedFps);
        Assert.Equal(0, later.GpuSamples);
        Assert.Equal(GpuUnavailableReason.NoSamples, later.GpuUnavailable);
        settle2(false);

        var unsupported = new FrameWindow(() => now, timestampsSupported: false);
        Assert.Equal(GpuUnavailableReason.Unsupported, unsupported.Read().GpuUnavailable);
    }

    [Fact]
    public void FailedGraphCompilationNeverReusesThePreviousPlanOnRetry()
    {
        using var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        using var target = session.CreateBuffer(new GpuBufferDescriptor { Size = 16, Usage = GpuBufferUsage.CopyDst });
        var usage = GraphBufferUsage.CopyDst;
        var executed = 0;
        var feature = new FrameFeatureStub("copy", g =>
        {
            var buffer = g.ImportBuffer("target", target);
            g.Output(buffer);
            g.CopyPass("write", new PassDeclaration { Writes = [GraphAccess.Write(buffer, usage)] },
                (_, _) => executed++);
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature], Validate = true });
        graph.Render([]);
        usage = GraphBufferUsage.Storage;
        for (var i = 0; i < 2; i++)
            Assert.Contains("target", Assert.Throws<InvalidOperationException>(() => graph.Render([])).Message);
        Assert.Equal(1, executed);
    }

    [Fact]
    public void DisposingGraphReleasesPooledAndHistoryResourcesButPreservesImports()
    {
        using var session = GpuSession.CreateBorrowed(new FakeGpuDevice([]));
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Size = new(8, 8),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        var baseline = session.Stats();
        var feature = new ViewFeatureStub("draw", (g, view) =>
        {
            var scratch = g.CreateBuffer("scratch", new GraphBufferDescriptor(64));
            var history = g.History("color", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });
            g.RasterPass("draw", new RasterPassDeclaration
            {
                Reads = [GraphAccess.Read(scratch, GraphBufferUsage.Uniform)],
                Color = [view.Target, history.Current],
            }, (pass, _) => pass.Draw(3));
        });
        var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        graph.Render([new RenderView("v", new RenderPath("p", ["draw"]), target)]);
        Assert.Equal(1, session.Stats().Buffers);
        Assert.Equal(3, session.Stats().Textures);
        graph.Dispose();
        graph.Dispose();
        Assert.True(session.IsLive(target));
        Assert.Equal(baseline, session.Stats());
    }

    [Fact]
    public void RenderGraphCullsUnusedPassesPoolsTransientsAndMarksSinglePassAttachment()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        var ran = new List<string>();

        var f = new ViewFeatureStub("draw", (g, v) =>
        {
            var dead = g.CreateTexture("dead", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });
            g.RasterPass("dead-pass", new RasterPassDeclaration { Color = [dead] }, (_, _) => ran.Add("dead"));

            var scratch = g.CreateTexture("scratch", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });
            g.RasterPass("scratch-pass", new RasterPassDeclaration { Color = [scratch] }, (p, r) =>
            {
                ran.Add("scratch");
                r.DrawBucket("bucket.a");
                r.DrawBucket("bucket.b");
                p.Draw(3);
            });

            var depth = g.CreateTexture("depth", new GraphTextureDescriptor { Format = GpuTextureFormat.Depth32Float, ClearDepth = 0f });
            g.RasterPass("main", new RasterPassDeclaration
            {
                Color = [v.Target],
                Depth = depth,
                Reads = [GraphAccess.Read(scratch, GraphTextureUsage.Sampled)],
            }, (p, _) =>
            {
                ran.Add("main");
                p.Draw(6);
            });
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [f] });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new(16, 16),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        var path = new RenderPath("default", ["draw"]);
        var view = new RenderView("main", path, target, Clear: new GpuColor(0, 0, 0, 1));

        graph.Render([view]);
        var snap1 = graph.Snapshot();
        Assert.Equal(["scratch", "main"], ran);
        Assert.Equal(8, snap1.Hash.Length);

        var deadPass = snap1.Passes.Single(p => p.Id == "main/dead-pass");
        Assert.Equal("no Graph Output depends on its writes", deadPass.Culled);

        var scratchPass = snap1.Passes.Single(p => p.Id == "main/scratch-pass");
        Assert.Null(scratchPass.Culled);
        Assert.Equal(1, scratchPass.Draws);
        Assert.Equal(1, scratchPass.DrawBuckets!["bucket.a"]);
        Assert.Equal(1, scratchPass.DrawBuckets!["bucket.b"]);

        var depthRes = snap1.Resources.Single(r => r.Name == "main/depth");
        Assert.Contains("RENDER_ATTACHMENT", depthRes.Usage);
        Assert.Contains("TRANSIENT_ATTACHMENT", depthRes.Usage);

        var createdAfterFrame1 = device.CreatedTextures;

        // Steady-state second frame reuses pooled textures and keeps hash identical.
        ran.Clear();
        graph.Render([view]);
        var snap2 = graph.Snapshot();
        Assert.Equal(snap1.Hash, snap2.Hash);
        Assert.Equal(createdAfterFrame1, device.CreatedTextures);

        // Resized target frees old pooled transients and produces a new hash.
        var resized = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target2",
            Size = new(32, 32),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        var prevScratch = device.AllTextures.First(t => t.Label == "main/scratch");
        graph.Render([new RenderView("main", path, resized, Clear: new GpuColor(0, 0, 0, 1))]);
        Assert.True(prevScratch.Destroyed);
        Assert.NotEqual(snap1.Hash, graph.Snapshot().Hash);
    }

    [Fact]
    public void RenderGraphDrawCountSumsLastFrameDrawsWithoutAllocating()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        var f = new ViewFeatureStub("draw", (g, v) =>
        {
            var scratch = g.CreateTexture("scratch", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });
            g.RasterPass("scratch-pass", new RasterPassDeclaration { Color = [scratch] }, (p, _) => p.Draw(3));
            g.RasterPass("main", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads = [GraphAccess.Read(scratch, GraphTextureUsage.Sampled)],
            }, (p, _) =>
            {
                p.Draw(6);
                p.Draw(6);
            });
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [f] });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new(16, 16),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        graph.Render([new RenderView("main", new RenderPath("default", ["draw"]), target)]);

        Assert.Equal(3, graph.Snapshot().Passes.Sum(p => p.Draws));
        var draws = 0;
        var pending = true;
        Assert.Equal(0L, Allocations.Measure(() =>
        {
            draws = graph.DrawCount;
            pending = session.Pipelines.HasPending;
        }));
        Assert.Equal(3, draws);
        Assert.False(pending);
    }

    [Fact]
    public void RenderGraphHistorySwapsOnlyOnAdvancingFramesAndTransfersStateOnlyWhenRecorded()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        var seenStates = new List<int?>();
        var shouldDraw = false;
        var extraSample = false;
        var nextState = 10;
        var currentHandles = new List<IGpuTexture>();
        var previousHandles = new List<IGpuTexture>();

        var f = new ViewFeatureStub("taa", (g, v) =>
        {
            var hist = g.History<int?>("accum", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm }, nextState);
            seenStates.Add(hist.State);
            var reads = extraSample
                ? new[] { GraphAccess.Read(hist.Previous, GraphTextureUsage.Sampled), GraphAccess.Read(hist.Previous, GraphTextureUsage.CopySrc) }
                : [GraphAccess.Read(hist.Previous, GraphTextureUsage.Sampled)];
            g.RasterPass("accum", new RasterPassDeclaration
            {
                Color = [hist.Current],
                Reads = reads,
            }, (p, r) =>
            {
                previousHandles.Add(GpuUnwrap.Unwrap<FakeGpuTexture>(r.Texture(hist.Previous)));
                currentHandles.Add(GpuUnwrap.Unwrap<FakeGpuTexture>(r.Texture(hist.Current)));
                if (shouldDraw) p.Draw(3);
            });
            g.RasterPass("out", new RasterPassDeclaration { Color = [v.Target] }, (_, _) => { });
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [f] });
        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "t",
            Size = new(8, 8),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        var view = new RenderView("v", new RenderPath("p", ["taa"]), target);

        // Frame 1: does not record -> frame 2 must see null state.
        shouldDraw = false;
        nextState = 1;
        graph.Render([view]);
        Assert.Null(seenStates[^1]);

        // Frame 2: records draw with state 2.
        shouldDraw = true;
        nextState = 2;
        graph.Render([view]);
        Assert.Null(seenStates[^1]);
        var frame2Prev = previousHandles[^1];
        var frame2Curr = currentHandles[^1];
        Assert.NotSame(frame2Prev, frame2Curr);

        // Redraw frame (advances = false): sees same previous as frame 2, writes to redraw transient, does not pollute history.
        nextState = 999;
        graph.Render([view], new RenderFrameOptions { Advances = false });
        Assert.Null(seenStates[^1]);
        Assert.Same(frame2Prev, previousHandles[^1]);
        Assert.NotSame(frame2Curr, currentHandles[^1]);

        // A capture reads history exactly like the redraw and leaves it for the next advancing frame.
        graph.Capture([view]);
        Assert.Null(seenStates[^1]);
        Assert.Same(frame2Prev, previousHandles[^1]);
        Assert.NotSame(frame2Curr, currentHandles[^1]);

        // Frame 3 (advances = true): flips so previous == frame2Curr and state == 2.
        nextState = 3;
        graph.Render([view]);
        Assert.Equal(2, seenStates[^1]);
        Assert.Same(frame2Curr, previousHandles[^1]);
        Assert.Same(frame2Prev, currentHandles[^1]);

        // Frame 4: requests new usage bit on history -> grows pair via copyWhole without losing state.
        extraSample = true;
        nextState = 4;
        graph.Render([view]);
        Assert.Equal(3, seenStates[^1]);
        Assert.True(GpuUnwrap.Unwrap<FakeGpuTexture>(frame2Curr).Destroyed);
    }

    [Fact]
    public void RenderGraphValidatesPublishedResourcesCrossViewAndPerViewLifetime()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        DisposableCounter? kept = null;
        var keepActive = true;

        var frameFeat = new FrameFeatureStub("shared", g =>
        {
            var buf = g.CreateBuffer("globals", new GraphBufferDescriptor(64));
            g.Publish("icicle.globals", buf);
        }, publishes: ["icicle.globals"]);

        var producer = new ViewFeatureStub("prod", (g, _) =>
        {
            if (keepActive) kept = g.PerView("state", () => new DisposableCounter());
            var tex = g.CreateTexture("color", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });
            g.Publish("icicle.color", tex);
            g.RasterPass("write", new RasterPassDeclaration { Color = [tex] }, (p, _) => p.Draw(3));
        }, publishes: ["icicle.color"]);

        var consumer = new ViewFeatureStub("cons", (g, v) =>
        {
            _ = g.Published<GraphBuffer>("icicle.globals");
            var col = g.TryPublished<GraphTexture>("icicle.color") ?? g.Published<GraphTexture>("icicle.color", "v1");
            g.RasterPass("blit", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads = [GraphAccess.Read(col, GraphTextureUsage.Sampled)],
            }, (p, _) => p.Draw(3));
        }, after: ["prod"]);

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [frameFeat, consumer, producer] });
        var tex1 = session.CreateTexture(new GpuTextureDescriptor { Label = "t1", Size = new(8, 8), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.RenderAttachment });
        var tex2 = session.CreateTexture(new GpuTextureDescriptor { Label = "t2", Size = new(8, 8), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.RenderAttachment });

        var v1 = new RenderView("v1", new RenderPath("p1", ["prod"]), tex1);
        var v2 = new RenderView("v2", new RenderPath("p2", ["cons"]), tex2);
        graph.Render([v1, v2]);
        Assert.NotNull(kept);
        Assert.Equal(0, kept!.DisposedCount);

        // Redraw frame not requesting perView must NOT destroy it.
        keepActive = false;
        graph.Render([v1, v2], new RenderFrameOptions { Advances = false });
        Assert.Equal(0, kept.DisposedCount);

        // First advancing frame not requesting perView destroys it.
        graph.Render([v1, v2], new RenderFrameOptions { Advances = true });
        Assert.Equal(1, kept.DisposedCount);

        // Reading before publisher runs throws with anchor hint.
        var badOrder = new ViewFeatureStub("early", (g, v) => { _ = v; g.Published("icicle.color"); }, before: ["prod"]);
        using var badGraph = new RenderGraph(session, new RenderGraphOptions { Features = [badOrder, producer] });
        var ex = Assert.Throws<InvalidOperationException>(() =>
            badGraph.Render([new RenderView("v", new RenderPath("p", ["early", "prod"]), tex1)]));
        Assert.Contains("anchor it after \"prod\"", ex.Message, StringComparison.Ordinal);

        // Publishing undeclared resource throws.
        var undeclared = new ViewFeatureStub("badpub", (g, v) => g.Publish("secret", v.Target));
        using var badPubGraph = new RenderGraph(session, new RenderGraphOptions { Features = [undeclared] });
        Assert.Throws<InvalidOperationException>(() =>
            badPubGraph.Render([new RenderView("v", new RenderPath("p", ["badpub"]), tex1)]));
    }

    [Fact]
    public void RenderGraphExternalPassFlushesAndUsageScopeRejectsReadWriteConflict()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        var extFeat = new ViewFeatureStub("ext", (g, v) =>
        {
            var mid = g.CreateTexture("mid", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });
            g.RasterPass("before", new RasterPassDeclaration { Color = [mid] }, (p, _) => p.Draw(3));
            g.ExternalPass("native", new PassDeclaration
            {
                Reads = [GraphAccess.Read(mid, GraphTextureUsage.Sampled)],
                Writes = [GraphAccess.Write(v.Target, GraphTextureUsage.Storage)],
            }, _ => device.EncodedEvents.Add("external:native"));
        });

        var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "out",
            Size = new(8, 8),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.StorageBinding,
        });
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [extFeat] });
        graph.Render([new RenderView("v", new RenderPath("p", ["ext"]), target)]);
        Assert.Equal(["raster:v/before", "submit:1", "external:native", "submit:2"], device.EncodedEvents);

        // UsageScope conflict in raster pass throws.
        var conflict = new ViewFeatureStub("conflict", (g, v) =>
        {
            g.RasterPass("bad", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads = [GraphAccess.Read(v.Target, GraphTextureUsage.Sampled)],
            }, (_, _) => { });
        });
        var texSampled = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "t",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding,
        });
        using var conflictGraph = new RenderGraph(session, new RenderGraphOptions { Features = [conflict] });
        var ex = Assert.Throws<InvalidOperationException>(() =>
            conflictGraph.Render([new RenderView("v", new RenderPath("p", ["conflict"]), texSampled)]));
        Assert.Contains("usage scope", ex.Message, StringComparison.Ordinal);

        // Read-only depth attachment CAN be sampled in the same pass and omits load/store ops.
        var depthRo = new ViewFeatureStub("dro", (g, v) =>
        {
            var depth = g.CreateTexture("d", new GraphTextureDescriptor { Format = GpuTextureFormat.Depth32Float });
            g.RasterPass("pre", new RasterPassDeclaration { Depth = depth }, (p, _) => p.Draw(3));
            g.RasterPass("shade", new RasterPassDeclaration
            {
                Color = [v.Target],
                Depth = depth,
                DepthReadOnly = true,
                Reads = [GraphAccess.Read(depth, GraphTextureUsage.Sampled)],
            }, (p, _) => p.Draw(3));
        });
        using var droGraph = new RenderGraph(session, new RenderGraphOptions { Features = [depthRo] });
        droGraph.Render([new RenderView("v", new RenderPath("p", ["dro"]), target)]);
        var shadePass = droGraph.Snapshot().Passes.Single(p => p.Id == "v/shade");
        var depthAtt = shadePass.Accesses.Single(a => a.Resource == "v/d" && a.Usage == "attachment");
        Assert.Null(depthAtt.Load);
        Assert.Null(depthAtt.Store);
    }

    private sealed class DisposableProbe : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }

    [Fact]
    public void TrackTransientDisposesTrackedResourcesAfterFrameSubmission()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });

        var probe = new DisposableProbe();
        var disposedDuringSecondPass = false;
        var feature = new ViewFeatureStub("transient", (g, v) =>
        {
            var tmp = g.CreateTexture("tmp", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm, Size = [4, 4] });
            g.RasterPass("first", new RasterPassDeclaration { Color = [tmp] }, (p, r) =>
            {
                var tracked = r.TrackTransient(probe);
                Assert.Same(probe, tracked);
                p.Draw(3);
            });
            g.RasterPass("second", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads = [GraphAccess.Read(tmp, GraphTextureUsage.Sampled)],
            }, (p, _) =>
            {
                disposedDuringSecondPass = probe.DisposeCount > 0;
                p.Draw(3);
            });
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        graph.Render([new RenderView("v", new RenderPath("p", ["transient"]), target)]);

        Assert.False(disposedDuringSecondPass);
        Assert.Equal(1, probe.DisposeCount);
    }

    [Fact]
    public void UploadBufferSpanAndGenericStageExactBytesThroughReusableArenaAcrossFrames()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });

        var frameIndex = 0;
        byte[]? seenFloats = null;
        byte[]? seenBytes = null;
        byte[]? seenMem = null;

        var feature = new ViewFeatureStub("upload", (g, v) =>
        {
            Span<float> uniforms = stackalloc float[4] { frameIndex + 1f, -2.5f, 3.25f, 42f };
            var uBuf = g.UploadBuffer<float>("uniforms", uniforms);

            Span<byte> raw = stackalloc byte[5] { (byte)frameIndex, 0xAA, 0xBB, 0xCC, 0xDD };
            var bBuf = g.UploadBuffer("raw", raw);

            ReadOnlyMemory<byte> mem = new byte[] { 9, 8, 7, (byte)frameIndex };
            var mBuf = g.UploadBuffer("mem", mem);

            // Force staging arena growth (> 4096 B) after smaller uploads to confirm prior slices survive growth.
            Span<uint> large = stackalloc uint[1200];
            large[0] = (uint)(0x12340000 + frameIndex);
            large[^1] = (uint)(0x56780000 + frameIndex);
            var lBuf = g.UploadBuffer<uint>("large", large);

            g.RasterPass("consume", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads =
                [
                    GraphAccess.Read(uBuf, GraphBufferUsage.Uniform),
                    GraphAccess.Read(bBuf, GraphBufferUsage.Storage),
                    GraphAccess.Read(mBuf, GraphBufferUsage.Storage),
                    GraphAccess.Read(lBuf, GraphBufferUsage.Storage),
                ],
            }, (p, r) =>
            {
                seenFloats = GpuUnwrap.Unwrap<FakeGpuBuffer>(r.Buffer(uBuf)).Data.ToArray();
                seenBytes = GpuUnwrap.Unwrap<FakeGpuBuffer>(r.Buffer(bBuf)).Data.ToArray();
                seenMem = GpuUnwrap.Unwrap<FakeGpuBuffer>(r.Buffer(mBuf)).Data.ToArray();
                var largeWords = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
                    GpuUnwrap.Unwrap<FakeGpuBuffer>(r.Buffer(lBuf)).Data);
                Assert.Equal((uint)(0x12340000 + frameIndex), largeWords[0]);
                Assert.Equal((uint)(0x56780000 + frameIndex), largeWords[^1]);
                p.Draw(3);
            });
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        var path = new RenderPath("p", ["upload"]);
        var view = new RenderView("v", path, target);

        string? firstHash = null;
        for (frameIndex = 0; frameIndex < 3; frameIndex++)
        {
            graph.Render([view]);
            var snap = graph.Snapshot();
            firstHash ??= snap.Hash;
            Assert.Equal(firstHash, snap.Hash);

            var expectedFloats = new float[] { frameIndex + 1f, -2.5f, 3.25f, 42f };
            Assert.Equal(System.Runtime.InteropServices.MemoryMarshal.AsBytes(expectedFloats.AsSpan()).ToArray(), seenFloats);
            Assert.Equal(new byte[] { (byte)frameIndex, 0xAA, 0xBB, 0xCC, 0xDD }, seenBytes);
            Assert.Equal(new byte[] { 9, 8, 7, (byte)frameIndex }, seenMem);
            Assert.Equal(1, snap.Passes.Single(p => p.Id == "v/consume").Draws);
        }
    }

    [Fact]
    public void MultiLayerDepthAttachmentsClearIndependentlyAndCreateSingleLayerD2Views()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new(8, 8),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });

        uint secondPassLayer = 1u;
        var feature = new ViewFeatureStub("shadow", (g, v) =>
        {
            var depthArray = g.CreateTexture("shadowMap", new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.Depth32Float,
                Size = [16u, 16u, 2u],
                ClearDepth = 0f,
            });
            g.RasterPass("layer0", new RasterPassDeclaration { Depth = depthArray }, (p, _) => p.Draw(3));
            g.RasterPass("layer1a", new RasterPassDeclaration { Depth = depthArray, DepthArrayLayer = secondPassLayer }, (p, _) => p.Draw(3));
            g.RasterPass("layer1b", new RasterPassDeclaration { Depth = depthArray, DepthArrayLayer = secondPassLayer }, (p, _) => p.Draw(3));
            g.RasterPass("consume", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads = [GraphAccess.Read(depthArray, GraphTextureUsage.Sampled)],
            }, (p, _) => p.Draw(3));
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        var view = new RenderView("v", new RenderPath("p", ["shadow"]), target);

        graph.Render([view]);
        var snap1 = graph.Snapshot();

        var layer0Att = snap1.Passes.Single(p => p.Id == "v/layer0").Accesses.Single(a => a.Usage == "attachment");
        var layer1aAtt = snap1.Passes.Single(p => p.Id == "v/layer1a").Accesses.Single(a => a.Usage == "attachment");
        var layer1bAtt = snap1.Passes.Single(p => p.Id == "v/layer1b").Accesses.Single(a => a.Usage == "attachment");

        Assert.Equal(GpuLoadOp.Clear, layer0Att.Load);
        Assert.Equal(GpuStoreOp.Store, layer0Att.Store);
        Assert.Equal(GpuLoadOp.Clear, layer1aAtt.Load);
        Assert.Equal(GpuStoreOp.Store, layer1aAtt.Store);
        Assert.Equal(GpuLoadOp.Load, layer1bAtt.Load);
        Assert.Equal(GpuStoreOp.Store, layer1bAtt.Store);

        var depthTex = device.AllTextures.Single(t => t.Label == "v/shadowMap");
        Assert.Equal(2u, depthTex.DepthOrArrayLayers);
        Assert.Equal(3, depthTex.CreatedViews.Count);
        Assert.Equal(GpuTextureViewDimension.D2, depthTex.CreatedViews[0]?.Dimension);
        Assert.Equal(0u, depthTex.CreatedViews[0]?.BaseArrayLayer);
        Assert.Equal(1u, depthTex.CreatedViews[0]?.ArrayLayerCount);
        Assert.Equal(1u, depthTex.CreatedViews[0]?.MipLevelCount);
        Assert.Equal(GpuTextureViewDimension.D2, depthTex.CreatedViews[1]?.Dimension);
        Assert.Equal(1u, depthTex.CreatedViews[1]?.BaseArrayLayer);
        Assert.Equal(1u, depthTex.CreatedViews[1]?.ArrayLayerCount);
        Assert.Equal(1u, depthTex.CreatedViews[2]?.BaseArrayLayer);

        // Changing DepthArrayLayer invalidates cached shape & hash and changes layer1a to Load (same layer 0 as layer0).
        secondPassLayer = 0u;
        graph.Render([view]);
        var snap2 = graph.Snapshot();
        Assert.NotEqual(snap1.Hash, snap2.Hash);
        var layer1aAfter = snap2.Passes.Single(p => p.Id == "v/layer1a").Accesses.Single(a => a.Usage == "attachment");
        Assert.Equal(GpuLoadOp.Load, layer1aAfter.Load);
    }

    [Fact]
    public void ReadOnlyDepthSamplingBetweenLayerPassesDoesNotSuppressFirstLayerClear()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new(8, 8),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });

        var feature = new ViewFeatureStub("shadow", (g, v) =>
        {
            var depthArray = g.CreateTexture("shadowMap", new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.Depth32Float,
                Size = [16u, 16u, 2u],
                ClearDepth = 0f,
            });
            var mid = g.CreateTexture("mid", new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.Rgba8Unorm,
                Size = [8u, 8u],
            });
            g.RasterPass("layer0", new RasterPassDeclaration { Depth = depthArray, DepthArrayLayer = 0u }, (p, _) => p.Draw(3));
            g.RasterPass("sampleBetween", new RasterPassDeclaration
            {
                Color = [mid],
                Reads = [GraphAccess.Read(depthArray, GraphTextureUsage.Sampled)],
            }, (p, _) => p.Draw(3));
            g.RasterPass("layer1", new RasterPassDeclaration { Depth = depthArray, DepthArrayLayer = 1u }, (p, _) => p.Draw(3));
            g.RasterPass("consume", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads =
                [
                    GraphAccess.Read(mid, GraphTextureUsage.Sampled),
                    GraphAccess.Read(depthArray, GraphTextureUsage.Sampled),
                ],
            }, (p, _) => p.Draw(3));
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        graph.Render([new RenderView("v", new RenderPath("p", ["shadow"]), target)]);
        var snap = graph.Snapshot();

        var layer0Pass = snap.Passes.Single(p => p.Id == "v/layer0");
        var samplePass = snap.Passes.Single(p => p.Id == "v/sampleBetween");
        var layer1Pass = snap.Passes.Single(p => p.Id == "v/layer1");
        Assert.Null(layer0Pass.Culled);
        Assert.Null(samplePass.Culled);
        Assert.Null(layer1Pass.Culled);

        Assert.Equal(GpuLoadOp.Clear, layer0Pass.Accesses.Single(a => a.Usage == "attachment").Load);
        Assert.Equal(GpuLoadOp.Clear, layer1Pass.Accesses.Single(a => a.Usage == "attachment").Load);
    }

    [Fact]
    public async Task DisposingFrameStatsWaitsUntilTheTimesAreReadFromTheMemoryOfTheGpu()
    {
        var device = new FakeGpuDevice(["timestamp-query"]);
        using var session = GpuSession.CreateBorrowed(device);
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Size = new(8, 8), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.RenderAttachment,
        });
        var draw = new ViewFeatureStub("draw", static (g, v) => g.RasterPass("main", new RasterPassDeclaration { Color = [v.Target] }, static (pass, _) => pass.Draw(3)));
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [draw] });
        var stats = new FrameStatsCollector(session, static () => 0.0, new GpuProfiles());
        void Render() => graph.Render([new RenderView("view", new RenderPath("path", ["draw"]), target)], new RenderFrameOptions { Stats = stats, Advances = true });
        Render();

        Task? disposing = null;
        var wasFreedWhileRead = false;
        foreach (var readback in device.AllBuffers.Where(static buffer => buffer.Label.StartsWith("frame timing readback", StringComparison.Ordinal)))
        {
            readback.OnRead = () =>
            {
                disposing = Task.Run(stats.Dispose);
                wasFreedWhileRead = disposing.Wait(200);
            };
        }
        Render();

        Assert.NotNull(disposing);
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(wasFreedWhileRead);
    }

    private sealed class GpuProfiles : IFrameProfileSink
    {
        public bool PassTiming => false;
        public void Keep(GpuFrameProfile profile) { }
    }

    [Fact]
    public void NonAdvancingRedrawEvictsStalePooledTransients()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        using var sizeA = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "edit-target-a",
            Size = new(1280, 720),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        using var sizeB = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "edit-target-b",
            Size = new(800, 600),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });

        var uploadBytes = 64;
        var feature = new ViewFeatureStub("draw", (g, v) =>
        {
            var ubo = g.UploadBuffer("ubo", new byte[uploadBytes]);
            var scratch = g.CreateTexture("scratch", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });
            g.RasterPass("scratch-pass", new RasterPassDeclaration
            {
                Color = [scratch],
                Reads = [GraphAccess.Read(ubo, GraphBufferUsage.Uniform)],
            }, (p, _) => p.Draw(3));
            g.RasterPass("main", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads = [GraphAccess.Read(scratch, GraphTextureUsage.Sampled)],
            }, (p, _) => p.Draw(3));
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        var path = new RenderPath("default", ["draw"]);

        graph.Render([new RenderView("main", path, sizeA)], new RenderFrameOptions { Advances = false });
        var oldScratch = device.AllTextures.Single(t => t.Label == "main/scratch");
        var oldUbo = device.AllBuffers.Single(b => b.Label == "main/ubo");
        Assert.False(oldScratch.Destroyed);
        Assert.False(oldUbo.Destroyed);

        // Edit-mode redraw after resizing viewport and changing upload buffer size must evict old pool entries.
        uploadBytes = 128;
        graph.Render([new RenderView("main", path, sizeB)], new RenderFrameOptions { Advances = false });
        Assert.True(oldScratch.Destroyed);
        Assert.True(oldUbo.Destroyed);
    }

    private static (RenderGraph Graph, RenderView Main, RenderView[] Probes) MainAndProbeViews(GpuSession session)
    {
        var mainTarget = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "main-target",
            Size = new(1920, 1080),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        var probeTarget = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "probe-target",
            Size = new(128, 128),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        var feature = new ViewFeatureStub("draw", (g, v) =>
        {
            var scratch = g.CreateTexture("scratch", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba8Unorm });
            g.RasterPass("scratch-pass", new RasterPassDeclaration { Color = [scratch] }, (p, _) => p.Draw(3));
            g.RasterPass("main", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads = [GraphAccess.Read(scratch, GraphTextureUsage.Sampled)],
            }, (p, _) => p.Draw(3));
        });
        var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        var path = new RenderPath("default", ["draw"]);
        return (graph, new RenderView("main", path, mainTarget), [new RenderView("probeA", path, probeTarget), new RenderView("probeB", path, probeTarget)]);
    }

    [Fact]
    public void ACaptureLeavesTheWindowFramesSnapshotCountsPlanAndPooledTransientsAsTheyWere()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        var (graph, main, probes) = MainAndProbeViews(session);
        using var _ = graph;

        graph.Render([main]);
        var before = graph.Snapshot();
        var mainScratch = device.AllTextures.Single(t => t.Label == "main/scratch");

        graph.Capture(probes);
        var after = graph.Snapshot();
        Assert.Equal(["main"], after.Views.Select(v => v.Id));
        Assert.Equal(before.Passes.Select(p => p.Draws), after.Passes.Select(p => p.Draws));
        Assert.Equal(2, graph.DrawCount);
        Assert.Equal(2, graph.RecordedPassCount);
        Assert.False(mainScratch.Destroyed);

        var createdBeforeResume = device.CreatedTextures;
        graph.Render([main]);
        Assert.Same(before.Resources, graph.Snapshot().Resources);
        Assert.False(mainScratch.Destroyed);
        Assert.Equal(createdBeforeResume, device.CreatedTextures);
    }

    [Fact]
    public void ARedrawIsAWindowFrameThatReplacesTheSnapshotCountsPlanAndPooledTransients()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        var (graph, main, probes) = MainAndProbeViews(session);
        using var _ = graph;

        graph.Render([main]);
        var before = graph.Snapshot();
        var mainScratch = device.AllTextures.Single(t => t.Label == "main/scratch");

        graph.Render(probes, new RenderFrameOptions { Advances = false });
        Assert.Equal(["probeA", "probeB"], graph.Snapshot().Views.Select(v => v.Id));
        Assert.Equal(4, graph.DrawCount);
        Assert.True(mainScratch.Destroyed);

        graph.Render([main]);
        Assert.NotSame(before.Resources, graph.Snapshot().Resources);
    }

    [Fact]
    public void DepthReadOnlyBeforeFirstWriteOnMultiLayerDepthDoesNotSuppressClear()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new(8, 8),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });

        var feature = new ViewFeatureStub("shadow", (g, v) =>
        {
            var depthArray = g.CreateTexture("shadowMap", new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.Depth32Float,
                Size = [16u, 16u, 2u],
                ClearDepth = 0f,
            });
            var mid = g.CreateTexture("mid", new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.Rgba8Unorm,
                Size = [16u, 16u],
            });
            g.RasterPass("readonly0", new RasterPassDeclaration
            {
                Color = [mid],
                Depth = depthArray,
                DepthArrayLayer = 0u,
                DepthReadOnly = true,
            }, (p, _) => p.Draw(3));
            g.RasterPass("write0", new RasterPassDeclaration
            {
                Depth = depthArray,
                DepthArrayLayer = 0u,
            }, (p, _) => p.Draw(3));
            g.RasterPass("consume", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads =
                [
                    GraphAccess.Read(mid, GraphTextureUsage.Sampled),
                    GraphAccess.Read(depthArray, GraphTextureUsage.Sampled),
                ],
            }, (p, _) => p.Draw(3));
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        graph.Render([new RenderView("v", new RenderPath("p", ["shadow"]), target)]);
        var snap = graph.Snapshot();

        var roAtt = snap.Passes.Single(p => p.Id == "v/readonly0").Accesses.Single(a => a.Resource == "v/shadowMap" && a.Usage == "attachment");
        var writeAtt = snap.Passes.Single(p => p.Id == "v/write0").Accesses.Single(a => a.Resource == "v/shadowMap" && a.Usage == "attachment");
        Assert.Null(roAtt.Load);
        Assert.Null(roAtt.Store);
        Assert.Equal(GpuLoadOp.Clear, writeAtt.Load);
        Assert.Equal(GpuStoreOp.Store, writeAtt.Store);
    }

    [Fact]
    public void ImportTexturePreservesArrayLayerDepthAndCreatesSingleLayerDepthView()
    {
        var device = new FakeGpuDevice([]);
        using var session = GpuSession.CreateBorrowed(device);
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new(8, 8),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        using var importedDepth = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "imported-depth-array",
            Size = new(16, 16, 2),
            Format = GpuTextureFormat.Depth32Float,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding,
        });

        var feature = new ViewFeatureStub("shadow", (g, v) =>
        {
            var depth = g.ImportTexture("importedDepth", importedDepth);
            g.RasterPass("layer0", new RasterPassDeclaration { Depth = depth }, (p, _) => p.Draw(3));
            g.RasterPass("layer1", new RasterPassDeclaration { Depth = depth, DepthArrayLayer = 1u }, (p, _) => p.Draw(3));
            g.RasterPass("consume", new RasterPassDeclaration
            {
                Color = [v.Target],
                Reads = [GraphAccess.Read(depth, GraphTextureUsage.Sampled)],
            }, (p, _) => p.Draw(3));
        });

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [feature] });
        graph.Render([new RenderView("v", new RenderPath("p", ["shadow"]), target)]);
        var snap = graph.Snapshot();

        var importedRes = snap.Resources.Single(r => r.Name == "v/importedDepth");
        Assert.Equal([16UL, 16UL, 2UL], importedRes.Size);

        var rawImported = GpuUnwrap.Unwrap<FakeGpuTexture>(importedDepth);
        Assert.Equal(2, rawImported.CreatedViews.Count);
        Assert.Equal(GpuTextureViewDimension.D2, rawImported.CreatedViews[0]?.Dimension);
        Assert.Equal(0u, rawImported.CreatedViews[0]?.BaseArrayLayer);
        Assert.Equal(1u, rawImported.CreatedViews[0]?.ArrayLayerCount);
        Assert.Equal(GpuTextureViewDimension.D2, rawImported.CreatedViews[1]?.Dimension);
        Assert.Equal(1u, rawImported.CreatedViews[1]?.BaseArrayLayer);
        Assert.Equal(1u, rawImported.CreatedViews[1]?.ArrayLayerCount);
    }

    [Fact]
    public async Task GpuSessionDisposeIsolatesThrowingCallbacksAndStillDisposesDevice()
    {
        var adapter = new FakeGpuAdapter();
        var session = await GpuSession.CreateAsync(new FakeGpu(adapter));
        var ran = new List<string>();
        session.OnDispose(() => ran.Add("first"));
        session.OnDispose(() => throw new InvalidOperationException("callback failure"));
        session.OnDispose(() => ran.Add("last"));

        var ex = Assert.Throws<InvalidOperationException>(() => session.Dispose());
        Assert.Equal("callback failure", ex.Message);
        Assert.Equal(["last", "first"], ran);
        Assert.True(adapter.LastDevice!.Destroyed);
    }

    [Fact]
    public void BorrowedGpuSessionDisposeStillDisposesResourcesWhenDestroyThrows()
    {
        var device = new FakeGpuDevice([]);
        var session = GpuSession.CreateBorrowed(device);
        var buf = session.CreateBuffer(new GpuBufferDescriptor { Label = "b", Size = 16, Usage = GpuBufferUsage.Uniform });
        var tex = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "t",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.TextureBinding,
        });

        var rawBuf = GpuUnwrap.Unwrap<FakeGpuBuffer>(buf);
        var rawTex = GpuUnwrap.Unwrap<FakeGpuTexture>(tex);
        rawBuf.ThrowOnDestroy = true;
        rawTex.ThrowOnDestroy = true;

        var agg = Assert.Throws<AggregateException>(() => session.Dispose());
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.True(rawBuf.Destroyed);
        Assert.True(rawBuf.Disposed);
        Assert.True(rawTex.Destroyed);
        Assert.True(rawTex.Disposed);
    }
}
