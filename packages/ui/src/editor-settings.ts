import type { Optional, UpscaleQuality, UpscalerKind } from "@icicle-engine/core";
import type { ViewMode } from "@icicle-engine/render";
import { buildIcon, type EditorIconName } from "./icons.ts";
import { BUILTIN_THEMES } from "./tokens/theme.ts";
import { type DesignTokens, stateColor } from "./tokens/tokens.ts";
import type { UiNode, UiTooltip } from "./ui-tree.ts";
import { buildCheckbox, buildDragNumber, buildScrollView } from "./widgets.ts";

export type EditorSettingsCategory = "appearance" | "rendering" | "scene" | "shortcuts";

export interface BuildSettingsModalOptions {
  readonly category: EditorSettingsCategory;
  readonly viewportWidth: number;
  readonly viewportHeight: number;
  readonly physicalWidth: number;
  readonly physicalHeight: number;
  /** Active Theme id. */
  readonly themeId: string;
  readonly uiScale: number;
  readonly tooltipDelayMs: number;
  readonly upscaleBackend: "none" | "auto" | UpscalerKind;
  readonly resolvedUpscalerBackend?: Optional<UpscalerKind>;
  readonly upscaleQuality: UpscaleQuality;
  readonly upscaleSharpness: number;
  readonly upscaleResolutionLabel: string;
  readonly viewMode: ViewMode;
  readonly showGizmos: boolean;
  readonly showFps: boolean;
  readonly focusGameOnPlay: boolean;
  readonly sceneCameraSpeed: number;
  readonly sceneCameraPosition: readonly [number, number, number];
  readonly scrollY?: Optional<number>;
  readonly onScroll?: Optional<(nextScrollY: number) => void>;
  readonly t: DesignTokens;
  readonly onSelectCategory: (category: EditorSettingsCategory) => void;
  readonly onClose: () => void;
  readonly onSetTheme: (themeId: string) => void;
  readonly onSetUiScale: (scale: number) => void;
  readonly onSetTooltipDelay: (delayMs: number) => void;
  readonly onResetLayout: () => void;
  readonly onSetUpscaler: (
    backend: "none" | "auto" | UpscalerKind,
    quality: UpscaleQuality,
  ) => void;
  readonly onSetSharpness: (sharpness: number) => void;
  readonly onSetViewMode: (mode: ViewMode) => void;
  readonly onToggleGizmos: (show: boolean) => void;
  readonly onToggleShowFps: (show: boolean) => void;
  readonly onToggleFocusGameOnPlay: (focus: boolean) => void;
  readonly onSetSceneCameraSpeed: (speed: number) => void;
  readonly onResetSceneCamera: () => void;
}

const CATEGORIES: readonly {
  readonly id: EditorSettingsCategory;
  readonly label: string;
  readonly icon: EditorIconName;
  readonly tooltip: UiTooltip;
}[] = [
  {
    id: "appearance",
    label: "Appearance",
    icon: "sun",
    tooltip: {
      title: "外观与界面",
      description: "设置明暗主题、全局 HiDPI 界面缩放、悬浮提示延迟与默认布局。",
    },
  },
  {
    id: "rendering",
    label: "Rendering",
    icon: "sliders",
    tooltip: {
      title: "渲染与超采样",
      description: "配置 3D 场景超采样后端（FSR1/FSR2/FSR3/XeSS）、画质档位、锐化与着色视图模式。",
    },
  },
  {
    id: "scene",
    label: "Scene View",
    icon: "camera",
    tooltip: {
      title: "场景视口与相机",
      description: "配置 Gizmos、Stat FPS 帧率叠层、运行期自动切 Game 视图与独立场景相机。",
    },
  },
  {
    id: "shortcuts",
    label: "Shortcuts",
    icon: "command",
    tooltip: { title: "快捷键参考", description: "查看编辑器常用操作与键盘快捷键。" },
  },
];

