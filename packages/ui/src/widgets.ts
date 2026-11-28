import type { Nullable, Optional } from "@icicle-engine/core";
import { buildIcon, type EditorIconName } from "./icons.ts";
import { darkEditorTheme, type UiTheme } from "./theme.ts";
import type { UiColor, UiDragEvent, UiNode } from "./ui-tree.ts";

export interface MenuItemSpec {
  readonly id: string;
  readonly label: string;
  readonly shortcut?: Optional<string>;
  readonly checked?: Optional<boolean>;
  readonly disabled?: Optional<boolean>;
  readonly separator?: Optional<boolean>;
  readonly onSelect?: Optional<() => void>;
}

export interface MenuSpec {
  readonly id: string;
  readonly label: string;
  readonly items: readonly MenuItemSpec[];
}

/** Top menu bar with optional brand, centered cluster, right slot, and floating dropdown overlay. */
export function buildMenuBar(options: {
  readonly id: string;
  readonly menus: readonly MenuSpec[];
  readonly openMenuId: Nullable<string>;
  readonly onToggleMenu: (menuId: Nullable<string>) => void;
  readonly brandNode?: Optional<UiNode>;
  readonly centerItems?: Optional<readonly UiNode[]>;
  readonly rightItems?: Optional<readonly UiNode[]>;
  readonly theme?: Optional<UiTheme>;
}): { readonly bar: UiNode; readonly overlay?: Optional<UiNode> } {
  const theme = options.theme ?? darkEditorTheme;
  const menuButtons: UiNode[] = [];
  let openMenu: Optional<MenuSpec>;
  let openIndex = 0;

  options.menus.forEach((menu, idx) => {
    const isOpen = options.openMenuId === menu.id;
    if (isOpen) {
      openMenu = menu;
      openIndex = idx;
    }
    menuButtons.push({
      id: `${options.id}-menu-${menu.id}`,
      kind: "button",
      text: menu.label,
      style: {
        height: 24,
        padding: [0, 10],
        borderRadius: theme.radiusSm,
        backgroundColor: isOpen ? theme.bgSelected : [0, 0, 0, 0],
        hoverBackgroundColor: theme.bgHover,
        color: isOpen ? theme.textPrimary : theme.textSecondary,
        fontSize: theme.fontSizeSm,
        fontWeight: isOpen ? "semibold" : "normal",
      },
      onClick: () => options.onToggleMenu(isOpen ? null : menu.id),
    });
  });

  const barHeight = 36;
  const bar: UiNode = {
    id: options.id,
    kind: "box",
    style: {
      width: "100%",
      height: barHeight,
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      padding: [0, 10],
      backgroundColor: theme.bgHeader,
      borderColor: theme.borderSubtle,
      borderWidth: 1,
      topHighlight: 0.04,
    },
    children: [
      {
        id: `${options.id}-left`,
        kind: "box",
        style: { flexDirection: "row", alignItems: "center", gap: 4 },
        children: [...(options.brandNode ? [options.brandNode] : []), ...menuButtons],
      },
      ...(options.centerItems && options.centerItems.length > 0
        ? [
            {
              id: `${options.id}-center`,
              kind: "box" as const,
              style: { flexDirection: "row" as const, alignItems: "center" as const, gap: 6 },
              children: [...options.centerItems],
            },
          ]
        : []),
      {
        id: `${options.id}-right`,
        kind: "box",
        style: { flexDirection: "row", alignItems: "center", gap: 6 },
        children: [...(options.rightItems ?? [])],
      },
    ],
  };

  if (!openMenu) return { bar };

  const itemNodes: UiNode[] = openMenu.items.map((item) => {
    if (item.separator) {
      return {
        id: `${options.id}-sep-${item.id}`,
        kind: "box",
        style: { width: "100%", height: 1, backgroundColor: theme.borderSubtle, margin: [4, 4] },
      };
    }
    const rightText = item.shortcut ?? "";
    return {
      id: `${options.id}-item-${item.id}`,
      kind: "button",
      disabled: item.disabled,
      style: {
        width: "100%",
        height: 26,
        padding: [0, 10],
        flexDirection: "row",
        justifyContent: "space-between",
        alignItems: "center",
        borderRadius: theme.radiusSm,
        backgroundColor: [0, 0, 0, 0],
        hoverBackgroundColor: theme.bgSelected,
      },
      children: [
        {
          id: `${options.id}-item-left-${item.id}`,
          kind: "box",
          style: { flexDirection: "row", alignItems: "center", gap: 8 },
          children: [
            {
              id: `${options.id}-item-dot-${item.id}`,
              kind: "box",
              style: {
                width: 6,
                height: 6,
                borderRadius: 3,
                backgroundColor: item.checked ? theme.accent : [0, 0, 0, 0],
              },
            },
            {
              id: `${options.id}-item-lbl-${item.id}`,
              kind: "text",
              text: item.label,
              style: {
                fontSize: theme.fontSizeSm,
                color: item.disabled ? theme.textMuted : theme.textPrimary,
              },
            },
          ],
        },
        ...(rightText
          ? [
              {
                id: `${options.id}-item-sc-${item.id}`,
                kind: "text" as const,
                text: rightText,
                style: {
                  fontSize: theme.fontSizeXs,
                  fontFamily: "mono" as const,
                  color: theme.textMuted,
                },
              },
            ]
          : []),
      ],
      onClick: () => {
        options.onToggleMenu(null);
        item.onSelect?.();
      },
    };
  });

  const leftOffset = (options.brandNode ? 98 : 10) + openIndex * 54;
  const overlay: UiNode = {
    id: `${options.id}-dropdown-${openMenu.id}`,
    kind: "box",
    style: {
      position: "absolute",
      left: leftOffset,
      top: barHeight + 4,
      width: 224,
      padding: 6,
      flexDirection: "column",
      backgroundColor: theme.glassBg,
      backdropBlur: 1,
      borderColor: theme.glassBorder,
      borderWidth: 1,
      borderRadius: theme.radiusLg,
      shadowBlur: 22,
      shadowOffsetY: 8,
      shadowColor: theme.shadowColor,
      topHighlight: 0.08,
      zIndex: 200,
    },
    children: itemNodes,
  };

  return { bar, overlay };
}

