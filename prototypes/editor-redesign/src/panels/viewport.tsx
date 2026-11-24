import { Crosshair, Move3d, Rotate3d, Scale3d } from "@lucide/solid";
import type { JSX } from "@solidjs/web";
import { createSignal, onCleanup } from "solid-js";
import { m } from "../i18n.ts";
import { axes, gizmo, mode, paused, setAxes, setGizmo } from "../state.ts";
import { IconButton, Select } from "../ui.tsx";
import type { ViewportCanvas } from "../viewport-canvas.ts";

export function ViewportPanel(props: { canvas: ViewportCanvas }): JSX.Element {
  const [ms, setMs] = createSignal(16.6);
  let prev = props.canvas.frameCount();
  let at = performance.now();
  const timer = setInterval(() => {
    const now = performance.now();
    const n = props.canvas.frameCount();
    if (n > prev) setMs((now - at) / (n - prev));
    prev = n;
    at = now;
  }, 1000);
  onCleanup(() => clearInterval(timer));
  return (
    <div class="viewport" data-mode={mode()} data-paused={paused() ? "" : undefined}>
      <div class="vp-bar" role="toolbar" aria-label={m().viewport.toolbarLabel}>
        <div class="seg" role="group" aria-label={m().viewport.gizmoMode}>
          <IconButton label={m().viewport.move} pressed={gizmo() === "move"} onClick={() => setGizmo("move")}>
            <Move3d size={16} />
          </IconButton>
          <IconButton label={m().viewport.rotate} pressed={gizmo() === "rotate"} onClick={() => setGizmo("rotate")}>
            <Rotate3d size={16} />
          </IconButton>
          <IconButton label={m().viewport.scale} pressed={gizmo() === "scale"} onClick={() => setGizmo("scale")}>
            <Scale3d size={16} />
          </IconButton>
        </div>
        <span class="vsep" />
        <Select
          label={m().viewport.axes}
          value={axes()}
          onChange={(v) => setAxes(v as "world" | "local")}
          options={[
            { value: "world", label: m().commands.viewGizmoWorld },
            { value: "local", label: m().commands.viewGizmoLocal },
          ]}
        />
        <IconButton label={m().viewport.focus}>
          <Crosshair size={16} />
        </IconButton>
        <span class="grow" />
        <span class="vp-meta">{m().viewport.camera}</span>
        <span class="vp-meta num-text">{m().viewport.frameTime({ ms: ms() })}</span>
      </div>
      <div class="vp-host" ref={(el: HTMLElement) => el.append(props.canvas.frames)} />
    </div>
  );
}
