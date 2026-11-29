import type { Optional } from "@icicle-engine/core";
import { buildIcon, type EditorIconName } from "./icons.ts";
import type { LayoutRect } from "./layout.ts";
import type { DesignTokens } from "./tokens/tokens.ts";
import type { UiNode, UiTooltip } from "./ui-tree.ts";

export type DockDirection = "horizontal" | "vertical";
export type DockDropZone = "center" | "left" | "right" | "top" | "bottom";

export interface DockTab {
  readonly id: string;
  readonly title: string;
  readonly icon?: Optional<EditorIconName>;
  readonly tooltip?: Optional<UiTooltip>;
  readonly closable?: Optional<boolean>;
}

export interface DockTabsNode {
  readonly kind: "tabs";
  readonly id: string;
  readonly tabs: readonly DockTab[];
  readonly activeTabId: string;
  /** When true, leaves the panel content background transparent so a 3D viewport shines through. */
  readonly transparentBody?: Optional<boolean>;
}

export interface DockSplitNode {
  readonly kind: "split";
  readonly id: string;
  readonly direction: DockDirection;
  /** Ratio `[0.1, 0.9]` allocated to `first`. */
  readonly ratio: number;
  readonly first: DockNode;
  readonly second: DockNode;
}

export type DockNode = DockTabsNode | DockSplitNode;

export interface DockLayoutResult {
  readonly uiNode: UiNode;
  /** Computed screen-space rectangles of each active tab's body area (keyed by tab id). */
  readonly contentRects: ReadonlyMap<string, LayoutRect>;
}

function clampRatio(r: number): number {
  return Math.max(0.1, Math.min(0.9, r));
}

/** Updates a split node's ratio immutably by id. */
export function setDockSplitRatio(root: DockNode, splitId: string, ratio: number): DockNode {
  if (root.kind === "tabs") return root;
  const clamped = clampRatio(ratio);
  if (root.id === splitId) {
    return { ...root, ratio: clamped };
  }
  const first = setDockSplitRatio(root.first, splitId, clamped);
  const second = setDockSplitRatio(root.second, splitId, clamped);
  if (first === root.first && second === root.second) return root;
  return { ...root, first, second };
}

/** Switches the active tab inside a tab group by group id. */
export function setDockActiveTab(root: DockNode, groupId: string, tabId: string): DockNode {
  if (root.kind === "tabs") {
    if (root.id !== groupId) return root;
    if (!root.tabs.some((t) => t.id === tabId)) return root;
    return { ...root, activeTabId: tabId };
  }
  const first = setDockActiveTab(root.first, groupId, tabId);
  const second = setDockActiveTab(root.second, groupId, tabId);
  if (first === root.first && second === root.second) return root;
  return { ...root, first, second };
}

/** Closes a tab by id, collapsing empty splits cleanly. */
export function closeDockTab(root: DockNode, tabId: string): Optional<DockNode> {
  if (root.kind === "tabs") {
    const nextTabs = root.tabs.filter((t) => t.id !== tabId);
    if (nextTabs.length === root.tabs.length) return root;
    if (nextTabs.length === 0) return undefined;
    const activeTabId = nextTabs.some((t) => t.id === root.activeTabId)
      ? root.activeTabId
      : (nextTabs[0] as DockTab).id;
    return { ...root, tabs: nextTabs, activeTabId };
  }
  const first = closeDockTab(root.first, tabId);
  const second = closeDockTab(root.second, tabId);
  if (!first) return second;
  if (!second) return first;
  if (first === root.first && second === root.second) return root;
  return { ...root, first, second };
}

function findTab(root: DockNode, tabId: string): Optional<DockTab> {
  if (root.kind === "tabs") return root.tabs.find((t) => t.id === tabId);
  return findTab(root.first, tabId) ?? findTab(root.second, tabId);
}