/** Scrollable vertical container with non-shrinking flow children and sleek floating thumb. */
export function buildScrollView(options: {
  readonly id: string;
  readonly width: number;
  readonly height: number;
  readonly contentHeight: number;
  readonly scrollY: number;
  readonly onScroll: (nextScrollY: number) => void;
  readonly children: readonly UiNode[];
  readonly theme?: Optional<UiTheme>;
}): UiNode {
  const theme = options.theme ?? darkEditorTheme;
  const maxScroll = Math.max(0, options.contentHeight - options.height);
  const clamped = Math.max(0, Math.min(maxScroll, options.scrollY));
  const showBar = maxScroll > 0 && options.height > 20;
  const barWidth = showBar ? 7 : 0;
  const thumbH = showBar
    ? Math.max(
        26,
        Math.round((options.height / Math.max(1, options.contentHeight)) * options.height),
      )
    : 0;
  const trackSpan = Math.max(1, options.height - thumbH - 8);
  const thumbY = showBar ? 4 + Math.round((clamped / maxScroll) * trackSpan) : 0;

  return {
    id: options.id,
    kind: "box",
    interactive: true,
    style: {
      position: "relative",
      width: options.width,
      height: options.height,
      overflow: "clip",
      flexDirection: "row",
    },
    onWheel: (ev) => {
      options.onScroll(Math.max(0, Math.min(maxScroll, clamped - ev.dy * 42)));
    },
    children: [
      {
        id: `${options.id}-viewport`,
        kind: "box",
        style: {
          width: Math.max(0, options.width - barWidth),
          height: options.height,
          flexDirection: "column",
          overflow: "clip",
          scrollOffset: [0, clamped],
        },
        children: [...options.children],
      },
      ...(showBar
        ? [
            {
              id: `${options.id}-scrollbar`,
              kind: "box" as const,
              style: {
                position: "absolute" as const,
                right: 1,
                top: 0,
                width: barWidth,
                height: options.height,
              },
              children: [
                {
                  id: `${options.id}-thumb`,
                  kind: "box" as const,
                  interactive: true,
                  style: {
                    position: "absolute" as const,
                    left: 1,
                    top: thumbY,
                    width: 4,
                    height: thumbH,
                    borderRadius: 2,
                    backgroundColor: [0.45, 0.5, 0.6, 0.55] as const,
                    hoverBackgroundColor: theme.accent,
                    cursor: "ns-resize",
                  },
                  onDrag: (ev: UiDragEvent) => {
                    const deltaScroll = (ev.dy / trackSpan) * maxScroll;
                    options.onScroll(Math.max(0, Math.min(maxScroll, clamped + deltaScroll)));
                  },
                },
              ],
            },
          ]
        : []),
    ],
  };
}

