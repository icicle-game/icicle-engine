using System.Collections.Frozen;
using System.Collections.Immutable;
using Icicle.Editor.I18n;
using Icicle.UI.Icons;

namespace Icicle.Editor;

/// <summary>Default dock region where a panel opens when no group in its home exists.</summary>
public enum PanelHome
{
    Left,
    Right,
    Bottom,
    Center,
}

/// <summary>Canonical string identifiers for all 12 built-in Editor panels.</summary>
public static class PanelIds
{
    public const string Hierarchy = "hierarchy";
    public const string Viewport = "viewport";
    public const string Game = "game";
    public const string Inspector = "inspector";
    public const string Assets = "assets";
    public const string Console = "console";
    public const string Timeline = "timeline";
    public const string AnimGraph = "anim-graph";
    public const string VfxGraph = "vfx-graph";
    public const string Profiler = "profiler";
    public const string ThemeEditor = "theme-editor";
    public const string FieldGallery = "field-gallery";
}

/// <summary>Static descriptor of a dockable Editor panel.</summary>
public sealed record PanelSpec(
    string Id,
    string TitleKey,
    IconName Icon,
    PanelHome Home,
    bool Closable,
    int MinWidth,
    int MinHeight,
    bool Bare = false,
    bool FollowsPlay = false)
{
    public string GetTitle(MessageCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Get("panels", TitleKey);
    }
}

/// <summary>Catalog of all 12 Editor panels in shortcut order.</summary>
public static class PanelCatalog
{
    /// <summary>App id edited by the Editor.</summary>
    public const string EditedApp = "main";

    public static readonly ImmutableArray<PanelSpec> All =
    [
        new(PanelIds.Hierarchy, "hierarchy", IconName.Hierarchy, PanelHome.Left, Closable: true, MinWidth: 200, MinHeight: 160, FollowsPlay: true),
        new(PanelIds.Viewport, "viewport", IconName.Viewport, PanelHome.Center, Closable: false, MinWidth: 320, MinHeight: 200, Bare: true),
        new(PanelIds.Game, "game", IconName.Game, PanelHome.Center, Closable: true, MinWidth: 320, MinHeight: 200, Bare: true),
        // Room for three numbers beside the least label, and a gap at both edges.
        new(PanelIds.Inspector, "inspector", IconName.Inspector, PanelHome.Right, Closable: true, MinWidth: 268, MinHeight: 160, FollowsPlay: true),
        new(PanelIds.Assets, "assets", IconName.Folder, PanelHome.Bottom, Closable: true, MinWidth: 320, MinHeight: 120),
        new(PanelIds.Console, "console", IconName.Console, PanelHome.Bottom, Closable: true, MinWidth: 280, MinHeight: 100),
        new(PanelIds.Timeline, "timeline", IconName.Animation, PanelHome.Bottom, Closable: true, MinWidth: 480, MinHeight: 140),
        new(PanelIds.AnimGraph, "animGraph", IconName.Animation, PanelHome.Bottom, Closable: true, MinWidth: 480, MinHeight: 240, FollowsPlay: true),
        new(PanelIds.VfxGraph, "vfxGraph", IconName.Vfx, PanelHome.Bottom, Closable: true, MinWidth: 480, MinHeight: 240),
        new(PanelIds.Profiler, "profiler", IconName.Profiler, PanelHome.Bottom, Closable: true, MinWidth: 360, MinHeight: 140, FollowsPlay: true),
        new(PanelIds.ThemeEditor, "themeEditor", IconName.ThemeEditor, PanelHome.Right, Closable: true, MinWidth: 300, MinHeight: 240),
        new(PanelIds.FieldGallery, "fieldGallery", IconName.Inspector, PanelHome.Center, Closable: true, MinWidth: 320, MinHeight: 200),
    ];

    private static readonly FrozenDictionary<string, PanelSpec> ById =
        All.ToFrozenDictionary(static p => p.Id, static p => p, StringComparer.Ordinal);

    public static bool IsKnown(string id) => ById.ContainsKey(id);

    public static bool TryGet(string id, out PanelSpec? spec) => ById.TryGetValue(id, out spec);

    public static PanelSpec Get(string id) =>
        ById.TryGetValue(id, out var spec)
            ? spec
            : throw new KeyNotFoundException($"Unknown panel id \"{id}\".");

    public static PanelHome HomeOf(string id) =>
        ById.TryGetValue(id, out var spec) ? spec.Home : PanelHome.Center;
}