/** Moves an existing tab to a target group (either adding as a sibling tab or splitting the target). */
export function moveDockTab(
  root: DockNode,
  tabId: string,
  targetGroupId: string,
  zone: DockDropZone,
): DockNode {
  const tab = findTab(root, tabId);
  if (!tab) return root;
  const without = closeDockTab(root, tabId);
  if (!without) return root;

  const insert = (node: DockNode): DockNode => {
    if (node.kind === "tabs") {
      if (node.id !== targetGroupId) return node;
      if (zone === "center") {
        return { ...node, tabs: [...node.tabs, tab], activeTabId: tab.id };
      }
      const direction: DockDirection =
        zone === "left" || zone === "right" ? "horizontal" : "vertical";
      const newGroup: DockTabsNode = {
        kind: "tabs",
        id: `${targetGroupId}.${tab.id}.group`,
        tabs: [tab],
        activeTabId: tab.id,
      };
      const putFirst = zone === "left" || zone === "top";
      return {
        kind: "split",
        id: `${targetGroupId}.${tab.id}.split`,
        direction,
        ratio: putFirst ? 0.35 : 0.65,
        first: putFirst ? newGroup : node,
        second: putFirst ? node : newGroup,
      };
    }
    const first = insert(node.first);
    const second = insert(node.second);
    if (first === node.first && second === node.second) return node;
    return { ...node, first, second };
  };

  return insert(without);
}

export interface BuildDockUiOptions {
  readonly root: DockNode;
  readonly bounds: LayoutRect;
  readonly t: DesignTokens;
  /** Renders the body children for a given active tab id inside its computed body rectangle. */
  readonly renderPanel: (tabId: string, rect: LayoutRect) => readonly UiNode[];
  /** Invoked whenever the user drags a splitter, switches tabs, or closes a tab. */
  readonly onChange: (nextRoot: DockNode) => void;
}

/**
 * Builds an Unreal Slate-style interactive docking workspace (`UiNode` tree) with live draggable
 * splitters, tabbed headers, transparent 3D viewport cutouts, and exact body rectangles.
 */