export interface TreeItemSpec {
  readonly id: string;
  readonly label: string;
  readonly depth: number;
  readonly hasChildren?: Optional<boolean>;
  readonly expanded?: Optional<boolean>;
  readonly badge?: Optional<string>;
  readonly icon?: Optional<EditorIconName>;
  readonly iconColor?: Optional<UiColor>;
}

/**
 * Virtualized hierarchical TreeView with inset floating rounded selection pills (Figma / Linear /
 * visionOS style) and mathematically invariant row height & pitch at every scroll offset.
 */
export function buildTreeView(options: {
  readonly id: string;
  readonly items: readonly TreeItemSpec[];
  readonly selectedId: Nullable<string>;
  readonly width: number;
  readonly height: number;
  readonly scrollY: number;
  readonly onScroll: (nextScrollY: number) => void;
  readonly onSelect: (id: string) => void;
  readonly onToggleExpand?: Optional<(id: string) => void>;
  readonly theme?: Optional<UiTheme>;
}): UiNode {
  const theme = options.theme ?? darkEditorTheme;
  const rowH = theme.rowHeight;
  const totalH = options.items.length * rowH;
  const maxScroll = Math.max(0, totalH - options.height);
  const clamped = Math.max(0, Math.min(maxScroll, options.scrollY));
  const showBar = maxScroll > 0 && options.height > 20;
  const barWidth = showBar ? 8 : 0;
  const contentWidth = Math.max(0, options.width - barWidth);
  const thumbH = showBar
    ? Math.max(26, Math.round((options.height / Math.max(1, totalH)) * options.height))
    : 0;
  const trackSpan = Math.max(1, options.height - thumbH - 8);
  const thumbY = showBar ? 4 + Math.round((clamped / maxScroll) * trackSpan) : 0;

  const firstIdx = Math.max(0, Math.floor(clamped / rowH));
  const visibleCount = Math.ceil(options.height / rowH) + 2;
  const endIdx = Math.min(options.items.length, firstIdx + visibleCount);

  const insetX = 6;
  const rowWidth = Math.max(20, contentWidth - insetX * 2);

  const rows: UiNode[] = [];
  for (let i = firstIdx; i < endIdx; i++) {
    const item = options.items[i] as TreeItemSpec;
    const selected = item.id === options.selectedId;
    const indent = 8 + item.depth * 14;
    const topPx = Math.round(i * rowH - clamped);
    const guideLines: UiNode[] = [];
    for (let d = 0; d < item.depth; d++) {
      guideLines.push({
        id: `${options.id}-guide-${item.id}-${d}`,
        kind: "box",
        style: {
          position: "absolute",
          left: 12 + d * 14,
          top: 0,
          width: 1,
          height: rowH,
          backgroundColor: theme.borderSubtle,
        },
      });
    }

    const rowChildren: UiNode[] = [
      ...guideLines,
      ...(selected
        ? [
            {
              id: `${options.id}-selbar-${item.id}`,
              kind: "box" as const,
              style: {
                position: "absolute" as const,
                left: 0,
                top: 5,
                width: 3,
                height: rowH - 10,
                borderRadius: 2,
                backgroundColor: theme.accent,
              },
            },
          ]
        : []),
      {
        id: `${options.id}-left-${item.id}`,
        kind: "box",
        style: {
          flexDirection: "row",
          alignItems: "center",
          gap: 7,
          flexShrink: 1,
        },
        children: [
          ...(item.hasChildren
            ? [
                buildIcon(
                  `${options.id}-caret-${item.id}`,
                  item.expanded ? "chevronDown" : "chevronRight",
                  theme.textMuted,
                  10,
                ),
              ]
            : []),
          ...(item.icon
            ? [
                buildIcon(
                  `${options.id}-ic-${item.id}`,
                  item.icon,
                  item.iconColor ?? (selected ? theme.accentHover : theme.textSecondary),
                  13,
                ),
              ]
            : []),
          {
            id: `${options.id}-lbl-${item.id}`,
            kind: "text",
            text: item.label,
            style: {
              fontSize: theme.fontSizeSm,
              fontWeight: selected ? "semibold" : "normal",
              color: selected ? theme.textPrimary : theme.textSecondary,
            },
          },
        ],
      },
      ...(item.badge
        ? [
            {
              id: `${options.id}-badge-${item.id}`,
              kind: "text" as const,
              text: item.badge,
              style: {
                fontSize: theme.fontSizeXs,
                fontFamily: "mono" as const,
                color: selected ? theme.accentHover : theme.textMuted,
                flexShrink: 0,
              },
            },
          ]
        : []),
    ];

    rows.push({
      id: `${options.id}-row-${item.id}`,
      kind: "button",
      style: {
        position: "absolute",
        left: insetX,
        top: topPx,
        width: rowWidth,
        height: rowH,
        borderRadius: 6,
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        padding: [0, 10, 0, indent],
        backgroundColor: selected
          ? theme.bgSelected
          : i % 2 === 1
            ? theme.bgSurfaceAlt
            : [0, 0, 0, 0],
        hoverBackgroundColor: selected ? theme.bgSelected : theme.bgHover,
        borderColor: selected
          ? [theme.accent[0], theme.accent[1], theme.accent[2], 0.35]
          : [0, 0, 0, 0],
        borderWidth: selected ? 1 : 0,
      },
      children: rowChildren,
      onClick: () => {
        if (item.hasChildren && options.onToggleExpand && selected) {
          options.onToggleExpand(item.id);
        }
        options.onSelect(item.id);
      },
    });
  }

  return {
    id: options.id,
    kind: "box",
    interactive: true,
    style: {
      position: "relative",
      width: options.width,
      height: options.height,
      overflow: "clip",
    },
    onWheel: (ev) => {
      options.onScroll(Math.max(0, Math.min(maxScroll, clamped - ev.dy * 42)));
    },
    children: [
      {
        id: `${options.id}-viewport`,
        kind: "box",
        style: {
          position: "relative",
          width: contentWidth,
          height: options.height,
          overflow: "clip",
        },
        children: rows,
      },
      ...(showBar
        ? [
            {
              id: `${options.id}-scrollbar`,
              kind: "box" as const,
              style: {
                position: "absolute" as const,
                right: 1,
                top: 0,
                width: barWidth,
                height: options.height,
              },
              children: [
                {
                  id: `${options.id}-thumb`,
                  kind: "box" as const,
                  interactive: true,
                  style: {
                    position: "absolute" as const,
                    left: 2,
                    top: thumbY,
                    width: 4,
                    height: thumbH,
                    borderRadius: 2,
                    backgroundColor: [0.45, 0.5, 0.6, 0.55] as const,
                    hoverBackgroundColor: theme.accent,
                    cursor: "ns-resize",
                  },
                  onDrag: (ev: UiDragEvent) => {
                    const deltaScroll = (ev.dy / trackSpan) * maxScroll;
                    options.onScroll(Math.max(0, Math.min(maxScroll, clamped + deltaScroll)));
                  },
                },
              ],
            },
          ]
        : []),
    ],
  };
}

