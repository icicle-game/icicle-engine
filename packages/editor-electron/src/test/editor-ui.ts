import { enUS } from "@icicle-engine/editor/messages";
import type { Locator, Page } from "playwright";
import { expect } from "vitest";

/**
 * The Editor's UI as the end-to-end tests drive it. A test reaches the page through these alone,
 * so a change to the UI's markup changes this file and leaves what the tests assert as it is.
 */
export interface EditorUi {
  /** A command by its name, as a toolbar or panel header button or a menu's item runs it. */
  command(name: string): { click(): Promise<void>; isEnabled(): Promise<boolean> };
  /** Runs an item of a menu of the menu bar, both by their titles. */
  menu(menu: string, item: string): Promise<void>;
  /** Runs an item of a tree row's context menu. */
  treeMenu(name: string, item: string): Promise<void>;
  /** The menu open now, of the menu bar or a context menu. */
  openMenu(): Locator;
  /** The tree's row of an Entity, by the name it shows. */
  treeRow(name: string): Locator;
  selectedTreeRow(): Locator;
  /** The inspector's form of one Component. */
  inspected(component: string): Locator;
  /** Runs one item of the menu of an inspected Component. */
  componentMenu(component: string, item: string): Promise<void>;
  /** The name of the Entity the inspector shows. */
  selection(): Promise<string | null>;
  /** The asset browser's row of a source file, by its Asset Path. */
  assetRow(path: string): Locator;
  /** The scrolling list of the asset browser's source files. */
  fileList(): Locator;
  /** The selected source file's row of one Asset, by its path and fragment; all of them with none. */
  assetFile(path?: string): Locator;
  /** The selected source file's Import Settings form. */
  settings(): Locator;
  /** Whether the Scene has changes since it was last saved or opened: `"true"` or `"false"`. */
  unsaved(): Promise<string | null>;
  /** The mode and status of the App the viewport shows, as the protocol names them. */
  appShown(): Promise<{ mode: string | undefined; status: string | undefined }>;
  /**
   * The Editor's mode and the Play App's status, as the protocol names them, and the viewport
   * frame's line style and color.
   */
  mode(): Promise<{ mode: string | undefined; status: string | undefined; frame: string }>;
  /** The badge on the viewport that says whether the Game is playing or paused. */
  modeBadge(): Locator;
  /** The canvas of the App `appId`, or of the App shown. */
  viewportCanvas(appId?: string): Locator;
  /** The last error of the App shown. */
  appError(): Locator;
  /** The Console's messages that hold `text`; the Console's tab must be the one shown. */
  consoleMessage(text: string): Locator;
  /** The status bar's count of the Console's errors, which opens the Console. */
  errorCount(): Locator;
  posePreview(): Locator;
  clipPicker(): Locator;
  timeline(): Locator;
  /** The Pose Preview's time and the Clip's duration. */
  shownTime(): Locator;
  /** The Dock's tab of a panel, by the title it shows. */
  tab(title: string): Locator;
  /** The titles of the tabs in the Dock group that holds the tab `title`, in order. */
  groupOf(title: string): Promise<string[]>;
  /** Runs one item of a tab's context menu. */
  tabMenu(title: string, item: string): Promise<void>;
  /** Selects an Entity in the tree and waits for the inspector to show it. */
  select(name: string): Promise<void>;
  /** Types a new `value` into an inspector field and commits it. */
  enter(field: Locator, value: string): Promise<void>;
}

/** The commands the tests name that run from a menu: the menu's title and the item's. */
const inMenus: Readonly<Record<string, readonly [string, string]>> = {
  Undo: [enUS.shell.menuEdit, enUS.commands.editUndo],
  Redo: [enUS.shell.menuEdit, enUS.commands.editRedo],
  "Open…": [enUS.shell.menuFile, enUS.commands.sceneOpen],
  "Save As…": [enUS.shell.menuFile, enUS.commands.sceneSaveAs],
};

