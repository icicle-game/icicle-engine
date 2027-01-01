using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.ThemeEditor;
using Icicle.Editor.Themes;
using Icicle.UI;
using Icicle.UI.Tokens;
using Xunit;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Editor.Tests;

public sealed class ThemeEditorAndGalleryTests
{
    private static BuildContext CreateBuildContext(ThemeDefinition theme, IUiBuildContext? ui = null) =>
        new(
            DesignTokens.Resolve(theme),
            MessageCatalog.EnUs,
            id => new UiTooltip(id),
            Ui: ui);

    private static UiPointerEvent ClickEvent(string key) =>
        new(key, key, key, 0.0, 0.0, 0, InputModifier.None, 1, static () => { }, static _ => { });

    private static UiNode? FindByKey(UiNode node, string key)
    {
        if (string.Equals(node.Key, key, StringComparison.Ordinal)) return node;
        if (node.Children is null) return null;
        foreach (var child in node.Children)
        {
            var found = FindByKey(child, key);
            if (found is not null) return found;
        }
        return null;
    }

    [Fact]
    public async Task ThemeEditorEditsDraftShowsEveryContrastCheckSavesRevertsAndDiscards()
    {
        var baseTheme = UiThemes.BuiltinTheme("glacier")!;
        var active = baseTheme with { Id = "custom-sky", Name = "Custom Sky", Source = ThemeSource.User };
        var isOpen = true;
        var toasts = new List<EditorToast>();
        var ran = new List<(string Id, JsonObject? Args)>();
        ColorTokenName? pickToken = ColorTokenName.TextPrimary;
        string? nextInputId = "custom-copy";
        UiSurface? surface = null;

        ThemeEditorPanel? panel = null;
        var fields = new EditorFields(new FieldsOptions(() => panel?.Invalidate(), () => surface));
        panel = new ThemeEditorPanel(new ThemeEditorHost(
            Fields: fields,
            Theme: () => active,
            Path: () => "/tmp/custom-sky.toml",
            IsOpen: () => isOpen,
            RunAsync: (id, args) =>
            {
                ran.Add((id, args));
                if (id == "view.save-theme" && args is not null &&
                    args["id"]!.GetValue<string>() == active.Id &&
                    args["mode"] is JsonValue mv && mv.TryGetValue<string>(out var modeStr))
                {
                    var mode = modeStr == "light" ? ThemeMode.Light : ThemeMode.Dark;
                    active = active with { Seeds = active.Seeds with { Mode = mode } };
                }
                return Task.FromResult(CommandOutcome.Success());
            },
            InputBoxAsync: _ => Task.FromResult<string?>(nextInputId),
            QuickPickAsync: spec =>
            {
                if (pickToken is { } tok && spec.Items.Any(i => i.Id == tok.ToDotPath()))
                    return Task.FromResult((true, tok));
                return Task.FromResult((false, default(ColorTokenName)));
            },
            ValidateId: id => UserThemeCodec.IsValidThemeId(id) ? null : m => m.Get("commands", "themeIdInvalid"),
            Toast: t => toasts.Add(t),
            Rebuild: () => { }));

        Assert.False(panel.Unsaved);
        var built = panel.Build(CreateBuildContext(panel.Shown()));
        var report = FindByKey(built, "report");
        Assert.NotNull(report);
        Assert.Equal(
            ColorTokenDerivation.Derive(active.Seeds).Contrast.Select(static c => $"{c.Fg.ToDotPath()}|{c.Bg.ToDotPath()}").Order(StringComparer.Ordinal),
            report.Children!.Select(static row => row.Key!).Order(StringComparer.Ordinal));

        // Toggle mode to Light -> draft becomes unsaved.
        var lightRadio = FindByKey(built, "light");
        Assert.NotNull(lightRadio?.OnClick);
        lightRadio.OnClick!(ClickEvent("light"));
        Assert.True(panel.Unsaved);
        Assert.Equal(ThemeMode.Light, panel.Shown().Seeds.Mode);

        // Check BuildBoundary memoization across two consecutive frames.
        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(panel.Shown(), ui);
            return ui.Memo("panel:theme-editor", [ctx.Tokens, ctx.Messages, panel.Version], () => panel.Build(ctx));
        }, width: 340, height: 600);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);
        tree.Invalidate();
        tree.Build();
        tree.Layout();
        tree.Invalidate();
        tree.Build();
        tree.Layout();

        // Add an override via QuickPick.
        var addBtn = FindByKey(panel.Build(CreateBuildContext(panel.Shown())), "add-override");
        Assert.NotNull(addBtn?.OnClick);
        addBtn.OnClick!(ClickEvent("add-override"));
        await Task.Delay(20);
        Assert.True(panel.Shown().Overrides.ContainsKey(ColorTokenName.TextPrimary));

        // Save emits view.save-theme with canonical seeds and clears draft.
        var saveBtn = FindByKey(panel.Build(CreateBuildContext(panel.Shown())), "save");
        saveBtn!.OnClick!(ClickEvent("save"));
        await Task.Delay(20);
        Assert.Contains(ran, r => r.Id == "view.save-theme" && r.Args?["id"]?.GetValue<string>() == "custom-sky");
        Assert.False(panel.Unsaved);

        // Save-as writes under new id and activates it.
        var saveAsBtn = FindByKey(panel.Build(CreateBuildContext(panel.Shown())), "save-as");
        saveAsBtn!.OnClick!(ClickEvent("save-as"));
        await Task.Delay(20);
        Assert.Contains(ran, r => r.Id == "view.save-theme" && r.Args?["id"]?.GetValue<string>() == "custom-copy");
        Assert.Contains(ran, r => r.Id == "view.theme" && r.Args?["theme"]?.GetValue<string>() == "custom-copy");

        // Closing panel while unsaved drops draft and emits an info toast.
        var darkRadio = FindByKey(panel.Build(CreateBuildContext(panel.Shown())), "dark");
        darkRadio!.OnClick!(ClickEvent("dark"));
        Assert.True(panel.Unsaved);
        isOpen = false;
        panel.Frame(default);
        Assert.False(panel.Unsaved);
        Assert.Single(toasts);
        Assert.Equal(ToastKind.Info, toasts[0].Kind);
        Assert.Contains("Custom Sky", toasts[0].Text(MessageCatalog.EnUs));

        // Delete button opens confirmation modal; confirming calls view.delete-theme.
        isOpen = true;
        var delBtn = FindByKey(panel.Build(CreateBuildContext(panel.Shown())), "delete");
        delBtn!.OnClick!(ClickEvent("delete"));
        var withModal = panel.Build(CreateBuildContext(panel.Shown()));
        var confirmBtn = FindByKey(withModal, "confirm");
        Assert.NotNull(confirmBtn?.OnClick);
        confirmBtn.OnClick!(ClickEvent("confirm"));
        Assert.Contains(ran, r => r.Id == "view.delete-theme" && r.Args?["id"]?.GetValue<string>() == "custom-sky");
    }

    [Fact]
    public void ThemeEditorBuiltinHidesSaveAndDeleteAndShowsNote()
    {
        var builtin = UiThemes.BuiltinTheme("glacier")!;
        var fields = new EditorFields(new FieldsOptions(() => { }, () => null));
        var panel = new ThemeEditorPanel(new ThemeEditorHost(
            Fields: fields,
            Theme: () => builtin,
            Path: () => null,
            IsOpen: () => true,
            RunAsync: (_, _) => Task.FromResult(CommandOutcome.Success()),
            InputBoxAsync: _ => Task.FromResult<string?>(null),
            QuickPickAsync: _ => Task.FromResult((false, default(ColorTokenName))),
            ValidateId: _ => null,
            Toast: _ => { },
            Rebuild: () => { }));

        var root = panel.Build(CreateBuildContext(builtin));
        Assert.NotNull(FindByKey(root, "builtin-note"));
        Assert.Null(FindByKey(root, "save"));
        Assert.Null(FindByKey(root, "delete"));
        Assert.NotNull(FindByKey(root, "save-as"));
    }

    [Fact]
    public void FieldGalleryRendersTheSameFieldsInEveryLookAndStaysCleanAcrossMemoFrames()
    {
        UiSurface? surface = null;
        FieldGalleryPanel? gallery = null;
        var rebuilds = 0;
        var fields = new EditorFields(new FieldsOptions(() =>
        {
            gallery?.Invalidate();
            rebuilds++;
        }, () => surface));
        gallery = new FieldGalleryPanel(fields, () => rebuilds++);

        var theme = UiThemes.BuiltinTheme("glacier")!;
        var tree = new UiTree(ui =>
        {
            var ctx = CreateBuildContext(theme, ui);
            return ui.Memo("panel:field-gallery", [ctx.Tokens, ctx.Messages, gallery.Version], () => gallery.Build(ctx));
        }, width: 1024, height: 768);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        tree.Invalidate();
        tree.Build();
        tree.Layout();
        tree.Invalidate();
        tree.Build();
        tree.Layout();

        var root = gallery.Build(CreateBuildContext(theme));
        Assert.Equal("field-gallery", root.Key);
        var lookKeys = root.Children!.Select(static c => c.Key ?? string.Empty).ToArray();
        Assert.Equal(["normal", "hover", "focus", "modified", "disabled", "mixed"], lookKeys);
        static string[] FieldsOf(UiNode look) => [.. look.Children!.Skip(1).Select(row => row.Key![(look.Key!.Length + 1)..])]; // after the heading
        Assert.Contains("name", FieldsOf(root.Children![0]));
        Assert.All(root.Children!, look => Assert.Equal(FieldsOf(root.Children![0]), FieldsOf(look)));
    }
}
