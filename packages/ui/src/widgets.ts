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

/**
 * Unified 3-zone studio top bar (Unreal Engine 5 / Unity 6 / Blender 4 layout):
 * left brand + menus, centered transport cluster, right tool & renderer controls, plus
 * elevated shadow-cast dropdown menu overlay.
 */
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
      top: barHeight + 2,
      width: 224,
      padding: 5,
      flexDirection: "column",
      backgroundColor: theme.bgElevated,
      borderColor: theme.border,
      borderWidth: 1,
      borderRadius: theme.radiusMd,
      shadowBlur: 18,
      shadowOffsetY: 6,
      shadowColor: theme.shadowColor,
      topHighlight: 0.06,
      zIndex: 200,
    },
    children: itemNodes,
  };

  return { bar, overlay };
}

/** Scrollable vertical container with wheel support, non-shrinking flow children, and sleek thumb. */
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
  const barWidth = showBar ? 8 : 0;
  const thumbH = showBar
    ? Math.max(
        24,
        Math.round((options.height / Math.max(1, options.contentHeight)) * options.height),
      )
    : 0;
  const trackSpan = Math.max(1, options.height - thumbH);
  const thumbY = showBar ? Math.round((clamped / maxScroll) * trackSpan) : 0;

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
                right: 0,
                top: 0,
                width: barWidth,
                height: options.height,
                backgroundColor: [0, 0, 0, 0.14] as const,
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
                    width: barWidth - 3,
                    height: thumbH,
                    borderRadius: 3,
                    backgroundColor: [0.34, 0.39, 0.48, 0.78] as const,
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
 * Virtualized hierarchical TreeView (Godot 4 SceneTree / Unity 6 Hierarchy / Blender Outliner style).
 * Positions visible rows with exact absolute Y offsets (`i * rowH - clamped`) so row height and
 * inter-row spacing stay mathematically invariant at every scroll offset with O(visibleRows) cost.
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
    ? Math.max(24, Math.round((options.height / Math.max(1, totalH)) * options.height))
    : 0;
  const trackSpan = Math.max(1, options.height - thumbH);
  const thumbY = showBar ? Math.round((clamped / maxScroll) * trackSpan) : 0;

  const firstIdx = Math.max(0, Math.floor(clamped / rowH));
  const visibleCount = Math.ceil(options.height / rowH) + 2;
  const endIdx = Math.min(options.items.length, firstIdx + visibleCount);

  const rows: UiNode[] = [];
  for (let i = firstIdx; i < endIdx; i++) {
    const item = options.items[i] as TreeItemSpec;
    const selected = item.id === options.selectedId;
    const indent = 10 + item.depth * 16;
    const topPx = Math.round(i * rowH - clamped);
    const guideLines: UiNode[] = [];
    for (let d = 0; d < item.depth; d++) {
      guideLines.push({
        id: `${options.id}-guide-${item.id}-${d}`,
        kind: "box",
        style: {
          position: "absolute",
          left: 14 + d * 16,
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
                top: 2,
                width: 2.5,
                height: rowH - 4,
                borderRadius: 1,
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
          gap: 6,
          flexShrink: 1,
        },
        children: [
          ...(item.hasChildren
            ? [
                buildIcon(
                  `${options.id}-caret-${item.id}`,
                  item.expanded ? "chevronDown" : "chevronRight",
                  theme.textMuted,
                  11,
                ),
              ]
            : [
                {
                  id: `${options.id}-caret-pad-${item.id}`,
                  kind: "box" as const,
                  style: { width: 11, height: 11, flexShrink: 0 },
                },
              ]),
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
        left: 0,
        top: topPx,
        width: contentWidth,
        height: rowH,
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        padding: [0, 12, 0, indent],
        backgroundColor: selected
          ? theme.bgSelected
          : i % 2 === 1
            ? theme.bgSurfaceAlt
            : [0, 0, 0, 0],
        hoverBackgroundColor: selected ? theme.bgSelected : theme.bgHover,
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
                right: 0,
                top: 0,
                width: barWidth,
                height: options.height,
                backgroundColor: [0, 0, 0, 0.14] as const,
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
                    width: barWidth - 3,
                    height: thumbH,
                    borderRadius: 3,
                    backgroundColor: [0.34, 0.39, 0.48, 0.78] as const,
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

/** Collapsible Inspector component card with geometric vector chevron and clean header sheen. */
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
          height: 28,
          padding: [0, 10],
          gap: 7,
          flexDirection: "row",
          alignItems: "center",
          backgroundColor: theme.bgHeader,
          hoverBackgroundColor: theme.bgHover,
          topHighlight: 0.04,
        },
        children: [
          buildIcon(
            `${options.id}-chev`,
            options.expanded ? "chevronDown" : "chevronRight",
            theme.textMuted,
            11,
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
                padding: 10,
                gap: 8,
                flexDirection: "column" as const,
                backgroundColor: theme.bgPanel,
              },
              children: [...options.children],
            },
          ]
        : []),
    ],
  };
}