export function buildDockUi(options: BuildDockUiOptions): DockLayoutResult {
  const { t } = options;
  const contentRects = new Map<string, LayoutRect>();

  const buildNode = (node: DockNode, rect: LayoutRect): UiNode => {
    if (node.kind === "split") {
      const splitPx = t.size.island.gap;
      const isHoriz = node.direction === "horizontal";
      const total = Math.max(1, (isHoriz ? rect.width : rect.height) - splitPx);
      const firstLen = Math.round(total * clampRatio(node.ratio));
      const secondLen = Math.max(0, total - firstLen);

      const firstRect: LayoutRect = isHoriz
        ? { x: rect.x, y: rect.y, width: firstLen, height: rect.height }
        : { x: rect.x, y: rect.y, width: rect.width, height: firstLen };
      const splitterRect: LayoutRect = isHoriz
        ? { x: rect.x + firstLen, y: rect.y, width: splitPx, height: rect.height }
        : { x: rect.x, y: rect.y + firstLen, width: rect.width, height: splitPx };
      const secondRect: LayoutRect = isHoriz
        ? { x: rect.x + firstLen + splitPx, y: rect.y, width: secondLen, height: rect.height }
        : { x: rect.x, y: rect.y + firstLen + splitPx, width: rect.width, height: secondLen };

      const splitterNode: UiNode = {
        id: `dock-split-${node.id}`,
        kind: "box",
        interactive: true,
        style: {
          position: "absolute",
          left: splitterRect.x - rect.x,
          top: splitterRect.y - rect.y,
          width: splitterRect.width,
          height: splitterRect.height,
          backgroundColor: t.color.surface.app,
          hoverBackgroundColor: t.color.accent.base,
          activeBackgroundColor: t.color.accent.base,
          cursor: isHoriz ? "ew-resize" : "ns-resize",
        },
        onDrag: (ev) => {
          const nextRatio = isHoriz
            ? (ev.x - rect.x) / Math.max(1, rect.width)
            : (ev.y - rect.y) / Math.max(1, rect.height);
          options.onChange(setDockSplitRatio(options.root, node.id, nextRatio));
        },
      };

      const firstUi = buildNode(node.first, firstRect);
      const secondUi = buildNode(node.second, secondRect);
      firstUi.style = {
        ...firstUi.style,
        position: "absolute",
        left: firstRect.x - rect.x,
        top: firstRect.y - rect.y,
        width: firstRect.width,
        height: firstRect.height,
      };
      secondUi.style = {
        ...secondUi.style,
        position: "absolute",
        left: secondRect.x - rect.x,
        top: secondRect.y - rect.y,
        width: secondRect.width,
        height: secondRect.height,
      };

      return {
        id: `dock-container-${node.id}`,
        kind: "box",
        style: {
          position: "relative",
          width: rect.width,
          height: rect.height,
        },
        children: [firstUi, secondUi, splitterNode],
      };
    }

    const headerH = t.size.tab;
    const bodyRect: LayoutRect = {
      x: rect.x,
      y: rect.y + headerH,
      width: rect.width,
      height: Math.max(0, rect.height - headerH),
    };
    contentRects.set(node.activeTabId, bodyRect);

    const tabNodes: UiNode[] = node.tabs.map((tab) => {
      const isActive = tab.id === node.activeTabId;
      const children: UiNode[] = [
        ...(isActive
          ? [
              {
                id: `dock-tab-accent-${node.id}-${tab.id}`,
                kind: "box" as const,
                style: {
                  position: "absolute" as const,
                  left: 4,
                  right: 4,
                  top: 0,
                  height: 1.5,
                  borderRadius: t.radius.xs,
                  backgroundColor: t.color.accent.base,
                },
              },
            ]
          : []),
        ...(tab.icon
          ? [
              buildIcon(
                `dock-tab-ic-${node.id}-${tab.id}`,
                tab.icon,
                isActive ? t.color.accent.text : t.color.text.tertiary,
                10,
              ),
            ]
          : []),
        {
          id: `dock-tab-label-${node.id}-${tab.id}`,
          kind: "text",
          text: tab.title,
          style: {
            fontSize: t.type.body.fontSize,
            fontWeight: isActive ? "semibold" : "normal",
            color: isActive ? t.color.text.primary : t.color.text.tertiary,
          },
        },
      ];
      if (tab.closable) {
        children.push({
          id: `dock-tab-close-${node.id}-${tab.id}`,
          kind: "button",
          style: {
            width: 14,
            height: 14,
            borderRadius: t.radius.xs,
            alignItems: "center",
            justifyContent: "center",
            backgroundColor: [0, 0, 0, 0],
            hoverBackgroundColor: t.color.state.hover,
          },
          children: [
            buildIcon(`dock-tab-close-ic-${node.id}-${tab.id}`, "close", t.color.text.tertiary, 8),
          ],
          onClick: () => {
            const next = closeDockTab(options.root, tab.id);
            if (next) options.onChange(next);
          },
        });
      }
      return {
        id: `dock-tab-${node.id}-${tab.id}`,
        kind: "button",
        ...(tab.tooltip ? { tooltip: tab.tooltip } : {}),
        style: {
          position: "relative",
          flexDirection: "row",
          alignItems: "center",
          gap: 5,
          height: isActive ? headerH - 2 : headerH - 4,
          padding: [0, 9],
          borderRadius: t.radius.sm,
          backgroundColor: isActive ? t.color.surface.panel : [0, 0, 0, 0],
          hoverBackgroundColor: isActive ? t.color.surface.panel : t.color.state.hover,
          ...(isActive ? { topHighlight: 0.055 } : {}),
        },
        children,
        onClick: () => {
          if (!isActive) options.onChange(setDockActiveTab(options.root, node.id, tab.id));
        },
      };
    });

    const headerNode: UiNode = {
      id: `dock-header-${node.id}`,
      kind: "box",
      style: {
        position: "relative",
        width: rect.width,
        height: headerH,
        flexDirection: "row",
        alignItems: "end",
        gap: 2,
        padding: [0, 4, 0, 4],
        backgroundColor: t.color.surface.app,
        overflow: "clip",
      },
      children: [
        {
          id: `dock-header-line-${node.id}`,
          kind: "box",
          style: {
            position: "absolute",
            left: 0,
            bottom: 0,
            width: "100%",
            height: 1,
            backgroundColor: t.color.border.subtle,
          },
        },
        ...tabNodes,
      ],
    };

    const bodyChildren = options.renderPanel(node.activeTabId, bodyRect);
    const bodyNode: UiNode = {
      id: `dock-body-${node.id}`,
      kind: "box",
      style: {
        position: "relative",
        width: rect.width,
        height: bodyRect.height,
        backgroundColor: node.transparentBody ? [0, 0, 0, 0] : t.color.surface.panel,
        overflow: "clip",
        flexDirection: "column",
      },
      children: [...bodyChildren],
    };

    return {
      id: `dock-group-${node.id}`,
      kind: "box",
      style: {
        width: rect.width,
        height: rect.height,
        flexDirection: "column",
        overflow: "clip",
      },
      children: [headerNode, bodyNode],
    };
  };

  const uiNode = buildNode(options.root, options.bounds);
  uiNode.style = {
    ...uiNode.style,
    position: "absolute",
    left: options.bounds.x,
    top: options.bounds.y,
    width: options.bounds.width,
    height: options.bounds.height,
  };
  return { uiNode, contentRects };
}
