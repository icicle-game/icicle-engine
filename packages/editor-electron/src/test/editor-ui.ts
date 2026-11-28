import type { Nullable, Optional } from "@icicle-engine/core";
import { enUS } from "@icicle-engine/editor/messages";
import type { Locator, Page } from "playwright";
import { expect } from "vitest";

/**
 * The Editor's UI as the end-to-end tests drive it. A test reaches the page through these alone,
 * so a change to the UI's markup changes this file and leaves what the tests assert as it is.
 */
export interface EditorUi {
  /**
   * A command by its name, as a toolbar or panel header button or a menu's item runs it; a
   * button's `pressed` is its `aria-pressed`.
   */
  command(name: string): {
    click(): Promise<void>;
    isEnabled(): Promise<boolean>;
    pressed(): Promise<Nullable<string>>;
  };
  /** Runs an item of a menu of the menu bar, both by their titles. */
  menu(menu: string, item: string): Promise<void>;
  /** Runs an item of a tree row's context menu. */
  treeMenu(name: string, item: string): Promise<void>;
  /** Picks a kind of Entity in the tree's type menu, by its name. */
  filterTreeByType(kind: string): Promise<void>;
  /** The menu open now, of the menu bar or a context menu. */
  openMenu(): Locator;
  /** The tree's row of an Entity, by the name it shows. */
  treeRow(name: string): Locator;
  /** The eye on a tree row, by the name the row shows, which hides its Entity in the viewport. */
  treeEye(name: string): Locator;
  /** The tree's row of an Entity, by its number. */
  treeEntity(entity: number): Locator;
  selectedTreeRow(): Locator;
  /** The inspector's form of one Component. */
  inspected(component: string): Locator;
  /** Runs one item of the menu of an inspected Component. */
  componentMenu(component: string, item: string): Promise<void>;
  /** Adds a Component to the inspected Entity, found by its id in the Add Component list. */
  addComponent(component: string): Promise<void>;
  /** The name of the Entity the inspector shows. */
  selection(): Promise<Nullable<string>>;
  /** The asset browser's row of a source file, by its Asset Path. */
  assetRow(path: string): Locator;
  /** The scrolling list of the asset browser's source files. */
  fileList(): Locator;
  /** The file list's rows of the source files whose Asset Paths start with `prefix`. */
  assetRows(prefix: string): Locator;
  /** The Asset Paths starting with `prefix` whose rows the file list shows now, scrolled as it is. */
  assetRowsInView(prefix: string): Promise<string[]>;
  /** The selected source file's row of one Asset, by its path and fragment; all of them with none. */
  assetFile(path?: string): Locator;
  /** The selected source file's Import Settings form. */
  settings(): Locator;
  /** Whether the Scene has changes since it was last saved or opened: `"true"` or `"false"`. */
  unsaved(): Promise<Nullable<string>>;
  /** The mode and status of the App the viewport shows, as the protocol names them. */
  appShown(): Promise<{ mode: Optional<string>; status: Optional<string> }>;
  /**
   * The Editor's mode and the Play App's status, as the protocol names them, and the line style and
   * color of the viewport's frame and the Game view's.
   */
  mode(): Promise<{
    mode: Optional<string>;
    status: Optional<string>;
    frame: string;
    gameFrame: string;
  }>;
  /** The badge on the viewport that says whether the Game is playing or paused. */
  modeBadge(): Locator;
  /** Picks a View Mode, by its title, in the viewport header's menu. */
  viewMode(mode: string): Promise<void>;
  /** Picks a split of the viewport, by its title, in the viewport header's Layout menu. */
  viewportLayout(split: string): Promise<void>;
  /** The Edit App's canvas in cell `i` of the viewport, 0 to 3. */
  viewportCell(i: number): Locator;
  /** The label over cell `i` of the viewport, naming its camera preset and View Mode. */
  viewportCellLabel(i: number): Locator;
  /** The viewport's statistics of the App shown, while they are on. */
  stats(): Locator;
  /** The value of one row of the viewport's statistics, by its label. */
  stat(label: string): Locator;
  /**
   * The viewport's canvas of the App `appId`, the Edit App's `main` Window or another App's
   * `viewport` Window, or the one shown.
   */
  viewportCanvas(appId?: string): Locator;
  /** The Game view's canvas of the Play App's `main` Window. */
  gameCanvas(): Locator;
  /** The Game view's frame around its canvas. */
  gameView(): Locator;
  /** Whether the Dock's tab of a panel, by its title, is its group's active tab. */
  activeTab(title: string): Promise<boolean>;
  /** The last error of the App shown. */
  appError(): Locator;
  /** The Console's messages that hold `text`; the Console's tab must be the one shown. */
  consoleMessage(text: string): Locator;
  /** The status bar's counts of the Console's errors and warnings, which open the Console. */
  consoleCounts(): Locator;
  /** The status bar's latest error of a call, which opens the Console. */
  statusError(): Locator;
  /** The id of the Dock panel the focus is in, if any. */
  focusedPanel(): Promise<Nullable<string>>;
  /** The Timeline panel; its tab must be the one shown. */
  timelinePanel(): Locator;
  /** The VFX Graph panel; its tab must be the one shown. */
  vfxPanel(): Locator;
  /** A stage node inside the VFX Graph panel by `emitterIndex` and `stage`. */
  vfxNode(emitterIndex: number, stage: string): Locator;
  /** The Profiler panel; the tables of its tabs are in its tab panel. */
  profiler(): Locator;
  /** The Profiler's line about the selected frame. */
  profilerSummary(): Locator;
  /** The Profiler's frame history, which takes ←, → and End with the focus. */
  profilerHistory(): Locator;
  /** Which App's frames the Profiler shows, in its header: Edit or Play. */
  profilerApp(): Locator;
  clipPicker(): Locator;
  /** The timeline's ruler, a slider of the time. */
  timeline(): Locator;
  /** The timeline's time and the Clip's duration. */
  shownTime(): Locator;
  /** The Keyboard Shortcuts panel's row of a command, by its title. */
  keymapRow(title: string): Locator;
  /** The Dock's tab of a panel, by the title it shows. */
  tab(title: string): Locator;
  /** The titles of the tabs in the Dock group that holds the tab `title`, in order. */
  groupOf(title: string): Promise<string[]>;
  /** Runs one item of a tab's context menu. */
  tabMenu(title: string, item: string): Promise<void>;
  /** Types `text` into the Quick Pick open now, by its title, and picks its first item. */
  quickPick(title: string, text: string): Promise<void>;
  /** Selects an Entity in the tree and waits for the inspector to show it. */
  select(name: string): Promise<void>;
  /** Types a new `value` into an inspector field and commits it. */
  enter(field: Locator, value: string): Promise<void>;
  /** Commits a value to each field of `form`, by field name, in one go, before any is read back. */
  enterAtOnce(form: Locator, values: Record<string, string>): Promise<void>;
}

