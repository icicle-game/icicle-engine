/** The start screen, shown in place of a Project when none is open. */
export const start = {
  openProject: "Open Project…",
  /** The title of the dialog that picks a Project. */
  pickProjectTitle: "Open Project",
  /** The dialog's name for the Project Manifests it shows. */
  projectFilter: "icicle Project",
  notAProject: (p: { path: string }): string =>
    `${p.path} is not a Project: it has no Project Manifest.`,
  oldProject: (p: { path: string }): string =>
    `${p.path} is a Project in an older format. Run icicle migrate "${p.path}", then open it again.`,
  serverExited: (p: { code: number }): string =>
    `The Project's dev server stopped (exit code ${p.code}).`,
};
