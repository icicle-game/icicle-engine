import type { Nullable, Optional } from "@icicle-engine/core";
import { buildIcon, type EditorIconName } from "./icons.ts";
import { darkEditorTheme, type UiTheme } from "./theme.ts";
import type { UiColor, UiDragEvent, UiNode, UiTooltip } from "./ui-tree.ts";

export interface MenuItemSpec {
  readonly id: string;
  readonly label: string;
  readonly tooltip?: Optional<UiTooltip>;
  readonly shortcut?: Optional<string>;
  readonly checked?: Optional<boolean>;
  readonly disabled?: Optional<boolean>;
  readonly separator?: Optional<boolean>;
  readonly onSelect?: Optional<() => void>;
}

export interface MenuSpec {
  readonly id: string;
  readonly label: string;
  readonly tooltip?: Optional<UiTooltip>;
  readonly items: readonly MenuItemSpec[];
}

/** Unified top bar / menu bar with brand, menus, extra left/center/right slots, drag support, and dropdown overlay. */
export function buildMenuBar(options: {
  readonly id: string;
  readonly menus: readonly MenuSpec[];
  readonly openMenuId: Nullable<string>;
  readonly onToggleMenu: (menuId: Nullable<string>) => void;
  readonly height?: Optional<number>;
  readonly brandNode?: Optional<UiNode>;
  readonly leftExtra?: Optional<readonly UiNode[]>;
  readonly centerItems?: Optional<readonly UiNode[]>;
  readonly centerAbsolute?: Optional<UiNode>;
  readonly rightItems?: Optional<readonly UiNode[]>;
  readonly bottomLine?: Optional<UiNode>;
  readonly onBarPointerDown?: Optional<() => void>;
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
      ...(menu.tooltip ? { tooltip: menu.tooltip } : {}),
      style: {
        height: 20,
        padding: [0, 7],
        borderRadius: 3,
        backgroundColor: isOpen ? theme.bgSelected : [0, 0, 0, 0],
        hoverBackgroundColor: isOpen ? theme.bgSelected : theme.bgHover,
        color: isOpen ? [1, 1, 1, 1] : theme.textSecondary,
        fontSize: theme.fontSizeSm - 0.5,
        fontWeight: "normal",
      },
      onClick: () => options.onToggleMenu(isOpen ? null : menu.id),
    });
  });

  const barHeight = options.height ?? 24;
  const bar: UiNode = {
    id: options.id,
    kind: "box",
    ...(options.onBarPointerDown
      ? {
          interactive: true,
          onPointerDown: (ev) => {
            if (ev.button === 0) options.onBarPointerDown?.();
          },
        }
      : {}),
    style: {
      position: "relative",
      width: "100%",
      height: barHeight,
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      padding: [0, 8, 0, 8],
      backgroundColor: theme.bgHeader,
    },
    children: [
      ...(options.bottomLine ? [options.bottomLine] : []),
      {
        id: `${options.id}-left`,
        kind: "box",
        style: { flexDirection: "row", alignItems: "center", gap: 3 },
        children: [
          ...(options.brandNode ? [options.brandNode] : []),
          ...menuButtons,
          ...(options.leftExtra ?? []),
        ],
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
      ...(options.centerAbsolute ? [options.centerAbsolute] : []),
      {
        id: `${options.id}-right`,
        kind: "box",
        style: { flexDirection: "row", alignItems: "center", gap: 4 },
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
      ...(item.tooltip ? { tooltip: item.tooltip } : {}),
      style: {
        width: "100%",
        height: 22,
        padding: [0, 8],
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

  let leftOffset = options.brandNode ? 68 : 8;
  for (let i = 0; i < openIndex; i++) {
    const prev = options.menus[i];
    leftOffset += Math.max(36, Math.round((prev?.label.length ?? 4) * 6.0 + 16)) + 3;
  }
  const overlay: UiNode = {
    id: `${options.id}-dropdown-${openMenu.id}`,
    kind: "box",
    style: {
      position: "absolute",
      left: leftOffset,
      top: barHeight + 1,
      width: 204,
      padding: 4,
      flexDirection: "column",
      backgroundColor: theme.bgElevated,
      borderColor: theme.border,
      borderWidth: 1,
      borderRadius: theme.radiusMd,
      topHighlight: 0.045,
      shadowBlur: 16,
      shadowOffsetY: 5,
      shadowColor: theme.shadowColor,
      zIndex: 360,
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
                right: 3,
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
                    left: 0,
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

  const rows: UiNode[] = [];
  for (let i = firstIdx; i < endIdx; i++) {
    const item = options.items[i] as TreeItemSpec;
    const selected = item.id === options.selectedId;
    const indent = 8 + item.depth * 14;
    const topPx = Math.round(i * rowH - clamped);
    const pillH = Math.max(1, rowH - 1);
    const guideLines: UiNode[] = [];
    for (let d = 0; d < item.depth; d++) {
      guideLines.push({
        id: `${options.id}-guide-${item.id}-${d}`,
        kind: "box",
        style: {
          position: "absolute",
          left: 9 + d * 14,
          top: 0,
          width: 1,
          height: pillH,
          backgroundColor: theme.borderSubtle,
        },
      });
    }

    const rowChildren: UiNode[] = [
      ...guideLines,
      {
        id: `${options.id}-left-${item.id}`,
        kind: "box",
        style: {
          flexDirection: "row",
          alignItems: "center",
          gap: 5,
          flexShrink: 1,
        },
        children: [
          ...(item.hasChildren
            ? [
                buildIcon(
                  `${options.id}-caret-${item.id}`,
                  item.expanded ? "chevronDown" : "chevronRight",
                  selected ? [1, 1, 1, 0.9] : theme.textMuted,
                  8,
                ),
              ]
            : []),
          ...(item.icon
            ? [
                buildIcon(
                  `${options.id}-ic-${item.id}`,
                  item.icon,
                  selected ? [1, 1, 1, 0.95] : (item.iconColor ?? theme.textSecondary),
                  10.5,
                ),
              ]
            : []),
          {
            id: `${options.id}-lbl-${item.id}`,
            kind: "text",
            text: item.label,
            style: {
              fontSize: theme.fontSizeSm - 0.5,
              fontWeight: selected ? "semibold" : "normal",
              color: selected ? [1, 1, 1, 1] : theme.textPrimary,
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
                color: selected ? ([1, 1, 1, 0.8] as const) : theme.textMuted,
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
        left: 4,
        top: topPx,
        width: Math.max(0, contentWidth - 8),
        height: pillH,
        borderRadius: 3,
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        padding: [0, 6, 0, Math.max(4, indent - 3)],
        backgroundColor: selected
          ? theme.bgSelected
          : i % 2 === 1
            ? theme.bgSurfaceAlt
            : [0, 0, 0, 0],
        hoverBackgroundColor: selected ? theme.bgSelected : theme.bgHover,
        ...(selected ? { topHighlight: 0.05 } : {}),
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

/** Unity 6-style flat Inspector Component foldout with single 1px top hairline & component icon. */
export function buildCollapsibleSection(options: {
  readonly id: string;
  readonly title: string;
  readonly tooltip?: Optional<UiTooltip>;
  readonly icon?: Optional<EditorIconName>;
  readonly iconColor?: Optional<UiColor>;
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
      backgroundColor: theme.bgPanel,
      flexShrink: 0,
    },
    children: [
      {
        id: `${options.id}-top-line`,
        kind: "box",
        style: { width: "100%", height: 1, backgroundColor: theme.border },
      },
      {
        id: `${options.id}-header`,
        kind: "button",
        ...(options.tooltip ? { tooltip: options.tooltip } : {}),
        style: {
          position: "relative",
          width: "100%",
          height: 22,
          padding: [0, 8],
          gap: 5,
          flexDirection: "row",
          alignItems: "center",
          backgroundColor: theme.bgSurface,
          hoverBackgroundColor: theme.bgHover,
          topHighlight: 0.035,
        },
        children: [
          {
            id: `${options.id}-hdr-line`,
            kind: "box",
            style: {
              position: "absolute",
              left: 0,
              bottom: 0,
              width: "100%",
              height: 1,
              backgroundColor: theme.borderSubtle,
            },
          },
          buildIcon(
            `${options.id}-chev`,
            options.expanded ? "chevronDown" : "chevronRight",
            theme.textMuted,
            8,
          ),
          ...(options.icon
            ? [
                buildIcon(
                  `${options.id}-ic`,
                  options.icon,
                  options.iconColor ?? theme.accentHover,
                  10.5,
                ),
              ]
            : []),
          {
            id: `${options.id}-title`,
            kind: "text",
            text: options.title,
            style: {
              fontSize: theme.fontSizeSm - 0.5,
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
                padding: [6, 8, 7, 10] as const,
                gap: 4,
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
  readonly tooltip?: Optional<UiTooltip>;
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

  const hasAxisBar = options.labelColor !== undefined;

  return {
    id: options.id,
    kind: "box",
    interactive: true,
    ...(options.tooltip ? { tooltip: options.tooltip } : {}),
    style: {
      position: "relative",
      ...(options.width !== undefined
        ? { width: options.width, flexShrink: 0 }
        : { flexGrow: 1, flexBasis: 0, minWidth: 42 }),
      height: 19,
      flexDirection: "row",
      alignItems: "center",
      justifyContent: hasRange && options.label ? "space-between" : "start",
      gap: 4,
      padding: hasAxisBar ? [0, 5, 0, 7] : [0, 5],
      borderRadius: 3,
      backgroundColor: theme.bgInput,
      hoverBackgroundColor: theme.bgHover,
      borderColor: theme.border,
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
                backgroundColor: [theme.accent[0], theme.accent[1], theme.accent[2], 0.24] as const,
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
                          width: 1.5,
                          height: "100%" as const,
                          backgroundColor: theme.accent,
                        },
                      },
                    ]
                  : undefined,
            },
          ]
        : []),
      ...(hasAxisBar && options.labelColor
        ? [
            {
              id: `${options.id}-axisbar`,
              kind: "box" as const,
              style: {
                position: "absolute" as const,
                left: 1,
                top: 2,
                bottom: 2,
                width: 2,
                borderRadius: 1,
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
                fontSize: hasAxisBar ? 9 : theme.fontSizeXs,
                fontWeight: "semibold" as const,
                color: options.labelColor ?? theme.textMuted,
              },
            },
          ]
        : []),
      {
        id: `${options.id}-val`,
        kind: "text",
        text: options.value.toFixed(precision),
        style: {
          fontSize: theme.fontSizeXs + 0.5,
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
  readonly tooltip?: Optional<UiTooltip>;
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
    ...(options.tooltip ? { tooltip: options.tooltip } : {}),
    style: {
      width: "100%",
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      gap: 4,
    },
    children: [
      {
        id: `${options.id}-label`,
        kind: "text",
        text: options.label,
        style: {
          width: 46,
          fontSize: theme.fontSizeSm - 0.5,
          color: theme.textSecondary,
          flexShrink: 0,
        },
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

/** Unity 6-style crisp square Inspector checkbox. */
export function buildCheckbox(options: {
  readonly id: string;
  readonly label: string;
  readonly tooltip?: Optional<UiTooltip>;
  readonly checked: boolean;
  readonly onChange: (next: boolean) => void;
  readonly theme?: Optional<UiTheme>;
}): UiNode {
  const theme = options.theme ?? darkEditorTheme;
  return {
    id: options.id,
    kind: "button",
    ...(options.tooltip ? { tooltip: options.tooltip } : {}),
    style: {
      width: "100%",
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      gap: 8,
      height: 20,
      padding: [0, 2],
      borderRadius: 3,
      backgroundColor: [0, 0, 0, 0],
      hoverBackgroundColor: theme.bgHover,
    },
    onClick: () => options.onChange(!options.checked),
    children: [
      {
        id: `${options.id}-lbl`,
        kind: "text",
        text: options.label,
        style: { fontSize: theme.fontSizeSm - 0.5, color: theme.textSecondary },
      },
      {
        id: `${options.id}-box`,
        kind: "box",
        style: {
          width: 13,
          height: 13,
          borderRadius: 3,
          backgroundColor: options.checked ? theme.accent : theme.bgInput,
          borderColor: options.checked ? theme.accentHover : theme.border,
          borderWidth: 1,
          alignItems: "center",
          justifyContent: "center",
          flexShrink: 0,
          ...(options.checked ? { topHighlight: 0.09 } : {}),
        },
        vectorPaths: options.checked
          ? [
              {
                points: [
                  [2.8, 6.6],
                  [5.3, 9.2],
                  [10.2, 3.8],
                ],
                width: 1.5,
                color: [1, 1, 1, 1],
              },
            ]
          : undefined,
      },
    ],
  };
}

/** Horizontal profiler timing bar row with tabular monospace readouts. */
export function buildProfilerBar(options: {
  readonly id: string;
  readonly label: string;
  readonly tooltip?: Optional<UiTooltip>;
  readonly valueMs: number;
  readonly budgetMs?: Optional<number>;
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
    ...(options.tooltip ? { tooltip: options.tooltip } : {}),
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
          flexGrow: 1,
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