/** Frosted collapsible Inspector card with clean header and vector chevron. */
export function buildCollapsibleSection(options: {
  readonly id: string;
  readonly title: string;
  readonly expanded: boolean;
  readonly onToggle: () => void;
  readonly children: readonly UiNode[];
  readonly theme?: Optional<UiTheme>;
}): UiNode {
  const theme = options.theme ?? darkEditorTheme;
  return {
    id: options.id,
    kind: "box",
    style: {
      width: "100%",
      flexDirection: "column",
      backgroundColor: theme.glassCard,
      borderColor: theme.borderSubtle,
      borderWidth: 1,
      borderRadius: theme.radiusMd,
      margin: [0, 0, 8, 0],
      overflow: "clip",
      flexShrink: 0,
    },
    children: [
      {
        id: `${options.id}-header`,
        kind: "button",
        style: {
          width: "100%",
          height: 30,
          padding: [0, 10],
          gap: 7,
          flexDirection: "row",
          alignItems: "center",
          backgroundColor: [0, 0, 0, 0],
          hoverBackgroundColor: theme.bgHover,
        },
        children: [
          buildIcon(
            `${options.id}-chev`,
            options.expanded ? "chevronDown" : "chevronRight",
            theme.textMuted,
            10,
          ),
          {
            id: `${options.id}-title`,
            kind: "text",
            text: options.title,
            style: {
              fontSize: theme.fontSizeSm,
              fontWeight: "semibold",
              color: theme.textPrimary,
            },
          },
        ],
        onClick: options.onToggle,
      },
      ...(options.expanded
        ? [
            {
              id: `${options.id}-body`,
              kind: "box" as const,
              style: {
                width: "100%" as const,
                padding: [2, 10, 10, 10] as const,
                gap: 8,
                flexDirection: "column" as const,
              },
              children: [...options.children],
            },
          ]
        : []),
    ],
  };
}

