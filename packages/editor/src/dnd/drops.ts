import { IcicleError, type JsonValue, type Optional } from "@icicle-engine/core";
import {
  type DesignTokens,
  linearColor,
  type UiDrop,
  type UiInteractionController,
  type UiTree,
} from "@icicle-engine/ui";
import type { CommandOutcome, Toast } from "../commands/registry.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import type { UndoStack } from "../undo.ts";
import { placementOf } from "./commands.ts";
import { placeable, type Vec3 } from "./drop-recipes.ts";
import { assetsOf, fileName, filesOf } from "./payloads.ts";

export interface DropOptions {
  /** Calls a method of the edited App, or a Host Method of its Host. */
  readonly call: (method: string, params: Record<string, unknown>) => Promise<unknown>;
  /** Runs an Editor Command as a drop does. */
  readonly run: (id: string, args: JsonValue) => Promise<CommandOutcome>;
  readonly undo: UndoStack;
  readonly status: (receipt: (msg: Messages) => string) => void;
  readonly toast: (toast: Toast) => void;
  /** The Assets folder imports go to, relative to the asset root. */
  readonly folder: () => string;
  readonly surface: () => Optional<{
    readonly tree: UiTree;
    readonly controller: UiInteractionController;
  }>;
  readonly tokens: () => Optional<DesignTokens>;
}

interface ImportAnswer {
  readonly imported: readonly { readonly source: string; readonly path: string }[];
  readonly failed: readonly { readonly source: string; readonly error: string }[];
}

/** The radius of the drop marker's cross and ground circle, in meters. */
const MARKER = 0.25;

/**
 * What the Editor does with drops outside its Panels: system files import through
 * `host.import_files`, and Assets dropped on the Viewport place at the point under the pointer,
 * which a Debug Draw marker shows while they hover.
 */
export interface Drops {
  /** Imports `paths` into `folder`, the Assets folder by default; the Asset Paths of the copies. */
  importFiles(paths: readonly string[], folder?: string): Promise<string[]>;
  /** Files dropped anywhere the Panels take nothing import into the Assets folder. */
  readonly files: UiDrop;
  /**
   * What cell `i` of the Viewport takes: Assets a Drop Recipe places, at the point under the
   * pointer, system files, imported and then placed there, and a Material, which draws the object
   * under the pointer when it has a MeshRenderer. `point` finds that point.
   */
  viewport(i: number, point: (x: number, y: number) => Promise<Vec3>, focus: () => void): UiDrop;
  /**
   * Once a frame: draws the drop marker, a cross and a ground circle at the point under a drag
   * of Assets over the Viewport, or outlines the object a dragged Material would draw, and clears
   * them once the drag leaves or ends. `hit` is the Entity a pick there hits, and whether it is
   * part of a Scene Instance, which a Material does not draw since its Scene rebuilds it.
   */
  frame(
    window: (cell: number) => string,
    point: (cell: number, x: number, y: number) => Promise<Vec3>,
    hit: (cell: number, x: number, y: number) => Promise<Optional<Hit>>,
  ): void;
}

/** An Entity a pick hit, and whether it is part of a Scene Instance. */
export interface Hit {
  readonly entity: number;
  readonly derived: boolean;
}

