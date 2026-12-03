import type { Messages } from "../en-US/index.ts";

/** The Profiler Panel: recording controls, frame bar graph, and CPU/GPU breakdown. */
export const profiler: Messages["profiler"] = {
  record: "录制",
  toggleRecord: "切换录制",
  selectStep: "选择步数",
  pause: "暂停",
  passTiming: "GPU 通道计时",
  clear: "清除",
  empty: "尚未录制帧性能数据。",
  cpuSchedules: "CPU 调度阶段",
  gpuPasses: "GPU 渲染通道",
  passTimingOff: "启用 GPU 通道计时以查看各通道耗时。",
  gpuUnavailable: "此设备不支持 GPU 时间戳查询。",
  stepLabel: ({ step }: { step: number }): string => `第 ${step} 步`,
  summary: ({ fps, cpu, gpu }: { fps: string; cpu: string; gpu: string }): string =>
    `${fps} 帧/秒 · CPU ${cpu} ms · GPU ${gpu} ms`,
};
