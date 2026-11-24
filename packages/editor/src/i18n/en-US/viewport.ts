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
  stats: {
    title: "Statistics",
    fps: "FPS",
    gpu: "GPU",
    cpu: "CPU",
    draws: "Draws",
    entities: "Entities",
    unavailable: "—",
    /** After the frames completed per second, while the GPU falls behind the Driver's requests. */
    requested: (p: { fps: string }): string => `/ ${p.fps}`,
  },
};