const UPSCALER_OPTIONS: readonly {
  readonly id: "none" | "wgsl-fsr1" | "wgsl-fsr" | "fsr3" | "xess";
  readonly title: string;
  readonly tag: string;
  readonly tooltip: UiTooltip;
}[] = [
  {
    id: "none",
    title: "Native",
    tag: "100%",
    tooltip: {
      title: "原生渲染 (Native)",
      description: "关闭 3D 场景超采样，以 100% 物理视口分辨率直接渲染。",
      doc: "upscaling: disabled",
    },
  },
  {
    id: "wgsl-fsr1",
    title: "WGSL FSR 1",
    tag: "Spatial",
    tooltip: {
      title: "WGSL FSR 1 空间超采样",
      description: "跨平台 WebGPU 空间放大（EASU 边缘自适应 + RCAS 锐化），零时域历史依赖。",
      doc: "backend: wgsl-fsr1",
    },
  },
  {
    id: "wgsl-fsr",
    title: "WGSL FSR 2",
    tag: "Temporal",
    tooltip: {
      title: "WGSL FSR 2 时域超采样",
      description: "基于 Halton 抖动、运动矢量与反应遮罩的跨平台 WebGPU 时域重建。",
      doc: "backend: wgsl-fsr",
    },
  },
  {
    id: "fsr3",
    title: "AMD FSR 3",
    tag: "Native",
    tooltip: {
      title: "AMD FSR 3.1 原生后端",
      description: "桌面端原生 Vulkan Compute 硬件超采样（不可用时不静默回退）。",
      doc: "backend: fsr3",
    },
  },
  {
    id: "xess",
    title: "Intel XeSS",
    tag: "AI",
    tooltip: {
      title: "Intel XeSS AI 超采样",
      description: "基于深度学习的原生超采样后端；当前平台无原生运行时将明确报错并保持原设置。",
      doc: "backend: xess",
    },
  },
];

const QUALITY_OPTIONS: readonly {
  readonly id: UpscaleQuality;
  readonly label: string;
  readonly tooltip: UiTooltip;
}[] = [
  {
    id: "ultraQuality",
    label: "Ultra",
    tooltip: {
      title: "极致画质 (Ultra Quality)",
      description: "约 77% 3D 内部渲染比例，最高画质。",
    },
  },
  {
    id: "quality",
    label: "Quality",
    tooltip: { title: "质量档 (Quality)", description: "约 67% 3D 内部渲染比例，画质与性能均衡。" },
  },
  {
    id: "balanced",
    label: "Balanced",
    tooltip: {
      title: "平衡档 (Balanced)",
      description: "约 59% 3D 内部渲染比例，兼顾帧率与清晰度。",
    },
  },
  {
    id: "performance",
    label: "Perf",
    tooltip: {
      title: "性能档 (Performance)",
      description: "50% 3D 内部渲染比例，最大化帧率（编辑器 UI 保持原生分辨率）。",
    },
  },
];

const VIEW_MODE_OPTIONS: readonly { readonly id: ViewMode; readonly label: string }[] = [
  { id: "lit", label: "Lit" },
  { id: "unlit", label: "Unlit" },
  { id: "wireframe", label: "Wire" },
  { id: "normals", label: "Normals" },
];