/**
 * What a test reads of the Editor where Playwright cannot reach its page, as once the renderer
 * crashed and reloaded: `run` runs each script in the page and gives back what it returns.
 */
export function editorUiByScript(run: (script: string) => Promise<unknown>) {
  return {
    /** The mode and status of the App the viewport shows, as `EditorUi.appShown`. */
    appShown: (): Promise<unknown> =>
      run(`({ ...document.querySelector("[data-region=status]")?.dataset })`),
    /** As `EditorUi.unsaved`. */
    unsaved: (): Promise<unknown> =>
      run(`document.querySelector("[data-unsaved]")?.dataset.unsaved`),
    /** The text of the prompts that wait on the user, if any. */
    prompts: (): Promise<unknown> =>
      run(`document.querySelector("[data-region=prompts]")?.textContent`),
  };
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
  const timeline = page.locator("[data-panel=timeline]");
  const vfx = page.locator("[data-panel=vfx]");
  const toolbar = page.locator("[data-region=toolbar]");
  const status = page.locator("[data-region=status]");
  const commandButtons = page.locator("button[data-command]");
  const menuItem = (item: string) => page.locator(`[role=menu]:visible [aria-label="${item}"]`);
  const openMenu = (menu: string) =>
    toolbar.getByRole("menubar").getByRole("menuitem", { name: menu, exact: true }).click();
  const ui: EditorUi = {
    command(name) {
      const route = inMenus[name];
      if (!route) {
        const button = page.getByRole("button", { name, exact: true }).and(commandButtons);
        return {
          click: () => button.click(),
          isEnabled: () => button.isEnabled(),
          pressed: () => button.getAttribute("aria-pressed"),
        };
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
        pressed: () => Promise.reject(new Error(`${name} runs from a menu, not a button.`)),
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
    async filterTreeByType(kind) {
      await tree.getByRole("button", { name: enUS.tree.filterByType, exact: true }).click();
      await ui.openMenu().getByRole("menuitem", { name: kind, exact: true }).click();
    },
    treeRow: (name) => tree.locator("[role=treeitem]", { hasText: new RegExp(`^${name}$`) }),
    treeEye: (name) => ui.treeRow(name).locator(".icicle-tree-eye"),
    treeEntity: (entity) => tree.locator(`[data-entity="${entity}"]`),
    selectedTreeRow: () => tree.locator("[role=treeitem][aria-selected=true]"),
    inspected: (component) => inspector.locator(`[data-component="${component}"]`),
    async componentMenu(component, item) {
      await inspector
        .getByRole("button", { name: enUS.inspector.componentMenu({ component }), exact: true })
        .click();
      await inspector.getByRole("menuitem", { name: item, exact: true }).click();
    },
    async addComponent(component) {
      await inspector.getByRole("button", { name: enUS.inspector.addComponent }).click();
      await inspector
        .getByRole("combobox", { name: enUS.inspector.searchComponents })
        .fill(component);
      await inspector.locator(`[role=option][data-choice="${component}"]`).click();
    },
    selection: () => inspector.locator("[data-selection]").textContent(),
    assetRow: (path) => assets.locator(`li[data-path="${path}"] > button`),
    fileList: () => assets.locator("[data-files]"),
    assetRows: (prefix) => ui.fileList().locator(`li[data-path^="${prefix}"]`),
    assetRowsInView: (prefix) =>
      ui.assetRows(prefix).evaluateAll((rows) => {
        const list = rows[0]?.closest("[data-files]");
        if (!list) return [];
        const { top, bottom } = list.getBoundingClientRect();
        return rows
          .filter((row) => row.getBoundingClientRect().bottom > top)
          .filter((row) => row.getBoundingClientRect().top < bottom)
          .map((row) => (row as HTMLElement).dataset.path as string);
      }),
    assetFile: (path) =>
      assets.locator(path ? `[data-assets] li[data-asset="${path}"]` : "[data-assets] li"),
    settings: () => assets.locator("[data-settings]"),
    unsaved: () => page.locator("[data-unsaved]").getAttribute("data-unsaved"),
    appShown: () =>
      status.evaluate((bar: HTMLElement) => ({
        mode: bar.dataset.appMode,
        status: bar.dataset.appStatus,
      })),
    mode: () =>
      page.locator(".icicle-editor").evaluate((root: HTMLElement) => {
        const line = (selector: string) => {
          const style = getComputedStyle(root.querySelector(selector) as Element);
          return `${style.borderTopStyle} ${style.borderTopColor}`;
        };
        return {
          mode: root.dataset.mode,
          status: root.dataset.playStatus,
          frame: line(".icicle-viewport"),
          gameFrame: line(".icicle-game"),
        };
      }),
    modeBadge: () => viewport.locator("[role=status]"),
    async viewMode(mode) {
      await page.locator(`[aria-haspopup=menu][aria-label^="${enUS.viewport.viewMode}:"]`).click();
      await menuItem(mode).click();
    },
    async viewportLayout(split) {
      await page.locator(`[aria-haspopup=menu][aria-label^="${enUS.viewport.layout}:"]`).click();
      await menuItem(split).click();
    },
    keymapRow: (title) =>
      page
        .locator("[data-panel=keymap] li")
        .filter({ has: page.getByText(title, { exact: true }) }),
    viewportCell: (i) => viewport.locator(`[data-cell="${i}"] canvas`),
    viewportCellLabel: (i) => viewport.locator(`[data-cell="${i}"] .cell-label`),
    stats: () => viewport.getByLabel(enUS.viewport.stats.title, { exact: true }),
    stat: (label) => ui.stats().locator(`dt:text-is("${label}") + dd`),
    viewportCanvas: (appId) =>
      viewport.locator(
        appId
          ? `canvas[data-app="${appId}"][data-window="${appId === "edit" ? "main" : "viewport"}"]`
          : "canvas:visible",
      ),
    gameCanvas: () => page.locator('[data-panel=game] canvas[data-app="play"][data-window="main"]'),
    gameView: () => page.locator("[data-panel=game] .icicle-game"),
    activeTab: async (title) =>
      (await ui.tab(title).getAttribute("class"))?.split(" ").includes("dv-active-tab") ?? false,
    appError: () => viewport.locator("[role=alert]"),
    consoleMessage: (text) =>
      page.locator("[data-panel=console] [role=log] > *", { hasText: text }),
    consoleCounts: () => status.locator(".icicle-console-counts"),
    statusError: () => status.locator("[role=alert] button"),
    focusedPanel: () =>
      page.evaluate(
        () => document.activeElement?.closest("[data-panel]")?.getAttribute("data-panel") ?? null,
      ),
    timelinePanel: () => timeline,
    vfxPanel: () => vfx,
    vfxNode: (emitterIndex, stage) => vfx.locator(`[data-node-id="e${emitterIndex}:${stage}"]`),
    clipPicker: () => timeline.getByRole("combobox", { name: enUS.timeline.clipLabel }),
    timeline: () => timeline.getByRole("slider", { name: enUS.timeline.timeLabel }),
    shownTime: () => timeline.locator(".icicle-timeline-readout"),
    profiler: () => page.locator("[data-panel=profiler]"),
    profilerSummary: () => ui.profiler().locator(".icicle-profiler-summary"),
    profilerHistory: () =>
      ui.profiler().getByRole("group", { name: enUS.profiler.historyLabel, exact: true }),
    profilerApp: () => page.locator(".icicle-profiler-app"),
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
    async quickPick(title, text) {
      const input = page.getByRole("dialog", { name: title }).getByRole("combobox");
      await input.fill(text);
      await input.press("Enter");
    },
    async select(name) {
      await ui.treeRow(name).click();
      await expect.poll(ui.selection).toBe(name);
    },
    async enter(field, value) {
      await field.fill(value);
      await field.press("Enter");
    },
    async enterAtOnce(form, values) {
      await form.evaluate((form, values) => {
        for (const [label, value] of Object.entries(values)) {
          const input = form.querySelector<HTMLInputElement>(`input[aria-label="${label}"]`);
          if (!input) throw new Error(`There is no field ${label}.`);
          input.value = value;
          input.dispatchEvent(new Event("change"));
        }
      }, values);
    },
  };
  return ui;
}
