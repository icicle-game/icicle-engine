using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class AppAndDriverTests
{
    private sealed class TogglePacing(bool initial) : IFramePacing
    {
        public bool IsReady { get; set; } = initial;
        public bool Ready() => IsReady;
    }

    [Fact]
    public async Task AppReportsTheExecutorItBuilt()
    {
        static LaunchPolicy PolicyOf(App app) => app.World.GetObjectResource<LaunchPolicy>(LaunchPolicy.Resource)!;
        var packs = new PluginDefinition("test.packs", register: [new MemoryAssetSource("test.packs", isBaked: true)]);
        await using (var baked = App.Create(new AppOptions([packs])))
            Assert.Equal(new LaunchPolicy(EcsPreference: false, ExecutorMode.Single, Workers: 1, Baked: true), PolicyOf(baked));
        var loose = new PluginDefinition("test.files", register: [new MemoryAssetSource("test.files")]);
        await using (var parallel = App.Create(new AppOptions([packs, loose], Host: new MultithreadedHost(), ExecutorMode: ExecutorMode.Parallel, Workers: 3)))
            Assert.Equal(new LaunchPolicy(EcsPreference: false, ExecutorMode.Parallel, Workers: 3, Baked: false), PolicyOf(parallel));
        await using (var preferring = App.Create(new AppOptions([], EcsPreference: true)))
            Assert.Equal(new LaunchPolicy(EcsPreference: true, ExecutorMode.Single, Workers: 1, Baked: false), PolicyOf(preferring));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(257)]
    public void AnAppRefusesAWorkerCountOutsideOneTo256(int workers)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => App.Create(new AppOptions([], ExecutorMode: ExecutorMode.Single, Workers: workers)));
        Assert.Contains("workers must be", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppTwoPhaseBuildFinishStartStepAndReverseDisposeWithAggregateError()
    {
        var events = new List<string>();
        var tagA = ComponentDefinition.DefineTag("game.TagA");
        var tagB = ComponentDefinition.DefineTag("game.TagB");

        var p1 = new PluginDefinition(
            "game.one",
            build: (app, _) =>
            {
                events.Add("build:1");
                app.Register(tagA);
            },
            finish: (app, _) =>
            {
                // In finish, p1 observes components added by p2 during build.
                events.Add($"finish:1:{app.Added(ComponentDefinition.Kind).Count(c => c.Id == "game.TagB")}");
            },
            startSync: (_, _) => events.Add("start:1"),
            disposeSync: (_, _) =>
            {
                events.Add("dispose:1");
                throw new InvalidOperationException("err1");
            });

        var p2 = new PluginDefinition(
            "game.two",
            requires: [p1],
            build: (app, _) =>
            {
                events.Add("build:2");
                app.Register(tagB);
            },
            finish: (_, _) => events.Add("finish:2"),
            startSync: (_, _) => events.Add("start:2"),
            disposeSync: (_, _) =>
            {
                events.Add("dispose:2");
                throw new InvalidOperationException("err2");
            });

        var app = App.Create(new AppOptions(
            Plugins: [p2],
            Configure: new Dictionary<string, JsonObject>
            {
                ["icicle.app"] = new JsonObject { ["seed"] = 42, ["fixedStep"] = 0.05, ["maxFixedSteps"] = 2 },
            }));

        Assert.Equal(["build:1", "build:2", "finish:1:1", "finish:2"], events);
        Assert.False(app.Redraw()); // before Start and before first Step

        await app.StartAsync();
        Assert.Equal(["build:1", "build:2", "finish:1:1", "finish:2", "start:1", "start:2"], events);
        Assert.Equal(42u, (uint)app.World.GetResource(CoreResources.Rng)["state"]!);
        Assert.False(app.Redraw()); // still before first Step

        app.Step(0.016);
        Assert.Equal(1u, app.World.GetResource(CoreResources.Time).Frame);
        Assert.Equal(0L, app.World.GetObjectResource<StepNumber>(CoreResources.StepNumber)!.Value);

        var agg = await Assert.ThrowsAsync<AggregateException>(async () => await app.DisposeAsync());
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.Equal(["dispose:2", "dispose:1"], events.TakeLast(2));

        // Idempotent dispose does not invoke plugin dispose again.
        await Assert.ThrowsAsync<AggregateException>(async () => await app.DisposeAsync());
        Assert.Equal(2, events.Count(e => e.StartsWith("dispose:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TwoConcurrentDisposeAsyncCallsDisposeEachPluginOnceAndBothComplete()
    {
        for (var run = 0; run < 50; run++)
        {
            var disposals = 0;
            var counted = new PluginDefinition(
                "game.counted",
                disposeSync: (_, _) =>
                {
                    Interlocked.Increment(ref disposals);
                    // Widens the window in which a second caller could start disposal again.
                    Thread.Sleep(5);
                });
            var app = App.Create(new AppOptions(Plugins: [counted]));
            await app.StartAsync();
            using var barrier = new Barrier(2);
            Task Dispose() => Task.Run(async () =>
            {
                barrier.SignalAndWait();
                await app.DisposeAsync();
            });

            await Task.WhenAll(Dispose(), Dispose()).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, disposals);
        }
    }

    [Fact]
    public async Task AppStartFailureDisposesAlreadyStartedPluginsInReverse()
    {
        var disposed = new List<string>();
        var ok = new PluginDefinition(
            "game.ok",
            disposeSync: (_, _) => disposed.Add("ok"));
        var boom = new PluginDefinition(
            "game.boom",
            requires: [ok],
            startSync: (_, _) => throw new InvalidOperationException("startup failed"),
            disposeSync: (_, _) => disposed.Add("boom"));

        var app = App.Create(new AppOptions(Plugins: [boom]));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await app.StartAsync());
        Assert.Equal(["ok"], disposed);
    }

    [Fact]
    public async Task AppFixedUpdateAccumulatorMaxStepsEditModeAndRedraw()
    {
        var startupCount = 0;
        var fixedCount = 0;
        var updateCount = 0;
        var postCount = 0;
        var fixedDts = new List<float>();

        var plugin = new PluginDefinition(
            "game.sim",
            register:
            [
                SystemDefinition.Define("game.startup", on: CoreSchedules.Startup, run: _ => startupCount++),
                SystemDefinition.Define(
                    "game.fixed",
                    on: CoreSchedules.FixedUpdate,
                    paramsMap: new() { ["t"] = SystemParam.Res(CoreResources.Time) },
                    run: ctx =>
                    {
                        fixedCount++;
                        fixedDts.Add(ctx.Resource<TimeData>("t").Dt);
                    }),
                SystemDefinition.Define("game.update", on: CoreSchedules.Update, run: _ => updateCount++),
                SystemDefinition.Define("game.post", on: CoreSchedules.PostUpdate, run: _ => postCount++),
            ]);

        var playApp = App.Create(new AppOptions(
            Plugins: [plugin],
            Host: new MultithreadedHost(),
            ExecutorMode: ExecutorMode.Single,
            Configure: new Dictionary<string, JsonObject>
            {
                ["icicle.app"] = new JsonObject { ["fixedStep"] = 0.05, ["maxFixedSteps"] = 2 },
            }));
        await using (playApp)
        {
            await playApp.StartAsync();
            // 0.22s = 4 * 0.05 + 0.02, clamped to maxFixedSteps = 2, accumulator keeps 0.02!
            playApp.Step(0.22);
            Assert.Equal(1, startupCount);
            Assert.Equal(2, fixedCount);
            Assert.Equal(1, updateCount);
            Assert.Equal(1, postCount);
            Assert.All(fixedDts, dt => Assert.InRange(MathF.Abs(dt - 0.05f), 0f, 1e-6f));
            Assert.InRange(MathF.Abs(playApp.World.GetResource(CoreResources.Time).Dt - 0.22f), 0f, 1e-6f);
            Assert.InRange(MathF.Abs(playApp.World.GetResource(CoreResources.FixedTime).Accumulator - 0.02f), 0f, 1e-5f);

            // Second step does not re-run Startup.
            playApp.Step(0.03); // 0.02 + 0.03 = 0.05 -> 1 fixed step
            Assert.Equal(1, startupCount);
            Assert.Equal(3, fixedCount);
            Assert.Equal(2, playApp.Profiles.ReadSince(0).Records.Count);

            // Redraw skips Startup, FixedUpdate and Update (edit=skip), runs PostUpdate, preserves Time & Frame.
            var frameBefore = playApp.World.GetResource(CoreResources.Time).Frame;
            var elapsedBefore = playApp.World.GetResource(CoreResources.Time).Elapsed;
            Assert.True(playApp.Redraw());
            Assert.Equal(1, startupCount);
            Assert.Equal(3, fixedCount);
            Assert.Equal(2, updateCount);
            Assert.Equal(3, postCount);
            Assert.Equal(frameBefore, playApp.World.GetResource(CoreResources.Time).Frame);
            Assert.Equal(elapsedBefore, playApp.World.GetResource(CoreResources.Time).Elapsed);
        }

        // Edit mode skips Startup/FixedUpdate/Update and never advances Time.
        startupCount = fixedCount = updateCount = postCount = 0;
        var editApp = App.Create(new AppOptions(Plugins: [plugin], Mode: AppMode.Edit));
        await using (editApp)
        {
            await editApp.StartAsync();
            editApp.Step(0.5);
            Assert.Equal(0, startupCount);
            Assert.Equal(0, fixedCount);
            Assert.Equal(0, updateCount);
            Assert.Equal(1, postCount);
            Assert.Equal(0u, editApp.World.GetResource(CoreResources.Time).Frame);
            Assert.Equal(0f, editApp.World.GetResource(CoreResources.Time).Elapsed);
        }
    }

    [Fact]
    public async Task AppParallelTransformPropagationMatchesSingleThreadWorldHashBitForBit()
    {
        var vel = ComponentDefinition.Define("game.Vel", ComponentSchema.Create(("vx", FieldSchema.F32)));
        var movePlugin = new PluginDefinition(
            "game.move",
            requires: [TransformPlugin.Instance],
            register:
            [
                vel,
                SystemDefinition.Define(
                    "game.integrate",
                    on: CoreSchedules.Update,
                    paramsMap: new()
                    {
                        ["q"] = SystemParam.ParallelQuery([QueryTerm.Write(CoreComponents.Transform), QueryTerm.Read(vel)], slicePartitions: 8),
                    },
                    run: ctx =>
                    {
                        ctx.Query("q").ForEach((_, row) =>
                        {
                            var tr = row.GetField<float[]>(CoreComponents.Transform, "translation");
                            var vx = row.GetField<float>(vel, "vx");
                            tr[0] += vx;
                            row.SetField(CoreComponents.Transform, "translation", tr);
                        });
                    }),
            ]);

        async Task<(string Hash, float[] GrandChildMat)> RunApp(ExecutorMode mode)
        {
            var app = App.Create(new AppOptions(
                Plugins: [movePlugin, HostInputPlugin.Instance, InputPlugin.Instance, StoragePlugin.Instance],
                Host: new MultithreadedHost(coreBudget: 6),
                ExecutorMode: mode,
                Workers: 4,
                WorldOptions: new WorldOptions(ChunkRows: 16)));
            await using (app)
            {
                await app.StartAsync();
                Entity trackedGrandChild = default;
                for (var i = 0; i < 40; i++)
                {
                    var root = app.World.Spawn(
                        CoreComponents.Transform.Init(("translation", new[] { (float)i, 0f, 0f })),
                        vel.Init(("vx", 0.5f)));
                    var child = app.World.Spawn(
                        CoreComponents.Transform.Init(("translation", new[] { 0f, 2f, 0f })),
                        CoreComponents.ChildOf.Init(("parent", root)));
                    var gc = app.World.Spawn(
                        CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
                        CoreComponents.ChildOf.Init(("parent", child)));
                    if (i == 17) trackedGrandChild = gc;
                }

                for (var s = 0; s < 3; s++) app.Step(1.0 / 60.0);
                var hash = WorldHasher.Compute(app.World).Hash;
                var mat = (float[])app.World.Get(trackedGrandChild, CoreComponents.GlobalTransform)!["matrix"]!;
                Assert.Equal(120.0, CorePerfCounters.EntityCount.Read(app.World));
                return (hash, mat);
            }
        }

        var single = await RunApp(ExecutorMode.Single);
        var parallel = await RunApp(ExecutorMode.Parallel);

        Assert.Equal(single.Hash, parallel.Hash);
        Assert.Equal(single.GrandChildMat, parallel.GrandChildMat);
        Assert.InRange(MathF.Abs(parallel.GrandChildMat[3] - 18.5f), 0f, 1e-5f); // 17 + 3 * 0.5
        Assert.InRange(MathF.Abs(parallel.GrandChildMat[7] - 2f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(parallel.GrandChildMat[11] - 3f), 0f, 1e-5f);
    }

    [Fact]
    public async Task AppDriverHandlesMaxStepBackpressureFixedDtEditModeErrorPauseAndCoalescedRedraw()
    {
        var shouldThrow = false;
        var postRuns = 0;
        var dts = new List<float>();

        var plugin = new PluginDefinition(
            "game.drv",
            register:
            [
                SystemDefinition.Define(
                    "game.check",
                    on: CoreSchedules.Update,
                    paramsMap: new() { ["t"] = SystemParam.Res(CoreResources.Time) },
                    run: ctx =>
                    {
                        if (shouldThrow) throw new InvalidOperationException("step crash");
                        dts.Add(ctx.Resource<TimeData>("t").Dt);
                    }),
                SystemDefinition.Define("game.post", on: CoreSchedules.PostUpdate, run: _ => postRuns++),
            ]);

        var app = App.Create(new AppOptions(Plugins: [plugin]));
        await using (app)
        {
            await app.StartAsync();
            var pacing = new TogglePacing(true);
            app.World.InsertObjectResource<IFramePacing>(CoreResources.FramePacing, pacing);

            var frames = new Queue<Action<double>>();
            var pauseReasons = new List<(bool Paused, string? Reason)>();
            var driver = AppDriver.Start(
                app,
                cb => frames.Enqueue(cb),
                new DriveOptions(OnPausedChange: (p, r) => pauseReasons.Add((p, r))));

            // Frame 1: initial dt = 0.
            frames.Dequeue()(1000.0);
            Assert.Equal(0f, dts[^1]);

            // Frame 2: pacing false holds back step and preserves last timestamp.
            pacing.IsReady = false;
            frames.Dequeue()(1020.0);
            Assert.Single(dts);

            // Frame 3: pacing resumes after 500ms -> clamped to MaxStep = 0.1s!
            pacing.IsReady = true;
            frames.Dequeue()(1500.0);
            Assert.Equal(2, dts.Count);
            Assert.InRange(MathF.Abs(dts[^1] - 0.1f), 0f, 1e-6f);

            // ManualStep fails while running.
            var badState = Assert.Throws<IcicleError>(() => driver.ManualStep());
            Assert.Equal(IcicleErrorCodes.BadState, badState.Code);

            // Step exception automatically pauses and logs error.
            shouldThrow = true;
            frames.Dequeue()(1516.0);
            Assert.True(driver.Paused);
            Assert.Matches("^ICICLE-STEP-[0-9]+$", driver.FailureCode);
            Assert.Contains(pauseReasons, x => x.Paused && x.Reason is not null && x.Reason.Contains("step crash", StringComparison.Ordinal));
            Assert.Contains(app.Log.Read().Records, r => r.Level == LogLevel.Error && r.Source == "host");

            // While paused, multiple RedrawRequest calls coalesce into ONE redraw frame.
            shouldThrow = false;
            var postBefore = postRuns;
            var req = app.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)!;
            req.Request();
            req.Request();
            req.Request();
            Assert.Single(frames);
            frames.Dequeue()(1532.0);
            Assert.Equal(postBefore + 1, postRuns);

            driver.Resume();
            Assert.Null(driver.FailureCode);
            driver.Pause();
            Assert.Null(driver.FailureCode);

            // Fixed-dt mode skips FramePacing backpressure.
            driver.Stop();
            frames.Clear();
            pacing.IsReady = false;
            var fixedDriver = AppDriver.Start(app, cb => frames.Enqueue(cb), new DriveOptions(FixedDt: 0.025));
            frames.Dequeue()(2000.0);
            Assert.InRange(MathF.Abs(dts[^1] - 0.025f), 0f, 1e-6f);
            fixedDriver.Stop();
        }
    }

    [Fact]
    public async Task ARedrawThatAStepAsksForWhenItPausesItsAppIsDrawn()
    {
        var (steps, draws) = (0, 0);
        App app = null!;
        var game = new PluginDefinition("game", register:
        [
            SystemDefinition.Define("game.stop", on: CoreSchedules.Update, run: _ =>
            {
                steps++;
                AppDriver.Pause(app);
                app.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)!.Request();
            }),
            SystemDefinition.Define("game.draw", on: CoreSchedules.Render, edit: EditPolicy.Run, run: _ => draws++),
        ]);
        await using (app = App.Create(new AppOptions(Plugins: [game])))
        {
            await app.StartAsync();
            // A Host keeps one frame of each App: the last it was asked for.
            Action<double>? next = null;
            AppDriver.Start(app, frame => next = frame);
            for (var at = 1000.0; next is { } frame && at < 1100.0; at += 16.0)
            {
                next = null;
                frame(at);
            }
        }
        Assert.Equal((1, 2), (steps, draws));
    }

    [Fact]
    public async Task ARedrawOnAnotherThreadWaitsForTheStepThatAskedForIt()
    {
        var draws = 0;
        App app = null!;
        var frames = new System.Collections.Concurrent.ConcurrentQueue<Action<double>>();
        Task? other = null;
        var game = new PluginDefinition("game", register:
        [
            SystemDefinition.Define("game.stop", on: CoreSchedules.Update, run: _ =>
            {
                AppDriver.Pause(app);
                app.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)!.Request();
                Assert.True(frames.TryDequeue(out var redraw));
                other = Task.Run(() => redraw(1016.0));
                // It cannot end while this Step runs.
                other.Wait(100);
            }),
            SystemDefinition.Define("game.draw", on: CoreSchedules.Render, edit: EditPolicy.Run, run: _ => draws++),
        ]);
        await using (app = App.Create(new AppOptions(Plugins: [game])))
        {
            await app.StartAsync();
            AppDriver.Start(app, frames.Enqueue);
            Assert.True(frames.TryDequeue(out var first));
            first(1000.0);
            await other!.WaitAsync(TimeSpan.FromSeconds(30));
        }
        Assert.Equal(2, draws);
    }

    [Fact]
    public void ExplicitParallelExecutorOnSingleThreadedHostThrowsAppBuildError()
    {
        var ex = Assert.Throws<AppBuildError>(() => App.Create(new AppOptions(
            Plugins: [],
            Host: NoHost.Instance,
            ExecutorMode: ExecutorMode.Parallel)));
        Assert.Contains(ex.Issues, i => i.Code == "executor/unsupported-host");
    }

    [Fact]
    public async Task ParallelWorkerExceptionFlushesPartialLogsSettlesAndAllowsNextStep()
    {
        var fail = true;
        var tag = ComponentDefinition.Define("game.Item", ComponentSchema.Create(("id", FieldSchema.I32)));
        var plugin = new PluginDefinition(
            "game.err",
            register:
            [
                tag,
                SystemDefinition.Define(
                    "game.work",
                    on: CoreSchedules.Update,
                    paramsMap: new()
                    {
                        ["q"] = SystemParam.ParallelQuery([QueryTerm.Read(tag)], slicePartitions: 4),
                        ["log"] = SystemParam.Log(),
                    },
                    run: ctx =>
                    {
                        ctx.Query("q").ForEach((_, row) =>
                        {
                            var id = row.GetField<int>(tag, "id");
                            if (fail && id == 5)
                            {
                                ctx.Logger.Warn("before-boom");
                                throw new InvalidOperationException("worker-boom");
                            }
                        });
                    }),
            ]);

        var app = App.Create(new AppOptions(
            Plugins: [plugin],
            Host: new MultithreadedHost(coreBudget: 4),
            ExecutorMode: ExecutorMode.Parallel,
            Workers: 2,
            WorldOptions: new WorldOptions(ChunkRows: 8)));
        await using (app)
        {
            await app.StartAsync();
            for (var i = 0; i < 16; i++) app.World.Spawn(tag.Init(("id", i)));

            var ex = Assert.Throws<InvalidOperationException>(() => app.Step(0.016));
            Assert.Equal("worker-boom", ex.Message);
            Assert.Contains(app.Log.Read().Records, r => r.Message == "before-boom" && r.Source == "game.work");
            // Failed step still consumed step 0 and recorded a profile gap.
            Assert.Equal(0L, app.World.GetObjectResource<StepNumber>(CoreResources.StepNumber)!.Value);

            fail = false;
            app.Step(0.016);
            Assert.Equal(1L, app.World.GetObjectResource<StepNumber>(CoreResources.StepNumber)!.Value);
        }
    }

    [Fact]
    public async Task TransformPluginPropagatesOrphanedChildWhenParentLosesTransform()
    {
        var app = App.Create(new AppOptions(Plugins: [TransformPlugin.Instance]));
        await using (app)
        {
            await app.StartAsync();
            var parent = app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })));
            var child = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 2f, 0f, 0f })),
                CoreComponents.ChildOf.Init(("parent", parent)));

            app.Step(0.016);
            Assert.Equal(12f, ((float[])app.World.Get(child, CoreComponents.GlobalTransform)!["matrix"]!)[3]);

            // Removing Transform leaves parent's GlobalTransform; child becomes orphaned root at x = 2.
            app.World.Remove(parent, CoreComponents.Transform);
            app.Step(0.016);
            Assert.Equal(2f, ((float[])app.World.Get(child, CoreComponents.GlobalTransform)!["matrix"]!)[3]);
        }
    }

    [Fact]
    public async Task AppForbidsReentrantStepAndDriverUsesZeroDtInEditModeAndAfterResume()
    {
        App? self = null;
        var reentrant = new PluginDefinition(
            "game.re",
            register:
            [
                SystemDefinition.Define("game.call", on: CoreSchedules.Update, run: _ => self!.Step(0.01)),
            ]);
        self = App.Create(new AppOptions(Plugins: [reentrant]));
        await using (self)
        {
            await self.StartAsync();
            Assert.Throws<InvalidOperationException>(() => self.Step(0.01));
        }

        // Driver resume resets dt to 0 on first frame after pause.
        var dts = new List<float>();
        var recPlugin = new PluginDefinition(
            "game.rec",
            register:
            [
                SystemDefinition.Define(
                    "game.track",
                    on: CoreSchedules.Update,
                    paramsMap: new() { ["t"] = SystemParam.Res(CoreResources.Time) },
                    run: ctx => dts.Add(ctx.Resource<TimeData>("t").Dt)),
            ]);
        var play = App.Create(new AppOptions(Plugins: [recPlugin]));
        await using (play)
        {
            await play.StartAsync();
            var frames = new Queue<Action<double>>();
            var drv = AppDriver.Start(play, cb => frames.Enqueue(cb));
            frames.Dequeue()(100.0);
            frames.Dequeue()(150.0);
            drv.Pause();
            drv.ManualStep(1, 0.02);
            drv.Resume();
            // First queued callback is the stale pre-pause frame and must be ignored.
            var countBefore = dts.Count;
            frames.Dequeue()(9999.0);
            Assert.Equal(countBefore, dts.Count);
            // Second queued callback is the resumed run and must step with dt 0.
            frames.Dequeue()(9999.0);
            Assert.Equal(0f, dts[^1]);
            drv.Stop();
        }

        // Driver in Edit Mode always steps with dt 0.
        var edit = App.Create(new AppOptions(Plugins: [], Mode: AppMode.Edit));
        await using (edit)
        {
            await edit.StartAsync();
            var frames = new Queue<Action<double>>();
            var drv = AppDriver.Start(edit, cb => frames.Enqueue(cb));
            frames.Dequeue()(100.0);
            frames.Dequeue()(200.0);
            Assert.Equal(0f, edit.World.GetResource(CoreResources.Time).Elapsed);
            Assert.Equal(1L, edit.World.GetObjectResource<StepNumber>(CoreResources.StepNumber)!.Value);
            drv.Stop();
        }
    }

    [Fact]
    public async Task AFrameOrRedrawQueuedBeforeItsAppWasDisposedDoesNotThrow()
    {
        var running = App.Create(new AppOptions(Plugins: []));
        await running.StartAsync();
        var frames = new Queue<Action<double>>();
        AppDriver.Start(running, cb => frames.Enqueue(cb));
        frames.Dequeue()(100.0);
        await running.DisposeAsync();
        frames.Dequeue()(116.0);

        var paused = App.Create(new AppOptions(Plugins: []));
        await paused.StartAsync();
        var redraws = new Queue<Action<double>>();
        var drv = AppDriver.Start(paused, cb => redraws.Enqueue(cb), new DriveOptions(Paused: true));
        drv.ManualStep();
        drv.Request();
        await paused.DisposeAsync();
        redraws.Dequeue()(116.0);
    }

    [Fact]
    public async Task OnDemandDriverStepsOnlyWhenRequestedAndStartsWithZeroDtAfterIdle()
    {
        var dts = new List<float>();
        var keepGoing = 0;
        App? app = null;
        var plugin = new PluginDefinition(
            "game.demand",
            register:
            [
                SystemDefinition.Define(
                    "game.track",
                    on: CoreSchedules.Update,
                    paramsMap: new() { ["t"] = SystemParam.Res(CoreResources.Time) },
                    run: ctx =>
                    {
                        dts.Add(ctx.Resource<TimeData>("t").Dt);
                        if (keepGoing-- > 0)
                            app!.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)!.Request();
                    }),
            ]);
        app = App.Create(new AppOptions(Plugins: [plugin]));
        await using (app)
        {
            await app.StartAsync();
            var frames = new Queue<Action<double>>();
            var drv = AppDriver.Start(app, cb => frames.Enqueue(cb), new DriveOptions(OnDemand: true));

            frames.Dequeue()(100.0);
            Assert.Single(dts);
            Assert.Empty(frames);

            var req = app.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)!;
            req.Request();
            req.Request();
            Assert.Single(frames);

            // A request made during a Step chains the next frame with real dt; idle frames start from 0.
            keepGoing = 1;
            frames.Dequeue()(5000.0);
            Assert.Equal(0f, dts[^1]);
            frames.Dequeue()(5050.0);
            Assert.InRange(MathF.Abs(dts[^1] - 0.05f), 0f, 1e-6f);
            Assert.Empty(frames);

            req.Request();
            frames.Dequeue()(9000.0);
            Assert.Equal(0f, dts[^1]);
            Assert.Equal(4, dts.Count);
            Assert.False(drv.Paused);
            drv.Stop();
        }
    }

    [Fact]
    public async Task IdleOnDemandEditAppGetsAFrameWhenAnAssetLoadFinishesAndWhenAWatchedFileChanges()
    {
        var kind = AssetKindDefinition.DefineSync("game.text", static (bytes, _) => System.Text.Encoding.UTF8.GetString(bytes), extensions: [".txt"]);
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string> { ["assets/a.txt"] = "hello" });
        var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("game.assets", register: [kind, src])], Mode: AppMode.Edit));
        await using (app)
        {
            await app.StartAsync();
            var frames = new System.Collections.Concurrent.ConcurrentQueue<Action<double>>();
            var drv = AppDriver.Start(app, frames.Enqueue, new DriveOptions(OnDemand: true));
            Assert.True(frames.TryDequeue(out var first));
            first(100.0);
            Assert.Empty(frames);

            app.Assets.Load("game.text:assets/a.txt");
            await app.Assets.SettledAsync();
            Assert.True(frames.TryDequeue(out var loaded));
            loaded(200.0);
            Assert.Equal(AssetState.Ready, app.Assets.GetState(app.Assets.Lookup("game.text:assets/a.txt")!.Value));
            Assert.Empty(frames);

            src.NotifyChanged("assets/b.txt");
            Assert.Single(frames);
            drv.Stop();
        }
    }

    [Fact]
    public async Task OnDemandEditAppSpawnsNestedSceneInstanceWhoseSceneIsAlreadyLoaded()
    {
        var leaf = ComponentDefinition.DefineTag("game.Leaf");
        var src = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/inner.scene"] = """
                id = "inner12345"
                format = "icicle.scene@1"

                [components]
                "game.Leaf" = 1

                [[entities]]
                id = "leaf"

                [entities.components."game.Leaf"]
                """,
            ["assets/outer.scene"] = """
                id = "outer12345"
                format = "icicle.scene@1"

                [components]
                "icicle.SceneInstance" = 1

                [[entities]]
                id = "nested"

                [entities.components."icicle.SceneInstance"]
                scene = "icicle.scene:assets/inner.scene"
                """,
        });
        var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("game.nested", register: [leaf, src])], Mode: AppMode.Edit));
        await using (app)
        {
            await app.StartAsync();
            var outer = app.Assets.Load("icicle.scene:assets/outer.scene");
            app.Assets.Load("icicle.scene:assets/inner.scene");
            await app.Assets.SettledAsync();
            var frames = new System.Collections.Concurrent.ConcurrentQueue<Action<double>>();
            var drv = AppDriver.Start(app, frames.Enqueue, new DriveOptions(OnDemand: true));
            var now = 100.0;
            while (frames.TryDequeue(out var f)) f(now += 16.0);

            app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", outer)));
            app.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)!.Request();
            while (frames.TryDequeue(out var f)) f(now += 16.0);

            Assert.Equal(1, app.World.Archetypes.Where(a => a.Has(leaf)).Sum(a => a.Chunks.Sum(c => c.Length)));
            drv.Stop();
        }
    }

    [Fact]
    public async Task AppStepReusesTimingDictionariesAndRollsBackOnFailure()
    {
        var shouldThrow = false;
        var now = 0.0;
        var plugin = new PluginDefinition(
            "game.timing",
            register:
            [
                SystemDefinition.Define(
                    "game.tick",
                    on: CoreSchedules.Update,
                    run: _ =>
                    {
                        now += 2.0;
                        if (shouldThrow) throw new InvalidOperationException("boom");
                    }),
            ]);
        await using var app = App.Create(new AppOptions(
            Plugins: [plugin],
            Host: new TimedHost(() => now += 1.0)));
        await app.StartAsync();

        app.Step(0.016);
        var s0 = app.ScheduleTimings;
        var y0 = app.SystemTimings;
        var s0Update = s0[CoreSchedules.Update];

        app.Step(0.016);
        app.Step(0.016);
        Assert.Same(s0, app.ScheduleTimings);
        Assert.Same(y0, app.SystemTimings);
        Assert.True(app.SystemTimings.ContainsKey("game.tick"));

        var beforeFail = app.ScheduleTimings;
        var beforeFailUpdate = beforeFail[CoreSchedules.Update];
        shouldThrow = true;
        Assert.Throws<InvalidOperationException>(() => app.Step(0.016));
        Assert.Same(beforeFail, app.ScheduleTimings);
        Assert.Equal(beforeFailUpdate, app.ScheduleTimings[CoreSchedules.Update]);
        Assert.True(s0Update > 0.0);
    }

    [Theory]
    [InlineData(AppMode.Play, "app.pause", false)]
    [InlineData(AppMode.Edit, "app.resume", false)]
    [InlineData(AppMode.Play, "app.pause", true)]
    public async Task ScreenMessagesAgeByTheHostClockOnlyUnderADriver(AppMode mode, string method, bool driven)
    {
        var clock = 0.0;
        await using var app = App.Create(new AppOptions(Mode: mode, Plugins: [InspectionPlugin.Instance], Host: new TimedHost(() => clock)));
        await app.StartAsync();
        if (driven) AppDriver.Start(app, static _ => { });
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        async Task<bool> ShownAsync() => (await client.CallAsync("screen.read"))!["messages"]!.AsArray().Count == 1;

        await client.CallAsync(method);
        await client.CallAsync("screen.print", new JsonObject { ["text"] = "hi", ["duration"] = 2 });
        clock += 1000;
        app.Step(1.5);
        Assert.Equal(!driven, await ShownAsync());
        clock += 3000;
        Assert.Equal(!driven, await ShownAsync());
    }

    private sealed class TimedHost(Func<double> clock) : IHost
    {
        public string? Name => "timed";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => false;
        public int CoreBudget => 1;
        public double? Now() => clock();
    }
}
