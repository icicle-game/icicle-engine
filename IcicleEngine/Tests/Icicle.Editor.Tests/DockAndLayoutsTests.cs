using Icicle.Core;
using Icicle.Editor.Dock;

namespace Icicle.Editor.Tests;

public sealed class DockAndLayoutsTests
{
    [Fact]
    public void ThreeBuiltinPresetsMatchExpectedPanelsAndClampedSizes()
    {
        var def = DockModel.PresetLayout(LayoutPreset.Default, 1600, 1000);
        var root = Assert.IsType<DockSplit>(def.Root);
        Assert.Equal(DockAxis.Row, root.Axis);
        Assert.Equal(3, root.Children.Length);
        Assert.Equal(260, root.Children[0].Size); // 0.1625 * 1600 = 260
        Assert.Equal(320, root.Children[2].Size); // 0.2 * 1600 = 320
        Assert.True(DockModel.Flexes(root.Children[1], root.Children));
        Assert.False(DockModel.Flexes(root.Children[0], root.Children));

        var defBottom = DockModel.GroupOf(def, "assets")!;
        Assert.Equal<string>(["assets", "console"], defBottom.Panels);
        Assert.Equal("assets", defBottom.Active);
        Assert.Equal(260, defBottom.Size); // 0.26 * 1000 = 260

        var anim = DockModel.PresetLayout(LayoutPreset.Animate, 1600, 1000);
        var animBottom = DockModel.GroupOf(anim, "timeline")!;
        Assert.Equal<string>(["timeline", "anim-graph", "assets", "console"], animBottom.Panels);
        Assert.Equal("timeline", animBottom.Active);
        Assert.Equal(340, animBottom.Size);

        var vfx = DockModel.PresetLayout(LayoutPreset.Vfx, 1600, 1000);
        var vfxBottom = DockModel.GroupOf(vfx, "vfx-graph")!;
        Assert.Equal<string>(["vfx-graph", "assets", "console"], vfxBottom.Panels);
        Assert.Equal("vfx-graph", vfxBottom.Active);
        Assert.Equal(452, vfxBottom.Size); // round(450/4)*4 = 452
    }

    [Fact]
    public void MoveSplitCloseOpenMaximizeResizeAndDropZonesWork()
    {
        var layout = DockModel.PresetLayout(LayoutPreset.Default, 1600, 900);

        // Activate and close a tab.
        layout = DockModel.Activate(layout, "console");
        Assert.Equal("console", DockModel.GroupOf(layout, "console")!.Active);
        layout = DockModel.ClosePanel(layout, "console");
        Assert.Null(DockModel.GroupOf(layout, "console"));
        Assert.Equal("assets", DockModel.GroupOf(layout, "assets")!.Active);

        // Open panel back into its bottom home.
        layout = DockModel.OpenPanel(layout, "console", PanelCatalog.HomeOf);
        Assert.Equal<string>(["assets", "console"], DockModel.GroupOf(layout, "console")!.Panels);

        // Move tab to a split on the right of viewport.
        layout = DockModel.MovePanel(layout, "console", new DockSplitTarget("viewport", DockSide.Right, 200, 600));
        var consoleGroup = DockModel.GroupOf(layout, "console")!;
        Assert.Equal<string>(["console"], consoleGroup.Panels);
        Assert.Equal(200, consoleGroup.Size);

        // Move to outer dock edge.
        layout = DockModel.MovePanel(layout, "console", new DockEdgeTarget(DockSide.Bottom, 160));
        var edgeRoot = Assert.IsType<DockSplit>(layout.Root);
        Assert.Equal(DockAxis.Column, edgeRoot.Axis);

        // Maximize clears automatically when the maximized group is closed.
        var max = DockModel.ToggleMaximize(layout, consoleGroup.Id);
        Assert.Equal(consoleGroup.Id, max.Maximized);
        var afterClose = DockModel.ClosePanel(max, "console");
        Assert.Null(afterClose.Maximized);

        // DragBoundary clamps against minimum sizes.
        var resized = DockModel.DragBoundary([260, 800, 320], [200, 320, 260], boundary: 0, delta: -100);
        Assert.Equal([200.0, 860.0, 320.0], resized);

        var withSizes = DockModel.SetSizes(DockModel.PresetLayout(LayoutPreset.Default, 1600, 900), [], [280, 0, 360]);
        var sizedRoot = Assert.IsType<DockSplit>(withSizes.Root);
        Assert.Equal(280, sizedRoot.Children[0].Size);
        Assert.Equal(360, sizedRoot.Children[2].Size);

        // Five drop zones and preview geometry.
        var rect = new DockRect(0, 0, 400, 400);
        Assert.Equal(DockZone.Left, DockModel.DropZoneAt(rect, 10, 200));
        Assert.Equal(DockZone.Right, DockModel.DropZoneAt(rect, 390, 200));
        Assert.Equal(DockZone.Top, DockModel.DropZoneAt(rect, 200, 10));
        Assert.Equal(DockZone.Bottom, DockModel.DropZoneAt(rect, 200, 390));
        Assert.Equal(DockZone.Center, DockModel.DropZoneAt(rect, 200, 200));
        Assert.Equal(new DockRect(202, 0, 198, 400), DockModel.ZonePreview(rect, DockZone.Right));
    }