const SHORTCUT_ITEMS: readonly {
  readonly action: string;
  readonly keys: string;
  readonly zh: string;
}[] = [
  { action: "Play / Stop Scene (PIE)", keys: "F5", zh: "启动或停止独立的 Play App 运行态会话。" },
  { action: "Open / Close Settings", keys: "Ctrl+,", zh: "打开或关闭编辑器全局设置页面。" },
  { action: "Command Palette", keys: "Ctrl+K", zh: "呼出快捷命令面板。" },
  { action: "Maximize Scene", keys: "F11", zh: "全屏展开或恢复 3D 视口停靠布局。" },
  {
    action: "Toggle Stat FPS Overlay",
    keys: "Ctrl+Shift+H",
    zh: "在 Scene 视口右上角切换 UE5 风格无边框实时帧率与帧耗时叠层。",
  },
  {
    action: "Scene Tools (View / Move / Rotate / Scale)",
    keys: "Q / W / E / R",
    zh: "切换场景视角工具与 3D 变换操纵器模式。",
  },
  {
    action: "Scene Fly Camera (Edit & Play)",
    keys: "RMB + WASD / QE",
    zh: "按住右键配合 WASD/QE 自由飞行漫游场景（按住 Shift 加速）。",
  },
  {
    action: "Pick 3D Object in Scene",
    keys: "Left Click",
    zh: "在 Scene 视口中直接单击拾取 3D 物体（编辑态与播放态均可用）。",
  },
  { action: "Frame Selected Entity", keys: "F", zh: "将独立场景相机对准当前选中实体。" },
  { action: "New Empty Entity", keys: "Ctrl+N", zh: "在当前世界创建默认空实体。" },
  {
    action: "Undo / Redo (Edit Mode)",
    keys: "Ctrl+Z / Ctrl+Y",
    zh: "在编辑模式下撤销或重做场景修改。",
  },
  {
    action: "UI Scale (+ / − / 100%)",
    keys: "Ctrl+= / - / 0",
    zh: "快速调整或重置全局 HiDPI 界面缩放。",
  },
  { action: "Delete Selected Entity", keys: "Del", zh: "销毁当前选中的实体。" },
];

function buildSettingRow(
  id: string,
  label: string,
  control: UiNode,
  t: DesignTokens,
  tooltip?: UiTooltip,
): UiNode {
  return {
    id,
    kind: "box",
    ...(tooltip ? { tooltip } : {}),
    style: {
      width: "100%",
      minHeight: 26,
      padding: [3, 0],
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      gap: 10,
    },
    children: [
      {
        id: `${id}-lbl`,
        kind: "text",
        text: label,
        style: {
          width: 148,
          flexShrink: 0,
          fontSize: t.type.body.fontSize,
          color: t.color.text.secondary,
        },
      },
      {
        id: `${id}-ctrl`,
        kind: "box",
        style: {
          flexGrow: 1,
          flexDirection: "row",
          alignItems: "center",
          justifyContent: "end",
          gap: 6,
        },
        children: [control],
      },
    ],
  };
}

function buildDivider(id: string, t: DesignTokens): UiNode {
  return {
    id,
    kind: "box",
    style: { width: "100%", height: 1, backgroundColor: t.color.border.subtle, margin: [2, 0] },
  };
}

function buildSegmented<T extends string | number>(
  id: string,
  items: readonly {
    readonly id: string;
    readonly value: T;
    readonly label: string;
    readonly tooltip?: Optional<UiTooltip>;
  }[],
  activeValue: T,
  onSelect: (value: T) => void,
  t: DesignTokens,
  width?: number,
): UiNode {
  return {
    id,
    kind: "box",
    style: {
      ...(width !== undefined ? { width } : { flexGrow: 1 }),
      padding: 2,
      gap: 2,
      flexDirection: "row",
      borderRadius: t.radius.sm,
      backgroundColor: t.color.surface.input,
    },
    children: items.map((item): UiNode => {
      const active =
        typeof activeValue === "number" && typeof item.value === "number"
          ? Math.abs(activeValue - item.value) < 0.01
          : activeValue === item.value;
      return {
        id: item.id,
        kind: "button",
        text: item.label,
        ...(item.tooltip ? { tooltip: item.tooltip } : {}),
        style: {
          flexGrow: 1,
          height: 22,
          padding: [0, 6],
          borderRadius: t.radius.sm,
          backgroundColor: active ? t.color.selection.focused : [0, 0, 0, 0],
          hoverBackgroundColor: active
            ? stateColor(t.color.selection.focused, "hover", t)
            : t.color.state.hover,
          color: active ? t.color.text.primary : t.color.text.secondary,
          fontSize: t.type.caption.fontSize,
          fontWeight: active ? "semibold" : "normal",
          textAlign: "center",
        },
        onClick: () => onSelect(item.value),
      };
    }),
  };
}

/**
 * Dedicated categorized Studio Settings modal (Unity 6 / UE5 / JetBrains style):
 * consolidates Appearance, Rendering/Upscaling, Scene View, and Shortcuts out of the top chrome.
 */
