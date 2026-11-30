import { formatters } from "../format.ts";

const f = formatters("zh-CN");

/** The Settings modal, the preferences it shows, and the user's Themes. */
export const settings = {
  title: "设置",
  pageAppearance: "外观",
  pageKeymap: "键位映射",
  pageViewport: "视口",
  pageUpscaling: "超分辨率",
  language: "语言",
  theme: "主题",
  customTheme: "自定义",
  openThemesFolder: "打开主题文件夹",
  density: "密度",
  densityDefault: "默认",
  densityCompact: "紧凑",
  uiScale: "界面缩放",
  reduceMotion: "减弱动态效果",
  reduceMotionHint: "变化直接到位，不播放动画",
  searchKeymap: "搜索键位映射",
  searchByShortcut: "按快捷键搜索",
  keymapHint: "选中一个命令，然后按下它的新快捷键。",
  pressShortcut: "按下快捷键",
  keymapConflicts: "快捷键冲突",
  usedBy: ({ chord, name }: { chord: string; name: string }): string =>
    `${chord} 也被“${name}”使用`,
  noMatchingShortcuts: "没有匹配的命令",
  viewportHint: "下次启动时保留，吸附除外。",
  cameraSpeed: "相机速度",
  viewMode: "视图模式",
  snapping: "吸附",
  play: "运行",
  snapStep: "吸附步长",
  angleSnapStep: "旋转吸附步长",
  upscalingEnabled: "对视口做超分辨率",
  upscaler: "超分算法",
  upscalerAuto: "自动",
  quality: "质量",
  qualityNativeAa: "原生抗锯齿",
  qualityUltraQuality: "超高质量",
  qualityQuality: "质量",
  qualityBalanced: "平衡",
  qualityPerformance: "性能",
  qualityUltraPerformance: "超高性能",
  upscalingRunning: "正在使用",
  upscalingOff: "关闭",
  noUpscaling: "被编辑的应用不渲染，没有可超分的画面。",
  languageSystem: ({ name }: { name: string }): string => `跟随系统（${name}）`,
  unknownLanguage: ({ value }: { value: string }): string => `语言“${value}”不可用，改为跟随系统。`,
  themeNotFound: ({ id }: { id: string }): string =>
    `主题“${id}”不可用。检查主题文件夹中的文件名。`,
  themeBroken: ({ name, errors }: { name: string; errors: number }): string =>
    `“${name}”有 ${f.integer(errors)} 处错误。修复主题文件后即可使用。`,
  themeKept: ({ name, errors }: { name: string; errors: number }): string =>
    `“${name}”有 ${f.integer(errors)} 处错误。修复主题文件前保留它上次的颜色。`,
  notSaved: "无法保存设置。修复设置文件中的语法错误后即可再次保存。",
  keymapUnknownCommand: ({ id }: { id: string }): string =>
    `键位映射文件中的“${id}”不是命令，已忽略。`,
  keymapBadShortcut: ({ id, chord }: { id: string; chord: string }): string =>
    `键位映射文件中“${id}”的“${chord}”不是快捷键，已忽略。`,
  keymapConflictWarning: ({
    chord,
    first,
    second,
  }: {
    chord: string;
    first: string;
    second: string;
  }): string => `${chord} 同时绑定了 ${first} 和 ${second}。`,
  diagnosticAt: ({ path, text }: { path: string; text: string }): string => `${path} — ${text}`,
};
