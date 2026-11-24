// PROTOTYPE: stands in for the App's Worker-owned canvas. Created once, outside Solid, and only
// moved between Panels; the frame counter shows whether it keeps drawing through Dock moves.
import { color } from "./tokens.ts";

type V3 = [number, number, number];
interface Shape {
  readonly id: string;
  readonly at: V3;
  readonly size: V3;
  readonly rgb: V3;
  readonly bob?: number;
}

const shapes: Shape[] = [
  { id: "e4", at: [0, -0.05, 0], size: [9, 0.1, 9], rgb: [52, 55, 58] },
  { id: "e10", at: [0, 0.6, 0], size: [0.6, 1.2, 0.6], rgb: [232, 168, 84] },
  { id: "e6", at: [-2.6, 0.45, -1.6], size: [1.1, 0.9, 1.3], rgb: [120, 122, 126] },
  { id: "e7", at: [-3.4, 0.3, -0.4], size: [0.8, 0.6, 0.7], rgb: [104, 106, 110] },
  { id: "e14", at: [2.2, 0.25, -1.2], size: [0.5, 0.5, 0.5], rgb: [110, 190, 120], bob: 0 },
  { id: "e15", at: [3.0, 0.25, 0.4], size: [0.5, 0.5, 0.5], rgb: [110, 190, 120], bob: 1.3 },
  { id: "e16", at: [1.6, 0.25, 1.6], size: [0.5, 0.5, 0.5], rgb: [110, 190, 120], bob: 2.1 },
  { id: "e17", at: [-1.2, 0.3, 2.4], size: [0.9, 0.6, 0.6], rgb: [150, 104, 64] },
];

const sub = (a: V3, b: V3): V3 => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const dot = (a: V3, b: V3) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const cross = (a: V3, b: V3): V3 => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
const norm = (a: V3): V3 => {
  const l = Math.hypot(...a);
  return [a[0] / l, a[1] / l, a[2] / l];
};
const hexRgb = (h: string) => [1, 3, 5].map((i) => parseInt(h.slice(i, i + 2), 16)).join(",");

export interface ViewportCanvas {
  readonly frames: HTMLElement;
  frameCount(): number;
  setState(s: { playing: boolean; paused: boolean; selected?: string }): void;
}