/**
 * Unreal 5 / Blender 4 / Godot 4 horizontal drag-scrub numeric field with optional colored axis
 * indicator bar and tabular monospace digits; Shift reduces sensitivity by 10x.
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
  readonly width?: Optional<number>;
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

  return {
    id: options.id,
    kind: "box",
    interactive: true,
    style: {
      position: "relative",
      ...(options.width !== undefined
        ? { width: options.width }
        : { flexGrow: 1, flexBasis: 0, minWidth: 44 }),
      height: 24,
      flexDirection: "row",
      alignItems: "center",
      gap: 5,
      padding: [0, 6, 0, options.labelColor ? 8 : 6],
      borderRadius: theme.radiusSm,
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
      ...(options.labelColor
        ? [
            {
              id: `${options.id}-strip`,
              kind: "box" as const,
              style: {
                position: "absolute" as const,
                left: 0,
                top: 0,
                width: 3,
                height: 24,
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
      gap: 4,
    },
    children: [
      {
        id: `${options.id}-label`,
        kind: "text",
        text: options.label,
        style: { width: 46, fontSize: theme.fontSizeSm, color: theme.textSecondary, flexShrink: 0 },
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

/** Studio toggle checkbox with crisp vector checkmark. */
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
      flexDirection: "row",
      alignItems: "center",
      gap: 8,
      height: 24,
      padding: [0, 4],
      borderRadius: theme.radiusSm,
      backgroundColor: [0, 0, 0, 0],
      hoverBackgroundColor: theme.bgHover,
    },
    onClick: () => options.onChange(!options.checked),
    children: [
      {
        id: `${options.id}-box`,
        kind: "box",
        style: {
          width: 15,
          height: 15,
          borderRadius: 3,
          backgroundColor: options.checked ? theme.accent : theme.bgInput,
          borderColor: options.checked ? theme.accentHover : theme.border,
          borderWidth: 1,
        },
        ...(options.checked
          ? {
              vectorPaths: [
                {
                  points: [
                    [3.5, 7.6],
                    [6.4, 10.6],
                    [11.4, 4.4],
                  ],
                  width: 1.7,
                  color: [1, 1, 1, 1] as const,
                },
              ],
            }
          : {}),
      },
      {
        id: `${options.id}-lbl`,
        kind: "text",
        text: options.label,
        style: { fontSize: theme.fontSizeSm, color: theme.textPrimary },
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
  const maxW = options.barWidth ?? 200;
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
      justifyContent: "space-between",
      gap: 10,
      padding: [0, 10],
    },
    children: [
      {
        id: `${options.id}-lbl`,
        kind: "text",
        text: options.label,
        style: { width: 170, fontSize: theme.fontSizeSm, color: theme.textSecondary },
      },
      {
        id: `${options.id}-track`,
        kind: "box",
        style: {
          width: maxW,
          height: 8,
          borderRadius: 4,
          backgroundColor: theme.bgInput,
          borderColor: theme.borderSubtle,
          borderWidth: 1,
          overflow: "clip",
        },
        children: [
          {
            id: `${options.id}-fill`,
            kind: "box",
            style: {
              width: Math.round(maxW * ratio),
              height: 8,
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
          width: 72,
          fontSize: theme.fontSizeSm - 1,
          fontFamily: "mono",
          textAlign: "right",
          color: theme.textPrimary,
        },
      },
    ],
  };
}
