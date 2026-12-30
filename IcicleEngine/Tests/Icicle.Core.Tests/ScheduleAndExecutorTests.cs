using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class ScheduleAndExecutorTests
{
    [Fact]
    public async Task WarningsAndErrorsOfAnAppAreEchoedOnceToWhoeverAsksForThem()
    {
        var echoed = new List<string>();
        await using var app = App.Create(new AppOptions(Echo: record => echoed.Add($"{record.Level} {record.Message}"), Plugins:
        [
            new PluginDefinition("game", register:
            [
                SystemDefinition.Define("game.complain", on: CoreSchedules.Update, run: static (SystemLogger log, TimeData time) =>
                {
                    log.Info("all is well");
                    log.Warn("the pipeline failed");
                    if (time.Frame == 1) log.Error("the disk is full");
                }),
            ]),
        ]));
        await app.StartAsync();
        for (var i = 0; i < 2; i++) app.Step(0.1);
        Assert.Equal(["Warn the pipeline failed", "Error the disk is full"], echoed);
    }

    private sealed class ClockByHand : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public void WarningsThatTakeTurnsAreEchoedOnceUntilTheyStayAway()
    {
        var clock = new ClockByHand();
        var echoed = new List<string>();
        var log = new EngineLog(static () => 0u, echo: record => echoed.Add($"{clock.Seconds} {record.Message}"), clock: clock);
        for (; clock.Seconds < 60; clock.Seconds++)
        {
            log.Write(LogLevel.Warn, "game", "the sky is empty");
            log.Write(LogLevel.Warn, "game", "the ground is empty");
        }
        clock.Seconds += 10;
        log.Write(LogLevel.Warn, "game", "the sky is empty");

        Assert.Equal(["0 the sky is empty", "0 the ground is empty", "70 the sky is empty"], echoed);
        Assert.Equal(121, log.End);
    }

    [Fact]
    public void ScheduleBuilderLinearizesWithKahnEarliestTieBreakAndDetectsCyclesAndAmbiguities()
    {
        var pos = ComponentDefinition.Define("game.Pos", ComponentSchema.Create(("x", FieldSchema.F32)));
        var sA = SystemDefinition.Define(
            "game.a",
            paramsMap: new() { ["q"] = SystemParam.Query([QueryTerm.Write(pos)]) },
            run: _ => { });
        var sB = SystemDefinition.Define(
            "game.b",
            paramsMap: new() { ["q"] = SystemParam.Query([QueryTerm.Read(pos)]) },
            run: _ => { });
        var sC = SystemDefinition.Define(
            "game.c",
            paramsMap: new(),
            run: _ => { });
        var set = new SystemSetDefinition("game.phase");

        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ScheduleDefinition.Kind, new ScheduleDefinition(CoreSchedules.Update, EditPolicy.Skip));
        rb.Add("icicle.app", ScheduleDefinition.Kind, new ScheduleDefinition(CoreSchedules.Extract, EditPolicy.Run));
        rb.Add("game", ComponentDefinition.Kind, pos);
        rb.Add("game", SystemSetDefinition.Kind, set);
        rb.Add("game", SystemDefinition.Kind, sA);
        rb.Add("game", SystemDefinition.Kind, sB);
        rb.Add("game", SystemDefinition.Kind, sC);

        var placements = new Dictionary<string, SystemPlacement>
        {
            ["game.a"] = new(CoreSchedules.Update, ["game.phase"]),
            ["game.b"] = new(CoreSchedules.Update, []),
            ["game.c"] = new(CoreSchedules.Extract, []),
        };

        var reg = rb.Build();

        // Ambiguity policy Error rejects unordered conflicting pair (a writes pos, b reads pos).
        var ambEx = Assert.Throws<AppBuildError>(() =>
            ScheduleBuilder.Build(reg, placements, AmbiguityPolicy.Error));
        Assert.Contains(ambEx.Issues, i => i.Code == "schedule/ambiguity");

        // Warn policy keeps earliest-registered order and forces Extract systems pinned.
        var built = ScheduleBuilder.Build(reg, placements, AmbiguityPolicy.Warn);
        var upd = built.Schedules.Single(s => s.Id == CoreSchedules.Update);
        Assert.Equal(["game.a", "game.b"], upd.Systems.Select(s => s.Entry.Id));
        Assert.Single(built.Report.Schedules.Single(s => s.Id == CoreSchedules.Update).Ambiguities);

        var ext = built.Schedules.Single(s => s.Id == CoreSchedules.Extract);
        Assert.True(ext.Systems[0].Access.Pinned);
        Assert.Equal(16, built.Report.Hash.Length);

        // Explicit ordering removes ambiguity and respects constraints.
        var rb2 = new RegistryBuilder();
        rb2.Add("icicle.app", ScheduleDefinition.Kind, new ScheduleDefinition(CoreSchedules.Update));
        rb2.Add("game", ComponentDefinition.Kind, pos);
        rb2.Add("game", SystemSetDefinition.Kind, set);
        rb2.Add("game", SystemDefinition.Kind, sA);
        rb2.Add("game", SystemDefinition.Kind, sB);
        rb2.Order("game", SystemDefinition.Kind, "game.b", new Anchors(Before: ["game.phase"]));
        var built2 = ScheduleBuilder.Build(
            rb2.Build(),
            new Dictionary<string, SystemPlacement>
            {
                ["game.a"] = new(CoreSchedules.Update, ["game.phase"]),
                ["game.b"] = new(CoreSchedules.Update, []),
            },
            AmbiguityPolicy.Error);
        Assert.Equal(["game.b", "game.a"], built2.Schedules[0].Systems.Select(s => s.Entry.Id));

        // Cycle throws schedule/cycle.
        var rbCycle = new RegistryBuilder();
        rbCycle.Add("icicle.app", ScheduleDefinition.Kind, new ScheduleDefinition(CoreSchedules.Update));
        rbCycle.Add("game", SystemDefinition.Kind, sA);
        rbCycle.Add("game", SystemDefinition.Kind, sB);
        rbCycle.Order("game", SystemDefinition.Kind, "game.a", new Anchors(Before: ["game.b"]));
        rbCycle.Order("game", SystemDefinition.Kind, "game.b", new Anchors(Before: ["game.a"]));
        var cycEx = Assert.Throws<AppBuildError>(() =>
            ScheduleBuilder.Build(
                rbCycle.Build(),
                new Dictionary<string, SystemPlacement>
                {
                    ["game.a"] = new(CoreSchedules.Update, []),
                    ["game.b"] = new(CoreSchedules.Update, []),
                },
                AmbiguityPolicy.Warn));
        Assert.Contains(cycEx.Issues, i => i.Code == "schedule/cycle");
    }

    [Fact]
    public void DisabledSystemSetDisablesMembersWhilePreservingTransitiveOrder()
    {
        var s1 = SystemDefinition.Define("game.s1", run: _ => { });
        var s2 = SystemDefinition.Define("game.s2", run: _ => { });
        var s3 = SystemDefinition.Define("game.s3", run: _ => { });
        var midSet = new SystemSetDefinition("game.mid");

        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ScheduleDefinition.Kind, new ScheduleDefinition(CoreSchedules.Update));
        rb.Add("game", SystemSetDefinition.Kind, midSet);
        rb.Disable("game", SystemSetDefinition.Kind, "game.mid");
        rb.Add("game", SystemDefinition.Kind, s3);
        rb.Add("game", SystemDefinition.Kind, s2);
        rb.Add("game", SystemDefinition.Kind, s1);
        rb.Order("game", SystemDefinition.Kind, "game.s1", new Anchors(Before: ["game.s2"]));
        rb.Order("game", SystemDefinition.Kind, "game.s2", new Anchors(Before: ["game.s3"]));

        var built = ScheduleBuilder.Build(
            rb.Build(),
            new Dictionary<string, SystemPlacement>
            {
                ["game.s1"] = new(CoreSchedules.Update, []),
                ["game.s2"] = new(CoreSchedules.Update, ["game.mid"]),
                ["game.s3"] = new(CoreSchedules.Update, []),
            },
            AmbiguityPolicy.Warn);

        var systems = built.Schedules[0].Systems;
        Assert.Equal(["game.s1", "game.s2", "game.s3"], systems.Select(s => s.Entry.Id));
        Assert.True(systems[0].Enabled);
        Assert.False(systems[1].Enabled);
        Assert.True(systems[2].Enabled);
    }

    [Fact]
    public void RejectsInvalidParallelSlicingRules()
    {
        var res = ResourceDefinition.Define("game.Counter", ComponentSchema.Create(("n", FieldSchema.I32)));
        var obj = ComponentDefinition.DefineObject<string>("game.Obj");
        var pos = ComponentDefinition.Define("game.Pos", ComponentSchema.Create(("x", FieldSchema.F32)));

        var badResMut = SystemDefinition.Define(
            "game.badRes",
            paramsMap: new()
            {
                ["q"] = SystemParam.ParallelQuery([QueryTerm.Read(pos)], slicePartitions: 4),
                ["c"] = SystemParam.ResMut(res),
            },
            run: _ => { });

        var badObjPartition = SystemDefinition.Define(
            "game.badObj",
            paramsMap: new()
            {
                ["q"] = SystemParam.ParallelQuery([QueryTerm.Read(obj)], slicePartitions: 2),
            },
            run: _ => { });

        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ScheduleDefinition.Kind, new ScheduleDefinition(CoreSchedules.Update));
        rb.Add("game", ResourceDefinition.Kind, res);
        rb.Add("game", ComponentDefinition.Kind, obj);
        rb.Add("game", ComponentDefinition.Kind, pos);
        rb.Add("game", SystemDefinition.Kind, badResMut);
        rb.Add("game", SystemDefinition.Kind, badObjPartition);

        var ex = Assert.Throws<AppBuildError>(() =>
            ScheduleBuilder.Build(
                rb.Build(),
                new Dictionary<string, SystemPlacement>
                {
                    ["game.badRes"] = new(CoreSchedules.Update, []),
                    ["game.badObj"] = new(CoreSchedules.Update, []),
                },
                AmbiguityPolicy.Warn));

        Assert.Equal(2, ex.Issues.Count(i => i.Code == "system/parallel"));
    }

    [Fact]
    public void ParallelExecutorMatchesSingleThreadDeterministicallyForCommandsLogsAndMessages()
    {
        var val = ComponentDefinition.Define("game.Val", ComponentSchema.Create(("v", FieldSchema.I32)));
        var spawned = ComponentDefinition.Define("game.Child", ComponentSchema.Create(("src", FieldSchema.I32)));
        var ping = MessageDefinition.Define("game.Ping", ComponentSchema.Create(("v", FieldSchema.I32)));

        (int[] Values, int[] Children, int[] Pings, string[] Logs, int PinnedThreadId) RunWith(bool parallel)
        {
            var appThreadId = Environment.CurrentManagedThreadId;
            var pinnedThreadId = -1;

            var doubleSys = SystemDefinition.Define(
                "game.double",
                paramsMap: new()
                {
                    ["q"] = SystemParam.ParallelQuery([QueryTerm.Write(val)], slicePartitions: 8),
                    ["cmd"] = SystemParam.Commands(),
                    ["msg"] = SystemParam.WriteMessages(ping),
                    ["log"] = SystemParam.Log(),
                },
                run: ctx =>
                {
                    ctx.Query("q").ForEach((e, row) =>
                    {
                        var cur = row.GetField<int>(val, "v");
                        row.SetField(val, "v", cur * 2);
                        if (cur % 10 == 0)
                        {
                            ctx.Commands.Spawn(spawned.Init(("src", cur)));
                            ctx.MessagesWriter("msg").Write(("v", cur));
                            ctx.Logger.Info($"hit:{cur}");
                        }
                    });
                });

            var pinnedSys = SystemDefinition.Define(
                "game.pinned",
                pinned: true,
                run: _ => pinnedThreadId = Environment.CurrentManagedThreadId);

            var exclusiveSys = SystemDefinition.Define(
                "game.exclusive",
                paramsMap: new() { ["w"] = SystemParam.World() },
                run: ctx =>
                {
                    // Sync point before exclusive means doubleSys commands are already applied.
                    Assert.Equal(10, ctx.World.Archetypes.Single(a => a.Has(spawned)).Chunks.Sum(c => c.Length));
                });

            var rb = new RegistryBuilder();
            rb.Add("icicle.app", ScheduleDefinition.Kind, new ScheduleDefinition(CoreSchedules.Update));
            rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
            rb.Add("game", ComponentDefinition.Kind, val);
            rb.Add("game", ComponentDefinition.Kind, spawned);
            rb.Add("game", MessageDefinition.Kind, ping);
            rb.Add("game", SystemDefinition.Kind, doubleSys);
            rb.Add("game", SystemDefinition.Kind, pinnedSys);
            rb.Add("game", SystemDefinition.Kind, exclusiveSys);
            rb.Order("game", SystemDefinition.Kind, "game.exclusive", new Anchors(After: ["game.double"]));

            var reg = rb.Build();
            var built = ScheduleBuilder.Build(
                reg,
                new Dictionary<string, SystemPlacement>
                {
                    ["game.double"] = new(CoreSchedules.Update, []),
                    ["game.pinned"] = new(CoreSchedules.Update, []),
                    ["game.exclusive"] = new(CoreSchedules.Update, []),
                },
                AmbiguityPolicy.Warn);

            using var world = new World(reg, new WorldOptions(ChunkRows: 16));
            for (var i = 0; i < 100; i++) world.Spawn(val.Init(("v", i)));

            var log = new EngineLog(() => 0u);
            var screen = new ScreenState(null, () => false, () => false, () => { });
            var clockMs = 0.0;
            var ms = new Dictionary<string, double>();
            IExecutor? exec = null;
            var runs = new ScheduleRuns(
                world,
                built.Schedules,
                new ScheduleRunOptions(
                    EditMode: false,
                    Log: log,
                    Screen: screen,
                    Now: () => Interlocked.Exchange(ref clockMs, clockMs + 0.1),
                    SystemMs: () => ms,
                    ExecutorKind: () => exec?.Kind ?? "single"));

            var execCtx = new ExecutorContext(world, () => StepProfile.Empty, runs.Begin);
            exec = parallel ? new ParallelExecutor(execCtx, runs, workers: 4) : new SingleThreadExecutor(execCtx);
            try
            {
                var recording = new ScheduleRecording([], 1);
                recording.CriticalPath.AddRange(["previous.first", "previous.last"]);
                runs.Run(exec, CoreSchedules.Update, recording);
                Assert.True(recording.Spans.Count >= 3);
                Assert.Equal(["previous.first", "previous.last"], recording.CriticalPath.Take(2));
                Assert.Equal("game.exclusive", recording.CriticalPath[^1]);
            }
            finally
            {
                exec.Dispose();
                screen.Dispose();
            }

            Assert.Equal(appThreadId, pinnedThreadId);
            var values = new List<int>();
            world.Query(new QuerySpec([QueryTerm.Read(val)])).ForEach((_, r) => values.Add(r.GetField<int>(val, "v")));
            var children = new List<int>();
            world.Query(new QuerySpec([QueryTerm.Read(spawned)])).ForEach((_, r) => children.Add(r.GetField<int>(spawned, "src")));
            var (pf, pe) = world.Messages.Live(ping);
            var pings = world.Messages.Read(ping, pf, pe).Select(r => (int)r["v"]!).ToArray();
            var logs = log.Read().Records.Select(r => r.Message).ToArray();
            return ([.. values], [.. children], pings, logs, pinnedThreadId);
        }

        var single = RunWith(parallel: false);
        var multi = RunWith(parallel: true);

        Assert.Equal(single.Values, multi.Values);
        Assert.Equal(single.Children, multi.Children);
        Assert.Equal(single.Pings, multi.Pings);
        Assert.Equal(single.Logs, multi.Logs);
    }
    [Fact]
    public void FailedSyncPointReplayReturnsEachCommandsBufferToThePoolOnce()
    {
        var val = ComponentDefinition.Define("game.Val", ComponentSchema.Create(("v", FieldSchema.I32)));
        var unregistered = ComponentDefinition.Define("game.Unregistered", ComponentSchema.Create(("v", FieldSchema.I32)));
        var bad = SystemDefinition.Define(
            "game.bad",
            paramsMap: new() { ["cmd"] = SystemParam.Commands() },
            run: ctx => ctx.Commands.Spawn(unregistered.Init(("v", 1))));
        var good = SystemDefinition.Define(
            "game.good",
            paramsMap: new() { ["cmd"] = SystemParam.Commands() },
            run: ctx => ctx.Commands.Spawn(val.Init(("v", 2))));

        var rb = new RegistryBuilder();
        rb.Add("icicle.app", ScheduleDefinition.Kind, new ScheduleDefinition(CoreSchedules.Update));
        rb.Add("game", ComponentDefinition.Kind, val);
        rb.Add("game", SystemDefinition.Kind, bad);
        rb.Add("game", SystemDefinition.Kind, good);
        rb.Order("game", SystemDefinition.Kind, "game.good", new Anchors(After: ["game.bad"]));
        var reg = rb.Build();
        var built = ScheduleBuilder.Build(
            reg,
            new Dictionary<string, SystemPlacement>
            {
                ["game.bad"] = new(CoreSchedules.Update, []),
                ["game.good"] = new(CoreSchedules.Update, []),
            },
            AmbiguityPolicy.Warn);

        using var world = new World(reg);
        var screen = new ScreenState(null, () => false, () => false, () => { });
        var runs = new ScheduleRuns(
            world,
            built.Schedules,
            new ScheduleRunOptions(
                EditMode: false,
                Log: new EngineLog(() => 0u),
                Screen: screen,
                Now: null,
                SystemMs: () => new Dictionary<string, double>(),
                ExecutorKind: () => "single"));
        using var exec = new SingleThreadExecutor(new ExecutorContext(world, () => StepProfile.Empty, runs.Begin));
        try
        {
            Assert.ThrowsAny<Exception>(() => runs.Run(exec, CoreSchedules.Update));
        }
        finally
        {
            screen.Dispose();
        }

        var rented = new List<Commands>();
        for (var i = 0; i < 8; i++) rented.Add(ExecutorPools.RentCommands(0));
        try
        {
            Assert.Equal(rented.Count, rented.Distinct(ReferenceEqualityComparer.Instance).Count());
        }
        finally
        {
            foreach (var c in rented) ExecutorPools.ReturnCommands(c);
        }
    }

    // game.a is in the set game.phase, other.b and other.c in other.phase, and nothing in game.empty.
    private static BuiltSchedules Ordered(string ordered, Anchors anchors, string scheduleOfC = CoreSchedules.PostUpdate)
    {
        var rb = new RegistryBuilder();
        foreach (var id in new[] { CoreSchedules.Update, CoreSchedules.PostUpdate }) rb.Add("icicle.app", ScheduleDefinition.Kind, new ScheduleDefinition(id));
        foreach (var id in new[] { "game.phase", "game.empty", "other.phase" }) rb.Add(id.Split('.')[0], SystemSetDefinition.Kind, new SystemSetDefinition(id));
        foreach (var id in new[] { "game.a", "other.b", "other.c" }) rb.Add(id.Split('.')[0], SystemDefinition.Kind, SystemDefinition.Define(id, run: _ => { }));
        if (ordered.EndsWith("phase", StringComparison.Ordinal) || ordered.EndsWith("empty", StringComparison.Ordinal))
            rb.Order("game", SystemSetDefinition.Kind, ordered, anchors);
        else
            rb.Order("game", SystemDefinition.Kind, ordered, anchors);
        return ScheduleBuilder.Build(rb.Build(), new Dictionary<string, SystemPlacement>
        {
            ["game.a"] = new(CoreSchedules.Update, ["game.phase"]),
            ["other.b"] = new(CoreSchedules.PostUpdate, ["other.phase"]),
            ["other.c"] = new(scheduleOfC, ["other.phase"]),
        });
    }

    [Theory]
    [InlineData("game.a", "other.b")]
    [InlineData("game.a", "other.phase")]
    [InlineData("game.phase", "other.phase")]
    public void AnOrderAgainstWhatRunsOnlyInAnotherScheduleIsABuildError(string ordered, string anchor)
    {
        foreach (var (relation, anchors) in new[] { ("before", new Anchors(Before: [anchor])), ("after", new Anchors(After: [anchor])) })
        {
            var issue = Assert.Single(Assert.Throws<AppBuildError>(() => Ordered(ordered, anchors)).Issues);

            Assert.Equal(("schedule/order", "game", ordered), (issue.Code, issue.Plugin, issue.EntryId));
            foreach (var part in new[] { $"\"{ordered}\"", $"{relation} ", $"\"{anchor}\"", $"\"{CoreSchedules.Update}\"", $"\"{CoreSchedules.PostUpdate}\"" })
                Assert.Contains(part, issue.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnOrderAgainstASystemSetHoldsForItsSystemsInTheSameScheduleAndForAnEmptyOneForNone()
    {
        var update = Ordered("game.a", new Anchors(After: ["other.phase", "game.empty"]), scheduleOfC: CoreSchedules.Update).Schedules
            .Single(static s => s.Id == CoreSchedules.Update);

        Assert.Equal(["other.c", "game.a"], update.Systems.Select(static s => s.Entry.Id));
        Ordered("game.empty", new Anchors(Before: ["other.phase"]));
    }
}
