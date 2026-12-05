using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class ControlsAndMenusTests
{
    private static BuildContext MakeCtx()
    {
        var tokens = DesignTokens.Resolve(UiThemes.BuiltinTheme("glacier")!);
        return new BuildContext(tokens, MessageCatalog.EnUs, id => new UiTooltip(id));
    }

    [Fact]
    public void ControlsBuildButtonIconButtonSwitchSegmentedBadgeDividerAndFilterBox()
    {
        var ctx = MakeCtx();
        var t = ctx.Tokens;

        var clicked = false;
        var btn = EditorControls.Button(t, new ButtonSpec("ok", "Save", _ => clicked = true, ButtonVariant.Primary, IconName.Save));
        Assert.Equal(UiRole.Button, btn.Role);
        btn.OnClick!(DummyPointer("ok"));
        Assert.True(clicked);

        // Small icon button gets hit slop to reach 20 px minimum target.
        var tiny = EditorControls.IconButton(t, new IconButtonSpec("x", IconName.Close, new UiTooltip("Close"), Size: 16));
        Assert.Equal(2.0, tiny.HitSlop);

        var switched = false;
        var sw = EditorControls.Switch(t, new ToggleSpec("sw", "Grid", false, v => switched = v));
        Assert.Equal(UiRole.Switch, sw.Role);
        sw.OnClick!(DummyPointer("sw"));
        Assert.True(switched);

        string? segVal = null;
        var seg = EditorControls.Segmented(t, new SegmentedSpec("seg", "Mode", "a",
            [new SegmentedOption("a", "A"), new SegmentedOption("b", "B")],
            v => segVal = v));
        Assert.Equal(UiRole.RadioGroup, seg.Role);
        seg.Children![1].OnClick!(DummyPointer("b"));
        Assert.Equal("b", segVal);

        var badge = EditorControls.Badge(t, "cnt", "3");
        Assert.Equal("3", badge.Text!.PlainText);

        var div = EditorControls.Divider(t, "sep", vertical: true);
        Assert.Equal(UiRole.Separator, div.Role);

        var typed = string.Empty;
        var box = EditorControls.FilterBox(ctx, new FilterBoxSpec("search", "Filter", "", v => typed = v));
        box.Children![1].TextInput!.OnChange!("hero");
        Assert.Equal("hero", typed);
    }

    [Fact]
    public void MenusStripUnregisteredCommandsEmptySubmenusAndDanglingSeparators()
    {
        var ctx = MakeCtx();
        var sel = new SelectionModel();
        var undo = new UndoStack(_ => Task.FromResult<IReadOnlyList<JsonObject>>([]), sel);
        var services = new NoopServices(sel);
        var registry = new EditorCommandRegistry(() => services, () => undo);
        var ran = false;
        registry.Register(new EditorCommand("scene.save", static _ => "Save", (_, _) =>
        {
            ran = true;
            return Task.FromResult<JsonNode?>(null);
        }));

        var host = new StubMenuHost(registry);
        var menus = new Menus.Menus(host);
        Assert.Null(menus.Popup);

        var entries = MainMenu.Build(create: [], languages: [], layouts: []);
        menus.Open(new MenuSpec(entries, "shell/header/main-menu", Keyboard: true, Path: ["file"]));
        Assert.Equal("menu", menus.Popup);

        var nodes = menus.Nodes(ctx);
        Assert.Equal(2, nodes.Count);
        var fileMenu = nodes[1];
        // Only "scene.save" is registered in File; empty recent-projects submenu and dangling separators removed.
        var onlyItem = Assert.Single(fileMenu.Children!);
        Assert.Equal("scene.save", onlyItem.Key);
        Assert.Equal("Ctrl+S", onlyItem.Children!.First(c => c.Key == "keys").Text!.PlainText);

        onlyItem.OnClick!(DummyPointer("scene.save"));
        Assert.True(ran);
        Assert.Null(menus.Popup);

        Assert.Throws<InvalidOperationException>(() =>
            menus.Open(new MenuSpec(entries, "anchor", Keyboard: true, Path: ["missing"])));
    }

    [Fact]
    public void OverlaysModalRespectsDismissableAndEscape()
    {
        var ctx = MakeCtx();
        var cancels = 0;
        var confirms = 0;
        var m = Overlays.Modal(ctx.Tokens, new ModalSpec("dlg", "Confirm", () => cancels++, Dismissable: false, [], () => confirms++));
        Assert.True(m.Portal!.Modal);
        m.OnClick!(DummyPointer("dlg"));
        Assert.Equal(0, cancels);
        m.Portal.OnDismiss!(UiDismissReason.Escape);
        Assert.Equal(1, cancels);
        m.Children![0].OnKeyDown!(new UiKeyEvent("dialog", "Enter", "Enter", InputModifier.None, false, "Enter", () => { }));
        Assert.Equal(1, confirms);
    }

    [Fact]
    public void EditorListSupportsSelectionDoubleClickAndInlineRename()
    {
        var ctx = MakeCtx();
        var rows = new[] { "a", "b", "c" };
        var sel = SelectionOps.Of(["a"]);
        string? activated = null;
        string? renamedTo = null;
        var list = new EditorList<string>(new EditorListOptions<string>(
            Panel: "hierarchy",
            Key: "h-list",
            Rows: () => rows,
            Get: () => sel,
            Set: next => sel = next,
            Surface: () => null,
            Rebuild: () => { },
            RequestFrame: () => { },
            Comparer: StringComparer.Ordinal,
            Activate: id => activated = id,
            Rename: new InlineRenameSpec<string>(_ => "Rename", id => id, (_, name) => renamedTo = name)));

        var rowB = list.Row("b", new UiNode { Key = "b", Role = UiRole.ListItem });
        rowB.OnPointerDown!(DummyPointer("b"));
        rowB.OnClick!(DummyPointer("b", clickCount: 2));
        Assert.Equal("b", sel.Active);
        Assert.Equal("b", activated);

        list.StartRename("b");
        var renameNode = list.RenameBox(ctx, "b");
        Assert.NotNull(renameNode);
        renameNode!.TextInput!.OnChange!("boss");
        renameNode.TextInput.OnSubmit!("boss");
        Assert.Equal("boss", renamedTo);
    }

    private static UiPointerEvent DummyPointer(string id, int clickCount = 1) =>
        new(id, id, id, 0, 0, 0, InputModifier.None, clickCount, () => { }, _ => { });

    private sealed class StubMenuHost(EditorCommandRegistry registry) : IMenuHost
    {
        public EditorCommandRegistry Registry { get; } = registry;
        public ImmutableArray<string> KeysOf(EditorCommand command) => command.Keys;
        public void Rebuild() { }
        public void Focus(string id) { }
        public string? Pick(double x, double y) => null;
        public double Now() => 0.0;
        public void Fade(string id, bool open) { }
    }

    private sealed class NoopServices(ISelectionStore sel) : IEditorServices
    {
        public ISelectionStore Selection { get; } = sel;
        public string World => "main";
        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) => Task.FromResult<JsonNode?>(null);
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec) => Task.FromResult((false, default(T)));
        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);
        public void Status(Func<MessageCatalog, string> receipt) { }
        public void Toast(EditorToast toast) { }
    }
}
