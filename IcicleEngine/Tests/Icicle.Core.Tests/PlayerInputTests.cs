using Icicle.Core;
using System.Text.Json.Nodes;

namespace Icicle.Core.Tests;

public sealed class PlayerInputTests
{
    [Fact]
    public void FocusTransitionsSurviveRapidBackgroundAndDoNotRecapturePointerLock()
    {
        var input = new HostInputQueue();
        input.SetPointerLock("main", true);
        var frame = new InputFrameStore(input);
        frame.Queue([
            new FocusInputEvent("other", false),
            new FocusInputEvent("main", false),
            new FocusInputEvent("main", false),
            new FocusInputEvent("main", false, Background: true),
            new FocusInputEvent("main", true),
        ]);
        frame.Step();
        Assert.True(frame.Focus().Focused);
        Assert.True(frame.Focus().LostFocus);
        Assert.True(frame.Focus().RegainedFocus);
        Assert.True(frame.Focus().EnteredBackground);
        Assert.False(input.PointerLocks["main"]);
        Assert.False(frame.Focus("other").Focused);
        frame.Step();
        Assert.False(frame.Focus().LostFocus);
        Assert.False(frame.Focus().RegainedFocus);
        Assert.False(frame.Focus().EnteredBackground);
        Assert.False(input.PointerLocks["main"]);
        Assert.False(frame.Focus("other").Focused);
    }

    [Fact]
    public void TouchBindingsRespectConsumersAndDeviceChanges()
    {
        var config = new InputActionsStore();
        config.Bind("use", [new TouchBinding(), new KeyBinding("Space")]);
        var map = new InputActionsStore(ActionMapConfig.Parse(config.Export().ToJson()));
        var frame = new InputFrameStore();
        var input = new InputStateStore();
        var tap = new TouchInputEvent("main", TouchPhase.Start, 1, 10, 10);
        frame.Queue([tap, tap with { Phase = TouchPhase.Move }]);
        frame.Step();
        frame.Consume(0);
        input.Step(frame, map);
        Assert.False(input.JustPressed("use"));
        frame.Queue([tap, tap with { Phase = TouchPhase.End }]);
        frame.Step();
        input.Step(frame, map);
        Assert.True(input.JustPressed("use"));
        Assert.True(input.JustReleased("use"));
        Assert.Equal(InputDevice.Touch, input.LastDevice);
        frame.Queue([new KeyInputEvent("main", KeyPhase.Down, "Space", " ")]);
        frame.Step();
        input.Step(frame, map);
        Assert.Equal(InputDevice.KeyboardMouse, input.LastDevice);
    }

    [Fact]
    public void SwitchingMapsWaitsForKeysAndGamepadToReturnToNeutral()
    {
        var actions = new InputActionsStore();
        var input = new InputStateStore();
        var host = new HostInputQueue();
        var down = new KeyInputEvent("main", KeyPhase.Down, "Space", " ");
        var pad = new GamepadInputEvent("main", 0, true, GamepadButton.A, [1]);
        InputBinding[] common = [new KeyBinding("Space"), new GamepadButtonBinding(GamepadButton.A)];
        actions.Bind("confirm", common);
        host.Push(down, pad);
        input.Step(host, actions);
        Assert.True(input.JustPressed("confirm"));

        var first = input.Gamepad()!;
        var game = new InputActionsStore();
        game.Bind("jump", common);
        game.Bind("right", [new GamepadAxisBinding(GamepadAxis.LeftX)]);
        actions.Load(game.Export());
        host.Push(down with { Repeat = true }, pad);
        input.Step(host, actions);
        Assert.False(input.IsPressed("jump"));
        Assert.False(input.IsPressed("right"));
        Assert.False(input.JustPressed("jump"));
        host.Push(down with { Phase = KeyPhase.Up }, pad with { Buttons = GamepadButton.None, Axes = [0] });
        input.Step(host, actions);
        Assert.Equal(1, first.Axes[0]);
        host.Push(pad);
        input.Step(host, actions);
        Assert.True(input.JustPressed("jump"));
        Assert.True(input.JustPressed("right"));
    }

    /// <summary>A recording keeps the events as they are here.</summary>
    [Fact]
    public void WhatIsStillHeldOnAGamepadWhenTheGameListensCountsOnceItWasLetGo()
    {
        var host = new HostInputQueue();
        var frame = new InputFrameStore(host);
        frame.Ignore();
        AssertHeard(GamepadButton.None, 0f, GamepadButton.A, 1f);
        frame.Listen();
        AssertHeard(GamepadButton.None, 0f, GamepadButton.A, 1f);
        AssertHeard(GamepadButton.None, 0f, GamepadButton.A, 0.9f);
        AssertHeard(GamepadButton.B, 0f, GamepadButton.A | GamepadButton.B, 0.8f);
        AssertHeard(GamepadButton.None, 0f, GamepadButton.None, 0f);
        AssertHeard(GamepadButton.A, 1f, GamepadButton.A, 1f);

        void AssertHeard(GamepadButton buttons, float axis, GamepadButton held, float pushed)
        {
            host.Push(new GamepadInputEvent("main", 1, true, held, [pushed]));
            var heard = Assert.IsType<GamepadInputEvent>(Assert.Single(frame.Step()));
            Assert.Equal((true, buttons, axis), (heard.Connected, heard.Buttons, heard.Axes[0]));
        }
    }

