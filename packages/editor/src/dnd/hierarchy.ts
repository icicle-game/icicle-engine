import type { EntityRef, JsonValue, Optional } from "@icicle-engine/core";
import type { DesignTokens, UiDrag, UiDrop, UiNode } from "@icicle-engine/ui";
import type { CommandOutcome } from "../commands/registry.ts";
import type { UndoStack } from "../undo.ts";
import { placeable } from "./drop-recipes.ts";
import {
  type DropPointer,
  type DropRow,
  type HierarchyDrop,
  hierarchyDrop,
} from "./hierarchy-drop.ts";
import { assetsOf, entitiesOf, entitiesPayload } from "./payloads.ts";

export interface HierarchyDndOptions {
  /** The rows shown, in Hierarchy order. */
  readonly rows: () => readonly DropRow[];
  /** The Entity of a row's id, as the protocol names it. */
  readonly ref: (id: string) => EntityRef;
  /** Where window point `at` is over the rows; nothing outside them. */
  readonly pointer: (at: readonly [number, number]) => Optional<DropPointer>;
  /** The Selection's Scene Ids in Hierarchy order. */
  readonly selection: () => readonly string[];
  readonly select: (sceneIds: readonly string[]) => void;
  /** Whether Shift is held, which keeps the local rather than the world placement. */
  readonly shift: () => boolean;
  /** Whether Ctrl is held, which drops copies of the Entities and leaves them where they are. */
  readonly copy: () => boolean;
  /** Runs an Editor Command as a drop does. */
  readonly run: (id: string, args: JsonValue) => Promise<CommandOutcome>;
  readonly undo: UndoStack;
  /** Whether the rows take Assets; Entities drop all the same. */
  readonly assets?: Optional<() => boolean>;
}

/**
 * Drag and drop in the Hierarchy: a row drags its Entity, or the whole Selection when it is
 * selected; the row list takes Entities, which move with `entity.move-to`, and Assets, which
 * place with `assets.place`. Feedback is the `HierarchyDrop` the list draws: its insertion line,
 * or the drop-target state on the row a drop goes into.
 */
export interface HierarchyDnd {
  /** The drag of a row; nothing for a row in a Scene Instance's subtree, which does not move. */
  rowDrag(row: DropRow, label: string): Optional<UiDrag>;
  /** The drop target of the row list, the blank below the last row included. */
  readonly listDrop: UiDrop;
}

export function hierarchyDnd(options: HierarchyDndOptions): HierarchyDnd {
  const dropAt = (dragged: readonly string[], at: readonly [number, number]) => {
    const pointer = options.pointer(at);
    return pointer ? hierarchyDrop(options.rows(), dragged, pointer) : null;
  };
  const placing = (payload: Parameters<UiDrop["accept"]>[0]) => {
    if (options.assets?.() === false) return undefined;
    const assets = assetsOf(payload);
    return assets?.paths.filter((_, i) => placeable(assets.kinds[i] ?? ""));
  };
  const feedback = (drop: HierarchyDrop) => drop as unknown as JsonValue;

  return {
    rowDrag(row: DropRow, label: string): Optional<UiDrag> {
      if (row.derived) return undefined;
      return {
        payload() {
          const selected = options.selection();
          if (selected.includes(row.id)) return entitiesPayload(selected, label);
          options.select([row.id]);
          return entitiesPayload([row.id], label);
        },
      };
    },

    listDrop: {
      accept(payload, at) {
        const entities = entitiesOf(payload);
        if (entities) {
          const drop = dropAt(entities.sceneIds, at);
          return drop ? { effect: "move", feedback: feedback(drop) } : undefined;
        }
        if (!placing(payload)?.length) return undefined;
        const drop = dropAt([], at);
        return drop ? { effect: "copy", feedback: feedback(drop) } : undefined;
      },
      onDrop(payload, at) {
        const entities = entitiesOf(payload);
        const drop = dropAt(entities?.sceneIds ?? [], at);
        if (!drop) return;
        const before =
          drop.kind === "line" && drop.before !== null ? options.ref(drop.before) : null;
        const parent = drop.parent === null ? null : options.ref(drop.parent);
        if (entities) {
          const keepWorldTransform = !options.shift();
          const move = () => options.run("entity.move-to", { parent, before, keepWorldTransform });
          if (!options.copy()) {
            void move();
            return;
          }
          // The copies the duplicate selects are what moves, in one Undo Group with it.
          void options.undo.group(
            (m) => m.commands.entityDuplicate,
            async () => {
              const copied = await options.run("entity.duplicate", null);
              if (copied.ok) await move();
            },
          );
          return;
        }
        const paths = placing(payload) ?? [];
        void options.undo.group(
          (m) => m.dnd.placeAsset,
          async () => {
            for (const path of paths) {
              await options.run("assets.place", { path, parent, before });
            }
          },
        );
      },
    },
  };
}

/**
 * The insertion line of a drop between rows: 2 px of the accent from `x` to `x + width` at `y`,
 * starting in a 6 px ring.
 */
export function insertionLine(t: DesignTokens, x: number, y: number, width: number): UiNode {
  const ring = 6;
  return {
    key: "insertion-line",
    pointerEvents: "none",
    style: { position: "absolute", left: x, top: y - ring / 2, width, height: ring },
    children: [
      {
        key: "ring",
        style: {
          position: "absolute",
          left: 0,
          top: 0,
          width: ring,
          height: ring,
          radius: ring / 2,
          border: { width: 2, color: t.color.accent.base },
        },
      },
      {
        key: "line",
        style: {
          position: "absolute",
          left: ring,
          right: 0,
          top: (ring - 2) / 2,
          height: 2,
          background: t.color.accent.base,
        },
      },
    ],
  };
}
