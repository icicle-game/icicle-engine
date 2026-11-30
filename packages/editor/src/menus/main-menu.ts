import { PANELS } from "../panels.ts";
import type { MenuEntry } from "./menu.ts";

const commands = (...ids: readonly string[]): MenuEntry[] =>
  ids.map((id) => (id === "-" ? "-" : { command: id }));

/**
 * The Main Menu: each item an Editor Command id, `-` a separator. Commands not registered yet are
 * left out, and so is a menu left with none. `languages` are View › Language's choices, `layouts`
 * Window › Layout's items, `recent` File › Recent Projects' entries.
 */
export function mainMenu(
  languages: readonly MenuEntry[],
  layouts: readonly MenuEntry[],
  recent: readonly MenuEntry[] = [],
): readonly MenuEntry[] {
  return [
    {
      submenu: "file",
      title: (m) => m.menus.file,
      items: [
        ...commands("scene.new", "scene.open", "scene.save", "scene.save-as", "scene.revert", "-"),
        ...commands("project.new", "project.open"),
        { submenu: "recent-projects", title: (m) => m.menus.recentProjects, items: recent },
        ...commands("project.close", "-", "app.quit"),
      ],
    },
    {
      submenu: "edit",
      title: (m) => m.menus.edit,
      items: commands(
        ...["edit.undo", "edit.redo", "-"],
        ...["entity.copy", "entity.paste", "entity.duplicate", "entity.delete", "-"],
        ...["selection.all", "selection.none", "selection.invert", "-"],
        ...["play.toggle", "play.pause", "play.step", "project.rebuild", "-"],
        ...["settings.open", "keymap.open"],
      ),
    },
    {
      submenu: "entity",
      title: (m) => m.menus.entity,
      items: [
        {
          submenu: "create",
          title: (m) => m.menus.create,
          items: commands("entity.create-empty", "entity.create-child"),
        },
        ...commands("entity.group", "entity.move-to", "entity.rename", "-"),
        ...commands("viewport.frame-selection"),
      ],
    },
    {
      submenu: "view",
      title: (m) => m.menus.view,
      items: [
        ...commands("view.theme", "view.edit-theme"),
        { submenu: "language", title: (m) => m.menus.language, items: languages },
        ...commands("view.density", "view.zoom-in", "view.zoom-out", "view.zoom-reset"),
        ...commands("view.reduce-motion", "-", "window.toggle-fullscreen"),
      ],
    },
    {
      submenu: "window",
      title: (m) => m.menus.window,
      items: [
        ...commands(...PANELS.map((p) => `panel.focus.${p.id}`), "-"),
        {
          submenu: "layout",
          title: (m) => m.menus.layout,
          items: layouts,
        },
        ...commands("dock.toggle-maximize"),
      ],
    },
    {
      submenu: "help",
      title: (m) => m.menus.help,
      items: commands("palette.open", "keymap.open", "help.docs", "help.about"),
    },
  ];
}