    /// <summary>A game that waits for its first picture is drawn again and again before its next Step.</summary>
    [Fact]
    public async Task WhoHasTheFocusAndWhichGamepadsAreThereReachesTheNextStepThoughTheGameIsDrawnBefore()
    {
        var host = new HostInputQueue();
        await using var app = App.Create(new AppOptions([InputPlugin.Instance], Host: new MultithreadedHost(input: host)));
        await app.StartAsync();
        var frame = app.World.Resource<InputFrameStore>();
        frame.Ignore();
        app.Step(0);
        host.Push(
            new FocusInputEvent("main", false),
            new GamepadInputEvent("main", 1, true, GamepadButton.None, [0f]),
            new KeyInputEvent("main", KeyPhase.Down, "KeyW", "w"));
        app.Redraw();
        frame.Listen();
        app.Redraw();

        app.Step(0);
        Assert.Equal((false, true), (frame.Focus().Focused, frame.Focus().LostFocus));
        Assert.NotNull(app.World.Resource<InputStateStore>().Gamepad(1));
        Assert.Equal(2, frame.Events.Count);

        app.Step(0);
        Assert.Empty(frame.Events);
    }

    /// <summary>As when the Editor has paused it and somebody changes something, which draws it again.</summary>
    [Fact]
    public async Task WhatIsLetGoWhileAPausedGameIsDrawnIsLetGoInItsNextStep()
    {
        var host = new HostInputQueue();
        await using var app = App.Create(new AppOptions([InputPlugin.Instance], Host: new MultithreadedHost(input: host)));
        await app.StartAsync();
        var (frame, input) = (app.World.Resource<InputFrameStore>(), app.World.Resource<InputStateStore>());
        host.Push(
            new KeyInputEvent("main", KeyPhase.Down, "KeyW", "w"),
            new PointerInputEvent("main", PointerPhase.Down, 1, 5, 5, 0, 1),
            new GamepadInputEvent("main", 1, true, GamepadButton.A, [1f]));
        app.Step(0);
        Assert.Equal((true, true, GamepadButton.A), (input.IsKeyDown("KeyW"), input.IsMouseDown(0), input.Gamepad(1)!.Buttons));

        host.Push(
            new KeyInputEvent("main", KeyPhase.Up, "KeyW", "w"),
            new PointerInputEvent("main", PointerPhase.Up, 1, 5, 5, 0, 0),
            new GamepadInputEvent("main", 1, true, GamepadButton.A, [0.5f]),
            new GamepadInputEvent("main", 1, true, GamepadButton.None, [0f]),
            new KeyInputEvent("main", KeyPhase.Down, "KeyE", "e"));
        app.Redraw();
        // The interface of the paused game sees all of it.
        Assert.Equal(5, frame.Events.Count);
        app.Redraw();
        Assert.Empty(frame.Events);

        app.Step(0);
        Assert.Equal((false, false, GamepadButton.None), (input.IsKeyDown("KeyW"), input.IsMouseDown(0), input.Gamepad(1)!.Buttons));
        Assert.Equal((false, 3), (input.IsKeyDown("KeyE"), frame.Events.Count));
    }

    [Fact]
    public async Task RebindingRoundTripsThroughProfileSettingsAndKeepsAllControllerOptions()
    {
        var player = new PlayerStorage(new MemoryStorage());
        var defaults = new InputActionsStore();
        defaults.Bind("jump", [new KeyBinding("Space"), new GamepadButtonBinding(GamepadButton.A)]);
        defaults.Bind("cancel", [new KeyBinding("Escape")]);
        defaults.Bind("x", [new GamepadAxisBinding(GamepadAxis.LeftX, 2, 0.23, 0.75, true)]);
        defaults.Bind("y", [new MouseButtonBinding(1, -1)]);
        defaults.BindAxis2d("move", new("x", "y", false));
        var actions = new InputActionsStore(defaults.Export());
        Assert.Equal("cancel", actions.TryRebind("jump", 0, new KeyBinding("Escape")));
        Assert.Equal(defaults.BindingsOf("jump"), actions.BindingsOf("jump"));
        Assert.Null(actions.TryRebind("jump", 0, new KeyBinding("KeyJ")));
        var saves = new SaveStore<ActionMapConfig>(player.Settings, "input", 1, map => map.ToJson(), ActionMapConfig.Parse);
        await saves.SaveAsync("bindings", actions.Export());
        var restored = new InputActionsStore((await saves.LoadAsync("bindings"))!.Data);
        Assert.Equal(new KeyBinding("KeyJ"), restored.BindingsOf("jump")[0]);
        Assert.Equal(new GamepadButtonBinding(GamepadButton.A), restored.BindingsOf("jump")[1]);
        Assert.Equal(defaults.BindingsOf("x"), restored.BindingsOf("x"));
        Assert.Equal(defaults.BindingsOf("y"), restored.BindingsOf("y"));
        Assert.Equal(defaults.Axis2dOf("move"), restored.Axis2dOf("move"));
        restored.Load(defaults.Export());
        Assert.Equal(defaults.BindingsOf("jump"), restored.BindingsOf("jump"));
    }
}
