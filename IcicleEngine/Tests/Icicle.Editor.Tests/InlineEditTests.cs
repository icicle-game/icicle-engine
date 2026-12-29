using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.Inspector;
using Icicle.Editor.Selection;
using Icicle.UI;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Tests;

/// <summary>Text, colour, number, name and rename fields, typed into with input events against a real App.</summary>
public sealed class InlineEditTests
{
    private static readonly ComponentDefinition Card = ComponentDefinition.Define("test.Card", ComponentSchema.Create(
        ("title", FieldSchema.FixedString(32).Default("ace")),
        ("tint", FieldSchema.Vec4f.Color("srgb").Default(new[] { 1f, 0f, 0f, 1f })),
        ("count", FieldSchema.I32.Default(5))));

    public static TheoryData<string> Fields => ["text", "colour", "number", "name", "rename"];

    /// <summary>The Hierarchy and the Inspector with <c>hero</c> selected; <c>other</c> holds the same Component.</summary>
    private sealed class Rig(string kind) : IAsyncDisposable
    {
        private readonly List<string> _reverted = [];

        public RealAppRig App { get; } = new(new PluginDefinition("test.card", register: [Card]));
        public IReadOnlyList<string> Reverted => _reverted;

        public string Typed => kind switch
        {
            "colour" => "#00ff00ff",
            "number" => "42",
            _ => "queen",
        };

        public string Bad => kind == "colour" ? "#zz" : "4 +";