/**
 * Blender 4 / Unreal 5 horizontal drag-scrub numeric field with inset axis color pill,
 * live progress fill bar (when min & max are set), and tabular monospace digits.
 */
export function buildDragNumber(options: {
  readonly id: string;
  readonly label?: Optional<string>;
  readonly labelColor?: Optional<UiColor>;
  readonly value: number;
  readonly step?: Optional<number>;
  readonly min?: Optional<number>;
  readonly max?: Optional<number>;
  readonly precision?: Optional<number>;
  readonly width?: Optional<number | `${number}%`>;
  readonly onChange: (nextValue: number) => void;
  readonly theme?: Optional<UiTheme>;
}): UiNode {
  const theme = options.theme ?? darkEditorTheme;
  const step = options.step ?? 0.05;
  const precision = options.precision ?? 2;
  const clampVal = (v: number): number => {
    let out = v;
    if (options.min !== undefined) out = Math.max(options.min, out);
    if (options.max !== undefined) out = Math.min(options.max, out);
    return Number(out.toFixed(precision));
  };

  const hasRange =
    options.min !== undefined && options.max !== undefined && options.max > options.min;
  const fillPct = hasRange
    ? Math.max(
        0,
        Math.min(
          100,
          ((options.value - (options.min as number)) /
            ((options.max as number) - (options.min as number))) *
            100,
        ),
      )
    : 0;

  return {
    id: options.id,
    kind: "box",
    interactive: true,
    style: {
      position: "relative",
      ...(options.width !== undefined
        ? { width: options.width, flexShrink: 0 }
        : { flexGrow: 1, flexBasis: 0, minWidth: 46 }),
      height: 26,
      flexDirection: "row",
      alignItems: "center",
      justifyContent: hasRange && options.label ? "space-between" : "start",
      gap: 5,
      padding: [0, 7, 0, options.labelColor ? 10 : 8],
      borderRadius: 6,
      backgroundColor: theme.bgInput,
      hoverBackgroundColor: theme.bgHover,
      borderColor: theme.borderSubtle,
      borderWidth: 1,
      overflow: "clip",
      cursor: "ew-resize",
    },
    onDrag: (ev) => {
      const fine = (ev.modifiers & 1) !== 0 ? 0.1 : 1.0;
      options.onChange(clampVal(options.value + ev.dx * step * fine));
    },
    children: [
      ...(hasRange
        ? [
            {
              id: `${options.id}-fill`,
              kind: "box" as const,
              style: {
                position: "absolute" as const,
                left: 0,
                top: 0,
                width: `${fillPct.toFixed(1)}%` as `${number}%`,
                height: "100%" as const,
                backgroundColor: [theme.accent[0], theme.accent[1], theme.accent[2], 0.28] as const,
              },
              children:
                fillPct > 1.5
                  ? [
                      {
                        id: `${options.id}-fill-edge`,
                        kind: "box" as const,
                        style: {
                          position: "absolute" as const,
                          right: 0,
                          top: 0,
                          width: 2,
                          height: "100%" as const,
                          backgroundColor: theme.accent,
                        },
                      },
                    ]
                  : undefined,
            },
          ]
        : []),
      ...(options.labelColor
        ? [
            {
              id: `${options.id}-strip`,
              kind: "box" as const,
              style: {
                position: "absolute" as const,
                left: 3,
                top: 5,
                width: 2.5,
                height: 16,
                borderRadius: 2,
                backgroundColor: options.labelColor,
              },
            },
          ]
        : []),
      ...(options.label
        ? [
            {
              id: `${options.id}-lbl`,
              kind: "text" as const,
              text: options.label,
              style: {
                fontSize: theme.fontSizeXs,
                fontWeight: "bold" as const,
                color: options.labelColor ?? theme.textSecondary,
              },
            },
          ]
        : []),
      {
        id: `${options.id}-val`,
        kind: "text",
        text: options.value.toFixed(precision),
        style: {
          fontSize: theme.fontSizeSm - 1,
          fontFamily: "mono",
          color: theme.textPrimary,
        },
      },
    ],
  };
}

