import type { UiColor, UiNode, UiVectorStroke } from "./ui-tree.ts";

export type EditorIconName =
  | "play"
  | "pause"
  | "stop"
  | "move"
  | "rotate"
  | "scale"
  | "plus"
  | "trash"
  | "search"
  | "chevronDown"
  | "chevronRight"
  | "chevronLeft"
  | "undo"
  | "redo"
  | "sun"
  | "moon"
  | "camera"
  | "mesh"
  | "node"
  | "close"
  | "brand"
  | "command"
  | "focus"
  | "folder"
  | "timeline"
  | "nodes"
  | "activity"
  | "terminal"
  | "reset"
  | "layers"
  | "hand"
  | "stepForward"
  | "sliders"
  | "grid"
  | "minimize"
  | "maximize"
  | "restore"
  | "settings";

/**
 * Crisp geometric vector icon paths designed on a normalized 14x14 grid and rendered as
 * GPU analytical SDF anti-aliased capsules (Blender 4 / Unreal 5 / Lucide minimalist aesthetic).
 */
export function iconStrokes(
  name: EditorIconName,
  size = 14,
  color?: UiColor,
): readonly UiVectorStroke[] {
  const s = size / 14;
  const pt = (x: number, y: number): readonly [number, number] => [x * s, y * s];
  const stroke = (
    points: readonly (readonly [number, number])[],
    width = 1.18,
    closed = false,
  ): UiVectorStroke => ({
    points: points.map(([x, y]) => pt(x, y)),
    width: width * Math.max(0.75, s * 0.88),
    ...(color ? { color } : {}),
    ...(closed ? { closed } : {}),
  });

  switch (name) {
    case "play":
      return [
        stroke(
          [
            [4.4, 2.8],
            [11.2, 7],
            [4.4, 11.2],
          ],
          1.3,
          true,
        ),
      ];
    case "pause":
      return [
        stroke(
          [
            [4.8, 3.1],
            [4.8, 10.9],
          ],
          1.65,
        ),
        stroke(
          [
            [9.2, 3.1],
            [9.2, 10.9],
          ],
          1.65,
        ),
      ];
    case "stop":
      return [
        stroke(
          [
            [3.8, 3.8],
            [10.2, 3.8],
            [10.2, 10.2],
            [3.8, 10.2],
          ],
          1.3,
          true,
        ),
      ];
    case "move":
      return [
        stroke(
          [
            [7, 2],
            [7, 12],
          ],
          1.35,
        ),
        stroke(
          [
            [2, 7],
            [12, 7],
          ],
          1.35,
        ),
        stroke(
          [
            [5.2, 3.8],
            [7, 2],
            [8.8, 3.8],
          ],
          1.35,
        ),
        stroke(
          [
            [5.2, 10.2],
            [7, 12],
            [8.8, 10.2],
          ],
          1.35,
        ),
        stroke(
          [
            [3.8, 5.2],
            [2, 7],
            [3.8, 8.8],
          ],
          1.35,
        ),
        stroke(
          [
            [10.2, 5.2],
            [12, 7],
            [10.2, 8.8],
          ],
          1.35,
        ),
      ];
    case "rotate":
      return [
        stroke(
          [
            [11.2, 5.4],
            [9.8, 3.1],
            [7, 2.3],
            [4.2, 3.2],
            [2.6, 5.8],
            [2.8, 8.8],
            [4.8, 11.1],
            [7.8, 11.6],
            [10.4, 10.1],
          ],
          1.4,
        ),
        stroke(
          [
            [9.4, 5.6],
            [11.4, 5.6],
            [11.4, 3.5],
          ],
          1.4,
        ),
      ];
    case "scale":
      return [
        stroke(
          [
            [2.5, 5.5],
            [8.5, 5.5],
            [8.5, 11.5],
            [2.5, 11.5],
          ],
          1.35,
          true,
        ),
        stroke(
          [
            [6.5, 7.5],
            [11.5, 2.5],
          ],
          1.4,
        ),
        stroke(
          [
            [8.2, 2.5],
            [11.5, 2.5],
            [11.5, 5.8],
          ],
          1.4,
        ),
      ];
    case "plus":
      return [
        stroke(
          [
            [7, 2.8],
            [7, 11.2],
          ],
          1.55,
        ),
        stroke(
          [
            [2.8, 7],
            [11.2, 7],
          ],
          1.55,
        ),
      ];
    case "trash":
      return [
        stroke(
          [
            [2.5, 4],
            [11.5, 4],
          ],
          1.35,
        ),
        stroke(
          [
            [5.2, 2.3],
            [8.8, 2.3],
          ],
          1.35,
        ),
        stroke(
          [
            [3.8, 4],
            [4.5, 11.5],
            [9.5, 11.5],
            [10.2, 4],
          ],
          1.35,
        ),
        stroke(
          [
            [6, 6.2],
            [6, 9.6],
          ],
          1.2,
        ),
        stroke(
          [
            [8, 6.2],
            [8, 9.6],
          ],
          1.2,
        ),
      ];
    case "search":
      return [
        stroke(
          [
            [6.2, 2.6],
            [8.5, 3.4],
            [9.5, 5.8],
            [8.6, 8.2],
            [6.2, 9.2],
            [3.8, 8.2],
            [2.8, 5.8],
            [3.8, 3.4],
          ],
          1.35,
          true,
        ),
        stroke(
          [
            [8.8, 8.6],
            [11.8, 11.6],
          ],
          1.55,
        ),
      ];
    case "chevronDown":
      return [
        stroke(
          [
            [3.6, 5.2],
            [7, 8.8],
            [10.4, 5.2],
          ],
          1.5,
        ),
      ];
    case "chevronRight":
      return [
        stroke(
          [
            [5.2, 3.6],
            [8.8, 7],
            [5.2, 10.4],
          ],
          1.5,
        ),
      ];
    case "chevronLeft":
      return [
        stroke(
          [
            [8.8, 3.6],
            [5.2, 7],
            [8.8, 10.4],
          ],
          1.5,
        ),
      ];
    case "undo":
      return [
        stroke(
          [
            [4.5, 4.2],
            [2.4, 6.3],
            [4.5, 8.4],
          ],
          1.4,
        ),
        stroke(
          [
            [2.8, 6.3],
            [8.8, 6.3],
            [11, 7.6],
            [11, 9.6],
            [9.2, 10.8],
            [6.8, 10.8],
          ],
          1.4,
        ),
      ];
    case "redo":
      return [
        stroke(
          [
            [9.5, 4.2],
            [11.6, 6.3],
            [9.5, 8.4],
          ],
          1.4,
        ),
        stroke(
          [
            [11.2, 6.3],
            [5.2, 6.3],
            [3, 7.6],
            [3, 9.6],
            [4.8, 10.8],
            [7.2, 10.8],
          ],
          1.4,
        ),
      ];
    case "reset":
      return [
        stroke(
          [
            [3.4, 5.6],
            [4.5, 3.2],
            [7.2, 2.5],
            [10.2, 3.8],
            [11.3, 7],
            [10, 10.2],
            [7, 11.4],
            [4, 10.1],
          ],
          1.35,
        ),
        stroke(
          [
            [2.6, 3.4],
            [3.2, 6],
            [5.8, 5.4],
          ],
          1.35,
        ),
      ];
    case "sun":
      return [
        stroke(
          [
            [7, 4.5],
            [8.8, 5.2],
            [9.5, 7],
            [8.8, 8.8],
            [7, 9.5],
            [5.2, 8.8],
            [4.5, 7],
            [5.2, 5.2],
          ],
          1.35,
          true,
        ),
        stroke(
          [
            [7, 1.8],
            [7, 3],
          ],
          1.3,
        ),
        stroke(
          [
            [7, 11],
            [7, 12.2],
          ],
          1.3,
        ),
        stroke(
          [
            [1.8, 7],
            [3, 7],
          ],
          1.3,
        ),
        stroke(
          [
            [11, 7],
            [12.2, 7],
          ],
          1.3,
        ),
        stroke(
          [
            [3.3, 3.3],
            [4.2, 4.2],
          ],
          1.3,
        ),
        stroke(
          [
            [9.8, 9.8],
            [10.7, 10.7],
          ],
          1.3,
        ),
        stroke(
          [
            [10.7, 3.3],
            [9.8, 4.2],
          ],
          1.3,
        ),
        stroke(
          [
            [4.2, 9.8],
            [3.3, 10.7],
          ],
          1.3,
        ),
      ];
    case "moon":
      return [
        stroke(
          [
            [8.8, 2.5],
            [5.8, 3.2],
            [3.6, 5.6],
            [3.6, 8.8],
            [5.8, 11.2],
            [9.2, 11.4],
            [11.4, 9.5],
            [8.8, 9.3],
            [7.1, 7.6],
            [7.1, 4.9],
          ],
          1.4,
          true,
        ),
      ];
    case "camera":
      return [
        stroke(
          [
            [2, 4.2],
            [8.6, 4.2],
            [8.6, 9.8],
            [2, 9.8],
          ],
          1.35,
          true,
        ),
        stroke(
          [
            [8.8, 6],
            [12, 4.2],
            [12, 9.8],
            [8.8, 8],
          ],
          1.35,
        ),
      ];
    case "mesh":
      return [
        stroke(
          [
            [7, 2],
            [11.8, 4.6],
            [11.8, 9.6],
            [7, 12.2],
            [2.2, 9.6],
            [2.2, 4.6],
          ],
          1.3,
          true,
        ),
        stroke(
          [
            [2.2, 4.6],
            [7, 7.2],
            [11.8, 4.6],
          ],
          1.2,
        ),
        stroke(
          [
            [7, 7.2],
            [7, 12.2],
          ],
          1.2,
        ),
      ];
    case "node":
      return [
        stroke(
          [
            [7, 2.4],
            [11.6, 7],
            [7, 11.6],
            [2.4, 7],
          ],
          1.35,
          true,
        ),
      ];
    case "close":
      return [
        stroke(
          [
            [3.8, 3.8],
            [10.2, 10.2],
          ],
          1.5,
        ),
        stroke(
          [
            [10.2, 3.8],
            [3.8, 10.2],
          ],
          1.5,
        ),
      ];
    case "brand":
      return [
        stroke(
          [
            [7, 1.5],
            [11.8, 5.6],
            [7, 12.6],
            [2.2, 5.6],
          ],
          1.5,
          true,
        ),
        stroke(
          [
            [2.4, 5.6],
            [7, 7.4],
            [11.6, 5.6],
          ],
          1.2,
        ),
        stroke(
          [
            [7, 1.5],
            [7, 12.6],
          ],
          1.15,
        ),
      ];
    case "command":
      return [
        stroke(
          [
            [5, 5],
            [9, 5],
            [9, 9],
            [5, 9],
          ],
          1.3,
          true,
        ),
        stroke(
          [
            [5, 5],
            [5, 3],
            [3, 3],
            [3, 5],
            [5, 5],
          ],
          1.3,
        ),
        stroke(
          [
            [9, 5],
            [9, 3],
            [11, 3],
            [11, 5],
            [9, 5],
          ],
          1.3,
        ),
        stroke(
          [
            [5, 9],
            [5, 11],
            [3, 11],
            [3, 9],
            [5, 9],
          ],
          1.3,
        ),
        stroke(
          [
            [9, 9],
            [9, 11],
            [11, 11],
            [11, 9],
            [9, 9],
          ],
          1.3,
        ),
      ];
    case "focus":
      return [
        stroke(
          [
            [2.4, 5],
            [2.4, 2.4],
            [5, 2.4],
          ],
          1.45,
        ),
        stroke(
          [
            [9, 2.4],
            [11.6, 2.4],
            [11.6, 5],
          ],
          1.45,
        ),
        stroke(
          [
            [11.6, 9],
            [11.6, 11.6],
            [9, 11.6],
          ],
          1.45,
        ),
        stroke(
          [
            [5, 11.6],
            [2.4, 11.6],
            [2.4, 9],
          ],
          1.45,
        ),
      ];
    case "folder":
      return [
        stroke(
          [
            [2, 4.2],
            [5.4, 4.2],
            [6.6, 5.4],
            [12, 5.4],
            [12, 11],
            [2, 11],
          ],
          1.35,
          true,
        ),
      ];
    case "timeline":
      return [
        stroke(
          [
            [2, 4],
            [12, 4],
          ],
          1.3,
        ),
        stroke(
          [
            [2, 7.5],
            [8.5, 7.5],
          ],
          1.5,
        ),
        stroke(
          [
            [5.5, 10.8],
            [12, 10.8],
          ],
          1.5,
        ),
        stroke(
          [
            [7, 2.2],
            [7, 12],
          ],
          1.25,
        ),
      ];
    case "nodes":
      return [
        stroke(
          [
            [2, 3],
            [5.5, 3],
            [5.5, 6.2],
            [2, 6.2],
          ],
          1.3,
          true,
        ),
        stroke(
          [
            [8.5, 7.8],
            [12, 7.8],
            [12, 11],
            [8.5, 11],
          ],
          1.3,
          true,
        ),
        stroke(
          [
            [5.5, 4.6],
            [7.2, 4.6],
            [7.2, 9.4],
            [8.5, 9.4],
          ],
          1.3,
        ),
      ];
    case "activity":
      return [
        stroke(
          [
            [1.8, 7.5],
            [4.2, 7.5],
            [5.8, 3.2],
            [8.2, 11.2],
            [9.8, 7.5],
            [12.2, 7.5],
          ],
          1.45,
        ),
      ];
    case "terminal":
      return [
        stroke(
          [
            [2.6, 4.2],
            [6.2, 7],
            [2.6, 9.8],
          ],
          1.5,
        ),
        stroke(
          [
            [7.2, 10.2],
            [11.6, 10.2],
          ],
          1.5,
        ),
      ];
    case "layers":
      return [
        stroke(
          [
            [7, 2.4],
            [12, 5],
            [7, 7.6],
            [2, 5],
          ],
          1.3,
          true,
        ),
        stroke(
          [
            [2.4, 7.6],
            [7, 10],
            [11.6, 7.6],
          ],
          1.3,
        ),
        stroke(
          [
            [2.4, 9.8],
            [7, 12.2],
            [11.6, 9.8],
          ],
          1.3,
        ),
      ];
    case "hand":
      return [
        stroke(
          [
            [5.2, 7.2],
            [5.2, 3.2],
          ],
          1.3,
        ),
        stroke(
          [
            [7.2, 6.8],
            [7.2, 2.4],
          ],
          1.3,
        ),
        stroke(
          [
            [9.2, 7.2],
            [9.2, 3.4],
          ],
          1.3,
        ),
        stroke(
          [
            [3.2, 6.5],
            [3.2, 9.2],
            [5.2, 11.8],
            [9.6, 11.8],
            [11.2, 9.2],
            [11.2, 5.2],
          ],
          1.35,
        ),
      ];
    case "stepForward":
      return [
        stroke(
          [
            [3.4, 3.1],
            [8.8, 7],
            [3.4, 10.9],
          ],
          1.3,
          true,
        ),
        stroke(
          [
            [10.5, 3.1],
            [10.5, 10.9],
          ],
          1.55,
        ),
      ];
    case "sliders":
      return [
        stroke(
          [
            [2.2, 4],
            [11.8, 4],
          ],
          1.25,
        ),
        stroke(
          [
            [2.2, 7],
            [11.8, 7],
          ],
          1.25,
        ),
        stroke(
          [
            [2.2, 10],
            [11.8, 10],
          ],
          1.25,
        ),
        stroke(
          [
            [5, 2.8],
            [5, 5.2],
          ],
          2.0,
        ),
        stroke(
          [
            [9.2, 5.8],
            [9.2, 8.2],
          ],
          2.0,
        ),
        stroke(
          [
            [6.2, 8.8],
            [6.2, 11.2],
          ],
          2.0,
        ),
      ];
    case "grid":
      return [
        stroke(
          [
            [2.2, 2.2],
            [11.8, 2.2],
            [11.8, 11.8],
            [2.2, 11.8],
          ],
          1.2,
          true,
        ),
        stroke(
          [
            [7, 2.2],
            [7, 11.8],
          ],
          1.15,
        ),
        stroke(
          [
            [2.2, 7],
            [11.8, 7],
          ],
          1.15,
        ),
      ];
    case "minimize":
      return [
        stroke(
          [
            [2.8, 7.5],
            [11.2, 7.5],
          ],
          1.35,
        ),
      ];
    case "maximize":
      return [
        stroke(
          [
            [2.8, 2.8],
            [11.2, 2.8],
            [11.2, 11.2],
            [2.8, 11.2],
          ],
          1.25,
          true,
        ),
      ];
    case "restore":
      return [
        stroke(
          [
            [4.4, 4.4],
            [4.4, 2.4],
            [11.6, 2.4],
            [11.6, 9.6],
            [9.6, 9.6],
          ],
          1.2,
        ),
        stroke(
          [
            [2.4, 4.4],
            [9.6, 4.4],
            [9.6, 11.6],
            [2.4, 11.6],
          ],
          1.2,
          true,
        ),
      ];
    case "settings": {
      const inner: [number, number][] = [];
      const outer: [number, number][] = [];
      const segs = 12;
      for (let i = 0; i < segs; i++) {
        const a = (i / segs) * Math.PI * 2;
        inner.push([7 + Math.cos(a) * 2.1, 7 + Math.sin(a) * 2.1]);
        outer.push([7 + Math.cos(a) * 4.3, 7 + Math.sin(a) * 4.3]);
      }
      const teeth = Array.from({ length: 8 }, (_, i) => {
        const a = (i / 8) * Math.PI * 2;
        return stroke(
          [
            [7 + Math.cos(a) * 4.5, 7 + Math.sin(a) * 4.5],
            [7 + Math.cos(a) * 5.9, 7 + Math.sin(a) * 5.9],
          ],
          1.55,
        );
      });
      return [stroke(inner, 1.25, true), stroke(outer, 1.35, true), ...teeth];
    }
  }
}

/** Builds a lightweight fixed-size vector icon box node. */
export function buildIcon(id: string, name: EditorIconName, color: UiColor, size = 14): UiNode {
  return {
    id,
    kind: "box",
    style: { width: size, height: size, flexShrink: 0 },
    vectorPaths: iconStrokes(name, size, color),
  };
}