        public static async Task<Rig> StartAsync(string kind)
        {
            var rig = new Rig(kind);
            var app = rig.App;
            var fields = new EditorFields(new FieldsOptions(() => rig._inspector?.Invalidate(), () => app.Surface, Reverted: rig._reverted.Add));
            rig._inspector = new InspectorPanel(new InspectorPanelOptions(
                app.Main, new AssetCatalogue(app.Main), () => app.Play.Shown, () => app.Selection.Current, () => null,
                fields, app.Menus, () => app.Surface, () => { }, () => app.Now));
            var hierarchy = new HierarchyPanel(new HierarchyPanelOptions(
                app.Selection, app.Main, app.Play.Game, () => app.Play.Shown, () => app.Surface, app.Menus,
                () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))), () => { }, () => { }, app.Services.Toast));
            await app.StartAsync(static world =>
            {
                world.Spawn(CoreComponents.SceneId.Init("hero"), Card.Init());
                world.Spawn(CoreComponents.SceneId.Init("other"), Card.Init());
            });
            app.Show((PanelIds.Hierarchy, hierarchy), (PanelIds.Inspector, rig._inspector));
            app.Selection.Set(["hero"], "hero");
            await app.UntilAsync(() => rig.Find("inspector-head/name") is not null && rig.Find("test.Card/count") is not null);
            await app.SettleAsync();
            return rig;
        }

        private InspectorPanel? _inspector;

        private LaidOutUiNode? Find(string path) =>
            App.Tree.PaintList.FirstOrDefault(n => n.Id.EndsWith("/" + path, StringComparison.Ordinal));

        private string Path => kind switch
        {
            "text" => "test.Card/title/control/input",
            "colour" => "test.Card/tint/control/color/text",
            "number" => "test.Card/count/control/test.Card/count",
            "name" => "inspector-head/name",
            _ => "hierarchy-tree-rename",
        };

        /// <summary>Opens the field for editing and types <paramref name="text"/> over what it holds.</summary>
        public async Task TypeAsync(string text)
        {
            if (kind == "rename") Assert.True((await App.Registry.RunAsync("entity.rename", interactive: true)).Ok);
            else App.Click(Find(Path)!.Id);
            await App.SettleAsync();
            Assert.NotNull(Find(Path)!.Node.TextInput);
            App.Key("a", InputModifier.Control);
            App.Type(text);
            await App.SettleAsync();
            Assert.Equal(text, Shown);
        }

        /// <summary>What the field shows, open for editing or not.</summary>
        public string? Shown
        {
            get
            {
                if (Find(Path) is not { } at) return App.Selection.Current.Active;
                return at.Node.TextInput is null ? at.Node.Children![^1].Text!.PlainText : App.Surface!.DisplayTextFor(at);
            }
        }

        /// <summary>The value of the field in the App's World.</summary>
        public async Task<string> WrittenAsync(string entity = "hero", string app = "main")
        {
            var world = App.World(app);
            if (kind is "name" or "rename")
            {
                var ids = world.Roots().Select(e => world.GetObject<string>(e, CoreComponents.SceneId)).ToList();
                return entity == "other" ? ids.Single(static id => id == "other")! : ids.Single(static id => id != "other")!;
            }
            var read = (JsonObject)(await (app == "main" ? App.Main : App.Play.Game).CallAsync("world.get_components", new JsonObject
            {
                ["entity"] = entity,
                ["components"] = new JsonArray(Card.Id),
            }))!;
            var card = read["components"]![Card.Id]!;
            if (kind != "colour") return card[kind == "text" ? "title" : "count"]!.ToString();
            var tint = card["tint"]!.AsArray().Select(static v => v!.GetValue<double>()).ToArray();
            return ColorMath.ColorText(new UiColor(tint[0], tint[1], tint[2], tint[3]));
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task EnterCommitsWhatWasTyped(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        await rig.TypeAsync(rig.Typed);
        rig.App.Key("Enter");
        await rig.App.SettleAsync();
        Assert.Equal(rig.Typed, await rig.WrittenAsync());
        Assert.Equal(rig.Typed, rig.Shown);
        Assert.Equal(1, rig.App.Undo.Depth);
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task TabCommitsWhatWasTyped(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        await rig.TypeAsync(rig.Typed);
        rig.App.Key("Tab");
        await rig.App.SettleAsync();
        Assert.Equal(rig.Typed, await rig.WrittenAsync());
        Assert.Equal(rig.Typed, rig.Shown);
        Assert.Equal(1, rig.App.Undo.Depth);
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task AClickElsewhereCommitsWhatWasTyped(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        await rig.TypeAsync(rig.Typed);
        rig.App.Click("elsewhere");
        await rig.App.SettleAsync();
        Assert.Equal(rig.Typed, await rig.WrittenAsync());
        Assert.Equal(rig.Typed, rig.Shown);
        Assert.Equal(1, rig.App.Undo.Depth);
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task EscapeShowsTheRealValueAgain(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        var (written, shown) = (await rig.WrittenAsync(), rig.Shown);
        await rig.TypeAsync(rig.Typed);
        rig.App.Key("Escape");
        await rig.App.SettleAsync();
        rig.App.Click("elsewhere");
        await rig.App.SettleAsync();
        Assert.Equal(written, await rig.WrittenAsync());
        Assert.Equal(shown, rig.Shown);
        Assert.Empty(rig.Reverted);
        Assert.False(rig.App.Undo.CanUndo);
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task LeavingWithoutAChangeWritesNothing(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        await rig.TypeAsync(await rig.WrittenAsync());
        rig.App.Key("Tab");
        await rig.App.SettleAsync();
        Assert.False(rig.App.Undo.CanUndo);
    }

    [Theory]
    [InlineData("colour")]
    [InlineData("number")]
    public async Task ABadValueStaysUnderEnterAndIsRevertedOnLeaving(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        var (written, shown) = (await rig.WrittenAsync(), rig.Shown);
        await rig.TypeAsync(rig.Bad);
        rig.App.Key("Enter");
        await rig.App.SettleAsync();
        Assert.Equal(rig.Bad, rig.Shown);
        Assert.Empty(rig.Reverted);

        rig.App.Key("Tab");
        await rig.App.SettleAsync();
        Assert.Equal(written, await rig.WrittenAsync());
        Assert.Equal(shown, rig.Shown);
        Assert.Single(rig.Reverted);
        Assert.False(rig.App.Undo.CanUndo);
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task AValueTheAppRefusesShowsTheRealOneAgain(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        var (written, shown) = (await rig.WrittenAsync(), rig.Shown);
        await rig.TypeAsync(rig.Typed);
        rig.App.Refused = "world.apply";
        rig.App.Key("Tab");
        await rig.App.SettleAsync();
        Assert.Equal(written, await rig.WrittenAsync());
        Assert.Equal(shown, rig.Shown);
        Assert.Single(rig.App.Toasts);
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task SelectingAnotherEntityCommitsToTheOneTheTextWasTypedFor(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        var other = await rig.WrittenAsync("other");
        await rig.TypeAsync(rig.Typed);
        rig.App.Selection.Set(["other"], "other");
        await rig.App.SettleAsync();
        Assert.Equal(rig.Typed, await rig.WrittenAsync("hero"));
        Assert.Equal(other, await rig.WrittenAsync("other"));
        Assert.Equal(1, rig.App.Undo.Depth);
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task WhatIsTypedWhilePlayStartsGoesToTheScene(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        var played = await rig.WrittenAsync(app: "play");
        await rig.TypeAsync(rig.Typed);
        await rig.App.PlayAsync();
        Assert.Equal(rig.Typed, await rig.WrittenAsync());
        Assert.Equal(played, await rig.WrittenAsync(app: "play"));
        Assert.Equal(1, rig.App.Undo.Depth);
        Assert.Empty(rig.App.Toasts);
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task WhatIsTypedForThePlayAppNeverReachesTheScene(string field)
    {
        await using var rig = await Rig.StartAsync(field);
        var scene = await rig.WrittenAsync();
        await rig.App.PlayAsync();
        await rig.TypeAsync(rig.Typed);
        await rig.App.PlayAsync();
        Assert.Equal(scene, await rig.WrittenAsync());
        Assert.Equal(rig.Typed, await rig.WrittenAsync(app: "play"));
        Assert.False(rig.App.Undo.CanUndo);
    }

    [Fact]
    public async Task TypingInTheFilterGoesOnWhilePlayStartsAndEnds()
    {
        await using var rig = await Rig.StartAsync("name");
        await rig.App.RunAsync("hierarchy.filter");
        await rig.App.SettleAsync();
        rig.App.Type("h");
        await rig.App.PlayAsync();
        rig.App.Type("e");
        await rig.App.PlayAsync();
        rig.App.Type("r");
        await rig.App.SettleAsync();
        Assert.Equal("her", rig.App.Tree.FindKey("hierarchy-filter")!.Node.TextInput!.Value);
    }

    [Fact]
    public async Task ArrowsStepAnIntegerWithoutAStepByOne()
    {
        await using var rig = await Rig.StartAsync("number");
        rig.App.Click("elsewhere");
        rig.App.Surface!.Focus(rig.App.Tree.PaintList.First(static n => n.Id.EndsWith("/test.Card/count/control/test.Card/count", StringComparison.Ordinal)).Id);
        rig.App.Key("ArrowUp");
        await rig.App.SettleAsync();
        Assert.Equal("6", await rig.WrittenAsync());
        rig.App.Key("ArrowUp", InputModifier.Shift);
        await rig.App.SettleAsync();
        Assert.Equal("16", await rig.WrittenAsync());
        rig.App.Key("ArrowDown", InputModifier.Control);
        await rig.App.SettleAsync();
        Assert.Equal("15", await rig.WrittenAsync());
    }
}