export function createDrops(options: DropOptions): Drops {
  const { call } = options;

  /** Imports `paths` into `folder`, the Assets folder by default; the Asset Paths of the copies. */
  async function importFiles(paths: readonly string[], folder?: string): Promise<string[]> {
    let answer: ImportAnswer;
    try {
      answer = (await call("host.import_files", {
        paths: [...paths],
        folder: folder ?? options.folder(),
      })) as ImportAnswer;
    } catch (e) {
      if (e instanceof IcicleError && e.kind === "icicle.method_not_found") {
        options.toast({ kind: "error", text: (m) => m.dnd.importUnsupported });
        return [];
      }
      const name = fileName(paths[0] ?? "");
      options.toast({
        kind: "error",
        text: (m) => m.dnd.importFailed({ name }),
        detail: e instanceof Error ? e.message : String(e),
      });
      return [];
    }
    for (const { source, error } of answer.failed) {
      const name = fileName(source);
      options.toast({ kind: "error", text: (m) => m.dnd.importFailed({ name }), detail: error });
    }
    const n = answer.imported.length;
    if (n > 0) options.status((m) => m.dnd.imported({ n }));
    return answer.imported.map((i) => i.path);
  }

  /** Places each of `paths` that a Drop Recipe places at `at`, as one Undo Group. */
  async function place(paths: readonly string[], at: Vec3): Promise<void> {
    const placed = await Promise.all(
      paths.map((path) => placementOf(call, path).catch(() => undefined)),
    );
    const placing = placed.flatMap((p) => (p && placeable(p.kind) ? [p.path] : []));
    if (placing.length === 0) return;
    await options.undo.group(
      (m) => m.dnd.placeAsset,
      async () => {
        for (const path of placing) await options.run("assets.place", { path, at: [...at] });
      },
    );
  }

  /**
   * The Viewport cell a drag is over and where, while it carries placeable Assets or a Material,
   * whose Asset Path it keeps.
   */
  let over: Optional<{
    readonly cell: number;
    readonly x: number;
    readonly y: number;
    readonly material?: Optional<string>;
  }>;
  /** The object with a MeshRenderer that the last pick under a dragged Material hit. */
  let target: Optional<{ readonly cell: number; readonly entity: number }>;
  /** Where the Material's target was last picked for, and the outline last sent. */
  let targetAt = "";
  let outlined = "";
  let targeting = false;
  /** A pick under a dragged Material answered since the drop target was last asked. */
  let picked = false;
  /** The part of a Scene Instance whose refusal the status bar last told. */
  let refused: Optional<number>;
  let marked: Optional<string>;
  /** Where the marker was last drawn for, so a pointer at rest draws it once. */
  let markedAt = "";
  let marking = false;

  /** Picks the object under a dragged Material and outlines it while it has a MeshRenderer. */
  function outline(
    window: (cell: number) => string,
    hit: (cell: number, x: number, y: number) => Promise<Optional<Hit>>,
  ) {
    if (over?.material === undefined) {
      target = undefined;
      targetAt = "";
    } else if (!targeting && JSON.stringify(over) !== targetAt) {
      const { cell, x, y } = over;
      targetAt = JSON.stringify(over);
      targeting = true;
      void hit(cell, x, y)
        .then(async (h) => {
          if (h === undefined) return undefined;
          const { entity } = h;
          if (h.derived) {
            if (refused !== entity) {
              options.status((m) => m.dnd.materialInInstance);
              refused = entity;
            }
            return undefined;
          }
          refused = undefined;
          const { components } = (await call("world.get_components", {
            entity,
            components: ["icicle.MeshRenderer"],
          })) as { components: Record<string, unknown> };
          return components["icicle.MeshRenderer"] === undefined ? undefined : entity;
        })
        .catch(() => undefined)
        .then((entity) => {
          targeting = false;
          picked = true;
          // The drag may have left meanwhile.
          target = over?.cell === cell && entity !== undefined ? { cell, entity } : undefined;
        });
    }
    const windows = target ? [window(target.cell)] : [];
    const sent = JSON.stringify([target?.entity, windows]);
    if (sent === outlined) return;
    outlined = sent;
    // set_highlight takes linear RGB.
    const color = [...linearColor(options.tokens()?.color.viewport.hover ?? [1, 1, 1, 1])];
    void call("render.set_highlight", {
      entities: target ? [target.entity] : [],
      layer: "drop",
      order: 3,
      color,
      windows,
    }).catch(() => {});
  }

  return {
    importFiles,

    files: {
      accept: (payload) => (filesOf(payload) ? "copy" : undefined),
      onDrop(payload) {
        const files = filesOf(payload);
        if (files) void importFiles(files.paths);
      },
    },

    viewport(i: number, point: (x: number, y: number) => Promise<Vec3>, focus: () => void): UiDrop {
      return {
        accept(payload, [x, y]) {
          if (filesOf(payload)) return "copy";
          const assets = assetsOf(payload);
          const material = assets?.paths.find((_, k) => assets.kinds[k] === "icicle.material");
          if (material !== undefined) {
            over = { cell: i, x, y, material };
            // The pick under the pointer a frame ago tells whether there is an object to draw.
            return target?.cell === i ? "copy" : undefined;
          }
          if (!assets?.kinds.some(placeable)) return undefined;
          over = { cell: i, x, y };
          return { effect: "copy", hidePreview: true };
        },
        onDrop(payload, [x, y]) {
          const material = over?.material;
          const drawn = target;
          over = undefined;
          if (material !== undefined) {
            if (drawn) {
              void options
                .run("assets.apply-material", { path: material, entity: drawn.entity })
                .then(focus);
            }
            return;
          }
          const files = filesOf(payload);
          const assets = assetsOf(payload);
          void (async () => {
            const at = await point(x, y);
            const paths = files ? await importFiles(files.paths) : (assets?.paths ?? []);
            await place(paths, at);
            focus();
          })();
        },
      };
    },

    frame(
      window: (cell: number) => string,
      point: (cell: number, x: number, y: number) => Promise<Vec3>,
      hit: (cell: number, x: number, y: number) => Promise<Optional<Hit>>,
    ) {
      const s = options.surface();
      const drag = s?.controller.state.drag;
      if (over?.material !== undefined) {
        // Over no object to draw the Material takes nothing, so the cell is not the drop target.
        const cell = s?.tree.findKey(`viewport-cell-${over.cell}`);
        const inside =
          drag &&
          cell &&
          drag.x >= cell.x &&
          drag.y >= cell.y &&
          drag.x < cell.x + cell.width &&
          drag.y < cell.y + cell.height;
        if (!inside) over = undefined;
      } else {
        const key = drag?.targetId && s?.tree.findLayout(drag.targetId)?.node.key;
        if (over && key !== `viewport-cell-${over.cell}`) over = undefined;
      }
      outline(window, hit);
      if (picked && s) {
        // A pointer at rest gets no move to ask the drop target again with this pick.
        picked = false;
        s.controller.retarget(s.tree);
      }
      const layer = over && over.material === undefined && `editor.drop:${window(over.cell)}`;
      if (marked && marked !== layer) {
        void call("render.debug_draw", { layer: marked, shapes: null }).catch(() => {});
        marked = undefined;
      }
      if (!over || !layer || marking) return;
      const at = JSON.stringify(over);
      if (marked === layer && markedAt === at) return;
      const { cell, x, y } = over;
      marking = true;
      void point(cell, x, y)
        .then(async ([px, py, pz]) => {
          const color = [...(options.tokens()?.color.viewport.hover ?? [1, 1, 1, 1])];
          const axis = (d: Vec3) => ({
            kind: "polyline",
            points: [
              [px - d[0] * MARKER, py - d[1] * MARKER, pz - d[2] * MARKER],
              [px + d[0] * MARKER, py + d[1] * MARKER, pz + d[2] * MARKER],
            ],
            color,
            width: 2,
          });
          const shapes = [
            axis([1, 0, 0]),
            axis([0, 1, 0]),
            axis([0, 0, 1]),
            {
              kind: "arc",
              center: [px, py, pz],
              x: [MARKER, 0, 0],
              y: [0, 0, MARKER],
              color,
              width: 2,
            },
          ];
          await call("render.debug_draw", { layer, shapes, windows: [window(cell)] });
          marked = layer;
          markedAt = at;
        })
        .catch(() => {})
        .finally(() => {
          marking = false;
        });
    },
  };
}
