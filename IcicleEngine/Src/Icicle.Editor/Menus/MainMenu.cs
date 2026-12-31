using Icicle.Editor.I18n;

namespace Icicle.Editor.Menus;

/// <summary>Builds the six top-level Editor main menu branches: File, Edit, Entity, View, Window, Help.</summary>
public static class MainMenu
{
    public static IReadOnlyList<MenuEntry> Build(
        IReadOnlyList<MenuEntry> create,
        IReadOnlyList<MenuEntry> languages,
        IReadOnlyList<MenuEntry> layouts,
        IReadOnlyList<MenuEntry>? recent = null)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(languages);
        ArgumentNullException.ThrowIfNull(layouts);

        var panelEntries = new List<MenuEntry>(PanelCatalog.All.Length + 3);
        foreach (var p in PanelCatalog.All)
            panelEntries.Add(new MenuCommand($"panel.focus.{p.Id}"));
        panelEntries.Add(MenuEntry.Separator);
        panelEntries.Add(new MenuSubmenu("layout", static m => m.Get(I18nKeys.MenusLayout), layouts));
        panelEntries.Add(new MenuCommand("dock.toggle-maximize"));

        return
        [
            new MenuSubmenu("file", static m => m.Get(I18nKeys.MenusFile),
            [
                .. Cmds("scene.new", "scene.open", "scene.save", "scene.save-as", "scene.revert", "-"),
                .. Cmds("project.new", "project.open"),
                new MenuSubmenu("recent-projects", static m => m.Get(I18nKeys.MenusRecentProjects), recent ?? []),
                .. Cmds("project.settings", "project.publish", "project.patch", "project.close", "-", "app.quit"),
            ]),
            new MenuSubmenu("edit", static m => m.Get(I18nKeys.MenusEdit), Cmds(
                "edit.undo", "edit.redo", "-",
                "entity.copy", "entity.paste", "entity.duplicate", "entity.delete", "-",
                "selection.all", "selection.none", "selection.invert", "-",
                "play.toggle", "play.pause", "play.step", "project.rebuild", "-",
                "settings.open", "keymap.open")),
            new MenuSubmenu("entity", static m => m.Get(I18nKeys.MenusEntity),
            [
                new MenuSubmenu("create", static m => m.Get(I18nKeys.MenusCreate), create),
                .. Cmds("entity.group", "entity.move-to", "entity.rename", "-", "entity.move-to-view", "viewport.frame-selection"),
            ]),
            new MenuSubmenu("view", static m => m.Get(I18nKeys.MenusView),
            [
                .. Cmds("view.theme", "view.edit-theme"),
                new MenuSubmenu("language", static m => m.Get(I18nKeys.MenusLanguage), languages),
                .. Cmds("view.density", "view.zoom-in", "view.zoom-out", "view.zoom-reset"),
                .. Cmds("view.reduce-motion", "-", "window.toggle-fullscreen"),
            ]),
            new MenuSubmenu("window", static m => m.Get(I18nKeys.MenusWindow), panelEntries),
            new MenuSubmenu("help", static m => m.Get(I18nKeys.MenusHelp), Cmds("palette.open", "keymap.open")),
        ];
    }

    private static MenuEntry[] Cmds(params string[] ids)
    {
        var arr = new MenuEntry[ids.Length];
        for (var i = 0; i < ids.Length; i++)
            arr[i] = ids[i] == "-" ? MenuEntry.Separator : new MenuCommand(ids[i]);
        return arr;
    }
}