export function createViewportCanvas(): ViewportCanvas {
  const frames = document.createElement("div");
  frames.className = "frames";
  const canvas = document.createElement("canvas");
  frames.append(canvas);
  const ctx = canvas.getContext("2d")!;
  let count = 0;
  let state = { playing: false, paused: false, selected: "e10" as string | undefined };
  let t = 0;
  let last = performance.now();

  new ResizeObserver(() => {
    const r = frames.getBoundingClientRect();
    if (r.width < 1 || r.height < 1) return;
    canvas.width = Math.round(r.width * devicePixelRatio);
    canvas.height = Math.round(r.height * devicePixelRatio);
  }).observe(frames);

  const draw = (now: number) => {
    count++;
    const dt = (now - last) / 1000;
    last = now;
    if (state.playing && !state.paused) t += dt;
    const W = canvas.width;
    const H = canvas.height;
    const dpr = devicePixelRatio;
    if (W > 0 && H > 0) {
      const sky = ctx.createLinearGradient(0, 0, 0, H);
      sky.addColorStop(0, "#30343a");
      sky.addColorStop(0.55, "#22252a");
      sky.addColorStop(1, "#1a1b1d");
      ctx.fillStyle = sky;
      ctx.fillRect(0, 0, W, H);

      const yaw = 0.62 + (state.playing ? t * 0.08 : 0);
      const eye: V3 = [Math.sin(yaw) * 8.5, 5.2, Math.cos(yaw) * 8.5];
      const target: V3 = [0, 0.4, 0];
      const fwd = norm(sub(target, eye));
      const right = norm(cross(fwd, [0, 1, 0]));
      const up = cross(right, fwd);
      const f = H / (2 * Math.tan((50 * Math.PI) / 360));
      const proj = (p: V3): [number, number, number] => {
        const d = sub(p, eye);
        const z = dot(d, fwd);
        return [W / 2 + (dot(d, right) / z) * f, H / 2 - (dot(d, up) / z) * f, z];
      };

      // Grid on the ground plane.
      ctx.lineWidth = dpr;
      for (let i = -12; i <= 12; i++) {
        for (const [a, b] of [
          [[i, 0, -12], [i, 0, 12]],
          [[-12, 0, i], [12, 0, i]],
        ] as [V3, V3][]) {
          const pa = proj(a);
          const pb = proj(b);
          if (pa[2] < 0.2 || pb[2] < 0.2) continue;
          const alpha = i === 0 ? 0.22 : i % 4 === 0 ? 0.12 : 0.06;
          ctx.strokeStyle = `rgba(255,255,255,${alpha})`;
          ctx.beginPath();
          ctx.moveTo(pa[0], pa[1]);
          ctx.lineTo(pb[0], pb[1]);
          ctx.stroke();
        }
      }

      const light = norm([0.4, 1, 0.6]);
      const sorted = shapes
        .map((s) => {
          const bob = s.bob !== undefined && state.playing ? Math.abs(Math.sin(t * 3 + s.bob)) * 0.35 : 0;
          const spin = s.id === "e10" && state.playing ? t * 1.5 : 0;
          return { s, c: [s.at[0], s.at[1] + bob, s.at[2]] as V3, spin };
        })
        .sort((a, b) => (a.s.id === "e4" ? -1 : b.s.id === "e4" ? 1 : dot(sub(b.c, eye), sub(b.c, eye)) - dot(sub(a.c, eye), sub(a.c, eye))));
      for (const { s, c, spin } of sorted) {
        const [hx, hy, hz] = [s.size[0] / 2, s.size[1] / 2, s.size[2] / 2];
        const cs = Math.cos(spin);
        const sn = Math.sin(spin);
        const rot = (v: V3): V3 => [v[0] * cs - v[2] * sn, v[1], v[0] * sn + v[2] * cs];
        const faces: [V3, V3[]][] = [
          [[1, 0, 0], [[hx, -hy, -hz], [hx, hy, -hz], [hx, hy, hz], [hx, -hy, hz]]],
          [[-1, 0, 0], [[-hx, -hy, hz], [-hx, hy, hz], [-hx, hy, -hz], [-hx, -hy, -hz]]],
          [[0, 1, 0], [[-hx, hy, -hz], [-hx, hy, hz], [hx, hy, hz], [hx, hy, -hz]]],
          [[0, 0, 1], [[-hx, -hy, hz], [hx, -hy, hz], [hx, hy, hz], [-hx, hy, hz]]],
          [[0, 0, -1], [[hx, -hy, -hz], [-hx, -hy, -hz], [-hx, hy, -hz], [hx, hy, -hz]]],
        ];
        const selected = !state.playing && state.selected === s.id;
        for (const [n0, corners] of faces) {
          const n = rot(n0);
          const fc: V3 = [c[0] + n[0] * hx, c[1] + n[1] * hy, c[2] + n[2] * hz];
          if (dot(n, sub(eye, fc)) <= 0) continue;
          const k = 0.42 + 0.58 * Math.max(0, dot(n, light));
          ctx.fillStyle = `rgb(${s.rgb.map((v) => Math.round(v * k)).join(",")})`;
          ctx.beginPath();
          corners.forEach((p, i) => {
            const r = rot(p);
            const q = proj([c[0] + r[0], c[1] + r[1], c[2] + r[2]]);
            if (i === 0) ctx.moveTo(q[0], q[1]);
            else ctx.lineTo(q[0], q[1]);
          });
          ctx.closePath();
          ctx.fill();
          if (selected) {
            ctx.strokeStyle = "rgba(255,170,60,0.9)";
            ctx.lineWidth = 1.5 * dpr;
            ctx.stroke();
          }
        }
        if (selected) {
          // Move gizmo, colored from the axis tokens.
          const o = proj(c);
          const axes: [V3, string][] = [
            [[1.1, 0, 0], color["axis.x"]],
            [[0, 1.1, 0], color["axis.y"]],
            [[0, 0, 1.1], color["axis.z"]],
          ];
          ctx.lineWidth = 2.5 * dpr;
          for (const [a, col] of axes) {
            const p = proj([c[0] + a[0], c[1] + a[1], c[2] + a[2]]);
            ctx.strokeStyle = col;
            ctx.fillStyle = col;
            ctx.beginPath();
            ctx.moveTo(o[0], o[1]);
            ctx.lineTo(p[0], p[1]);
            ctx.stroke();
            ctx.beginPath();
            ctx.arc(p[0], p[1], 4.5 * dpr, 0, Math.PI * 2);
            ctx.fill();
          }
        }
      }

      // Orientation widget, top-right.
      const cx = W - 44 * dpr;
      const cy = 44 * dpr;
      ctx.fillStyle = "rgba(0,0,0,0.25)";
      ctx.beginPath();
      ctx.arc(cx, cy, 30 * dpr, 0, Math.PI * 2);
      ctx.fill();
      for (const [a, col, label] of [
        [[1, 0, 0], color["axis.x"], "X"],
        [[0, 1, 0], color["axis.y"], "Y"],
        [[0, 0, 1], color["axis.z"], "Z"],
      ] as [V3, string, string][]) {
        const x = cx + dot(a, right) * 20 * dpr;
        const y = cy - dot(a, up) * 20 * dpr;
        ctx.strokeStyle = `rgba(${hexRgb(col)},0.9)`;
        ctx.lineWidth = 2 * dpr;
        ctx.beginPath();
        ctx.moveTo(cx, cy);
        ctx.lineTo(x, y);
        ctx.stroke();
        ctx.fillStyle = col;
        ctx.beginPath();
        ctx.arc(x, y, 7 * dpr, 0, Math.PI * 2);
        ctx.fill();
        ctx.fillStyle = "#141414";
        ctx.font = `600 ${9 * dpr}px "Inter Variable", sans-serif`;
        ctx.textAlign = "center";
        ctx.textBaseline = "middle";
        ctx.fillText(label, x, y + 0.5 * dpr);
      }
    }
    requestAnimationFrame(draw);
  };
  requestAnimationFrame(draw);

  return {
    frames,
    frameCount: () => count,
    setState(s) {
      state = { ...state, ...s };
    },
  };
}
