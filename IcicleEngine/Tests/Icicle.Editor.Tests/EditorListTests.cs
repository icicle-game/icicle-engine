using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Console;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>An <see cref="EditorList{T}"/> of the numbers 0 to 99, driven with keys through a <see cref="UiSurface"/>.</summary>
public sealed class EditorListTests
{
    private sealed class Rig
    {
        private readonly UiTree _tree;
        public UiSurface Surface { get; }
        public EditorList<int> List { get; }
        public Selection<int> Selection { get; private set; } = SelectionOps.Of([0]);

        /// <summary>Ten rows high; a grid has four columns.</summary>
        public Rig(bool grid)
        {
            UiSurface? surface = null;
            List = new EditorList<int>(new EditorListOptions<int>(
                Panel: "numbers",
                Key: "list",
                Rows: static () => [.. Enumerable.Range(0, 100)],
                Get: () => Selection,
                Set: next => Selection = next,
                Surface: () => surface,
                Rebuild: static () => { },
                RequestFrame: static () => { }));
            UiNode Item(int i) => List.Row(i, new UiNode { Key = $"n{i}", Role = grid ? UiRole.GridCell : UiRole.ListItem, Name = $"n{i}" });
            var style = new UiStyle { Width = 230, Height = 200 };
            _tree = new UiTree(_ => List.Node(grid
                ? UiTree.VirtualGrid("list", 100, cellWidth: 50, cellHeight: 10, Item, gap: 10, style: style)
                : UiTree.VirtualList("list", 100, rowHeight: 20, Item, style: style)), 230, 200);
            surface = Surface = new UiSurface(_tree);
            Frame();
            List.Go(0);
            Frame();
        }

        public void Frame()
        {
            for (var i = 0; i < 2; i++)
            {
                _tree.Invalidate();
                _tree.Build();
                _tree.Layout();
                Surface.Update();
                List.Frame();
            }
        }

        public void Press(string chord)
        {
            var modifiers = InputModifier.None;
            if (chord.Contains("Ctrl+", StringComparison.Ordinal)) modifiers |= InputModifier.Control;
            if (chord.Contains("Shift+", StringComparison.Ordinal)) modifiers |= InputModifier.Shift;
            var key = chord[(chord.LastIndexOf('+') + 1)..];
            if (key == "Space") key = " ";
            Surface.Dispatch(new KeyInputEvent("main", KeyPhase.Down, key, key, Modifiers: modifiers));
            Frame();
        }

        public int Focused => int.Parse(Surface.State.FocusedId!["list/n".Length..], System.Globalization.CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(false, "ArrowDown", 1, "1")]
    [InlineData(false, "ArrowDown ArrowDown ArrowUp", 1, "1")]
    [InlineData(false, "ArrowUp", 0, "0")]
    [InlineData(false, "ArrowDown Shift+ArrowDown Shift+ArrowDown", 3, "1 2 3")]
    [InlineData(false, "Ctrl+ArrowDown Ctrl+ArrowDown", 2, "0")]
    [InlineData(false, "Ctrl+ArrowDown Ctrl+ArrowDown Ctrl+Space", 2, "0 2")]
    [InlineData(false, "Ctrl+ArrowDown Space", 1, "1")]
    [InlineData(false, "PageDown", 9, "9")]
    [InlineData(false, "PageDown PageDown PageUp", 9, "9")]
    [InlineData(false, "End", 99, "99")]
    [InlineData(false, "End ArrowDown", 99, "99")]
    [InlineData(false, "End Home", 0, "0")]
    [InlineData(false, "ArrowRight", 0, "0")]
    [InlineData(true, "ArrowRight ArrowRight ArrowLeft", 1, "1")]
    [InlineData(true, "ArrowDown", 4, "4")]
    [InlineData(true, "ArrowRight Shift+ArrowDown", 5, "1 2 3 4 5")]
    [InlineData(true, "Ctrl+ArrowDown Ctrl+Space", 4, "0 4")]
    [InlineData(true, "ArrowRight PageDown", 37, "37")]
    [InlineData(true, "End", 99, "99")]
    public void KeysMoveTheFocusAndTheSelectionWithIt(bool grid, string keys, int focused, string selected)
    {
        var rig = new Rig(grid);
        foreach (var chord in keys.Split(' ')) rig.Press(chord);
        Assert.Equal(focused, rig.Focused);
        Assert.Equal(selected, string.Join(' ', rig.Selection.Ids));
    }

