/** The toolbar, the status bar, and what the Editor says about its Apps and Scene files. */
export const shell = {
  opening: "opening…",
  openFailed: (p: { error: string }): string => `Opening the Project failed: ${p.error}`,
  /** The mode and status of the App shown, in the status bar. */
  appState: (p: { play: boolean; paused: boolean }): string =>
    `${p.play ? "Play" : "Edit"} · ${p.paused ? "Paused" : "Running"}`,
  playOutdated: "the Game's code changed: Stop and Run again to play it",
  appNotRespondingError: (p: { appId: string }): string =>
    `The App "${p.appId}" is not responding.`,
  untitled: "untitled",
  /** The window's title: the Edit App's Scene file, marked while it has unsaved changes. */
  windowTitle: (p: { scene: string; unsaved: boolean }): string =>
    `${p.scene}${p.unsaved ? " •" : ""} — icicle editor`,
  openSceneTitle: "Open Scene",
  saveSceneTitle: "Save Scene As",
  sceneFilter: "Scene",
  outsideProjectError: (p: { path: string }): string => `${p.path} is outside the Project.`,
  noSceneFileError: "The Scene has no file to save to yet.",
  undoConflict: (p: { entity: string; component: string }): string =>
    `${p.entity}'s ${p.component} was changed by another client.`,
  force: "Force",
  discard: "Discard",
  recovered: "The Editor closed unexpectedly; this is the World it had.",
  keep: "Keep",
  revertToFile: "Revert to File",
  menuFile: "File",
  menuEdit: "Edit",
  menuView: "View",
  menuRun: "Run",
  menuHelp: "Help",
  menuBarLabel: "Main menu",
  runControlsLabel: "Run controls",
  paletteLabel: "Command Palette",
  palettePlaceholder: "Type a command",
  paletteEmpty: "No matching commands",
  /** A button's tooltip: its command's title and shortcut. */
  commandHint: (p: { title: string; keys: string }): string => `${p.title} (${p.keys})`,
  /** Why a command that works on the Edit App alone is disabled during Play. */
  editModeOnly: "Available in Edit mode",
  /** A disabled button's tooltip: its hint and why it is disabled. */
  disabledHint: (p: { hint: string; reason: string }): string => `${p.hint} — ${p.reason}`,
  /** A Command Palette entry: the command's menu and title. */
  paletteItem: (p: { category: string; title: string }): string => `${p.category}: ${p.title}`,
  /** One of the user's own Editor files, such as settings.toml, is not TOML. */
  userFileError: (p: { file: string; error: string }): string =>
    `${p.file} couldn't be read (${p.error}). Changes to it won't be saved until it's fixed.`,
  userFileSaveError: (p: { file: string; error: string }): string =>
    `Saving ${p.file} failed: ${p.error}`,
};