export function editorUi(page: Page): EditorUi {
  const tree = page.locator("[data-panel=tree]");
  const inspector = page.locator("[data-panel=inspector]");
  const assets = page.locator("[data-panel=assets]");
  const viewport = page.locator("[data-panel=viewport]");
  const toolbar = page.locator("[data-region=toolbar]");
  const commandButtons = page.locator("button[data-command]");
  const menuItem = (item: string) => page.locator(`[role=menu]:visible [aria-label="${item}"]`);
  const openMenu = (menu: string) =>
    toolbar.getByRole("menubar").getByRole("menuitem", { name: menu, exact: true }).click();
  const ui: EditorUi = {
    command(name) {
      const route = inMenus[name];
      if (!route) {
        const button = page.getByRole("button", { name, exact: true }).and(commandButtons);
        return { click: () => button.click(), isEnabled: () => button.isEnabled() };
      }
      const [menu, item] = route;
      return {
        click: () => ui.menu(menu, item),
        async isEnabled() {
          await openMenu(menu);
          const enabled = await menuItem(item).isEnabled();
          await page.keyboard.press("Escape");
          return enabled;
        },
      };
    },
    async menu(menu, item) {
      await openMenu(menu);
      await menuItem(item).click();
    },
    openMenu: () => page.locator("[role=menu]:visible"),
    async treeMenu(name, item) {
      await ui.treeRow(name).click({ button: "right" });
      await menuItem(item).click();
    },
    treeRow: (name) => tree.locator("[role=treeitem]", { hasText: new RegExp(`^${name}$`) }),
    selectedTreeRow: () => tree.locator("[role=treeitem][aria-selected=true]"),
    inspected: (component) => inspector.locator(`[data-component="${component}"]`),
    async componentMenu(component, item) {
      await inspector
        .getByRole("button", { name: enUS.inspector.componentMenu({ component }), exact: true })
        .click();
      await inspector.getByRole("menuitem", { name: item, exact: true }).click();
    },
    selection: () => inspector.locator("[data-selection]").textContent(),
    assetRow: (path) => assets.locator(`li[data-path="${path}"] > button`),
    fileList: () => assets.locator("[data-files]"),
    assetFile: (path) =>
      assets.locator(path ? `[data-assets] li[data-asset="${path}"]` : "[data-assets] li"),
    settings: () => assets.locator("[data-settings]"),
    unsaved: () => page.locator("[data-unsaved]").getAttribute("data-unsaved"),
    appShown: () =>
      page.locator("[data-region=status]").evaluate((bar: HTMLElement) => ({
        mode: bar.dataset.appMode,
        status: bar.dataset.appStatus,
      })),
    mode: () =>
      page.locator(".icicle-editor").evaluate((root: HTMLElement) => {
        const frame = getComputedStyle(root.querySelector(".icicle-viewport") as Element);
        return {
          mode: root.dataset.mode,
          status: root.dataset.playStatus,
          frame: `${frame.borderTopStyle} ${frame.borderTopColor}`,
        };
      }),
    modeBadge: () => viewport.locator("[role=status]"),
    viewportCanvas: (appId) =>
      viewport.locator(appId ? `canvas[data-app="${appId}"]` : "canvas:not([hidden])"),
    appError: () => viewport.locator("[role=alert]"),
    consoleMessage: (text) =>
      page.locator("[data-panel=console] [role=log] > *", { hasText: text }),
    errorCount: () => page.locator("[data-region=status] button[data-level=error]"),
    posePreview: () => inspector.locator("[data-pose-preview]"),
    clipPicker: () => inspector.getByRole("combobox", { name: enUS.inspector.animationClipLabel }),
    timeline: () => inspector.getByRole("slider", { name: enUS.inspector.animationTimeLabel }),
    shownTime: () => inspector.locator("output"),
    tab: (title) =>
      page.locator(".dv-tab", {
        has: page.locator(".icicle-tab-title", { hasText: new RegExp(`^${title}$`) }),
      }),
    groupOf: (title) =>
      ui
        .tab(title)
        .evaluate((tab) =>
          [...(tab.closest(".dv-groupview")?.querySelectorAll(".icicle-tab-title") ?? [])].map(
            (t) => t.textContent ?? "",
          ),
        ),
    async tabMenu(title, item) {
      await ui.tab(title).click({ button: "right" });
      await page.locator(".dv-context-menu-item", { hasText: new RegExp(`^${item}$`) }).click();
    },
    async select(name) {
      await ui.treeRow(name).click();
      await expect.poll(ui.selection).toBe(name);
    },
    async enter(field, value) {
      await field.fill(value);
      await field.press("Enter");
    },
  };
  return ui;
}