    /// <summary>
    /// A Panel of 301 rows from "apple" to "zebra", and the names of the rows it has selected.
    /// </summary>
    private static async Task<(RealAppRig Rig, Func<string> Selected)> ShowPanelAsync(string owner)
    {
        string[] names = ["apple", .. Enumerable.Range(0, 299).Select(static i => $"middle-{i:000}"), "zebra"];
        var files = MemoryAssetSource.FromText("test.files", names.ToDictionary(static n => $"{n}.anim", static _ => "duration = 1.0\n"));
        var rig = new RealAppRig(AnimationPlugin.Instance, new PluginDefinition("test.files", register: [files]));
        var others = rig.Canned;
        rig.Canned = (method, given) => method == "log.read"
            ? new JsonObject
            {
                ["cursor"] = names.Length,
                ["records"] = new JsonArray([.. names
                    .Skip(given?["since"]?.GetValue<int>() ?? 0)
                    .Select(static n => new JsonObject { ["frame"] = 1, ["level"] = "info", ["source"] = "test", ["msg"] = $"{n} logged\nmore" })]),
            }
            : others(method, given);
        await rig.StartAsync(world =>
        {
            foreach (var name in names) world.Spawn(CoreComponents.SceneId.Init(name), CoreComponents.Transform.Init());
        });
        switch (owner)
        {
            case "hierarchy":
                rig.Selection.RegisterCommands(rig.Registry, () => Task.FromResult<IReadOnlyList<string>>(names));
                rig.Show((PanelIds.Hierarchy, new HierarchyPanel(new HierarchyPanelOptions(
                    rig.Selection, rig.Main, rig.Play.Shown, () => rig.Main, () => rig.Surface, rig.Menus,
                    static () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))), static () => { }, static () => { }, rig.Services.Toast))));
                await rig.SettleAsync();
                return (rig, () => string.Join(' ', rig.Selection.Current.Ids));
            case "console":
                var console = new ConsolePanel(new ConsoleOptions(
                    _ => rig.Main.Cache, static () => false, () => rig.Surface, rig.Menus, static () => { }, static () => { }));
                rig.Show((PanelIds.Console, console));
                await rig.Main.Cache.PullAsync(force: true);
                console.WorldChanged(rig.Main, null);
                await rig.SettleAsync();
                return (rig, () => string.Join(' ', rig.Tree.PaintList
                    .Where(static n => n.Node is { Role: UiRole.ListItem, States.Selected: true })
                    .Select(static n => n.Node.Name!.Split(' ')[0])));
            default:
                var catalogue = new AssetCatalogue(rig.Main);
                await catalogue.PullAsync();
                var assets = new AssetsPanel(new AssetsPanelOptions(
                    rig.Main, catalogue, static () => MessageCatalog.EnUs, () => rig.Surface, rig.Menus,
                    static () => { }, static () => { }, rig.Services.Toast));
                rig.Show((PanelIds.Assets, assets));
                if (owner == "assets list") Assert.True((await rig.Registry.RunAsync("assets.toggle-view")).Ok);
                await rig.SettleAsync();
                return (rig, () => string.Join(' ', assets.Selected().Select(static p => p.Split('.')[0])));
        }
    }

    [Theory]
    [InlineData("Home", InputModifier.Control)]
    [InlineData("End", InputModifier.Control)]
    [InlineData("ArrowDown", InputModifier.Control)]
    public async Task AKeyForTheListDoesNotEndARename(string key, InputModifier modifiers)
    {
        var (rig, selected) = await ShowPanelAsync("hierarchy");
        await using var _ = rig;
        rig.Selection.Set(["middle-003"], "middle-003");
        Assert.True((await rig.Registry.RunAsync("entity.rename", interactive: true)).Ok);
        await rig.SettleAsync();
        rig.Type("pear");

        rig.Key(key, modifiers);
        await rig.SettleAsync();

        Assert.Equal("middle-003", selected());
        Assert.False(rig.Undo.CanUndo);
        rig.Key("Enter");
        await rig.SettleAsync();
        Assert.Equal("pear", selected());
    }

    [Theory]
    [InlineData("hierarchy")]
    [InlineData("assets grid")]
    [InlineData("assets list")]
    [InlineData("console")]
    public async Task TypingAFirstLetterGoesToARowThatIsNotBuiltAndSelectsIt(string owner)
    {
        var (rig, selected) = await ShowPanelAsync(owner);
        await using var _ = rig;
        LaidOutUiNode? Row(string name) => rig.Tree.PaintList.FirstOrDefault(n =>
            rig.Tree.VirtualIndexOf(n.Id) is not null && n.Node.Name!.StartsWith(name, StringComparison.Ordinal));
        if (owner == "console")
        {
            // The Console opens at its newest record.
            rig.Click(Row("zebra")!.Id);
            rig.Key("Home");
            await rig.SettleAsync();
        }

        rig.Click(Row("apple")!.Id);
        Assert.Equal("apple", selected());
        Assert.Null(Row("zebra"));

        rig.Key("z");
        await rig.SettleAsync();

        Assert.Equal(Row("zebra")!.Id, rig.Surface!.State.FocusedId);
        Assert.Equal("zebra", selected());
        var row = Row("zebra")!;
        var list = row.Parent!;
        Assert.InRange(row.Y, list.Y, list.Y + list.Height - row.Height);
    }
}
