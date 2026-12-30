using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

/// <summary>A Host Input event has one JSON form.</summary>
public sealed class HostInputCodecTests
{
    private static HostInputEvent Read(string json) => HostInputCodec.Decode(new JsonFields(JsonNode.Parse(json)!.AsObject(), path: "events[0]"));

    public static TheoryData<HostInputEvent> EveryKindInEveryPhase()
    {
        const InputModifier held = InputModifier.Shift | InputModifier.Meta;
        var data = new TheoryData<HostInputEvent>
        {
            new WheelInputEvent("game", 1.5, 2.25, -3, 120, held),
            new TextInputEvent("game", "日本 \"é\""),
            new DropInputEvent("game", 4, 5, ["a b.png", "/c.glb"]),
            new FocusInputEvent("game", true),
            new FocusInputEvent("game", false, Background: true),
            new GamepadInputEvent("game", 3, true, GamepadButton.A | GamepadButton.DpadLeft, [0.1f, -1, 1, 0.3f, 0, 0.7f]),
            new GamepadInputEvent("game", 3, false, GamepadButton.None, new float[6]),
            new PointerInputEvent("game", PointerPhase.Move, 1, 1, 2, -1, 0, Dx: 3.5, Dy: -4),
        };
        foreach (var phase in Enum.GetValues<PointerPhase>()) data.Add(new PointerInputEvent("game", phase, 7, 0.5, -2, 2, 3, held));
        foreach (var phase in Enum.GetValues<KeyPhase>()) data.Add(new KeyInputEvent("game", phase, "KeyA", "ä", Repeat: phase == KeyPhase.Down, held));
        foreach (var phase in Enum.GetValues<ImePhase>()) data.Add(new ImeInputEvent("game", phase, "ni", phase == ImePhase.Update ? 2 : null));
        foreach (var phase in Enum.GetValues<TouchPhase>()) data.Add(new TouchInputEvent("game", phase, 9, 12.5, 6));
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryKindInEveryPhase))]
    public void EveryEventComesBackAsItWasWritten(HostInputEvent sent)
    {
        var script = new RunScript(RunScript.CurrentFormat, [new RunScriptStep(0, "input.send", new JsonObject { ["events"] = new JsonArray(HostInputCodec.Encode(sent)) })]);
        var written = RunScriptCodec.Read(RunScriptCodec.Emit(script)).Steps[0].Params!["events"]![0]!.AsObject();
        var back = HostInputCodec.Decode(new JsonFields(written, path: "events[0]"));
        switch (sent, back)
        {
            // Records compare their lists by reference.
            case (DropInputEvent drop, DropInputEvent read):
                Assert.Equal(drop.Paths, read.Paths);
                Assert.Equal(drop, read with { Paths = drop.Paths });
                break;
            case (GamepadInputEvent pad, GamepadInputEvent read):
                Assert.Equal(pad.Axes, read.Axes);
                Assert.Equal(pad, read with { Axes = pad.Axes });
                break;
            default:
                Assert.Equal(sent, back);
                break;
        }
    }

    [Fact]
    public void AFieldThatIsLeftOutTakesItsDefault()
    {
        Assert.Equal(
            new PointerInputEvent("main", PointerPhase.Move, 0, 1, 2, -1, 0), Read("""{"kind":"pointer","phase":"move","x":1,"y":2}"""));
        Assert.Equal(
            new PointerInputEvent("main", PointerPhase.Up, 0, 1, 2, 0, 0), Read("""{"kind":"pointer","phase":"up","x":1,"y":2}"""));
        foreach (var (button, held) in new[] { (0, 1), (1, 4), (2, 2), (3, 8), (4, 16) })
        {
            Assert.Equal(
                new PointerInputEvent("main", PointerPhase.Down, 0, 1, 2, button, held),
                Read($$"""{"kind":"pointer","phase":"down","x":1,"y":2,"button":{{button}}}"""));
        }
        Assert.Equal(new WheelInputEvent("main", 1, 2, 0, 0), Read("""{"kind":"wheel","x":1,"y":2}"""));
        Assert.Equal(new KeyInputEvent("main", KeyPhase.Down, "ArrowUp", "ArrowUp"), Read("""{"kind":"key","key":"ArrowUp"}"""));
        Assert.Equal(new KeyInputEvent("main", KeyPhase.Down, "", "a"), Read("""{"kind":"key","key":"a"}"""));
        Assert.Equal(new KeyInputEvent("main", KeyPhase.Up, "KeyA", ""), Read("""{"kind":"key","code":"KeyA","down":false}"""));
        Assert.Equal(new TouchInputEvent("main", TouchPhase.End, 0, 1, 2), Read("""{"kind":"touch","phase":"end","x":1,"y":2}"""));
        Assert.Equal(new ImeInputEvent("main", ImePhase.Start, ""), Read("""{"kind":"ime","phase":"start","text":""}"""));
        var pad = Assert.IsType<GamepadInputEvent>(Read("""{"kind":"gamepad","axes":[0.5]}"""));
        Assert.Equal((0, true, GamepadButton.None), (pad.GamepadId, pad.Connected, pad.Buttons));
        Assert.Equal([0.5f, 0, 0, 0, 0, 0], pad.Axes);
    }

    [Theory]
    [InlineData("9", InputModifier.Shift | InputModifier.Meta)]
    [InlineData("""["shift","meta"]""", InputModifier.Shift | InputModifier.Meta)]
    [InlineData("""["Ctrl","alt"]""", InputModifier.Control | InputModifier.Alt)]
    [InlineData("[]", InputModifier.None)]
    public void ModifiersAreBitsOrNames(string modifiers, InputModifier held) =>
        Assert.Equal(held, Assert.IsType<KeyInputEvent>(Read($$"""{"kind":"key","code":"KeyA","modifiers":{{modifiers}}}""")).Modifiers);

    [Theory]
    [InlineData("""{"code":"KeyA"}""", "kind")]
    [InlineData("""{"kind":"keys","code":"KeyA"}""", "kind")]
    [InlineData("""{"kind":"key"}""", "code")]
    [InlineData("""{"kind":"key","code":"KeyA","phase":"hold"}""", "phase")]
    [InlineData("""{"kind":"key","code":"KeyA","phase":"up","down":true}""", "down")]
    [InlineData("""{"kind":"key","code":"KeyA","repeat":"yes"}""", "repeat")]
    [InlineData("""{"kind":"key","code":"KeyA","modifiers":["hyper"]}""", "modifiers")]
    [InlineData("""{"kind":"key","code":"KeyA","modifiers":16}""", "modifiers")]
    [InlineData("""{"kind":"key","code":"KeyA","modifiers":"shift"}""", "modifiers")]
    [InlineData("""{"kind":"pointer","x":1,"y":2}""", "phase")]
    [InlineData("""{"kind":"pointer","phase":"moved","x":1,"y":2}""", "phase")]
    [InlineData("""{"kind":"pointer","phase":"1","x":1,"y":2}""", "phase")]
    [InlineData("""{"kind":"pointer","phase":"down","y":2}""", "x")]
    [InlineData("""{"kind":"pointer","phase":"down","x":1}""", "y")]
    [InlineData("""{"kind":"pointer","phase":"down","x":1,"y":2,"button":1.5}""", "button")]
    [InlineData("""{"kind":"wheel","y":2}""", "x")]
    [InlineData("""{"kind":"touch","phase":"ended","x":1,"y":2}""", "phase")]
    [InlineData("""{"kind":"touch","phase":"end","x":1}""", "y")]
    [InlineData("""{"kind":"ime","phase":"finish","text":"a"}""", "phase")]
    [InlineData("""{"kind":"ime","phase":"commit"}""", "text")]
    [InlineData("""{"kind":"text"}""", "text")]
    [InlineData("""{"kind":"drop","x":1,"y":2}""", "paths")]
    [InlineData("""{"kind":"drop","x":1,"y":2,"paths":["a",1]}""", "paths[1]")]
    [InlineData("""{"kind":"focus"}""", "focused")]
    [InlineData("""{"kind":"gamepad","axes":["left"]}""", "axes[0]")]
    public void AnEventThatIsNotClearIsRefused(string json, string field)
    {
        var error = Assert.Throws<IcicleError>(() => Read(json));
        Assert.Equal((IcicleErrorCodes.InvalidParams, $"events[0].{field}"), (error.Code, error.Path));
    }

    [Theory]
    [InlineData("""{"kind":"key","code":"KeyA","ctrlKey":true}""", "ctrlKey", "is not a field of a key event, which has kind, window, phase, down, code, key, repeat, modifiers")]
    [InlineData("""{"kind":"wheel","x":1,"y":2,"deltaY":120}""", "deltaY", "is not a field of a wheel event, which has kind, window, x, y, dx, dy, modifiers")]
    [InlineData("""{"kind":"text","text":"a","phase":"down"}""", "phase", "is not a field of a text event, which has kind, window, text")]
    public void AFieldThatNoSuchEventHasIsRefusedWithTheOnesItHas(string json, string field, string why)
    {
        var error = Assert.Throws<IcicleError>(() => Read(json));
        Assert.Equal((IcicleErrorCodes.InvalidParams, $"events[0].{field}"), (error.Code, error.Path));
        Assert.Contains(why, error.Message);
    }
}
