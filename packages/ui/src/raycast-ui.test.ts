import { createHostInputQueue } from "@icicle-engine/core";
import { describe, expect, test, vi } from "vitest";
import { UiInteractionController } from "./interaction.ts";
import { forwardRayPointerToUi, raycastUiQuad } from "./raycast-ui.ts";
import { type UiNode, UiTree } from "./ui-tree.ts";

describe("3D world-space UI quad raycasting", () => {
  test("computes exact UV and panel pixel coordinates for translated and rotated UI quad", () => {
    // Panel at z = 0 facing +Z, width = 2m, height = 1m, texture 400x200.
    const identity: readonly number[] = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
    // Ray from (0.5, 0.25, 3) pointing straight along -Z hits local (0.5, 0.25):
    // u = 0.5 / 2 + 0.5 = 0.75 -> px = 300; v = 0.5 - 0.25 / 1 = 0.25 -> py = 50.
    const hit = raycastUiQuad([0.5, 0.25, 3], [0, 0, -1], identity, 2, 1, 400, 200);
    expect(hit).toBeDefined();
    expect(hit?.distance).toBeCloseTo(3, 6);
    expect(hit?.uv[0]).toBeCloseTo(0.75, 6);
    expect(hit?.uv[1]).toBeCloseTo(0.25, 6);
    expect(hit?.pixel[0]).toBeCloseTo(300, 5);
    expect(hit?.pixel[1]).toBeCloseTo(50, 5);

    // Ray outside quad bounds returns undefined.
    expect(raycastUiQuad([1.2, 0, 3], [0, 0, -1], identity, 2, 1, 400, 200)).toBeUndefined();
    // Back-face hit rejected unless doubleSided is true.
    expect(raycastUiQuad([0, 0, -3], [0, 0, 1], identity, 2, 1, 400, 200)).toBeUndefined();
    expect(raycastUiQuad([0, 0, -3], [0, 0, 1], identity, 2, 1, 400, 200, true)).toBeDefined();

    // Rotated 90 deg around Y (panel faces +X) and translated to (5, 2, 0).
    // Row-major 3x4 for Ry(+90 deg): [0, 0, 1, 5,  0, 1, 0, 2,  -1, 0, 0, 0]
    const rotY90: readonly number[] = [0, 0, 1, 5, 0, 1, 0, 2, -1, 0, 0, 0];
    const hitRot = raycastUiQuad([8, 2, 0], [-1, 0, 0], rotY90, 2, 1, 400, 200);
    expect(hitRot).toBeDefined();
    expect(hitRot?.distance).toBeCloseTo(3, 5);
    expect(hitRot?.uv[0]).toBeCloseTo(0.5, 5);
    expect(hitRot?.uv[1]).toBeCloseTo(0.5, 5);
  });

  test("forwards 3D ray pointer click and focus into offscreen UI button and text input", () => {
    const onClick = vi.fn();
    const root: UiNode = {
      key: "worldPanel",
      style: { width: 400, height: 200 },
      children: [
        {
          key: "worldBtn",
          role: "button",
          style: { position: "absolute", left: 260, top: 20, width: 100, height: 60 },
          onClick,
        },
        {
          key: "worldInput",
          role: "textbox",
          textInput: { value: "" },
          style: { position: "absolute", left: 40, top: 120, width: 160, height: 40 },
        },
      ],
    };
    const tree = new UiTree(root, 400, 200);
    tree.layout();
    const ctrl = new UiInteractionController("world:0");
    const hostInput = createHostInputQueue();
    const panelMatrix: readonly number[] = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];

    // Shoot ray at (300, 50) -> hits worldBtn (260..360, 20..80).
    const btnHit = raycastUiQuad([0.5, 0.25, 4], [0, 0, -1], panelMatrix, 2, 1, 400, 200);
    expect(btnHit).toBeDefined();
    if (!btnHit) return;
    forwardRayPointerToUi(
      btnHit,
      tree,
      ctrl,
      { kind: "pointer", phase: "down", button: 0, buttons: 1 },
      hostInput,
    );
    forwardRayPointerToUi(
      btnHit,
      tree,
      ctrl,
      { kind: "pointer", phase: "up", button: 0, buttons: 0 },
      hostInput,
    );
    expect(onClick).toHaveBeenCalledTimes(1);

    // Shoot ray at local (-0.4, -0.2) -> u = 0.3 (px=120), v = 0.7 (py=140) -> hits worldInput!
    const inputHit = raycastUiQuad([-0.4, -0.2, 4], [0, 0, -1], panelMatrix, 2, 1, 400, 200);
    expect(inputHit).toBeDefined();
    if (!inputHit) return;
    forwardRayPointerToUi(
      inputHit,
      tree,
      ctrl,
      { kind: "pointer", phase: "down", button: 0, buttons: 1 },
      hostInput,
    );
    expect(ctrl.state.focusedId).toBe("worldPanel/worldInput");
    expect(hostInput.imeStates.get("world:0")).toMatchObject({ rect: [40, 120, 160, 40] });
  });
});
