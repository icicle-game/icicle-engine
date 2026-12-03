/** The Profiler Panel: recording controls, frame bar graph, and CPU/GPU breakdown. */
export const profiler = {
  record: "Record",
  toggleRecord: "Toggle Recording",
  selectStep: "Select Step",
  pause: "Pause",
  passTiming: "GPU Pass Timing",
  clear: "Clear",
  empty: "No frame profiles recorded yet.",
  cpuSchedules: "CPU Schedules",
  gpuPasses: "GPU Passes",
  passTimingOff: "Enable GPU pass timing to inspect per-pass timings.",
  gpuUnavailable: "GPU timestamp queries are unavailable on this device.",
  stepLabel: ({ step }: { step: number }): string => `Step ${step}`,
  summary: ({ fps, cpu, gpu }: { fps: string; cpu: string; gpu: string }): string =>
    `${fps} FPS · CPU ${cpu} ms · GPU ${gpu} ms`,
};
