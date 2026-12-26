using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

/// <summary>Turns on an App's World never overlap: what touches it waits for what touches it already, on whichever threads.</summary>
public sealed class WorldTurnTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

    /// <summary>An App with one way into each kind of turn; the next turn of a kind runs what was armed for it.</summary>
    private sealed class Turns : IAsyncDisposable
    {
        public const string System = "system", Listener = "listener", Handler = "handler", Section = "section", Epilogue = "epilogue", Disposal = "disposal";

        private readonly Dictionary<string, Action> _armed = [];

        public required App App { get; init; }
        public required ProtocolClient Client { get; init; }

        public static async Task<Turns> StartAsync()
        {
            Turns? turns = null;
            void Run(string kind)
            {
                Action? body;
                lock (turns!._armed) turns._armed.Remove(kind, out body);
                body?.Invoke();
            }
            InspectionMethodDefinition Method(string id, InspectionEffect effect, Func<InspectionContext, ValueTask<JsonNode?>> run) =>
                InspectionMethodDefinition.DefineAsync(id, "For a test.", effect, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(), (_, ctx) => run(ctx));
            var plugin = new PluginDefinition("test.turns", register:
            [
                SystemDefinition.Define("test.system", on: CoreSchedules.Update, run: _ => Run(System)),
                Method("test.handler", InspectionEffect.Read, _ =>
                {
                    Run(Handler);
                    return new ValueTask<JsonNode?>(new JsonObject());
                }),
                Method("test.section", InspectionEffect.Read, async ctx =>
                {
                    await Task.Yield();
                    ctx.BetweenSteps(() => Run(Section));
                    return new JsonObject();
                }),
                Method("test.write", InspectionEffect.Write, async _ =>
                {
                    await Task.Yield();
                    return new JsonObject();
                }),
                InspectionMethodDefinition.DefineSync(
                    "test.feed",
                    "Read by the epilogue of a write to answer a subscription.",
                    InspectionEffect.Read,
                    JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["since"] = JsonSchemaValidator.IntegerSchema() }),
                    JsonSchemaValidator.OpenObjectSchema(),
                    (_, _) =>
                    {
                        Run(Epilogue);
                        return new JsonObject { ["cursor"] = 1 };
                    }),
            ]);
            var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, plugin], ExecutorMode: ExecutorMode.Single));
            await app.StartAsync();
            var client = new ProtocolClient(app.Inspection!.CreateHandler(new InspectionServeOptions(Notify: _ => { })));
            turns = new Turns { App = app, Client = client };
            app.OnStep(() => Run(Listener));
            await client.CallAsync("rpc.subscribe", new JsonObject { ["method"] = "test.feed" });
            return turns;
        }

        /// <summary>Takes a turn of <paramref name="kind"/> on another thread, which runs <paramref name="body"/> in it.</summary>
        public Task Take(string kind, Action body)
        {
            lock (_armed) _armed[kind] = body;
            Func<Task> take = kind switch
            {
                System or Listener => () => { App.Step(1.0 / 60.0); return Task.CompletedTask; },
                Handler => () => Client.CallAsync("test.handler"),
                Section => () => Client.CallAsync("test.section"),
                Epilogue => () => Client.CallAsync("test.write"),
                Disposal => async () => { await App.DisposeAsync(); body(); },
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
            };
            return Task.Run(take);
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    public static TheoryData<string, string> Overlaps()
    {
        var data = new TheoryData<string, string>();
        string[] all = [Turns.System, Turns.Listener, Turns.Handler, Turns.Section, Turns.Epilogue];
        foreach (var first in all)
        {
            foreach (var second in (string[])[.. all, Turns.Disposal])
            {
                // A Step or call started while Systems run is refused instead.
                if (first == Turns.System && second != Turns.Disposal) continue;
                data.Add(first, second);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Overlaps))]
    public async Task ATurnWaitsForTheOneBeforeItToEnd(string first, string second)
    {
        await using var turns = await Turns.StartAsync();
        using var inside = new ManualResetEventSlim();
        using var leave = new ManualResetEventSlim();
        var ended = false;
        bool? sawEnd = null;

        var holder = turns.Take(first, () =>
        {
            inside.Set();
            leave.Wait(Long);
            // Released memory would fail or read as something else here.
            Assert.Equal(1f / 60f, (float)turns.App.World.GetResource(CoreResources.FixedTime)["step"]!);
            Volatile.Write(ref ended, true);
        });
        Assert.True(inside.Wait(Long));
        var waiter = turns.Take(second, () => sawEnd ??= Volatile.Read(ref ended));
        await Task.WhenAny(waiter, Task.Delay(100));
        leave.Set();

        await waiter.WaitAsync(Long);
        // The holder's call may find its result dropped, when what waited for it was the disposal.
        var error = await Record.ExceptionAsync(() => holder.WaitAsync(Long));
        Assert.True(error is null || second == Turns.Disposal && error is IcicleError { Code: IcicleErrorCodes.BadState }, $"{error}");
        Assert.True(sawEnd, $"the {second} turn ran inside the {first} turn");
    }

    [Fact]
    public async Task ASuspendedCallThatResumesDuringAStepWaitsForItsEnd()
    {
        await using var turns = await Turns.StartAsync();
        using var inside = new ManualResetEventSlim();
        using var leave = new ManualResetEventSlim();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stepping = new List<bool>();
        var context = new InspectionContext(turns.App, InspectionConnection.None);
        var section = Task.Run(async () =>
        {
            await resume.Task;
            context.BetweenSteps(() => stepping.Add(turns.App.Stepping));
        });

        var step = turns.Take(Turns.System, () =>
        {
            inside.Set();
            leave.Wait(Long);
        });
        Assert.True(inside.Wait(Long));
        resume.SetResult();
        await Task.WhenAny(section, Task.Delay(100));
        Assert.False(section.IsCompleted);
        leave.Set();

        await step.WaitAsync(Long);
        await section.WaitAsync(Long);
        Assert.Equal([false], stepping);
    }

    [Fact]
    public async Task ACallStartedWhileSystemsRunIsRefusedAndASectionOnTheirThreadThrows()
    {
        await using var turns = await Turns.StartAsync();
        Exception? call = null, section = null;

        await turns.Take(Turns.System, () =>
        {
            call = Record.Exception(() => turns.Client.CallAsync("test.handler").GetAwaiter().GetResult());
            section = Record.Exception(() => new InspectionContext(turns.App, InspectionConnection.None).BetweenSteps(static () => 0));
        });

        Assert.Equal(IcicleErrorCodes.Busy, Assert.IsType<IcicleError>(call).Code);
        Assert.IsType<InvalidOperationException>(section);
    }

    [Theory]
    [InlineData("listener")]
    [InlineData("handler")]
    [InlineData("section")]
    public async Task ATurnMayStepItsAppAndCallItsMethods(string kind)
    {
        await using var turns = await Turns.StartAsync();
        uint Frame() => (uint)turns.App.World.GetResource(CoreResources.Time)["frame"]!;
        uint before = 0, after = 0;

        await turns.Take(kind, () =>
        {
            before = Frame();
            turns.Client.CallAsync("app.step", new JsonObject { ["frames"] = 2 }).GetAwaiter().GetResult();
            after = Frame();
        }).WaitAsync(Long);

        Assert.Equal(before + 2, after);
    }

    [Fact]
    public async Task AnAppThatStepsAndCallsAnotherFromItsTurnsNeverWaitsForever()
    {
        await using var editor = await Turns.StartAsync();
        await using var edited = await Turns.StartAsync();
        // As the Editor App does with the App it edits, while a client of that App calls it from other threads.
        editor.App.OnStep(() =>
        {
            edited.App.Step(1.0 / 60.0);
            edited.Client.CallAsync("test.handler").GetAwaiter().GetResult();
        });

        var stepping = Task.Run(() => { for (var i = 0; i < 300; i++) editor.App.Step(1.0 / 60.0); });
        var calling = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; !stepping.IsCompleted; i++)
            {
                try { await edited.Client.CallAsync(i % 2 == 0 ? "test.section" : "test.write"); }
                catch (IcicleError ex) when (ex.Code == IcicleErrorCodes.Busy) { }
            }
        }));

        await Task.WhenAll([stepping, .. calling]).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(300u, (uint)edited.App.World.GetResource(CoreResources.Time)["frame"]!);
    }

    [Theory]
    [InlineData("listener")]
    [InlineData("handler")]
    [InlineData("section")]
    public async Task ATurnThatDisposesItsAppEndsBeforeTheWorldIsReleased(string kind)
    {
        await using var turns = await Turns.StartAsync();
        Task? disposing = null;
        uint frame = 99;

        var turn = turns.Take(kind, () =>
        {
            disposing = turns.App.DisposeAsync().AsTask();
            Thread.Sleep(50);
            frame = (uint)turns.App.World.GetResource(CoreResources.Time)["frame"]!;
        });

        await Record.ExceptionAsync(() => turn.WaitAsync(Long));
        await disposing!.WaitAsync(Long);
        Assert.InRange(frame, 0u, 1u);
        Assert.Throws<ObjectDisposedException>(() => turns.App.World.Spawn());
    }

    [Fact]
    public async Task DisposalDoesNotWaitForASuspendedCall_WhichFailsWhenItResumesWithoutRunningItsSection()
    {
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = false;
        var app = App.Create(new AppOptions(Plugins:
        [
            InspectionPlugin.Instance,
            new PluginDefinition("test.suspend", register:
            [
                InspectionMethodDefinition.DefineAsync("test.suspended", "Waits like a call that needs a Step.", InspectionEffect.Control,
                    JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(), async (_, ctx) =>
                    {
                        await resume.Task;
                        return ctx.BetweenSteps(() =>
                        {
                            ran = true;
                            return new JsonObject();
                        });
                    }),
            ]),
        ]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());

        var call = client.CallAsync("test.suspended");
        try { await app.DisposeAsync().AsTask().WaitAsync(Long); }
        finally { resume.SetResult(); }

        Assert.Equal(IcicleErrorCodes.BadState, (await Assert.ThrowsAsync<IcicleError>(() => call)).Code);
        Assert.False(ran);
        // Nor does a call begin.
        Assert.Equal(IcicleErrorCodes.BadState, (await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("test.suspended"))).Code);
    }

    [Fact]
    public async Task APushThatFailsEndsTheSubscriptionsOfItsConnectionAndNothingElse()
    {
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance]));
        await app.StartAsync();
        var broken = 0;
        var pushed = new List<string>();
        var gone = new ProtocolClient(app.Inspection!.CreateHandler(new InspectionServeOptions(Notify: _ =>
        {
            broken++;
            throw new IOException("Broken pipe");
        })));
        var kept = new ProtocolClient(app.Inspection!.CreateHandler(new InspectionServeOptions(Notify: pushed.Add)));
        var changes = new JsonObject { ["method"] = "world.changes", ["params"] = new JsonObject { ["since"] = ChangeFeed.For(app.World).Cursor } };
        await gone.CallAsync("rpc.subscribe", (JsonObject)changes.DeepClone());
        await gone.CallAsync("rpc.subscribe", (JsonObject)changes.DeepClone());
        await kept.CallAsync("rpc.subscribe", (JsonObject)changes.DeepClone());

        for (var i = 0; i < 2; i++)
        {
            app.World.Spawn();
            app.Step(1.0 / 60.0);
        }

        Assert.Equal(1, broken);
        Assert.Equal(2, pushed.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHeldAppStepsNeitherByFrameNorByHandUntilItIsReleased(bool paused)
    {
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance]));
        await app.StartAsync();
        var frames = new Queue<Action<double>>();
        var driver = AppDriver.Start(app, frames.Enqueue, new DriveOptions(Paused: paused, FixedDt: 1.0 / 60.0));
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        uint Frame() => (uint)app.World.GetResource(CoreResources.Time)["frame"]!;
        void Tick()
        {
            for (var n = frames.Count; n > 0; n--) frames.Dequeue()(0.0);
        }
        async Task StepAsync()
        {
            if (paused) await client.CallAsync("app.step");
            else Tick();
        }
        await StepAsync();
        Assert.Equal(1u, Frame());

        var held = driver.Hold();
        var error = await Record.ExceptionAsync(StepAsync);
        Assert.Equal(paused, driver.Paused);
        Assert.Equal(1u, Frame());
        Assert.Equal(paused ? IcicleErrorCodes.BadState : null, (error as IcicleError)?.Code);

        held.Dispose();
        await StepAsync();
        Assert.Equal(2u, Frame());
    }

    [Fact]
    public async Task AHeldAppRefusesWhatWouldChangeItAndGoesOnAnsweringReads()
    {
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InspectionMethodDefinition Suspended(string id, InspectionEffect effect) => InspectionMethodDefinition.DefineAsync(
            id, "For a test.", effect, JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(),
            async (_, ctx) =>
            {
                await resume.Task;
                return ctx.BetweenSteps(() => new JsonObject { ["entity"] = effect == InspectionEffect.Read ? 0u : ctx.App.World.Spawn().Index });
            });
        await using var app = App.Create(new AppOptions(Plugins:
        [
            InspectionPlugin.Instance,
            new PluginDefinition("test.held", register: [Suspended("test.read", InspectionEffect.Read), Suspended("test.write", InspectionEffect.Write)]),
        ]));
        await app.StartAsync();
        var driver = AppDriver.Start(app, static _ => { }, new DriveOptions(Paused: true));
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        async Task<string?> CodeAsync(Task<JsonNode?> call) => (await Record.ExceptionAsync(() => call) as IcicleError)?.Code;
        var reading = client.CallAsync("test.read");
        var writing = client.CallAsync("test.write");

        var held = driver.Hold();
        var entities = app.World.AliveEntityCount;
        resume.SetResult();
        Assert.Null(await CodeAsync(reading));
        Assert.Equal(IcicleErrorCodes.BadState, await CodeAsync(writing));
        Assert.Null(await CodeAsync(client.CallAsync("world.entities")));
        var refused = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("world.spawn_entity", new JsonObject { ["components"] = new JsonObject() }));
        Assert.Equal(IcicleErrorCodes.BadState, refused.Code);
        Assert.Contains("being rebuilt", refused.Message);
        Assert.Equal(IcicleErrorCodes.BadState, await CodeAsync(client.CallAsync("app.resume")));
        Assert.True(driver.Paused);
        Assert.Equal(entities, app.World.AliveEntityCount);

        // Two rebuilds at once: the one that fails gives up only its own hold.
        var other = driver.Hold();
        held.Dispose();
        held.Dispose();
        Assert.Equal(IcicleErrorCodes.BadState, await CodeAsync(client.CallAsync("world.spawn_entity", new JsonObject { ["components"] = new JsonObject() })));

        other.Dispose();
        Assert.Null(await CodeAsync(client.CallAsync("world.spawn_entity", new JsonObject { ["components"] = new JsonObject() })));
        Assert.Equal(entities + 1, app.World.AliveEntityCount);
    }
}