/** Color-coded X/Y/Z numeric triad for Transform position, rotation, and scale. */
export function buildVec3Field(options: {
  readonly id: string;
  readonly label: string;
  readonly value: readonly [number, number, number];
  readonly step?: Optional<number>;
  readonly precision?: Optional<number>;
  readonly onChange: (next: readonly [number, number, number]) => void;
  readonly theme?: Optional<UiTheme>;
}): UiNode {
  const theme = options.theme ?? darkEditorTheme;
  const [x, y, z] = options.value;
  return {
    id: options.id,
    kind: "box",
    style: {
      width: "100%",
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      gap: 5,
    },
    children: [
      {
        id: `${options.id}-label`,
        kind: "text",
        text: options.label,
        style: { width: 42, fontSize: theme.fontSizeSm, color: theme.textSecondary, flexShrink: 0 },
      },
      buildDragNumber({
        id: `${options.id}-x`,
        label: "X",
        labelColor: theme.axisX,
        value: x,
        step: options.step,
        precision: options.precision,
        onChange: (nx) => options.onChange([nx, y, z]),
        theme,
      }),
      buildDragNumber({
        id: `${options.id}-y`,
        label: "Y",
        labelColor: theme.axisY,
        value: y,
        step: options.step,
        precision: options.precision,
        onChange: (ny) => options.onChange([x, ny, z]),
        theme,
      }),
      buildDragNumber({
        id: `${options.id}-z`,
        label: "Z",
        labelColor: theme.axisZ,
        value: z,
        step: options.step,
        precision: options.precision,
        onChange: (nz) => options.onChange([x, y, nz]),
        theme,
      }),
    ],
  };
}