    [Fact]
    public void TomlV3RoundTripsAndRejectsWrongVersionOrMissingViewportWithTheReason()
    {
        Assert.Equal(3, DockModel.LayoutVersion);
        var original = DockModel.ToggleMaximize(DockModel.PresetLayout(LayoutPreset.Animate, 1600, 900), "viewport");
        var applied = new AppliedLayout(new LayoutBase(LayoutBaseKind.Preset, "animate"), Modified: true);

        var toml = DockModel.ToToml(original, applied);
        Assert.Contains("version = 3", toml, StringComparison.Ordinal);

        var parsed = DockModel.ParseLayout(toml, PanelCatalog.IsKnown);
        Assert.NotNull(parsed);
        Assert.Equal("viewport", parsed!.Maximized);
        Assert.Equal<string>(
            DockModel.GroupsOf(original.Root).Select(static g => g.Id),
            DockModel.GroupsOf(parsed.Root).Select(static g => g.Id));

        var parsedApplied = DockModel.ParseApplied(toml);
        Assert.Equal(applied, parsedApplied);

        // A wrong version, a missing Viewport or bad TOML is rejected with the reason.
        var wrongVersion = toml.Replace("version = 3", "version = 2", StringComparison.Ordinal);
        Assert.Equal(
            "Its layout version is 2; this Editor reads version 3.",
            Assert.Throws<InvalidDataException>(() => DockModel.ParseLayout(wrongVersion, PanelCatalog.IsKnown)).Message);
        Assert.Equal(
            "It has no layout version; this Editor reads version 3.",
            Assert.Throws<InvalidDataException>(() => DockModel.ParseLayout("[root]\nkind = \"group\"\n", PanelCatalog.IsKnown)).Message);
        Assert.Equal(
            "It has no \"viewport\" panel.",
            Assert.Throws<InvalidDataException>(() => DockModel.ParseLayout(toml, static p => p != "viewport")).Message);
        Assert.ThrowsAny<FormatException>(() => DockModel.ParseLayout("not = [valid", PanelCatalog.IsKnown));

        // Unknown preset base degrades to modified default.
        var unknownPreset = DockModel.ParseApplied("[base]\nkind = \"preset\"\nid = \"legacy\"\nmodified = false\n");
        Assert.Equal(new AppliedLayout(new LayoutBase(LayoutBaseKind.Preset, "default"), Modified: true), unknownPreset);
    }

    [Fact]
    public void NamedLayoutsValidates1To64UnicodeRunesAndRoundTripsToml()
    {
        Assert.Null(NamedLayouts.ValidateName(""));
        Assert.Null(NamedLayouts.ValidateName("   \t  "));
        Assert.Equal("My Layout", NamedLayouts.ValidateName("  My Layout  "));
        // 64 supplementary-plane emoji count as 64 Unicode runes (128 UTF-16 code units).
        var emoji64 = string.Concat(Enumerable.Repeat("🎨", 64));
        Assert.Equal(emoji64, NamedLayouts.ValidateName(emoji64));
        Assert.Null(NamedLayouts.ValidateName(emoji64 + "🎨"));

        var def = DockModel.PresetLayout(LayoutPreset.Default, 1440, 900);
        var vfx = DockModel.PresetLayout(LayoutPreset.Vfx, 1440, 900);
        var toml = NamedLayouts.ToToml([("粒子工作区", vfx), ("Wide", def)]);

        var loaded = NamedLayouts.ParseLayoutsToml(toml, PanelCatalog.IsKnown);
        Assert.Equal(2, loaded.Length);
        Assert.Equal<string>(["粒子工作区", "Wide"], loaded.Select(static x => x.Name));
        Assert.Equal<string>(["vfx-graph", "assets", "console"], DockModel.GroupOf(loaded[0].Layout, "vfx-graph")!.Panels);

        // Untrimmed / invalid entries in hand-edited TOML are skipped.
        var dirtyDoc = TomlCodec.Parse(toml);
        dirtyDoc["layouts"]!.AsObject()[" bad "] = DockModel.ToDoc(def);
        var cleaned = NamedLayouts.ReadLayouts(dirtyDoc, PanelCatalog.IsKnown);
        Assert.Equal(2, cleaned.Length);
    }
}
