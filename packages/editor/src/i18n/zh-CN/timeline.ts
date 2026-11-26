import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { number, unit } = formatters("zh-CN");
const seconds = { minimumFractionDigits: 2, maximumFractionDigits: 2 };

export const timeline: Messages["timeline"] = {
  title: "时间轴",
  clear: "清除预览",
  clipLabel: "动画片段",
  pickClip: "选择片段…",
  noClips: "没有动画片段",
  speedLabel: "速度",
  speed: (p) => `${number(p.value)} 倍`,
  showSeconds: "以秒显示",
  showFrames: "以帧显示",
  secondsOfDuration: (p) => `${number(p.time, seconds)} 秒 / ${number(p.duration, seconds)} 秒`,
  framesOfTotal: (p) => `第 ${number(p.frame)} 帧 / 共 ${number(p.total)} 帧`,
  timeLabel: "动画时间",
  timeValue: (p) => unit(p.seconds, "second", { unitDisplay: "long", ...seconds }),
  summaryRow: "汇总",
  readOnlyInPlay: "运行中只读",
  emptyNoInstance: "选中一个场景实例以预览动画。",
  emptyNoPlayer: "选中一个带动画播放器的实体以跟随它。",
  loading: "正在加载片段…",
  waitingForScene: "正在等待场景…",
  unsupported: "此应用不支持姿势预览。",
  sceneUnavailable: "场景不可用。",
  clipFailed: (p) => `片段加载失败：${p.error}`,
  clipReleased: "片段已被释放。",
};