/** Tactile macOS / Studio toggle switch checkbox. */
export function buildCheckbox(options: {
  readonly id: string;
  readonly label: string;
  readonly checked: boolean;
  readonly onChange: (next: boolean) => void;
  readonly theme?: Optional<UiTheme>;
}): UiNode {
  const theme = options.theme ?? darkEditorTheme;
  return {
    id: options.id,
    kind: "button",
    style: {
      width: "100%",
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      gap: 8,
      height: 26,
      padding: [0, 4],
      borderRadius: 6,
      backgroundColor: [0, 0, 0, 0],
      hoverBackgroundColor: theme.bgHover,
    },
    onClick: () => options.onChange(!options.checked),
    children: [
      {
        id: `${options.id}-lbl`,
        kind: "text",
        text: options.label,
        style: { fontSize: theme.fontSizeSm, color: theme.textPrimary },
      },
      {
        id: `${options.id}-box`,
        kind: "box",
        style: {
          position: "relative",
          width: 30,
          height: 16,
          borderRadius: 8,
          backgroundColor: options.checked ? theme.accent : theme.bgInput,
          borderColor: options.checked ? theme.accentHover : theme.border,
          borderWidth: 1,
          flexShrink: 0,
        },
        children: [
          {
            id: `${options.id}-knob`,
            kind: "box",
            style: {
              position: "absolute",
              left: options.checked ? 15 : 2,
              top: 2,
              width: 12,
              height: 12,
              borderRadius: 6,
              backgroundColor: [1, 1, 1, 0.96],
            },
          },
        ],
      },
    ],
  };
}

/** Horizontal profiler timing bar row with tabular monospace readouts. */
export function buildProfilerBar(options: {
  readonly id: string;
  readonly label: string;
  readonly valueMs: number;
  readonly budgetMs?: Optional<number>;
  readonly barWidth?: Optional<number>;
  readonly theme?: Optional<UiTheme>;
}): UiNode {
  const theme = options.theme ?? darkEditorTheme;
  const budget = Math.max(0.1, options.budgetMs ?? 16.67);
  const ratio = Math.max(0.02, Math.min(1, options.valueMs / budget));
  const fillColor: UiColor =
    ratio > 0.85 ? theme.danger : ratio > 0.5 ? theme.warning : theme.success;

  return {
    id: options.id,
    kind: "box",
    style: {
      width: "100%",
      height: 24,
      flexDirection: "row",
      alignItems: "center",
      gap: 12,
      padding: [0, 6],
    },
    children: [
      {
        id: `${options.id}-lbl`,
        kind: "text",
        text: options.label,
        style: {
          width: 146,
          fontSize: theme.fontSizeSm - 1,
          color: theme.textSecondary,
          flexShrink: 0,
        },
      },
      {
        id: `${options.id}-track`,
        kind: "box",
        style: {
          ...(options.barWidth !== undefined ? { width: options.barWidth } : { flexGrow: 1 }),
          height: 7,
          borderRadius: 4,
          backgroundColor: theme.bgInput,
          overflow: "clip",
        },
        children: [
          {
            id: `${options.id}-fill`,
            kind: "box",
            style: {
              width: `${(ratio * 100).toFixed(1)}%` as `${number}%`,
              height: 7,
              borderRadius: 4,
              backgroundColor: fillColor,
            },
          },
        ],
      },
      {
        id: `${options.id}-ms`,
        kind: "text",
        text: `${options.valueMs.toFixed(2)} ms`,
        style: {
          width: 68,
          fontSize: theme.fontSizeSm - 1,
          fontFamily: "mono",
          textAlign: "right",
          color: theme.textPrimary,
          flexShrink: 0,
        },
      },
    ],
  };
}
