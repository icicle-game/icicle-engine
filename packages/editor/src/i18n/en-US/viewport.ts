export const viewport = {
  title: "Viewport",
  opening: "Opening the Project…",
  openFailed: "The Project couldn't be opened.",
  gone: "The Edit App has stopped. Reopen the Project to keep editing.",
  showInConsole: "Show in Console",
  playing: "Playing",
  paused: "Paused",
  lastError: (p: { play: boolean }): string => (p.play ? "Play App error" : "Edit App error"),
  expand: "Expand",
  collapse: "Collapse",
  dismiss: "Dismiss",
};
