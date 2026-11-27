import {
  type ComponentOf,
  defineComponent,
  definePlugin,
  defineSystem,
  f32,
  type Plugin,
  query,
  read,
  res,
  Time,
  Transform,
  Update,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { ForwardPlus, RenderPlugin, RenderPlugins } from "@icicle-engine/render";

/** Turns its Entity about the world Y axis at `speed` radians per second. */
export const Spin: ComponentOf<{ readonly speed: number }> = defineComponent("vg.Spin", {
  speed: f32.default(0.5),
});

/** Orbits and zooms a camera around the gallery center to exercise continuous LOD and HZB culling. */
export const OrbitCamera: ComponentOf<{
  readonly minRadius: number;
  readonly maxRadius: number;
  readonly height: number;
  readonly orbitSpeed: number;
  readonly zoomSpeed: number;
  readonly targetY: number;
}> = defineComponent("vg.OrbitCamera", {
  minRadius: f32.default(5.5),
  maxRadius: f32.default(14.5),
  height: f32.default(3.2),
  orbitSpeed: f32.default(0.32),
  zoomSpeed: f32.default(0.45),
  targetY: f32.default(1.1),
});

function lookAtQuat(
  eye: readonly [number, number, number],
  target: readonly [number, number, number],
): [number, number, number, number] {
  let zx = eye[0] - target[0];
  let zy = eye[1] - target[1];
  let zz = eye[2] - target[2];
  const zLen = Math.hypot(zx, zy, zz) || 1;
  zx /= zLen;
  zy /= zLen;
  zz /= zLen;

  let xx = zz;
  let xy = 0;
  let xz = -zx;
  const xLen = Math.hypot(xx, xy, xz) || 1;
  xx /= xLen;
  xy /= xLen;
  xz /= xLen;

  const yx = zy * xz - zz * xy;
  const yy = zz * xx - zx * xz;
  const yz = zx * xy - zy * xx;

  const trace = xx + yy + zz;
  if (trace > 0) {
    const s = Math.sqrt(trace + 1.0) * 2;
    return [(yz - zy) / s, (zx - xz) / s, (xy - yx) / s, 0.25 * s];
  }
  if (xx > yy && xx > zz) {
    const s = Math.sqrt(1.0 + xx - yy - zz) * 2;
    return [0.25 * s, (xy + yx) / s, (zx + xz) / s, (yz - zy) / s];
  }
  if (yy > zz) {
    const s = Math.sqrt(1.0 + yy - xx - zz) * 2;
    return [(xy + yx) / s, 0.25 * s, (yz + zy) / s, (zx - xz) / s];
  }
  const s = Math.sqrt(1.0 + zz - xx - yy) * 2;
  return [(zx + xz) / s, (yz + zy) / s, 0.25 * s, (xy - yx) / s];
}

const spinSystem = defineSystem({
  id: "vg.spin",
  on: Update,
  params: { q: query([read(Spin), write(Transform)]), time: res(Time) },
  run({ q, time }) {
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  },
});

const orbitCameraSystem = defineSystem({
  id: "vg.orbitCamera",
  on: Update,
  params: { q: query([read(OrbitCamera), write(Transform)]), time: res(Time) },
  run({ q, time }) {
    const elapsed = time.elapsed;
    q.forEach((cfg, t) => {
      const angle = Math.sin(elapsed * cfg.orbitSpeed) * 0.72;
      const zoom = 0.5 - 0.5 * Math.cos(elapsed * cfg.zoomSpeed);
      const radius = cfg.minRadius + (cfg.maxRadius - cfg.minRadius) * zoom;
      const eye: [number, number, number] = [
        Math.sin(angle) * radius,
        cfg.height + 0.6 * zoom,
        Math.cos(angle) * radius,
      ];
      t.translation = eye;
      t.rotation = lookAtQuat(eye, [0, cfg.targetY, -3.5]);
    });
  },
});

/**
 * Virtual Geometry showcase: high-poly Cluster DAG sculpture gallery behind architectural
 * occluder walls, rendered via `icicle.visibilityBuffer` with Two-Pass Reversed-Z HZB culling.
 */
const game: Plugin = definePlugin({
  name: "vg",
  requires: [[RenderPlugin, { width: 320, height: 180 }], RenderPlugins, ImportersPlugin],
  register: [Spin, OrbitCamera, spinSystem, orbitCameraSystem],
  start({ world }) {
    const forwardPlus = world.resource(ForwardPlus);
    if (forwardPlus) {
      forwardPlus.lighting = {
        sunDirection: [0.65, 1.0, 0.55],
        sunColor: [2.8, 2.65, 2.45],
        sky: [0.3, 0.36, 0.48],
        ground: [0.12, 0.11, 0.1],
      };
    }
  },
});
export default game;
