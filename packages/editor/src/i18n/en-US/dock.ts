/** The Dock around the panels: tabs, group headers, and what it tells assistive technology. */
export const dock = {
  closePanel: (p: { title: string }): string => `Close ${p.title}`,
  close: "Close",
  maximize: "Maximize",
  restore: "Restore",
  float: "Float",
  dockGroup: "Dock",
  popOut: "Pop Out",
  returnToMain: "Return to Main Window",
  popOutCanvas: "Panels showing a viewport stay in the main window.",
  popoutBlocked: "The new window was blocked, so the panels stay in the main window.",
  multiplePanels: (p: { count: number }): string => `${p.count} panels`,
  layoutReset: "The saved layout couldn't be restored, so the default layout is shown.",
  layoutSaveError: (p: { error: string }): string => `Saving the layout failed: ${p.error}`,
  presetDefault: "Default",
  presetProfiling: "Profiling",
  presetAnimation: "Animation",
  layoutBuiltIn: "Built-in",
  layoutApplyPlaceholder: "Pick a layout to apply",
  layoutSavePlaceholder: "Name this layout",
  layoutNameTooLong: "A layout name can be 64 characters long at most.",
  layoutSaveNew: (p: { name: string }): string => `Save as “${p.name}”`,
  layoutReplace: (p: { name: string }): string => `Replace “${p.name}”`,
  layoutDeletePlaceholder: "Pick a layout to delete",
  layoutDeleted: (p: { name: string }): string => `Layout “${p.name}” deleted`,
  layoutNotRestorable: (p: { name: string }): string =>
    `Layout “${p.name}” can't be applied: it was saved by another version of the Editor.`,
  a11yPanelOpened: (p: { title: string }): string => `${p.title} opened`,
  a11yPanelClosed: (p: { title: string }): string => `${p.title} closed`,
  a11yGroupMaximized: (p: { title: string }): string => `${p.title} maximized`,
  a11yGroupRestored: (p: { title: string }): string => `${p.title} restored`,
  a11yGroupFloated: (p: { title: string }): string => `${p.title} floating`,
  a11yGroupDocked: (p: { title: string }): string => `${p.title} docked`,
  a11yGroupPoppedOut: (p: { title: string }): string => `${p.title} in a new window`,
  a11yMovePickTarget: (p: {
    source: string;
    target: string;
    current: number;
    total: number;
  }): string =>
    `Moving ${p.source}: ${p.target}, group ${p.current} of ${p.total}. Arrow keys pick another, Enter picks a side.`,
  a11yMovePickEdge: (p: { position: string; target: string }): string =>
    `${p.position} of ${p.target}. Enter moves it there, Escape cancels.`,
  a11yMoveCommitted: (p: { source: string; target: string; position: string }): string =>
    `${p.source} moved to the ${p.position} of ${p.target}`,
  a11yMoveCancelled: "Move cancelled",
  a11yMoveNotAllowed: "It can't move there",
  a11yMoveFloated: (p: { source: string }): string => `${p.source} floating`,
  a11yTop: "top",
  a11yBottom: "bottom",
  a11yLeft: "left",
  a11yRight: "right",
  a11yCenter: "middle",
};
