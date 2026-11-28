import type { Nullable, Optional } from "@icicle-engine/core";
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

/** Top editor menu bar with optional active dropdown menu overlay. */
export function buildMenuBar(options: {
  readonly id: string;
  readonly menus: readonly MenuSpec[];
  readonly openMenuId: Nullable<string>;
  readonly onToggleMenu: (menuId: Nullable<string>) => void;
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
        padding: [4, 10],
        borderRadius: theme.radiusSm,
        backgroundColor: isOpen ? theme.bgSelected : [0, 0, 0, 0],
        hoverBackgroundColor: theme.bgHover,
        color: theme.textPrimary,
        fontSize: theme.fontSizeSm,
      },
      onClick: () => options.onToggleMenu(isOpen ? null : menu.id),
    });
  });

  const bar: UiNode = {
    id: options.id,
    kind: "box",
    style: {
      width: "100%",
      height: 30,
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      padding: [3, 8],
      backgroundColor: theme.bgHeader,
      borderColor: theme.borderSubtle,
      borderWidth: 1,
    },
    children: [
      {
        id: `${options.id}-left`,
        kind: "box",
        style: { flexDirection: "row", alignItems: "center", gap: 4 },
        children: menuButtons,
      },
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
        style: { width: "100%", height: 1, backgroundColor: theme.borderSubtle, margin: [3, 0] },
      };
    }
    const prefix = item.checked ? "[x] " : "";
    const rightText = item.shortcut ?? "";
    return {
      id: `${options.id}-item-${item.id}`,
      kind: "button",
      disabled: item.disabled,
      style: {
        width: "100%",
        height: 24,
        padding: [4, 10],
        flexDirection: "row",
        justifyContent: "space-between",
        alignItems: "center",
        borderRadius: theme.radiusSm,
        backgroundColor: [0, 0, 0, 0],
        hoverBackgroundColor: theme.bgSelected,
      },
      children: [
        {
          id: `${options.id}-item-lbl-${item.id}`,
          kind: "text",
          text: `${prefix}${item.label}`,
          style: {
            fontSize: theme.fontSizeSm,
            color: item.disabled ? theme.textMuted : theme.textPrimary,
          },
        },
        ...(rightText
          ? [
              {
                id: `${options.id}-item-sc-${item.id}`,
                kind: "text" as const,
                text: rightText,
                style: { fontSize: theme.fontSizeSm, color: theme.textMuted },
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

  const overlay: UiNode = {
    id: `${options.id}-dropdown-${openMenu.id}`,
    kind: "box",
    style: {
      position: "absolute",
      left: 8 + openIndex * 66,
      top: 30,
      width: 210,
      padding: 4,
      flexDirection: "column",
      backgroundColor: theme.bgPanel,
      borderColor: theme.border,
      borderWidth: 1,
      borderRadius: theme.radiusSm,
      zIndex: 200,
    },
    children: itemNodes,
  };

  return { bar, overlay };
}

/** Scrollable vertical container with wheel support and a draggable scrollbar thumb. */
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
        20,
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
      options.onScroll(Math.max(0, Math.min(maxScroll, clamped - ev.dy * 32)));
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
                backgroundColor: theme.bgHeader,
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
                    width: barWidth - 2,
                    height: thumbH,
                    borderRadius: 3,
                    backgroundColor: theme.border,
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
}

/**
 * Virtualized hierarchical TreeView (Godot SceneTree / Unity Hierarchy style) supporting
 * thousands of rows in O(visibleRows) layout & draw cost.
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
  const firstIdx = Math.max(0, Math.floor(clamped / rowH));
  const visibleCount = Math.ceil(options.height / rowH) + 2;
  const endIdx = Math.min(options.items.length, firstIdx + visibleCount);

  const rows: UiNode[] = [];
  if (firstIdx > 0) {
    rows.push({
      id: `${options.id}-top-spacer`,
      kind: "box",
      style: { width: "100%", height: firstIdx * rowH },
    });
  }

  for (let i = firstIdx; i < endIdx; i++) {
    const item = options.items[i] as TreeItemSpec;
    const selected = item.id === options.selectedId;
    const indent = 8 + item.depth * 14;
    const caret = item.hasChildren ? (item.expanded ? "v " : "> ") : "  ";
    rows.push({
      id: `${options.id}-row-${item.id}`,
      kind: "button",
      style: {
        width: "100%",
        height: rowH,
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        padding: [2, 8, 2, indent],
        backgroundColor: selected
          ? theme.bgSelected
          : i % 2 === 1
            ? theme.bgSurfaceAlt
            : [0, 0, 0, 0],
        hoverBackgroundColor: selected ? theme.bgSelected : theme.bgHover,
      },
      children: [
        {
          id: `${options.id}-lbl-${item.id}`,
          kind: "text",
          text: `${caret}${item.label}`,
          style: {
            fontSize: theme.fontSizeSm,
            color: selected ? theme.textPrimary : theme.textSecondary,
          },
        },
        ...(item.badge
          ? [
              {
                id: `${options.id}-badge-${item.id}`,
                kind: "text" as const,
                text: item.badge,
                style: { fontSize: theme.fontSizeSm - 1, color: theme.textMuted },
              },
            ]
          : []),
      ],
      onClick: () => {
        if (item.hasChildren && options.onToggleExpand && selected) {
          options.onToggleExpand(item.id);
        }
        options.onSelect(item.id);
      },
    });
  }

  return buildScrollView({
    id: options.id,
    width: options.width,
    height: options.height,
    contentHeight: totalH,
    scrollY: clamped,
    onScroll: options.onScroll,
    children: rows,
    theme,
  });
}

/** Collapsible Inspector component header + body section. */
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
      borderRadius: theme.radiusSm,
      margin: [0, 0, 6, 0],
    },
    children: [
      {
        id: `${options.id}-header`,
        kind: "button",
        text: `${options.expanded ? "v" : ">"} ${options.title}`,
        style: {
          width: "100%",
          height: 26,
          padding: [5, 8],
          backgroundColor: theme.bgHeader,
          hoverBackgroundColor: theme.bgHover,
          color: theme.textPrimary,
          fontSize: theme.fontSizeSm,
        },
        onClick: options.onToggle,
      },
      ...(options.expanded
        ? [
            {
              id: `${options.id}-body`,
              kind: "box" as const,
              style: {
                width: "100%" as const,
                padding: 8,
                gap: 6,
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
 * Dear ImGui / egui / Unreal-style horizontal drag-scrub numeric field.
 * Dragging horizontally adjusts the value smoothly; Shift lowers sensitivity by 10x.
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
      width: options.width ?? 74,
      height: 22,
      flexDirection: "row",
      alignItems: "center",
      gap: 4,
      padding: [2, 6],
      borderRadius: theme.radiusSm,
      backgroundColor: theme.bgInput,
      hoverBackgroundColor: theme.bgHover,
      borderColor: theme.border,
      borderWidth: 1,
      cursor: "ew-resize",
    },
    onDrag: (ev) => {
      const fine = (ev.modifiers & 1) !== 0 ? 0.1 : 1.0;
      options.onChange(clampVal(options.value + ev.dx * step * fine));
    },
    children: [
      ...(options.label
        ? [
            {
              id: `${options.id}-lbl`,
              kind: "text" as const,
              text: options.label,
              style: {
                fontSize: theme.fontSizeSm,
                color: options.labelColor ?? theme.textMuted,
              },
            },
          ]
        : []),
      {
        id: `${options.id}-val`,
        kind: "text",
        text: options.value.toFixed(precision),
        style: { fontSize: theme.fontSizeSm, color: theme.textPrimary },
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
        style: { width: 64, fontSize: theme.fontSizeSm, color: theme.textSecondary },
      },
      buildDragNumber({
        id: `${options.id}-x`,
        label: "X",
        labelColor: theme.axisX,
        value: x,
        step: options.step,
        precision: options.precision,
        width: 68,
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
        width: 68,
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
        width: 68,
        onChange: (nz) => options.onChange([x, y, nz]),
        theme,
      }),
    ],
  };
}

/** Editor checkbox / toggle widget. */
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
      height: 22,
      padding: [2, 4],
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
          width: 14,
          height: 14,
          borderRadius: 3,
          backgroundColor: options.checked ? theme.accent : theme.bgInput,
          borderColor: options.checked ? theme.accentHover : theme.border,
          borderWidth: 1,
        },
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

/** Horizontal profiler timing bar row for GPU pass / CPU schedule breakdowns. */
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
  const maxW = options.barWidth ?? 180;
  const fillColor: UiColor =
    ratio > 0.85 ? theme.danger : ratio > 0.5 ? theme.warning : theme.success;

  return {
    id: options.id,
    kind: "box",
    style: {
      width: "100%",
      height: 20,
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      gap: 8,
      padding: [1, 6],
    },
    children: [
      {
        id: `${options.id}-lbl`,
        kind: "text",
        text: options.label,
        style: { width: 160, fontSize: theme.fontSizeSm, color: theme.textSecondary },
      },
      {
        id: `${options.id}-track`,
        kind: "box",
        style: {
          width: maxW,
          height: 10,
          borderRadius: 3,
          backgroundColor: theme.bgInput,
          overflow: "clip",
        },
        children: [
          {
            id: `${options.id}-fill`,
            kind: "box",
            style: {
              width: Math.round(maxW * ratio),
              height: 10,
              borderRadius: 3,
              backgroundColor: fillColor,
            },
          },
        ],
      },
      {
        id: `${options.id}-ms`,
        kind: "text",
        text: `${options.valueMs.toFixed(2)} ms`,
        style: { width: 64, fontSize: theme.fontSizeSm, color: theme.textPrimary },
      },
    ],
  };
}
