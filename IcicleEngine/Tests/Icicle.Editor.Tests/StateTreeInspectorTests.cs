using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Inspector;
using Icicle.UI;

namespace Icicle.Editor.Tests;

public sealed partial class InspectorPanelTests
{
    private const string Guard = "Assets/Guard.statetree";
    private static readonly StateTree GuardTree = new(
    [
        new("calm"),
        new("walk", "calm", Components: new Dictionary<string, JsonObject> { ["game.CustomComp"] = new() { ["myCustomProp"] = 2 } }, Transitions: [new("rest", After: 3f)]),
        new("rest", "calm"),
        new("chase", When: [new("game.OtherComp", StateTreeOp.Less, "count", 4)]),
    ], [new("chase", On: "seen")]);

    private static async Task<Rig> StartGuardAsync()
    {
        var rig = await Rig.StartAsync(new() { [Guard] = TomlCodec.Emit(GuardTree.ToJson()) }, StateTreePlugin.Instance);
        rig.Asset = Guard;
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("state-calm") is not null);
        return rig;
    }

    private static StateTree Saved(Rig rig) => StateTree.Parse(TomlCodec.Parse(AssetId.WithoutAssetId(rig.App.Text(Guard))));

    private static StateTreeState State(Rig rig, string name) => Saved(rig).States.Single(s => s.Name == name);

    /// <summary>Clicks the <paramref name="button"/> of a list or an item, and picks the choice with this id if it asks.</summary>
    private static async Task PressAsync(Rig rig, string row, string button, string? pick = null)
    {
        rig.App.Services.OnQuickPick = spec =>
        {
            var items = ((QuickPickSpec<JsonObject>)spec).Items;
            return (true, items.SingleOrDefault(i => i.Id == pick)?.Value ?? throw new InvalidOperationException($"\"{pick}\" is not offered."));
        };
        rig.App.Click((rig.InRow(row, button) ?? throw new InvalidOperationException($"No \"{button}\" in \"{row}\".")).Id);
        await rig.App.SettleAsync();
    }

    private static async Task ShowAsync(Rig rig, string state)
    {
        rig.App.Click($"state-{state}");
        await rig.App.SettleAsync();
    }

    private static async Task TypeAsync(Rig rig, string row, string text)
    {
        rig.App.Click((rig.InRow(row, "input") ?? rig.InRow(row, row) ?? throw new InvalidOperationException($"No box in \"{row}\".")).Id);
        await rig.App.FrameAsync();
        rig.App.Key("a", InputModifier.Control);
        if (text.Length == 0) rig.App.Key("Delete");
        else rig.App.Type(text);
        rig.App.Key("Enter");
        await rig.App.SettleAsync();
    }

    [Fact]
    public void StatesAreAddedRenamedMovedAndRemovedWithWhatPointsToThem()
    {
        var tree = StateTreeEditor.Add(GuardTree, "calm", out var added);
        Assert.Equal("state1", added);
        Assert.Equal(["calm 0", "walk 1", "rest 1", "state1 1", "chase 0"], StateTreeEditor.Rows(tree).Select(static r => $"{r.State.Name} {r.Depth}"));
        Assert.Equal(["calm", "walk", "rest", "state1", "chase"], tree.States.Select(static s => s.Name));

        var renamed = StateTreeEditor.Rename(StateTreeEditor.Rename(GuardTree, "rest", "sleep"), "calm", "quiet");
        Assert.Equal("sleep", renamed.States[1].Transitions[0].To);
        Assert.Equal("quiet", renamed.States[1].Parent);
        Assert.Throws<FormatException>(() => StateTreeEditor.Rename(GuardTree, "rest", "walk"));

        var moved = StateTreeEditor.Move(GuardTree, "calm", 1);
        Assert.Equal(["chase", "calm", "walk", "rest"], moved.States.Select(static s => s.Name));
        Assert.Same(moved, StateTreeEditor.Move(moved, "calm", 1));

        var left = StateTreeEditor.Remove(GuardTree, "rest");
        Assert.Empty(left.States.Single(static s => s.Name == "walk").Transitions);
        Assert.Equal(["chase"], StateTreeEditor.Remove(GuardTree, "calm").States.Select(static s => s.Name));
        Assert.Empty(StateTreeEditor.Remove(GuardTree, "chase").Transitions);
    }

    [Fact]
    public async Task TheStatesOfATreeAreEditedAndTheEditsUndone()
    {
        await using var rig = await StartGuardAsync();
        var app = rig.App;
        await ShowAsync(rig, "walk");
        await TypeAsync(rig, $"{Guard}/name", "stroll");
        Assert.Equal(["calm", "stroll", "rest", "chase"], Saved(rig).States.Select(static s => s.Name));
        Assert.True(app.Tree.FindKey("state-stroll")!.Node.States!.Selected);

        await PressAsync(rig, "tools", "later");
        await PressAsync(rig, "tools", "add-inside");
        Assert.Equal(["calm", "rest", "stroll", "state1", "chase"], Saved(rig).States.Select(static s => s.Name));
        Assert.Equal("stroll", State(rig, "state1").Parent);
        Assert.True(app.Tree.FindKey("state-state1")!.Node.States!.Selected);

        for (var i = 0; i < 3; i++) await app.DoAsync(() => app.Undo.UndoAsync());
        Assert.Equal(GuardTree.ToJson().ToJsonString(), Saved(rig).ToJson().ToJsonString());
    }

    [Fact]
    public async Task ANameThatIsTakenIsRefusedWithTheReason()
    {
        await using var rig = await StartGuardAsync();
        await ShowAsync(rig, "walk");
        await TypeAsync(rig, $"{Guard}/name", "rest");
        Assert.Contains("two states \"rest\"", Assert.Single(rig.App.Toasts).Detail);
        Assert.Empty(rig.App.Sent("asset.write"));
        Assert.NotNull(rig.App.Tree.FindKey("state-walk"));
    }

    [Fact]
    public async Task AStateGivesComponentsWhoseFieldsAreEditedAsThoseOfAnEntity()
    {
        await using var rig = await StartGuardAsync();
        var app = rig.App;
        await ShowAsync(rig, "rest");
        await PressAsync(rig, "section-components", "add", "game.LabelComp");
        // The new one is open, with every field at its default.
        await TypeAsync(rig, $"{Guard}/states/2/components/game.LabelComp/speed", "2.5");
        Assert.Contains("[states.components.\"game.LabelComp\"]\nspeed = 2.5\n", app.Text(Guard));

        await PressAsync(rig, $"{Guard}/states/2/components/game.LabelComp", "toggle");

        // The rest of a list that the file leaves out keeps what it has by default.
        await PressAsync(rig, "section-components", "add", "game.ListComp");
        await PressAsync(rig, "game.ListComp/steps", "head");
        await TypeAsync(rig, $"{Guard}/states/2/components/game.ListComp/steps/3", "9");
        Assert.Equal("""{"steps":[0,0,0,9,0]}""", State(rig, "rest").Components["game.ListComp"].ToJsonString());

        // A state around it cannot give the same.
        await ShowAsync(rig, "calm");
        IReadOnlyList<string> offered = [];
        app.Services.OnQuickPick = spec =>
        {
            offered = [.. ((QuickPickSpec<JsonObject>)spec).Items.Select(static i => i.Id)];
            return (false, null);
        };
        app.Click(rig.InRow("section-components", "add")!.Id);
        Assert.Contains("game.OtherComp", offered);
        Assert.DoesNotContain("game.LabelComp", offered);
        Assert.DoesNotContain("icicle.StateTree", offered);

        await ShowAsync(rig, "rest");
        await PressAsync(rig, $"{Guard}/states/2/components/game.LabelComp", "remove");
        Assert.Equal(["game.ListComp"], State(rig, "rest").Components.Keys);
    }

    [Fact]
    public async Task AStateSetsFieldsWhenItIsEntered()
    {
        await using var rig = await StartGuardAsync();
        await ShowAsync(rig, "rest");
        await PressAsync(rig, "section-set", "add", "game.LabelComp.a");
        await PressAsync(rig, "section-set", "add", "game.LabelComp.speed");
        await PressAsync(rig, $"{Guard}/states/2/set/game.LabelComp/speed", "toggle");
        await TypeAsync(rig, $"{Guard}/states/2/set/game.LabelComp/speed", "7");
        Assert.Equal("""{"a":0,"speed":7}""", State(rig, "rest").Set["game.LabelComp"].ToJsonString());
        await PressAsync(rig, $"{Guard}/states/2/set/game.LabelComp/a", "remove");
        Assert.Equal("""{"speed":7}""", State(rig, "rest").Set["game.LabelComp"].ToJsonString());
        await PressAsync(rig, $"{Guard}/states/2/set/game.LabelComp/speed", "remove");
        Assert.Empty(State(rig, "rest").Set);
    }

    [Fact]
    public async Task WhyTheGameDoesNotLoadATreeIsSaidInFullAndWhatIsWrongCanBeRemoved()
    {
        await using var rig = await StartGuardAsync();
        Assert.Null(rig.App.Tree.FindKey("file-error"));
        var broken = StateTreeEditor.Change(GuardTree, "rest", static s => s with { Set = new Dictionary<string, JsonObject> { ["game.Gone"] = new() { ["speed"] = 1 } } });
        await rig.App.Main.CallAsync("asset.write", new JsonObject { ["path"] = Guard, ["json"] = broken.ToJson() });
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("file-error")?.Node.Text!.PlainText == "state \"rest\": there is no Component \"game.Gone\"");

        await ShowAsync(rig, "rest");
        await PressAsync(rig, $"{Guard}/states/2/set/game.Gone/speed", "remove");
        Assert.Empty(State(rig, "rest").Set);
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("file-error") is null);

        // In as many lines as it takes.
        await rig.App.Main.CallAsync("asset.write", new JsonObject { ["path"] = Guard, ["json"] = broken.ToJson() });
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("file-error") is not null);
        var laidOut = await LaidOutAsync(rig);
        double Height(double width) => laidOut(width).FindKey("file-error")!.Rect.Height;
        Assert.Equal(2.0 * Height(900), Height(260));
    }

    [Fact]
    public async Task ConditionsAreMadeOfComponentsAndTheirFields()
    {
        await using var rig = await StartGuardAsync();
        await ShowAsync(rig, "chase");
        var text = Assert.Single(rig.App.Tree.PaintList, static n => n.Node.Text?.PlainText.Contains("is less than") == true);
        Assert.Equal("Other Comp · Count is less than 4", text.Node.Text!.PlainText);

        await PressAsync(rig, "section-when", "add", "game.Watch");
        await PressAsync(rig, "section-when", "add", "game.Watch.target");
        await PressAsync(rig, "section-when", "add", "game.Watch.awake");
        Assert.Equal(
            ["game.OtherComp.count less 4", "game.Watch present", "game.Watch.target closer 5", "game.Watch.awake is true"],
            State(rig, "chase").When.Select(static c => c.ToString()));

        await PressAsync(rig, $"{Guard}/states/3/when/0", "toggle");
        await TypeAsync(rig, $"{Guard}/states/3/when/0/value", "6");
        await PressAsync(rig, $"{Guard}/states/3/when/0/op", "select");
        await PressAsync(rig, $"{Guard}/states/3/when/0/op", "atLeast");
        await PressAsync(rig, $"{Guard}/states/3/when/1", "remove");
        Assert.Equal(
            ["game.OtherComp.count atLeast 6", "game.Watch.target closer 5", "game.Watch.awake is true"],
            State(rig, "chase").When.Select(static c => c.ToString()));
    }

    [Fact]
    public async Task AConditionOnFlagsReadsTheirNames()
    {
        var tree = new StateTree([new("roll", When: [new("game.TrickComp", StateTreeOp.Is, "tricks", 4)])]);
        await using var rig = await Rig.StartAsync(new() { [Guard] = TomlCodec.Emit(tree.ToJson()) }, StateTreePlugin.Instance);
        rig.Asset = Guard;
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("state-roll") is not null);
        await ShowAsync(rig, "roll");
        Assert.Contains(rig.App.Tree.PaintList, static n => n.Node.Text?.PlainText == "Trick Comp · Tricks is Roll Over");

        const string condition = $"{Guard}/states/0/when/0";
        await PressAsync(rig, condition, "toggle");
        await PressAsync(rig, $"{condition}/value", "select");
        await PressAsync(rig, $"{condition}/value", "1");
        Assert.Equal("game.TrickComp.tricks is 5", State(rig, "roll").When.Single().ToString());
    }

    [Fact]
    public async Task AConditionOnAnAngleReadsInDegrees()
    {
        var tree = new StateTree([new("shine", When: [new("icicle.SpotLight", StateTreeOp.Less, "outerAngle", 0.7853982)])]);
        await using var rig = await Rig.StartAsync(new() { [Guard] = TomlCodec.Emit(tree.ToJson()) }, StateTreePlugin.Instance);
        rig.Asset = Guard;
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("state-shine") is not null);
        await ShowAsync(rig, "shine");
        Assert.Contains("Spot Light · Outer Angle is less than 45°", rig.App.Tree.PaintList.Select(static n => n.Node.Text?.PlainText));
    }

    [Fact]
    public async Task AConditionOnAnEnumReadsTheNameOfTheValue()
    {
        var tree = new StateTree([new("tune", When: [new("game.Radio", StateTreeOp.Is, "band", "farAway")])]);
        await using var rig = await Rig.StartAsync(new() { [Guard] = TomlCodec.Emit(tree.ToJson()) }, StateTreePlugin.Instance);
        rig.Asset = Guard;
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("state-tune") is not null);
        await ShowAsync(rig, "tune");
        Assert.Contains(rig.App.Tree.PaintList, static n => n.Node.Text?.PlainText == "Radio · Band is Far Away");

        const string condition = $"{Guard}/states/0/when/0";
        await PressAsync(rig, condition, "toggle");
        await PressAsync(rig, $"{condition}/value", "select");
        await PressAsync(rig, $"{condition}/value", "sfx");
        Assert.Equal("game.Radio.band is sfx", State(rig, "tune").When.Single().ToString());
        Assert.Contains(rig.App.Tree.PaintList, static n => n.Node.Text?.PlainText == "Radio · Band is SFX");
    }

    [Fact]
    public async Task AnAssetIsCalledByItsNameWhateverRefersToItsId()
    {
        const string lamp = "h111111111", gone = "h222222222";
        var tree = new StateTree([new("lit", When: [new("icicle.SceneInstance", StateTreeOp.Is, "scene", $"icicle.scene:{lamp}")])]);
        await using var rig = await Rig.StartAsync(new() { [Lamp] = $"id = \"{lamp}\"\n{LampText}", [Guard] = TomlCodec.Emit(tree.ToJson()) }, StateTreePlugin.Instance);
        rig.Asset = Guard;
        await rig.App.UntilAsync(() => rig.App.Tree.FindKey("state-lit") is not null);
        await ShowAsync(rig, "lit");
        Assert.Contains(rig.App.Tree.PaintList, static n => n.Node.Text?.PlainText.EndsWith("is lamp", StringComparison.Ordinal) == true);

        rig.Asset = null;
        foreach (var (id, scene) in new[] { ("here", lamp), ("away", gone) })
            await RealAppRig.SpawnAsync(rig.App.Main, id, new JsonObject { ["icicle.SceneInstance"] = new JsonObject { ["scene"] = $"icicle.scene:{scene}" } });
        string ShownScene() => rig.InRow("icicle.SceneInstance/scene/control/asset", "name")!.Node.Text!.PlainText;
        await rig.SelectAsync("here");
        Assert.Equal("lamp", ShownScene());
        await rig.SelectAsync("away");
        Assert.Equal("Missing Scene", ShownScene());
    }

    [Fact]
    public async Task TransitionsAreAddedOrderedAndSayWhatTheyWaitFor()
    {
        await using var rig = await StartGuardAsync();
        await ShowAsync(rig, "rest");
        await PressAsync(rig, "section-transitions", "add");
        await PressAsync(rig, "section-transitions", "add");
        var second = $"{Guard}/states/2/transitions/1";
        await PressAsync(rig, second, "toggle");
        await TypeAsync(rig, $"{second}/on", "noise");
        await TypeAsync(rig, $"{second}/after", "0");
        Assert.Equal(new StateTreeTransition("calm", On: "noise").ToString(), State(rig, "rest").Transitions[1].ToString());
        // One that waits for nothing goes at once, which the file says.
        await TypeAsync(rig, $"{second}/on", "");
        Assert.Equal((null, 0f), (State(rig, "rest").Transitions[1].On, State(rig, "rest").Transitions[1].After));
    }

    [Fact]
    public async Task ASelectedEntityShowsWhichStatesAreActiveAndWhy()
    {
        await using var rig = await StartGuardAsync();
        var app = rig.App;
        await app.PlayAsync();
        await RealAppRig.SpawnAsync(app.Game, "guard", new JsonObject
        {
            ["icicle.Transform"] = new JsonObject(),
            ["game.OtherComp"] = new JsonObject { ["count"] = 1 },
            ["icicle.StateTree"] = new JsonObject { ["tree"] = $"icicle.stateTree:{Guard}" },
        });
        rig.Asset = null;
        await rig.SelectAsync("guard");
        await app.UntilAsync(() => app.Tree.FindKey("state-tree-active")?.Node.Text!.PlainText.StartsWith("calm › walk", StringComparison.Ordinal) == true);
        Assert.Null(app.Tree.FindKey("icicle.StateTree/seconds"));

        // Who an Entity refers to is shown.
        await app.Game.CallAsync("world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["entity"] = "guard", ["components"] = new JsonObject { ["game.Watch"] = new JsonObject { ["target"] = "guard" } } }),
        });
        await app.UntilAsync(() => rig.InRow("game.Watch/target", "name")?.Node.Text!.PlainText == "guard");
        // Also one in the place of an Entity that is gone.
        await RealAppRig.SpawnAsync(app.Game, "gone", []);
        await app.Game.CallAsync("world.despawn_entity", new JsonObject { ["entity"] = "gone" });
        await RealAppRig.SpawnAsync(app.Game, "visitor", []);
        await app.UntilAsync(() => app.Game.LastIndex?.EntityOf("visitor") is not null);
        Assert.True(new Entity(app.Game.LastIndex!.EntityOf("visitor")!.Value).Generation > 0);
        await app.Game.CallAsync("world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["entity"] = "guard", ["components"] = new JsonObject { ["game.Watch"] = new JsonObject { ["target"] = "visitor" } } }),
        });
        await app.UntilAsync(() => rig.InRow("game.Watch/target", "name")?.Node.Text!.PlainText == "visitor");

        await app.Game.CallAsync("ai.send_event", new JsonObject { ["entity"] = "guard", ["event"] = "seen" });
        await app.UntilAsync(() => app.Tree.FindKey("state-tree-active")?.Node.Text!.PlainText.StartsWith("chase", StringComparison.Ordinal) == true);
        Assert.Equal("walk → chase  on seen", app.Tree.FindKey("state-tree-recent-0")!.Node.Text!.PlainText);
    }
}
