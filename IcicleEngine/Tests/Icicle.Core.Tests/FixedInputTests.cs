using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class FixedInputTests
{
    private static readonly KeyInputEvent Down = new("main", KeyPhase.Down, "Space", " ");
    private static readonly KeyInputEvent Up = Down with { Phase = KeyPhase.Up };

    private static SystemDefinition Reader(string id, string schedule, Action<InputStateStore> read) =>
        SystemDefinition.Define(id, on: schedule,
            paramsMap: new() { ["input"] = SystemParam.Res(CoreResources.InputState) },
            run: ctx => read(ctx.Resource<InputStateStore>("input")));

    private static async Task<App> StartAsync(ExecutorMode mode, params SystemDefinition[] readers)
    {
        var plugin = new PluginDefinition("test", requires: [InputPlugin.Instance], register: [.. readers]);
        var app = App.Create(new AppOptions([plugin], Host: new MultithreadedHost(coreBudget: 4), ExecutorMode: mode, Workers: 2));
        await app.StartAsync();
        app.World.GetObjectResource<InputActionsStore>(CoreResources.InputActions)!.Bind("jump", [new KeyBinding("Space")]);
        return app;
    }

    private static void Queue(App app, params HostInputEvent[] events) =>
        app.World.GetObjectResource<InputFrameStore>(CoreResources.InputFrame)!.Queue(events);

    [Theory]
    [InlineData(ExecutorMode.Single)]
    [InlineData(ExecutorMode.Parallel)]
    public async Task EachReaderSeesThePressOnceAtAnyFrameRate(ExecutorMode mode)
    {
        foreach (var fps in new[] { 20, 30, 60, 120, 144 })
        {
            for (var start = 0; start < 4; start++)
            {
                var first = 0;
                var second = 0;
                var updates = 0;
                var releases = 0;
                await using var app = await StartAsync(mode,
                    Reader("test.first", CoreSchedules.FixedUpdate, input =>
                    {
                        if (input.JustPressed("jump")) first++;
                        if (input.JustReleased("jump")) releases++;
                    }),
                    Reader("test.second", CoreSchedules.FixedUpdate, input => { if (input.JustPressed("jump")) second++; }),
                    Reader("test.update", CoreSchedules.Update, input => { if (input.JustPressed("jump")) updates++; }));
                for (var frame = 0; frame < fps; frame++)
                {
                    if (frame == start) Queue(app, Down);
                    if (frame == start + fps / 2) Queue(app, Up);
                    app.Step(1d / fps);
                }
                Assert.Equal((fps, start, 1, 1, 1, 1), (fps, start, first, second, updates, releases));
            }
        }
    }

    [Fact]
    public async Task UnsteppedEdgesReachOnlyTheFirstFixedUpdateAndDoNotLeakIntoUpdate()
    {
        var ticks = new List<(bool Press, bool Release, bool Held, bool RawPress, bool RawRelease)>();
        var frames = new List<(bool Press, bool Release)>();
        await using var app = await StartAsync(ExecutorMode.Single,
            Reader("test.fixed", CoreSchedules.FixedUpdate, input =>
                ticks.Add((input.JustPressed("jump"), input.JustReleased("jump"), input.IsPressed("jump"),
                    input.IsKeyJustPressed("Space"), input.IsKeyJustReleased("Space")))),
            Reader("test.update", CoreSchedules.Update, input =>
                frames.Add((input.JustPressed("jump"), input.JustReleased("jump")))));
        Queue(app, Down);
        app.Step(0.004);
        Queue(app, Up);
        app.Step(0.004);
        Assert.Empty(ticks);
        app.Step(0.03);
        Assert.Equal([(true, true, false, true, true), (false, false, false, false, false)], ticks);
        Assert.Equal([(true, false), (false, true), (false, false)], frames);
    }

    [Fact]
    public async Task MotionAndButtonChangesAccumulateUntilOneFixedUpdate()
    {
        var ticks = new List<(bool Pressed, bool Held, bool Action, double Dx, double Wheel)>();
        await using var app = await StartAsync(ExecutorMode.Single,
            Reader("test.pointer", CoreSchedules.FixedUpdate, input =>
                ticks.Add((input.IsMouseJustPressed(0), input.IsMouseDown(0), input.JustPressed("jump"),
                    input.MouseDelta.Dx, input.WheelDelta.Dy))));
        app.World.GetObjectResource<InputActionsStore>(CoreResources.InputActions)!.AddBinding("jump", new MouseButtonBinding(0));
        Queue(app, new PointerInputEvent("main", PointerPhase.Down, 1, 0, 0, 0, 1, Dx: 3),
            new WheelInputEvent("main", 0, 0, 0, 5));
        app.Step(0.004);
        Queue(app, new PointerInputEvent("main", PointerPhase.Move, 1, 0, 0, -1, 1, Dx: 4),
            new WheelInputEvent("main", 0, 0, 0, -1));
        app.Step(0.031);
        Assert.Equal([(true, true, true, 7d, 4d), (false, true, false, 0d, 0d)], ticks);
    }

    [Fact]
    public async Task LosingFocusCancelsPendingPressAndMotionAndReleasesHeldControls()
    {
        var ticks = new List<(bool Pressed, bool Released, bool RawPress, bool Held, double Motion)>();
        await using var app = await StartAsync(ExecutorMode.Single,
            Reader("test.blur", CoreSchedules.FixedUpdate, input =>
                ticks.Add((input.JustPressed("jump"), input.JustReleased("jump"),
                    input.IsKeyJustPressed("Space"), input.IsPressed("jump"), input.MouseDelta.Dx))));
        app.World.GetObjectResource<InputActionsStore>(CoreResources.InputActions)!.AddBinding("jump",
            new GamepadButtonBinding(GamepadButton.A));
        Queue(app, Down, new GamepadInputEvent("main", 0, true, GamepadButton.A, []),
            new PointerInputEvent("main", PointerPhase.Move, 1, 5, 0, -1, 0));
        app.Step(0.004);
        Queue(app, new FocusInputEvent("main", false));
        app.Step(0.016);
        Assert.Equal([(false, true, false, false, 0d)], ticks);
    }

    [Fact]
    public void AutoRepeatCannotReintroduceAConsumedPress()
    {
        var frame = new InputFrameStore();
        var state = new InputStateStore();
        var actions = new InputActionsStore();
        actions.Bind("jump", [new KeyBinding("Space")]);
        frame.Queue([Down]);
        frame.Step();
        frame.Consume(0);
        state.Step(frame, actions);
        frame.Queue([Down with { Repeat = true }]);
        frame.Step();
        state.Step(frame, actions);
        Assert.False(state.IsKeyDown("Space"));
        Assert.False(state.JustPressed("jump"));
        frame.Queue([Up, Down]);
        frame.Step();
        state.Step(frame, actions);
        Assert.True(state.JustPressed("jump"));
    }

    [Fact]
    public void ConsumedPointerMotionDoesNotResurfaceInTheNextDelta()
    {
        var frame = new InputFrameStore();
        var state = new InputStateStore();
        var actions = new InputActionsStore();
        var move = new PointerInputEvent("main", PointerPhase.Move, 1, 100, 50, -1, 0);
        frame.Queue([move]);
        frame.Step();
        frame.Consume(0);
        state.Step(frame, actions);
        Assert.Equal((0d, 0d), state.MouseDelta);
        Assert.Equal((0d, 0d), state.MousePosition);
        frame.Queue([move with { X = 103, Y = 49 }]);
        frame.Step();
        state.Step(frame, actions);
        Assert.Equal((3d, -1d), state.MouseDelta);
        Assert.Equal((103d, 49d), state.MousePosition);
    }

    [Fact]
    public void ConsumedGamepadSnapshotReleasesActionsWithoutIntroducingNewOnes()
    {
        var actions = new InputActionsStore();
        actions.Bind("jump", [new GamepadButtonBinding(GamepadButton.A)]);
        actions.Bind("other", [new GamepadButtonBinding(GamepadButton.B), new GamepadAxisBinding(GamepadAxis.LeftX)]);
        var frame = new InputFrameStore();
        var state = new InputStateStore();
        frame.Queue([new GamepadInputEvent("main", 0, true, GamepadButton.A, [])]);
        frame.Step();
        state.Step(frame, actions);
        Assert.True(state.JustPressed("jump"));
        frame.Queue([new GamepadInputEvent("main", 0, true, GamepadButton.B, [1f])]);
        frame.Step();
        frame.Consume(0);
        state.Step(frame, actions);
        Assert.True(state.JustReleased("jump"));
        Assert.False(state.JustPressed("other"));
        Assert.False(state.IsPressed("other"));
        Assert.NotNull(state.Gamepad(0));
    }

    [Fact]
    public async Task FailedFixedUpdateRestoresFrameQueries()
    {
        await using var app = await StartAsync(ExecutorMode.Single,
            Reader("test.fail", CoreSchedules.FixedUpdate, _ => throw new InvalidOperationException("input test")));
        Queue(app, Down);
        app.Step(0.004);
        Queue(app, Up);
        Assert.ThrowsAny<Exception>(() => app.Step(0.016));
        var input = app.World.GetObjectResource<InputStateStore>(CoreResources.InputState)!;
        Assert.False(input.JustPressed("jump"));
        Assert.True(input.JustReleased("jump"));
    }

    [Fact]
    public async Task DoubleTapKeepsItsOrderWithoutRepeatsAcrossSteps()
    {
        var observed = new List<string[]>();
        await using var app = await StartAsync(ExecutorMode.Parallel,
            Reader("test.taps", CoreSchedules.FixedUpdate, state =>
                observed.Add(state.ActionTransitions.ToArray().Select(t => t.Action + (t.Pressed ? "+" : "-")).ToArray())));
        Queue(app, Down, Down with { Repeat = true }, Up);
        app.Step(0.004);
        Queue(app, Down, Up);
        app.Step(0.032);
        Assert.Equal(2, observed.Count);
        Assert.Equal(["jump+", "jump-", "jump+", "jump-"], observed[0]);
        Assert.Empty(observed[1]);
        var state = app.World.GetObjectResource<InputStateStore>(CoreResources.InputState)!;
        Assert.Equal(2, state.ActionTransitions.Length);
    }

    [Fact]
    public void ClearingAHeldBindingReleasesExactlyOnce()
    {
        var state = new InputStateStore();
        var queue = new HostInputQueue();
        var actions = new InputActionsStore();
        actions.Bind("jump", [new KeyBinding("Space")]);
        queue.Push(Down);
        state.Step(queue, actions);
        actions.Clear("jump");
        state.Step(queue, actions);
        Assert.True(state.JustReleased("jump"));
        Assert.False(state.IsPressed("jump"));
        state.Step(queue, actions);
        Assert.False(state.JustReleased("jump"));
    }

    [Fact]
    public void EvaluatingAnExistingKeyboardFrameReusesItsBuffers()
    {
        var frame = new InputFrameStore();
        var actions = new InputActionsStore();
        var state = new InputStateStore();
        for (int i = 0; i < 16; i++)
            actions.Bind($"action{i}", [new KeyBinding("Space")]);
        frame.Queue([Down, Up, Down, Up]);
        frame.Step();
        for (int i = 0; i < 128; i++) state.Step(frame, actions);

        // Measure steady-state allocation, excluding one-off work on the test thread.
        Span<long> batches = stackalloc long[5];
        for (int batch = 0; batch < batches.Length; batch++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 128; i++) state.Step(frame, actions);
            batches[batch] = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        batches.Sort();
        Assert.True(batches[2] < 1024, $"Median {batches[2]} bytes re-evaluating 128 input frames.");
    }

    [Fact]
    public void TapAndMultipleBindingsTrackChangesOfTheWholeAction()
    {
        var actions = new InputActionsStore();
        actions.Bind("jump", [new KeyBinding("Space"), new KeyBinding("KeyJ")]);
        var state = new InputStateStore();
        var queue = new HostInputQueue();
        queue.Push(Down, Up);
        state.Step(queue, actions);
        Assert.True(state.JustPressed("jump"));
        Assert.True(state.JustReleased("jump"));
        Assert.False(state.IsPressed("jump"));

        queue.Push(Down);
        state.Step(queue, actions);
        queue.Push(Down with { Code = "KeyJ" }, Up);
        state.Step(queue, actions);
        Assert.True(state.IsPressed("jump"));
        Assert.False(state.JustPressed("jump"));
        Assert.False(state.JustReleased("jump"));
    }
}
