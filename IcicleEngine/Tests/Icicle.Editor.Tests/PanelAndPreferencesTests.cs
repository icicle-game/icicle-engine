using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.I18n;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Tests;

public sealed class PanelAndPreferencesTests
{
    [Fact]
    public void PanelCatalogDefinesThePanelsWithExactSpecs()
    {
        Assert.Equal("main", PanelCatalog.EditedApp);
        Assert.Equal<string>(
            [
                "hierarchy", "viewport", "game", "inspector", "assets",
                "console", "timeline", "anim-graph", "vfx-graph", "profiler", "theme-editor", "field-gallery",
            ],
            PanelCatalog.All.Select(static p => p.Id));

        var viewport = PanelCatalog.Get(PanelIds.Viewport);
        Assert.False(viewport.Closable);
        Assert.True(viewport.Bare);
        Assert.False(viewport.FollowsPlay);
        Assert.Equal((320, 200), (viewport.MinWidth, viewport.MinHeight));
        Assert.Equal(PanelHome.Center, viewport.Home);
        Assert.Equal(IconName.Viewport, viewport.Icon);

        var hierarchy = PanelCatalog.Get(PanelIds.Hierarchy);
        Assert.True(hierarchy.Closable);
        Assert.False(hierarchy.Bare);
        Assert.True(hierarchy.FollowsPlay);
        Assert.Equal((200, 160), (hierarchy.MinWidth, hierarchy.MinHeight));
        Assert.Equal(PanelHome.Left, hierarchy.Home);

        var vfx = PanelCatalog.Get(PanelIds.VfxGraph);
        Assert.Equal((480, 240), (vfx.MinWidth, vfx.MinHeight));
        Assert.Equal(IconName.Vfx, vfx.Icon);
        Assert.Equal(PanelHome.Bottom, vfx.Home);

        var themeEditor = PanelCatalog.Get(PanelIds.ThemeEditor);
        Assert.Equal((300, 240), (themeEditor.MinWidth, themeEditor.MinHeight));
        Assert.Equal(PanelHome.Right, themeEditor.Home);

        foreach (var panel in PanelCatalog.All)
        {
            Assert.True(PanelCatalog.IsKnown(panel.Id));
            Assert.False(string.IsNullOrEmpty(panel.GetTitle(MessageCatalog.EnUs)));
            Assert.False(string.IsNullOrEmpty(panel.GetTitle(MessageCatalog.ZhCn)));
        }

        Assert.False(PanelCatalog.IsKnown("nonexistent"));
        static IEnumerable<string> Which(Func<PanelSpec, bool> holds) => PanelCatalog.All.Where(holds).Select(static p => p.Id);
        Assert.Equal(["viewport"], Which(static p => !p.Closable));
        Assert.Equal(["viewport", "game"], Which(static p => p.Bare));
        Assert.Equal(["hierarchy", "inspector", "anim-graph", "profiler"], Which(static p => p.FollowsPlay));
    }

    [Fact]
    public void EditorPreferencesValidatesAppearanceAndProtectsBrokenToml()
    {
        var doc = TomlCodec.Parse("""
            [appearance]
            language = "zh-CN"
            theme = "basalt"
            density = "compact"
            uiScale = 1.5
            reduceMotion = true
            """);
        var resolved = EditorPreferences.ResolveAppearance(doc);
        Assert.Equal("zh-CN", resolved.Language);
        Assert.Equal("basalt", resolved.Theme);
        Assert.Equal(Density.Compact, resolved.Density);
        Assert.Equal(1.5, resolved.UiScale);
        Assert.True(resolved.ReduceMotion);

        var invalid = TomlCodec.Parse("""
            [appearance]
            language = "fr-FR"
            theme = "Bad Theme!"
            density = "tiny"
            uiScale = 3.0
            reduceMotion = "yes"
            """);
        Assert.Equal(EditorPreferences.DefaultAppearance, EditorPreferences.ResolveAppearance(invalid));

        // Broken hand-edited TOML must refuse overwrite by returning null.
        Assert.Null(EditorPreferences.UpdateSettingToml("[appearance\nbroken", "appearance", "theme", JsonValue.Create("basalt")));

        var updated = EditorPreferences.UpdateSettingToml(null, "appearance", "theme", JsonValue.Create("basalt"));
        Assert.NotNull(updated);
        var reparsed = TomlCodec.Parse(updated!);
        Assert.Equal("basalt", EditorPreferences.ResolveAppearance(reparsed).Theme);

        var removed = EditorPreferences.UpdateSettingToml(updated, "appearance", "theme", null);
        Assert.NotNull(removed);
        Assert.Equal("glacier", EditorPreferences.ResolveAppearance(TomlCodec.Parse(removed!)).Theme);

        var dir = EditorPreferences.ResolveConfigDirectory(k => k == "ICICLE_CONFIG_DIR" ? "/tmp/custom-icicle" : null);
        Assert.Equal("/tmp/custom-icicle", dir);
    }
}
