import type { HostInput, HostInputEvent, Optional } from "@icicle-engine/core";
import type { UiInteractionController } from "./interaction.ts";
import type { UiTree } from "./ui-tree.ts";

/** Intersection of a world-space 3D ray with a world-space UI quad panel. */
export interface UiRayHit {
  /** Parametric ray distance `t >= 0` along `rayDir`. */
  readonly distance: number;
  readonly worldPoint: readonly [number, number, number];
  /** Local-space `(x, y)` on the panel plane `z = 0`. */
  readonly localPoint: readonly [number, number];
  /** Top-left normalized UV in `[0, 1] x [0, 1]`. */
  readonly uv: readonly [number, number];
  /** Pixel coordinates `(u * textureWidth, v * textureHeight)`. */
  readonly pixel: readonly [number, number];
}

/**
 * Intersects a world-space ray `(rayOrigin + t * rayDir)` against a 3D UI quad lying on the local
 * `z = 0` plane (`[-panelWidth/2, panelWidth/2] x [-panelHeight/2, panelHeight/2]`) transformed by
 * a row-major 3x4 affine `GlobalTransform.matrix`.
 */
export function raycastUiQuad(
  rayOrigin: readonly [number, number, number],
  rayDir: readonly [number, number, number],
  panelTransform: readonly number[],
  panelWidth: number,
  panelHeight: number,
  textureWidth = 1,
  textureHeight = 1,
  doubleSided = false,
): Optional<UiRayHit> {
  const m0 = panelTransform[0] as number;
  const m1 = panelTransform[1] as number;
  const m2 = panelTransform[2] as number;
  const tx = panelTransform[3] as number;
  const m4 = panelTransform[4] as number;
  const m5 = panelTransform[5] as number;
  const m6 = panelTransform[6] as number;
  const ty = panelTransform[7] as number;
  const m8 = panelTransform[8] as number;
  const m9 = panelTransform[9] as number;
  const m10 = panelTransform[10] as number;
  const tz = panelTransform[11] as number;

  // Invert the 3x3 linear part of panelTransform.
  const c00 = m5 * m10 - m6 * m9;
  const c01 = m2 * m9 - m1 * m10;
  const c02 = m1 * m6 - m2 * m5;
  const det = m0 * c00 + m4 * c01 + m8 * c02;
  if (Math.abs(det) < 1e-12) return undefined;
  const invDet = 1 / det;

  const i00 = c00 * invDet;
  const i01 = c01 * invDet;
  const i02 = c02 * invDet;
  const i10 = (m6 * m8 - m4 * m10) * invDet;
  const i11 = (m0 * m10 - m2 * m8) * invDet;
  const i12 = (m2 * m4 - m0 * m6) * invDet;
  const i20 = (m4 * m9 - m5 * m8) * invDet;
  const i21 = (m1 * m8 - m0 * m9) * invDet;
  const i22 = (m0 * m5 - m1 * m4) * invDet;

  const ox = rayOrigin[0] - tx;
  const oy = rayOrigin[1] - ty;
  const oz = rayOrigin[2] - tz;
  const localOx = i00 * ox + i01 * oy + i02 * oz;
  const localOy = i10 * ox + i11 * oy + i12 * oz;
  const localOz = i20 * ox + i21 * oy + i22 * oz;

  const dx = rayDir[0];
  const dy = rayDir[1];
  const dz = rayDir[2];
  const localDx = i00 * dx + i01 * dy + i02 * dz;
  const localDy = i10 * dx + i11 * dy + i12 * dz;
  const localDz = i20 * dx + i21 * dy + i22 * dz;

  if (Math.abs(localDz) < 1e-9) return undefined;
  // Front face normal is +Z, so a front-facing ray moves along -Z (localDz < 0).
  if (!doubleSided && localDz >= 0) return undefined;

  const t = -localOz / localDz;
  if (t < 0) return undefined;

  const lx = localOx + t * localDx;
  const ly = localOy + t * localDy;
  const halfW = panelWidth * 0.5;
  const halfH = panelHeight * 0.5;
  if (lx < -halfW || lx > halfW || ly < -halfH || ly > halfH) return undefined;

  const u = lx / panelWidth + 0.5;
  const v = 0.5 - ly / panelHeight;
  return {
    distance: t,
    worldPoint: [rayOrigin[0] + t * dx, rayOrigin[1] + t * dy, rayOrigin[2] + t * dz],
    localPoint: [lx, ly],
    uv: [u, v],
    pixel: [u * textureWidth, v * textureHeight],
  };
}

export type RayUiPointerInput =
  | {
      readonly kind: "pointer";
      readonly phase: "down" | "move" | "up" | "cancel";
      readonly pointerId?: Optional<number>;
      readonly button?: Optional<number>;
      readonly buttons?: Optional<number>;
      readonly modifiers?: Optional<number>;
    }
  | {
      readonly kind: "wheel";
      readonly dx: number;
      readonly dy: number;
      readonly modifiers?: Optional<number>;
    };

/**
 * Projects a 3D `UiRayHit` into the pixel coordinates of `tree` and dispatches the corresponding
 * pointer or wheel event into `controller`.
 */
export function forwardRayPointerToUi(
  hit: UiRayHit,
  tree: UiTree,
  controller: UiInteractionController,
  input: RayUiPointerInput,
  hostInput?: Optional<HostInput>,
): boolean {
  const x = hit.uv[0] * tree.width;
  const y = hit.uv[1] * tree.height;
  const event: HostInputEvent =
    input.kind === "pointer"
      ? {
          kind: "pointer",
          window: controller.windowId,
          phase: input.phase,
          pointerId: input.pointerId ?? 1,
          x,
          y,
          button: input.button ?? 0,
          buttons: input.buttons ?? 0,
          modifiers: input.modifiers ?? 0,
        }
      : {
          kind: "wheel",
          window: controller.windowId,
          x,
          y,
          dx: input.dx,
          dy: input.dy,
          modifiers: input.modifiers ?? 0,
        };
  return controller.dispatchEvent(tree, event, hostInput);
}