export function buildSettingsModalUi(options: BuildSettingsModalOptions): UiNode {
  const { t } = options;
  const modalW = Math.min(680, Math.max(280, options.viewportWidth - 24));
  const modalH = Math.min(460, Math.max(200, options.viewportHeight - 48));
  const modalX = Math.max(12, Math.round((options.viewportWidth - modalW) * 0.5));
  const modalY = Math.max(
    12,
    Math.min(
      Math.max(12, options.viewportHeight - modalH - 12),
      Math.round((options.viewportHeight - modalH) * 0.5),
    ),
  );
  const sidebarW = Math.min(164, Math.max(112, Math.round(modalW * 0.25)));
  const activeCat =
    CATEGORIES.find((c) => c.id === options.category) ??
    (CATEGORIES[0] as (typeof CATEGORIES)[number]);

  const contentNodes: UiNode[] = [];
  let estimatedContentH = 260;

  if (options.category === "appearance") {
    const scalePresets = [0.75, 0.9, 1.0, 1.15, 1.25, 1.5];
    const logW = Math.max(320, Math.round(options.physicalWidth / options.uiScale));
    const logH = Math.max(200, Math.round(options.physicalHeight / options.uiScale));
    contentNodes.push(
      {
        // Theme names are too long to share a row with the label, so the picker gets the full width.
        id: "settings-row-theme",
        kind: "box",
        tooltip: { title: "颜色主题", description: "切换内置主题；所有颜色由主题种子推导。" },
        style: { width: "100%", padding: [3, 0], gap: t.space[2], flexDirection: "column" },
        children: [
          {
            id: "settings-row-theme-lbl",
            kind: "text",
            text: "Color Theme",
            style: { fontSize: t.type.body.fontSize, color: t.color.text.secondary },
          },
          buildSegmented(
            "settings-theme-seg",
            BUILTIN_THEMES.map((theme) => ({
              id: `editor-settings-theme-${theme.id}`,
              value: theme.id,
              label: theme.name,
            })),
            options.themeId,
            options.onSetTheme,
            t,
          ),
        ],
      },
      buildDivider("settings-div-a1", t),
      buildSettingRow(
        "settings-row-scale",
        "UI Scale",
        buildSegmented(
          "settings-scale-seg",
          scalePresets.map((preset) => {
            const pct = Math.round(preset * 100);
            return {
              id: `editor-settings-scale-${pct}`,
              value: preset,
              label: `${pct}%`,
              tooltip: {
                title: `全局缩放 ${pct}%`,
                description: "整体调整 HiDPI 逻辑分辨率，矢量字形按物理像素重绘。",
                doc: "UiTree.setScale",
              },
            };
          }),
          options.uiScale,
          options.onSetUiScale,
          t,
        ),
        t,
        {
          title: "全局界面缩放",
          description: "支持 75%–175% 独立缩放，与 3D 场景超采样完全隔离。",
          shortcut: "Ctrl+0",
        },
      ),
      {
        id: "settings-scale-meta",
        kind: "text",
        text: `Physical ${options.physicalWidth}×${options.physicalHeight}  →  Logical ${logW}×${logH} (${Math.round(options.uiScale * 100)}%)`,
        style: {
          width: "100%",
          textAlign: "right",
          fontSize: t.type.caption.fontSize,
          fontFamily: "mono",
          color: t.color.text.tertiary,
          padding: [0, 0, 2, 0],
        },
      },
      buildDivider("settings-div-a2", t),
      buildSettingRow(
        "settings-row-tip-delay",
        "Tooltip Delay",
        buildSegmented(
          "settings-tip-seg",
          [
            {
              id: "editor-settings-tip-0",
              value: 0,
              label: "Instant",
              tooltip: { title: "即时显示 (0ms)" },
            },
            {
              id: "editor-settings-tip-220",
              value: 220,
              label: "Normal",
              tooltip: { title: "标准延迟 (220ms)" },
            },
            {
              id: "editor-settings-tip-500",
              value: 500,
              label: "Slow",
              tooltip: { title: "较慢延迟 (500ms)" },
            },
          ],
          options.tooltipDelayMs,
          options.onSetTooltipDelay,
          t,
          216,
        ),
        t,
        { title: "悬浮提示延迟", description: "鼠标指向控件后显示中文文档说明的等待时长。" },
      ),
      buildDivider("settings-div-a3", t),
      buildSettingRow(
        "settings-row-layout",
        "Workspace Layout",
        {
          id: "editor-settings-reset-layout",
          kind: "button",
          text: "Reset Default Layout",
          tooltip: {
            title: "恢复默认布局",
            description: "将四区停靠面板恢复为 Unity 6 标准初始比例。",
          },
          style: {
            height: 24,
            padding: [0, 12],
            borderRadius: t.radius.sm,
            backgroundColor: t.color.surface.raised,
            hoverBackgroundColor: stateColor(t.color.surface.raised, "hover", t),
            borderColor: t.color.border.default,
            borderWidth: 1,
            color: t.color.text.primary,
            fontSize: t.type.caption.fontSize,
          },
          onClick: options.onResetLayout,
        },
        t,
      ),
    );
  } else if (options.category === "rendering") {
    estimatedContentH = 340;
    const effectiveUpscaler =
      options.upscaleBackend === "auto"
        ? (options.resolvedUpscalerBackend ?? "wgsl-fsr")
        : options.upscaleBackend;
    contentNodes.push(
      {
        id: "settings-upscale-hdr",
        kind: "box",
        style: {
          width: "100%",
          flexDirection: "row",
          alignItems: "center",
          justifyContent: "space-between",
        },
        children: [
          {
            id: "settings-upscale-title",
            kind: "text",
            text: "3D Viewport Upscaler",
            tooltip: {
              title: "3D 场景超采样",
              description: "仅作用于 3D 视口渲染，编辑器 UI 始终按原生分辨率清晰渲染。",
              doc: "RenderViews.setUpscaling",
            },
            style: {
              fontSize: t.type.body.fontSize,
              fontWeight: "semibold",
              color: t.color.text.primary,
            },
          },
          {
            id: "settings-upscale-res",
            kind: "text",
            text: options.upscaleResolutionLabel,
            style: {
              fontSize: t.type.caption.fontSize,
              fontFamily: "mono",
              color: t.color.text.tertiary,
            },
          },
        ],
      },
      {
        id: "settings-upscale-list",
        kind: "box",
        style: {
          width: "100%",
          padding: 4,
          gap: 2,
          flexDirection: "column",
          borderRadius: t.radius.sm,
          backgroundColor: t.color.surface.input,
        },
        children: UPSCALER_OPTIONS.map((u): UiNode => {
          const active = effectiveUpscaler === u.id;
          return {
            id: `editor-upscale-${u.id}`,
            kind: "button",
            tooltip: u.tooltip,
            style: {
              width: "100%",
              height: 25,
              padding: [0, 8],
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              borderRadius: t.radius.sm,
              backgroundColor: active ? t.color.selection.focused : [0, 0, 0, 0],
              hoverBackgroundColor: active
                ? stateColor(t.color.selection.focused, "hover", t)
                : t.color.state.hover,
            },
            children: [
              {
                id: `settings-up-l-${u.id}`,
                kind: "box",
                style: { flexDirection: "row", alignItems: "center", gap: 7 },
                children: [
                  {
                    id: `settings-up-dot-${u.id}`,
                    kind: "box",
                    style: {
                      width: 6,
                      height: 6,
                      borderRadius: t.radius.sm,
                      backgroundColor: active ? t.color.text.primary : t.color.text.tertiary,
                    },
                  },
                  {
                    id: `settings-up-lbl-${u.id}`,
                    kind: "text",
                    text: u.title,
                    style: {
                      fontSize: t.type.body.fontSize,
                      fontWeight: active ? "semibold" : "normal",
                      color: active ? t.color.text.primary : t.color.text.primary,
                    },
                  },
                ],
              },
              {
                id: `settings-up-tag-${u.id}`,
                kind: "text",
                text: u.tag,
                style: {
                  fontSize: t.type.caption.fontSize,
                  fontFamily: "mono",
                  color: active ? t.color.text.secondary : t.color.text.tertiary,
                },
              },
            ],
            onClick: () => options.onSetUpscaler(u.id, options.upscaleQuality),
          };
        }),
      },
      buildSettingRow(
        "settings-row-quality",
        "Quality Preset",
        buildSegmented(
          "settings-quality-seg",
          QUALITY_OPTIONS.map((q) => ({
            id: `editor-quality-${q.id}`,
            value: q.id,
            label: q.label,
            tooltip: q.tooltip,
          })),
          options.upscaleQuality,
          (q) => options.onSetUpscaler(options.upscaleBackend, q),
          t,
        ),
        t,
        { title: "超采样画质档位", description: "决定 3D 视口内部渲染分辨率比例。" },
      ),
      buildSettingRow(
        "settings-row-sharpness",
        "RCAS Sharpness",
        buildDragNumber({
          id: "editor-settings-sharpness",
          value: options.upscaleSharpness,
          step: 0.02,
          min: 0,
          max: 1,
          precision: 2,
          width: 96,
          tooltip: {
            title: "锐化强度 (RCAS)",
            description: "拖拽调节超采样锐化强度（0.00–1.00）。",
          },
          onChange: options.onSetSharpness,
          t,
        }),
        t,
      ),
      buildDivider("settings-div-r1", t),
      buildSettingRow(
        "settings-row-viewmode",
        "Shading Mode",
        buildSegmented(
          "settings-viewmode-seg",
          VIEW_MODE_OPTIONS.map((m) => ({
            id: `editor-settings-viewmode-${m.id}`,
            value: m.id,
            label: m.label,
          })),
          options.viewMode,
          options.onSetViewMode,
          t,
        ),
        t,
        {
          title: "着色视图模式",
          description: "切换主 3D 视口的着色调试输出模式。",
          doc: "RenderViews.setMode",
        },
      ),
    );
  } else if (options.category === "scene") {
    estimatedContentH = 290;
    const [cx, cy, cz] = options.sceneCameraPosition;
    contentNodes.push(
      buildSettingRow(
        "settings-row-gizmos",
        "Show Gizmos",
        buildCheckbox({
          id: "editor-settings-gizmos",
          checked: options.showGizmos,
          label: "3D Transform Handles",
          tooltip: {
            title: "显示 3D 操纵器",
            description: "在 Scene 视口中显示选中实体的坐标轴操纵柄。",
          },
          onChange: options.onToggleGizmos,
          t,
        }),
        t,
      ),
      buildDivider("settings-div-s0", t),
      buildSettingRow(
        "settings-row-fps",
        "Show FPS",
        buildCheckbox({
          id: "editor-settings-show-fps",
          checked: options.showFps,
          label: "Viewport Stat FPS Overlay",
          tooltip: {
            title: "显示实时帧率叠层 (Stat FPS)",
            description: "在 Scene 视口右上角以 UE5 风格无边框实时显示 FPS 与帧耗时。",
            shortcut: "Ctrl+Shift+H",
          },
          onChange: options.onToggleShowFps,
          t,
        }),
        t,
      ),
      buildDivider("settings-div-s1", t),
      buildSettingRow(
        "settings-row-focus-game",
        "Focus Game on Play",
        buildCheckbox({
          id: "editor-settings-focus-game",
          checked: options.focusGameOnPlay,
          label: "Auto-switch to Game tab",
          tooltip: {
            title: "运行时自动切换到 Game 视图",
            description:
              "关闭时留在 Scene 视图并使用独立编辑相机观察运行态，绝不随游戏摄像机移动；开启后点 Play 自动切至 Game 视图。",
          },
          onChange: options.onToggleFocusGameOnPlay,
          t,
        }),
        t,
      ),
      buildDivider("settings-div-s2", t),
      buildSettingRow(
        "settings-row-cam-speed",
        "Camera Speed",
        buildDragNumber({
          id: "editor-settings-cam-speed",
          value: options.sceneCameraSpeed,
          step: 0.05,
          min: 0.25,
          max: 3.0,
          precision: 2,
          width: 96,
          tooltip: {
            title: "场景相机速度",
            description: "调节 Scene 视口旋转、平移与滚轮缩放的灵敏度倍率。",
          },
          onChange: options.onSetSceneCameraSpeed,
          t,
        }),
        t,
      ),
      buildDivider("settings-div-s3", t),
      buildSettingRow(
        "settings-row-reset-cam",
        "Scene Camera",
        {
          id: "editor-settings-reset-cam",
          kind: "button",
          text: "Reset to Scene Default",
          tooltip: {
            title: "重置独立场景相机",
            description: "将独立编辑相机复位到场景默认主相机位姿。",
          },
          style: {
            height: 24,
            padding: [0, 12],
            borderRadius: t.radius.sm,
            backgroundColor: t.color.surface.raised,
            hoverBackgroundColor: stateColor(t.color.surface.raised, "hover", t),
            borderColor: t.color.border.default,
            borderWidth: 1,
            color: t.color.text.primary,
            fontSize: t.type.caption.fontSize,
          },
          onClick: options.onResetSceneCamera,
        },
        t,
      ),
      {
        id: "settings-cam-pos-meta",
        kind: "text",
        text: `Position  X ${cx.toFixed(2)}   Y ${cy.toFixed(2)}   Z ${cz.toFixed(2)}`,
        style: {
          width: "100%",
          textAlign: "right",
          fontSize: t.type.caption.fontSize,
          fontFamily: "mono",
          color: t.color.text.tertiary,
        },
      },
    );
  } else {
    estimatedContentH = SHORTCUT_ITEMS.length * 30 + 36;
    contentNodes.push({
      id: "editor-settings-shortcuts-list",
      kind: "box",
      style: { width: "100%", flexDirection: "column", gap: 4 },
      children: SHORTCUT_ITEMS.map(
        (item, i): UiNode => ({
          id: `settings-sc-${i}`,
          kind: "box",
          tooltip: { title: item.action, description: item.zh, shortcut: item.keys },
          style: {
            width: "100%",
            height: 23,
            padding: [0, 8],
            flexDirection: "row",
            alignItems: "center",
            justifyContent: "space-between",
            borderRadius: t.radius.sm,
            backgroundColor: i % 2 === 0 ? t.color.surface.input : [0, 0, 0, 0],
          },
          children: [
            {
              id: `settings-sc-lbl-${i}`,
              kind: "text",
              text: item.action,
              style: { fontSize: t.type.body.fontSize, color: t.color.text.primary },
            },
            {
              id: `settings-sc-key-${i}`,
              kind: "text",
              text: item.keys,
              style: {
                fontSize: t.type.caption.fontSize,
                fontFamily: "mono",
                color: t.color.accent.text,
              },
            },
          ],
        }),
      ),
    });
  }

  return {
    id: "editor-settings-backdrop",
    kind: "box",
    interactive: true,
    style: {
      position: "absolute",
      left: 0,
      top: 0,
      width: "100%",
      height: "100%",
      backgroundColor: t.color.scrim,
      zIndex: 420,
    },
    onClick: options.onClose,
    onWheel: () => {},
    children: [
      {
        id: "editor-settings-modal",
        kind: "box",
        interactive: true,
        style: {
          position: "absolute",
          left: modalX,
          top: modalY,
          width: modalW,
          height: modalH,
          flexDirection: "column",
          backgroundColor: t.color.surface.overlay,
          borderColor: t.color.border.default,
          borderWidth: 1,
          borderRadius: t.radius.md,
          topHighlight: 0.035,
          shadowBlur: 28,
          shadowOffsetY: 10,
          shadowColor: t.color.shadow.color,
          overflow: "clip",
        },
        children: [
          // Modal Header Bar
          {
            id: "editor-settings-header",
            kind: "box",
            style: {
              width: "100%",
              height: 34,
              padding: [0, 12],
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              backgroundColor: t.color.surface.app,
              topHighlight: 0.04,
            },
            children: [
              {
                id: "editor-settings-title-row",
                kind: "box",
                style: { flexDirection: "row", alignItems: "center", gap: 7 },
                children: [
                  buildIcon("editor-settings-ic", "settings", t.color.accent.base, 11.5),
                  {
                    id: "editor-settings-title",
                    kind: "text",
                    text: `Settings  /  ${activeCat.label}`,
                    style: {
                      fontSize: t.type.body.fontSize,
                      fontWeight: "semibold",
                      color: t.color.text.primary,
                    },
                  },
                ],
              },
              {
                id: "editor-settings-hdr-right",
                kind: "box",
                style: { flexDirection: "row", alignItems: "center", gap: 8 },
                children: [
                  {
                    id: "editor-settings-sc-hint",
                    kind: "text",
                    text: "Ctrl+,",
                    style: {
                      fontSize: t.type.caption.fontSize,
                      fontFamily: "mono",
                      color: t.color.text.tertiary,
                    },
                  },
                  {
                    id: "editor-settings-close",
                    kind: "button",
                    tooltip: { title: "关闭设置", shortcut: "Esc" },
                    style: {
                      width: 20,
                      height: 20,
                      alignItems: "center",
                      justifyContent: "center",
                      borderRadius: t.radius.sm,
                      backgroundColor: [0, 0, 0, 0],
                      hoverBackgroundColor: t.color.state.hover,
                    },
                    children: [
                      buildIcon("editor-settings-close-ic", "close", t.color.text.secondary, 10),
                    ],
                    onClick: options.onClose,
                  },
                ],
              },
            ],
          },
          {
            id: "editor-settings-hdr-line",
            kind: "box",
            style: { width: "100%", height: 1, backgroundColor: t.color.border.subtle },
          },
          // Two-column Body (Category Sidebar + Settings Form)
          {
            id: "editor-settings-body",
            kind: "box",
            style: { width: "100%", height: modalH - 35, flexDirection: "row" },
            children: [
              {
                id: "editor-settings-sidebar",
                kind: "box",
                style: {
                  width: sidebarW,
                  height: "100%",
                  padding: 7,
                  gap: 2,
                  flexDirection: "column",
                  backgroundColor: t.color.surface.input,
                },
                children: CATEGORIES.map((cat): UiNode => {
                  const active = cat.id === options.category;
                  return {
                    id: `editor-settings-cat-${cat.id}`,
                    kind: "button",
                    tooltip: cat.tooltip,
                    style: {
                      width: "100%",
                      height: 25,
                      padding: [0, 9],
                      gap: 7,
                      flexDirection: "row",
                      alignItems: "center",
                      borderRadius: t.radius.sm,
                      backgroundColor: active ? t.color.selection.focused : [0, 0, 0, 0],
                      hoverBackgroundColor: active
                        ? stateColor(t.color.selection.focused, "hover", t)
                        : t.color.state.hover,
                      ...(active ? { topHighlight: 0.06 } : {}),
                    },
                    children: [
                      buildIcon(
                        `settings-cat-ic-${cat.id}`,
                        cat.icon,
                        active ? t.color.text.primary : t.color.text.secondary,
                        10.5,
                      ),
                      {
                        id: `settings-cat-lbl-${cat.id}`,
                        kind: "text",
                        text: cat.label,
                        style: {
                          fontSize: t.type.body.fontSize,
                          fontWeight: active ? "semibold" : "normal",
                          color: active ? t.color.text.primary : t.color.text.primary,
                        },
                      },
                    ],
                    onClick: () => options.onSelectCategory(cat.id),
                  };
                }),
              },
              {
                id: "editor-settings-sep",
                kind: "box",
                style: { width: 1, height: "100%", backgroundColor: t.color.border.subtle },
              },
              buildScrollView({
                id: "editor-settings-content",
                width: modalW - sidebarW - 1,
                height: modalH - 35,
                contentHeight: estimatedContentH,
                scrollY: options.scrollY ?? 0,
                onScroll: options.onScroll ?? (() => {}),
                t,
                children: [
                  {
                    id: "editor-settings-content-inner",
                    kind: "box",
                    style: {
                      width: "100%",
                      padding: [12, 16],
                      gap: 6,
                      flexDirection: "column",
                    },
                    children: contentNodes,
                  },
                ],
              }),
            ],
          },
        ],
      },
    ],
  };
}
