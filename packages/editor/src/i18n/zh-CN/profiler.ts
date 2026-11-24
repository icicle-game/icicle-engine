import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { number } = formatters("zh-CN");

export const profiler: Messages["profiler"] = {
  title: "性能分析",
  appEdit: "编辑",
  appPlay: "运行",
  historyLabel: "帧历史",
  historyTooltip: (p) => `Step ${p.step} · CPU ${p.cpu} · GPU ${p.gpu}`,
  frameSummary: (p) => `Step ${p.step} · 第 ${p.frame} 帧 · CPU ${p.cpu} · GPU ${p.gpu}`,
  unavailable: "—",
  empty: "开始录制以查看此应用的帧。",
  fps: (p) => `${number(p.fps)} FPS`,
  tabsLabel: "性能分析视图",
  tabs: { timeline: "时间线", systems: "System 耗时", gpu: "GPU Pass 耗时" },
  timelineLabel: "所选帧的时间线",
  threads: {
    app: "应用线程",
    worker: (p) => `工作线程 ${number(p.n)}`,
    gpu: "GPU",
  },
  gpuAligned: "GPU 时间按 GPU 自己的时钟计；GPU 轨道从帧提交处开始。",
  spanTooltip: (p) => `${p.system} · ${p.schedule} · ${p.thread} · ${p.ms}`,
  gpuFrameTooltip: (p) => `GPU 帧 · ${p.ms}`,
  scopeLabel: "范围",
  scopeFrame: "所选帧",
  scopeAll: "全部已录制帧",
  columns: {
    system: "System",
    schedule: "Schedule",
    calls: "调用次数",
    total: "总计",
    average: "平均",
    max: "最大",
    pass: "Pass",
    feature: "渲染特性",
    view: "视图",
    gpu: "GPU",
    share: "占帧比例",
  },
  passesOff: "打开 GPU Pass 计时，逐个计时 Pass。",
  quantized: "此 GPU 将时间戳取整到 65.5 µs，因此较短的 Pass 读数为 0 或 0.07 ms。",
  gpuNone: "此应用没有 GPU。",
  gpuUnsupported: "此 GPU 无法为其工作计时。",
  gpuUntimed: "此帧的 GPU 工作未计时。",
};
